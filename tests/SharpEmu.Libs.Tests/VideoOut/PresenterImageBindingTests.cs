// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using System.Buffers.Binary;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.HLE.Host;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using ImageResourceClass = SharpEmu.Libs.Gpu.Rendering.ImageResourceClass;
using PlanImageResourceClass = SharpEmu.ShaderCompiler.Resources.ImageResourceClass;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using TestProgram = SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

// The presenter's image bindings over the store: discovery, acquisition, layouts, per-draw passes and shutdown.
[Collection(SchedulingStateCollection.Name)]
public sealed class PresenterImageBindingTests : IClassFixture<HeadlessVulkanFixture>
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static int RefindStaleBindings(bool[] stale, Action<int, bool> findAgain) =>
        (int)RecordingHostType.GetMethod("RefindStaleBindings", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [stale.Length, (Func<int, bool>)(index => stale[index]), findAgain])!;

    // Two bindings over the same memory whose images replace each other whenever one is found
    // again: one of them ends as a null image instead of a fatal.
    [Fact]
    public void StaleBindings_ThatKeepReplacingEachOther_EndWithANullImage()
    {
        var stale = new[] { true, true };
        var asNull = new bool[2];
        var nulled = RefindStaleBindings(stale, (index, toNull) =>
        {
            stale[index] = false;
            asNull[index] |= toNull;
            if (!toNull)
            {
                stale[1 - index] = true;
            }
        });

        Assert.Equal(1, nulled);
        Assert.Equal([true, false], asNull);
        Assert.Equal([false, false], stale);
    }

    // A binding replaced once by a later one is found again without a null image.
    [Fact]
    public void StaleBindings_ReplacedOnce_AreFoundAgain()
    {
        var stale = new[] { true, false };
        var replaced = false;
        var nulled = RefindStaleBindings(stale, (index, toNull) =>
        {
            Assert.False(toNull);
            stale[index] = false;
            if (index == 0 && !replaced)
            {
                replaced = true;
                stale[1] = true;
            }
        });

        Assert.Equal(0, nulled);
        Assert.Equal([false, false], stale);
    }
    private static readonly Type PresenterType = typeof(VulkanVideoPresenter).GetNestedType("Presenter", BindingFlags.NonPublic)!;
    private static readonly Type RecordingHostType = typeof(VulkanVideoPresenter).GetNestedType("RecordingHost", BindingFlags.NonPublic)!;
    private static readonly Type ColorAttachmentType = typeof(VulkanVideoPresenter).GetNestedType("ColorAttachment", BindingFlags.NonPublic)!;
    private static readonly Type TextureResourceType = typeof(VulkanVideoPresenter).GetNestedType("TextureResource", BindingFlags.NonPublic)!;
    private static readonly ShaderImageShape Sampled2D = new(false, false, false, false, TextureNumericClass.Float);

    private readonly HeadlessVulkan? _vulkan;

    public PresenterImageBindingTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    [Fact]
    public void PreparedSampledViewSurvivesSubmissionUntilItsDispatchCompletes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var source = harness.MapBacked(0x10000, ReadWrite);
        var destination = harness.MapBacked(0x10000, ReadWrite);
        const uint texel = 0x3F400000;
        harness.Write(source, BitConverter.GetBytes(texel));
        uint[] words = [.. RegisterWords.Texture(source, GuestPixelFormat.Bits32Float, 8, 8),
            (uint)destination, (uint)(destination >> 32), 4, 0];
        var code = TestProgram.Program(TestProgram.MoveVector(0, 0, 0), TestProgram.MoveVector(8, 1, 0),
            TestProgram.Image(16, "ImageLoad", 0, dmask: 1), TestProgram.BufferAccess(24, "BufferStoreDword", 8),
            TestProgram.EndProgram(32));
        var plan = TestProgram.Extract(code, userDataCount: (uint)words.Length);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, TestProgram.Inputs(words), ref snapshot, ref specialization));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        Assert.Equal(PlanImageResourceClass.Sampled, Assert.Single(resources.Info.Images).ResourceClass);
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(code, 0, (uint)words.Length), false, false, false);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(new ShaderCompileRequest(plan, resources, layout),
            out var shader, out var error), error);

        var image = presenter.Run(() =>
        {
            var host = (IShaderPipelineHost)presenter.Instance;
            var program = new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Compute, UserDataCount = (uint)words.Length,
                Images = [new ImageResourceInfo(ImageResourceClass.Sampled, false)], Resources = resources, Bindings = layout,
            };
            var stage = new ShaderStageResources(program, snapshot);
            var module = host.CreateShaderModule(new VulkanCompiledGuestShader(shader.Spirv), ShaderStage.Compute, 0, 1);
            var pipeline = host.CreateComputePipeline(new ComputePipelineDescription
            {
                Stage = program, Program = new(1, module),
                Input = new ComputeInputInfo { ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1, Stage = stage },
            });
            using var preparation = presenter.RenderHost.BeginPreparation();
            var prepared = presenter.RenderHost.PrepareBindings(stage);
            presenter.RenderHost.BindResources(prepared);
            var texture = Assert.Single(((Array)prepared.GetType().GetProperty("Textures")!.GetValue(prepared)!).Cast<object>());
            var selected = (CachedImage)GetFieldValue(texture, "CachedImage");
            Assert.NotEqual(0UL, ((ImageView)GetFieldValue(texture, "View")).Handle);
            ((IGuestImageStore)harness.Images).Unregister(source, 0x10000);
            // A wait during preparation can finish the unregistration tick before the dispatch is recorded.
            harness.Scheduler.Finish();
            Assert.False(selected.Registered);
            Assert.True(selected.Backing.Exists, "The sampled view's owner was destroyed before descriptor commit.");
            presenter.RenderHost.CommitBindings(PipelineBindPoint.Compute, pipeline, [prepared]);
            presenter.RenderHost.BindPipeline(PipelineBindPoint.Compute, pipeline);
            presenter.RenderHost.Dispatch(1, 1, 1);
            presenter.RenderHost.ShaderAccessBarrier();
            return selected;
        });
        harness.Finish();
        Assert.False(image.Backing.Exists);
        var output = presenter.Run(() => harness.Cache.GetBuffer(harness.Cache.FindBuffer(destination, 4)));
        Assert.Equal(texel, BitConverter.ToUInt32(harness.ReadBack(output, output.Offset(destination), 4)));
        harness.Shutdown();
    }

    [Fact]
    public void GnmPreparedTextureRefreshesTheSameBackingAfterCpuAndGpuWrites()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var source = harness.MapBacked(0x4000, ReadWrite);
        var backing = harness.MapBacked(0x4000, ReadWrite);
        harness.Write(source, Bytes(Enumerable.Repeat(0x3F800000u, 64).ToArray()));
        var frontend = new GcnShaderFrontend(harness.Memory, size =>
        {
            Assert.Equal(0x4000UL, size);
            return backing;
        });
        uint[] raw = [(uint)(source >> 8), (4u << 20) | (7u << 26), 7u | (7u << 14),
            (9u << 28) | (13u << 20) | 0xFAC, 7u << 13, 0, 0, 0];
        var words = presenter.Run(() => frontend.NormalizeImageForResolution(raw, ShaderStage.Pixel, 456, "test-prepared", true));
        var image = new ImageResource { ResourceClass = PlanImageResourceClass.Sampled, NumericClass = ImageNumericClass.Float,
            Dimension = ImageDimension.Dim2D, Read = true };
        var info = new ShaderResourceInfo { Images = [image] };
        var program = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Pixel,
            Frontend = frontend,
            Images = [new ImageResourceInfo(ImageResourceClass.Sampled, false)],
            Resources = new SpecializedResourceInfo { Info = info },
            Bindings = BindingLayout.Allocate(info, [], false, false, false),
        };
        var stage = new ShaderStageResources(program, new ResourceSnapshot { Images = [words] });
        CachedImage Bind() => presenter.Run(() =>
        {
            presenter.RenderHost.ResetBindings();
            using var preparation = presenter.RenderHost.BeginPreparation();
            var bindings = presenter.RenderHost.PrepareBindings(stage);
            presenter.RenderHost.BindResources(bindings);
            var textures = (Array)bindings.GetType().GetProperty("Textures")!.GetValue(bindings)!;
            return (CachedImage)GetFieldValue(textures.GetValue(0)!, "CachedImage");
        });
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var first = Bind();
            presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
            harness.Finish();
            Assert.Equal(0x3F800000u, BinaryPrimitives.ReadUInt32LittleEndian(harness.ReadImageBytes(first)));
            Assert.True(harness.Gpu.TryResolveFault(FaultKind.Write, source));
            harness.Write(source, Bytes(Enumerable.Repeat(0x40000000u, 64).ToArray()));
            typeof(GcnShaderFrontend).Assembly.GetType("SharpEmu.GnmMode.Shaders.GcnSampledImageDetiler")!
                .GetMethod("AdvanceEpoch", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
            var updated = Bind();
            presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
            harness.Finish();
            Assert.Equal(first.Description.Data.Address, updated.Description.Data.Address);
            Assert.Equal(0x40000000u, BinaryPrimitives.ReadUInt32LittleEndian(harness.ReadImageBytes(updated)));
            presenter.Run(() =>
            {
                _ = harness.Cache.ObtainBuffer(source, 256, isWritten: true);
                harness.Cache.FillBuffer(source, 256, 0x40400000, isGds: false);
                Assert.True(harness.Cache.HasGpuDirtyBytes(source, 256));
            });
            var second = Bind();
            presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
            harness.Finish();
            Assert.Equal(first.Description.Data.Address, second.Description.Data.Address);
            Assert.Equal(0x40400000u, BinaryPrimitives.ReadUInt32LittleEndian(harness.ReadImageBytes(second)));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }
        harness.Shutdown();
    }

    [Fact]
    public void SamplerClassesFollowCurrentViewsAndClearPreviousResults()
    {
        var info = new ShaderResourceInfo
        {
            Images = Enumerable.Range(0, 3).Select(_ => new ImageResource()).ToList(),
            Samplers = Enumerable.Range(0, 5).Select(_ => new SamplerResource()).ToList(),
            SampledPairs =
            [
                new() { Sampler = 0, Image = 0 },
                new() { Sampler = 0, Image = 0 },
                new() { Sampler = 1, Image = 0 },
                new() { Sampler = 1, Image = 1 },
                new() { Sampler = 2, Image = 2 },
                new() { Sampler = 3, Image = 99 },
                new() { Sampler = 99, Image = 0 },
            ],
        };
        var images = Array.CreateInstance(TextureResourceType, 3);
        for (var index = 0; index < 3; index++)
        {
            var texture = Activator.CreateInstance(TextureResourceType, true)!;
            SetRequest(texture,
                new ImageRequest { View = default(ImageViewDescription) with { Format = index == 1 ? Format.R32Sfloat : Format.R32Uint } });
            TextureResourceType.GetField("IsHostMovie")!.SetValue(texture, index == 2);
            images.SetValue(texture, index);
        }
        var classes = new byte[5];
        var method = RecordingHostType.GetMethod("ClassifySamplerViews", BindingFlags.Static | BindingFlags.NonPublic)!;
        Func<Format, bool> allFilterable = _ => true;
        method.Invoke(null, [info, images, classes, allFilterable]);
        Assert.Equal(new byte[] { 1 | 16, 3 | 16, 0, 0, 0 }, classes);
        // A paired view whose format cannot be min/max filtered marks its sampler (bit 4).
        Func<Format, bool> floatOnly = format => format == Format.R32Sfloat;
        method.Invoke(null, [info, images, classes, floatOnly]);
        Assert.Equal(new byte[] { 1 | 4 | 16, 3 | 4 | 16, 0, 0, 0 }, classes);
        SetRequest(images.GetValue(0)!,
            new ImageRequest { View = default(ImageViewDescription) with { Format = Format.R32Sfloat } });
        method.Invoke(null, [info, images, classes, floatOnly]);
        Assert.Equal(new byte[] { 2 | 16, 2 | 16, 0, 0, 0 }, classes);
        info.SampledPairs.Clear();
        method.Invoke(null, [info, images, classes, allFilterable]);
        Assert.All(classes, value => Assert.Equal(0, value));
    }

    [Theory]
    [InlineData(GuestPixelFormat.Bits16UNorm, Format.D16Unorm)]
    [InlineData(GuestPixelFormat.Bits32Float, Format.D32Sfloat)]
    public void ComparisonBinding_CreatesDepthImageWithoutAnAttachment(GuestPixelFormat guestFormat, Format hostFormat)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var sample = guestFormat == GuestPixelFormat.Bits16UNorm
            ? BitConverter.GetBytes((ushort)0x4000)
            : BitConverter.GetBytes(0.25f);
        var guestBytes = new byte[0x10000];
        for (var offset = 0; offset < guestBytes.Length; offset += sample.Length)
            sample.CopyTo(guestBytes, offset);
        harness.Write(address, guestBytes);
        CachedImage sampledImage = null!;
        presenter.Run(() =>
        {
            var resource = new ImageResource
            {
                ResourceClass = PlanImageResourceClass.Sampled,
                NumericClass = ImageNumericClass.Float,
                Dimension = ImageDimension.Dim2D,
                Read = true,
                DepthCompare = true,
            };
            var words = RegisterWords.Texture(address, guestFormat, 48, 24);
            words[3] = (words[3] & ~0xFFFu) | ViewFormatRules.PackDestinationSelect(4, 0, 0, 1);
            var binding = presenter.InvokeMethod("ResolveImageBinding", resource, words, new ShaderProgramInfo(), 0, Array.Empty<uint[]>())!;
            var identifier = (ResourceSlotIdentifier)GetFieldValue(binding, "ImageIdentifier");
            var request = RequestOf(binding);
            var image = harness.Images.GetImage(identifier);
            sampledImage = image;
            var view = harness.Images.AcquireTextureView(identifier, request);
            Assert.Equal(hostFormat, image.Backing.Format);
            Assert.True(image.Description.IsDepth);
            Assert.NotEqual(0UL, view.Handle);
            Assert.Contains(image.Views, candidate => candidate.Description.Aspect == ImageAspectFlags.DepthBit);
            presenter.RenderHost.ResetBindings();
        });
        var uploaded = harness.ReadImageBytes(sampledImage, ImageAspectFlags.DepthBit);
        Assert.Equal(sample, uploaded.AsSpan(0, sample.Length).ToArray());
        harness.Shutdown();
    }

    [Fact]
    public void RepeatedBinding_ReusesTheLookupUntilTheImageIsRemoved()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, new byte[0x10000]);
        presenter.Run(() =>
        {
            var resource = new ImageResource
            {
                ResourceClass = PlanImageResourceClass.Sampled,
                NumericClass = ImageNumericClass.Float,
                Dimension = ImageDimension.Dim2D,
                Read = true,
            };
            var program = new ShaderProgramInfo();
            var words = RegisterWords.Texture(address, GuestPixelFormat.Bits32Float, 48, 24);
            var first = (ResourceSlotIdentifier)GetFieldValue(presenter.InvokeMethod("ResolveImageBinding", resource, words, program, 0, Array.Empty<uint[]>())!, "ImageIdentifier");
            var second = (ResourceSlotIdentifier)GetFieldValue(presenter.InvokeMethod("ResolveImageBinding", resource, words, program, 0, Array.Empty<uint[]>())!, "ImageIdentifier");
            Assert.Equal(first, second);

            // A removed image is not served again: the binding looks the descriptor up afresh.
            harness.Images.DeleteImageForTest(first);
            var third = (ResourceSlotIdentifier)GetFieldValue(presenter.InvokeMethod("ResolveImageBinding", resource, words, program, 0, Array.Empty<uint[]>())!, "ImageIdentifier");
            Assert.True(harness.Images.TryGetImage(third, out var image) && image.Registered);
            presenter.RenderHost.ResetBindings();
        });
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RepeatedNativeBindingConsumesNewMetadata(bool gpuWrite, bool alphaMostSignificant)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        harness.Write(address, new byte[0x20000]);
        var words = RegisterWords.Texture(address, GuestPixelFormat.Bits16_16_16_16Float,
            1, 1, GuestImageType.Color2D, GuestTileMode.RenderTarget);
        words[6] = (1u << 21) | (alphaMostSignificant ? 1u << 22 : 0);
        words[7] = checked((uint)(metadata >> 16));
        var resource = new ImageResource
        {
            ResourceClass = PlanImageResourceClass.Sampled,
            NumericClass = ImageNumericClass.Float,
            Dimension = ImageDimension.Dim2D,
            Read = true,
        };
        var program = new ShaderProgramInfo();
        ResourceSlotIdentifier identifier = default;
        foreach (var code in new byte[] { 0x40, 0x80 })
        {
            if (gpuWrite)
            {
                presenter.Run(() =>
                {
                    var (buffer, offset) = harness.Cache.ObtainBuffer(metadata, 4096, isWritten: true);
                    buffer.Fill(offset, 4096, code * 0x01010101u);
                });
            }
            else harness.Write(metadata, Enumerable.Repeat(code, 4096).ToArray());
            presenter.Run(() =>
            {
                var found = (ResourceSlotIdentifier)GetFieldValue(
                    presenter.InvokeMethod("ResolveImageBinding", resource, words, program, 0, Array.Empty<uint[]>())!, "ImageIdentifier");
                if (identifier.IsValid) Assert.Equal(identifier, found);
                identifier = found;
                presenter.RenderHost.ResetBindings();
            });
            var pixels = harness.ReadImageBytes(harness.Images.GetImage(identifier));
            var alpha = code == 0x40;
            Assert.Equal((ushort)((alphaMostSignificant ? !alpha : alpha) ? 0x3c00 : 0), BitConverter.ToUInt16(pixels, 0));
            Assert.Equal((ushort)((alphaMostSignificant ? alpha : !alpha) ? 0x3c00 : 0), BitConverter.ToUInt16(pixels, 6));
        }
        harness.Shutdown();
    }

    [Fact]
    public void DepthReadsCanShareStencilWritesUntilTheSampledAspectChanges()
    {
        var stencil = DepthAspectUse.Named(0, ImageAspectFlags.StencilBit);
        var depth = DepthAspectUse.Named(ImageAspectFlags.DepthBit, 0);
        var state = DepthAspectRule.Begin(default, stencil);
        Assert.False(DepthAspectRule.Conflicts(state, depth));
        state = DepthAspectRule.Join(state, AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, depth);
        Assert.True(DepthAspectRule.Conflicts(state, DepthAspectUse.Named(0, ImageAspectFlags.DepthBit)));
        Assert.True(DepthAspectRule.Conflicts(state, DepthAspectUse.Named(ImageAspectFlags.StencilBit, 0)));
        Assert.False(DepthAspectRule.NoteAttachmentWrites(state, ImageAspectFlags.DepthBit).AspectsKnown);
    }

    [Fact]
    public void StencilStorage_OfAnotherDepthSurface_ResolvesToTheOwnerOfThatPlane()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        if (!_vulkan.StorageImageExtendedFormats || !_vulkan.SupportsDynamicRendering)
        {
            Assert.False(ReferenceShaders.Required, "Stencil storage tests need extended storage formats and dynamic rendering.");
            return;
        }
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var region = harness.MapBacked(0x200000, ReadWrite);
        var depthAddressB = region + 0x100000;
        var stencilAddressB = region + 0x180000;
        CachedImage imageA = null!, imageB = null!;
        CachedImage? storage = null;
        presenter.Run(() =>
        {
            object Depth(ulong depthAddress, ulong stencilAddress)
            {
                var target = new GuestDepthTarget(depthAddress, depthAddress, 64, 64, 3, 0, 1f, false,
                    Registers: RegisterWords.Depth(depthAddress, 64, 64, stencilBase: stencilAddress));
                var depth = presenter.InvokeMethod("DiscoverDepthTarget", target)!;
                // The bind tests stencil, so the depth target claims the plane (a bind that leaves stencil alone does not).
                presenter.InvokeMethod("AcquireDepthAttachment", depth, GuestDepthState.Default with { StencilTestEnable = true });
                return depth;
            }

            // The surface that owns the plane is bound first; the other one is the current target.
            var depthB = Depth(depthAddressB, stencilAddressB);
            imageB = (CachedImage)GetFieldValue(depthB, "Image");
            var depthA = Depth(region, region + 0x80000);
            imageA = (CachedImage)GetFieldValue(depthA, "Image");
            presenter.RenderHost.ResetBindings();

            var shape = new ShaderImageShape(false, true, true, false, TextureNumericClass.Uint);
            var texture = new GuestDrawTexture(stencilAddressB, 64, 64, 0, 0, [], false, true,
                Descriptor: RegisterWords.Texture(stencilAddressB, GuestPixelFormat.Bits8UInt, 64, 64,
                    type: GuestImageType.Color2DArray, tile: GuestTileMode.Depth, layers: 1, baseArray: 0), Shape: shape);
            var binding = presenter.InvokeMethod("ResolveTexture", texture)!;
            // The lookup handed back the bound surface, not the one owning the plane.
            binding.GetType().GetField("ImageIdentifier")!.SetValue(binding, GetFieldValue(depthA, "ImageIdentifier"));
            using (presenter.RenderHost.BeginPreparation())
            {
                storage = (CachedImage)presenter.InvokeMethod("AcquireStencilStorage", binding, imageA, true)!;
            }

            presenter.RenderHost.ResetBindings();
        });

        Assert.NotNull(storage);
        Assert.Equal(Format.R8Uint, storage!.Backing.Format);
        Assert.NotSame(imageA, imageB);
        Assert.Empty(fatal.Messages);
        harness.Finish();
        harness.Shutdown();
    }

    [Fact]
    public void StencilStorage_OfAViewSmallerThanItsAttachment_HasTheViewSize()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        if (!_vulkan.StorageImageExtendedFormats || !_vulkan.SupportsDynamicRendering)
        {
            Assert.False(ReferenceShaders.Required, "Stencil storage tests need extended storage formats and dynamic rendering.");
            return;
        }
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var region = harness.MapBacked(0x100000, ReadWrite);
        var stencilAddress = region + 0x80000;
        CachedImage image = null!;
        CachedImage? storage = null;
        presenter.Run(() =>
        {
            var target = new GuestDepthTarget(region, region, 64, 64, 3, 0, 1f, false,
                Registers: RegisterWords.Depth(region, 64, 64, stencilBase: stencilAddress));
            var depth = presenter.InvokeMethod("DiscoverDepthTarget", target)!;
            presenter.InvokeMethod("AcquireDepthAttachment", depth, GuestDepthState.Default);
            image = (CachedImage)GetFieldValue(depth, "Image");
            presenter.RenderHost.ResetBindings();

            // A dynamic-resolution pass binds only the top-left 32x32 of the 64x64 stencil plane.
            var shape = new ShaderImageShape(false, true, true, false, TextureNumericClass.Uint);
            var texture = new GuestDrawTexture(stencilAddress, 32, 32, 0, 0, [], false, true,
                Descriptor: RegisterWords.Texture(stencilAddress, GuestPixelFormat.Bits8UInt, 32, 32,
                    type: GuestImageType.Color2DArray, tile: GuestTileMode.Depth, layers: 1, baseArray: 0), Shape: shape);
            var binding = presenter.InvokeMethod("ResolveTexture", texture)!;
            binding.GetType().GetField("ImageIdentifier")!.SetValue(binding, GetFieldValue(depth, "ImageIdentifier"));
            using (presenter.RenderHost.BeginPreparation())
            {
                storage = (CachedImage)presenter.InvokeMethod("AcquireStencilStorage", binding, image, true)!;
                Assert.Equal(32u, storage.Backing.Extent.Width);
                Assert.Equal(32u, storage.Backing.Extent.Height);
            }

            presenter.RenderHost.ResetBindings();
        });

        Assert.NotNull(storage);
        Assert.Equal(Format.R8Uint, storage!.Backing.Format);
        Assert.Empty(fatal.Messages);
        harness.Finish();
        harness.Shutdown();
    }

    [Fact]
    public unsafe void StencilCopy_IsTakenAgainOnlyWhenABitItsReaderUsesChanged()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        if (!_vulkan.StorageImageExtendedFormats || !_vulkan.SupportsDynamicRendering)
        {
            Assert.False(ReferenceShaders.Required, "Stencil storage tests need extended storage formats and dynamic rendering.");
            return;
        }

        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var region = harness.MapBacked(0x100000, ReadWrite);
        var stencilAddress = region + 0x80000;
        CachedImage storage = null!;
        var held = new List<bool>();
        presenter.Run(() =>
        {
            var target = new GuestDepthTarget(region, region, 64, 64, 3, 0, 1f, false,
                Registers: RegisterWords.Depth(region, 64, 64, stencilBase: stencilAddress));
            var depth = presenter.InvokeMethod("DiscoverDepthTarget", target)!;
            presenter.InvokeMethod("AcquireDepthAttachment", depth, GuestDepthState.Default with { StencilTestEnable = true });
            var image = (CachedImage)GetFieldValue(depth, "Image");
            presenter.RenderHost.ResetBindings();
            var texture = new GuestDrawTexture(stencilAddress, 64, 64, 0, 0, [], false, false,
                Descriptor: RegisterWords.Texture(stencilAddress, GuestPixelFormat.Bits8UInt, 64, 64,
                    type: GuestImageType.Color2DArray, tile: GuestTileMode.Depth, layers: 1, baseArray: 0),
                Shape: new ShaderImageShape(false, true, false, false, TextureNumericClass.Uint));
            var binding = presenter.InvokeMethod("ResolveTexture", texture)!;
            binding.GetType().GetField("UnreadTexelBits")!.SetValue(binding, ~0x3Cu);

            StencilCopy Acquire() => (StencilCopy)presenter.InvokeMethod("AcquireStencilCopy", binding, image)!;
            void Clear(byte stencil)
            {
                var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit, 0, 1, 0, 1);
                var value = new ClearDepthStencilValue(0.25f, stencil);
                image.Transition(AccessFlags.TransferWriteBit, null, presenter.Command);
                _vulkan.Vk.CmdClearDepthStencilImage(presenter.Command, image.Backing.Handle, ImageLayout.General, &value, 1, &range);
            }

            Clear(0x37);
            var copy = Acquire();
            storage = copy.Storage;
            copy.NoteRefreshed(0);
            held.Add(copy.Holds(0x3C));
            copy.NoteWrites(0x80);
            held.Add(copy.Holds(0x3C));
            copy.NoteWrites(0x04);
            held.Add(copy.Holds(0x3C));
            Assert.Same(copy, Acquire());
            copy.NoteRefreshed(0);
            Clear(0x28);
            held.Add(copy.Holds(0x3C));
            Assert.Same(copy, Acquire());
            presenter.RenderHost.ResetBindings();
        });

        Assert.Equal([true, true, false, false], held);
        Assert.All(harness.ReadImageBytes(storage, ImageAspectFlags.ColorBit).Take(64 * 64), static value => Assert.Equal((byte)0x28, value));
        Assert.Empty(fatal.Messages);
        harness.Finish();
        harness.Shutdown();
    }

    // A sampled integer stencil view of the whole plane binds the depth image (its stencil aspect), as a stage's image
    // binding does; one of part of the plane, or a normalized one, binds a copy of the stencil.
    [Theory]
    [InlineData(GuestPixelFormat.Bits8UInt, 64u, true)]
    [InlineData(GuestPixelFormat.Bits8UInt, 32u, false)]
    [InlineData(GuestPixelFormat.Bits8UNorm, 64u, false)]
    public void SampledStencil_OfTheWholePlane_ReadsTheAttachmentsStencilAspect(GuestPixelFormat format, uint viewSize, bool readsAspect)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        if (!_vulkan.StorageImageExtendedFormats || !_vulkan.SupportsDynamicRendering)
        {
            Assert.False(ReferenceShaders.Required, "Stencil storage tests need extended storage formats and dynamic rendering.");
            return;
        }
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var region = harness.MapBacked(0x100000, ReadWrite);
        var stencilAddress = region + 0x80000;
        CachedImage image = null!;
        CachedImage? bound = null;
        presenter.Run(() =>
        {
            var target = new GuestDepthTarget(region, region, 64, 64, 3, 0, 1f, false,
                Registers: RegisterWords.Depth(region, 64, 64, stencilBase: stencilAddress));
            var depth = presenter.InvokeMethod("DiscoverDepthTarget", target)!;
            // The bind tests stencil, so the depth target claims the plane (a bind that leaves stencil alone does not).
            presenter.InvokeMethod("AcquireDepthAttachment", depth, GuestDepthState.Default with { StencilTestEnable = true });
            image = (CachedImage)GetFieldValue(depth, "Image");
            presenter.RenderHost.ResetBindings();

            var numericClass = format == GuestPixelFormat.Bits8UInt ? TextureNumericClass.Uint : TextureNumericClass.Float;
            var texture = new GuestDrawTexture(stencilAddress, viewSize, viewSize, 0, 0, [], false, false,
                Descriptor: RegisterWords.Texture(stencilAddress, format, viewSize, viewSize,
                    type: GuestImageType.Color2DArray, tile: GuestTileMode.Depth, layers: 1, baseArray: 0),
                Shape: new ShaderImageShape(false, true, false, false, numericClass));
            // The plane's record leads the lookup to the depth image.
            var binding = presenter.InvokeMethod("ResolveTexture", texture)!;
            Assert.Equal(GetFieldValue(depth, "ImageIdentifier"), binding.GetType().GetField("ImageIdentifier")!.GetValue(binding));
            var bindings = Array.CreateInstance(binding.GetType(), 1);
            bindings.SetValue(binding, 0);
            using (presenter.RenderHost.BeginPreparation())
            {
                presenter.InvokeMethod("AcquireTextureViews", bindings, new[] { texture });
                bound = (CachedImage?)binding.GetType().GetField("CachedImage")!.GetValue(binding);
            }

            presenter.RenderHost.ResetBindings();
        });

        Assert.NotNull(bound);
        if (readsAspect)
        {
            Assert.Same(image, bound);
        }
        else
        {
            Assert.NotSame(image, bound);
            Assert.Equal(Format.R8Uint, bound!.Backing.Format);
        }

        Assert.Empty(fatal.Messages);
        harness.Finish();
        harness.Shutdown();
    }

    [Theory]
    [InlineData(true, 1u, false, 64u)]
    [InlineData(true, 2u, true, 64u)]
    [InlineData(false, 1u, false, 64u)]
    public unsafe void StencilStorage_PublishesRecordedWritesWithoutChangingDepth(bool recordDispatch, uint layers, bool sampledAlias, uint viewSize)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        if (!_vulkan.StorageImageExtendedFormats || !_vulkan.SupportsDynamicRendering)
        {
            Assert.False(ReferenceShaders.Required, "Stencil storage tests need extended storage formats and dynamic rendering.");
            return;
        }
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var region = harness.MapBacked(0x100000, ReadWrite);
        var stencilAddress = region + 0x80000;
        CachedImage attachment = null!;
        var workingImages = new List<CachedImage>();
        presenter.Run(() =>
        {
            var shape = new ShaderImageShape(false, true, true, false, TextureNumericClass.Uint);
            var texture = new GuestDrawTexture(stencilAddress, viewSize, viewSize, 0, 0, [], false, true,
                Descriptor: RegisterWords.Texture(stencilAddress, GuestPixelFormat.Bits8UInt, viewSize, viewSize,
                    type: GuestImageType.Color2DArray, tile: GuestTileMode.Depth, layers: layers, baseArray: layers - 1), Shape: shape);
            // The stencil range was a color image before the depth target took ownership.
            presenter.InvokeMethod("ResolveTexture", texture);
            var target = new GuestDepthTarget(region, region, 64, 64, 3, 0, 1f, false,
                Registers: RegisterWords.Depth(region, 64, 64, stencilBase: stencilAddress) with { DepthView = (layers - 1) << 13 });
            var depth = presenter.InvokeMethod("DiscoverDepthTarget", target)!;
            // The bind tests stencil, so the depth target claims the plane (a bind that leaves stencil alone does not).
            presenter.InvokeMethod("AcquireDepthAttachment", depth, GuestDepthState.Default with { StencilTestEnable = true });
            attachment = (CachedImage)GetFieldValue(depth, "Image");
            var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit, 0, 1, 0, layers);
            var initial = new ClearDepthStencilValue(0.25f, 0x37);
            attachment.Transition(AccessFlags.TransferWriteBit, null, presenter.Command);
            _vulkan.Vk.CmdClearDepthStencilImage(presenter.Command, attachment.Backing.Handle, ImageLayout.General, &initial, 1, &range);
            presenter.RenderHost.ResetBindings();

            var storageImage = new ImageResource { ResourceClass = PlanImageResourceClass.Storage, NumericClass = ImageNumericClass.Uint, Dimension = ImageDimension.Dim2DArray, Read = true, Written = true };
            var sampledImage = new ImageResource { ResourceClass = PlanImageResourceClass.Sampled, NumericClass = ImageNumericClass.Uint, Dimension = ImageDimension.Dim2DArray, Read = true };
            var info = new ShaderResourceInfo { Images = sampledAlias ? [sampledImage, storageImage] : [storageImage] };
            var storageBinding = BindingLayout.NativeBindingIndex(ShaderStage.Compute, ImageDescriptorBinding.ForImage(storageImage)!.Value);
            var program = new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Compute,
                Images = sampledAlias
                    ? [new ImageResourceInfo(ImageResourceClass.Sampled, false), new ImageResourceInfo(ImageResourceClass.Storage, true)]
                    : [new ImageResourceInfo(ImageResourceClass.Storage, true)],
                Resources = new SpecializedResourceInfo { Info = info },
                Bindings = BindingLayout.Allocate(info, [], usesGlobalDataShare: false, usesFlattenedTable: false, usesShaderBase: false),
            };
            var words = texture.Descriptor!;
            var stage = new ShaderStageResources(program, new ResourceSnapshot { Images = sampledAlias ? [words, words] : [words] });
            var input = new ComputeInputInfo { ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1, Stage = stage };
            var pipelineHost = (IShaderPipelineHost)presenter.Instance;
            var module = pipelineHost.CreateShaderModule(new VulkanCompiledGuestShader(CreateStencilIncrementShader(storageBinding)), ShaderStage.Compute, 0, 1);
            Array? recycledTextures = null;
            for (var dispatchIndex = 0; dispatchIndex < 2; dispatchIndex++)
            {
                using (presenter.RenderHost.BeginPreparation())
                {
                    var bindings = presenter.RenderHost.PrepareBindings(stage);
                    presenter.RenderHost.BindResources(bindings);
                    var textures = (Array)bindings.GetType().GetProperty("Textures")!.GetValue(bindings)!;
                    if (recycledTextures is not null) Assert.Same(recycledTextures, textures);
                    recycledTextures = textures;
                    var working = (CachedImage)GetFieldValue(textures.GetValue(textures.Length - 1)!, "CachedImage");
                    workingImages.Add(working);
                    if (dispatchIndex != 0) Assert.NotSame(workingImages[0], working);
                    Assert.NotSame(attachment, working);
                    Assert.Equal(Format.R8Uint, working.Backing.Format);
                    // A view smaller than the attachment (dynamic resolution) gets a storage image of the view's size.
                    Assert.Equal(viewSize, working.Backing.Extent.Width);
                    Assert.Equal(viewSize, working.Backing.Extent.Height);
                    Assert.NotEqual(0, (int)(working.Backing.Usage & ImageUsageFlags.StorageBit));
                    Assert.Equal(0, (int)(attachment.Backing.Usage & ImageUsageFlags.StorageBit));
                    var invalidStorage = ImageViewDescription.Default with
                    {
                        Format = Format.R8Uint, Aspect = ImageAspectFlags.StencilBit, Usage = ImageUsageFlags.StorageBit,
                    };
                    Assert.Throws<SchedulerFatalException>(() => attachment.GetOrCreateView(invalidStorage));

                    if (recordDispatch)
                    {
                        var pipeline = pipelineHost.CreateComputePipeline(new ComputePipelineDescription { Input = input, Program = new ShaderProgram(1, module), Stage = program });
                        presenter.RenderHost.CommitBindings(PipelineBindPoint.Compute, pipeline, [bindings]);
                        if (sampledAlias)
                            Assert.Same(working, GetFieldValue(textures.GetValue(0)!, "CachedImage"));
                        presenter.RenderHost.BindPipeline(PipelineBindPoint.Compute, pipeline);
                        presenter.RenderHost.Dispatch(viewSize / 2, viewSize, 1);
                        presenter.RenderHost.ShaderAccessBarrier();
                    }
                    else
                    {
                        // An abandoned preparation must not publish even if its working image changed.
                        working.Transition(AccessFlags.TransferWriteBit, null, presenter.Command);
                        var discarded = new ClearColorValue(0x55u, 0u, 0u, 0u);
                        var colorRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, layers);
                        _vulkan.Vk.CmdClearColorImage(presenter.Command, working.Backing.Handle, ImageLayout.General, &discarded, 1, &colorRange);
                    }
                }
                // CPU descriptions are returned immediately; the GPU resources
                // they described remain live until the submission completes.
                Assert.All(recycledTextures!.Cast<object?>(), Assert.Null);
                Assert.NotEqual(0UL, workingImages[^1].Backing.Handle.Handle);
                presenter.RenderHost.ResetBindings();
            }
        });

        harness.Finish();
        presenter.Run(() =>
        {
            harness.Scheduler.WaitForAllPriorityOperations();
            if (!ImageBackingPool.Enabled) return;
            using var reused = attachment.CreateStencilStorageImage(viewSize, viewSize);
            Assert.Same(Assert.Single(workingImages, image => image.Backing.Exists), reused);
        });
        Assert.All(workingImages, image => Assert.False(image.Backing.Exists));
        var stencil = harness.ReadImageBytes(attachment, ImageAspectFlags.StencilBit);
        for (var layer = 0; layer < layers; layer++)
            for (var row = 0; row < 64; row++)
                for (var column = 0; column < 64; column++)
                    Assert.Equal((byte)(recordDispatch && layer == layers - 1 && column < viewSize / 2 && row < viewSize ? 0x39 : 0x37), stencil[layer * 64 * 64 + row * 64 + column]);
        var depthBytes = harness.ReadImageBytes(attachment, ImageAspectFlags.DepthBit);
        for (var offset = 0; offset < depthBytes.Length; offset += sizeof(float))
            Assert.Equal(0.25f, BitConverter.ToSingle(depthBytes, offset));
        Assert.True(attachment.IsGpuModified);
        Assert.True(harness.ProxyAt(stencilAddress, attachment.Description.Stencil.Size).IsValid);
        harness.Shutdown();
    }

    [Theory]
    [InlineData((byte)0x00, true, 0f, 0f, 0f, 0f)]
    [InlineData((byte)0x40, true, 0f, 0f, 0f, 1f)]
    [InlineData((byte)0x80, true, 1f, 1f, 1f, 0f)]
    [InlineData((byte)0xc0, true, 1f, 1f, 1f, 1f)]
    [InlineData((byte)0x40, false, 0f, 0f, 0f, 0f)]
    [InlineData((byte)0x20, true, 0f, 0f, 0f, 0f)]
    public void SampledDccClear_FixedCodesCarryTheirOwnColour(byte code, bool fixedSupported, float r, float g, float b, float a)
    {
        // A surface fast-cleared and only sampled has no CB clear word: the register code (0x20)
        // never decodes there, every fixed code decodes to its own colour.
        // On main the decoder lives in a nested recording type of the presenter.
        var decode = PresenterUnderTest.PresenterType.GetMethod("TryDecodeDccClear", BindingFlags.NonPublic | BindingFlags.Static) ??
            PresenterUnderTest.PresenterType.DeclaringType!.GetNestedTypes(BindingFlags.NonPublic)
                .Select(type => type.GetMethod("TryDecodeDccClear", BindingFlags.NonPublic | BindingFlags.Static))
                .First(method => method is not null)!;
        var arguments = new object?[] { code, false, fixedSupported, default(ClearColorValue), default(ClearColorValue) };
        var decoded = (bool)decode.Invoke(null, arguments)!;
        var value = (ClearColorValue)arguments[4]!;
        var expected = code != 0x20 && (code == 0x00 || fixedSupported);
        Assert.Equal(expected, decoded);
        if (expected)
            Assert.Equal((r, g, b, a), (value.Float32_0, value.Float32_1, value.Float32_2, value.Float32_3));
    }

    // The shader stores 1.0 to the left half of a depth target's memory, and no image is replaced.
    [Fact]
    public unsafe void DepthStorage_WritesTheDepthImageWithoutReplacingIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        if (!_vulkan.StorageImageExtendedFormats || !_vulkan.SupportsDynamicRendering || !_vulkan.DeviceInfo.DepthColorCopySupported) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var region = harness.MapBacked(0x100000, ReadWrite);
        CachedImage depthImage = null!;
        ulong before = 0, after = 0;
        presenter.Run(() =>
        {
            var target = new GuestDepthTarget(region, region, 64, 64, 1, 0, 1f, false,
                Registers: RegisterWords.Depth(region, 64, 64, GuestDepthFormat.Z16));
            var depth = presenter.InvokeMethod("DiscoverDepthTarget", target)!;
            presenter.InvokeMethod("AcquireDepthAttachment", depth, GuestDepthState.Default);
            depthImage = (CachedImage)GetFieldValue(depth, "Image");
            var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, 0, 1);
            var initial = new ClearDepthStencilValue(0f, 0);
            depthImage.Transition(AccessFlags.TransferWriteBit, null, presenter.Command);
            _vulkan.Vk.CmdClearDepthStencilImage(presenter.Command, depthImage.Backing.Handle, ImageLayout.General, &initial, 1, &range);
            presenter.RenderHost.ResetBindings();
            before = harness.Images.LookupGeneration;

            var storageImage = new ImageResource { ResourceClass = PlanImageResourceClass.Storage, NumericClass = ImageNumericClass.Float, Dimension = ImageDimension.Dim2D, Written = true };
            var info = new ShaderResourceInfo { Images = [storageImage] };
            var program = new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Compute,
                Images = [new ImageResourceInfo(ImageResourceClass.Storage, true)],
                Resources = new SpecializedResourceInfo { Info = info },
                Bindings = BindingLayout.Allocate(info, [], usesGlobalDataShare: false, usesFlattenedTable: false, usesShaderBase: false),
            };
            var words = RegisterWords.Texture(region, GuestPixelFormat.Bits16UNorm, 64, 64, tile: GuestTileMode.Depth);
            var stage = new ShaderStageResources(program, new ResourceSnapshot { Images = [words] });
            var input = new ComputeInputInfo { ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1, Stage = stage };
            var pipelineHost = (IShaderPipelineHost)presenter.Instance;
            var binding = BindingLayout.NativeBindingIndex(ShaderStage.Compute, ImageDescriptorBinding.ForImage(storageImage)!.Value);
            var module = pipelineHost.CreateShaderModule(new VulkanCompiledGuestShader(CreateOneStoreShader(binding)), ShaderStage.Compute, 0, 1);
            using (presenter.RenderHost.BeginPreparation())
            {
                var bindings = presenter.RenderHost.PrepareBindings(stage);
                presenter.RenderHost.BindResources(bindings);
                var pipeline = pipelineHost.CreateComputePipeline(new ComputePipelineDescription { Input = input, Program = new ShaderProgram(1, module), Stage = program });
                presenter.RenderHost.CommitBindings(PipelineBindPoint.Compute, pipeline, [bindings]);
                presenter.RenderHost.BindPipeline(PipelineBindPoint.Compute, pipeline);
                presenter.RenderHost.Dispatch(32, 64, 1);
                presenter.RenderHost.ShaderAccessBarrier();
            }

            presenter.RenderHost.ResetBindings();
            after = harness.Images.LookupGeneration;
        });

        harness.Finish();
        Assert.True(depthImage.Registered);
        Assert.Equal(before, after);
        var bytes = harness.ReadImageBytes(depthImage, ImageAspectFlags.DepthBit);
        for (var row = 0; row < 64; row++)
            for (var column = 0; column < 64; column++)
                Assert.Equal(column < 32 ? ushort.MaxValue : (ushort)0, BitConverter.ToUInt16(bytes, (row * 64 + column) * 2));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    private static byte[] CreateOneStoreShader(uint imageBinding)
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        module.AddCapability(SpirvCapability.StorageImageExtendedFormats);
        var voidType = module.TypeVoid();
        var coordinateType = module.TypeVector(module.TypeInt(32, false), 3);
        var floatType = module.TypeFloat(32);
        var pixelType = module.TypeVector(floatType, 4);
        var imageType = module.TypeImage(floatType, SpirvImageDim.Dim2D, false, false, false, 2, SpirvImageFormat.R16);
        var image = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.UniformConstant, imageType), SpirvStorageClass.UniformConstant);
        module.AddDecoration(image, SpirvDecoration.DescriptorSet, 0);
        module.AddDecoration(image, SpirvDecoration.Binding, imageBinding);
        var position = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, coordinateType), SpirvStorageClass.Input);
        module.AddDecoration(position, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.GlobalInvocationId);
        var one = module.ConstantFloat(floatType, 1f);
        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();
        var coordinates = module.AddInstruction(SpirvOp.VectorShuffle, module.TypeVector(module.TypeInt(32, false), 2),
            module.AddInstruction(SpirvOp.Load, coordinateType, position), module.AddInstruction(SpirvOp.Load, coordinateType, position), 0, 1);
        module.AddStatement(SpirvOp.ImageWrite, module.AddInstruction(SpirvOp.Load, imageType, image), coordinates,
            module.AddInstruction(SpirvOp.CompositeConstruct, pixelType, one, one, one, one));
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [image, position]);
        module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 1, 1, 1);
        return module.Build();
    }

    private static byte[] CreateStencilIncrementShader(uint imageBinding)
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        module.AddCapability(SpirvCapability.StorageImageExtendedFormats);
        var voidType = module.TypeVoid();
        var unsignedType = module.TypeInt(32, false);
        var coordinateType = module.TypeVector(unsignedType, 3);
        var pixelType = module.TypeVector(unsignedType, 4);
        var imageType = module.TypeImage(unsignedType, SpirvImageDim.Dim2D, false, true, false, 2, SpirvImageFormat.R8ui);
        var image = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.UniformConstant, imageType), SpirvStorageClass.UniformConstant);
        module.AddDecoration(image, SpirvDecoration.DescriptorSet, 0);
        module.AddDecoration(image, SpirvDecoration.Binding, imageBinding);
        var position = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, coordinateType), SpirvStorageClass.Input);
        module.AddDecoration(position, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.GlobalInvocationId);
        var zero = module.Constant(unsignedType, 0);
        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();
        var coordinates = module.AddInstruction(SpirvOp.Load, coordinateType, position);
        var loadedImage = module.AddInstruction(SpirvOp.Load, imageType, image);
        var pixel = module.AddInstruction(SpirvOp.ImageRead, pixelType, loadedImage, coordinates);
        var previous = module.AddInstruction(SpirvOp.CompositeExtract, unsignedType, pixel, 0);
        var incremented = module.AddInstruction(SpirvOp.IAdd, unsignedType, previous, module.Constant(unsignedType, 1));
        var result = module.AddInstruction(SpirvOp.CompositeConstruct, pixelType, incremented, zero, zero, zero);
        module.AddStatement(SpirvOp.ImageWrite, loadedImage, coordinates, result);
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [image, position]);
        module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 1, 1, 1);
        return module.Build();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, true, true)]
    public void SampledDepth_ConsumesTheClearOrRejectsOverlappingWrites(bool depthWrite, bool stencilWrite, bool sampleStencil, bool pendingClear = false)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var region = harness.MapBacked(0x100000, ReadWrite);
        CachedImage? clearedImage = null;
        var target = new GuestDepthTarget(region, region, 64, 64, 3, 0, 1f, false,
            Registers: RegisterWords.Depth(region, 64, 64, stencilBase: region + 0x80000));
        presenter.Run(() =>
        {
            var depth = presenter.InvokeMethod("DiscoverDepthTarget", target)!;
            var state = new GuestDepthState(true, depthWrite, 7, StencilTestEnable: stencilWrite,
                StencilFront: new GuestStencilFaceState(1, 1, 1, 7, 0xFF, 0xFF, 0, 0));
            presenter.InvokeMethod("AcquireDepthAttachment", depth, state);
            if (pendingClear)
            {
                depth.GetType().GetField("ClearDepth")!.SetValue(depth, true);
                depth.GetType().GetField("ClearStencil")!.SetValue(depth, true);
                depth.GetType().GetField("ClearStencilValue")!.SetValue(depth, (byte)0x40);
            }
            var image = (CachedImage)GetFieldValue(depth, "Image");
            var request = RequestOf(depth);
            request.Role = ImageRole.Texture;
            request.View = request.View with
            {
                Format = sampleStencil ? Format.R8Uint : Format.R32Sfloat,
                Aspect = sampleStencil ? ImageAspectFlags.StencilBit : ImageAspectFlags.DepthBit,
                Usage = ImageUsageFlags.SampledBit,
            };
            var binding = Activator.CreateInstance(TextureResourceType, nonPublic: true)!;
            TextureResourceType.GetField("CachedImage")!.SetValue(binding, image);
            SetRequest(binding, request);
            TextureResourceType.GetField("View")!.SetValue(binding, image.GetOrCreateView(request.View));
            var bindings = Array.CreateInstance(TextureResourceType, 1);
            bindings.SetValue(binding, 0);
            if (sampleStencil ? stencilWrite : depthWrite)
            {
                var error = Assert.Throws<InvalidOperationException>(() => presenter.InvokeMethod("RecordDrawTextureTransitions", bindings, depth, state));
                Assert.Contains($"sampled_aspects={(sampleStencil ? ImageAspectFlags.StencilBit : ImageAspectFlags.DepthBit)}", error.Message);
                Assert.Contains("clear_depth=False clear_stencil=False", error.Message);
                Assert.Contains("depth_state=", error.Message);
            }
            else
            {
                presenter.InvokeMethod("RecordDrawTextureTransitions", bindings, depth, state);
                Assert.False((bool)GetFieldValue(depth, "ClearDepth"));
                Assert.False((bool)GetFieldValue(depth, "ClearStencil"));
                harness.Scheduler.Finish();
                if (pendingClear)
                    clearedImage = image;
            }
            presenter.InvokeMethod("ResetImageBindings");
        });
        harness.Finish();
        if (clearedImage is not null)
        {
            var depthBytes = harness.ReadImageBytes(clearedImage, ImageAspectFlags.DepthBit);
            for (var offset = 0; offset < depthBytes.Length; offset += sizeof(float))
                Assert.Equal(1f, BitConverter.ToSingle(depthBytes, offset));
            var stencilBytes = harness.ReadImageBytes(clearedImage, ImageAspectFlags.StencilBit);
            Assert.All(stencilBytes.Take(64 * 64), value => Assert.Equal((byte)0x40, value));
        }
        harness.Shutdown();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public unsafe void SeparateDepthClear_PreservesOtherAspectsAndAllowsLargerColorExtent(bool clearDepth, bool clearStencil)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var region = harness.MapBacked(0x100000, ReadWrite);
        CachedImage depthImage = null!;
        CachedImage colorImage = null!;
        presenter.Run(() =>
        {
            var depthTarget = new GuestDepthTarget(region, region, 64, 64, 3, 0, 0.25f, false,
                Registers: RegisterWords.Depth(region, 64, 64, stencilBase: region + 0x80000));
            var depth = presenter.InvokeMethod("DiscoverDepthTarget", depthTarget)!;
            presenter.InvokeMethod("AcquireDepthAttachment", depth, GuestDepthState.Default);
            depthImage = (CachedImage)GetFieldValue(depth, "Image");
            depthImage.Transition(AccessFlags.TransferWriteBit, null, presenter.Command);
            var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit, 0, 1, 0, 1);
            var initial = new ClearDepthStencilValue(0.75f, 0x37);
            harness.Vulkan.Vk.CmdClearDepthStencilImage(presenter.Command, depthImage.Backing.Handle, ImageLayout.General, &initial, 1, &range);
            depth.GetType().GetField("ClearDepth")!.SetValue(depth, clearDepth);
            depth.GetType().GetField("ClearStencil")!.SetValue(depth, clearStencil);
            depth.GetType().GetField("ClearStencilValue")!.SetValue(depth, (byte)0x6A);
            presenter.InvokeMethod("RecordSeparateDepthClear", depth);

            var color = presenter.InvokeMethod("DiscoverColorTarget", ColorTarget(region + 0x40000, 128, 128), false, false)!;
            presenter.InvokeMethod("AcquireColorAttachment", color);
            color.GetType().GetField("Clear")!.SetValue(color, true);
            colorImage = (CachedImage)GetFieldValue(color, "Image");
            var extent = new Extent2D(128, 128);
            ClearColorAttachment(presenter, color, extent, 1, new ClearColorValue(1f, 0f, 0f, 1f));
            harness.Scheduler.Finish();
            presenter.InvokeMethod("ResetImageBindings");
        });
        var depthBytes = harness.ReadImageBytes(depthImage, ImageAspectFlags.DepthBit);
        for (var offset = 0; offset < depthBytes.Length; offset += sizeof(float))
            Assert.Equal(clearDepth ? 0.25f : 0.75f, BitConverter.ToSingle(depthBytes, offset));
        var stencilBytes = harness.ReadImageBytes(depthImage, ImageAspectFlags.StencilBit);
        Assert.All(stencilBytes.Take(64 * 64), value => Assert.Equal(clearStencil ? (byte)0x6A : (byte)0x37, value));
        var colorBytes = harness.ReadImageBytes(colorImage);
        Assert.Equal(128 * 128 * 4, colorBytes.Length);
        for (var offset = 0; offset < colorBytes.Length; offset += sizeof(uint))
            Assert.Equal(0xFF0000FFu, BitConverter.ToUInt32(colorBytes, offset));
        harness.Shutdown();
    }

    private static void ClearColorAttachment(PresenterUnderTest presenter, object attachment, Extent2D extent, uint layers, ClearColorValue clear)
    {
        presenter.LoadRenderingCommands();
        var state = new RenderingState
        {
            Width = extent.Width,
            Height = extent.Height,
            Layers = layers,
            Samples = 1,
            ColorAttachmentCount = 1,
        };
        state.ColorAttachments[0] = new RenderingAttachment(
            (ImageView)GetFieldValue(attachment, "View"),
            RequestOf(attachment).View.Format,
            clear.Uint32_0, clear.Uint32_1, clear.Uint32_2, clear.Uint32_3,
            true, false, false, false, false);
        presenter.RenderHost.BeginRendering(in state);
        presenter.RenderHost.EndRendering();
    }

    private static object GetFieldValue(object target, string name) =>
        (target.GetType().GetField(name, InstanceMembers)?.GetValue(target) ?? target.GetType().GetProperty(name, InstanceMembers)?.GetValue(target))!;

    private static ImageRequest RequestOf(object target) => target.GetType().GetField("Request", InstanceMembers) is { } field
        ? (ImageRequest)field.GetValue(target)!
        : ((TextureResolutionBox)GetFieldValue(target, "RequestSource")).Value.Request;

    private static void SetRequest(object texture, ImageRequest request) =>
        TextureResourceType.GetMethod("ReplaceRequest", InstanceMembers)!.Invoke(texture, [request]);

    private static GuestRenderTarget ColorTarget(ulong address, uint width = 64, uint height = 64, uint sliceMax = 0, uint sliceStart = 0) =>
        new(address, width, height, 0, 0, Registers: RegisterWords.Color(address, width, height, sliceMax: sliceMax, sliceStart: sliceStart));

    private static GuestDrawTexture Texture(ulong address) =>
        new(address, 64, 64, 0, 0, [], false, false, Descriptor: RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 64), Shape: Sampled2D);

    // Binds one shader image the way a draw does and returns the bound resource.
    private static object AcquireTexture(PresenterUnderTest presenter, GuestDrawTexture texture)
    {
        var resource = presenter.InvokeMethod("ResolveTexture", texture)!;
        var bindings = Array.CreateInstance(TextureResourceType, 1);
        bindings.SetValue(resource, 0);
        presenter.InvokeMethod("AcquireTextureViews", bindings, new List<GuestDrawTexture> { texture });
        return bindings.GetValue(0)!;
    }

    [Theory]
    [InlineData(TextureNumericClass.Float, false)]
    [InlineData(TextureNumericClass.Uint, false)]
    [InlineData(TextureNumericClass.Sint, false)]
    [InlineData(TextureNumericClass.Float, true)]
    [InlineData(TextureNumericClass.Uint, true)]
    [InlineData(TextureNumericClass.Sint, true)]
    public void NullTexture_ResolvesAndAcquiresAView(TextureNumericClass numericClass, bool storage)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var texture = new GuestDrawTexture(0, 1, 1, 0, 0, [], false, storage,
            Descriptor: [], Shape: new ShaderImageShape(false, false, storage, false, numericClass));

        var resource = presenter.Run(() => AcquireTexture(presenter, texture));
        Assert.NotEqual(0UL, ((ImageView)GetFieldValue(resource, "View")).Handle);
        var request = RequestOf(resource);
        var expected = numericClass switch
        {
            TextureNumericClass.Uint => Format.R32Uint,
            TextureNumericClass.Sint => Format.R32Sint,
            _ => Format.R32Sfloat,
        };
        Assert.Equal(expected, request.View.Format);
        presenter.Run(() => presenter.InvokeMethod("ResetImageBindings"));
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // A null descriptor's destination selects are all SEL_0, so a sampled read is 0 in every channel. A store through a null
    // storage descriptor goes to a placeholder of its own and never reaches what a null texture reads.
    [Fact]
    public void MixedSampleScopeIgnoresNullTexturesButDetectsItsRealAttachment()
    {
        if (!GatePrerequisites.Ready(_vulkan) || !_vulkan.DeviceInfo.StorageImageMultisampleSupported) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, new byte[0x10000]);
        presenter.Run(() =>
        {
            var empty = AcquireTexture(presenter, new GuestDrawTexture(0, 1, 1, 0, 0, [], false, false, Descriptor: [], Shape: Sampled2D));
            var real = AcquireTexture(presenter, Texture(address));
            var image = (CachedImage)GetFieldValue(real, "CachedImage");
            var target = new MixedSampleTarget(image, image.Backing.Format, new SubresourceRange(0, 1, 0, 1), false, default);
            var scope = harness.Images.MixedSamples.Begin(presenter.Command, [target], 64, 64, 1, 4);
            presenter.SetField("_mixedScope", scope);
            try
            {
                var bindings = Array.CreateInstance(TextureResourceType, 1);
                bindings.SetValue(empty, 0);
                Assert.False((bool)presenter.InvokeMethod("ReadsPackedAttachment", bindings)!);
                bindings.SetValue(real, 0);
                Assert.True((bool)presenter.InvokeMethod("ReadsPackedAttachment", bindings)!);
            }
            finally
            {
                presenter.SetField("_mixedScope", null!);
                harness.Images.MixedSamples.End(presenter.Command, scope);
            }
        });
        harness.Finish();
        harness.Shutdown();
    }

    [Fact]
    public void NullTexture_ReadsZeroAndStaysApartFromNullStorage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var sampled = new GuestDrawTexture(0, 1, 1, 0, 0, [], false, false,
            Descriptor: [], Shape: new ShaderImageShape(false, false, false, false, TextureNumericClass.Float));
        var storage = new GuestDrawTexture(0, 1, 1, 0, 0, [], false, true,
            Descriptor: [], Shape: new ShaderImageShape(false, false, true, false, TextureNumericClass.Float));

        var sampledResource = presenter.Run(() => AcquireTexture(presenter, sampled));
        var storageResource = presenter.Run(() => AcquireTexture(presenter, storage));
        var mapping = RequestOf(sampledResource).View.Mapping;
        Assert.Equal([ComponentSwizzle.Zero, ComponentSwizzle.Zero, ComponentSwizzle.Zero, ComponentSwizzle.Zero], new[] { mapping.R, mapping.G, mapping.B, mapping.A });
        Assert.Equal(default(ComponentMapping), RequestOf(storageResource).View.Mapping);
        Assert.NotEqual(0UL, ((ImageView)GetFieldValue(sampledResource, "View")).Handle);
        Assert.NotEqual(0UL, ((ImageView)GetFieldValue(storageResource, "View")).Handle);
        var image = (CachedImage)GetFieldValue(storageResource, "CachedImage");
        Assert.NotSame(GetFieldValue(sampledResource, "CachedImage"), image);
        presenter.Run(() =>
        {
            var bindings = Array.CreateInstance(TextureResourceType, 1);
            bindings.SetValue(storageResource, 0);
            presenter.InvokeMethod("TransitionStageTextures", bindings, null);
            Assert.Empty(image.GetBarriers(ImageAccessState.GuestStorageAccess, PipelineStageFlags.ComputeShaderBit, null, guest: true).Barriers);
            presenter.InvokeMethod("ResetImageBindings");
        });
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NullTexture_ForAVolume_IsAThreeDimensionalView(bool storage)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var texture = new GuestDrawTexture(0, 1, 1, 0, 0, [], false, storage,
            Descriptor: [], Shape: new ShaderImageShape(true, false, storage, false, TextureNumericClass.Float));

        var resource = presenter.Run(() => AcquireTexture(presenter, texture));
        Assert.NotEqual(0UL, ((ImageView)GetFieldValue(resource, "View")).Handle);
        var request = RequestOf(resource);
        Assert.Equal(ImageViewType.Type3D, request.View.Type);
        presenter.Run(() => presenter.InvokeMethod("ResetImageBindings"));
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // A null descriptor of a one-dimensional image binds a one-dimensional placeholder: a 1D view cannot be taken from
    // a 2D image.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NullTexture_ForAOneDimensionalImage_IsAOneDimensionalView(bool storage)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var texture = new GuestDrawTexture(0, 1, 1, 0, 0, [], false, storage,
            Descriptor: [], Shape: new ShaderImageShape(false, false, storage, false, TextureNumericClass.Float) with { OneDimensional = true });

        var resource = presenter.Run(() => AcquireTexture(presenter, texture));
        Assert.NotEqual(0UL, ((ImageView)GetFieldValue(resource, "View")).Handle);
        var request = RequestOf(resource);
        Assert.Equal(ImageViewType.Type1D, request.View.Type);
        presenter.Run(() => presenter.InvokeMethod("ResetImageBindings"));
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    // A null descriptor of a multisampled image binds a placeholder with the samples the shader declares.
    [Fact]
    public void NullTexture_ForAMultisampledImage_IsMultisampled()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var texture = new GuestDrawTexture(0, 1, 1, 0, 0, [], false, false,
            Descriptor: [], Shape: new ShaderImageShape(false, false, false, false, TextureNumericClass.Float) with { Multisampled = true });

        var resource = presenter.Run(() => AcquireTexture(presenter, texture));
        var request = RequestOf(resource);
        var image = (CachedImage)GetFieldValue(resource, "CachedImage");
        Assert.Equal(request.Description.Samples, image.Backing.Samples);
        presenter.Run(() => presenter.InvokeMethod("ResetImageBindings"));
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void NullTexture_ForDepthReferenceSampling_IsADepthView()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var texture = new GuestDrawTexture(0, 1, 1, 0, 0, [], false, false,
            Descriptor: [], Shape: new ShaderImageShape(false, false, false, false, TextureNumericClass.Float) with { DepthCompare = true });

        var resource = presenter.Run(() => AcquireTexture(presenter, texture));
        Assert.NotEqual(0UL, ((ImageView)GetFieldValue(resource, "View")).Handle);
        var request = RequestOf(resource);
        Assert.Equal(Format.D32Sfloat, request.View.Format);
        presenter.Run(() => presenter.InvokeMethod("ResetImageBindings"));
        presenter.Harness.Finish();
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void ColorTarget_IsFoundInTheStoreAndBoundForTheDraw()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);

        var attachment = presenter.Run(() => presenter.InvokeMethod("DiscoverColorTarget", ColorTarget(address), false, false));
        Assert.NotNull(attachment);
        var imageIdentifier = (ResourceSlotIdentifier)GetFieldValue(attachment, "ImageIdentifier");
        var image = harness.Image(imageIdentifier);
        Assert.True(image.Binding.IsTarget);
        Assert.Equal(address, image.Description.Data.Address);
        Assert.Equal(new Extent3D(64, 64, 1), image.Description.Extent);
        Assert.Equal(Format.R8G8B8A8Unorm, image.Description.PixelFormat);

        presenter.Run(() => presenter.InvokeMethod("AcquireColorAttachment", attachment));
        Assert.NotEqual(0UL, ((ImageView)GetFieldValue(attachment, "View")).Handle);
        Assert.False((bool)GetFieldValue(attachment, "Clear"));
        Assert.Same(image, GetFieldValue(attachment, "Image"));

        presenter.Run(() => presenter.InvokeMethod("ResetImageBindings"));
        Assert.False(harness.Image(imageIdentifier).Binding.IsTarget);
        harness.Finish();
        harness.Shutdown();
    }

    [Fact]
    public void StageTextureTransitions_StaleScanRequiresEveryBindingToBeCurrent()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var first = Texture(harness.MapBacked(0x10000, ReadWrite));
        var second = Texture(harness.MapBacked(0x10000, ReadWrite));
        presenter.Run(() =>
        {
            var bindings = Array.CreateInstance(TextureResourceType, 2);
            bindings.SetValue(presenter.InvokeMethod("ResolveTexture", first), 0);
            var resource = presenter.InvokeMethod("ResolveTexture", second)!;
            bindings.SetValue(resource, 1);
            var scan = RecordingHostType.GetMethod("DistinctImageBindingsAreCurrent", InstanceMembers)!;
            bool Current() => (bool)scan.Invoke(presenter.RenderHost, [bindings, null])!;
            Assert.True(Current());
            var image = harness.Image((ResourceSlotIdentifier)GetFieldValue(resource, "ImageIdentifier"));
            image.Binding.NeedsRebind = true;
            Assert.False(Current());
            image.Binding.NeedsRebind = false;
            Assert.True(Current());
            presenter.InvokeMethod("ResetImageBindings");
        });
        harness.Shutdown();
    }

    [Fact]
    public void TargetSampledByItsOwnDraw_BindsTheTargetAsATexture()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var texture = Texture(address);

        presenter.Run(() =>
        {
            var resource = presenter.InvokeMethod("ResolveTexture", texture)!;
            var attachment = presenter.InvokeMethod("DiscoverColorTarget", ColorTarget(address), false, false)!;
            Assert.Equal(GetFieldValue(resource, "ImageIdentifier"), GetFieldValue(attachment, "ImageIdentifier"));
            var image = harness.Image((ResourceSlotIdentifier)GetFieldValue(resource, "ImageIdentifier"));
            Assert.True(image.Binding.IsBound);
            Assert.True(image.Binding.IsTarget);
            Assert.False(image.Binding.ShaderWrite);

            presenter.InvokeMethod("AcquireColorAttachment", attachment);

            var bindings = Array.CreateInstance(TextureResourceType, 1);
            bindings.SetValue(resource, 0);
            presenter.InvokeMethod("AcquireTextureViews", bindings, new List<GuestDrawTexture> { texture });
            presenter.InvokeMethod("RecordTextureTransitions", bindings);
            var bound = bindings.GetValue(0)!;
            Assert.NotEqual(0UL, ((ImageView)GetFieldValue(bound, "View")).Handle);
            Assert.NotEqual(0UL, ((Sampler)GetFieldValue(bound, "Sampler")).Handle);
            Assert.True(image.Uses.Texture);

            presenter.InvokeMethod("ResetImageBindings");
            Assert.False(image.Binding.IsBound);
            Assert.False(image.Binding.IsTarget);
        });
        harness.Finish();
        harness.Shutdown();
    }

    public enum StageBindingPattern
    {
        StorageThenSampled,
        SampledThenStorage,
        SampledTarget,
        SampledOnly,
    }

    [Theory]
    [InlineData(false, StageBindingPattern.StorageThenSampled)]
    [InlineData(true, StageBindingPattern.StorageThenSampled)]
    [InlineData(false, StageBindingPattern.SampledThenStorage)]
    [InlineData(true, StageBindingPattern.SampledThenStorage)]
    [InlineData(false, StageBindingPattern.SampledTarget)]
    [InlineData(true, StageBindingPattern.SampledTarget)]
    [InlineData(false, StageBindingPattern.SampledOnly)]
    [InlineData(true, StageBindingPattern.SampledOnly)]
    public void StageTextureTransitions_UseCurrentRecordingBindings(bool worker, StageBindingPattern pattern)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var address = presenter.Harness.MapBacked(0x10000, ReadWrite);

        presenter.Run(() =>
        {
            var acquired = AcquireTexture(presenter, Texture(address));
            var identifier = (ResourceSlotIdentifier)GetFieldValue(acquired, "ImageIdentifier");
            var image = (CachedImage)GetFieldValue(acquired, "CachedImage");
            var request = RequestOf(acquired);
            presenter.InvokeMethod("ResetImageBindings");
            image.Transition(ImageAccessState.GuestStorageAccess, null, presenter.Command);

            var previousWorker = presenter.GetField<bool>("_worker");
            var previousBuffer = presenter.GetField<RecordingBuffer?>("_workerBuffer");
            var previousHazards = presenter.GetField<SliceHazards?>("_hazards");
            var hazards = new SliceHazards();
            var shared = worker && pattern == StageBindingPattern.SampledOnly
                ? new ImageBindingState { IsBound = true, IsTarget = true, ForceGeneral = true, ShaderWrite = true }
                : default;
            image.Binding = shared;
            try
            {
                if (worker)
                {
                    presenter.SetField("_workerBuffer", presenter.Harness.Scheduler.Current);
                    presenter.SetField("_hazards", hazards);
                    presenter.SetField("_worker", true);
                    var host = presenter.RenderHost;
                    var reset = RecordingHostType.GetMethod("ResetImageBindings", InstanceMembers)!.CreateDelegate<Action>(host);
                    host.BindRenderTarget(identifier);
                    reset();
                    var start = GC.GetAllocatedBytesForCurrentThread();
                    host.BindRenderTarget(identifier);
                    reset();
                    Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - start);
                }

                var uses = pattern switch
                {
                    StageBindingPattern.StorageThenSampled => new[] { true, false },
                    StageBindingPattern.SampledThenStorage => new[] { false, true },
                    _ => new[] { false },
                };
                var bindings = Array.CreateInstance(TextureResourceType, uses.Length);
                for (var index = 0; index < uses.Length; index++)
                {
                    presenter.InvokeMethod("BindImage", identifier, uses[index]);
                    var binding = Activator.CreateInstance(TextureResourceType, true)!;
                    TextureResourceType.GetField("CachedImage")!.SetValue(binding, image);
                    TextureResourceType.GetField("ImageIdentifier")!.SetValue(binding, identifier);
                    SetRequest(binding, request);
                    TextureResourceType.GetField("IsStorage")!.SetValue(binding, uses[index]);
                    bindings.SetValue(binding, index);
                }

                if (pattern == StageBindingPattern.SampledTarget)
                {
                    presenter.InvokeMethod("BindRenderTarget", identifier);
                }

                // Exercise the stage path used by PushDescriptors, not the older draw-texture helper.
                presenter.InvokeMethod("TransitionStageTextures", bindings, null);
                if (worker)
                {
                    Assert.Equal(shared, image.Binding);
                }
                presenter.InvokeMethod("ResetImageBindings");

                // A subsequent read must still wait for writes from any binding in the previous stage.
                var view = request.View;
                var barriers = worker
                    ? hazards.Transition(image, AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, out _)
                    : image.GetBarriers(AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit,
                        new SubresourceRange(view.BaseLevel, view.LevelCount, view.BaseLayer, view.LayerCount)).Barriers;
                if (pattern == StageBindingPattern.SampledOnly)
                {
                    Assert.Empty(barriers);
                }
                else
                {
                    var expectedWrite = pattern == StageBindingPattern.SampledTarget
                        ? AccessFlags2.ColorAttachmentWriteBit : AccessFlags2.ShaderWriteBit;
                    var barrier = Assert.Single(barriers);
                    Assert.Equal(expectedWrite, barrier.SrcAccessMask & expectedWrite);
                    Assert.Equal(AccessFlags2.ShaderReadBit, barrier.DstAccessMask & AccessFlags2.ShaderReadBit);
                }
            }
            finally
            {
                presenter.InvokeMethod("ResetImageBindings");
                presenter.SetField("_worker", previousWorker);
                presenter.SetField("_workerBuffer", previousBuffer!);
                presenter.SetField("_hazards", previousHazards!);
                image.Binding = default;
            }
        });
    }

    [Fact]
    public void DepthTarget_AcquiresAViewWithoutAClear()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var region = harness.MapBacked(0x100000, ReadWrite);
        var words = RegisterWords.Depth(region, 64, 64, stencilBase: region + 0x80000);
        var target = new GuestDepthTarget(region, region, 64, 64, 3, 0, 1f, false, Registers: words);

        presenter.Run(() =>
        {
            var depth = presenter.InvokeMethod("DiscoverDepthTarget", target);
            Assert.NotNull(depth);
            var imageIdentifier = (ResourceSlotIdentifier)GetFieldValue(depth, "ImageIdentifier");
            Assert.True(harness.Image(imageIdentifier).Binding.IsTarget);
            Assert.Equal(Format.D32SfloatS8Uint, harness.Image(imageIdentifier).Description.PixelFormat);

            presenter.InvokeMethod("AcquireDepthAttachment", depth, new GuestDepthState(true, true, 7));
            Assert.NotEqual(0UL, ((ImageView)GetFieldValue(depth, "View")).Handle);
            Assert.False((bool)GetFieldValue(depth, "ClearDepth"));
            presenter.InvokeMethod("ResetImageBindings");
        });
        harness.Finish();
        harness.Shutdown();
    }

    [Fact]
    public void DepthTarget_ConsumesQueuedMetadataClearOnce()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var region = harness.MapBacked(0x100000, ReadWrite);
        var metadataAddress = region + 0x80000;
        var words = RegisterWords.Depth(region, 64, 64) with
        {
            ZInfo = 3u | (1u << 29),
            HtileBase = metadataAddress,
        };
        var target = new GuestDepthTarget(region, region, 64, 64, 3, 0, 0f, false,
            HtileAddress: metadataAddress, HtileAcceleration: true, MetadataClear: true, Registers: words);

        presenter.Run(() =>
        {
            var depth = presenter.InvokeMethod("DiscoverDepthTarget", target)!;
            presenter.InvokeMethod("AcquireDepthAttachment", depth, new GuestDepthState(true, false, 7));
            Assert.True((bool)GetFieldValue(depth, "ClearDepth"));
            Assert.Equal(0f, (float)GetFieldValue(depth, "ClearDepthValue"));
            Assert.False((bool)GetFieldValue(depth, "ClearStencil"));
            Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
            presenter.InvokeMethod("ResetImageBindings");

            depth = presenter.InvokeMethod("DiscoverDepthTarget", target with { MetadataClear = false })!;
            presenter.InvokeMethod("AcquireDepthAttachment", depth, new GuestDepthState(true, false, 7));
            Assert.False((bool)GetFieldValue(depth, "ClearDepth"));
            presenter.InvokeMethod("ResetImageBindings");
        });
        harness.Finish();
        harness.Shutdown();
    }

    // A colour target and a depth target over one memory are kept apart, and reads of the memory go to the one the GPU wrote
    // last (GuestImageCache.NewerKeptAlias). A depth bind whose registers neither clear nor write still writes when it loads
    // the clear of its HTile state; once that clear is consumed, the next such bind leaves the colour target the newer.
    [Fact]
    public void DepthTarget_AReadOnlyBindThatLoadsAnHtileClearWrites()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var htile = address + 0x10000;
        var color = AsColorTarget(LinearRequest(address, 256, Format.A2B10G10R10UnormPack32,
            GuestPixelFormat.Bits10_10_10_2UNorm, GuestImageType.Color2D, new Extent3D(64, 1, 1), 1, 4, 1));
        var depth = AsDepthTarget(LinearRequest(address, 256, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(64, 1, 1), 1, 4, 1), Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(htile, 0x100);
        var testOnly = new DepthStencilState(false, 0f, true, false, CompareOp.LessOrEqual, false, 0f, 1f, false, 0, false,
            StencilOperations.Default, default, StencilOperations.Default, default);

        presenter.Run(() =>
        {
            var images = harness.Images;
            CachedImage DrawColor()
            {
                var request = color;
                var identifier = images.FindImage(ref request);
                _ = images.AcquireColorTargetView(identifier, request);
                images.MarkGpuWritten(identifier);
                return harness.Image(identifier);
            }

            CachedImage BindDepth()
            {
                var request = depth;
                var identifier = images.FindImage(ref request);
                var resolution = new DepthTargetResolution(request, Format.D32Sfloat, 64, 1, 1, HasStencil: false, HasHtile: true,
                    address, 256, 0, 0, htile, 0x100, DepthClearEnabled: false, StencilClearEnabled: false, DepthWriteDisabled: true,
                    StencilWriteDisabled: true);
                var state = new DepthAttachmentState(new DepthTargetState(resolution, testOnly), identifier);
                _ = presenter.RenderHost.AcquireDepthAttachment(in state);
                return harness.Image(identifier);
            }

            // The first bind registers the HTile state, which starts cleared.
            var colorImage = DrawColor();
            var depthImage = BindDepth();
            Assert.Same(colorImage, depthImage.KeptAlias);
            Assert.True(depthImage.GpuWriteSequence > colorImage.GpuWriteSequence);

            Assert.Same(colorImage, DrawColor());
            Assert.Same(depthImage, BindDepth());
            Assert.True(colorImage.GpuWriteSequence > depthImage.GpuWriteSequence);
        });
        harness.Finish();
        harness.Shutdown();
    }

    // Binds layers of a three-layer depth array with an HTile, which starts without a pending clear.
    private static DepthAttachmentState BindDepthLayers(PresenterUnderTest presenter, ulong address, uint firstLayer, uint layerCount, bool clear = false)
    {
        var request = AsDepthTarget(LinearRequest(address, 3 * 256, Format.D32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(64, 1, 1), 3, 4, 1), Format.D32Sfloat);
        request.Description.Metadata.Kind = MetadataKind.Htile;
        request.Description.Metadata.Range = new GuestSpan(address + 0x10000, 0x300);
        request.Description.HtileClearMask = 0;
        request.View = request.View with { BaseLayer = firstLayer, LayerCount = layerCount };
        var identifier = presenter.Harness.Images.FindImage(ref request);
        var resolution = new DepthTargetResolution(request, Format.D32Sfloat, 64, 1, 1, HasStencil: false, HasHtile: true,
            address, 3 * 256, 0, 0, address + 0x10000, 0x300, DepthClearEnabled: clear, StencilClearEnabled: false,
            DepthWriteDisabled: false, StencilWriteDisabled: true);
        var state = new DepthStencilState(clear, 0f, true, true, CompareOp.LessOrEqual, false, 0f, 1f, false, 0, false,
            StencilOperations.Default, default, StencilOperations.Default, default);
        return new DepthAttachmentState(new DepthTargetState(resolution, state), identifier);
    }

    private static bool LoadsHtileClear(PresenterUnderTest presenter, ulong address, uint firstLayer, uint layerCount, bool clear = false)
    {
        var state = BindDepthLayers(presenter, address, firstLayer, layerCount, clear);
        return presenter.RenderHost.AcquireDepthAttachment(in state).MetadataClear;
    }

    // Both explicit and metadata clears end on the rendered layers alone.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, false, true)]
    public void DepthTarget_AnHtileClearEndsForEveryLayerItsPassRenders(bool atTheJoin, bool explicitClear = false, bool secondOnly = false)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ReadWrite);
        presenter.Run(() =>
        {
            if (explicitClear)
            {
                _ = LoadsHtileClear(presenter, address, 0, 1, clear: true);
                Assert.False(LoadsHtileClear(presenter, address, 1, 1));
            }
            else Assert.False(LoadsHtileClear(presenter, address, 0, 3));

            Assert.True(harness.Images.ClearMetadata(address + 0x10000));
            if (secondOnly) Assert.True(harness.Images.SetMetadataSlice(address + 0x10000, 0, false));
            if (explicitClear) _ = LoadsHtileClear(presenter, address, 0, 2, clear: true);
            else if (atTheJoin)
            {
                var bind = BindDepthLayers(presenter, address, 0, 3);
                var type = typeof(VulkanVideoPresenter).GetNestedType("SliceDepthClear", BindingFlags.NonPublic)!;
                var clear = Activator.CreateInstance(type)!;
                void Set(string name, object value) => type.GetField(name)!.SetValue(clear, value);
                Set("Image", bind.Image);
                Set("Expected", harness.Image(bind.Image));
                Set("View", bind.Target.Target.Request.View);
                Set("NativeView", harness.Image(bind.Image).GetOrCreateView(bind.Target.Target.Request.View));
                Set("Htile", bind.Target.Target.HtileAddress);
                Set("HasArea", true);
                Set("Width", 64u);
                Set("Height", 1u);
                Set("Layers", 2u);
                var clears = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(type))!;
                clears.Add(clear);
                presenter.InvokeMethod("ApplySliceDepthClears", clears);
            }
            else
            {
                Assert.True(LoadsHtileClear(presenter, address, 0, 2));
            }

            Assert.False(LoadsHtileClear(presenter, address, 1, 1));
            Assert.True(LoadsHtileClear(presenter, address, 2, 1));
        });
        harness.Finish();
        harness.Shutdown();
    }

    [Fact]
    public void StorageBinding_SelectsTheInstructionMipAboveTheDescriptorBase()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var storage = Sampled2D with { Storage = true };
        GuestDrawTexture Storage(uint mip, uint baseLevel = 0) => new(
            address, 64, 64, 0, 0, [], false, true, MipLevel: mip, BaseMipLevel: baseLevel,
            Descriptor: RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 64, baseLevel: baseLevel, lastLevel: 2, maxMip: 2), Shape: storage);

        presenter.Run(() =>
        {
            var level1 = AcquireTexture(presenter, Storage(1));
            var level1View = RequestOf(level1).View;
            Assert.Equal(1u, level1View.BaseLevel);
            Assert.Equal(1u, level1View.LevelCount);

            var level0 = AcquireTexture(presenter, Storage(0));
            Assert.Equal(0u, RequestOf(level0).View.BaseLevel);
            Assert.NotEqual(((ImageView)GetFieldValue(level0, "View")).Handle, ((ImageView)GetFieldValue(level1, "View")).Handle);

            var stacked = AcquireTexture(presenter, Storage(1, baseLevel: 1));
            Assert.Equal(2u, RequestOf(stacked).View.BaseLevel);

            using var fatal = new FatalScope();
            Assert.Throws<SchedulerFatalException>(() => AcquireTexture(presenter, Storage(3)));
            Assert.Contains("mip=3 levels=3", Assert.Single(fatal.Messages));
            presenter.InvokeMethod("ResetImageBindings");
        });
        harness.Finish();
        harness.Shutdown();
    }

    [Fact]
    public void AcquisitionThatEndsTheTick_RecordsIntoTheNewBuffer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        const uint width = 2048;
        const uint height = 1024;
        const ulong uploadBytes = width * height * 4;
        var address = harness.MapBacked(uploadBytes, ReadWrite);

        presenter.Run(() =>
        {
            var attachment = presenter.InvokeMethod("DiscoverColorTarget", ColorTarget(address, width, height), false, false)!;
            // Leave less than the upload at the end of the staging ring, owned by the current tick.
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            Assert.True(staging.TryMap(staging.Size - uploadBytes / 2, out _));
            staging.Commit();
            presenter.InvokeMethod("BeginBatchedGuestCommands");
            var tickBefore = harness.Scheduler.CurrentTick;
            var bufferBefore = harness.Scheduler.Current.Handle;

            presenter.InvokeMethod("AcquireColorAttachment", attachment);

            Assert.True(harness.Scheduler.CurrentTick > tickBefore);
            Assert.NotEqual(bufferBefore, harness.Scheduler.Current.Handle);
            Assert.True((bool)GetFieldValue(presenter.Instance, "_batchOpen"));
            Assert.Equal(harness.Scheduler.Current.Handle, ((CommandBuffer)presenter.InvokeMethod("BeginBatchedGuestCommands")!).Handle);
            presenter.InvokeMethod("ResetImageBindings");
        });
        harness.Finish();
        harness.Shutdown();
    }

    [Fact]
    public void LayeredAttachmentClear_ClearsEveryLayer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        const int sliceBytes = 64 * 64 * 4;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var pattern = new byte[2 * sliceBytes];
        Array.Fill(pattern, (byte)0xAB);
        harness.Write(address, pattern);
        CachedImage image = null!;

        presenter.Run(() =>
        {
            var attachment = presenter.InvokeMethod("DiscoverColorTarget", ColorTarget(address, sliceMax: 1), false, false)!;
            presenter.InvokeMethod("AcquireColorAttachment", attachment);
            image = harness.Image((ResourceSlotIdentifier)GetFieldValue(attachment, "ImageIdentifier"));
            Assert.Equal(2u, image.Backing.Layers);

            var extent = new Extent2D(64, 64);
            ClearColorAttachment(presenter, attachment, extent, 2, default);
            presenter.InvokeMethod("ResetImageBindings");
            harness.Scheduler.Finish();
        });

        var bytes = harness.ReadImageBytes(image);
        Assert.Equal(2 * sliceBytes, bytes.Length);
        Assert.All(bytes, value => Assert.Equal(0, value));
        harness.Shutdown();
    }

    [Fact]
    public void ColdScheduler_StartsRecordingBeforeTheFirstTargetLookup()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan, startScheduler: false);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        Assert.False(harness.Scheduler.Active);

        presenter.Run(() =>
        {
            var attachment = presenter.InvokeMethod("DiscoverColorTarget", ColorTarget(address), false, false);
            Assert.NotNull(attachment);
            Assert.True(harness.Scheduler.Active);
            presenter.InvokeMethod("AcquireColorAttachment", attachment);
            Assert.NotEqual(0UL, ((ImageView)GetFieldValue(attachment, "View")).Handle);
            presenter.InvokeMethod("ResetImageBindings");
        });
        harness.Finish();
        harness.Shutdown();
    }

    [Fact]
    public void ColdScheduler_StartsRecordingBeforeTheFirstTextureLookup()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan, startScheduler: false);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        Assert.False(harness.Scheduler.Active);

        presenter.Run(() =>
        {
            var bindings = (Array)presenter.InvokeMethod("ResolveDrawTextures", new List<GuestDrawTexture> { Texture(address) })!;
            Assert.True(harness.Scheduler.Active);
        });
        harness.Finish();
        harness.Shutdown();
    }

    [Fact]
    public void ConsecutiveLayerViews_UseDistinctAttachmentViews()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);

        presenter.Run(() =>
        {
            ImageView Bind(uint layer)
            {
                var attachment = presenter.InvokeMethod("DiscoverColorTarget", ColorTarget(address, sliceMax: layer, sliceStart: layer), false, false)!;
                presenter.InvokeMethod("AcquireColorAttachment", attachment);
                var view = (ImageView)GetFieldValue(attachment, "View");
                presenter.InvokeMethod("ResetImageBindings");
                return view;
            }

            var layer1 = Bind(1);
            var layer0 = Bind(0);
            var layer0Again = Bind(0);
            Assert.NotEqual(layer1.Handle, layer0.Handle);
            Assert.Equal(layer0.Handle, layer0Again.Handle);
        });
        harness.Finish();
        harness.Shutdown();
    }

    [Fact]
    public void ShutdownScheduler_ShutsTheImageStoreDownBeforeTheBufferStoreAndTheScheduler()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        presenter.Run(() =>
        {
            var attachment = presenter.InvokeMethod("DiscoverColorTarget", ColorTarget(address), false, false)!;
            presenter.InvokeMethod("AcquireColorAttachment", attachment);
            presenter.InvokeMethod("ResetImageBindings");
        });
        harness.Finish();
        Assert.Single(harness.ImagesInRange(address, 4));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));

        presenter.Run(() => presenter.InvokeMethod("ShutdownScheduler"));
        harness.MarkShutDown();

        Assert.Empty(harness.ImagesInRange(address, 4));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
        harness.Vulkan.AssertNoValidationMessages();
    }
}
