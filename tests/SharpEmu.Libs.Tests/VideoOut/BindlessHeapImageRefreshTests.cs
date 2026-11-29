// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

            const ulong oldView = 7;
            Invoke("WriteHeapImage", 0, index, new ImageView(oldView));
            var readerTick = scheduler.CurrentTick;
            Invoke("BindBindlessHeap", new CommandBuffer(scheduler.Current.Handle), PipelineBindPoint.Compute, default(PipelineLayout));
            if (deferredSubmission)
            {
                Assert.Equal(readerTick, scheduler.FlushDeferred([]));
            }

            Assert.Equal(0UL, device.ReadTimeline());
            Assert.Equal((index, oldView, 0UL), Assert.Single(writes.Updates));

            // The image was invalidated without changing the guest record. Its old view becomes null on refresh.
            ulong? releasedAt = null;
            image.DeferredErase = () => releasedAt = device.ReadTimeline();
            image.Registered = false;
            changed.Add(image);
            Invoke("RefreshChangedHeapImages");

            Assert.Equal(2, writes.Updates.Count);
            Assert.Equal((index, 0UL, readerTick), writes.Updates[1]);
            Assert.Equal(readerTick, releasedAt);
        }
        finally
        {
            handle.Free();
        }
    }

    private sealed class DescriptorWrites(FakeTickDevice device)
    {
        public List<(uint Index, ulong View, ulong CompletedTick)> Updates { get; } = [];

        public void Update(in WriteDescriptorSet write) =>
            Updates.Add((write.DstArrayElement, write.PImageInfo->ImageView.Handle, device.ReadTimeline()));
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
    }
}
