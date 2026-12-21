// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;

namespace SharpEmu.Libs.Gpu.GpuCommands.Registers;

// The marker a preceding packet attaches to the next user scalar write.
public enum UserScalarKind : uint
{
    Unknown = 0,
    BufferResource = 1,
    Region = 2,
}

[InlineArray(UserScalarRegisters.Capacity)]
public struct UserScalarValues
{
    private uint _first;
}

[InlineArray(UserScalarRegisters.Capacity)]
public struct UserScalarKinds
{
    private UserScalarKind _first;
}

public sealed class UserScalarRegisters
{
    public const int Capacity = 32;

    public UserScalarValues Values;
    public UserScalarKinds Kinds;
    public uint Count;

    public UserScalarRegisters Copy() => new() { Values = Values, Kinds = Kinds, Count = Count };

    public ReadOnlySpan<uint> ValueSpan(int count) => ((ReadOnlySpan<uint>)Values)[..count];

    public ReadOnlySpan<UserScalarKind> KindSpan(int count) => ((ReadOnlySpan<UserScalarKind>)Kinds)[..count];

    public void Set(uint index, uint value, UserScalarKind kind)
    {
        Values[(int)index] = value;
        Kinds[(int)index] = kind;
        if (index + 1 > Count)
        {
            Count = index + 1;
        }
    }

    public void SetRange(uint first, ReadOnlySpan<uint> values, UserScalarKind kind)
    {
        values.CopyTo(((Span<uint>)Values)[(int)first..]);
        ((Span<UserScalarKind>)Kinds).Slice((int)first, values.Length).Fill(kind);
        var end = first + (uint)values.Length;
        if (!values.IsEmpty && end > Count)
        {
            Count = end;
        }
    }

    internal void CopyTo(UserScalarRegisters target)
    {
        target.Values = Values;
        target.Kinds = Kinds;
        target.Count = Count;
    }

    public void CopyFrom(UserScalarRegisters source, int count)
    {
        source.ValueSpan(count).CopyTo(Values);
        source.KindSpan(count).CopyTo(Kinds);
    }
}

public struct HullResource1
{
    public byte VectorRegisterCount;
    public byte Priority;
    public byte FloatMode;
    public bool Dx10Clamp;
    public bool DebugMode;
    public bool IeeeMode;
    public bool RequireForwardProgress;
    public bool ThreadgroupConfiguration;
    public byte LocalVectorComponentCount;
    public bool HalfPrecisionOverflow;

    public static HullResource1 Decode(uint value) => new()
    {
        VectorRegisterCount = (byte)RegisterField.Get(value, 0, 0x3F),
        Priority = (byte)RegisterField.Get(value, 10, 0x3),
        FloatMode = (byte)RegisterField.Get(value, 12, 0xFF),
        Dx10Clamp = RegisterField.Bit(value, 21),
        DebugMode = RegisterField.Bit(value, 22),
        IeeeMode = RegisterField.Bit(value, 23),
        RequireForwardProgress = RegisterField.Bit(value, 25),
        ThreadgroupConfiguration = RegisterField.Bit(value, 26),
        LocalVectorComponentCount = (byte)RegisterField.Get(value, 28, 0x3),
        HalfPrecisionOverflow = RegisterField.Bit(value, 30),
    };
}

public struct HullResource2
{
    public bool ScratchEnable;
    public byte UserScalarCount;
    public ushort LocalDataShareSize;
    public byte SharedVectorRegisters;

    public static HullResource2 Decode(uint value) => new()
    {
        ScratchEnable = RegisterField.Bit(value, 0),
        UserScalarCount = (byte)(RegisterField.Get(value, 1, 0x1F) + (RegisterField.Get(value, 27, 0x1) << 5)),
        LocalDataShareSize = (ushort)RegisterField.Get(value, 18, 0x1FF),
        SharedVectorRegisters = (byte)RegisterField.Get(value, 28, 0xF),
    };
}

public struct PixelResource1
{
    public byte VectorRegisterCount;
    public byte Priority;
    public byte FloatMode;
    public bool Dx10Clamp;
    public bool DebugMode;
    public bool IeeeMode;
    public bool ComputeUnitGroupDisable;
    public bool RequireForwardProgress;
    public bool HalfPrecisionOverflow;

    public static PixelResource1 Decode(uint value) => new()
    {
        VectorRegisterCount = (byte)RegisterField.Get(value, 0, 0x3F),
        Priority = (byte)RegisterField.Get(value, 10, 0x3),
        FloatMode = (byte)RegisterField.Get(value, 12, 0xFF),
        Dx10Clamp = RegisterField.Bit(value, 21),
        DebugMode = RegisterField.Bit(value, 22),
        IeeeMode = RegisterField.Bit(value, 23),
        ComputeUnitGroupDisable = RegisterField.Bit(value, 24),
        RequireForwardProgress = RegisterField.Bit(value, 26),
        HalfPrecisionOverflow = RegisterField.Bit(value, 29),
    };
}

public struct PixelResource2
{
    public bool ScratchEnable;
    public byte UserScalarCount;
    public bool WaveCountEnable;
    public byte ExtraLocalDataShareSize;
    public byte RasterOrderedShading;
    public byte SharedVectorRegisters;

    public static PixelResource2 Decode(uint value) => new()
    {
        ScratchEnable = RegisterField.Bit(value, 0),
        UserScalarCount = (byte)(RegisterField.Get(value, 1, 0x1F) + (RegisterField.Get(value, 27, 0x1) << 5)),
        WaveCountEnable = RegisterField.Bit(value, 7),
        ExtraLocalDataShareSize = (byte)RegisterField.Get(value, 8, 0xFF),
        RasterOrderedShading = (byte)RegisterField.Get(value, 25, 0x3),
        SharedVectorRegisters = (byte)RegisterField.Get(value, 28, 0xF),
    };
}

public struct GeometryResource1
{
    public byte VectorRegisterCount;
    public byte Priority;
    public byte FloatMode;
    public bool Dx10Clamp;
    public bool DebugMode;
    public bool IeeeMode;
    public bool ComputeUnitGroupEnable;
    public bool RequireForwardProgress;
    public bool ThreadgroupConfiguration;
    public byte GeometryVectorComponentCount;
    public bool HalfPrecisionOverflow;

    public static GeometryResource1 Decode(uint value) => new()
    {
        VectorRegisterCount = (byte)RegisterField.Get(value, 0, 0x3F),
        Priority = (byte)RegisterField.Get(value, 10, 0x3),
        FloatMode = (byte)RegisterField.Get(value, 12, 0xFF),
        Dx10Clamp = RegisterField.Bit(value, 21),
        DebugMode = RegisterField.Bit(value, 22),
        IeeeMode = RegisterField.Bit(value, 23),
        ComputeUnitGroupEnable = RegisterField.Bit(value, 24),
        RequireForwardProgress = RegisterField.Bit(value, 26),
        ThreadgroupConfiguration = RegisterField.Bit(value, 27),
        GeometryVectorComponentCount = (byte)RegisterField.Get(value, 29, 0x3),
        HalfPrecisionOverflow = RegisterField.Bit(value, 31),
    };
}

public struct GeometryResource2
{
    public bool ScratchEnable;
    public byte UserScalarCount;
    public byte ExportVectorComponentCount;
    public bool OffChipLocalDataShare;
    public byte LocalDataShareSize;
    public byte SharedVectorRegisters;

    public static GeometryResource2 Decode(uint value) => new()
    {
        ScratchEnable = RegisterField.Bit(value, 0),
        UserScalarCount = (byte)(RegisterField.Get(value, 1, 0x1F) + (RegisterField.Get(value, 27, 0x1) << 5)),
        ExportVectorComponentCount = (byte)RegisterField.Get(value, 16, 0x3),
        OffChipLocalDataShare = RegisterField.Bit(value, 18),
        LocalDataShareSize = (byte)RegisterField.Get(value, 19, 0xFF),
        SharedVectorRegisters = (byte)RegisterField.Get(value, 28, 0xF),
    };
}

public sealed class VertexStageRegisters
{
    public ulong ExportAddress;
    public ulong LocalAddress;
    public ulong HullAddress;
    public ulong HullUserDataAddress;
    public HullResource1 HullResource1;
    public HullResource2 HullResource2;
    public ulong GeometryAddress;
    public ulong GeometryUserDataAddress;
    public GeometryResource1 GeometryResource1;
    public GeometryResource2 GeometryResource2;
    public UserScalarRegisters HullUserScalars;
    public UserScalarRegisters GeometryUserScalars;
    // The legacy vertex block and the export resources and user scalars are stored, not
    // decoded: the merged export stage runs with the geometry resources.
    public uint ExportResource1;
    public uint ExportResource2;
    public ulong LegacyVertexAddress;
    public uint LegacyVertexResource1;
    public uint LegacyVertexResource2;
    public UserScalarRegisters LegacyVertexUserScalars;
    public UserScalarRegisters ExportUserScalars;

    public VertexStageRegisters()
    {
        HullUserScalars = new();
        GeometryUserScalars = new();
        LegacyVertexUserScalars = new();
        ExportUserScalars = new();
    }

    private VertexStageRegisters(VertexStageRegisters source)
    {
        ExportAddress = source.ExportAddress;
        LocalAddress = source.LocalAddress;
        HullAddress = source.HullAddress;
        HullUserDataAddress = source.HullUserDataAddress;
        HullResource1 = source.HullResource1;
        HullResource2 = source.HullResource2;
        GeometryAddress = source.GeometryAddress;
        GeometryUserDataAddress = source.GeometryUserDataAddress;
        GeometryResource1 = source.GeometryResource1;
        GeometryResource2 = source.GeometryResource2;
        HullUserScalars = source.HullUserScalars;
        GeometryUserScalars = source.GeometryUserScalars;
        ExportResource1 = source.ExportResource1;
        ExportResource2 = source.ExportResource2;
        LegacyVertexAddress = source.LegacyVertexAddress;
        LegacyVertexResource1 = source.LegacyVertexResource1;
        LegacyVertexResource2 = source.LegacyVertexResource2;
        LegacyVertexUserScalars = source.LegacyVertexUserScalars;
        ExportUserScalars = source.ExportUserScalars;
    }

    // The same registers sharing the user scalar sets, which a writer then copies one by one.
    public VertexStageRegisters ShallowCopy() => new(this);

    internal void CopyForDeferredDraw(VertexStageRegisters target)
    {
        target.ExportAddress = ExportAddress;
        target.LocalAddress = LocalAddress;
        target.HullAddress = HullAddress;
        target.HullUserDataAddress = HullUserDataAddress;
        target.HullResource1 = HullResource1;
        target.HullResource2 = HullResource2;
        target.GeometryAddress = GeometryAddress;
        target.GeometryUserDataAddress = GeometryUserDataAddress;
        target.GeometryResource1 = GeometryResource1;
        target.GeometryResource2 = GeometryResource2;
        target.HullUserScalars = HullUserScalars;
        GeometryUserScalars.CopyTo(target.GeometryUserScalars);
        target.ExportResource1 = ExportResource1;
        target.ExportResource2 = ExportResource2;
        target.LegacyVertexAddress = LegacyVertexAddress;
        target.LegacyVertexResource1 = LegacyVertexResource1;
        target.LegacyVertexResource2 = LegacyVertexResource2;
        target.LegacyVertexUserScalars = LegacyVertexUserScalars;
        target.ExportUserScalars = ExportUserScalars;
    }

    public VertexStageRegisters Copy()
    {
        var copy = new VertexStageRegisters(this);
        copy.HullUserScalars = HullUserScalars.Copy();
        copy.GeometryUserScalars = GeometryUserScalars.Copy();
        copy.LegacyVertexUserScalars = LegacyVertexUserScalars.Copy();
        copy.ExportUserScalars = ExportUserScalars.Copy();
        return copy;
    }
}

public sealed class PixelStageRegisters
{
    public ulong Address;
    public ulong UserDataAddress;
    public ulong AuxiliaryTableAddress;
    public PixelResource1 Resource1;
    public PixelResource2 Resource2;
    public UserScalarRegisters UserScalars;

    public PixelStageRegisters() => UserScalars = new();

    private PixelStageRegisters(PixelStageRegisters source)
    {
        Address = source.Address;
        UserDataAddress = source.UserDataAddress;
        AuxiliaryTableAddress = source.AuxiliaryTableAddress;
        Resource1 = source.Resource1;
        Resource2 = source.Resource2;
        UserScalars = source.UserScalars;
    }

    public PixelStageRegisters ShallowCopy() => new(this);

    internal void CopyForDeferredDraw(PixelStageRegisters target)
    {
        target.Address = Address;
        target.UserDataAddress = UserDataAddress;
        target.AuxiliaryTableAddress = AuxiliaryTableAddress;
        target.Resource1 = Resource1;
        target.Resource2 = Resource2;
        UserScalars.CopyTo(target.UserScalars);
    }

    public PixelStageRegisters Copy()
    {
        var copy = new PixelStageRegisters(this);
        copy.UserScalars = UserScalars.Copy();
        return copy;
    }
}

public sealed class ComputeStageRegisters
{
    public ulong Address;
    public uint ProgramChecksum;
    public uint ThreadsX;
    public uint ThreadsY;
    public uint ThreadsZ;
    public byte VectorRegisterCount;
    public byte Priority;
    public byte FloatMode;
    public bool Dx10Clamp;
    public bool DebugMode;
    public bool IeeeMode;
    public bool RequireForwardProgress;
    public bool HalfPrecisionOverflow;
    public bool ThreadgroupConfiguration;
    public byte WaveSize = 64;
    public bool ScratchEnable;
    public uint ScratchRingSize;
    public byte UserScalarCount;
    public bool ThreadGroupIdXEnable;
    public bool ThreadGroupIdYEnable;
    public bool ThreadGroupIdZEnable;
    public bool ThreadGroupSizeEnable;
    public byte ThreadIdComponentCount;
    public ushort LocalDataShareSize;
    public byte SharedVectorRegisters;
    public UserScalarRegisters UserScalars = new();

    public ComputeStageRegisters ShallowCopy() => (ComputeStageRegisters)MemberwiseClone();

    public ComputeStageRegisters Copy()
    {
        var copy = (ComputeStageRegisters)MemberwiseClone();
        copy.UserScalars = UserScalars.Copy();
        return copy;
    }

    // Copies every register into target, which keeps its own user scalar set: a holder that copies registers often reuses
    // one object instead of allocating two per copy.
    public void CopyTo(ComputeStageRegisters target)
    {
        target.Address = Address;
        target.ProgramChecksum = ProgramChecksum;
        target.ThreadsX = ThreadsX;
        target.ThreadsY = ThreadsY;
        target.ThreadsZ = ThreadsZ;
        target.VectorRegisterCount = VectorRegisterCount;
        target.Priority = Priority;
        target.FloatMode = FloatMode;
        target.Dx10Clamp = Dx10Clamp;
        target.DebugMode = DebugMode;
        target.IeeeMode = IeeeMode;
        target.RequireForwardProgress = RequireForwardProgress;
        target.HalfPrecisionOverflow = HalfPrecisionOverflow;
        target.ThreadgroupConfiguration = ThreadgroupConfiguration;
        target.WaveSize = WaveSize;
        target.ScratchEnable = ScratchEnable;
        target.ScratchRingSize = ScratchRingSize;
        target.UserScalarCount = UserScalarCount;
        target.ThreadGroupIdXEnable = ThreadGroupIdXEnable;
        target.ThreadGroupIdYEnable = ThreadGroupIdYEnable;
        target.ThreadGroupIdZEnable = ThreadGroupIdZEnable;
        target.ThreadGroupSizeEnable = ThreadGroupSizeEnable;
        target.ThreadIdComponentCount = ThreadIdComponentCount;
        target.LocalDataShareSize = LocalDataShareSize;
        target.SharedVectorRegisters = SharedVectorRegisters;
        var scalars = target.UserScalars;
        scalars.Values = UserScalars.Values;
        scalars.Kinds = UserScalars.Kinds;
        scalars.Count = UserScalars.Count;
    }
}

// The shader bank: the program registers of every stage and their user scalars.
public sealed class ShaderProgramRegisters
{
    // A bank holding the same stage objects, for a snapshot that shares them.
    public ShaderProgramRegisters ShareStages() => (ShaderProgramRegisters)MemberwiseClone();

    public void ShareStagesOf(ShaderProgramRegisters source)
    {
        Vertex = source.Vertex;
        Pixel = source.Pixel;
        Compute = source.Compute;
    }

    public VertexStageRegisters Vertex = new();
    public PixelStageRegisters Pixel = new();
    public ComputeStageRegisters Compute = new();

    public ShaderProgramRegisters Copy() => new()
    {
        Vertex = Vertex.Copy(),
        Pixel = Pixel.Copy(),
        Compute = Compute.Copy(),
    };
}
