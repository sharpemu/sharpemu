// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.GpuCommands.Registers;

// The shader interface registers of the context bank: vertex export, interpolation and stage layout.
public sealed class ShaderInterfaceRegisters
{
    public const int InterpolatorCount = 32;
    public const int TargetOutputCount = 8;

    public uint VertexOutputConfiguration;
    public uint PositionExportFormat;
    public uint VertexOutputControl;
    public uint[] PixelInterpolatorSettings = new uint[InterpolatorCount];
    // Bit n is set once interpolator n was written; an unwritten slot maps attribute n to parameter n.
    public uint PixelInterpolatorWritten;
    public uint IndexExportFormat;
    public uint PrimitiveShaderSubgroupControl;
    public uint GeometryInstanceCount;
    public uint GeometryOnChipControl;
    public uint MaxTessellationLevel;
    public uint MinTessellationLevel;
    public uint MaxOutputPerSubgroup;
    public uint ExportRingItemSize;
    public uint GeometryMaxVerticesOut;
    public uint GeometryOutputPrimitiveType;
    public uint PrimitiveIdEnable;
    // VGT_DRAW_PAYLOAD_CNTL and PA_CL_OBJPRIM_ID_CNTL: the ObjPrimID write (ObjectIdOutput).
    public uint DrawPayloadControl;
    public uint ObjectPrimitiveIdControl;
    public uint VertexReuseOff;
    public uint TessellationDistribution;
    public uint LocalHullConfiguration;
    public uint TessellationFactorParameter;
    public uint DepthExportFormat;
    public byte[] TargetOutputModes = new byte[TargetOutputCount];
    public uint PixelInputEnable;
    public uint PixelInputAddress;
    public uint PixelInputControl;
    public uint BarycentricControl;
    public uint ColorShaderMask;
    public uint ScanShaderControl;
    public uint ScratchRingSize;
    public DepthShaderControlRegisters DepthShaderControl;
    // DB_ALPHA_TO_MASK.ALPHA_TO_MASK_ENABLE: MRT0's alpha becomes the sample coverage, which gates color and depth writes.
    public bool AlphaToMaskEnable;

    // DB_SHADER_CONTROL.ALPHA_TO_MASK_DISABLE turns alpha to mask off for the bound pixel shader.
    public bool AlphaToMask => AlphaToMaskEnable && !DepthShaderControl.AlphaToMaskDisable;

    // PA_CL_VS_OUT_CNTL.USE_VTX_RENDER_TARGET_INDX or VGT_DRAW_PAYLOAD_CNTL.EN_REG_RT_INDEX. Without either, every primitive goes
    // to the first slice of a target's view, whatever last slice the view names.
    public bool SelectsTargetSlice => (VertexOutputControl & (1u << 18)) != 0 || (DrawPayloadControl & (1u << 1)) != 0;

    public uint ExportCount => 1u + ((VertexOutputConfiguration >> 1) & 0x1Fu);

    public uint ExportVerticesPerSubgroup => GeometryOnChipControl & 0x7FFu;

    public uint GeometryPrimitivesPerSubgroup => (GeometryOnChipControl >> 11) & 0x7FFu;

    public uint GeometryInstancedPrimitivesInSubgroup => (GeometryOnChipControl >> 22) & 0x3FFu;

    public ShaderInterfaceRegisters Copy()
    {
        var copy = (ShaderInterfaceRegisters)MemberwiseClone();
        copy.PixelInterpolatorSettings = (uint[])PixelInterpolatorSettings.Clone();
        copy.TargetOutputModes = (byte[])TargetOutputModes.Clone();
        return copy;
    }
}
