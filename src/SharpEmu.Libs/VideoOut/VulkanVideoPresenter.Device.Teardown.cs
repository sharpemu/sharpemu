// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

// This partial releases Vulkan host infrastructure.
internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private void DisposeVulkan()
        {
            if (!_vulkanReady)
            {
                _xess?.Dispose();
                _xess = null;
                return;
            }

            StopPresentWorker();
            ShutdownScheduler();
            _occlusionQueries?.Dispose();
            _lodStatistics?.Dispose();
            _occlusionQueries = null;
            if (_debugUtils is not null && _debugMessenger.Handle != 0)
            {
                _debugUtils.DestroyDebugUtilsMessenger(_instance, _debugMessenger, null);
            }
            _vulkanReady = false;
            lock (_queueGate)
            {
                _vk.DeviceWaitIdle(_device);
            }

            // Linked compiles still waiting for admission give up, so neither the prewarm's stop nor the drain below waits for
            // them.
            _linkedAdmissionClosed = true;
            StopShaderPrewarm();
            DrainPendingComputePipelines();
            DrainPendingGraphicsPipelines();
            _optimizedPipelineBuilds?.Dispose();
            FinishPipelineCacheCheckpoint();
            SavePipelineCache(force: true);
            DrainFrameSlots();
            CollectCompletedGuestSubmissions(waitForOldest: false);
            // Submitted slices can still use their uploads after the recording workers exit.
            _arenaPool?.Dispose();
            _arenaPool = null;
            _recording?.DestroyFeedbackSnapshotPool();
            DestroyRenderPipelines();
            _pipelineBinaryWrites?.Finish();
            DestroyBindlessHeap();
            DestroyCallMarks();
            DisposeDirect();
            _descriptorHeap.Dispose();
            _descriptorPoolStock?.Dispose();
            _descriptorPoolStock = null;
            _contentUploads.Dispose();
            _meshIndexGroups?.Dispose();
            _meshIndexGroups = null;
            _meshLocalDataPool?.Dispose();
            _meshLocalDataPool = null;
            _imageCache.Dispose();
            _samplerStore.Dispose();
            _bufferCache.AsyncReadback?.Dispose();
            _bufferCache.AsyncReadback = null;
            _bufferCache.Dispose();
            PerfOverlay.SetGuestCacheStatistics(0, 0, _deviceInfo.LiveAllocations, _deviceInfo.PeakAllocations);
            _hostBufferPool.Dispose();
            foreach (var guestImageVersion in _guestImageVersions.Values)
            {
                DestroyGuestImage(guestImageVersion);
            }
            _guestImageVersions.Clear();
            while (_deferredGuestImageVersionDestroys.TryDequeue(out var deferredVersion))
            {
                DestroyGuestImage(deferredVersion.Image);
            }

            DrainFlipSnapshotPool();
            DestroySwapchainResources();
            DestroySuperResolutionStaging(_superResolutionStaging);
            _superResolutionStaging = null;
            _superResolution?.Dispose();
            _superResolution = null;
            _streamline = null;
            _xess = null;
            Console.Error.WriteLine(
                $"[LOADER][INFO] vk.device_memory live_allocations={_deviceInfo.LiveAllocations} " +
                $"peak_allocations={_deviceInfo.PeakAllocations} limit={_deviceInfo.MaxMemoryAllocationCount}");
            if (_device.Handle != 0)
            {
                _scheduler.Dispose();
                _deviceInfo.DxgiBudget?.Dispose();
                _deviceInfo.Slabs.Destroy();
                DestroyGuestPipelineCaches();
                if (_pipelineCache.Handle != 0)
                {
                    _vk.DestroyPipelineCache(_device, _pipelineCache, null);
                    _pipelineCache = default;
                }
                SharpEmu.Libs.Gpu.Vulkan.DeviceFaultReport.Detach(_device);
                _vk.DestroyDevice(_device, null);
                _device = default;
            }
            if (_surface.Handle != 0)
            {
                _surfaceApi.DestroySurface(_instance, _surface, null);
                _surface = default;
            }
            if (_instance.Handle != 0)
            {
                _vk.DestroyInstance(_instance, null);
                _instance = default;
            }
        }
    }
}
