// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;
using Xunit;
using ImageKey = (SharpEmu.Libs.Gpu.Buffers.ResourceSlotIdentifier Image, SharpEmu.Libs.Gpu.Images.ImageRole Role, SharpEmu.Libs.Gpu.Images.ImageViewDescription View);

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class StagePreparationRetirementTests
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, Members)!;
    private static object Get(object target, string name) => Field(target, name).GetValue(target)!;
    private static void Set(object target, string name, object? value) => Field(target, name).SetValue(target, value);
    private static object? Call(object target, string name, params object[] args) =>
        target.GetType().GetMethod(name, Members)!.Invoke(target, args);

    [Fact]
    public async Task RetirementDuringWorkerMemoRecaptureRejectsTheClearedBinding()
    {
        // Supply only the CPU-side state used by capture and freshness. They make no Vulkan calls.
        var hostType = typeof(VulkanVideoPresenter).GetNestedType("RecordingHost", BindingFlags.NonPublic)!;
        var worker = RuntimeHelpers.GetUninitializedObject(hostType);
        Set(worker, "_worker", true);
        Set(worker, "_contentWords", new uint[16]);
        var scheduler = RuntimeHelpers.GetUninitializedObject(typeof(SubmissionScheduler));
        Set(scheduler, "_timeline", new TickTimeline(null!));
        Set(worker, "_scheduler", scheduler);
        var buffers = RuntimeHelpers.GetUninitializedObject(typeof(GuestBufferCache));
        Set(buffers, "_registry", RuntimeHelpers.GetUninitializedObject(Field(buffers, "_registry").FieldType));
        Set(worker, "_bufferCache", buffers);
        var cache = RuntimeHelpers.GetUninitializedObject(typeof(GuestImageCache));
        var gate = new SpinReadWriteLock();
        var slots = new SlotTable<CachedImage>();
        Set(cache, "_lock", gate);
        Set(cache, "_slots", slots);
        Set(cache, "_lookupGeneration", 1UL);
        Set(worker, "_imageCache", cache);

        var image = (CachedImage)RuntimeHelpers.GetUninitializedObject(typeof(CachedImage));
        image.Description.Data = new GuestSpan(0x10000, 4096);
        image.Registered = true;
        var id = slots.Insert(image);
        var textureType = typeof(VulkanVideoPresenter).GetNestedType("TextureResource", BindingFlags.NonPublic)!;
        var texture = Activator.CreateInstance(textureType)!;
        Set(texture, "ImageIdentifier", id);
        Call(texture, "ReplaceRequest", new ImageRequest { Description = image.Description });
        var stage = Activator.CreateInstance(hostType.GetNestedType("PreparedStageBindings", BindingFlags.NonPublic)!)!;
        var descriptors = stage.GetType().GetProperty("Descriptors", Members)!.GetValue(stage)!;
        var textures = Array.CreateInstance(textureType, 1);
        textures.SetValue(texture, 0);
        Set(descriptors, "Images", textures);
        var set = Activator.CreateInstance(typeof(VulkanVideoPresenter).GetNestedType("StagePreparationSet", BindingFlags.NonPublic)!)!;
        var snapshot = new ResourceSnapshot { Images = [new uint[8]] };
        void Capture() => Call(worker, "NoteStagePreparation", set, stage, snapshot, 0x1000UL);
        Capture();
        Capture();
        var memo = Get(set, "Last");
        var outstanding = ((Array)Get(memo, "Textures")).GetValue(0)!;
        Assert.Same(Get(texture, "RequestSource"), Get(outstanding, "RequestSource"));
        Assert.True((bool)Call(worker, "IsFreshStagePreparation", memo)!);

        // A recording looks at the images of a memo once, its join at what came since. The next recording looks again.
        void Record() => Set(worker, "_segment", Activator.CreateInstance(typeof(VulkanVideoPresenter).GetNestedType("SliceSegment", BindingFlags.NonPublic)!, nonPublic: true)!);
        Set(cache, "_lookupEvents", Array.CreateInstance(Field(cache, "_lookupEvents").FieldType.GetElementType()!, 64));
        Set(cache, "_lookupGeneration", 2UL);
        Record();
        Assert.True((bool)Call(worker, "IsFreshStagePreparation", memo)!);
        image.Registered = false;
        Set(cache, "_lookupGeneration", 3UL);
        Assert.True((bool)Call(worker, "IsFreshStagePreparation", memo)!);
        Record();
        Assert.False((bool)Call(worker, "IsFreshStagePreparation", memo)!);
        image.Registered = true;
        Set(worker, "_segment", null);
        Call(memo, "Invalidate");

        // Two previous submissions hold the same memo-owned binding. The first retires before
        // recapture, the second after CopyBindingFrom and before RememberedRange can finish.
        var render = RuntimeHelpers.GetUninitializedObject(hostType);
        Call(render, "ReturnTextureResource", outstanding);
        Assert.Null(Get(outstanding, "Preparation"));
        Task recapture;
        using (gate.Hold())
        {
            recapture = Task.Run(Capture);
            Assert.True(SpinWait.SpinUntil(() => ReferenceEquals(Get(outstanding, "Preparation"), memo), TimeSpan.FromSeconds(5)));
            Call(render, "ReturnTextureResource", outstanding);
        }
        await recapture;
        Assert.True((bool)Get(memo, "Valid"));
        Assert.Equal(ResourceSlotIdentifier.Invalid, (ResourceSlotIdentifier)Get(outstanding, "ImageIdentifier"));
        Assert.False((bool)Call(worker, "IsFreshStagePreparation", memo)!);
    }

    // The end of a preparation returns the bindings it rented, once each, and leaves a memo's own binding and the empty
    // slots of a preparation that failed halfway alone.
    [Fact]
    public void TheEndOfAPreparationReturnsItsPooledBindings()
    {
        var hostType = PresenterUnderTest.RecordingHostType;
        var host = RuntimeHelpers.GetUninitializedObject(hostType);
        var spareStages = hostType.GetField("_spareStages", Members)!;
        spareStages.SetValue(host, Activator.CreateInstance(spareStages.FieldType));
        var rented = Call(host, "RentTextureResource")!;
        Set(rented, "Address", 0x1000UL);
        var memoized = Activator.CreateInstance(rented.GetType())!;
        Set(memoized, "Address", 0x2000UL);
        var stage = Activator.CreateInstance(hostType.GetNestedType("PreparedStageBindings", BindingFlags.NonPublic)!)!;
        var textures = Array.CreateInstance(rented.GetType(), 4);
        textures.SetValue(rented, 0);
        textures.SetValue(memoized, 1);
        textures.SetValue(rented, 2);
        Set(stage.GetType().GetProperty("Descriptors", Members)!.GetValue(stage)!, "Images", textures);

        Call(host, "ReturnStageScratch", stage);

        Assert.Equal(0UL, Get(rented, "Address"));
        Assert.Equal(0x2000UL, Get(memoized, "Address"));
        Assert.Same(rented, Call(host, "RentTextureResource"));
        Assert.NotSame(rented, Call(host, "RentTextureResource"));
    }

    private sealed class ImageLookupComparer : IEqualityComparer<ImageKey>
    {
        public Action? OnLookup;
        public bool Equals(ImageKey x, ImageKey y) => x.Equals(y);

        public int GetHashCode(ImageKey key)
        {
            Interlocked.Exchange(ref OnLookup, null)?.Invoke();
            return key.GetHashCode();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetirementDuringWarmImageInsertionPreservesTheRecordedRequest(bool seedSameUse)
    {
        var presenter = typeof(VulkanVideoPresenter);
        var host = PresenterUnderTest.RecordingHostType;
        static object NewNested(Type parent, string name) =>
            Activator.CreateInstance(parent.GetNestedType(name, BindingFlags.NonPublic)!, nonPublic: true)!;
        var worker = RuntimeHelpers.GetUninitializedObject(host);
        PresenterUnderTest.AttachIdleCommandStream(worker);
        var render = RuntimeHelpers.GetUninitializedObject(host);
        var cache = (GuestImageCache)RuntimeHelpers.GetUninitializedObject(typeof(GuestImageCache));
        var slots = new SlotTable<CachedImage>();
        Set(cache, "_lock", new SpinReadWriteLock());
        Set(cache, "_slots", slots);
        Set(worker, "_worker", true);
        Set(worker, "_contentWords", new uint[16]);
        Set(worker, "_imageCache", cache);

        var image = (CachedImage)RuntimeHelpers.GetUninitializedObject(typeof(CachedImage));
        image.Registered = true;
        image.Description.Data = new GuestSpan(0x10000, 4096);
        Set(image, "Backing", new ImageBacking { Handle = new Image(77) });
        var id = slots.Insert(image);
        var request = new ImageRequest(image.Description, ImageViewDescription.Default, ImageRole.Texture)
        {
            TraceTextureDescriptor = "original"
        };
        // Only the sampled request contains this DCC range. The registered owner does not.
        request.Description.Metadata.Range = new GuestSpan(0x84000, 4096);
        request.Description.Metadata.Kind = MetadataKind.Dcc;
        var texture = NewNested(presenter, "TextureResource");
        Set(texture, "ImageIdentifier", id);
        Set(texture, "CachedImage", image);
        Set(texture, "Image", image.Backing.Handle);
        Set(texture, "View", new ImageView(99));
        Call(texture, "ReplaceRequest", request);

        var stage = NewNested(host, "PreparedStageBindings");
        var descriptors = stage.GetType().GetProperty("Descriptors", Members)!.GetValue(stage)!;
        var bindings = Array.CreateInstance(texture.GetType(), 1);
        bindings.SetValue(texture, 0);
        Set(descriptors, "Images", bindings);
        Set(stage, "_program", new ShaderProgramInfo
        {
            Resources = new SpecializedResourceInfo { Info = new ShaderResourceInfo { Images = [new ImageResource()] } }
        });
        stage.GetType().GetProperty("Memoized", Members)!.SetValue(stage, true);
        var memo = NewNested(presenter, "StagePreparationMemo");
        Set(memo, "Textures", bindings);
        Set(memo, "Valid", true);
        stage.GetType().GetProperty("Memo", Members)!.SetValue(stage, memo);
        Set(texture, "Preparation", memo);

        // Each recording holds the use itself, once.
        for (var recording = 0; recording < 2; recording++)
        {
            var recorded = NewNested(presenter, "SliceSegment");
            Set(worker, "_segment", recorded);
            Call(worker, "BindImages", stage);
            Call(worker, "BindImages", stage);
            Assert.Single((List<ImageSliceUse>)Get(Get(recorded, "Requests"), "Images"));
        }

        var segment = NewNested(presenter, "SliceSegment");
        Set(worker, "_segment", segment);
        var requests = Get(segment, "Requests");
        var comparer = new ImageLookupComparer();
        Set(requests, "_imageIndex", new Dictionary<ImageKey, int>(16, comparer));
        if (seedSameUse) Call(requests, "AddImage", new ImageSliceUse(id, image, request));
        Call(memo, "Invalidate");

        var keyed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(15);
        comparer.OnLookup = () =>
        {
            keyed.SetResult();
            Assert.True(resume.Wait(timeout));
        };
        var bind = Task.Run(() => Call(worker, "BindImages", stage));
        try
        {
            // The worker has built its dictionary key. Retire the same binding before it compares or retains the use.
            Assert.Same(keyed.Task, await Task.WhenAny(keyed.Task, bind).WaitAsync(timeout));
            Call(render, "ReturnTextureResource", texture);
            Assert.Equal(ResourceSlotIdentifier.Invalid, (ResourceSlotIdentifier)Get(texture, "ImageIdentifier"));
        }
        finally
        {
            resume.Set();
            await bind;
        }

        Set(cache, "_metadataEvents", new (long, ulong, ulong, bool, bool)[1024]);
        Set(cache, "_metadataGeneration", 1L);
        Call(cache, "AppendMetadataEvent", request.Description.Metadata.Range.Address, 0UL, false, false);
        var uses = (List<ImageSliceUse>)Get(requests, "Images");
        Assert.False(cache.ValidateSliceImages(uses, 0UL, 1L));
        var retained = Assert.Single(uses);
        Assert.Equal(id, retained.Image);
        Assert.Same(image, retained.Expected);
        Assert.Equal(request.Description.Metadata.Range, retained.Request.Description.Metadata.Range);
        Assert.Equal(request.View, retained.Request.View);
        Assert.Equal(request.TraceTextureDescriptor, retained.Request.TraceTextureDescriptor);
    }
}
