// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Overlay;
using Silk.NET.Vulkan;

internal sealed record CapturedFrame(byte[] Pixels, int Width, int Height, bool IsHdr, float SdrWhiteLevel = 1f);

internal sealed record PausedFrame(byte[] Pixels, int Width, int Height, bool IsHdr);

internal static unsafe partial class VulkanVideoPresenter
{
    private static Action<CapturedFrame?>? _frameCaptureRequests;
    private static PausedFrame? _pausedFrame;

    internal static void RequestFrameCapture(Action<CapturedFrame?> callback)
    {
        lock (_gate)
        {
            _frameCaptureRequests += callback;
            System.Threading.Monitor.PulseAll(_gate);
        }
    }

    internal static void CancelFrameCapture(Action<CapturedFrame?> callback)
    {
        lock (_gate)
        {
            _frameCaptureRequests -= callback;
        }
    }

    internal static void ShowPausedFrame(PausedFrame? frame)
    {
        Volatile.Write(ref _pausedFrame, frame);
        lock (_gate)
        {
            System.Threading.Monitor.PulseAll(_gate);
        }
    }

    private sealed partial class Presenter
    {
        private int _pausedPresentedSignature;
        private long _overlayTargetEpoch;
        private PausedFrame? _pausedScaledSource;
        private byte[] _pausedScaledPixels = [];

        private static bool PresentationPaused => Volatile.Read(ref _pausedFrame) is not null;

        private bool RecordFrameCapture(uint imageIndex)
        {
            var byteCount = (ulong)_extent.Width * _extent.Height * 4;
            if (Volatile.Read(ref _frameCaptureRequests) is null || _swapchainReadbackPending ||
                byteCount > _stagingSize || !IsCapturableFormat(PresentationTargetFormat))
            {
                return false;
            }

            var presentationTarget = PresentationTargetImage(imageIndex);
            var toTransferSource = new ImageMemoryBarrier2
            {
                SType = StructureType.ImageMemoryBarrier2,
                SrcAccessMask = AccessFlags2.TransferWriteBit | AccessFlags2.ColorAttachmentWriteBit,
                DstAccessMask = AccessFlags2.TransferReadBit,
                OldLayout = PresentationTargetFinalLayout,
                NewLayout = ImageLayout.TransferSrcOptimal,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = presentationTarget,
                SubresourceRange = ColorSubresourceRange(),
            };
            VulkanSynchronization.PipelineBarrier(_vk,
                _commandBuffer,
                PipelineStageFlags.TransferBit | PipelineStageFlags.ColorAttachmentOutputBit,
                PipelineStageFlags.TransferBit,
                0, 0, null, 0, null, 1, &toTransferSource);

            var copyRegion = new BufferImageCopy
            {
                ImageSubresource = new ImageSubresourceLayers
                {
                    AspectMask = ImageAspectFlags.ColorBit,
                    LayerCount = 1,
                },
                ImageExtent = new Extent3D(_extent.Width, _extent.Height, 1),
            };
            _vk.CmdCopyImageToBuffer(
                _commandBuffer,
                presentationTarget,
                ImageLayout.TransferSrcOptimal,
                _stagingBuffer,
                1,
                &copyRegion);

            var toFinal = new ImageMemoryBarrier2
            {
                SType = StructureType.ImageMemoryBarrier2,
                SrcAccessMask = AccessFlags2.TransferReadBit,
                DstAccessMask = AccessFlags2.TransferWriteBit |
                                (_hdrOutputActive ? AccessFlags2.ShaderReadBit : AccessFlags2.MemoryReadBit),
                OldLayout = ImageLayout.TransferSrcOptimal,
                NewLayout = PresentationTargetFinalLayout,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = presentationTarget,
                SubresourceRange = ColorSubresourceRange(),
            };
            VulkanSynchronization.PipelineBarrier(_vk,
                _commandBuffer,
                PipelineStageFlags.TransferBit,
                PipelineStageFlags.TransferBit |
                (_hdrOutputActive ? PipelineStageFlags.FragmentShaderBit : PipelineStageFlags.BottomOfPipeBit),
                0, 0, null, 0, null, 1, &toFinal);
            return true;
        }

        private void DeliverFrameCapture(int frameSlot, bool isHdr)
        {
            WaitFrameSlot(frameSlot);
            Action<CapturedFrame?>? callbacks;
            lock (_gate)
            {
                callbacks = _frameCaptureRequests;
                _frameCaptureRequests = null;
            }

            if (callbacks is null)
            {
                return;
            }

            var width = (int)_extent.Width;
            var height = (int)_extent.Height;
            var pixels = new byte[checked(width * height * 4)];
            void* mapped;
            Check(
                _vk.MapMemory(_device, _stagingMemory, 0, (ulong)pixels.Length, 0, &mapped),
                "vkMapMemory(frame capture)");
            try
            {
                new ReadOnlySpan<byte>(mapped, pixels.Length).CopyTo(pixels);
            }
            finally
            {
                _vk.UnmapMemory(_device, _stagingMemory);
            }

            var swapRedBlue = PresentationTargetFormat is Format.R8G8B8A8Unorm or Format.R8G8B8A8Srgb;
            for (var offset = 0; offset < pixels.Length; offset += 4)
            {
                if (swapRedBlue)
                {
                    (pixels[offset], pixels[offset + 2]) = (pixels[offset + 2], pixels[offset]);
                }

                pixels[offset + 3] = 0xFF;
            }

            callbacks(new CapturedFrame(pixels, width, height, isHdr && _hdrOutputActive, _hdrSdrWhiteLevel));
        }

        private static bool IsCapturableFormat(Format format) =>
            format is Format.B8G8R8A8Unorm or Format.B8G8R8A8Srgb or Format.R8G8B8A8Unorm or Format.R8G8B8A8Srgb;

        private bool TryPresentPausedFrame()
        {
            var paused = Volatile.Read(ref _pausedFrame);
            if (paused is null)
            {
                _pausedPresentedSignature = 0;
                _pausedScaledSource = null;
                _pausedScaledPixels = [];
                return false;
            }

            var signature = PausedSignature(paused);
            if (signature == _pausedPresentedSignature)
            {
                return true;
            }

            var pixels = PausedPixels(paused);
            if ((ulong)pixels.Length > _stagingSize)
            {
                return true;
            }

            var frameSlot = _currentFrameSlot;
            uint imageIndex;
            var acquireResult = AcquireNextImageThroughHooks(
                _swapchain,
                SwapchainAcquireTimeoutNs,
                _frameImageAvailable[frameSlot],
                &imageIndex);
            if (acquireResult == Result.Timeout)
            {
                return true;
            }

            if (acquireResult == Result.ErrorOutOfDateKhr)
            {
                RecreateSwapchainResources("vkAcquireNextImageKHR", acquireResult);
                return true;
            }

            CheckSwapchainResult(acquireResult, "vkAcquireNextImageKHR");
            var recreateAfterPresent = acquireResult == Result.SuboptimalKhr;
            fixed (byte* source = pixels)
            {
                System.Buffer.MemoryCopy(source, (void*)_frameUploadMapped[frameSlot], pixels.Length, pixels.Length);
            }

            FlushBatchedGuestCommands();
            _commandBuffer = CurrentRecordingBuffer();
            RecordUpload(imageIndex, frameSlot);
            var waitStage = PipelineStageFlags.TransferBit;
            RecordOverlayLayers(imageIndex, frameSlot, paused.IsHdr, systemOnly: true);
            if (PerfOverlay.DrawOnScreen)
            {
                RecordOverlayBlit(imageIndex, frameSlot);
            }

            if (_hdrOutputActive)
            {
                RecordHdrPresentation(imageIndex, paused.IsHdr);
                waitStage = PipelineStageFlags.ColorAttachmentOutputBit;
            }

            var renderFinished = _renderFinishedPerImage[imageIndex];
            _submitTimeline = SubmitPresentation(_frameImageAvailable[frameSlot], waitStage, renderFinished);
            _commandBuffer = default;
            _frameTimelines[frameSlot] = _submitTimeline;
            _frameInFlight[frameSlot] = true;

            var swapchain = _swapchain;
            var presentInfo = new PresentInfoKHR
            {
                SType = StructureType.PresentInfoKhr,
                WaitSemaphoreCount = 1,
                PWaitSemaphores = &renderFinished,
                SwapchainCount = 1,
                PSwapchains = &swapchain,
                PImageIndices = &imageIndex,
            };
            Result presentResult;
            // The presentation's submission signals renderFinished; a staged one must reach the queue first.
            Gpu.Vulkan.StagedRecording.WaitIdle();
            lock (_queueGate)
            {
                presentResult = QueuePresentThroughHooks(&presentInfo);
            }

            _imageInitialized[imageIndex] = true;
            _currentFrameSlot = (frameSlot + 1) % MaxFramesInFlight;
            if (presentResult == Result.ErrorOutOfDateKhr)
            {
                RecreateSwapchainResources("vkQueuePresentKHR", presentResult);
                return true;
            }

            CheckSwapchainResult(presentResult, "vkQueuePresentKHR");
            _pausedPresentedSignature = signature;
            if (recreateAfterPresent || presentResult == Result.SuboptimalKhr)
            {
                RecreateSwapchainResources("present suboptimal", Result.SuboptimalKhr);
            }

            return true;
        }

        private int PausedSignature(PausedFrame paused)
        {
            var hash = new HashCode();
            hash.Add(paused);
            hash.Add(_extent.Width);
            hash.Add(_extent.Height);
            hash.Add(_overlayTargetEpoch);
            hash.Add(PerfOverlay.DrawOnScreen ? Environment.TickCount64 / 500 : -1);
            foreach (var layer in OverlayLayers.Snapshot())
            {
                if (layer.Order >= OverlayLayer.SystemOrder)
                {
                    var visible = layer.IsVisible;
                    hash.Add(visible);
                    hash.Add(layer.Revision);
                    if (visible)
                    {
                        hash.Add(layer.HorizontalOffset);
                    }
                }
            }

            var signature = hash.ToHashCode();
            return signature == 0 ? 1 : signature;
        }

        private byte[] PausedPixels(PausedFrame paused)
        {
            if (paused.Width == _extent.Width && paused.Height == _extent.Height)
            {
                return paused.Pixels;
            }

            if (!ReferenceEquals(_pausedScaledSource, paused) ||
                _pausedScaledPixels.Length != (int)(_extent.Width * _extent.Height * 4))
            {
                _pausedScaledPixels = ScaleBgra(paused.Pixels, (uint)paused.Width, (uint)paused.Height, _extent.Width,
                    _extent.Height);
                _pausedScaledSource = paused;
            }

            return _pausedScaledPixels;
        }
    }
}
