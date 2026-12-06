// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using SharpEmu.Logging;

namespace SharpEmu.GUI;

public partial class UpdateDialog : SheetView
{
    private readonly GuiSettings _settings = new();
    private readonly Action _saveSettings = static () => { };
    private readonly string? _currentSha = BuildInfo.CommitSha;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Dictionary<string, Task<(Updater.UpdateComparison Comparison, bool Removing)>> _comparisons =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Updater.UpdateEntry, Button> _entryButtons = [];
    private IReadOnlyList<Updater.UpdateEntry> _releases = [];
    private IReadOnlyList<Updater.UpdateEntry> _nightlies = [];
    private DateTimeOffset? _currentDate;
    private BuildChannel _tab = BuildChannel.Release;
    private Updater.UpdateEntry? _selected;
    private int _selectionVersion;
    private bool _loaded;
    private bool _installing;

    public UpdateDialog()
    {
        InitializeComponent();
    }

    public UpdateDialog(GuiSettings settings, Action saveSettings, BuildChannel initialTab) : this()
    {
        _settings = settings;
        _saveSettings = saveSettings;
        _tab = initialTab == BuildChannel.Nightly ? BuildChannel.Nightly : BuildChannel.Release;
        InstalledText.Text = Localization.Instance.Format(
            "Updater.Dialog.Installed",
            InstalledLabel(),
            ChannelName(BuildInfo.Channel));
        NightlyNotifyToggle.IsChecked = settings.NotifyNightlyUpdates;
        NightlyNotifyToggle.IsCheckedChanged += (_, _) =>
        {
            _settings.NotifyNightlyUpdates = NightlyNotifyToggle.IsChecked == true;
            _saveSettings();
        };
        ReleasesTab.Click += (_, _) => SelectTab(BuildChannel.Release);
        NightlyTab.Click += (_, _) => SelectTab(BuildChannel.Nightly);
        InstallButton.Click += async (_, _) => await InstallAsync();
        CloseButton.Click += (_, _) => RequestCancel();
        Opened += async (_, _) => await LoadAsync();
        Closed += (_, _) => _cancellation.Cancel();
        UpdateTabClasses();
    }

    public override Control? InitialFocus => _tab == BuildChannel.Nightly ? NightlyTab : ReleasesTab;

    public override void RequestCancel()
    {
        if (_installing)
        {
            CloseButton.IsEnabled = false;
            _cancellation.Cancel();
            return;
        }

        Close(false);
    }

    private async Task LoadAsync()
    {
        if (!Updater.IsSupported || _currentSha is null)
        {
            ShowStatus(Localization.Instance.Get("Updater.Status.Unofficial"));
            ReleasesTab.IsEnabled = false;
            NightlyTab.IsEnabled = false;
            return;
        }

        ShowStatus(Localization.Instance.Get("Updater.Status.Checking"));
        try
        {
            var releases = Updater.GetReleasesAsync(_cancellation.Token);
            var nightlies = Updater.GetNightliesAsync(_cancellation.Token);
            var currentDate = Updater.GetCommitDateAsync(_currentSha, _cancellation.Token);
            await Task.WhenAll(releases, nightlies, currentDate);
            _releases = releases.Result;
            _nightlies = nightlies.Result;
            _currentDate = currentDate.Result;
            _loaded = true;
            ShowStatus(null);
            SelectTab(_tab);
        }
        catch (Exception ex) when (!_cancellation.IsCancellationRequested)
        {
            ShowStatus(Localization.Instance.Get(ErrorKey(ex)));
        }
        catch (Exception) when (_cancellation.IsCancellationRequested)
        {
        }
    }

    private void SelectTab(BuildChannel channel)
    {
        _tab = channel;
        UpdateTabClasses();
        if (!_loaded)
        {
            return;
        }

        EntryList.Children.Clear();
        _entryButtons.Clear();
        var entries = channel == BuildChannel.Nightly ? _nightlies : _releases;
        foreach (var entry in entries)
        {
            var button = CreateEntryButton(entry);
            _entryButtons[entry] = button;
            EntryList.Children.Add(button);
        }

        if (entries.Count == 0)
        {
            _selected = null;
            InstallButton.IsEnabled = false;
            CommitList.Children.Clear();
            CommitSummaryText.Text = Localization.Instance.Get("Updater.List.Empty");
            return;
        }

        _ = SelectEntryAsync(entries[0]);
    }

    private void UpdateTabClasses()
    {
        ReleasesTab.Classes.Set("active", _tab == BuildChannel.Release);
        NightlyTab.Classes.Set("active", _tab == BuildChannel.Nightly);
    }

    private Button CreateEntryButton(Updater.UpdateEntry entry)
    {
        var details = new StackPanel { Spacing = 2 };
        details.Children.Add(new TextBlock { Classes = { "entryTitle" }, Text = entry.Title });
        details.Children.Add(new TextBlock
        {
            Classes = { "entryMeta" },
            Text = entry.Date.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
        });

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        row.Children.Add(details);
        var badgeKey = Updater.IsInstalled(entry, _currentSha)
            ? "Updater.Badge.Installed"
            : IsNewer(entry) ? "Updater.Badge.New" : null;
        if (badgeKey is not null)
        {
            var badge = new Border
            {
                Classes = { "badge", badgeKey == "Updater.Badge.Installed" ? "running" : "key" },
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = Localization.Instance.Get(badgeKey) },
            };
            Grid.SetColumn(badge, 1);
            row.Children.Add(badge);
        }

        var button = new Button { Classes = { "ghost", "updateEntry" }, Content = row };
        AutomationProperties.SetName(button, entry.Title);
        button.Click += (_, _) => _ = SelectEntryAsync(entry);
        return button;
    }

    private bool IsNewer(Updater.UpdateEntry entry) =>
        _currentDate is { } currentDate && entry.Date > currentDate;

    private async Task SelectEntryAsync(Updater.UpdateEntry entry)
    {
        _selected = entry;
        var version = ++_selectionVersion;
        foreach (var (candidate, button) in _entryButtons)
        {
            button.Classes.Set("selected", ReferenceEquals(candidate, entry));
        }

        var installed = Updater.IsInstalled(entry, _currentSha);
        InstallButton.IsEnabled = !installed && !_installing;
        CommitList.Children.Clear();
        if (installed)
        {
            CommitSummaryText.Text = Localization.Instance.Get("Updater.Commits.Same");
            return;
        }

        CommitSummaryText.Text = Localization.Instance.Get("Updater.Commits.Loading");
        try
        {
            var (comparison, removing) = await GetComparisonAsync(entry);
            if (version != _selectionVersion)
            {
                return;
            }

            ShowCommits(comparison, removing);
        }
        catch (Exception ex) when (!_cancellation.IsCancellationRequested)
        {
            _comparisons.Remove(entry.Sha);
            if (version == _selectionVersion)
            {
                CommitSummaryText.Text = Localization.Instance.Get(
                    ex is Updater.RateLimitedException ? "Updater.Status.RateLimited" : "Updater.Commits.Failed");
            }
        }
        catch (Exception) when (_cancellation.IsCancellationRequested)
        {
        }
    }

    private Task<(Updater.UpdateComparison Comparison, bool Removing)> GetComparisonAsync(Updater.UpdateEntry entry)
    {
        if (!_comparisons.TryGetValue(entry.Sha, out var comparison))
        {
            comparison = LoadComparisonAsync(entry.Sha);
            _comparisons[entry.Sha] = comparison;
        }

        return comparison;
    }

    private async Task<(Updater.UpdateComparison Comparison, bool Removing)> LoadComparisonAsync(string sha)
    {
        var forward = await Updater.CompareAsync(_currentSha!, sha, _cancellation.Token);
        if (forward.Status != "behind")
        {
            return (forward, false);
        }

        return (await Updater.CompareAsync(sha, _currentSha!, _cancellation.Token), true);
    }

    private void ShowCommits(Updater.UpdateComparison comparison, bool removing)
    {
        CommitSummaryText.Text = Localization.Instance.Format(
            removing ? "Updater.Commits.Behind" : "Updater.Commits.Ahead",
            comparison.TotalCommits);
        foreach (var commit in comparison.Commits.Reverse())
        {
            CommitList.Children.Add(CreateCommitButton(commit));
        }

        if (comparison.TotalCommits > comparison.Commits.Count && comparison.HtmlUrl.Length > 0)
        {
            var more = new Button
            {
                Classes = { "ghost", "commitRow" },
                Content = Localization.Instance.Format("Updater.Commits.More", comparison.TotalCommits),
            };
            more.Click += (_, _) => OpenUrl(comparison.HtmlUrl);
            CommitList.Children.Add(more);
        }
    }

    private static Button CreateCommitButton(Updater.UpdateCommit commit)
    {
        var shortSha = commit.Sha.Length > 7 ? commit.Sha[..7] : commit.Sha;
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 10 };
        row.Children.Add(new TextBlock
        {
            Text = commit.Subject,
            TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var meta = new TextBlock
        {
            Classes = { "entryMeta" },
            Text = shortSha,
            FontFamily = new Avalonia.Media.FontFamily("Consolas, Menlo, monospace"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(meta, 1);
        row.Children.Add(meta);
        var icon = new TextBlock
        {
            Classes = { "materialSymbol", "compact" },
            Text = "open_in_new",
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(icon, 2);
        row.Children.Add(icon);

        var button = new Button { Classes = { "ghost", "commitRow" }, Content = row };
        ToolTip.SetTip(button, $"{commit.Subject}\n{commit.Author} · {commit.Date.ToLocalTime():yyyy-MM-dd HH:mm}");
        AutomationProperties.SetName(button, commit.Subject);
        button.Click += (_, _) => OpenUrl(commit.Url);
        return button;
    }

    private async Task InstallAsync()
    {
        if (_selected is not { } entry || _installing || Updater.IsInstalled(entry, _currentSha))
        {
            return;
        }

        _installing = true;
        InstallButton.IsEnabled = false;
        ReleasesTab.IsEnabled = false;
        NightlyTab.IsEnabled = false;
        EntryList.IsEnabled = false;
        DownloadProgress.Value = 0;
        DownloadProgress.IsVisible = true;
        var progress = new Progress<int>(percent =>
        {
            if (!_installing)
            {
                return;
            }

            DownloadProgress.Value = percent;
            ShowStatus(Localization.Instance.Format("Updater.Status.Downloading", percent));
        });
        try
        {
            await Updater.DownloadAndRestartAsync(entry.Asset, progress, _cancellation.Token);
            ShowStatus(Localization.Instance.Get("Updater.Status.Installing"));
            Close(true);
            return;
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            Close(false);
            return;
        }
        catch (InvalidDataException)
        {
            ShowStatus(Localization.Instance.Get("Updater.Status.ChecksumFailed"));
        }
        catch (Exception ex)
        {
            ShowStatus(Localization.Instance.Get(ErrorKey(ex)));
        }

        _installing = false;
        DownloadProgress.IsVisible = false;
        ReleasesTab.IsEnabled = true;
        NightlyTab.IsEnabled = true;
        EntryList.IsEnabled = true;
        InstallButton.IsEnabled = !Updater.IsInstalled(entry, _currentSha);
    }

    private void ShowStatus(string? text)
    {
        StatusText.Text = text;
        StatusText.IsVisible = !string.IsNullOrEmpty(text);
    }

    private static string ErrorKey(Exception ex) => ex switch
    {
        Updater.RateLimitedException => "Updater.Status.RateLimited",
        OperationCanceledException => "Updater.Status.Timeout",
        _ => "Updater.Status.Failed",
    };

    private string InstalledLabel()
    {
        var sha = _currentSha ?? "dev";
        if (BuildInfo.Channel != BuildChannel.Release)
        {
            return sha;
        }

        var version = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?
            .Split('+')[0];
        return string.IsNullOrEmpty(version) ? sha : $"v{version} · {sha}";
    }

    private static string ChannelName(BuildChannel channel) => channel switch
    {
        BuildChannel.Release => Localization.Instance.Get("Updater.Channel.Release"),
        BuildChannel.Nightly => Localization.Instance.Get("Updater.Channel.Nightly"),
        _ => Localization.Instance.Get("Updater.Channel.Unofficial"),
    };

    private static void OpenUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return;
        }

        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }
}
