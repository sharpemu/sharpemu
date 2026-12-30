// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.Gpu.Pipelines;

// The pixel stage's static inputs: interpolators, system inputs and the color targets it exports to.
public static class PixelStageInputResolver
{
    private const uint PointSpriteTextureBit = 1u << 17;
    private static int _pointSpriteReported;
    private static int _lateDepthReported;
    private const uint InputPerspectiveSample = 0x0001;
    private const uint InputPerspectiveCenter = 0x0002;
    private const uint InputPerspectiveCentroid = 0x0004;
    private const uint InputPerspectivePull = 0x0008;
    private const uint InputLinearSample = 0x0010;
    private const uint InputLinearCenter = 0x0020;
    private const uint InputLinearCentroid = 0x0040;
    private const uint InputLineStipple = 0x0080;
    private const uint InputPositionX = 0x0100;
    private const uint InputPositionY = 0x0200;
    private const uint InputPositionZ = 0x0400;
    private const uint InputPositionW = 0x0800;
    private const uint InputFrontFace = 0x1000;
    private const uint InputAncillary = 0x2000;
    private const uint InputSampleCoverage = 0x4000;
    private const uint InputPositionFixedPoint = 0x8000;
    // SPI_BARYC_CNTL.FRONT_FACE_ALL_BITS.
    private const uint BarycentricFrontFaceAllBits = 1u << 24;
    private const uint SupportedInputBits =
        InputPerspectiveSample | InputPerspectiveCenter | InputPerspectiveCentroid | InputPerspectivePull |
        InputLinearSample | InputLinearCenter | InputLinearCentroid | InputLineStipple |
        InputPositionX | InputPositionY | InputPositionZ | InputPositionW | InputFrontFace |
        InputAncillary | InputSampleCoverage | InputPositionFixedPoint;

    // The first register after the interpolation inputs the hardware fills.
    public static uint CountSystemInputRegisters(ShaderInterfaceRegisters shaderInterface, ulong shaderAddress)
        => CountSystemInputRegisters(shaderInterface, shaderAddress, null);

    private static uint CountSystemInputRegisters(ShaderInterfaceRegisters shaderInterface, ulong shaderAddress, IShaderFrontend? frontend)
    {
        var enable = shaderInterface.PixelInputEnable;
        var address = shaderInterface.PixelInputAddress;
        // SPI_PS_INPUT_ADDR lays out the VGPRs, including slots reserved for disabled inputs.
        if ((address & ~SupportedInputBits) != 0 ||
            ((enable & ~address) != 0 && frontend?.IsDummyPixelInput(enable, address) != true))
        {
            throw SubmissionScheduler.Fatal(
                $"The pixel input registers are not supported: shader=0x{shaderAddress:X16} enable=0x{enable:X8} address=0x{address:X8}.");
        }

        var registers = 0u;
        if ((address & InputPerspectiveSample) != 0) registers += 2;
        if ((address & InputPerspectiveCenter) != 0) registers += 2;
        if ((address & InputPerspectiveCentroid) != 0) registers += 2;
        if ((address & InputPerspectivePull) != 0) registers += 3;
        if ((address & InputLinearSample) != 0) registers += 2;
        if ((address & InputLinearCenter) != 0) registers += 2;
        if ((address & InputLinearCentroid) != 0) registers += 2;
        if ((address & InputLineStipple) != 0) registers += 1;
        return registers;
    }

    public static PixelInputInfo Resolve(
        CpuContext context,
        RegisteredShader shader,
        ShaderInterfaceRegisters shaderInterface,
        ReadOnlySpan<byte> targetOutputModes,
        ReadOnlySpan<ColorComponentMap> targetExportMapping,
        uint inputCount,
        uint[]? semantics = null, bool stencilBound = true)
        => ResolveWithPrior(context, shader, shaderInterface, targetOutputModes, targetExportMapping, inputCount, semantics, stencilBound, null);

    internal static PixelInputInfo ResolveWithPrior(
        CpuContext context,
        RegisteredShader shader,
        ShaderInterfaceRegisters shaderInterface,
        ReadOnlySpan<byte> targetOutputModes,
        ReadOnlySpan<ColorComponentMap> targetExportMapping,
        uint inputCount,
        uint[]? semantics, bool stencilBound, PixelInputInfo? prior, QuadDrop quadDrop = QuadDrop.None)
    {
        var activeInputs = shaderInterface.PixelInputEnable & shaderInterface.PixelInputAddress;
        var customMask = 0u;
        var semanticCount = Math.Min(Math.Min(shader.InputSemanticsCount, inputCount), (uint)PixelInputInfo.InterpolatorCount);
        for (var index = 0u; index < semanticCount; index++)
        {
            uint word;
            if (semantics is not null)
            {
                word = semantics[index];
            }
            else if (index < shader.InputSemantics.Length)
            {
                word = shader.InputSemantics[index];
            }
            else
            {
                throw SubmissionScheduler.Fatal($"The pixel input semantics are unreadable: shader=0x{shader.CodeAddress:X16} index={index}.");
            }

            var semantic = new ShaderInputSemantic(word);
            if (semantic.IsCustom && semantic.IsHalfFloat == 0)
            {
                customMask |= 1u << (int)index;
            }
        }

        Span<uint> interpolators = stackalloc uint[PixelInputInfo.InterpolatorCount];
        var customControl = shader.Frontend?.CustomInterpolationControlMask ?? 0;
        for (var index = 0u; index < inputCount; index++)
        {
            // An unwritten slot maps attribute n to parameter n.
            interpolators[(int)index] = (shaderInterface.PixelInterpolatorWritten & (1u << (int)index)) != 0
                ? shaderInterface.PixelInterpolatorSettings[index]
                : index;
            if (customControl != 0 && (interpolators[(int)index] & customControl) == customControl)
                customMask |= 1u << (int)index;
            if ((interpolators[(int)index] & PointSpriteTextureBit) != 0 && Interlocked.Exchange(ref _pointSpriteReported, 1) == 0)
            {
                Console.Error.WriteLine(
                    $"[GPU][WARN] Point sprite texture coordinates are not emulated; point draws read the interpolated parameter: shader=0x{shader.CodeAddress:X16} input={index} setting=0x{interpolators[(int)index]:X8}.");
            }
        }

        Span<byte> outputModes = stackalloc byte[PixelInputInfo.TargetCount];
        Span<ColorComponentMap> mappings = stackalloc ColorComponentMap[PixelInputInfo.TargetCount];
        for (var index = 0; index < PixelInputInfo.TargetCount; index++)
        {
            outputModes[index] = targetOutputModes[index];
            mappings[index] = outputModes[index] != 0 ? targetExportMapping[index] : default;
        }

        var control = shaderInterface.DepthShaderControl;
        var stencilExport = stencilBound && control.StencilRefExportEnable;
        var systemBase = CountSystemInputRegisters(shaderInterface, shader.CodeAddress, shader.Frontend);
        var perspectiveCenter = (activeInputs & InputPerspectiveCenter) != 0
            ? ((shaderInterface.PixelInputAddress & InputPerspectiveSample) != 0 ? 2u : 0u)
            : PixelInputInfo.NoPerspectiveCenterRegister;
        var frontMask = (activeInputs & InputFrontFace) != 0 && (shaderInterface.BarycentricControl & BarycentricFrontFaceAllBits) != 0;
        // DEPTH_BEFORE_SHADER tests depth before the shader whatever it exports or kills, as early fragment tests do;
        // otherwise only an early-then-late Z order whose shader cannot kill, replace depth or set coverage tests early:
        // alpha to mask must gate the depth write, and early fragment tests write depth before the shader's coverage. They
        // would also write the depth of a pixel the program drops for its quad coverage.
        var early = quadDrop != QuadDrop.None ? (quadDrop & QuadDrop.TestedBefore) != 0 : control.DepthBeforeShader ||
            (control.DepthExportOrder == 1 && !control.KillEnable && !control.DepthExportEnable && !stencilExport && !control.MaskExportEnable &&
             !shaderInterface.AlphaToMask);
        if (control is { DepthBeforeShader: true, ExecuteOnNoop: true } && !early && Interlocked.Exchange(ref _lateDepthReported, 1) == 0)
        {
            Console.Error.WriteLine(
                $"[GPU][WARN] A draw with a quad mask that writes depth is tested behind its shader; hidden pixels store too: shader=0x{shader.CodeAddress:X16}.");
        }

        // The caller checks the program, output bindings, IEEE mode and PixelInputEnable.
        if (prior is not null && prior.InputCount == inputCount && prior.SystemInputBase == systemBase &&
            prior.PerspectiveCenterRegister == perspectiveCenter && prior.CustomInterpolationMask == customMask &&
            prior.ScratchDwords == shader.ScratchDwords && prior.FrontFaceAllBits == frontMask &&
            prior.KillEnable == control.KillEnable && prior.DepthExportEnable == control.DepthExportEnable &&
            prior.StencilRefExportEnable == stencilExport && prior.SampleMaskExportEnable == control.MaskExportEnable &&
            prior.ExecuteOnNoop == control.ExecuteOnNoop && prior.EarlyDepth == early && prior.QuadDrop == quadDrop &&
            interpolators[..(int)inputCount].SequenceEqual(prior.InterpolatorSettings.AsSpan(0, (int)inputCount)) &&
            outputModes.SequenceEqual(prior.TargetOutputModes) && mappings.SequenceEqual(prior.TargetExportMappings) &&
            shaderInterface.TargetOutputModes.AsSpan().SequenceEqual(prior.TargetExportFormats))
            return prior;

        var info = new PixelInputInfo
        {
            InputCount = inputCount,
            SystemInputBase = systemBase,
            CustomInterpolationMask = customMask,
            PerspectiveCenterRegister = perspectiveCenter,
            TargetExportFormats = shaderInterface.TargetOutputModes.ToArray(),
            ScratchDwords = shader.ScratchDwords,
            PositionX = (activeInputs & InputPositionX) != 0,
            PositionY = (activeInputs & InputPositionY) != 0,
            PositionZ = (activeInputs & InputPositionZ) != 0,
            PositionW = (activeInputs & InputPositionW) != 0,
            FrontFace = (activeInputs & InputFrontFace) != 0,
            FrontFaceAllBits = frontMask,
            SampleShading = (activeInputs & (InputPerspectiveSample | InputLinearSample)) != 0,
            NoPerspective = (activeInputs & InputLinearCenter) != 0,
            KillEnable = control.KillEnable,
            DepthExportEnable = control.DepthExportEnable,
            StencilRefExportEnable = stencilExport,
            QuadDrop = quadDrop,
            SampleMaskExportEnable = control.MaskExportEnable,
            EarlyDepth = early,
            ExecuteOnNoop = control.ExecuteOnNoop,
        };
        interpolators[..(int)inputCount].CopyTo(info.InterpolatorSettings);
        outputModes.CopyTo(info.TargetOutputModes);
        mappings.CopyTo(info.TargetExportMappings);
        return info;
    }
}
