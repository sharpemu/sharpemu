// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Kernel;

namespace SharpEmu.Libs.VideoOut.Upscaling;

public enum SuperResolutionUpscaler
{
    Auto,
    Dlss,
    Basic,
    Fsr,
    Xess,
}

public enum SuperResolutionBackend
{
    Dlss,
    Fsr,
    Basic,
    Xess,
}

public static class SuperResolutionSettings
{
    public const string UpscalerVariable = "SHARPEMU_PSSR_UPSCALER";
    public const string QualityVariable = "SHARPEMU_PSSR_QUALITY";

    public static SuperResolutionUpscaler Requested => Parse(Environment.GetEnvironmentVariable(UpscalerVariable));

    public static SuperResolutionUpscaler Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "dlss" => SuperResolutionUpscaler.Dlss,
        "fsr" => SuperResolutionUpscaler.Fsr,
        "xess" => SuperResolutionUpscaler.Xess,
        "basic" or "off" => SuperResolutionUpscaler.Basic,
        _ => SuperResolutionUpscaler.Auto,
    };

    public static SuperResolutionBackend Choose(SuperResolutionUpscaler requested, SharpEmu.Logging.HostGpuVendor vendor) => requested switch
    {
        SuperResolutionUpscaler.Dlss => SuperResolutionBackend.Dlss,
        SuperResolutionUpscaler.Fsr => SuperResolutionBackend.Fsr,
        SuperResolutionUpscaler.Xess => SuperResolutionBackend.Xess,
        SuperResolutionUpscaler.Basic => SuperResolutionBackend.Basic,
        _ => vendor is SharpEmu.Logging.HostGpuVendor.Amd or SharpEmu.Logging.HostGpuVendor.Intel
            ? SuperResolutionBackend.Fsr
            : SuperResolutionBackend.Dlss,
    };

    public static SuperResolutionBackend Backend => Choose(Requested, SharpEmu.Logging.HostSystemInfo.GpuVendor);

    public static bool WantsDlss => Backend == SuperResolutionBackend.Dlss;

    public static bool WantsFsr => Backend == SuperResolutionBackend.Fsr;

    public static SuperResolutionQuality? ParseQuality(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "quality" => SuperResolutionQuality.Quality,
        "dlaa" => SuperResolutionQuality.Dlaa,
        _ => null,
    };

    public static SuperResolutionQuality? Quality { get; private set; }

    public static SuperResolutionPlan? Plan { get; private set; }

    public static bool Enabled => ConsoleHardware.IsPro || Quality is not null;

    internal static void SelectQuality(Func<bool> gameSupportsUpscaling)
    {
        Quality = null;
        Plan = null;
        var value = Environment.GetEnvironmentVariable(QualityVariable);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (ParseQuality(value) is not { } quality)
        {
            Console.Error.WriteLine(
                $"[PSSR][WARN] {QualityVariable}={value.Trim()} is unknown; use quality or dlaa.");
            return;
        }

        if (ConsoleHardware.IsPro)
        {
            Console.Error.WriteLine($"[PSSR][INFO] {QualityVariable} applies to the PS5 console model; in PS5 Pro mode the game sets its resolution.");
            return;
        }

        if (!gameSupportsUpscaling())
        {
            return;
        }

        var (missing, directory) = Backend switch
        {
            SuperResolutionBackend.Dlss => (DlssRuntimeFiles.Missing(DlssRuntimeFiles.DefaultDirectory).Select(file => file.Name).ToArray(),
                DlssRuntimeFiles.DefaultDirectory),
            SuperResolutionBackend.Fsr => (FsrRuntimeFiles.Missing(FsrRuntimeFiles.DefaultDirectory), FsrRuntimeFiles.DefaultDirectory),
            SuperResolutionBackend.Xess => (XessRuntimeFiles.Missing(XessRuntimeFiles.DefaultDirectory), XessRuntimeFiles.DefaultDirectory),
            _ => ((IReadOnlyList<string>)[], string.Empty),
        };
        if (Backend == SuperResolutionBackend.Basic || missing.Count != 0)
        {
            Console.Error.WriteLine($"[PSSR][WARN] {QualityVariable} is ignored: " + (missing.Count == 0
                ? "it needs DLSS, FSR or XeSS."
                : $"{Backend} needs {string.Join(", ", missing)} in {directory}."));
            return;
        }

        Quality = quality;
    }

    public static SuperResolutionPlan CreatePlan(SuperResolutionQuality quality, uint gameWidth, uint gameHeight)
    {
        var (displayWidth, displayHeight) = HostVideoHost.QueryDisplaySize() ?? ((int)gameWidth, (int)gameHeight);
        var plan = SuperResolutionPlan.Create(quality, (uint)displayWidth, (uint)displayHeight, gameWidth, gameHeight);
        Plan = plan;
        Console.Error.WriteLine(
            $"[PSSR][INFO] {Backend} {quality} for a {displayWidth}x{displayHeight} display: the game renders " +
            $"{plan.RenderWidth}x{plan.RenderHeight}, the upscaler outputs {plan.OutputWidth}x{plan.OutputHeight}.");
        return plan;
    }
}

public static class SuperResolutionStartup
{
    public static void Begin()
    {
        if (!SuperResolutionSettings.Enabled)
        {
            return;
        }

        var gpu = SharpEmu.Logging.HostSystemInfo.GpuName;
        switch (SuperResolutionSettings.Backend)
        {
            case SuperResolutionBackend.Dlss:
                Console.Error.WriteLine($"[PSSR][INFO] PSSR upscaler: DLSS ({SuperResolutionSettings.Requested}, GPU: {gpu}).");
                Streamline.StreamlineRuntime.BeginStart(DlssRuntimeFiles.DefaultDirectory);
                break;
            case SuperResolutionBackend.Fsr:
                Console.Error.WriteLine($"[PSSR][INFO] PSSR upscaler: FSR ({SuperResolutionSettings.Requested}, GPU: {gpu}).");
                break;
            case SuperResolutionBackend.Xess:
                Console.Error.WriteLine($"[PSSR][INFO] PSSR upscaler: XeSS ({SuperResolutionSettings.Requested}, GPU: {gpu}).");
                break;
            default:
                Console.Error.WriteLine("[PSSR][INFO] PSSR upscaler: basic (set in the upscaling settings).");
                break;
        }
    }
}

public static class UpscalerFolders
{
    public const string Root = "upscalers";

    public static string For(string executableDirectory, string backend) => Path.Combine(executableDirectory, Root, backend);
}

public readonly record struct DlssRuntimeFile(string Name, string Source, string Url);

public static class DlssRuntimeFiles
{
    public const string StreamlineVersion = "2.14.16";
    public const string StreamlineReleasesUrl = "https://github.com/NVIDIA-RTX/Streamline/releases/tag/v" + StreamlineVersion;
    public const string Interposer = "sl.interposer.dll";
    public const string FolderName = "streamline";

    public static IReadOnlyList<DlssRuntimeFile> Required { get; } =
    [
        new(Interposer, "Streamline SDK (bin/x64)", StreamlineReleasesUrl),
        new("sl.common.dll", "Streamline SDK (bin/x64)", StreamlineReleasesUrl),
        new("sl.dlss.dll", "Streamline SDK (bin/x64)", StreamlineReleasesUrl),
        new("nvngx_dlss.dll", "Streamline SDK (bin/x64)", StreamlineReleasesUrl),
    ];

    public static string DirectoryFor(string executableDirectory) => UpscalerFolders.For(executableDirectory, FolderName);

    public static string DefaultDirectory => DirectoryFor(AppContext.BaseDirectory);

    public static IReadOnlyList<DlssRuntimeFile> Missing(string directory) =>
        Required.Where(file => !File.Exists(Path.Combine(directory, file.Name))).ToArray();
}

public static class FsrRuntimeFiles
{
    public const string SdkVersion = "2.4.0";
    public const string SdkReleaseUrl = "https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/releases/tag/v" + SdkVersion;
    public const string Loader = "amd_fidelityfx_loader_vk.dll";
    public const string Upscaler = "amd_fidelityfx_upscaler_vk.dll";

    public static IReadOnlyList<string> Required { get; } = [Loader, Upscaler];

    public static string DirectoryFor(string executableDirectory) => UpscalerFolders.For(executableDirectory, "fsr");

    public static string DefaultDirectory => DirectoryFor(AppContext.BaseDirectory);

    public static IReadOnlyList<string> Missing(string directory) =>
        Required.Where(file => !File.Exists(Path.Combine(directory, file))).ToArray();
}

public static class XessRuntimeFiles
{
    public const string SdkVersion = "3.0.2";
    public const string SdkReleaseUrl = "https://github.com/intel/xess/releases/tag/v" + SdkVersion;
    public const string Library = "libxess.dll";

    public static IReadOnlyList<string> Required { get; } = [Library];

    public static string DirectoryFor(string executableDirectory) => UpscalerFolders.For(executableDirectory, "xess");
    public static string DefaultDirectory => DirectoryFor(AppContext.BaseDirectory);
    public static IReadOnlyList<string> Missing(string directory) =>
        Required.Where(file => !File.Exists(Path.Combine(directory, file))).ToArray();
}
