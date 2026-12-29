// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;

namespace SharpEmu.Libs.Gpu.Rendering;

public sealed partial class RenderExecutor
{
    internal const ulong IndexedIndirectArgumentsSize = 20;
    internal const ulong AutoIndirectArgumentsSize = 16;

    private bool DrawWritesMemory(ShaderStageResources stage) =>
        stage.Program is { } program &&
        (UsesNonBufferMemory(program) || HasBufferWrites(stage));

    private static bool UsesNonBufferMemory(ShaderProgramInfo program) =>
        program.UsesDeviceAddresses || WritesStorageImage(program);

    private static bool StoresToNonBufferMemory(ShaderProgramInfo program) =>
        program.WritesDeviceAddresses || program.IsLinked || program.CallRecordCallees.Count != 0 || WritesStorageImage(program);

    private bool HasBufferWrites(ShaderStageResources stage)
    {
        var program = stage.Program ?? throw _host.Fatal("A shader stage has no program.");
        var descriptors = stage.Resources.Buffers;
        if (descriptors.Length != program.Buffers.Length)
        {
            throw _host.Fatal($"The buffer descriptor count does not match the program: descriptors={descriptors.Length} program={program.Buffers.Length}.");
        }

        for (var i = 0; i < program.Buffers.Length; i++)
        {
            if (!program.Buffers[i].Written)
            {
                continue;
            }

            if (descriptors[i].Length < 4)
            {
                throw _host.Fatal($"A written buffer descriptor is too short: index={i} words={descriptors[i].Length}.");
            }

            var descriptor = BufferDescriptorWords.From(descriptors[i]);
            var footprint = descriptor.Footprint() ?? throw _host.Fatal(
                $"The written buffer footprint overflows: index={i} stride={descriptor.Stride} records={descriptor.RecordCount}.");
            if (descriptor.Address != 0 && footprint != 0)
            {
                return true;
            }
        }

        return false;
    }
}
