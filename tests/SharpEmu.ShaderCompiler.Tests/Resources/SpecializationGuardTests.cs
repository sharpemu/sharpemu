// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class SpecializationGuardTests
{
    [Theory]
    [InlineData(0xFFFF, false)]
    [InlineData(0x10000, true)]
    public void AStoreReportsItsPagesInABufferFromOneMegabyteOn(uint records, bool reports)
    {
        var plan = Extract(Program(BufferStore(0, 0), EndProgram(8)), userDataCount: 4);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x8000, 16u << 16, records, 0xFAC]), ref snapshot, ref specialization));
        Assert.Equal(reports, Assert.Single(specialization.Buffers).ReportsPages);
    }

    // A driver can take a minute for a module of a long program, so a buffer that grows past a megabyte must not ask for another.
    [Fact]
    public void ALongProgramHasOneModuleForSmallAndLargeBuffers()
    {
        var code = Enumerable.Range(0, ResourceMaterializer.LongProgramInstructions).Select(index => Nop(8 + (uint)index * 4)).ToArray();
        var plan = Extract(Program([BufferStore(0, 0), .. code, EndProgram(8 + (uint)code.Length * 4)]), userDataCount: 4);
        uint[] small = [0x8000, 16u << 16, 0xFFFF, 0xFAC], large = [0x8000, 16u << 16, 0x10000, 0xFAC], odd = [0x8002, 16u << 16, 0x10000, 0xFAC];
        var specializations = new[] { small, large, odd }.Select(words =>
        {
            var snapshot = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            Assert.True(ResourceMaterializer.Materialize(plan, Inputs(words), ref snapshot, ref specialization));
            return specialization.Clone();
        }).ToArray();
        Assert.True(Assert.Single(specializations[0].Buffers).ReportsPages);
        Assert.Equal(specializations[0], specializations[1]);
        Assert.Equal(specializations[0], specializations[2]);

        // The module reads whether the range is reported.
        var resources = ResourceMaterializer.ApplyTo(plan, specializations[0]);
        var layout = BindingLayout.Allocate(resources.Info, [], usesGlobalDataShare: false, usesFlattenedTable: false, usesShaderBase: false);
        var data = new uint[layout.ShaderDataDwordCount];
        Assert.Equal([0u, 0x2000u, 0u], new[] { small, large, odd }.Select(words =>
        {
            layout.WriteBufferFormats(data, resources.Info.Buffers, [words]);
            return data[layout.BufferFormatsDword];
        }));

        // A recorded list from before names the module the program has now.
        var recorded = specializations[0].Clone();
        recorded.Buffers[0] = recorded.Buffers[0] with { ReportsPages = false };
        Assert.Equal(specializations[0], ResourceMaterializer.CanonicalPrewarm(plan, recorded));
    }

    [Theory]
    [InlineData(1, 64, 60, false, false)] // The access ends with its record.
    [InlineData(1, 64, 64, false, true)]
    [InlineData(1, 64, 0, true, true)]
    [InlineData(1, 0, 64, true, false)]
    [InlineData(0, 64, 64, true, false)]
    public void AnIndexIsCheckedWhereTheDescriptorLetsOffsetsPassTheirRecord(uint mode, uint stride, int offset, bool register, bool checks)
    {
        var plan = Extract(Program(BufferAccess(0, "BufferStoreDword", 0, offset, indexEnabled: true, offsetEnabled: register), EndProgram(8)), userDataCount: 4);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x8000, stride << 16, 4, mode << 28 | 0xFAC]), ref snapshot, ref specialization));
        Assert.Equal(checks, Assert.Single(specialization.Buffers).ChecksIndex);
        Assert.Equal(checks, Assert.Single(ResourceMaterializer.ApplyTo(plan, specialization).Info.Buffers).RecordSlot == 0);
    }

    // The element of a formatted access is as large as its format, and a byte is one byte. These all end in their record.
    [Theory]
    [InlineData("BufferLoadFormatXyzw", 4u, 4u, 0, 56u)]
    [InlineData("BufferLoadFormatXyzw", 4u, 16u, 12, 56u)]
    [InlineData("BufferLoadFormatXyzw", 4u, 8u, 0, 71u)]
    [InlineData("BufferLoadUbyte", 1u, 4u, 3, 20u)]
    public void AnAccessThatEndsWithItsRecordNeedsNoCheckOfItsIndex(string opcode, uint dwords, uint stride, int offset, uint format)
    {
        var plan = Extract(Program(BufferAccess(0, opcode, 0, offset, dwords, indexEnabled: true), EndProgram(8)), userDataCount: 4);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x8000, stride << 16, 64, 1u << 28 | format << 12 | 0xFAC]), ref snapshot, ref specialization));
        Assert.False(Assert.Single(specialization.Buffers).ChecksIndex);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public void EveryBufferBitMatchesFullSpecialization(bool formatted, bool stored, bool indexed)
    {
        var plan = Extract(Program(!stored ? BufferLoad(0, 0, formatted: formatted)
            : BufferAccess(0, "BufferStoreDword", 0, indexEnabled: indexed, offsetEnabled: indexed), EndProgram(8)), userDataCount: 4);
        uint[] original = [0x8000, 16u << 16, 64, 0xFAC];
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(original), ref snapshot, ref specialization));
        var guard = Assert.IsType<ResourceMaterializer.SpecializationGuard>(plan.SpecializationGuard);
        for (var word = 0; word < 4; word++)
        for (var bit = 0; bit < 32; bit++)
        {
            var changed = original.ToArray();
            changed[word] ^= 1u << bit;
            plan.SpecializationGuard = guard;
            Assert.True(ResourceMaterializer.Materialize(plan, Inputs(changed), ref snapshot, ref specialization));
            var actual = snapshot;
            var actualSpecialization = specialization;
            plan.SpecializationGuard = null;
            Assert.True(ResourceMaterializer.Materialize(plan, Inputs(changed), ref snapshot, ref specialization));
            Assert.Equal(specialization, actualSpecialization);
            Assert.Equal(snapshot.Buffers.SelectMany(words => words), actual.Buffers.SelectMany(words => words));
            Assert.Equal(snapshot.FlattenedResourceTable, actual.FlattenedResourceTable);
        }
    }

    [Fact]
    public void ImageAndSamplerChangesRecheckPayloadsAndAliases()
    {
        var plan = Extract(Program(Image(0, "ImageSample", 0, 16), Image(8, "ImageSample", 8, 16), EndProgram(16)), userDataCount: 20);
        var image = ResourceTrackerTests.ImageDescriptor();
        uint[] original = [.. image, .. image, 0, 0, 0, 0];
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(original), ref snapshot, ref specialization));
        var guard = Assert.IsType<ResourceMaterializer.SpecializationGuard>(plan.SpecializationGuard);
        var oldWords = snapshot.Images.SelectMany(words => words).ToArray();
        var previous = snapshot;
        foreach (var word in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 16, 17, 18, 19 })
        {
            var changed = original.ToArray();
            changed[word] ^= 1;
            plan.SpecializationGuard = guard;
            var actualSuccess = ResourceMaterializer.Materialize(plan, Inputs(changed), ref snapshot, ref specialization);
            var actual = snapshot;
            var actualSpecialization = specialization;
            plan.SpecializationGuard = null;
            var expectedSuccess = ResourceMaterializer.Materialize(plan, Inputs(changed), ref snapshot, ref specialization);
            Assert.Equal(expectedSuccess, actualSuccess);
            if (!expectedSuccess) continue;
            Assert.Equal(specialization, actualSpecialization);
            Assert.Equal(snapshot.Images.SelectMany(words => words), actual.Images.SelectMany(words => words));
            Assert.Equal(snapshot.Samplers.SelectMany(words => words), actual.Samplers.SelectMany(words => words));
        }
        Assert.Equal(oldWords, previous.Images.SelectMany(words => words));
    }

    [Fact]
    public void ConcurrentMaterializationsDoNotShareMutableOutputs()
    {
        var plan = Extract(Program(BufferLoad(0, 0), EndProgram(8)), userDataCount: 4);
        Parallel.For(0, 128, index =>
        {
            var snapshot = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            uint[] words = [(uint)(0x8000 + index * 4096), (uint)(index % 4) << 16, 64, 0];
            Assert.True(ResourceMaterializer.Materialize(plan, Inputs(words), ref snapshot, ref specialization));
            Assert.Equal(words, Assert.Single(snapshot.Buffers));
            // The stride does not reach the specialization.
            Assert.Equal(new BufferSpecialization(DescriptorConstants.InvalidFormat, DescriptorConstants.IdentityDestinationSelect),
                Assert.Single(specialization.Buffers));
            specialization.Buffers.Clear();
        });
    }
}
