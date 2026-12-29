// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class CompactMemoryAccessPolicyTests
{
    private const ulong InputAddress = 0x1_0000_0000;
    private const ulong OutputAddress = 0x2_0000_0000;

    [Theory]
    [InlineData(null, CompactMemoryAccessPolicy.DefaultThreshold)]
    [InlineData("", CompactMemoryAccessPolicy.DefaultThreshold)]
    [InlineData("  ", CompactMemoryAccessPolicy.DefaultThreshold)]
    [InlineData("off", int.MaxValue)]
    [InlineData("OFF", int.MaxValue)]
    [InlineData("0", int.MaxValue)]
    [InlineData("1", 1)]
    [InlineData(" 256 ", 256)]
    public void ThresholdParses(string? value, int expected) =>
        Assert.Equal(expected, CompactMemoryAccessPolicy.ParseThreshold(value));

    [Theory]
    [InlineData("-1")]
    [InlineData("+4")]
    [InlineData("0x40")]
    [InlineData("many")]
    [InlineData("99999999999")]
    public void InvalidThresholdIsRejected(string value) =>
        Assert.Throws<FormatException>(() => CompactMemoryAccessPolicy.ParseThreshold(value));

    [Theory]
    [InlineData(1)]
    [InlineData(31)]
    [InlineData(64)]
    public void CountsGlobalDwords(int dwords) =>
        Assert.Equal(dwords, CompactMemoryAccessPolicy.CountDeviceAddressDwords(Extract(CopyProgram(dwords), userDataCount: 0)));

    // Buffers bound through user-data descriptors do not go through the page table: a program of many such accesses keeps
    // the default lowering, and the bytes of its module.
    [Fact]
    public void BoundBufferAccessesDoNotCount()
    {
        var code = new List<Gen5ShaderInstruction> { MoveVector(0x00, 0, 0) };
        for (var index = 0; index < 64; index++)
        {
            code.Add(BufferLoad(0x08 + (uint)index * 8, 20, offset: index * 4));
        }

        code.Add(EndProgram(0x08 + 64 * 8));
        var plan = Extract(Program([.. code]));
        Assert.Equal(0, CompactMemoryAccessPolicy.CountDeviceAddressDwords(plan));
        Assert.False(CompactMemoryAccessPolicy.Prefers(plan, 1));
    }

    // A program that reads few dwords through device addresses keeps the default lowering, whatever its number of
    // bound-buffer accesses: compact access would not remove its branches, and a changed module misses the driver's
    // pipeline cache once.
    [Fact]
    public void ProgramWithFewDeviceAddressDwordsKeepsDefaultLowering()
    {
        var code = new List<Gen5ShaderInstruction>
        {
            MoveScalar(0x00, 12, unchecked((uint)InputAddress)), MoveScalar(0x08, 13, (uint)(InputAddress >> 32)), MoveVector(0x10, 0, 0),
            GlobalMemory(0x18, "GlobalLoadDword", 12, 0, 1, 0),
        };
        for (var index = 0; index < 600; index++)
        {
            code.Add(BufferLoad(0x20 + (uint)index * 8, 20, offset: index * 4));
        }

        code.Add(EndProgram(0x20 + 600 * 8));
        var (plan, _, layout) = Prepare(Program([.. code]));
        Assert.True(plan.Info.UsesDeviceAddresses);
        Assert.False(plan.Info.UsesDeviceAddressFallback);
        Assert.Null(layout.Find(DescriptorBindingKind.DeviceAddressFallback));
    }

    [Theory]
    [InlineData(ShaderStage.Compute, 3, 4, false)]
    [InlineData(ShaderStage.Compute, 4, 4, true)]
    [InlineData(ShaderStage.Compute, 5, 4, true)]
    [InlineData(ShaderStage.Compute, 5, int.MaxValue, false)]
    [InlineData(ShaderStage.Pixel, 5, 4, true)]
    [InlineData(ShaderStage.Vertex, 3, 4, false)]
    [InlineData(ShaderStage.Vertex, 5, 4, true)]
    public void SelectsProgramsOfEveryStageWithManyDeviceAddressDwords(ShaderStage stage, int dwords, int threshold, bool expected) =>
        Assert.Equal(expected, CompactMemoryAccessPolicy.Prefers(Extract(CopyProgram(dwords), userDataCount: 0, stage: stage), threshold));

    // Ghost of Yotei's vertex program 5CD169FBB55F026F reads ~130 formatted elements through V#s it loads from memory. The
    // default lowering decoded every buffer format in line at each load: 3.1 MB of SPIR-V, 20 to 40 s of driver compile
    // that the draw waited for. Its page-table branches still make it more than twice the compact lowering.
    [Fact]
    public void VertexProgramOfManyDeviceFormattedLoadsTakesCompactLowering()
    {
        const int loads = 128;
        var code = new List<Gen5ShaderInstruction>
        {
            Vop2(0x00, "VAddU32", 2, Operand(unchecked((uint)InputAddress)), Gen5Operand.Vector(0)),
            ReadFirstLane(0x08, 12, 2),
            MoveScalar(0x0C, 13, (uint)(InputAddress >> 32)),
            ScalarLoad(0x10, 12, 16, count: 4),
        };
        var pc = 0x18u;
        for (var index = 0; index < loads; index++)
        {
            code.Add(BufferAccess(pc, "BufferLoadFormatD16Xyzw", 16, 8 * index, 2, vectorData: (uint)(4 + 2 * (index % 16))));
            pc += 8;
        }

        code.Add(EndProgram(pc));
        var program = Program([.. code]);
        var (plan, _, layout) = Prepare(program, stage: ShaderStage.Vertex, userDataCount: 0);
        Assert.Equal(loads, plan.Memory.Entries.Count(static access => access.DeviceDescriptor));
        Assert.True(plan.Info.UsesDeviceAddressFallback);
        Assert.NotNull(layout.Find(DescriptorBindingKind.DeviceAddressFallback));
        var compact = Compile(program, compact: true, ShaderStage.Vertex);
        var standard = Compile(program, compact: false, ShaderStage.Vertex);
        Assert.True(compact.Length * 2 < standard.Length, $"{compact.Length} compact against {standard.Length} default bytes");

        var pair = Program([.. code.Take(6), EndProgram(0x28)]);
        // Entry and format decoder, plus one shared rounding function without native halves.
        var native = Compile(pair, false, ShaderStage.Vertex, nativeHalf: true);
        Assert.Equal([0u, 0u], RuntimeBufferFormatTests.FunctionControls(native));
        // The four components share the aligned words. Two five-way lookups per component alone need 32 comparisons.
        var decoder = Opcodes(native).SkipWhile(op => op != SpirvOp.FunctionEnd);
        Assert.True(decoder.Count(op => op == SpirvOp.IEqual) < 32);
        Assert.Equal([0u, 0u, 0u], RuntimeBufferFormatTests.FunctionControls(Compile(pair, false, ShaderStage.Vertex)));
    }

    // Ghost of Yotei's compute program F84BC15C66F7B4DB makes ~128 D16 xyzw and x formatted reads through V#s it loads
    // from memory: ~240 dwords by destination, below the threshold. Lowered by default when that decoded every format at
    // each read, it became 6.3 MB of SPIR-V that the NVIDIA compiler had not finished after 13 minutes. Each such read
    // counts eight device dwords, so the program takes compact access.
    [Fact]
    public void ComputeProgramOfDeviceFormattedReadsBelowThresholdByDestinationTakesCompactLowering()
    {
        const int halves = 96;
        const int singles = 16;
        var code = new List<Gen5ShaderInstruction>
        {
            Vop2(0x00, "VAddU32", 2, Operand(unchecked((uint)InputAddress)), Gen5Operand.Vector(0)),
            ReadFirstLane(0x08, 12, 2),
            MoveScalar(0x0C, 13, (uint)(InputAddress >> 32)),
            ScalarLoad(0x10, 12, 16, count: 4),
        };
        var pc = 0x18u;
        for (var index = 0; index < halves + singles; index++)
        {
            code.Add(index < halves
                ? BufferAccess(pc, "BufferLoadFormatD16Xyzw", 16, 8 * index, 2, vectorData: (uint)(4 + 2 * (index % 16)))
                : BufferAccess(pc, "BufferLoadFormatX", 16, 8 * index, 1, vectorData: (uint)(4 + index % 32)));
            pc += 8;
        }

        code.Add(EndProgram(pc));
        var program = Program([.. code]);
        var (plan, _, layout) = Prepare(program, stage: ShaderStage.Compute, userDataCount: 0);
        Assert.Equal(halves + singles, plan.Memory.Entries.Count(static access => access.DeviceDescriptor));
        // The four V# dwords the program reads through its scalar address come first.
        Assert.True(4 + halves * 2 + singles < CompactMemoryAccessPolicy.DefaultThreshold);
        Assert.Equal(4 + (halves + singles) * CompactMemoryAccessPolicy.RunTimeFormatReadDwords,
            CompactMemoryAccessPolicy.CountDeviceAddressDwords(plan));
        Assert.True(plan.Info.UsesDeviceAddressFallback);
        Assert.NotNull(layout.Find(DescriptorBindingKind.DeviceAddressFallback));
        var compact = Compile(program, compact: true);
        var standard = Compile(program, compact: false);
        Assert.True(compact.Length * 2 < standard.Length, $"{compact.Length} compact against {standard.Length} default bytes");
    }

    // Before the policy, a large non-linked compute program received the per-dword branch lowering: every global dword
    // resolved its page through two branches, a conditional fault atomic and a conditional load.
    [Fact]
    public void LargeComputeProgramBindsFallbackAndCompilesWithoutPerAccessBranches()
    {
        var count = CompactMemoryAccessPolicy.DefaultThreshold;
        var program = CopyProgram(count);
        var (plan, resources, layout) = Prepare(program);
        Assert.True(plan.Info.UsesDeviceAddresses);
        Assert.True(plan.Info.UsesDeviceAddressFallback);
        Assert.NotNull(layout.Find(DescriptorBindingKind.DeviceAddressFallback));
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(new ShaderCompileRequest(plan, resources, layout), out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
        Assert.All(RuntimeBufferFormatTests.FunctionControls(shader.Spirv), control => Assert.Equal(0u, control & 2));
        var compact = Opcodes(shader.Spirv);
        var standard = Opcodes(Compile(program, compact: false));
        // The invocation reports its first and last missing pages when it ends, not one per dword, in both lowerings; a compact
        // load no longer branches.
        // A store's write-bitmap mark is one call to a shared function, which holds the module's only other atomic OR.
        Assert.True(compact.Count(op => op == SpirvOp.AtomicOr) <= 3);
        // Two reports, and one device write mark per store.
        Assert.True(standard.Count(op => op == SpirvOp.AtomicOr) <= 2 + count / 2, $"{standard.Count(op => op == SpirvOp.AtomicOr)} atomics");
        var compactBranches = compact.Count(op => op == SpirvOp.BranchConditional);
        var standardBranches = standard.Count(op => op == SpirvOp.BranchConditional);
        Assert.True(compactBranches * 2 < standardBranches, $"{compactBranches} compact against {standardBranches} default conditional branches");
    }

    [Fact]
    public void DeviceRangeSharesTheBufferLimit()
    {
        static List<SpirvOp> Load(uint count, bool compact) => Opcodes(Compile(Program(
            Vop2(0, "VAddU32", 2, Operand(unchecked((uint)InputAddress)), Gen5Operand.Vector(0)),
            ReadFirstLane(8, 12, 2), MoveScalar(12, 13, (uint)(InputAddress >> 32)),
            ScalarLoad(16, 12, 16, count), EndProgram(24)), compact));

        // Doubling the range needs no extra widening or merging of page fault conditions.
        static IEnumerable<SpirvOp> Checks(List<SpirvOp> ops) =>
            ops.SkipWhile(op => op != SpirvOp.FunctionParameter).TakeWhile(op => op != SpirvOp.FunctionEnd)
                .Where(op => op is SpirvOp.UConvert or SpirvOp.LogicalOr);

        var range = Load(8, compact: true);
        Assert.Equal(3, range.Count(op => op == SpirvOp.FunctionParameter));
        Assert.Equal(Checks(range), Checks(Load(16, compact: true)));
        Assert.Equal(2, Load(8, compact: false).Count(op => op == SpirvOp.AtomicOr));
    }

    [Fact]
    public void SmallComputeProgramKeepsDefaultLowering()
    {
        var program = CopyProgram(CompactMemoryAccessPolicy.DefaultThreshold - 1);
        var (plan, _, layout) = Prepare(program);
        Assert.True(plan.Info.UsesDeviceAddresses);
        Assert.False(plan.Info.UsesDeviceAddressFallback);
        Assert.Null(layout.Find(DescriptorBindingKind.DeviceAddressFallback));
    }

    // Both lowerings of one program read the same words and write the same words, including an input page that is not
    // mapped: the executor's page table maps every page but the null page.
    [Theory]
    [InlineData(InputAddress)]
    [InlineData(0x3FF0ul)]
    [InlineData((1ul << 46) + InputAddress)] // Narrowing the page index first would alias InputAddress.
    public void CompactAndDefaultLoweringsWriteTheSameMemory(ulong input)
    {
        var program = CopyProgram(CompactMemoryAccessPolicy.DefaultThreshold, input);
        var compact = Run(Compile(program, compact: true));
        var standard = Run(Compile(program, compact: false));
        Assert.Equal(CompactMemoryAccessPolicy.DefaultThreshold / 2, compact.Count);
        Assert.Equal(standard, compact);
        foreach (var (address, value) in compact)
        {
            var source = input + (address - OutputAddress);
            Assert.Equal(source is < 0x4000 or >= (1ul << 46) ? 0u : Word(source), value);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeviceLoadsStopAtTheBoundPageCount(bool compact)
    {
        const ulong end = 2 * OutputAddress;
        var words = Run(Compile(CopyProgram(4, end - 4), compact, pageCount: (uint)(end >> DeviceAddressPaging.PageBits)));
        Assert.Equal(Word(end - 4), words[OutputAddress]);
        Assert.Equal(0u, words[OutputAddress + 4]);
    }

    // A compact program's invocation reports its first and last missing pages when it ends; the null page, reached through a
    // zero read from a missing page, never replaces them. A small program reports every page it misses, at the load.
    [Fact]
    public void AnInvocationReportsItsFirstAndLastMissingPagesButNotTheNullPage()
    {
        const ulong first = InputAddress, middle = InputAddress + 0x4000, last = InputAddress + 0x8000;
        var program = Program(
            MoveScalar(0x00, 12, unchecked((uint)first)), MoveScalar(0x08, 13, (uint)(first >> 32)),
            MoveScalar(0x10, 14, unchecked((uint)middle)), MoveScalar(0x18, 15, (uint)(middle >> 32)),
            MoveScalar(0x20, 16, unchecked((uint)last)), MoveScalar(0x28, 17, (uint)(last >> 32)),
            MoveScalar(0x30, 18, 0x100), MoveScalar(0x38, 19, 0),
            MoveVector(0x40, 0, 0),
            GlobalMemory(0x48, "GlobalLoadDword", 12, 0, 1, 0),
            GlobalMemory(0x50, "GlobalLoadDword", 14, 0, 2, 0),
            GlobalMemory(0x58, "GlobalLoadDword", 16, 0, 3, 0),
            GlobalMemory(0x60, "GlobalLoadDword", 18, 0, 4, 0),
            GlobalMemory(0x68, "GlobalStoreDword", 16, 0, 0, 1),
            EndProgram(0x70));
        var pages = new HashSet<ulong> { first >> Gen5SpirvTranslator.DeviceAddressPageBits, middle >> Gen5SpirvTranslator.DeviceAddressPageBits,
            last >> Gen5SpirvTranslator.DeviceAddressPageBits };
        ulong Faults(bool compact, string path)
        {
            var executor = new SpirvExecutor(Compile(program, compact)) { UnmappedPages = pages };
            executor.Run(Word, (_, _) => throw new InvalidOperationException("a store reached an unmapped page"));
            return executor.ReadVariable("faultBuffer", path);
        }

        var word = $".0.{(first >> Gen5SpirvTranslator.DeviceAddressPageBits) >> 5}";
        var bit = (int)((first >> Gen5SpirvTranslator.DeviceAddressPageBits) & 31);
        Assert.Equal(0b111ul << bit, Faults(compact: false, word));
        Assert.Equal(0b101ul << bit, Faults(compact: true, word));
        Assert.Equal(0ul, Faults(compact: false, ".0.0"));
        Assert.Equal(0ul, Faults(compact: true, ".0.0"));
    }

    // The dwords of one load share a page lookup in the default lowering too: the first and the last dword's pages, one
    // missing-page report each, and every dword reads its own word on either page. A lane's load has one more lookup in its
    // code, for the dwords that lie on one page.
    [Theory]
    [InlineData(InputAddress)]
    [InlineData(InputAddress + 0x3FF8)]
    public void ASmallProgramsLoadOfSeveralDwordsLooksUpTwoPages(ulong input)
    {
        var global = Compile(Program(
            MoveScalar(0x00, 12, unchecked((uint)input)), MoveScalar(0x08, 13, (uint)(input >> 32)), MoveVector(0x10, 0, 0),
            GlobalMemory(0x18, "GlobalLoadDwordx4", 12, 0, 1, 0, dwords: 4), EndProgram(0x20)), compact: false);
        Assert.Equal(3, Opcodes(global).Count(op => op == SpirvOp.AtomicOr));
        var executor = new SpirvExecutor(global);
        executor.Run(Word, (_, _) => throw new InvalidOperationException("the program stores nothing"));
        for (var dword = 0u; dword < 4; dword++)
        {
            Assert.Equal(Word(input + dword * 4), executor.ReadVariable($"v{1 + dword}", string.Empty));
        }
    }

    private static uint Word(ulong address) => unchecked((uint)(address * 0x9E3779B97F4A7C15ul >> 32));

    private static SortedDictionary<ulong, uint> Run(byte[] spirv)
    {
        var written = new SortedDictionary<ulong, uint>();
        // The flattened table holds the store range: the output, 64 KiB.
        ulong? HostWord(string name, string path) => name != "flattenedResourceTable" ? null : path switch
        {
            ".0.0" => unchecked((uint)OutputAddress),
            ".0.1" => OutputAddress >> 32,
            ".0.2" => 0x10000ul,
            _ => null,
        };
        new SpirvExecutor(spirv) { HostWord = HostWord }.Run(Word, (address, value) => written[address] = value);
        return written;
    }

    private static byte[] Compile(Gen5ShaderProgram program, bool compact, ShaderStage stage = ShaderStage.Compute, bool nativeHalf = false,
        uint? pageCount = null)
    {
        var plan = Extract(program, userDataCount: 0, stage: stage);
        Assert.True(plan.Info.UsesDeviceAddresses);
        plan.Info.UsesDeviceAddressFallback = compact;
        var resources = ResourceMaterializer.ApplyTo(plan, ResourceSpecialization.Default(plan.Info));
        var layout = BindingLayout.Allocate(resources.Info, [], false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources),
            BindingLayout.ReadsShaderBase(program));
        Assert.Equal(compact, layout.Find(DescriptorBindingKind.DeviceAddressFallback) is not null);
        var request = new ShaderCompileRequest(plan, resources, layout) { NativeFloat16Conversions = nativeHalf, DeviceAddressPageCount = pageCount };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
        return shader.Spirv;
    }

    // Loads dwordCount - dwordCount / 2 dwords from input through global loads and stores dwordCount / 2 of them to the same
    // offsets of the output: dwordCount device-address dwords in all.
    private static Gen5ShaderProgram CopyProgram(int dwordCount, ulong input = InputAddress)
    {
        var code = new List<Gen5ShaderInstruction>
        {
            MoveScalar(0x00, 12, unchecked((uint)input)),
            MoveScalar(0x08, 13, (uint)(input >> 32)),
            MoveScalar(0x10, 14, unchecked((uint)OutputAddress)),
            MoveScalar(0x18, 15, (uint)(OutputAddress >> 32)),
            MoveVector(0x20, 0, 0),
        };
        var pc = 0x28u;
        var copies = dwordCount / 2;
        for (var index = 0; index < dwordCount - copies; index++)
        {
            code.Add(GlobalMemory(pc, "GlobalLoadDword", 12, 0, (uint)(1 + index % 32), 0, offset: index * 4));
            pc += 8;
            if (index < copies)
            {
                code.Add(GlobalMemory(pc, "GlobalStoreDword", 14, 0, 0, (uint)(1 + index % 32), offset: index * 4));
                pc += 8;
            }
        }

        code.Add(EndProgram(pc));
        return Program([.. code]);
    }

    private static List<SpirvOp> Opcodes(byte[] spirv)
    {
        var words = new uint[spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(spirv, 0, words, 0, spirv.Length);
        var opcodes = new List<SpirvOp>();
        for (var offset = 5; offset < words.Length; offset += (int)(words[offset] >> 16))
        {
            opcodes.Add((SpirvOp)(words[offset] & 0xFFFF));
        }

        return opcodes;
    }
}
