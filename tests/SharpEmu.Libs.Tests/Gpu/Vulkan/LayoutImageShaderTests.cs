// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using Xunit.Abstractions;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// Images and samplers bound through the class arrays of a compile request: element
// selection, the duplicated point sampler, and the per-mip storage descriptors.
public sealed class LayoutImageShaderTests(HeadlessVulkanFixture fixture, ITestOutputHelper output) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint Format32Uint = 20;
    private const uint Format32Sint = 21;
    private const uint Format32Float = 22;
    private const uint Format32x2Uint = 62;
    private const uint ImageType2D = 9;
    private const uint ResultRegister = 8;
    private const uint ResultBytes = 128;
    private const uint FirstImageRegister = 16;
    private const uint SecondImageRegister = 24;
    private const uint SamplerRegister = 32;
    private const ulong FirstImageAddress = 0x1000;
    private const ulong SecondImageAddress = 0x2000;

    private static IEnumerable<Gen5ShaderInstruction> ImageWords(ref uint pc, uint register, ulong address, uint format, uint lastLevel = 0)
    {
        uint[] words = [(uint)address, format << 20, 3 | (3 << 14), 0xFAC | (lastLevel << 16) | (ImageType2D << 28), 0, 0, 0, 0];
        var instructions = new List<Gen5ShaderInstruction>();
        for (uint dword = 0; dword < 8; dword++)
        {
            instructions.Add(MoveScalar(pc, register + dword, words[dword]));
            pc += 8;
        }

        return instructions;
    }

    private static IEnumerable<Gen5ShaderInstruction> SamplerWords(ref uint pc, uint register, SamplerDescriptorWords words = default)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        for (uint dword = 0; dword < 4; dword++)
        {
            instructions.Add(MoveScalar(pc, register + dword, words[(int)dword]));
            pc += 8;
        }

        return instructions;
    }

    // Two images sampled at their centre through one sampler, each result stored to its own dword.
    private static Gen5ShaderProgram SampleTwoImagesProgram(uint secondFormat)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        instructions.AddRange(ImageWords(ref pc, FirstImageRegister, FirstImageAddress, Format32Float));
        instructions.AddRange(ImageWords(ref pc, SecondImageRegister, SecondImageAddress, secondFormat));
        instructions.AddRange(SamplerWords(ref pc, SamplerRegister, new SamplerDescriptorWords([0, 0, 5u << 20, 0])));
        instructions.Add(MoveVector(pc, 0, 0x3F00_0000)); pc += 8;
        instructions.Add(MoveVector(pc, 1, 0x3F00_0000)); pc += 8;
        instructions.Add(Image(pc, "ImageSampleLz", FirstImageRegister, SamplerRegister, dmask: 1)); pc += 8;
        instructions.Add(BufferAccess(pc, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 4)); pc += 8;
        instructions.Add(Image(pc, "ImageSampleLz", SecondImageRegister, SamplerRegister, dmask: 1)); pc += 8;
        instructions.Add(BufferAccess(pc, "BufferStoreDword", ResultRegister, 4, 1, vectorData: 4)); pc += 8;
        instructions.Add(EndProgram(pc));
        return Program([.. instructions]);
    }

    // Each lane writes its index into texel (0, 0) of the mip its index selects.
    private static Gen5ShaderProgram StoreLaneIntoMipProgram()
    {
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        instructions.AddRange(ImageWords(ref pc, FirstImageRegister, FirstImageAddress, Format32Uint, lastLevel: 1));
        instructions.Add(MoveVector(pc, 1, 0)); pc += 8;
        instructions.Add(MoveVector(pc, 2, 0)); pc += 8;
        instructions.Add(Vop1(pc, "VMovB32", 3, Gen5Operand.Vector(0))); pc += 8;
        instructions.Add(Vop1(pc, "VMovB32", 4, Gen5Operand.Vector(0))); pc += 8;
        instructions.Add(Image(pc, "ImageStoreMip", FirstImageRegister, vectorAddress: 1, dmask: 1)); pc += 8;
        instructions.Add(EndProgram(pc));
        return Program([.. instructions]);
    }

    // Three 64-bit unsigned maxes on texel (0, 0): (high 9, low 5), (high 4, low 0xFFFFFFFF) and (high 9, low 6).
    private static Gen5ShaderProgram WideAtomicMaxProgram(uint format = Format32x2Uint)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        instructions.AddRange(ImageWords(ref pc, FirstImageRegister, FirstImageAddress, format));
        instructions.Add(MoveVector(pc, 1, 0)); pc += 8;
        instructions.Add(MoveVector(pc, 2, 0)); pc += 8;
        foreach (var (low, high) in new (uint, uint)[] { (5, 9), (0xFFFF_FFFF, 4), (6, 9) })
        {
            instructions.Add(MoveVector(pc, 4, low)); pc += 8;
            instructions.Add(MoveVector(pc, 5, high)); pc += 8;
            instructions.Add(Image(pc, "ImageAtomicUmax", FirstImageRegister, vectorAddress: 1, dmask: 3)); pc += 8;
        }

        instructions.Add(EndProgram(pc));
        return Program([.. instructions]);
    }

    // A gather of the first channel at (u, v) with a level of detail; the four texels go to the result buffer.
    private static Gen5ShaderProgram GatherAtLevelProgram(float u, float v, float lod)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        instructions.AddRange(ImageWords(ref pc, FirstImageRegister, FirstImageAddress, Format32Float, lastLevel: 3));
        instructions.AddRange(SamplerWords(ref pc, SamplerRegister));
        instructions.Add(MoveVector(pc, 0, BitConverter.SingleToUInt32Bits(u))); pc += 8;
        instructions.Add(MoveVector(pc, 1, BitConverter.SingleToUInt32Bits(v))); pc += 8;
        instructions.Add(MoveVector(pc, 2, BitConverter.SingleToUInt32Bits(lod))); pc += 8;
        instructions.Add(Image(pc, "ImageGather4L", FirstImageRegister, SamplerRegister, dmask: 1)); pc += 8;
        for (uint texel = 0; texel < 4; texel++)
        {
            instructions.Add(BufferAccess(pc, "BufferStoreDword", ResultRegister, (int)texel * 4, 1, vectorData: 4 + texel)); pc += 8;
        }

        instructions.Add(EndProgram(pc));
        return Program([.. instructions]);
    }

    private static ImageDescription Describe(ulong guestOffset, Format format, GuestPixelFormat guestFormat, uint width, uint height, uint levels, uint bytesPerBlock = 4)
    {
        var description = ImageDescription.Create();
        description.Data = new GuestSpan(ArrayBackedSpace.Base + guestOffset, (ulong)width * height * bytesPerBlock * 2);
        description.PixelFormat = format;
        description.GuestFormat = guestFormat;
        description.Extent = new Extent3D(width, height, 1);
        description.Resources = new SubresourceCount(levels, 1);
        description.Pitch = width;
        description.BytesPerBlock = bytesPerBlock;
        return description;
    }

    private sealed class Run : IDisposable
    {
        private readonly bool _ownsHarness;

        public Run(HeadlessVulkan vulkan, Gen5ShaderProgram program, uint[] registers, uint threadCount, bool imageInt64Atomics = false,
            Func<ResourceSpecialization, ResourceSpecialization>? specialize = null, ImageTestHarness? harness = null,
            StableImageDescriptorLimits imageLimits = default, bool computeQuad = false, Func<ImageDimension, uint, ImageDimension>? specializeDimension = null)
        {
            Plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, 0x5348_4152_5045_4D55, 0, 64,
                stableImageLimits: imageLimits, specializeSampledImageDimension: specializeDimension);
            var snapshot = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            Assert.True(ResourceMaterializer.Materialize(Plan, Inputs(registers), ref snapshot, ref specialization));
            specialization = specialize?.Invoke(specialization) ?? specialization;
            Snapshot = snapshot;
            Resources = ResourceMaterializer.ApplyTo(Plan, specialization);
            var layout = BindingLayout.Allocate(
                Resources.Info,
                BindingLayout.CollectUserDataRegisters(program, 0, 64),
                false,
                ShaderCompileRequest.RequiresFlattenedTable(Plan, Resources),
                false);
            Request = new ShaderCompileRequest(Plan, Resources, layout)
            {
                LocalSizeX = threadCount, ThreadCountX = threadCount, SupportsImageInt64Atomics = imageInt64Atomics,
                ComputeSubgroupQuad = computeQuad,
            };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(Request, out var shader, out var error), error);
            _ownsHarness = harness is null;
            Harness = harness ?? new ImageTestHarness(vulkan);
            Runner = new LayoutComputeRunner(Harness, Request, shader.Spirv);
            Result = Runner.CreateBuffer(ResultBytes);
            Registers = registers;
        }

        public ShaderResourcePlan Plan { get; }
        public ResourceSnapshot Snapshot { get; }
        public SpecializedResourceInfo Resources { get; }
        public ShaderCompileRequest Request { get; }
        public ImageTestHarness Harness { get; }
        public LayoutComputeRunner Runner { get; }
        public GpuBuffer Result { get; }
        public uint[] Registers { get; }

        // The image resource whose materialised descriptor starts at a guest address.
        public int ResourceAt(ulong address)
        {
            for (var index = 0; index < Snapshot.Images.Length; index++)
            {
                if (Snapshot.Images[index][0] == (uint)address)
                {
                    return index;
                }
            }

            throw new InvalidOperationException($"no image descriptor at 0x{address:X}");
        }

        // The class-array entries in layout order, each resource mapped to its view info.
        public Dictionary<DescriptorBindingKind, DescriptorImageInfo[]> BindImages(IReadOnlyDictionary<int, DescriptorImageInfo[]> viewsByResource, Sampler[]? samplers = null)
        {
            var bound = new Dictionary<DescriptorBindingKind, DescriptorImageInfo[]>();
            foreach (var descriptor in Request.Bindings.Descriptors)
            {
                if (descriptor.Kind == DescriptorBindingKind.Samplers)
                {
                    bound[descriptor.Kind] = descriptor.Resources.Select(index => new DescriptorImageInfo { Sampler = samplers![index] }).ToArray();
                    continue;
                }

                if (ImageDescriptorBinding.ResourceClass(descriptor.Kind) == ImageResourceClass.None)
                {
                    continue;
                }

                var infos = new List<DescriptorImageInfo>();
                var mipByResource = new Dictionary<uint, int>();
                foreach (var resource in descriptor.Resources)
                {
                    mipByResource.TryGetValue(resource, out var mip);
                    infos.Add(viewsByResource[(int)resource][mip]);
                    mipByResource[resource] = mip + 1;
                }

                bound[descriptor.Kind] = infos.ToArray();
            }

            return bound;
        }

        public void Dispatch(Dictionary<DescriptorBindingKind, DescriptorImageInfo[]> images, Action<CommandBuffer> prepare, ResourceSnapshot? snapshot = null) =>
            Harness.Run(() =>
            {
                prepare(new CommandBuffer(Harness.Scheduler.Current.Handle));
                var bindings = snapshot ?? Snapshot;
                Runner.Dispatch(Registers, new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [Result] }, 1, boundImages: images,
                    imageDescriptors: bindings.Images, samplerDescriptors: bindings.Samplers, bufferDescriptors: bindings.Buffers);
            });

        public uint ResultWord(int index) => BinaryPrimitives.ReadUInt32LittleEndian(Runner.ReadBack(Result, 0, ResultBytes).AsSpan(index * 4));

        public void Dispose()
        {
            Runner.Dispose();
            if (_ownsHarness) Harness.Dispose();
        }
    }

    private static uint[] UserData()
    {
        var registers = new uint[256];
        registers[ResultRegister + 2] = ResultBytes;
        return registers;
    }

    private static DescriptorImageInfo SampledView(CachedImage image, uint levelCount = 1, bool arrayed = false) =>
        new()
        {
            ImageView = image.GetOrCreateView(ImageViewDescription.Default with { Format = image.Backing.Format, Usage = ImageUsageFlags.SampledBit, LevelCount = levelCount, Type = arrayed ? ImageViewType.Type2DArray : ImageViewType.Type2D }),
            ImageLayout = ImageLayout.General,
        };

    private static DescriptorImageInfo StorageView(CachedImage image, uint mip) =>
        new()
        {
            ImageView = image.GetOrCreateView(ImageViewDescription.Default with { Format = image.Backing.Format, Usage = ImageUsageFlags.StorageBit, BaseLevel = mip, LevelCount = 1 }),
            ImageLayout = ImageLayout.General,
        };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompressedOneDimensionalImagesKeepGuestMipLayerAndQueryOperands(bool arrayed)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;

        var layers = arrayed ? 2u : 1u;
        var dimension = arrayed ? 4u : 0u;
        var registers = UserData();
        var words = RegisterWords.Texture(FirstImageAddress << 8, GuestPixelFormat.Bc1UNorm, 8, 1,
            arrayed ? GuestImageType.Color1DArray : GuestImageType.Color1D, lastLevel: 1, maxMip: 1, layers: layers);
        words.CopyTo(registers, FirstImageRegister);
        var program = Program(
            MoveVector(0, 0, BitConverter.SingleToUInt32Bits(0.125f)),
            MoveVector(8, 1, BitConverter.SingleToUInt32Bits(1f)),
            MoveVector(16, 2, arrayed ? BitConverter.SingleToUInt32Bits(1f) : 0u),
            MoveVector(24, 3, 0),
            Image(32, "ImageSampleL", FirstImageRegister, SamplerRegister, dimension, dmask: 1),
            BufferAccess(40, "BufferStoreDword", ResultRegister, vectorData: 4),
            MoveVector(48, 0, 1),
            Image(56, "ImageGetResinfo", FirstImageRegister, dimension: dimension, dmask: 15),
            BufferAccess(64, "BufferStoreDwordx4", ResultRegister, offset: 4, vectorData: 4, dwords: 4),
            EndProgram(72));
        var frontend = new GcnShaderFrontend();
        using var run = new Run(vulkan, program, registers, 1, specializeDimension: frontend.SpecializeSampledImageDimension);
        var resource = Assert.Single(run.Resources.Info.Images);
        Assert.Equal(arrayed ? ImageDimension.Dim1DArrayOn2DArray : ImageDimension.Dim1DOn2D, resource.Dimension);
        var request = ImageRequestBuilders.Texture(words, ImageRequestBuilders.ShapeOf(resource)).Request;
        var image = run.Harness.CreateImage(request.Description);
        var copies = ImageTestHarness.WholeImageCopies(image.Description, 0);
        var compressed = new byte[24 * layers];
        ulong offset = 0;
        for (var index = 0; index < copies.Length; index++)
        {
            var copy = copies[index];
            copies[index].BufferOffset = offset;
            if (copy.ImageSubresource.MipLevel == 1 && copy.ImageSubresource.BaseArrayLayer == layers - 1)
                BinaryPrimitives.WriteUInt16LittleEndian(compressed.AsSpan((int)offset), 0xF800);
            offset += (copy.ImageExtent.Width + 3) / 4 * 8;
        }
        run.Harness.UploadImage(image, compressed, copies);
        var views = new Dictionary<int, DescriptorImageInfo[]> { [run.ResourceAt(FirstImageAddress)] =
            [new() { ImageView = image.GetOrCreateView(request.View), ImageLayout = ImageLayout.General }] };
        run.Dispatch(run.BindImages(views, [run.Runner.CreateSampler(Filter.Nearest, maxLod: 1)]),
            command => image.Transition(AccessFlags.ShaderReadBit, null, command));

        Assert.Equal(BitConverter.SingleToUInt32Bits(1f), run.ResultWord(0));
        Assert.Equal(4u, run.ResultWord(1));
        Assert.Equal(arrayed ? layers : 0u, run.ResultWord(2));
        Assert.Equal(0u, run.ResultWord(3));
        Assert.Equal(2u, run.ResultWord(4));
        run.Harness.AssertNoValidationMessages();
    }

    [Fact]
    public void SampledClassArray_SamplesEachElementThroughTheLayout()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan))
        {
            return;
        }

        using var run = new Run(vulkan, SampleTwoImagesProgram(Format32Float), UserData(), 1);
        var floatClass = ImageDescriptorBinding.ForImage(run.Resources.Info.Images[0])!.Value;
        Assert.Equal(2, run.Request.Bindings.Find(floatClass)!.Resources.Count);
        Assert.Single(run.Resources.Info.Samplers);

        var first = run.Harness.CreateImage(Describe(0, Format.R32Sfloat, GuestPixelFormat.Bits32Float, 1, 1, 1));
        var second = run.Harness.CreateImage(Describe(0x10000, Format.R32Sfloat, GuestPixelFormat.Bits32Float, 1, 1, 1));
        run.Harness.UploadImage(first, MemoryMarshal.AsBytes<float>([0.25f]), ImageTestHarness.WholeImageCopies(first.Description, 0));
        run.Harness.UploadImage(second, MemoryMarshal.AsBytes<float>([0.75f]), ImageTestHarness.WholeImageCopies(second.Description, 0));
        var sampler = run.Runner.CreateSampler(Filter.Linear);
        var views = new Dictionary<int, DescriptorImageInfo[]>
        {
            [run.ResourceAt(FirstImageAddress)] = [SampledView(first)],
            [run.ResourceAt(SecondImageAddress)] = [SampledView(second)],
        };
        run.Dispatch(run.BindImages(views, [sampler]), command =>
        {
            first.Transition(AccessFlags.ShaderReadBit, null, command);
            second.Transition(AccessFlags.ShaderReadBit, null, command);
        });

        Assert.Equal(BitConverter.SingleToUInt32Bits(0.25f), run.ResultWord(0));
        Assert.Equal(BitConverter.SingleToUInt32Bits(0.75f), run.ResultWord(1));
        run.Harness.AssertNoValidationMessages();
        output.WriteLine($"Verified sampled class arrays on {vulkan.DeviceName}; validation={vulkan.ValidationEnabled}.");
    }

    // Each bound format and selector keys its own translation, which converts them inline; a null format stores nothing
    // and loads zero.
    [Fact]
    public void BoundBufferFormatsLoadAndStoreThroughTheirOwnTranslation()
    {
        var vk = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vk)) return;
        var program = Program(MoveVector(0, 4, 0x11223344),
            BufferAccess(8, "BufferStoreDword", ResultRegister, vectorData: 4),
            MoveVector(16, 4, 37),
            BufferAccess(24, "BufferStoreFormatX", ResultRegister, vectorData: 4),
            BufferAccess(32, "BufferLoadFormatX", ResultRegister, vectorData: 5),
            BufferAccess(40, "BufferStoreDword", ResultRegister, 4, vectorData: 5), EndProgram(48));
        foreach (var (format, selector, stored, loaded) in new (uint, uint, uint, uint)[]
            { (20, 4, 37, 37), (5, 4, 0x11223325, 37), (5, 1, 0x11223325, 1), (0, 0, 0x11223344, 0) })
        {
            var registers = UserData();
            registers[ResultRegister] = 0x1000;
            registers[ResultRegister + 3] = format << 12 | selector;
            using var run = new Run(vk, program, registers, 1, imageLimits: new(64, 32, 32, 64, 256));
            Assert.Equal(0u, run.Request.Bindings.BufferFormatCount);
            Assert.Equal((format, selector), (run.Resources.Info.Buffers[0].DescriptorFormat, run.Resources.Info.Buffers[0].DescriptorSwizzle));
            run.Dispatch([], _ => { });
            Assert.Equal(stored, run.ResultWord(0));
            Assert.Equal(loaded, run.ResultWord(1));
            run.Harness.AssertNoValidationMessages();
        }
    }

    [Fact]
    public void ALargeProgramStoresEveryBufferFormatInOneTranslation()
    {
        var vk = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vk)) return;
        using var harness = new ImageTestHarness(vk);
        foreach (var format in (uint[])[0, 5, 13, 20, 22, 29, 56, 62, 71, 77])
        {
            var registers = UserData();
            registers[ResultRegister] = 0x1000;
            registers[ResultRegister + 3] = format << 12 | 0xFAC;
            var own = Words(BufferFormatProgram(0), shared: false);
            Assert.Equal(own, Words(BufferFormatProgram(SharedTranslationPolicy.LargeProgramInstructions), shared: true));

            uint[] Words(Gen5ShaderProgram program, bool shared)
            {
                using var run = new Run(vk, program, registers, 1, harness: harness, imageLimits: new(64, 32, 32, 64, 256));
                Assert.Equal(shared ? 1u : 0u, run.Request.Bindings.BufferFormatCount);
                Assert.Equal(shared ? 0u : format, run.Resources.Info.Buffers[0].DescriptorFormat);
                run.Dispatch([], _ => { });
                return [.. Enumerable.Range(0, (int)ResultBytes / 4).Select(run.ResultWord)];
            }
        }
        harness.AssertNoValidationMessages();
    }

    private static Gen5ShaderProgram BufferFormatProgram(int padding)
    {
        var pc = 0u;
        uint Next() => (pc += 8) - 8;
        var instructions = new List<Gen5ShaderInstruction> { MoveVector(Next(), 4, 0x11223344) };
        for (var offset = 0; offset < ResultBytes; offset += 4)
            instructions.Add(BufferAccess(Next(), "BufferStoreDword", ResultRegister, offset, vectorData: 4));
        foreach (var (register, value) in new (uint, uint)[] { (4, 0x3E800000), (5, 0xBF000000), (6, 37), (7, 0x3F800000) })
            instructions.Add(MoveVector(Next(), register, value));
        instructions.Add(BufferAccess(Next(), "BufferStoreFormatXyzw", ResultRegister, 0, 4, vectorData: 4));
        instructions.Add(BufferAccess(Next(), "BufferStoreFormatX", ResultRegister, 16, vectorData: 5));
        instructions.Add(BufferAccess(Next(), "BufferStoreFormatX", ResultRegister, 20, vectorData: 6));
        instructions.Add(BufferAccess(Next(), "BufferStoreFormatD16X", ResultRegister, 24, vectorData: 4));
        for (var index = 0; index < padding; index++)
            instructions.Add(MoveVector(Next(), 20, (uint)index));
        instructions.Add(EndProgram(Next()));
        return Program([.. instructions]);
    }

    [Theory]
    [InlineData(0x3C00u, 0x00003C00u, 0x3F800000u)]
    [InlineData(0xBC00u, 0xFFFFBC00u, 0xBF800000u)]
    public void BoundD16StoreChoosesIntegerOrFloatFromTheDescriptor(uint halfBits, uint signedBits, uint floatBits)
    {
        var vk = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vk)) return;
        var program = Program(MoveVector(0, 4, halfBits),
            BufferAccess(8, "BufferStoreFormatD16X", ResultRegister, vectorData: 4), EndProgram(16));
        foreach (var (format, expected) in new (uint, uint)[] { (20, halfBits), (21, signedBits), (22, floatBits) })
        {
            var registers = UserData();
            registers[ResultRegister] = 0x1000;
            registers[ResultRegister + 3] = format << 12 | 4;
            using var run = new Run(vk, program, registers, 1, imageLimits: new(64, 32, 32, 64, 256));
            run.Dispatch([], _ => { });
            Assert.Equal(expected, run.ResultWord(0));
            run.Harness.AssertNoValidationMessages();
        }
    }

    [Theory]
    [InlineData(0u, true)]
    [InlineData(1u, true)]
    [InlineData(2u, true)]
    [InlineData(0u, false)]
    public void OneComparePipelineSamplesDepthThenColorWithTheBoundSamplerFunction(uint filterMode, bool bilinear)
    {
        var vk = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vk)) return;
        // At (3/8, 5/8) the right texel in the second row has a bilinear weight of 3/16.
        var program = Program(MoveVector(0, 0, 0x3F000000), MoveVector(8, 1, 0x3EC00000), MoveVector(16, 2, 0x3F200000),
            Image(24, "ImageSampleCLz", FirstImageRegister, SamplerRegister, dmask: 1),
            BufferAccess(32, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 4), EndProgram(40));
        var registers = UserData();
        registers[FirstImageRegister] = (uint)FirstImageAddress;
        registers[FirstImageRegister + 1] = Format32Float << 20;
        registers[FirstImageRegister + 3] = 0xFAC | ImageType2D << 28;
        registers[SamplerRegister] = 1u << 12;
        using var run = new Run(vk, program, registers, 1, imageLimits: new(64, 32, 32, 64, 256));
        var native = Assert.Single(run.Resources.Info.Images, i => i.ColorCompareView >= 0);
        var nativeIndex = run.Resources.Info.Images.IndexOf(native);
        var depthDescription = Describe(0, Format.D32Sfloat, GuestPixelFormat.Bits32Float, 2, 1, 1);
        var colorDescription = Describe(256, Format.R8Unorm, GuestPixelFormat.Bits8UNorm, 2, 2, 1, 1);
        var depth = run.Harness.CreateImage(depthDescription);
        var color = run.Harness.CreateImage(colorDescription);
        run.Harness.UploadImage(depth, MemoryMarshal.AsBytes<float>(new float[] { 0.25f, 0.75f }), ImageTestHarness.WholeImageCopies(depthDescription, 0));
        run.Harness.UploadImage(color, new byte[] { 64, 64, 64, 192 }, ImageTestHarness.WholeImageCopies(colorDescription, 0));
        var views = new Dictionary<int, DescriptorImageInfo[]>
        {
            [nativeIndex] = [new DescriptorImageInfo { ImageView = depth.GetOrCreateView(ImageViewDescription.Default with
                { Format = Format.D32Sfloat, Aspect = ImageAspectFlags.DepthBit, Usage = ImageUsageFlags.SampledBit }), ImageLayout = ImageLayout.General }],
            [native.ColorCompareView] = [SampledView(color)],
        };
        using var store = new SamplerStore(vk.DeviceInfo);
        ResourceSpecialization? first = null;
        float visibility = bilinear ? 3f / 16 : 0;
        foreach (var (format, function, expected) in new (uint, uint, float)[]
            { (Format32Float, 1, bilinear ? 0.25f : 0), (Format32Float, 0, 0), (1, 0, 0), (1, 1, visibility), (1, 2, 0),
              (1, 3, visibility), (1, 4, 1 - visibility), (1, 5, 1), (1, 6, 1 - visibility), (1, 7, 1) })
        {
            registers[FirstImageRegister + 1] = format << 20;
            registers[SamplerRegister] = (filterMode << 29) | (function << 12);
            registers[SamplerRegister + 2] = bilinear ? (1u << 20) | (1u << 22) : 0;
            var snapshot = new ResourceSnapshot();
            var spec = new ResourceSpecialization();
            Assert.True(ResourceMaterializer.Materialize(run.Plan, Inputs(registers), ref snapshot, ref spec));
            first ??= spec;
            Assert.Equal(first, spec);
            var samplers = run.Resources.Info.Samplers.Select(s => store.GetSampler(
                new SamplerDescriptorWords([registers[SamplerRegister], 0u, registers[SamplerRegister + 2], 0u]), false, s.DepthCompare)).ToArray();
            var bound = run.BindImages(views, samplers);
            run.Dispatch(bound, cmd =>
            {
                depth.Transition(AccessFlags.ShaderReadBit, null, cmd);
                color.Transition(AccessFlags.ShaderReadBit, null, cmd);
            }, snapshot);
            Assert.Equal(BitConverter.SingleToUInt32Bits(expected), run.ResultWord(0));
        }
        run.Harness.AssertNoValidationMessages();
        output.WriteLine($"One pipeline sampled both formats on {vk.DeviceName}, validation={vk.ValidationEnabled}.");
    }

    // FILTER_MODE of the sampler descriptor: a bilinear sample midway between two texels weighs both by one half, so
    // the blend is their mean, the minimum reduction the smaller and the maximum reduction the larger.
    [Theory]
    [InlineData(0u, 0.5f)]
    [InlineData(1u, 0.25f)]
    [InlineData(2u, 0.75f)]
    [InlineData(3u, 0.5f)]
    public void SamplerFilterMode_ReducesTheBilinearFootprint(uint filterMode, float expected)
    {
        var vk = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vk)) return;
        if (!vk.SamplerFilterMinmax && filterMode is 1 or 2)
        {
            output.WriteLine($"{vk.DeviceName} has no VK_EXT_sampler_filter_minmax; filter mode {filterMode} not checked.");
            return;
        }

        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        instructions.AddRange(ImageWords(ref pc, FirstImageRegister, FirstImageAddress, Format32Float));
        var words = new SamplerDescriptorWords([filterMode << 29, 0u, (1u << 20) | (1u << 22), 0u]);
        instructions.AddRange(SamplerWords(ref pc, SamplerRegister, words));
        instructions.Add(MoveVector(pc, 0, 0x3F00_0000)); pc += 8;
        instructions.Add(MoveVector(pc, 1, 0x3F00_0000)); pc += 8;
        instructions.Add(Image(pc, "ImageSampleLz", FirstImageRegister, SamplerRegister, dmask: 1)); pc += 8;
        instructions.Add(BufferAccess(pc, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 4)); pc += 8;
        instructions.Add(EndProgram(pc));
        using var run = new Run(vk, Program([.. instructions]), UserData(), 1);
        var description = Describe(0, Format.R32Sfloat, GuestPixelFormat.Bits32Float, 2, 1, 1);
        var image = run.Harness.CreateImage(description);
        run.Harness.UploadImage(image, MemoryMarshal.AsBytes<float>([0.25f, 0.75f]), ImageTestHarness.WholeImageCopies(description, 0));
        using var store = new SamplerStore(vk.DeviceInfo);
        var sampler = store.GetSampler(words, false, false);
        run.Dispatch(run.BindImages(new Dictionary<int, DescriptorImageInfo[]> { [run.ResourceAt(FirstImageAddress)] = [SampledView(image)] }, [sampler]),
            command => image.Transition(AccessFlags.ShaderReadBit, null, command));

        Assert.Equal(expected, BitConverter.UInt32BitsToSingle(run.ResultWord(0)));
        run.Harness.AssertNoValidationMessages();
        output.WriteLine($"Filter mode {filterMode} sampled {expected} on {vk.DeviceName}, validation={vk.ValidationEnabled}.");
    }

    [Fact]
    public void PointSamplesRoundToEightFractionalTexelBits()
    {
        var vk = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vk)) return;
        const GuestPixelFormat format = GuestPixelFormat.Bits32Float;
        using var run = new Run(vk, SampleOneTexelProgram(format, 0.5f - 1f / 2048, 0.5f - 3f / 2048), UserData(), 1);
        var description = Describe(0, Format.R32Sfloat, format, 2, 2, 1);
        var image = run.Harness.CreateImage(description);
        run.Harness.UploadImage(image, MemoryMarshal.AsBytes<float>([0, 1, 2, 3]), ImageTestHarness.WholeImageCopies(description, 0));
        Assert.Equal(1f, SampleTexel(run, image, ImageViewDescription.Default with { Format = image.Backing.Format })[0]);
    }

    private static Gen5ShaderProgram SampleOneTexelProgram(GuestPixelFormat format, float u = 0, float v = 0)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        instructions.AddRange(ImageWords(ref pc, FirstImageRegister, FirstImageAddress, (uint)format));
        instructions.AddRange(SamplerWords(ref pc, SamplerRegister));
        instructions.Add(MoveVector(pc, 0, BitConverter.SingleToUInt32Bits(u))); pc += 8;
        instructions.Add(MoveVector(pc, 1, BitConverter.SingleToUInt32Bits(v))); pc += 8;
        instructions.Add(Image(pc, "ImageSampleLz", FirstImageRegister, SamplerRegister, dmask: 15)); pc += 8;
        for (uint channel = 0; channel < 4; channel++, pc += 8)
            instructions.Add(BufferAccess(pc, "BufferStoreDword", ResultRegister, (int)channel * 4, 1, vectorData: 4 + channel));
        instructions.Add(EndProgram(pc));
        return Program([.. instructions]);
    }

    private static float[] SampleTexel(Run run, CachedImage image, ImageViewDescription view)
    {
        var views = new Dictionary<int, DescriptorImageInfo[]>
        {
            [0] = [new() { ImageView = image.GetOrCreateView(view), ImageLayout = ImageLayout.General }],
        };
        run.Dispatch(run.BindImages(views, [run.Runner.CreateSampler(Filter.Nearest)]),
            command => image.Transition(AccessFlags.ShaderReadBit, null, command));
        return Enumerable.Range(0, 4).Select(i => BitConverter.UInt32BitsToSingle(run.ResultWord(i))).ToArray();
    }

    private static Gen5ShaderProgram StoreOneTexelProgram(uint format, uint[] components)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        instructions.AddRange(ImageWords(ref pc, FirstImageRegister, FirstImageAddress, format));
        instructions.Add(MoveVector(pc, 0, 0)); pc += 8;
        instructions.Add(MoveVector(pc, 1, 0)); pc += 8;
        for (uint i = 0; i < components.Length; i++, pc += 8)
            instructions.Add(MoveVector(pc, 4 + i, components[i]));
        instructions.Add(Image(pc, "ImageStore", FirstImageRegister, dmask: (1u << components.Length) - 1)); pc += 8;
        instructions.Add(EndProgram(pc));
        return Program([.. instructions]);
    }

    private static void StoreTexel(Run writer, CachedImage image, ImageViewDescription storage)
    {
        var views = new Dictionary<int, DescriptorImageInfo[]>
        {
            [0] = [new() { ImageView = image.GetOrCreateView(storage), ImageLayout = ImageLayout.General }],
        };
        writer.Dispatch(writer.BindImages(views), command => image.Transition(AccessFlags.ShaderWriteBit, null, command));
    }

    [Fact]
    public void NarrowSignedImageStoresClampBeforeWritingTheUnsignedView()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        const GuestPixelFormat format = GuestPixelFormat.Bits8_8_8_8SInt;
        var program = StoreOneTexelProgram((uint)format, [300, unchecked((uint)-200), unchecked((uint)-75), 31]);
        using var writer = new Run(vulkan, program, UserData(), 1);
        var description = Describe(0, Format.R8G8B8A8Sint, format, 1, 1, 1);
        var image = writer.Harness.CreateImage(description);
        StoreTexel(writer, image, ImageViewDescription.Default with { Format = Format.R8G8B8A8Uint, Usage = ImageUsageFlags.StorageBit });
        Assert.Equal(new byte[] { 127, 128, 181, 31 }, writer.Harness.ReadImage(image, ImageTestHarness.WholeImageCopies(description, 0), 4));
        writer.Harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(0x7FC00000u)]
    [InlineData(0x7F800000u)]
    [InlineData(0xFF800000u)]
    public void IntegerImageStorePreservesExceptionalFloatBitPatterns(uint bits)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;

        using var writer = new Run(vulkan, StoreOneTexelProgram(Format32Uint, [bits]), UserData(), 1);
        var description = Describe(0, Format.R32Uint, GuestPixelFormat.Bits32UInt, 1, 1, 1);
        var image = writer.Harness.CreateImage(description);
        StoreTexel(writer, image, ImageViewDescription.Default with { Format = Format.R32Uint, Usage = ImageUsageFlags.StorageBit });
        var bytes = writer.Harness.ReadImage(image, ImageTestHarness.WholeImageCopies(description, 0), 4);
        Assert.Equal(bits, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        writer.Harness.AssertNoValidationMessages();
    }

    [Fact]
    public void Rgb9E5_SamplesTheWordWrittenThroughAnIntegerStorageView()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;

        // Shared exponent 16, mantissas 256, 128 and 64.
        var store = StoreOneTexelProgram(Format32Uint, [(16u << 27) | (64u << 18) | (128u << 9) | 256u]);
        using var writer = new Run(vulkan, store, UserData(), 1);
        using var reader = new Run(vulkan, SampleOneTexelProgram(GuestPixelFormat.Bits9_9_9_5Float), UserData(), 1, harness: writer.Harness);
        var image = writer.Harness.CreateImage(Describe(0, Format.E5B9G9R9UfloatPack32, GuestPixelFormat.Bits9_9_9_5Float, 1, 1, 1));
        Assert.True(image.Backing.Usage.HasFlag(ImageUsageFlags.StorageBit));
        StoreTexel(writer, image, ImageViewDescription.Default with { Format = Format.R32Uint, Usage = ImageUsageFlags.StorageBit });
        Assert.Equal(new[] { 1f, 0.5f, 0.25f, 1f }, SampleTexel(reader, image, ImageViewDescription.Default with { Format = image.Backing.Format }));
        reader.Harness.AssertNoValidationMessages();
        output.WriteLine($"Verified RGB9E5 storage and sampling on {vulkan.DeviceName}; validation={vulkan.ValidationEnabled}.");
    }

    // In every layout these components encode the little-endian guest word 0xA6D3.
    [Theory]
    [InlineData(133, new[] { 19, 54, 20, 1 }, new[] { 31, 63, 31, 1 })]
    [InlineData(134, new[] { 19, 22, 9, 1 }, new[] { 31, 31, 31, 1 })]
    [InlineData(135, new[] { 1, 9, 27, 20 }, new[] { 1, 31, 31, 31 })]
    [InlineData(136, new[] { 3, 13, 6, 10 }, new[] { 15, 15, 15, 15 })]
    public void PackedUnormTexel_StoresAndSamplesGuestComponents(uint format, int[] codes, int[] maxima)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var guest = (GuestPixelFormat)format;
        var expected = codes.Zip(maxima, (value, max) => (float)value / max).ToArray();
        var store = StoreOneTexelProgram(format, expected.Select(BitConverter.SingleToUInt32Bits).ToArray());
        using var writer = new Run(vulkan, store, UserData(), 1);
        using var reader = new Run(vulkan, SampleOneTexelProgram(guest), UserData(), 1, harness: writer.Harness);
        var words = RegisterWords.Texture(ArrayBackedSpace.Base, guest, 1, 1);
        var sampled = ImageRequestBuilders.Texture(words, ImageRequestBuilders.ShapeOf(reader.Resources.Info.Images[0])).Request;
        var storage = ImageRequestBuilders.Texture(words, ImageRequestBuilders.ShapeOf(writer.Resources.Info.Images[0])).Request;
        var image = writer.Harness.CreateImage(sampled.Description);
        StoreTexel(writer, image, storage.View);
        var bytes = writer.Harness.ReadImage(image, ImageTestHarness.WholeImageCopies(image.Description, 0), 2);
        Assert.Equal((ushort)0xA6D3, BinaryPrimitives.ReadUInt16LittleEndian(bytes));
        var actual = SampleTexel(reader, image, sampled.View);
        for (var i = 0; i < codes.Length; i++)
        {
            // Samplers may expand sub-byte UNORM channels to eight bits before normalizing.
            // Recover the exact guest field from the sampled value.
            Assert.Equal(codes[i], (int)MathF.Round(actual[i] * maxima[i]));
            Assert.InRange(MathF.Abs(actual[i] - expected[i]), 0, 1f / 255);
        }
        reader.Harness.AssertNoValidationMessages();
        output.WriteLine($"Verified format {format} on {vulkan.DeviceName}; validation={vulkan.ValidationEnabled}.");
    }

    [Fact]
    public void CubeFaceCopy_LoadsAndStoresThroughSingleLayerArrayViews()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        foreach (var (register, address) in new[] { (FirstImageRegister, FirstImageAddress), (SecondImageRegister, SecondImageAddress) })
        {
            var words = RegisterWords.Texture(address << 8, GuestPixelFormat.Bits32Float, 8, 8, GuestImageType.Cube);
            for (uint word = 0; word < 8; word++, pc += 8)
                instructions.Add(MoveScalar(pc, register + word, words[word]));
        }
        for (uint register = 0; register < 3; register++, pc += 8)
            instructions.Add(MoveVector(pc, register, 0));
        instructions.Add(Image(pc, "ImageLoad", FirstImageRegister, dimension: 5, dmask: 1)); pc += 8;
        instructions.Add(Image(pc, "ImageStore", SecondImageRegister, dimension: 5, dmask: 1)); pc += 8;
        instructions.Add(BufferAccess(pc, "BufferStoreDword", ResultRegister, 0, 1, vectorData: 4)); pc += 8;
        instructions.Add(EndProgram(pc));

        using var run = new Run(vulkan, Program([.. instructions]), UserData(), 1);
        var shape = new ShaderImageShape(false, true, true, false, false, TextureNumericClass.Float);
        var sourceRequest = ImageRequestBuilders.Texture(RegisterWords.Texture(ArrayBackedSpace.Base,
            GuestPixelFormat.Bits32Float, 8, 8, GuestImageType.Cube), shape).Request;
        var targetRequest = ImageRequestBuilders.Texture(RegisterWords.Texture(ArrayBackedSpace.Base + 0x10000,
            GuestPixelFormat.Bits32Float, 8, 8, GuestImageType.Cube), shape with { Storage = true }).Request;
        var source = run.Harness.CreateImage(sourceRequest.Description);
        var target = run.Harness.CreateImage(targetRequest.Description);
        run.Harness.UploadImage(source, MemoryMarshal.AsBytes<float>(Enumerable.Repeat(0.25f, 64).ToArray()),
            ImageTestHarness.WholeImageCopies(source.Description, 0));
        var views = new Dictionary<int, DescriptorImageInfo[]>
        {
            [run.ResourceAt(FirstImageAddress)] = [new()
            {
                ImageView = source.GetOrCreateView(sourceRequest.View),
                ImageLayout = ImageLayout.General,
            }],
            [run.ResourceAt(SecondImageAddress)] = [new()
            {
                ImageView = target.GetOrCreateView(targetRequest.View),
                ImageLayout = ImageLayout.General,
            }],
        };
        run.Dispatch(run.BindImages(views), command =>
        {
            source.Transition(AccessFlags.ShaderReadBit, null, command);
            target.Transition(AccessFlags.ShaderWriteBit, null, command);
        });

        Assert.Equal(BitConverter.SingleToUInt32Bits(0.25f), run.ResultWord(0));
        var copied = run.Harness.ReadImage(target, ImageTestHarness.WholeImageCopies(target.Description, 0), 256);
        Assert.Equal(BitConverter.SingleToUInt32Bits(0.25f), BinaryPrimitives.ReadUInt32LittleEndian(copied));
        run.Harness.AssertNoValidationMessages();
    }

    [Fact]
    public void PointOnlyImage_SamplesThroughTheDuplicatedSampler()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan))
        {
            return;
        }

        using var run = new Run(vulkan, SampleTwoImagesProgram(Format32Sint), UserData(), 1);
        var samplers = run.Resources.Info.Samplers;
        Assert.Equal(2, samplers.Count);
        Assert.Equal(1, samplers.Count(sampler => sampler.ForcePointFiltering));

        // Between the two texels a linear sampler averages; the integer image needs its point duplicate.
        var floatImage = run.Harness.CreateImage(Describe(0, Format.R32Sfloat, GuestPixelFormat.Bits32Float, 2, 1, 1));
        var integerImage = run.Harness.CreateImage(Describe(0x10000, Format.R32Sint, GuestPixelFormat.Bits32SInt, 2, 1, 1));
        run.Harness.UploadImage(floatImage, MemoryMarshal.AsBytes<float>([1.0f, 3.0f]), ImageTestHarness.WholeImageCopies(floatImage.Description, 0));
        run.Harness.UploadImage(integerImage, MemoryMarshal.AsBytes<int>([5, 9]), ImageTestHarness.WholeImageCopies(integerImage.Description, 0));
        var hostSamplers = samplers.Select(sampler => run.Runner.CreateSampler(sampler.ForcePointFiltering ? Filter.Nearest : Filter.Linear)).ToArray();
        var views = new Dictionary<int, DescriptorImageInfo[]>
        {
            [run.ResourceAt(FirstImageAddress)] = [SampledView(floatImage)],
            [run.ResourceAt(SecondImageAddress)] = [SampledView(integerImage)],
        };
        run.Dispatch(run.BindImages(views, hostSamplers), command =>
        {
            floatImage.Transition(AccessFlags.ShaderReadBit, null, command);
            integerImage.Transition(AccessFlags.ShaderReadBit, null, command);
        });

        Assert.Equal(BitConverter.SingleToUInt32Bits(2.0f), run.ResultWord(0));
        Assert.Equal(9u, run.ResultWord(1));
        run.Harness.AssertNoValidationMessages();
        output.WriteLine($"Verified the duplicated point sampler on {vulkan.DeviceName}; validation={vulkan.ValidationEnabled}.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EqualDescriptorSourcesSampleThroughSharedBindings(bool distinctImages)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var program = Program(
            MoveVector(0, 0, 0x3F00_0000), MoveVector(4, 1, 0x3F00_0000),
            Image(8, "ImageSampleLz", 16, 32, dmask: 1),
            BufferAccess(16, "BufferStoreDword", ResultRegister, 0, vectorData: 4),
            Image(24, "ImageSampleLz", 24, 36, dmask: 1),
            BufferAccess(32, "BufferStoreDword", ResultRegister, 4, vectorData: 4), EndProgram(40));
        var registers = UserData();
        uint[] descriptor = [(uint)FirstImageAddress, Format32Float << 20, 0, 0xFAC | (ImageType2D << 28), 0, 0, 0, 0];
        descriptor.CopyTo(registers, 16);
        descriptor.CopyTo(registers, 24);
        if (distinctImages) registers[24] = (uint)SecondImageAddress;
        using var run = new Run(vulkan, program, registers, 1);
        Assert.Equal(2, run.Resources.Info.Images.Count);
        var imageClass = ImageDescriptorBinding.ForImage(run.Resources.Info.Images[0])!.Value;
        Assert.Equal(distinctImages ? 2 : 1, run.Request.Bindings.Find(imageClass)!.Resources.Count);
        Assert.Single(run.Request.Bindings.Find(DescriptorBindingKind.Samplers)!.Resources);
        var first = run.Harness.CreateImage(Describe(0, Format.R32Sfloat, GuestPixelFormat.Bits32Float, 1, 1, 1));
        var second = run.Harness.CreateImage(Describe(0x10000, Format.R32Sfloat, GuestPixelFormat.Bits32Float, 1, 1, 1));
        run.Harness.UploadImage(first, MemoryMarshal.AsBytes<float>([0.25f]), ImageTestHarness.WholeImageCopies(first.Description, 0));
        run.Harness.UploadImage(second, MemoryMarshal.AsBytes<float>([0.75f]), ImageTestHarness.WholeImageCopies(second.Description, 0));
        var sampler = run.Runner.CreateSampler(Filter.Nearest);
        var views = new Dictionary<int, DescriptorImageInfo[]> { [0] = [SampledView(first)], [1] = [SampledView(second)] };
        run.Dispatch(run.BindImages(views, [sampler, sampler]), command =>
        {
            first.Transition(AccessFlags.ShaderReadBit, null, command);
            second.Transition(AccessFlags.ShaderReadBit, null, command);
        });
        Assert.Equal(BitConverter.SingleToUInt32Bits(0.25f), run.ResultWord(0));
        Assert.Equal(BitConverter.SingleToUInt32Bits(distinctImages ? 0.75f : 0.25f), run.ResultWord(1));
        run.Harness.AssertNoValidationMessages();
        output.WriteLine($"Verified descriptor aliases on {vulkan.DeviceName}; validation={vulkan.ValidationEnabled}.");
    }

    // The program above with one image and one sampler descriptor repeated, bound once (the draw's groups) or to each of its
    // resources (a specialization without groups): both sample the same texel, and the shared sampler as well.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedDescriptorsSampleTheSameBoundOnceOrToEachResource(bool bindingEach)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var program = Program(
            MoveVector(0, 0, 0x3F00_0000), MoveVector(4, 1, 0x3F00_0000),
            Image(8, "ImageSampleLz", 16, 32, dmask: 1),
            BufferAccess(16, "BufferStoreDword", ResultRegister, 0, vectorData: 4),
            Image(24, "ImageSampleLz", 24, 36, dmask: 1),
            BufferAccess(32, "BufferStoreDword", ResultRegister, 4, vectorData: 4), EndProgram(40));
        var registers = UserData();
        uint[] descriptor = [(uint)FirstImageAddress, Format32Float << 20, 0, 0xFAC | (ImageType2D << 28), 0, 0, 0, 0];
        descriptor.CopyTo(registers, 16);
        descriptor.CopyTo(registers, 24);
        using var run = new Run(vulkan, program, registers, 1, specialize: bindingEach ? WithoutGroups : null);
        var imageClass = ImageDescriptorBinding.ForImage(run.Resources.Info.Images[0])!.Value;
        Assert.Equal(bindingEach ? 2 : 1, run.Request.Bindings.Find(imageClass)!.Resources.Count);
        Assert.Equal(bindingEach ? 2 : 1, run.Request.Bindings.Find(DescriptorBindingKind.Samplers)!.Resources.Count);
        var image = run.Harness.CreateImage(Describe(0, Format.R32Sfloat, GuestPixelFormat.Bits32Float, 2, 1, 1));
        run.Harness.UploadImage(image, MemoryMarshal.AsBytes<float>([0.25f, 0.75f]), ImageTestHarness.WholeImageCopies(image.Description, 0));
        var sampler = run.Runner.CreateSampler(Filter.Linear);
        var views = new Dictionary<int, DescriptorImageInfo[]> { [0] = [SampledView(image)], [1] = [SampledView(image)] };
        run.Dispatch(run.BindImages(views, [sampler, sampler]), command =>
            image.Transition(AccessFlags.ShaderReadBit, null, command));

        // Both resources sample the centre of the same two-texel image through the same linear sampler: the texels' mean.
        Assert.Equal(BitConverter.SingleToUInt32Bits(0.5f), run.ResultWord(0));
        Assert.Equal(BitConverter.SingleToUInt32Bits(0.5f), run.ResultWord(1));
        run.Harness.AssertNoValidationMessages();
        output.WriteLine($"Verified repeated descriptors bound {(bindingEach ? "to each resource" : "once")} on {vulkan.DeviceName}.");
    }

    // The specialization with no descriptor groups: every image and sampler resource its own binding.
    private static ResourceSpecialization WithoutGroups(ResourceSpecialization specialization) => new()
    {
        BaseBufferCount = specialization.BaseBufferCount,
        StableImageBindings = specialization.StableImageBindings,
        Buffers = [.. specialization.Buffers],
        Images = [.. specialization.Images],
        BufferCandidateTables = [.. specialization.BufferCandidateTables],
    };

    // Image 0 is plain, image 1 the indirect root, image 2 its candidate for key 1; a mip load
    // reads texel (0, 0) of mip 1 of two-level images.
    [Theory]
    [InlineData(false, false, 2.0f)]
    [InlineData(true, false, 2.5f)]
    [InlineData(false, true, 2.0f)]
    [InlineData(true, true, 2.5f)]
    [InlineData(false, false, 1.0f, 9u, 13u, 0u)]
    [InlineData(false, false, 2.0f, 9u, 13u, 1u)]
    [InlineData(false, false, 1.0f, 13u, 9u, 0u)]
    [InlineData(false, false, 2.0f, 13u, 9u, 1u)]
    [InlineData(false, false, 1.0f, 9u, 9u, 0u, true)]
    [InlineData(true, false, 2.5f, 9u, 9u, 1u, true)]
    [InlineData(false, false, 1.0f, 9u, 9u, 0u, true, true)]
    [InlineData(false, false, 3.0f, 9u, 9u, 1u, true, true)]
    [InlineData(false, false, 1.0f, 9u, 9u, 0u, true, false, true)]
    [InlineData(false, false, 2.0f, 9u, 9u, 1u, true, false, true)]
    [InlineData(false, false, 2.0f, 9u, 13u, 1u, true, false, true)]
    [InlineData(false, false, 1.0f, 13u, 9u, 0u, true, false, true)]
    public void IndirectImage_SelectsTheMappedCandidateOnTheDevice(bool loadMip, bool gpuDependentSelector, float expected,
        uint firstImageType = 9, uint secondImageType = 9, uint selectedRecord = 1, bool indexing = false, bool mixedRun = false,
        bool stableTable = false)
    {
        using var indexingDevice = indexing ? HeadlessVulkan.TryCreate(bindlessHeap: true) : null;
        var vulkan = indexing ? indexingDevice : fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan))
        {
            return;
        }

        var (request, snapshot) = SpirvBindingDeclarationTests.IndirectImageAfterPlainImageRequest(ResultBytes, loadMip, gpuDependentSelector,
            firstImageType, secondImageType, firstImageType == 13 || secondImageType == 13 ? 5u : 1u, mixedRun, stableTable);
        request.Resources.Info.NonUniformImageIndexing = indexing;
        var (registers, memory) = SpirvBindingDeclarationTests.IndirectImageAfterPlainImageInputs(ResultBytes, loadMip, firstImageType, secondImageType);
        registers[8] = selectedRecord;
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var result = runner.CreateBuffer(ResultBytes);
        var material = runner.CreateBuffer(MemoryMarshal.AsBytes(memory.Words.AsSpan(0, 448 / 4)));
        var buffers = snapshot.Buffers.Select(descriptor => descriptor[0] == 0x1000 ? material : result).ToArray();

        // Two-level images hold their base value in mip 0 and that value plus one half in mip 1.
        var levels = loadMip ? 2u : 1u;
        var candidate = stableTable ? Array.FindIndex(snapshot.Images, 2, words => words[0] == 0x21) : 2;
        Assert.True(candidate >= 2);
        int BoundImage(uint slot) => !stableTable || slot < 2 ? (int)slot : slot == candidate ? 2 : 1;
        var images = new CachedImage[stableTable ? 3 : request.Resources.Info.Images.Count];
        var infos = new Dictionary<int, DescriptorImageInfo[]>();
        float[] texels = [0.5f, 1.0f, 2.0f, 3.0f];
        for (var index = 0; index < images.Length; index++)
        {
            var description = Describe((ulong)index * 0x10000, Format.R32Sfloat, GuestPixelFormat.Bits32Float, levels, levels, levels);
            images[index] = harness.CreateImage(description);
            var data = Enumerable.Repeat(texels[index], (int)(levels * levels)).Concat(levels > 1 ? [texels[index] + 0.5f] : Array.Empty<float>()).ToArray();
            harness.UploadImage(images[index], MemoryMarshal.AsBytes<float>(data), ImageTestHarness.WholeImageCopies(description, 0));
            var resource = stableTable && index == 2 ? candidate : index;
            infos[index] = [SampledView(images[index], levels, request.Resources.Info.Images[resource].Dimension == ImageDimension.Dim2DArray)];
        }

        Assert.Equal(0x20u, snapshot.Images[1][0]);
        Assert.Equal(0x21u, snapshot.Images[candidate][0]);
        var samplers = request.Resources.Info.Samplers.Select(_ => runner.CreateSampler(Filter.Nearest)).ToArray();
        var bound = new Dictionary<DescriptorBindingKind, DescriptorImageInfo[]>();
        foreach (var descriptor in request.Bindings.Descriptors)
        {
            if (descriptor.Kind == DescriptorBindingKind.Samplers)
            {
                bound[descriptor.Kind] = descriptor.Resources.Select(index => new DescriptorImageInfo { Sampler = samplers[index] }).ToArray();
            }
            else if (ImageDescriptorBinding.ResourceClass(descriptor.Kind) != ImageResourceClass.None)
            {
                bound[descriptor.Kind] = descriptor.Resources.Select(index => infos[BoundImage(index)][0]).ToArray();
            }
        }

        harness.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            foreach (var image in images)
            {
                image.Transition(AccessFlags.ShaderReadBit, null, command);
            }

            runner.Dispatch(
                registers,
                new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = buffers },
                1,
                flattenedTable: snapshot.FlattenedResourceTable,
                boundImages: bound);
        });

        var words = runner.ReadBack(result, 0, ResultBytes);
        Assert.Equal(BitConverter.SingleToUInt32Bits(0.5f), BinaryPrimitives.ReadUInt32LittleEndian(words.AsSpan(0)));
        Assert.Equal(BitConverter.SingleToUInt32Bits(expected), BinaryPrimitives.ReadUInt32LittleEndian(words.AsSpan(4)));
        harness.AssertNoValidationMessages();
        output.WriteLine($"Verified indirect image selection (loadMip={loadMip}) on {vulkan.DeviceName}; validation={vulkan.ValidationEnabled}.");
    }

    [Theory]
    [InlineData(0u, 22u, false)]
    [InlineData(1u, 11u, false)]
    [InlineData(2u, 22u, false)]
    [InlineData(0x80000000u, 22u, false)]
    [InlineData(0u, 22u, true)]
    [InlineData(1u, 11u, true)]
    [InlineData(2u, 22u, true)]
    [InlineData(0x80000000u, 22u, true)]
    [InlineData(0u, 0u, false, true)]
    [InlineData(1u, 11u, false, true)]
    [InlineData(2u, 22u, false, true)]
    [InlineData(0x80000000u, 22u, false, true)]
    [InlineData(0u, 0u, true, true)]
    [InlineData(1u, 11u, true, true)]
    [InlineData(2u, 22u, true, true)]
    [InlineData(0x80000000u, 22u, true, true)]
    public void DirectImageTableUsesCapturedOffset(uint mask, uint expected, bool split, bool guarded = false)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var (_, snapshot, request) = DirectImageTableTests.PrepareDirect(mask, split, guarded);
        Assert.Equal(expected, ReadDirectImageResults(vulkan, snapshot, request, 1)[0]);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public void FirstLaneImageTableReadsObeyTheCompareAndTheBackEdge(bool compare, bool repeat, bool subgroup32)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var instructions = new List<Gen5ShaderInstruction>();
        uint Add(Gen5ShaderInstruction i)
        {
            uint pc = (uint)instructions.Count * 8;
            instructions.Add(i with { Pc = pc });
            return pc;
        }
        Add(Vop2(0, "VAndB32", 12, Operand(1), Gen5Operand.Vector(0)));
        Add(Vop2(0, "VLshlrevB32", 12, Gen5Operand.Vector(12), Operand(1)));
        Add(MoveVector(0, 4, 0));
        Add(Sop1(0, "SMovB64", 30, Gen5Operand.Scalar(126)));
        var loop = Add(ReadFirstLane(0, 18, 12));
        if (compare)
        {
            Add(Vopc(0, "VCmpEqU32", Gen5Operand.Scalar(18), 12));
            Add(Sop1(0, "SAndSaveexecB64", 28, Gen5Operand.Scalar(106)));
        }
        Add(Sop1(0, "SFF1I32B32", 19, Gen5Operand.Scalar(18)));
        Add(Sop2(0, "SLshlB32", 106, Gen5Operand.Scalar(19), Operand(5)));
        Add(Sop2(0, "SAddI32", 106, Gen5Operand.Scalar(106), Operand(344)));
        Add(ScalarLoad(0, 0, 4, 8, dynamicOffsetRegister: 106));
        Add(MoveVector(0, 1, 0));
        Add(MoveVector(0, 2, 0));
        Add(Image(0, "ImageLoad", 4, dmask: 1, vectorAddress: 1));
        if (repeat)
        {
            Add(Sop2(0, "SXorB64", 126, Gen5Operand.Scalar(28), Gen5Operand.Scalar(126)));
            var pc = (uint)instructions.Count * 8;
            Add(Branch(0, "SCbranchExecnz", (short)(((int)loop - (int)pc - 4) / 4)));
        }
        Add(Sop1(0, "SMovB64", 126, Gen5Operand.Scalar(30)));
        Add(MoveScalar(0, 20, 0));
        Add(MoveScalar(0, 21, 0));
        Add(MoveScalar(0, 22, 256));
        Add(MoveScalar(0, 23, 0));
        Add(Vop2(0, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(0)));
        Add(BufferAccess(0, "BufferStoreDword", 20, vectorData: 4, offsetEnabled: true, vectorAddress: 5));
        Add(EndProgram(0));
        var (_, snapshot, request) = DirectImageTableTests.PrepareDirectProgram(Program([.. instructions]), 64, subgroup32);
        var lanes = ReadDirectImageResults(vulkan, snapshot, request, 64);
        for (var i = 0; i < lanes.Length; i++)
            Assert.Equal((i & 1) == 0 || !compare ? 11u : repeat ? 22u : 0u, lanes[i]);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    public void PerLaneImageDescriptorWordsSelectTheirOwnTexture(bool branch, bool skipEmpty, bool sameAddress, bool repeat = true)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var ops = new List<Gen5ShaderInstruction>();
        uint Add(Gen5ShaderInstruction i)
        {
            var pc = (uint)ops.Count * 8;
            ops.Add(i with { Pc = pc });
            return pc;
        }
        Add(MoveVector(0, 4, 0));
        Add(ScalarLoad(0, 0, 32, 8, 344));
        Add(ScalarLoad(0, 0, 40, 8, 376));
        Add(Vop2(0, "VAndB32", 3, Operand(1), Gen5Operand.Vector(0)));
        Add(Vopc(0, "VCmpEqU32", Operand(0), 3));
        Add(Sop1(0, "SMovB64", 30, Gen5Operand.Scalar(126)));
        if (branch)
        {
            Add(Sop1(0, "SAndSaveexecB64", 26, Gen5Operand.Scalar(106)));
            if (skipEmpty) Add(Branch(0, "SCbranchExecz", 17));
            for (uint i = 0; i < 8; i++) Add(MoveVectorFromScalar(0, 8 + i, 32 + i));
            Add(Sop2(0, "SXorB64", 126, Gen5Operand.Scalar(26), Gen5Operand.Scalar(126)));
            if (skipEmpty) Add(Branch(0, "SCbranchExecz", 17));
            for (uint i = 0; i < 8; i++) Add(MoveVectorFromScalar(0, 8 + i, 40 + i));
            Add(Sop1(0, "SMovB64", 126, Gen5Operand.Scalar(30)));
        }
        else
        {
            for (uint i = 0; i < 8; i++)
                Add(Vop3(0, "VCndmaskB32", 8 + i, Gen5Operand.Scalar(40 + i), Gen5Operand.Scalar(32 + i), Gen5Operand.Scalar(106)));
        }
        var loop = Add(ReadFirstLane(0, 48, 8));
        for (uint i = 1; i < 8; i++) Add(ReadFirstLane(0, 48 + i, 8 + i));
        Add(Sop1(0, "SMovB64", 24, Gen5Operand.Scalar(126)));
        for (uint i = 0; i < 8; i++)
        {
            Add(Vopc(0, "VCmpEqU32", Gen5Operand.Scalar(48 + i), 8 + i));
            Add(Sop2(0, "SAndB64", 24, Gen5Operand.Scalar(24), Gen5Operand.Scalar(106)));
        }
        Add(Sop1(0, "SAndSaveexecB64", 28, Gen5Operand.Scalar(24)));
        Add(MoveVector(0, 1, 0));
        Add(MoveVector(0, 2, 0));
        Add(Image(0, "ImageLoad", 48, dmask: 1, vectorAddress: 1));
        Add(Sop2(0, "SXorB64", 126, Gen5Operand.Scalar(28), Gen5Operand.Scalar(126)));
        var back = (uint)ops.Count * 8;
        if (repeat) Add(Branch(0, "SCbranchExecnz", (short)(((int)loop - (int)back - 4) / 4)));
        Add(Sop1(0, "SMovB64", 126, Gen5Operand.Scalar(30)));
        Add(MoveScalar(0, 20, 0));
        Add(MoveScalar(0, 21, 0));
        Add(MoveScalar(0, 22, 256));
        Add(MoveScalar(0, 23, 0));
        Add(Vop2(0, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(0)));
        Add(BufferAccess(0, "BufferStoreDword", 20, vectorData: 4, offsetEnabled: true, vectorAddress: 5));
        Add(EndProgram(0));
        bool Descriptor(ulong address, out uint word)
        {
            if (!DirectImageTableTests.ReadDescriptor(address, out word)) return false;
            if (sameAddress && address == 0x1000 + 376) word = 0x1000;
            if (sameAddress && address == 0x1000 + 376 + 8) word = 1;
            return true;
        }
        var (_, snapshot, request) = DirectImageTableTests.PrepareDirectProgram(Program([.. ops]), 64, true, Descriptor);
        var lanes = ReadDirectImageResults(vulkan, snapshot, request, 64, sameAddress);
        for (var i = 0; i < lanes.Length; i++) Assert.Equal(i % 2 == 0 ? 11u : repeat ? 22u : 0u, lanes[i]);
    }

    private static uint[] ReadDirectImageResults(HeadlessVulkan vulkan, ResourceSnapshot snapshot, ShaderCompileRequest request, uint count, bool sameAddress = false)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var result = runner.CreateBuffer(new byte[count * sizeof(uint)]);
        var images = new CachedImage[snapshot.Images.Length];
        var views = new DescriptorImageInfo[images.Length];
        for (var index = 0; index < images.Length; index++)
        {
            var description = Describe((ulong)index * 0x10000, Format.R32Uint, GuestPixelFormat.Bits32UInt, 1, 1, 1);
            images[index] = harness.CreateImage(description);
            var first = sameAddress ? snapshot.Images[index][2] == 0 : snapshot.Images[index][0] == 0x1000;
            uint[] texel = [first ? 11u : 22u];
            harness.UploadImage(images[index], MemoryMarshal.AsBytes<uint>(texel), ImageTestHarness.WholeImageCopies(description, 0));
            views[index] = SampledView(images[index]);
        }
        var bound = request.Bindings.Descriptors
            .Where(binding => ImageDescriptorBinding.ResourceClass(binding.Kind) != ImageResourceClass.None)
            .ToDictionary(binding => binding.Kind, binding => binding.Resources.Select(index => views[index]).ToArray());
        harness.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            foreach (var image in images)
                image.Transition(AccessFlags.ShaderReadBit, null, command);
            runner.Dispatch([0x1000, 0], new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [result] },
                1, flattenedTable: snapshot.FlattenedResourceTable, boundImages: bound);
        });
        var values = MemoryMarshal.Cast<byte, uint>(runner.ReadBack(result, 0, count * sizeof(uint))).ToArray();
        harness.AssertNoValidationMessages();
        return values;
    }

    [Theory]
    [InlineData(1u, true, 37u)]
    [InlineData(0x80000000u, true, 91u)]
    [InlineData(1u, false, 91u)]
    [InlineData(0x80000000u, false, 37u)]
    public void MixedImageDimensionsReadTheirOwnTexture(uint mask, bool arrayFirst, uint expected)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var (snapshot, request) = DirectImageTableTests.PrepareMixedDimensions(mask, arrayFirst);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var result = runner.CreateBuffer(new byte[ResultBytes]);
        var images = new CachedImage[snapshot.Images.Length];
        var views = new DescriptorImageInfo[images.Length];
        for (var index = 0; index < images.Length; index++)
        {
            // The T# says what the texture holds; the module reads a 2D one, whose only layer it reads at slice 1, as a
            // one-layer array.
            var array = snapshot.Images[index][3] >> 28 == 13;
            var arrayView = request.Resources.Info.Images[index].Dimension == ImageDimension.Dim2DArray;
            var description = Describe((ulong)index * 0x10000, Format.R32Uint, GuestPixelFormat.Bits32UInt, 1, 1, 1);
            description.Resources = new SubresourceCount(1, array ? 2u : 1u);
            images[index] = harness.CreateImage(description);
            uint[] texels = array ? [13u, 37u] : [91u];
            harness.UploadImage(images[index], MemoryMarshal.AsBytes<uint>(texels), ImageTestHarness.WholeImageCopies(description, 0));
            views[index] = new DescriptorImageInfo
            {
                ImageView = images[index].GetOrCreateView(ImageViewDescription.Default with
                {
                    Format = Format.R32Uint,
                    Type = arrayView ? ImageViewType.Type2DArray : ImageViewType.Type2D,
                    LayerCount = description.Resources.Layers,
                }),
                ImageLayout = ImageLayout.General,
            };
        }
        var bound = request.Bindings.Descriptors
            .Where(binding => ImageDescriptorBinding.ResourceClass(binding.Kind) != ImageResourceClass.None)
            .ToDictionary(binding => binding.Kind, binding => binding.Resources.Select(index => views[index]).ToArray());
        harness.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            foreach (var image in images)
                image.Transition(AccessFlags.ShaderReadBit, null, command);
            runner.Dispatch([0x1000, 0], new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [result] },
                1, flattenedTable: snapshot.FlattenedResourceTable, boundImages: bound);
        });
        Assert.Equal(expected, BinaryPrimitives.ReadUInt32LittleEndian(runner.ReadBack(result, 0, sizeof(uint))));
        harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData("ImageAtomicOr", 0, 255)]
    [InlineData("ImageAtomicAdd", 251, 3)]
    public void ByteImageAtomicsSerializeReturningUpdatesToOneTexel(string opcode, byte start, byte expected)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var words = RegisterWords.Texture(FirstImageAddress << 8, GuestPixelFormat.Bits8UInt, 640, 360, GuestImageType.Color2D);
        var code = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        for (uint i = 0; i < words.Length; i++, pc += 8)
            code.Add(MoveScalar(pc, FirstImageRegister + i, words[i]));
        code.Add(MoveVector(pc, 1, 1)); pc += 8;
        code.Add(MoveVector(pc, 2, 0)); pc += 8;
        code.Add(Vop2(pc, "VLshlrevB32", 3, Operand(2), Gen5Operand.Vector(0))); pc += 8;
        code.Add(opcode == "ImageAtomicOr" ? Vop2(pc, "VLshlrevB32", 4, Gen5Operand.Vector(0), Operand(1))
            : MoveVector(pc, 4, 1)); pc += 8;
        var atomic = Image(pc, opcode, FirstImageRegister, vectorAddress: 1, dmask: 1);
        code.Add(atomic with { Control = ((Gen5ImageControl)atomic.Control!) with { Glc = true } }); pc += 8;
        code.Add(BufferAccess(pc, "BufferStoreDword", ResultRegister, vectorData: 4, offsetEnabled: true, vectorAddress: 3)); pc += 8;
        code.Add(EndProgram(pc));
        using var run = new Run(vulkan, Program([.. code]), UserData(), 8);
        var request = ImageRequestBuilders.Texture(run.Snapshot.Images[0], ImageRequestBuilders.ShapeOf(run.Resources.Info.Images[0])).Request;
        Assert.Equal(Format.R8Uint, request.View.Format);
        Assert.NotNull(run.Request.Bindings.Find(DescriptorBindingKind.ImageAtomicLocks));
        var target = run.Harness.CreateImage(request.Description);
        var copies = ImageTestHarness.WholeImageCopies(target.Description, 0);
        var bytes = Enumerable.Repeat((byte)0x59, (int)ImageTestHarness.WholeImageBytes(target.Description)).ToArray();
        bytes[1] = start;
        run.Harness.UploadImage(target, bytes, copies);
        var view = new DescriptorImageInfo { ImageView = target.GetOrCreateView(request.View), ImageLayout = ImageLayout.General };
        run.Dispatch(run.BindImages(new Dictionary<int, DescriptorImageInfo[]> { [0] = [view] }),
            cmd => target.Transition(AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit, null, cmd));
        bytes[1] = expected;
        Assert.Equal(bytes, run.Harness.ReadImage(target, copies, (ulong)bytes.Length));
        var returned = Enumerable.Range(0, 8).Select(run.ResultWord).ToArray();
        if (opcode == "ImageAtomicOr")
        {
            for (var lane = 0; lane < 8; lane++) Assert.Equal(0u, returned[lane] & (1u << lane));
            Assert.Equal(Enumerable.Range(0, 8), returned.Select(System.Numerics.BitOperations.PopCount).Order());
        }
        else
            Assert.Equal(Enumerable.Range(0, 8).Select(i => (uint)(byte)(start + i)).Order(), returned.Order());
        run.Harness.AssertNoValidationMessages();
    }

    // Thirty-two lanes work on texels (lane & 1, 0), lane L with the data L - 16, once per instruction. An idle MIN or MAX
    // is recognized by an atomic load when nothing else works on the image; the texels end as the atomics leave them either way.
    [Theory]
    [InlineData("ImageAtomicUmax", Format32Uint, 0u, 0xFFFF_FFFEu, 0xFFFF_FFFFu, true)]
    [InlineData("ImageAtomicUmax", Format32Uint, 0xFFFF_FFFFu, 0xFFFF_FFFFu, 0xFFFF_FFFFu, true)]
    [InlineData("ImageAtomicUmin", Format32Uint, 0xFFFF_FFFFu, 0u, 1u, true)]
    [InlineData("ImageAtomicSmax", Format32Sint, 0x8000_0000u, 14u, 15u, true)]
    [InlineData("ImageAtomicSmin", Format32Sint, 5u, 0xFFFF_FFF0u, 0xFFFF_FFF1u, true)]
    [InlineData("ImageAtomicAdd", Format32Uint, 100u, 84u, 100u, false)]
    [InlineData("ImageAtomicUmax:glc", Format32Uint, 0u, 0xFFFF_FFFEu, 0xFFFF_FFFFu, false)]
    [InlineData("ImageAtomicUmax:ImageAtomicAdd", Format32Uint, 0u, 0xFFFF_FFFEu, 0xFFFF_FFFFu, false)]
    public void ImageMinMaxAtomicsReadTheTexelFirst(string opcodes, uint format, uint start, uint even, uint odd, bool reads)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var parts = opcodes.Split(':');
        var code = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        code.AddRange(ImageWords(ref pc, FirstImageRegister, FirstImageAddress, format));
        code.Add(Vop2(pc, "VAndB32", 1, Operand(1), Gen5Operand.Vector(0))); pc += 8;
        code.Add(MoveVector(pc, 2, 0)); pc += 8;
        code.Add(Vop2(pc, "VAddU32", 4, Operand(0xFFFF_FFF0), Gen5Operand.Vector(0))); pc += 8;
        var atomic = Image(pc, parts[0], FirstImageRegister, vectorAddress: 1, dmask: 1);
        code.Add(atomic with { Control = ((Gen5ImageControl)atomic.Control!) with { Glc = parts.Length > 1 && parts[1] == "glc" } }); pc += 8;
        if (parts.Length > 1 && parts[1] != "glc")
        {
            code.Add(MoveVector(pc, 4, 0)); pc += 8;
            code.Add(Image(pc, parts[1], FirstImageRegister, vectorAddress: 1, dmask: 1)); pc += 8;
        }

        code.Add(EndProgram(pc));
        using var run = new Run(vulkan!, Program([.. code]), UserData(), 32);
        var emitted = SpirvOpcodes(run.Request);
        Assert.Equal(reads, emitted.Contains((ushort)SpirvOp.AtomicLoad));
        // An ordinary read would race with the atomics of the other lanes.
        Assert.DoesNotContain((ushort)SpirvOp.ImageRead, emitted);

        var signed = format == Format32Sint;
        var description = Describe(0, signed ? Format.R32Sint : Format.R32Uint, signed ? GuestPixelFormat.Bits32SInt : GuestPixelFormat.Bits32UInt, 4, 4, 1);
        // The view a texture request makes: an atomic image is declared R32ui, whatever the T# says.
        var request = ImageRequestBuilders.Texture(run.Snapshot.Images[0], ImageRequestBuilders.ShapeOf(run.Resources.Info.Images[0])).Request;
        Assert.Equal(Format.R32Uint, request.View.Format);
        var target = run.Harness.CreateImage(description);
        var copies = ImageTestHarness.WholeImageCopies(description, 0);
        var texels = Enumerable.Repeat(start, (int)(ImageTestHarness.WholeImageBytes(description) / 4)).ToArray();
        run.Harness.UploadImage(target, MemoryMarshal.AsBytes<uint>(texels), copies);
        var view = new DescriptorImageInfo
        {
            ImageView = target.GetOrCreateView(request.View),
            ImageLayout = ImageLayout.General,
        };
        run.Dispatch(run.BindImages(new Dictionary<int, DescriptorImageInfo[]> { [0] = [view] }), command =>
            target.Transition(AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit, null, command));
        texels[0] = even;
        texels[1] = odd;
        Assert.Equal(texels, MemoryMarshal.Cast<byte, uint>(run.Harness.ReadImage(target, copies, (ulong)texels.Length * 4)).ToArray());
        run.Harness.AssertNoValidationMessages();
    }

    // One T# read, stored or changed by another instruction is one image, also when the two uses are separate resources of
    // the program: another class (ImageLoad), another mip mode (ImageStoreMip) or an equal descriptor from other registers.
    [Theory]
    [InlineData("ImageAtomicUmax", "ImageLoad", false)]
    [InlineData("ImageStoreMip", "ImageAtomicUmax", false)]
    [InlineData("ImageAtomicUmax", "ImageAtomicAdd", true)]
    public void AMaxOfAnImageAnotherInstructionUsesIsAlwaysAnAtomic(string first, string second, bool copy)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var code = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        code.AddRange(ImageWords(ref pc, FirstImageRegister, FirstImageAddress, Format32Uint));
        code.AddRange(ImageWords(ref pc, SecondImageRegister, FirstImageAddress, Format32Uint));
        // The last word of the copy is a user data register that holds the same zero.
        code[^1] = MoveScalarRegister(code[^1].Pc, SecondImageRegister + 7, 40);
        for (uint register = 1; register < 5; register++, pc += 8) code.Add(MoveVector(pc, register, 0));
        code.Add(Image(pc, first, FirstImageRegister, vectorAddress: 1, dmask: 1)); pc += 8;
        code.Add(Image(pc, second, copy ? SecondImageRegister : FirstImageRegister, vectorAddress: 1, dmask: 1)); pc += 8;
        code.Add(EndProgram(pc));
        using var run = new Run(vulkan!, Program([.. code]), UserData(), 32);
        Assert.Equal(2, run.Resources.Info.Images.Count);
        Assert.DoesNotContain((ushort)SpirvOp.AtomicLoad, SpirvOpcodes(run.Request));
    }

    private static HashSet<ushort> SpirvOpcodes(ShaderCompileRequest request)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var opcodes = new HashSet<ushort>();
        for (var offset = 20; offset < shader.Spirv.Length; offset += (int)(BinaryPrimitives.ReadUInt32LittleEndian(shader.Spirv.AsSpan(offset)) >> 16) * 4)
        {
            opcodes.Add((ushort)BinaryPrimitives.ReadUInt32LittleEndian(shader.Spirv.AsSpan(offset)));
        }

        return opcodes;
    }

    [Theory]
    [InlineData(GuestPixelFormat.Bits32_32UInt, Format.R32G32Uint)]
    [InlineData(GuestPixelFormat.Bits32_32SInt, Format.R32G32Sint)]
    [InlineData(GuestPixelFormat.Bits32_32Float, Format.R32G32Sfloat)]
    public void ImageAtomicOnA64BitTexel_UpdatesBothDwordsOnTheDevice(GuestPixelFormat guestFormat, Format hostFormat)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan) || !vulkan!.SupportsImageInt64Atomics)
        {
            return;
        }

        using var run = new Run(vulkan, WideAtomicMaxProgram((uint)guestFormat), UserData(), 1, imageInt64Atomics: true);
        Assert.Equal(ImageNumericClass.Uint64, run.Resources.Info.Images[0].NumericClass);

        // The opcode compares the two dwords as a single unsigned value, regardless of the descriptor number type.
        var description = Describe(0, hostFormat, guestFormat, 4, 4, 1, bytesPerBlock: 8);
        var target = run.Harness.CreateImage(description);
        var copies = ImageTestHarness.WholeImageCopies(description, 0);
        var texelBytes = ImageTestHarness.WholeImageBytes(description);
        var texels = Enumerable.Repeat(0xAAAA_AAAAu, (int)(texelBytes / 4)).ToArray();
        texels[0] = 0;
        texels[1] = 3;
        run.Harness.UploadImage(target, MemoryMarshal.AsBytes<uint>(texels), copies);
        var wideView = new DescriptorImageInfo
        {
            ImageView = target.GetOrCreateView(ImageViewDescription.Default with { Format = Format.R64Uint, Usage = ImageUsageFlags.StorageBit }),
            ImageLayout = ImageLayout.General,
        };
        var views = new Dictionary<int, DescriptorImageInfo[]> { [0] = [wideView] };
        run.Dispatch(run.BindImages(views), command =>
            target.Transition(AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit, null, command));

        var result = MemoryMarshal.Cast<byte, uint>(run.Harness.ReadImage(target, copies, texelBytes)).ToArray();
        // The second atomic had the larger low dword but the smaller high dword, so it must not win.
        Assert.Equal(6u, result[0]);
        Assert.Equal(9u, result[1]);
        Assert.Equal(0xAAAA_AAAAu, result[2]);
        Assert.Equal(0xAAAA_AAAAu, result[3]);
        run.Harness.AssertNoValidationMessages();
        output.WriteLine($"Verified a 64-bit image atomic on {vulkan.DeviceName}; validation={vulkan.ValidationEnabled}.");
    }

    // An 8x8 image with four levels whose texel (x, y) of level L holds 100 L + 10 y + x. The gather returns the
    // texels (i, j+1), (i+1, j+1), (i+1, j) and (i, j) of the level the instruction names, addressed by the sampler.
    [Theory]
    [InlineData(0.5f, 0.5f, 0f, SamplerAddressMode.ClampToEdge, 43f, 44f, 34f, 33f)]
    [InlineData(0.5f, 0.5f, 1f, SamplerAddressMode.ClampToEdge, 121f, 122f, 112f, 111f)]
    [InlineData(0.3f, 0.7f, 1f, SamplerAddressMode.ClampToEdge, 130f, 131f, 121f, 120f)]
    [InlineData(0.5f, 0.5f, 2f, SamplerAddressMode.ClampToEdge, 210f, 211f, 201f, 200f)]
    [InlineData(0.5f, 0.5f, 3f, SamplerAddressMode.ClampToEdge, 300f, 300f, 300f, 300f)]
    [InlineData(0.5f, 0.5f, 1.4f, SamplerAddressMode.ClampToEdge, 121f, 122f, 112f, 111f)]
    [InlineData(0.5f, 0.5f, 1.6f, SamplerAddressMode.ClampToEdge, 210f, 211f, 201f, 200f)]
    [InlineData(0.5f, 0.5f, 9f, SamplerAddressMode.ClampToEdge, 300f, 300f, 300f, 300f)]
    [InlineData(0.5f, 0.5f, -2f, SamplerAddressMode.ClampToEdge, 43f, 44f, 34f, 33f)]
    [InlineData(0.99f, 0.99f, 1f, SamplerAddressMode.ClampToEdge, 133f, 133f, 133f, 133f)]
    [InlineData(0.99f, 0.99f, 1f, SamplerAddressMode.Repeat, 103f, 100f, 130f, 133f)]
    public void GatherWithALevelOfDetail_ReadsTheTexelsOfThatLevel(float u, float v, float lod, SamplerAddressMode addressMode,
        float lowerLeft, float lowerRight, float upperRight, float upperLeft)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan))
        {
            return;
        }

        using var run = new Run(vulkan, GatherAtLevelProgram(u, v, lod), UserData(), 1);
        var description = Describe(0, Format.R32Sfloat, GuestPixelFormat.Bits32Float, 8, 8, 4);
        var image = run.Harness.CreateImage(description);
        var texels = new List<float>();
        for (var level = 0; level < 4; level++)
        {
            var size = 8 >> level;
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    texels.Add(100 * level + 10 * y + x);
                }
            }
        }

        run.Harness.UploadImage(image, MemoryMarshal.AsBytes<float>(texels.ToArray()), ImageTestHarness.WholeImageCopies(description, 0));
        var sampler = run.Runner.CreateSampler(Filter.Nearest, addressMode, maxLod: 16);
        var views = new Dictionary<int, DescriptorImageInfo[]> { [run.ResourceAt(FirstImageAddress)] = [SampledView(image, levelCount: 4)] };
        run.Dispatch(run.BindImages(views, [sampler]), command =>
            image.Transition(AccessFlags.ShaderReadBit, null, command));

        float[] gathered = [.. Enumerable.Range(0, 4).Select(index => BitConverter.UInt32BitsToSingle(run.ResultWord(index)))];
        Assert.Equal([lowerLeft, lowerRight, upperRight, upperLeft], gathered);
        run.Harness.AssertNoValidationMessages();
        output.WriteLine($"Verified a gather at level {lod} on {vulkan.DeviceName}; validation={vulkan.ValidationEnabled}.");
    }

    [Fact]
    public void ConstantOffsetUsesTheMipSelectedByGradients()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var code = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        code.AddRange(ImageWords(ref pc, FirstImageRegister, FirstImageAddress, Format32Float, lastLevel: 1));
        code.AddRange(SamplerWords(ref pc, SamplerRegister));
        // Offset (+1,0), gradients selecting mip 1, then a point near its left edge.
        uint[] words = [1, 0x3F000000, 0, 0, 0x3F000000, 0x3D000000, 0x3D000000];
        for (uint i = 0; i < words.Length; i++, pc += 8)
            code.Add(MoveVector(pc, i, words[i]));
        code.Add(Image(pc, "ImageSampleDO", FirstImageRegister, SamplerRegister, dmask: 1)); pc += 8;
        code.Add(BufferAccess(pc, "BufferStoreDword", ResultRegister, vectorData: 4)); pc += 8;
        code.Add(EndProgram(pc));
        using var run = new Run(vulkan, Program([.. code]), UserData(), 1);
        var description = Describe(0, Format.R32Sfloat, GuestPixelFormat.Bits32Float, 4, 4, 2);
        var image = run.Harness.CreateImage(description);
        float[] texels = [.. new float[16], 20, 21, 22, 23];
        run.Harness.UploadImage(image, MemoryMarshal.AsBytes<float>(texels), ImageTestHarness.WholeImageCopies(description, 0));
        var sampler = run.Runner.CreateSampler(Filter.Nearest, maxLod: 1);
        var views = new Dictionary<int, DescriptorImageInfo[]> { [run.ResourceAt(FirstImageAddress)] = [SampledView(image, 2)] };
        run.Dispatch(run.BindImages(views, [sampler]), cmd => image.Transition(AccessFlags.ShaderReadBit, null, cmd));
        Assert.Equal(21f, BitConverter.UInt32BitsToSingle(run.ResultWord(0)));
        run.Harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData("ImageSampleDCl", true)]
    [InlineData("ImageSampleCl", false)]
    public void MinimumLodSelectsTheRequestedMip(string opcode, bool derivatives)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var code = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        code.AddRange(ImageWords(ref pc, FirstImageRegister, FirstImageAddress, Format32Float, lastLevel: 1));
        code.AddRange(SamplerWords(ref pc, SamplerRegister));
        // Zero gradients select level zero, while the guest requests a minimum level of one.
        uint[] words = derivatives ? [0, 0, 0, 0, 0, 0, 0x3F800000] : [0, 0, 0x3F800000];
        for (uint i = 0; i < words.Length; i++, pc += 8)
            code.Add(MoveVector(pc, i, words[i]));
        code.Add(Image(pc, opcode, FirstImageRegister, SamplerRegister, dmask: 1)); pc += 8;
        code.Add(BufferAccess(pc, "BufferStoreDword", ResultRegister, vectorData: 4)); pc += 8;
        code.Add(EndProgram(pc));
        using var run = new Run(vulkan, Program([.. code]), UserData(), 1);
        var description = Describe(0, Format.R32Sfloat, GuestPixelFormat.Bits32Float, 4, 4, 2);
        var image = run.Harness.CreateImage(description);
        float[] texels = [.. new float[16], 20, 21, 22, 23];
        run.Harness.UploadImage(image, MemoryMarshal.AsBytes<float>(texels), ImageTestHarness.WholeImageCopies(description, 0));
        var sampler = run.Runner.CreateSampler(Filter.Nearest, maxLod: 1);
        var views = new Dictionary<int, DescriptorImageInfo[]> { [run.ResourceAt(FirstImageAddress)] = [SampledView(image, 2)] };
        run.Dispatch(run.BindImages(views, [sampler]), cmd => image.Transition(AccessFlags.ShaderReadBit, null, cmd));
        Assert.Equal(20f, BitConverter.UInt32BitsToSingle(run.ResultWord(0)));
        run.Harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(GuestImageType.Color1D, 0u, true, true, false)]
    [InlineData(GuestImageType.Color3D, 2u, true, true, false)]
    [InlineData(GuestImageType.Color3D, 2u, false, true, false)]
    [InlineData(GuestImageType.Color3D, 2u, true, false, false)]
    [InlineData(GuestImageType.Color2D, 1u, true, false, true)]
    public void A16SampleKeepsBiasAndEachGradientVectorInItsOwnRegisters(GuestImageType type, uint dimension,
        bool a16, bool g16, bool bias)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var volume = type == GuestImageType.Color3D;
        var height = type == GuestImageType.Color1D ? 1u : 8u;
        var words = RegisterWords.Texture(FirstImageAddress << 8, GuestPixelFormat.Bits32Float, 8, height, type,
            lastLevel: 2, maxMip: 2, layers: volume ? 8u : 1u);
        var code = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        for (uint i = 0; i < words.Length; i++, pc += 8)
            code.Add(MoveScalar(pc, FirstImageRegister + i, words[i]));
        code.AddRange(SamplerWords(ref pc, SamplerRegister));
        static uint Pair(float lo, float hi) => BitConverter.HalfToUInt16Bits((Half)lo) |
            ((uint)BitConverter.HalfToUInt16Bits((Half)hi) << 16);
        // Only the vertical screen derivative of x contributes to the footprint. Unused halfwords contain poison.
        var addresses = new List<uint>();
        if (bias)
            addresses.Add(Pair(0, 64));
        else if (g16)
            addresses.AddRange(volume ? [0, Pair(0, 64), Pair(0.25f, 0), Pair(0, 64)] : [Pair(0, 64), Pair(0.25f, 64)]);
        else
            addresses.AddRange([0, 0, 0, BitConverter.SingleToUInt32Bits(0.25f), 0, 0]);

        if (a16)
        {
            addresses.Add(Pair(0.75f, type == GuestImageType.Color1D ? 64 : 0.25f));
            if (volume) addresses.Add(Pair(0.25f, 64));
        }
        else
            addresses.AddRange(new[] { 0.75f, 0.25f, 0.25f }.Select(BitConverter.SingleToUInt32Bits));
        for (var i = 0; i < addresses.Count; i++, pc += 8)
            code.Add(MoveVector(pc, (uint)i, addresses[i]));
        var opcode = bias ? 0x25u : g16 ? 0xA2u : 0x22u;
        var word = 0xF0000100u | (opcode & 0x7F) << 18 | (opcode >> 7) | dimension << 3;
        var extra = FirstImageRegister / 4 << 16 | SamplerRegister / 4 << 21 | 4u << 8 | (a16 ? 1u << 30 : 0);
        var decoded = SharpEmu.ShaderCompiler.Tests.DecodeHarness.Decode(word, extra, 0xBF810000).Instructions[0];
        code.Add(decoded with { Pc = pc }); pc += 8;
        code.Add(BufferAccess(pc, "BufferStoreDword", ResultRegister, vectorData: 4)); pc += 8;
        code.Add(EndProgram(pc));
        using var run = new Run(vulkan, Program([.. code]), UserData(), 1);
        var request = ImageRequestBuilders.Texture(words, ImageRequestBuilders.ShapeOf(run.Resources.Info.Images[0])).Request;
        var image = run.Harness.CreateImage(request.Description);
        var copies = ImageTestHarness.WholeImageCopies(image.Description, 0);
        var texels = new float[ImageTestHarness.WholeImageBytes(image.Description) / 4];
        foreach (var copy in copies)
        {
            var at = (int)(copy.BufferOffset / 4);
            for (uint z = 0; z < copy.ImageExtent.Depth; z++)
                for (uint y = 0; y < copy.ImageExtent.Height; y++)
                    for (uint x = 0; x < copy.ImageExtent.Width; x++)
                        texels[at++] = 1000 * copy.ImageSubresource.MipLevel + 100 * ((uint)copy.ImageOffset.Z + z) + 10 * y + x;
        }
        run.Harness.UploadImage(image, MemoryMarshal.AsBytes<float>(texels), copies);
        var views = new Dictionary<int, DescriptorImageInfo[]> { [run.ResourceAt(FirstImageAddress)] =
            [new() { ImageView = image.GetOrCreateView(request.View), ImageLayout = ImageLayout.General }] };
        run.Dispatch(run.BindImages(views, [run.Runner.CreateSampler(Filter.Nearest, maxLod: 2)]),
            cmd => image.Transition(AccessFlags.ShaderReadBit, null, cmd));
        Assert.Equal(bias ? 26f : volume ? 1113f : 1003f, BitConverter.UInt32BitsToSingle(run.ResultWord(0)));
        run.Harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public void A16BiasedComparisonGatherReadsTheReferenceCoordinatesAndMinimumLevel(int bias, int minimum)
    {
        var vk = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vk)) return;
        var registers = UserData();
        RegisterWords.Texture(FirstImageAddress << 8, GuestPixelFormat.Bits32Float, 4, 4, lastLevel: 1, maxMip: 1)
            .CopyTo(registers, FirstImageRegister);
        registers[SamplerRegister] = 1u << 12; // reference less than depth
        var program = Program(MoveVector(0, 0, 0xFFFF0000u | BitConverter.HalfToUInt16Bits((Half)bias)),
            MoveVector(8, 1, 0x3F000000), MoveVector(16, 2, 0x38003800), MoveVector(24, 3, BitConverter.HalfToUInt16Bits((Half)minimum)),
            SharpEmu.ShaderCompiler.Tests.DecodeHarness.Decode(0xF1380108u,
                FirstImageRegister / 4 << 16 | SamplerRegister / 4 << 21 | 4u << 8 | 1u << 30, 0xBF810000).Instructions[0] with { Pc = 32 },
            BufferAccess(40, "BufferStoreDwordx4", ResultRegister, vectorData: 4, dwords: 4), EndProgram(48));
        using var run = new Run(vk, program, registers, 1);
        var description = Describe(0, Format.D32Sfloat, GuestPixelFormat.Bits32Float, 4, 4, 2);
        var depth = run.Harness.CreateImage(description);
        var texels = new float[20];
        texels[17] = texels[18] = 1f;
        run.Harness.UploadImage(depth, MemoryMarshal.AsBytes<float>(texels), ImageTestHarness.WholeImageCopies(description, 0));
        var depthView = new DescriptorImageInfo { ImageView = depth.GetOrCreateView(ImageViewDescription.Default with
            { Format = Format.D32Sfloat, Aspect = ImageAspectFlags.DepthBit, Usage = ImageUsageFlags.SampledBit, LevelCount = 2 }), ImageLayout = ImageLayout.General };
        var views = Enumerable.Range(0, run.Resources.Info.Images.Count).ToDictionary(i => i, _ => new[] { depthView });
        var samplers = run.Resources.Info.Samplers.Select(s => run.Runner.CreateSampler(Filter.Nearest,
            compare: s.DepthCompare ? CompareOp.Less : null)).ToArray();
        run.Dispatch(run.BindImages(views, samplers), cmd => depth.Transition(AccessFlags.ShaderReadBit, null, cmd));
        Assert.Equal(new[] { 1f, 0f, 1f, 0f }, Enumerable.Range(0, 4).Select(i => BitConverter.UInt32BitsToSingle(run.ResultWord(i))));
        run.Harness.AssertNoValidationMessages();
    }

    [Fact]
    public void CubeGradientsAndMinimumLevelsSelectTheRequestedFootprint()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var cases = new (string Opcode, float Footprint, float Lod, uint Expected)[]
        {
            ("ImageSampleD", 1, 0, 0), ("ImageSampleD", 2, 0, 1), ("ImageSampleD", 16, 0, 4),
            ("ImageSampleD", 0.000001f, 0, 0), ("ImageSampleD", 0, 0, 0),
            ("ImageSampleDCl", 1, 3, 3), ("ImageSampleDCl", 16, 2, 4), ("ImageSampleDCl", 0, 2, 2),
            ("ImageSampleL", 0, 2, 2), ("ImageSampleLz", 0, 0, 0),
        };
        var words = RegisterWords.Texture(FirstImageAddress << 8, GuestPixelFormat.Bits32Float, 64, 64, GuestImageType.Cube,
            lastLevel: 6, maxMip: 6, layers: 6);
        var samples = new List<(string, float[])>();
        foreach (var (opcode, footprint, level, _) in cases)
        {
            var args = new List<float>();
            if (opcode is "ImageSampleD" or "ImageSampleDCl")
                args.AddRange([footprint / 64, 0, 0, footprint / 64]);
            args.AddRange([1.5f, 1.5f, 0]); // center of the first cube face
            if (opcode is "ImageSampleDCl" or "ImageSampleL") args.Add(level);
            samples.Add((opcode, [.. args]));
        }
        Assert.Equal(cases.Select(sample => (float)sample.Expected), SampleCube(vulkan, words, samples, Filter.Nearest, texel => texel.MipLevel));
    }

    // With one texel per face, a point on an edge is the mean of the two faces that meet there, whatever the address mode.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CubeSamplesFilterAcrossTheEdgesOfAFace(bool compare)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        // The faces beyond the edges s = 1, s = 2, t = 1 and t = 2 of each face.
        int[][] beyond = [[4, 5, 2, 3], [5, 4, 2, 3], [1, 0, 5, 4], [1, 0, 4, 5], [1, 0, 2, 3], [0, 1, 2, 3]];
        (float S, float T)[] edges = [(1, 1.5f), (2, 1.5f), (1.5f, 1), (1.5f, 2), (1.5f, 1.5f)];
        var points = Enumerable.Range(0, 6).SelectMany(face => edges.Select((edge, i) => (Face: face, Edge: edge, Other: i < 4 ? beyond[face][i] : face))).ToArray();
        // The second cube of an array behind layer two and before a layer too many. The address counts eight layers to a cube.
        var words = RegisterWords.Texture(FirstImageAddress << 8, GuestPixelFormat.Bits32Float, 1, 1, GuestImageType.Cube, layers: 15, baseArray: 2);
        var samples = points.Select(point => compare
            ? ("ImageSampleCLz", new float[] { 10.5f / 16, point.Edge.S, point.Edge.T, 8 + point.Face })
            : ("ImageSampleLz", new float[] { point.Edge.S, point.Edge.T, 8 + point.Face }));
        float Expected(int face) => compare ? face > 2 ? 1 : 0 : (8 + face) / 16f;
        Assert.Equal(points.Select(point => (Expected(point.Face) + Expected(point.Other)) / 2),
            SampleCube(vulkan, words, [.. samples], Filter.Linear, texel => texel.BaseArrayLayer / 16f));
    }

    // The first channel of every sample of one cube descriptor, whose texels hold a number per level and layer.
    private static IEnumerable<float> SampleCube(HeadlessVulkan vulkan, uint[] words, List<(string Opcode, float[] Address)> samples, Filter filter,
        Func<ImageSubresourceLayers, float> texel)
    {
        var code = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        for (uint i = 0; i < 8; i++, pc += 8)
            code.Add(MoveScalar(pc, FirstImageRegister + i, words[i]));
        code.AddRange(SamplerWords(ref pc, SamplerRegister));
        for (var i = 0; i < samples.Count; i++)
        {
            var (opcode, args) = samples[i];
            for (var j = 0; j < args.Length; j++, pc += 8)
                code.Add(MoveVector(pc, (uint)j, BitConverter.SingleToUInt32Bits(args[j])));
            code.Add(Image(pc, opcode, FirstImageRegister, SamplerRegister, dimension: 3, dmask: 1)); pc += 8;
            code.Add(BufferAccess(pc, "BufferStoreDword", ResultRegister, i * 4, vectorData: 4)); pc += 8;
        }
        code.Add(EndProgram(pc));
        using var run = new Run(vulkan, Program([.. code]), UserData(), 1);
        var request = ImageRequestBuilders.Texture(words, ImageRequestBuilders.ShapeOf(run.Resources.Info.Images[0])).Request;
        var image = run.Harness.CreateImage(request.Description);
        var copies = ImageTestHarness.WholeImageCopies(image.Description, 0);
        var texels = new float[ImageTestHarness.WholeImageBytes(image.Description) / 4];
        foreach (var copy in copies)
            Array.Fill(texels, texel(copy.ImageSubresource), (int)copy.BufferOffset / 4,
                (int)(copy.ImageExtent.Width * copy.ImageExtent.Height));
        run.Harness.UploadImage(image, MemoryMarshal.AsBytes<float>(texels), copies);
        var views = new Dictionary<int, DescriptorImageInfo[]> { [run.ResourceAt(FirstImageAddress)] =
            [new() { ImageView = image.GetOrCreateView(request.View), ImageLayout = ImageLayout.General }] };
        CompareOp? compare = run.Resources.Info.Samplers[0].DepthCompare ? CompareOp.Less : null;
        run.Dispatch(run.BindImages(views, [run.Runner.CreateSampler(filter, SamplerAddressMode.Repeat, maxLod: 6, compare)]),
            cmd => image.Transition(AccessFlags.ShaderReadBit, null, cmd));
        Assert.Equal((words[3] >> 16 & 15) + 1, image.Description.Resources.Levels);
        run.Harness.AssertNoValidationMessages();
        return samples.Select((_, i) => BitConverter.UInt32BitsToSingle(run.ResultWord(i))).ToArray();
    }

    // Lane n samples n steps to the right, so the second lane is one step away from the first and the third is two: a quad
    // twice as wide as the step. Each level holds its own number.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ComputeSamplesTakeTheirLevelFromFourNeighbouringLanes(bool quads)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan) || (quads && !vulkan.ComputeSubgroupQuad)) return;
        var cases = new (string Opcode, float Texels, uint Expected)[]
            { ("ImageSample", 0.5f, 0), ("ImageSample", 2, 2), ("ImageSampleB", 2, 3), ("ImageSampleLz", 2, 0) };
        var words = RegisterWords.Texture(FirstImageAddress << 8, GuestPixelFormat.Bits32Float, 64, 64, lastLevel: 6, maxMip: 6);
        var code = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        void Add(Func<uint, Gen5ShaderInstruction> instruction)
        {
            code.Add(instruction(pc));
            pc += 8;
        }

        for (uint i = 0; i < 8; i++) Add(at => MoveScalar(at, FirstImageRegister + i, words[i]));
        code.AddRange(SamplerWords(ref pc, SamplerRegister));
        Add(at => Vop2(at, "VMulU32U24", 8, Operand(16), Gen5Operand.Vector(0)));
        Add(at => Vop1(at, "VCvtF32U32", 9, Gen5Operand.Vector(0)));
        for (var i = 0; i < cases.Length; i++)
        {
            var (opcode, texels, _) = cases[i];
            var x = opcode == "ImageSampleB" ? 11u : 10u;
            Add(at => MoveVector(at, 10, BitConverter.SingleToUInt32Bits(1))); // the bias, or replaced by x
            Add(at => Vop2(at, "VMulF32", x, Operand(BitConverter.SingleToUInt32Bits(texels / 64)), Gen5Operand.Vector(9)));
            Add(at => MoveVector(at, x + 1, 0));
            Add(at => Image(at, opcode, FirstImageRegister, SamplerRegister, dmask: 1, vectorAddress: 10));
            Add(at => BufferAccess(at, "BufferStoreDword", ResultRegister, i * 4, offsetEnabled: true, vectorAddress: 8));
        }

        code.Add(EndProgram(pc));
        using var run = new Run(vulkan, Program([.. code]), UserData(), 4, computeQuad: quads);
        var request = ImageRequestBuilders.Texture(words, ImageRequestBuilders.ShapeOf(run.Resources.Info.Images[0])).Request;
        var image = run.Harness.CreateImage(request.Description);
        var copies = ImageTestHarness.WholeImageCopies(image.Description, 0);
        var texelsByLevel = new float[ImageTestHarness.WholeImageBytes(image.Description) / 4];
        foreach (var copy in copies)
            Array.Fill(texelsByLevel, (float)copy.ImageSubresource.MipLevel, (int)copy.BufferOffset / 4,
                (int)(copy.ImageExtent.Width * copy.ImageExtent.Height));
        run.Harness.UploadImage(image, MemoryMarshal.AsBytes<float>(texelsByLevel), copies);
        var views = new Dictionary<int, DescriptorImageInfo[]> { [run.ResourceAt(FirstImageAddress)] =
            [new() { ImageView = image.GetOrCreateView(request.View), ImageLayout = ImageLayout.General }] };
        run.Dispatch(run.BindImages(views, [run.Runner.CreateSampler(Filter.Nearest, maxLod: 6)]),
            cmd => image.Transition(AccessFlags.ShaderReadBit, null, cmd));
        for (var word = 0; word < 16; word++)
            Assert.Equal(quads ? (float)cases[word % 4].Expected : 0, BitConverter.UInt32BitsToSingle(run.ResultWord(word)));
        run.Harness.AssertNoValidationMessages();
    }

    [Fact]
    public void DynamicMipStorageImage_WritesEachMipThroughItsOwnDescriptor()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan))
        {
            return;
        }

        using var run = new Run(vulkan, StoreLaneIntoMipProgram(), UserData(), 2);
        var image = run.Resources.Info.Images[0];
        Assert.Equal(ImageMipMode.DynamicStorage, image.MipMode);
        Assert.Equal(2u, image.MipCount);
        var storageClass = ImageDescriptorBinding.ForImage(image)!.Value;
        Assert.Equal(2, run.Request.Bindings.Find(storageClass)!.Resources.Count);

        var description = Describe(0, Format.R32Uint, GuestPixelFormat.Bits32UInt, 2, 2, 2);
        var target = run.Harness.CreateImage(description);
        var copies = ImageTestHarness.WholeImageCopies(description, 0);
        var texelCount = (int)(ImageTestHarness.WholeImageBytes(description) / 4);
        var sentinel = Enumerable.Repeat(0xFFFF_FFFFu, texelCount).ToArray();
        run.Harness.UploadImage(target, MemoryMarshal.AsBytes<uint>(sentinel), copies);
        var views = new Dictionary<int, DescriptorImageInfo[]> { [0] = [StorageView(target, 0), StorageView(target, 1)] };
        run.Dispatch(run.BindImages(views), command => target.Transition(AccessFlags.ShaderWriteBit, null, command));

        var texels = MemoryMarshal.Cast<byte, uint>(run.Harness.ReadImage(target, copies, (ulong)texelCount * 4)).ToArray();
        Assert.Equal(0u, texels[0]);
        Assert.Equal(sentinel[1], texels[1]);
        Assert.Equal(sentinel[2], texels[2]);
        Assert.Equal(sentinel[3], texels[3]);
        Assert.Equal(1u, texels[4]);
        run.Harness.AssertNoValidationMessages();
        output.WriteLine($"Verified per-mip storage descriptors on {vulkan.DeviceName}; validation={vulkan.ValidationEnabled}.");
    }
}
