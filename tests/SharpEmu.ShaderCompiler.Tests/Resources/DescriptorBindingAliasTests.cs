// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class DescriptorBindingAliasTests
{
    [Theory]
    [InlineData(8u, true)]
    [InlineData(7u, false)]
    public void GraphicsSamplersKeepIndependentBindingsWhenAllCopiesFit(uint samplerSlots, bool independent)
    {
        var program = Program(ScalarLoad(0, 0, 16, 8, 0), ScalarLoad(8, 0, 24, 4, 32),
            Image(16, "ImageSampleLz", 16, 24), ScalarLoad(24, 0, 24, 4, 48),
            Image(32, "ImageSampleLz", 16, 24), EndProgram(40));
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Pixel, Hash, 0, 2,
            stableImageLimits: new(16, 16, samplerSlots, 16, 32));
        var memory = new TestWordMemory { Words = new uint[0x10000 / 4] };
        ResourceTrackerTests.WriteImage(memory, 0x1000, ResourceTrackerTests.ImageDescriptor());
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0], memory.Read, memory.Read),
            ref snapshot, ref specialization));
        Assert.Equal(independent, specialization.SamplerDescriptorGroups.Count == 0);
        var old = specialization.Clone();
        old.SamplerDescriptorGroups.Clear();
        old.SamplerDescriptorGroups.AddRange([0u, 0u]);
        Assert.Equal(specialization, ResourceMaterializer.CanonicalPrewarm(plan, old));
        Assert.Equal(2, old.SamplerDescriptorGroups.Count);
        var info = ResourceMaterializer.ApplyTo(plan, specialization).Info;
        Assert.Equal(independent ? 2 : 1, BindingLayout.Allocate(info, [], false, true, false)
            .Find(DescriptorBindingKind.Samplers)!.Resources.Count);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(96)]
    public void SourceTableSharesBindingsAndSeparatesChangedDescriptors(int descriptorCount)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        for (uint index = 0; index < descriptorCount; index++)
        {
            var pc = index * 24;
            instructions.Add(ScalarLoad(pc, 0, 16, 8, (int)index * 48));
            instructions.Add(ScalarLoad(pc + 8, 0, 24, 4, (int)index * 48 + 32));
            instructions.Add(Image(pc + 16, "ImageSampleLz", 16, 24));
        }
        instructions.Add(EndProgram((uint)descriptorCount * 24));
        var plan = Extract(Program([.. instructions]), userDataCount: 2);
        Assert.Equal(descriptorCount, plan.Info.Images.Count);
        Assert.Equal(descriptorCount, plan.Info.Samplers.Count);
        var memory = new TestWordMemory { Words = new uint[0x10000 / 4] };
        for (var index = 0; index < descriptorCount; index++)
            ResourceTrackerTests.WriteImage(memory, 0x1000 + (ulong)index * 48, ResourceTrackerTests.ImageDescriptor());
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0], memory.Read, memory.Read), ref snapshot, ref specialization));
        var original = specialization.Clone();
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, [], false, true, false);
        Assert.Single(layout.Descriptors.Single(binding => ImageDescriptorBinding.ResourceClass(binding.Kind) == ImageResourceClass.Sampled).Resources);
        Assert.Single(layout.Find(DescriptorBindingKind.Samplers)!.Resources);
        Assert.All(resources.Info.ImageBindings, binding => Assert.Equal(0u, binding));
        Assert.Equal(original, specialization);
        Assert.Equal(original.GetHashCode(), specialization.GetHashCode());
        Compile(plan, resources);

        var lastDescriptor = (uint)descriptorCount - 1;
        memory.At(0x1000 + lastDescriptor * 48) += 1;
        memory.At(0x1000 + lastDescriptor * 48 + 32) = 1;
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0], memory.Read, memory.Read), ref snapshot, ref specialization));
        Assert.NotEqual(original, specialization);
        resources = ResourceMaterializer.ApplyTo(plan, specialization);
        layout = BindingLayout.Allocate(resources.Info, [], false, true, false);
        Assert.Equal(2, layout.Descriptors.Single(binding => ImageDescriptorBinding.ResourceClass(binding.Kind) == ImageResourceClass.Sampled).Resources.Count);
        Assert.Equal(new uint[] { 0, lastDescriptor }, layout.Find(DescriptorBindingKind.Samplers)!.Resources);
        Assert.Equal(lastDescriptor, resources.Info.GetCanonicalImageBinding(lastDescriptor));
        Compile(plan, resources);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    [InlineData(96)]
    public void MixedDepthSamplersKeepSnapshotCopiesBeyondTheFormerLimit(int descriptorCount)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        for (uint index = 0; index < descriptorCount; index++)
        {
            var pc = index * 32;
            instructions.Add(ScalarLoad(pc, 0, 16, 8, (int)index * 48));
            instructions.Add(ScalarLoad(pc + 8, 0, 24, 4, (int)index * 48 + 32));
            instructions.Add(Image(pc + 16, "ImageSampleLz", 16, 24));
            instructions.Add(Image(pc + 24, "ImageSampleCLz", 16, 24));
        }
        instructions.Add(EndProgram((uint)descriptorCount * 32));
        var plan = Extract(Program([.. instructions]), userDataCount: 2);
        Assert.Equal(descriptorCount, plan.Info.Samplers.Count);
        var memory = new TestWordMemory { Words = new uint[0x10000 / 4] };
        for (var index = 0; index < descriptorCount; index++)
        {
            var address = 0x1000 + (ulong)index * 48;
            var descriptor = ResourceTrackerTests.ImageDescriptor();
            descriptor[1] = 22u << 20;
            ResourceTrackerTests.WriteImage(memory, address, descriptor);
            memory.At(address + 32) = (uint)index;
        }
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0], memory.Read, memory.Read),
            ref snapshot, ref specialization));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        Assert.Equal(descriptorCount * 2, snapshot.Samplers.Length);
        Assert.Equal(snapshot.Samplers.Length, resources.Info.Samplers.Count);
        for (var index = 0; index < descriptorCount; index++)
        {
            Assert.Equal((uint)index, snapshot.Samplers[index][0]);
            Assert.Equal(snapshot.Samplers[index], snapshot.Samplers[index + descriptorCount]);
            Assert.False(resources.Info.Samplers[index].DepthCompare);
            Assert.True(resources.Info.Samplers[index + descriptorCount].DepthCompare);
        }
    }

    private static void Compile(ShaderResourcePlan plan, SpecializedResourceInfo resources)
    {
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(plan.Graph.Program, 0, 2), false, true, false);
        var request = new ShaderCompileRequest(plan, resources, layout);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out _, out var spirvError), spirvError);
    }

    // The images of an indirect table keep their own bindings, so equal words among them form no group: a table that
    // pads its candidates with null images keeps its program's specialization.
    [Fact]
    public void IndirectTableImagesTakeNoPartInGroups()
    {
        uint[] padding = [0, 0, 0, 0, 0, 0, 0, 0];
        uint[][] descriptors = [[1, 2, 3, 4, 5, 6, 7, 8], padding, padding];
        var plain = default(ImageSpecialization) with { IndirectRoot = DescriptorConstants.NoIndex };
        var member = plain with { IndirectRoot = 0 };
        Assert.Empty(DescriptorBindingAliases.Group(descriptors, [plain, member, member]));
        Assert.Equal(new uint[] { 0, 1, 1 }, DescriptorBindingAliases.Group(descriptors, [plain, plain, plain]));
    }

    [Fact]
    public void EqualWordsUnderDifferentViewsFormNoGroup()
    {
        uint[] words = [1, 2, 3, 4, 5, 6, 7, 8];
        uint[][] descriptors = [[9, 9, 9, 9, 9, 9, 9, 9], words, [.. words]];
        var flat = default(ImageSpecialization) with { IndirectRoot = DescriptorConstants.NoIndex, Dimension = ImageDimension.Dim2D };
        var volume = flat with { Dimension = ImageDimension.Dim3D };
        Assert.Empty(DescriptorBindingAliases.Group(descriptors, [flat, flat, volume]));
        Assert.Equal(new uint[] { 0, 1, 1 }, DescriptorBindingAliases.Group(descriptors, [flat, volume, volume]));
    }

    // Images that Apply would keep apart, being used differently, form no group: a dispatch whose sampled and storage images
    // happen to share a descriptor keys the same program, and so the same module, as one whose images differ.
    [Fact]
    public void EqualWordsUnderDifferentUsesFormNoGroup()
    {
        uint[] words = [1, 2, 3, 4, 5, 6, 7, 8];
        uint[][] descriptors = [[9, 9, 9, 9, 9, 9, 9, 9], words, [.. words]];
        var view = default(ImageSpecialization) with { IndirectRoot = DescriptorConstants.NoIndex };
        ImageResource sampled = new() { ResourceClass = ImageResourceClass.Sampled, Read = true };
        ImageResource storage = new() { ResourceClass = ImageResourceClass.Storage, Written = true };
        Assert.Empty(DescriptorBindingAliases.Group(descriptors, [view, view, view], [sampled, sampled, storage]));
        Assert.Equal(new uint[] { 0, 1, 1 }, DescriptorBindingAliases.Group(descriptors, [view, view, view], [storage, sampled, sampled]));
    }

    [Fact]
    public void EqualWordsKeepDifferentViewsAndSamplerModesSeparate()
    {
        var source = new ShaderResourceInfo
        {
            Images = [new() { ResourceClass = ImageResourceClass.Sampled }, new() { ResourceClass = ImageResourceClass.Storage }],
            Samplers = [new() { Source = 0 }, new() { Source = 1 }],
        };
        var info = source.Clone();
        info.Samplers[1].DepthCompare = true;
        var defaults = ResourceSpecialization.Default(source);
        var specialization = new ResourceSpecialization
        {
            Images = defaults.Images,
            ImageDescriptorGroups = [0, 0], SamplerDescriptorGroups = [0, 0],
        };
        DescriptorBindingAliases.Apply(info, source, specialization);
        Assert.Equal(new uint[] { 0, 1 }, info.ImageBindings);
        Assert.Equal(new uint[] { 0, 1 }, info.SamplerBindings);
    }
}
