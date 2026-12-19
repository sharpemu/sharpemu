// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.VideoOut;

// Rebuild only the stage tables. The original descriptor set remains valid because all
// images, samplers and fixed bindings are unchanged. Buffer obtains still enter the worker journal.
internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class RecordingHost
    {
        bool IRenderHost.TryReplayDrawTables(in PipelineHandle pipeline, in ShaderStageResources vertex, in ShaderStageResources pixel,
            bool pixelActive, bool vertexTable, bool pixelTable)
        {
            if (!_worker || !DrawReplayHostReady(in pipeline) || !_replayHasPush ||
                (vertexTable && !RebuildsTable(in vertex, _replayVertexLayout)) || (pixelTable && !RebuildsTable(in pixel, _replayPixelLayout)))
            {
                return false;
            }

            var push = stackalloc uint[(int)PushData.DwordCount];
            var data = new Span<uint>(push, (int)PushData.DwordCount);
            _replayPushData.CopyTo(data);
            PreparedStageBindings? vertexStage = null, pixelStage = null;
            try
            {
                if (vertexTable) FindBuffers(vertexStage = RentStage(vertex, vertex.Program!));
                if (pixelTable) FindBuffers(pixelStage = RentStage(pixel, pixel.Program!));
                if (_preparationBoundUnreadableBuffer)
                {
                    return false;
                }

                if (vertexStage is not null) WriteStageTable(vertexStage, data);
                if (pixelStage is not null) WriteStageTable(pixelStage, data);
            }
            finally
            {
                if (vertexStage is not null) ReturnStageScratch(vertexStage);
                if (pixelStage is not null) ReturnStageScratch(pixelStage);
            }

            if (!PatchReplayUserData(data, _replayVertexLayout, _replayVertexBase, vertex.Resources.UserData) ||
                !PatchReplayUserData(data, _replayPixelLayout, _replayPixelBase, pixelActive ? pixel.Resources.UserData : ReadOnlySpan<uint>.Empty))
            {
                return ReplayHostMiss(8);
            }

            PushConstantsShadowed(BeginBatchedGuestStateCommands(), _replayLayout, _replayPushStages, push);
            return true;
        }

        // The stage runs the sealed program's own layout, whose buffers and flattened table live in a table block found through
        // push data.
        private static bool RebuildsTable(in ShaderStageResources stage, BindingLayout? sealedLayout) =>
            stage.Program?.Bindings is { UsesTableBlock: true, UsesPushData: true } layout && ReferenceEquals(layout, sealedLayout);

        // The stage's block, built and uploaded by WriteTableBlock, and the shader data fields that follow its buffers (block address,
        // strides, formats), written over the stage's part of the push data; the rest of that part is the sealed draw's.
        private void WriteStageTable(PreparedStageBindings prepared, Span<uint> push)
        {
            var layout = prepared.Layout;
            var count = (int)layout.ShaderDataDwordCount;
            var part = push.Slice((int)layout.PushDataStartDword, count);
            var shaderData = Scratch.ShaderData.Rent(count);
            try
            {
                part.CopyTo(shaderData);
                _holdingStorage = false;
                WriteTableBlock(prepared, shaderData);
                WriteBufferStrides(prepared, shaderData);
                layout.WriteBufferFormats(shaderData, prepared.Resources.Info.Buffers, prepared.Stage.Resources.Buffers);
                shaderData.AsSpan().CopyTo(part);
            }
            finally
            {
                Scratch.ShaderData.Return(shaderData);
            }
        }
    }
}
