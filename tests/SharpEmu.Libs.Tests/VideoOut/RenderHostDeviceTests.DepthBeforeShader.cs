// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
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

// DB_SHADER_CONTROL.DEPTH_BEFORE_SHADER on the device. A blue draw lays down depth. A second draw's pixel program (KILL enabled)
// kills the left half of the target, adds one to a counter for each fragment it keeps and exports red. With the bit the depth test
// runs before the shader, as Vulkan's early fragment tests: a fragment behind the first depth never runs, so it adds nothing, and
// a fragment in front writes its depth even when the shader then kills it. Without the bit the test runs after the shader.
public sealed unsafe partial class RenderHostDeviceTests
{
    private const uint KeptFragments = Size / 2 * Size;
    private const uint Blue = 0xFFFF0000;
    private const uint DepthLess = 0x2 | (1u << 4);
    private const uint DepthWrite = 0x4;

    [Theory]
    [InlineData(false, KeptFragments)]
    [InlineData(true, 0u)]
    public void DepthBeforeShader_FragmentsBehindNearerDepthNeverRunTheirAtomics(bool depthBeforeShader, uint expectedAtomics)
    {
        // The first draw's depth is 0.5, the second draw's 0.75: every fragment of the second draw fails its depth test.
        if (DrawOverFirstDepth(depthBeforeShader, firstZ: 0f, secondZ: 0.5f, DepthLess) is not { } result) return;

        Assert.Equal(expectedAtomics, result.Atomics);
        for (uint y = 0; y < Size; y++)
        {
            for (uint x = 0; x < Size; x++)
            {
                Assert.Equal(Blue, Pixel(result.Colors, x, y));
                Assert.Equal(0.5f, result.Depth[y * Size + x]);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DepthBeforeShader_WritesDepthBeforeTheShaderKills(bool depthBeforeShader)
    {
        // The first draw's depth is 0.75, the second draw's 0.5 with depth writes on: every fragment passes its depth test.
        if (DrawOverFirstDepth(depthBeforeShader, firstZ: 0.5f, secondZ: 0f, DepthLess | DepthWrite) is not { } result) return;

        Assert.Equal(KeptFragments, result.Atomics);
        for (uint y = 0; y < Size; y++)
        {
            for (uint x = 0; x < Size; x++)
            {
                var kept = x >= Size / 2;
                Assert.Equal(kept ? Red : Blue, Pixel(result.Colors, x, y));
                Assert.Equal(kept || depthBeforeShader ? 0.5f : 0.75f, result.Depth[y * Size + x]);
            }
        }
    }

    private sealed record DepthOrderResult(uint Atomics, byte[] Colors, float[] Depth);

    private DepthOrderResult? DrawOverFirstDepth(bool depthBeforeShader, float firstZ, float secondZ, uint secondDepthControl)
    {
        if (!Ready() || !GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return null;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var depth = RegisterWords.Depth(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var counter = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(counter, new byte[sizeof(uint)]);

        RegisterBanks DepthBanks(uint depthControl)
        {
            var banks = Banks(target);
            // Clip-space z in [0, 1] covers the depth range [0.5, 1] of the viewport.
            banks.Context.Clip.DirectXClipSpace = true;
            banks.Context.DepthTarget = depth with { DepthControl = depthControl };
            return banks;
        }

        var first = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: SpirvFixedShaders.CreateSolidFragment(0f, 0f, 1f, 1f), vertexShader: CreatePositionVertexShader(z: firstZ));
        var firstExecutor = new RenderExecutor(presenter.RenderHost, first);
        presenter.Run(() => firstExecutor.DrawAuto(1, DepthBanks(0x2 | DepthWrite | (7u << 4)), Draw()));

        var second = DepthBanks(secondDepthControl);
        second.Context.ShaderInterface.DepthShaderControl = DepthShaderControlRegisters.Decode(depthBeforeShader ? 0x1050u : 0x0050u);
        second.Context.ShaderInterface.PixelInputEnable = 1u << 8;
        second.Context.ShaderInterface.PixelInputAddress = 1u << 8;
        // The pixel program's early tests come from the registers as a draw resolves them.
        var mappings = new ColorComponentMap[PixelInputInfo.TargetCount];
        Array.Fill(mappings, ColorComponentMap.Identity);
        var stageInput = PixelStageInputResolver.Resolve(new CpuContext(new FakeCpuMemory(0x1_0000_0000, 0x1000), Generation.Gen5),
            new RegisteredShader(0x1_0000_0100, 0x1_0000_0000, 16, 0, 0, 0, 0, 0, 0), second.Context.ShaderInterface,
            new byte[PixelInputInfo.TargetCount], mappings, 0);
        Assert.Equal(depthBeforeShader, stageInput.EarlyDepth);

        // v0 is the pixel's x: the left half fails the compare and leaves EXEC, so the valid-mask export kills it.
        var program = Program(
            Vopc(0, "VCmpxLeF32", Operand(BitConverter.SingleToUInt32Bits(Size / 2f)), 0),
            MoveVector(8, 4, 1), BufferAtomicAdd(16, 0),
            MoveVector(24, 5, 0x3F800000), MoveVector(32, 6, 0),
            new Gen5ShaderInstruction(40, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(5), Gen5Operand.Vector(6), Gen5Operand.Vector(6), Gen5Operand.Vector(5)],
                [], new Gen5ExportControl(0, 15, false, true, true)), EndProgram(48));
        var plan = Extract(program, userDataCount: 4, stage: ShaderStage.Pixel);
        uint[] userData = [(uint)counter, (uint)(counter >> 32), sizeof(uint), 0];
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData), ref snapshot, ref specialization));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 4), false, false, false, 32);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 32,
            PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Float)],
            PixelInputEnable = 1u << 8, PixelInputAddress = 1u << 8,
            PixelEarlyDepth = stageInput.EarlyDepth,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var pixel = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Pixel, Hash = Hash, UserDataCount = 4, Resources = resources, Bindings = layout,
            Buffers = resources.Info.Buffers.Select(buffer => new BufferResourceInfo(buffer.Read, buffer.Written, buffer.Atomic,
                buffer.Formatted, buffer.Scalar, buffer.MaxByteExtent)).ToArray(),
        };
        var killing = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: shader.Spirv, vertexShader: CreatePositionVertexShader(z: secondZ), firstProgramId: 3)
        {
            FragmentResources = new ShaderStageResources(pixel, snapshot),
        };
        var killingExecutor = new RenderExecutor(presenter.RenderHost, killing);
        presenter.Run(() => killingExecutor.DrawAuto(1, second, Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();

        var counterBuffer = presenter.Run(() => harness.Cache.GetBuffer(harness.Cache.FindBuffer(counter, sizeof(uint))));
        var atomics = BitConverter.ToUInt32(harness.ReadBack(counterBuffer, counterBuffer.Offset(counter), sizeof(uint)));
        var colors = harness.ReadImageBytes(TargetImage(presenter, target));
        var attachment = presenter.Run(() =>
        {
            var resolved = ImageRequestBuilders.DepthTarget(depth, _vulkan.DeviceInfo)!.Value.Request;
            return harness.Images.GetImage(harness.Images.FindImage(ref resolved));
        });
        var depthBytes = harness.ReadImageBytes(attachment, Silk.NET.Vulkan.ImageAspectFlags.DepthBit);
        var depthValues = new float[Size * Size];
        Buffer.BlockCopy(depthBytes, 0, depthValues, 0, depthValues.Length * sizeof(float));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
        return new DepthOrderResult(atomics, colors, depthValues);
    }
}
