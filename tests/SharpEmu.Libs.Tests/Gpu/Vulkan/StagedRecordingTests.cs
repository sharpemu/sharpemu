// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Silk.NET.Core;
using Silk.NET.Core.Contexts;
using Silk.NET.Vulkan;
using Xunit;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// SHARPEMU_STAGED_RECORD: the render thread's vkCmd* calls on the scheduler's command buffer are made by the record
// thread, in the order they were made, with the arguments as they were at the call.
[Collection(SchedulingStateCollection.Name)]
public sealed unsafe class StagedRecordingTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>, IDisposable
{
    private static readonly nint Staged = 0x5100;
    private static readonly nint Other = 0x5200;
    private readonly int _previousMode = StagedRecording.Mode;

    public void Dispose()
    {
        StagedRecording.Stop();
        StagedRecording.Mode = _previousMode;
        Probe.BeginGate = null;
    }

    private static Vk StagedVk()
    {
        StagedRecording.Stop();
        StagedRecording.Mode = 1;
        Probe.Calls.Clear();
        return StagedRecording.Create(new NoContext(), Probe.Resolve);
    }

    [Fact]
    public void CommandsOnTheStagedBufferAreMadeOnTheRecordThreadInOrder()
    {
        var vk = StagedVk();
        var command = new CommandBuffer(Staged);
        Assert.True(StagedRecording.BeginBuffer(Staged, CommandBufferUsageFlags.OneTimeSubmitBit));
        vk.CmdBindPipeline(command, PipelineBindPoint.Compute, new Pipeline(0x77));
        var push = stackalloc uint[] { 1, 2, 3, 4 };
        vk.CmdPushConstants(command, new PipelineLayout(0x88), ShaderStageFlags.ComputeBit, 16, 16, push);
        vk.CmdDispatch(command, 3, 2, 1);
        vk.CmdSetDepthTestEnable(command, true);
        vk.CmdSetDepthCompareOp(command, CompareOp.GreaterOrEqual);
        var regions = stackalloc BufferCopy[] { new(1, 2, 3), new(10, 20, 30) };
        vk.CmdCopyBuffer(command, new VkBuffer(0x10), new VkBuffer(0x20), 2, regions);
        var color = new ClearColorValue(0.5f, 0.25f, 0.125f, 1f);
        var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
        vk.CmdClearColorImage(command, new Image(0x30), ImageLayout.General, &color, 1, &range);
        Assert.True(StagedRecording.EndBuffer(Staged));
        StagedRecording.WaitIdle();

        var calls = Probe.Calls.ToArray();
        Assert.Equal(
            new[] { "vkBeginCommandBuffer", "vkCmdBindPipeline", "vkCmdPushConstants", "vkCmdDispatch", "vkCmdSetDepthTestEnable", "vkCmdSetDepthCompareOp",
                "vkCmdCopyBuffer", "vkCmdClearColorImage", "vkEndCommandBuffer" },
            calls.Select(call => call.Name));
        Assert.All(calls, call => Assert.NotEqual(Environment.CurrentManagedThreadId, call.Thread));
        Assert.All(calls, call => Assert.Equal(Staged, call.Command));
        Assert.Equal(new ulong[] { (ulong)CommandBufferUsageFlags.OneTimeSubmitBit }, calls[0].Values);
        Assert.Equal(new ulong[] { (ulong)PipelineBindPoint.Compute, 0x77UL }, calls[1].Values);
        Assert.Equal(new ulong[] { 0x88UL, (ulong)ShaderStageFlags.ComputeBit, 16UL, 16UL, 1, 2, 3, 4 }, calls[2].Values);
        Assert.Equal(new ulong[] { 3UL, 2, 1 }, calls[3].Values);
        Assert.Equal(new ulong[] { 1UL }, calls[4].Values);
        Assert.Equal(new ulong[] { (ulong)CompareOp.GreaterOrEqual }, calls[5].Values);
        Assert.Equal(new ulong[] { 0x10UL, 0x20, 2, 1, 2, 3, 10, 20, 30 }, calls[6].Values);
        Assert.Equal(new ulong[] { 0x30UL, (ulong)ImageLayout.General, BitConverter.SingleToUInt32Bits(0.5f), BitConverter.SingleToUInt32Bits(0.25f),
            BitConverter.SingleToUInt32Bits(0.125f), BitConverter.SingleToUInt32Bits(1f), 1, (ulong)ImageAspectFlags.ColorBit, 0, 1, 0, 1 }, calls[7].Values);
    }

    [Fact]
    public void PointedToArgumentsAreCopiedWhenTheCallIsMade()
    {
        var vk = StagedVk();
        var command = new CommandBuffer(Staged);
        // The record thread stops in vkBeginCommandBuffer until the caller has changed every array it passed.
        using var gate = new ManualResetEventSlim(false);
        Probe.BeginGate = gate;
        Assert.True(StagedRecording.BeginBuffer(Staged, CommandBufferUsageFlags.OneTimeSubmitBit));
        var barriers = stackalloc ImageMemoryBarrier2[2];
        barriers[0] = new ImageMemoryBarrier2 { SType = StructureType.ImageMemoryBarrier2, Image = new Image(0x41), NewLayout = ImageLayout.General };
        barriers[1] = new ImageMemoryBarrier2 { SType = StructureType.ImageMemoryBarrier2, Image = new Image(0x42), NewLayout = ImageLayout.TransferSrcOptimal };
        var dependency = new DependencyInfo { SType = StructureType.DependencyInfo, ImageMemoryBarrierCount = 2, PImageMemoryBarriers = barriers };
        vk.CmdPipelineBarrier2(command, &dependency);
        var attachments = stackalloc RenderingAttachmentInfo[2];
        attachments[0] = new RenderingAttachmentInfo { SType = StructureType.RenderingAttachmentInfo, ImageView = new ImageView(0x51), LoadOp = AttachmentLoadOp.Load };
        attachments[1] = new RenderingAttachmentInfo { SType = StructureType.RenderingAttachmentInfo, ImageView = new ImageView(0x52), LoadOp = AttachmentLoadOp.Clear };
        var depth = new RenderingAttachmentInfo { SType = StructureType.RenderingAttachmentInfo, ImageView = new ImageView(0x53) };
        var rendering = new RenderingInfo
        {
            SType = StructureType.RenderingInfo,
            RenderArea = new Rect2D(new Offset2D(0, 0), new Extent2D(64, 32)),
            LayerCount = 1,
            ColorAttachmentCount = 2,
            PColorAttachments = attachments,
            PDepthAttachment = &depth,
        };
        vk.CmdBeginRendering(command, &rendering);
        var images = stackalloc DescriptorImageInfo[] { new(default, new ImageView(0x61), ImageLayout.General) };
        var buffers = stackalloc DescriptorBufferInfo[] { new(new VkBuffer(0x62), 8, 256), new(new VkBuffer(0x63), 0, 64) };
        var writes = stackalloc WriteDescriptorSet[2];
        writes[0] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = images };
        writes[1] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstBinding = 2, DescriptorCount = 2, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = buffers };
        var pushDescriptors = new Silk.NET.Vulkan.Extensions.KHR.KhrPushDescriptor(StagedContextOf(vk));
        pushDescriptors.CmdPushDescriptorSet(command, PipelineBindPoint.Graphics, new PipelineLayout(0x99), 0, 2, writes);

        // Everything the calls pointed to changes before the record thread makes them.
        barriers[0].Image = default;
        barriers[1].NewLayout = ImageLayout.Undefined;
        dependency.ImageMemoryBarrierCount = 0;
        attachments[1].ImageView = default;
        depth.ImageView = default;
        rendering.ColorAttachmentCount = 0;
        images[0].ImageView = default;
        buffers[1].Range = 0;
        writes[1].DescriptorCount = 0;
        gate.Set();
        StagedRecording.WaitIdle();

        var calls = Probe.Calls.ToArray();
        Assert.Equal(new[] { "vkBeginCommandBuffer", "vkCmdPipelineBarrier2", "vkCmdBeginRendering", "vkCmdPushDescriptorSetKHR" }, calls.Select(call => call.Name));
        Assert.Equal(new ulong[] { 2UL, 0x41, (ulong)ImageLayout.General, 0x42, (ulong)ImageLayout.TransferSrcOptimal }, calls[1].Values);
        Assert.Equal(new ulong[] { 64UL, 32, 2, 0x51, (ulong)AttachmentLoadOp.Load, 0x52, (ulong)AttachmentLoadOp.Clear, 1, 0x53, 0 }, calls[2].Values);
        Assert.Equal(new ulong[] { (ulong)PipelineBindPoint.Graphics, 0x99, 2, 1, (ulong)DescriptorType.StorageImage, 1, 0x61, 2, (ulong)DescriptorType.StorageBuffer, 2, 0x62, 8, 256, 0x63, 0, 64 },
            calls[3].Values);
    }

    [Fact]
    public void OtherCommandBuffersAreRecordedAtOnceOnTheCallingThread()
    {
        var vk = StagedVk();
        Assert.True(StagedRecording.BeginBuffer(Staged, CommandBufferUsageFlags.OneTimeSubmitBit));
        StagedRecording.WaitIdle();
        Probe.Calls.Clear();
        vk.CmdDispatch(new CommandBuffer(Other), 7, 8, 9);
        var call = Assert.Single(Probe.Calls);
        Assert.Equal(("vkCmdDispatch", Other, Environment.CurrentManagedThreadId), (call.Name, call.Command, call.Thread));
        Assert.Equal(new ulong[] { 7UL, 8, 9 }, call.Values);
        Assert.True(StagedRecording.EndBuffer(Staged));
    }

    [Fact]
    public void AnActionRunsAfterEveryCallMadeBeforeIt()
    {
        var vk = StagedVk();
        var command = new CommandBuffer(Staged);
        var seen = new List<int>();
        Assert.True(StagedRecording.BeginBuffer(Staged, CommandBufferUsageFlags.OneTimeSubmitBit));
        for (var index = 0; index < 1000; index++)
        {
            vk.CmdDispatch(command, (uint)index, 1, 1);
            if (index % 100 == 99)
            {
                StagedRecording.Run(() => seen.Add(Probe.Calls.Count));
            }
        }

        Assert.True(StagedRecording.EndBuffer(Staged));
        StagedRecording.WaitIdle();
        // vkBeginCommandBuffer, then 100 dispatches before each action.
        Assert.Equal(Enumerable.Range(1, 10).Select(index => 1 + 100 * index), seen);
        Assert.Equal(Enumerable.Range(0, 1000).Select(index => (ulong)index), Probe.Calls.Where(call => call.Name == "vkCmdDispatch").Select(call => call.Values[0]));
        Assert.Null(StagedRecording.Failure);
    }

    [Fact]
    public void ABarrierWithAChainIsMadeOnTheCallingThreadAfterEverythingBeforeIt()
    {
        var vk = StagedVk();
        var command = new CommandBuffer(Staged);
        Assert.True(StagedRecording.BeginBuffer(Staged, CommandBufferUsageFlags.OneTimeSubmitBit));
        vk.CmdDispatch(command, 1, 1, 1);
        var chained = new MemoryBarrier2 { SType = StructureType.MemoryBarrier2 };
        var barrier = new MemoryBarrier2 { SType = StructureType.MemoryBarrier2, PNext = &chained };
        var dependency = new DependencyInfo { SType = StructureType.DependencyInfo, MemoryBarrierCount = 1, PMemoryBarriers = &barrier };
        vk.CmdPipelineBarrier2(command, &dependency);
        vk.CmdDispatch(command, 2, 1, 1);
        Assert.True(StagedRecording.EndBuffer(Staged));
        StagedRecording.WaitIdle();

        var calls = Probe.Calls.ToArray();
        Assert.Equal(new[] { "vkBeginCommandBuffer", "vkCmdDispatch", "vkCmdPipelineBarrier2", "vkCmdDispatch", "vkEndCommandBuffer" }, calls.Select(call => call.Name));
        Assert.Equal(Environment.CurrentManagedThreadId, calls[2].Thread);
        Assert.NotEqual(Environment.CurrentManagedThreadId, calls[3].Thread);
    }

    // An upscaler SDK (DLSS, FSR, XeSS) records into the staged buffer with its own driver entry points. Without the
    // direct scope its call reaches the driver before the staged calls made ahead of it; inside the scope it comes
    // after them, and the stream continues after it.
    [Fact]
    public void AnOutsideLibraryRecordsAfterEveryStagedCallBeforeItAndBeforeEveryLaterOne()
    {
        var library = (delegate* unmanaged<CommandBuffer, uint, uint, uint, void>)Probe.Resolve("vkCmdDispatch");
        var vk = StagedVk();
        var command = new CommandBuffer(Staged);
        using (var gate = new ManualResetEventSlim(false))
        {
            // The record thread stops in vkBeginCommandBuffer: a library calling the driver now overtakes the stream.
            Probe.BeginGate = gate;
            Assert.True(StagedRecording.BeginBuffer(Staged, CommandBufferUsageFlags.OneTimeSubmitBit));
            vk.CmdDispatch(command, 1, 1, 1);
            library(command, 9, 1, 1);
            gate.Set();
            Assert.True(StagedRecording.EndBuffer(Staged));
            StagedRecording.WaitIdle();
            Probe.BeginGate = null;
        }

        Assert.Equal(new ulong[] { 9, 1 }, Probe.Calls.Where(call => call.Name == "vkCmdDispatch").Select(call => call.Values[0]));

        vk = StagedVk();
        using (var gate = new ManualResetEventSlim(false))
        {
            Probe.BeginGate = gate;
            Assert.True(StagedRecording.BeginBuffer(Staged, CommandBufferUsageFlags.OneTimeSubmitBit));
            vk.CmdDispatch(command, 1, 1, 1);
            // The drain must wait for the record thread, which waits for this gate.
            var release = new Thread(() =>
            {
                Thread.Sleep(50);
                gate.Set();
            });
            release.Start();
            using (StagedRecording.RecordDirectly())
            {
                library(command, 9, 1, 1);
                vk.CmdDispatch(command, 2, 1, 1);
            }

            vk.CmdDispatch(command, 3, 1, 1);
            Assert.True(StagedRecording.EndBuffer(Staged));
            StagedRecording.WaitIdle();
            release.Join();
            Probe.BeginGate = null;
        }

        var calls = Probe.Calls.ToArray();
        Assert.Equal(new[] { "vkBeginCommandBuffer", "vkCmdDispatch", "vkCmdDispatch", "vkCmdDispatch", "vkCmdDispatch", "vkEndCommandBuffer" },
            calls.Select(call => call.Name));
        Assert.Equal(new ulong[] { 1, 9, 2, 3 }, calls.Where(call => call.Name == "vkCmdDispatch").Select(call => call.Values[0]));
        var caller = Environment.CurrentManagedThreadId;
        Assert.Equal(new[] { false, true, true, false }, calls.Where(call => call.Name == "vkCmdDispatch").Select(call => call.Thread == caller));
        Assert.All(calls, call => Assert.Equal(Staged, call.Command));
        Assert.Null(StagedRecording.Failure);
    }

    [Fact]
    public void WithoutTheSwitchNoBufferIsStaged()
    {
        StagedRecording.Stop();
        StagedRecording.Mode = 0;
        Assert.False(StagedRecording.BeginBuffer(Staged, CommandBufferUsageFlags.OneTimeSubmitBit));
        Assert.False(StagedRecording.EndBuffer(Staged));
        var real = Vk.GetApi();
        Assert.Same(real, StagedRecording.Wrap(real, default));
    }

    [Fact]
    public void EveryVulkanCommandTheSourceRecordsCanBeStaged()
    {
        var source = Path.Combine(FindRepositoryRoot(), "src");
        var staged = StagedRecording.StagedCommandNames.ToHashSet();
        var missing = new SortedSet<string>();
        var methodCall = new Regex(@"\.(Cmd[A-Z][A-Za-z0-9]*)\(");
        var namedCommand = new Regex("\"(vkCmd[A-Za-z0-9]+)\"");
        foreach (var file in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (Match match in methodCall.Matches(text))
            {
                // Silk.NET drops the vendor suffix from extension commands (CmdPushDescriptorSet: vkCmdPushDescriptorSetKHR).
                var name = "vk" + match.Groups[1].Value;
                if (!staged.Contains(name) && !staged.Any(candidate => candidate.StartsWith(name, StringComparison.Ordinal) &&
                        candidate[name.Length..] is "KHR" or "EXT" or "NV"))
                {
                    missing.Add($"{name} ({Path.GetFileName(file)})");
                }
            }

            foreach (Match match in namedCommand.Matches(text))
            {
                if (!staged.Contains(match.Groups[1].Value))
                {
                    missing.Add($"{match.Groups[1].Value} ({Path.GetFileName(file)})");
                }
            }
        }

        Assert.Empty(missing);
    }

    // SHARPEMU_STAGED_RECORD on a real device: the scheduler's pool is recorded, ended and submitted by the record thread
    // while the caller keeps recording; every submission reaches the queue in order and the GPU runs what was recorded.
    [Fact]
    public void StagedBuffersRunOnTheDeviceInSubmissionOrder()
    {
        var vulkan = fixture.Vulkan;
        Assert.True(GatePrerequisites.Ready(vulkan), "This test requires a local Vulkan device.");
        StagedRecording.Stop();
        StagedRecording.Mode = 1;
        var vk = StagedRecording.Stage(vulkan.Vk, vulkan.Device);
        const int count = 64;
        const ulong slot = 256;
        using var target = new HostBuffer(vulkan, count * slot);
        using (var device = new VulkanTickDevice(vk, vulkan.Device, vulkan.Queue, vulkan.QueueFamily, vulkan.QueueGate, staged: true))
        {
            var buffers = device.AllocateBuffers(count);
            for (var index = 0; index < count; index++)
            {
                device.BeginBuffer(buffers[index]);
                // Each buffer fills its own slot, then a later one overwrites the first word of every earlier slot.
                vk.CmdFillBuffer(new CommandBuffer(buffers[index]), target.Handle, (ulong)index * slot, slot, 0xA0000000u + (uint)index);
                var barrier = new MemoryBarrier2
                {
                    SType = StructureType.MemoryBarrier2,
                    SrcStageMask = PipelineStageFlags2.AllTransferBit,
                    SrcAccessMask = AccessFlags2.TransferWriteBit,
                    DstStageMask = PipelineStageFlags2.AllTransferBit,
                    DstAccessMask = AccessFlags2.TransferWriteBit,
                };
                var dependency = new DependencyInfo { SType = StructureType.DependencyInfo, MemoryBarrierCount = 1, PMemoryBarriers = &barrier };
                vk.CmdPipelineBarrier2(new CommandBuffer(buffers[index]), &dependency);
                for (var earlier = 0; earlier < index; earlier++)
                {
                    vk.CmdFillBuffer(new CommandBuffer(buffers[index]), target.Handle, (ulong)earlier * slot, 4, 0xB0000000u + (uint)index);
                }

                device.EndBuffer(buffers[index], hostRead: true);
                var submission = new SubmitBundle();
                submission.AddSignal(device.TimelineHandle, (ulong)index + 1);
                lock (device.QueueGate)
                    Assert.True(device.TrySubmit([buffers[index]], submission, out var failure), failure);
                if (index == count / 2)
                    Assert.True(device.TryWaitTimeline((ulong)index + 1, out var waitFailure), waitFailure);
            }

            device.WaitForSubmits();
            Assert.True(device.TryWaitTimeline(count, out var lastFailure), lastFailure);
            Assert.Null(StagedRecording.Failure);
        }

        var words = target.Words;
        for (var index = 0; index < count; index++)
        {
            // The last buffer overwrote the first word of every slot before its own.
            Assert.Equal(index == count - 1 ? 0xA0000000u + (uint)index : 0xB0000000u + count - 1, words[index * (int)slot / 4]);
            Assert.Equal(0xA0000000u + (uint)index, words[index * (int)slot / 4 + 1]);
        }

        vulkan.AssertNoValidationMessages();
    }

    private static NoContext StagedContextOf(Vk vk) => new(vk.Context);

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SharpEmu.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root was not found.");
    }

    // Resolves through another context, or to nothing.
    private sealed class NoContext(INativeContext? inner = null) : INativeContext
    {
        public nint GetProcAddress(string proc, int? slot = null) => inner?.GetProcAddress(proc, slot) ?? 0;

        public bool TryGetProcAddress(string proc, out nint addr, int? slot = null)
        {
            addr = GetProcAddress(proc, slot);
            return addr != 0;
        }

        public void Dispose()
        {
        }
    }

    private sealed class HostBuffer : IDisposable
    {
        private readonly HeadlessVulkan _vulkan;
        private readonly DeviceMemory _memory;
        private readonly uint* _mapped;
        private readonly ulong _size;

        public HostBuffer(HeadlessVulkan vulkan, ulong size)
        {
            _vulkan = vulkan;
            _size = size;
            var vk = vulkan.Vk;
            var info = new BufferCreateInfo { SType = StructureType.BufferCreateInfo, Size = size, Usage = BufferUsageFlags.TransferDstBit, SharingMode = SharingMode.Exclusive };
            Assert.Equal(Result.Success, vk.CreateBuffer(vulkan.Device, &info, null, out var buffer));
            Handle = buffer;
            vk.GetBufferMemoryRequirements(vulkan.Device, buffer, out var requirements);
            vk.GetPhysicalDeviceMemoryProperties(vulkan.Physical, out var properties);
            var wanted = MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit;
            var type = Enumerable.Range(0, (int)properties.MemoryTypeCount)
                .First(index => (requirements.MemoryTypeBits & (1u << index)) != 0 && (properties.MemoryTypes[index].PropertyFlags & wanted) == wanted);
            var allocate = new MemoryAllocateInfo { SType = StructureType.MemoryAllocateInfo, AllocationSize = requirements.Size, MemoryTypeIndex = (uint)type };
            Assert.Equal(Result.Success, vk.AllocateMemory(vulkan.Device, &allocate, null, out _memory));
            Assert.Equal(Result.Success, vk.BindBufferMemory(vulkan.Device, buffer, _memory, 0));
            void* mapped;
            Assert.Equal(Result.Success, vk.MapMemory(vulkan.Device, _memory, 0, size, 0, &mapped));
            _mapped = (uint*)mapped;
        }

        public VkBuffer Handle { get; }

        public uint[] Words => new ReadOnlySpan<uint>(_mapped, (int)(_size / 4)).ToArray();

        public void Dispose()
        {
            _vulkan.Vk.UnmapMemory(_vulkan.Device, _memory);
            _vulkan.Vk.DestroyBuffer(_vulkan.Device, Handle, null);
            _vulkan.Vk.FreeMemory(_vulkan.Device, _memory, null);
        }
    }

    // A driver that records every call it receives: name, buffer, thread and the values it was given, arrays included.
    private static class Probe
    {
        public sealed record Call(string Name, nint Command, int Thread, ulong[] Values);

        public static readonly ConcurrentQueue<Call> Calls = new();
        public static ManualResetEventSlim? BeginGate;

        private static void Note(string name, CommandBuffer command, params ulong[] values) =>
            Calls.Enqueue(new Call(name, command.Handle, Environment.CurrentManagedThreadId, values));

        public static nint Resolve(string name) => name switch
        {
            "vkBeginCommandBuffer" => (nint)(delegate* unmanaged<CommandBuffer, CommandBufferBeginInfo*, Result>)&Begin,
            "vkEndCommandBuffer" => (nint)(delegate* unmanaged<CommandBuffer, Result>)&End,
            "vkCmdBindPipeline" => (nint)(delegate* unmanaged<CommandBuffer, PipelineBindPoint, Pipeline, void>)&BindPipeline,
            "vkCmdPushConstants" => (nint)(delegate* unmanaged<CommandBuffer, PipelineLayout, ShaderStageFlags, uint, uint, void*, void>)&PushConstants,
            "vkCmdDispatch" => (nint)(delegate* unmanaged<CommandBuffer, uint, uint, uint, void>)&Dispatch,
            "vkCmdSetDepthTestEnable" => (nint)(delegate* unmanaged<CommandBuffer, Bool32, void>)&SetDepthTestEnable,
            "vkCmdSetDepthCompareOp" => (nint)(delegate* unmanaged<CommandBuffer, CompareOp, void>)&SetDepthCompareOp,
            "vkCmdCopyBuffer" => (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, VkBuffer, uint, BufferCopy*, void>)&CopyBuffer,
            "vkCmdClearColorImage" => (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, ClearColorValue*, uint, ImageSubresourceRange*, void>)&ClearColorImage,
            "vkCmdPipelineBarrier2" => (nint)(delegate* unmanaged<CommandBuffer, DependencyInfo*, void>)&PipelineBarrier2,
            "vkCmdBeginRendering" => (nint)(delegate* unmanaged<CommandBuffer, RenderingInfo*, void>)&BeginRendering,
            "vkCmdPushDescriptorSetKHR" => (nint)(delegate* unmanaged<CommandBuffer, PipelineBindPoint, PipelineLayout, uint, uint, WriteDescriptorSet*, void>)&PushDescriptorSet,
            _ => 0,
        };

        [UnmanagedCallersOnly]
        private static Result Begin(CommandBuffer command, CommandBufferBeginInfo* info)
        {
            BeginGate?.Wait();
            Note("vkBeginCommandBuffer", command, (ulong)info->Flags);
            return Result.Success;
        }

        [UnmanagedCallersOnly]
        private static Result End(CommandBuffer command)
        {
            Note("vkEndCommandBuffer", command);
            return Result.Success;
        }

        [UnmanagedCallersOnly]
        private static void BindPipeline(CommandBuffer command, PipelineBindPoint bindPoint, Pipeline pipeline) =>
            Note("vkCmdBindPipeline", command, (ulong)bindPoint, pipeline.Handle);

        [UnmanagedCallersOnly]
        private static void PushConstants(CommandBuffer command, PipelineLayout layout, ShaderStageFlags stages, uint offset, uint size, void* values)
        {
            var words = new ReadOnlySpan<uint>(values, (int)size / 4).ToArray().Select(word => (ulong)word);
            Note("vkCmdPushConstants", command, [layout.Handle, (ulong)stages, offset, size, .. words]);
        }

        [UnmanagedCallersOnly]
        private static void Dispatch(CommandBuffer command, uint x, uint y, uint z) => Note("vkCmdDispatch", command, x, y, z);

        [UnmanagedCallersOnly]
        private static void SetDepthTestEnable(CommandBuffer command, Bool32 enable) => Note("vkCmdSetDepthTestEnable", command, enable.Value);

        [UnmanagedCallersOnly]
        private static void SetDepthCompareOp(CommandBuffer command, CompareOp compare) => Note("vkCmdSetDepthCompareOp", command, (ulong)compare);

        [UnmanagedCallersOnly]
        private static void CopyBuffer(CommandBuffer command, VkBuffer source, VkBuffer destination, uint count, BufferCopy* regions)
        {
            var values = new List<ulong> { source.Handle, destination.Handle, count };
            for (var index = 0; index < count; index++)
            {
                values.AddRange([regions[index].SrcOffset, regions[index].DstOffset, regions[index].Size]);
            }

            Note("vkCmdCopyBuffer", command, [.. values]);
        }

        [UnmanagedCallersOnly]
        private static void ClearColorImage(CommandBuffer command, Image image, ImageLayout layout, ClearColorValue* color, uint count, ImageSubresourceRange* ranges)
        {
            var values = new List<ulong> { image.Handle, (ulong)layout, color->Uint32_0, color->Uint32_1, color->Uint32_2, color->Uint32_3, count };
            for (var index = 0; index < count; index++)
            {
                values.AddRange([(ulong)ranges[index].AspectMask, ranges[index].BaseMipLevel, ranges[index].LevelCount, ranges[index].BaseArrayLayer, ranges[index].LayerCount]);
            }

            Note("vkCmdClearColorImage", command, [.. values]);
        }

        [UnmanagedCallersOnly]
        private static void PipelineBarrier2(CommandBuffer command, DependencyInfo* info)
        {
            var values = new List<ulong> { info->ImageMemoryBarrierCount };
            for (var index = 0; index < info->ImageMemoryBarrierCount; index++)
            {
                values.AddRange([info->PImageMemoryBarriers[index].Image.Handle, (ulong)info->PImageMemoryBarriers[index].NewLayout]);
            }

            Note("vkCmdPipelineBarrier2", command, [.. values]);
        }

        [UnmanagedCallersOnly]
        private static void BeginRendering(CommandBuffer command, RenderingInfo* info)
        {
            var values = new List<ulong> { info->RenderArea.Extent.Width, info->RenderArea.Extent.Height, info->ColorAttachmentCount };
            for (var index = 0; index < info->ColorAttachmentCount; index++)
            {
                values.AddRange([info->PColorAttachments[index].ImageView.Handle, (ulong)info->PColorAttachments[index].LoadOp]);
            }

            values.Add(info->PDepthAttachment != null ? 1UL : 0);
            values.Add(info->PDepthAttachment != null ? info->PDepthAttachment->ImageView.Handle : 0);
            values.Add(info->PStencilAttachment != null ? 1UL : 0);
            Note("vkCmdBeginRendering", command, [.. values]);
        }

        [UnmanagedCallersOnly]
        private static void PushDescriptorSet(CommandBuffer command, PipelineBindPoint bindPoint, PipelineLayout layout, uint set, uint count, WriteDescriptorSet* writes)
        {
            var values = new List<ulong> { (ulong)bindPoint, layout.Handle, count };
            for (var index = 0; index < count; index++)
            {
                var write = writes[index];
                values.AddRange([write.DstBinding, (ulong)write.DescriptorType, write.DescriptorCount]);
                for (var element = 0; element < write.DescriptorCount; element++)
                {
                    if (write.DescriptorType == DescriptorType.StorageImage)
                    {
                        values.Add(write.PImageInfo[element].ImageView.Handle);
                    }
                    else
                    {
                        values.AddRange([write.PBufferInfo[element].Buffer.Handle, write.PBufferInfo[element].Offset, write.PBufferInfo[element].Range]);
                    }
                }
            }

            Note("vkCmdPushDescriptorSetKHR", command, [.. values]);
        }
    }
}
