// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.Libs.VideoOut.Upscaling;

namespace SharpEmu.GUI;

public partial class MainWindow
{
    private readonly LocalizedChoice[] _consoleModelChoices =
    [
        LocalizedChoice.FromKey("PS5", "Options.Console.Model.Ps5"),
        LocalizedChoice.FromKey("PS5Pro", "Options.Console.Model.Ps5Pro"),
    ];

    private readonly LocalizedChoice[] _pssrUpscalerChoices =
    [
        LocalizedChoice.FromKey("Auto", "Options.Pssr.Upscaler.Auto"),
        LocalizedChoice.FromKey("Dlss", "Options.Pssr.Upscaler.Dlss"),
        LocalizedChoice.FromKey("Fsr", "Options.Pssr.Upscaler.Fsr"),
        LocalizedChoice.FromKey("Xess", "Options.Pssr.Group.Xess"),
        LocalizedChoice.FromKey("Basic", "Options.Pssr.Upscaler.Basic"),
    ];

    private readonly LocalizedChoice[] _pssrQualityChoices =
    [
        LocalizedChoice.FromKey("Off", "Common.Off"),
        LocalizedChoice.FromKey("Quality", "Options.Pssr.Quality.Quality"),
        LocalizedChoice.FromKey("Dlaa", "Options.Pssr.Quality.Dlaa"),
    ];

    private void InitializePssrControls()
    {
        ConsoleModelBox.ItemsSource = _consoleModelChoices;
        PssrUpscalerBox.ItemsSource = _pssrUpscalerChoices;
        PssrQualityBox.ItemsSource = _pssrQualityChoices;
        ConsoleModelBox.SelectionChanged += (_, _) =>
        {
            _settings.ConsoleModel = SelectedComboText(ConsoleModelBox, "PS5");
            UpdatePssrQualityNotice();
            ScheduleSettingsSave();
        };
        PssrUpscalerBox.SelectionChanged += (_, _) =>
        {
            _settings.PssrUpscaler = SelectedComboText(PssrUpscalerBox, "Auto");
            UpdatePssrAutoChoice();
            UpdatePssrQualityNotice();
            ScheduleSettingsSave();
        };
        PssrQualityBox.SelectionChanged += (_, _) =>
        {
            _settings.PssrQuality = SelectedComboText(PssrQualityBox, "Off");
            UpdatePssrQualityNotice();
            ScheduleSettingsSave();
        };
        DlssInstallButton.Click += async (_, _) => await InstallUpscalerAsync(SuperResolutionBackend.Dlss);
        StreamlineDownloadButton.Click += (_, _) => OpenWebPage(DlssRuntimeFiles.StreamlineReleasesUrl);
        DlssFolderButton.Click += (_, _) => OpenFolder(DlssDirectory());
        DlssRefreshButton.Click += (_, _) =>
        {
            _dlssFilesCheckedAt = DateTime.Now;
            UpdateDlssFilesStatus();
        };
        FsrInstallButton.Click += async (_, _) => await InstallUpscalerAsync(SuperResolutionBackend.Fsr);
        FsrDownloadButton.Click += (_, _) => OpenWebPage(FsrRuntimeFiles.SdkReleaseUrl);
        FsrFolderButton.Click += (_, _) => OpenFolder(FsrDirectory());
        FsrRefreshButton.Click += (_, _) =>
        {
            _fsrFilesCheckedAt = DateTime.Now;
            UpdateFsrFilesStatus();
        };
        XessInstallButton.Click += async (_, _) => await InstallUpscalerAsync(SuperResolutionBackend.Xess);
        XessDownloadButton.Click += (_, _) => OpenWebPage(XessRuntimeFiles.SdkReleaseUrl);
        XessFolderButton.Click += (_, _) => OpenFolder(XessDirectory());
        XessRefreshButton.Click += (_, _) =>
        {
            _xessFilesCheckedAt = DateTime.Now;
            UpdateXessFilesStatus();
        };
        DlssInstallButton.IsVisible = FsrInstallButton.IsVisible = XessInstallButton.IsVisible = UpscalerInstaller.IsSupported;
        UpdateUpscalerInstallButtons();
    }

    private DateTime? _dlssFilesCheckedAt;
    private DateTime? _fsrFilesCheckedAt;
    private DateTime? _xessFilesCheckedAt;

    private void ApplyPssrSettingsToControls()
    {
        ConsoleModelBox.SelectedIndex = ChoiceIndex(_settings.ConsoleModel, _consoleModelChoices.Select(choice => choice.Value).ToArray());
        PssrUpscalerBox.SelectedIndex = ChoiceIndex(_settings.PssrUpscaler, _pssrUpscalerChoices.Select(choice => choice.Value).ToArray());
        PssrQualityBox.SelectedIndex = ChoiceIndex(_settings.PssrQuality, _pssrQualityChoices.Select(choice => choice.Value).ToArray());
        UpdateDlssFilesStatus();
        UpdateFsrFilesStatus();
        UpdateXessFilesStatus();
    }

    private void RefreshPssrChoices()
    {
        RefreshChoices(_consoleModelChoices);
        RefreshChoices(_pssrUpscalerChoices);
        RefreshChoices(_pssrQualityChoices);
        UpdateDlssFilesStatus();
        UpdateFsrFilesStatus();
        UpdateXessFilesStatus();
    }

    private void UpdatePssrAutoChoice()
    {
        var localization = Localization.Instance;
        var gpu = SharpEmu.Logging.HostSystemInfo.GpuName;
        var vendor = SharpEmu.Logging.HostSystemInfo.GpuVendor;
        var backend = SuperResolutionSettings.Choose(SuperResolutionUpscaler.Auto, vendor);
        PssrAutoChoiceRow.Description = vendor == SharpEmu.Logging.HostGpuVendor.Unknown
            ? localization.Get("Options.Pssr.AutoChoice.Unknown")
            : localization.Format(backend == SuperResolutionBackend.Dlss ? "Options.Pssr.AutoChoice.Dlss" : "Options.Pssr.AutoChoice.Fsr", gpu);
        var nvidiaMissing = vendor is SharpEmu.Logging.HostGpuVendor.Amd or SharpEmu.Logging.HostGpuVendor.Intel;
        DlssVendorNotice.IsVisible = nvidiaMissing;
        if (nvidiaMissing)
        {
            DlssVendorNotice.Text = localization.Format("Options.Pssr.Dlss.NvidiaOnly", gpu);
        }
    }

    private void UpdatePssrQualityNotice()
    {
        var localization = Localization.Instance;
        var pro = _settings.ConsoleModel == "PS5Pro";
        PssrQualityBox.IsEnabled = !pro;
        var backend = SuperResolutionSettings.Choose(
            SuperResolutionSettings.Parse(_settings.PssrUpscaler), SharpEmu.Logging.HostSystemInfo.GpuVendor);
        var filesFound = backend switch
        {
            SuperResolutionBackend.Dlss => DlssRuntimeFiles.Missing(DlssDirectory()).Count == 0,
            SuperResolutionBackend.Fsr => FsrRuntimeFiles.Missing(FsrDirectory()).Count == 0,
            SuperResolutionBackend.Xess => XessRuntimeFiles.Missing(XessDirectory()).Count == 0,
            _ => true,
        };
        var notice = pro ? localization.Get("Options.Pssr.Quality.ProNotice")
            : _settings.PssrQuality == "Off" ? null
            : backend == SuperResolutionBackend.Basic ? localization.Get("Options.Pssr.Quality.NeedsUpscaler")
            : filesFound ? null
            : localization.Format("Options.Pssr.Quality.FilesMissing", backend switch
            {
                SuperResolutionBackend.Dlss => "DLSS", SuperResolutionBackend.Fsr => "FSR", _ => "XeSS",
            });
        PssrQualityNotice.Text = notice;
        PssrQualityNotice.IsVisible = notice is not null;
    }

    private string UpscalerExecutableDirectory() =>
        _emulatorExePath is { } executable && Path.GetDirectoryName(executable) is { Length: > 0 } directory
            ? directory
            : AppContext.BaseDirectory;

    private string DlssDirectory() => DlssRuntimeFiles.DirectoryFor(UpscalerExecutableDirectory());

    private string FsrDirectory() => FsrRuntimeFiles.DirectoryFor(UpscalerExecutableDirectory());

    private string XessDirectory() => XessRuntimeFiles.DirectoryFor(UpscalerExecutableDirectory());

    private void UpdateUpscalerInstallButtons()
    {
        DlssInstallButton.IsEnabled = !_isRunning && DlssRuntimeFiles.Missing(DlssDirectory()).Count != 0;
        FsrInstallButton.IsEnabled = !_isRunning && FsrRuntimeFiles.Missing(FsrDirectory()).Count != 0;
        XessInstallButton.IsEnabled = !_isRunning && XessRuntimeFiles.Missing(XessDirectory()).Count != 0;
    }

    private async Task InstallUpscalerAsync(SuperResolutionBackend backend)
    {
        if (_isRunning || !UpscalerInstaller.IsSupported || Sheets.Top is InstallProgressDialog)
        {
            return;
        }

        var (sdk, destination) = backend switch
        {
            SuperResolutionBackend.Dlss => ($"Streamline SDK {DlssRuntimeFiles.StreamlineVersion}", DlssDirectory()),
            SuperResolutionBackend.Fsr => ($"AMD FSR SDK {FsrRuntimeFiles.SdkVersion}", FsrDirectory()),
            SuperResolutionBackend.Xess => ($"Intel XeSS SDK {XessRuntimeFiles.SdkVersion}", XessDirectory()),
            _ => throw new ArgumentOutOfRangeException(nameof(backend)),
        };
        var dialog = new InstallProgressDialog(sdk, destination,
            (progress, token) => UpscalerInstaller.InstallAsync(backend, destination, progress, token));
        if (await Sheets.ShowAsync(dialog) is not true)
        {
            return;
        }

        switch (backend)
        {
            case SuperResolutionBackend.Dlss:
                _dlssFilesCheckedAt = DateTime.Now;
                UpdateDlssFilesStatus();
                break;
            case SuperResolutionBackend.Fsr:
                _fsrFilesCheckedAt = DateTime.Now;
                UpdateFsrFilesStatus();
                break;
            case SuperResolutionBackend.Xess:
                _xessFilesCheckedAt = DateTime.Now;
                UpdateXessFilesStatus();
                break;
        }
    }

    private void UpdateDlssFilesStatus()
    {
        var directory = DlssDirectory();
        var missing = DlssRuntimeFiles.Missing(directory);
        var localization = Localization.Instance;
        var found = missing.Count == 0;
        DlssInstallButton.IsEnabled = !_isRunning && !found;
        var brush = found ? SuccessLineBrush : ErrorLineBrush;
        DlssFilesStatusIcon.Text = found ? "check_circle" : "error";
        DlssFilesStatusIcon.Foreground = brush;
        DlssFilesStatusTitle.Foreground = brush;
        DlssFilesStatusTitle.Text = localization.Get(found ? "Options.Pssr.DlssFiles.FoundTitle" : "Options.Pssr.DlssFiles.MissingTitle");
        DlssFilesStatusDetails.Text = found
            ? localization.Format("Options.Pssr.DlssFiles.Found", string.Join(", ", DlssRuntimeFiles.Required.Select(file => file.Name)))
            : localization.Format("Options.Pssr.DlssFiles.Missing", directory) + Environment.NewLine +
              string.Join(Environment.NewLine, missing.Select(file => localization.Format("Options.Pssr.DlssFiles.MissingItem", file.Name, file.Source)));
        UpdatePssrAutoChoice();
        UpdatePssrQualityNotice();
        DlssFilesCheckedText.IsVisible = _dlssFilesCheckedAt is not null;
        if (_dlssFilesCheckedAt is { } checkedAt)
        {
            DlssFilesCheckedText.Text = localization.Format("Options.Pssr.DlssFiles.Checked", checkedAt.ToString("T", System.Globalization.CultureInfo.CurrentCulture));
        }
    }

    private void UpdateFsrFilesStatus()
    {
        var directory = FsrDirectory();
        var missing = FsrRuntimeFiles.Missing(directory);
        var localization = Localization.Instance;
        var found = missing.Count == 0;
        FsrInstallButton.IsEnabled = !_isRunning && !found;
        var brush = found ? SuccessLineBrush : ErrorLineBrush;
        FsrFilesStatusIcon.Text = found ? "check_circle" : "error";
        FsrFilesStatusIcon.Foreground = brush;
        FsrFilesStatusTitle.Foreground = brush;
        FsrFilesStatusTitle.Text = localization.Get(found ? "Options.Pssr.FsrFiles.FoundTitle" : "Options.Pssr.FsrFiles.MissingTitle");
        FsrFilesStatusDetails.Text = directory + Environment.NewLine +
            string.Join(Environment.NewLine, found ? FsrRuntimeFiles.Required : missing);
        UpdatePssrQualityNotice();
        FsrFilesCheckedText.IsVisible = _fsrFilesCheckedAt is not null;
        if (_fsrFilesCheckedAt is { } checkedAt)
        {
            FsrFilesCheckedText.Text = localization.Format("Options.Pssr.DlssFiles.Checked", checkedAt.ToString("T", System.Globalization.CultureInfo.CurrentCulture));
        }
    }

    private void UpdateXessFilesStatus()
    {
        var directory = XessDirectory();
        var missing = XessRuntimeFiles.Missing(directory);
        var localization = Localization.Instance;
        var found = missing.Count == 0;
        XessInstallButton.IsEnabled = !_isRunning && !found;
        var brush = found ? SuccessLineBrush : ErrorLineBrush;
        XessFilesStatusIcon.Text = found ? "check_circle" : "error";
        XessFilesStatusIcon.Foreground = brush;
        XessFilesStatusTitle.Foreground = brush;
        XessFilesStatusTitle.Text = localization.Get(found ? "Options.Pssr.XessFiles.FoundTitle" : "Options.Pssr.XessFiles.MissingTitle");
        XessFilesStatusDetails.Text = Path.Combine(directory, XessRuntimeFiles.Library);
        UpdatePssrQualityNotice();
        XessFilesCheckedText.IsVisible = _xessFilesCheckedAt is not null;
        if (_xessFilesCheckedAt is { } checkedAt)
        {
            XessFilesCheckedText.Text = localization.Format("Options.Pssr.DlssFiles.Checked", checkedAt.ToString("T", System.Globalization.CultureInfo.CurrentCulture));
        }
    }

    private void OpenWebPage(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception exception)
        {
            AppendConsoleLine(Localization.Instance.Format("Status.CouldNotOpenFolder", exception.Message), WarningLineBrush);
        }
    }
}
