// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

// Slot selection over the typed context bank, and the depth/stencil pipeline state the depth resolver adds.
[Collection(SchedulingStateCollection.Name)]
public sealed class TargetResolverTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Base = 0x1_0000_0000;
    private const uint StencilEnable = 1;
    private const uint DepthEnable = 2;
    private const uint DepthWrite = 4;
    private const uint BackFaceEnable = 1u << 7;

    private readonly HeadlessVulkan? _vulkan;

    public TargetResolverTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    private static Exception Fatal(string message) => new InvalidOperationException(message);

    private static uint DepthControl(CompareOp depth, CompareOp stencil, CompareOp stencilBack = CompareOp.Never, bool backFace = false) =>
        StencilEnable | DepthEnable | DepthWrite | ((uint)depth << 4) | ((uint)stencil << 8) | ((uint)stencilBack << 20) | (backFace ? BackFaceEnable : 0);

    private static ContextRegisters StencilContext(byte pass, byte writeMask, byte operationValue, uint depthControl)
    {
        var context = new ContextRegisters
        {
            DepthTarget = RegisterWords.Depth(Base, 64, 64, stencilBase: Base + 0x10_0000) with { DepthControl = depthControl },
            StencilControl = new StencilControlRegisters { Fail = 0, Pass = pass, DepthFail = 1 },
            StencilMask = new StencilMaskRegisters { TestValue = 0x10, Mask = 0xFF, WriteMask = writeMask, OperationValue = operationValue },
        };
        return context;
    }

    [Fact]
    public void FirstBoundSlot_SkipsUnmaskedAndEmptySlots()
    {
        var context = new ContextRegisters();
        context.ColorTargets[1] = RegisterWords.Color(Base, 64, 64);
        context.ColorTargets[2] = RegisterWords.Color(Base + 0x10_0000, 64, 64);

        context.RenderTargetMask = 0xF00;
        Assert.Equal(2u, ColorTargetResolver.FirstBound(context));
        context.RenderTargetMask = 0xFF0;
        Assert.Equal(1u, ColorTargetResolver.FirstBound(context));
        context.RenderTargetMask = 0xF;
        Assert.Equal(0u, ColorTargetResolver.FirstBound(context));
    }

    [Fact]
    public void ColorResolve_UsesTheSelectedSlotAndItsMaskNibble()
    {
        var context = new ContextRegisters();
        context.ColorTargets[1] = RegisterWords.Color(Base, 64, 64);
        context.RenderTargetMask = 0xF0;

        Assert.NotNull(ColorTargetResolver.Resolve(context, ColorTargetResolver.FirstBoundSlot, 0, false, out var slot));
        Assert.Equal(1u, slot);
        Assert.Null(ColorTargetResolver.Resolve(context, 0, 0, false, out _));
        context.RenderTargetMask = 0;
        Assert.Null(ColorTargetResolver.Resolve(context, 1, 0, false, out _));
        Assert.NotNull(ColorTargetResolver.Resolve(context, 1, 0, ignoreTargetMask: true, out _));
    }

    [Fact]
    public void DepthState_ConvertsTheStencilFacesAndRejectsAConflictingReplacement()
    {
        var context = StencilContext(pass: 4, writeMask: 0xFF, operationValue: 0x10, DepthControl(CompareOp.Less, CompareOp.Always));

        var state = DepthTargetResolver.ResolveState(context, hasStencil: true, Fatal);

        Assert.True(state.DepthTestEnabled);
        Assert.True(state.DepthWriteEnabled);
        Assert.Equal(CompareOp.Less, state.DepthCompare);
        Assert.True(state.StencilTestEnabled);
        Assert.Equal(new StencilOperations(StencilOp.Keep, StencilOp.Replace, StencilOp.Zero, CompareOp.Always), state.FrontOperations);
        Assert.Equal(new StencilMasks(0xFF, 0xFF, 0x10), state.FrontMasks);
        Assert.Equal(state.FrontOperations, state.BackOperations);
        Assert.Equal(state.FrontMasks, state.BackMasks);

        context.StencilMask.OperationValue = 0x20;
        state = DepthTargetResolver.ResolveState(context, true, Fatal);
        Assert.Equal(0x20u, state.FrontMasks.Reference); // Always does not consume the comparison reference.
        context.DepthTarget = context.DepthTarget with { DepthControl = DepthControl(CompareOp.Less, CompareOp.Equal) };
        Assert.Contains("replacement", Assert.Throws<InvalidOperationException>(() => DepthTargetResolver.ResolveState(context, true, Fatal)).Message);

        // Without a write mask the operations have no effect, so the mismatch does not matter.
        context.StencilMask.WriteMask = 0;
        state = DepthTargetResolver.ResolveState(context, true, Fatal);
        Assert.Equal(StencilOperations.Default with { Compare = CompareOp.Equal }, state.FrontOperations);
        Assert.Equal(0u, state.FrontMasks.WriteMask);
    }

    [Theory]
    [InlineData(CompareOp.Equal)]
    [InlineData(CompareOp.NotEqual)]
    public void SingleBitStencilReplacementPreservesEveryComparison(CompareOp compare)
    {
        for (uint mask = 1; mask <= 0x80; mask <<= 1)
        {
            var context = StencilContext(pass: 4, writeMask: 0xFF, operationValue: (byte)(0xFF ^ mask),
                DepthControl(CompareOp.Always, compare));
            context.StencilMask.Mask = (byte)mask;
            context.StencilMask.TestValue = (byte)mask;
            var state = DepthTargetResolver.ResolveState(context, true, Fatal);
            Assert.Equal(0xFF ^ mask, state.FrontMasks.Reference);
            Assert.Equal(StencilOp.Replace, state.FrontOperations.PassOperation);
            for (uint stored = 0; stored <= 0xFF; stored++)
            {
                var guestEqual = (stored & mask) == mask;
                var hostEqual = (stored & state.FrontMasks.CompareMask) == (state.FrontMasks.Reference & state.FrontMasks.CompareMask);
                Assert.Equal(compare == CompareOp.Equal ? guestEqual : !guestEqual,
                    state.FrontOperations.Compare == CompareOp.Equal ? hostEqual : !hostEqual);
            }
        }
    }

    [Fact]
    public void DepthState_PlayroomReplacementClearsOnlyTheWrittenBit()
    {
        var context = StencilContext(pass: 3, writeMask: 0x80, operationValue: 1, depthControl: 0x007007B1);
        context.StencilControl = new StencilControlRegisters
        {
            Fail = 3, Pass = 3, DepthFail = 3,
            FailBack = 4, PassBack = 4, DepthFailBack = 4,
        };
        context.StencilMask.TestValue = 0x80;
        context.StencilMask.TestValueBack = 0x80;
        context.StencilMask.MaskBack = 0xFF;
        context.StencilMask.WriteMaskBack = 0x80;
        context.StencilMask.OperationValueBack = 1;

        var state = DepthTargetResolver.ResolveState(context, true, Fatal);

        Assert.Equal(new StencilOperations(StencilOp.Replace, StencilOp.Replace, StencilOp.Replace, CompareOp.Always), state.FrontOperations);
        Assert.Equal(new StencilOperations(StencilOp.Zero, StencilOp.Zero, StencilOp.Zero, CompareOp.Always), state.BackOperations);
        Assert.Equal(new StencilMasks(0xFF, 0x80, 0x80), state.FrontMasks);
        Assert.Equal(state.FrontMasks, state.BackMasks);
        Assert.Equal(0x80u, state.StencilWriteBits);
        Assert.Equal(0u, (state with { StencilTestEnabled = false }).StencilWriteBits);
        Assert.Equal(0xFFu, (state with { StencilClearEnabled = true }).StencilWriteBits);
        for (uint oldValue = 0; oldValue <= 0xFF; oldValue++)
        {
            Assert.Equal((oldValue & ~0x80u) | (1u & 0x80u), oldValue & ~state.BackMasks.WriteMask);
        }
    }

    [Theory]
    [InlineData(0x0F, 0xF0, 0x20, 0x20)]
    [InlineData(0xFF, 0xF0, 0x11, 0x10)]
    public void DepthState_ReplacementMergesOnlyBitsUnusedByComparison(byte compareMask, byte writeMask, byte operationValue, uint reference)
    {
        var context = StencilContext(pass: 4, writeMask, operationValue, DepthControl(CompareOp.Less, CompareOp.Equal));
        context.StencilMask.Mask = compareMask;

        var state = DepthTargetResolver.ResolveState(context, true, Fatal);

        Assert.Equal(StencilOp.Replace, state.FrontOperations.PassOperation);
        Assert.Equal(reference, state.FrontMasks.Reference);
        Assert.Equal((uint)(context.StencilMask.TestValue & compareMask), state.FrontMasks.Reference & compareMask);
        Assert.Equal((uint)(operationValue & writeMask), state.FrontMasks.Reference & writeMask);
    }

    [Fact]
    public void ShaderStencilReferenceIsUsedOnlyWhenComparisonOrReplacementConsumesIt()
    {
        var context = StencilContext(pass: 4, writeMask: 255, operationValue: 42,
            DepthControl(CompareOp.Always, CompareOp.Always));
        context.ShaderInterface.DepthShaderControl.StencilRefExportEnable = true;
        Assert.False(DepthTargetResolver.UsesPixelStencilReference(context, shaderStencilExport: true));
        Assert.Equal(42u, DepthTargetResolver.ResolveState(context, true, Fatal, shaderStencilExport: true).FrontMasks.Reference);
        context.StencilControl.Pass = 3;
        Assert.True(DepthTargetResolver.UsesPixelStencilReference(context, shaderStencilExport: true));
        context.StencilControl.Pass = 4;
        context.DepthTarget = context.DepthTarget with { DepthControl = DepthControl(CompareOp.Always, CompareOp.Equal) };
        Assert.Throws<InvalidOperationException>(() => DepthTargetResolver.ResolveState(context, true, Fatal, shaderStencilExport: true));
    }

    // Without VK_EXT_shader_stencil_export the pixel program exports no reference: the draw keeps its fixed reference, so a
    // replacement with the operation value that equals it is no conflict.
    [Fact]
    public void WithoutShaderStencilExportTheFixedReferenceApplies()
    {
        var context = StencilContext(pass: 3, writeMask: 255, operationValue: 42, DepthControl(CompareOp.Always, CompareOp.Equal));
        context.ShaderInterface.DepthShaderControl.StencilRefExportEnable = true;
        context.StencilMask.TestValue = 42;
        Assert.True(DepthTargetResolver.UsesPixelStencilReference(context, shaderStencilExport: true));
        Assert.False(DepthTargetResolver.UsesPixelStencilReference(context, shaderStencilExport: false));
        context.StencilControl.Pass = 4;
        Assert.Contains("shader-exported", Assert.Throws<InvalidOperationException>(() =>
            DepthTargetResolver.ResolveState(context, true, Fatal, shaderStencilExport: true)).Message);
        var state = DepthTargetResolver.ResolveState(context, true, Fatal, shaderStencilExport: false);
        Assert.Equal(StencilOp.Replace, state.FrontOperations.PassOperation);
        Assert.Equal(42u, state.FrontMasks.Reference);
    }

    [Fact]
    public void DepthState_StencilClearDisablesTheOperationsAndBackFaceDecodesSeparately()
    {
        var context = StencilContext(pass: 4, writeMask: 0xFF, operationValue: 0x20, DepthControl(CompareOp.Less, CompareOp.Always, CompareOp.Equal, backFace: true));
        context.DepthTarget = context.DepthTarget with { RenderControl = 2 };
        context.StencilControl.FailBack = 5;
        context.StencilMask.MaskBack = 0x0F;
        context.StencilMask.WriteMaskBack = 0xFF;
        context.StencilMask.TestValueBack = 0x33;

        var state = DepthTargetResolver.ResolveState(context, hasStencil: true, Fatal);

        Assert.True(state.StencilClearEnabled);
        Assert.Equal(StencilOp.Keep, state.FrontOperations.PassOperation);
        Assert.Equal(0u, state.FrontMasks.WriteMask);
        Assert.Equal(CompareOp.Equal, state.BackOperations.Compare);
        Assert.Equal(StencilOp.Keep, state.BackOperations.FailOperation);
        Assert.Equal(new StencilMasks(0x0F, 0, 0x33), state.BackMasks);

        context.DepthTarget = context.DepthTarget with { RenderControl = 0 };
        context.StencilMask.OperationValue = 0x10;
        context.StencilMask.OperationValueBack = 0x33;
        state = DepthTargetResolver.ResolveState(context, hasStencil: true, Fatal);
        Assert.Equal(StencilOp.IncrementAndClamp, state.BackOperations.FailOperation);
        Assert.Equal(0xFFu, state.BackMasks.WriteMask);
    }

    [Fact]
    public void DepthState_ExclusiveOrMapsToInvertOverTheWrittenBitsOnly()
    {
        var context = StencilContext(pass: 0x0C, writeMask: 0x0F, operationValue: 0x0F, DepthControl(CompareOp.Less, CompareOp.Always));
        context.StencilMask.TestValue = 0x0F;

        Assert.Equal(StencilOp.Invert, DepthTargetResolver.ResolveState(context, true, Fatal).FrontOperations.PassOperation);
        context.StencilMask.OperationValue = 0;
        context.StencilMask.TestValue = 0;
        Assert.Equal(StencilOp.Keep, DepthTargetResolver.ResolveState(context, true, Fatal).FrontOperations.PassOperation);
        context.StencilMask.OperationValue = 0x03;
        context.StencilMask.TestValue = 0x03;
        Assert.Contains("XOR", Assert.Throws<InvalidOperationException>(() => DepthTargetResolver.ResolveState(context, true, Fatal)).Message);
        context.StencilControl.Pass = 0x0A;
        Assert.Contains("stencil operation", Assert.Throws<InvalidOperationException>(() => DepthTargetResolver.ResolveState(context, true, Fatal)).Message);
    }

    [Fact]
    public void DepthState_WithoutAnActiveStencilPlane_KeepsTheDefaults()
    {
        var context = StencilContext(pass: 4, writeMask: 0xFF, operationValue: 0x20, DepthControl(CompareOp.Less, CompareOp.Always));

        var state = DepthTargetResolver.ResolveState(context, hasStencil: false, Fatal);

        Assert.False(state.StencilTestEnabled);
        Assert.False(state.StencilClearEnabled);
        Assert.Equal(StencilOperations.Default, state.FrontOperations);
        Assert.Equal(default, state.FrontMasks);
    }

    [Fact]
    public void AttachmentWriteAspects_FollowClearsTestsAndTheFacesThatCanWrite()
    {
        var context = StencilContext(pass: 4, writeMask: 0xFF, operationValue: 0x10, DepthControl(CompareOp.Less, CompareOp.Always));
        var state = DepthTargetResolver.ResolveState(context, true, Fatal);

        Assert.Equal(ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit, state.AttachmentWriteAspects(Format.D32SfloatS8Uint));
        Assert.Equal(ImageAspectFlags.DepthBit, state.AttachmentWriteAspects(Format.D32Sfloat));
        Assert.Equal(ImageAspectFlags.None, state.AttachmentWriteAspects(Format.Undefined));

        var testOnly = state with { DepthWriteEnabled = false, StencilTestEnabled = false };
        Assert.Equal(ImageAspectFlags.None, testOnly.AttachmentWriteAspects(Format.D32SfloatS8Uint));
        Assert.True(testOnly.IsReadOnly(Format.D32SfloatS8Uint));

        // A compare that can never pass with an all-keep fail path writes nothing; a fail operation does.
        var neverPasses = state with
        {
            DepthWriteEnabled = false,
            FrontOperations = new StencilOperations(StencilOp.Keep, StencilOp.Replace, StencilOp.Keep, CompareOp.Never),
            FrontMasks = new StencilMasks(0, 0xFF, 0),
            BackOperations = new StencilOperations(StencilOp.Keep, StencilOp.Replace, StencilOp.Keep, CompareOp.Never),
            BackMasks = new StencilMasks(0, 0xFF, 0),
        };
        Assert.Equal(ImageAspectFlags.None, neverPasses.AttachmentWriteAspects(Format.D32SfloatS8Uint));
        var failWrites = neverPasses with { FrontOperations = neverPasses.FrontOperations with { FailOperation = StencilOp.Zero } };
        Assert.Equal(ImageAspectFlags.StencilBit, failWrites.AttachmentWriteAspects(Format.D32SfloatS8Uint));
        var depthOnlyWrite = state with { StencilTestEnabled = false };
    }

    [Fact]
    public void DepthResolve_UsesTheBuilderThenAddsTheState()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var context = new ContextRegisters { DepthTarget = RegisterWords.Depth(Base, 64, 64, depthClear: true), DepthClearValue = 0.5f };

        var resolved = DepthTargetResolver.Resolve(context, _vulkan.DeviceInfo, Fatal);

        Assert.NotNull(resolved);
        var state = resolved.Value;
        Assert.Equal(Format.D32Sfloat, state.Target.Format);
        Assert.True(state.State.DepthClearEnabled);
        Assert.Equal(0.5f, state.State.DepthClearValue);
        Assert.Equal(ImageAspectFlags.DepthBit, state.State.AttachmentWriteAspects(state.Target.Format));

        context.DepthTarget = RegisterWords.Depth(Base, 64, 64, depthTest: false, depthWrite: false);
        Assert.Null(DepthTargetResolver.Resolve(context, _vulkan.DeviceInfo, Fatal));
    }
}
