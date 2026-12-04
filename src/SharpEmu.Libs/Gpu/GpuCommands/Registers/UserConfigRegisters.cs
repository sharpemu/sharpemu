// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.GpuCommands.Registers;

public struct GeometryEngineControlRegisters
{
    public ushort PrimitiveGroupSize;
    public ushort VertexGroupSize;
}

public struct GeometryEngineUserVectorEnableRegisters
{
    public bool VectorRegister1;
    public bool VectorRegister2;
    public bool VectorRegister3;
}

public struct OrderedAppendCounter
{
    public uint Counter;
    public uint Address;

    public readonly uint SpaceAvailable => Counter;

    public readonly uint AddressBytes => Address & 0xFFFFu;

    public readonly uint CrawlerType => (Address >> 16) & 0x3u;

    public readonly uint CrawlerId => (Address >> 20) & 0xFu;

    public readonly bool IsCounterEnabled => (Address & 0x8000_0000u) != 0;

    public readonly bool IsAllocationCrawlerDisabled => (Address & 0x4000_0000u) != 0;
}

// The control register selects the counter the next counter and address writes land in.
public sealed class OrderedAppendRegisters
{
    public const int CounterCount = 8;

    public uint Control;
    public OrderedAppendCounter[] Counters;

    public OrderedAppendRegisters() => Counters = new OrderedAppendCounter[CounterCount];

    private OrderedAppendRegisters(OrderedAppendRegisters source)
    {
        Control = source.Control;
        var counters = source.Counters;
        Counters = new OrderedAppendCounter[counters.Length];
        counters.AsSpan().CopyTo(Counters);
    }

    public uint Index => Control & (CounterCount - 1u);

    public OrderedAppendRegisters Copy() => new(this);
}

// The user-config bank: primitive assembly and the ordered-append counters.
public sealed class UserConfigRegisters
{
    public uint ThreadTraceUserData2 { get; set; }
    public uint ThreadTraceUserData3 { get; set; }
    public uint PrimitiveType;
    public uint IndexOffset;
    public uint ObjectId;
    public uint PrimitiveResetControl;
    public GeometryEngineControlRegisters GeometryEngineControl;
    public GeometryEngineUserVectorEnableRegisters GeometryEngineUserVectorEnable;
    public OrderedAppendRegisters OrderedAppend;

    public UserConfigRegisters() => OrderedAppend = new();

    private UserConfigRegisters(UserConfigRegisters source)
    {
        ThreadTraceUserData2 = source.ThreadTraceUserData2;
        ThreadTraceUserData3 = source.ThreadTraceUserData3;
        PrimitiveType = source.PrimitiveType;
        IndexOffset = source.IndexOffset;
        ObjectId = source.ObjectId;
        PrimitiveResetControl = source.PrimitiveResetControl;
        GeometryEngineControl = source.GeometryEngineControl;
        GeometryEngineUserVectorEnable = source.GeometryEngineUserVectorEnable;
        OrderedAppend = source.OrderedAppend.Copy();
    }

    public UserConfigRegisters Copy() => new(this);
}
