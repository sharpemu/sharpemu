// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using SharpEmu.HLE;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.AvPlayer;
using SharpEmu.Libs.Gpu;
using SharpEmu.ShaderCompiler;
using Silk.NET.Vulkan;

internal static unsafe partial class VulkanVideoPresenter
{
    // This partial owns guest presentation scheduling and presenter thread lifecycle.


    // A captured 4K flip can consume tens of MiB of device-local memory.
    // Retain only a short presentation queue while always preserving the
    // newest generation; older immutable versions are retired immediately.
    private const int MaxPendingGuestFlipVersions = 4;

    // A flip names an image that was rendered earlier in the command stream.
    // Keep a small FIFO of those flips instead of replacing an incomplete one
    // with the next frame: the guest can enqueue the next frame before the
    // render thread reaches the previous image, which otherwise starves
    // presentation indefinitely.
    private static readonly Queue<Presentation> _pendingGuestImagePresentations = new();
    // Same fix as _pendingGuestImagePresentations above, for Submit()'s decoded video
    // frames: a single "latest wins" slot dropped frames the render loop didn't poll in time.
    private static readonly Queue<Presentation> _pendingVideoPresentations = new();
    private static long _guestFlipVersionSequence;

    private static Thread? _thread;
    private static HostVideoOptions _videoOptions = HostVideoOptions.Default;
    private static Presentation? _latestPresentation;
    private static uint _windowWidth;
    private static uint _windowHeight;
    private static bool _closed;
    private static bool _presenterCloseRequested;
    private static bool _hdrCapabilitiesReady;
    private static bool _hdrOutputSupported;

    private static bool _splashHidden;
    // The flip of the title that the start-up picture was shown instead of last, by its sequence.
    private static long _splashCoveredSequence;
    private static (byte[] Pixels, uint Width, uint Height)? _splashFrame;

    private static bool ShouldSamplePresentedGuestImageForDiagnostics(long frame)
    {
        var mode = Environment.GetEnvironmentVariable("SHARPEMU_TRACE_GUEST_IMAGES");
        if (string.Equals(mode, "present", StringComparison.OrdinalIgnoreCase))
        {
            // A 4K Vulkan readback is deliberately synchronous and can take
            // several seconds on Linux.  The lightweight "present" mode only
            // needs one proof that the final image is non-black.
            return frame == 1;
        }

        return string.Equals(mode, "1", StringComparison.Ordinal) &&
               (frame is 1 or 30 or 120 || frame % 600 == 0);
    }

    public static void EnsureStarted(uint width, uint height)
    {
        // A headless command-stream fixture has no SDL window or presentation device.
        if (TestCommandStreamFactory is not null) return;
        if (width == 0 || height == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_closed || _thread is not null)
            {
                return;
            }
        }

        var hasSplash = PngSplashLoader.TryLoad(
            out var splashPixels,
            out var splashWidth,
            out var splashHeight);
        lock (_gate)
        {
            if (_closed || _thread is not null)
            {
                return;
            }

            _windowWidth = width;
            _windowHeight = height;
            _splashFrame = hasSplash ? (splashPixels, splashWidth, splashHeight) : null;
            _latestPresentation ??= _splashHidden
                ? new Presentation(
                    CreateBlackFrame(width, height),
                    width,
                    height,
                    1,
                    GuestDrawKind.None,
                    IsSplash: false)
                : hasSplash
                ? new Presentation(
                    splashPixels,
                    splashWidth,
                    splashHeight,
                    1,
                    GuestDrawKind.None,
                    IsSplash: true)
                : new Presentation(
                    CreateBlackFrame(width, height),
                    width,
                    height,
                    1,
                    GuestDrawKind.None,
                    IsSplash: true);
            StartPresenterLocked();
        }
    }

    public static bool TryConfigureVideo(HostVideoOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_gate)
        {
            if (_thread is not null)
            {
                return false;
            }

            _videoOptions = options.Normalize();
            _hdrCapabilitiesReady = false;
            _hdrOutputSupported = false;
            return true;
        }
    }

    internal static bool QueryHdrOutputSupport()
    {
        if (TestCommandStreamFactory is not null) return false;
        // The guest can query HDR before registering its first display buffer.
        EnsureStarted((uint)_videoOptions.Width, (uint)_videoOptions.Height);
        lock (_gate)
        {
            while (!_hdrCapabilitiesReady && !_closed && _presenterStartupFailure is null &&
                   !HostSessionControl.IsShutdownRequested && !Volatile.Read(ref _presenterCloseRequested))
            {
                System.Threading.Monitor.Wait(_gate);
            }

            return _hdrCapabilitiesReady && !_closed && _presenterStartupFailure is null &&
                   !HostSessionControl.IsShutdownRequested && !Volatile.Read(ref _presenterCloseRequested) &&
                   _hdrOutputSupported;
        }
    }

    private static void ResetHostSessionStateLocked()
    {
        _latestPresentation = null;
        _splashHidden = false;
        _splashCoveredSequence = 0;
        _pendingGuestImagePresentations.Clear();
        _pendingVideoPresentations.Clear();
        _knownDisplayBuffers.Clear();
        _guestFlipVersionSequence = 0;
    }

    private static bool _shaderPrewarmDecided;
    private static bool _shaderPrewarmRunning;
    private static bool _shaderPrewarmReleased;
    private static int _shaderPrewarmHoldReported;
    private static int _shaderPrewarmProgress;
    private static int _shaderPrewarmTotal;

    private static void SetShaderPrewarmState(bool running)
    {
        lock (_gate)
        {
            _shaderPrewarmDecided = true;
            _shaderPrewarmRunning = running;
            Volatile.Write(ref _shaderPrewarmReleased, !running);
            System.Threading.Monitor.PulseAll(_gate);
        }
    }

    // The game waits until every recorded program is built, unless the player starts it earlier from the progress screen.
    // What is left then goes on compiling on the below-normal threads, and a dispatch that asks for a program still
    // compiling there waits for that compile instead of starting its own (JoinPrewarmedComputePipeline).
    // SHARPEMU_SHADER_PREWARM_WAIT: 0 = no wait, 1 = the whole wait (the launcher's setting passes 0 or 1), more = at most
    // that many seconds, for runs nobody watches.
    internal static readonly TimeSpan ShaderPrewarmHoldBudget =
        ShaderPrewarmWaitLimit(Environment.GetEnvironmentVariable("SHARPEMU_SHADER_PREWARM_WAIT"));

    internal static TimeSpan ShaderPrewarmWaitLimit(string? seconds) =>
        uint.TryParse(seconds, out var limit) && limit != 1 ? TimeSpan.FromSeconds(limit) : TimeSpan.MaxValue;

    // Whether the game's hold at a prewarm ends: the prewarm was decided and is not running, or the hold used its budget.
    // The game runs while the prewarm goes on: its pool runs one item at a time (PrewarmPool).
    private static bool _shaderPrewarmInBackground;
    private static long _shaderPrewarmBackgroundSince;
    internal static bool ShaderPrewarmInBackground => Volatile.Read(ref _shaderPrewarmInBackground);

    // The prewarm compiles beside the game at most this long after the release, then stops: the records it takes are the
    // ones sessions used soonest, so it covers the load to world entry, where the game itself uses little memory. In the
    // world a background driver compile of a large module holds ~3 GB (a cold first boot sat 2.5-3 GB above the held run
    // for 10+ min while ~700 records due up to 30 min into earlier sessions compiled one by one; a 16 GB
    // laptop has no such room). What it leaves compiles at its first use, and the next boot's prewarm, not certified
    // complete, takes it from the driver cache or compiles it again.
    internal static readonly TimeSpan ShaderPrewarmBackgroundBudget = TimeSpan.FromSeconds(90);

    internal static bool ShaderPrewarmBackgroundEnds(bool background, TimeSpan inBackground, TimeSpan budget) =>
        background && inBackground >= budget;

    internal static bool ShaderPrewarmBackgroundSpent => ShaderPrewarmBackgroundEnds(ShaderPrewarmInBackground,
        System.Diagnostics.Stopwatch.GetElapsedTime(Volatile.Read(ref _shaderPrewarmBackgroundSince)), ShaderPrewarmBackgroundBudget);

    internal static bool ShaderPrewarmHoldEnds(bool released, bool decided, bool running, bool startNow, TimeSpan held, TimeSpan budget) =>
        released || (decided && !running) || startNow || held >= budget;

    // The start key counts once it was held for a second: a tap meant for another window, or a key held since before the
    // wait, must not skip the prewarm.
    internal struct ShaderPrewarmStartKey
    {
        internal static readonly TimeSpan HoldTime = TimeSpan.FromSeconds(1);
        private bool _seenUp;
        private TimeSpan? _downSince;

        internal bool Update(bool down, TimeSpan now)
        {
            if (!down)
            {
                _seenUp = true;
                _downSince = null;
                return false;
            }

            if (!_seenUp) return false;
            _downSince ??= now;
            return now - _downSince >= HoldTime;
        }
    }

    private static bool _shaderPrewarmHolding;

    private static bool ShaderPrewarmKeyDown()
    {
        const int enter = 0x0D;
        var input = HostPlatform.Current.Input;
        if (input.IsKeyDown(enter))
        {
            return true;
        }

        Span<HostGamepadState> gamepads = new HostGamepadState[4];
        foreach (ref readonly var gamepad in gamepads[..input.GetGamepadStates(gamepads)])
        {
            if ((gamepad.Buttons & HostGamepadButtons.Cross) != 0)
            {
                return true;
            }
        }

        return false;
    }

    internal static void WaitForShaderPrewarm(string holder)
    {
        if (Volatile.Read(ref _shaderPrewarmReleased))
        {
            return;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var reported = started;
        var reporter = false;
        var startKey = default(ShaderPrewarmStartKey);
        var startNow = false;
        lock (_gate)
        {
            while (_thread is not null &&
                   !ShaderPrewarmHoldEnds(_shaderPrewarmReleased, _shaderPrewarmDecided, _shaderPrewarmRunning, startNow,
                       System.Diagnostics.Stopwatch.GetElapsedTime(started), ShaderPrewarmHoldBudget) &&
                   !_closed && _presenterStartupFailure is null &&
                   !HostSessionControl.IsShutdownRequested && !Volatile.Read(ref _presenterCloseRequested))
            {
                if (!reporter && _shaderPrewarmRunning &&
                    Interlocked.Exchange(ref _shaderPrewarmHoldReported, 1) == 0)
                {
                    reporter = true;
                    HostPlatform.Current.Input.EnsureStarted();
                    Volatile.Write(ref _shaderPrewarmHolding, true);
                    Console.Error.WriteLine(
                        $"[LOADER][INFO] Shader prewarm: holding the game at its {holder} until it finishes.");
                }

                System.Threading.Monitor.Wait(_gate, reporter ? 50 : 1000);
                if (reporter)
                {
                    startNow = startKey.Update(ShaderPrewarmKeyDown(), System.Diagnostics.Stopwatch.GetElapsedTime(started));
                }

                if (reporter && System.Diagnostics.Stopwatch.GetElapsedTime(reported) >= TimeSpan.FromSeconds(5))
                {
                    reported = System.Diagnostics.Stopwatch.GetTimestamp();
                    var total = Volatile.Read(ref _shaderPrewarmTotal);
                    var done = Volatile.Read(ref _shaderPrewarmProgress);
                    Console.Error.WriteLine(
                        $"[LOADER][INFO] Shader prewarm: {done}/{total} ({(total == 0 ? 0 : done * 100 / total)}%)");
                }
            }
        }

        Volatile.Write(ref _shaderPrewarmHolding, false);
        bool stillRunning;
        lock (_gate)
        {
            // A hold that used its budget releases every later holder as well; the prewarm finishes in the background.
            stillRunning = _shaderPrewarmRunning;
            if (stillRunning && !_shaderPrewarmReleased)
            {
                Volatile.Write(ref _shaderPrewarmBackgroundSince, System.Diagnostics.Stopwatch.GetTimestamp());
                Volatile.Write(ref _shaderPrewarmInBackground, true);
                Volatile.Write(ref _shaderPrewarmReleased, true);
                System.Threading.Monitor.PulseAll(_gate);
            }
        }

        if (reporter)
        {
            var background = stillRunning
                ? $" The prewarm goes on in the background: {Volatile.Read(ref _shaderPrewarmProgress)}/{Volatile.Read(ref _shaderPrewarmTotal)}."
                : "";
            Console.Error.WriteLine(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"[LOADER][INFO] Shader prewarm: game released after {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds:F1}s{(startNow ? " by the player" : "")}.{background}"));
        }
    }

    public static void HideSplashScreen()
    {
        WaitForShaderPrewarm("splash screen");
        lock (_gate)
        {
            _splashHidden = true;
            if (!_closed && _latestPresentation is { IsSplash: false } covered && covered.Sequence == _splashCoveredSequence)
            {
                // The title's picture lies behind the start-up picture, and its next flip can be a long way off.
                _latestPresentation = covered with { Sequence = covered.Sequence + 1, FlipRequestId = 0 };
                return;
            }

            if (_closed || _latestPresentation is not { IsSplash: true } latest)
            {
                return;
            }

            var sequence = latest.Sequence + 1;
            _latestPresentation = new Presentation(
                CreateBlackFrame(latest.Width, latest.Height),
                latest.Width,
                latest.Height,
                sequence,
                GuestDrawKind.None,
                IsSplash: false);
            Console.Error.WriteLine("[LOADER][INFO] Vulkan VideoOut hid splash");
        }
    }

    public static void Submit(byte[] bgraFrame, uint width, uint height)
    {
        if (bgraFrame.Length != checked((int)(width * height * 4)))
        {
            return;
        }

        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            var sequence = (_latestPresentation?.Sequence ?? 0) + 1;
            var presentation = new Presentation(
                bgraFrame,
                width,
                height,
                sequence,
                GuestDrawKind.None,
                IsSplash: false);

            // Also dual-written to _latestPresentation as a fallback once the queue drains.
            _pendingVideoPresentations.Enqueue(presentation);
            while (_pendingVideoPresentations.Count > MaxPendingGuestFlipVersions)
            {
                _pendingVideoPresentations.Dequeue();
            }

            _latestPresentation = presentation;
            if (_thread is not null)
            {
                return;
            }

            _windowWidth = width;
            _windowHeight = height;
            StartPresenterLocked();
        }
    }

    public static void SubmitGuestDraw(GuestDrawKind drawKind, uint width, uint height)
    {
        if (drawKind == GuestDrawKind.None || width == 0 || height == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_closed ||
                _latestPresentation is { Pixels: null } latest &&
                latest.DrawKind == drawKind &&
                latest.Width == width &&
                latest.Height == height)
            {
                return;
            }

            var sequence = (_latestPresentation?.Sequence ?? 0) + 1;
            _latestPresentation = new Presentation(
                null,
                width,
                height,
                sequence,
                drawKind,
                IsSplash: false);
            if (_thread is not null)
            {
                return;
            }

            _windowWidth = width;
            _windowHeight = height;
            StartPresenterLocked();
        }
    }

    // Select the sRGB format with the same byte layout as the UNORM target.
    internal static Format GetSrgbCounterpart(Format format) => format switch
    {
        Format.B8G8R8A8Unorm => Format.B8G8R8A8Srgb,
        Format.R8G8B8A8Unorm => Format.R8G8B8A8Srgb,
        _ => Format.Undefined,
    };

    // Float VideoOut flip buffers hold linear scRGB light; presenting them
    // requires a linear->sRGB encode that a plain blit does not perform.
    internal static bool IsLinearFloatPresentSource(Format format) =>
        format is Format.R16G16B16A16Sfloat or Format.R32G32B32A32Sfloat;

    // The flip presents the display buffer as the format the guest registered for it.
    // The cached image at that address may have been created by another writer, such
    // as a compute pass storing through an R8G8B8A8_UINT view, which holds the same
    // display bytes but cannot be blitted to the swapchain.  The snapshot copy
    // reinterprets the bytes when both formats have the same texel size.
    internal static Format GetFlipSnapshotFormat(Format declaredFormat, Format backingFormat)
    {
        var declaredBytes = Gpu.Images.ViewFormatRules.BlockBytes(declaredFormat);
        var sameTexelSize = declaredBytes != 0 && declaredBytes == Gpu.Images.ViewFormatRules.BlockBytes(backingFormat);
        return GetPresentationSnapshotFormat(sameTexelSize ? declaredFormat : backingFormat);
    }

    // Keep encoded display bytes in UNORM snapshots so scaling does not decode them.
    internal static Format GetPresentationSnapshotFormat(Format sourceFormat) => sourceFormat switch
    {
        Format.R8G8B8A8Srgb => Format.R8G8B8A8Unorm,
        Format.B8G8R8A8Srgb => Format.B8G8R8A8Unorm,
        _ => sourceFormat,
    };

    // A raw copy preserves encoded colors when the source and target byte layouts match.
    internal static bool CanCopyEncodedSrgbPresentSource(
        Format sourceFormat,
        Format swapchainFormat) =>
        (sourceFormat, swapchainFormat) switch
        {
            (Format.B8G8R8A8Srgb, Format.B8G8R8A8Unorm) => true,
            (Format.R8G8B8A8Srgb, Format.R8G8B8A8Unorm) => true,
            _ => false,
        };

    private static byte[] CreateBlackFrame(uint width, uint height)
    {
        if (width == 0 || height == 0 || width > 8192 || height > 8192)
        {
            width = 1;
            height = 1;
        }

        var pixels = GC.AllocateUninitializedArray<byte>(checked((int)(width * height * 4)));
        pixels.AsSpan().Clear();
        for (var offset = 3; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = 0xFF;
        }

        return pixels;
    }

    private static void StartPresenterLocked()
    {
        if (HostMainThread.IsAvailable)
        {
            // Window work belongs on the process main thread, so hand
            // the whole window loop to the main-thread pump the CLI
            // parked for us. _thread only marks the
            // presenter as running; Run() clears it on exit either way.
            _thread = Thread.CurrentThread;
            HostMainThread.SetShutdownRequestHandler(RequestClose);
            HostMainThread.Post(Run);
            return;
        }

        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "SharpEmu Vulkan VideoOut",
        };
        _thread.Start();
    }

    /// <summary>
    /// Asks a running presenter to close its window; used at emulator
    /// shutdown so a main-thread-hosted window loop returns to the pump.
    /// </summary>
    public static void RequestClose()
    {
        Volatile.Write(ref _presenterCloseRequested, true);
        lock (_gate)
        {
            System.Threading.Monitor.PulseAll(_gate);
        }
    }

    private static void Run()
    {
        SharpEmu.HLE.Host.HostLaneReservation.ApplyToRenderThread();
        uint width;
        uint height;
        lock (_gate)
        {
            width = _windowWidth == 0 ? _latestPresentation?.Width ?? 1280 : _windowWidth;
            height = _windowHeight == 0 ? _latestPresentation?.Height ?? 720 : _windowHeight;
        }

        try
        {
            using var presenter = new Presenter(width, height);
            lock (_gate)
            {
                _activePresenter = presenter;
                System.Threading.Monitor.PulseAll(_gate);
            }

            presenter.Run();
        }
        catch (Exception exception) when (ReportFailure(exception))
        {
            lock (_gate)
            {
                _presenterStartupFailure = exception;
                _activePresenter?.CommandStream.Fail();
            }
        }
        finally
        {
            lock (_gate)
            {
                _closed = true;
                _thread = null;
                _activePresenter = null;
                System.Threading.Monitor.PulseAll(_gate);
            }
        }
    }

    // A filter runs before the window closes on the way out, which ends the process.
    private static bool ReportFailure(Exception exception)
    {
        Console.Error.WriteLine($"[LOADER][ERROR] Vulkan VideoOut presenter failed: {exception}");
        return true;
    }

    /// <summary>
    /// AvPlayer titles whose guest texture allocators reject the decoded movie
    /// surface have no sampled image to draw, so the movie would never become
    /// visible.  In that case the AvPlayer HLE keeps a host-decoded BGRA frame
    /// available; substitute it for the guest image the title is flipping.
    /// </summary>
    private static void TryReplaceWithHeldSplash(ref Presentation presentation)
    {
        if (!VideoOutExports.SplashHoldsGuestFrames || _splashHidden || presentation.IsSplash ||
            _splashFrame is not { } splash)
        {
            return;
        }

        _splashCoveredSequence = presentation.Sequence;
        presentation = new Presentation(
            splash.Pixels,
            splash.Width,
            splash.Height,
            presentation.Sequence,
            GuestDrawKind.None,
            IsSplash: false,
            RequiredTick: presentation.RequiredTick,
            FlipRequestId: presentation.FlipRequestId,
            Publication: presentation.Publication);
    }

    private static void TryReplaceWithHostMovieFrame(ref Presentation presentation)
    {
        if (!TryTakeHostMovieFrame(out var pixels, out var width, out var height))
        {
            return;
        }

        presentation = new Presentation(
            pixels,
            width,
            height,
            presentation.Sequence,
            GuestDrawKind.None,
            IsSplash: false,
            RequiredTick: presentation.RequiredTick,
            FlipRequestId: presentation.FlipRequestId,
            Publication: presentation.Publication);
    }

    /// <summary>
    /// The movie is decoded on the host clock, so it must not be limited to the
    /// title's flip rate: emulated flips are far slower than 59.94 Hz, which
    /// would turn the intro into a slideshow.  The render loop uses this on the
    /// ticks where the guest produced no new flip, keeping the same presented
    /// sequence so guest presentation bookkeeping is untouched.
    /// </summary>
    private static bool TryTakeHostMovieOnlyPresentation(
        long presentedSequence,
        out Presentation presentation)
    {
        if (!TryTakeHostMovieFrame(out var pixels, out var width, out var height))
        {
            presentation = default;
            return false;
        }

        presentation = new Presentation(
            pixels,
            width,
            height,
            presentedSequence,
            GuestDrawKind.None,
            IsSplash: false);
        return true;
    }

    private static bool TryTakeHostMovieFrame(
        out byte[] pixels,
        out uint width,
        out uint height)
    {
        if (!AvPlayerExports.TryGetFallbackPresentationFrame(
                out pixels,
                out width,
                out height,
                out var serial))
        {
            return false;
        }

        if (Interlocked.Exchange(
                ref _tracedAvPlayerFallbackPresentationSerial,
                serial) != serial)
        {
            var frameCount = Interlocked.Increment(
                ref _avPlayerFallbackPresentationCount);
            if (frameCount <= 4 || frameCount % 30 == 0)
            {
                Console.Error.WriteLine(
                    "[VIDEOOUT][INFO] AvPlayer host fallback frame presented: " +
                    $"frame={frameCount} serial={serial} size={width}x{height}.");
            }
        }

        return true;
    }

    private static long _tracedAvPlayerFallbackPresentationSerial;
    private static long _avPlayerFallbackPresentationCount;
    private static readonly HashSet<long> _tracedGuestImagePresentRejections = new();

	private static bool HasPendingGuestPresentation(long presentedSequence)
	{
		lock (_gate)
		{
			return _pendingGuestImagePresentations.Count > 0 ||
				_latestPresentation is { } latest && latest.Sequence > presentedSequence;
		}
	}

    private readonly record struct Presentation(
        byte[]? Pixels,
        uint Width,
        uint Height,
        long Sequence,
        GuestDrawKind DrawKind,
        bool IsSplash,
        ulong GuestImageAddress = 0,
        long GuestImageVersion = 0,
        bool IsHdr = false,
        ulong RequiredTick = 0,
        ulong FlipRequestId = 0,
        SharpEmu.Libs.Gpu.Scheduling.PendingGuestPublications.Entry? Publication = null);
}
