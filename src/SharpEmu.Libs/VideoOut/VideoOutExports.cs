// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Logging;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Diagnostics;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Audio;
using SharpEmu.Libs.Kernel;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace SharpEmu.Libs.VideoOut;

public static partial class VideoOutExports
{
    private const int OrbisVideoOutErrorInvalidValue = unchecked((int)0x80290001);
    private const int OrbisVideoOutErrorInvalidAddress = unchecked((int)0x80290002);
    private const int OrbisVideoOutErrorResourceBusy = unchecked((int)0x80290009);
    private const int OrbisVideoOutErrorInvalidIndex = unchecked((int)0x8029000A);
    private const int OrbisVideoOutErrorInvalidHandle = unchecked((int)0x8029000B);
    private const int OrbisVideoOutErrorInvalidEventQueue = unchecked((int)0x8029000C);
    private const int OrbisVideoOutErrorInvalidEvent = unchecked((int)0x8029000D);
    private const int OrbisVideoOutErrorUnsupportedOutputMode = unchecked((int)0x80290016);
    private const int OrbisVideoOutErrorUnavailableOutputMode = unchecked((int)0x80290019);
    private const int OrbisVideoOutErrorInvalidOption = unchecked((int)0x8029001A);
    private const int OrbisVideoOutErrorUnsupportedOperation = unchecked((int)0x8029001C);
    private const int SceVideoOutBusTypeMain = 0;
    private const int SceVideoOutBufferAttributeOptionNone = 0;
    private const int MaxOpenPorts = 4;
    private const int MaxDisplayBuffers = 16;
    private const int MaxDisplayBufferGroups = 4;
    private const int MaxFrameDumps = 8;
    private const int VideoOutBufferAttributeSize = 0x28;
    private const int VideoOutBufferAttribute2Size = 0x50;
    private const int VideoOutBuffersEntrySize = 0x20;
    private const int VideoOutOutputOptionsSize = 0x40;
    private const int VideoOutOutputStatusSize = 0x30;
    private const int VideoOutFlipStatusSize = 0x80;
    private const int VideoOutVblankStatusSize = 0x28;
    private const int VideoOutLatencyControlSize = 0x20;
    private const uint SceVideoOutLatencyControlWaitByFlipQueueNum = 0;
    private const uint SceVideoOutLatencyControlWaitByFlipArg = 1;
    private const uint MaxVideoOutLatencyExtraUsec = 100_000;
    private const int MaxLatencyHistoryEntries = 256;
    private const ulong SceVideoOutOutputModeDefault = 1;
    private const ulong SceVideoOutOutputMode119_88Hz = 0xF;
    // SHARPEMU_GUEST_REFRESH_RATE=<Hz> paces the emulated display (vblanks and flips) at
    // that rate instead of 60 Hz. A game that flips every vblank then runs faster than 60 fps;
    // one whose logic counts frames also runs faster.
    private static readonly uint GuestRefreshRateOverride =
        uint.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_GUEST_REFRESH_RATE"), out var rate) && rate is >= 30 and <= 1000
            ? rate
            : 0;
    private static readonly uint GuestRefreshRate = GuestRefreshRateOverride != 0 ? GuestRefreshRateOverride : 60;
    private const uint HighOutputRefreshRate = 120;
    private static int _reportedHighRefreshSupport = -1;

    private static bool IsHighRefreshOutputSupported()
    {
        var supported = GuestRefreshRateOverride != 0
            ? GuestRefreshRateOverride >= 119
            : HostVideoHost.DisplayRefreshRate >= 119;
        if (Interlocked.Exchange(ref _reportedHighRefreshSupport, supported ? 1 : 0) != (supported ? 1 : 0))
        {
            Console.Error.WriteLine(
                $"[LOADER][INFO] VideoOut 119.88 Hz output: {(supported ? "supported" : "unsupported")} " +
                $"(host display {HostVideoHost.DisplayRefreshRate} Hz, SHARPEMU_GUEST_REFRESH_RATE={(GuestRefreshRateOverride == 0 ? "unset" : GuestRefreshRateOverride)}).");
        }

        return supported;
    }

    private const ulong SceVideoOutRefreshRate59_94Hz = 3;
    private const ulong SceVideoOutRefreshRate119_88Hz = 13;
    private const ulong SceVideoOutPixelFormatA8R8G8B8Srgb = 0x80000000;
    private const ulong SceVideoOutPixelFormatA8B8G8R8Srgb = 0x80002200;
    private const ulong SceVideoOutPixelFormatA2R10G10B10 = 0x88060000;
    private const ulong SceVideoOutPixelFormatA2R10G10B10Srgb = 0x88000000;
    private const ulong SceVideoOutPixelFormatA2R10G10B10Bt2020Pq = 0x88740000;
    // Prospero/PS5 format2 values are 64-bit encodings. The 0x22000000 field
    // selects R-first component order; notably, the 0x81000000... family is
    // packed 10:10:10:2 and must not be mistaken for an 8-bit RGBA format.
    private const ulong SceVideoOutPixelFormat2R8G8B8A8Srgb = 0x8000000022000000;
    private const ulong SceVideoOutPixelFormat2B8G8R8A8Srgb = 0x8000000000000000;
    private const ulong SceVideoOutPixelFormat2R10G10B10A2 = 0x8100000622000000;
    private const ulong SceVideoOutPixelFormat2B10G10R10A2 = 0x8100000600000000;
    private const ulong SceVideoOutPixelFormat2R10G10B10A2Srgb = 0x8100000022000000;
    private const ulong SceVideoOutPixelFormat2B10G10R10A2Srgb = 0x8100000000000000;
    private const ulong SceVideoOutPixelFormat2R10G10B10A2Bt2100Pq = 0x8100070422000000;
    private const ulong SceVideoOutPixelFormat2B10G10R10A2Bt2100Pq = 0x8100070400000000;
    private const ulong SceVideoOutInternalEventFlip = 0x6;
    // Distinct internal ident for vblank events. Games interpret events through
    // sceVideoOutGetEventId (mapped below), so the exact value is internal; only
    // its distinctness from the flip ident matters for GetEventId/GetEventData.
    private const ulong SceVideoOutInternalEventVblank = 0x40;
    private const ulong SceVideoOutInternalEventOutputMode = 0x8;
    private const short OrbisKernelEventFilterVideoOut = -13;

    private static readonly object _stateGate = new();
    private static readonly object _frameDumpGate = new();
    private static readonly Dictionary<int, VideoOutPortState> _ports = new();
    private static int _presentationWindowCloseNotified;
    private static int _vblankStopRequested;
    private static int _hdrOutputRequested;
    private static readonly Dictionary<(int Handle, int BufferIndex, ulong Address), ulong> _lastFrameFingerprints = new();
    private static int _nextHandle = 1;
    private static int _frameDumpCount;
    private static long _nextFrameDumpIndex;
    private static string _applicationWindowTitle = "VideoOut";
    private static string _selectedGpuName = string.Empty;
    private static string _applicationTitleId = "UNKNOWN";
    internal static bool LogFrameRate => _logFrameRate;
    private static readonly bool _logFrameRate =
        string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_LOG_VIDEOOUT_FPS"),
            "1",
            StringComparison.Ordinal) ||
        string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_PROFILE_PERFORMANCE"),
            "1",
            StringComparison.Ordinal);
    private static long _frameRateWindowStart = Stopwatch.GetTimestamp();
    private static long _submittedFrameCount;
    private static int _diagnosticFlipCount;
    private static readonly int _holdFirstFlipMilliseconds =
        int.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_HOLD_FIRST_FLIP_MS"), out var holdMs)
            ? Math.Clamp(holdMs, 0, 60_000)
            : 0;
    private static readonly int _holdFlipNumber =
        int.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_HOLD_FLIP_NUMBER"), out var holdFlip)
            ? Math.Max(1, holdFlip)
            : 1;
    private static long _presentedFrameCount;

    static VideoOutExports()
    {
        RunPixelFormatSelfChecks();
    }

    public static bool SplashHoldsGuestFrames { get; set; }

    public static bool CompatibilityMode { get; set; }

    public static void ConfigureApplicationInfo(string? title, string? titleId, string? version) =>
        ConfigureApplicationInfo(title, titleId, version, proMode: false);

    public static void ConfigureApplicationInfo(string? title, string? titleId, string? version, bool proMode, bool homebrew = false)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(title))
        {
            parts.Add(title.Trim());
        }

        if (!string.IsNullOrWhiteSpace(titleId))
        {
            parts.Add($"[{titleId.Trim()}]");
        }

        if (homebrew)
        {
            parts.Add("[Homebrew]");
        }

        if (proMode)
        {
            parts.Add("[Pro mode]");
        }

        if (CompatibilityMode)
        {
            parts.Add("[compatibility-mode]");
        }

        var application = parts.Count == 0 ? "VideoOut" : string.Join(' ', parts);
        var versionSuffix = string.IsNullOrWhiteSpace(version) ? string.Empty : $" v{version.Trim()}";
        lock (_stateGate)
        {
            _applicationTitleId = string.IsNullOrWhiteSpace(titleId)
                ? "UNKNOWN"
                : titleId.Trim();
            _applicationWindowTitle = $"{application}{versionSuffix}";
        }

        RenderDocCapture.SetCaptureDirectory(GetApplicationTitleId());
    }

    // Once the runtime knows the game, the presenter (window, Vulkan device and shader prewarm) starts at the size the
    // host configured, while the game's modules load and initialize. Started at the guest's first video call instead,
    // it begins seconds after the process, and the compute programs the game asks for right after that hold the boot
    // while they compile. Hosts that configure no video (tests, tools) start nothing here.
    // SHARPEMU_EARLY_PRESENTER=0 keeps the start at the first video call.
    private static readonly bool EarlyPresenter = Environment.GetEnvironmentVariable("SHARPEMU_EARLY_PRESENTER") != "0";

    public static void StartPresenter()
    {
        if (!EarlyPresenter || !HostVideoHost.IsVideoConfigured)
        {
            return;
        }

        var options = HostVideoHost.CurrentOptions;
        GuestGpu.Current.EnsureStarted((uint)options.Width, (uint)options.Height);
    }

    internal static string GetApplicationTitleId()
    {
        lock (_stateGate)
        {
            return _applicationTitleId;
        }
    }

    internal static string GetWindowTitle()
    {
        lock (_stateGate)
        {
            var gpuSuffix = string.IsNullOrWhiteSpace(_selectedGpuName)
                ? string.Empty
                : $" · {_selectedGpuName}";
            return $"SharpEmu · {BuildInfo.CommitSha ?? "dev"} - {_applicationWindowTitle}{gpuSuffix}";
        }
    }

    internal static void SetSelectedGpuName(string gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName))
        {
            return;
        }

        lock (_stateGate)
        {
            _selectedGpuName = gpuName.Trim();
        }
    }

    public static void NotifyPresentationWindowClosed()
    {
        if (Interlocked.Exchange(ref _presentationWindowCloseNotified, 1) != 0)
        {
            return;
        }

        RequestHostShutdown("videoout-window-closed");
    }

    public static void NotifyHostInterrupt()
    {
        if (Interlocked.Exchange(ref _presentationWindowCloseNotified, 1) != 0)
        {
            return;
        }

        RequestHostShutdown("host-interrupt");
    }

    internal static void RequestQuitFromSystemMenu()
    {
        if (Interlocked.Exchange(ref _presentationWindowCloseNotified, 1) != 0)
        {
            return;
        }

        RequestHostShutdown("system-menu-quit");
    }

    private static void RequestHostShutdown(string reason)
    {
        Console.Error.WriteLine($"[LOADER][INFO] Host shutdown requested: {reason}");
        if (GuestGpuMemoryHook.TryTakeShutdownSummary(out var gpuSummary))
        {
            Console.Error.WriteLine("[LOADER][INFO] " + gpuSummary);
        }

        AudioOutExports.ShutdownAllPorts();
        Interlocked.Exchange(ref _vblankStopRequested, 1);
        lock (_stateGate)
        {
            Monitor.PulseAll(_stateGate);
        }
        HostSessionControl.RequestShutdown(reason);
        GuestGpu.Current.RequestClose();

        // Give guest and GPU threads a bounded window to leave cooperatively.
        ThreadPool.QueueUserWorkItem(static _ =>
        {
            Thread.Sleep(2000);
            Environment.Exit(0);
        });
    }

    private sealed class VideoOutPortState
    {
        public required int Handle { get; init; }
        public int FlipRate { get; set; }
        public required VideoOutDisplayClock DisplayClock { get; init; }
        public ulong PublishedVblankCount { get; set; }
        public ulong FlipCount { get; set; }
        public ulong FlipProcessTime { get; set; }
        public ulong FlipProcessTimeCounter { get; set; }
        public ulong SubmitProcessTimeCounter { get; set; }
        public long FlipArg { get; set; } = -1;
        public int GpuQueueCount { get; set; }
        public int FlipPendingCount { get; set; }
        public int CurrentBuffer { get; set; } = -1;
        public ICpuMemory? LabelMemory;
        public IGuestMemoryAllocator? LabelAllocator;
        public ulong Labels;
        public uint OutputWidth { get; set; } = 1920;
        public uint OutputHeight { get; set; } = 1080;
        public uint RefreshRate { get; set; } = GuestRefreshRate;
        public ulong OutputMode { get; set; } = SceVideoOutOutputModeDefault;
        public float Gamma { get; set; } = 1.0f;
        public Dictionary<long, long> LatencyStartPoints { get; } = new();
        public Queue<(long FlipArg, long Timestamp)> LatencyStartPointOrder { get; } = new();
        public Dictionary<long, long> CompletedLatencyFlipArgs { get; } = new();
        public Queue<(long FlipArg, long Timestamp)> CompletedLatencyFlipArgOrder { get; } = new();
        public long LastLatencyFirstSectionUsec { get; set; }
        public VideoOutBufferGroup?[] Groups { get; } = new VideoOutBufferGroup?[MaxDisplayBufferGroups];
        public VideoOutBufferSlot[] BufferSlots { get; } = CreateBufferSlots();
        public List<FlipEventRegistration> FlipEvents { get; } = new();
        public List<FlipEventRegistration> VblankEvents { get; } = new();
        public List<FlipEventRegistration> OutputModeEvents { get; } = new();
        public long OpenTimestamp;
        public long LastCpuFlipTimestamp = -1;
        public int WindowTop;
        public int WindowBottom = int.MaxValue;
        public long LastPresentationTimestamp = -1;
    }

    private sealed class VideoOutBufferGroup
    {
        public required int Index { get; init; }
        public required BufferAttribute Attribute { get; init; }
    }

    private sealed class VideoOutBufferSlot
    {
        public int GroupIndex { get; set; } = -1;
        public ulong AddressLeft { get; set; }
        public ulong AddressRight { get; set; }
    }

    private readonly record struct FlipEventRegistration(ulong Equeue, ulong UserData,
        KernelEventQueueCompatExports.DisplayEventSubscription? Subscription = null);

    private readonly record struct BufferAttribute(
        ulong PixelFormat,
        uint TilingMode,
        uint AspectRatio,
        uint Width,
        uint Height,
        uint PitchInPixel,
        ulong Option);

    internal readonly record struct DisplayBufferInfo(
        ulong Address,
        ulong PixelFormat,
        uint TilingMode,
        uint Width,
        uint Height,
        uint PitchInPixel,
        ulong Option = 0);

    [SysAbiExport(
        Nid = "Up36PTk687E",
        ExportName = "sceVideoOutOpen",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutOpen(CpuContext ctx)
    {
        var userId = unchecked((int)ctx[CpuRegister.Rdi]);
        var busType = unchecked((int)ctx[CpuRegister.Rsi]);
        var index = unchecked((int)ctx[CpuRegister.Rdx]);
        _ = ctx[CpuRegister.Rcx];

        if (busType != SceVideoOutBusTypeMain || index != 0)
        {
            return OrbisVideoOutErrorInvalidValue;
        }

        if (userId != 0 && userId != 255)
        {
            return OrbisVideoOutErrorInvalidValue;
        }

        lock (_stateGate)
        {
            if (_ports.Count >= MaxOpenPorts)
            {
                return OrbisVideoOutErrorResourceBusy;
            }

            var handle = _nextHandle++;
            var timestampFrequency = KernelRuntimeCompatExports.TscFrequency;
            var openedAt = Stopwatch.GetTimestamp();
            _ports[handle] = new VideoOutPortState
            {
                Handle = handle,
                OpenTimestamp = openedAt,
                DisplayClock = new VideoOutDisplayClock(openedAt,
                    KernelRuntimeCompatExports.ReadProcessTimeCounter(),
                    KernelRuntimeCompatExports.ReadTscCounter(), timestampFrequency,
                    KernelRuntimeCompatExports.ReadProcessTimeCounter),
            };
            return handle;
        }
    }

    [SysAbiExport(
        Nid = "Nv8c-Kb+DUM",
        ExportName = "sceVideoOutIsOutputSupported",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutIsOutputSupported(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var mode = ctx[CpuRegister.Rsi];
        var optionsAddress = ctx[CpuRegister.Rdx];
        var reservedPointer = ctx[CpuRegister.Rcx];
        var reserved = ctx[CpuRegister.R8];

        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        if (reservedPointer != 0 || reserved != 0)
        {
            return OrbisVideoOutErrorInvalidValue;
        }

        if (optionsAddress != 0)
        {
            Span<byte> options = stackalloc byte[VideoOutOutputOptionsSize];
            if (!ctx.Memory.TryRead(optionsAddress, options))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (options.ContainsAnyExcept((byte)0))
            {
                return OrbisVideoOutErrorInvalidOption;
            }
        }

        if (mode != SceVideoOutOutputModeDefault && mode != SceVideoOutOutputMode119_88Hz)
        {
            return OrbisVideoOutErrorUnsupportedOutputMode;
        }

        return mode == SceVideoOutOutputModeDefault || IsHighRefreshOutputSupported() ? 1 : 0;
    }

    [SysAbiExport(
        Nid = "uquVH4-Du78",
        ExportName = "sceVideoOutClose",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutClose(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        GuestGpu.Current.RunAfterPendingCommandStreams(() =>
        {
            lock (_stateGate)
            {
                foreach (var request in _flipRequests.Values.Where(request => request.Handle == handle).ToArray())
                {
                    CancelFlipLocked(request);
                }
                if (_ports.Remove(handle, out var port) && port.Labels != 0)
                    port.LabelAllocator!.TryFreeGuestMemory(port.Labels);
                Monitor.PulseAll(_stateGate);
            }
        });

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "CBiu4mCE1DA",
        ExportName = "sceVideoOutSetFlipRate",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutSetFlipRate(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var rate = unchecked((int)ctx[CpuRegister.Rsi]);
        if (rate is < 0 or > 2)
        {
            return OrbisVideoOutErrorInvalidValue;
        }

        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        lock (_stateGate)
        {
            port.FlipRate = rate;
        }

        if (_traceVideoOut)
        {
            TraceVideoOut($"videoout.set_flip_rate handle={handle} rate={rate}");
        }
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "w0hLuNarQxY",
        ExportName = "sceVideoOutConfigureOutput",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutConfigureOutput(CpuContext ctx)
    {
        var supported = VideoOutIsOutputSupported(ctx);
        if (supported < 0) return supported;
        if (supported == 0) return OrbisVideoOutErrorUnavailableOutputMode;
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var mode = ctx[CpuRegister.Rsi];
        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        FlipEventRegistration[] registrations;
        uint previousRefreshRate;
        uint refreshRate;
        lock (_stateGate)
        {
            port.OutputMode = mode;
            previousRefreshRate = port.RefreshRate;
            refreshRate = GuestRefreshRateOverride != 0 ? GuestRefreshRateOverride
                : mode == SceVideoOutOutputMode119_88Hz ? HighOutputRefreshRate : GuestRefreshRate;
            if (refreshRate != previousRefreshRate)
            {
                port.DisplayClock.Rebase(Stopwatch.GetTimestamp(), previousRefreshRate);
                port.OpenTimestamp = port.DisplayClock.Anchor;
                port.RefreshRate = refreshRate;
            }

            registrations = port.OutputModeEvents.ToArray();
        }

        if (refreshRate != previousRefreshRate)
        {
            Console.Error.WriteLine($"[LOADER][INFO] VideoOut output mode 0x{mode:X}: vblanks now run at {refreshRate} Hz (were {previousRefreshRate} Hz).");
        }

        var eventHint = (mode & 0x0000_FFFF_FFFF_FFFFUL) << 16;
        foreach (var registration in registrations)
        {
            _ = KernelEventQueueCompatExports.TriggerDisplayEvent(
                registration.Equeue,
                SceVideoOutInternalEventOutputMode,
                OrbisKernelEventFilterVideoOut,
                eventHint,
                registration.UserData);
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "+I4K03i3EL0",
        ExportName = "sceVideoOutInitializeOutputOptions",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutInitializeOutputOptions(CpuContext ctx)
    {
        const int outputOptionsSize = 0x40;
        var optionsAddress = ctx[CpuRegister.Rdi];
        if (optionsAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        Span<byte> options = stackalloc byte[outputOptionsSize];
        options.Clear();
        return ctx.Memory.TryWrite(optionsAddress, options)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    [SysAbiExport(
        Nid = "w7Ipp9Xl7hg",
        ExportName = "sceVideoOutAllowOutputResolutionWqhdDetection",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutAllowOutputResolutionWqhdDetection(CpuContext ctx) =>
        ctx.SetReturn(TryGetPort(unchecked((int)ctx[CpuRegister.Rdi]), out _) ? 0 : OrbisVideoOutErrorInvalidHandle);

    [SysAbiExport(
        Nid = "utPrVdxio-8",
        ExportName = "sceVideoOutGetOutputStatus",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutGetOutputStatus(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var statusAddress = ctx[CpuRegister.Rsi];
        if (statusAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        var width = port.OutputWidth;
        var height = port.OutputHeight;
        lock (_stateGate)
        {
            // Titles ask before they register buffers, so the port still holds its placeholder size. A PS5
            // reports what the display chain can take, not the buffers a title has not picked yet, and a title
            // that reads HD here lays its viewport out for 4K while it renders into 1080p buffers.
            if (ctx.TargetGeneration == Generation.Gen5 && Array.TrueForAll(port.Groups, group => group is null))
            {
                width = UhdWidth;
                height = UhdHeight;
            }
        }

        Span<byte> status = stackalloc byte[VideoOutOutputStatusSize];
        WriteOutputStatus(status, width, height, port.RefreshRate,
            HostVideoHost.IsHdrOutputSupported);
        return ctx.Memory.TryWrite(statusAddress, status)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    private const uint UhdWidth = 3840;
    private const uint UhdHeight = 2160;
    private const int VideoOutResolutionStatusSize = 0x2C;

    [SysAbiExport(
        Nid = "6kPnj51T62Y",
        ExportName = "sceVideoOutGetResolutionStatus",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutGetResolutionStatus(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var statusAddress = ctx[CpuRegister.Rsi];
        if (statusAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        var width = port.OutputWidth;
        var height = port.OutputHeight;
        lock (_stateGate)
        {
            if (ctx.TargetGeneration == Generation.Gen5 && Array.TrueForAll(port.Groups, group => group is null))
            {
                width = UhdWidth;
                height = UhdHeight;
            }
        }

        Span<byte> status = stackalloc byte[VideoOutResolutionStatusSize];
        status.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(status[0x00..0x04], width);
        BinaryPrimitives.WriteUInt32LittleEndian(status[0x04..0x08], height);
        BinaryPrimitives.WriteUInt32LittleEndian(status[0x08..0x0C], width);
        BinaryPrimitives.WriteUInt32LittleEndian(status[0x0C..0x10], height);
        BinaryPrimitives.WriteUInt64LittleEndian(status[0x10..0x18],
            port.RefreshRate >= 119 ? SceVideoOutRefreshRate119_88Hz : SceVideoOutRefreshRate59_94Hz);
        return ctx.Memory.TryWrite(statusAddress, status)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    internal static void WriteOutputStatus(Span<byte> status, uint width, uint height, uint refreshRate,
        bool hdrOutputSupported)
    {
        status.Clear();
        var resolutionClass = width >= UhdWidth || height >= UhdHeight ? 2 : 1;
        BinaryPrimitives.WriteInt32LittleEndian(status[0x00..0x04], resolutionClass);
        BinaryPrimitives.WriteInt32LittleEndian(status[0x04..0x08], hdrOutputSupported ? 2 : 1);
        // The status uses a refresh-rate code, not the frequency used for pacing.
        var refreshRateCode = refreshRate >= 119
            ? SceVideoOutRefreshRate119_88Hz
            : SceVideoOutRefreshRate59_94Hz;
        BinaryPrimitives.WriteUInt64LittleEndian(status[0x08..0x10], refreshRateCode);
        BinaryPrimitives.WriteUInt64LittleEndian(status[0x10..0x18], hdrOutputSupported ? 1UL : 0UL);
    }

    [SysAbiExport(
        Nid = "DYhhWbJSeRg",
        ExportName = "sceVideoOutColorSettingsSetGamma_",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutColorSettingsSetGamma(CpuContext ctx)
    {
        var settingsAddress = ctx[CpuRegister.Rdi];
        if (settingsAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        ctx.GetXmmRegister(0, out var xmm0Low, out _);
        var gamma = BitConverter.Int32BitsToSingle(unchecked((int)xmm0Low));
        if (!float.IsFinite(gamma) || gamma is < 0.1f or > 2.0f)
        {
            return OrbisVideoOutErrorInvalidValue;
        }

        Span<byte> gammaBytes = stackalloc byte[sizeof(float)];
        BinaryPrimitives.WriteInt32LittleEndian(gammaBytes, BitConverter.SingleToInt32Bits(gamma));
        return ctx.Memory.TryWrite(settingsAddress, gammaBytes)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    [SysAbiExport(
        Nid = "pv9CI5VC+R0",
        ExportName = "sceVideoOutAdjustColor_",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutAdjustColor(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var settingsAddress = ctx[CpuRegister.Rsi];
        if (settingsAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        Span<byte> gammaBytes = stackalloc byte[sizeof(float)];
        if (!ctx.Memory.TryRead(settingsAddress, gammaBytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        port.Gamma = BitConverter.Int32BitsToSingle(
            BinaryPrimitives.ReadInt32LittleEndian(gammaBytes));
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "eb-gvTYQcoY",
        ExportName = "sceVideoOutLatencyControlWaitBeforeInput",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutLatencyControlWaitBeforeInput(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var controlAddress = ctx[CpuRegister.Rsi];
        var timeoutAddress = ctx[CpuRegister.Rdx];

        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        if (controlAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        Span<byte> bytes = stackalloc byte[VideoOutLatencyControlSize];
        if (!ctx.Memory.TryRead(controlAddress, bytes))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var control = BinaryPrimitives.ReadUInt32LittleEndian(bytes[0x00..0x04]);
        var pad1 = BinaryPrimitives.ReadUInt32LittleEndian(bytes[0x04..0x08]);
        var target = BinaryPrimitives.ReadInt64LittleEndian(bytes[0x08..0x10]);
        var extraUsec = BinaryPrimitives.ReadUInt32LittleEndian(bytes[0x10..0x14]);
        var pad2 = BinaryPrimitives.ReadUInt32LittleEndian(bytes[0x14..0x18]);
        var reserved = BinaryPrimitives.ReadUInt64LittleEndian(bytes[0x18..0x20]);
        if (control > SceVideoOutLatencyControlWaitByFlipArg ||
            target < 0 ||
            extraUsec > MaxVideoOutLatencyExtraUsec ||
            pad1 != 0 ||
            pad2 != 0 ||
            reserved != 0)
        {
            return OrbisVideoOutErrorInvalidValue;
        }

        uint timeoutUsec = 0;
        if (timeoutAddress != 0 && !ctx.TryReadUInt32(timeoutAddress, out timeoutUsec))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var started = Stopwatch.GetTimestamp();
        var deadline = timeoutAddress == 0
            ? long.MaxValue
            : started + (long)Math.Ceiling(timeoutUsec * (double)Stopwatch.Frequency / 1_000_000d);

        lock (_stateGate)
        {
            while (true)
            {
                if (!_ports.TryGetValue(handle, out var currentPort) ||
                    !ReferenceEquals(currentPort, port))
                {
                    return OrbisVideoOutErrorInvalidHandle;
                }

                if (IsLatencyTargetReached(port, control, target))
                {
                    break;
                }

                var remainingUsec = RemainingMicroseconds(deadline);
                if (remainingUsec <= 0)
                {
                    if (timeoutAddress != 0)
                    {
                        _ = ctx.TryWriteUInt32(timeoutAddress, 0);
                    }

                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT;
                }

                Monitor.Wait(
                    _stateGate,
                    timeoutAddress == 0
                        ? Timeout.Infinite
                        : Math.Max(1, (int)Math.Min(int.MaxValue, (remainingUsec + 999) / 1000)));
            }
        }

        if (extraUsec != 0)
        {
            var remainingUsec = RemainingMicroseconds(deadline);
            if (remainingUsec < extraUsec)
            {
                if (remainingUsec > 0)
                {
                    Thread.Sleep(TimeSpan.FromMicroseconds(remainingUsec));
                }

                if (timeoutAddress != 0)
                {
                    _ = ctx.TryWriteUInt32(timeoutAddress, 0);
                }

                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT;
            }

            Thread.Sleep(TimeSpan.FromMicroseconds(extraUsec));
        }

        if (timeoutAddress != 0)
        {
            _ = ctx.TryWriteUInt32(
                timeoutAddress,
                unchecked((uint)Math.Min(uint.MaxValue, RemainingMicroseconds(deadline))));
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "MCJ8SkzsQxY",
        ExportName = "sceVideoOutLatencyMeasureSetStartPoint",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutLatencyMeasureSetStartPoint(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var flipArg = unchecked((long)ctx[CpuRegister.Rsi]);
        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        lock (_stateGate)
        {
            var timestamp = Stopwatch.GetTimestamp();
            port.LatencyStartPoints[flipArg] = timestamp;
            port.LatencyStartPointOrder.Enqueue((flipArg, timestamp));
            PruneTimestampHistory(port.LatencyStartPoints, port.LatencyStartPointOrder);
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static bool IsLatencyTargetReached(VideoOutPortState port, uint control, long target)
    {
        if (control == SceVideoOutLatencyControlWaitByFlipQueueNum)
        {
            return port.FlipPendingCount <= target;
        }

        if (!port.CompletedLatencyFlipArgs.TryGetValue(target, out var completedAt))
        {
            return false;
        }

        return !port.LatencyStartPoints.TryGetValue(target, out var startedAt) ||
            completedAt >= startedAt;
    }

    private static long RemainingMicroseconds(long deadline)
    {
        if (deadline == long.MaxValue)
        {
            return long.MaxValue;
        }

        var ticks = Math.Max(0, deadline - Stopwatch.GetTimestamp());
        return (long)Math.Floor(ticks * 1_000_000d / Stopwatch.Frequency);
    }

    private static void PruneTimestampHistory(
        Dictionary<long, long> timestamps,
        Queue<(long FlipArg, long Timestamp)> order)
    {
        while (order.Count > MaxLatencyHistoryEntries)
        {
            var oldest = order.Dequeue();
            if (timestamps.TryGetValue(oldest.FlipArg, out var current) &&
                current == oldest.Timestamp)
            {
                timestamps.Remove(oldest.FlipArg);
            }
        }
    }

    [SysAbiExport(
        Nid = "j6RaAUlaLv0",
        ExportName = "sceVideoOutWaitVblank",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutWaitVblank(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        long target;
        lock (_stateGate)
        {
            if (!_ports.TryGetValue(handle, out var port)) return OrbisVideoOutErrorInvalidHandle;
            port.DisplayClock.Advance(Stopwatch.GetTimestamp(), port.RefreshRate);
            target = port.DisplayClock.NextTimestamp(port.RefreshRate);
        }
        HostTiming.SleepUntil(target);
        lock (_stateGate)
        {
            if (!_ports.TryGetValue(handle, out var port)) return OrbisVideoOutErrorInvalidHandle;
            port.DisplayClock.Advance(Stopwatch.GetTimestamp(), port.RefreshRate);
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "1FZBKy8HeNU",
        ExportName = "sceVideoOutGetVblankStatus",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutGetVblankStatus(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var statusAddress = ctx[CpuRegister.Rsi];
        if (statusAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        Span<byte> status = stackalloc byte[VideoOutVblankStatusSize];
        status.Clear();
        lock (_stateGate)
        {
            port.DisplayClock.Advance(Stopwatch.GetTimestamp(), port.RefreshRate);
            BinaryPrimitives.WriteUInt64LittleEndian(status, port.DisplayClock.Count);
            BinaryPrimitives.WriteUInt64LittleEndian(status[0x08..], port.DisplayClock.ProcessMicroseconds);
            BinaryPrimitives.WriteUInt64LittleEndian(status[0x10..], port.DisplayClock.TimestampCounter);
            BinaryPrimitives.WriteUInt64LittleEndian(status[0x18..], port.DisplayClock.ProcessCounter);
        }
        return ctx.Memory.TryWrite(statusAddress, status)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    [SysAbiExport(
        Nid = "HXzjK9yI30k",
        ExportName = "sceVideoOutAddFlipEvent",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutAddFlipEvent(CpuContext ctx)
    {
        var equeue = ctx[CpuRegister.Rdi];
        var handle = unchecked((int)ctx[CpuRegister.Rsi]);
        var userData = ctx[CpuRegister.Rdx];
        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        if (!KernelEventQueueCompatExports.IsValidEqueue(equeue))
        {
            return OrbisVideoOutErrorInvalidEventQueue;
        }

        lock (_stateGate)
        {
            var existingIndex = port.FlipEvents.FindIndex(registration => registration.Equeue == equeue);
            if (existingIndex >= 0)
            {
                port.FlipEvents[existingIndex] = port.FlipEvents[existingIndex] with { UserData = userData };
            }
            else
            {
                port.FlipEvents.Add(new FlipEventRegistration(equeue, userData, new()));
            }
        }

        if (_traceVideoOut)
        {
            TraceVideoOut($"videoout.add_flip_event eq=0x{equeue:X16} handle={handle} udata=0x{userData:X16}");
        }
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // Only main-bus ports can be opened. There is no overlay or sub-port to tie to a master.
    [SysAbiExport(Nid = "WkYtyOg30do", ExportName = "sceVideoOutSetFlipMaster",
        Target = Generation.Gen5, LibraryName = "libSceVideoOut")]
    public static int VideoOutSetFlipMaster(CpuContext ctx)
    {
        lock (_stateGate)
        {
            return _ports.ContainsKey((int)ctx[CpuRegister.Rdi]) && _ports.ContainsKey((int)ctx[CpuRegister.Rsi])
                ? OrbisVideoOutErrorUnsupportedOperation : OrbisVideoOutErrorInvalidHandle;
        }
    }

    [SysAbiExport(Nid = "T0ynQY3mH-0", ExportName = "sceVideoOutClearFlipMaster",
        Target = Generation.Gen5, LibraryName = "libSceVideoOut")]
    public static int VideoOutClearFlipMaster(CpuContext ctx) =>
        TryGetPort((int)ctx[CpuRegister.Rdi], out _) ? OrbisVideoOutErrorUnsupportedOperation : OrbisVideoOutErrorInvalidHandle;

    [SysAbiExport(Nid = "-Ozn0F1AFRg", ExportName = "sceVideoOutDeleteFlipEvent",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceVideoOut")]
    public static int VideoOutDeleteFlipEvent(CpuContext ctx)
    {
        var queue = ctx[CpuRegister.Rdi];
        lock (_stateGate)
        {
            if (!_ports.TryGetValue((int)ctx[CpuRegister.Rsi], out var port))
                return OrbisVideoOutErrorInvalidHandle;
            if (!KernelEventQueueCompatExports.IsValidEqueue(queue))
                return OrbisVideoOutErrorInvalidEventQueue;
            var index = port.FlipEvents.FindIndex(entry => entry.Equeue == queue);
            if (index < 0)
                return OrbisVideoOutErrorInvalidEvent;
            KernelEventQueueCompatExports.CancelDisplayEvent(queue, SceVideoOutInternalEventFlip,
                OrbisKernelEventFilterVideoOut, port.FlipEvents[index].Subscription!);
            port.FlipEvents.RemoveAt(index);
            return 0;
        }
    }

    #pragma warning disable SHEM006
    [SysAbiExport(
        Nid = "kP2L8t3j-aM",
        ExportName = "VideoOutVrrStatus_kP2L8t3j_aM",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOutVrrStatus")]
    public static int VideoOutVrrStatus(CpuContext ctx) => ctx.SetReturn(0);

    // Registers an event queue, with a port and user data, for changes of the variable refresh rate status.
    // The emulated display never turns it on, so the event never fires.
    [SysAbiExport(
        Nid = "LibwuIonIBw",
        ExportName = "VideoOutVrrStatus_LibwuIonIBw",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOutVrrStatus")]
    public static int VideoOutVrrStatusAddEvent(CpuContext ctx)
    {
        if (!TryGetPort(unchecked((int)ctx[CpuRegister.Rsi]), out _))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        return KernelEventQueueCompatExports.IsValidEqueue(ctx[CpuRegister.Rdi])
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : OrbisVideoOutErrorInvalidEventQueue;
    }

    // The part of the structure a title was seen to read, not its full size: flags at 0x10 and refresh rates from 0x30.
    private const int VideoOutVrrRangeSize = 0x38;

    // Describes the variable refresh rate range of the port's output mode. Bit 4 of the flags says that there is one.
    [SysAbiExport(
        Nid = "gWT7X8H0bYs",
        ExportName = "VideoOutVrrStatus_gWT7X8H0bYs",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOutVrrStatus")]
    public static int VideoOutVrrStatusGetRange(CpuContext ctx)
    {
        var rangeAddress = ctx[CpuRegister.Rsi];
        if (rangeAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        if (!TryGetPort(unchecked((int)ctx[CpuRegister.Rdi]), out _))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        Span<byte> range = stackalloc byte[VideoOutVrrRangeSize];
        range.Clear();
        return ctx.Memory.TryWrite(rangeAddress, range)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    [SysAbiExport(
        Nid = "5tRaBjtdTzY",
        ExportName = "sceVideoOutVrrPegToFixedRate",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutVrrPegToFixedRate(CpuContext ctx) => ctx.SetReturn(0);

    [SysAbiExport(
        Nid = "T4ucGB8CsnM",
        ExportName = "sceVideoOutVrrUnpegFromFixedRate",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutVrrUnpegFromFixedRate(CpuContext ctx) => ctx.SetReturn(0);

    [SysAbiExport(
        Nid = "Xru92wHJRmg",
        ExportName = "sceVideoOutAddVblankEvent",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutAddVblankEvent(CpuContext ctx)
    {
        var equeue = ctx[CpuRegister.Rdi];
        var handle = unchecked((int)ctx[CpuRegister.Rsi]);
        var userData = ctx[CpuRegister.Rdx];
        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        if (!KernelEventQueueCompatExports.IsValidEqueue(equeue))
        {
            return OrbisVideoOutErrorInvalidEventQueue;
        }

        lock (_stateGate)
        {
            if (port.VblankEvents.Count == 0)
            {
                port.DisplayClock.Advance(Stopwatch.GetTimestamp(), port.RefreshRate);
                port.PublishedVblankCount = port.DisplayClock.Count;
            }
            var existingIndex = port.VblankEvents.FindIndex(registration => registration.Equeue == equeue);
            if (existingIndex >= 0)
            {
                port.VblankEvents[existingIndex] = new FlipEventRegistration(equeue, userData);
            }
            else
            {
                port.VblankEvents.Add(new FlipEventRegistration(equeue, userData));
            }
            Monitor.PulseAll(_stateGate);
        }

        // A guest that parks its main/render loop on a vblank event needs a
        // steady tick to advance; start the emulated vblank cadence on demand.
        StartVblankThreadOnce();
        TraceVideoOut($"videoout.add_vblank_event eq=0x{equeue:X16} handle={handle} udata=0x{userData:X16}");
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "kmSe30JTs+E",
        ExportName = "sceVideoOutAddOutputModeEvent",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutAddOutputModeEvent(CpuContext ctx)
    {
        var equeue = ctx[CpuRegister.Rdi];
        var handle = unchecked((int)ctx[CpuRegister.Rsi]);
        var userData = ctx[CpuRegister.Rdx];
        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        if (!KernelEventQueueCompatExports.IsValidEqueue(equeue))
        {
            return OrbisVideoOutErrorInvalidEventQueue;
        }

        ulong outputMode;
        lock (_stateGate)
        {
            var existingIndex = port.OutputModeEvents.FindIndex(registration => registration.Equeue == equeue);
            if (existingIndex >= 0)
            {
                port.OutputModeEvents[existingIndex] = new FlipEventRegistration(equeue, userData);
            }
            else
            {
                port.OutputModeEvents.Add(new FlipEventRegistration(equeue, userData));
            }
            outputMode = port.OutputMode;
        }

        var eventHint = (outputMode & 0x0000_FFFF_FFFF_FFFFUL) << 16;
        return KernelEventQueueCompatExports.TriggerDisplayEvent(
            equeue,
            SceVideoOutInternalEventOutputMode,
            OrbisKernelEventFilterVideoOut,
            eventHint,
            userData)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : OrbisVideoOutErrorInvalidEventQueue;
    }

    [SysAbiExport(
        Nid = "oNOQn3knW6s",
        ExportName = "sceVideoOutDeleteVblankEvent",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutDeleteVblankEvent(CpuContext ctx)
    {
        var equeue = ctx[CpuRegister.Rdi];
        var handle = unchecked((int)ctx[CpuRegister.Rsi]);
        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        lock (_stateGate)
        {
            port.VblankEvents.RemoveAll(registration => registration.Equeue == equeue);
        }

        TraceVideoOut($"videoout.delete_vblank_event eq=0x{equeue:X16} handle={handle}");
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "U46NwOiJpys",
        ExportName = "sceVideoOutSubmitFlip",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutSubmitFlip(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var bufferIndex = unchecked((int)ctx[CpuRegister.Rsi]);
        var flipMode = unchecked((int)ctx[CpuRegister.Rdx]);
        var flipArg = unchecked((long)ctx[CpuRegister.Rcx]);
        return SubmitFlip(ctx, handle, bufferIndex, flipMode, flipArg);
    }

    [SysAbiExport(
        Nid = "SbU3dwp80lQ",
        ExportName = "sceVideoOutGetFlipStatus",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutGetFlipStatus(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var statusAddress = ctx[CpuRegister.Rsi];
        if (statusAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        Span<byte> status = stackalloc byte[VideoOutFlipStatusSize];
        lock (_stateGate)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(status[0x00..], port.FlipCount);
            BinaryPrimitives.WriteUInt64LittleEndian(status[0x08..], port.FlipProcessTime);
            BinaryPrimitives.WriteInt64LittleEndian(status[0x18..], port.FlipArg);
            BinaryPrimitives.WriteUInt64LittleEndian(status[0x28..], port.FlipProcessTimeCounter);
            BinaryPrimitives.WriteInt32LittleEndian(status[0x30..], port.GpuQueueCount);
            BinaryPrimitives.WriteInt32LittleEndian(status[0x34..], port.FlipPendingCount);
            BinaryPrimitives.WriteInt32LittleEndian(status[0x38..], port.CurrentBuffer);
            BinaryPrimitives.WriteUInt64LittleEndian(status[0x40..], port.SubmitProcessTimeCounter);
        }

        for (var offset = 0; offset < status.Length; offset += sizeof(ulong))
        {
            if (!KernelMemoryCompatExports.TryWriteUInt64Compat(
                    ctx,
                    statusAddress + unchecked((ulong)offset),
                    BinaryPrimitives.ReadUInt64LittleEndian(status[offset..])))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        TraceVideoOut(
            $"videoout.flip_status handle={handle} count={port.FlipCount} " +
            $"pending={port.FlipPendingCount} gpu_queue={port.GpuQueueCount} " +
            $"buffer={port.CurrentBuffer} arg={port.FlipArg}");
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "zgXifHT9ErY",
        ExportName = "sceVideoOutIsFlipPending",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutIsFlipPending(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        lock (_stateGate)
        {
            return port.FlipPendingCount;
        }
    }

    [SysAbiExport(
        Nid = "U2JJtSqNKZI",
        ExportName = "sceVideoOutGetEventId",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutGetEventId(CpuContext ctx)
    {
        var eventAddress = ctx[CpuRegister.Rdi];
        if (eventAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        if (!ctx.TryReadUInt64(eventAddress, out var ident) ||
            !TryReadInt16(ctx, eventAddress + 0x08, out var filter))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (filter != OrbisKernelEventFilterVideoOut)
        {
            return OrbisVideoOutErrorInvalidEvent;
        }

        // sceVideoOutGetEventId reports the event kind: 0 = flip, 1 = vblank.
        if (ident == SceVideoOutInternalEventFlip)
        {
            return 0;
        }

        if (ident == SceVideoOutInternalEventVblank)
        {
            return 1;
        }

        if (ident == SceVideoOutInternalEventOutputMode)
        {
            return 8;
        }

        return OrbisVideoOutErrorInvalidEvent;
    }

    [SysAbiExport(
        Nid = "rWUTcKdkUzQ",
        ExportName = "sceVideoOutGetEventData",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutGetEventData(CpuContext ctx)
    {
        var eventAddress = ctx[CpuRegister.Rdi];
        var dataAddress = ctx[CpuRegister.Rsi];
        if (eventAddress == 0 || dataAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        if (!ctx.TryReadUInt64(eventAddress, out var ident) ||
            !TryReadInt16(ctx, eventAddress + 0x08, out var filter) ||
            !ctx.TryReadUInt64(eventAddress + 0x10, out var data))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (filter != OrbisKernelEventFilterVideoOut ||
            (ident != SceVideoOutInternalEventFlip &&
             ident != SceVideoOutInternalEventVblank &&
             ident != SceVideoOutInternalEventOutputMode))
        {
            return OrbisVideoOutErrorInvalidEvent;
        }

        var decodedData = unchecked((ulong)(unchecked((long)data) >> 16));
        return ctx.TryWriteUInt64(dataAddress, decodedData)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    internal static bool TryGetDisplayBufferInfo(int handle, int bufferIndex, out DisplayBufferInfo info)
    {
        info = default;
        if (bufferIndex < 0 || bufferIndex >= MaxDisplayBuffers)
        {
            return false;
        }

        lock (_stateGate)
        {
            if (!_ports.TryGetValue(handle, out var port))
            {
                return false;
            }

            var slot = port.BufferSlots[bufferIndex];
            if (slot.AddressLeft == 0 ||
                slot.GroupIndex < 0 ||
                slot.GroupIndex >= port.Groups.Length ||
                port.Groups[slot.GroupIndex] is not { } group)
            {
                return false;
            }

            var attribute = group.Attribute;
            info = new DisplayBufferInfo(
                slot.AddressLeft,
                attribute.PixelFormat,
                attribute.TilingMode,
                attribute.Width,
                attribute.Height,
                attribute.PitchInPixel,
                attribute.Option);
            return true;
        }
    }

    internal static bool IsHdrOutputRequested => Volatile.Read(ref _hdrOutputRequested) != 0;

    [SysAbiExport(
        Nid = "MTxxrOCeSig",
        ExportName = "sceVideoOutSetWindowModeMargins",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutSetWindowModeMargins(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var top = unchecked((int)ctx[CpuRegister.Rsi]);
        var bottom = unchecked((int)ctx[CpuRegister.Rdx]);
        lock (_stateGate)
        {
            if (!_ports.TryGetValue(handle, out var port)) return OrbisVideoOutErrorInvalidHandle;
            if (top < 0 || bottom < top || bottom > port.OutputHeight) return OrbisVideoOutErrorInvalidValue;
            port.WindowTop = top;
            port.WindowBottom = bottom;
        }
        return 0;
    }

    [SysAbiExport(
        Nid = "pA8xxaySl7A",
        ExportName = "sceVideoOutSetGlobalBlendSpace",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutSetGlobalBlendSpace(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        lock (_stateGate)
        {
            if (!_ports.ContainsKey(handle)) return OrbisVideoOutErrorInvalidHandle;
        }

        return 0;
    }

    [SysAbiExport(
        Nid = "N5KDtkIjjJ4",
        ExportName = "sceVideoOutUnregisterBuffers",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutUnregisterBuffers(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var attributeIndex = unchecked((int)ctx[CpuRegister.Rsi]);
        if (attributeIndex < 0)
        {
            return OrbisVideoOutErrorInvalidValue;
        }

        var result = (int)OrbisGen2Result.ORBIS_GEN2_OK;
        GuestGpu.Current.RunAfterPendingCommandStreams(() =>
        {
            lock (_stateGate)
            {
                if (!_ports.TryGetValue(handle, out var port))
                {
                    result = OrbisVideoOutErrorInvalidHandle;
                    return;
                }

                if (attributeIndex >= port.Groups.Length || port.Groups[attributeIndex] is null)
                {
                    result = OrbisVideoOutErrorInvalidValue;
                    return;
                }

                port.Groups[attributeIndex] = null;
                foreach (var slot in port.BufferSlots)
                {
                    if (slot.GroupIndex == attributeIndex)
                    {
                        slot.GroupIndex = -1;
                        slot.AddressLeft = 0;
                        slot.AddressRight = 0;
                    }
                }
            }
        });

        return result;
    }

    [SysAbiExport(
        Nid = "i6-sR91Wt-4",
        ExportName = "sceVideoOutSetBufferAttribute",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutSetBufferAttribute(CpuContext ctx)
    {
        var attributeAddress = ctx[CpuRegister.Rdi];
        var pixelFormat = unchecked((uint)ctx[CpuRegister.Rsi]);
        var tilingMode = unchecked((uint)ctx[CpuRegister.Rdx]);
        var aspectRatio = unchecked((uint)ctx[CpuRegister.Rcx]);
        var width = unchecked((uint)ctx[CpuRegister.R8]);
        var height = unchecked((uint)ctx[CpuRegister.R9]);
        if (!TryReadStackUInt32(ctx, 0, out var pitchInPixel))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (attributeAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        Span<byte> attribute = stackalloc byte[VideoOutBufferAttributeSize];
        attribute.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x00..0x04], pixelFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x04..0x08], tilingMode);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x08..0x0C], aspectRatio);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x0C..0x10], width);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x10..0x14], height);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x14..0x18], pitchInPixel);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x18..0x1C], SceVideoOutBufferAttributeOptionNone);
        if (!ctx.Memory.TryWrite(attributeAddress, attribute))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "PjS5uASwcV8",
        ExportName = "sceVideoOutSetBufferAttribute2",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutSetBufferAttribute2(CpuContext ctx)
    {
        var attributeAddress = ctx[CpuRegister.Rdi];
        var pixelFormat = ctx[CpuRegister.Rsi];
        var tilingMode = unchecked((uint)ctx[CpuRegister.Rdx]);
        var width = unchecked((uint)ctx[CpuRegister.Rcx]);
        var height = unchecked((uint)ctx[CpuRegister.R8]);
        var option = ctx[CpuRegister.R9];
        if (!TryReadStackUInt32(ctx, 0, out var dccControl) ||
            !ctx.TryReadUInt64(ctx[CpuRegister.Rsp] + 0x10, out var dccClearColor))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        if (attributeAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        Span<byte> attribute = stackalloc byte[VideoOutBufferAttribute2Size];
        attribute.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x04..0x08], tilingMode);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x0C..0x10], width);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x10..0x14], height);
        BinaryPrimitives.WriteUInt64LittleEndian(attribute[0x18..0x20], option);
        BinaryPrimitives.WriteUInt64LittleEndian(attribute[0x20..0x28], pixelFormat);
        BinaryPrimitives.WriteUInt64LittleEndian(attribute[0x28..0x30], dccClearColor);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x30..0x34], dccControl);
        if (!ctx.Memory.TryWrite(attributeAddress, attribute))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "HuViW4HnrOw",
        ExportName = "sceVideoOutSubmitChangeBufferAttribute2",
        Target = Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutSubmitChangeBufferAttribute2(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var setIndex = unchecked((int)ctx[CpuRegister.Rsi]);
        var attributeAddress = ctx[CpuRegister.Rdx];
        var option = ctx[CpuRegister.Rcx];
        lock (_stateGate)
        {
            if (!_ports.TryGetValue(handle, out var port)) return OrbisVideoOutErrorInvalidHandle;
            if (attributeAddress == 0) return OrbisVideoOutErrorInvalidOption;
            if ((uint)setIndex >= MaxDisplayBufferGroups) return OrbisVideoOutErrorInvalidIndex;
            if (option != 0) return OrbisVideoOutErrorInvalidOption;
            if (port.Groups[setIndex] is null) return OrbisVideoOutErrorInvalidIndex;
            if (!TryReadBufferAttribute(ctx, attributeAddress, true, out var attribute))
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            if (attribute.Width is 0 or > 16384 || attribute.Height is 0 or > 16384 ||
                attribute.TilingMode != 0 || (attribute.Option & ~((1UL << 3) | (1UL << 5))) != 0 ||
                !DisplayFormatRule.TryDecode(attribute.PixelFormat, out _))
                return OrbisVideoOutErrorInvalidValue;

            // Keep buffer addresses and membership when the guest switches SDR/HDR formats.
            port.Groups[setIndex] = new VideoOutBufferGroup { Index = setIndex, Attribute = attribute };
            port.OutputWidth = attribute.Width;
            port.OutputHeight = attribute.Height;
            var guestFormat = MapPixelFormatToGuestTextureFormat(attribute.PixelFormat);
            foreach (var slot in port.BufferSlots)
            {
                if (slot.GroupIndex != setIndex) continue;
                GuestGpu.Current.RegisterKnownDisplayBuffer(slot.AddressLeft, guestFormat);
                if (slot.AddressRight != 0)
                    GuestGpu.Current.RegisterKnownDisplayBuffer(slot.AddressRight, guestFormat);
            }

            TraceVideoOut($"videoout.change_buffer_attribute2 handle={handle} set={setIndex} " +
                $"fmt=0x{attribute.PixelFormat:X16} tile={attribute.TilingMode} {attribute.Width}x{attribute.Height}");
            return 0;
        }
    }

    [SysAbiExport(
        Nid = "w3BY+tAEiQY",
        ExportName = "sceVideoOutRegisterBuffers",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutRegisterBuffers(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var startIndex = unchecked((int)ctx[CpuRegister.Rsi]);
        var addressesAddress = ctx[CpuRegister.Rdx];
        var bufferNum = unchecked((int)ctx[CpuRegister.Rcx]);
        var attributeAddress = ctx[CpuRegister.R8];
        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        if (addressesAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        if (attributeAddress == 0)
        {
            return OrbisVideoOutErrorInvalidOption;
        }

        if (!IsValidBufferRange(startIndex, bufferNum))
        {
            return OrbisVideoOutErrorInvalidValue;
        }

        if (!TryReadBufferAttribute(ctx, attributeAddress, false, out var attribute))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        Span<ulong> addresses = stackalloc ulong[Math.Min(bufferNum, MaxDisplayBuffers)];
        for (var i = 0; i < bufferNum; i++)
        {
            if (!ctx.TryReadUInt64(addressesAddress + ((ulong)i * 8), out addresses[i]))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        return RegisterBufferRange(port, startIndex, addresses[..bufferNum], attribute);
    }

    [SysAbiExport(
        Nid = "rKBUtgRrtbk",
        ExportName = "sceVideoOutRegisterBuffers2",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutRegisterBuffers2(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var setIndex = unchecked((int)ctx[CpuRegister.Rsi]);
        var bufferIndexStart = unchecked((int)ctx[CpuRegister.Rdx]);
        var buffersAddress = ctx[CpuRegister.Rcx];
        var bufferNum = unchecked((int)ctx[CpuRegister.R8]);
        var attributeAddress = ctx[CpuRegister.R9];
        if (!ctx.TryReadUInt64(ctx[CpuRegister.Rsp] + 0x08, out var categoryRaw) ||
            !ctx.TryReadUInt64(ctx[CpuRegister.Rsp] + 0x10, out var option))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        // SceVideoOutBufferCategory is a 32-bit enum passed on the stack; the
        // upper 32 bits of the slot are stale (games leave GNM magic there), so
        // mask before validating. UNCOMPRESSED (0) and COMPRESSED (1) are both
        // valid — we present either identically, so accept both.
        var category = (uint)categoryRaw;

        if (!TryGetPort(handle, out var port))
        {
            return OrbisVideoOutErrorInvalidHandle;
        }

        if (buffersAddress == 0)
        {
            return OrbisVideoOutErrorInvalidAddress;
        }

        if (attributeAddress == 0)
        {
            return OrbisVideoOutErrorInvalidOption;
        }

        if (!IsValidBufferRange(bufferIndexStart, bufferNum))
        {
            return OrbisVideoOutErrorInvalidValue;
        }

        if (category > 1 || option != 0)
        {
            // Ghost of Yotei registers its display buffers with a nonzero
            // category/option pair; rejecting the registration guarantees the
            // title can never flip. Treat unknown categories as the standard
            // uncompressed layout instead of failing the whole registration.
            TraceVideoOut(
                $"register_buffers2 nonstandard category=0x{categoryRaw:X} " +
                $"option=0x{option:X} handle={handle} set={setIndex} " +
                $"start={bufferIndexStart} count={bufferNum}");
        }

        if (!TryReadBufferAttribute(ctx, attributeAddress, true, out var attribute))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        Span<ulong> addresses = stackalloc ulong[Math.Min(bufferNum, MaxDisplayBuffers)];
        for (var i = 0; i < bufferNum; i++)
        {
            var entryAddress = buffersAddress + ((ulong)i * VideoOutBuffersEntrySize);
            if (!ctx.TryReadUInt64(entryAddress + 0x00, out addresses[i]) ||
                !ctx.TryReadUInt64(entryAddress + 0x08, out _))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }
        }

        var groupIndex = RegisterBufferRange(port, bufferIndexStart, addresses[..bufferNum], attribute, setIndex);
        return groupIndex < 0 ? groupIndex : setIndex;
    }

    // The video-out export flip: paced on the guest thread, completed at submit.
    public static int SubmitFlip(CpuContext ctx, int handle, int bufferIndex, int flipMode, long flipArg)
    {
        var result = TryReserveFlipRequest(handle, bufferIndex, flipMode, flipArg, gpuQueued: false, out var requestId);
        if (result != 0)
        {
            return result;
        }

        if (!TryGetPort(handle, out var port))
        {
            CancelFlip(requestId);
            return OrbisVideoOutErrorInvalidHandle;
        }

        if (!PaceFlip(handle, flipMode))
        {
            CancelFlip(requestId);
            return OrbisVideoOutErrorInvalidHandle;
        }
        var guestImageSubmitted = false;
        ulong guestImageAddress = 0;
        if (bufferIndex >= 0 &&
            TryGetDisplayBufferInfo(handle, bufferIndex, out var displayBuffer))
        {
            guestImageAddress = displayBuffer.Address;
            guestImageSubmitted = GuestGpu.Current.TrySubmitGuestImage(
                handle,
                bufferIndex,
                displayBuffer.Address,
                displayBuffer.Width,
                displayBuffer.Height,
                displayBuffer.PitchInPixel,
                requestId);
        }

        if (_dumpVideoOut)
        {
            _ = TryDumpFrame(ctx.Memory, port, bufferIndex, flipMode, flipArg);
        }

        var flipEventCount = GetFlipEventCount(requestId);
        CompleteFlip(requestId);
        if (!guestImageSubmitted)
        {
            MarkFlipPresented(requestId);
        }

        TraceVideoOut(
            $"videoout.submit_flip handle={handle} index={bufferIndex} mode={flipMode} " +
            $"arg={flipArg} addr=0x{guestImageAddress:X16} submitted={guestImageSubmitted} " +
            $"events={flipEventCount} ordered_completion=False");
        LoadProgressDiagnostics.TraceFlipSubmit(
            handle,
            bufferIndex,
            flipMode,
            true,
            guestImageSubmitted,
            guestImageAddress,
            flipEventCount);
        LoadProgressDiagnostics.TraceGpuWaitSnapshot(ctx.Memory);
        var diagnosticFlipNumber = Interlocked.Increment(ref _diagnosticFlipCount);
        if (_holdFirstFlipMilliseconds > 0 && diagnosticFlipNumber == _holdFlipNumber)
        {
            Console.Error.WriteLine(
                $"[LOADER][INFO] Holding guest flip #{diagnosticFlipNumber} for {_holdFirstFlipMilliseconds} ms for visual verification.");
            Thread.Sleep(_holdFirstFlipMilliseconds);
        }
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    internal static void ReportPresentedFrame() =>
        ReportFrameRate(presented: true);

    private static void ReportFrameRate(bool presented)
    {
        if (presented)
        {
            SharpEmu.HLE.Diagnostics.LiveComparison.NoteFrame();
        }

        if (!_logFrameRate)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (presented)
        {
            Interlocked.Increment(ref _presentedFrameCount);
            var snapshot = HitchSnapshot.Take();
            lock (_presentIntervals)
            {
                if (_lastPresentTimestamp != 0)
                {
                    var interval = now - _lastPresentTimestamp;
                    _presentIntervals.Add(interval);
                    if (interval > _hitchThresholdTicks)
                    {
                        ReportHitch(now, interval, _lastPresentSnapshot, snapshot);
                    }
                }

                _lastPresentTimestamp = now;
                _lastPresentSnapshot = snapshot;
            }
        }
        else
        {
            Interlocked.Increment(ref _submittedFrameCount);
            lock (_presentIntervals)
            {
                _submitTimestamps[_submitCursor++ % _submitTimestamps.Length] = now;
            }
        }

        var started = Volatile.Read(ref _frameRateWindowStart);
        var elapsedTicks = now - started;
        if (elapsedTicks < Stopwatch.Frequency ||
            Interlocked.CompareExchange(ref _frameRateWindowStart, now, started) != started)
        {
            return;
        }

        var elapsedSeconds = (double)elapsedTicks / Stopwatch.Frequency;
        var submitted = Interlocked.Exchange(ref _submittedFrameCount, 0);
        var presentedCount = Interlocked.Exchange(ref _presentedFrameCount, 0);
        var (draws, drawMs, pipelines, spirvCompiles) = GuestGpu.Current.ReadAndResetPerfCounters();
        var (poolLeases, poolCachedBytes) = SharpEmu.Libs.Gpu.GuestDataPool.DiagnosticStats();
        Console.Error.WriteLine(
            $"[LOADER][PERF] videoout submitted_fps={submitted / elapsedSeconds:F1} " +
            $"presented_fps={presentedCount / elapsedSeconds:F1} " +
            $"draws={draws} draw_ms={drawMs:F0} pipelines={pipelines} spirv={spirvCompiles} " +
            $"pool_leases={poolLeases} pool_cached_mb={poolCachedBytes / 1024.0 / 1024.0:F1} {TakeFrameTimes()}{TakeFlipDelays()}{TakeCompilerWork()}{TakeRelaxedWaits()}");
        Console.Error.WriteLine(Gpu.Buffers.ParallelGuestCopy.TakeImageReport());
    }

    private static readonly List<long> _flipDelays = new();

    private static void RecordFlipDelay(long submittedAt)
    {
        if (!_logFrameRate)
        {
            return;
        }

        lock (_flipDelays)
        {
            _flipDelays.Add(Stopwatch.GetTimestamp() - submittedAt);
        }
    }

    private static string TakeFlipDelays()
    {
        long[] delays;
        lock (_flipDelays)
        {
            delays = [.. _flipDelays];
            _flipDelays.Clear();
        }

        if (delays.Length == 0)
        {
            return "";
        }

        Array.Sort(delays);
        static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        return FormattableString.Invariant(
            $" flip_to_screen_ms=p50:{Milliseconds(delays[delays.Length / 2]):F1},max:{Milliseconds(delays[^1]):F1}");
    }

    private static long _compiledMethods;
    private static TimeSpan _compilationTime;

    private static string TakeCompilerWork()
    {
        var methods = System.Runtime.JitInfo.GetCompiledMethodCount();
        var time = System.Runtime.JitInfo.GetCompilationTime();
        var text = FormattableString.Invariant(
            $" jit={methods - _compiledMethods}/{(time - _compilationTime).TotalMilliseconds:F0}ms");
        (_compiledMethods, _compilationTime) = (methods, time);
        return text;
    }

    private static readonly List<long> _presentIntervals = new();
    private static long _lastPresentTimestamp;
    private static long _hitchThresholdTicks = Stopwatch.Frequency / 20;
    private static HitchSnapshot _lastPresentSnapshot;
    private static readonly long[] _submitTimestamps = new long[6];
    private static int _submitCursor;
    private static long _hitchWindowStart;
    private static int _hitchesInWindow;
    private const int MaxHitchReportsPerSecond = 10;

    private readonly record struct HitchSnapshot(int Gen0, int Gen1, int Gen2, TimeSpan Pause,
        long FlipCount, long FlipTicks, long ReadCount, long ReadTicks, long[] KindCounts, long[] KindTicks,
        long SlowestTicks, ulong SlowestAddress, int SlowestKind, string SlowestSite)
    {
        public static HitchSnapshot Take()
        {
            var counts = new long[VulkanVideoPresenter.RoundTripTotals.ReadKinds];
            var ticks = new long[VulkanVideoPresenter.RoundTripTotals.ReadKinds];
            for (var kind = 0; kind < counts.Length; kind++)
            {
                counts[kind] = Volatile.Read(ref VulkanVideoPresenter.RoundTripTotals.KindCounts[kind]);
                ticks[kind] = Volatile.Read(ref VulkanVideoPresenter.RoundTripTotals.KindTicks[kind]);
            }

            var (slowestTicks, slowestAddress, slowestKind, slowestSite) = VulkanVideoPresenter.RoundTripTotals.TakeSlowest();
            return new(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
                GC.GetTotalPauseDuration(),
                Volatile.Read(ref VulkanVideoPresenter.RoundTripTotals.FlipCount), Volatile.Read(ref VulkanVideoPresenter.RoundTripTotals.FlipTicks),
                Volatile.Read(ref VulkanVideoPresenter.RoundTripTotals.ReadCount), Volatile.Read(ref VulkanVideoPresenter.RoundTripTotals.ReadTicks),
                counts, ticks, slowestTicks, slowestAddress, slowestKind, slowestSite);
        }
    }

    private static void ReportHitch(long now, long interval, in HitchSnapshot before, in HitchSnapshot after)
    {
        if (now - _hitchWindowStart > Stopwatch.Frequency)
        {
            _hitchWindowStart = now;
            _hitchesInWindow = 0;
        }

        if (++_hitchesInWindow > MaxHitchReportsPerSecond)
        {
            return;
        }

        static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        var count = Math.Min(_submitCursor, _submitTimestamps.Length);
        var gaps = new List<string>();
        for (var index = 0; index + 1 < count; index++)
        {
            var newer = _submitTimestamps[(_submitCursor - 1 - index) % _submitTimestamps.Length];
            var older = _submitTimestamps[(_submitCursor - 2 - index) % _submitTimestamps.Length];
            gaps.Add(FormattableString.Invariant($"{Milliseconds(newer - older):F1}"));
        }

        var kinds = new List<string>();
        for (var kind = 0; kind < after.KindCounts.Length; kind++)
        {
            var reads = after.KindCounts[kind] - before.KindCounts[kind];
            if (reads != 0)
            {
                kinds.Add(FormattableString.Invariant(
                    $"{VulkanVideoPresenter.RoundTripTotals.KindName(kind)}:{reads}/{Milliseconds(after.KindTicks[kind] - before.KindTicks[kind]):F1}ms"));
            }
        }

        var slowest = after.SlowestTicks == 0
            ? "none"
            : FormattableString.Invariant(
                $"0x{after.SlowestAddress:X}:{Milliseconds(after.SlowestTicks):F1}ms:{VulkanVideoPresenter.RoundTripTotals.KindName(after.SlowestKind)}:{after.SlowestSite}");
        var lastSubmit = _submitCursor == 0 ? 0 : _submitTimestamps[(_submitCursor - 1) % _submitTimestamps.Length];
        Console.Error.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"[PERF][HITCH] frame_ms={Milliseconds(interval):F1} since_submit_ms={(lastSubmit == 0 ? 0 : Milliseconds(now - lastSubmit)):F1} " +
            $"submit_gaps_ms={string.Join(",", gaps)} gc={after.Gen0 - before.Gen0}/{after.Gen1 - before.Gen1}/{after.Gen2 - before.Gen2} " +
            $"gc_pause_ms={(after.Pause - before.Pause).TotalMilliseconds:F1} " +
            $"flip_waits={after.FlipCount - before.FlipCount}/{Milliseconds(after.FlipTicks - before.FlipTicks):F1}ms " +
            $"render_reads={after.ReadCount - before.ReadCount}/{Milliseconds(after.ReadTicks - before.ReadTicks):F1}ms " +
            $"read_kinds={(kinds.Count == 0 ? "none" : string.Join(",", kinds))} slowest_read={slowest}"));
    }

    private static string TakeRelaxedWaits()
    {
        var hits = Interlocked.Exchange(ref Gpu.GpuCommands.GpuCommandInterpreter.RelaxedWaitHits, 0);
        var fallbacks = Interlocked.Exchange(ref Gpu.GpuCommands.GpuCommandInterpreter.RelaxedWaitFallbacks, 0);
        return hits == 0 && fallbacks == 0 ? "" : $" relaxed_waits={hits}/{fallbacks}";
    }

    private static string TakeFrameTimes()
    {
        long[] intervals;
        lock (_presentIntervals)
        {
            intervals = [.. _presentIntervals];
            _presentIntervals.Clear();
        }

        if (intervals.Length == 0)
        {
            return "frame_ms=none";
        }

        Array.Sort(intervals);
        var median = intervals[intervals.Length / 2];
        lock (_presentIntervals)
        {
            _hitchThresholdTicks = Math.Max(median * 3 / 2, Stopwatch.Frequency / 100);
        }
        var hitches = 0;
        foreach (var interval in intervals)
        {
            if (interval * 2 > median * 3)
            {
                hitches++;
            }
        }

        static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        return FormattableString.Invariant(
            $"frame_ms=p50:{Milliseconds(median):F1},p95:{Milliseconds(intervals[(intervals.Length * 95 - 1) / 100]):F1},max:{Milliseconds(intervals[^1]):F1} hitches={hitches}");
    }

    private static readonly bool _flipPacingDisabled = string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_NO_FLIP_PACING"),
        "1",
        StringComparison.Ordinal);
    private static Thread? _vblankThread;
    private static readonly object _vblankThreadGate = new();

    /// <summary>
    /// Starts the emulated vblank tick once a guest registers interest in vblank
    /// events. The tick fires the registered vblank events on their event queues
    /// at the display refresh cadence so guests that park their main/render loop
    /// on a vblank equeue keep advancing.
    /// </summary>
    private static void StartVblankThreadOnce()
    {
        if (Volatile.Read(ref _vblankThread) is not null)
        {
            return;
        }

        lock (_vblankThreadGate)
        {
            if (_vblankThread is not null)
            {
                return;
            }

            var thread = new Thread(VblankTickLoop)
            {
                IsBackground = true,
                Name = "SharpEmu-Vblank",
            };
            _vblankThread = thread;
            thread.Start();
        }
    }

    private static void VblankTickLoop()
    {
        var pending = new List<(ulong Equeue, ulong DataHint, ulong UserData)>();
        while (Volatile.Read(ref _vblankStopRequested) == 0)
        {
            var next = long.MaxValue;
            pending.Clear();
            lock (_stateGate)
            {
                var now = Stopwatch.GetTimestamp();
                foreach (var port in _ports.Values)
                {
                    if (port.VblankEvents.Count == 0)
                    {
                        continue;
                    }

                    port.DisplayClock.Advance(now, port.RefreshRate);
                    next = Math.Min(next, port.DisplayClock.NextTimestamp(port.RefreshRate));
                    if (port.DisplayClock.Count <= port.PublishedVblankCount) continue;
                    port.PublishedVblankCount = port.DisplayClock.Count;
                    var dataHint = (port.DisplayClock.Count & 0x0000_FFFF_FFFF_FFFFUL) << 16;
                    foreach (var registration in port.VblankEvents)
                    {
                        pending.Add((registration.Equeue, dataHint, registration.UserData));
                    }
                }
                if (next == long.MaxValue)
                {
                    if (Volatile.Read(ref _vblankStopRequested) != 0) return;
                    Monitor.Wait(_stateGate);
                    continue;
                }
            }

            foreach (var (equeue, dataHint, userData) in pending)
            {
                _ = KernelEventQueueCompatExports.TriggerDisplayEvent(
                    equeue,
                    SceVideoOutInternalEventVblank,
                    OrbisKernelEventFilterVideoOut,
                    dataHint,
                    userData);
            }

            HostTiming.SleepUntil(next);
        }
    }

    // CPU submissions use the same per-port eligibility rules as queued GPU flips.
    private static bool PaceFlip(int handle, int flipMode)
    {
        long? readyAt = null;
        long? scheduled = null;
        while (true)
        {
            long target;
            lock (_stateGate)
            {
                if (!_ports.TryGetValue(handle, out var port)) return false;
                var now = Stopwatch.GetTimestamp();
                readyAt ??= now;
                var fpsInterval = VideoOutDisplayClock.FpsLimitInterval(HostVideoHost.EffectiveFpsLimit(port.RefreshRate));
                target = VideoOutDisplayClock.NextFlipTimestamp(port.OpenTimestamp, port.LastCpuFlipTimestamp,
                    now, port.RefreshRate, port.FlipRate, flipMode, port.OutputHeight, port.WindowTop, port.WindowBottom, readyAt.Value,
                    fpsInterval);
                if (_flipPacingDisabled || target <= now)
                {
                    port.LastCpuFlipTimestamp = VideoOutDisplayClock.FlipAnchor(now, scheduled, fpsInterval);
                    return true;
                }
            }
            scheduled = target;
            HostTiming.SleepUntil(target);
        }
    }

    private static int RegisterBufferRange(VideoOutPortState port, int startIndex, ReadOnlySpan<ulong> addresses, BufferAttribute attribute, int requestedGroupIndex = -1)
    {
        var groupIndex = RegisterBufferRangeLocked(port, startIndex, addresses, attribute, requestedGroupIndex);
        if (groupIndex < 0)
        {
            return groupIndex;
        }

        // Outside _stateGate: the presenter takes its own gate before asking VideoOut whether a
        // flip is pending, so starting it under _stateGate deadlocks a title that registers a
        // new buffer group (e.g. on a scene change) while frames are being presented.
        GuestGpu.Current.EnsureStarted(attribute.Width, attribute.Height);
        var guestFormat = MapPixelFormatToGuestTextureFormat(attribute.PixelFormat);
        if (guestFormat != 0)
        {
            foreach (var address in addresses)
            {
                GuestGpu.Current.RegisterKnownDisplayBuffer(address, guestFormat);
            }
        }

        return groupIndex;
    }

    private static int RegisterBufferRangeLocked(VideoOutPortState port, int startIndex, ReadOnlySpan<ulong> addresses, BufferAttribute attribute, int requestedGroupIndex)
    {
        lock (_stateGate)
        {
            var groupIndex = requestedGroupIndex >= 0 ? requestedGroupIndex : FindFreeGroupIndex(port);
            if (groupIndex < 0 || groupIndex >= MaxDisplayBufferGroups)
            {
                return OrbisVideoOutErrorInvalidValue;
            }

            if (port.Groups[groupIndex] is not null)
            {
                return OrbisVideoOutErrorResourceBusy;
            }

            for (var i = 0; i < addresses.Length; i++)
            {
                if (port.BufferSlots[startIndex + i].GroupIndex >= 0)
                {
                    return OrbisVideoOutErrorResourceBusy;
                }
            }

            port.Groups[groupIndex] = new VideoOutBufferGroup
            {
                Index = groupIndex,
                Attribute = attribute,
            };
            port.OutputWidth = attribute.Width;
            port.OutputHeight = attribute.Height;

            for (var i = 0; i < addresses.Length; i++)
            {
                var slot = port.BufferSlots[startIndex + i];
                slot.GroupIndex = groupIndex;
                slot.AddressLeft = addresses[i];
                slot.AddressRight = 0;
            }

            TraceVideoOut(
                $"videoout.register_buffers handle={port.Handle} group={groupIndex} start={startIndex} count={addresses.Length} " +
                $"addresses=[{string.Join(',', addresses.ToArray().Select(static address => $"0x{address:X16}"))}] " +
                $"fmt=0x{attribute.PixelFormat:X} tile={attribute.TilingMode} {attribute.Width}x{attribute.Height} pitch={attribute.PitchInPixel}");
            return groupIndex;
        }
    }

    private static int FindFreeGroupIndex(VideoOutPortState port)
    {
        for (var i = 0; i < port.Groups.Length; i++)
        {
            if (port.Groups[i] is null)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TryReadBufferAttribute(CpuContext ctx, ulong attributeAddress, bool attribute2, out BufferAttribute attribute)
    {
        attribute = default;
        if (!TryReadUInt32(ctx, attributeAddress + 0x04, out var tilingMode) ||
            !TryReadUInt32(ctx, attributeAddress + 0x0C, out var width) ||
            !TryReadUInt32(ctx, attributeAddress + 0x10, out var height))
        {
            return false;
        }

        if (attribute2)
        {
            if (!ctx.TryReadUInt64(attributeAddress + 0x18, out var option) ||
                !ctx.TryReadUInt64(attributeAddress + 0x20, out var pixelFormat))
            {
                return false;
            }

            attribute = new BufferAttribute(NormalizePixelFormat(pixelFormat), tilingMode, 0, width, height, width, option);
            return true;
        }

        if (!TryReadUInt32(ctx, attributeAddress + 0x00, out var pixelFormat32) ||
            !TryReadUInt32(ctx, attributeAddress + 0x08, out var aspectRatio) ||
            !TryReadUInt32(ctx, attributeAddress + 0x14, out var pitchInPixel) ||
            !TryReadUInt32(ctx, attributeAddress + 0x18, out var option32))
        {
            return false;
        }

        attribute = new BufferAttribute(NormalizePixelFormat(pixelFormat32), tilingMode, aspectRatio, width, height, pitchInPixel, option32);
        return true;
    }

    private static bool TryDumpFrame(ICpuMemory memory, VideoOutPortState port, int bufferIndex, int flipMode, long flipArg)
    {
        if (bufferIndex < 0)
        {
            return false;
        }

        VideoOutBufferSlot slot;
        VideoOutBufferGroup? group;
        lock (_stateGate)
        {
            slot = port.BufferSlots[bufferIndex];
            group = slot.GroupIndex >= 0 && slot.GroupIndex < port.Groups.Length
                ? port.Groups[slot.GroupIndex]
                : null;
        }

        if (group is null || slot.AddressLeft == 0)
        {
            return false;
        }

        var attribute = group.Attribute;
        if (attribute.Width == 0 || attribute.Height == 0 || attribute.Width > 8192 || attribute.Height > 8192)
        {
            return false;
        }

        var bytesPerPixel = GetBytesPerPixel(attribute.PixelFormat);
        if (bytesPerPixel == 0)
        {
            return DumpRawFrame(memory, port.Handle, slot.AddressLeft, attribute, bufferIndex, flipMode, flipArg, "unsupported-format");
        }

        var pitch = attribute.PitchInPixel == 0 ? attribute.Width : attribute.PitchInPixel;
        var rowBytes = checked((int)(pitch * bytesPerPixel));
        var visibleRowBytes = checked((int)(attribute.Width * bytesPerPixel));
        var frameBytes = checked((ulong)rowBytes * attribute.Height);
        if (frameBytes > 256UL * 1024UL * 1024UL)
        {
            return false;
        }

        lock (_frameDumpGate)
        {
            if (_frameDumpCount >= MaxFrameDumps)
            {
                return false;
            }
        }

        const ulong fnvOffsetBasis = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        var fingerprint = fnvOffsetBasis;
        var row = new byte[rowBytes];
        for (uint y = 0; y < attribute.Height; y++)
        {
            if (!memory.TryRead(slot.AddressLeft + ((ulong)y * (ulong)rowBytes), row))
            {
                return false;
            }

            foreach (var value in row.AsSpan(0, visibleRowBytes))
            {
                fingerprint = (fingerprint ^ value) * fnvPrime;
            }
        }

        var fingerprintKey = (port.Handle, bufferIndex, slot.AddressLeft);
        lock (_frameDumpGate)
        {
            if (_lastFrameFingerprints.TryGetValue(fingerprintKey, out var previousFingerprint) &&
                previousFingerprint == fingerprint)
            {
                return false;
            }

            if (_frameDumpCount >= MaxFrameDumps)
            {
                return false;
            }

            _lastFrameFingerprints[fingerprintKey] = fingerprint;
            _frameDumpCount++;
        }

        var rgb = new byte[checked((int)(attribute.Width * attribute.Height * 3))];
        var rgbOffset = 0;
        for (uint y = 0; y < attribute.Height; y++)
        {
            if (!memory.TryRead(slot.AddressLeft + ((ulong)y * (ulong)rowBytes), row))
            {
                return false;
            }

            ConvertRowToRgb(row.AsSpan(0, visibleRowBytes), rgb.AsSpan(rgbOffset, (int)attribute.Width * 3), attribute.PixelFormat);
            rgbOffset += (int)attribute.Width * 3;
        }

        var frameIndex = Interlocked.Increment(ref _nextFrameDumpIndex);
        var basePath = GetFrameDumpBasePath(frameIndex, port.Handle, bufferIndex);
        WriteBmp(basePath + ".bmp", attribute.Width, attribute.Height, rgb);
        WriteFrameMetadata(basePath + ".txt", slot.AddressLeft, attribute, bufferIndex, flipMode, flipArg, "bmp-linear-read", fingerprint);
        if (_traceVideoOut)
        {
            TraceVideoOut($"videoout.dump_frame path={basePath}.bmp addr=0x{slot.AddressLeft:X16} {attribute.Width}x{attribute.Height} fmt=0x{attribute.PixelFormat:X} fingerprint=0x{fingerprint:X16}");
        }
        return true;
    }

    private static bool DumpRawFrame(ICpuMemory memory, int handle, ulong address, BufferAttribute attribute, int bufferIndex, int flipMode, long flipArg, string reason)
    {
        var bytesPerPixel = Math.Max(GetBytesPerPixel(attribute.PixelFormat), 4u);
        var pitch = attribute.PitchInPixel == 0 ? attribute.Width : attribute.PitchInPixel;
        var byteCount = checked((ulong)pitch * attribute.Height * bytesPerPixel);
        if (byteCount == 0 || byteCount > 256UL * 1024UL * 1024UL)
        {
            return false;
        }

        var bytes = new byte[(int)byteCount];
        if (!memory.TryRead(address, bytes))
        {
            return false;
        }

        var fingerprint = ComputeFingerprint(bytes);
        var fingerprintKey = (handle, bufferIndex, address);
        lock (_frameDumpGate)
        {
            if ((_lastFrameFingerprints.TryGetValue(fingerprintKey, out var previousFingerprint) &&
                 previousFingerprint == fingerprint) ||
                _frameDumpCount >= MaxFrameDumps)
            {
                return false;
            }

            _lastFrameFingerprints[fingerprintKey] = fingerprint;
            _frameDumpCount++;
        }

        var frameIndex = Interlocked.Increment(ref _nextFrameDumpIndex);
        var basePath = GetFrameDumpBasePath(frameIndex, handle, bufferIndex);
        File.WriteAllBytes(basePath + ".raw", bytes);
        WriteFrameMetadata(basePath + ".txt", address, attribute, bufferIndex, flipMode, flipArg, reason, fingerprint);
        if (_traceVideoOut)
        {
            TraceVideoOut($"videoout.dump_frame path={basePath}.raw addr=0x{address:X16} bytes={byteCount} reason={reason} fingerprint=0x{fingerprint:X16}");
        }
        return true;
    }

    private static ulong ComputeFingerprint(ReadOnlySpan<byte> bytes)
    {
        const ulong fnvOffsetBasis = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        var fingerprint = fnvOffsetBasis;
        foreach (var value in bytes)
        {
            fingerprint = (fingerprint ^ value) * fnvPrime;
        }

        return fingerprint;
    }

    private static uint GetBytesPerPixel(ulong pixelFormat) =>
        pixelFormat is SceVideoOutPixelFormatA8R8G8B8Srgb or
            SceVideoOutPixelFormatA8B8G8R8Srgb or
            SceVideoOutPixelFormatA2R10G10B10 or
            SceVideoOutPixelFormatA2R10G10B10Srgb or
            SceVideoOutPixelFormatA2R10G10B10Bt2020Pq or
            SceVideoOutPixelFormat2R8G8B8A8Srgb or
            SceVideoOutPixelFormat2B8G8R8A8Srgb or
            SceVideoOutPixelFormat2R10G10B10A2 or
            SceVideoOutPixelFormat2B10G10R10A2 or
            SceVideoOutPixelFormat2R10G10B10A2Srgb or
            SceVideoOutPixelFormat2B10G10R10A2Srgb or
            SceVideoOutPixelFormat2R10G10B10A2Bt2100Pq or
            SceVideoOutPixelFormat2B10G10R10A2Bt2100Pq
            ? 4u
            : 0u;

    internal static bool IsPacked10BitPixelFormat(ulong pixelFormat) =>
        IsPacked10BitPixelFormatNormalized(NormalizePixelFormat(pixelFormat));

    internal static bool IsHdrPixelFormat(ulong pixelFormat) =>
        NormalizePixelFormat(pixelFormat) is
            SceVideoOutPixelFormatA2R10G10B10Bt2020Pq or
            SceVideoOutPixelFormat2R10G10B10A2Bt2100Pq or
            SceVideoOutPixelFormat2B10G10R10A2Bt2100Pq;

    private static bool IsPacked10BitPixelFormatNormalized(ulong pixelFormat) =>
        pixelFormat is
            SceVideoOutPixelFormatA2R10G10B10 or
            SceVideoOutPixelFormatA2R10G10B10Srgb or
            SceVideoOutPixelFormatA2R10G10B10Bt2020Pq or
            SceVideoOutPixelFormat2R10G10B10A2 or
            SceVideoOutPixelFormat2B10G10R10A2 or
            SceVideoOutPixelFormat2R10G10B10A2Srgb or
            SceVideoOutPixelFormat2B10G10R10A2Srgb or
            SceVideoOutPixelFormat2R10G10B10A2Bt2100Pq or
            SceVideoOutPixelFormat2B10G10R10A2Bt2100Pq;

    // Maps the PS5 VideoOut pixel format space to the AGC "guest texture format" tags
    // the backend keys its guest-image registry on (see the presenter's
    // GetGuestTextureFormat: format=10 => 56 for 8-bit RGBA variants, format=9 => 9 for 10-bit).
    // Unknown formats default to 56 (8-bit RGBA) with a logged warning so games
    // display something rather than silently failing the flip pipeline.
    private static uint MapPixelFormatToGuestTextureFormat(ulong pixelFormat)
    {
        var normalized = NormalizePixelFormat(pixelFormat);
        var result = normalized switch
        {
            SceVideoOutPixelFormatA8R8G8B8Srgb or
            SceVideoOutPixelFormatA8B8G8R8Srgb or
            SceVideoOutPixelFormat2R8G8B8A8Srgb or
            SceVideoOutPixelFormat2B8G8R8A8Srgb => 56u,
            SceVideoOutPixelFormatA2R10G10B10 or
            SceVideoOutPixelFormatA2R10G10B10Srgb or
            SceVideoOutPixelFormatA2R10G10B10Bt2020Pq or
            SceVideoOutPixelFormat2R10G10B10A2 or
            SceVideoOutPixelFormat2B10G10R10A2 or
            SceVideoOutPixelFormat2R10G10B10A2Srgb or
            SceVideoOutPixelFormat2B10G10R10A2Srgb or
            SceVideoOutPixelFormat2R10G10B10A2Bt2100Pq or
            SceVideoOutPixelFormat2B10G10R10A2Bt2100Pq => 9u,
            _ => 0u,
        };

        if (result == 0u)
        {
            Console.Error.WriteLine(
                $"[LOADER][WARN] vk: unknown pixel format 0x{pixelFormat:X16} (normalized=0x{normalized:X16}) " +
                $"— falling back to format 56 (8-bit RGBA). Report this format to the project.");
            result = 56u;
        }

        return result;
    }

    internal static bool TryPackRgba8Pixel(
        ulong pixelFormat,
        byte red,
        byte green,
        byte blue,
        byte alpha,
        out uint packed)
    {
        pixelFormat = NormalizePixelFormat(pixelFormat);
        if (!IsPacked10BitPixelFormatNormalized(pixelFormat))
        {
            packed = 0;
            return false;
        }

        packed = PackRgba8PixelNormalized(pixelFormat, red, green, blue, alpha);
        return true;
    }

    private static uint PackRgba8PixelNormalized(
        ulong pixelFormat,
        byte red,
        byte green,
        byte blue,
        byte alpha)
    {
        var red10 = ExpandUnorm8To10(red);
        var green10 = ExpandUnorm8To10(green);
        var blue10 = ExpandUnorm8To10(blue);
        var alpha2 = ((uint)alpha * 3u + 127u) / 255u;
        return HasRedInLeastSignificantBits(pixelFormat)
            ? red10 | (green10 << 10) | (blue10 << 20) | (alpha2 << 30)
            : blue10 | (green10 << 10) | (red10 << 20) | (alpha2 << 30);
    }

    internal static bool TryConvertPacked10ToRgba8(
        uint packed,
        ulong pixelFormat,
        Span<byte> rgba)
    {
        pixelFormat = NormalizePixelFormat(pixelFormat);
        if (rgba.Length < 4 || !IsPacked10BitPixelFormatNormalized(pixelFormat))
        {
            return false;
        }

        ConvertPacked10ToRgba8Normalized(packed, pixelFormat, rgba);
        return true;
    }

    private static void ConvertPacked10ToRgba8Normalized(
        uint packed,
        ulong pixelFormat,
        Span<byte> rgba)
    {
        var least = packed & 0x3FFu;
        var green = (packed >> 10) & 0x3FFu;
        var most = (packed >> 20) & 0x3FFu;
        var redIsLeast = HasRedInLeastSignificantBits(pixelFormat);
        var red = redIsLeast ? least : most;
        var blue = redIsLeast ? most : least;
        rgba[0] = ReduceUnorm10To8(red);
        rgba[1] = ReduceUnorm10To8(green);
        rgba[2] = ReduceUnorm10To8(blue);
        rgba[3] = (byte)((((packed >> 30) & 0x3u) * 255u + 1u) / 3u);
    }

    private static bool HasRedInLeastSignificantBits(ulong pixelFormat) =>
        pixelFormat is
            SceVideoOutPixelFormat2R10G10B10A2 or
            SceVideoOutPixelFormat2R10G10B10A2Srgb or
            SceVideoOutPixelFormat2R10G10B10A2Bt2100Pq;

    private static uint ExpandUnorm8To10(byte value) =>
        ((uint)value * 1023u + 127u) / 255u;

    // Preserve both UNORM endpoints and round to nearest. A plain >> 2 is a
    // biased truncation because the 10-bit maximum is 1023, not 1020.
    private static byte ReduceUnorm10To8(uint value) =>
        (byte)((value * 255u + 511u) / 1023u);

    private static ulong NormalizePixelFormat(ulong pixelFormat)
    {
        if (GetBytesPerPixel(pixelFormat) != 0)
        {
            return pixelFormat;
        }

        var low = (uint)(pixelFormat & 0xFFFF_FFFFUL);
        if (GetBytesPerPixel(low) != 0)
        {
            return low;
        }

        var high = (uint)(pixelFormat >> 32);
        if (GetBytesPerPixel(high) != 0)
        {
            return high;
        }

        var packed = high | (low >> 16);
        return GetBytesPerPixel(packed) != 0 ? packed : pixelFormat;
    }

    private static void ConvertRowToRgb(ReadOnlySpan<byte> source, Span<byte> destination, ulong pixelFormat)
    {
        pixelFormat = NormalizePixelFormat(pixelFormat);
        var dst = 0;
        Span<byte> rgba = stackalloc byte[4];
        var packed10 = IsPacked10BitPixelFormatNormalized(pixelFormat);
        for (var src = 0; src + 3 < source.Length; src += 4)
        {
            if (packed10)
            {
                var packed = BinaryPrimitives.ReadUInt32LittleEndian(source[src..(src + 4)]);
                ConvertPacked10ToRgba8Normalized(packed, pixelFormat, rgba);
                destination[dst++] = rgba[0];
                destination[dst++] = rgba[1];
                destination[dst++] = rgba[2];
            }
            else if (pixelFormat is
                     SceVideoOutPixelFormatA8B8G8R8Srgb or
                     SceVideoOutPixelFormat2R8G8B8A8Srgb)
            {
                destination[dst++] = source[src + 0];
                destination[dst++] = source[src + 1];
                destination[dst++] = source[src + 2];
            }
            else
            {
                destination[dst++] = source[src + 2];
                destination[dst++] = source[src + 1];
                destination[dst++] = source[src + 0];
            }
        }
    }

    [Conditional("DEBUG")]
    private static void RunPixelFormatSelfChecks()
    {
        Span<byte> rgba = stackalloc byte[4];
        Debug.Assert(TryPackRgba8Pixel(
            SceVideoOutPixelFormat2R10G10B10A2Srgb,
            255, 0, 0, 255,
            out var rFirst));
        Debug.Assert(rFirst == 0xC00003FFu);
        Debug.Assert(TryConvertPacked10ToRgba8(
            rFirst,
            SceVideoOutPixelFormat2R10G10B10A2Srgb,
            rgba));
        Debug.Assert(rgba.SequenceEqual(new byte[] { 255, 0, 0, 255 }));

        Debug.Assert(TryPackRgba8Pixel(
            SceVideoOutPixelFormat2B10G10R10A2Srgb,
            255, 0, 0, 255,
            out var bFirst));
        Debug.Assert(bFirst == 0xFFF00000u);
        Debug.Assert(TryConvertPacked10ToRgba8(
            bFirst,
            SceVideoOutPixelFormat2B10G10R10A2Srgb,
            rgba));
        Debug.Assert(rgba.SequenceEqual(new byte[] { 255, 0, 0, 255 }));
        Debug.Assert(ReduceUnorm10To8(0) == 0);
        Debug.Assert(ReduceUnorm10To8(512) == 128);
        Debug.Assert(ReduceUnorm10To8(1023) == 255);
    }

    private static string GetFrameDumpBasePath(long frameIndex, int handle, int bufferIndex)
    {
        var directory = GetLogsDirectory();
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"videoout_frame_{frameIndex:D4}_h{handle}_b{bufferIndex}");
    }

    private static string GetLogsDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "SharpEmu.slnx")))
            {
                return Path.Combine(current.FullName, "logs");
            }

            current = current.Parent;
        }

        return Path.Combine(SharpEmuPaths.DataRoot, "user", "logs");
    }

    private static void WriteBmp(string path, uint width, uint height, byte[] rgb)
    {
        var rowStride = checked((int)(((width * 3u) + 3u) & ~3u));
        var pixelBytes = checked(rowStride * (int)height);
        var fileSize = 54 + pixelBytes;
        using var stream = File.Create(path);
        Span<byte> header = stackalloc byte[54];
        header[0] = (byte)'B';
        header[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x02..], (uint)fileSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x0A..], 54);
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x0E..], 40);
        BinaryPrimitives.WriteInt32LittleEndian(header[0x12..], (int)width);
        BinaryPrimitives.WriteInt32LittleEndian(header[0x16..], -(int)height);
        BinaryPrimitives.WriteUInt16LittleEndian(header[0x1A..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[0x1C..], 24);
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x22..], (uint)pixelBytes);
        stream.Write(header);

        var row = new byte[rowStride];
        var sourceStride = (int)width * 3;
        var heightInt = (int)height;
        var widthInt = (int)width;
        for (var y = 0; y < heightInt; y++)
        {
            row.AsSpan().Clear();
            var src = rgb.AsSpan(y * sourceStride, sourceStride);
            for (var x = 0; x < widthInt; x++)
            {
                row[(x * 3) + 0] = src[(x * 3) + 2];
                row[(x * 3) + 1] = src[(x * 3) + 1];
                row[(x * 3) + 2] = src[(x * 3) + 0];
            }

            stream.Write(row);
        }
    }

    private static void WriteFrameMetadata(
        string path,
        ulong address,
        BufferAttribute attribute,
        int bufferIndex,
        int flipMode,
        long flipArg,
        string kind,
        ulong fingerprint)
    {
        File.WriteAllText(
            path,
            $"kind={kind}\naddress=0x{address:X16}\nbuffer_index={bufferIndex}\nflip_mode={flipMode}\nflip_arg={flipArg}\nfingerprint=0x{fingerprint:X16}\npixel_format=0x{attribute.PixelFormat:X}\ntiling_mode={attribute.TilingMode}\nwidth={attribute.Width}\nheight={attribute.Height}\npitch_in_pixel={attribute.PitchInPixel}\noption=0x{attribute.Option:X}\n");
    }

    private static bool IsValidBufferRange(int startIndex, int bufferNum)
    {
        return startIndex >= 0 &&
               startIndex < MaxDisplayBuffers &&
               bufferNum >= 1 &&
               bufferNum <= MaxDisplayBuffers &&
               startIndex + bufferNum <= MaxDisplayBuffers;
    }

    private static bool TryGetPort(int handle, [NotNullWhen(true)] out VideoOutPortState? port)
    {
        lock (_stateGate)
        {
            return _ports.TryGetValue(handle, out port);
        }
    }

    private static VideoOutBufferSlot[] CreateBufferSlots()
    {
        var slots = new VideoOutBufferSlot[MaxDisplayBuffers];
        for (var i = 0; i < slots.Length; i++)
        {
            slots[i] = new VideoOutBufferSlot();
        }

        return slots;
    }

    private static bool TryReadStackUInt32(CpuContext ctx, int stackIndex, out uint value)
    {
        var address = ctx[CpuRegister.Rsp] + 0x08 + ((ulong)stackIndex * 0x08);
        Span<byte> buffer = stackalloc byte[sizeof(uint)];
        if (!ctx.Memory.TryRead(address, buffer))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        return true;
    }

    private static bool TryReadUInt32(CpuContext ctx, ulong address, out uint value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(uint)];
        if (!ctx.Memory.TryRead(address, buffer))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        return true;
    }

    private static bool TryReadInt16(CpuContext ctx, ulong address, out short value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(short)];
        if (!ctx.Memory.TryRead(address, buffer))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadInt16LittleEndian(buffer);
        return true;
    }

    private static readonly bool _traceVideoOut = string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_LOG_VIDEOOUT"),
        "1",
        StringComparison.Ordinal);
    private static readonly bool _dumpVideoOut = string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_DUMP_VIDEOOUT"),
        "1",
        StringComparison.Ordinal);

    private static void TraceVideoOut(string message)
    {
        if (!_traceVideoOut)
        {
            return;
        }

        Console.Error.WriteLine($"[LOADER][TRACE] {message}");
    }
}
