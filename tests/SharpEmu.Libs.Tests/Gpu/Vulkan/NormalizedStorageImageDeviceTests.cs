// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class NormalizedStorageImageDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    [Theory]
    [InlineData(1u, 8, 0, 0, 0)]
    [InlineData(2u, 8, 0, 0, 0)]
    [InlineData(7u, 16, 0, 0, 0)]
    [InlineData(8u, 16, 0, 0, 0)]
    [InlineData(14u, 8, 8, 0, 0)]
    [InlineData(15u, 8, 8, 0, 0)]
    [InlineData(23u, 16, 16, 0, 0)]
    [InlineData(24u, 16, 16, 0, 0)]
    [InlineData(50u, 10, 10, 10, 2)]
    [InlineData(56u, 8, 8, 8, 8)]
    [InlineData(57u, 8, 8, 8, 8)]
    [InlineData(65u, 16, 16, 16, 16)]
    [InlineData(66u, 16, 16, 16, 16)]
    [InlineData(133u, 5, 6, 5, 0)]
    [InlineData(134u, 5, 5, 5, 1)]
    [InlineData(135u, 1, 5, 5, 5)]
    [InlineData(136u, 4, 4, 4, 4)]
    public void NormalizedImageLoadsAndStoresUseTheGuestChannelCodes(uint format, params int[] widths)
    {
        const int lanes = 64;
        bool packed = format >= 133;
        bool signed = format is 2 or 8 or 15 or 24 or 57 or 66;
        int bytesPerTexel = widths.Sum() / 8;
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        using var harness = new ImageTestHarness(fixture.Vulkan);
        var instructions = new List<Gen5ShaderInstruction>
        {
            MoveVector(0, 1, 0),
            Vop2(8, "VLshlrevB32", 12, Operand(4), Gen5Operand.Vector(0)),
            Image(16, "ImageLoad", 8),
            BufferAccess(24, "BufferStoreDwordx4", 4, dwords: 4, vectorData: 4, offsetEnabled: true, vectorAddress: 12),
        };
        ulong expectedWord = 0;
        int offset = 0;
        for (int c = 0; c < 4; c++)
        {
            var max = (1 << widths[c]) - 1;
            var x = max == 0 ? 0 : (float)((max == 31 ? 1.5 : 0.5) / max);
            expectedWord |= (ulong)Math.Round((double)x * max) << offset;
            offset += widths[c];
            if (packed) instructions.Add(MoveVector(32u + 8u * (uint)c, 4u + (uint)c, BitConverter.SingleToUInt32Bits(x)));
        }
        instructions.Add(Image(64, "ImageStore", 8));
        instructions.Add(EndProgram(72));
        var program = Program([.. instructions]);
        var regs = new uint[16];
        regs[6] = lanes * 16;
        regs[8] = 0x1000;
        regs[9] = format << 20;
        regs[10] = lanes - 1;
        regs[11] = (9u << 28) | 0xFAC;
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 16);
        var snapshot = new ResourceSnapshot();
        var spec = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(regs), ref snapshot, ref spec, out var failure), failure.ToString());
        var resources = ResourceMaterializer.ApplyTo(plan, spec);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 16), false,
            ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = lanes, ThreadCountX = lanes };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var dest = runner.CreateBuffer(lanes * 16);
        var desc = ImageDescription.Create();
        desc.PixelFormat = packed ? Format.R16Uint : GuestPixelFormats.HostFormat((GuestPixelFormat)format);
        desc.GuestFormat = packed ? GuestPixelFormat.Bits16UInt : (GuestPixelFormat)format;
        desc.Extent = new(lanes, 1, 1);
        desc.Pitch = lanes;
        desc.BytesPerBlock = (uint)bytesPerTexel;
        var image = harness.CreateImage(desc);
        var copies = ImageTestHarness.WholeImageCopies(desc, 0);
        int[] edges = [0, 1, 2, 3, 6, 7, 127, 128, 254, 255, 257, 261, 265, 513, 517, 0x7FFF, 0x8000, 0x8001, 0xFFFE, 0xFFFF];
        int Code(int lane, int channel, int mask) =>
            (packed ? lane + channel : edges[(lane + channel) % edges.Length]) & mask;
        var input = new byte[lanes * bytesPerTexel];
        for (int i = 0; i < lanes; i++)
        {
            int shift = 0;
            ulong word = 0;
            for (int c = 0; c < 4; c++)
            {
                word |= (ulong)Code(i, c, (1 << widths[c]) - 1) << shift;
                shift += widths[c];
            }
            for (int j = 0; j < bytesPerTexel; j++) input[i * bytesPerTexel + j] = (byte)(word >> (8 * j));
        }
        harness.UploadImage(image, input, copies);
        var view = new DescriptorImageInfo { ImageLayout = ImageLayout.General,
            ImageView = image.GetOrCreateView(ImageViewDescription.Default with { Format = desc.PixelFormat, Usage = ImageUsageFlags.StorageBit }) };
        // IMAGE_LOAD uses a sampled view. IMAGE_STORE uses the unsigned storage alias.
        desc.PixelFormat = GuestPixelFormats.HostFormat((GuestPixelFormat)format);
        desc.GuestFormat = (GuestPixelFormat)format;
        var source = harness.CreateImage(desc);
        harness.UploadImage(source, input, copies);
        var swizzle = !packed ? default : format <= 134 ? new ComponentMapping(ComponentSwizzle.B, ComponentSwizzle.G, ComponentSwizzle.R, ComponentSwizzle.A)
            : new ComponentMapping(ComponentSwizzle.A, ComponentSwizzle.B, ComponentSwizzle.G, ComponentSwizzle.R);
        var sampled = new DescriptorImageInfo { ImageLayout = ImageLayout.General, ImageView = source.GetOrCreateView(
            ImageViewDescription.Default with { Format = desc.PixelFormat, Mapping = swizzle, Usage = ImageUsageFlags.SampledBit }) };
        var images = layout.Descriptors.Where(b => ImageDescriptorBinding.ResourceClass(b.Kind) is ImageResourceClass.Storage or ImageResourceClass.Sampled)
            .ToDictionary(b => b.Kind, b => b.Resources.Select(_ => ImageDescriptorBinding.ResourceClass(b.Kind) == ImageResourceClass.Storage ? view : sampled).ToArray());
        harness.Run(() =>
        {
            source.Transition(AccessFlags.ShaderReadBit, null, new CommandBuffer(harness.Scheduler.Current.Handle));
            image.Transition(AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit, null, new CommandBuffer(harness.Scheduler.Current.Handle));
            runner.Dispatch(regs, new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [dest] },
                1, boundImages: images, imageDescriptors: snapshot.Images);
        });
        var decoded = runner.ReadBack(dest, 0, lanes * 16);
        var stored = harness.ReadImage(image, copies, (ulong)input.Length);
        for (int i = 0; i < lanes; i++)
        {
            int shift = 0;
            ulong storedWord = 0;
            for (int c = 0; c < 4; c++)
            {
                int mask = (1 << widths[c]) - 1;
                int code = Code(i, c, mask);
                int canonical = signed && mask != 0 && code == (mask + 1) / 2 ? code + 1 : code;
                storedWord |= (ulong)canonical << shift;
                shift += widths[c];
                int value = signed && code > mask / 2 ? code - mask - 1 : code;
                float expected = mask == 0 ? (c == 3 ? 1 : 0) : (float)Math.Max(-1, value / (double)(signed ? mask / 2 : mask));
                uint actual = BitConverter.ToUInt32(decoded, i * 16 + 4 * c);
                if (widths[c] is 5 or 6)
                {
                    // Native sampled views can expose the expanded 8-bit texel. Check its exact
                    // value and recover its original code independently of the integer storage write.
                    int width = widths[c];
                    int expanded = (code << (8 - width)) | (code >> (2 * width - 8));
                    Assert.Contains(actual, new[] { BitConverter.SingleToUInt32Bits(expected),
                        BitConverter.SingleToUInt32Bits((float)(expanded / 255d)) });
                    Assert.Equal(code, (int)Math.Round(BitConverter.UInt32BitsToSingle(actual) * (double)mask));
                }
                else
                {
                    Assert.Equal(BitConverter.SingleToUInt32Bits(expected), actual);
                }
            }
            ulong expectedBytes = packed ? expectedWord : storedWord;
            for (int j = 0; j < bytesPerTexel; j++)
                Assert.Equal((byte)(expectedBytes >> (8 * j)), stored[i * bytesPerTexel + j]);
        }
        harness.AssertNoValidationMessages();
    }
}
