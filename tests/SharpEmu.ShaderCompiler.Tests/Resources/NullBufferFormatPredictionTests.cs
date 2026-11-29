// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

[CollectionDefinition("NullBufferFormatPrediction", DisableParallelization = true)]
public sealed class NullBufferFormatPredictionCollection;

[Collection("NullBufferFormatPrediction")]
public sealed class NullBufferFormatPredictionTests
{
    private const uint FormattedWord3 = (20u << 12) | 516u;
    // A buffer only read by untyped formatted loads converts with the format from shader data, null or bound.
    private static readonly BufferSpecialization RunTime =
        new(DescriptorConstants.RuntimeBufferFormat, DescriptorConstants.IdentityDestinationSelect);
    private static readonly BufferSpecialization Sibling = new(20, 516);
    private static readonly BufferSpecialization Unformatted = new(0, 0);

    // A written buffer keeps its format in the module, so a null one still takes the format of its siblings.
    [Theory]
    [InlineData(1u, true, true)]
    [InlineData(3u, true, true)]
    [InlineData(4u, true, false)]
    [InlineData(1u, false, false)]
    public void ANullWrittenBufferTakesTheFormatOfItsSiblings(uint components, bool enabled, bool predicted)
    {
        var specialization = WithPrediction(enabled, () => Materialize(Plan(components, written: true), [0, 0, 0, 0]));
        Assert.Equal(RunTime, specialization.Buffers[0]);
        Assert.Equal(predicted ? Sibling : Unformatted, specialization.Buffers[1]);
    }

    [Fact]
    public void ABoundWrittenBufferWithoutAFormatKeepsItsSpecializationAfterANullOne()
    {
        var plan = Plan(1, written: true);
        var (nullBuffer, boundBuffer) = WithPrediction(true, () =>
            (Materialize(plan, [0, 0, 0, 0]), Materialize(plan, [0x2000, 0, 64, 0])));
        Assert.Equal(Sibling, nullBuffer.Buffers[1]);
        Assert.Equal(Unformatted, boundBuffer.Buffers[1]);
    }

    // A load-only buffer reads its V# word 3 from shader data; a null V# (format 0) decodes there as the format-0
    // specialization would, so a pass that leaves the slot null, binds it without a format or binds it with one builds
    // the same module.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALoadOnlyBufferHasOneSpecializationNullOrBound(bool prediction)
    {
        var plan = Plan(4, written: false);
        var (nullBuffer, unformatted, formatted) = WithPrediction(prediction, () =>
            (Materialize(plan, [0, 0, 0, 0]), Materialize(plan, [0x2000, 0, 64, 0]), Materialize(plan, [0x2000, 0, 64, (13u << 12) | 0xFAC])));
        Assert.Equal(RunTime, nullBuffer.Buffers[1]);
        Assert.Equal(nullBuffer, unformatted);
        Assert.Equal(nullBuffer, formatted);
    }

    private static ShaderResourcePlan Plan(uint components, bool written)
    {
        Gen5ShaderInstruction[] instructions = written
            ? [BufferLoad(0, 0, formatted: true), BufferLoad(8, 4, dwords: components, formatted: true),
                BufferStore(16, 4, formatted: true), EndProgram(24)]
            : [BufferLoad(0, 0, formatted: true), BufferLoad(8, 4, dwords: components, formatted: true), EndProgram(16)];
        var plan = Extract(Program(instructions), userDataCount: 8);
        Assert.Equal(2, plan.Info.Buffers.Count);
        return plan;
    }

    private static ResourceSpecialization Materialize(ShaderResourcePlan plan, uint[] second)
    {
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0, 64, FormattedWord3, .. second]),
            ref snapshot, ref specialization));
        return specialization;
    }

    private static T WithPrediction<T>(bool enabled, Func<T> body)
    {
        var previous = ResourceMaterializer.PredictNullBufferFormats;
        ResourceMaterializer.PredictNullBufferFormats = enabled;
        try
        {
            return body();
        }
        finally
        {
            ResourceMaterializer.PredictNullBufferFormats = previous;
        }
    }
}
