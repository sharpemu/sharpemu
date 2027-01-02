// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE.GpuMemory;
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

// V_CVT_PKRTZ_F16_F32 of the texels IMAGE_LOAD reads from a 16_16_16_16_FLOAT image gives the texel's own halves, for all 2^16 of
// them in every channel, with the module that knows the format and with the one that rounds each value toward zero.
public sealed class NarrowedTexelDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint Side = 256;
    private const uint RowBytes = 16;
    private const uint BufferRegister = 4;
    private const uint ImageRegister = 8;
    private const uint WorkGroupRegister = 16;

    [Fact]
    public void EveryLoadedHalfNarrowsToItself()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        using var harness = new ImageTestHarness(vulkan!);
        var texels = new byte[Side * Side * 8];
        for (var index = 0u; index < Side * Side; index++)
        {
            for (var channel = 0u; channel < 4; channel++)
                BinaryPrimitives.WriteUInt16LittleEndian(texels.AsSpan((int)(index * 8 + channel * 2)), (ushort)(index * (2 * channel + 1) + channel));
        }

        var (known, knownSpirv) = Run(harness, texels, formatKnown: true);
        var (rounded, roundedSpirv) = Run(harness, texels, formatKnown: false);
        Assert.True(knownSpirv.Length < roundedSpirv.Length);
        for (var index = 0; index < Side * Side; index++)
        {
            for (var channel = 0; channel < 4; channel++)
            {
                var half = BinaryPrimitives.ReadUInt16LittleEndian(texels.AsSpan(index * 8 + channel * 2));
                foreach (var (name, results) in new[] { ("known", known), ("rounded", rounded) })
                {
                    // The second pair is converted negated.
                    var expected = channel < 2 ? half : half ^ 0x8000;
                    var actual = BinaryPrimitives.ReadUInt16LittleEndian(results.AsSpan(index * (int)RowBytes + channel * 2));
                    var nan = (half & 0x7FFF) > 0x7C00;
                    Assert.True(nan ? (actual & 0x7FFF) > 0x7C00 : actual == expected, $"{name}: 0x{half:X4} in channel {channel} gave 0x{actual:X4}");
                }
            }
        }
    }

    private static (byte[] Results, byte[] Spirv) Run(ImageTestHarness harness, byte[] texels, bool formatKnown)
    {
        // Texel (v0, s16) into v4..v7; one 16-byte row a texel.
        var load = new Gen5ImageControl(0xF, 1, [1, 2], 4, ImageRegister, 0, 1, false, Glc: false, Slc: false, A16: false, D16: false);
        var program = Program(
            Vop1(0, "VMovB32", 1, Gen5Operand.Vector(0)),
            Vop1(8, "VMovB32", 2, Gen5Operand.Scalar(WorkGroupRegister)),
            Vop2(16, "VLshlrevB32", 3, Operand(8), Gen5Operand.Vector(2)),
            Vop2(24, "VAddU32", 3, Gen5Operand.Vector(3), Gen5Operand.Vector(0)),
            Vop2(32, "VLshlrevB32", 3, Operand(4), Gen5Operand.Vector(3)),
            new Gen5ShaderInstruction(40, Gen5ShaderEncoding.Mimg, "ImageLoad", [0u, 0u],
                [Gen5Operand.Vector(1), Gen5Operand.Scalar(ImageRegister), Gen5Operand.Scalar(0)], [Gen5Operand.Vector(4)], load),
            Vop3(48, "VCvtPkrtzF16F32", 10, Gen5Operand.Vector(4), Gen5Operand.Vector(5)),
            Vop3(56, "VCvtPkrtzF16F32", 11, Gen5Operand.Vector(6), Gen5Operand.Vector(7)) with { Control = new Gen5Vop3Control(0, 3, 0, false, 0, null) },
            BufferAccess(64, "BufferStoreDwordx2", BufferRegister, dwords: 2, vectorData: 10, offsetEnabled: true, vectorAddress: 3),
            EndProgram(72));
        var userData = new uint[WorkGroupRegister];
        userData[BufferRegister + 2] = Side * Side * RowBytes;
        userData[ImageRegister] = 0x1000;
        userData[ImageRegister + 1] = (71u << 20) | ((Side - 1) & 3) << 30;
        userData[ImageRegister + 2] = ((Side - 1) >> 2) | ((Side - 1) << 14);
        userData[ImageRegister + 3] = (9u << 28) | 0xFAC;
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, WorkGroupRegister);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData), ref snapshot, ref specialization, out var failure), failure.ToString());
        Assert.Equal(71u, Assert.Single(specialization.Images).RawFormat);
        if (!formatKnown) specialization.Images[0] = specialization.Images[0] with { RawFormat = 0 };
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, WorkGroupRegister), false,
            ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = Side, WaveSize = 32, ShaderSignedZeroInfNanPreserveFloat32Supported = true,
            ComputeSystemRegisters = new Gen5ComputeSystemRegisters(WorkGroupRegister, null, null, null),
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);

        var description = ImageDescription.Create();
        description.Data = new GuestSpan(ArrayBackedSpace.Base, (ulong)texels.Length);
        description.PixelFormat = Format.R16G16B16A16Sfloat;
        description.GuestFormat = GuestPixelFormat.Bits16_16_16_16Float;
        description.Extent = new Extent3D(Side, Side, 1);
        description.Resources = new SubresourceCount(1, 1);
        description.Pitch = Side;
        description.BytesPerBlock = 8;
        var image = harness.CreateImage(description);
        harness.UploadImage(image, texels, ImageTestHarness.WholeImageCopies(description, 0));
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var buffer = runner.CreateBuffer(new byte[Side * Side * RowBytes]);
        var view = new DescriptorImageInfo
        {
            ImageView = image.GetOrCreateView(ImageViewDescription.Default with { Format = description.PixelFormat, Usage = ImageUsageFlags.SampledBit }),
            ImageLayout = ImageLayout.General,
        };
        var images = layout.Descriptors
            .Where(binding => ImageDescriptorBinding.ResourceClass(binding.Kind) == ImageResourceClass.Sampled)
            .ToDictionary(binding => binding.Kind, binding => binding.Resources.Select(_ => view).ToArray());
        harness.Run(() =>
        {
            image.Transition(AccessFlags.ShaderReadBit, null, new CommandBuffer(harness.Scheduler.Current.Handle));
            runner.Dispatch(userData, new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [buffer] }, Side,
                boundImages: images, imageDescriptors: snapshot.Images);
        });
        var results = runner.ReadBack(buffer, 0, Side * Side * RowBytes);
        harness.AssertNoValidationMessages();
        return (results, shader.Spirv);
    }
}
