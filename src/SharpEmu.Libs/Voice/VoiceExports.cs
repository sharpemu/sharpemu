// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Voice;

public static class VoiceExports
{
    private const int ErrorLibVoiceNotInit = unchecked((int)0x804E0801);
    private const int ErrorLibVoiceInitialized = unchecked((int)0x804E0802);
    private const int ErrorPortInvalid = unchecked((int)0x804E0804);
    private const int ErrorArgumentInvalid = unchecked((int)0x804E0805);
    private const int ErrorContainerInvalid = unchecked((int)0x804E0806);
    private const int ErrorTopology = unchecked((int)0x804E0807);
    private const int ErrorResourceInsufficient = unchecked((int)0x804E0808);
    private const int ErrorServiceDetached = unchecked((int)0x804E080A);
    private const int ErrorServiceAttached = unchecked((int)0x804E080B);

    private const uint MemoryContainerSize = 0x40000;
    private const uint FirstPortId = 1;
    private const uint InvalidPortId = 0xFF;
    private const int PortParamSize = 0x18;
    private const int StartParamReadSize = 0x0C;
    private const int PortInfoNumByteOffset = 0x10;
    private const int PortInfoTailSize = 0x0C;
    private const int PcmShortLittleEndian = 0;
    private const int SamplingRate16000 = 16000;
    private const int PortStateReady = 1;

    internal const uint VoiceBufferBytes = 2040;
    internal const uint PcmFrameBytes = 512;

    internal enum PortType
    {
        InDevice = 0,
        InPcmAudio = 1,
        InVoice = 2,
        OutPcmAudio = 3,
        OutVoice = 4,
        OutDevice = 5,
    }

    private sealed record Port(PortType Type, uint Bitrate, uint PcmBufferSize);

    private static readonly Lock Gate = new();
    private static readonly Dictionary<uint, Port> Ports = new();
    private static readonly HashSet<(uint Input, uint Output)> Edges = new();
    private static bool _initialized;
    private static bool _started;
    private static bool _reportedNoInput;

    [SysAbiExport(Nid = "9TrhuGzberQ", ExportName = "sceVoiceInit",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVoice")]
    public static int VoiceInit(CpuContext ctx)
    {
        if (ctx[CpuRegister.Rdi] == 0)
        {
            return ctx.SetReturn(ErrorArgumentInvalid);
        }

        lock (Gate)
        {
            if (_initialized)
            {
                return ctx.SetReturn(ErrorLibVoiceInitialized);
            }

            _initialized = true;
            _started = false;
            Ports.Clear();
            Edges.Clear();
        }

        return ctx.SetReturn(0);
    }

    [SysAbiExport(Nid = "Oo0S5PH7FIQ", ExportName = "sceVoiceEnd",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVoice")]
    public static int VoiceEnd(CpuContext ctx)
    {
        lock (Gate)
        {
            if (!_initialized)
            {
                return ctx.SetReturn(ErrorLibVoiceNotInit);
            }

            _initialized = false;
            _started = false;
            Ports.Clear();
            Edges.Clear();
        }

        return ctx.SetReturn(0);
    }

    [SysAbiExport(Nid = "clyKUyi3RYU", ExportName = "sceVoiceSetThreadsParams",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVoice")]
    public static int VoiceSetThreadsParams(CpuContext ctx)
    {
        lock (Gate)
        {
            if (!_initialized)
            {
                return ctx.SetReturn(ErrorLibVoiceNotInit);
            }

            if (ctx[CpuRegister.Rdi] == 0)
            {
                return ctx.SetReturn(ErrorArgumentInvalid);
            }

            return ctx.SetReturn(_started ? ErrorServiceAttached : 0);
        }
    }

    [SysAbiExport(Nid = "54phPH2LZls", ExportName = "sceVoiceStart",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVoice")]
    public static int VoiceStart(CpuContext ctx)
    {
        lock (Gate)
        {
            if (!_initialized)
            {
                return ctx.SetReturn(ErrorLibVoiceNotInit);
            }

            var paramAddress = ctx[CpuRegister.Rdi];
            Span<byte> param = stackalloc byte[StartParamReadSize];
            if (paramAddress == 0 || !ctx.Memory.TryRead(paramAddress, param))
            {
                return ctx.SetReturn(ErrorArgumentInvalid);
            }

            var container = BinaryPrimitives.ReadUInt64LittleEndian(param);
            var memSize = BinaryPrimitives.ReadUInt32LittleEndian(param[8..]);
            if (container == 0 || memSize < MemoryContainerSize)
            {
                return ctx.SetReturn(ErrorContainerInvalid);
            }

            _started = true;
            if (!_reportedNoInput)
            {
                _reportedNoInput = true;
                Console.Error.WriteLine(
                    "[VOICE][INFO] Voice service started without a host voice chat device: " +
                    "output ports report no captured data and written voice is not played.");
            }
        }

        return ctx.SetReturn(0);
    }

    [SysAbiExport(Nid = "Ao2YNSA7-Qo", ExportName = "sceVoiceStop",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVoice")]
    public static int VoiceStop(CpuContext ctx)
    {
        lock (Gate)
        {
            if (!_initialized)
            {
                return ctx.SetReturn(ErrorLibVoiceNotInit);
            }

            _started = false;
        }

        return ctx.SetReturn(0);
    }

    [SysAbiExport(Nid = "nXpje5yNpaE", ExportName = "sceVoiceCreatePort",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVoice")]
    public static int VoiceCreatePort(CpuContext ctx)
    {
        var portIdAddress = ctx[CpuRegister.Rdi];
        var paramAddress = ctx[CpuRegister.Rsi];
        lock (Gate)
        {
            if (!_initialized)
            {
                return ctx.SetReturn(ErrorLibVoiceNotInit);
            }

            Span<byte> param = stackalloc byte[PortParamSize];
            if (portIdAddress == 0 || paramAddress == 0 || !ctx.Memory.TryRead(paramAddress, param) ||
                !TryParsePort(param, out var port))
            {
                return ctx.SetReturn(ErrorArgumentInvalid);
            }

            var portId = FirstPortId;
            while (portId < InvalidPortId && Ports.ContainsKey(portId))
            {
                portId++;
            }

            if (portId == InvalidPortId)
            {
                return ctx.SetReturn(ErrorResourceInsufficient);
            }

            if (!ctx.TryWriteUInt32(portIdAddress, portId))
            {
                return ctx.SetReturn(ErrorArgumentInvalid);
            }

            Ports.Add(portId, port);
        }

        return ctx.SetReturn(0);
    }

    [SysAbiExport(Nid = "b7kJI+nx2hg", ExportName = "sceVoiceDeletePort",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVoice")]
    public static int VoiceDeletePort(CpuContext ctx)
    {
        var portId = (uint)ctx[CpuRegister.Rdi];
        lock (Gate)
        {
            if (!_initialized)
            {
                return ctx.SetReturn(ErrorLibVoiceNotInit);
            }

            if (!Ports.Remove(portId))
            {
                return ctx.SetReturn(ErrorPortInvalid);
            }

            Edges.RemoveWhere(edge => edge.Input == portId || edge.Output == portId);
        }

        return ctx.SetReturn(0);
    }

    [SysAbiExport(Nid = "oV9GAdJ23Gw", ExportName = "sceVoiceConnectIPortToOPort",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVoice")]
    public static int VoiceConnectIPortToOPort(CpuContext ctx)
    {
        var input = (uint)ctx[CpuRegister.Rdi];
        var output = (uint)ctx[CpuRegister.Rsi];
        lock (Gate)
        {
            var result = ValidateEdge(input, output);
            if (result == 0)
            {
                Edges.Add((input, output));
            }

            return ctx.SetReturn(result);
        }
    }

    [SysAbiExport(Nid = "ajVj3QG2um4", ExportName = "sceVoiceDisconnectIPortFromOPort",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVoice")]
    public static int VoiceDisconnectIPortFromOPort(CpuContext ctx)
    {
        var input = (uint)ctx[CpuRegister.Rdi];
        var output = (uint)ctx[CpuRegister.Rsi];
        lock (Gate)
        {
            var result = ValidateEdge(input, output);
            if (result == 0 && !Edges.Remove((input, output)))
            {
                result = ErrorTopology;
            }

            return ctx.SetReturn(result);
        }
    }

    [SysAbiExport(Nid = "CrLqDwWLoXM", ExportName = "sceVoiceGetPortInfo",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVoice")]
    public static int VoiceGetPortInfo(CpuContext ctx)
    {
        var portId = (uint)ctx[CpuRegister.Rdi];
        var infoAddress = ctx[CpuRegister.Rsi];
        Port? port;
        lock (Gate)
        {
            if (!_initialized)
            {
                return ctx.SetReturn(ErrorLibVoiceNotInit);
            }

            if (infoAddress == 0)
            {
                return ctx.SetReturn(ErrorArgumentInvalid);
            }

            if (!Ports.TryGetValue(portId, out port))
            {
                return ctx.SetReturn(ErrorPortInvalid);
            }

            if (!_started)
            {
                return ctx.SetReturn(ErrorServiceDetached);
            }
        }

        Span<byte> head = stackalloc byte[sizeof(int) * 2];
        BinaryPrimitives.WriteInt32LittleEndian(head, (int)port.Type);
        BinaryPrimitives.WriteInt32LittleEndian(head[sizeof(int)..], PortStateReady);
        Span<byte> tail = stackalloc byte[PortInfoTailSize];
        BinaryPrimitives.WriteUInt32LittleEndian(tail, AvailableBytes(port));
        BinaryPrimitives.WriteUInt32LittleEndian(tail[4..], FrameBytes(port));
        return ctx.Memory.TryWrite(infoAddress, head) &&
            ctx.Memory.TryWrite(infoAddress + PortInfoNumByteOffset, tail)
                ? ctx.SetReturn(0)
                : ctx.SetReturn(ErrorArgumentInvalid);
    }

    [SysAbiExport(Nid = "cJLufzou6bc", ExportName = "sceVoiceGetBitRate",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVoice")]
    public static int VoiceGetBitRate(CpuContext ctx)
    {
        var portId = (uint)ctx[CpuRegister.Rdi];
        var bitrateAddress = ctx[CpuRegister.Rsi];
        uint bitrate;
        lock (Gate)
        {
            if (!_initialized)
            {
                return ctx.SetReturn(ErrorLibVoiceNotInit);
            }

            if (bitrateAddress == 0)
            {
                return ctx.SetReturn(ErrorArgumentInvalid);
            }

            if (!Ports.TryGetValue(portId, out var port))
            {
                return ctx.SetReturn(ErrorPortInvalid);
            }

            if (port.Type is not (PortType.InVoice or PortType.OutVoice))
            {
                return ctx.SetReturn(ErrorTopology);
            }

            bitrate = port.Bitrate;
        }

        return ctx.TryWriteUInt32(bitrateAddress, bitrate)
            ? ctx.SetReturn(0)
            : ctx.SetReturn(ErrorArgumentInvalid);
    }

    internal static uint VoiceFrameBytes(uint bitrate) => bitrate switch
    {
        3850 or 4650 or 5700 or 7300 => (bitrate * 20 + 7999) / 8000,
        14400 or 16000 or 22533 => (bitrate * 15 + 7999) / 8000,
        _ => 0,
    };

    private static bool TryParsePort(ReadOnlySpan<byte> param, out Port port)
    {
        port = null!;
        var type = BinaryPrimitives.ReadInt32LittleEndian(param);
        var union = param[0x0C..];
        switch ((PortType)type)
        {
            case PortType.InVoice or PortType.OutVoice:
            {
                var bitrate = BinaryPrimitives.ReadUInt32LittleEndian(union);
                if (VoiceFrameBytes(bitrate) == 0)
                {
                    return false;
                }

                port = new Port((PortType)type, bitrate, 0);
                return true;
            }
            case PortType.InPcmAudio or PortType.OutPcmAudio:
            {
                var bufferSize = BinaryPrimitives.ReadUInt32LittleEndian(union);
                var dataType = BinaryPrimitives.ReadInt32LittleEndian(union[4..]);
                var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(union[8..]);
                if (bufferSize == 0 || dataType != PcmShortLittleEndian || sampleRate != SamplingRate16000)
                {
                    return false;
                }

                port = new Port((PortType)type, 0, bufferSize);
                return true;
            }
            case PortType.InDevice or PortType.OutDevice:
                port = new Port((PortType)type, 0, 0);
                return true;
            default:
                return false;
        }
    }

    private static int ValidateEdge(uint input, uint output)
    {
        if (!_initialized)
        {
            return ErrorLibVoiceNotInit;
        }

        if (!Ports.TryGetValue(input, out var inputPort) || !Ports.TryGetValue(output, out var outputPort))
        {
            return ErrorPortInvalid;
        }

        return inputPort.Type <= PortType.InVoice && outputPort.Type >= PortType.OutPcmAudio
            ? 0
            : ErrorTopology;
    }

    private static uint AvailableBytes(Port port) => port.Type switch
    {
        PortType.InVoice => VoiceBufferBytes,
        PortType.InPcmAudio => port.PcmBufferSize,
        _ => 0,
    };

    private static uint FrameBytes(Port port) => port.Type switch
    {
        PortType.InVoice or PortType.OutVoice => VoiceFrameBytes(port.Bitrate),
        _ => PcmFrameBytes,
    };
}
