// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// A real color attachment a mixed-sample scope renders through a temporary.
internal readonly record struct MixedSampleTarget(
    CachedImage Real,
    Format AttachmentFormat,
    SubresourceRange Range,
    bool Clear,
    ClearColorValue ClearValue);

// When color attachments differ in sample count or the device cannot mix color and depth counts,
// each one-sample color attachment uses a host-only temporary at the raster sample count.
//
//   Begin   the real attachment's content is broadcast into every sample of its temporary (a pending clear is applied to the
//           real image first), then the scope renders into the temporaries at the depth sample count.
//   End     per texel, a sample that differs from the real texel is written to it; a texel whose samples all still equal it
//           was covered by no draw and is left alone. This is the hardware rule: a one-sample pixel is written when any of
//           its samples is covered, with the value the pixel shader produced once.
//
// The passes are compute dispatches over raw texel bits (integer storage views), so they leave the graphics bindings and the
// dynamic state of the draw being prepared alone and handle every color format of a given texel size. A pixel that two draws
// of one scope cover with different samples and different colors takes the value of its lowest differing sample, not that of
// the later draw.
internal sealed unsafe class MixedSampleColorResolver : IDisposable
{
    // The shaders unroll one step per sample.
    internal const uint MaxSamples = 16;
    private const int MaxKeptTemporaries = 24;

    internal readonly record struct TemporaryKey(Format Format, uint Width, uint Height, uint Layers, uint Samples);

    internal readonly record struct PassKey(uint TexelBytes, uint Samples, bool Resolve);

    internal sealed class Substitution
    {
        public required CachedImage Real;
        public required CachedImage Temporary;
        public required TemporaryKey Key;
        public required ImageView RealStorage;
        public required ImageView TemporaryStorage;
        public required ImageView Attachment;
        public required SubresourceRange Range;
        public required uint TexelBytes;
        public bool ClearOnLoad;
    }

    // The open scope: its temporaries, in the order of the rendering's color attachments.
    internal sealed class Scope
    {
        public required Substitution[] Items;
        public required uint Width;
        public required uint Height;
        public required uint Layers;
        public required uint Samples;
    }

    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly IGuestBackedSpace _backing;
    private readonly TickDescriptorPools _sets;
    private readonly Dictionary<PassKey, Pipeline> _pipelines = new();
    private readonly Dictionary<TemporaryKey, Stack<CachedImage>> _free = new();
    private readonly List<CachedImage> _all = new();
    private DescriptorSetLayout _setLayout;
    private PipelineLayout _layout;

    // Scopes begun and resolved; tests and the log read them.
    internal long Begins;
    internal long Broadcasts;
    internal long Resolves;

    internal MixedSampleColorResolver(GpuDeviceInfo device, SubmissionScheduler scheduler, IGuestBackedSpace backing)
    {
        _device = device;
        _scheduler = scheduler;
        _backing = backing;
        _sets = new(device, scheduler, [new(DescriptorType.StorageImage, 128)], 64);
        var bindings = stackalloc DescriptorSetLayoutBinding[2];
        for (uint i = 0; i < 2; i++) bindings[i] = new(i, DescriptorType.StorageImage, 1, ShaderStageFlags.ComputeBit);
        var info = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 2, PBindings = bindings };
        Check(device.Vk.CreateDescriptorSetLayout(device.Device, &info, null, out _setLayout), "vkCreateDescriptorSetLayout");
        var setLayout = _setLayout;
        var push = new PushConstantRange(ShaderStageFlags.ComputeBit, 0, 8);
        var layout = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo, SetLayoutCount = 1, PSetLayouts = &setLayout,
            PushConstantRangeCount = 1, PPushConstantRanges = &push,
        };
        try { Check(device.Vk.CreatePipelineLayout(device.Device, &layout, null, out _layout), "vkCreatePipelineLayout"); }
        catch { Dispose(); throw; }
    }

    internal static bool NeedsSubstitution(bool supportsMixedAttachmentSamples, uint colorSamples, uint rasterSamples) =>
        !supportsMixedAttachmentSamples && colorSamples != 0 && colorSamples < rasterSamples;

    // Whether a scope can resolve back: the scope may span only these sample counts and color texel sizes.
    internal static bool IsSupportedSampleCount(uint depthSamples) => depthSamples >= 2 && depthSamples <= MaxSamples &&
        (depthSamples & (depthSamples - 1)) == 0;

    // The texel size of a color attachment format whose bits an integer storage view can carry; 0 for none.
    internal static uint TexelBytes(Format attachmentFormat)
    {
        if (DepthFormatRule.AspectTransferFormat(attachmentFormat) != Format.Undefined) return 0;
        var bytes = ViewFormatRules.BlockBytes(attachmentFormat);
        return ViewFormatRules.UintStorageFormat(attachmentFormat) != Format.Undefined &&
            MixedSampleShaders.StorageFormat(bytes) != SpirvImageFormat.Unknown ? bytes : 0;
    }

    // Why a scope cannot be drawn through temporaries; null when it can.
    internal static string? Unsupported(in MixedSampleTarget target, uint samples, bool storageMultisampleSupported)
    {
        var real = target.Real;
        if (!storageMultisampleSupported) return "the device cannot store to multisample images (shaderStorageImageMultisample)";
        if (!IsSupportedSampleCount(samples)) return $"raster samples={samples} is not a power of two from 2 to {MaxSamples}";
        if (TexelBytes(target.AttachmentFormat) == 0) return $"format {(int)target.AttachmentFormat} has no integer storage class";
        if (!real.Backing.Exists || real.Backing.ImageType != ImageType.Type2D) return "the color target is not a 2D image";
        if (real.Backing.Samples != 1) return $"the color target has {real.Backing.Samples} samples";
        if ((real.Backing.Usage & ImageUsageFlags.StorageBit) == 0) return "the color target image has no storage usage";
        if (ViewFormatRules.UintStorageFormat(real.Backing.Format) != ViewFormatRules.UintStorageFormat(target.AttachmentFormat))
            return $"image format {(int)real.Backing.Format} and attachment format {(int)target.AttachmentFormat} differ in texel size";
        return null;
    }

    internal int TemporaryCount => _all.Count;

    internal int FreeTemporaryCount
    {
        get
        {
            var count = 0;
            foreach (var stack in _free.Values) count += stack.Count;
            return count;
        }
    }

    // Callers opting into attachment clears must use LOAD_OP_CLEAR for items marked ClearOnLoad.
    internal Scope Begin(CommandBuffer command, ReadOnlySpan<MixedSampleTarget> targets, uint width, uint height, uint layers, uint samples,
        bool allowLoadClear = false)
    {
        var items = new Substitution[targets.Length];
        for (var index = 0; index < targets.Length; index++)
        {
            ref readonly var target = ref targets[index];
            if (Unsupported(in target, samples, _device.StorageImageMultisampleSupported) is { } reason)
            {
                throw SubmissionScheduler.Fatal(
                    $"Mixed sample counts cannot be drawn through temporaries: target={index} " +
                    $"address=0x{target.Real.Description.Data.Address:X16} colorSamples=1 rasterSamples={samples}: {reason}.");
            }

            var texelBytes = TexelBytes(target.AttachmentFormat);
            var storage = ViewFormatRules.UintStorageFormat(target.AttachmentFormat);
            var key = new TemporaryKey(target.AttachmentFormat, width, height, layers, samples);
            var temporary = AcquireTemporary(in key, target.Real.Description.GuestFormat);
            var realView = new ImageViewDescription(storage, ImageViewType.Type2DArray, ImageAspectFlags.ColorBit,
                target.Range.BaseLevel, 1, target.Range.BaseLayer, layers, default, ImageUsageFlags.StorageBit);
            var temporaryView = realView with { BaseLevel = 0, BaseLayer = 0 };
            items[index] = new Substitution
            {
                Real = target.Real,
                Temporary = temporary,
                Key = key,
                RealStorage = target.Real.GetOrCreateView(realView),
                TemporaryStorage = temporary.GetOrCreateView(temporaryView),
                Attachment = temporary.GetOrCreateView(temporaryView with { Format = target.AttachmentFormat, Usage = ImageUsageFlags.ColorAttachmentBit }),
                Range = new SubresourceRange(target.Range.BaseLevel, 1, target.Range.BaseLayer, layers),
                TexelBytes = texelBytes,
            };
        }

        var vk = _device.Vk;
        for (var index = 0; index < items.Length; index++)
        {
            var item = items[index];
            ref readonly var target = ref targets[index];
            if (target.Clear)
            {
                // Resolve still needs the cleared real image as its comparison baseline.
                item.Real.Transition(AccessFlags.TransferWriteBit, item.Range, command);
                var clear = target.ClearValue;
                var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, item.Range.BaseLevel, 1, item.Range.BaseLayer, layers);
                vk.CmdClearColorImage(command, item.Real.Backing.Handle, ImageLayout.General, &clear, 1, &range);
                // A reinterpreted view can encode the same clear value into different bits.
                if (allowLoadClear && item.Real.Backing.Format == target.AttachmentFormat)
                {
                    item.ClearOnLoad = true;
                    continue;
                }
            }

            item.Real.Transition(AccessFlags.ShaderReadBit, item.Range, command);
            item.Temporary.Transition(AccessFlags.ShaderWriteBit, null, command);
            Dispatch(command, item, new PassKey(item.TexelBytes, samples, Resolve: false), width, height, layers);
            Broadcasts++;
        }

        // The scope renders into the temporaries; the real images are left in the state a plain attachment has.
        foreach (var item in items)
        {
            item.Temporary.Transition(AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit, null, command);
            item.Real.Transition(AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit, item.Range, command);
        }

        Begins++;
        return new Scope { Items = items, Width = width, Height = height, Layers = layers, Samples = samples };
    }

    // Records the resolve of every temporary into its real image and returns the temporaries to the pool.
    internal void End(CommandBuffer command, Scope scope)
    {
        foreach (var item in scope.Items)
        {
            item.Temporary.Transition(AccessFlags.ShaderReadBit, null, command);
            item.Real.Transition(AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit, item.Range, command);
            Dispatch(command, item, new PassKey(item.TexelBytes, scope.Samples, Resolve: true), scope.Width, scope.Height, scope.Layers);
            if (!_free.TryGetValue(item.Key, out var stack)) _free.Add(item.Key, stack = new Stack<CachedImage>());
            stack.Push(item.Temporary);
        }

        Resolves++;
    }

    // Whether a guest range overlaps one of the scope's real images.
    internal static bool Overlaps(Scope scope, ulong address, ulong size)
    {
        foreach (var item in scope.Items)
        {
            if (item.Real.Overlaps(address, size)) return true;
        }

        return false;
    }

    private CachedImage AcquireTemporary(in TemporaryKey key, GuestPixelFormat guestFormat)
    {
        if (_free.TryGetValue(key, out var stack) && stack.TryPop(out var kept)) return kept;
        if (_all.Count >= MaxKeptTemporaries) RetireFreeTemporaries();
        var description = ImageDescription.Create();
        description.Type = GuestImageType.Color2D;
        description.Extent = new Extent3D(key.Width, key.Height, 1);
        description.Resources = new SubresourceCount(1, key.Layers);
        description.Samples = key.Samples;
        description.Pitch = key.Width;
        description.PixelFormat = key.Format;
        description.GuestFormat = guestFormat;
        description.BytesPerBlock = ViewFormatRules.BlockBytes(key.Format);
        // A host-only image: it is never registered with the guest image cache and aliases no guest memory.
        var image = new CachedImage(_device, _scheduler, _backing, description, multisampleStorage: true);
        const ImageUsageFlags needed = ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.StorageBit;
        if ((image.Backing.Usage & needed) != needed || image.Backing.Samples != key.Samples)
        {
            var usage = image.Backing.Usage;
            image.Dispose();
            throw SubmissionScheduler.Fatal(
                $"Mixed color and depth sample counts cannot be drawn through temporaries: the device offers no multisample color " +
                $"attachment with storage for format {(int)key.Format} at {key.Samples} samples (usage=0x{(uint)usage:X}).");
        }

        image.Uses.RenderTarget = true;
        image.TouchResidency();
        _all.Add(image);
        return image;
    }

    // Past the limit (a title that changes its render resolution), the idle temporaries are destroyed once the GPU is done.
    private void RetireFreeTemporaries()
    {
        foreach (var stack in _free.Values)
        {
            while (stack.TryPop(out var image))
            {
                _all.Remove(image);
                _scheduler.QueueCompletionAction(image.Dispose);
            }
        }

        _free.Clear();
    }

    private Pipeline PipelineFor(in PassKey key)
    {
        if (_pipelines.TryGetValue(key, out var pipeline)) return pipeline;
        var bytes = key.Resolve
            ? MixedSampleShaders.CreateResolve(key.TexelBytes, key.Samples)
            : MixedSampleShaders.CreateBroadcast(key.TexelBytes, key.Samples);
        ShaderModule module;
        fixed (byte* code = bytes)
        {
            var info = new ShaderModuleCreateInfo { SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)bytes.Length, PCode = (uint*)code };
            Check(_device.Vk.CreateShaderModule(_device.Device, &info, null, out module), "vkCreateShaderModule");
        }

        try
        {
            fixed (byte* entry = "main\0"u8)
            {
                var info = new ComputePipelineCreateInfo
                {
                    SType = StructureType.ComputePipelineCreateInfo, Layout = _layout,
                    Stage = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo,
                        Stage = ShaderStageFlags.ComputeBit, Module = module, PName = entry },
                };
                Check(_device.Vk.CreateComputePipelines(_device.Device, default, 1, &info, null, out pipeline), "vkCreateComputePipelines");
            }

            _pipelines.Add(key, pipeline);
            return pipeline;
        }
        finally { _device.Vk.DestroyShaderModule(_device.Device, module, null); }
    }

    private void Dispatch(CommandBuffer command, Substitution item, in PassKey key, uint width, uint height, uint layers)
    {
        var pipeline = PipelineFor(in key);
        var set = _sets.Allocate(_setLayout);
        var infos = stackalloc DescriptorImageInfo[2];
        infos[0] = new(default, item.RealStorage, ImageLayout.General);
        infos[1] = new(default, item.TemporaryStorage, ImageLayout.General);
        var writes = stackalloc WriteDescriptorSet[2];
        for (uint i = 0; i < 2; i++)
            writes[i] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = i,
                DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = infos + i };
        var vk = _device.Vk;
        vk.UpdateDescriptorSets(_device.Device, 2, writes, 0, null);
        vk.CmdBindPipeline(command, PipelineBindPoint.Compute, pipeline);
        vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, _layout, 0, 1, &set, 0, null);
        uint* size = stackalloc uint[2] { width, height };
        vk.CmdPushConstants(command, _layout, ShaderStageFlags.ComputeBit, 0, 8, size);
        vk.CmdDispatch(command, (width + 7) / 8, (height + 7) / 8, layers);
        NativeBindingEpoch.Advance();
    }

    private static void Check(Result result, string operation)
    {
        if (result != Result.Success) throw SubmissionScheduler.Fatal($"Cannot create mixed-sample color resources: {operation} failed: {result}.");
    }

    public void Dispose()
    {
        _sets.Dispose();
        foreach (var pipeline in _pipelines.Values) _device.Vk.DestroyPipeline(_device.Device, pipeline, null);
        _pipelines.Clear();
        foreach (var image in _all) image.Dispose();
        _all.Clear();
        _free.Clear();
        if (_layout.Handle != 0) _device.Vk.DestroyPipelineLayout(_device.Device, _layout, null);
        if (_setLayout.Handle != 0) _device.Vk.DestroyDescriptorSetLayout(_device.Device, _setLayout, null);
    }
}
