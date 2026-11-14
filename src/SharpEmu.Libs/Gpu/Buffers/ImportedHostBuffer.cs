// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Logging;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.Gpu.Buffers;

// A piece of imported memory the device can address: the buffer's device address and size.
public interface IBackingPiece : IDisposable
{
    ulong DeviceAddress { get; }

    ulong Size { get; }
}

// A buffer over host memory the process already owns (VK_EXT_external_memory_host): the device reads and
// writes the host bytes in place, so a CPU write is visible to the next GPU read with no upload. The
// memory stays the host's; disposing the buffer does not free it, and the host range must outlive it.
public sealed unsafe class ImportedHostBuffer : IBackingPiece
{
    public const BufferUsageFlags Usage =
        BufferUsageFlags.StorageBufferBit | BufferUsageFlags.ShaderDeviceAddressBit |
        BufferUsageFlags.TransferSrcBit | BufferUsageFlags.TransferDstBit;

    private static readonly SharpEmuLogger Log = SharpEmuLog.For("GPU");
    private static int _loggedType;

    private readonly GpuDeviceInfo _device;
    private VkBuffer _handle;
    private DeviceMemory _memory;

    private ImportedHostBuffer(GpuDeviceInfo device, VkBuffer handle, DeviceMemory memory, ulong size, ulong deviceAddress, uint memoryType)
    {
        _device = device;
        _handle = handle;
        _memory = memory;
        Size = size;
        DeviceAddress = deviceAddress;
        MemoryType = memoryType;
    }

    public VkBuffer Handle => _handle;

    public ulong Size { get; }

    public ulong DeviceAddress { get; }

    // The memory type the import was bound to.
    public uint MemoryType { get; }

    // Imports [pointer, pointer + size) as a buffer. Both must be multiples of the device's import
    // alignment. A failure returns null with the reason; nothing throws.
    public static ImportedHostBuffer? TryImport(GpuDeviceInfo device, void* pointer, ulong size, out Result result, out string failure)
    {
        result = Result.Success;
        failure = string.Empty;
        var alignment = device.HostPointerImportAlignment;
        if (alignment == 0)
        {
            result = Result.ErrorExtensionNotPresent;
            failure = "VK_EXT_external_memory_host is not enabled";
            return null;
        }

        if (size == 0 || (ulong)pointer % alignment != 0 || size % alignment != 0)
        {
            result = Result.ErrorInitializationFailed;
            failure = $"pointer 0x{(ulong)pointer:X} or size 0x{size:X} is not a multiple of the import alignment 0x{alignment:X}";
            return null;
        }

        var vk = device.Vk;
        var getProperties = (delegate* unmanaged<Device, ExternalMemoryHandleTypeFlags, void*, MemoryHostPointerPropertiesEXT*, Result>)
            vk.GetDeviceProcAddr(device.Device, "vkGetMemoryHostPointerPropertiesEXT").Handle;
        if (getProperties is null)
        {
            result = Result.ErrorExtensionNotPresent;
            failure = "vkGetMemoryHostPointerPropertiesEXT is unavailable";
            return null;
        }

        var hostProperties = new MemoryHostPointerPropertiesEXT { SType = StructureType.MemoryHostPointerPropertiesExt };
        result = getProperties(device.Device, ExternalMemoryHandleTypeFlags.HostAllocationBitExt, pointer, &hostProperties);
        if (result != Result.Success)
        {
            failure = "vkGetMemoryHostPointerPropertiesEXT";
            return null;
        }

        var sharedFamilies = device.SharedQueueFamilies;
        var concurrent = sharedFamilies is { Length: > 1 };
        var externalInfo = new ExternalMemoryBufferCreateInfo
        {
            SType = StructureType.ExternalMemoryBufferCreateInfo,
            HandleTypes = ExternalMemoryHandleTypeFlags.HostAllocationBitExt,
        };
        VkBuffer buffer;
        fixed (uint* families = sharedFamilies)
        {
            var bufferInfo = new BufferCreateInfo
            {
                SType = StructureType.BufferCreateInfo,
                PNext = &externalInfo,
                Size = size,
                Usage = Usage,
                SharingMode = concurrent ? SharingMode.Concurrent : SharingMode.Exclusive,
                QueueFamilyIndexCount = concurrent ? (uint)sharedFamilies!.Length : 0,
                PQueueFamilyIndices = concurrent ? families : null,
            };
            result = vk.CreateBuffer(device.Device, &bufferInfo, null, out buffer);
        }

        if (result != Result.Success)
        {
            failure = "vkCreateBuffer";
            return null;
        }

        vk.GetBufferMemoryRequirements(device.Device, buffer, out var requirements);
        var typeBits = hostProperties.MemoryTypeBits & requirements.MemoryTypeBits;
        var type = ChooseMemoryType(device, typeBits);
        if (type < 0 || requirements.Size > size)
        {
            vk.DestroyBuffer(device.Device, buffer, null);
            result = Result.ErrorMemoryMapFailed;
            failure = type < 0
                ? $"no memory type fits the host pointer (pointer types 0x{hostProperties.MemoryTypeBits:X}, buffer types 0x{requirements.MemoryTypeBits:X})"
                : $"the buffer needs 0x{requirements.Size:X} bytes, more than the imported 0x{size:X}";
            return null;
        }

        var flagsInfo = new MemoryAllocateFlagsInfo
        {
            SType = StructureType.MemoryAllocateFlagsInfo,
            Flags = MemoryAllocateFlags.DeviceAddressBit,
        };
        var importInfo = new ImportMemoryHostPointerInfoEXT
        {
            SType = StructureType.ImportMemoryHostPointerInfoExt,
            PNext = &flagsInfo,
            HandleType = ExternalMemoryHandleTypeFlags.HostAllocationBitExt,
            PHostPointer = pointer,
        };
        var allocateInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            PNext = &importInfo,
            AllocationSize = size,
            MemoryTypeIndex = (uint)type,
        };
        result = device.AllocateMemory(allocateInfo, out var memory);
        if (result != Result.Success)
        {
            vk.DestroyBuffer(device.Device, buffer, null);
            failure = "vkAllocateMemory(import)";
            return null;
        }

        result = vk.BindBufferMemory(device.Device, buffer, memory, 0);
        if (result != Result.Success)
        {
            vk.DestroyBuffer(device.Device, buffer, null);
            device.FreeMemory(memory);
            failure = "vkBindBufferMemory";
            return null;
        }

        var addressInfo = new BufferDeviceAddressInfo { SType = StructureType.BufferDeviceAddressInfo, Buffer = buffer };
        var address = vk.GetBufferDeviceAddress(device.Device, &addressInfo);
        if (address == 0)
        {
            vk.DestroyBuffer(device.Device, buffer, null);
            device.FreeMemory(memory);
            result = Result.ErrorUnknown;
            failure = "vkGetBufferDeviceAddress returned 0";
            return null;
        }

        if (Interlocked.Exchange(ref _loggedType, 1) == 0)
        {
            Log.Info(FormattableString.Invariant(
                $"Imported host memory uses memory type {type} ({device.GetMemoryTypeFlags((uint)type)}) on heap {device.GetMemoryHeapIndex((uint)type)}"));
        }

        return new ImportedHostBuffer(device, buffer, memory, size, address, (uint)type);
    }

    // Host-visible and coherent first (the host owns the bytes; coherence keeps CPU writes visible without
    // a flush), then host-visible, then whatever the bits allow.
    private static int ChooseMemoryType(GpuDeviceInfo device, uint typeBits)
    {
        const MemoryPropertyFlags Preferred = MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit;
        var best = -1;
        var bestScore = -1;
        for (uint index = 0; index < device.MemoryTypeCount; index++)
        {
            if ((typeBits & (1u << (int)index)) == 0)
            {
                continue;
            }

            var flags = device.GetMemoryTypeFlags(index);
            var score = (flags & Preferred) == Preferred ? 2 : (flags & MemoryPropertyFlags.HostVisibleBit) != 0 ? 1 : 0;
            if (score > bestScore)
            {
                best = (int)index;
                bestScore = score;
            }
        }

        return best;
    }

    public void Dispose()
    {
        if (_handle.Handle == 0)
        {
            return;
        }

        _device.Vk.DestroyBuffer(_device.Device, _handle, null);
        _device.FreeMemory(_memory);
        _handle = default;
        _memory = default;
    }
}
