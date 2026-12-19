// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Runtime;

namespace SharpEmu.GUI;

public partial class MainWindow
{
    private void InitializeHomebrewControls()
    {
        HomebrewExecutionToggle.IsChecked = _settings.HomebrewEnabled;
        HomebrewExecutionToggle.IsCheckedChanged += (_, _) =>
        {
            var enabled = HomebrewExecutionToggle.IsChecked == true;
            if (_settings.HomebrewEnabled == enabled)
            {
                return;
            }

            _settings.HomebrewEnabled = enabled;
            _settings.Save();
            RefreshVisibleGames();
            RefreshTrophyTestGames();
            TrophyPageHost.Unload();
            UpdateDiscordPresence();
        };
        HomebrewInstallButton.Click += async (_, _) => await InstallHomebrewModuleAsync();
        HomebrewModuleLinkButton.Click += (_, _) => OpenWebPage(HomebrewModuleInstaller.ReleasePage);
        UpdateHomebrewModuleStatus();
    }

    private bool IsGameEnabled(GameEntry game) =>
        HomebrewSupport.IsExecutionAllowed(game.IsHomebrew, _settings.HomebrewEnabled, game.Path);

    private IEnumerable<GameEntry> EnabledGames() => _allGames.Where(IsGameEnabled);

    private void UpdateHomebrewModuleStatus()
    {
        var localization = Localization.Instance;
        var modulePath = HomebrewSupport.LibcPath;
        var installed = File.Exists(modulePath);
        var brush = installed ? SuccessLineBrush : ErrorLineBrush;
        HomebrewFilesStatusIcon.Text = installed ? "check_circle" : "error";
        HomebrewFilesStatusIcon.Foreground = brush;
        HomebrewFilesStatusTitle.Text = localization.Get(installed ? "Options.Homebrew.Module.Found" : "Options.Homebrew.Module.Missing");
        HomebrewFilesStatusTitle.Foreground = brush;
        HomebrewFilesStatusPath.Text = modulePath;
        HomebrewFilesStatusVersion.IsVisible = installed;
        HomebrewFilesStatusVersion.Text = HomebrewModuleInstaller.InstalledVersion(HomebrewSupport.ModulesDirectory) is { } version
            ? localization.Format("Options.Homebrew.Module.InstalledVersion", version[..7])
            : localization.Get("Options.Homebrew.Module.Installed");
        HomebrewInstallButton.Content = localization.Get(installed
            ? "Options.Homebrew.Module.Update"
            : "Options.Pssr.Install.Action");
    }

    private async Task InstallHomebrewModuleAsync()
    {
        if (_isRunning || Sheets.Top is not null)
        {
            return;
        }

        var destination = HomebrewSupport.ModulesDirectory;
        var dialog = new InstallProgressDialog(HomebrewSupport.LibcFileName, destination,
            (progress, token) => HomebrewModuleInstaller.InstallAsync(destination, progress, token),
            "Options.Homebrew.Module.Checking");
        if (await Sheets.ShowAsync(dialog) is true)
        {
            UpdateHomebrewModuleStatus();
        }
    }
}
