// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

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

// A float store to a storage image of a 16-bit float format keeps the console's range: a finite value beyond the half range
// stores the largest half of its sign (65504) instead of infinity, which bloom and exposure passes would spread over the
// frame; infinity stays infinity. A 32-bit float image of the same program keeps every value.
public sealed class HalfFloatStoreDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint ImageType2D = 9;
    private const uint ResourceRegister = 8;
    private const uint IdentitySelect = 0xFAC;
    private static readonly float[] Values = [1e6f, -70000f, float.PositiveInfinity, 65520f];

    [Fact]
    public void HalfFloatImagesSaturateFiniteOverflow()
    {
        var texel = Store(71, Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float, 8);
        if (texel is null) return;
        Assert.Equal(new ushort[] { 0x7BFF, 0xFBFF, 0x7C00, 0x7BFF },
            Enumerable.Range(0, 4).Select(index => BitConverter.ToUInt16(texel, index * 2)).ToArray());
    }

    [Fact]
    public void FloatImagesKeepValuesBeyondTheHalfRange()
    {
        var texel = Store(77, Format.R32G32B32A32Sfloat, GuestPixelFormat.Bits32_32_32_32Float, 16);
        if (texel is null) return;
        Assert.Equal(Values, Enumerable.Range(0, 4).Select(index => BitConverter.ToSingle(texel, index * 4)).ToArray());
    }

    private byte[]? Store(uint guestFormat, Format format, GuestPixelFormat pixelFormat, uint texelBytes)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan))
        {
            return null;
        }

        using var harness = new ImageTestHarness(vulkan!);
        // v1, v2 = (0, 0); the four values from v4; one store of XYZW to texel (0, 0).
        var instructions = new List<Gen5ShaderInstruction> { MoveVector(0, 1, 0), MoveVector(8, 2, 0) };
        var pc = 16u;
        for (var index = 0u; index < Values.Length; index++)
        {
            instructions.Add(MoveVector(pc, 4 + index, BitConverter.SingleToUInt32Bits(Values[index])));
            pc += 8;
        }

        var control = new Gen5ImageControl(0xF, 1, [1, 2, 3], 4, ResourceRegister, 0, 1, false, Glc: false, Slc: false, A16: false, D16: false);
        instructions.Add(new Gen5ShaderInstruction(pc, Gen5ShaderEncoding.Mimg, "ImageStore", [0u, 0u],
            [Gen5Operand.Vector(1), Gen5Operand.Scalar(ResourceRegister), Gen5Operand.Scalar(0)], [], control));
        instructions.Add(EndProgram(pc + 8));
        var program = Program([.. instructions]);
        var userData = new uint[16];
        userData[ResourceRegister] = 0x1000;
        userData[ResourceRegister + 1] = guestFormat << 20;
        userData[ResourceRegister + 2] = 1 | (1 << 14);
        userData[ResourceRegister + 3] = (ImageType2D << 28) | IdentitySelect;
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 16, runtimeImageSwizzles: true);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData), ref snapshot, ref specialization, out var failure),
            failure.ToString());
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 16), false,
            ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false);
        Assert.Equal(1u, layout.StorageImageSwizzleCount);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 1, ThreadCountX = 1 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);

        var description = ImageDescription.Create();
        description.Data = new GuestSpan(ArrayBackedSpace.Base, 2 * 2 * texelBytes * 2);
        description.PixelFormat = format;
        description.GuestFormat = pixelFormat;
        description.Extent = new Extent3D(2, 2, 1);
        description.Resources = new SubresourceCount(1, 1);
        description.Pitch = 2;
        description.BytesPerBlock = texelBytes;
        var image = harness.CreateImage(description);
        var copies = ImageTestHarness.WholeImageCopies(description, 0);
        var size = ImageTestHarness.WholeImageBytes(description);
        harness.UploadImage(image, Enumerable.Repeat((byte)0xA5, (int)size).ToArray(), copies);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var view = new DescriptorImageInfo
        {
            ImageView = image.GetOrCreateView(ImageViewDescription.Default with { Format = format, Usage = ImageUsageFlags.StorageBit }),
            ImageLayout = ImageLayout.General,
        };
        var images = layout.Descriptors
            .Where(binding => ImageDescriptorBinding.ResourceClass(binding.Kind) == ImageResourceClass.Storage)
            .ToDictionary(binding => binding.Kind, binding => binding.Resources.Select(_ => view).ToArray());
        harness.Run(() =>
        {
            image.Transition(AccessFlags.ShaderWriteBit, null, new CommandBuffer(harness.Scheduler.Current.Handle));
            runner.Dispatch(userData, new Dictionary<DescriptorBindingKind, GpuBuffer[]>(), 1, boundImages: images,
                imageDescriptors: snapshot.Images);
        });
        var texel = harness.ReadImage(image, copies, size)[..(int)texelBytes];
        harness.AssertNoValidationMessages();
        return texel;
    }
}
