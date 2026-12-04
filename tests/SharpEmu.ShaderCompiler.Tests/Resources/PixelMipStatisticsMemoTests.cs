// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

[CollectionDefinition("PixelMipStatisticsMemo", DisableParallelization = true)]
public sealed class PixelMipStatisticsMemoCollection;

[Collection("PixelMipStatisticsMemo")]
public sealed class PixelMipStatisticsMemoTests
{
    private static ShaderResourcePlan PixelPlan() => Extract(Program(
        ScalarLoad(0, 0, 16, 8, 0), ScalarLoad(8, 0, 24, 4, 32), Image(16, "ImageSampleLz", 16, 24),
        ScalarLoad(24, 0, 16, 8, 48), ScalarLoad(32, 0, 24, 4, 80), Image(40, "ImageSampleLz", 16, 24),
        EndProgram(48)), userDataCount: 2, stage: ShaderStage.Pixel);

    private static (ResourceSnapshot Snapshot, ResourceSpecialization Specialization) Evaluate(
        ShaderResourcePlan plan, TestWordMemory memory, bool tablePhase, bool fresh = false)
    {
        var inputs = new ResourceRuntimeInputs
        {
            UserData = new uint[] { 0x1000, 0 }, ReadMemory = memory.Read, ReadCleanMemory = memory.Read,
            TablePhase = tablePhase ? static _ => { } : null,
        };
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        var ok = fresh
            ? ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization)
            : ResourceMaterializer.MaterializeFast(plan, inputs, ref snapshot, ref specialization, out _);
        Assert.True(ok);
        return (snapshot, specialization);
    }

    private static TestWordMemory SampledImages() => new()
    {
        Words = [
            0x20, 71u << 20, 3u | (3u << 14), 0x90000FAC, 0, 0, 0, 0, 0, 0, 0, 0,
            0x21, 71u << 20, 3u | (3u << 14), 0x90000FAC, 0, 0, 0, 0, 0, 0, 0, 0,
        ],
    };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void FlippingTheEnableBitMatchesFreshPixelSpecialization(bool startsEnabled, bool tablePhase)
    {
        var previous = ResourceMaterializer.RecordMipStatistics;
        try
        {
            ResourceMaterializer.RecordMipStatistics = true;
            var memory = SampledImages();
            var plan = PixelPlan();
            memory.Words[5] = startsEnabled ? ResourceSnapshot.MipStatisticsEnableWordMask : 0;
            Assert.Equal(startsEnabled, Evaluate(plan, memory, tablePhase).Specialization.Images[0].MipStatistics);
            memory.Words[5] ^= ResourceSnapshot.MipStatisticsEnableWordMask;
            var cached = Evaluate(plan, memory, tablePhase);
            var fresh = Evaluate(PixelPlan(), memory, tablePhase, fresh: true);
            Assert.Empty(cached.Specialization.ImageDescriptorGroups);
            Assert.Equal(!startsEnabled, fresh.Specialization.Images[0].MipStatistics);
            Assert.Equal(fresh.Specialization, cached.Specialization);

            memory.Words[6] = 37;
            var slotChange = Evaluate(plan, memory, tablePhase);
            Assert.Same(cached.Specialization, slotChange.Specialization);
            Assert.Equal(ResourceSnapshot.MipStatisticsOf(memory.Words[5], 37), slotChange.Snapshot.MipStatistics![0]);
        }
        finally
        {
            ResourceMaterializer.RecordMipStatistics = previous;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AResidentPixelMemoUsesTheCurrentRecordingMode(bool tablePhase)
    {
        var previous = ResourceMaterializer.RecordMipStatistics;
        try
        {
            var plan = PixelPlan();
            var memory = SampledImages();
            ResourceMaterializer.RecordMipStatistics = false;
            var off = Evaluate(plan, memory, tablePhase);
            memory.Words[5] = ResourceSnapshot.MipStatisticsEnableWordMask;
            Assert.Same(off.Specialization, Evaluate(plan, memory, tablePhase).Specialization);
            ResourceMaterializer.RecordMipStatistics = true;
            Assert.True(Evaluate(plan, memory, tablePhase).Specialization.Images[0].MipStatistics);
            ResourceMaterializer.RecordMipStatistics = false;
            Assert.False(Evaluate(plan, memory, tablePhase).Specialization.Images[0].MipStatistics);
        }
        finally
        {
            ResourceMaterializer.RecordMipStatistics = previous;
        }
    }
}
