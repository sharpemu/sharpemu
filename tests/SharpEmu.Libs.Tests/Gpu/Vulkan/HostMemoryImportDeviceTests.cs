// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Memory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using Xunit.Abstractions;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// The guest backing is a file-mapping view; the device imports it and reads what the CPU wrote, with no upload.
// (No device with VK_EXT_external_memory_host: the tests return, as every device-dependent test here does.)
public sealed unsafe class HostMemoryImportDeviceTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong MiB = 1024 * 1024;

    private readonly HeadlessVulkan? _vulkan;
    private readonly ITestOutputHelper _output;

    public HostMemoryImportDeviceTests(HeadlessVulkanFixture fixture, ITestOutputHelper output)
    {
        _vulkan = fixture.Vulkan;
        _output = output;
    }

    // Copies [offset, offset + length) of the imported buffer to host memory with vkCmdCopyBuffer and returns it.
    private byte[] ReadThroughTheDevice(VkBuffer source, ulong offset, int length)
    {
        var vulkan = _vulkan!;
        var vk = vulkan.Vk;
        var device = vulkan.Device;
        var bufferInfo = new BufferCreateInfo
        {
            SType = StructureType.BufferCreateInfo,
            Size = (ulong)length,
            Usage = BufferUsageFlags.TransferDstBit,
            SharingMode = SharingMode.Exclusive,
        };
        Assert.Equal(Result.Success, vk.CreateBuffer(device, &bufferInfo, null, out var readback));
        vk.GetBufferMemoryRequirements(device, readback, out var requirements);
        vk.GetPhysicalDeviceMemoryProperties(vulkan.Physical, out var memoryProperties);
        const MemoryPropertyFlags Wanted = MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit;
        uint type = uint.MaxValue;
        for (uint index = 0; index < memoryProperties.MemoryTypeCount; index++)
        {
            if ((requirements.MemoryTypeBits & (1u << (int)index)) != 0 &&
                (memoryProperties.MemoryTypes[(int)index].PropertyFlags & Wanted) == Wanted)
            {
                type = index;
                break;
            }
        }

        Assert.NotEqual(uint.MaxValue, type);
        var allocateInfo = new MemoryAllocateInfo { SType = StructureType.MemoryAllocateInfo, AllocationSize = requirements.Size, MemoryTypeIndex = type };
        Assert.Equal(Result.Success, vk.AllocateMemory(device, &allocateInfo, null, out var memory));
        Assert.Equal(Result.Success, vk.BindBufferMemory(device, readback, memory, 0));

        var poolInfo = new CommandPoolCreateInfo { SType = StructureType.CommandPoolCreateInfo, QueueFamilyIndex = vulkan.QueueFamily };
        Assert.Equal(Result.Success, vk.CreateCommandPool(device, &poolInfo, null, out var pool));
        var commandInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo, CommandPool = pool, Level = CommandBufferLevel.Primary, CommandBufferCount = 1,
        };
        CommandBuffer commands;
        Assert.Equal(Result.Success, vk.AllocateCommandBuffers(device, &commandInfo, &commands));
        var begin = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
        Assert.Equal(Result.Success, vk.BeginCommandBuffer(commands, &begin));
        var region = new BufferCopy(offset, 0, (ulong)length);
        vk.CmdCopyBuffer(commands, source, readback, 1, &region);
        // Make the transfer write visible to the host read that follows the fence.
        var barrier = new MemoryBarrier { SType = StructureType.MemoryBarrier, SrcAccessMask = AccessFlags.TransferWriteBit, DstAccessMask = AccessFlags.HostReadBit };
        vk.CmdPipelineBarrier(commands, PipelineStageFlags.TransferBit, PipelineStageFlags.HostBit, 0, 1, &barrier, 0, null, 0, null);
        Assert.Equal(Result.Success, vk.EndCommandBuffer(commands));
        var fenceInfo = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
        Assert.Equal(Result.Success, vk.CreateFence(device, &fenceInfo, null, out var fence));
        var submit = new SubmitInfo { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &commands };
        lock (vulkan.QueueGate)
        {
            Assert.Equal(Result.Success, vk.QueueSubmit(vulkan.Queue, 1, &submit, fence));
        }

        Assert.Equal(Result.Success, vk.WaitForFences(device, 1, &fence, true, ulong.MaxValue));
        void* mapped;
        Assert.Equal(Result.Success, vk.MapMemory(device, memory, 0, Vk.WholeSize, 0, &mapped));
        var result = new ReadOnlySpan<byte>(mapped, length).ToArray();
        vk.UnmapMemory(device, memory);
        vk.DestroyFence(device, fence, null);
        vk.DestroyCommandPool(device, pool, null);
        vk.DestroyBuffer(device, readback, null);
        vk.FreeMemory(device, memory, null);
        return result;
    }

    [Fact]
    public void ImportedBacking_ShowsCpuWritesToTheDeviceWithoutAnUpload()
    {
        if (_vulkan is null) return;
        var info = _vulkan.DeviceInfo;
        if (info.HostPointerImportAlignment == 0)
        {
            _output.WriteLine($"SKIPPED: {_vulkan.DeviceName} does not expose VK_EXT_external_memory_host");
            return;
        }

        // The backing is made the way the guest's is: a PhysicalVirtualMemory over a file mapping, whose view
        // mirrors all of it. 272 MiB gives a full 256 MiB piece and a clipped 16 MiB one.
        using var memory = new PhysicalVirtualMemory(viewHost: HostViewMemory.Create(), backingBytes: 272 * MiB);
        Assert.NotEqual(0UL, memory.BackingAliasBase);
        Assert.Equal(272 * MiB, memory.BackingSize);

        var allocations = info.LiveAllocations;
        using var worker = BackingImportWorker.Create(info, memory);
        Assert.NotNull(worker);
        worker!.Request(0);
        worker.Request(1);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (worker.PiecesImported + worker.FailedImports < 2 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(5);
        }

        Assert.Equal(0, worker.FailedImports);
        Assert.Equal(2, worker.PiecesImported);
        Assert.Equal(272 * (long)MiB, worker.BytesImported);
        Assert.Equal(allocations + 2, info.LiveAllocations);
        Assert.True(worker.TryGetPiece(0, out var first));
        Assert.True(worker.TryGetPiece(1, out var second));
        Assert.NotEqual(0UL, first.DeviceAddress);
        Assert.NotEqual(first.DeviceAddress, second.DeviceAddress);
        Assert.Equal(256 * MiB, first.Size);
        Assert.Equal(16 * MiB, second.Size);
        var firstBuffer = Assert.IsType<ImportedHostBuffer>(first);
        _output.WriteLine($"{_vulkan.DeviceName}: alignment 0x{info.HostPointerImportAlignment:X}, memory type {firstBuffer.MemoryType} " +
            $"({info.GetMemoryTypeFlags(firstBuffer.MemoryType)}), {worker.Summary()}");

        var alias = (byte*)memory.BackingAliasBase;
        const int length = 64 * 1024;
        // Inside the first piece, and at the start of the clipped second piece.
        foreach (var (buffer, backingOffset, bufferOffset) in new[]
        {
            (firstBuffer, 100UL * MiB, 100UL * MiB),
            ((ImportedHostBuffer)second, 256 * MiB, 0UL),
        })
        {
            var pattern = alias + backingOffset;
            for (var index = 0; index < length; index++)
            {
                pattern[index] = (byte)(index * 31 + 7);
            }

            var seen = ReadThroughTheDevice(buffer.Handle, bufferOffset, length);
            for (var index = 0; index < length; index++)
            {
                Assert.Equal((byte)(index * 31 + 7), seen[index]);
            }

            // The CPU writes again: the next copy sees the new bytes, nothing was uploaded in between.
            for (var index = 0; index < length; index++)
            {
                pattern[index] = (byte)(~index);
            }

            seen = ReadThroughTheDevice(buffer.Handle, bufferOffset, length);
            for (var index = 0; index < length; index++)
            {
                Assert.Equal((byte)(~index), seen[index]);
            }
        }
    }

    [Fact]
    public void Import_OfAMisalignedRange_FailsWithAReasonInsteadOfThrowing()
    {
        if (_vulkan is null) return;
        var info = _vulkan.DeviceInfo;
        if (info.HostPointerImportAlignment == 0) return;
        using var memory = new PhysicalVirtualMemory(viewHost: HostViewMemory.Create(), backingBytes: 64 * MiB);
        var pointer = (void*)(memory.BackingAliasBase + 1);
        var buffer = ImportedHostBuffer.TryImport(info, pointer, info.HostPointerImportAlignment, out var result, out var failure);
        Assert.Null(buffer);
        Assert.NotEqual(Result.Success, result);
        Assert.Contains("multiple", failure);
    }
}
