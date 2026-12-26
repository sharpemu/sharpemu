// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Vulkan;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Pipelines;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    [Fact]
    public void OrderedPixelSectionSeesEachOlderFragmentsStore()
    {
        if (!Ready() || !GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        const ulong code = PipelineTestGuest.MemoryBase;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.LoadRenderingCommands();
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var guest = new PipelineTestGuest(request =>
        {
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
            return shader.Spirv;
        });
        guest.RegisterProgram(code + 0x1000, code + 0x8000, CoveringTriangle, userDataAddress: code + 0x9000);
        guest.RegisterProgram(code + 0x2000, code + 0x8100,
        [
            0x7E000F00, 0x7E020F01, 0xBE8A0381, 0xBE8B0380, // v[0:1] = uint2(x,y), no pending collision
            0xB98A1019, 0x810CEF0A, 0xBF090C0B, 0xBF840004, // select packer and check the exiting wave
            0xBF8E0000, 0x810C0AEF, 0xBF090C0B, 0xBF85FFFC, // sleep and retry
            0xF0000108, 0x00000400, 0xBF8C0000, 0x060808FF, 0x3C000000, // load and add 1/128
            0xF0200108, 0x00000400, 0xBBFD0000, 0xBF900007, // store, wait, ordered section done
            0xF800180F, 0x04040404, 0xBF810000, // export the value observed by the last primitive
        ]);
        var cache = new ShaderPipelineCache(guest.Context, (IShaderPipelineHost)presenter.Instance, guest.Compiler, guest.Registry);
        var harness = presenter.Harness;
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var data = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(data, new byte[Size * Size * 4]);
        var banks = Banks(target);
        const int side = 8;
        ref var viewport = ref banks.Context.ScreenViewport.Primary;
        viewport.XScale = viewport.XOffset = viewport.YScale = viewport.YOffset = side / 2f;
        banks.Shader.Vertex.ExportAddress = code + 0x1000;
        banks.Shader.Vertex.GeometryUserScalars.SetRange(0, [(uint)data + 0x8000, (uint)(data >> 32), 16, 0], default);
        banks.Shader.Pixel.Address = code + 0x2000;
        banks.Shader.Pixel.UserScalars.SetRange(0, RegisterWords.Texture(data, GuestPixelFormat.Bits32Float, Size, Size), default);
        banks.Context.ShaderInterface.PixelInputEnable = banks.Context.ShaderInterface.PixelInputAddress = 3u << 8;
        var executor = new RenderExecutor(presenter.RenderHost, cache);
        presenter.Run(() => executor.DrawAuto(1, banks, Draw() with { InstanceCount = 128 }));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var colors = harness.ReadImageBytes(TargetImage(presenter, target));
        harness.Shutdown();
        for (var row = 0; row < side; row++)
            for (var i = 0; i < side * 4; i++)
                Assert.InRange(colors[row * (int)Size * 4 + i], _vulkan.SupportsPixelInterlock ? 255 : 1, 255);
    }

    // One triangle over the whole target, from the vertex index, at the depth the constant buffer in s[8:11] holds.
    private static readonly uint[] CoveringTriangle =
    [
        0x36020A81, 0x36040A82, 0x7E020D01, 0x7E040D02, 0x100202F6, 0x100404F4, 0x060202F3, 0x060404F3, // v1 = x, v2 = y
        0xF4200404, 0xFA000000, 0x7E060210, 0x7E0802F2, // s_buffer_load_dword s16, s[8:11], 0; v3 = s16; v4 = 1.0
        0xF80008CF, 0x04030201, 0xBF810000, // exp pos0 v1, v2, v3, v4 done
    ];

    // buffer_atomic_add of 1 to s[0:3]; exp mrt0 0.5 done vm
    private static readonly uint[] CountedHalf = [0x7E060281, 0xE0C80000, 0x80000300, 0x7E0202F0, 0xF800180F, 0x01010101, 0xBF810000];

    // The same 0.5 as half of the X derivative of the pixel position (v0), read from the quad's first two pixels.
    private static readonly uint[] HalfOfPositionStep =
    [
        0xBEFE0A7E, // s_wqm_b64 exec, exec
        0xD8D48000, 0x01000000, 0xD8D48055, 0x02000000, // ds_swizzle_b32 v1, v0, quad_perm 0,0,0,0; v2 with 1,1,1,1
        0x08020302, 0x100202F0, 0xF800180F, 0x01010101, 0xBF810000, // exp mrt0 (v2 - v1) * 0.5 done vm
    ];

    // Two draws whose masks complement each other cover every sample once: in color, which adds up, in depth, where each
    // draw has its own and asks for the test before the shader, and in what the pixel program stores. A kept pixel beside
    // dropped ones still has its derivative, and one that the depth test hides stores nothing.
    [Theory]
    [InlineData(1ul << 48, 0, true, false, false)]
    [InlineData(1ul << 48, 0, true, true, false)]
    [InlineData(1ul << 48, 0, false, false, false)]
    [InlineData(1ul << 48, 0, false, true, false)]
    [InlineData(0ul, 0, true, false, false)]
    [InlineData(0x000F_0007_0003_0001ul, 2, true, false, false)]
    [InlineData(1ul << 48, 0, true, false, true)]
    public void ComplementaryQuadMasksCoverEachSampleOnce(ulong mask, int samplesLog2, bool pixelStage, bool repeated, bool hidden)
    {
        if (!Ready() || !GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        const ulong code = PipelineTestGuest.MemoryBase;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.SetField("_fragmentSubgroupQuad", true);
        presenter.LoadRenderingCommands();
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var guest = new PipelineTestGuest();
        guest.RegisterProgram(code + 0x1000, code + 0x8000, CoveringTriangle, userDataAddress: code + 0x9000);
        guest.RegisterProgram(code + 0x2000, code + 0x8100, repeated ? HalfOfPositionStep : CountedHalf);
        var cache = new ShaderPipelineCache(guest.Context, (IShaderPipelineHost)presenter.Instance, new VulkanGuestGpuBackend(), guest.Registry);

        var harness = presenter.Harness;
        var target = RegisterWords.Color(harness.MapBacked(0x40000, ReadWrite), Size, Size,
            samplesLog2 == 0 ? GuestTileMode.Linear : GuestTileMode.RenderTarget, samplesLog2: (uint)samplesLog2, fragmentsLog2: (uint)samplesLog2);
        var resolved = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var depth = RegisterWords.Depth(harness.MapBacked(0x10000, ReadWrite), Size, Size) with { DepthControl = hidden ? 0x2u : 0x2 | DepthWrite | (7u << 4) };
        var data = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(data, BitConverter.GetBytes(0.25f));
        harness.Write(data + 0x100, BitConverter.GetBytes(0.75f));
        uint[] Buffer(int offset) => [(uint)data + (uint)offset, (uint)(data >> 32), 16, 0];

        var recorder = new RenderRecorder(presenter.RenderHost, cache, true, returnsRecords: false);
        var sink = new SliceDrawSink();
        var executor = new RenderExecutor(presenter.RenderHost, cache, repeated ? sink : recorder);
        using var cutter = presenter.Run(() => new ShortSliceTests.Cutter(presenter));
        presenter.Run(cutter.BindToPresenter);
        var batch = new DirectBatch();
        var key = new DirectKey((ulong)Environment.TickCount64, mask);
        for (var index = 0; index < 2; index++)
        {
            var banks = Banks(target);
            var context = banks.Context;
            banks.Shader.Vertex.ExportAddress = code + 0x1000;
            banks.Shader.Vertex.GeometryUserScalars.SetRange(0, Buffer(index * 0x100), default);
            banks.Shader.Pixel.Address = pixelStage ? code + 0x2000 : 0;
            banks.Shader.Pixel.UserScalars.SetRange(0, Buffer(0x200), default);
            context.ShaderInterface.PixelInputEnable = context.ShaderInterface.PixelInputAddress = 1u << 8;
            context.ShaderInterface.DepthShaderControl.DepthBeforeShader = true;
            context.BlendControls[0] = new BlendRegisters { Enable = true, SeparateAlpha = false, ColorDestinationFactor = 1 };
            context.Clip.DirectXClipSpace = true;
            context.AntialiasingConfig.SampleCountLog2 = (byte)samplesLog2;
            context.QuadMask = index == 0 ? mask : ~mask;
            if (samplesLog2 == 0) context.DepthTarget = depth;
            if (!pixelStage) context.RenderTargetMask = 0;
            if (!repeated || index == 0) presenter.Run(() => executor.DrawAuto(1, banks, Draw()));
            if (repeated) Repeat(index, context.QuadCoverage);
            if (samplesLog2 != 0)
            {
                context.ColorControl.Mode = 3;
                context.ColorTargets[1] = resolved;
                presenter.Run(() => executor.DrawAuto(1, banks, Draw()));
            }

            presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
            harness.Finish();
            Check(index);
        }

        presenter.Run(() => presenter.InvokeMethod("DisposeDirect"));
        presenter.SetField("_commandThread", null!);
        harness.Shutdown();

        // The first draw makes the commands both masks record with; the second only brings its own words.
        void Repeat(int index, uint coverage)
        {
            var state = batch.Draws[0].Variant?.State ?? new DirectState(key, false);
            state.Learn(sink.Draw);
            Assert.Null(state.Refusal);
            var words = batch.Words + batch.Used;
            var user = Buffer(index * 0x100);
            fixed (ulong* scratch = new ulong[ushort.MaxValue + 1])
                Assert.True(host.TryEvaluateDirect(state.Vertex!.Table, user, state.Vertex.ShaderBase, words, scratch));
            user.CopyTo(new Span<uint>(words + state.Vertex.UserDataOffset, state.Vertex.UserDataWords));
            words[state.Pixel!.QuadCoverageWord] = coverage;
            if (index == 0) DirectDraws.Complete(new DirectCandidate(state, key, new ReadOnlySpan<uint>(words, state.WordCount).ToArray()), sink.Draw, executor);
            batch.Draws[index] = new DirectDraw { Variant = DirectDraws.Find(key)!, Count = VertexCount, Instances = 1, Words = batch.Used };
            batch.Used += state.WordCount;
            Assert.True(batch.TryPublish());
            presenter.Run(() =>
            {
                presenter.InvokeMethod("NoteObservation");
                if (index != 0)
                {
                    Assert.Equal(1, presenter.InvokeMethod("RecordDirect", batch, index, index + 1, recorder));
                    return;
                }

                var record = new ResolvedDraw();
                DirectDraws.Fill(record, in batch.Draws[0], words);
                presenter.InvokeMethod("BeginDirectCapture", batch.Draws[0].Variant);
                recorder.Record(record);
                presenter.InvokeMethod("EndDirectCapture");
            });
        }

        void Check(int index)
        {
            var samples = 1 << samplesLog2;
            var colors = harness.ReadImageBytes(TargetImage(presenter, samplesLog2 == 0 ? target : resolved));
            var depths = samplesLog2 != 0 ? default : MemoryMarshal.Cast<byte, float>(harness.ReadImageBytes(presenter.Run(() =>
            {
                var request = ImageRequestBuilders.DepthTarget(depth, _vulkan!.DeviceInfo)!.Value.Request;
                return harness.Images.GetImage(harness.Images.FindImage(ref request));
            }), ImageAspectFlags.DepthBit));
            for (var pixel = 0u; pixel < Size * Size; pixel++)
            {
                var kept = System.Numerics.BitOperations.PopCount((mask >> (int)((pixel & 1) + (pixel / Size & 1) * 2) * 16) & ((1u << samples) - 1));
                var color = pixelStage && !hidden ? 127.5f * (index == 0 ? kept : samples) / samples : 0;
                Assert.InRange(Pixel(colors, pixel % Size, pixel / Size) & 0xFF, color - 1, color + 1);
                if (samplesLog2 == 0) Assert.Equal(hidden ? 0 : kept != 0 ? 0.625f : index == 0 ? 0 : 0.875f, depths[(int)pixel]);
            }

            if (repeated || !pixelStage || samplesLog2 != 0) return;
            var stored = presenter.Run(() => harness.Cache.GetBuffer(harness.Cache.FindBuffer(data + 0x200, 4)));
            var count = BitConverter.ToUInt32(harness.ReadBack(stored, stored.Offset(data + 0x200), 4));
            Assert.Equal(hidden || (index == 0 && mask == 0) ? 0 : index == 0 ? Size * Size / 4 : Size * Size, count);
        }
    }
}
