// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using SharpEmu.Libs.Gpu.Pipelines;

internal static partial class VulkanVideoPresenter
{
    private sealed partial class Presenter : IKernelWriteStream
    {
        public KernelWriteRefusal TryPostKernelWrite(ulong address, ReadOnlySpan<uint> words) => KernelWritePolicy.TryPost(this, address, words);

        bool IKernelWriteStream.OnStreamThread => OnCommandThread && !OnResolveWorker;

        bool IKernelWriteStream.InCrossQueueOrderWindow => InAnyCrossQueueOrderWindow();

        bool IKernelWriteStream.HasPendingPublication(ulong address, ulong size) => HasPendingMemoryPublication(address, size);

        bool IKernelWriteStream.HasPendingRange(ulong address, ulong size) =>
            _translation.IndirectArguments?.Overlaps(address, size) == true || _commandThread!.HasPendingRange(address, size);

        bool IKernelWriteStream.HasPendingGpuWrite(ulong address, ulong size) => IsPendingOnCommandThread(address, size);

        // An image elsewhere on the page does not own the bytes.
        private static readonly bool ExactImageBytes = Environment.GetEnvironmentVariable("SHARPEMU_EXACT_IMAGE_BYTES") != "0";

        bool IKernelWriteStream.HasImageBytes(ulong address, ulong size) =>
            ExactImageBytes ? HoldsImageBytes(address, size) : _bufferCache.MayHaveImageBytes(address, size);

        bool IKernelWriteStream.HasSurfaceMetadata(ulong address, ulong size) => _imageCache.MayOverlapMetadata(address, size);

        public bool IsPlainMemory(ulong address, ulong size) => !HoldsImageBytes(address, size) && !_imageCache.MayOverlapMetadata(address, size);

        void IKernelWriteStream.PostWrite(ulong address, ReadOnlySpan<byte> data)
        {
            _commandThread!.PostWrite(address, data, kernel: true);
            if (_translation.IndirectArguments is { } window) window.NoteWrite(address, (uint)data.Length, window.Generation);
        }

        public bool TryPostWordCopy(ulong destination, ulong source, ulong sourceWords, ulong words)
        {
            var refusal = PostWordCopy(destination, source, sourceWords, words);
            if (refusal == KernelWriteRefusal.None && _translation.IndirectArguments is { } window)
                window.NoteWrite(destination, words * sizeof(uint), window.Generation);
            ShaderPipelineCache.NoteWordCopy(refusal, words * sizeof(uint));
            return refusal == KernelWriteRefusal.None;
        }

        public uint[]? ReadWordCopy(ulong destination, ulong source, ulong sourceWords, ulong words)
        {
            if (!OnCommandThread || OnResolveWorker || !IsDisjointWordCopy(destination, source, sourceWords, words) ||
                HoldsImageBytes(destination, words * sizeof(uint)))
            {
                return null;
            }

            var copied = GC.AllocateUninitializedArray<uint>((int)words);
            var period = (int)Math.Min(sourceWords, words);
            if (!TryPeekKernelInput(source, System.Runtime.InteropServices.MemoryMarshal.AsBytes(copied.AsSpan(0, period))))
            {
                return null;
            }

            Repeat(copied.AsSpan(), period);
            return copied;
        }

        private static bool IsDisjointWordCopy(ulong destination, ulong source, ulong sourceWords, ulong words)
        {
            if (destination == 0 || source == 0 || sourceWords == 0 || words == 0 || ((destination | source) & 3) != 0 ||
                words > Gpu.Buffers.GuestBufferCache.MaxHostCopyWords || sourceWords > Gpu.Buffers.GuestBufferCache.MaxHostCopyWords)
            {
                return false;
            }

            var size = words * sizeof(uint);
            var sourceSize = Math.Min(sourceWords, words) * sizeof(uint);
            return size <= ulong.MaxValue - destination && sourceSize <= ulong.MaxValue - source &&
                (source >= destination + size || destination >= source + sourceSize);
        }

        private static void Repeat<T>(Span<T> data, int period)
        {
            for (var filled = period; filled < data.Length;)
            {
                var count = Math.Min(filled, data.Length - filled);
                data[..count].CopyTo(data[filled..]);
                filled += count;
            }
        }

        private KernelWriteRefusal PostWordCopy(ulong destination, ulong source, ulong sourceWords, ulong words)
        {
            if (!IsDisjointWordCopy(destination, source, sourceWords, words))
            {
                return KernelWriteRefusal.Unsupported;
            }

            var size = words * sizeof(uint);
            var sourceSize = Math.Min(sourceWords, words) * sizeof(uint);
            var refusal = KernelWritePolicy.Check(this, destination, size);
            if (refusal == KernelWriteRefusal.Image && !_imageCache.QueryRegion(destination, size).ImageBytes)
            {
                refusal = _imageCache.MayOverlapMetadata(destination, size) ? KernelWriteRefusal.Metadata : KernelWriteRefusal.None;
            }

            if (refusal != KernelWriteRefusal.None)
            {
                return refusal;
            }

            // A copy of 64 KiB or more uses a pooled buffer, returned when its store lands or here when the copy is refused.
            var length = (int)size;
            var pooled = length >= StoreBufferPool.ClassBytes;
            var data = pooled ? StoreBufferPool.Shared.Rent(length) : GC.AllocateUninitializedArray<byte>(length);
            if (!TryPeekKernelInput(source, data.AsSpan(0, (int)sourceSize)))
            {
                if (pooled)
                {
                    StoreBufferPool.Shared.Return(data);
                }

                if (RenderPhaseProfile.Enabled)
                {
                    ShaderPipelineCache.NoteWordCopyInput(
                        HasPendingMemoryPublication(source, sourceSize) ? 0
                        : !_guestMemory.CanRead(source, sourceSize) ? 1
                        : _commandThread!.HasPendingRange(source, sourceSize) ? 2
                        : IsPendingOnCommandThread(source, sourceSize) ? 3
                        : _bufferCache.HasGpuDirtyBytes(source, sourceSize) ? 4
                        : 5);
                }

                return KernelWriteRefusal.Input;
            }

            Repeat(data.AsSpan(0, length), (int)sourceSize);
            _commandThread!.PostWordCopy(destination, data, length, pooled);
            return KernelWriteRefusal.None;
        }

        private const int StoreComparePage = 4096;
        private const int StoreComparePagesPerBatch = 64;
        private static readonly SharpEmu.HLE.Diagnostics.ThreadCounter _storesCompared = new();
        private static readonly SharpEmu.HLE.Diagnostics.ThreadCounter _storesUnchanged = new();
        private static readonly SharpEmu.HLE.Diagnostics.ThreadCounter _storeBytesUnchanged = new();
        private static readonly SharpEmu.HLE.Diagnostics.ThreadCounter _storeBytesWritten = new();

        internal bool TryLandChangedStoreBytes(ulong address, ReadOnlySpan<byte> data)
        {
            var size = (ulong)data.Length;
            if (size == 0 || size > ulong.MaxValue - address || _bufferCache.ImageCache is null || _bufferCache.MayHaveImageBytes(address, size) ||
                (_bufferCache.MayHaveGpuDirtyPages(address, size) && _bufferCache.HasGpuDirtyPages(address, size)) || _bufferCache.HasGpuDirtyBytes(address, size))
            {
                return false;
            }

            _storesCompared.Increment();
            var written = 0;
            for (var from = 0; from < data.Length;)
            {
                if (!TryCompareStorePages(address, data, from, out var changed, out var to))
                {
                    return false;
                }

                var runStart = -1;
                var offset = from;
                for (var page = 0; offset < to; page++)
                {
                    var end = StorePageEnd(address, data.Length, offset);
                    var differs = (changed & (1UL << page)) != 0;
                    if (differs && runStart < 0)
                    {
                        runStart = offset;
                    }
                    else if (!differs && runStart >= 0)
                    {
                        if (!_guestMemory.TryWrite(address + (ulong)runStart, data[runStart..offset]))
                        {
                            return false;
                        }

                        written += offset - runStart;
                        runStart = -1;
                    }

                    offset = end;
                }

                if (runStart >= 0)
                {
                    if (!_guestMemory.TryWrite(address + (ulong)runStart, data[runStart..to]))
                    {
                        return false;
                    }

                    written += to - runStart;
                }

                from = to;
            }

            if (written == 0)
            {
                _storesUnchanged.Increment();
            }

            _storeBytesWritten.Add(written);
            _storeBytesUnchanged.Add(data.Length - written);
            return true;
        }

        private static int StorePageEnd(ulong address, int length, int offset)
        {
            var boundary = ((address + (ulong)offset) & ~(ulong)(StoreComparePage - 1)) + StoreComparePage;
            return (int)Math.Min((ulong)length, boundary - address);
        }

        private unsafe bool TryCompareStorePages(ulong address, ReadOnlySpan<byte> data, int from, out ulong changed, out int to)
        {
            changed = 0;
            to = from;
            var backing = _guestBacking;
            var lease = 0;
            var aliased = backing is not null && backing.TryEnterBackingAliasAccess(out lease);
            try
            {
                Span<byte> current = stackalloc byte[StoreComparePage];
                for (var page = 0; page < StoreComparePagesPerBatch && to < data.Length; page++)
                {
                    var end = StorePageEnd(address, data.Length, to);
                    var length = end - to;
                    var pageAddress = address + (ulong)to;
                    scoped ReadOnlySpan<byte> bytes;
                    if (aliased && backing!.TryResolveBackingAlias(pageAddress, (ulong)length, out var alias) && alias != 0)
                    {
                        bytes = new ReadOnlySpan<byte>((void*)alias, length);
                    }
                    else
                    {
                        if (aliased)
                        {
                            aliased = false;
                            backing!.ExitBackingAliasAccess(lease);
                        }

                        if (!_guestMemory.TryRead(pageAddress, current[..length]))
                        {
                            return false;
                        }

                        bytes = current[..length];
                    }

                    if (!bytes.SequenceEqual(data.Slice(to, length)))
                    {
                        changed |= 1UL << page;
                    }

                    to = end;
                }

                return true;
            }
            finally
            {
                if (aliased)
                {
                    backing!.ExitBackingAliasAccess(lease);
                }
            }
        }

        internal bool LandStoreForTest(ulong address, byte[] data) => TryLandChangedStoreBytes(address, data);

        // Whether the store may land as TryApplyKernelWriteOverGpuBytes lands it. One over surface metadata or on a page of
        // clear keys takes the ordinary guest write, which reports it to the image cache.
        internal bool LandsOverGpuBytes(ulong address, ulong size) =>
            _bufferCache.ImageCache is not null && _bufferCache.MayHaveGpuDirtyPages(address, size) && !_imageCache.HoldsClearKeys(address, size);

        // On the render thread at the store's stream position: a store into GPU-dirty pages lands on both copies.
        internal bool TryApplyKernelWriteOverGpuBytes(ulong address, ReadOnlySpan<byte> data)
        {
            var size = (ulong)data.Length;
            if (!_bufferCache.MayHaveGpuDirtyPages(address, size) || !_bufferCache.HasGpuDirtyPages(address, size) ||
                !_bufferCache.TryWriteOverGpuBytes(address, data))
            {
                ShaderPipelineCache.KernelWritesToCpu.Increment();
                return false;
            }

            ShaderPipelineCache.KernelWritesOverGpu.Increment();
            ShaderPipelineCache.KernelWriteBytesOverGpu.Add(data.Length);
            return true;
        }
    }
}
