// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        internal DispatchThreadsPipeline? _dispatchThreadsPipeline;

        // Indirect dispatches that count threads keep their GPU-written counts on the GPU (DispatchThreadsPipeline).
        public bool ResolvesIndirectThreadDispatchOnGpu => ResolvesIndirectDispatchOnGpu;
    }

    private sealed partial class RecordingHost
    {
        public bool ResolvesIndirectThreadDispatchOnGpu => _presenter.ResolvesIndirectThreadDispatchOnGpu;

        // On the render thread the arguments register before the stage's resources, so no later acquisition can merge an
        // owner the dispatch binds. A render worker never merges an owner: its arguments are acquired with the dispatch.
        // Only the GPU knows these counts, and the preparation binds the stage's resources knowing that (GpuCountedDispatch).
        public IIndirectDispatchArguments PrepareIndirectDispatchArguments(ulong argumentsAddress)
        {
            RequirePreparation().GpuCountedDispatch = true;
            return _worker ? new SliceDispatchArguments(argumentsAddress) : new PreparedDispatchArguments(this, argumentsAddress);
        }

        IIndirectDispatchArguments IRenderHost.PrepareFetchedDispatchArguments(byte[] words) => new FetchedDispatchArguments(this, words);

        public IThreadDispatch PrepareThreadDispatch(IIndirectDispatchArguments arguments, IPreparedBindings bindings, ReadOnlySpan<uint> groupSize,
            ReadOnlySpan<int> physicalAxis)
        {
            _ = RequirePreparation();
            var stage = (PreparedStageBindings)bindings;
            var layout = stage.Layout;
            BufferBinding? limits = null;
            if (layout.UsesDispatchThreadLimits)
            {
                if (layout.UsesPushData)
                {
                    throw SubmissionScheduler.Fatal(
                        $"A dispatch with GPU thread counts keeps its thread limits in push data: hash=0x{stage.Program.Hash:X16}.");
                }

                var shaderData = stage.Descriptors.ShaderData;
                limits = new BufferBinding(shaderData.Buffer.Handle, shaderData.Offset + layout.DispatchThreadLimitsDword * sizeof(uint));
            }

            if (groupSize.Length == 3 && arguments is not FetchedDispatchArguments)
            {
                var address = arguments is SliceDispatchArguments slice ? slice.Address : ((PreparedDispatchArguments)arguments).Address;
                var (source, offset) = arguments is PreparedDispatchArguments prepared
                    ? (prepared.Source!, prepared.Use().Offset)
                    : ObtainBufferForSlice(address, 12, isWritten: false, isTexelBuffer: false);
                if (TryBatchDispatch(source, offset, address, physicalAxis, groupSize, limits, out var command))
                    return new BatchDispatch(this, command);
            }

            if (_worker) throw Serial("thread dispatch", resumable: true);
            var binding = DispatchArgumentBinding(arguments);
            var pipeline = _presenter._dispatchThreadsPipeline ??= new DispatchThreadsPipeline(_deviceInfo);
            var resources = pipeline.Prepare(_scheduler, binding, limits, groupSize, physicalAxis);
            var dispatch = new ThreadDispatch(this, resources);
            try
            {
                dispatch.Record(BeginBatchedGuestCommands());
                return dispatch;
            }
            catch
            {
                dispatch.Dispose();
                throw;
            }
        }

        // The pass counts for the dispatch from its preparation on, so it may be submitted before the dispatch. Abandoning the dispatch takes the
        // record back: the pass must leave its shader data untouched.
        private sealed class BatchDispatch(RecordingHost host, BufferBinding command) : IThreadDispatch
        {
            private readonly long _generation = host.CurrentRecording().Generation;
            private bool _recorded;

            public void Dispatch()
            {
                _recorded = true;
                host.DispatchIndirect(command);
            }

            public void Dispose()
            {
                if (!_recorded && _generation == host.CurrentRecording().Generation) host.PublishBatch(-1);
            }
        }

        private static BufferBinding DispatchArgumentBinding(IIndirectDispatchArguments arguments) =>
            arguments is FetchedDispatchArguments fetched ? fetched.Upload() : ((PreparedDispatchArguments)arguments).Use();

        private sealed class FetchedDispatchArguments(RecordingHost host, byte[] bytes) : IIndirectDispatchArguments
        {
            public byte[] Bytes => bytes;

            public BufferBinding Upload() => host.UploadTransient(bytes, (uint)Math.Max(4UL, host._presenter._minStorageBufferOffsetAlignment));
            public void Rebind() { }
            public void Dispose() { }
        }

        // A render worker's arguments: GuardIndirectDispatch acquires them from the slice's buffer snapshot.
        private sealed class SliceDispatchArguments(ulong address) : IIndirectDispatchArguments
        {
            public ulong Address => address;

            public void Rebind()
            {
            }

            public void Dispose()
            {
            }
        }

        private sealed class PreparedDispatchArguments : IIndirectDispatchArguments
        {
            private readonly RecordingHost _owner;
            private readonly ulong _address;
            private RetainedMeshInput? _input;
            private bool _used;
            private bool _disposed;

            public PreparedDispatchArguments(RecordingHost owner, ulong address)
            {
                _owner = owner;
                _address = address;
                _ = owner._bufferCache.FindBuffer(address, 3u * sizeof(uint));
            }

            public void Rebind()
            {
                if (_used || _disposed) throw SubmissionScheduler.Fatal("Indirect arguments cannot be rebound after GPU use or disposal.");
                var replacement = _owner.RetainMeshInput(_address, 3u * sizeof(uint));
                var previous = _input;
                _input = replacement;
                previous?.Dispose();
            }

            public ulong Address => _address;
            public GpuBuffer? Source => _input?.Buffer;

            public BufferBinding Use()
            {
                var input = _input ?? throw SubmissionScheduler.Fatal("Indirect arguments were already released.");
                _used = true;
                return input.Binding;
            }

            public void Dispose()
            {
                _disposed = true;
                var input = Interlocked.Exchange(ref _input, null);
                if (input is null) return;
                if (_used) _owner._scheduler.QueueCompletionAction(input.Dispose);
                else input.Dispose();
            }
        }

        private sealed class ThreadDispatch(RecordingHost owner, DispatchThreadsPipeline.PreparedDispatch resources) : IThreadDispatch
        {
            private DispatchThreadsPipeline.PreparedDispatch? _resources = resources;
            private bool _recorded;

            public void Record(Silk.NET.Vulkan.CommandBuffer command)
            {
                _recorded = true;
                _resources!.Record(command);
            }

            public void Dispatch()
            {
                var resources = _resources ?? throw SubmissionScheduler.Fatal("The converted dispatch was already released.");
                owner.DispatchIndirect(new BufferBinding(resources.GroupsBuffer.Handle, 0));
                Dispose();
            }

            public void Dispose()
            {
                var resources = Interlocked.Exchange(ref _resources, null);
                if (resources is null) return;
                // A later consumer may be in a different submission from the conversion.
                // Cancellation also waits for a recorded conversion before returning its pool lease.
                if (_recorded) owner._scheduler.QueueCompletionAction(resources.Dispose);
                else resources.Dispose();
            }
        }
    }
}
