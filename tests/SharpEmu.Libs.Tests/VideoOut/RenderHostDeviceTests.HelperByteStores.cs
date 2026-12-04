// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    // A pixel program stores one byte per pixel, and EXEC holds the helper lanes of the quads on the triangle's edge. A byte
    // store is a masked compare-exchange; a helper invocation's atomics have no effect and return undefined values, so a
    // helper in the loop might never see its exchange succeed. The module must keep helpers out of the loop (checked before
    // it runs, so a module that does not cannot hang the device), the draw must finish, and only the covered pixels' bytes
    // may be set. After the store the quad takes the X derivative from its first two lanes (helpers included), so a helper
    // that did not come back from the store would leave a covered pixel of its quad without the derivative's 1.0.
    [Fact]
    public void PixelByteStoresFromQuadsWithHelperLanesFinishAndWriteOnlyCoveredPixels()
    {
        if (!Ready() || !GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 1f, -1f, -1f, 1f));
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var bytes = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(bytes, new byte[Size * Size]);

        // v2 = y * 64 + x, the pixel's byte; each pixel stores 1 there, then exports the quad's X derivative (quad_perm
        // [1,1,1,1] minus [0,0,0,0] of POS_X, 1.0) with alpha 1.
        var subgroup = new Silk.NET.Vulkan.PhysicalDeviceSubgroupProperties { SType = Silk.NET.Vulkan.StructureType.PhysicalDeviceSubgroupProperties };
        var properties = new Silk.NET.Vulkan.PhysicalDeviceProperties2 { SType = Silk.NET.Vulkan.StructureType.PhysicalDeviceProperties2, PNext = &subgroup };
        _vulkan.Vk.GetPhysicalDeviceProperties2(_vulkan.Physical, &properties);
        var nativeQuad = (subgroup.SupportedStages & Silk.NET.Vulkan.ShaderStageFlags.FragmentBit) != 0 &&
            (subgroup.SupportedOperations & Silk.NET.Vulkan.SubgroupFeatureFlags.QuadBit) != 0;
        var program = Program(
            Vop1(0, "VCvtU32F32", 6, Gen5Operand.Vector(0)), Vop1(4, "VCvtU32F32", 7, Gen5Operand.Vector(1)),
            Vop2(8, "VLshlrevB32", 2, Operand(6), Gen5Operand.Vector(7)),
            Vop2(12, "VAddU32", 2, Gen5Operand.Vector(6), Gen5Operand.Vector(2)),
            MoveVector(16, 3, 1),
            BufferAccess(20, "BufferStoreByte", 0, vectorData: 3, offsetEnabled: true, vectorAddress: 2),
            DataShare(28, "DsSwizzleB32", false, [Gen5Operand.Vector(0)], [8], 0x00, 0x80),
            DataShare(36, "DsSwizzleB32", false, [Gen5Operand.Vector(0)], [9], 0x55, 0x80),
            Vop2(44, "VSubF32", 5, Gen5Operand.Vector(9), Gen5Operand.Vector(8)),
            MoveVector(48, 10, 0x3F800000),
            new Gen5ShaderInstruction(56, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(5), Gen5Operand.Vector(5), Gen5Operand.Vector(5), Gen5Operand.Vector(10)], [],
                new Gen5ExportControl(0, 15, false, true, true)),
            EndProgram(64));
        var plan = Extract(program, userDataCount: 4, stage: ShaderStage.Pixel);
        uint[] userData = [(uint)bytes, (uint)(bytes >> 32), Size * Size, 0];
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData), ref snapshot, ref specialization));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 4), false, false, false, 32);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 32,
            PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Float)],
            PixelInputEnable = 3u << 8, PixelInputAddress = 3u << 8,
            EnableGraphicsSubgroupOperations = true,
            FragmentSubgroupQuad = nativeQuad,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.True(HelperLanesSkipEveryExchange(shader.Spirv));
        var pixel = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Pixel, Hash = Hash, UserDataCount = 4, Resources = resources, Bindings = layout,
            Buffers = resources.Info.Buffers.Select(buffer => new BufferResourceInfo(buffer.Read, buffer.Written, buffer.Atomic,
                buffer.Formatted, buffer.Scalar, buffer.MaxByteExtent)).ToArray(),
        };
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: shader.Spirv, vertexShader: CreatePositionVertexShader())
            { FragmentResources = new ShaderStageResources(pixel, snapshot) };
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, Banks(target), Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();

        var stored = presenter.Run(() => harness.Cache.GetBuffer(harness.Cache.FindBuffer(bytes, Size * Size)));
        var actual = harness.ReadBack(stored, stored.Offset(bytes), Size * Size);
        var colors = harness.ReadImageBytes(TargetImage(presenter, target));
        var expected = new byte[Size * Size];
        for (uint y = 0; y < Size; y++)
        {
            for (uint x = 0; x < Size; x++)
            {
                if (Pixel(colors, x, y) >> 24 == 0) continue;
                Assert.Equal(uint.MaxValue, Pixel(colors, x, y));
                expected[y * Size + x] = 1;
            }
        }
        Assert.Contains((byte)1, expected);
        Assert.Contains((byte)0, expected);
        Assert.Equal(expected, actual);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // The same byte store through a 64-bit device address takes the device-address lowering, with the same guard.
    [Fact]
    public void PixelByteStoresThroughADeviceAddressKeepHelpersOutOfTheExchange()
    {
        var program = Program(
            Vop1(0, "VCvtU32F32", 6, Gen5Operand.Vector(0)), Vop1(4, "VCvtU32F32", 7, Gen5Operand.Vector(1)),
            Vop2(8, "VLshlrevB32", 2, Operand(6), Gen5Operand.Vector(7)),
            Vop2(12, "VAddU32", 2, Gen5Operand.Vector(6), Gen5Operand.Vector(2)),
            MoveVector(16, 3, 1),
            GlobalMemory(20, "GlobalStoreByte", 0, 2, 0, 3),
            MoveVector(28, 5, 0x3F800000),
            new Gen5ShaderInstruction(36, Gen5ShaderEncoding.Exp, "Exp", [],
                Enumerable.Repeat(Gen5Operand.Vector(5), 4).ToArray(), [], new Gen5ExportControl(0, 15, false, true, true)),
            EndProgram(44));
        var (plan, resources, layout) = Prepare(program, ShaderStage.Pixel, userDataCount: 2);
        Assert.True(resources.Info.UsesDeviceAddresses);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 32,
            PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Float)],
            PixelInputEnable = 3u << 8, PixelInputAddress = 3u << 8,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.True(HelperLanesSkipEveryExchange(shader.Spirv));
    }

    // Whether every compare-exchange of the module sits where a branch on "not a helper invocation" leads only through its
    // true edge: in the same function, dominated by the branch's true target and not by its merge (before the lanes
    // reconverge). A module without one does not qualify.
    private static bool HelperLanesSkipEveryExchange(byte[] spirv)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv.AsSpan()).ToArray();
        uint helper = 0;
        for (var i = 5; i < words.Length; i += (int)(words[i] >> 16))
            if ((SpirvOp)(ushort)words[i] == SpirvOp.Decorate && words[i + 2] == (uint)SpirvDecoration.BuiltIn &&
                words[i + 3] == (uint)SpirvBuiltIn.HelperInvocation)
                helper = words[i + 1];
        if (helper == 0) return false;

        var exchanges = 0;
        var loads = new HashSet<uint>();
        var negations = new HashSet<uint>();
        var successors = new Dictionary<uint, List<uint>>();
        var guards = new List<(uint WhenTrue, uint Merge)>();
        var exchangeBlocks = new List<uint>();
        var blocks = new List<uint>();
        uint block = 0;
        uint merge = 0;
        bool CheckFunction()
        {
            if (blocks.Count == 0) return true;
            // Dominator sets, iterated to their fixed point; the first block is the entry.
            var predecessors = blocks.ToDictionary(label => label, _ => new List<uint>());
            foreach (var (from, targets) in successors)
                foreach (var to in targets)
                    if (predecessors.TryGetValue(to, out var list)) list.Add(from);
            var dominators = blocks.ToDictionary(label => label, label => label == blocks[0] ? [label] : new HashSet<uint>(blocks));
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var label in blocks.Skip(1))
                {
                    var reached = predecessors[label].Where(dominators.ContainsKey).Select(from => dominators[from]).ToList();
                    var next = reached.Count == 0 ? new HashSet<uint>() : new HashSet<uint>(reached[0]);
                    foreach (var set in reached.Skip(1)) next.IntersectWith(set);
                    next.Add(label);
                    if (!next.SetEquals(dominators[label])) { dominators[label] = next; changed = true; }
                }
            }

            return exchangeBlocks.All(exchange => guards.Any(guard =>
                dominators[exchange].Contains(guard.WhenTrue) && !dominators[exchange].Contains(guard.Merge)));
        }

        for (var i = 5; i < words.Length; i += (int)(words[i] >> 16))
        {
            var op = (SpirvOp)(ushort)words[i];
            switch (op)
            {
                case SpirvOp.Function:
                    successors.Clear(); guards.Clear(); exchangeBlocks.Clear(); blocks.Clear();
                    break;
                case SpirvOp.FunctionEnd:
                    if (!CheckFunction()) return false;
                    break;
                case SpirvOp.Label:
                    block = words[i + 1];
                    blocks.Add(block);
                    successors[block] = [];
                    merge = 0;
                    break;
                case SpirvOp.Load when words[i + 3] == helper:
                    loads.Add(words[i + 2]);
                    break;
                case SpirvOp.LogicalNot when loads.Contains(words[i + 3]):
                    negations.Add(words[i + 2]);
                    break;
                case SpirvOp.SelectionMerge:
                    merge = words[i + 1];
                    break;
                case SpirvOp.Branch:
                    successors[block].Add(words[i + 1]);
                    break;
                case SpirvOp.BranchConditional:
                    successors[block].AddRange([words[i + 2], words[i + 3]]);
                    if (negations.Contains(words[i + 1]) && merge != 0) guards.Add((words[i + 2], merge));
                    break;
                case SpirvOp.Switch:
                    successors[block].Add(words[i + 2]);
                    for (var target = i + 4; target < i + (int)(words[i] >> 16); target += 2)
                        successors[block].Add(words[target]);
                    break;
                case SpirvOp.AtomicCompareExchange:
                    exchangeBlocks.Add(block);
                    exchanges++;
                    break;
            }
        }

        return exchanges > 0;
    }
}
