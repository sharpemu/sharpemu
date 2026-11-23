// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Agc;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

// The material loop of a G-buffer pixel shader (E1BE5B19A4A29143, pc 0x3F4-0x564, back edge 0xD94), with its own
// instruction words. Each pixel holds four material layers (byte 0 = ID, 0xFF = none left); the loop takes the wave
// minimum ID (whole-wave EXEC, identity 0xFFFFFFFF, V_MIN_U32 DPP row_shr, V_PERMLANEX16, V_READLANE 31 and 63), ends
// when it is 255, and the lanes that hold it consume every layer with that ID. On the PS5 every pixel takes part in as
// many iterations as it holds distinct IDs. In a host fragment subgroup that is not full, the scan loses the IDs that
// missing lanes would have carried, so the wave minimum is wrong and the loop can end with IDs left (wrong pixels).
public sealed unsafe partial class RenderHostDeviceTests
{
    // 0x3F4..0x564 of the game shader. The branches that leave the copied range are patched below.
    private static readonly uint[] MaterialLoopWords =
    [
        0x360A12FF, 0x000000FF, 0x360214FF, 0x000000FF, 0x260016F9, 0x00000608, 0x879A607E, 0x360E16FF,
        0x000000FF, 0xD5530010, 0x04160101, 0xBEEA287E, 0xD5010006, 0x006A20C1, 0x260C0CFA, 0xFF011106,
        0x260C0CFA, 0xFF011206, 0x260C0CFA, 0xFF011406, 0x260C0CFA, 0xFF011806, 0xD7781000, 0x03058306,
        0x260C0106, 0xBEFE046A, 0xD760001A, 0x00013F06, 0xD760001B, 0x00017F06, 0xBF8CC07F, 0x83C31B1A,
        0x7D8A20F9, 0x06869A43, 0x7D8A86F9, 0x86000008, 0xB64300FF, 0xBF850243, 0xBED6371A, 0xBF88023F,
        0x7E0C0280, 0xBEEA376A, 0xBF88000A, 0x7E0C230C, 0x2C101088, 0x2C181888, 0xBE9A037C, 0xB07C0000,
        0xDAC40200, 0x00000000, 0xBEFC031A, 0xBF8CC07F, 0x100C0106, 0xBEFE046A, 0x7DA40E43, 0xBF88000A,
        0x7E0E230F, 0x2C161688, 0x2C1E1E88, 0xBE9A037C, 0xB07C0000, 0xDAC40300, 0x00000000, 0xBEFC031A,
        0xBF8CC07F, 0x3E0C0F00, 0xBEFE046A, 0x7DA40A43, 0xBF88000A, 0x7E0A230D, 0x2C121288, 0x2C1A1A88,
        0xBE9A037C, 0xB07C0000, 0xDAC40400, 0x00000000, 0xBEFC031A, 0xBF8CC07F, 0x3E0C0B00, 0xBEFE046A,
        0xBED8046A, 0x7DA40243, 0xBF88000A, 0x7E02230E, 0x2C141488, 0x2C1C1C88, 0xBE9A037C, 0xB07C0000,
        0xDAC40500, 0x00000000, 0xBEFC031A, 0xBF8CC07F, 0x3E0C0300,
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MaterialLoop_EveryPixelFinishesAfterItsDistinctMaterials(bool smallTriangle)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        harness.Write(vertices, smallTriangle
            ? Triangle(-0.5f, -0.5f, 0.1f, -0.5f, -0.5f, 0.2f)
            : Triangle(-1f, -1f, 3f, -1f, -1f, 3f));

        var (plan, resources, layout) = Prepare(MaterialLoopProgram(), ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 32,
            PixelInputAddress = 3u << 8,
            PixelInputEnable = 3u << 8,
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
            EnableGraphicsSubgroupOperations = true,
            SubgroupArithmetic = true,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: shader.Spirv);
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, Banks(words), Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var bytes = harness.ReadImageBytes(TargetImage(presenter, words));
        var covered = 0;
        var wrong = new List<string>();
        for (uint y = 0; y < Size; y++)
        {
            for (uint x = 0; x < Size; x++)
            {
                var pixel = Pixel(bytes, x, y);
                if (pixel >> 24 == 0) continue;
                covered++;
                var expected = 0xFFFFFF00u | DistinctMaterials(x, y);
                if (pixel != expected) wrong.Add($"({x},{y})=0x{pixel:X8} want 0x{expected:X8}");
            }
        }

        Assert.True(covered > 0, "the draw covered no pixel");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {covered} pixels did not finish the material loop " +
            "(R = iterations that consumed a material of the pixel, G = smallest ID left): " +
            string.Join(' ', wrong.Take(8)));
        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
    }

    // The four material IDs of pixel (x, y), one per layer register v8, v9, v10, v11.
    private static uint[] Materials(uint x, uint y) =>
        [(x ^ y) & 63, ((x >> 1) ^ y) & 63, ((y >> 1) ^ x) & 63, (x ^ (y << 1)) & 63];

    private static uint DistinctMaterials(uint x, uint y) => (uint)Materials(x, y).Distinct().Count();

    private static Gen5ShaderProgram MaterialLoopProgram()
    {
        // Copied range, then 0xD58 S_MOV_B64 exec, s88; 0xD5C V_ADD v24, 1, v24; 0xD90 S_MOV_B64 exec, s86;
        // S_BRANCH to the header; the exit block (0xD98 in the game) ends the program.
        var loop = new List<uint>(MaterialLoopWords) { 0xBEFE0458, 0x4A303081, 0xBEFE0456 };
        const uint header = 0x3F4;
        uint PcOf(int wordIndex) => header + (uint)wordIndex * 4;
        uint Branch(uint opcode, uint pc, uint target) => opcode | (ushort)(short)(((int)target - (int)(pc + 4)) / 4);
        var back = loop.Count;
        loop.Add(Branch(0xBF820000, PcOf(back), header));
        var exit = PcOf(loop.Count);
        var restore = PcOf(back - 1);
        loop[loop.IndexOf(0xBF850243)] = Branch(0xBF850000, 0x488, exit);
        loop[loop.IndexOf(0xBF88023F)] = Branch(0xBF880000, 0x490, restore);

        var memory = new FakeCpuMemory(0x1_0000_0000, 0x2000);
        var context = new CpuContext(memory, Generation.Gen5);
        Gen5ShaderAtomicDecodeTests.WriteProgram(memory, 0x1_0000_0000, [.. loop]);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(context, 0x1_0000_0000, out var decoded, out var error), error);

        // Prologue: v0/v1 = pixel position; layers v8..v11 = 0xFFFFFF00 | ID (weights v12..v15 = 1), v24 = 0,
        // s96 = the entry EXEC, EXEC = WQM, M0 = 0, as the game shader has them at the loop.
        var prologue = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        void Add(Gen5ShaderInstruction instruction)
        {
            prologue.Add(instruction with { Pc = pc });
            pc += 8;
        }

        Add(Vop1(0, "VCvtU32F32", 2, Gen5Operand.Vector(0)));
        Add(Vop1(0, "VCvtU32F32", 3, Gen5Operand.Vector(1)));
        Add(Vop2(0, "VXorB32", 4, Gen5Operand.Vector(2), Gen5Operand.Vector(3)));
        Add(Vop2(0, "VLshrrevB32", 5, Operand(1), Gen5Operand.Vector(2)));
        Add(Vop2(0, "VXorB32", 5, Gen5Operand.Vector(5), Gen5Operand.Vector(3)));
        Add(Vop2(0, "VLshrrevB32", 6, Operand(1), Gen5Operand.Vector(3)));
        Add(Vop2(0, "VXorB32", 6, Gen5Operand.Vector(6), Gen5Operand.Vector(2)));
        Add(Vop2(0, "VLshlrevB32", 7, Operand(1), Gen5Operand.Vector(3)));
        Add(Vop2(0, "VXorB32", 7, Gen5Operand.Vector(7), Gen5Operand.Vector(2)));
        (uint Id, uint Layer)[] layers = [(4, 8), (5, 9), (6, 10), (7, 11)];
        foreach (var (id, layer) in layers)
        {
            Add(Vop2(0, "VAndB32", id, Operand(63), Gen5Operand.Vector(id)));
            Add(Vop2(0, "VOrB32", layer, Operand(0xFFFFFF00), Gen5Operand.Vector(id)));
            Add(MoveVector(0, layer + 4, 1));
        }

        Add(MoveVector(0, 24, 0));
        Add(MoveScalar(0, 124, 0));
        Add(Sop1(0, "SMovB64", 96, Gen5Operand.Scalar(126)));
        Add(Sop1(0, "SWqmB64", 126, Gen5Operand.Scalar(126)));
        // The decoded words start at pc 0 (the game's 0x3F4); they follow the prologue.
        var start = pc;
        var instructions = new List<Gen5ShaderInstruction>(prologue);
        foreach (var instruction in decoded.Instructions)
        {
            if (instruction.Opcode == "SEndpgm") break;
            instructions.Add(instruction with { Pc = instruction.Pc + start });
        }

        // Exit: R = the iterations in which the pixel consumed its minimum (v24), G = the smallest ID it has left
        // (v16, 0xFF when none), B = A = 1.
        pc = exit - header + start;
        void AddExit(Gen5ShaderInstruction instruction)
        {
            instructions.Add(instruction with { Pc = pc });
            pc += 8;
        }

        AddExit(Vop1(0, "VCvtF32U32", 2, Gen5Operand.Vector(24)));
        AddExit(Vop2(0, "VMulF32", 2, Operand(0x3B808081), Gen5Operand.Vector(2)));
        AddExit(Vop1(0, "VCvtF32U32", 4, Gen5Operand.Vector(16)));
        AddExit(Vop2(0, "VMulF32", 4, Operand(0x3B808081), Gen5Operand.Vector(4)));
        AddExit(MoveVector(0, 3, 0x3F800000));
        AddExit(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Exp, "Exp", [],
            [Gen5Operand.Vector(2), Gen5Operand.Vector(4), Gen5Operand.Vector(3), Gen5Operand.Vector(3)],
            [], new Gen5ExportControl(0, 15, false, true, true)));
        AddExit(EndProgram(0));
        return Program([.. instructions]);
    }
}
