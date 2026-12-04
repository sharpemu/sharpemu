// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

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
    private static readonly BufferSpecialization Sibling = new(20, 516);
    private static readonly BufferSpecialization Unformatted = new(0, 0);

    [Theory]
    [InlineData(1u, true, true)]
    [InlineData(3u, true, true)]
    [InlineData(4u, true, false)]
    [InlineData(1u, false, false)]
    public void ANullFormattedBufferTakesTheFormatOfItsSiblings(uint components, bool enabled, bool predicted)
    {
        var specialization = WithPrediction(enabled, () => Materialize(Plan(components), [0, 0, 0, 0]));
        Assert.Equal(Sibling, specialization.Buffers[0]);
        Assert.Equal(predicted ? Sibling : Unformatted, specialization.Buffers[1]);
    }

    [Fact]
    public void ABoundBufferWithoutAFormatKeepsItsSpecializationAfterANullOne()
    {
        var plan = Plan(1);
        var (nullBuffer, boundBuffer) = WithPrediction(true, () =>
            (Materialize(plan, [0, 0, 0, 0]), Materialize(plan, [0x2000, 0, 64, 0])));
        Assert.Equal(Sibling, nullBuffer.Buffers[1]);
        Assert.Equal(Unformatted, boundBuffer.Buffers[1]);
    }

    // A null descriptor whose X selector is ONE (word 3 = 1) reads 1.0. The sibling's specialization selects X, which
    // reads 0 from a null buffer, so the null buffer keeps its own.
    [Fact]
    public void ANullBufferSelectingOneKeepsItsSelectors()
    {
        var specialization = WithPrediction(true, () => Materialize(Plan(1), [0, 0, 0, 1]));
        Assert.Equal(Sibling, specialization.Buffers[0]);
        Assert.Equal(new BufferSpecialization(0, 1), specialization.Buffers[1]);
    }

    // A sibling whose record count drops to zero is null too and lends no format. The specialization the first
    // materialization cached must not keep its prediction.
    [Fact]
    public void ASiblingThatBecomesNullStopsLendingItsFormat()
    {
        var plan = Plan(1);
        var (lent, withdrawn) = WithPrediction(true, () =>
            (Materialize(plan, [0, 0, 0, 0]), Materialize(plan, [0, 0, 0, 0], siblingRecords: 0)));
        Assert.Equal(Sibling, lent.Buffers[1]);
        Assert.Equal(Unformatted, withdrawn.Buffers[1]);
        Assert.Equal(withdrawn.Buffers[1], WithPrediction(true, () => Materialize(Plan(1), [0, 0, 0, 0], siblingRecords: 0)).Buffers[1]);
    }

    // A graphics stage: a compute program's formatted loads read their format at run time (RuntimeBufferFormatTests).
    private static ShaderResourcePlan Plan(uint components)
    {
        var plan = Extract(Program(
            BufferLoad(0, 0, formatted: true),
            BufferLoad(8, 4, dwords: components, formatted: true),
            EndProgram(16)), userDataCount: 8, stage: ShaderStage.Pixel);
        Assert.Equal(2, plan.Info.Buffers.Count);
        return plan;
    }

    private static ResourceSpecialization Materialize(ShaderResourcePlan plan, uint[] second, uint siblingRecords = 64)
    {
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0, siblingRecords, FormattedWord3, .. second]),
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
