// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.Controls.Templates;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SharpEmu.GUI;

/// <summary>
/// Options that only some platforms have, and the emulator switches the launcher exposes from
/// <see cref="EnvironmentSettings"/>: one row per switch, built in code with the same row, toggle,
/// slider and combo styles as the hand-written rows, in per-game options.
/// </summary>
public partial class MainWindow
{
    private readonly List<EnvironmentSettingControl> _gameEnvironmentSettings = new();
    private DispatcherTimer? _clearShaderCacheTimer;
    private Action? _pendingEnvironmentSliderSave;
    private EnvironmentSettingControl? _audioBackendSettingControl;
    private EnvironmentSettingControl? _audioDeviceSettingControl;
    private EnvironmentSettingControl? _microphoneDeviceSettingControl;

    /// <summary>One emulator switch and the control that edits it.</summary>
    private sealed class EnvironmentSettingControl(
        EnvironmentSetting setting,
        ToggleSwitch? toggle,
        ComboBox? combo,
        List<LocalizedChoice>? choices,
        Slider? slider = null,
        TextBlock? sliderValue = null)
    {
        public EnvironmentSetting Setting { get; } = setting;

        public ToggleSwitch? Toggle => toggle;

        public ComboBox? Combo => combo;

        public List<LocalizedChoice>? Choices => choices;

        public void Load(IEnumerable<string> entries)
        {
            if (toggle is not null)
            {
                toggle.IsChecked = EnvironmentSettings.IsEnabled(entries, Setting);
                return;
            }

            if (slider is not null)
            {
                slider.Value = EnvironmentSettings.ParseSliderValue(
                    Setting,
                    EnvironmentSettings.GetChoice(entries, Setting));
                SyncSliderText();
                return;
            }

            var value = EnvironmentSettings.GetChoice(entries, Setting);
            var choice = choices!.FirstOrDefault(c => string.Equals(c.Value, value, StringComparison.OrdinalIgnoreCase));
            if (choice is null)
            {
                // A value written by hand or by a newer build still shows, and survives a save.
                choice = LocalizedChoice.Literal(value, value);
                choices!.Add(choice);
                combo!.ItemsSource = choices.ToArray();
            }

            combo!.SelectedItem = choice;
        }

        /// <summary>The switch's state in a list, comparable between settings layers.</summary>
        public string ValueKey(IEnumerable<string> entries) =>
            toggle is not null
                ? EnvironmentSettings.IsEnabled(entries, Setting).ToString()
                : EnvironmentSettings.GetChoice(entries, Setting).ToUpperInvariant();

        /// <summary>The switch's state in a list, as the row would show it.</summary>
        public string Describe(IEnumerable<string> entries)
        {
            if (toggle is not null)
            {
                return Localization.Instance.Get(EnvironmentSettings.IsEnabled(entries, Setting) ? "Common.On" : "Common.Off");
            }

            var value = EnvironmentSettings.GetChoice(entries, Setting);
            if (slider is not null)
            {
                return EnvironmentSettings.FormatSliderDisplay(
                    Setting,
                    EnvironmentSettings.ParseSliderValue(Setting, value));
            }

            return choices!.FirstOrDefault(c => string.Equals(c.Value, value, StringComparison.OrdinalIgnoreCase))?.Label ?? value;
        }

        public void SyncSliderText()
        {
            if (slider is not null && sliderValue is not null)
            {
                sliderValue.Text = EnvironmentSettings.FormatSliderDisplay(Setting, slider.Value);
            }
        }

        public void Store(List<string> entries)
        {
            if (toggle is not null)
            {
                EnvironmentSettings.SetEnabled(entries, Setting, toggle.IsChecked == true);
            }
            else if (slider is not null)
            {
                EnvironmentSettings.SetChoice(
                    entries,
                    Setting,
                    EnvironmentSettings.FormatSliderNumber(slider.Value));
            }
            else if (combo!.SelectedItem is LocalizedChoice choice)
            {
                EnvironmentSettings.SetChoice(entries, Setting, choice.Value);
            }
        }
    }

    /// <summary>
    /// Hides rows whose emulator-side feature does not exist on this platform: crash dumps are
    /// written by a Windows x64 handler only.
    /// </summary>
    private void HideUnsupportedPlatformOptions()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            GameCrashDumpRow.IsVisible = false;
        }
    }

    private void BuildEnvironmentSettingRows()
    {
        var gameHosts = new Dictionary<EnvironmentSettingGroup, Panel>
        {
            [EnvironmentSettingGroup.Performance] = GamePerformanceHost,
            [EnvironmentSettingGroup.Compatibility] = GameCompatibilityHost,
            [EnvironmentSettingGroup.Debug] = GameDebugExtraHost,
        };

        foreach (var setting in EnvironmentSettings.All)
        {
            var perGame = CreateEnvironmentSettingRow(setting, "Game", PersistOpenGameSettings, out var gameControl);
            var host = setting.Group == EnvironmentSettingGroup.Audio
                ? setting.Id switch
                {
                    "AudioReserve" or "AudioStretch" or "AudioAdvanceSleep" => GameAudioOut2Host,
                    "AudioControllerSpeaker" or "AudioControllerSpeakerVolume" or
                        "AudioControllerHapticVolume" or "AudioHapticRumble" => GameAudioControllerHost,
                    "Microphone" or "MicrophoneDevice" => GameAudioMicrophoneHost,
                    _ => GameAudioPlaybackHost,
                }
                : gameHosts[setting.Group];
            host.Children.Add(perGame);
            _gameEnvironmentSettings.Add(gameControl);
            _gameEnvironmentSettingRows.Add((perGame, gameControl));
        }

        _audioBackendSettingControl = _gameEnvironmentSettings.FirstOrDefault(c => c.Setting.Id == "AudioBackend");
        _audioDeviceSettingControl = _gameEnvironmentSettings.FirstOrDefault(c => c.Setting.Id == "AudioDevice");
        if (_audioBackendSettingControl is not null && _audioDeviceSettingControl is not null)
        {
            HookAudioDeviceChoices(_audioBackendSettingControl, _audioDeviceSettingControl);
        }

        _microphoneDeviceSettingControl = _gameEnvironmentSettings.FirstOrDefault(c => c.Setting.Id == "MicrophoneDevice");
        HookMicrophoneChoices(_gameEnvironmentSettings.FirstOrDefault(c => c.Setting.Id == "Microphone")?.Toggle);

        OpenShaderCacheButton.Click += (_, _) => OpenFolder(EmulatorShaderCacheRoot());
        ClearShaderCacheButton.Click += (_, _) => OnClearShaderCacheClicked();
    }

    // Variables for every launch, kept in user/custom_envs.json. A game's own list is merged
    // after this one, so it wins for a name both set.
    private async Task EditGlobalCustomEnvironmentAsync()
    {
        var dialog = new CustomEnvironmentDialog(
            GlobalCustomEnvironmentSettings.Load(),
            Localization.Instance.Get("Options.GlobalCustomEnv.Label"),
            Localization.Instance.Get("Options.GlobalCustomEnv.Desc"));
        if (await Sheets.ShowAsync(dialog) is not IReadOnlyList<string> entries)
        {
            return;
        }

        try
        {
            GlobalCustomEnvironmentSettings.SaveOrThrow(entries);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppendConsoleLine($"[SETTINGS][WARN] {exception.Message}", WarningLineBrush);
        }

        UpdateGameCustomEnvironmentSummary();
    }

    private SettingRow CreateEnvironmentSettingRow(
        EnvironmentSetting setting,
        string namePrefix,
        Action changed,
        out EnvironmentSettingControl control)
    {
        var row = new SettingRow { Name = $"{namePrefix}{setting.Id}Row" };
        row.Classes.Add("optionRow");
        row.Bind(SettingRow.LabelProperty, LocalizedBinding($"Setting.{setting.Id}.Label"));
        row.Bind(SettingRow.DescriptionProperty, LocalizedBinding($"Setting.{setting.Id}.Desc"));

        if (setting.Kind == EnvironmentSettingKind.Toggle)
        {
            var toggle = new ToggleSwitch { Name = $"{namePrefix}{setting.Id}Toggle" };
            toggle.Classes.Add("optionToggle");
            toggle.IsCheckedChanged += (_, _) => changed();
            row.Content = toggle;
            control = new EnvironmentSettingControl(setting, toggle, null, null);
            return row;
        }

        if (setting.Kind == EnvironmentSettingKind.Slider)
        {
            var initial = EnvironmentSettings.ParseSliderValue(setting, setting.DefaultChoice);
            var slider = new Slider
            {
                Name = $"{namePrefix}{setting.Id}Slider",
                Minimum = setting.SliderMinimum,
                Maximum = setting.SliderMaximum,
                SmallChange = setting.SliderStep,
                LargeChange = Math.Max(setting.SliderStep, setting.SliderStep * 5),
                TickFrequency = setting.SliderStep,
                IsSnapToTickEnabled = true,
                Value = initial,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            slider.Classes.Add("appearanceSlider");
            var valueText = new TextBlock
            {
                Name = $"{namePrefix}{setting.Id}Value",
                Text = EnvironmentSettings.FormatSliderDisplay(setting, initial),
                Classes = { "sliderValue" },
            };
            var panel = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 12,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Children = { slider, valueText },
            };
            var rowControl = new EnvironmentSettingControl(setting, null, null, null, slider, valueText);
            slider.ValueChanged += (_, _) =>
            {
                rowControl.SyncSliderText();
                if (!_isLoadingGameSettings)
                {
                    ScheduleEnvironmentSliderSave(changed);
                }
            };
            control = rowControl;
            row.Content = panel;
            return row;
        }

        var choices = setting.Choices!
            .Select(choice => choice.Label is { } label
                ? LocalizedChoice.Literal(choice.Value, label)
                : LocalizedChoice.FromKey(choice.Value, $"Setting.{setting.Id}.{choice.Value}"))
            .ToList();
        if (string.Equals(setting.Id, "AudioBackend", StringComparison.Ordinal))
        {
            choices.RemoveAll(choice =>
                (string.Equals(choice.Value, "winmm", StringComparison.OrdinalIgnoreCase) && !OperatingSystem.IsWindows()) ||
                (string.Equals(choice.Value, "alsa", StringComparison.OrdinalIgnoreCase) && !OperatingSystem.IsLinux()));
        }

        foreach (var choice in choices)
        {
            choice.Refresh(Localization.Instance);
        }

        var combo = new ComboBox
        {
            Name = $"{namePrefix}{setting.Id}Box",
            ItemsSource = choices.ToArray(),
            ItemTemplate = (IDataTemplate)this.FindResource("LocalizedChoiceTemplate")!,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        combo.Classes.Add("optionValue");
        combo.SelectionChanged += (_, _) => changed();

        row.Content = combo;

        control = new EnvironmentSettingControl(setting, null, combo, choices);
        return row;
    }

    private void RefreshAudioDevices()
    {
        if (_audioBackendSettingControl?.Combo is null || _audioDeviceSettingControl is null)
        {
            return;
        }

        var backend = SharpEmu.HLE.Host.AudioDeviceCatalog.NormalizeBackendName(
            (_audioBackendSettingControl.Combo.SelectedItem as LocalizedChoice)?.Value);
        var selected = (_audioDeviceSettingControl.Combo?.SelectedItem as LocalizedChoice)?.Value ?? "auto";
        RefreshAudioDeviceChoices(_audioDeviceSettingControl, backend, selected, keepMissing: true);
    }

    private void HookAudioDeviceChoices(EnvironmentSettingControl backend, EnvironmentSettingControl device)
    {
        if (backend.Combo is null || device.Combo is null || device.Choices is null)
        {
            return;
        }

        backend.Combo.SelectionChanged += (_, _) =>
        {
            if (_isLoadingGameSettings)
            {
                return;
            }

            var selectedBackend = SharpEmu.HLE.Host.AudioDeviceCatalog.NormalizeBackendName((backend.Combo.SelectedItem as LocalizedChoice)?.Value);
            var preferredDevice = _settings.AudioDeviceByBackend.TryGetValue(selectedBackend, out var remembered)
                ? remembered
                : "auto";
            RefreshAudioDeviceChoices(device, selectedBackend, preferredDevice, keepMissing: false);
        };

        device.Combo.SelectionChanged += (_, _) =>
        {
            UpdateAudioDeviceTooltip(device);
            if (_isLoadingGameSettings)
            {
                return;
            }

            var selectedBackend = SharpEmu.HLE.Host.AudioDeviceCatalog.NormalizeBackendName((backend.Combo.SelectedItem as LocalizedChoice)?.Value);
            var selectedDevice = (device.Combo.SelectedItem as LocalizedChoice)?.Value ?? "auto";
            _settings.AudioDeviceByBackend[selectedBackend] = selectedDevice;
            ScheduleSettingsSave();
        };

        device.Combo.DropDownOpened += (_, _) =>
        {
            if (_isLoadingGameSettings)
            {
                return;
            }

            RefreshAudioDevices();
        };
    }

    private void HookMicrophoneChoices(ToggleSwitch? enabled)
    {
        if (_microphoneDeviceSettingControl?.Combo is not { } combo || enabled is null)
        {
            return;
        }

        combo.IsEnabled = enabled.IsChecked == true;
        enabled.IsCheckedChanged += (_, _) => combo.IsEnabled = enabled.IsChecked == true;
        combo.DropDownOpened += (_, _) =>
        {
            if (!_isLoadingGameSettings)
            {
                RefreshMicrophoneChoices((combo.SelectedItem as LocalizedChoice)?.Value ?? "auto");
            }
        };
    }

    private void RefreshMicrophoneChoices(string selected)
    {
        if (_microphoneDeviceSettingControl is { } control)
        {
            RefreshDeviceChoices(
                control, SharpEmu.HLE.Host.AudioDeviceCatalog.GetRecordingDevices(), selected, keepMissing: true);
        }
    }

    private void RefreshAudioDeviceChoices(EnvironmentSettingControl device, string? backend, string selected, bool keepMissing) =>
        RefreshDeviceChoices(
            device, SharpEmu.HLE.Host.AudioDeviceCatalog.GetPlaybackDevices(backend), selected, keepMissing);

    private void RefreshDeviceChoices(
        EnvironmentSettingControl device,
        IReadOnlyList<SharpEmu.HLE.Host.AudioDeviceInfo> connected,
        string selected,
        bool keepMissing)
    {
        if (device.Combo is null || device.Choices is null)
        {
            return;
        }

        var selectedLabel = device.Combo.SelectedItem is LocalizedChoice shown &&
            string.Equals(shown.Value, selected, StringComparison.OrdinalIgnoreCase)
                ? shown.Label
                : selected;
        device.Choices.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var choice in device.Setting.Choices!)
        {
            device.Choices.Add(choice.Label is { } label
                ? LocalizedChoice.Literal(choice.Value, label)
                : LocalizedChoice.FromKey(choice.Value, $"Setting.{device.Setting.Id}.{choice.Value}"));
            seen.Add(choice.Value);
        }

        foreach (var audioDevice in connected)
        {
            if (seen.Add(audioDevice.Value))
            {
                device.Choices.Add(LocalizedChoice.Literal(audioDevice.Value, audioDevice.Label));
            }
        }

        var selectedIsKnown = string.IsNullOrWhiteSpace(selected) ||
            string.Equals(selected, "auto", StringComparison.OrdinalIgnoreCase) ||
            seen.Contains(selected);
        if (!selectedIsKnown)
        {
            if (keepMissing)
            {
                device.Choices.Add(LocalizedChoice.Literal(selected, selectedLabel));
            }
            else
            {
                selected = "auto";
            }
        }

        foreach (var choice in device.Choices)
        {
            choice.Refresh(Localization.Instance);
        }

        device.Combo.ItemsSource = device.Choices.ToArray();
        var match = device.Choices.FirstOrDefault(c => string.Equals(c.Value, selected, StringComparison.OrdinalIgnoreCase))
            ?? device.Choices[0];
        if (!ReferenceEquals(device.Combo.SelectedItem, match))
        {
            device.Combo.SelectedItem = match;
        }

        UpdateAudioDeviceTooltip(device);
    }

    private static void UpdateAudioDeviceTooltip(EnvironmentSettingControl device)
    {
        if (device.Combo is null)
        {
            return;
        }

        if (device.Combo.SelectedItem is not LocalizedChoice choice ||
            string.Equals(choice.Value, "auto", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(choice.Value, choice.Label, StringComparison.Ordinal))
        {
            device.Combo.ClearValue(ToolTip.TipProperty);
            return;
        }

        ToolTip.SetTip(device.Combo, choice.Value);
    }

    private static Binding LocalizedBinding(string key) =>
        new($"[{key}]") { Source = Localization.Instance };

    private void RefreshEnvironmentSettingChoices()
    {
        foreach (var control in _gameEnvironmentSettings)
        {
            if (control.Choices is { } choices)
            {
                RefreshChoices(choices);
            }
        }
    }

    // Dragging a slider raises ValueChanged for every step; keep the displayed value and
    // percentage immediate, but settle the writes until the drag pauses or the page closes.
    private void ScheduleEnvironmentSliderSave(Action changed)
    {
        _pendingEnvironmentSliderSave = changed;
        _environmentSliderSaveTimer.Stop();
        if (!_isClosing)
        {
            _environmentSliderSaveTimer.Start();
        }
    }

    private void FlushPendingEnvironmentSliderSave()
    {
        _environmentSliderSaveTimer.Stop();
        var changed = _pendingEnvironmentSliderSave;
        _pendingEnvironmentSliderSave = null;
        changed?.Invoke();
    }

    private void CancelPendingEnvironmentSliderSave()
    {
        _environmentSliderSaveTimer.Stop();
        _pendingEnvironmentSliderSave = null;
    }

    private void LoadGameEnvironmentSettings(IReadOnlyList<string> entries)
    {
        foreach (var control in _gameEnvironmentSettings)
        {
            control.Load(entries);
        }

        SyncAudioDeviceChoicesWithBackend(entries);
        if (_microphoneDeviceSettingControl is { } microphone)
        {
            RefreshMicrophoneChoices(EnvironmentSettings.GetChoice(entries, microphone.Setting));
        }
    }

    private void SyncAudioDeviceChoicesWithBackend(IEnumerable<string> entries)
    {
        if (_audioBackendSettingControl is null || _audioDeviceSettingControl is null)
        {
            return;
        }

        var selectedBackend = SharpEmu.HLE.Host.AudioDeviceCatalog.NormalizeBackendName(EnvironmentSettings.GetChoice(entries, _audioBackendSettingControl.Setting));
        var selectedDevice = EnvironmentSettings.GetChoice(entries, _audioDeviceSettingControl.Setting);
        _settings.AudioDeviceByBackend[selectedBackend] = selectedDevice;
        RefreshAudioDeviceChoices(_audioDeviceSettingControl, selectedBackend, selectedDevice, keepMissing: true);
    }

    private void StoreGameEnvironmentSettings(List<string> entries)
    {
        foreach (var control in _gameEnvironmentSettings)
        {
            control.Store(entries);
        }
    }

    /// <summary>
    /// The Vulkan pipeline caches and shader prewarm lists, one folder per title under
    /// user/pipeline_cache in the user data root (SHARPEMU_USER_DIR, the portable folder next
    /// to the executable, the XDG data directory on Linux or %APPDATA% on Windows).
    /// </summary>
    private static string EmulatorShaderCacheRoot() =>
        Path.Combine(SharpEmu.Libs.SharpEmuPaths.DataRoot, "user", "pipeline_cache");

    internal const string ShaderAnalysisCacheVariable = "SHARPEMU_SHADER_ANALYSIS_CACHE_PATH";

    /// <summary>
    /// The pre-data-root pipeline cache file in LocalApplicationData. A launch imports it when
    /// the title's cache is missing, so "Clear" removes it too.
    /// </summary>
    internal static string? LegacyPipelineCacheFile()
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(localData) ? null : Path.Combine(localData, "SharpEmu", "vulkan-pipeline-cache.bin");
    }

    /// <summary>
    /// The shader compiler's analysis cache: LocalApplicationData/SharpEmu/shader-analysis
    /// (%LOCALAPPDATA% on Windows, ~/.local/share on Linux) unless
    /// SHARPEMU_SHADER_ANALYSIS_CACHE_PATH moves it, or turns it off with "0".
    /// </summary>
    internal static string? ShaderAnalysisCacheDirectory(Func<string, string?> variable)
    {
        var configured = variable(ShaderAnalysisCacheVariable);
        if (configured is not null)
        {
            return configured == "0" || string.IsNullOrWhiteSpace(configured) ? null : configured;
        }

        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(localData) ? null : Path.Combine(localData, "SharpEmu", "shader-analysis");
    }

    // Only the cache's own files go: the directory may be one the user pointed it at.
    internal static void ClearShaderAnalysisCache(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var pattern in (string[])["*.graph", "*.graph.*.tmp"])
        {
            foreach (var file in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly))
            {
                File.Delete(file);
            }
        }
    }

    // The analysis cache path a launch would see: the global custom variables win over the
    // launcher's own environment, as they do in LaunchConfiguration.
    private static string? LaunchVariable(string name)
    {
        string? value = null;
        foreach (var entry in GlobalCustomEnvironmentSettings.Load())
        {
            if (CustomEnvironmentVariables.TryParseEntry(entry, out var entryName, out var entryValue) &&
                string.Equals(entryName, name, StringComparison.Ordinal))
            {
                value = entryValue;
            }
        }

        return value ?? Environment.GetEnvironmentVariable(name);
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "explorer.exe" : "xdg-open",
                Arguments = $"\"{path}\"",
                UseShellExecute = false,
            });
        }
        catch (Exception ex)
        {
            AppendConsoleLine(
                Localization.Instance.Format("Status.CouldNotOpenFolder", ex.Message),
                WarningLineBrush);
        }
    }

    // The first click arms the button and the second, within a few seconds, clears: the cache
    // can take minutes to build again.
    private void OnClearShaderCacheClicked()
    {
        if (_isRunning)
        {
            AppendConsoleLine(Localization.Instance.Get("Setting.ShaderCacheFolder.Running"), WarningLineBrush);
            return;
        }

        if (_clearShaderCacheTimer is null)
        {
            SetClearShaderCacheLabel("Setting.ShaderCacheFolder.Confirm");
            _clearShaderCacheTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _clearShaderCacheTimer.Tick += (_, _) => DisarmClearShaderCache();
            _clearShaderCacheTimer.Start();
            return;
        }

        DisarmClearShaderCache();
        var root = EmulatorShaderCacheRoot();
        var analysis = ShaderAnalysisCacheDirectory(LaunchVariable);
        var legacy = LegacyPipelineCacheFile();
        _ = Task.Run(() =>
        {
            string message;
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }

                if (analysis is not null) ClearShaderAnalysisCache(analysis);
                if (legacy is not null && File.Exists(legacy)) File.Delete(legacy);

                message = Localization.Instance.Get("Setting.ShaderCacheFolder.Cleared");
            }
            catch (Exception ex)
            {
                message = Localization.Instance.Format("Setting.ShaderCacheFolder.ClearFailed", ex.Message);
            }

            Dispatcher.UIThread.Post(() => AppendConsoleLine(message, DimLineBrush));
        });
    }

    private void DisarmClearShaderCache()
    {
        _clearShaderCacheTimer?.Stop();
        _clearShaderCacheTimer = null;
        SetClearShaderCacheLabel("Setting.ShaderCacheFolder.Clear");
    }

    private void SetClearShaderCacheLabel(string key) =>
        ClearShaderCacheButtonLabel.Bind(TextBlock.TextProperty, LocalizedBinding(key));
}

