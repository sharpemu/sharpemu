// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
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

        public BufferBinding GuardIndirectDispatch(
            IIndirectDispatchArguments? arguments, ulong argumentsAddress,
            ReadOnlySpan<int> physicalAxisOfLogical)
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
            if (arguments is PreparedDispatchArguments or FetchedDispatchArguments)
            {
                src = DispatchArgumentBinding(arguments);
            }
            else
            {
                var address = arguments is SliceDispatchArguments slice ? slice.Address : argumentsAddress;
                var (obtainedBuffer, offset) = _worker
                    ? ObtainBufferForSlice(address, 3u * sizeof(uint), isWritten: false, isTexelBuffer: false)
                    : _bufferCache.ObtainBuffer(address, 3u * sizeof(uint), false);
                src = new BufferBinding(obtainedBuffer.Handle.Handle, offset);
            }

            EndRendering();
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
            CountDraw();
            NoteShaderMayWriteMappedMemory();
        }

        public BufferBinding GuardIndirectIndexedDraw(
            BufferBinding arguments, uint boundIndexRange, ReadOnlySpan<uint> offsets)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            if (TryGuardDrawInBatch(arguments, indexed: true, boundIndexRange, offsets, out var guarded))
            {
                return guarded;
            }

            EndRendering();
            var command = BeginBatchedGuestCommands();
            var pipeline = _presenter.GetOrCreateIndirectGuardPipeline();
            return TryOpenDrawBatch(command, pipeline, arguments, indexed: true, boundIndexRange, offsets, out guarded)
                ? guarded
                : pipeline.RecordDrawIndexed(command, arguments, boundIndexRange, offsets);
        }

        public BufferBinding GuardIndirectDraw(BufferBinding arguments)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            if (TryGuardDrawInBatch(arguments, indexed: false, 0, [], out var guarded))
            {
                return guarded;
            }

            EndRendering();
            var command = BeginBatchedGuestCommands();
            var pipeline = _presenter.GetOrCreateIndirectGuardPipeline();
            return TryOpenDrawBatch(command, pipeline, arguments, indexed: false, 0, [], out guarded)
                ? guarded
                : pipeline.RecordDrawAuto(command, arguments);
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

        // The guarded draws of one rendering scope share one guard pass. The draw that must end the scope records a pass for
        // up to BatchRecords records and writes its own; the scope it begins next takes the batch, and the later guarded
        // draws of that scope write their words (host memory, read when the submission runs) and draw from their slots. The
        // pass read the arguments before the scope, so a scope whose draw may write memory, and an ended scope, take no more.
        private IndirectGuardPipeline? _drawBatchPipeline;
        private bool _drawBatchPending;
        private long _drawBatchScope = -1;
        private ulong _drawBatchSource;
        private ulong _drawBatchBase;
        private ulong _drawBatchEnd;
        private int _drawBatchFirstSlot;
        private int _drawBatchRecords;
        private GpuBuffer? _drawBatchWords;
        private ulong _drawBatchWordsOffset;
        // The buffer ObtainBuffer returned last: its size bounds the batch's argument window.
        private GpuBuffer? _lastObtainedBuffer;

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

        // Dword-aligned records whose words all lie inside the batch's source window.
        private static bool FitsDrawBatchWindow(BufferBinding arguments, bool indexed, ReadOnlySpan<uint> offsets, ulong windowBase, ulong windowEnd)
        {
            if ((arguments.Offset & 3) != 0 || arguments.Offset < windowBase || arguments.Offset > windowEnd ||
                DrawArgumentBytes(indexed, offsets) > windowEnd - arguments.Offset)
            {
                return false;
            }

            foreach (var offset in offsets)
            {
                if ((offset & 3) != 0) return false;
            }

            return true;
        }

        private bool TryGuardDrawInBatch(BufferBinding arguments, bool indexed, uint boundIndexRange, ReadOnlySpan<uint> offsets,
            out BufferBinding guarded)
        {
            guarded = default;
            if (!_renderingActive || _drawBatchScope != _renderingScopesBegun || _renderingWritesMemory ||
                arguments.Handle != _drawBatchSource || _drawBatchRecords + (offsets.IsEmpty ? 1 : offsets.Length) > IndirectGuardPipeline.BatchRecords ||
                !FitsDrawBatchWindow(arguments, indexed, offsets, _drawBatchBase, _drawBatchEnd))
            {
                return false;
            }

            guarded = WriteDrawRecords(arguments, indexed, boundIndexRange, offsets);
            return true;
        }

        private bool TryOpenDrawBatch(CommandBuffer command, IndirectGuardPipeline pipeline, BufferBinding arguments, bool indexed,
            uint boundIndexRange, ReadOnlySpan<uint> offsets, out BufferBinding guarded)
        {
            guarded = default;
            var alignment = _deviceInfo.MinStorageBufferOffsetAlignment;
            var srcBase = arguments.Offset / alignment * alignment;
            // An unaligned record keeps the single pass, which rejects it.
            if (_lastObtainedBuffer is not { } source || source.Handle.Handle != arguments.Handle || source.Size <= srcBase)
            {
                return false;
            }

            var srcEnd = srcBase + Math.Min(_deviceInfo.MaxStorageBufferRange & ~3u, (source.Size - srcBase) & ~3ul);
            if ((offsets.IsEmpty ? 1 : offsets.Length) > IndirectGuardPipeline.BatchRecords ||
                !FitsDrawBatchWindow(arguments, indexed, offsets, srcBase, srcEnd))
            {
                return false;
            }

            const ulong wordsBytes = (IndirectGuardPipeline.BatchWordBytes + 255) & ~255ul;
            GpuBuffer words;
            ulong wordsOffset;
            if (_worker)
            {
                if (!_arena!.TryReserve(wordsBytes, alignment, out var reservation)) return false;
                words = reservation.Chunk.Buffer;
                wordsOffset = reservation.Offset;
            }
            else
            {
                var stream = _preparation is null ? null : _bufferCache.GetTransferRing(GpuBufferUsage.Stream, wordsBytes);
                if (stream is null || !stream.TryMap(wordsBytes, out wordsOffset, alignment, allowWait: false)) return false;
                stream.Commit();
                words = stream;
            }

            _drawBatchPipeline = pipeline;
            _drawBatchSource = arguments.Handle;
            _drawBatchBase = srcBase;
            _drawBatchEnd = srcEnd;
            _drawBatchWords = words;
            _drawBatchWordsOffset = wordsOffset;
            _drawBatchRecords = 0;
            words.Mapped.Slice((int)wordsOffset, sizeof(uint)).Clear();
            _drawBatchFirstSlot = pipeline.RecordDrawBatch(command, new BufferBinding(arguments.Handle, srcBase),
                _drawBatchEnd - srcBase, new BufferBinding(words.Handle.Handle, wordsOffset));
            // The scope this draw begins next takes the batch (BeginRendering); any other EndRendering drops it.
            _drawBatchPending = true;
            guarded = WriteDrawRecords(arguments, indexed, boundIndexRange, offsets);
            return true;
        }

        private BufferBinding WriteDrawRecords(BufferBinding arguments, bool indexed, uint boundIndexRange, ReadOnlySpan<uint> offsets)
        {
            var words = _drawBatchWords!;
            var region = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
                words.Mapped.Slice((int)_drawBatchWordsOffset, (int)IndirectGuardPipeline.BatchWordBytes));
            var first = _drawBatchRecords;
            var records = offsets.IsEmpty ? 1 : offsets.Length;
            for (var index = 0; index < records; index++)
            {
                var job = _drawBatchRecords++;
                var srcWord = checked((uint)((arguments.Offset - _drawBatchBase + (offsets.IsEmpty ? 0u : offsets[index])) / sizeof(uint)));
                _drawBatchPipeline!.WriteDrawRecord(
                    region.Slice((int)(SpirvIndirectGuard.BatchHeaderWords + job * SpirvIndirectGuard.PushWordCount),
                        (int)SpirvIndirectGuard.PushWordCount),
                    indexed, srcWord, _drawBatchFirstSlot + job, boundIndexRange);
            }

            region[0] = (uint)_drawBatchRecords;
            words.Flush(_drawBatchWordsOffset, (IndirectGuardPipeline.BatchWordBytes + 255) & ~255ul);
            return _drawBatchPipeline!.ScratchSlot(_drawBatchFirstSlot + first);
        }
    }
}
