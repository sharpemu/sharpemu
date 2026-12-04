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
        Assert.Equal((0u, false, false), (words.FilterMode, words.ForceDegamma, words.SkipDegamma));

        var flags = Words((1u << 20) | (2u << 29) | (1u << 31));
        Assert.Equal((2u, true, true), (flags.FilterMode, flags.ForceDegamma, flags.SkipDegamma));
    }

    // FORCE_DEGAMMA (word 0 bit 20) and SKIP_DEGAMMA (bit 31) are reported by name; other bits of the word ask for neither.
    [Theory]
    [InlineData(0u, null)]
    [InlineData(0x6000_FFFFu, null)]
    [InlineData(1u << 20, "FORCE_DEGAMMA")]
    [InlineData(1u << 31, "SKIP_DEGAMMA")]
    [InlineData((1u << 20) | (1u << 31) | (2u << 29), "FORCE_DEGAMMA and SKIP_DEGAMMA")]
    public void DegammaRequest_NamesTheConversionsADescriptorAsksFor(uint word0, string? expected) =>
        Assert.Equal(expected, SamplerStore.DegammaRequest(Words(word0)));

    // FILTER_MODE (word 0 bits 30:29) as the Vulkan reduction: a comparison keeps the weighted average Vulkan requires
    // with it, an integer view is point-sampled, and the reserved encoding is the default blend.
    [Theory]
    [InlineData(0u, false, false, Silk.NET.Vulkan.SamplerReductionMode.WeightedAverage)]
    [InlineData(1u, false, false, Silk.NET.Vulkan.SamplerReductionMode.Min)]
    [InlineData(2u, false, false, Silk.NET.Vulkan.SamplerReductionMode.Max)]
    [InlineData(3u, false, false, Silk.NET.Vulkan.SamplerReductionMode.WeightedAverage)]
    [InlineData(1u, true, false, Silk.NET.Vulkan.SamplerReductionMode.WeightedAverage)]
    [InlineData(2u, false, true, Silk.NET.Vulkan.SamplerReductionMode.WeightedAverage)]
    public void ReductionMode_FollowsTheFilterMode(uint filterMode, bool integerView, bool depthCompare, Silk.NET.Vulkan.SamplerReductionMode expected)
    {
        var words = Words((filterMode << 29) | (depthCompare ? 3u << 12 : 0), 0, (1u << 22) | (1u << 20));
        Assert.Equal(expected, SamplerStore.ReductionMode(words, integerView, depthCompare));
    }

    [Theory]
    [InlineData(0u, 0u, 0f)]
    [InlineData(1u, 1u, 0.00390625f)]
    [InlineData(1u, 0x1FFFu, 31.99609375f)]
    [InlineData(1u, 0x2000u, -32f)]
    [InlineData(2u, 0x3FFFu, -0.00390625f)]
    public void AnisotropicSamplerPreservesMipSelectionAndSignedBias(uint mip, uint bias, float expected)
    {
        var words = Words(3u << 9, 0xABC123, (mip << 26) | (3u << 22) | (3u << 20) | bias);
        var info = SamplerStore.DescribeSampler(words, false, false);
        Assert.True(info.AnisotropyEnable);
        Assert.Equal(mip == 2 ? Silk.NET.Vulkan.SamplerMipmapMode.Linear : Silk.NET.Vulkan.SamplerMipmapMode.Nearest, info.MipmapMode);
        Assert.Equal(mip == 0 ? 0f : 0x123 / 256f, info.MinLod);
        Assert.Equal(mip == 0 ? 0f : 0xABC / 256f, info.MaxLod);
        Assert.Equal(expected, info.MipLodBias);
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

        // The reserved ratio encodings clamp to 16x like hardware instead of failing.
        Assert.NotEqual(0UL, store.GetSampler(Words(5u << 9, 0, (3u << 22) | (3u << 20)), false).Handle);
        Assert.Empty(fatal.Messages);
        Assert.Equal(6, store.Count);
        _vulkan.AssertNoValidationMessages();
    }
}
