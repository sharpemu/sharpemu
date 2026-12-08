// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Overlay;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Core.Native;
using SkiaSharp;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private const uint MaxLayerDescriptorSets = 64;
        private const int PqLutSize = 16384;

        private static readonly float[] SrgbToLinear = BuildSrgbToLinear();

        private readonly Dictionary<OverlayLayer, LayerTarget> _layerTargets = new(ReferenceEqualityComparer.Instance);
        private readonly List<LayerDraw> _layerDraws = [];
        private RenderPass _layerRenderPass;
        private DescriptorSetLayout _layerDescriptorSetLayout;
        private PipelineLayout _layerPipelineLayout;
        private Pipeline _layerPipeline;
        private DescriptorPool _layerDescriptorPool;
        private Sampler _layerSampler;
        private readonly byte[] _pqLut = new byte[PqLutSize];
        private float _pqLutWhiteLevel = -1;

        private sealed class LayerTarget
        {
            public Image Image;
            public DeviceMemory ImageMemory;
            public ImageView View;
            public DescriptorSet DescriptorSet;
            public bool Initialized;
            public SKRectI Bounds;
            public int UsedHeight;
            public long ImageRevision = -1;
            public long PixelsRevision = -1;
            public bool ImagePq;
            public byte[] Pixels = [];
            public byte[] PqPixels = [];
            public VkBuffer[] Staging = [];
            public DeviceMemory[] StagingMemory = [];
            public nint[] StagingMapped = [];
        }

        private readonly record struct LayerDraw(LayerTarget Target, int X, int Y);

        private Format LayerImageFormat =>
            PresentationTargetFormat is Format.B8G8R8A8Srgb or Format.R8G8B8A8Srgb
                ? Format.B8G8R8A8Srgb
                : Format.B8G8R8A8Unorm;

        private void RecordOverlayLayers(uint imageIndex, int frameSlot, bool hdrFrame, bool systemOnly = false)
        {
            var pq = hdrFrame && _hdrOutputActive;
            _layerDraws.Clear();
            foreach (var layer in OverlayLayers.Snapshot())
            {
                var revision = layer.Revision;
                if (!layer.IsVisible || systemOnly && layer.Order < OverlayLayer.SystemOrder)
                {
                    continue;
                }

                if (!_layerTargets.TryGetValue(layer, out var target))
                {
                    var bounds = layer.Bounds((int)_extent.Width, (int)_extent.Height);
                    if (bounds.Width <= 0 || bounds.Height <= 0 || bounds.Left < 0 || bounds.Top < 0 ||
                        bounds.Right > _extent.Width || bounds.Bottom > _extent.Height ||
                        _layerTargets.Count >= MaxLayerDescriptorSets)
                    {
                        continue;
                    }

                    EnsureLayerCompositor();
                    target = CreateLayerTarget(bounds);
                    _layerTargets[layer] = target;
                }

                if (target.StagingMapped.Length <= frameSlot)
                {
                    continue;
                }

                if (target.ImageRevision != revision || target.ImagePq != pq)
                {
                    if (target.PixelsRevision != revision)
                    {
                        var unit = OverlayStyle.UnitFor(_extent.Height);
                        target.UsedHeight = OverlayPainter.RenderInto(
                            target.Pixels,
                            target.Bounds.Width,
                            target.Bounds.Height,
                            canvas => layer.Render(canvas, target.Bounds.Width, target.Bounds.Height, unit));
                        Unpremultiply(target.Pixels.AsSpan(0, target.Bounds.Width * target.UsedHeight * 4));
                        target.PixelsRevision = revision;
                    }

                    RecordLayerUpload(target, frameSlot, pq);
                    target.ImageRevision = revision;
                    target.ImagePq = pq;
                }

                _layerDraws.Add(new LayerDraw(
                    target,
                    target.Bounds.Left + layer.HorizontalOffset,
                    target.Bounds.Top + (target.Bounds.Height - target.UsedHeight) / 2));
            }

            if (_layerDraws.Count > 0)
            {
                RecordLayerComposite(imageIndex);
            }
        }

        private static void Unpremultiply(Span<byte> bgra)
        {
            for (var offset = 0; offset < bgra.Length; offset += 4)
            {
                var alpha = bgra[offset + 3];
                if (alpha is 0 or 255)
                {
                    continue;
                }

                bgra[offset] = (byte)Math.Min(255, (bgra[offset] * 255 + alpha / 2) / alpha);
                bgra[offset + 1] = (byte)Math.Min(255, (bgra[offset + 1] * 255 + alpha / 2) / alpha);
                bgra[offset + 2] = (byte)Math.Min(255, (bgra[offset + 2] * 255 + alpha / 2) / alpha);
            }
        }

        private static float[] BuildSrgbToLinear()
        {
            var table = new float[256];
            for (var index = 0; index < table.Length; index++)
            {
                var value = index / 255.0;
                table[index] = (float)(value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4));
            }

            return table;
        }

        private void EnsurePqLut()
        {
            if (_pqLutWhiteLevel == _hdrSdrWhiteLevel)
            {
                return;
            }

            const double m1 = 2610.0 / 16384.0;
            const double m2 = 2523.0 / 32.0;
            const double c1 = 3424.0 / 4096.0;
            const double c2 = 2413.0 / 128.0;
            const double c3 = 2392.0 / 128.0;
            var whiteNits = _hdrSdrWhiteLevel * 80.0;
            for (var index = 0; index < PqLutSize; index++)
            {
                var luminance = Math.Pow(index / (double)(PqLutSize - 1) * whiteNits / 10000.0, m1);
                var code = Math.Pow((c1 + c2 * luminance) / (1 + c3 * luminance), m2);
                _pqLut[index] = (byte)Math.Clamp((int)Math.Round(code * 255), 0, 255);
            }

            _pqLutWhiteLevel = _hdrSdrWhiteLevel;
        }

        private void EncodePq(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            EnsurePqLut();
            const float scale = PqLutSize - 1;
            for (var offset = 0; offset < source.Length; offset += 4)
            {
                var blue = SrgbToLinear[source[offset]];
                var green = SrgbToLinear[source[offset + 1]];
                var red = SrgbToLinear[source[offset + 2]];
                var red2020 = 0.627404f * red + 0.329283f * green + 0.043313f * blue;
                var green2020 = 0.069097f * red + 0.919540f * green + 0.011362f * blue;
                var blue2020 = 0.016391f * red + 0.088013f * green + 0.895595f * blue;
                destination[offset] = _pqLut[(int)(Math.Clamp(blue2020, 0f, 1f) * scale + 0.5f)];
                destination[offset + 1] = _pqLut[(int)(Math.Clamp(green2020, 0f, 1f) * scale + 0.5f)];
                destination[offset + 2] = _pqLut[(int)(Math.Clamp(red2020, 0f, 1f) * scale + 0.5f)];
                destination[offset + 3] = source[offset + 3];
            }
        }

        private void EnsureLayerCompositor()
        {
            if (_layerPipeline.Handle != 0)
            {
                return;
            }

            var colorAttachment = new AttachmentDescription
            {
                Format = PresentationTargetFormat,
                Samples = SampleCountFlags.Count1Bit,
                LoadOp = AttachmentLoadOp.Load,
                StoreOp = AttachmentStoreOp.Store,
                StencilLoadOp = AttachmentLoadOp.DontCare,
                StencilStoreOp = AttachmentStoreOp.DontCare,
                InitialLayout = ImageLayout.ColorAttachmentOptimal,
                FinalLayout = ImageLayout.ColorAttachmentOptimal,
            };
            var colorReference = new AttachmentReference(0, ImageLayout.ColorAttachmentOptimal);
            var subpass = new SubpassDescription
            {
                PipelineBindPoint = PipelineBindPoint.Graphics,
                ColorAttachmentCount = 1,
                PColorAttachments = &colorReference,
            };
            var renderPassInfo = new RenderPassCreateInfo
            {
                SType = StructureType.RenderPassCreateInfo,
                AttachmentCount = 1,
                PAttachments = &colorAttachment,
                SubpassCount = 1,
                PSubpasses = &subpass,
            };
            Check(_vk.CreateRenderPass(_device, &renderPassInfo, null, out _layerRenderPass),
                "vkCreateRenderPass(overlay layers)");

            var binding = new DescriptorSetLayoutBinding
            {
                Binding = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.FragmentBit,
            };
            var descriptorLayoutInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = 1,
                PBindings = &binding,
            };
            Check(_vk.CreateDescriptorSetLayout(_device, &descriptorLayoutInfo, null, out _layerDescriptorSetLayout),
                "vkCreateDescriptorSetLayout(overlay layers)");

            var poolSize = new DescriptorPoolSize
            {
                Type = DescriptorType.CombinedImageSampler,
                DescriptorCount = MaxLayerDescriptorSets,
            };
            var poolInfo = new DescriptorPoolCreateInfo
            {
                SType = StructureType.DescriptorPoolCreateInfo,
                MaxSets = MaxLayerDescriptorSets,
                PoolSizeCount = 1,
                PPoolSizes = &poolSize,
            };
            Check(_vk.CreateDescriptorPool(_device, &poolInfo, null, out _layerDescriptorPool),
                "vkCreateDescriptorPool(overlay layers)");

            var samplerInfo = new SamplerCreateInfo
            {
                SType = StructureType.SamplerCreateInfo,
                MagFilter = Filter.Nearest,
                MinFilter = Filter.Nearest,
                MipmapMode = SamplerMipmapMode.Nearest,
                AddressModeU = SamplerAddressMode.ClampToEdge,
                AddressModeV = SamplerAddressMode.ClampToEdge,
                AddressModeW = SamplerAddressMode.ClampToEdge,
            };
            Check(_vk.CreateSampler(_device, &samplerInfo, null, out _layerSampler), "vkCreateSampler(overlay layers)");

            var setLayout = _layerDescriptorSetLayout;
            var pipelineLayoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1,
                PSetLayouts = &setLayout,
            };
            Check(_vk.CreatePipelineLayout(_device, &pipelineLayoutInfo, null, out _layerPipelineLayout),
                "vkCreatePipelineLayout(overlay layers)");
            CreateLayerPipeline();
        }

        private void CreateLayerPipeline()
        {
            var vertexModule = CreateShaderModule(SpirvFixedShaders.CreateFullscreenVertex(1));
            var fragmentModule = CreateShaderModule(SpirvFixedShaders.CreateCopyFragment());
            var entryPoint = (byte*)SilkMarshal.StringToPtr("main");
            try
            {
                var stages = stackalloc PipelineShaderStageCreateInfo[2];
                stages[0] = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.VertexBit,
                    Module = vertexModule,
                    PName = entryPoint,
                };
                stages[1] = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.FragmentBit,
                    Module = fragmentModule,
                    PName = entryPoint,
                };
                var vertexInput = new PipelineVertexInputStateCreateInfo
                {
                    SType = StructureType.PipelineVertexInputStateCreateInfo,
                };
                var inputAssembly = new PipelineInputAssemblyStateCreateInfo
                {
                    SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                    Topology = PrimitiveTopology.TriangleList,
                };
                var viewportState = new PipelineViewportStateCreateInfo
                {
                    SType = StructureType.PipelineViewportStateCreateInfo,
                    ViewportCount = 1,
                    ScissorCount = 1,
                };
                var rasterization = new PipelineRasterizationStateCreateInfo
                {
                    SType = StructureType.PipelineRasterizationStateCreateInfo,
                    PolygonMode = PolygonMode.Fill,
                    CullMode = CullModeFlags.None,
                    FrontFace = FrontFace.CounterClockwise,
                    LineWidth = 1,
                };
                var multisample = new PipelineMultisampleStateCreateInfo
                {
                    SType = StructureType.PipelineMultisampleStateCreateInfo,
                    RasterizationSamples = SampleCountFlags.Count1Bit,
                };
                var blendAttachment = new PipelineColorBlendAttachmentState
                {
                    BlendEnable = true,
                    SrcColorBlendFactor = BlendFactor.SrcAlpha,
                    DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha,
                    ColorBlendOp = BlendOp.Add,
                    SrcAlphaBlendFactor = BlendFactor.Zero,
                    DstAlphaBlendFactor = BlendFactor.One,
                    AlphaBlendOp = BlendOp.Add,
                    ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit,
                };
                var blend = new PipelineColorBlendStateCreateInfo
                {
                    SType = StructureType.PipelineColorBlendStateCreateInfo,
                    AttachmentCount = 1,
                    PAttachments = &blendAttachment,
                };
                var dynamicStates = stackalloc DynamicState[] { DynamicState.Viewport, DynamicState.Scissor };
                var dynamicState = new PipelineDynamicStateCreateInfo
                {
                    SType = StructureType.PipelineDynamicStateCreateInfo,
                    DynamicStateCount = 2,
                    PDynamicStates = dynamicStates,
                };
                var pipelineInfo = new GraphicsPipelineCreateInfo
                {
                    SType = StructureType.GraphicsPipelineCreateInfo,
                    StageCount = 2,
                    PStages = stages,
                    PVertexInputState = &vertexInput,
                    PInputAssemblyState = &inputAssembly,
                    PViewportState = &viewportState,
                    PRasterizationState = &rasterization,
                    PMultisampleState = &multisample,
                    PColorBlendState = &blend,
                    PDynamicState = &dynamicState,
                    Layout = _layerPipelineLayout,
                    RenderPass = _layerRenderPass,
                };
                Check(
                    _vk.CreateGraphicsPipelines(_device, _pipelineCache, 1, &pipelineInfo, null, out _layerPipeline),
                    "vkCreateGraphicsPipelines(overlay layers)");
                MarkPipelineCacheDirty();
            }
            finally
            {
                SilkMarshal.Free((nint)entryPoint);
                _vk.DestroyShaderModule(_device, fragmentModule, null);
                _vk.DestroyShaderModule(_device, vertexModule, null);
            }
        }

        private LayerTarget CreateLayerTarget(SKRectI bounds)
        {
            var target = new LayerTarget { Bounds = bounds, Pixels = new byte[checked(bounds.Width * bounds.Height * 4)] };
            var bytes = (ulong)target.Pixels.Length;
            var format = LayerImageFormat;
            var imageInfo = new ImageCreateInfo
            {
                SType = StructureType.ImageCreateInfo,
                ImageType = ImageType.Type2D,
                Format = format,
                Extent = new Extent3D((uint)bounds.Width, (uint)bounds.Height, 1),
                MipLevels = 1,
                ArrayLayers = 1,
                Samples = SampleCountFlags.Count1Bit,
                Tiling = ImageTiling.Optimal,
                Usage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit,
                SharingMode = SharingMode.Exclusive,
                InitialLayout = ImageLayout.Undefined,
            };
            Check(_vk.CreateImage(_device, &imageInfo, null, out target.Image), "vkCreateImage(overlay layer)");
            _vk.GetImageMemoryRequirements(_device, target.Image, out var requirements);
            var memoryInfo = new MemoryAllocateInfo
            {
                SType = StructureType.MemoryAllocateInfo,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
            };
            Check(_deviceInfo.AllocateMemory(memoryInfo, out target.ImageMemory), "vkAllocateMemory(overlay layer)");
            Check(_vk.BindImageMemory(_device, target.Image, target.ImageMemory, 0), "vkBindImageMemory(overlay layer)");
            var viewInfo = new ImageViewCreateInfo
            {
                SType = StructureType.ImageViewCreateInfo,
                Image = target.Image,
                ViewType = ImageViewType.Type2D,
                Format = format,
                SubresourceRange = ColorSubresourceRange(),
            };
            Check(_vk.CreateImageView(_device, &viewInfo, null, out target.View), "vkCreateImageView(overlay layer)");

            var setLayout = _layerDescriptorSetLayout;
            var allocateInfo = new DescriptorSetAllocateInfo
            {
                SType = StructureType.DescriptorSetAllocateInfo,
                DescriptorPool = _layerDescriptorPool,
                DescriptorSetCount = 1,
                PSetLayouts = &setLayout,
            };
            Check(_vk.AllocateDescriptorSets(_device, &allocateInfo, out target.DescriptorSet),
                "vkAllocateDescriptorSets(overlay layer)");
            var imageDescriptor = new DescriptorImageInfo
            {
                Sampler = _layerSampler,
                ImageView = target.View,
                ImageLayout = ImageLayout.ShaderReadOnlyOptimal,
            };
            var write = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = target.DescriptorSet,
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &imageDescriptor,
            };
            _vk.UpdateDescriptorSets(_device, 1, &write, 0, null);

            target.Staging = new VkBuffer[MaxFramesInFlight];
            target.StagingMemory = new DeviceMemory[MaxFramesInFlight];
            target.StagingMapped = new nint[MaxFramesInFlight];
            for (var slot = 0; slot < MaxFramesInFlight; slot++)
            {
                target.Staging[slot] = CreateBuffer(
                    bytes,
                    BufferUsageFlags.TransferSrcBit,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
                    out target.StagingMemory[slot]);
                void* mapped;
                Check(
                    _vk.MapMemory(_device, target.StagingMemory[slot], 0, bytes, 0, &mapped),
                    "vkMapMemory(overlay layer staging)");
                target.StagingMapped[slot] = (nint)mapped;
            }

            return target;
        }

        private void DestroyOverlayLayerTargets()
        {
            foreach (var target in _layerTargets.Values)
            {
                if (target.View.Handle != 0)
                {
                    _vk.DestroyImageView(_device, target.View, null);
                }
                if (target.Image.Handle != 0)
                {
                    _vk.DestroyImage(_device, target.Image, null);
                }
                if (target.ImageMemory.Handle != 0)
                {
                    _deviceInfo.FreeMemory(target.ImageMemory);
                }
                for (var slot = 0; slot < target.Staging.Length; slot++)
                {
                    if (target.Staging[slot].Handle != 0)
                    {
                        _vk.DestroyBuffer(_device, target.Staging[slot], null);
                    }
                    if (target.StagingMemory[slot].Handle != 0)
                    {
                        _deviceInfo.FreeMemory(target.StagingMemory[slot]);
                    }
                }
            }

            _layerTargets.Clear();
            _layerDraws.Clear();
            DestroyLayerCompositor();
            _overlayTargetEpoch++;
        }

        private void DestroyLayerCompositor()
        {
            if (_layerPipeline.Handle != 0)
            {
                _vk.DestroyPipeline(_device, _layerPipeline, null);
                _layerPipeline = default;
            }
            if (_layerPipelineLayout.Handle != 0)
            {
                _vk.DestroyPipelineLayout(_device, _layerPipelineLayout, null);
                _layerPipelineLayout = default;
            }
            if (_layerDescriptorPool.Handle != 0)
            {
                _vk.DestroyDescriptorPool(_device, _layerDescriptorPool, null);
                _layerDescriptorPool = default;
            }
            if (_layerDescriptorSetLayout.Handle != 0)
            {
                _vk.DestroyDescriptorSetLayout(_device, _layerDescriptorSetLayout, null);
                _layerDescriptorSetLayout = default;
            }
            if (_layerSampler.Handle != 0)
            {
                _vk.DestroySampler(_device, _layerSampler, null);
                _layerSampler = default;
            }
            if (_layerRenderPass.Handle != 0)
            {
                _vk.DestroyRenderPass(_device, _layerRenderPass, null);
                _layerRenderPass = default;
            }
        }

        private void RecordLayerUpload(LayerTarget target, int frameSlot, bool pq)
        {
            var pixels = target.Pixels;
            if (pq)
            {
                if (target.PqPixels.Length != pixels.Length)
                {
                    target.PqPixels = new byte[pixels.Length];
                }

                EncodePq(pixels, target.PqPixels);
                pixels = target.PqPixels;
            }

            fixed (byte* source = pixels)
            {
                System.Buffer.MemoryCopy(
                    source,
                    (void*)target.StagingMapped[frameSlot],
                    pixels.Length,
                    pixels.Length);
            }

            var toTransferDst = new ImageMemoryBarrier2
            {
                SType = StructureType.ImageMemoryBarrier2,
                SrcAccessMask = target.Initialized ? AccessFlags2.ShaderReadBit : 0,
                DstAccessMask = AccessFlags2.TransferWriteBit,
                OldLayout = target.Initialized ? ImageLayout.ShaderReadOnlyOptimal : ImageLayout.Undefined,
                NewLayout = ImageLayout.TransferDstOptimal,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = target.Image,
                SubresourceRange = ColorSubresourceRange(),
            };
            VulkanSynchronization.PipelineBarrier(_vk,
                _commandBuffer,
                PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit,
                PipelineStageFlags.TransferBit,
                0, 0, null, 0, null, 1, &toTransferDst);

            var copyRegion = new BufferImageCopy
            {
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D((uint)target.Bounds.Width, (uint)target.Bounds.Height, 1),
            };
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _vk.CmdCopyBufferToImage(
                    _commandBuffer,
                    target.Staging[frameSlot],
                    target.Image,
                    ImageLayout.TransferDstOptimal,
                    1,
                    &copyRegion);
            }

            var toShaderRead = new ImageMemoryBarrier2
            {
                SType = StructureType.ImageMemoryBarrier2,
                SrcAccessMask = AccessFlags2.TransferWriteBit,
                DstAccessMask = AccessFlags2.ShaderReadBit,
                OldLayout = ImageLayout.TransferDstOptimal,
                NewLayout = ImageLayout.ShaderReadOnlyOptimal,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = target.Image,
                SubresourceRange = ColorSubresourceRange(),
            };
            VulkanSynchronization.PipelineBarrier(_vk,
                _commandBuffer,
                PipelineStageFlags.TransferBit,
                PipelineStageFlags.FragmentShaderBit,
                0, 0, null, 0, null, 1, &toShaderRead);
            target.Initialized = true;
        }

        private void RecordLayerComposite(uint imageIndex)
        {
            var presentationTarget = PresentationTargetImage(imageIndex);
            var toColorAttachment = new ImageMemoryBarrier2
            {
                SType = StructureType.ImageMemoryBarrier2,
                SrcAccessMask = AccessFlags2.MemoryWriteBit,
                DstAccessMask = AccessFlags2.ColorAttachmentReadBit | AccessFlags2.ColorAttachmentWriteBit,
                OldLayout = PresentationTargetFinalLayout,
                NewLayout = ImageLayout.ColorAttachmentOptimal,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = presentationTarget,
                SubresourceRange = ColorSubresourceRange(),
            };
            VulkanSynchronization.PipelineBarrier(_vk,
                _commandBuffer,
                PipelineStageFlags.AllCommandsBit,
                PipelineStageFlags.ColorAttachmentOutputBit,
                0, 0, null, 0, null, 1, &toColorAttachment);

            var renderPassInfo = new RenderPassBeginInfo
            {
                SType = StructureType.RenderPassBeginInfo,
                RenderPass = _layerRenderPass,
                Framebuffer = _framebuffers[imageIndex],
                RenderArea = new Rect2D(new Offset2D(0, 0), _extent),
            };
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _vk.CmdBeginRenderPass(_commandBuffer, &renderPassInfo, SubpassContents.Inline);
                _vk.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, _layerPipeline);
            }

            GraphicsDynamicStateEpoch.Advance();
            NativeBindingEpoch.Advance();
            foreach (var draw in _layerDraws)
            {
                var target = draw.Target;
                var left = Math.Max(0, draw.X);
                var top = Math.Max(0, draw.Y);
                var right = Math.Min((int)_extent.Width, draw.X + target.Bounds.Width);
                var bottom = Math.Min((int)_extent.Height, draw.Y + target.UsedHeight);
                if (right <= left || bottom <= top)
                {
                    continue;
                }

                var viewport = new Viewport(draw.X, draw.Y, target.Bounds.Width, target.Bounds.Height, 0, 1);
                var scissor = new Rect2D(new Offset2D(left, top), new Extent2D((uint)(right - left), (uint)(bottom - top)));
                var descriptorSet = target.DescriptorSet;
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetViewport(_commandBuffer, 0, 1, &viewport);
                    _vk.CmdSetScissor(_commandBuffer, 0, 1, &scissor);
                    _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _layerPipelineLayout, 0, 1,
                        &descriptorSet, 0, null);
                    _vk.CmdDraw(_commandBuffer, 3, 1, 0, 0);
                }
            }

            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _vk.CmdEndRenderPass(_commandBuffer);
            }

            var toFinal = new ImageMemoryBarrier2
            {
                SType = StructureType.ImageMemoryBarrier2,
                SrcAccessMask = AccessFlags2.ColorAttachmentWriteBit,
                DstAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit,
                OldLayout = ImageLayout.ColorAttachmentOptimal,
                NewLayout = PresentationTargetFinalLayout,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = presentationTarget,
                SubresourceRange = ColorSubresourceRange(),
            };
            VulkanSynchronization.PipelineBarrier(_vk,
                _commandBuffer,
                PipelineStageFlags.ColorAttachmentOutputBit,
                PipelineStageFlags.AllCommandsBit,
                0, 0, null, 0, null, 1, &toFinal);
        }
    }
}
