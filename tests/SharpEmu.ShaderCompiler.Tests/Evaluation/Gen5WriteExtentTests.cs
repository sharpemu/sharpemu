// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Evaluation;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Evaluation.EvaluationTestSupport;

namespace SharpEmu.ShaderCompiler.Tests.Evaluation;

public sealed class Gen5WriteExtentTests
{
    [Fact]
    public void TheMaskedCopyKernel_WritesExactlyItsLoadedCountOfWords()
    {
        const uint count = 30_000;
        var memory = CopyMemory(count, 1, [0x3C000000, 0x3C003C00, 3, 4]);
        var program = Gen5EvaluableProgram.Create(Decode(MaskedKernel));
        var request = CopyRequest(CopyUserData(4, 32_000, DwordBuffer(ControlAddress, 2)), 1000);

        var extent = Gen5WriteExtentAnalysis.Resolve(program, request, memory);

        Assert.True(Gen5WriteExtentAnalysis.MayBound(program));
        Assert.Equal(Gen5WriteExtentRefusal.None, extent.Refusal);
        Assert.Equal((DestinationAddress, (ulong)count * sizeof(uint)), (extent.Address, extent.ByteCount));
        Assert.Equal([0x3C000000u, 0x3C003C00u], extent.Fill!);
    }

    [Theory]
    [InlineData(0x3C000000u, 0x3C003C00u)]
    [InlineData(0xFFFFFFFFu, 0xFFFFFFFFu)]
    public void APredictedFill_HoldsTheWordsItsEvaluationWrites(uint even, uint odd)
    {
        var memory = CopyMemory(7_001, 1, [even, odd, 3, 4]);
        var program = Gen5EvaluableProgram.Create(Decode(MaskedKernel));
        var request = CopyRequest(CopyUserData(4, 32_000, DwordBuffer(ControlAddress, 2)), 300);

        var evaluated = Assert.IsType<Gen5DispatchPrediction>(Gen5DispatchEvaluator.Evaluate(program, request, memory).Prediction);
        var fill = Assert.IsType<Gen5DispatchPrediction>(Gen5WriteExtentAnalysis.PredictFill(program, request, memory));

        Assert.Equal((evaluated.Address, evaluated.Count, evaluated.Dense), (fill.Address, fill.Count, fill.Dense));
        Assert.Equal(evaluated.Words.ToArray(), fill.Words.ToArray());
    }

    [Fact]
    public void AFormattedRecordCopyAtTheThreadIndex_WritesEveryRecordOfItsDispatch()
    {
        uint[] copyKernel = [0xD7460004, 0x04010C0C, 0xE00C2000, 0x80000004, 0xBF8C3F70, 0xE01C2000, 0x80010004, 0xBF810000];
        var program = Gen5EvaluableProgram.Create(Decode(copyKernel));
        var request = CopyRequest(CopyUserData(6400, 6400), 100);

        var extent = Gen5WriteExtentAnalysis.Resolve(program, request, new EvaluationMemory());

        Assert.False(program.IsEvaluable);
        Assert.True(Gen5WriteExtentAnalysis.MayBound(program));
        Assert.True(extent.Dense);
        Assert.Equal((DestinationAddress, 6400ul * sizeof(uint)), (extent.Address, extent.ByteCount));
        Assert.Null(extent.Fill);

        // Behind the records of a descriptor that bounds the index alone an offset still reaches memory.
        var data = CopyUserData(6400, 6000);
        Assert.Equal(Gen5WriteExtentLoss.OutOfBounds, Gen5WriteExtentAnalysis.Resolve(program, CopyRequest(data, 100), new EvaluationMemory()).Loss);
        data[7] |= 1u << 28;
        Assert.False(Gen5WriteExtentAnalysis.Resolve(program, CopyRequest(data, 100), new EvaluationMemory()).Bounded);
    }
}
