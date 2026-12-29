// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;

namespace SharpEmu.Libs.Gpu.Pipelines;

// Color exports reach the targets in order: the Nth export that SPI_SHADER_COL_FORMAT gives a
// format goes to the Nth target that CB_SHADER_MASK enables. Compilers drop MRTs a pixel program
// does not write, so the export number and the target slot can differ. Unreal's base pass, for
// example, exports MRT0 and MRT1 to targets 0 and 4 with CB_SHADER_MASK=0x000F000F.
internal static class PixelExportRouting
{
    private const int TargetCount = 8;

    public static bool IsSlotExported(ContextRegisters context, uint slot, uint exportMasks, out int exportTarget)
    {
        exportTarget = slot == 0 && context.BlendControls[0].UsesSecondarySource && (context.ColorTargets[0].Info & (1u << 16)) == 0
            ? 0 : ExportForSlot(context.ShaderInterface, slot);
        return exportTarget >= 0 && ((exportMasks >> (exportTarget * 4)) & 0xF) != 0;
    }

    // The export that feeds the slot, or -1 when no export reaches it. When the registers do not
    // pair up, each export goes to the slot of the same number.
    public static int ExportForSlot(ShaderInterfaceRegisters registers, uint slot)
    {
        if (slot >= TargetCount)
        {
            return -1;
        }

        var modes = registers.TargetOutputModes;
        var colors = registers.ColorShaderMask;
        var exports = 0u;
        var slots = 0u;
        for (var index = 0; index < TargetCount; index++)
        {
            if (index < modes.Length && (modes[index] & 0xF) != 0) exports |= 1u << index;
            if (((colors >> (index * 4)) & 0xFu) != 0) slots |= 1u << index;
        }

        if (exports == 0 || BitOperations.PopCount(exports) != BitOperations.PopCount(slots))
        {
            return (int)slot;
        }

        if ((slots & (1u << (int)slot)) == 0)
        {
            return -1;
        }

        // The export of the same rank as the slot.
        for (var below = slots & ((1u << (int)slot) - 1); below != 0; below &= below - 1) exports &= exports - 1;
        return BitOperations.TrailingZeroCount(exports);
    }
}
