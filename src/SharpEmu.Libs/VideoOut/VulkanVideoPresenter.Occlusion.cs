// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;

using SharpEmu.Libs.Gpu.GpuCommands;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private readonly PendingGuestPublications _guestPublications = new();

        public bool HasPendingPublications(int queueId)
        {
            SettleFlipDecision(queueId);
            return _guestPublications.HasQueue(queueId);
        }

        private static readonly bool OcclusionGpuDumps = !string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_OCCLUSION_GPU_DUMPS"), "0", StringComparison.Ordinal);

        internal VulkanOcclusionQueries OcclusionQueries()
        {
            if (_occlusionQueries is { } existing) return existing;
            var queries = new VulkanOcclusionQueries(_vk, _device);
            try { if (OcclusionGpuDumps && _deviceInfo is not null) queries.EnableGpuResults(_deviceInfo, _scheduler); }
            catch { queries.Dispose(); throw; }
            return _occlusionQueries = queries;
        }

        internal bool HasPendingDumps => _guestPublications.HasPendingDumps;

        internal bool NoteTimeRead(ulong address, ulong size) => _guestPublications.NoteTimeRead(address, size);

        internal bool HasOverlappingPublications(ulong address, ulong size, bool includeLabels) =>
            _guestPublications.HasOverlap(address, size, includeLabels);

        internal bool LandsWithinSegment(ulong address, ulong size, long first, long item) => _guestPublications.LandsWithin(address, size, first, item);

        internal PendingGuestPublications.Place PlaceOfPublications(ulong address, ulong size, long first, long sequence, bool includeLabels = true) =>
            _guestPublications.PlaceOf(address, size, first, sequence, includeLabels);

        internal void CompleteOverlappingPublications(ulong address, ulong size, bool includeLabels = true, bool skipGpuSlots = false)
        {
            if (OnCommandThread)
            {
                if (!_guestPublications.HasOverlap(address, size, includeLabels, skipGpuSlots)) return;
                CompletePublicationsOnRenderThread(address, size, includeLabels, skipGpuSlots);
                return;
            }
            var tick = _guestPublications.OverlapTick(address, size, includeLabels, skipGpuSlots);
            // Publications land in order, so one never waits for those queued behind it.
            if (tick == 0 || _scheduler.PublishesMemory) return;
            _scheduler.Wait(tick);
            _scheduler.RunCompletedOperations();
            if (!includeLabels) LandTimes(address, size);
        }

        private void CompletePublicationsFor(ulong address, ulong size, GuestBufferCache.PublicationAccess access)
        {
            // A program that writes a buffer can read it, too.
            if (access != GuestBufferCache.PublicationAccess.Overwrite) NoteTimeRead(address, size);
            var includeLabels = access is GuestBufferCache.PublicationAccess.Write or GuestBufferCache.PublicationAccess.Overwrite
                or GuestBufferCache.PublicationAccess.HostRead;
            CompleteOverlappingPublications(address, size, includeLabels, skipGpuSlots: access == GuestBufferCache.PublicationAccess.OverlaidRead);
            if (includeLabels) CompleteOverlappingPublications(address, size, includeLabels: false);
        }

        private void CompletePublicationsOnRenderThread(ulong address, ulong size, bool includeLabels, bool skipGpuSlots) =>
            _commandThread!.Run(() => CompleteOverlappingPublications(address, size, includeLabels, skipGpuSlots), nameof(CompleteOverlappingPublications));

        public bool TryReadOcclusionCounter(int queueId, out ulong value)
        {
            if (OnCommandThread)
            {
                var result = _commandThread!.Run(() =>
                {
                    var supported = TryReadOcclusionCounter(queueId, out var count);
                    return (Supported: supported, Count: count);
                });
                value = result.Count;
                return result.Supported;
            }

            value = 0;
            if (!_supportsPreciseOcclusion) return false;

            // Complete earlier GPU writes before the interpreter publishes the ready bit.
            FlushAndWait();
            value = OcclusionQueries().Read(queueId);
            return true;
        }

        public bool ResetOcclusionCounter(int queueId)
        {
            if (!_supportsPreciseOcclusion) return false;
            if (OnCommandThread)
            {
                _commandThread!.Post(() => ResetOcclusionCounter(queueId));
                return true;
            }

            _recording?.EndRendering();
            var queries = OcclusionQueries();
            if (queries.HasGpuResults) EnsureBatchedGuestCommands();
            queries.Reset(queueId);
            return true;
        }

        public bool DumpOcclusionCounter(int queueId, ulong address, uint instanceMask, uint strideBytes)
        {
            if (!_supportsPreciseOcclusion) return false;
            if (instanceMask == 0) return true;
            if (_guestPublications.Count >= PendingPublicationLimit)
            {
                if (OnCommandThread) _commandThread!.Run(() => _scheduler.Finish());
                else _scheduler.Finish();
            }
            var size = (ulong)System.Numerics.BitOperations.Log2(instanceMask) * strideBytes + sizeof(ulong);
            var dump = _guestPublications.Add(queueId, address, size, NextItemSequence);
            (dump.DumpMask, dump.DumpStride) = (instanceMask, strideBytes);
            try
            {
                if (OnCommandThread && VulkanOcclusionQueries.LazyGpuDumps)
                    _commandThread!.PostInSlice(() => RecordOcclusionDump(dump), dump);
                else if (OnCommandThread)
                    _commandThread!.Post(() => RecordOcclusionDump(dump));
                else
                    RecordOcclusionDump(dump);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
            return true;
        }

        // Takes the dump's place after the first recorded queries of its queue.
        private void QueueDump(PendingGuestPublications.Entry dump, long recorded)
        {
            _recording?.DivideSamples();
            var queries = OcclusionQueries();
            _ = CurrentRecording();
            if (queries.HasGpuResults)
            {
                EnsureBatchedGuestCommands();
                dump.GpuSlot = (long)queries.RecordGpuDump(dump.Queue, recorded);
            }

            dump.DumpQueued = true;
            queries.Dump(dump.Queue, recorded, count =>
            {
                dump.Value = count;
                dump.Counted = true;
                if (dump.GpuSlot >= 0) queries.NoteDumpValue((ulong)dump.GpuSlot, count);
            });
        }

        private void RecordOcclusionDump(PendingGuestPublications.Entry dump)
        {
            try
            {
                var queries = OcclusionQueries();
                if (!dump.DumpQueued) QueueDump(dump, queries.RecordedCount(dump.Queue));
                var ready = dump.Counted;
                var needsSubmit = !ready && queries.HasUnsubmitted;
                if (needsSubmit)
                {
                    EnsureBatchedGuestCommands();
                    queries.Submit(_scheduler);
                }
                // Ready results also enter the FIFO so a reset cannot overtake an older dump.
                var tick = QueueBatchedPublication(dump, ready ? 0 : queries.SubmittedTick(dump.Queue));
                _guestPublications.Register(dump, tick);
                // The slice and render-loop flushes submit the open batch, and a CPU wait submits its tick.
                // A flush here would split the slice into two submissions.
                if (needsSubmit || tick == _scheduler.CurrentTick) EnsureBatchedGuestCommands();
                if (_scheduler.IsTickKnownComplete(tick)) _scheduler.RunCompletedOperations();
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
        }

        private void PublishOcclusionDump(ulong address, uint instanceMask, uint strideBytes, ulong count)
        {
            Span<byte> bytes = stackalloc byte[sizeof(ulong)];
            for (var block = 0; block < 24; block++)
            {
                if ((instanceMask & (1u << block)) == 0) continue;
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, PendingGuestPublications.Entry.DumpWord(block, count));
                var destination = address + (ulong)block * strideBytes;
                if (!_guestMemory.TryWrite(destination, bytes))
                    throw SubmissionScheduler.Fatal($"Cannot publish an occlusion result: address=0x{destination:X16}.");
            }
        }

        // A GPU read after a dump gets the GPU-computed value in stream order; guest memory gets it later.
        private void OverlayPendingDumps(GpuBuffer target, ulong targetOffset, ulong address, ulong size)
        {
            foreach (var dump in _guestPublications.DumpsOver(address, size))
                if (dump.GpuSlot >= 0) OverlayDump(dump, target, targetOffset, address, size);
        }

        private void OverlayDump(PendingGuestPublications.Entry dump, GpuBuffer target, ulong targetOffset, ulong address, ulong size)
        {
            if (_occlusionQueries is not { HasGpuResults: true } queries) return;
            Span<BufferCopy> regions = stackalloc BufferCopy[24];
            queries.EnsureDumpWritten((ulong)dump.GpuSlot);
            var count = 0;
            for (var block = 0; block < 24; block++)
            {
                if ((dump.DumpMask & (1u << block)) == 0) continue;
                var blockAddress = dump.Address + (ulong)block * dump.DumpStride;
                var first = Math.Max(blockAddress, address);
                var end = Math.Min(blockAddress + sizeof(ulong), address + size);
                if (first >= end) continue;
                var source = (block == 0 ? (ulong)dump.GpuSlot : VulkanOcclusionQueries.ReadySlotOffset) + (first - blockAddress);
                regions[count++] = new BufferCopy(source, targetOffset + (first - address), end - first);
            }
            if (count != 0) RecordDumpOverlay(queries.DumpValues, target, regions[..count]);
        }

        // Before a program reads the range by address: its buffers take what the CPU wrote, and what still has to land in guest memory there. A range is large,
        // mostly the 16 MiB around a pointer, so a wait for everything on its way into it would hold the stream for bytes no one reads.
        internal void SynchronizeAddressedRange(ulong address, ulong size)
        {
            // An upload can wait for the card. What lands meanwhile has to be uploaded too.
            long landed;
            do
            {
                landed = _guestPublications.Landed;
                var landings = _guestPublications.LandingsOver(address, size, out var tick);
                if (tick != 0) CompleteOverlappingPublications(address, size, includeLabels: false);
                // A store that is being noted has the newest epoch already.
                var epoch = _bufferCache.CpuDirtyEpoch - 1;
                _bufferCache.SynchronizeBuffersInRange(address, size);
                var older = false;
                foreach (var landing in landings)
                {
                    var region = _bufferCache.RegionStamp(landing.Address, landing.Size);
                    var held = landing.OverlaidAt.Region == region && !_bufferCache.HistoryTracker.CpuDirtiedSince(landing.Address, landing.Size, landing.OverlaidAt.DirtyEpoch);
                    // One that comes again can cover what a newer one wrote.
                    if (held && !older) continue;
                    older = true;
                    var (first, end) = (Math.Max(address, landing.Address), Math.Min(address + size, landing.End));
                    if (landing.Payload is { } bytes) _bufferCache.OverlayBuffers(first, bytes.AsSpan((int)(first - landing.Address), (int)(end - first)));
                    else if (landing.GpuSlot >= 0) _bufferCache.ForEachBufferOver(first, end - first, (buffer, start, length) => OverlayDump(landing, buffer, buffer.Offset(start), start, length));
                    landing.OverlaidAt = first == landing.Address && end == landing.End ? (epoch, region) : (-1, -1);
                }
            } while (landed != _guestPublications.Landed);
        }

        private (long Writes, long Uploads) _overlaidWrites;

        // A program that reads any address takes the buffers as they are, and guest memory gets held-back writes later: they hold them now.
        private void OverlayHeldWrites()
        {
            if (_overlaidWrites == (_guestPublications.HeldWritesQueued, _bufferCache.UploadsRecorded)) return;
            foreach (var write in _guestPublications.HeldWrites)
                if (write.Payload is { } bytes) _bufferCache.OverlayBuffers(write.Address, bytes);
            _overlaidWrites = (_guestPublications.HeldWritesQueued, _bufferCache.UploadsRecorded);
        }

        private void RecordDumpOverlay(GpuBuffer source, GpuBuffer target, ReadOnlySpan<BufferCopy> regions)
        {
            var command = _scheduler.Current;
            command.EndRendering();
            var native = new CommandBuffer(command.Handle);
            var barrier = new MemoryBarrier2
            {
                SType = StructureType.MemoryBarrier2,
                SrcAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit,
                DstAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit,
            };
            VulkanSynchronization.PipelineBarrier(_vk, native, PipelineStageFlags.AllCommandsBit,
                PipelineStageFlags.AllCommandsBit, 0, 1, &barrier, 0, null, 0, null);
            fixed (BufferCopy* copies = regions)
                _vk.CmdCopyBuffer(native, source.Handle, target.Handle, (uint)regions.Length, copies);
            foreach (var region in regions) target.NoteGpuWrite(region.DstOffset, region.Size);
            VulkanSynchronization.PipelineBarrier(_vk, native, PipelineStageFlags.AllCommandsBit,
                PipelineStageFlags.AllCommandsBit, 0, 1, &barrier, 0, null, 0, null);
        }

    }

    private sealed partial class RecordingHost
    {
        private bool _occlusionCounting;
        private VulkanOcclusionQueries.Block? _workerQueryBlock;
        private bool _workerQueryActive;
        private int _segmentQueries;
        private static readonly ThreadCounter _workerQueries = new();

        internal static long TakeWorkerQueries() => _workerQueries.Take();

        private void SetOcclusionCounting(uint control)
        {
            const uint incrementDisabled = 1u;
            const uint counterZeroEnabled = 1u << 8;
            var enabled = (control & (incrementDisabled | counterZeroEnabled)) == counterZeroEnabled;
            if (enabled && _worker && _presenter._supportsPreciseOcclusion && _presenter._occlusionQueries is null)
                throw Serial("occlusion counting", resumable: true);
            if (enabled != _occlusionCounting)
                EndRendering();
            if (enabled && _presenter._supportsPreciseOcclusion)
                _ = _presenter.OcclusionQueries();
            _occlusionCounting = enabled;
        }

        // A pool resets only outside a rendering scope, so each scope starts with a free query.
        private void PrepareWorkerQueries(CommandBuffer command)
        {
            if (_presenter._occlusionQueries is not { } queries)
                return;
            if (_workerQueryBlock is null || VulkanOcclusionQueries.IsFull(_workerQueryBlock))
            {
                _workerQueryBlock = queries.RentBlock(command);
                (_segment!.QueryBlocks ??= []).Add(_workerQueryBlock);
            }
        }

        private void CountSamples(CommandBuffer command)
        {
            if (!_occlusionCounting)
                return;
            if (!_worker)
            {
                if (_presenter._occlusionQueries is { IsActive: false } queries)
                    queries.Begin(command, _presenter._occlusionQueueId, VisibilityResultTrace.Enabled
                        ? _presenter.CommandStream.GetInterpreter(_presenter._occlusionQueueId).TypedRegisters.Context.DepthCountControl : 0);
                return;
            }

            if (_workerQueryActive || _workerQueryBlock is not { } block)
                return;
            _presenter._occlusionQueries!.BeginInBlock(command, block);
            _workerQueryActive = true;
            _workerQueries.Increment();
        }

        private void EndWorkerQuery(CommandBuffer command)
        {
            if (!_workerQueryActive)
                return;
            _presenter._occlusionQueries!.EndInBlock(command, _workerQueryBlock!);
            _workerQueryActive = false;
            _segmentQueries++;
        }

        internal void DivideSamples()
        {
            if (!_renderingActive)
                return;
            if (_presenter._occlusionQueries is { DumpsInsideScopes: true } queries)
            {
                if (!queries.IsActive)
                    return;
                queries.End(new CommandBuffer(CurrentRecording().Handle));
                if (queries.HasRoom)
                    return;
            }

            EndRendering();
        }

        // A dump divides the samples of the scope around it without ending the scope.
        private void RecordSliceDump(SliceSegment segment, int item)
        {
            if (_workerQueryActive)
            {
                EndWorkerQuery(new CommandBuffer(CurrentRecording().Handle));
                if (VulkanOcclusionQueries.IsFull(_workerQueryBlock!))
                    EndRendering();
            }

            (segment.Dumps ??= []).Add((item, _segmentQueries));
        }

        private void TraceOcclusionDraw(uint? indexCount = null)
        {
            if (!_worker)
            {
                _presenter._occlusionQueries?.TraceDraw(indexCount);
            }
        }
    }
}
