// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later


using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

[Collection(SchedulingStateCollection.Name)]
public sealed unsafe class PackedColorTargetTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private sealed class Formats(bool renderable, bool multisample, SampleCountFlags samples) : IImageFormatSupport
    {
        public bool SupportsColorAttachment(Format format) => renderable;
        public bool StorageImageMultisampleSupported => multisample;
        public bool TryGetImageFormatProperties(Format format, ImageType type, ImageTiling tiling, ImageUsageFlags usage,
            ImageCreateFlags flags, out ImageFormatProperties properties)
        {
            properties = new() { SampleCounts = samples };
            return true;
        }
    }

    [Fact]
    public void SelectionUsesDeviceFeaturesAndKeepsGuestChannelOrder()
    {
        var input = TextureTransferLayout.RenderTargetFormat(ChannelLayout.Bits4_4_4_4, ChannelType.UNorm, ChannelOrder.Alternate);
        var color = new ColorTargetResolution
        {
            Request = new() { Description = Describe(input.HostFormat, 2, 2), View = ImageViewDescription.Default with { Format = input.HostFormat } },
            ExportMapping = input.ExportMapping, Samples = 2,
        };
        var native = PackedColorTarget.Select(color, new Formats(true, false, 0))!.Value;
        Assert.Null(native.Proxy);
        Assert.Equal(color.ExportMapping, native.ExportMapping);
        Assert.Equal(input.HostFormat, native.AttachmentFormat);
        Assert.Null(PackedColorTarget.Select(color, new Formats(false, false, SampleCountFlags.Count2Bit)));
        Assert.Null(PackedColorTarget.Select(color, new Formats(false, true, SampleCountFlags.Count1Bit)));
        var proxy = PackedColorTarget.Select(color, new Formats(false, true, SampleCountFlags.Count2Bit))!.Value;
        Assert.Equal(Format.R8G8B8A8Unorm, proxy.AttachmentFormat);
        Assert.Equal(ColorComponentMap.Bgra, proxy.ExportMapping);
        Assert.Equal(input.HostFormat, proxy.Request.View.Format);
    }

    [Fact]
    public void InPlaceSelectionChangesOnlyTheSupportedProxyAndMapping()
    {
        var input = TextureTransferLayout.RenderTargetFormat(ChannelLayout.Bits4_4_4_4, ChannelType.UNorm, ChannelOrder.Alternate);
        var original = new ColorTargetResolution
        {
            Request = new() { Description = Describe(input.HostFormat, 17, 5), View = ImageViewDescription.Default with { Format = input.HostFormat } },
            ExportMapping = input.ExportMapping, Samples = 2,
        };
        var color = original;
        void Check(PackedColorTarget? proxy, ColorComponentMap mapping)
        {
            Assert.Equal(proxy, color.Proxy);
            Assert.Equal(mapping, color.ExportMapping);
            Assert.Equal(original.Samples, color.Samples);
            Assert.Equal(original.Request.Description.PixelFormat, color.Request.Description.PixelFormat);
            Assert.Equal(original.Request.Description.Extent, color.Request.Description.Extent);
            Assert.Equal(original.Request.View.Format, color.Request.View.Format);
        }

        Assert.True(PackedColorTarget.TrySelect(ref color, null));
        Check(null, original.ExportMapping);
        Assert.True(PackedColorTarget.TrySelect(ref color, new Formats(true, false, 0)));
        Check(null, original.ExportMapping);
        Assert.False(PackedColorTarget.TrySelect(ref color, new Formats(false, false, 0)));
        Check(null, original.ExportMapping);
        Assert.True(PackedColorTarget.TrySelect(ref color, new Formats(false, true, SampleCountFlags.Count2Bit)));
        var proxy = PackedColorTarget.TryEncoding(input.HostFormat)!.Value;
        Check(proxy, proxy.LowToNative.Then(original.ExportMapping));
    }

    [Theory]
    [InlineData(SpirvImageDim.Dim1D, 1u)]
    [InlineData(SpirvImageDim.Dim2D, 1u)]
    [InlineData(SpirvImageDim.Dim2D, 4u)]
    [InlineData(SpirvImageDim.Dim3D, 1u)]
    public void ConversionModulesValidate(SpirvImageDim dimension, uint samples)
    {
        var validator = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(dir => Path.Combine(dir, OperatingSystem.IsWindows() ? "spirv-val.exe" : "spirv-val")).FirstOrDefault(File.Exists);
        if (validator is null) return;
        var file = Path.GetTempFileName();
        try
        {
            foreach (var format in new[] { Format.R4G4B4A4UnormPack16, Format.R5G5B5A1UnormPack16, Format.E5B9G9R9UfloatPack32 })
            foreach (var pack in new[] { false, true })
            {
                File.WriteAllBytes(file, PackedColorShaders.Create(PackedColorTarget.TryEncoding(format)!.Value.Layout, dimension, samples, pack));
                var info = new ProcessStartInfo(validator) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
                info.ArgumentList.Add("--target-env");
                info.ArgumentList.Add("vulkan1.3");
                info.ArgumentList.Add(file);
                using var process = Process.Start(info)!;
                var error = process.StandardError.ReadToEnd();
                Assert.True(process.WaitForExit(15000) && process.ExitCode == 0, error);
            }
        }
        finally { File.Delete(file); }
    }

    private static ImageDescription Describe(Format format, uint width, uint height)
    {
        var desc = ImageDescription.Create();
        desc.PixelFormat = format;
        desc.GuestFormat = format switch
        {
            Format.E5B9G9R9UfloatPack32 => GuestPixelFormat.Bits9_9_9_5Float,
            Format.R5G5B5A1UnormPack16 => GuestPixelFormat.Bits1_5_5_5UNorm,
            Format.A1R5G5B5UnormPack16 => GuestPixelFormat.Bits5_5_5_1UNorm,
            _ => GuestPixelFormat.Bits4_4_4_4UNorm,
        };
        desc.Extent = new(width, height, 1);
        desc.Pitch = width;
        desc.BytesPerBlock = ViewFormatRules.BlockBytes(format);
        return desc;
    }

    private static PackedColorBinding Binding(CachedImage image) => image.PackedAttachment(
        ImageViewDescription.Default with { Format = image.Backing.Format, Usage = ImageUsageFlags.ColorAttachmentBit },
        PackedColorTarget.TryEncoding(image.Backing.Format)!.Value);

    [Theory]
    [InlineData(Format.R4G4B4A4UnormPack16)]
    [InlineData(Format.R5G5B5A1UnormPack16)]
    [InlineData(Format.A1R5G5B5UnormPack16)]
    public void EveryPackedWordSurvivesWriteback(Format format)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var harness = new ImageTestHarness(fixture.Vulkan);
        using var converter = new PackedColorConverter(harness.Device, harness.Scheduler);
        var desc = Describe(format, 256, 256);
        var copies = ImageTestHarness.WholeImageCopies(desc, 0);
        var title = harness.CreateImage(desc);
        var values = Enumerable.Range(0, 65536).Select(i => (ushort)i).ToArray();
        var bytes = MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        harness.UploadImage(title, bytes, copies);
        var binding = harness.Run(() => Binding(title));
        harness.Run(() => converter.Prepare(new(harness.Scheduler.Current.Handle), binding, 256, 256, 1, clear: false));
        harness.UploadImage(title, new byte[bytes.Length], copies);
        harness.Run(() => converter.Convert(new(harness.Scheduler.Current.Handle), binding, 256, 256, 1, pack: true));
        Assert.Equal(bytes, harness.ReadImage(title, copies, (ulong)bytes.Length));
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void SharedExponentPreservesSourceBitsAndDecodesChannels()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var harness = new ImageTestHarness(fixture.Vulkan);
        using var converter = new PackedColorConverter(harness.Device, harness.Scheduler);
        uint[] values = [0, 1, 0x40000, 0x08000001, 0xf8000000, 0x840003ff, 0x92034411, 0xffffffff];
        var width = (uint)values.Length;
        var desc = Describe(Format.E5B9G9R9UfloatPack32, width, 1);
        var copies = ImageTestHarness.WholeImageCopies(desc, 0);
        var title = harness.CreateImage(desc);
        var bytes = MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        harness.UploadImage(title, bytes, copies);
        var binding = harness.Run(() => Binding(title));
        harness.Run(() => converter.Prepare(new(harness.Scheduler.Current.Handle), binding, width, 1, 1, clear: false));
        var proxy = harness.ReadImage(binding.Proxy, copies, width * 8);
        var halves = MemoryMarshal.Cast<byte, Half>(proxy);
        for (int i = 0; i < values.Length; i++)
        {
            for (int c = 0; c < 3; c++)
                Assert.Equal(MathF.ScaleB((values[i] >> (9 * c)) & 511, (int)(values[i] >> 27) - 24), (float)halves[i * 4 + c]);
            Assert.Equal(1f, (float)halves[i * 4 + 3]);
        }
        harness.Run(() => converter.Convert(new(harness.Scheduler.Current.Handle), binding, width, 1, 1, pack: true));
        Assert.Equal(bytes, harness.ReadImage(title, copies, (ulong)bytes.Length));
        harness.AssertNoValidationMessages();
    }

    private sealed class AdditiveDraw : IDisposable
    {
        private readonly ImageTestHarness _harness;
        private PipelineLayout _layout;
        private Pipeline _pipeline;

        internal AdditiveDraw(ImageTestHarness harness, Format format, float r, float g, float b, float a)
            : this(harness, format, SpirvFixedShaders.CreateSolidFragment(r, g, b, a)) { }

        internal AdditiveDraw(ImageTestHarness harness, Format format, byte[] fragment, bool pushData = false)
        {
            _harness = harness;
            var vk = harness.Vk;
            var device = harness.Device.Device;
            var range = new PushConstantRange(ShaderStageFlags.FragmentBit, 0, PushData.ByteSize);
            var layout = new PipelineLayoutCreateInfo { SType = StructureType.PipelineLayoutCreateInfo,
                PushConstantRangeCount = pushData ? 1u : 0u, PPushConstantRanges = pushData ? &range : null };
            Assert.Equal(Result.Success, vk.CreatePipelineLayout(device, &layout, null, out _layout));
            ShaderModule Module(byte[] bytes)
            {
                fixed (byte* code = bytes)
                {
                    var info = new ShaderModuleCreateInfo { SType = StructureType.ShaderModuleCreateInfo, PCode = (uint*)code, CodeSize = (nuint)bytes.Length };
                    Assert.Equal(Result.Success, vk.CreateShaderModule(device, &info, null, out var result));
                    return result;
                }
            }
            var vert = Module(SpirvFixedShaders.CreateFullscreenVertex(0));
            ShaderModule frag = default;
            try
            {
                frag = Module(fragment);
                fixed (byte* name = "main\0"u8)
                {
                    var stages = stackalloc PipelineShaderStageCreateInfo[2];
                    stages[0] = new() { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.VertexBit, Module = vert, PName = name };
                    stages[1] = new() { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.FragmentBit, Module = frag, PName = name };
                    var rendering = new PipelineRenderingCreateInfo { SType = StructureType.PipelineRenderingCreateInfo, ColorAttachmentCount = 1, PColorAttachmentFormats = &format };
                    var vertices = new PipelineVertexInputStateCreateInfo { SType = StructureType.PipelineVertexInputStateCreateInfo };
                    var assembly = new PipelineInputAssemblyStateCreateInfo { SType = StructureType.PipelineInputAssemblyStateCreateInfo, Topology = PrimitiveTopology.TriangleList };
                    var area = new Rect2D(default, new Extent2D(1, 1));
                    var vp = new Viewport(0, 0, 1, 1, 0, 1);
                    var viewports = new PipelineViewportStateCreateInfo { SType = StructureType.PipelineViewportStateCreateInfo, ViewportCount = 1, PViewports = &vp, ScissorCount = 1, PScissors = &area };
                    var raster = new PipelineRasterizationStateCreateInfo { SType = StructureType.PipelineRasterizationStateCreateInfo, LineWidth = 1 };
                    var ms = new PipelineMultisampleStateCreateInfo { SType = StructureType.PipelineMultisampleStateCreateInfo, RasterizationSamples = SampleCountFlags.Count1Bit };
                    var blend = new PipelineColorBlendAttachmentState { BlendEnable = true, SrcColorBlendFactor = BlendFactor.One, DstColorBlendFactor = BlendFactor.One,
                        SrcAlphaBlendFactor = BlendFactor.One, DstAlphaBlendFactor = BlendFactor.One, ColorWriteMask = (ColorComponentFlags)15 };
                    var colors = new PipelineColorBlendStateCreateInfo { SType = StructureType.PipelineColorBlendStateCreateInfo, AttachmentCount = 1, PAttachments = &blend };
                    var info = new GraphicsPipelineCreateInfo { SType = StructureType.GraphicsPipelineCreateInfo, PNext = &rendering, Layout = _layout, StageCount = 2, PStages = stages,
                        PVertexInputState = &vertices, PInputAssemblyState = &assembly, PViewportState = &viewports, PRasterizationState = &raster,
                        PMultisampleState = &ms, PColorBlendState = &colors };
                    Assert.Equal(Result.Success, vk.CreateGraphicsPipelines(device, default, 1, &info, null, out _pipeline));
                }
            }
            catch { Dispose(); throw; }
            finally
            {
                if (frag.Handle != 0) vk.DestroyShaderModule(device, frag, null);
                vk.DestroyShaderModule(device, vert, null);
            }
        }

        internal void Record(CommandBuffer command, ImageView view, ReadOnlySpan<uint> pushData = default)
        {
            var color = new RenderingAttachmentInfo { SType = StructureType.RenderingAttachmentInfo, ImageView = view, ImageLayout = ImageLayout.General,
                LoadOp = AttachmentLoadOp.Load, StoreOp = AttachmentStoreOp.Store };
            var rendering = new RenderingInfo { SType = StructureType.RenderingInfo, RenderArea = new(default, new Extent2D(1, 1)),
                LayerCount = 1, ColorAttachmentCount = 1, PColorAttachments = &color };
            _harness.Vk.CmdBeginRendering(command, &rendering);
            _harness.Vk.CmdBindPipeline(command, PipelineBindPoint.Graphics, _pipeline);
            if (!pushData.IsEmpty)
            {
                fixed (uint* data = pushData)
                    _harness.Vk.CmdPushConstants(command, _layout, ShaderStageFlags.FragmentBit, 0, (uint)pushData.Length * 4, data);
            }
            _harness.Vk.CmdDraw(command, 3, 1, 0, 0);
            _harness.Vk.CmdEndRendering(command);
        }

        public void Dispose()
        {
            if (_pipeline.Handle != 0) _harness.Vk.DestroyPipeline(_harness.Device.Device, _pipeline, null);
            if (_layout.Handle != 0) _harness.Vk.DestroyPipelineLayout(_harness.Device.Device, _layout, null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NormalizedExportsReachAFloatAttachmentWithTheNearestValue(bool signed)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        using var harness = new ImageTestHarness(fixture.Vulkan);
        var desc = Describe(Format.R32G32B32A32Sfloat, 1, 1);
        desc.GuestFormat = GuestPixelFormat.Bits32_32_32_32Float;
        var image = harness.CreateImage(desc);
        var copies = ImageTestHarness.WholeImageCopies(desc, 0);
        ushort[] codes = [0, 1, 127, 128, 255, 257, 261, 265, 513, 517, 521, 525, 0x7FFF, 0x8000, 0x8001, 0xFFFF];
        var program = Program(MoveVectorFromScalar(0, 0, 0), MoveVectorFromScalar(8, 1, 1),
            new Gen5ShaderInstruction(16, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(0), Gen5Operand.Vector(1), Gen5Operand.Vector(2), Gen5Operand.Vector(3)], [],
                new Gen5ExportControl(0, 15, true, true, true)), EndProgram(24));
        var (plan, resources, layout) = Prepare(program, ShaderStage.Pixel, userDataCount: 2);
        Assert.True(layout.UsesPushData);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Float)
                { ExportFormat = signed ? Gen5PixelExportFormat.Snorm16 : Gen5PixelExportFormat.Unorm16 }],
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var draw = new AdditiveDraw(harness, desc.PixelFormat, shader.Spirv, pushData: true);
        foreach (var group in codes.Chunk(4))
        {
            var push = new uint[PushData.DwordCount];
            push[layout.PushDataStartDword] = group[0] | ((uint)group[1] << 16);
            push[layout.PushDataStartDword + 1] = group[2] | ((uint)group[3] << 16);
            harness.UploadImage(image, new byte[16], copies);
            harness.Run(() =>
            {
                var command = new CommandBuffer(harness.Scheduler.Current.Handle);
                image.Transition(AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit, null, command);
                draw.Record(command, image.GetOrCreateView(ImageViewDescription.Default with
                    { Format = desc.PixelFormat, Usage = ImageUsageFlags.ColorAttachmentBit }), push);
            });
            var bytes = harness.ReadImage(image, copies, 16);
            for (int i = 0; i < 4; i++)
            {
                double exact = signed ? Math.Max(-1, (short)group[i] / 32767d) : group[i] / 65535d;
                Assert.Equal(BitConverter.SingleToUInt32Bits((float)exact), BitConverter.ToUInt32(bytes, 4 * i));
            }
        }
        harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(Format.R4G4B4A4UnormPack16)]
    [InlineData(Format.E5B9G9R9UfloatPack32)]
    public void DrawBlendsIntoPreviouslyPackedColor(Format format)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var harness = new ImageTestHarness(fixture.Vulkan);
        using var converter = new PackedColorConverter(harness.Device, harness.Scheduler);
        var desc = Describe(format, 1, 1);
        var resolution = new ColorTargetResolution { Request = new() { View = ImageViewDescription.Default with { Format = format } },
            ExportMapping = PackedColorTarget.TryEncoding(format)!.Value.NativeToLow, Samples = 1 };
        var selected = PackedColorTarget.Select(resolution, harness.Device);
        Assert.True(selected.HasValue);
        if (harness.Device.SupportsColorAttachment(format)) return;
        Assert.True(selected.Value.ExportMapping.IsIdentity);
        var title = harness.CreateImage(desc);
        var copies = ImageTestHarness.WholeImageCopies(desc, 0);
        var hdr = format == Format.E5B9G9R9UfloatPack32;
        byte[] initial = hdr ? BitConverter.GetBytes(0x80000100u) : BitConverter.GetBytes((ushort)0x4321);
        harness.UploadImage(title, initial, copies);
        var binding = harness.Run(() => Binding(title));
        using var draw = new AdditiveDraw(harness, selected.Value.AttachmentFormat,
            hdr ? 1f : 1f / 15, hdr ? 0.5f : 2f / 15, hdr ? 0.25f : 3f / 15, hdr ? 0 : 4f / 15);
        harness.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            converter.Prepare(command, binding, 1, 1, 1, clear: false);
            draw.Record(command, binding.Attachment);
            converter.Convert(command, binding, 1, 1, 1, pack: true);
        });
        byte[] expected = hdr ? BitConverter.GetBytes((17u << 27) | (32u << 18) | (64u << 9) | 256u)
            : BitConverter.GetBytes((ushort)0x8642);
        Assert.Equal(expected, harness.ReadImage(title, copies, (ulong)expected.Length));
        harness.AssertNoValidationMessages();
    }
}
