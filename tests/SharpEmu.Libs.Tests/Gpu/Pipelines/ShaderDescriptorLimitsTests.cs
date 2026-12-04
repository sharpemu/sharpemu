// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

public sealed unsafe class ShaderDescriptorLimitsTests
{
    [Fact]
    public void BindlessHeapReservesTheOrdinaryBindingsBeforeAllocatingPhysicalSlots()
    {
        var limits = new PhysicalDeviceDescriptorIndexingProperties
        {
            MaxDescriptorSetUpdateAfterBindSampledImages = 32, MaxPerStageDescriptorUpdateAfterBindSampledImages = 30,
            MaxDescriptorSetUpdateAfterBindSamplers = 16, MaxPerStageDescriptorUpdateAfterBindSamplers = 17,
            MaxDescriptorSetUpdateAfterBindStorageImages = 8, MaxPerStageDescriptorUpdateAfterBindStorageImages = 8,
            MaxDescriptorSetUpdateAfterBindStorageBuffers = 8, MaxPerStageDescriptorUpdateAfterBindStorageBuffers = 8,
            MaxPerStageUpdateAfterBindResources = 100,
        };
        var ordinary = new StableImageDescriptorLimits(5, 2, 3, 3, 20);
        Assert.False(ShaderDescriptorLimits.FitsAlongsideHeap(ordinary, limits, 30, 16));
        Assert.Equal((25u, 13u, true), ShaderDescriptorLimits.SizeBindlessHeap(ordinary, limits, 30, 16));
        Assert.Equal((20u, 10u, true), ShaderDescriptorLimits.SizeBindlessHeap(ordinary, limits, 20, 10));
        limits.MaxDescriptorSetUpdateAfterBindStorageBuffers = 3;
        Assert.Equal((30u, 16u, false), ShaderDescriptorLimits.SizeBindlessHeap(ordinary, limits, 30, 16));
    }

    [Fact]
    public void BindlessAdmissionIncludesTheOrdinarySetAndHeapFeedback()
    {
        var limits = new PhysicalDeviceDescriptorIndexingProperties
        {
            MaxDescriptorSetUpdateAfterBindSampledImages = 9, MaxPerStageDescriptorUpdateAfterBindSampledImages = 9,
            MaxDescriptorSetUpdateAfterBindSamplers = 5, MaxPerStageDescriptorUpdateAfterBindSamplers = 5,
            MaxDescriptorSetUpdateAfterBindStorageImages = 2, MaxPerStageDescriptorUpdateAfterBindStorageImages = 2,
            MaxDescriptorSetUpdateAfterBindStorageBuffers = 4, MaxPerStageDescriptorUpdateAfterBindStorageBuffers = 4,
            MaxPerStageUpdateAfterBindResources = 20,
        };
        var ordinary = new StableImageDescriptorLimits(5, 2, 3, 3, 10);
        Assert.True(ShaderDescriptorLimits.FitsAlongsideHeap(ordinary, limits, 4, 2));
        limits.MaxPerStageUpdateAfterBindResources--;
        Assert.False(ShaderDescriptorLimits.FitsAlongsideHeap(ordinary, limits, 4, 2));
        limits.MaxPerStageUpdateAfterBindResources++;
        limits.MaxDescriptorSetUpdateAfterBindStorageBuffers--;
        Assert.False(ShaderDescriptorLimits.FitsAlongsideHeap(ordinary, limits, 4, 2));
    }

    [Fact]
    public void GraphicsHeapAdmissionReservesBothStagesAcrossTheLayout()
    {
        var stage = new StableImageDescriptorLimits(5, 2, 3, 3, 10);
        var limits = new PhysicalDeviceDescriptorIndexingProperties
        {
            MaxPerStageDescriptorUpdateAfterBindSampledImages = 9, MaxDescriptorSetUpdateAfterBindSampledImages = 14,
            MaxPerStageDescriptorUpdateAfterBindStorageImages = 2, MaxDescriptorSetUpdateAfterBindStorageImages = 4,
            MaxPerStageDescriptorUpdateAfterBindSamplers = 5, MaxDescriptorSetUpdateAfterBindSamplers = 8,
            MaxPerStageDescriptorUpdateAfterBindStorageBuffers = 4, MaxDescriptorSetUpdateAfterBindStorageBuffers = 7,
            MaxPerStageUpdateAfterBindResources = 20,
        };
        Assert.True(ShaderDescriptorLimits.FitsAlongsideHeap(stage, limits, 4, 2, ordinaryStages: 2));
        limits.MaxDescriptorSetUpdateAfterBindSampledImages--;
        Assert.False(ShaderDescriptorLimits.FitsAlongsideHeap(stage, limits, 4, 2, ordinaryStages: 2));
        Assert.True(ShaderDescriptorLimits.FitsAlongsideHeap(stage, limits, 4, 2));
    }

    [Fact]
    public void StableComputeBudgetUsesPerStagePerSetAndPoolLimits()
    {
        var limits = new PhysicalDeviceLimits
        {
            MaxPerStageDescriptorSampledImages = 16, MaxDescriptorSetSampledImages = 32,
            MaxPerStageDescriptorStorageImages = 32, MaxDescriptorSetStorageImages = 8,
            MaxPerStageDescriptorSamplers = uint.MaxValue, MaxDescriptorSetSamplers = uint.MaxValue,
            MaxPerStageDescriptorStorageBuffers = uint.MaxValue, MaxDescriptorSetStorageBuffers = uint.MaxValue,
            MaxPerStageResources = 27,
        };
        var budget = ShaderDescriptorLimits.ComputeImageLimits(limits);
        Assert.Equal(16u, budget.SampledImages);
        Assert.Equal(8u, budget.StorageImages);
        Assert.Equal(DescriptorHeap.PoolCapacity.Samplers, budget.Samplers);
        Assert.Equal(DescriptorHeap.PoolCapacity.StorageBuffers, budget.StorageBuffers);
        Assert.Equal(27u, budget.Resources);
        limits.MaxPerStageDescriptorSampledImages = limits.MaxDescriptorSetSampledImages = uint.MaxValue;
        limits.MaxPerStageDescriptorStorageImages = limits.MaxDescriptorSetStorageImages = uint.MaxValue;
        budget = ShaderDescriptorLimits.ComputeImageLimits(limits);
        Assert.Equal(DescriptorHeap.PoolCapacity.SampledImages, budget.SampledImages);
        Assert.Equal(DescriptorHeap.PoolCapacity.StorageImages, budget.StorageImages);
    }

    // The two stages of a pipeline built whole share one set and one pool, so each takes half of both.
    [Fact]
    public void StableGraphicsBudgetHalvesTheSetAndPoolLimits()
    {
        var limits = new PhysicalDeviceLimits
        {
            MaxPerStageDescriptorSampledImages = 16, MaxDescriptorSetSampledImages = 24,
            MaxPerStageDescriptorStorageImages = 4, MaxDescriptorSetStorageImages = 64,
            MaxPerStageDescriptorSamplers = uint.MaxValue, MaxDescriptorSetSamplers = uint.MaxValue,
            MaxPerStageDescriptorStorageBuffers = uint.MaxValue, MaxDescriptorSetStorageBuffers = uint.MaxValue,
            MaxPerStageResources = 27,
        };
        var budget = ShaderDescriptorLimits.GraphicsImageLimits(limits);
        Assert.Equal(12u, budget.SampledImages);
        Assert.Equal(4u, budget.StorageImages);
        Assert.Equal(DescriptorHeap.PoolCapacity.Samplers / 2, budget.Samplers);
        Assert.Equal(DescriptorHeap.PoolCapacity.StorageBuffers / 2, budget.StorageBuffers);
        Assert.Equal(27u, budget.Resources);
    }

    [Fact]
    public void CountsPhysicalDescriptorsAcrossBindingsAndStages()
    {
        var limits = new PhysicalDeviceLimits
        {
            MaxPerStageDescriptorSampledImages = 96, MaxDescriptorSetSampledImages = 128,
            MaxPerStageDescriptorSamplers = 8, MaxDescriptorSetSamplers = 16,
            MaxPerStageResources = 96,
        };
        DescriptorSetLayoutBinding[] bindings =
        [
            new(0, DescriptorType.SampledImage, 87, ShaderStageFlags.ComputeBit),
            new(1, DescriptorType.Sampler, 5, ShaderStageFlags.ComputeBit),
        ];
        ShaderDescriptorLimits.Validate(bindings, limits);
        bindings[0].DescriptorCount = 97;
        Assert.Contains("count=97 limit=96", Assert.Throws<InvalidOperationException>(() => ShaderDescriptorLimits.Validate(bindings, limits)).Message);
        bindings[0].DescriptorCount = 87;
        bindings[1] = new(1, DescriptorType.SampledImage, 50, ShaderStageFlags.FragmentBit);
        Assert.Contains("scope=pipeline", Assert.Throws<InvalidOperationException>(() => ShaderDescriptorLimits.Validate(bindings, limits)).Message);
    }
}
