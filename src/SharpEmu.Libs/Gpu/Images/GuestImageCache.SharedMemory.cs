// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// A block of device memory in which images have places. Places may overlap: the images that hold theirs have contents, and
// their places do not overlap. The others have none and load them again from the guest's bytes before their next use.
public sealed class SharedImageMemory(DeviceMemory memory, ulong size, uint memoryType, uint heap)
{
    private int _bindings;

    internal readonly DeviceMemory Memory = memory;
    internal readonly ulong Size = size;
    internal readonly uint MemoryType = memoryType;
    internal readonly uint Heap = heap;

    // The registered images with a place in the block.
    internal readonly List<CachedImage> Images = [];
    // Where the next outdated image gets its place.
    internal ulong NextOffset;
    // The frame (collection tick) in which an image last used its place.
    internal ulong LastUseTick;

    internal void AddBinding() => Interlocked.Increment(ref _bindings);

    // Whether the last host image bound to the memory is gone.
    internal bool RemoveBinding() => Interlocked.Decrement(ref _bindings) == 0;
}

internal readonly record struct SharedImagePlace(SharedImageMemory Memory, ulong Offset);

// A title places one transient surface after another in the same memory. Here the host memory of a surface whose guest bytes
// were overwritten serves the next one in the same way, so that it is not allocated once for each surface.
public sealed partial class GuestImageCache
{
    private const ulong SharedBlockBytes = 128 * MiB;
    private const ulong IdleSharedBlockFrames = 16;

    private readonly List<SharedImageMemory> _sharedBlocks = [];
    private readonly List<CachedImage> _outdatedImages = [];
    private readonly List<(ulong Begin, ulong End)> _keptPlaces = [];
    private ulong _sharedBlockBytes;
    private ulong _imageUse = 1;

    // The commands of a draw or dispatch are recorded: an image it found may lose its memory to one found later.
    internal void EndImageUses()
    {
        using var held = _lock.Hold();
        _imageUse++;
    }

    // Gives up the memory of the images whose contents are outdated: they get a place in a block instead. Their next use loads all
    // their texels from the guest in either case, so this adds no transfer. An image larger than every block makes its own
    // allocation the next block.
    private void ShareOutdatedMemory()
    {
        ReleaseIdleSharedBlocks();
        var images = _outdatedImages;
        _slots.ForEach((_, image) =>
        {
            if (image.Backing.Shared is null && !image.Backing.InSystemMemory && HoldsOnlyOutdatedContents(image))
            {
                images.Add(image);
            }
        });

        if (images.Count > 1 || _sharedBlocks.Count != 0)
        {
            images.Sort(static (left, right) => right.Backing.AllocationSize.CompareTo(left.Backing.AllocationSize));
            foreach (var image in images)
            {
                if (NextPlace(image, except: null) is not { } place)
                {
                    MakeSharedBlock(image);
                }
                else
                {
                    MoveToPlace(image, place);
                }
            }
        }

        images.Clear();
    }

    // Whether the next use loads the whole image again (PopulateFromGuest). A multisampled or compressed image is never loaded,
    // a depth image has state besides its texels in its stencil plane and HTILE, and a shader can read an image of the bindless
    // heap without a lookup. DCC and CMASK are no such state: they are guest memory, read again by each lookup.
    private static bool HoldsOnlyOutdatedContents(CachedImage image) =>
        image is { Registered: true, IsBufferModified: true, IsGpuModified: false, HeapChanged: null, DimensionTwin: null } &&
        image.Backing.Exists && !image.DepthOwner.IsValid && !image.Binding.IsBound && !image.Binding.IsTarget &&
        CanBeLoadedAgain(image.Description);

    private static bool CanBeLoadedAgain(in ImageDescription description) =>
        description is { Samples: 1, HasStencil: false } && description.Metadata.Kind != MetadataKind.Htile &&
        description.Metadata.Compression == DisplayCompression.Uncompressed;

    private MemoryRequirements RequirementsOf(CachedImage image)
    {
        _device.Vk.GetImageMemoryRequirements(_device.Device, image.Backing.Handle, out var requirements);
        return requirements;
    }

    private static ulong AlignPlace(ulong offset, in MemoryRequirements requirements) =>
        (offset + requirements.Alignment - 1) / requirements.Alignment * requirements.Alignment;

    private static bool FitsBlock(SharedImageMemory block, in MemoryRequirements requirements) =>
        requirements.Size <= block.Size && (requirements.MemoryTypeBits & (1u << (int)block.MemoryType)) != 0;

    // A place for an image without contents. Any will do; they are spread over the blocks so that few images meet.
    private SharedImagePlace? NextPlace(CachedImage image, SharedImageMemory? except)
    {
        var requirements = RequirementsOf(image);
        SharedImageMemory? full = null;
        foreach (var block in _sharedBlocks)
        {
            if (ReferenceEquals(block, except) || !FitsBlock(block, requirements))
            {
                continue;
            }

            var offset = AlignPlace(block.NextOffset, requirements);
            if (offset + requirements.Size <= block.Size)
            {
                block.NextOffset = offset + requirements.Size;
                return new SharedImagePlace(block, offset);
            }

            full ??= block;
        }

        if (full is null)
        {
            return null;
        }

        full.NextOffset = requirements.Size;
        return new SharedImagePlace(full, 0);
    }

    // The smallest range of the blocks that fits and that no image with contents holds.
    private SharedImagePlace? FreePlace(in MemoryRequirements requirements)
    {
        SharedImagePlace? best = null;
        var bestSize = ulong.MaxValue;
        foreach (var block in _sharedBlocks)
        {
            if (!FitsBlock(block, requirements))
            {
                continue;
            }

            _keptPlaces.Clear();
            foreach (var image in block.Images)
            {
                if (image.HoldsMemory && !GivesUpMemory(image))
                {
                    _keptPlaces.Add((image.Backing.Offset, image.Backing.Offset + image.Backing.AllocationSize));
                }
            }

            _keptPlaces.Add((block.Size, block.Size));
            _keptPlaces.Sort();
            var begin = 0UL;
            foreach (var kept in _keptPlaces)
            {
                var offset = AlignPlace(begin, requirements);
                if (offset + requirements.Size <= kept.Begin && kept.Begin - begin < bestSize)
                {
                    (best, bestSize) = (new SharedImagePlace(block, offset), kept.Begin - begin);
                }

                begin = Math.Max(begin, kept.End);
            }
        }

        return best;
    }

    // Whether another image may take the memory this one holds: it has nothing to lose, and the draw that last used it is recorded.
    private bool GivesUpMemory(CachedImage image) => image.HeldUse < _imageUse && HoldsOnlyOutdatedContents(image);

    private static bool PlacesMeet(CachedImage left, CachedImage right) =>
        left.Backing.Offset < right.Backing.Offset + right.Backing.AllocationSize &&
        right.Backing.Offset < left.Backing.Offset + left.Backing.AllocationSize;

    private void MakeSharedBlock(CachedImage image)
    {
        _totalUsedMemory -= image.AccountedSize;
        var block = new SharedImageMemory(image.Backing.Memory, image.Backing.AllocationSize, image.Backing.MemoryType, image.Backing.MemoryHeap)
        {
            LastUseTick = _collectionTick,
            NextOffset = image.Backing.AllocationSize,
        };
        block.AddBinding();
        image.Backing.Shared = block;
        image.Backing.Offset = 0;
        image.Backing.HoldsPlace = true;
        _totalUsedMemory += image.AccountedSize;
        block.Images.Add(image);
        AddSharedBlock(block);
    }

    private void AddSharedBlock(SharedImageMemory block)
    {
        _sharedBlocks.Add(block);
        _sharedBlockBytes += block.Size;
        _totalUsedMemory += block.Size;
    }

    // The image gets the place; its contents are outdated, so nothing is copied.
    private bool MoveToPlace(CachedImage image, SharedImagePlace place)
    {
        var replacement = new CachedImage(_device, _scheduler, _backing, image.Description, place: (in MemoryRequirements _) => place);
        if (replacement.Backing.Shared is null)
        {
            replacement.Dispose();
            return false;
        }

        ReplaceOutdatedBacking(image, replacement);
        place.Memory.Images.Add(image);
        return true;
    }

    private void ReplaceOutdatedBacking(CachedImage image, CachedImage replacement)
    {
        LeaveSharedMemory(image);
        _totalUsedMemory -= image.AccountedSize;
        image.ExchangeBacking(replacement);
        _totalUsedMemory += image.AccountedSize;
        InvalidateLookups(image.Description.Data.Address, image.Description.Data.End);
        RetireAfterCurrentTick(replacement);
    }

    // Called before any use of the image's memory. It takes its place back from images that have nothing to lose there. When an
    // image with contents, or one the same draw uses, holds part of it, the image moves to a place where none does.
    private void HoldMemory(CachedImage image)
    {
        if (image.Backing.Shared is null)
        {
            return;
        }

        if (!image.Backing.HoldsPlace)
        {
            foreach (var other in image.Backing.Shared.Images)
            {
                if (other.Backing.HoldsPlace && PlacesMeet(image, other) && !GivesUpMemory(other))
                {
                    MoveToFreePlace(image);
                    break;
                }
            }

            TakePlace(image);
        }

        image.HeldUse = _imageUse;
        if (image.Backing.Shared is { } block) block.LastUseTick = _collectionTick;
    }

    private void TakePlace(CachedImage image)
    {
        if (image.Backing.Shared is not { } block)
        {
            return;
        }

        foreach (var other in block.Images)
        {
            if (!ReferenceEquals(other, image) && other.Backing.HoldsPlace && PlacesMeet(image, other))
            {
                other.Backing.HoldsPlace = false;
                InvalidateLookups(other.Description.Data.Address, other.Description.Data.End);
            }
        }

        image.Backing.HoldsPlace = true;
        image.ForgetBackingState();
        OrderMemoryReuse();
    }

    private void MoveToFreePlace(CachedImage image)
    {
        var requirements = RequirementsOf(image);
        var place = FreePlace(requirements) ?? AllocateSharedBlock(requirements, image.Backing.MemoryType);
        if (place is { } free)
        {
            if (MoveToPlace(image, free))
            {
                return;
            }

            if (free.Memory.Images.Count == 0)
            {
                RemoveSharedBlock(free.Memory);
                _device.FreeMemory(free.Memory.Memory);
            }
        }

        // No device-local memory is left for a block: the image gets its own, which may be in system memory.
        ReplaceOutdatedBacking(image, new CachedImage(_device, _scheduler, _backing, image.Description, _backingPool, _reportAllocationFailure));
        if (image.Backing.InSystemMemory)
        {
            _slots.ForEach((identifier, candidate) =>
            {
                if (ReferenceEquals(candidate, image)) _systemMemoryImages.Add(identifier);
            });
        }
    }

    // More images have contents at once than the blocks have room for.
    private SharedImagePlace? AllocateSharedBlock(in MemoryRequirements requirements, uint memoryType)
    {
        var info = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = Math.Max(requirements.Size, Math.Min(_sharedBlockBytes, SharedBlockBytes)),
            MemoryTypeIndex = memoryType,
        };
        if (_device.AllocateMemory(info, out var memory, GpuResidency.Role.Texture) != Result.Success)
        {
            return null;
        }

        var block = new SharedImageMemory(memory, info.AllocationSize, memoryType, _device.GetMemoryHeapIndex(memoryType)) { LastUseTick = _collectionTick };
        AddSharedBlock(block);
        return new SharedImagePlace(block, 0);
    }

    // A new image starts in memory that the blocks already have. A block-compressed texture is not a transient surface: it keeps
    // its contents for long, so it has its own memory.
    private CachedImage CreateImage(in ImageDescription description)
    {
        if (_sharedBlocks.Count == 0 || ImageDescription.IsEmptyRange(description.Data) || description.IsBlock || !CanBeLoadedAgain(description))
        {
            return new CachedImage(_device, _scheduler, _backing, description, _backingPool, _reportAllocationFailure);
        }

        var image = new CachedImage(_device, _scheduler, _backing, description, _backingPool, _reportAllocationFailure, place: FreePlace);
        if (image.Backing.Shared is { } block)
        {
            block.Images.Add(image);
            TakePlace(image);
            image.HeldUse = _imageUse;
            block.LastUseTick = _collectionTick;
        }

        return image;
    }

    // The image no longer has a place. A block without images is freed once the GPU is done with the last of them.
    private void LeaveSharedMemory(CachedImage image)
    {
        if (image.Backing.Shared is { } block && block.Images.Remove(image) && block.Images.Count == 0)
        {
            RemoveSharedBlock(block);
        }
    }

    private void RemoveSharedBlock(SharedImageMemory block)
    {
        _sharedBlocks.Remove(block);
        _sharedBlockBytes -= block.Size;
        _totalUsedMemory -= block.Size;
    }

    // A scene that needed more memory is over: the images of a block no one used lately move to places in the other blocks.
    private void ReleaseIdleSharedBlocks()
    {
        for (var index = _sharedBlocks.Count - 1; index >= 0 && _sharedBlocks.Count > 1; index--)
        {
            var block = _sharedBlocks[index];
            if (_collectionTick - Math.Min(_collectionTick, block.LastUseTick) < IdleSharedBlockFrames ||
                !block.Images.TrueForAll(image => (!image.HoldsMemory || GivesUpMemory(image)) && HasOtherBlock(image, block)))
            {
                continue;
            }

            foreach (var image in block.Images.ToArray())
            {
                MoveToPlace(image, NextPlace(image, except: block)!.Value);
            }
        }
    }

    private bool HasOtherBlock(CachedImage image, SharedImageMemory block)
    {
        var requirements = RequirementsOf(image);
        return _sharedBlocks.Exists(other => !ReferenceEquals(other, block) && FitsBlock(other, requirements));
    }

    // Work on the images that held the memory finishes, and its writes land, before the next image's first access.
    private unsafe void OrderMemoryReuse()
    {
        _scheduler.EndRendering();
        var barrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcAccessMask = AccessFlags2.MemoryWriteBit,
            DstAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit,
        };
        VulkanSynchronization.PipelineBarrier(_device.Vk, new CommandBuffer(_scheduler.Current.TransferHandle),
            PipelineStageFlags.AllCommandsBit, PipelineStageFlags.AllCommandsBit, 0, 1, &barrier, 0, null, 0, null, BarrierSource.Image);
    }

    internal ulong SharedBlockBytesForTest => _sharedBlockBytes;

    internal int SharedBlockCountForTest => _sharedBlocks.Count;

    internal void ShareOutdatedMemoryForTest()
    {
        using var held = _lock.Hold();
        ShareOutdatedMemory();
    }
}
