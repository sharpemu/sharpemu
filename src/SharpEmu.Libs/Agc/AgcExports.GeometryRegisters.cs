// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.Agc;

public static partial class AgcExports
{
    internal static Gpu.GpuCommands.Registers.ContextRegisters? GetGraphicsContextForTests(CpuContext context)
    {
        if (!_submittedGpuStates.TryGetValue(context.Memory, out var gpuState))
        {
            return null;
        }

        lock (gpuState.Gate)
        {
            return gpuState.Graphics.TypedRegisters?.Context.Copy();
        }
    }

    internal static bool TryGetGraphicsCompositeDepthSizeForTests(
        CpuContext ctx,
        out uint sizeXy)
    {
        sizeXy = 0;
        if (!_submittedGpuStates.TryGetValue(ctx.Memory, out var gpuState))
        {
            return false;
        }

        lock (gpuState.Gate)
        {
            if (gpuState.Graphics.TypedRegisters?.CompositeDepthSizeXy is not { } value)
            {
                return false;
            }

            sizeXy = value;
            return true;
        }
    }

    // Test access to the shader words used by compilation.
    internal static bool TryGetGraphicsShRegisterForTests(
        CpuContext ctx,
        uint registerOffset,
        out uint value)
    {
        value = 0;
        if (!_submittedGpuStates.TryGetValue(ctx.Memory, out var gpuState))
        {
            return false;
        }

        lock (gpuState.Gate)
        {
            return gpuState.Graphics.ShRegisters.TryGetValue(registerOffset, out value);
        }
    }
}
