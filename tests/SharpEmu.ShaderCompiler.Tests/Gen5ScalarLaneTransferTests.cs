// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Vulkan;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using System.Buffers.Binary;
using System.Diagnostics;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5ScalarLaneTransferTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConditionalMove64_PreservesOldPairWhenSccIsClear(bool scc)
    {
        const ulong address = 0x1000;
        var memory = new TestCpuMemory(address, 0x100);
        uint[] words =
        [
            scc ? 0xBE800380u : 0xBE800381u, // s_mov_b32 s0, 0 or 1
            0xBE8203A1, // s_mov_b32 s2, 33
            0xBE8303AC, // s_mov_b32 s3, 44
            0xBE84038B, // s_mov_b32 s4, 11
            0xBE850396, // s_mov_b32 s5, 22
            0xBF008000, // s_cmp_eq_i32 s0, 0
            0xBE840602, // s_cmov_b64 s[4:5], s[2:3]
            0xBF810000,
        ];
        Span<byte> bytes = stackalloc byte[words.Length * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[(index * sizeof(uint))..], words[index]);
        }
        Assert.True(memory.TryWrite(address, bytes));
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(new CpuContext(memory, Generation.Gen5), address, out var program, out var error), error);
        var move = program.Instructions[6];
        Assert.Equal("SCselectB64", move.Opcode);
        Assert.Equal([Gen5Operand.Scalar(2), Gen5Operand.Scalar(4)], move.Sources);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(ResourceTestProgram.Request(program), out _, out error), error);

        var instructions = program.Instructions.Take(7).ToList();
        instructions.Add(ResourceTestProgram.ScalarLoad(28, 4, destination: 100));
        instructions.Add(ResourceTestProgram.EndProgram(36));
        var plan = ResourceTestProgram.Extract(new Gen5ShaderProgram(address, instructions), userDataCount: 0);
        var evaluator = new RuntimeValueEvaluator(plan, ResourceTestProgram.Inputs([]));
        var handle = plan.Accesses.Single()!.Handle!;
        Assert.True(evaluator.Evaluate(handle.Operands[0], out var low));
        Assert.True(evaluator.Evaluate(handle.Operands[1], out var high));
        Assert.Equal(scc ? 33u : 11u, low);
        Assert.Equal(scc ? 44u : 22u, high);
    }

    [Fact]
    public void DecoderContinuesPastEndProgramForForwardBranchTarget()
    {
        const ulong shaderAddress = 0x1000;
        var memory = new TestCpuMemory(shaderAddress, 0x100);
        uint[] words =
        [
            0xBF880001, // s_cbranch_execz +1 -> pc 0x8
            0xBF810000, // s_endpgm on the fallthrough path
            0xBF800000, // s_nop 0 at the taken target
            0xBF810000, // s_endpgm on the taken path
        ];
        Span<byte> shader = stackalloc byte[words.Length * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(
                shader[(index * sizeof(uint))..],
                words[index]);
        }

        Assert.True(memory.TryWrite(shaderAddress, shader));
        var ctx = new CpuContext(memory, Generation.Gen5);
        Assert.True(
            Gen5ShaderTranslator.TryDecodeProgram(
                ctx,
                shaderAddress,
                out var program,
                out var decodeError),
            decodeError);

        Assert.Equal(
            ["SCbranchExecz", "SEndpgm", "SNop", "SEndpgm"],
            program.Instructions.Select(static instruction => instruction.Opcode));
        Assert.Equal(
            [0u, 4u, 8u, 12u],
            program.Instructions.Select(static instruction => instruction.Pc));
    }

    [Fact]
    public void ScalarBlockerOpcodesDecodeAndCompile()
    {
        const ulong shaderAddress = 0x1000;
        var memory = new TestCpuMemory(shaderAddress, 0x100);
        uint[] words =
        [
            0xBF130200, // s_cmp_lg_u64 s[0:1], s[2:3]
            0xBE861404, // s_ff1_i32_b64 s6, s[4:5]
            0xBEEB106A, // s_bcnt1_i32_b64 s107, s[106:107]
            0xBE890908, // s_wqm_b32 s9, s8
            0xBF810000, // s_endpgm
        ];
        Span<byte> shader = stackalloc byte[words.Length * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(
                shader[(index * sizeof(uint))..],
                words[index]);
        }

        Assert.True(memory.TryWrite(shaderAddress, shader));
        var ctx = new CpuContext(memory, Generation.Gen5);
        Assert.True(
            Gen5ShaderTranslator.TryDecodeProgram(
                ctx,
                shaderAddress,
                out var program,
                out var decodeError),
            decodeError);
        Assert.Collection(
            program.Instructions,
            instruction => Assert.Equal("SCmpLgU64", instruction.Opcode),
            instruction => Assert.Equal("SFF1I32B64", instruction.Opcode),
            instruction => Assert.Equal("SBcnt1I32B64", instruction.Opcode),
            instruction => Assert.Equal("SWqmB32", instruction.Opcode),
            instruction => Assert.Equal("SEndpgm", instruction.Opcode));

        var request = ResourceTestProgram.Request(program);
        Assert.True(
            Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var compileError),
            compileError);

        var opcodes = ReadSpirvOpcodes(compiled.Spirv);
        Assert.Contains((ushort)SpirvOp.INotEqual, opcodes);
        Assert.Contains((ushort)SpirvOp.Select, opcodes);
        Assert.Contains((ushort)SpirvOp.IMul, opcodes);
        Assert.Contains((ushort)SpirvOp.BitCount, opcodes);
    }

    [Fact]
    public void FlbitI32B64DecodesAndCompiles()
    {
        const ulong shaderAddress = 0x1000;
        var memory = new TestCpuMemory(shaderAddress, 0x100);
        Span<byte> shader = stackalloc byte[2 * sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(shader, 0xBE821600);
        BinaryPrimitives.WriteUInt32LittleEndian(shader[sizeof(uint)..], 0xBF810000);

        Assert.True(memory.TryWrite(shaderAddress, shader));
        var context = new CpuContext(memory, Generation.Gen5);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(
            context, shaderAddress, out var program, out var decodeError), decodeError);
        var scan = program.Instructions[0];
        Assert.Equal("SFlbitI32B64", scan.Opcode);
        Assert.Equal([Gen5Operand.Scalar(0)], scan.Sources);
        Assert.Equal([Gen5Operand.Scalar(2)], scan.Destinations);
        Assert.Equal(1u, scan.DestinationWidth);

        var request = ResourceTestProgram.Request(program);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(
            request, out var compiled, out var compileError), compileError);
        Assert.Contains((ushort)SpirvOp.ExtInst, ReadSpirvOpcodes(compiled.Spirv));
        ValidateWithInstalledSdk(compiled.Spirv);
    }

    [Theory]
    [InlineData(0ul, uint.MaxValue)]
    [InlineData(1ul, 63u)]
    [InlineData(1ul << 32, 31u)]
    [InlineData(1ul << 40, 23u)]
    [InlineData(1ul << 63, 0u)]
    public void FlbitI32B64CountsLeadingZeros(ulong source, uint expected)
    {
        Gen5ShaderInstruction[] instructions =
        [
            ResourceTestProgram.MoveScalar(0, 0, (uint)source),
            ResourceTestProgram.MoveScalar(4, 1, (uint)(source >> 32)),
            ResourceTestProgram.Sop1(8, "SFlbitI32B64", 2, Gen5Operand.Scalar(0)),
            ResourceTestProgram.ScalarLoad(12, 2, 100),
            ResourceTestProgram.EndProgram(20),
        ];
        var plan = ResourceTestProgram.Extract(new Gen5ShaderProgram(0, instructions), userDataCount: 0);
        var access = Assert.Single(plan.Accesses);
        var evaluator = new RuntimeValueEvaluator(plan, ResourceTestProgram.Inputs([]));
        Assert.True(evaluator.Evaluate(access!.Handle!.Operands[0], out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("SBcnt1I32B64")]
    [InlineData("SFF1I32B64")]
    [InlineData("SFlbitI32B64")]
    public void ScalarPairScanKeepsTheAdjacentUserDataRegisterLive(string opcode)
    {
        var program = new Gen5ShaderProgram(0,
        [
            ResourceTestProgram.Sop1(0, opcode, 0, Gen5Operand.Scalar(4)),
            ResourceTestProgram.MoveScalarRegister(4, 6, 1),
            ResourceTestProgram.EndProgram(8),
        ]);

        var registers = BindingLayout.CollectUserDataRegisters(program, 0, 8);
        Assert.Equal(new uint[] { 1, 4, 5 }, registers);
    }

    // A VOP3 compare writes its lane mask to one SGPR in a wave32 wave, so the next register keeps its user data.
    [Theory]
    [InlineData("VCmpGtU64")]
    [InlineData("VCmpEqF64")]
    public void VectorCompareMaskKeepsTheAdjacentUserDataRegisterLive(string opcode)
    {
        var program = new Gen5ShaderProgram(0,
        [
            new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3, opcode, [0u, 0u],
                [Gen5Operand.Vector(0), Gen5Operand.Vector(2)], [Gen5Operand.Scalar(4)],
                new Gen5Vop3Control(0, 0, 0, false, 0, 4)),
            ResourceTestProgram.MoveScalarRegister(8, 6, 5),
            ResourceTestProgram.EndProgram(12),
        ]);

        var registers = BindingLayout.CollectUserDataRegisters(program, 0, 8);
        Assert.Equal(new uint[] { 5 }, registers);
    }

    [Fact]
    public void ScalarBlockerOpcodesMatchRdna2Semantics()
    {
        List<Gen5ShaderInstruction> instructions =
        [
            ScalarInstruction(
                0,
                Gen5ShaderEncoding.Sopc,
                "SCmpLgU64",
                [Gen5Operand.Scalar(0), Gen5Operand.Scalar(2)]),
            ScalarInstruction(
                4,
                Gen5ShaderEncoding.Sop1,
                "SFF1I32B64",
                [Gen5Operand.Scalar(4)],
                Gen5Operand.Scalar(6)),
            ScalarInstruction(
                8,
                Gen5ShaderEncoding.Sop2,
                "SCselectB32",
                [
                    new Gen5Operand(Gen5OperandKind.LiteralConstant, 0xAA),
                    new Gen5Operand(Gen5OperandKind.LiteralConstant, 0xBB),
                ],
                Gen5Operand.Scalar(7)),
            ScalarInstruction(
                12,
                Gen5ShaderEncoding.Sop1,
                "SWqmB32",
                [Gen5Operand.Scalar(8)],
                Gen5Operand.Scalar(9)),
            ScalarInstruction(
                16,
                Gen5ShaderEncoding.Sop2,
                "SCselectB32",
                [
                    new Gen5Operand(Gen5OperandKind.LiteralConstant, 1),
                    new Gen5Operand(Gen5OperandKind.LiteralConstant, 0),
                ],
                Gen5Operand.Scalar(10)),
            ScalarInstruction(
                20,
                Gen5ShaderEncoding.Sop1,
                "SBcnt1I32B64",
                [Gen5Operand.Scalar(11)],
                Gen5Operand.Scalar(13)),
            ScalarInstruction(
                24,
                Gen5ShaderEncoding.Sop2,
                "SCselectB32",
                [
                    new Gen5Operand(Gen5OperandKind.LiteralConstant, 1),
                    new Gen5Operand(Gen5OperandKind.LiteralConstant, 0),
                ],
                Gen5Operand.Scalar(14)),
            ResourceTestProgram.EndProgram(28),
        ];
        uint[] userData = [0, 0, 1, 0, 0, 0x100, 0, 0, 0x10, 0, 0, 0xF0F0_F0F0, 0x8000_0000];
        uint[] resultRegisters = [6, 7, 9, 10, 13, 14];
        instructions.RemoveAt(instructions.Count - 1);
        for (var index = 0; index < resultRegisters.Length; index++)
        {
            instructions.Add(ResourceTestProgram.ScalarLoad(
                28 + (uint)index * 8, resultRegisters[index], destination: 100));
        }
        instructions.Add(ResourceTestProgram.EndProgram(28 + (uint)resultRegisters.Length * 8));
        var inputBytes = (uint)userData.Length * 8;
        var initialized = userData.Select((value, index) =>
            ResourceTestProgram.MoveScalar((uint)index * 8, (uint)index, value)).ToList();
        initialized.AddRange(instructions.Select(instruction => instruction with { Pc = instruction.Pc + inputBytes }));
        var plan = ResourceTestProgram.Extract(new Gen5ShaderProgram(0, initialized), userDataCount: 0);
        var evaluator = new RuntimeValueEvaluator(plan, ResourceTestProgram.Inputs([]));
        var actual = new List<uint>();
        foreach (var access in plan.Accesses)
        {
            Assert.True(evaluator.Evaluate(access!.Handle!.Operands[0], out var value),
                $"Cannot resolve s{resultRegisters[actual.Count]}: {access.Handle.Operands[0].Kind}.");
            actual.Add(value);
        }
        Assert.Equal([40u, 0xAAu, 0xF0u, 1u, 17u, 1u], actual);
    }

    [Fact]
    public void RelativeVectorSourceTracksM0AndCompilesDynamicRead()
    {
        const ulong shaderAddress = 0x1000;
        var memory = new TestCpuMemory(shaderAddress, 0x100);
        uint[] words =
        [
            0x7E6E870C, // v_movrels_b32 v55, v12
            0xBF810000, // s_endpgm
        ];
        Span<byte> shader = stackalloc byte[words.Length * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(
                shader[(index * sizeof(uint))..],
                words[index]);
        }

        Assert.True(memory.TryWrite(shaderAddress, shader));
        var ctx = new CpuContext(memory, Generation.Gen5);
        Assert.True(
            Gen5ShaderTranslator.TryDecodeProgram(
                ctx,
                shaderAddress,
                out var program,
                out var decodeError),
            decodeError);

        var move = Assert.Single(
            program.Instructions,
            instruction => instruction.Opcode == "VMovrelsB32");
        Assert.Equal(
            [Gen5Operand.Vector(12), Gen5Operand.Scalar(124)],
            move.Sources);
        Assert.Equal([Gen5Operand.Vector(55)], move.Destinations);

        var request = ResourceTestProgram.Request(program);
        Assert.True(
            Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var compileError),
            compileError);

        var opcodes = ReadSpirvOpcodes(compiled.Spirv);
        Assert.Contains((ushort)SpirvOp.IAdd, opcodes);
        Assert.Contains((ushort)SpirvOp.ULessThan, opcodes);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void OneLaneWaveKeepsSgprsSpilledToOtherLanes(bool subgroups, bool expectSlot)
    {
        // Astro Bot's skinning vertex shader saves EXEC this way and restores it before a
        // waterfall loop; one-lane waves used to read lane 0 back and spin the loop.
        const ulong shaderAddress = 0x1000;
        var memory = new TestCpuMemory(shaderAddress, 0x100);
        uint[] words =
        [
            0xD7610056, 0x0001047E, // v_writelane_b32 v86, s126, 2
            0xD7610056, 0x0001067F, // v_writelane_b32 v86, s127, 3
            0xD7600000, 0x00010556, // v_readlane_b32 s0, v86, 2
            0xD7600001, 0x00010756, // v_readlane_b32 s1, v86, 3
            0xBF810000,             // s_endpgm
        ];
        Span<byte> shader = stackalloc byte[words.Length * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(
                shader[(index * sizeof(uint))..],
                words[index]);
        }

        Assert.True(memory.TryWrite(shaderAddress, shader));
        var ctx = new CpuContext(memory, Generation.Gen5);
        Assert.True(
            Gen5ShaderTranslator.TryDecodeProgram(
                ctx,
                shaderAddress,
                out var program,
                out var decodeError),
            decodeError);

        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, 0, 64, 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
            EnableGraphicsSubgroupOperations = subgroups,
            WaveSize = 64,
        };
        Assert.True(
            Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var compileError),
            compileError);

        var text = System.Text.Encoding.ASCII.GetString(compiled.Spirv);
        Assert.Equal(expectSlot, text.Contains("v86_lane2", StringComparison.Ordinal));
        Assert.Equal(expectSlot, text.Contains("v86_lane3", StringComparison.Ordinal));
    }

    // v4 = 1 runs with the launch EXEC, then EXEC is set to lanes 48-63 alone and M0 = readfirstlane(v4) feeds a
    // relative read. A wave64 group of 48 threads launches lanes 48-63 off: they never ran v4 = 1, so M0 is not known to
    // be 1 and the read stays dynamic. In a full group the same lanes ran the write, and the read stays bounded to v1.
    [Theory]
    [InlineData(48u, 1, true)]
    [InlineData(48u, 8, true)]
    [InlineData(48u, 16, true)]
    [InlineData(64u, 1, false)]
    public void ALaneEnabledAfterLaunchKeepsARelativeReadDynamic(uint threads, int reads, bool dynamic)
    {
        var program = ResourceTestProgram.Program([
            ResourceTestProgram.Vop1(0, "VMovB32", 4, ResourceTestProgram.Operand(1)),
            ResourceTestProgram.MoveScalar(4, 126, 0),
            ResourceTestProgram.MoveScalar(8, 127, 0xFFFF0000),
            ResourceTestProgram.ReadFirstLane(16, 124, 4),
            .. Enumerable.Range(0, reads).Select(i => new Gen5ShaderInstruction(20 + 4 * (uint)i, Gen5ShaderEncoding.Vop1,
                "VMovrelsB32", [0u], [Gen5Operand.Vector(0), Gen5Operand.Scalar(124)], [Gen5Operand.Vector(5 + (uint)i)], null)),
            ResourceTestProgram.EndProgram(20 + 4 * (uint)reads)]);
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Compute);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 64, LocalSizeX = threads };
        Assert.True(
            Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var compileError), compileError);

        // A dynamic relative read goes through the register reader function; a bounded one names its registers.
        var text = System.Text.Encoding.ASCII.GetString(compiled.Spirv);
        Assert.Equal(dynamic, text.Contains("RelativeRegister", StringComparison.Ordinal));
        Assert.Equal(reads == 16 ? 1 : 0, RuntimeBufferFormatTests.FunctionControls(compiled.Spirv).Count(c => c == 2));
        ValidateWithInstalledSdk(compiled.Spirv);
    }

    private static Gen5ShaderInstruction ScalarInstruction(
        uint pc,
        Gen5ShaderEncoding encoding,
        string opcode,
        IReadOnlyList<Gen5Operand> sources,
        Gen5Operand? destination = null) =>
        new(
            pc,
            encoding,
            opcode,
            [0u],
            sources,
            destination.HasValue ? [destination.Value] : [],
            null);

    internal static void ValidateWithInstalledSdk(byte[] spirv)
    {
        var sdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
        var validator = sdk is null ? null : Path.Combine(sdk, "Bin", "spirv-val.exe");
        if (validator is null || !File.Exists(validator))
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), $"sharpemu-flbit-{Guid.NewGuid():N}.spv");
        try
        {
            File.WriteAllBytes(path, spirv);
            using var process = Process.Start(new ProcessStartInfo(validator)
            {
                ArgumentList = { "--target-env", "vulkan1.2", path },
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            })!;
            var output = process.StandardError.ReadToEnd() + process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, output);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static IReadOnlyList<ushort> ReadSpirvOpcodes(byte[] spirv)
    {
        var opcodes = new List<ushort>();
        for (var offset = 5 * sizeof(uint); offset < spirv.Length;)
        {
            var instruction = BinaryPrimitives.ReadUInt32LittleEndian(
                spirv.AsSpan(offset));
            var wordCount = checked((int)(instruction >> 16));
            Assert.True(wordCount > 0);
            opcodes.Add((ushort)instruction);
            offset += wordCount * sizeof(uint);
        }

        return opcodes;
    }

    private sealed class TestCpuMemory(ulong baseAddress, int size) : ICpuMemory
    {
        private readonly byte[] _storage = new byte[size];

        public bool TryRead(ulong virtualAddress, Span<byte> destination)
        {
            if (!TryResolve(virtualAddress, destination.Length, out var offset))
            {
                return false;
            }

            _storage.AsSpan(offset, destination.Length).CopyTo(destination);
            return true;
        }

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source)
        {
            if (!TryResolve(virtualAddress, source.Length, out var offset))
            {
                return false;
            }

            source.CopyTo(_storage.AsSpan(offset, source.Length));
            return true;
        }

        private bool TryResolve(
            ulong virtualAddress,
            int length,
            out int offset)
        {
            offset = 0;
            if (virtualAddress < baseAddress)
            {
                return false;
            }

            var relative = virtualAddress - baseAddress;
            if (relative + (ulong)length > (ulong)_storage.Length)
            {
                return false;
            }

            offset = (int)relative;
            return true;
        }
    }
}
