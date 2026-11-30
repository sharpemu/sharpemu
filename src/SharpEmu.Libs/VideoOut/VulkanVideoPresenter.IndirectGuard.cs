// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private static readonly object IndirectGuardInitGate = new();
        internal IndirectGuardPipeline? _indirectGuardPipeline;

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

                var created = new IndirectGuardPipeline(_deviceInfo, _scheduler, _pushDescriptorApi, IndirectArgumentGuard.LogEnabled);
                Volatile.Write(ref _indirectGuardPipeline, created);
                return created;
            }
        }

        internal void DrainIndirectGuardLog()
        {
            var pipeline = Volatile.Read(ref _indirectGuardPipeline);
            if (pipeline is { LogEnabled: true })
            {
                pipeline.DrainLog();
            }
        }
    }

    private sealed partial class RecordingHost
    {
        public bool GuardsIndirectArguments =>
            IndirectArgumentGuard.Enabled && _presenter._pushDescriptorApi is not null;

        public BufferBinding GuardIndirectDispatch(
            IIndirectDispatchArguments? arguments, ulong argumentsAddress,
            ReadOnlySpan<int> physicalAxisOfLogical, ulong shaderHash)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            if (physicalAxisOfLogical is not [0, 1, 2] && _worker)
            {
                throw Serial("permuted indirect dispatch");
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
            return _presenter.GetOrCreateIndirectGuardPipeline()
                .RecordDispatch(command, src, argumentsAddress, physicalAxisOfLogical, shaderHash);
        }

        public void DispatchIndirect(BufferBinding arguments)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            var command = BeginBatchedGuestCommands();
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _vk.CmdDispatchIndirect(command, new VkBuffer(arguments.Handle), arguments.Offset);
            }

            CountDraw();
            NoteShaderMayWriteMappedMemory();
        }

        public BufferBinding GuardIndirectIndexedDraw(
            BufferBinding arguments, ulong argumentsAddress, uint boundIndexRange,
            ReadOnlySpan<uint> offsets, ulong shaderHash)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            EndRendering();
            var command = BeginBatchedGuestCommands();
            return _presenter.GetOrCreateIndirectGuardPipeline()
                .RecordDrawIndexed(command, arguments, argumentsAddress, boundIndexRange, offsets, shaderHash);
        }

        public BufferBinding GuardIndirectDraw(
            BufferBinding arguments, ulong argumentsAddress, ulong shaderHash)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            EndRendering();
            var command = BeginBatchedGuestCommands();
            return _presenter.GetOrCreateIndirectGuardPipeline()
                .RecordDrawAuto(command, arguments, argumentsAddress, shaderHash);
        }
    }
}
