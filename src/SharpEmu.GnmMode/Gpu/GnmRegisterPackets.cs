// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.GnmMode.Shaders;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;

namespace SharpEmu.GnmMode.Gpu;

internal sealed class GnmRegisterPackets : ITranslatedRegisterPackets
{
    [Flags]
    private enum ContextRule : byte
    {
        Translated = 0,
        Repeatable = 1,
        Direct = 2,
    }

    private const uint NopOverrunWindow = 0x400;
    private const uint StageUserScalars = 16;
    private const uint ProgramRegisters = 4;
    private const uint VertexResource1 = ProgramRegisters + 2;
    private const uint VertexResource2 = ProgramRegisters + 3;
    private static readonly ContextRule[] ContextRules = CreateContextRules();
    private static readonly uint[] ProgramTargets =
    [
        ShaderRegisterOffset.SpiShaderPgmLoPs, ShaderRegisterOffset.SpiShaderPgmLoPs + 1,
        ShaderRegisterOffset.SpiShaderPgmLoPs + 2, ShaderRegisterOffset.SpiShaderPgmLoPs + 3,
        ShaderRegisterOffset.SpiShaderPgmLoEs, ShaderRegisterOffset.SpiShaderPgmHiEs,
        ShaderRegisterOffset.SpiShaderPgmRsrc1Gs, ShaderRegisterOffset.SpiShaderPgmRsrc2Gs,
    ];

    private readonly uint[] _context = new uint[RegisterBankLayout.ContextRegisterCount];
    private readonly int[] _contextGenerations = new int[RegisterBankLayout.ContextRegisterCount];
    private readonly uint[] _programs = new uint[2 * ProgramRegisters];
    private readonly int[] _programGenerations = new int[2 * ProgramRegisters];

    internal readonly GnmCommandPackets.TargetExtents Extents = new();
    internal readonly GnmCommandPackets.StageResources Stages = new();
    internal readonly GnmDepthTargets.GuestPlanes DepthPlanes = new();

    internal static GnmRegisterPackets Of(GpuCommandInterpreter interpreter)
    {
        if (interpreter.TranslatedPackets is GnmRegisterPackets packets) return packets;
        packets = new GnmRegisterPackets();
        interpreter.TranslatedPackets = packets;
        interpreter.CompletionLabelsRequireGpu = true;
        return packets;
    }

    public bool DropsOverrun(uint header, uint remaining, ulong packetAddress) =>
        remaining < NopOverrunWindow && GnmCommandPackets.DropsOverrunningNop(header, remaining, packetAddress);

    public uint TryRun(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var normalized = packet with { Header = packet.Header & ~3u };
        switch (packet.Opcode)
        {
            case PacketOpcode.SetContextRegister:
                return TryRunContext(interpreter, in normalized, payload);
            case PacketOpcode.SetShaderRegister:
                return TryRunShader(interpreter, in normalized, payload);
            case PacketOpcode.Nop:
                return IsInert(in packet, payload) ? interpreter.NopPacket(in normalized, payload) + 1 : 0;
            case PacketOpcode.DmaData:
                return GnmCommandPackets.OnlyWarmsCache(in packet, payload) ? packet.Length : 0;
            case PacketOpcode.NumInstances:
                return interpreter.SetInstanceCountPacket(in normalized, payload) + 1;
            case PacketOpcode.IndexType:
                return interpreter.IndexTypePacket(in normalized, payload) + 1;
            case PacketOpcode.IndexBase:
                return interpreter.IndexBasePacket(in normalized, payload) + 1;
            case PacketOpcode.IndexBufferSize:
                return interpreter.IndexBufferSizePacket(in normalized, payload) + 1;
            case PacketOpcode.SetUserConfigRegister:
                return interpreter.SetUserConfigRegisterPacket(in normalized, payload) + 1;
            default:
                return 0;
        }
    }

    internal uint TryRunContext(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var offset = RegisterBankLayout.Normalize(payload[0]);
        var values = payload[1..];
        if (values.IsEmpty || offset >= RegisterBankLayout.ContextRegisterCount ||
            (uint)values.Length > RegisterBankLayout.ContextRegisterCount - offset)
            return 0;

        var generation = interpreter.TypedRegisters.ContextGeneration;
        var rules = RegisterBanks.SkipsRepeatedValues ? ContextRule.Repeatable | ContextRule.Direct : ContextRule.Direct;
        for (var index = 0; index < values.Length; index++)
        {
            var register = (int)offset + index;
            rules &= ContextRules[register];
            if (_context[register] != values[index] || _contextGenerations[register] != generation)
                rules &= ~ContextRule.Repeatable;
        }

        if ((rules & ContextRule.Repeatable) != 0)
            return packet.Length;
        if ((rules & ContextRule.Direct) != 0 && !GnmCommandPackets.WritesAllSampleLocations(offset, values.Length))
        {
            Remember(interpreter, offset, values);
            return interpreter.SetContextRegisterPacket(in packet, payload) + 1;
        }

        return values.Length == 1 && offset is ContextRegisterOffset.DbDepthControl or ContextRegisterOffset.DbRenderControl &&
            GnmDepthTargets.TryWriteControl(interpreter, in packet, DepthPlanes, offset, values[0]) ? packet.Length : 0;
    }

    internal void Remember(GpuCommandInterpreter interpreter, uint offset, ReadOnlySpan<uint> values)
    {
        values.CopyTo(_context.AsSpan((int)offset));
        _contextGenerations.AsSpan((int)offset, values.Length).Fill(interpreter.TypedRegisters.ContextGeneration);
    }

    internal uint TryRunShader(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var offset = payload[0] & 0xFFFF;
        var count = (uint)payload.Length - 1;
        if (count == 0)
            return 0;
        if (Holds(ShaderRegisterOffset.SpiShaderUserDataPs0, StageUserScalars, offset, count) ||
            Holds(ShaderRegisterOffset.ComputeUserData0, StageUserScalars, offset, count))
            return interpreter.WriteShaderRegisters(in packet, offset, payload) + 1;
        if (Holds(ShaderRegisterOffset.SpiShaderUserDataVs0, StageUserScalars, offset, count))
            return interpreter.WriteShaderRegisters(in packet,
                offset - ShaderRegisterOffset.SpiShaderUserDataVs0 + ShaderRegisterOffset.SpiShaderUserDataGs0, payload) + 1;
        if (!TryGetProgramSlot(offset, out var slot) || !TryGetProgramSlot(offset + count - 1, out var last) || last != slot + count - 1)
            return 0;

        var values = payload[1..];
        var single = packet with { Header = PacketHeader.Make(3, PacketOpcode.SetShaderRegister) };
        Span<uint> field = stackalloc uint[2];
        for (var index = 0; index < values.Length; index++)
        {
            if (!RememberProgram(interpreter, slot + (uint)index, values[index]) && RegisterBanks.SkipsRepeatedValues)
                continue;
            field[0] = ProgramTargets[slot + index];
            field[1] = values[index];
            _ = interpreter.SetShaderRegisterPacket(in single, field);
        }

        var program = interpreter.TypedRegisters.Shader.Vertex.ExportAddress;
        if (slot <= VertexResource1 && last >= VertexResource1)
            GcnStageResources.ObserveResource1(program, values[(int)(VertexResource1 - slot)]);
        if (slot <= VertexResource2 && last >= VertexResource2)
            GcnStageResources.ObserveResource2(program, values[(int)(VertexResource2 - slot)]);
        return packet.Length;
    }

    internal static bool TryGetProgramSlot(uint offset, out uint slot)
    {
        slot = offset - ShaderRegisterOffset.SpiShaderPgmLoPs;
        if (slot < ProgramRegisters)
            return true;
        slot = offset - ShaderRegisterOffset.SpiShaderPgmLoVs;
        if (slot >= ProgramRegisters)
            return false;
        slot += ProgramRegisters;
        return true;
    }

    internal bool RememberProgram(GpuCommandInterpreter interpreter, uint slot, uint value)
    {
        var generation = interpreter.TypedRegisters.ContextGeneration;
        if (_programs[slot] == value && _programGenerations[slot] == generation)
            return false;
        _programs[slot] = value;
        _programGenerations[slot] = generation;
        return true;
    }

    private bool IsInert(in PacketContext packet, ReadOnlySpan<uint> payload) =>
        GpuCommandInterpreter.IsInertNop(packet.CustomCode, packet.Length, payload) &&
        payload[0] is not (GnmConstantEngine.BeginMarker or GnmConstantEngine.EndMarker) &&
        packet.PacketAddress != Extents.ColorHintAddress && packet.PacketAddress != Extents.DepthHintAddress;

    private static bool Holds(uint first, uint capacity, uint offset, uint count) =>
        offset - first < capacity && count <= capacity - (offset - first);

    private static ContextRule[] CreateContextRules()
    {
        var rules = new ContextRule[RegisterBankLayout.ContextRegisterCount];
        for (var offset = 0u; offset < rules.Length; offset++)
        {
            rules[offset] = GnmCommandPackets.TranslatesRepeatably(offset) ? ContextRule.Repeatable
                : GnmCommandPackets.IsTranslated(offset) || GnmDepthTargets.Touches(offset, 1) || GnmDepthTargets.Places(offset, 1) ||
                    RegisterWriteTable.Context[offset] is null && RegisterWriteTable.ContextIndirect[offset] is null ? ContextRule.Translated
                : ContextRule.Repeatable | ContextRule.Direct;
        }

        return rules;
    }
}
