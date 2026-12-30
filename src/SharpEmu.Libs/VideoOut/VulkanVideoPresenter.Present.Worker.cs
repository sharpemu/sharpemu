// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using System.Runtime.ExceptionServices;
using SharpEmu.HLE.Host;
using Silk.NET.Vulkan;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private sealed class QueuedPresent
        {
            public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Presentation Frame;
            public GuestImageResource? GuestImage;
            public SwapchainKHR Swapchain;
            public uint ImageIndex;
            public int FrameSlot;
            public VkSemaphore Rendered;
            public ulong Tick;
            public bool OnRenderThread;
            public bool Captured;
            public bool Recreate;
            public bool SplashDrawn;
            public bool Shown;
            public bool Completed;
            public Result Result;
            public ExceptionDispatchInfo? Failure;

            public bool NeedsAttention => Failure is not null || Result != Result.Success || Captured || Recreate;
        }

        private Queue _presentQueue;
        private readonly object _presentQueueGate = new();
        private QueuedPresent? _queuedPresent;
        private PresentWorker? _presentWorker;

        private bool PresentOutstanding => _queuedPresent is { Completed: false };

        private void QueuePresent(QueuedPresent present)
        {
            present.OnRenderThread = _streamline is { HasSwapchainProxies: true };
            _queuedPresent = present;
            var worker = _presentWorker ??= new PresentWorker(this);
            if (!present.OnRenderThread && present.Frame.RequiredTick == 0) _scheduler.HoldSubmissions();
            worker.Start(present);
        }

        private void RunQueuedPresent(QueuedPresent present)
        {
            try
            {
                var tick = present.Tick;
                var timeline = new VkSemaphore(_scheduler.Timeline.Handle);
                var wait = new SemaphoreWaitInfo
                {
                    SType = StructureType.SemaphoreWaitInfo,
                    SemaphoreCount = 1,
                    PSemaphores = &timeline,
                    PValues = &tick,
                };
                Check(_vk.WaitSemaphores(_device, &wait, ulong.MaxValue), "vkWaitSemaphores");
                if (!present.OnRenderThread)
                {
                    present.Result = ShowSwapchainImage(present.Swapchain, present.ImageIndex, present.Rendered);
                    present.Shown = true;
                }
            }
            catch (Exception exception)
            {
                present.Failure = ExceptionDispatchInfo.Capture(exception);
            }

            _scheduler.ReleaseSubmissions();
            present.Finished.SetResult();
            _relay.TryPost(() => CompleteQueuedPresent(present));
        }

        private Result ShowSwapchainImage(SwapchainKHR swapchain, uint imageIndex, VkSemaphore rendered)
        {
            var info = new PresentInfoKHR
            {
                SType = StructureType.PresentInfoKhr,
                WaitSemaphoreCount = 1,
                PWaitSemaphores = &rendered,
                SwapchainCount = 1,
                PSwapchains = &swapchain,
                PImageIndices = &imageIndex,
            };
            var separate = _presentQueue.Handle != 0;
            lock (separate ? _presentQueueGate : _queueGate)
            {
                return QueuePresentThroughHooks(separate ? _presentQueue : _queue, &info);
            }
        }

        private void CompleteQueuedPresent(QueuedPresent present)
        {
            if (present.Completed)
            {
                return;
            }

            present.Completed = true;
            if (!present.Shown && present.Failure is null)
            {
                using var profile = RenderPhaseProfile.Measure(RenderPhaseProfile.Phase.QueuePresent);
                present.Result = ShowSwapchainImage(present.Swapchain, present.ImageIndex, present.Rendered);
            }

            var presented = present.Failure is null && present.Result is Result.Success or Result.SuboptimalKhr;
            if (presented)
            {
                VideoOutExports.ReportPresentedFrame();
                PerfOverlay.RecordPresent();
                RenderPhaseProfile.RecordFrame();
            }

            CompletePresentation(in present.Frame, presented);
        }

        private void AwaitQueuedPresent()
        {
            if (_queuedPresent is { } present)
            {
                HostWindowPump.Wait(present.Finished.Task);
                CompleteQueuedPresent(present);
            }
        }

        private void StopPresentWorker()
        {
            AwaitQueuedPresent();
            _queuedPresent = null;
            _presentWorker?.Stop();
            _presentWorker = null;
        }

        private bool TrySettleQueuedPresent()
        {
            if (_queuedPresent is not { } present)
            {
                return true;
            }

            if (!present.Completed)
            {
                return false;
            }

            _queuedPresent = null;
            present.Failure?.Throw();
            if (present.Result == Result.ErrorOutOfDateKhr)
            {
                RecreateSwapchainResources("vkQueuePresentKHR", present.Result);
                return false;
            }

            CheckSwapchainResult(present.Result, "vkQueuePresentKHR");
            if (present.Captured)
            {
                DeliverFrameCapture(present.FrameSlot, present.Frame.IsHdr);
            }

            if (_swapchainReadbackPending)
            {
                WaitFrameSlot(present.FrameSlot);
                TraceSwapchainReadback();
            }

            NoteShaderCacheSplashPresented(present.SplashDrawn);
            ReportFirstPresents(present);
            if (present.Recreate || present.Result == Result.SuboptimalKhr)
            {
                RecreateSwapchainResources("present suboptimal", Result.SuboptimalKhr);
                return false;
            }

            return true;
        }

        private void ReportFirstPresents(QueuedPresent present)
        {
            var frame = present.Frame;
            if (frame.IsSplash && !_splashPresented)
            {
                _splashPresented = true;
                Console.Error.WriteLine($"[LOADER][INFO] Vulkan VideoOut presented splash: {frame.Width}x{frame.Height}");
            }
            else if (!frame.IsSplash && !_firstFramePresented)
            {
                _firstFramePresented = true;
                Console.Error.WriteLine($"[LOADER][INFO] Vulkan VideoOut presented first frame: {frame.Width}x{frame.Height}");
            }

            if (frame.Pixels is null && !_firstGuestDrawPresented)
            {
                _firstGuestDrawPresented = true;
                Console.Error.WriteLine("[LOADER][INFO] Vulkan VideoOut presented guest frame: " +
                    (present.GuestImage is { } image ? $"image=0x{image.Address:X16} {image.Width}x{image.Height}" : $"{frame.DrawKind}"));
            }
        }

        private sealed class PresentWorker
        {
            private readonly Presenter _presenter;
            private readonly SemaphoreSlim _started = new(0);
            private readonly Thread _thread;
            private QueuedPresent? _next;

            public PresentWorker(Presenter presenter)
            {
                _presenter = presenter;
                _thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu present" };
                _thread.Start();
            }

            public void Start(QueuedPresent present)
            {
                Volatile.Write(ref _next, present);
                _started.Release();
            }

            public void Stop()
            {
                _started.Release();
                _thread.Join();
                _started.Dispose();
            }

            private void Run()
            {
                HostLaneReservation.ApplyToHostWorkerThread();
                for (;;)
                {
                    _started.Wait();
                    if (Interlocked.Exchange(ref _next, null) is not { } present)
                    {
                        return;
                    }

                    _presenter.RunQueuedPresent(present);
                }
            }
        }
    }
}
