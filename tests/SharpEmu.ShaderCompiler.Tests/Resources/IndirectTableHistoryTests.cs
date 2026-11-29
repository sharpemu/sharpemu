// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class IndirectTableHistoryTests
{
    private const uint NoIndex = DescriptorConstants.NoIndex;

    private static ImageSpecialization Image(uint root = NoIndex, uint iterations = 0, int compare = -1) =>
        new(ImageNumericClass.Float, ImageDimension.Dim2D, 1, 0, DescriptorConstants.IdentityImageSwizzle,
            root, iterations == 0 ? 0 : 100u, iterations, false, compare);

    // A table at image 1 with candidates more images after it; key capacity 1 << (iterations - 1).
    private static ResourceSpecialization Table(int candidates, uint iterations, params int[] compared)
    {
        var images = new List<ImageSpecialization> { Image(), Image(1, iterations) };
        for (var candidate = 0; candidate < candidates; candidate++)
        {
            images.Add(Image(1, compare: compared.Contains(candidate) ? 3 : -1));
        }

        return new ResourceSpecialization { Images = images };
    }

    [Fact]
    public void ASessionStartsAtTheLargestRecordedLayoutAndSmallerRecordsAreOutgrown()
    {
        const ulong hash = 0x1D1EC7AB1E000001;
        IndirectTableHistory.Note(hash, Table(8, 6));
        IndirectTableHistory.Note(hash, Table(64, 7));
        IndirectTableHistory.Note(hash, Table(16, 6));

        Assert.Equal((64, 64), IndirectTableHistory.Seed(hash, 1));
        Assert.Equal((0, 0), IndirectTableHistory.Seed(hash, 2));
        Assert.True(IndirectTableHistory.Outgrown(hash, Table(16, 7)));
        Assert.True(IndirectTableHistory.Outgrown(hash, Table(64, 6)));
        Assert.False(IndirectTableHistory.Outgrown(hash, Table(64, 7)));
        Assert.False(IndirectTableHistory.Outgrown(0x1D1EC7AB1E000002, Table(8, 6)));
    }

    [Fact]
    public void ARecordedTableTakesItsCandidatesInClassOrderWhereverTheComparedOneSat()
    {
        var early = ResourceMaterializer.CanonicalCandidateOrder(Table(8, 6, compared: 1));
        var late = ResourceMaterializer.CanonicalCandidateOrder(Table(8, 6, compared: 6));
        Assert.Equal(early, late);
        Assert.Equal(3, early.Images[^1].EmulatedCompareFunction);
        Assert.All(early.Images.Skip(2), image => Assert.Equal(1u, image.IndirectRoot));

        var sorted = Table(8, 6, compared: 7);
        Assert.Same(sorted, ResourceMaterializer.CanonicalCandidateOrder(sorted));
    }
}
