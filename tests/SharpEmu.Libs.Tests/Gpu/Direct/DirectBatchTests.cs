// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Direct;

public sealed class DirectBatchTests
{
    [Theory]
    [InlineData(false, DirectBatch.MaximumDraws)]
    [InlineData(true, DirectBatch.SmallDraws)]
    public void ABatchTakesTheDrawsItHasRoomFor(bool small, int draws)
    {
        var batch = new DirectBatch(small);
        for (var index = 0; index < draws; index++)
        {
            Assert.True(batch.Fits(1));
            batch.Used++;
            Assert.True(batch.TryPublish());
        }

        Assert.False(batch.Fits(1));
        Assert.Equal(draws, batch.Published);
        batch.Reset();
        Assert.True(batch.Fits(1));
        Assert.Equal(0, batch.Published);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADrawWithoutCoverageLeavesOnlyTheStoresOfItsVertexStage(bool stores)
    {
        var vertex = new ShaderProgramInfo { Buffers = [new BufferResourceInfo(false, stores, false, false, false, 4)] };
        var record = new ResolvedDraw { Kind = ResolvedDrawKind.Draw };
        record.State.Programs = new GraphicsPrograms(new VertexInputInfo { Stage = new ShaderStageResources(vertex, new ResourceSnapshot()) }, new PixelInputInfo());
        var state = new DirectState(default, false);
        Assert.False(state.LeavesNothing(0));
        state.Learn(record);
        Assert.Equal(!stores, state.LeavesNothing(0));
        Assert.False(state.LeavesNothing(0xFF));
    }

    [Fact]
    public void ASmallBatchTakesNoDrawLargerThanItsWords()
    {
        var batch = new DirectBatch(small: true);
        Assert.True(batch.Fits(DirectBatch.SmallWords));
        Assert.False(batch.Fits(DirectBatch.SmallWords + 1));
        Assert.True(new DirectBatch().Fits(DirectBatch.MaximumDrawWords));
    }

    [Fact]
    public void ClosingASmallBatchCutsOneStrandOfItsDraws()
    {
        var batch = new DirectBatch(small: true);
        for (var index = 0; index < DirectBatch.SmallDraws; index++) Assert.True(batch.TryPublish());
        var strand = batch.Close(strands: true);
        Assert.NotNull(strand);
        Assert.Equal((0, DirectBatch.SmallDraws), (strand.Begin, strand.End));
        Assert.Same(strand, batch.Strands[0]);
        Assert.False(batch.TryPublish());
        Assert.True(batch.TryFinish(DirectBatch.SmallDraws));
    }
}
