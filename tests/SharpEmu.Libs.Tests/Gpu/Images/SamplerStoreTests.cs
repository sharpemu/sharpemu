// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

[Collection(SchedulingStateCollection.Name)]
public sealed class SamplerStoreTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public SamplerStoreTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    private static SamplerDescriptorWords Words(uint word0, uint word1 = 0, uint word2 = 0, uint word3 = 0) => new([word0, word1, word2, word3]);

    [Fact]
    public void Accessors_DecodeTheDescriptorFields()
    {
        var words = Words(1 | (2u << 3) | (3u << 6) | (3u << 9) | (5u << 12) | (1u << 15), 0x00ABC123, (1u << 26) | (2u << 22) | (3u << 20) | 0x1FFF, (2u << 30) | 7);
        Assert.Equal((1u, 2u, 3u), (words.ClampX, words.ClampY, words.ClampZ));
        Assert.Equal(3u, words.MaxAnisotropyRatio);
        Assert.Equal(5u, words.DepthCompareFunction);
        Assert.True(words.ForceUnnormalizedCoordinates);
        Assert.Equal((0x123u, 0xABCu), (words.MinLod, words.MaxLod));
        Assert.Equal((0x1FFFu, 3u, 2u, 1u), (words.LodBias, words.MagnifyFilter, words.MinifyFilter, words.MipFilter));
        Assert.Equal((7u, 2u), (words.BorderColorIndex, words.BorderColorType));
    }

    [Fact]
    public void FilterMode_DecodesWord0Bits29To30()
    {
        Assert.Equal(0u, Words(0).FilterMode);
        Assert.Equal((uint)SamplerFilterMode.Min, Words(1u << 29).FilterMode);
        Assert.Equal((uint)SamplerFilterMode.Max, Words(2u << 29 | 0x1FFF).FilterMode);
        Assert.Equal(3u, Words(0xFFFFFFFF).FilterMode);
    }

    [Fact]
    public void GetSampler_CachesByTheFourWordsAndTheViewClass()
    {
        if (!GatePrerequisites.Ready(_vulkan, samplerAnisotropy: true)) return;
        using var fatal = new FatalScope();
        using var store = new SamplerStore(_vulkan.DeviceInfo);
        var linear = Words(0, 0, (1u << 22) | (1u << 20));
        var first = store.GetSampler(linear, false);
        Assert.NotEqual(0UL, first.Handle);
        Assert.Equal(first, store.GetSampler(linear, false));
        Assert.Equal(1, store.Count);

        var anisotropic = Words(2u << 9, 0, (3u << 22) | (3u << 20) | (2u << 26));
        Assert.NotEqual(first, store.GetSampler(anisotropic, false));
        var unnormalized = Words(1u << 15, 0, (1u << 22) | (1u << 20) | (2u << 26));
        Assert.NotEqual(first, store.GetSampler(unnormalized, false));
        var tableBorder = Words(4, 0, 0, (3u << 30) | 5);
        Assert.NotEqual(0UL, store.GetSampler(tableBorder, false).Handle);
        Assert.Equal(4, store.Count);

        // An integer view gets its own sampler: integer border, no filtering.
        Assert.NotEqual(first, store.GetSampler(linear, true));
        Assert.Equal(5, store.Count);

        // A min reduction over a view format without SAMPLED_IMAGE_FILTER_MINMAX gets its own blend sampler.
        var min = Words(1u << 29, 0, (1u << 22) | (1u << 20));
        var reduced = store.GetSampler(min, false);
        Assert.NotEqual(reduced, store.GetSampler(min, false, minmaxFilterable: false));
        Assert.Equal(7, store.Count);

        // The reserved ratio encodings clamp to 16x like hardware instead of failing.
        Assert.NotEqual(0UL, store.GetSampler(Words(5u << 9, 0, (3u << 22) | (3u << 20)), false).Handle);
        Assert.Empty(fatal.Messages);
        Assert.Equal(8, store.Count);
        _vulkan.AssertNoValidationMessages();
    }
}
