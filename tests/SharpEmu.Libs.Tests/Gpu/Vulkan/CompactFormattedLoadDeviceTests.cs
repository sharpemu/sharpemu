// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using Xunit.Abstractions;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// A compute program's formatted reads through a V# it loads from memory (the format comes from the V# at run time), lowered
// by default (every format decoded at each read, DeviceBufferFormatLoadValues) and compactly (one dword range and the shared
// decodeTypedElement, CompactDeviceBufferFormatLoadValues), run on the same pages and lanes: every destination must match.
// CompactMemoryAccessPolicy moves a program between the two by its read count (Ghost of Yotei's cs F84BC15C66F7B4DB went from
// the default to the compact lowering), so they must read the same values, and the compact lowering must report every
// missing page the default one reports (it may report more: it reads the element's dwords as one range). Reads: D16
// xyzw/xy/x/hi-x and xyzw/xy/x, raw dwordx4/x3, and the scalar reads S_BUFFER_LOAD_DWORDX8 / S_LOAD_DWORDX8. Cases:
// all 128 unified formats, three destination selects, data inside one page, 20 bytes before a mapped and an unmapped second
// page, num_records inside the lanes, a base above the page table; 32 lanes at 7-byte steps.
public sealed class CompactFormattedLoadDeviceTests(HeadlessVulkanFixture fixture, ITestOutputHelper output) : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong PageSize = Gen5SpirvTranslator.DeviceAddressPageSize;
    private const ulong GuestBase = 64 * PageSize;
    private const ulong TableEntries = 4096;
    private const uint ResultRegister = 4;
    private const uint Lanes = 32;
    private const uint LaneBytes = 256;
    private const uint ResultBytes = Lanes * LaneBytes;
    private const uint HiPreset = 0xABCD1234;

    [Fact]
    public void DeviceReadsThroughARunTimeVSharpMatchInBothLowerings()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var program = FormattedReadProgram();
        var standard = Compile(program, compact: false);
        var compact = Compile(program, compact: true);
        output.WriteLine($"module: {standard.Spirv.Length} B default, {compact.Spirv.Length} B compact");
        Assert.Contains("decodeTypedElement", System.Text.Encoding.ASCII.GetString(compact.Spirv));

        (ulong Base, uint Records, bool SecondPage)[] cases =
        [
            (GuestBase + 512, 0x10000, true),
            (GuestBase + PageSize - 20, 0x10000, true),
            (GuestBase + PageSize - 20, 0x10000, false),
            (GuestBase + 512, 150, true),
            (0x0000_1000_0000_0000, 0x10000, true),
        ];
        uint[] selects = [4 | (5 << 3) | (6 << 6) | (7 << 9), 6 | (5 << 3) | (4 << 6) | (1 << 9), 7 | (0 << 3) | (4 << 6) | (5 << 9)];
        long dispatches = 0, words = 0, mismatches = 0, live = 0, faultMismatches = 0, faulted = 0, onlyDefault = 0, onlyCompact = 0;
        var firstMismatch = string.Empty;
        var firstFault = string.Empty;
        using var harness = new ImageTestHarness(vulkan!);
        var first = ImageTestHarness.Pattern((int)PageSize, 51);
        var second = ImageTestHarness.Pattern((int)PageSize, 52);
        for (uint format = 0; format < 128; format++)
        {
            foreach (var select in selects)
            {
                using var standardRunner = new LayoutComputeRunner(harness, standard.Request, standard.Spirv);
                using var compactRunner = new LayoutComputeRunner(harness, compact.Request, compact.Spirv);
                foreach (var (dataBase, records, secondPage) in cases)
                {
                    var page = (byte[])first.Clone();
                    BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(0), (uint)dataBase);
                    BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(4), (uint)(dataBase >> 32) & 0xFFFF);
                    BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(8), records);
                    BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(12), select | (format << 12));
                    var a = Run(harness, standardRunner, standard, page, secondPage ? second : null);
                    var b = Run(harness, compactRunner, compact, page, secondPage ? second : null);
                    if (format == 75 && (select & 7) == 6 && dataBase == GuestBase + 512)
                    {
                        var expected = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(516));
                        Assert.Equal((expected, expected), (a.Result[10], b.Result[10]));
                        var start = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(512));
                        Assert.Equal((0u, start, 0u, start), (a.Result[14], a.Result[15], b.Result[14], b.Result[15]));
                    }
                    if (format == 71 && select == selects[0] && dataBase == GuestBase + 512) AssertHalfFloats(page, b.Result, records);
                    dispatches++;
                    for (var index = 0; index < a.Result.Length; index++)
                    {
                        words++;
                        if (a.Result[index] != 0) live++;
                        if (a.Result[index] == b.Result[index]) continue;
                        if (mismatches++ == 0)
                        {
                            firstMismatch = $"format {format} select 0x{select:X3} base 0x{dataBase:X} records {records} second page {secondPage}: " +
                                $"lane {index / (LaneBytes / 4)} destination {index % (LaneBytes / 4)}: default {a.Result[index]:X8} compact {b.Result[index]:X8}";
                        }
                    }

                    // The missing-page bitmap (the default lowering also writes a record at the buffer's end).
                    for (var index = 0; index < (int)(TableEntries / 32); index++)
                    {
                        if (a.Faults[index] != 0) faulted++;
                        if (a.Faults[index] == b.Faults[index]) continue;
                        faultMismatches++;
                        onlyDefault += System.Numerics.BitOperations.PopCount(a.Faults[index] & ~b.Faults[index]);
                        onlyCompact += System.Numerics.BitOperations.PopCount(b.Faults[index] & ~a.Faults[index]);
                        if (firstFault.Length == 0)
                        {
                            firstFault = $"format {format} select 0x{select:X3} base 0x{dataBase:X} records {records} second page {secondPage}: " +
                                $"word {index}: default {a.Faults[index]:X8} compact {b.Faults[index]:X8}";
                        }
                    }
                }
            }
        }

        harness.AssertNoValidationMessages();
        output.WriteLine($"{dispatches} dispatch pairs, {words} destination words compared ({live} nonzero), {mismatches} mismatches; " +
            $"{faulted} nonzero fault words, {faultMismatches} fault mismatches on {vulkan!.DeviceName}");
        if (firstMismatch.Length != 0) output.WriteLine($"first mismatch: {firstMismatch}");
        output.WriteLine($"missing pages reported only by the default lowering: {onlyDefault}, only by the compact one: {onlyCompact}");
        if (firstFault.Length != 0) output.WriteLine($"first fault mismatch: {firstFault}");
        Assert.True(live > 0 && faulted > 0, "the cases read data and record faults");
        Assert.Equal(0, mismatches);
        Assert.Equal(0, onlyDefault);
    }

    // X, XYZW and XY of 16_16_16_16_FLOAT in component order, whose dword-aligned elements skip the general decode (every
    // fourth lane): each component is its half widened, and a read past num_records is zero.
    private static void AssertHalfFloats(byte[] page, uint[] result, uint records)
    {
        for (var lane = 0; lane < Lanes; lane++)
        {
            foreach (var (register, count) in new[] { (10, 1), (11, 4), (20, 2) })
            {
                for (var component = 0; component < count; component++)
                {
                    var half = BinaryPrimitives.ReadHalfLittleEndian(page.AsSpan(512 + 7 * lane + 2 * component));
                    var expected = 7 * lane + 2 * count <= records ? (float)half : 0f;
                    var actual = BitConverter.UInt32BitsToSingle(result[lane * (LaneBytes / 4) + register - 8 + component]);
                    Assert.True(expected.Equals(actual), $"lane {lane} v{register + component}: {expected:R}, not {actual:R}");
                }
            }
        }
    }

    // Every byte of an 8_UNORM and every half of a 16_16_16_16_FLOAT, which the shared read returns before its general decode,
    // has the bits the default lowering gives it. Elements that end at the page's end, at num_records and past both are
    // among them, with the next page mapped and missing.
    [Theory]
    [InlineData(1u, 1)]
    [InlineData(71u, 8)]
    public void CommonElementsKeepTheirBits(uint format, int bytes)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var program = FormattedReadProgram();
        var standard = Compile(program, compact: false);
        var compact = Compile(program, compact: true);
        using var harness = new ImageTestHarness(vulkan!);
        var seen = new HashSet<uint>();
        var second = ImageTestHarness.Pattern((int)PageSize, 52);

        // One value per lane of each read: the bytes at 7-byte steps hold base, base + 1 and so on.
        for (var part = 0; part < (bytes == 1 ? 8 : 2048); part += bytes == 1 ? 1 : 97)
        {
            using var standardRunner = new LayoutComputeRunner(harness, standard.Request, standard.Spirv);
            using var compactRunner = new LayoutComputeRunner(harness, compact.Request, compact.Spirv);
            foreach (var (start, records, secondPage) in new[]
            {
                (512u, 0x10000u, true), (512u, 7u * 20 + (uint)bytes - 1, true),
                ((uint)PageSize - 7 * 16, 0x10000u, true), ((uint)PageSize - 7 * 16, 0x10000u, false),
                ((uint)PageSize - 7 * 16 - 4, 0x10000u, false),
            })
            {
                var page = new byte[PageSize];
                for (var lane = 0; lane < Lanes; lane++)
                {
                    for (var component = 0; component < (bytes == 1 ? 1 : 4); component++)
                    {
                        var at = (int)start + 7 * lane + 2 * component;
                        if (bytes == 1 && at < page.Length) page[at] = (byte)(part * Lanes + lane);
                        if (bytes == 8 && at + 1 < page.Length)
                            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(at), (ushort)((part * Lanes + lane) * 4 + component));
                    }
                }

                BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(0), (uint)GuestBase + start);
                BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(4), (uint)((GuestBase + start) >> 32));
                BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(8), records);
                BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(12), 0xFACu | (format << 12));
                var a = Run(harness, standardRunner, standard, page, secondPage ? second : null);
                var b = Run(harness, compactRunner, compact, page, secondPage ? second : null);
                Assert.Equal(a.Result, b.Result);
                for (var word = 0; word < (int)(TableEntries / 32); word++) Assert.Equal(0u, a.Faults[word] & ~b.Faults[word]);
                if (secondPage && start > 512)
                {
                    // A watched page gives the same bytes and is reported.
                    var watched = Run(harness, compactRunner, compact, page, second, watchSecond: true);
                    Assert.Equal(b.Result, watched.Result);
                    var number = (GuestBase + PageSize) >> Gen5SpirvTranslator.DeviceAddressPageBits;
                    Assert.NotEqual(0u, watched.Faults[(int)(number / 32)] & (1u << (int)(number % 32)));
                }

                for (var lane = 0; lane < Lanes; lane++) seen.Add(b.Result[lane * (int)(LaneBytes / 4) + 2]);
            }
        }

        harness.AssertNoValidationMessages();
        output.WriteLine($"{seen.Count} different values of X");
        Assert.True(seen.Count >= 256);
    }

    // In the default lowering a read of several dwords through a run-time V#, formatted or raw, reads its element's dwords
    // once: the code looks up the page of an element that lies on one page and, for one that crosses a page end, its first
    // and its last dword's, not one page per dword (four, and eight for the two dwords of every formatted component).
    [Theory]
    [InlineData("BufferLoadFormatXy", 2u)]
    [InlineData("BufferLoadFormatD16X", 1u)]
    [InlineData("BufferLoadFormatXyzw", 4u)]
    [InlineData("BufferLoadDwordx2", 2u)]
    [InlineData("BufferLoadDwordx4", 4u)]
    public void DefaultLoweringLooksAnElementUpOncePerPage(string opcode, uint dwords)
    {
        static Gen5ShaderProgram Read(string? opcode, uint dwords)
        {
            var instructions = new List<Gen5ShaderInstruction>
            {
                Vop2(0, "VAddU32", 2, Operand((uint)GuestBase), Gen5Operand.Vector(0)),
                ReadFirstLane(8, 12, 2),
                MoveScalar(12, 13, (uint)(GuestBase >> 32)),
                ScalarLoad(16, 12, 20, count: 4),
                Vop2(24, "VMulU32U24", 5, Operand(7), Gen5Operand.Vector(0)),
            };
            if (opcode is not null)
                instructions.Add(BufferAccess(32, opcode, 20, dwords: dwords, vectorData: 8, offsetEnabled: true, vectorAddress: 5));
            instructions.Add(EndProgram(40));
            return Program(instructions.ToArray());
        }

        var lookups = PageTableLookups(Compile(Read(opcode, dwords), compact: false).Spirv) -
            PageTableLookups(Compile(Read(null, 0), compact: false).Spirv);
        Assert.Equal(3, lookups);
    }

    // OpAccessChain instructions into the page table block.
    private static int PageTableLookups(byte[] spirv)
    {
        var words = new uint[spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(spirv, 0, words, 0, spirv.Length);
        uint table = 0;
        var chains = new List<uint>();
        for (var offset = 5; offset < words.Length; offset += checked((int)(words[offset] >> 16)))
        {
            var op = (SpirvOp)(words[offset] & 0xFFFF);
            var length = (int)(words[offset] >> 16);
            if (op == SpirvOp.Name &&
                System.Text.Encoding.ASCII.GetString(MemoryMarshal.AsBytes(words.AsSpan(offset + 2, length - 2))).TrimEnd('\0') == "deviceAddressPageTable")
                table = words[offset + 1];
            else if (op == SpirvOp.AccessChain)
                chains.Add(words[offset + 3]);
        }

        Assert.NotEqual(0u, table);
        return chains.Count(chain => chain == table);
    }

    private sealed record Compiled(ShaderResourcePlan Plan, ShaderCompileRequest Request, byte[] Spirv);

    // The plan as ShaderResourcePlan makes it, with the compact lowering chosen or not (as CompactMemoryAccessPolicy would).
    private static Compiled Compile(Gen5ShaderProgram program, bool compact)
    {
        var plan = Extract(program);
        Assert.True(plan.Info.UsesDeviceAddresses);
        plan.Info.UsesDeviceAddressFallback = compact;
        var resources = ResourceMaterializer.ApplyTo(plan, ResourceSpecialization.Default(plan.Info));
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(program, 0, 64, plan.Graph.ExcludedUserDataRegisters),
            BindingLayout.UsesGlobalDataShare(program), ShaderCompileRequest.RequiresFlattenedTable(plan, resources),
            BindingLayout.ReadsShaderBase(program));
        Assert.Equal(compact, layout.Find(DescriptorBindingKind.DeviceAddressFallback) is not null);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = Lanes, ThreadCountX = Lanes, ScratchDwords = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return new Compiled(plan, request, shader.Spirv);
    }

    // s[20:23] = the V# at GuestBase (read through the page table), v5 = lane * 7, v8..v47 preset, the vector reads into
    // v8..v30, the scalar reads into v31..v46, and v8..v47 stored as lane * 256 bytes of the result buffer (s[4:7]).
    private static Gen5ShaderProgram FormattedReadProgram()
    {
        var instructions = new List<Gen5ShaderInstruction>
        {
            Vop2(0, "VAddU32", 2, Operand((uint)GuestBase), Gen5Operand.Vector(0)),
            ReadFirstLane(8, 12, 2),
            MoveScalar(12, 13, (uint)(GuestBase >> 32)),
            ScalarLoad(16, 12, 20, count: 4),
            Vop2(24, "VMulU32U24", 5, Operand(7), Gen5Operand.Vector(0)),
        };
        uint pc = 32;
        // Every stored register starts known: D16 reads keep the other half.
        for (uint register = 8; register < 48; register++, pc += 8)
        {
            instructions.Add(MoveVector(pc, register, HiPreset));
        }

        (string Opcode, uint Dwords, uint Data)[] reads =
        [
            ("BufferLoadFormatD16Xyzw", 2, 8),
            ("BufferLoadFormatX", 1, 10),
            ("BufferLoadFormatXyzw", 4, 11),
            ("BufferLoadFormatD16X", 1, 15),
            ("BufferLoadFormatD16Xy", 1, 17),
            ("BufferLoadFormatXy", 2, 20),
            ("BufferLoadFormatD16HiX", 1, 19),
            ("BufferLoadDwordx4", 4, 24),
            ("BufferLoadDwordx3", 3, 28),
        ];
        foreach (var (opcode, dwords, data) in reads)
        {
            instructions.Add(BufferAccess(pc, opcode, 20, dwords: dwords, vectorData: data, offsetEnabled: true, vectorAddress: 5));
            pc += 8;
        }

        // Z of a 32_32_32_32 element at -4 starts at byte 4.
        instructions.Add(MoveVector(pc, 7, 0xFFFF_FFFCu));
        instructions.Add(BufferAccess(pc + 8, "BufferLoadFormatX", 20, vectorData: 18, offsetEnabled: true, vectorAddress: 7));
        pc += 16;

        // Raw scalar reads: eight dwords through the V# and eight from the V#'s address + 16, moved to v31..v46.
        instructions.Add(ScalarBufferLoad(pc, 20, 32, count: 8));
        pc += 8;
        instructions.Add(ScalarLoad(pc, 12, 40, count: 8, immediateOffset: 16));
        pc += 8;
        for (uint register = 0; register < 16; register++, pc += 4)
        {
            instructions.Add(MoveVectorFromScalar(pc, 31 + register, 32 + register));
        }

        // Two dwords from -4 on: none, then the first of the buffer.
        instructions.Add(MoveScalar(pc, 50, 0xFFFF_FFFCu));
        instructions.Add(ScalarBufferLoad(pc + 8, 20, 48, count: 2, dynamicOffsetRegister: 50));
        instructions.Add(MoveVectorFromScalar(pc + 16, 22, 48));
        instructions.Add(MoveVectorFromScalar(pc + 20, 23, 49));
        pc += 24;

        instructions.Add(Vop2(pc, "VLshlrevB32", 6, Operand(8), Gen5Operand.Vector(0)));
        pc += 4;
        for (uint part = 0; part < 10; part++, pc += 8)
        {
            instructions.Add(BufferAccess(pc, "BufferStoreDwordx4", ResultRegister, offset: (int)(part * 16), dwords: 4,
                vectorData: 8 + part * 4, offsetEnabled: true, vectorAddress: 6));
        }

        instructions.Add(EndProgram(pc));
        return Program(instructions.ToArray());
    }

    private static (uint[] Result, uint[] Faults) Run(ImageTestHarness harness, LayoutComputeRunner runner, Compiled compiled,
        byte[] firstPage, byte[]? secondPage, bool watchSecond = false)
    {
        var result = runner.CreateBuffer(ResultBytes);
        var fault = runner.CreateBuffer(TableEntries / 8 + 64);
        var pages = new List<(ulong, GpuBuffer, ulong)> { (GuestBase, runner.CreateBuffer(firstPage, PageSize), 0) };
        if (secondPage is not null) pages.Add((GuestBase + PageSize, runner.CreateBuffer(secondPage, PageSize), watchSecond ? Gen5SpirvTranslator.WatchedPageBit : 0));
        var table = runner.CreatePageTable(TableEntries, pages);
        var registers = new uint[256];
        registers[ResultRegister + 2] = ResultBytes;
        var bound = new Dictionary<DescriptorBindingKind, GpuBuffer[]>
        {
            [DescriptorBindingKind.Buffers] = [result],
            [DescriptorBindingKind.DeviceAddressPageTable] = [table],
            [DescriptorBindingKind.FaultBuffer] = [fault],
        };
        harness.Run(() => runner.Dispatch(registers, bound, 1, flattenedTable: new uint[Math.Max(compiled.Plan.FlattenedTableReservedCount, 1)]));
        return (Words(runner.ReadBack(result, 0, ResultBytes)), Words(runner.ReadBack(fault, 0, fault.Size)));
    }

    private static uint[] Words(byte[] bytes)
    {
        var words = new uint[bytes.Length / 4];
        for (var index = 0; index < words.Length; index++) words[index] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * 4));
        return words;
    }
}
