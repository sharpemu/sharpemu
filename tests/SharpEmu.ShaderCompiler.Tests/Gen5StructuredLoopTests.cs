// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Diagnostics;
using SharpEmu.HLE;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

// A loop closed by a backward branch is emitted as a structured SPIR-V loop instead of the PC
// dispatcher, with conditional exits from its body as breaks. Any other backward edge falls back
// to the guarded in-order blocks.
public sealed class Gen5StructuredLoopTests
{
    private const uint MoveFour = 0xBE800384;       // s_mov_b32 s0, 4
    private const uint SubtractOne = 0x80808100;    // s_sub_u32 s0, s0, 1
    private const uint CompareNotZero = 0xBF078000; // s_cmp_lg_u32 s0, 0
    private const uint CompareTwo = 0xBF068200;     // s_cmp_eq_u32 s0, 2
    private const uint CompareZero = 0xBF068000;    // s_cmp_eq_u32 s0, 0
    private const uint EndProgram = 0xBF810000;     // s_endpgm

    [Fact]
    public void BackwardConditionalBranchBecomesAStructuredLoop()
    {
        var spirv = Compile(MoveFour, SubtractOne, CompareNotZero, 0xBF85FFFD /* s_cbranch_scc1 0x04 */, EndProgram);

        var opcodes = Opcodes(spirv);
        Assert.Contains(SpirvOp.LoopMerge, opcodes);
        Assert.DoesNotContain(SpirvOp.Switch, opcodes);
        ValidateWhenAvailable(spirv);
    }

    [Fact]
    public void ConditionalExitFromTheBodyBecomesABreak()
    {
        var spirv = Compile(
            MoveFour, SubtractOne, CompareTwo,
            0xBF850002, // s_cbranch_scc1 0x18, past the loop
            CompareNotZero,
            0xBF85FFFB, // s_cbranch_scc1 0x04
            EndProgram);

        var opcodes = Opcodes(spirv);
        Assert.Contains(SpirvOp.LoopMerge, opcodes);
        Assert.DoesNotContain(SpirvOp.Switch, opcodes);
        ValidateWhenAvailable(spirv);
    }

    [Fact]
    public void UnconditionalBackBranchLoopLeftByABreakIsStructured()
    {
        var spirv = Compile(
            MoveFour, SubtractOne, CompareZero,
            0xBF850001, // s_cbranch_scc1 0x14, past the loop
            0xBF82FFFC, // s_branch 0x04
            EndProgram);

        var opcodes = Opcodes(spirv);
        Assert.Contains(SpirvOp.LoopMerge, opcodes);
        Assert.DoesNotContain(SpirvOp.Switch, opcodes);
        ValidateWhenAvailable(spirv);
    }

    [Fact]
    public void SecondBackEdgeToTheHeaderBecomesAContinue()
    {
        var spirv = Compile(
            MoveFour, SubtractOne, CompareTwo,
            0xBF85FFFD, // s_cbranch_scc1 0x04, a continue from the middle of the body
            CompareNotZero,
            0xBF85FFFB, // s_cbranch_scc1 0x04
            EndProgram);

        var opcodes = Opcodes(spirv);
        Assert.Contains(SpirvOp.LoopMerge, opcodes);
        Assert.DoesNotContain(SpirvOp.Switch, opcodes);
        ValidateWhenAvailable(spirv);
    }

    // s0 = 4; s1 = 0; do { s0--; s1 += 1; if (s0 == 2) continue; s1 += 16; } while (s0 != 0); where the continue is
    // taken on SCC clear, so the latch condition (SCC set) does not hold on that path.
    [Fact]
    public void AContinueUnderAConditionalLatchGoesBackToTheHeader()
    {
        var spirv = Compile(
            MoveFour,
            0xBE810380, // s_mov_b32 s1, 0
            SubtractOne, // loop:
            0x80018101, // s_add_u32 s1, s1, 1
            0xBF078200, // s_cmp_lg_u32 s0, 2
            0xBF84FFFC, // s_cbranch_scc0 loop
            0x80019001, // s_add_u32 s1, s1, 16
            CompareNotZero,
            0xBF85FFF9, // s_cbranch_scc1 loop
            EndProgram);

        Assert.True(Opcodes(spirv).Count(opcode => opcode == SpirvOp.SelectionMerge) <= 5);
        var executor = new Resources.SpirvExecutor(spirv);
        executor.Run(_ => 0, (_, _) => { });
        Assert.Equal(52ul, executor.ReadVariable("s1", string.Empty));
        ValidateWhenAvailable(spirv);
    }

    // s0 = 4; s1 = 0; for (;;) { if (s0 == 0) break; s0--; if (s0 == 2) { s1 += 16; continue; } s1 += 1; } where both
    // back edges are unconditional s_branch instructions.
    [Fact]
    public void AnUnconditionalContinueInsideAnIfIsStructured()
    {
        var spirv = Compile(
            MoveFour,
            0xBE810380, // s_mov_b32 s1, 0
            CompareZero, // loop:
            0xBF850007, // s_cbranch_scc1 exit
            SubtractOne,
            CompareTwo,
            0xBF840002, // s_cbranch_scc0 else
            0x80019001, // s_add_u32 s1, s1, 16
            0xBF82FFF9, // s_branch loop
            0x80018101, // else: s_add_u32 s1, s1, 1
            0xBF82FFF7, // s_branch loop
            EndProgram); // exit

        Assert.True(Opcodes(spirv).Count(opcode => opcode == SpirvOp.SelectionMerge) <= 5);
        var executor = new Resources.SpirvExecutor(spirv);
        executor.Run(_ => 0, (_, _) => { });
        Assert.Equal(19ul, executor.ReadVariable("s1", string.Empty));
        ValidateWhenAvailable(spirv);
    }

    // if (s0 == 0) s1 = 10; else if (s0 == 1) { if (s3 == 0) s1 = 20; else s1 = 30; } else s1 = 40; where the
    // inner then-branch jumps straight to the outer join, as compilers emit an else-if chain.
    [Theory]
    [InlineData(0u, 0u, 10ul)]
    [InlineData(1u, 0u, 20ul)]
    [InlineData(1u, 1u, 30ul)]
    [InlineData(2u, 0u, 40ul)]
    public void ABranchToTheEnclosingJoinStaysStructured(uint first, uint second, ulong expected)
    {
        var spirv = Compile(
            0xBE800380 | first,  // s_mov_b32 s0, first
            0xBE830380 | second, // s_mov_b32 s3, second
            0xBE810380,          // s_mov_b32 s1, 0
            0xBF068000,          // s_cmp_eq_u32 s0, 0
            0xBF840002,          // s_cbranch_scc0 else-if
            0xBE81038A,          // s_mov_b32 s1, 10
            0xBF820009,          // s_branch join
            0xBF068100,          // else-if: s_cmp_eq_u32 s0, 1
            0xBF840006,          // s_cbranch_scc0 else
            0xBF068003,          // s_cmp_eq_u32 s3, 0
            0xBF840002,          // s_cbranch_scc0 inner-else
            0xBE810394,          // s_mov_b32 s1, 20
            0xBF820003,          // s_branch join, past the inner join
            0xBE81039E,          // inner-else: s_mov_b32 s1, 30
            0xBF820001,          // s_branch join
            0xBE8103A8,          // else: s_mov_b32 s1, 40
            EndProgram);         // join

        // One selection per condition and the bounds check, not one guard per block.
        Assert.True(Opcodes(spirv).Count(opcode => opcode == SpirvOp.SelectionMerge) <= 5);
        var executor = new Resources.SpirvExecutor(spirv);
        executor.Run(_ => 0, (_, _) => { });
        Assert.Equal(expected, executor.ReadVariable("s1", string.Empty));
        ValidateWhenAvailable(spirv);
    }

    // if (s0 == 0) { if (s3 == 0) goto after; s1 = 10; } else s1 = 20; s1 += 1; after: s1 += 64; where the skip
    // leaves the if/else and passes the code after its join, as compilers emit an s_cbranch_execz around both.
    [Theory]
    [InlineData(0u, 0u, 64ul)]
    [InlineData(0u, 1u, 75ul)]
    [InlineData(1u, 0u, 85ul)]
    public void ABranchPastTheEnclosingJoinSkipsToItsTarget(uint first, uint second, ulong expected)
    {
        var spirv = Compile(
            0xBE800380 | first,  // s_mov_b32 s0, first
            0xBE830380 | second, // s_mov_b32 s3, second
            0xBE810380,          // s_mov_b32 s1, 0
            0xBF068000,          // s_cmp_eq_u32 s0, 0
            0xBF840004,          // s_cbranch_scc0 else
            0xBF068003,          // s_cmp_eq_u32 s3, 0
            0xBF850004,          // s_cbranch_scc1 after, past the join
            0xBE81038A,          // s_mov_b32 s1, 10
            0xBF820001,          // s_branch join
            0xBE810394,          // else: s_mov_b32 s1, 20
            0x80018101,          // join: s_add_u32 s1, s1, 1
            0x8001C001,          // after: s_add_u32 s1, s1, 64
            EndProgram);

        Assert.True(Opcodes(spirv).Count(opcode => opcode == SpirvOp.SelectionMerge) <= 5);
        var executor = new Resources.SpirvExecutor(spirv);
        executor.Run(_ => 0, (_, _) => { });
        Assert.Equal(expected, executor.ReadVariable("s1", string.Empty));
        ValidateWhenAvailable(spirv);
    }

    // s0 = 4; s1 = 0; do { s0--; s1 += 1; if (s0 == 1) break; s1 += 16; } while (s0 != 0); s1 += 64; where the break is
    // an s_branch past the latch, taken while the latch condition still holds.
    [Fact]
    public void AnUnconditionalBreakLeavesThroughTheLoopMerge()
    {
        var spirv = Compile(
            MoveFour,
            0xBE810380,  // s_mov_b32 s1, 0
            SubtractOne, // loop:
            0x80018101,  // s_add_u32 s1, s1, 1
            0xBF068100,  // s_cmp_eq_u32 s0, 1
            0xBF840001,  // s_cbranch_scc0 stay
            0xBF820003,  // s_branch exit, past the latch
            0x80019001,  // stay: s_add_u32 s1, s1, 16
            CompareNotZero,
            0xBF85FFF8,  // s_cbranch_scc1 loop
            0x8001C001,  // exit: s_add_u32 s1, s1, 64
            EndProgram);

        // The break is an OpBranch to the loop's merge block; the guarded blocks of a declined program have none.
        var opcodes = Opcodes(spirv);
        Assert.Contains(SpirvOp.LoopMerge, opcodes);
        Assert.DoesNotContain(SpirvOp.Switch, opcodes);
        Assert.Equal(1, Assert.Single(LoopBranches(spirv)).Breaks);
        var executor = new Resources.SpirvExecutor(spirv);
        executor.Run(_ => 0, (_, _) => { });
        Assert.Equal(99ul, executor.ReadVariable("s1", string.Empty));
        ValidateWhenAvailable(spirv);
    }

    // if (s0 == 0) { if (s3 == 0) goto far; if (s3 == 1) goto near; s1 = 10; } else s1 = 20; s1 += 1; near: s1 += 16;
    // far: s1 += 64; where both skips leave the if/else past its join. Landing at near must not end the skip to far:
    // with s3 == 0 only far runs.
    [Theory]
    [InlineData(0u, 0u, 64ul)]
    [InlineData(0u, 1u, 80ul)]
    [InlineData(0u, 2u, 91ul)]
    [InlineData(1u, 0u, 101ul)]
    public void ANearerSkipLandingKeepsAFartherSkipTaken(uint first, uint second, ulong expected)
    {
        var spirv = Compile(
            0xBE800380 | first,  // s_mov_b32 s0, first
            0xBE830380 | second, // s_mov_b32 s3, second
            0xBE810380,          // s_mov_b32 s1, 0
            0xBF068000,          // s_cmp_eq_u32 s0, 0
            0xBF840006,          // s_cbranch_scc0 else
            0xBF068003,          // s_cmp_eq_u32 s3, 0
            0xBF850007,          // s_cbranch_scc1 far, past the join
            0xBF068103,          // s_cmp_eq_u32 s3, 1
            0xBF850004,          // s_cbranch_scc1 near, past the join
            0xBE81038A,          // s_mov_b32 s1, 10
            0xBF820001,          // s_branch join
            0xBE810394,          // else: s_mov_b32 s1, 20
            0x80018101,          // join: s_add_u32 s1, s1, 1
            0x80019001,          // near: s_add_u32 s1, s1, 16
            0x8001C001,          // far: s_add_u32 s1, s1, 64
            EndProgram);

        // The bounds check, the if/else and one guard for each block a pending skip passes over.
        Assert.True(Opcodes(spirv).Count(opcode => opcode == SpirvOp.SelectionMerge) <= 6);
        var executor = new Resources.SpirvExecutor(spirv);
        executor.Run(_ => 0, (_, _) => { });
        Assert.Equal(expected, executor.ReadVariable("s1", string.Empty));
        ValidateWhenAvailable(spirv);
    }

    // s0 = 4; s1 = 0; do { s0--; s1 += 1; if (s0 == 2) { if (s3 == 0) goto after; s1 += 2; } if (s0 == 2) continue;
    // s1 += 16; after: s1 += 64; } while (s0 != 0); where the continue lies between a skip and its target, so it runs
    // only when the skip is not taken.
    [Theory]
    [InlineData(0u, 308ul)]
    [InlineData(1u, 246ul)]
    public void AContinueWhileASkipIsPendingIsStructured(uint second, ulong expected)
    {
        var spirv = Compile(
            MoveFour,
            0xBE810380,          // s_mov_b32 s1, 0
            0xBE830380 | second, // s_mov_b32 s3, second
            SubtractOne,         // loop:
            0x80018101,          // s_add_u32 s1, s1, 1
            CompareTwo,
            0xBF840003,          // s_cbranch_scc0 join
            0xBF068003,          // s_cmp_eq_u32 s3, 0
            0xBF850004,          // s_cbranch_scc1 after, past the join
            0x80018201,          // s_add_u32 s1, s1, 2
            CompareTwo,          // join:
            0xBF85FFF7,          // s_cbranch_scc1 loop, the continue
            0x80019001,          // s_add_u32 s1, s1, 16
            0x8001C001,          // after: s_add_u32 s1, s1, 64
            CompareNotZero,
            0xBF85FFF3,          // s_cbranch_scc1 loop
            EndProgram);

        // The continue is an OpBranch to the loop's continue target besides the one that ends the body.
        Assert.DoesNotContain(SpirvOp.Switch, Opcodes(spirv));
        Assert.Equal(2, Assert.Single(LoopBranches(spirv)).Continues);
        var executor = new Resources.SpirvExecutor(spirv);
        executor.Run(_ => 0, (_, _) => { });
        Assert.Equal(expected, executor.ReadVariable("s1", string.Empty));
        ValidateWhenAvailable(spirv);
    }

    // Eight blocks: 0 -> 6, 1 -> 3, 2 -> 5 and 3 -> 7 conditional, 5 -> 7 unconditional, fall-through elsewhere.
    // Blocks 1-5 are the then-range of the if/else at block 0; block 3's branch to the join leaves it while block 2's
    // skip to block 5 is still pending, so the branch becomes a skip too and block 5 still lands. Each block adds its
    // own bit to s1.
    [Theory]
    [InlineData(1u, 0u, 0u, 0u, 96ul)]
    [InlineData(0u, 1u, 0u, 1u, 69ul)]
    [InlineData(0u, 1u, 0u, 0u, 93ul)]
    [InlineData(0u, 0u, 1u, 0u, 83ul)]
    [InlineData(0u, 0u, 0u, 1u, 71ul)]
    [InlineData(0u, 0u, 0u, 0u, 95ul)]
    public void ABranchToTheJoinWithASkipPendingInTheRangeIsStructured(
        uint first, uint one, uint two, uint three, ulong expected)
    {
        var spirv = Compile(
            0xBE800380 | first, // s_mov_b32 s0, first
            0xBE830380 | one,   // s_mov_b32 s3, one
            0xBE840380 | two,   // s_mov_b32 s4, two
            0xBE850380 | three, // s_mov_b32 s5, three
            0xBE810380,         // s_mov_b32 s1, 0
            0xBF068000,         // s_cmp_eq_u32 s0, 0
            0xBF84000C,         // s_cbranch_scc0 block6
            0x80018101,         // block1: s_add_u32 s1, s1, 1
            0xBF068103,         // s_cmp_eq_u32 s3, 1
            0xBF850003,         // s_cbranch_scc1 block3
            0x80018201,         // block2: s_add_u32 s1, s1, 2
            0xBF068104,         // s_cmp_eq_u32 s4, 1
            0xBF850004,         // s_cbranch_scc1 block5
            0x80018401,         // block3: s_add_u32 s1, s1, 4
            0xBF068105,         // s_cmp_eq_u32 s5, 1
            0xBF850004,         // s_cbranch_scc1 block7, the join
            0x80018801,         // block4: s_add_u32 s1, s1, 8
            0x80019001,         // block5: s_add_u32 s1, s1, 16
            0xBF820001,         // s_branch block7
            0x8001A001,         // block6: s_add_u32 s1, s1, 32
            0x8001C001,         // block7: s_add_u32 s1, s1, 64
            EndProgram);

        // The structurer's skips, not the guarded blocks it falls back to.
        Assert.Contains("skipPending", System.Text.Encoding.ASCII.GetString(spirv), StringComparison.Ordinal);
        Assert.DoesNotContain(SpirvOp.Switch, Opcodes(spirv));
        var executor = new Resources.SpirvExecutor(spirv);
        executor.Run(_ => 0, (_, _) => { });
        Assert.Equal(expected, executor.ReadVariable("s1", string.Empty));
        ValidateWhenAvailable(spirv);
    }

    private static byte[] Compile(params uint[] words)
    {
        var context = new CpuContext(new InstructionMemory(words), Generation.Gen5);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(context, 0x1000, out var program, out var decodeError), decodeError);
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 1, ThreadCountX = 1 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    private static List<SpirvOp> Opcodes(byte[] code)
    {
        var result = new List<SpirvOp>();
        for (var index = 5 * sizeof(uint); index < code.Length;)
        {
            var word = BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(index));
            result.Add((SpirvOp)(word & 0xFFFF));
            index += (int)(word >> 16) * sizeof(uint);
        }

        return result;
    }

    // For each structured loop (OpLoopMerge), the OpBranch instructions to its merge block (breaks) and to its continue
    // target (the end of the body, then each continue).
    private static List<(int Breaks, int Continues)> LoopBranches(byte[] code)
    {
        var loops = new List<(uint Merge, uint Continue)>();
        var branches = new List<uint>();
        for (var index = 5 * sizeof(uint); index < code.Length;)
        {
            var word = BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(index));
            var operands = code.AsSpan(index + sizeof(uint));
            if ((SpirvOp)(word & 0xFFFF) == SpirvOp.LoopMerge)
            {
                loops.Add((BinaryPrimitives.ReadUInt32LittleEndian(operands),
                    BinaryPrimitives.ReadUInt32LittleEndian(operands[sizeof(uint)..])));
            }
            else if ((SpirvOp)(word & 0xFFFF) == SpirvOp.Branch)
            {
                branches.Add(BinaryPrimitives.ReadUInt32LittleEndian(operands));
            }

            index += (int)(word >> 16) * sizeof(uint);
        }

        return loops.ConvertAll(loop => (Breaks: branches.Count(target => target == loop.Merge),
            Continues: branches.Count(target => target == loop.Continue)));
    }

    private static void ValidateWhenAvailable(byte[] code)
    {
        var sdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
        var executable = string.IsNullOrWhiteSpace(sdk) ? null
            : Path.Combine(sdk, OperatingSystem.IsWindows() ? "Bin/spirv-val.exe" : "bin/spirv-val");
        if (executable is null || !File.Exists(executable))
        {
            return;
        }

        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, code);
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
            start.ArgumentList.Add("--target-env");
            start.ArgumentList.Add("vulkan1.2");
            start.ArgumentList.Add(path);
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class InstructionMemory(uint[] words) : ICpuMemory
    {
        public bool TryRead(ulong address, Span<byte> destination)
        {
            var index = (address - 0x1000) / sizeof(uint);
            if (address < 0x1000 || (address - 0x1000) % sizeof(uint) != 0 || destination.Length != sizeof(uint) ||
                index >= (ulong)words.Length)
            {
                return false;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(destination, words[(int)index]);
            return true;
        }

        public bool TryWrite(ulong address, ReadOnlySpan<byte> source) => false;
    }
}
