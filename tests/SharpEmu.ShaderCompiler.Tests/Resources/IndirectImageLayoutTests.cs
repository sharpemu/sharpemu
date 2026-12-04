// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class IndirectImageLayoutTests
{
    [Fact]
    public void MovingTheColorCandidateKeepsTheModuleLayoutAndEveryKeyReadsItsOriginalImage()
    {
        var depth = new ImageSpecialization(ImageNumericClass.Float, ImageDimension.Dim2DArray, 1, 0, 0, 0, 0, 0, false);
        var color = depth with { EmulatedCompareFunction = 3 };
        List<ImageSpecialization> images = [depth with { IndirectSearchIterations = 2 }, color, depth];
        uint[][] words = [[10], [20], [30]];
        uint[] mapping = [4, 0, 0, 5, 2, 9, 1, 33, 1];
        IndirectImageLayout.Order(images, 1, words, mapping);
        Assert.Equal(new[] { depth with { IndirectSearchIterations = 2 }, depth, color }, images);
        Assert.Equal(new uint[] { 4, 0, 0, 5, 1, 9, 2, 33, 2 }, mapping);
        Assert.Equal(new uint[] { 10, 30, 20, 20 }, new[] { words[mapping[2]][0], words[mapping[4]][0], words[mapping[6]][0], words[mapping[8]][0] });
        var recorded = new List<ImageSpecialization> { images[0], color, depth };
        IndirectImageLayout.Order(recorded, 1, null, null);
        Assert.Equal(images, recorded);
    }
}
