// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;

namespace SharpEmu.Libs.Gpu.GpuCommands.Registers;

internal static class RegisterContent
{
    internal static bool SameContext(ContextRegisters a, ContextRegisters b)
    {
        if (ReferenceEquals(a, b)) return true;
        return Bits(a.LineWidth) == Bits(b.LineWidth) && a.PrimitiveResetIndex == b.PrimitiveResetIndex && a.DepthCountControl == b.DepthCountControl &&
            SameArray(a.BlendControls, b.BlendControls) && Same(in a.BlendColor, in b.BlendColor) && SameArray(a.ColorTargets, b.ColorTargets) &&
            SameArray(a.ColorClearWord1, b.ColorClearWord1) && a.RenderTargetMask == b.RenderTargetMask && SameViewports(a.ScreenViewport, b.ScreenViewport) &&
            Same(in a.Clip, in b.Clip) && Same(in a.ColorControl, in b.ColorControl) && Same(in a.DepthRenderOverride, in b.DepthRenderOverride) &&
            a.ScanModeControl1 == b.ScanModeControl1 && Same(in a.ScanMode, in b.ScanMode) && SameSampleLocations(a.SampleLocations, b.SampleLocations) &&
            Same(in a.AntialiasingConfig, in b.AntialiasingConfig) && a.ShaderStages == b.ShaderStages && Same(in a.DepthTarget, in b.DepthTarget) &&
            a.ReservedDepthRegister == b.ReservedDepthRegister && a.ReservedDepthRegister1 == b.ReservedDepthRegister1 &&
            a.ReservedDepthRegister3 == b.ReservedDepthRegister3 && SameTable(a.UnmodeledTableRegisters, b.UnmodeledTableRegisters) &&
            Bits(a.DepthClearValue) == Bits(b.DepthClearValue) && Bits(a.DepthBoundsMin) == Bits(b.DepthBoundsMin) &&
            Bits(a.DepthBoundsMax) == Bits(b.DepthBoundsMax) && a.StencilClearValue == b.StencilClearValue &&
            Same(in a.StencilControl, in b.StencilControl) && Same(in a.StencilMask, in b.StencilMask) && Same(in a.RasterMode, in b.RasterMode) &&
            Same(in a.PolygonOffset, in b.PolygonOffset) && Same(in a.EnhancedQualityAntialiasing, in b.EnhancedQualityAntialiasing) &&
            SameInterface(a.ShaderInterface, b.ShaderInterface);
    }

    private static bool SameViewports(ScreenViewportRegisters a, ScreenViewportRegisters b)
    {
        if (ReferenceEquals(a, b)) return true;
        return Same(in a.Primary, in b.Primary) && SameArray(a.Secondary, b.Secondary) && a.TransformControl == b.TransformControl &&
            a.ScreenScissorLeft == b.ScreenScissorLeft && a.ScreenScissorTop == b.ScreenScissorTop && a.ScreenScissorRight == b.ScreenScissorRight &&
            a.ScreenScissorBottom == b.ScreenScissorBottom && a.WindowScissorLeft == b.WindowScissorLeft && a.WindowScissorTop == b.WindowScissorTop &&
            a.WindowScissorRight == b.WindowScissorRight && a.WindowScissorBottom == b.WindowScissorBottom &&
            a.WindowScissorWindowOffsetEnable == b.WindowScissorWindowOffsetEnable && a.GenericScissorLeft == b.GenericScissorLeft &&
            a.GenericScissorTop == b.GenericScissorTop && a.GenericScissorRight == b.GenericScissorRight && a.GenericScissorBottom == b.GenericScissorBottom &&
            a.GenericScissorWindowOffsetEnable == b.GenericScissorWindowOffsetEnable && a.WindowOffsetX == b.WindowOffsetX && a.WindowOffsetY == b.WindowOffsetY &&
            a.HardwareOffsetX == b.HardwareOffsetX && a.HardwareOffsetY == b.HardwareOffsetY &&
            Bits(a.GuardBandHorizontalClip) == Bits(b.GuardBandHorizontalClip) && Bits(a.GuardBandVerticalClip) == Bits(b.GuardBandVerticalClip) &&
            Bits(a.GuardBandHorizontalDiscard) == Bits(b.GuardBandHorizontalDiscard) && Bits(a.GuardBandVerticalDiscard) == Bits(b.GuardBandVerticalDiscard) &&
            a.ClipRectangleRule == b.ClipRectangleRule && Same(in a.ClipRectangleLeft, in b.ClipRectangleLeft) && Same(in a.ClipRectangleTop, in b.ClipRectangleTop) &&
            Same(in a.ClipRectangleRight, in b.ClipRectangleRight) && Same(in a.ClipRectangleBottom, in b.ClipRectangleBottom) &&
            Same(in a.ClipRectangleWindowOffsetEnable, in b.ClipRectangleWindowOffsetEnable);
    }

    private static bool SameSampleLocations(SampleLocationRegisters a, SampleLocationRegisters b) =>
        ReferenceEquals(a, b) || (a.CentroidPriority == b.CentroidPriority && SameArray(a.Locations, b.Locations));

    private static bool SameInterface(ShaderInterfaceRegisters a, ShaderInterfaceRegisters b)
    {
        if (ReferenceEquals(a, b)) return true;
        return a.ScratchRingSize == b.ScratchRingSize && a.VertexOutputConfiguration == b.VertexOutputConfiguration && a.PositionExportFormat == b.PositionExportFormat &&
            a.VertexOutputControl == b.VertexOutputControl && SameArray(a.PixelInterpolatorSettings, b.PixelInterpolatorSettings) &&
            a.PixelInterpolatorWritten == b.PixelInterpolatorWritten && a.IndexExportFormat == b.IndexExportFormat &&
            a.PrimitiveShaderSubgroupControl == b.PrimitiveShaderSubgroupControl && a.GeometryInstanceCount == b.GeometryInstanceCount &&
            a.GeometryOnChipControl == b.GeometryOnChipControl && a.MaxTessellationLevel == b.MaxTessellationLevel &&
            a.MinTessellationLevel == b.MinTessellationLevel && a.MaxOutputPerSubgroup == b.MaxOutputPerSubgroup &&
            a.ExportRingItemSize == b.ExportRingItemSize && a.GeometryMaxVerticesOut == b.GeometryMaxVerticesOut &&
            a.GeometryOutputPrimitiveType == b.GeometryOutputPrimitiveType && a.PrimitiveIdEnable == b.PrimitiveIdEnable &&
            a.VertexReuseOff == b.VertexReuseOff && a.TessellationDistribution == b.TessellationDistribution &&
            a.LocalHullConfiguration == b.LocalHullConfiguration && a.TessellationFactorParameter == b.TessellationFactorParameter &&
            a.DepthExportFormat == b.DepthExportFormat && SameArray(a.TargetOutputModes, b.TargetOutputModes) &&
            a.PixelInputEnable == b.PixelInputEnable && a.PixelInputAddress == b.PixelInputAddress && a.PixelInputControl == b.PixelInputControl &&
            a.BarycentricControl == b.BarycentricControl && a.ColorShaderMask == b.ColorShaderMask && a.ScanShaderControl == b.ScanShaderControl &&
            Same(in a.DepthShaderControl, in b.DepthShaderControl) && a.AlphaToMaskEnable == b.AlphaToMaskEnable;
    }

    private static uint Bits(float value) => BitConverter.SingleToUInt32Bits(value);

    private static bool Same<T>(in T a, in T b) where T : unmanaged =>
        MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in a)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in b)));

    private static bool SameArray<T>(T[] a, T[] b) where T : unmanaged =>
        ReferenceEquals(a, b) || MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(b.AsSpan()));

    private static bool SameTable(Dictionary<uint, uint> a, Dictionary<uint, uint> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        foreach (var (key, value) in a)
        {
            if (!b.TryGetValue(key, out var other) || other != value) return false;
        }

        return true;
    }
}
