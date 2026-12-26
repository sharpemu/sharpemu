// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private static readonly object IndirectGuardInitGate = new();
        internal IndirectGuardPipeline? _indirectGuardPipeline;

        internal bool DrawIndirectFirstInstance => _drawIndirectFirstInstance;

        internal IndirectGuardPipeline GetOrCreateIndirectGuardPipeline()
        {
            var existing = Volatile.Read(ref _indirectGuardPipeline);
            if (existing is not null)
            {
                return existing;
            }

            lock (IndirectGuardInitGate)
            {
                existing = _indirectGuardPipeline;
                if (existing is not null)
                {
                    return existing;
                }

                var created = new IndirectGuardPipeline(_deviceInfo, _scheduler, _pushDescriptorApi, _drawIndirectFirstInstance);
                Volatile.Write(ref _indirectGuardPipeline, created);
                return created;
            }
        }
    }

    private sealed partial class RecordingHost
    {
        public bool GuardsIndirectArguments => _presenter._pushDescriptorApi is not null;

        private readonly DispatchChain _chain = new();
        DispatchChain IRenderHost.DispatchChain => _chain;

        public BufferBinding GuardIndirectDispatch(IIndirectDispatchArguments? arguments, ulong argumentsAddress, ReadOnlySpan<int> physicalAxisOfLogical)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            if (physicalAxisOfLogical is not [0, 1, 2] && _worker)
            {
                throw Serial("permuted indirect dispatch");
            }

            if (TryGuardKnownDispatch(arguments, argumentsAddress, physicalAxisOfLogical, out var known))
            {
                EndRendering();
                return known;
            }

            BufferBinding src;
            GpuBuffer? source;
            var address = arguments is SliceDispatchArguments slice ? slice.Address : argumentsAddress;
            if (arguments is PreparedDispatchArguments or FetchedDispatchArguments)
            {
                source = (arguments as PreparedDispatchArguments)?.Source;
                src = DispatchArgumentBinding(arguments);
            }
            else
            {
                (source, var offset) = _worker
                    ? ObtainBufferForSlice(address, 3u * sizeof(uint), isWritten: false, isTexelBuffer: false)
                    : _bufferCache.ObtainBuffer(address, 3u * sizeof(uint), false);
                src = new BufferBinding(source.Handle.Handle, offset);
            }

            EndRendering();
            if (source is not null && TryBatchDispatch(source, src.Offset, address, physicalAxisOfLogical, [], null, out var batched)) return batched;
            var command = BeginBatchedGuestCommands();
            var argumentsOrdered = CurrentRecording().HandleRecordedFullBarrier;
            return _presenter.GetOrCreateIndirectGuardPipeline()
                .RecordDispatch(command, src, physicalAxisOfLogical, argumentsOrdered);
        }

        public void DispatchIndirect(BufferBinding arguments)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            var command = BeginBatchedGuestCommands();
            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.Preparation);
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                MarkComputeCheckpoint(command, GpuHangReport.RecordKind.DispatchIndirect);
                _vk.CmdDispatchIndirect(command, new VkBuffer(arguments.Handle), arguments.Offset);
            }

            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.DispatchIndirect, _profileComputePipeline);
            CompletePendingImageRows();
            CountDraw();
            NoteShaderMayWriteMappedMemory();
        }

        public BufferBinding GuardIndirectIndexedDraw(
            BufferBinding arguments, uint boundIndexRange, ReadOnlySpan<uint> offsets)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            if (TryGuardDrawInBatch(arguments, true, boundIndexRange, offsets, out var guarded, open: true)) return guarded;
            EndRendering();
            return _presenter.GetOrCreateIndirectGuardPipeline().RecordDrawIndexed(BeginBatchedGuestCommands(), arguments, boundIndexRange, offsets);
        }

        public BufferBinding GuardIndirectDraw(BufferBinding arguments)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            if (TryGuardDrawInBatch(arguments, false, 0, [], out var guarded, open: true)) return guarded;
            EndRendering();
            return _presenter.GetOrCreateIndirectGuardPipeline().RecordDrawAuto(BeginBatchedGuestCommands(), arguments);
        }

        public bool TryGuardIndirectDrawInScope(BufferBinding arguments, bool indexed, uint boundIndexRange, ReadOnlySpan<uint> offsets,
            out BufferBinding guarded) => TryGuardDrawInBatch(arguments, indexed, boundIndexRange, offsets, out guarded);

        public bool TryGuardKnownIndirectDraw(ulong address, bool indexed, uint boundIndexRange, ReadOnlySpan<uint> offsets,
            out BufferBinding guarded)
        {
            guarded = default;
            var records = offsets.IsEmpty ? 1 : offsets.Length;
            var span = DrawArgumentBytes(indexed, offsets);
            if (address == 0 || (address & 3) != 0 || records > IndirectGuardPipeline.BatchRecords || address > ulong.MaxValue - span ||
                _presenter._commandThread is not { } thread || MayHoldGpuWrites(address, span))
            {
                return false;
            }

            foreach (var offset in offsets)
            {
                if ((offset & 3) != 0) return false;
            }

            const int slotWords = (int)IndirectArgumentGuard.SlotWords;
            Span<uint> slots = stackalloc uint[IndirectGuardPipeline.BatchRecords * slotWords];
            slots = slots[..(records * slotWords)];
            slots.Clear();
            Span<uint> words = stackalloc uint[indexed ? 5 : 4];
            var sequence = ((IRenderHost)this).CurrentItemSequence;
            var firstInstanceAllowed = _presenter.DrawIndirectFirstInstance;
            try
            {
                for (var index = 0; index < records; index++)
                {
                    var recordAddress = address + (offsets.IsEmpty ? 0u : offsets[index]);
                    if (!thread.ReadOverlayBefore(recordAddress, System.Runtime.InteropServices.MemoryMarshal.AsBytes(words), sequence))
                    {
                        return false;
                    }

                    IndirectArgumentGuard.GuardDrawRecord(words, slots.Slice(index * slotWords, slotWords), indexed, boundIndexRange,
                        firstInstanceAllowed);
                }
            }
            catch (SerialResolveRequiredException)
            {
                return false;
            }

            if (_worker) Requests.CopiedIndirectArguments = true;
            return TryUploadGuarded(System.Runtime.InteropServices.MemoryMarshal.AsBytes(slots), out guarded);
        }

        private bool TryGuardKnownDispatch(IIndirectDispatchArguments? arguments, ulong argumentsAddress, ReadOnlySpan<int> physicalAxisOfLogical,
            out BufferBinding guarded)
        {
            guarded = default;
            Span<uint> words = stackalloc uint[3];
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words);
            if (arguments is FetchedDispatchArguments fetched)
            {
                if (fetched.Bytes.Length < bytes.Length) return false;
                fetched.Bytes.AsSpan(0, bytes.Length).CopyTo(bytes);
            }
            else
            {
                var address = arguments is SliceDispatchArguments slice ? slice.Address : argumentsAddress;
                if (address == 0 || (address & 3) != 0 || _presenter._commandThread is not { } thread || MayHoldGpuWrites(address, (ulong)bytes.Length))
                {
                    return false;
                }

                try
                {
                    if (!thread.ReadOverlayBefore(address, bytes, ((IRenderHost)this).CurrentItemSequence)) return false;
                    if (_worker) Requests.CopiedIndirectArguments = true;
                }
                catch (SerialResolveRequiredException)
                {
                    return false;
                }
            }

            var max = _deviceInfo.MaxComputeWorkGroupCount;
            Span<uint> physical = stackalloc uint[3];
            IndirectArgumentGuard.GuardDispatchRecord(words, physical, physicalAxisOfLogical, [max.X, max.Y, max.Z]);
            return TryUploadGuarded(System.Runtime.InteropServices.MemoryMarshal.AsBytes(physical), out guarded);
        }

        private bool TryUploadGuarded(ReadOnlySpan<byte> data, out BufferBinding binding)
        {
            binding = default;
            if (_worker)
            {
                if (!_arena!.TryUpload(data, sizeof(uint), out var arenaBuffer, out var arenaOffset)) return false;
                binding = new BufferBinding(arenaBuffer.Handle, arenaOffset);
                return true;
            }

            var stream = _preparation is null ? null : _bufferCache.GetTransferRing(GpuBufferUsage.Stream, (ulong)data.Length);
            if (stream is null || !stream.TryMap((ulong)data.Length, out var offset, sizeof(uint), allowWait: false)) return false;
            data.CopyTo(stream.Mapped[(int)offset..]);
            stream.Commit();
            binding = new BufferBinding(stream.Handle.Handle, offset);
            return true;
        }

        private GpuBuffer? _lastObtainedBuffer;
        private IndirectGuardPipeline _batchPipeline = null!;
        private GpuBuffer _batchWords = null!;
        private ulong _batchOffset;
        private long _batchGeneration;
        private long _batchAccesses;
        private int _firstSlot;
        private int _batchCount;

        private Span<uint> BatchWords => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
            _batchWords.Mapped.Slice((int)_batchOffset, (int)IndirectGuardPipeline.BatchWordBytes));

        // The first item records the pass. Later items can append until a command may have written their input.
        private bool TryBatch(ulong address, ulong bytes, int count, bool open, BufferBinding? limits = null, bool dispatch = false)
        {
            var recording = CurrentRecording();
            if (_batchGeneration == recording.Generation && _batchAccesses == recording.NativeAccesses && !_renderingWritesMemory &&
                _batchCount + count <= IndirectGuardPipeline.BatchRecords && _chain.HoldsGuardedArguments(address, bytes, dispatch) &&
                (limits is null || limits.Value.Handle == _batchWords.Handle.Handle))
            {
                if (GpuSyncProfile.Enabled) BarrierTally.DispatchGuardsShared.Increment();
                return true;
            }

            if (!open || !TryReserveBatchWords(out var words, out var offset) ||
                (limits is { } target && target.Handle != words.Handle.Handle)) return false;
            EndRendering();
            RequestGuestMemoryBarrier(ShaderWriteHazardRequest);
            _batchPipeline = _presenter.GetOrCreateIndirectGuardPipeline();
            _batchWords = words;
            _batchOffset = offset;
            _batchCount = 0;
            _firstSlot = _batchPipeline.RecordBatch(BeginBatchedGuestCommands(), words, offset);
            _batchGeneration = recording.Generation;
            _batchAccesses = recording.NativeAccesses;
            _chain.NoteGuardPass();
            if (GpuSyncProfile.Enabled) BarrierTally.DispatchGuardPasses.Increment();
            return true;
        }

        private Span<uint> BatchRecord(ulong source, int index = 0)
        {
            var record = _batchCount + index;
            const int size = (int)SpirvIndirectGuard.RecordWords;
            var words = BatchWords.Slice((int)SpirvIndirectGuard.BatchHeaderWords + record * size, size);
            words[9] = (uint)(source >> 32);
            return words;
        }

        private void PublishBatch(int count)
        {
            _batchCount += count;
            BatchWords[0] = (uint)_batchCount;
            _batchWords.Flush(_batchOffset, BatchWordsReservation);
        }

        private bool TryBatchDispatch(GpuBuffer source, ulong offset, ulong address, ReadOnlySpan<int> axes, ReadOnlySpan<uint> sizes,
            BufferBinding? limits, out BufferBinding guarded)
        {
            guarded = default;
            if (!source.HasDeviceAddress || (offset & 3) != 0 || axes.Length != 3 ||
                (uint)axes[0] > 2 || (uint)axes[1] > 2 || (uint)axes[2] > 2 || !TryBatch(address, 12, 1, open: true, limits, dispatch: true)) return false;
            var input = source.DeviceAddress + offset;
            var slot = _firstSlot + _batchCount;
            var words = BatchRecord(input);
            _batchPipeline.WriteDispatchRecord(words, (uint)input, slot, axes);
            if (!sizes.IsEmpty)
            {
                words[0] = SpirvIndirectGuard.KindThreads;
                for (var i = 0; i < 3; i++) words[10 + i] = Math.Max(1u, sizes[i]);
                words[13] = limits is { } target ? checked((uint)(target.Offset / sizeof(uint))) : uint.MaxValue;
            }

            PublishBatch(1);
            guarded = _batchPipeline.ScratchSlot(slot);
            return true;
        }

        private const ulong BatchWordsReservation = (IndirectGuardPipeline.BatchWordBytes + 255) & ~255ul;

        private bool TryReserveBatchWords(out GpuBuffer words, out ulong offset)
        {
            words = null!;
            offset = 0;
            var alignment = _deviceInfo.MinStorageBufferOffsetAlignment;
            if (_worker)
            {
                if (!_arena!.TryReserve(BatchWordsReservation, alignment, out var reservation)) return false;
                words = reservation.Chunk.Buffer;
                offset = reservation.Offset;
                return true;
            }

            var stream = _preparation is null ? null : _bufferCache.GetTransferRing(GpuBufferUsage.Stream, BatchWordsReservation);
            if (stream is null || !stream.TryMap(BatchWordsReservation, out offset, alignment, allowWait: false)) return false;
            stream.Commit();
            words = stream;
            return true;
        }

        private static ulong DrawArgumentBytes(bool indexed, ReadOnlySpan<uint> offsets)
        {
            var recordBytes = indexed ? 20ul : 16ul;
            var span = recordBytes;
            foreach (var offset in offsets)
            {
                span = Math.Max(span, (ulong)offset + recordBytes);
            }

            return span;
        }

        private bool TryGuardDrawInBatch(BufferBinding arguments, bool indexed, uint boundIndexRange, ReadOnlySpan<uint> offsets,
            out BufferBinding guarded, bool open = false)
        {
            guarded = default;
            var count = Math.Max(1, offsets.Length);
            var bytes = DrawArgumentBytes(indexed, offsets);
            if (_lastObtainedBuffer is not { HasDeviceAddress: true } source || source.Handle.Handle != arguments.Handle ||
                count > IndirectGuardPipeline.BatchRecords || (!open && !_renderingActive) || (arguments.Offset & 3) != 0 ||
                arguments.Offset > source.Size || bytes > source.Size - arguments.Offset) return false;
            foreach (var offset in offsets)
            {
                if ((offset & 3) != 0) return false;
            }

            if (!TryBatch(source.CpuAddress + arguments.Offset, bytes, count, open)) return false;
            var first = _firstSlot + _batchCount;
            for (var i = 0; i < count; i++)
            {
                var input = source.DeviceAddress + arguments.Offset + (offsets.IsEmpty ? 0u : offsets[i]);
                _batchPipeline.WriteDrawRecord(BatchRecord(input, i), indexed, (uint)input, first + i, boundIndexRange);
            }

            PublishBatch(count);
            guarded = _batchPipeline.ScratchSlot(first);
            return true;
        }
    }
}
