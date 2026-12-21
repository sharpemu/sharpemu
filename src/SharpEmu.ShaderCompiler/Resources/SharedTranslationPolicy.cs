// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Resources;

public static class SharedTranslationPolicy
{
    public const int LargeProgramInstructions = 4000;

    public static bool Enabled { get; } = Environment.GetEnvironmentVariable("SHARPEMU_SHARED_TRANSLATION") != "0";

    internal static bool Prefers(Gen5ShaderProgram program, ShaderStage stage) =>
        Enabled && stage == ShaderStage.Compute && program.Instructions.Count >= LargeProgramInstructions &&
        !Gen5ShaderCallLinker.IsLinked(program);

    internal static void AssignFormatSlots(ShaderResourceInfo info)
    {
        var slot = 0;
        foreach (var buffer in info.Buffers)
        {
            if (buffer is { Formatted: true, Written: true, FormatLoadComponents: 0 }) buffer.FormatSlot = slot++;
        }
    }
}
