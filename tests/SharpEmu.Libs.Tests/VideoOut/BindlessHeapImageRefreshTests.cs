// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Core.Contexts;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe class BindlessHeapImageRefreshTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefreshKeepsADescriptorUntilItsReaderRetires(bool deferredSubmission)
        => ReplaceImageWhileReaderIsPending(deferredSubmission, revalidate: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RevalidationKeepsTheOldImageAndViewUntilTheReaderRetires(bool deferredSubmission)
        => ReplaceImageWhileReaderIsPending(deferredSubmission, revalidate: true);

    private static void ReplaceImageWhileReaderIsPending(bool deferredSubmission, bool revalidate)
    {
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        using var scheduler = SchedulingTestSupport.NewActiveScheduler(device);
        using var vk = new Vk(new DescriptorContext());
        var writes = new DescriptorWrites(device);
        var handle = GCHandle.Alloc(writes);
        try
        {
            var type = PresenterUnderTest.PresenterType;
            var presenter = RuntimeHelpers.GetUninitializedObject(type);
            const BindingFlags members = PresenterUnderTest.InstanceMembers;
            void Set(string name, object value) => type.GetField(name, members)!.SetValue(presenter, value);
            void Invoke(string name, params object[] args) => type.GetMethod(name, members)!.Invoke(presenter, args);

            Set("_vk", vk);
            Set("_device", new Device(GCHandle.ToIntPtr(handle)));
            Set("_scheduler", scheduler);
            Set("_heapSet", new DescriptorSet(1));
            Set("_heapClasses", new uint[BindlessHeap.ClassWords]);
            var image = (CachedImage)RuntimeHelpers.GetUninitializedObject(typeof(CachedImage));
            typeof(CachedImage).GetField(nameof(CachedImage.Backing))!.SetValue(image, new ImageBacking { Handle = new Image(6) });
            var imageType = typeof(CachedImage);
            var imageDevice = (GpuDeviceInfo)RuntimeHelpers.GetUninitializedObject(typeof(GpuDeviceInfo));
            typeof(GpuDeviceInfo).GetField("<Vk>k__BackingField", members)!.SetValue(imageDevice, vk);
            typeof(GpuDeviceInfo).GetField("<Device>k__BackingField", members)!.SetValue(imageDevice, new Device(GCHandle.ToIntPtr(handle)));
            imageType.GetField("_device", members)!.SetValue(image, imageDevice);
            imageType.GetField("_scheduler", members)!.SetValue(image, scheduler);
            const ulong oldView = 7;
            imageType.GetField(nameof(CachedImage.Views))!.SetValue(image, new List<CachedImageView> { new(default, new ImageView(oldView)) });
            image.Registered = true;
            var entryType = type.GetNestedType("HeapEntry", BindingFlags.NonPublic)!;
            var entry = Activator.CreateInstance(entryType, nonPublic: true)!;
            const uint index = 4;
            entryType.GetField("Index")!.SetValue(entry, index);
            entryType.GetField("Image")!.SetValue(entry, image);
            var heapEntries = (IDictionary)Activator.CreateInstance(type.GetField("_heapEntries", members)!.FieldType)!;
            heapEntries.Add((0, index), entry);
            Set("_heapEntries", heapEntries);

            var byImageType = type.GetField("_heapEntriesByImage", members)!.FieldType;
            var byImage = (IDictionary)Activator.CreateInstance(byImageType)!;
            var entries = (IList)Activator.CreateInstance(byImageType.GenericTypeArguments[1])!;
            _ = entries.Add(entry);
            byImage.Add(image, entries);
            Set("_heapEntriesByImage", byImage);
            var changed = new HashSet<CachedImage>();
            Set("_heapChangedImages", changed);

            Invoke("WriteHeapImage", entry, new ImageView(oldView), nameof(RefreshKeepsADescriptorUntilItsReaderRetires));
            var readerTick = scheduler.CurrentTick;
            Invoke("BindBindlessHeap", new CommandBuffer(scheduler.Current.Handle), PipelineBindPoint.Compute, default(PipelineLayout));
            if (deferredSubmission)
            {
                Assert.Equal(readerTick, scheduler.FlushDeferred([]));
            }

            Assert.Equal(0UL, device.ReadTimeline());
            Assert.Equal((index, oldView, 0UL), Assert.Single(writes.Updates));

            image.DeferredErase = image.Dispose;
            image.Registered = false;
            if (revalidate)
            {
                var cache = (GuestImageCache)RuntimeHelpers.GetUninitializedObject(typeof(GuestImageCache));
                typeof(GuestImageCache).GetField("_lock", members)!.SetValue(cache, new SpinReadWriteLock());
                typeof(GuestImageCache).GetField("_slots", members)!.SetValue(cache, new SlotTable<CachedImage>());
                Set("_imageCache", cache);
                typeof(BindlessHeapImageRefreshTests).GetMethod(nameof(Revalidate), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(entryType).Invoke(null, [presenter, entry]);

                Assert.Equal((index, 0UL, 0UL), writes.Updates[1]);
                Assert.True(image.Backing.Exists);
                Assert.Empty(writes.Destroyed);
                if (deferredSubmission)
                {
                    scheduler.SubmitDeferred();
                    // The release waits for the tick open when the record changed, at or after the reader's tick.
                    scheduler.Flush();
                }
                else
                    Assert.Equal(readerTick, scheduler.Flush());
                scheduler.RunCompletedOperations();
            }
            else
            {
                changed.Add(image);
                Invoke("RefreshChangedHeapImages");
                Assert.Equal((index, 0UL, readerTick), writes.Updates[1]);
            }

            Assert.False(image.Backing.Exists);
            Assert.Equal(new[] { oldView, 6UL }, writes.Destroyed.Select(destroyed => destroyed.Handle));
            Assert.All(writes.Destroyed, destroyed => Assert.True(destroyed.CompletedTick >= readerTick));
        }
        finally
        {
            handle.Free();
        }
    }

    private delegate bool RevalidateEntry<TEntry>(TEntry entry, ReadOnlySpan<uint> words);

    private static void Revalidate<TEntry>(object presenter, TEntry entry)
    {
        var method = PresenterUnderTest.PresenterType.GetMethod("RevalidateHeapEntry", PresenterUnderTest.InstanceMembers)!;
        var revalidate = method.CreateDelegate<RevalidateEntry<TEntry>>(presenter);
        Assert.True(revalidate(entry, [0]));
    }

    private sealed class DescriptorWrites(FakeTickDevice device)
    {
        public List<(uint Index, ulong View, ulong CompletedTick)> Updates { get; } = [];
        public List<(ulong Handle, ulong CompletedTick)> Destroyed { get; } = [];

        public void Update(in WriteDescriptorSet write) =>
            Updates.Add((write.DstArrayElement, write.PImageInfo->ImageView.Handle, device.ReadTimeline()));

        public void Destroy(ulong handle) => Destroyed.Add((handle, device.ReadTimeline()));
    }

    private sealed class DescriptorContext : INativeContext
    {
        public nint GetProcAddress(string proc, int? slot = null) =>
            TryGetProcAddress(proc, out var address, slot) ? address : throw new EntryPointNotFoundException(proc);

        public bool TryGetProcAddress(string proc, out nint address, int? slot = null)
        {
            address = proc switch
            {
                "vkCmdBindDescriptorSets" => (nint)(delegate* unmanaged<CommandBuffer, PipelineBindPoint, PipelineLayout, uint, uint, DescriptorSet*, uint, uint*, void>)&Bind,
                "vkUpdateDescriptorSets" => (nint)(delegate* unmanaged<Device, uint, WriteDescriptorSet*, uint, CopyDescriptorSet*, void>)&Update,
                "vkDestroyImageView" => (nint)(delegate* unmanaged<Device, ImageView, AllocationCallbacks*, void>)&DestroyView,
                "vkDestroyImage" => (nint)(delegate* unmanaged<Device, Image, AllocationCallbacks*, void>)&DestroyImage,
                _ => 0,
            };
            return address != 0;
        }

        public void Dispose() { }

        [UnmanagedCallersOnly]
        private static void Bind(CommandBuffer command, PipelineBindPoint point, PipelineLayout layout, uint first, uint count,
            DescriptorSet* sets, uint offsetCount, uint* offsets) { }

        [UnmanagedCallersOnly]
        private static void Update(Device device, uint count, WriteDescriptorSet* writes, uint copyCount, CopyDescriptorSet* copies)
        {
            var target = (DescriptorWrites)GCHandle.FromIntPtr(device.Handle).Target!;
            for (var index = 0; index < count; index++)
            {
                target.Update(in writes[index]);
            }
        }

        [UnmanagedCallersOnly]
        private static void DestroyView(Device device, ImageView view, AllocationCallbacks* allocator) =>
            ((DescriptorWrites)GCHandle.FromIntPtr(device.Handle).Target!).Destroy(view.Handle);

        [UnmanagedCallersOnly]
        private static void DestroyImage(Device device, Image image, AllocationCallbacks* allocator) =>
            ((DescriptorWrites)GCHandle.FromIntPtr(device.Handle).Target!).Destroy(image.Handle);
    }
}
