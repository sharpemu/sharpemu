// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class ResourceMaterializerTests
{
    private const uint Format32Float = 22;
    private const uint Format32Sint = 21;
    private const uint Format11x2x10Uint = 34;
    private const uint Format8x2Uscaled = 16;
    private const uint ImageType2D = 9;

    // A sampled image whose material key a shifted selector reaches is a heap record when the bindless heap is set, as
    // without the shifted form; only a host without the heap enumerates its material table.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShiftIndexedSampledImagesAreHeapRecordsWithTheHeap(bool bindlessHeap)
    {
        var original = ResourceTrackerTests.IndirectImageProgram(false, laneKey: true);
        var program = Program(original.Instructions.Select(i =>
            i.Opcode == "SMulI32" ? Sop2(i.Pc, "SLshlB32", 10, Gen5Operand.Scalar(9), Operand(2)) : i).ToArray());
        var plan = Extract(program, bindlessNullDescriptors: true, bindlessHeap: bindlessHeap);
        Assert.Equal(bindlessHeap ? 0 : 1, plan.IndirectImages.Count);
        Assert.Equal(bindlessHeap ? 1 : 0, plan.HeapRecords.Count);
        // The multiplied selector keeps its table with the heap set.
        Assert.Single(Extract(original, bindlessNullDescriptors: true, bindlessHeap: true).IndirectImages);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(4u)]
    public void ShiftIndexedStorageImagesReadTheSelectedTableEntries(uint stride)
    {
        var original = ResourceTrackerTests.IndirectImageProgram(false, laneKey: true);
        var instructions = original.Instructions.Select(i => i.Opcode switch
        {
            "SMulI32" => Sop2(i.Pc, "SLshlB32", 10, Gen5Operand.Scalar(9), Operand(2)),
            "ImageSample" => Image(i.Pc, "ImageStore", 16),
            _ => i,
        }).ToArray();
        var program = Program(instructions);
        // The bindless heap serves sampled images only: a stored image keeps the table with the heap set too.
        Assert.Single(Extract(program, bindlessNullDescriptors: true, bindlessHeap: true).IndirectImages);
        var plan = Extract(program, bindlessNullDescriptors: true);
        Assert.Single(plan.IndirectImages);
        Assert.Empty(plan.NullBindlessDescriptorPcs);
        uint[] userData = [0x1000, stride << 16, stride == 0 ? 12u : 3u, 0, 0x2000, 32u << 16, 3, 0, 0];
        var memory = ResourceTrackerTests.LinearMemory();
        memory.At(0x1004) = 2;
        memory.At(0x1008) = 1;
        var first = ResourceTrackerTests.ImageDescriptor();
        var second = first.ToArray();
        second[0]++;
        ResourceTrackerTests.WriteImage(memory, 0x2020, first);
        ResourceTrackerTests.WriteImage(memory, 0x2040, second);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData, readCleanMemory: memory.Read),
            ref snapshot, ref specialization));
        Assert.Contains(snapshot.Images, words => words.SequenceEqual(first));
        Assert.Contains(snapshot.Images, words => words.SequenceEqual(second));
        Assert.Contains(specialization.Images, image => image.IndirectSearchIterations > 0);
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 64),
            usesGlobalDataShare: false, usesFlattenedTable: true, usesShaderBase: false);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(new ShaderCompileRequest(plan, resources, layout), out var shader, out var error), error);
        Assert.Contains((ushort)SpirvOp.ImageWrite, new SpirvModuleInspector(shader.Spirv).Opcodes);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(64)]
    [InlineData(65)]
    public void MaterialImageCapacityPreservesTheLimitAndPublishedState(int distinctCount)
    {
        var plan = Extract(ResourceTrackerTests.IndirectImageProgram(false));
        uint[] userData = [0x1000, 224 << 16, (uint)distinctCount, 0, 0x10000, 16 << 16, (uint)distinctCount * 2, 0, 7];
        var memory = new TestWordMemory { Words = new uint[0x11000 / 4] };
        for (var index = 0; index < distinctCount; index++)
        {
            memory.At(0x1000 + (ulong)index * 224 + 4) = (uint)index;
            var descriptor = ResourceTrackerTests.ImageDescriptor();
            descriptor[0] += (uint)index;
            ResourceTrackerTests.WriteImage(memory, 0x10000 + (ulong)index * 32, descriptor);
        }
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        var previousSnapshot = snapshot;
        var previousSpecialization = specialization;
        var success = ResourceMaterializer.Materialize(plan, Inputs(userData, readCleanMemory: memory.Read),
            ref snapshot, ref specialization, out var failure);
        Assert.Equal(distinctCount <= ShaderResourceInfo.MaxIndirectImageCandidates, success);
        if (success)
        {
            Assert.Equal(ResourceMaterializationFailure.None, failure);
            Assert.Equal(distinctCount, snapshot.Images.Length);
        }
        else
        {
            Assert.Equal(ResourceMaterializationFailure.ImageCapacityExceeded, failure);
            Assert.Same(previousSnapshot, snapshot);
            Assert.Same(previousSpecialization, specialization);
        }
    }

    [Theory]
    [InlineData(20u, 1u, true)]
    [InlineData(21u, 1u, true)]
    [InlineData(62u, 3u, true)]
    [InlineData(63u, 3u, true)]
    [InlineData(64u, 3u, true)]
    [InlineData(62u, 1u, false)]
    [InlineData(20u, 3u, false)]
    [InlineData(5u, 1u, true)]
    [InlineData(5u, 3u, false)]
    [InlineData(6u, 1u, false)]
    [InlineData(22u, 1u, true, "ImageAtomicFmax")]
    [InlineData(22u, 1u, true)]
    [InlineData(64u, 1u, false)]
    [InlineData(13u, 1u, false, "ImageAtomicFmax")]
    [InlineData(5u, 1u, false, "ImageAtomicFmax")]
    [InlineData(5u, 1u, false, "ImageAtomicFmin")]
    public void AtomicImageOfAFormatWithoutItsTexelWidthIsBoundAsNull(uint format, uint dmask, bool supported,
        string opcode = "ImageAtomicUmax")
    {
        // One data dword is an atomic on a 32 bit texel (formats 20 and 21, R32_UINT and R32_SINT, or a 32-bit float
        // format such as 22, 32_FLOAT), which an R32_UINT storage view addresses; two are an atomic on a 64 bit texel
        // (formats 62 to 64, 32_32). A width and a format that do not match bind a null storage image of that width, as
        // a one-dword atomic on 32_32_FLOAT (64) or 16_FLOAT (13) does. A direct R8_UINT resource instead uses a software
        // byte read-modify-write, which has no float atomics.
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        uint[] words = [0x1000, format << 20, 3 | (3 << 14), 0xFAC | (1u << 16) | (ImageType2D << 28), 0, 0, 0, 0];
        for (uint dword = 0; dword < 8; dword++)
        {
            instructions.Add(MoveScalar(pc, 16 + dword, words[dword]));
            pc += 8;
        }

        for (uint register = 1; register <= 3; register++)
        {
            instructions.Add(MoveVector(pc, register, 0));
            pc += 8;
        }

        instructions.Add(Image(pc, opcode, 16, vectorAddress: 1, dmask: dmask));
        pc += 8;
        instructions.Add(EndProgram(pc));
        var plan = Extract(Program([.. instructions]));
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        var success = ResourceMaterializer.Materialize(
            plan, Inputs([]), ref snapshot, ref specialization, out var failure);

        Assert.True(success);
        Assert.Equal(ResourceMaterializationFailure.None, failure);
        Assert.Equal(
            dmask == 3 ? ImageNumericClass.Uint64 : ImageNumericClass.Uint,
            Assert.Single(specialization.Images).NumericClass);
        Assert.Equal(!supported, Assert.Single(snapshot.Images).All(word => word == 0));
        var byteAtomic = format == GuestImageFormat.Format8Uint && dmask == 1 && opcode == "ImageAtomicUmax";
        var material = Assert.Single(ResourceMaterializer.ApplyTo(plan, specialization).Info.Images);
        Assert.Equal(!byteAtomic, material.Atomic);
        Assert.Equal(byteAtomic ? GuestImageFormat.Format8Uint : GuestImageFormat.Invalid, material.ConversionFormat);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncompatibleImageCapturePreservesFailureAndPublishedState(bool captureEnabled)
    {
        var plan = Extract(ResourceTrackerTests.IndirectImageProgram(false));
        uint[] userData = [0x1000, 224 << 16, 2, 0, 0x2000, 16 << 16, 4, 0, 7];
        var memory = ResourceTrackerTests.LinearMemory();
        var first = ResourceTrackerTests.ImageDescriptor();
        var second = first.ToArray();
        second[3] = (second[3] & 0x0FFFFFFF) | (10u << 28);
        ResourceTrackerTests.WriteImage(memory, 0x2000, first);
        ResourceTrackerTests.WriteImage(memory, 0x2020, second);
        memory.At(0x1000 + 36) = 1;
        var inputs = Inputs(userData, readCleanMemory: memory.Read);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        var previousSnapshot = snapshot;
        var previousSpecialization = specialization;
        var captures = new List<IndirectImageFailure>();

        Assert.False(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization,
            out var failureKind, captureEnabled ? captures.Add : null));
        Assert.Equal(ResourceMaterializationFailure.IncompatibleImageCandidates, failureKind);
        Assert.Same(previousSnapshot, snapshot);
        Assert.Same(previousSpecialization, specialization);
        if (captureEnabled)
        {
            var failure = Assert.Single(captures);
            Assert.Equal(plan.Info.Images[0].FirstUsePc, failure.InstructionAddress);
            Assert.Equal(0u, failure.RootResource);
            Assert.Equal(0u, failure.ExemplarResource);
            Assert.Equal(1u, failure.IncompatibleResource);
            Assert.Equal(userData[..4], failure.MaterialDescriptor);
            Assert.Equal(userData[4..8], failure.HeapDescriptor);
            Assert.Equal(new uint[] { 0, 1 }, failure.Keys);
            Assert.Equal(new uint[] { 0, 1 }, failure.CandidateIndices);
            Assert.Equal(first, failure.TableDescriptors[0]);
            Assert.Equal(second, failure.TableDescriptors[1]);
            Assert.Equal(second, failure.ImageDescriptors[1]);
            Assert.NotEqual(failure.ImageSpecializations[0].Dimension, failure.ImageSpecializations[1].Dimension);
            Assert.Equal(userData, failure.UserData);
            var diagnostic = Assert.IsType<IndirectSelectorDiagnostic>(failure.SelectorDiagnostic);
            Assert.Equal("full_domain_no_proof", diagnostic.SelectionMode);
            Assert.Null(diagnostic.EvaluationFailure);
            Assert.Empty(diagnostic.MemoryReads);
            Assert.Equal(new SelectorKeyProbe(36, 1), Assert.Single(diagnostic.KeyProbes));
        }
        else
        {
            Assert.Empty(captures);
        }

        ResourceTrackerTests.WriteImage(memory, 0x2020, first);
        Assert.True(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization, captures.Add));
        Assert.Equal(captureEnabled ? 1 : 0, captures.Count);
    }

    [Fact]
    public void FailureCaptureIncludesBothScalarLoadComponentsWithoutExtraReads()
    {
        var original = ResourceTrackerTests.IndirectImageProgram(false);
        var plan = Extract(Program([ScalarLoad(0xF00, 40, 52, count: 2), .. original.Instructions]));
        var registers = new uint[64];
        new uint[] { 0x1000, 224 << 16, 2, 0, 0x2000, 16 << 16, 4, 0 }.CopyTo(registers, 0);
        registers[40] = 0x3000;
        var memory = ResourceTrackerTests.LinearMemory();
        memory.At(0x3000) = 0;
        memory.At(0x3004) = 1;
        memory.At(0x1000 + 36) = 1;
        var first = ResourceTrackerTests.ImageDescriptor();
        var second = first.ToArray();
        second[3] = (second[3] & 0x0FFFFFFF) | (10u << 28);
        ResourceTrackerTests.WriteImage(memory, 0x2000, first);
        ResourceTrackerTests.WriteImage(memory, 0x2020, second);
        var addresses = new List<ulong>();
        bool ReadWord(ulong address, out uint word)
        {
            addresses.Add(address);
            return memory.Read(address, out word);
        }
        var inputs = Inputs(registers, readMemory: ReadWord, readCleanMemory: ReadWord);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.False(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization));
        var baselineAddresses = addresses.ToArray();
        addresses.Clear();
        var captures = new List<IndirectImageFailure>();
        Assert.False(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization, captures.Add));
        Assert.Equal(baselineAddresses, addresses);
        var reads = Assert.Single(captures).ScalarReads.Where(read => read.InstructionAddress == 0xF00).ToArray();
        Assert.Equal(2, reads.Length);
        Assert.Equal(0u, Assert.Single(reads, read => read.ComponentIndex == 0).Value);
        Assert.Equal(1u, Assert.Single(reads, read => read.ComponentIndex == 1).Value);
    }

    // A 224-byte-stride material table of 10000 records: the exhaustive probe count (step 32)
    // is over the cap, so only a selector the shader clamps can be materialized. Key 1 sits at
    // the record the clamped selector reaches (4 + 224 * 3); key 2, whose descriptor is of
    // another dimension, sits at a record the clamp excludes (4 + 224 * 2000).
    private static (ShaderResourcePlan Plan, ResourceRuntimeInputs Inputs, uint[] Reachable) ClampedTable((string Opcode, uint Value)? clamp)
    {
        var plan = Extract(ResourceTrackerTests.IndirectImageProgram(false, selectorClamp: clamp));
        uint[] userData = [0x1000, 224 << 16, 10000, 0, 0x90000, 16 << 16, 16, 0, 7];
        var memory = new TestWordMemory { Words = new uint[0x100000 / 4] };
        var reachable = ResourceTrackerTests.ImageDescriptor();
        var excluded = reachable.ToArray();
        excluded[3] = (excluded[3] & 0x0FFFFFFF) | (10u << 28);
        memory.At(0x1000 + 4 + 224 * 3) = 1;
        memory.At(0x1000 + 4 + 224 * 2000) = 2;
        ResourceTrackerTests.WriteImage(memory, 0x90000 + 32, reachable);
        ResourceTrackerTests.WriteImage(memory, 0x90000 + 64, excluded);
        return (plan, Inputs(userData, readCleanMemory: memory.Read), reachable);
    }

    [Theory]
    [InlineData("VMinU32", 5u)]
    [InlineData("VMed3U32", 5u)]
    [InlineData("VAndB32", 7u)]
    public void ClampedSelectorProbesOnlyTheClampedRecords(string opcode, uint value)
    {
        var (plan, inputs, reachable) = ClampedTable((opcode, value));
        var selector = plan.DescriptorSources[(int)plan.Info.Images[0].Source].IndirectImage!;
        Assert.Equal(value, selector.SelectorBound);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.True(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization));
        Assert.Equal(2, snapshot.Images.Length);
        Assert.Contains(snapshot.Images, image => image.SequenceEqual(reachable));
    }

    // A table too large to enumerate reads as the null image instead of failing the draw.
    [Fact]
    public void UnclampedSelectorOverTheProbeCapReadsTheNullImage()
    {
        var (plan, inputs, _) = ClampedTable(null);
        Assert.Null(plan.DescriptorSources[(int)plan.Info.Images[0].Source].IndirectImage!.SelectorBound);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.True(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization, out var failureKind));
        Assert.Equal(ResourceMaterializationFailure.None, failureKind);
    }

    // A host with the bindless heap asks for the table to be planned again instead: the heap reads the record each lane picks.
    // Once the cache finds no heap record for it, the table reads as null as before.
    [Fact]
    public void UnclampedSelectorOverTheProbeCapFailsForAHeapReplanUntilItIsNulled()
    {
        var (plan, inputs, _) = ClampedTable(null);
        plan.ReplanOversizedImageTables = true;
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.False(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization, out var failureKind));
        Assert.Equal(ResourceMaterializationFailure.OversizedImageTable, failureKind);

        plan.NullIncompatibleImageCandidates = true;
        Assert.True(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization, out failureKind));
        Assert.Equal(ResourceMaterializationFailure.None, failureKind);
    }

    [Fact]
    public void ClampedSelectorReportsTheClampBoundedMode()
    {
        var (plan, inputs, _) = ClampedTable(("VMinU32", 2000u));
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        var captures = new List<IndirectImageFailure>();

        Assert.False(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization,
            out var failureKind, captures.Add));
        Assert.Equal(ResourceMaterializationFailure.IncompatibleImageCandidates, failureKind);
        var diagnostic = Assert.IsType<IndirectSelectorDiagnostic>(Assert.Single(captures).SelectorDiagnostic);
        Assert.Equal("clamp_bounded", diagnostic.SelectionMode);
        Assert.Equal([new SelectorKeyProbe(4 + 224 * 3, 1), new SelectorKeyProbe(4 + 224 * 2000, 2)], diagnostic.KeyProbes);
    }

    private static IEnumerable<Gen5ShaderInstruction> ImageWords(ref uint pc, uint register, uint address, uint format)
    {
        uint[] words = [address, format << 20, 3 | (3 << 14), 0xFAC | (ImageType2D << 28), 0, 0, 0, 0];
        var instructions = new List<Gen5ShaderInstruction>();
        for (uint dword = 0; dword < 8; dword++)
        {
            instructions.Add(MoveScalar(pc, register + dword, words[dword]));
            pc += 8;
        }

        return instructions;
    }

    private static IEnumerable<Gen5ShaderInstruction> SamplerWords(ref uint pc, uint register, uint dword0)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        for (uint dword = 0; dword < 4; dword++)
        {
            instructions.Add(MoveScalar(pc, register + dword, dword == 0 ? dword0 : 0));
            pc += 8;
        }

        return instructions;
    }

    [Fact]
    public void MaterialKeysTheCleanReaderRefusesAreReadThroughTheSynchronizedReader()
    {
        var plan = Extract(ResourceTrackerTests.IndirectImageProgram(false));
        uint[] userData = [0x1000, 224 << 16, 2, 0, 0x10000, 16 << 16, 4, 0, 7];
        var memory = new TestWordMemory { Words = new uint[0x11000 / 4] };
        for (var index = 0; index < 2; index++)
        {
            memory.At(0x1000 + (ulong)index * 224 + 4) = (uint)index;
            var descriptor = ResourceTrackerTests.ImageDescriptor();
            descriptor[0] += (uint)index;
            ResourceTrackerTests.WriteImage(memory, 0x10000 + (ulong)index * 32, descriptor);
        }

        var synchronizedReads = 0;
        var heapWords = 0;
        var inputs = new ResourceRuntimeInputs
        {
            UserData = userData,
            ReadMemory = (ulong address, out uint word) => { synchronizedReads++; return memory.Read(address, out word); },
            ReadResidentMemory = (ulong address, Span<byte> bytes, bool clean) =>
            {
                if (address != 0x10020 || !clean || bytes.Length != 32) return false;
                var data = System.Runtime.InteropServices.MemoryMarshal.AsBytes(memory.Words.AsSpan());
                data.Slice((int)(address - memory.Base), bytes.Length).CopyTo(bytes);
                return true;
            },
            ReadCleanMemory = (ulong address, out uint word) =>
            {
                if (address >= 0x10000) heapWords++;
                word = 0;
                return address >= 0x1000 + 224 && address < 0x1000 + 2 * 224 ? false : memory.Read(address, out word);
            },
        };
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.True(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization, out var failure));
        Assert.Equal(ResourceMaterializationFailure.None, failure);
        Assert.Equal(2, snapshot.Images.Length);
        Assert.NotEqual(0, synchronizedReads);
        Assert.Equal(8, heapWords);
    }

    [Fact]
    public void MappedTable_UsesTheDirectReaderByDefault()
    {
        var plan = Extract(Program(
            MoveScalar(0, 4, 0x1000),
            MoveScalar(4, 5, 0),
            ScalarLoad(8, 4, destination: 6),
            EndProgram(16)));
        var cleanReads = 0;
        var inputs = Inputs(
            [],
            readMemory: (ulong address, out uint word) => { word = 0x12345678; return address == 0x1000; },
            readCleanMemory: (ulong address, out uint word) => { cleanReads++; word = 0; return false; });
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.True(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization));
        Assert.Equal(0, cleanReads);
        Assert.Equal([0x12345678u], snapshot.FlattenedResourceTable);
    }

    // A shader that loads through an absolute address it carries itself reads a table of the system that no guest mapping
    // backs (not data of the title): those words read as zero instead of failing the dispatch.
    [Fact]
    public void ScalarLoadAtAnUnmappedAbsoluteAddress_ReadsZero()
    {
        var plan = Extract(Program(
            MoveScalar(0, 4, 0xE0040000),
            MoveScalar(8, 5, 0xF),
            ScalarLoad(16, 4, destination: 6),
            EndProgram(24)));
        var reads = 0;
        var inputs = Inputs([], readMemory: (ulong address, out uint word) => { reads++; word = 0xDEADBEEF; return false; });
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.True(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization));
        Assert.True(reads > 0);
        Assert.Equal([0u], snapshot.FlattenedResourceTable);
    }

    // Only an address the shader carries is a platform table: a pointer the title passes in user data that nothing maps
    // is still a failure.
    [Fact]
    public void ScalarLoadThroughAnUnmappedUserDataPointer_StillFails()
    {
        var plan = Extract(Program(ScalarLoad(0, 4, destination: 6), EndProgram(8)));
        var inputs = Inputs([0, 0, 0, 0, 0xE0040000, 0xF], readMemory: (ulong address, out uint word) => { word = 0xDEADBEEF; return false; });
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.False(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization));
    }

    [Fact]
    public void UnbasedFlatCacheHit_Materializes()
    {
        var plan = Extract(Program(GlobalAccess(0, "FlatStoreDword", 0, vectorAddress: 2), EndProgram(8)));
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([]), ref snapshot, ref specialization));
        Assert.Empty(snapshot.Buffers);
        Assert.Empty(snapshot.Images);
    }

    [Fact]
    public void FailedMaterialization_LeavesSnapshotAndSpecializationUnchanged()
    {
        var plan = Extract(Program(BufferLoad(0, 0), EndProgram(8)));
        var snapshot = new ResourceSnapshot { UserData = [0xFEEDBEEF] };
        var specialization = new ResourceSpecialization { Buffers = [new BufferSpecialization(7, 0)] };
        var priorSnapshot = snapshot;
        var priorSpecialization = specialization;

        Assert.False(ResourceMaterializer.Materialize(plan, Inputs([]), ref snapshot, ref specialization));
        Assert.Same(priorSnapshot, snapshot);
        Assert.Same(priorSpecialization, specialization);
        Assert.Equal([0xFEEDBEEFu], snapshot.UserData);
        Assert.Equal(7u, specialization.Buffers[0].DescriptorFormat);
    }

    [Fact]
    public void MixedSampler_DuplicatesTheCorrectSnapshot()
    {
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        instructions.AddRange(ImageWords(ref pc, 16, 0x1000, Format32Float));
        instructions.AddRange(ImageWords(ref pc, 24, 0x2000, Format11x2x10Uint));
        instructions.AddRange(SamplerWords(ref pc, 32, 0x11111111));
        instructions.AddRange(SamplerWords(ref pc, 36, 0x22222222));
        instructions.Add(Image(pc, "ImageSample", 16, 32));
        instructions.Add(Image(pc + 8, "ImageSample", 16, 36));
        instructions.Add(Image(pc + 16, "ImageSample", 24, 36));
        instructions.Add(EndProgram(pc + 24));
        var plan = Extract(Program([.. instructions]));
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([]), ref snapshot, ref specialization));
        Assert.Equal(3, snapshot.Samplers.Length);
        Assert.Equal(snapshot.Samplers[1], snapshot.Samplers[2]);
        Assert.NotEqual(snapshot.Samplers[0], snapshot.Samplers[2]);
        var previous = snapshot;
        var expected = specialization.Clone();
        var guard = Assert.IsType<ResourceMaterializer.SpecializationGuard>(plan.SpecializationGuard);
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([]), ref snapshot, ref specialization));
        Assert.Same(guard, plan.SpecializationGuard);
        Assert.Equal(expected, specialization);
        Assert.Equal(3, snapshot.Samplers.Length);
        Assert.Equal(snapshot.Samplers[1], snapshot.Samplers[2]);
        Assert.NotSame(previous.Samplers[1], snapshot.Samplers[2]);
    }

    [Fact]
    public void ScaledImage_MaterializesAsAFloatSampledImage()
    {
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        instructions.AddRange(ImageWords(ref pc, 16, 0x1000, Format8x2Uscaled));
        instructions.AddRange(SamplerWords(ref pc, 24, 0));
        instructions.Add(Image(pc, "ImageSample", 16, 24));
        instructions.Add(EndProgram(pc + 8));
        var plan = Extract(Program([.. instructions]));
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([]), ref snapshot, ref specialization));
        var applied = ResourceMaterializer.ApplyTo(plan, specialization);
        var image = Assert.Single(applied.Info.Images);
        Assert.Equal(ImageNumericClass.Float, image.NumericClass);
    }

    // A 16_SINT storage image the program only writes (as a shipped compute shader does) is compiled as
    // unsigned bits: the stored low bits are the same.
    [Fact]
    public void WriteOnlySignedStorageImage_IsCompiledAsUnsignedBits()
    {
        const uint format16Sint = 12;
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        instructions.AddRange(ImageWords(ref pc, 16, 0x1000, format16Sint));
        instructions.Add(Image(pc, "ImageStore", 16));
        instructions.Add(EndProgram(pc + 8));
        var plan = Extract(Program([.. instructions]));
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([]), ref snapshot, ref specialization));
        var image = Assert.Single(ResourceMaterializer.ApplyTo(plan, specialization).Info.Images);
        Assert.Equal(ImageNumericClass.Uint, image.NumericClass);
    }

    // Three images share one sampler; the packed and signed ones need point filtering,
    // so the sampler splits and their accesses sample through the duplicate.
    [Fact]
    public void SignedImage_SplitsTheSharedSamplerIntoPointAndNativeVariants()
    {
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        instructions.AddRange(ImageWords(ref pc, 16, 0x1000, Format32Float));
        instructions.AddRange(ImageWords(ref pc, 24, 0x2000, Format11x2x10Uint));
        instructions.AddRange(ImageWords(ref pc, 32, 0x3000, Format32Sint));
        instructions.AddRange(SamplerWords(ref pc, 40, 0));
        var floatPc = pc;
        var packedPc = pc + 8;
        var signedPc = pc + 16;
        instructions.Add(Image(floatPc, "ImageSample", 16, 40));
        instructions.Add(Image(packedPc, "ImageSample", 24, 40));
        instructions.Add(Image(signedPc, "ImageSample", 32, 40));
        instructions.Add(EndProgram(pc + 24));
        var plan = Extract(Program([.. instructions]));
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();

        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([]), ref snapshot, ref specialization));
        var applied = ResourceMaterializer.ApplyTo(plan, specialization);
        Assert.Equal(2, applied.Info.Samplers.Count);
        Assert.False(applied.Info.Samplers[0].ForcePointFiltering);
        Assert.True(applied.Info.Samplers[1].ForcePointFiltering);
        Assert.Equal(0u, applied.Info.SampledPairs[0].Sampler);
        Assert.Equal(1u, applied.Info.SampledPairs[1].Sampler);
        Assert.Equal(1u, applied.Info.SampledPairs[2].Sampler);
        Assert.True(plan.Memory.TryGetIndex(signedPc, 0, out var signedIndex));
        Assert.Equal(1u, applied.SamplerByMemoryIndex[signedIndex]);
        Assert.True(plan.Memory.TryGetIndex(floatPc, 0, out var floatIndex));
        Assert.False(applied.SamplerByMemoryIndex.ContainsKey(floatIndex));
        Assert.Equal(2, snapshot.Samplers.Length);
    }
}
