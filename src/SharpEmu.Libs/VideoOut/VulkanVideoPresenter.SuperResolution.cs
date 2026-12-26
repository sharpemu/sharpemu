// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Upscaling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Psml;
using SharpEmu.Libs.VideoOut.Upscaling;
using Silk.NET.Vulkan;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private static readonly ShaderImageShape SuperResolutionSampledShape = new(false, false, false, false, TextureNumericClass.Float);
    private static readonly ShaderImageShape SuperResolutionStorageShape = new(false, false, true, false, TextureNumericClass.Float);

    private sealed partial class Presenter
    {
        public void DispatchSuperResolution(SuperResolutionDispatch dispatch)
        {
            if (OnCommandThread)
            {
                var (address, size) = SuperResolutionOutputRange(dispatch);
                _commandThread!.PostRange(() => DispatchSuperResolution(dispatch), address, size, CommandThread.RangeKind.Copy);
                return;
            }

            Recording.RecordSuperResolution(dispatch);
        }

        private void ReleaseIdleSuperResolution()
        {
            if (_superResolution is not { } service || !service.WentIdle())
            {
                return;
            }

            _ = CurrentRecordingBuffer();
            _scheduler.Finish();
            CollectCompletedGuestSubmissions(waitForOldest: false);
            service.ReleaseResources();
            DestroySuperResolutionImages();
        }

        private void DestroySuperResolutionImages()
        {
            DestroySuperResolutionStaging(_superResolutionStaging);
            DestroySuperResolutionStaging(_superResolutionMotion);
            _superResolutionStaging = null;
            _superResolutionMotion = null;
        }

        internal sealed record SuperResolutionStaging(Image Image, DeviceMemory Memory, ImageView View, Format Format, uint Width, uint Height)
        {
            public bool Initialized { get; set; }
        }

        private SuperResolutionStaging? _superResolutionStaging;
        private SuperResolutionStaging? _superResolutionMotion;

        internal SuperResolutionStaging? AcquireSuperResolutionStaging(Format format, uint width, uint height) =>
            AcquireSuperResolutionImage(ref _superResolutionStaging, "staging", format, width, height,
                FormatFeatureFlags.StorageImageBit | FormatFeatureFlags.BlitSrcBit | FormatFeatureFlags.BlitDstBit |
                FormatFeatureFlags.SampledImageFilterLinearBit);

        internal SuperResolutionStaging? AcquireSuperResolutionMotion(uint width, uint height) =>
            AcquireSuperResolutionImage(ref _superResolutionMotion, "motion", SparseMotionResolve.MotionFormat, width, height,
                FormatFeatureFlags.StorageImageBit | FormatFeatureFlags.SampledImageBit);

        private SuperResolutionStaging? AcquireSuperResolutionImage(ref SuperResolutionStaging? slot, string name, Format format,
            uint width, uint height, FormatFeatureFlags required)
        {
            if (slot is { } current && current.Format == format && current.Width == width && current.Height == height)
            {
                return current;
            }

            _vk.GetPhysicalDeviceFormatProperties(_physicalDevice, format, out var properties);
            if ((properties.OptimalTilingFeatures & required) != required)
            {
                return null;
            }

            if (slot is { } retired)
            {
                slot = null;
                _scheduler.QueueCompletionAction(() => DestroySuperResolutionStaging(retired));
            }

            var imageInfo = new ImageCreateInfo
            {
                SType = StructureType.ImageCreateInfo,
                ImageType = ImageType.Type2D,
                Format = format,
                Extent = new Extent3D(width, height, 1),
                MipLevels = 1,
                ArrayLayers = 1,
                Samples = SampleCountFlags.Count1Bit,
                Tiling = ImageTiling.Optimal,
                Usage = ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit,
                SharingMode = SharingMode.Exclusive,
                InitialLayout = ImageLayout.Undefined,
            };
            Check(_vk.CreateImage(_device, &imageInfo, null, out var image), $"vkCreateImage(super resolution {name})");
            _vk.GetImageMemoryRequirements(_device, image, out var requirements);
            var allocationInfo = new MemoryAllocateInfo
            {
                SType = StructureType.MemoryAllocateInfo,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
            };
            DeviceMemory memory = default;
            ImageView view = default;
            try
            {
                Check(_deviceInfo.AllocateMemory(allocationInfo, out memory), $"vkAllocateMemory(super resolution {name})");
                Check(_vk.BindImageMemory(_device, image, memory, 0), $"vkBindImageMemory(super resolution {name})");
                var viewInfo = new ImageViewCreateInfo
                {
                    SType = StructureType.ImageViewCreateInfo,
                    Image = image,
                    ViewType = ImageViewType.Type2D,
                    Format = format,
                    SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
                };
                Check(_vk.CreateImageView(_device, &viewInfo, null, out view), $"vkCreateImageView(super resolution {name})");
            }
            catch
            {
                if (view.Handle != 0)
                {
                    _vk.DestroyImageView(_device, view, null);
                }

                _deviceInfo.FreeMemory(memory);
                _vk.DestroyImage(_device, image, null);
                throw;
            }

            SetDebugName(ObjectType.Image, image.Handle, $"super resolution {name} {width}x{height} {format}");
            return slot = new SuperResolutionStaging(image, memory, view, format, width, height);
        }

        private void DestroySuperResolutionStaging(SuperResolutionStaging? staging)
        {
            if (staging is null)
            {
                return;
            }

            _vk.DestroyImageView(_device, staging.View, null);
            _vk.DestroyImage(_device, staging.Image, null);
            _deviceInfo.FreeMemory(staging.Memory);
        }

        private static (ulong Address, ulong Size) SuperResolutionOutputRange(SuperResolutionDispatch dispatch)
        {
            if (!dispatch.Has(SuperResolutionInput.OutputColor))
            {
                return (0, 0);
            }

            try
            {
                using (ImageRequestBuilders.RejectInvalidDescriptors())
                {
                    var data = ImageRequestBuilders.Texture(dispatch.Texture(SuperResolutionInput.OutputColor), SuperResolutionStorageShape).Request.Description.Data;
                    return (data.Address, data.Size);
                }
            }
            catch (TextureDescriptorRejectedException)
            {
                return (0, 0);
            }
        }

        private Result CreateSwapchainThroughHooks(SwapchainCreateInfoKHR* info, out SwapchainKHR swapchain)
        {
            if (_streamline is { HasSwapchainProxies: true } streamline)
            {
                SwapchainKHR created = default;
                var result = streamline.CreateSwapchainProxy(_device, info, null, &created);
                swapchain = created;
                return result;
            }

            return _swapchainApi.CreateSwapchain(_device, info, null, out swapchain);
        }

        private Result GetSwapchainImagesThroughHooks(SwapchainKHR swapchain, uint* count, Image* images) =>
            _streamline is { HasSwapchainProxies: true } streamline
                ? streamline.GetSwapchainImagesProxy(_device, swapchain, count, images)
                : _swapchainApi.GetSwapchainImages(_device, swapchain, count, images);

        private void DestroySwapchainThroughHooks(SwapchainKHR swapchain)
        {
            if (_streamline is { HasSwapchainProxies: true } streamline)
            {
                streamline.DestroySwapchainProxy(_device, swapchain, null);
                return;
            }

            _swapchainApi.DestroySwapchain(_device, swapchain, null);
        }

        private Result AcquireNextImageThroughHooks(SwapchainKHR swapchain, ulong timeout, VkSemaphore semaphore, uint* imageIndex) =>
            _streamline is { HasSwapchainProxies: true } streamline
                ? streamline.AcquireNextImageProxy(_device, swapchain, timeout, semaphore, default, imageIndex)
                : _swapchainApi.AcquireNextImage(_device, swapchain, timeout, semaphore, default, imageIndex);

        private Result QueuePresentThroughHooks(Queue queue, PresentInfoKHR* presentInfo) =>
            _streamline is { HasSwapchainProxies: true } streamline
                ? streamline.QueuePresentProxy(queue, presentInfo)
                : _swapchainApi.QueuePresent(queue, presentInfo);
    }

    private sealed partial class RecordingHost
    {
        private int _superResolutionWarnings;
        private bool _sparseMotionWarned;

        internal void RecordSuperResolution(SuperResolutionDispatch dispatch)
        {
            if (_presenter._deviceLost || _presenter._superResolution is not { } service)
            {
                return;
            }

            if (!dispatch.Has(SuperResolutionInput.OutputColor) || !dispatch.Has(SuperResolutionInput.Color))
            {
                WarnSuperResolution($"the dispatch has no output or input color (inputs=0x{dispatch.TextureMask:X2})");
                return;
            }

            var passThrough = (dispatch.Flags & SuperResolutionFlags.PassThrough) != 0;
            var fsrRuntime = passThrough ? null : service.Fsr;
            var xessRuntime = service.Xess;
            if (fsrRuntime is not null)
            {
                Debug.Assert(!_worker);
                _scheduler.Timeline.RefreshCompletedTick();
                var waitTick = fsrRuntime.WaitTick(_scheduler.CompletedTick);
                if (waitTick != 0)
                {
                    if (waitTick == _scheduler.CurrentTick)
                    {
                        FlushBatchedGuestCommands();
                    }

                    _scheduler.Wait(waitTick);
                    fsrRuntime.WaitTick(_scheduler.CompletedTick);
                }
            }

            var inputs = new List<(SuperResolutionInput Input, bool Storage)>
            {
                (SuperResolutionInput.OutputColor, true),
                (SuperResolutionInput.Color, false),
            };
            foreach (var optional in (ReadOnlySpan<SuperResolutionInput>)[SuperResolutionInput.Depth, SuperResolutionInput.MotionVectors, SuperResolutionInput.Exposure])
            {
                if (dispatch.Has(optional))
                {
                    inputs.Add((optional, false));
                }
            }

            if ((fsrRuntime is not null || xessRuntime is not null && !passThrough) && dispatch.Has(SuperResolutionInput.ReactiveMask))
            {
                inputs.Add((SuperResolutionInput.ReactiveMask, false));
            }

            EnsureBatchedGuestCommands();
            EndRendering();
            var bindings = new SuperResolutionBinding[inputs.Count];
            try
            {
                using (ImageRequestBuilders.RejectInvalidDescriptors())
                {
                    for (var index = 0; index < inputs.Count; index++)
                    {
                        bindings[index] = ResolveSuperResolutionImage(dispatch.Texture(inputs[index].Input), inputs[index].Storage);
                    }
                }
            }
            catch (TextureDescriptorRejectedException exception)
            {
                ResetImageBindings();
                WarnSuperResolution($"an input descriptor was rejected: {exception.Message}");
                return;
            }

            ResetImageBindings();
            var transitions = BeginBatchedGuestCommands();
            for (var index = 0; index < bindings.Length; index++)
            {
                TransitionImage(bindings[index].Image,
                    inputs[index].Storage ? AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit : AccessFlags.ShaderReadBit,
                    null,
                    transitions);
            }

            SuperResolutionImage ImageOf(SuperResolutionInput input)
            {
                var index = inputs.FindIndex(entry => entry.Input == input);
                if (index < 0 || bindings[index].View.Handle == 0)
                {
                    return default;
                }

                var image = bindings[index].Image;
                var depth = image.Description.IsDepth;
                var view = bindings[index].Description;
                var backing = image.Backing;
                var singleLayerView = backing.ImageType == ImageType.Type2D && backing.Layers == 1 && backing.Samples == 1 &&
                    view.Type == ImageViewType.Type2D && view.BaseLevel == 0 && view.BaseLayer == 0 && view.MinLod == 0;
                var fsrView = fsrRuntime is not null && singleLayerView &&
                    UsesNativeFsrChannels(input, view.Mapping) &&
                    (depth
                        ? view.Aspect == ImageAspectFlags.DepthBit && (_presenter.FsrSeparateDepthStencilLayouts ||
                            (ViewFormatRules.FullAspects(backing.Format) & ImageAspectFlags.StencilBit) == 0)
                        : view.Format == backing.Format);
                var storage = inputs[index].Storage;
                var xessView = xessRuntime is not null && singleLayerView && view.LevelCount == 1 && view.Format == backing.Format &&
                    view.Aspect == (depth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit) &&
                    !ViewFormatRules.IsIntegerFormat(view.Format) &&
                    (backing.Usage & (storage ? ImageUsageFlags.StorageBit : ImageUsageFlags.SampledBit)) != 0 &&
                    (!storage || (view.Usage & ImageUsageFlags.StorageBit) != 0);
                return new SuperResolutionImage(
                    backing.Handle.Handle,
                    bindings[index].View.Handle,
                    (uint)(depth ? backing.Format : fsrRuntime is not null || xessRuntime is not null ? view.Format : bindings[index].RequestedFormat),
                    backing.Extent.Width,
                    backing.Extent.Height,
                    backing.MipLevels,
                    backing.Layers,
                    (uint)backing.Usage,
                    (uint)backing.Flags,
                    depth,
                    fsrView)
                {
                    XessCompatibleView = xessView,
                };
            }

            var output = ImageOf(SuperResolutionInput.OutputColor);
            var color = ImageOf(SuperResolutionInput.Color);
            if (!output.IsValid || !color.IsValid)
            {
                WarnSuperResolution("the output or input color has no image");
                return;
            }

            var renderX = Math.Min(dispatch.RenderOffsetX, color.Width - 1);
            var renderY = Math.Min(dispatch.RenderOffsetY, color.Height - 1);
            var renderWidth = dispatch.RenderWidth is > 0 and var width ? Math.Min(width, color.Width - renderX) : color.Width - renderX;
            var renderHeight = dispatch.RenderHeight is > 0 and var height ? Math.Min(height, color.Height - renderY) : color.Height - renderY;
            var outputWidth = dispatch.OutputWidth is > 0 and var contextWidth ? Math.Min(contextWidth, output.Width) : output.Width;
            var outputHeight = dispatch.OutputHeight is > 0 and var contextHeight ? Math.Min(contextHeight, output.Height) : output.Height;
            var depth = ImageOf(SuperResolutionInput.Depth);
            var motionVectors = ImageOf(SuperResolutionInput.MotionVectors);
            if (!passThrough && dispatch.SparseMotion is { } sparseMotion)
            {
                motionVectors = service.PrefersDlss || fsrRuntime is not null || xessRuntime is not null
                    ? ResolveSparseMotion(service, sparseMotion, motionVectors, depth,
                        new Offset2D((int)renderX, (int)renderY), new Extent2D(renderWidth, renderHeight))
                    : default;
            }

            var frame = new SuperResolutionFrame
            {
                Dispatch = dispatch,
                Output = output,
                Color = color,
                Depth = depth,
                MotionVectors = motionVectors,
                Exposure = ImageOf(SuperResolutionInput.Exposure),
                Reactive = ImageOf(SuperResolutionInput.ReactiveMask),
                RenderX = renderX,
                RenderY = renderY,
                RenderWidth = renderWidth,
                RenderHeight = renderHeight,
                OutputWidth = outputWidth,
                OutputHeight = outputHeight,
            };

            var outputImage = bindings[0].Image;
            var capture = PsmlExports.BeginCaptureFrame(dispatch.ContextId);
            if (capture is { } captureFrame)
            {
                Debug.Assert(!_worker);
                for (var index = 1; index < bindings.Length; index++)
                {
                    if (bindings[index].View.Handle != 0)
                    {
                        _imageCache.SaveDiagnosticImage(bindings[index].Image, $"{captureFrame.Path}-{inputs[index].Input}", pssrCapture: true);
                    }
                }
            }

            var staged = frame;
            var staging = passThrough ? null : StageSuperResolution(service, frame, outputImage, out staged);
            var dlss = !passThrough && frame.Depth.IsValid && frame.MotionVectors.IsValid &&
                service.TryDlss(BeginBatchedGuestCommands(), staged);
            var fsr = fsrRuntime is not null &&
                service.TryFsr(BeginBatchedGuestCommands(), staged, _scheduler.CurrentTick, _scheduler.CompletedTick);
            var xess = false;
            if (xessRuntime is not null)
            {
                Debug.Assert(!_worker);
                _scheduler.Timeline.RefreshCompletedTick();
                xess = service.TryXess(BeginBatchedGuestCommands(), staged, _scheduler.CurrentTick, _scheduler.CompletedTick, _scheduler.QueueGate);
            }
            if (staging is not null && (dlss || fsr || xess))
            {
                ExpandStagedSuperResolution(service, staging, staged, frame, outputImage, bindings[0].Description);
            }
            var jitterCorrected = !dlss && !fsr && !xess && service.TryJitterCompensatedBasic(
                BeginBatchedGuestCommands(), frame, bindings[1].Description, bindings[0].Description);
            if (dlss || fsrRuntime is not null || xessRuntime is not null || jitterCorrected)
            {
                ForgetNativeShadow();
            }

            var recorded = dlss || fsr || xess || jitterCorrected;
            if (!recorded)
            {
                var command = BeginBatchedGuestCommands();
                TransitionImage(bindings[1].Image, AccessFlags.TransferReadBit, null, command);
                TransitionImage(outputImage, AccessFlags.TransferWriteBit, null, command);
                recorded = service.TryBasic(BeginBatchedGuestCommands(), frame);
            }

            if (recorded)
            {
                _imageCache.MarkGpuWritten(bindings[0].Identifier);
            }

            if (capture is { } finishedCapture)
            {
                if (recorded)
                {
                    _imageCache.SaveDiagnosticImage(outputImage, $"{finishedCapture.Path}-OutputColor", pssrCapture: true);
                }

                // The image callbacks for this dispatch are already ahead of this completion.
                _scheduler.QueueCompletionAction(finishedCapture.Complete);
                Console.Error.WriteLine(FormattableString.Invariant(
                    $"[PSSR][INFO] Capture context={dispatch.ContextId} backend={(dlss ? "DLSS" : fsr ? "FSR" : xess ? "XeSS" : recorded ? "Basic" : "none")} render={renderWidth}x{renderHeight}+{renderX},{renderY} output={outputWidth}x{outputHeight} jitter={dispatch.JitterX},{dispatch.JitterY} path={finishedCapture.Path}"));
            }
        }

        private SuperResolutionImage ResolveSparseMotion(SuperResolutionService service, in SparseClipMotion motion,
            in SuperResolutionImage velocity, in SuperResolutionImage depth, Offset2D offset, Extent2D size)
        {
            Debug.Assert(!_worker);
            var width = (uint)offset.X + size.Width;
            var height = (uint)offset.Y + size.Height;
            if (!velocity.IsValid || !depth.IsValid || velocity.Width < width || velocity.Height < height ||
                depth.Width < width || depth.Height < height || !service.SparseMotion.IsAvailable ||
                _presenter.AcquireSuperResolutionMotion(width, height) is not { } resolved)
            {
                if (!_sparseMotionWarned)
                {
                    _sparseMotionWarned = true;
                    Console.Error.WriteLine(
                        $"[PSSR][WARN] Motion vectors cannot be resolved for {width}x{height} (velocity={(Format)velocity.Format} " +
                        $"{velocity.Width}x{velocity.Height}, depth={(Format)depth.Format} {depth.Width}x{depth.Height}); the basic upscaler runs.");
                }

                return default;
            }

            var command = BeginBatchedGuestCommands();
            ResolvedMotionBarrier(command, resolved, AccessFlags2.None, AccessFlags2.ShaderWriteBit,
                resolved.Initialized ? PipelineStageFlags.AllCommandsBit : PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.ComputeShaderBit);
            resolved.Initialized = true;
            service.SparseMotion.Resolve(command, motion, velocity, depth, resolved.View, offset, size);
            ResolvedMotionBarrier(command, resolved, AccessFlags2.ShaderWriteBit, AccessFlags2.ShaderReadBit,
                PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.AllCommandsBit);
            ForgetNativeShadow();
            return new SuperResolutionImage(resolved.Image.Handle, resolved.View.Handle, (uint)resolved.Format, resolved.Width, resolved.Height,
                1, 1, (uint)(ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit), 0, false, true)
            {
                XessCompatibleView = true,
            };
        }

        private void ResolvedMotionBarrier(CommandBuffer command, Presenter.SuperResolutionStaging resolved,
            AccessFlags2 sourceAccess, AccessFlags2 destinationAccess, PipelineStageFlags sourceStage, PipelineStageFlags destinationStage)
        {
            var barrier = new ImageMemoryBarrier2
            {
                SType = StructureType.ImageMemoryBarrier2,
                SrcAccessMask = sourceAccess,
                DstAccessMask = destinationAccess,
                OldLayout = resolved.Initialized ? ImageLayout.General : ImageLayout.Undefined,
                NewLayout = ImageLayout.General,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = resolved.Image,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
            };
            VulkanSynchronization.PipelineBarrier(_vk, command, sourceStage, destinationStage, 0, 0, null, 0, null, 1, &barrier);
        }

        private static bool FollowsPlan(SuperResolutionFrame frame, out SuperResolutionPlan plan)
        {
            plan = SuperResolutionSettings.Plan.GetValueOrDefault();
            return plan.OutputWidth != 0 && plan.OutputWidth < frame.OutputWidth && plan.OutputHeight < frame.OutputHeight &&
                frame.RenderWidth <= plan.OutputWidth && frame.RenderHeight <= plan.OutputHeight;
        }

        private Presenter.SuperResolutionStaging? StageSuperResolution(SuperResolutionService service, SuperResolutionFrame frame,
            CachedImage outputImage, out SuperResolutionFrame staged)
        {
            staged = frame;
            if (_worker || (Format)frame.Output.Format != outputImage.Backing.Format)
            {
                return null;
            }

            var capacity = new Extent2D(frame.OutputWidth, frame.OutputHeight);
            uint width, height;
            if (FollowsPlan(frame, out var plan))
            {
                (width, height) = (plan.OutputWidth, plan.OutputHeight);
                capacity = new Extent2D(width, height);
            }
            else if (!service.PrefersDlss || service.Streamline is not { } streamline ||
                !streamline.TryStagedOutput(frame, out width, out height))
            {
                return null;
            }

            if (_presenter.AcquireSuperResolutionStaging((Format)frame.Output.Format, capacity.Width, capacity.Height) is not { } staging)
            {
                return null;
            }

            var command = BeginBatchedGuestCommands();
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            var toStorage = new ImageMemoryBarrier2
            {
                SType = StructureType.ImageMemoryBarrier2,
                SrcAccessMask = AccessFlags2.None,
                DstAccessMask = AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit,
                OldLayout = staging.Initialized ? ImageLayout.General : ImageLayout.Undefined,
                NewLayout = ImageLayout.General,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = staging.Image,
                SubresourceRange = range,
            };
            VulkanSynchronization.PipelineBarrier(_vk, command,
                staging.Initialized ? PipelineStageFlags.TransferBit | PipelineStageFlags.ComputeShaderBit : PipelineStageFlags.TopOfPipeBit,
                PipelineStageFlags.AllCommandsBit,
                0, 0, null, 0, null, 1, &toStorage);
            staging.Initialized = true;

            staged = new SuperResolutionFrame
            {
                Dispatch = frame.Dispatch,
                Output = new SuperResolutionImage(staging.Image.Handle, staging.View.Handle, (uint)staging.Format, staging.Width, staging.Height,
                    1, 1, (uint)(ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit), 0, false, true)
                {
                    XessCompatibleView = true,
                },
                Color = frame.Color,
                Depth = frame.Depth,
                MotionVectors = frame.MotionVectors,
                Exposure = frame.Exposure,
                Reactive = frame.Reactive,
                RenderX = frame.RenderX,
                RenderY = frame.RenderY,
                RenderWidth = frame.RenderWidth,
                RenderHeight = frame.RenderHeight,
                OutputWidth = width,
                OutputHeight = height,
            };
            return staging;
        }

        private void ExpandStagedSuperResolution(SuperResolutionService service, Presenter.SuperResolutionStaging staging,
            SuperResolutionFrame staged, SuperResolutionFrame frame, CachedImage outputImage, in ImageViewDescription outputView)
        {
            var command = BeginBatchedGuestCommands();
            var toRead = new ImageMemoryBarrier2
            {
                SType = StructureType.ImageMemoryBarrier2,
                SrcAccessMask = AccessFlags2.ShaderWriteBit,
                DstAccessMask = AccessFlags2.TransferReadBit | AccessFlags2.ShaderReadBit,
                OldLayout = ImageLayout.General,
                NewLayout = ImageLayout.General,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = staging.Image,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
            };
            VulkanSynchronization.PipelineBarrier(_vk, command, PipelineStageFlags.AllCommandsBit,
                PipelineStageFlags.TransferBit | PipelineStageFlags.ComputeShaderBit, 0, 0, null, 0, null, 1, &toRead);
            if (FollowsPlan(frame, out _) && service.TryExpand(command, staged, frame, outputView))
            {
                return;
            }

            TransitionImage(outputImage, AccessFlags.TransferWriteBit, null, command);
            var region = new ImageBlit
            {
                SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            };
            region.SrcOffsets[1] = new Offset3D((int)staged.OutputWidth, (int)staged.OutputHeight, 1);
            region.DstOffsets[1] = new Offset3D((int)Math.Min(frame.OutputWidth, frame.Output.Width),
                (int)Math.Min(frame.OutputHeight, frame.Output.Height), 1);
            _vk.CmdBlitImage(command, staging.Image, ImageLayout.General, new Image(frame.Output.Image), ImageLayout.General, 1, &region, Filter.Linear);
        }

        private static bool UsesNativeFsrChannels(SuperResolutionInput input, ComponentMapping mapping)
        {
            // FSR rebuilds the image view and reads only the channels required by this input.
            return (mapping.R is ComponentSwizzle.Identity or ComponentSwizzle.R) && (input switch
            {
                SuperResolutionInput.Color => (mapping.G is ComponentSwizzle.Identity or ComponentSwizzle.G) &&
                    (mapping.B is ComponentSwizzle.Identity or ComponentSwizzle.B),
                SuperResolutionInput.MotionVectors => mapping.G is ComponentSwizzle.Identity or ComponentSwizzle.G,
                _ => true,
            });
        }

        private readonly record struct SuperResolutionBinding(
            ResourceSlotIdentifier Identifier, CachedImage Image, ImageView View, Format RequestedFormat, ImageViewDescription Description);

        private SuperResolutionBinding ResolveSuperResolutionImage(ReadOnlySpan<uint> words, bool storage)
        {
            var resolution = ImageRequestBuilders.Texture(words, storage ? SuperResolutionStorageShape : SuperResolutionSampledShape);
            CompleteOverlappingPublications(resolution.Request.Description.Data.Address, resolution.Request.Description.Data.Size, includeLabels: false);
            SynchronizeColorMetadata(resolution.Request);
            EnsureBatchedGuestCommands();
            var request = resolution.Request;
            var identifier = LookUpImage(ref request, resolution.ExactFormat);
            resolution = resolution with { Request = request };
            identifier = ImageRequestBuilders.ValidateTextureOwner(_imageCache, identifier, resolution);
            ApplyNativeColorClear(identifier, resolution.Request);
            BindImage(identifier, storage);
            request = resolution.Request;
            if (storage)
            {
                request = request with { View = request.View with { LevelCount = 1 } };
            }

            var view = _imageCache.AcquireTextureView(identifier, request, out var description);
            var image = Image(identifier);
            image.Uses.Storage |= storage;
            image.Uses.Texture |= !storage;
            return new SuperResolutionBinding(identifier, image, view, request.View.Format, description);
        }

        private void ForgetNativeShadow() => _shadowCommand = 0;

        private void WarnSuperResolution(string reason)
        {
            if (Interlocked.Increment(ref _superResolutionWarnings) <= 8)
            {
                Console.Error.WriteLine($"[PSSR][WARN] A super resolution dispatch was skipped: {reason}.");
            }
        }
    }
}
