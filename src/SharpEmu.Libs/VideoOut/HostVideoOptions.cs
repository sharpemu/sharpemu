// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

public enum HostWindowMode
{
    Windowed,
    Borderless,
    ExclusiveFullscreen,
}

public enum HostScalingMode
{
    Fit,
    Cover,
    Stretch,
    Integer,
}

public enum HostHdrMode
{
    Auto,
    On,
    Off,
}

public enum PerformanceOverlayCorner
{
    TopLeft,
    TopRight,
    BottomRight,
    BottomLeft,
}

public enum PerformanceOverlayMode
{
    Full,
    Minimal,
    TitleBar,
}

public sealed record HostVideoOptions
{
    public static HostVideoOptions Default { get; } = new();

    public HostWindowMode WindowMode { get; init; } = HostWindowMode.Windowed;

    public HostScalingMode ScalingMode { get; init; } = HostScalingMode.Fit;

    public int Width { get; init; } = 1920;

    public int Height { get; init; } = 1080;

    public int DisplayIndex { get; init; }

    public int RefreshRate { get; init; }

    public bool VSync { get; init; } = true;

    // Highest rate at which the guest may flip, in frames per second; 0 is no limit of its own.
    public int FpsLimit { get; init; }

    public HostHdrMode HdrMode { get; init; } = HostHdrMode.Auto;

    public bool OverlayEnabled { get; init; } = true;
    public PerformanceOverlayCorner OverlayCorner { get; init; } = PerformanceOverlayCorner.TopRight;
    public PerformanceOverlayMode OverlayMode { get; init; } = PerformanceOverlayMode.TitleBar;

    // The rate the guest is held to. A chosen limit is used as it is, even above the screen's rate: the
    // presenter shows the latest frame at every refresh, so extra frames only lower the latency. With no
    // limit chosen, VSync holds the guest to the screen's refresh rate and no VSync leaves it free. VSync
    // never holds the guest below its own refresh rate: a game that steps once per vblank of a 120 Hz
    // output would otherwise run at half speed on a 60 Hz screen. 0 means the guest is not held.
    internal int EffectiveFpsLimit(int displayRefreshRate, uint guestRefreshRate) =>
        FpsLimit > 0 ? FpsLimit
        : VSync && displayRefreshRate > 0 ? Math.Max(displayRefreshRate, (int)Math.Min(guestRefreshRate, 1000u)) : 0;

    internal bool CanUseHdr(bool displayHdrEnabled, bool surfaceSupportsHdr) =>
        surfaceSupportsHdr && (HdrMode == HostHdrMode.On || HdrMode == HostHdrMode.Auto && displayHdrEnabled);

    public HostVideoOptions Normalize() => this with
    {
        Width = Math.Clamp(Width, 640, 16384),
        Height = Math.Clamp(Height, 360, 16384),
        DisplayIndex = Math.Max(0, DisplayIndex),
        RefreshRate = Math.Clamp(RefreshRate, 0, 1000),
        FpsLimit = Math.Clamp(FpsLimit, 0, 1000),
        HdrMode = Enum.IsDefined(HdrMode) ? HdrMode : HostHdrMode.Auto,
        OverlayCorner = Enum.IsDefined(OverlayCorner) ? OverlayCorner : PerformanceOverlayCorner.TopRight,
        OverlayMode = Enum.IsDefined(OverlayMode) ? OverlayMode : PerformanceOverlayMode.TitleBar,
    };
}

public static class HostVideoHost
{
    private static HostVideoOptions _currentOptions = HostVideoOptions.Default;
    private static bool _videoConfigured;
    private static int _displayRefreshRate;

    public static HostVideoOptions CurrentOptions => Volatile.Read(ref _currentOptions);

    internal static int EffectiveFpsLimit(uint guestRefreshRate) =>
        CurrentOptions.EffectiveFpsLimit(DisplayRefreshRate, guestRefreshRate);

    internal static int DisplayRefreshRate => Volatile.Read(ref _displayRefreshRate);

    internal static void PublishDisplayRefreshRate(int refreshRate)
    {
        if (Interlocked.Exchange(ref _displayRefreshRate, refreshRate) != refreshRate)
        {
            Console.Error.WriteLine($"[LOADER][INFO] Host display refresh rate: {refreshRate} Hz.");
        }
    }

    internal static bool IsVideoConfigured => Volatile.Read(ref _videoConfigured);

    internal static (int Width, int Height)? QueryDisplaySize()
    {
        var options = CurrentOptions;
        if (options.WindowMode == HostWindowMode.ExclusiveFullscreen)
        {
            return (options.Width, options.Height);
        }

        var displays = HostDisplayCatalog.Query();
        return displays[Math.Clamp(options.DisplayIndex, 0, displays.Count - 1)].DesktopMode is { } mode
            ? (mode.Width, mode.Height)
            : null;
    }

    public static void ConfigureSplashFont(Stream font) => ShaderCacheProgressOverlay.SetFont(font);

    internal static bool IsHdrOutputSupported =>
        Volatile.Read(ref _videoConfigured) && CurrentOptions.HdrMode != HostHdrMode.Off &&
        VulkanVideoPresenter.QueryHdrOutputSupport();

    public static bool TryConfigureVideo(HostVideoOptions options)
    {
        var normalized = options.Normalize();
        Volatile.Write(ref _currentOptions, normalized);
        var configured = VulkanVideoPresenter.TryConfigureVideo(normalized);
        if (configured)
            Volatile.Write(ref _videoConfigured, true);
        return configured;
    }
}
