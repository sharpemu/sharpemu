// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SharpEmu.Core.Cpu;
using SharpEmu.Core.Loader;
using SharpEmu.Core.Runtime;
using SharpEmu.GnmMode;
using SharpEmu.GnmMode.Libraries.Np;
using SharpEmu.HLE.FileSystem;
using SharpEmu.HLE.FileSystem.Pkg;
using SharpEmu.HLE.Host;
using SharpEmu.HLE.Host.Windows;
using SharpEmu.Libs.Pad;
using SharpEmu.Libs.VideoOut;
using SharpEmu.Logging;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Net.Http.Headers;

namespace SharpEmu.GUI;

public partial class MainWindow : Window
{
    private const int MaxConsoleLines = 4000;
    private const int MaxConsoleLinesPerFlush = 500;
    private static readonly TimeSpan NavigationIndicatorAnimationDuration =
        TimeSpan.FromMilliseconds(180);

    // Console lines use the theme's text and status colours.
    private static IBrush DefaultLineBrush => LauncherThemes.Brush("SecondaryTextBrush");
    private static IBrush DimLineBrush => LauncherThemes.Brush("MutedBrush");
    private static IBrush InfoLineBrush => LauncherThemes.Brush("InfoBrush");
    private static IBrush WarningLineBrush => LauncherThemes.Brush("WarningBrush");
    private static IBrush ErrorLineBrush => LauncherThemes.Brush("DangerBrush");
    private static IBrush SuccessLineBrush => LauncherThemes.Brush("SuccessBrush");
    private readonly LocalizedChoice[] _consoleLanguageChoices =
    [
        LocalizedChoice.Literal("Japanese", "日本語"),
        LocalizedChoice.Literal("EnglishUS", "English (United States)"),
        LocalizedChoice.Literal("French", "Français"),
        LocalizedChoice.Literal("SpanishSpain", "Español (España)"),
        LocalizedChoice.Literal("German", "Deutsch"),
        LocalizedChoice.Literal("Italian", "Italiano"),
        LocalizedChoice.Literal("Dutch", "Nederlands"),
        LocalizedChoice.Literal("PortuguesePortugal", "Português (Portugal)"),
        LocalizedChoice.Literal("Russian", "Русский"),
        LocalizedChoice.Literal("Korean", "한국어"),
        LocalizedChoice.Literal("ChineseTraditional", "繁體中文"),
        LocalizedChoice.Literal("ChineseSimplified", "简体中文"),
        LocalizedChoice.Literal("Finnish", "Suomi"),
        LocalizedChoice.Literal("Swedish", "Svenska"),
        LocalizedChoice.Literal("Danish", "Dansk"),
        LocalizedChoice.Literal("Norwegian", "Norsk"),
        LocalizedChoice.Literal("Polish", "Polski"),
        LocalizedChoice.Literal("PortugueseBrazil", "Português (Brasil)"),
        LocalizedChoice.Literal("EnglishUK", "English (United Kingdom)"),
        LocalizedChoice.Literal("Turkish", "Türkçe"),
        LocalizedChoice.Literal("SpanishLatinAmerica", "Español (Latinoamérica)"),
        LocalizedChoice.Literal("Arabic", "العربية"),
        LocalizedChoice.Literal("FrenchCanada", "Français (Canada)"),
        LocalizedChoice.Literal("Czech", "Čeština"),
        LocalizedChoice.Literal("Hungarian", "Magyar"),
        LocalizedChoice.Literal("Greek", "Ελληνικά"),
        LocalizedChoice.Literal("Romanian", "Română"),
        LocalizedChoice.Literal("Thai", "ไทย"),
        LocalizedChoice.Literal("Vietnamese", "Tiếng Việt"),
        LocalizedChoice.Literal("Indonesian", "Bahasa Indonesia"),
        LocalizedChoice.Literal("Ukrainian", "Українська"),
    ];
    private readonly LocalizedChoice[] _logLevelChoices =
    [
        LocalizedChoice.FromKey("Trace", "Options.LogLevel.Trace"),
        LocalizedChoice.FromKey("Debug", "Options.LogLevel.Debug"),
        LocalizedChoice.FromKey("Info", "Options.LogLevel.Info"),
        LocalizedChoice.FromKey("Warning", "Options.LogLevel.Warning"),
        LocalizedChoice.FromKey("Error", "Options.LogLevel.Error"),
        LocalizedChoice.FromKey("Critical", "Options.LogLevel.Critical"),
    ];
    private readonly LocalizedChoice[] _windowModeChoices =
    [
        LocalizedChoice.FromKey("Windowed", "Options.WindowMode.Windowed"),
        LocalizedChoice.FromKey("Borderless", "Options.WindowMode.Borderless"),
        LocalizedChoice.FromKey("Exclusive", "Options.WindowMode.Exclusive"),
    ];
    private readonly LocalizedChoice[] _themeChoices =
    [
        .. Array.ConvertAll(
            LauncherThemes.All,
            palette => LocalizedChoice.FromKey(palette.Id, $"Options.Theme.{palette.Id}")),
        LocalizedChoice.FromKey(LauncherThemes.CustomId, "Options.Theme.Custom"),
    ];
    private readonly LocalizedChoice[] _scalingModeChoices =
    [
        LocalizedChoice.FromKey("Fit", "Options.Scaling.Fit"),
        LocalizedChoice.FromKey("Cover", "Options.Scaling.Cover"),
        LocalizedChoice.FromKey("Stretch", "Options.Scaling.Stretch"),
        LocalizedChoice.FromKey("Integer", "Options.Scaling.Integer"),
    ];
    private readonly LocalizedChoice[] _overlayModeChoices =
    [
        LocalizedChoice.FromKey("Full", "Options.OverlayMode.Full"),
        LocalizedChoice.FromKey("Minimal", "Options.OverlayMode.Minimal"),
        LocalizedChoice.FromKey("TitleBar", "Options.OverlayMode.TitleBar"),
    ];
    private readonly LocalizedChoice[] _overlayCornerChoices =
    [
        LocalizedChoice.FromKey("TopLeft", "Options.OverlayCorner.TopLeft"),
        LocalizedChoice.FromKey("TopRight", "Options.OverlayCorner.TopRight"),
        LocalizedChoice.FromKey("BottomRight", "Options.OverlayCorner.BottomRight"),
        LocalizedChoice.FromKey("BottomLeft", "Options.OverlayCorner.BottomLeft"),
    ];
    private readonly LocalizedChoice[] _hdrModeChoices =
    [
        LocalizedChoice.FromKey("Auto", "Options.Hdr.Auto"),
        LocalizedChoice.FromKey("On", "Common.On"),
        LocalizedChoice.FromKey("Off", "Common.Off"),
    ];
    private readonly LocalizedChoice[] _gpuReadbackChoices =
    [
        LocalizedChoice.FromKey("Full", "Options.GpuReadbacks.Full"),
        LocalizedChoice.FromKey("Off", "Common.Off"),
    ];
    private readonly LocalizedChoice[] _binkPlaybackChoices =
    [
        LocalizedChoice.FromKey("Host", "Options.Env.BinkPlayback.Host"),
        LocalizedChoice.FromKey("Guest", "Options.Env.BinkPlayback.Guest"),
        LocalizedChoice.FromKey("Skip", "Options.Env.BinkPlayback.Skip"),
    ];

    private readonly List<GameEntry> _allGames = new();
    private readonly ObservableCollection<GameEntry> _visibleGames = new();
    private readonly LibraryTileCollection _libraryTiles;
    private readonly GameLibraryWatcher _libraryWatcher = new();
    private readonly AvaloniaList<LogLine> _consoleLines = new();
    private readonly List<LogLine> _allConsoleLines = new();
    private readonly ConcurrentQueue<(string Line, bool IsError)> _pendingLines = new();
    private readonly DispatcherTimer _consoleFlushTimer;
    private readonly DispatcherTimer _libraryLayoutTimer;
    private readonly DispatcherTimer _settingsSaveTimer;
    private readonly DispatcherTimer _environmentSliderSaveTimer;

    private GuiSettings _settings = new();
    private EmulatorProcess? _emulator;
    private ConsoleWindow? _consoleWindow;
    private GuiConsoleMirror? _consoleMirror;
    private StreamWriter? _fileLog;
    private readonly SndPreviewPlayer _sndPreview = new();
    private string? _emulatorExePath;
    private PendingLaunch? _pendingLaunch;
    private string? _runningEbootPath;
    private bool _isRunning;
    private bool _isStopping;
    private int _autoScrollTicks;
    private int _activePageIndex;
    private int _optionsSectionIndex;
    private Updater.UpdateEntry? _pendingUpdate;
    private string _updateStatusKey = Updater.IsSupported ? "Updater.Status.Ready" : "Updater.Status.Unofficial";
    private object?[] _updateStatusArgs = [BuildInfo.CommitSha ?? "dev"];

    // Discord Rich Presence state.
    private readonly long _launcherStartUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private DiscordRichPresence? _discord;
    private string? _runningGameName;
    private string? _runningGameTitleId;
    private long _runningSinceUnixSeconds;
    private int _libraryScanGeneration;
    private int _detailLoadGeneration;
    private int _backdropGeneration;
    private bool _isClosing;
    private bool _addFolderInProgress;
    private bool _isLibraryGridLayout;
    private GameEntry? _lastSelectedGame;
    private double _libraryRailRowHeight = 188;
    private double _libraryGridRowHeight = 216;
    private const double CarouselLeadingPadding = 24;
    private const double CarouselItemMargin = 12;
    private bool _carouselAnimating;
    private readonly TranslateTransform _carouselTransform = new();
    private double _carouselOffset;
    private double _carouselScrollFrom;
    private double _carouselScrollTo;
    private long _carouselScrollStartedAt;
    private bool _carouselPointerDown;
    private bool _carouselDragging;
    private Point _carouselDragStart;
    private double _carouselDragStartOffset;
    private double _carouselWheelAccumulator;

    // Bundled key art shown whenever no game-specific backdrop applies; the
    // plain window color remains the fallback when the asset fails to load.
    private Bitmap? _defaultBackdrop;

    // Controller navigation state.
    private readonly DispatcherTimer _gamepadTimer;
    private const int MaxDecodedBackgrounds = 3;
    private readonly List<GameEntry> _decodedBackgrounds = [];
    private int _folderScansInFlight;
    private HostGamepadButtons _previousPadButtons;
    private NavigationRepeat _navLeftNextAt;
    private NavigationRepeat _navRightNextAt;
    private NavigationRepeat _navUpNextAt;
    private NavigationRepeat _navDownNextAt;

    //Github http client for latest commit
    private static readonly HttpClient GithubHttpClient = CreateGithubHttpClient();
    private string? _latestCommitSha;

    private sealed record PendingLaunch(
        string EbootPath,
        string DisplayName,
        string? TitleId,
        string ConsoleLanguage,
        EffectiveLaunchSettings Settings,
        IReadOnlyDictionary<string, string?> Environment,
        GnmLoadExecRequest? LoadExec = null,
        string ConsoleModel = "PS5",
        bool WithoutSandbox = false);

    public MainWindow()
    {
        // Settings, theme and strings load before the controls are built, so the first frame
        // already shows the user's theme and language instead of raw keys.
        // Game settings an older launcher kept globally move to each game's file first.
        SettingsSplitMigration.MigrateIfNeeded();
        _settings = GuiSettings.Load();
        ApplyLauncherTheme();
        Localization.Instance.Load(_settings.Language);
        InitializeComponent();
        InitializeLocalizedChoiceBoxes();
        _libraryTiles = new LibraryTileCollection(_visibleGames);

        try
        {
            _defaultBackdrop = new Bitmap(
                AssetLoader.Open(new Uri("avares://SharpEmu.GUI/Assets/pic0.png")));
            BackdropImage.Source = _defaultBackdrop;
            BackdropImage.Opacity = 1.0;
        }
        catch (Exception)
        {
            _defaultBackdrop = null; // color background remains the fallback
        }

        GameList.ItemsSource = _libraryTiles;
        _libraryWatcher.RefreshRequested += OnLibraryRefreshRequested;
        ConsoleList.ItemsSource = _consoleLines;
        _consoleMirror = GuiConsoleMirror.Install((line, isError) =>
            _pendingLines.Enqueue((line, isError)));
        _consoleFlushTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(80),
        };
        _consoleFlushTimer.Tick += (_, _) =>
        {
            FlushPendingConsoleLines();
            MaybeAutoScroll();
        };
        _consoleFlushTimer.Start();
        _libraryLayoutTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120),
        };
        _libraryLayoutTimer.Tick += (_, _) =>
        {
            _libraryLayoutTimer.Stop();
            UpdateLibraryLayoutMetrics();
        };
        _settingsSaveTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(180),
        };
        _settingsSaveTimer.Tick += (_, _) =>
        {
            _settingsSaveTimer.Stop();
            _settings.Save();
        };
        _environmentSliderSaveTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        _environmentSliderSaveTimer.Tick += (_, _) => FlushPendingEnvironmentSliderSave();
        CarouselAddFolderButton.Click += (_, _) => StartAddFolderFromTile();
        EmptyStateAddFolderButton.Click += (_, _) => StartAddFolderFromTile();
        GameList.AddHandler(PointerPressedEvent, OnCarouselPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        GameList.AddHandler(PointerMovedEvent, OnCarouselPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        GameList.AddHandler(PointerReleasedEvent, OnCarouselPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        GameList.AddHandler(
            PointerCaptureLostEvent,
            (_, e) =>
            {
                if (ReferenceEquals(e.Source, GameList))
                {
                    EndCarouselDrag(select: false);
                }
            },
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble,
            handledEventsToo: true);
        LibraryPage.AddHandler(PointerWheelChangedEvent, OnCarouselPointerWheel, RoutingStrategies.Tunnel, handledEventsToo: true);
        GameList.SizeChanged += (_, _) =>
        {
            UpdateCarouselPadding();
            Dispatcher.UIThread.Post(() => AnchorCarouselSelection(animate: false), DispatcherPriority.Loaded);
        };

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        TitleBar.DoubleTapped += OnTitleBarDoubleTapped;
        MinimizeButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaximizeButton.Click += (_, _) => ToggleMaximized();
        CloseButton.Click += (_, _) => Close();
        Opened += (_, _) =>
        {
            // Some compositors ignore the initial maximized state while a
            // frameless native window is still being created.
            if (WindowState == WindowState.Normal)
            {
                WindowState = WindowState.Maximized;
            }

            UpdateWindowChromeState();
        };
        UpdateWindowChromeState();
        GameList.SelectionChanged += (_, _) => OnGameListSelectionChanged();
        GameList.DoubleTapped += OnGameListDoubleTapped;
        GameList.Tapped += OnGameListTapped;
        GameList.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter && !args.Handled)
            {
                args.Handled = true;
                LaunchSelected();
            }
        };
        SearchBox.TextChanged += (_, _) => RefreshVisibleGames();
        ConsoleSearchBox.TextChanged += (_, _) => RefreshVisibleConsoleLines();
        InitializeLibraryToolbar();
        LaunchButton.Click += (_, _) =>
        {
            if (_isRunning)
            {
                StopEmulator();
            }
            else
            {
                LaunchSelected();
            }
        };
        LaunchProButton.Click += (_, _) => LaunchSelected(proMode: true);
        ClearLogButton.Click += (_, _) => { _consoleLines.Clear(); _allConsoleLines.Clear(); };
        CopyLogButton.Click += async (_, _) => await CopyConsoleAsync();
        DetachConsoleButton.Click += (_, _) => ShowConsoleWindow();
        CloseConsoleButton.Click += (_, _) => ConsoleToggle.IsChecked = false;
        LibraryTabButton.Click += (_, _) => SetActivePage(0);
        OptionsTabButton.Click += (_, _) => SetActivePage(1);
        TrophiesTabButton.Click += (_, _) => OpenTrophyHub();
        TitleMusicVolumeSlider.ValueChanged += (_, _) =>
        {
            _settings.TitleMusicVolume = TitleMusicVolumeSlider.Value / 100.0;
            _sndPreview.Volume = _settings.TitleMusicVolume;
            UpdateTitleMusicControls();
            _settingsSaveTimer.Stop();
            _settingsSaveTimer.Start();
        };
        LibraryPage.SizeChanged += (_, _) => ScheduleLibraryLayoutMetricsUpdate();
        LibrarySelectedDetails.SizeChanged += (_, _) => UpdateLibraryMinimumHeight();
        MainContent.SizeChanged += (_, _) => ClampEmbeddedConsoleHeight();
        ConsoleToggle.IsCheckedChanged += (_, _) => UpdateEmbeddedConsoleVisibility();
        WireOptionsNavigation();
        WireGameOptions();
        BuildEnvironmentSettingRows();
        BuildScopedRows();
        InitializeControllerMapping();
        HideUnsupportedPlatformOptions();
        InitializeOptionGroupDividers();

        // The settings page edits _settings live, so a launch started while
        // it is open already uses the new values.
        OverrideLogFileToggle.IsCheckedChanged += (_, _) =>
        {
            _settings.OverrideLogFile = OverrideLogFileToggle.IsChecked == true;
            ScheduleSettingsSave();
        };
        TitleMusicToggle.IsCheckedChanged += (_, _) =>
        {
            _settings.PlayTitleMusic = TitleMusicToggle.IsChecked == true;
            OnTitleMusicSettingChanged();
            _settings.Save();
        };
        DiscordToggle.IsCheckedChanged += (_, _) =>
        {
            _settings.DiscordRichPresence = DiscordToggle.IsChecked == true;
            UpdateDiscordPresence();
            ScheduleSettingsSave();
        };
        AutoUpdateToggle.IsCheckedChanged += (_, _) =>
        {
            _settings.CheckForUpdatesOnStartup = AutoUpdateToggle.IsChecked == true;
            ScheduleSettingsSave();
        };
        SandboxRow.IsVisible = OperatingSystem.IsWindows();
        SandboxToggle.IsCheckedChanged += (_, _) => OnSandboxToggleChanged();
        SandboxCleanupRow.IsVisible = OperatingSystem.IsWindows();
        SandboxCleanupButton.Click += (_, _) => OnSandboxCleanupClicked();
        InitializeThemeControls();
        ConsoleLanguageBox.SelectionChanged += (_, _) =>
        {
            _settings.ConsoleLanguage = SelectedComboText(ConsoleLanguageBox, "EnglishUS");
            ScheduleSettingsSave();
        };
        InitializePssrControls();
        InitializeHomebrewControls();
        PortableDataToggle.IsCheckedChanged += (_, _) =>
        {
            var enabled = PortableDataToggle.IsChecked == true;
            if (!SharpEmu.Libs.SharpEmuPaths.SetPortableMarker(enabled))
            {
                // Read-only executable directory: revert the switch, the
                // marker could not be written.
                PortableDataToggle.IsChecked = !enabled;
            }
        };
        UpdateButton.Click += async (_, _) => await OpenUpdateDialogAsync(
            BuildInfo.Channel == BuildChannel.Nightly ? BuildChannel.Nightly : BuildChannel.Release);
        UpdateNoticeButton.Click += async (_, _) => await OpenUpdateDialogAsync(
            _pendingUpdate?.Channel ?? BuildChannel.Release);
        SelectLogFilePathButton.Click += async (_, _) => await SelectLogFilePathAsync();
        OpenLogsFolderButton.Click += (_, _) => OpenLogsFolder();
        DefaultProfileBox.TextChanged += (_, _) =>
        {
            _settings.DefaultProfile = GuiSettings.NormalizeDefaultProfile(DefaultProfileBox.Text);
            ScheduleSettingsSave();
        };
        GnmTrophyKeyBox.TextChanged += (_, _) =>
        {
            var valid = GnmTrophyPackageReader.TryNormalizeKey(GnmTrophyKeyBox.Text, out var key);
            GnmTrophyKeyError.IsVisible = !valid;
            if (valid)
            {
                _settings.GnmTrophyKey = key;
                GnmTrophyPackageReader.Configure(key);
                LoadTrophyTestCatalog();
                ScheduleSettingsSave();
            }
        };
        LanguageBox.SelectionChanged += (_, _) => OnLanguageChanged();

        GameList.AddHandler(ContextRequestedEvent, OnGameContextRequested, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        CtxLaunch.Click += (_, _) => LaunchSelected();
        CtxLaunchPro.Click += (_, _) => LaunchSelected(proMode: true);
        CtxLaunchVariables.Click += async (_, _) => await LaunchWithVariablesAsync();
        CtxCreateShortcut.Click += async (_, _) => await CreateSelectedGameShortcutAsync();
        CtxOpenFolder.Click += (_, _) => OpenSelectedGameFolder();
        CtxCopyPath.Click += async (_, _) => await CopySelectedGamePathAsync();
        CtxCopyTitleId.Click += async (_, _) =>
            await CopyToClipboardAsync((GameList.SelectedItem as GameEntry)?.TitleId);
        CtxGameSettings.Click += (_, _) => OpenSelectedGameSettings();
        CtxPatches.Click += async (_, _) => await OpenSelectedGamePatchesAsync();
        CtxAddons.Click += async (_, _) => await OpenSelectedGameAddonsAsync();
        CtxMods.Click += async (_, _) => await OpenSelectedGameModsAsync();
        CtxTrophies.Click += (_, _) => OpenSelectedGameTrophies();
        InitializeTrophies();
        CtxRemove.Click += (_, _) => RemoveSelectedFromLibrary();
        CtxPackZar.Click += async (_, _) => await PackSelectedAsZarAsync();
        CtxInstallPkg.Click += async (_, _) => await InstallSelectedPkgAsync();

        Opened += async (_, _) => await OnOpenedAsync();
        Closing += async (_, args) =>
        {
            if (Sheets.Top is InstallProgressDialog installer && !installer.Installation.IsCompleted)
            {
                args.Cancel = true;
                installer.RequestCancel();
                await installer.Installation;
                if (!_isClosing)
                {
                    Close();
                }

                return;
            }

            BeginWindowClosing();
        };
        Closed += (_, _) => CompleteWindowClosing();

        SdlLauncherGamepad.EnsureStarted();
        ShowVersion();
        PopulateLanguageBox();
        ApplyLocalization();
        ApplySettingsToControls();
        SeedLibraryFromCache();
        FillScreenBeforeShowing();
        InitializeController();
        InitializeLaunchCard();
        Sheets.Covered = MainContent;
        foreach (var viewer in OptionsSectionPanels().Concat(GameOptionsSectionPanels()).OfType<ScrollViewer>()
                     .Append(OptionsNavScroll).Append(GameOptionsNavScroll))
        {
            EdgeFade.Attach(viewer);
        }
        _gamepadTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _gamepadTimer.Tick += (_, _) => PollGamepad();
        _gamepadTimer.Start();


        GithubButton.Click += (_, _) =>
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = ProjectLinks.RepositoryUrl,
                UseShellExecute = true
            });
        };

        DiscordButton.Click += (_, _) =>
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://discord.com/invite/zdTuUU9Uwn",
                UseShellExecute = true
            });
        };

        LatestCommitHashText.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_latestCommitSha))
            {
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = ProjectLinks.CommitUrl(_latestCommitSha),
                UseShellExecute = true
            });
        };
    }

    private void ScheduleSettingsSave()
    {
        _settingsSaveTimer.Stop();
        if (!_isClosing) _settingsSaveTimer.Start();
    }

    /// <summary>
    /// Switches between the Library and Options pages. Also reachable via
    /// the gamepad's shoulder buttons (LB/RB, L1/R1) from <see cref="PollGamepad"/>.
    /// </summary>
    private void SetActivePage(int index)
    {
        if (index == _activePageIndex)
        {
            if (index == 0 && _isGameSettingsOpen)
            {
                CloseGameSettings();
            }

            return;
        }

        if (_activePageIndex == 1)
        {
            DetachGlobalGameSettings();
            _settings.Save(); // leaving the Options page
        }

        if (_isGameSettingsOpen)
        {
            CloseGameSettings(restoreLibrary: false);
        }

        var previousPage = _activePageIndex;
        _activePageIndex = index;
        SetActiveClass(LibraryTabButton, index == 0);
        SetActiveClass(OptionsTabButton, index == 1);
        SetActiveClass(TrophiesTabButton, index == 2);
        MovePageTabThumb(animate: true);
        TrophyPageHost.IsVisible = index == 2;
        LibraryPage.IsVisible = index == 0;
        LibraryToolbar.IsVisible = index == 0;
        OptionsPageSurface.IsVisible = index is 1 or 2;
        TrophyBackdropHost.IsVisible = index == 2;
        OptionsBackdrop.IsVisible = index == 1;
        if (index == 1)
        {
            OptionsBackdrop.Show(null);
            AttachGlobalGameSettings();
        }
        OptionsPage.IsVisible = index == 1;
        AnimatePageChange(previousPage, index);
        UpdateEmbeddedConsoleVisibility();

        if (index == 1)
        {
            Dispatcher.UIThread.Post(
                () => SetOptionsNavigationIndicator(_optionsSectionIndex, animate: false),
                DispatcherPriority.Loaded);
        }
        else
        {
            FocusLibrarySelection();
        }
    }

    private void SetLibraryLayout(bool grid)
    {
        _isLibraryGridLayout = grid;
        var selectedTile = GameList.SelectedItem;
        _libraryTiles.IncludeAddFolderTile = true;
        if (selectedTile is GameEntry && !ReferenceEquals(GameList.SelectedItem, selectedTile))
        {
            GameList.SelectedItem = selectedTile;
        }

        CarouselAddFolderButton.IsVisible = false;
        SetClass(GameList, "gridLayout", grid);
        UpdateCarouselPadding();
        SetClass(LibrarySelectedDetails, "gridLayout", grid);
        LibraryPage.Margin = new Thickness(0, 6, 0, 0);
        UpdateLibraryLayoutMetrics();
        UpdateLibraryLayoutButton();

        if (GameList.SelectedItem is { } selected)
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    GameList.ScrollIntoView(selected);
                    AnchorCarouselSelection(animate: false);
                },
                DispatcherPriority.Loaded);
        }
    }

    private void UpdateLibraryLayoutMetrics()
    {
        var metrics = LibraryLayoutMetrics.Calculate(
            LibraryPage.Bounds.Width,
            _settings.LibraryTileScale,
            rail: !_isLibraryGridLayout);
        Resources["LibraryCoverSize"] = metrics.CoverSize;
        Resources["LibraryTileWidth"] = metrics.ItemWidth;
        Resources["LibraryRailItemHeight"] = metrics.RailItemHeight;
        Resources["LibraryGridItemHeight"] = metrics.GridItemHeight;
        Resources["LibraryCoverSizeSelected"] = metrics.SelectedCoverSize;
        Resources["LibraryTileWidthSelected"] = metrics.SelectedItemWidth;
        Resources["LibraryRailItemHeightSelected"] = metrics.SelectedRailItemHeight;
        _libraryRailRowHeight = metrics.SelectedRailItemHeight + 16 + 48;
        _libraryGridRowHeight = metrics.GridItemHeight + 16;
        UpdateCarouselPadding();
        Dispatcher.UIThread.Post(
            () =>
            {
                UpdateCarouselPadding();
                AnchorCarouselSelection(animate: false);
            },
            DispatcherPriority.Loaded);

        GameList.MaxHeight = double.PositiveInfinity;
        UpdateLibraryMinimumHeight();
    }

    private void ScheduleLibraryLayoutMetricsUpdate()
    {
        _libraryLayoutTimer.Stop();
        _libraryLayoutTimer.Start();
    }

    private void UpdateLibraryMinimumHeight()
    {
        var detailsHeight = LibrarySelectedDetails.IsVisible
            ? LibrarySelectedDetails.DesiredSize.Height
            : 0;
        var cardRowHeight = _isLibraryGridLayout
            ? _libraryGridRowHeight
            : _libraryRailRowHeight;
        MainContent.RowDefinitions[1].MinHeight =
            LibraryPage.Margin.Top + detailsHeight + cardRowHeight;
        ClampEmbeddedConsoleHeight();
    }

    private void ChooseLibraryLayout(bool grid)
    {
        if (grid == _isLibraryGridLayout)
        {
            return;
        }

        SetLibraryLayout(grid);
        _settings.LibraryLayout = _isLibraryGridLayout ? "Grid" : "Carousel";
        _settings.Save();
    }

    private void UpdateLibraryLayoutButton()
    {
        SetActiveClass(_libraryMenu.CarouselViewButton, !_isLibraryGridLayout);
        SetActiveClass(_libraryMenu.GridViewButton, _isLibraryGridLayout);
    }

    private static void SetActiveClass(Button button, bool active) =>
        SetClass(button, "active", active);

    private static void SetClass(Control control, string className, bool active)
    {
        if (active)
        {
            if (!control.Classes.Contains(className))
            {
                control.Classes.Add(className);
            }
        }
        else
        {
            control.Classes.Remove(className);
        }
    }

    private void WireOptionsNavigation()
    {
        var buttons = OptionsNavigationButtons();
        for (var index = 0; index < buttons.Length; index++)
        {
            var section = index;
            buttons[index].Click += (_, _) => SetOptionsSection(section);
            // Moving focus onto a section selects it (console settings behaviour); the
            // selected fill follows the section, never the pointer or the focus ring.
            buttons[index].GotFocus += (_, e) =>
            {
                if (e.NavigationMethod != NavigationMethod.Pointer && section != _optionsSectionIndex)
                {
                    SetOptionsSection(section);
                }
            };
        }

        SetOptionsSection(0);
    }

    private Button[] OptionsNavigationButtons() =>
    [
        OptionsGeneralNav,
        OptionsLoggingNav,
        OptionsGraphicsNav,
        OptionsAudioNav,
        OptionsControllersNav,
        OptionsPssrNav,
        OptionsEnvironmentNav,
        OptionsLauncherNav,
        OptionsGnmModeNav,
        OptionsHomebrewNav,
        OptionsAboutNav,
    ];

    private Control[] OptionsSectionPanels() =>
    [
        OptionsGeneralPanel,
        OptionsLoggingPanel,
        OptionsGraphicsPanel,
        OptionsAudioPanel,
        OptionsControllersPanel,
        OptionsPssrPanel,
        OptionsEnvironmentPanel,
        OptionsLauncherPanel,
        OptionsGnmModePanel,
        OptionsHomebrewPanel,
        OptionsAboutPanel,
    ];

    private void SetOptionsSection(int section)
    {
        var buttons = OptionsNavigationButtons();
        var panels = OptionsSectionPanels();
        section = Math.Clamp(section, 0, buttons.Length - 1);
        _optionsSectionIndex = section;
        SetOptionsNavigationIndicator(section);

        for (var index = 0; index < buttons.Length; index++)
        {
            var active = index == section;
            SetActiveClass(buttons[index], active);
            SetOptionsPanelInteraction(panels[index], active);
        }

        if (panels[section] == OptionsLauncherPanel)
        {
            RefreshTrophyTestGames();
        }
        else if (panels[section] == OptionsHomebrewPanel)
        {
            UpdateHomebrewModuleStatus();
        }
    }

    private static void SetOptionsPanelInteraction(Control panel, bool active)
    {
        if (active)
        {
            if (!panel.Classes.Contains("active"))
            {
                panel.Classes.Add("active");
            }
        }
        else
        {
            panel.Classes.Remove("active");
        }

        panel.IsHitTestVisible = active;
        AutomationProperties.SetAccessibilityView(
            panel,
            active ? AccessibilityView.Content : AccessibilityView.Raw);
        KeyboardNavigation.SetTabNavigation(
            panel,
            active ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None);
    }

    private void SetOptionsNavigationIndicator(int section, bool animate = true)
    {
        var buttons = OptionsNavigationButtons();
        var button = buttons[Math.Clamp(section, 0, buttons.Length - 1)];
        MoveNavigationIndicator(
            OptionsNavIndicator,
            OptionsNavHost,
            button,
            section,
            animate);
    }

    private static void ConfigureNavigationIndicatorAnimation(Border indicator)
    {
        if (ElementComposition.GetElementVisual(indicator) is not { } visual)
        {
            return;
        }

        var translationAnimation = visual.Compositor.CreateVector3KeyFrameAnimation();
        translationAnimation.Duration = NavigationIndicatorAnimationDuration;
        translationAnimation.Target = nameof(CompositionVisual.Translation);
        translationAnimation.InsertExpressionKeyFrame(
            1f,
            "this.FinalValue",
            new CubicEaseOut());

        var animations = visual.Compositor.CreateImplicitAnimationCollection();
        animations[nameof(CompositionVisual.Translation)] = translationAnimation;
        visual.ImplicitAnimations = animations;
    }

    private static void MoveNavigationIndicator(
        Border indicator,
        Control host,
        Button button,
        int section,
        bool animate = true)
    {
        if (ElementComposition.GetElementVisual(indicator) is not { } visual)
        {
            return;
        }

        var targetY = button.TranslatePoint(default, host)?.Y
            ?? section * button.Bounds.Height;

        if (!animate)
        {
            visual.ImplicitAnimations = null;
            visual.StopAnimation(nameof(CompositionVisual.Translation));
        }
        else if (visual.ImplicitAnimations is null)
        {
            ConfigureNavigationIndicatorAnimation(indicator);
        }

        visual.Translation = new Vector3D(0, targetY, 0);

        if (!animate)
        {
            ConfigureNavigationIndicatorAnimation(indicator);
        }
    }

    // ---- Github http client config ----
    // This is for getting lash commit id
    private static HttpClient CreateGithubHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd("SharpEmu/1.0");
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github.sha"));

        client.DefaultRequestHeaders.Add(
            "X-GitHub-Api-Version",
            "2026-03-10");

        return client;
    }
    private async Task LoadLatestCommitAsync()
    {
        _latestCommitSha = null;
        LatestCommitHashText.Content = "Loading…";
        LatestCommitHashText.IsEnabled = false;

        try
        {
            using var response = await GithubHttpClient.GetAsync(ProjectLinks.LatestCommitApiUrl);
            var responseBody =
                (await response.Content.ReadAsStringAsync()).Trim();

            if (!response.IsSuccessStatusCode)
            {
                LatestCommitHashText.Content =
                    $"HTTP {(int)response.StatusCode}";

                ToolTip.SetTip(
                    LatestCommitHashText,
                    string.IsNullOrWhiteSpace(responseBody)
                        ? response.ReasonPhrase
                        : responseBody);

                return;
            }

            if (responseBody.Length < 7)
            {
                LatestCommitHashText.Content = "Invalid response";
                ToolTip.SetTip(LatestCommitHashText, responseBody);
                return;
            }

            // Keep the complete SHA for the URL.
            _latestCommitSha = responseBody;

            // Display only the short SHA.
            LatestCommitHashText.Content =
                responseBody[..Math.Min(7, responseBody.Length)];

            LatestCommitHashText.IsEnabled = true;

            ToolTip.SetTip(
                LatestCommitHashText,
                $"Open commit {_latestCommitSha}");
        }
        catch (TaskCanceledException ex)
        {
            LatestCommitHashText.Content = "Timeout";
            ToolTip.SetTip(LatestCommitHashText, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            LatestCommitHashText.Content = "Connection error";
            ToolTip.SetTip(LatestCommitHashText, ex.Message);
        }
        catch (Exception ex)
        {
            LatestCommitHashText.Content = "Error";
            ToolTip.SetTip(LatestCommitHashText, ex.Message);
        }
    }

    // ---- Controller navigation ----

    private void PollGamepad()
    {
        TakeInputSettingsFromGame();
        var gamepadConnected = SdlLauncherGamepad.TryGetState(out var pad);
        PollControllerMappingPage(gamepadConnected, pad);
        if (!gamepadConnected)
        {
            _previousPadButtons = HostGamepadButtons.None;
            SetGamepadConnected(false);
            return;
        }

        SetGamepadConnected(true, pad.Type);
        RefreshControllerHints();
        if ((pad.Buttons & ~_previousPadButtons) != HostGamepadButtons.None)
        {
            SetPadNavigation(true);
        }

        if (!IsActive)
        {
            // Ignore input while the launcher is in the background, e.g. the
            // game window is focused and using the same controller.
            _previousPadButtons = pad.Buttons;
            return;
        }

        if (IsNavigationPaused())
        {
            _previousPadButtons = pad.Buttons;
            return;
        }

        if (_isRunning || _isStopping)
        {
            // The controller belongs to the separate game window while a
            // session is active; Circle/B must never stop the session.
            _previousPadButtons = pad.Buttons;
            return;
        }

        if (Sheets.Top is not null)
        {
            // A sheet is modal: the shoulder buttons stay put and the pad drives the sheet.
            PollControllerPage(pad, pad.Buttons & ~_previousPadButtons);
            _previousPadButtons = pad.Buttons;
            return;
        }

        var shoulderPressed = pad.Buttons & ~_previousPadButtons;
        var shownOrder = new[] { 0, 2, 1 };
        var shown = Array.IndexOf(shownOrder, _activePageIndex);
        if ((shoulderPressed & HostGamepadButtons.L1) != 0)
        {
            ShowPageFromController(shownOrder[Math.Max(0, shown - 1)]);
        }

        if ((shoulderPressed & HostGamepadButtons.R1) != 0)
        {
            ShowPageFromController(shownOrder[Math.Min(shownOrder.Length - 1, shown + 1)]);
        }

        if (_activePageIndex != 0 || _isGameSettingsOpen)
        {
            PollControllerPage(pad, pad.Buttons & ~_previousPadButtons);
            _previousPadButtons = pad.Buttons;
            return;
        }

        var now = Environment.TickCount64;
        var left = (pad.Buttons & HostGamepadButtons.Left) != 0 || pad.LeftX < 64;
        var right = (pad.Buttons & HostGamepadButtons.Right) != 0 || pad.LeftX > 192;

        if (ShouldNavigate(left, ref _navLeftNextAt, now))
        {
            MoveSelection(-1, fromPad: true);
        }

        if (ShouldNavigate(right, ref _navRightNextAt, now))
        {
            MoveSelection(1, fromPad: true);
        }

        if (_isLibraryGridLayout)
        {
            var up = (pad.Buttons & HostGamepadButtons.Up) != 0 || pad.LeftY < 64;
            var down = (pad.Buttons & HostGamepadButtons.Down) != 0 || pad.LeftY > 192;
            var rowStep = LibraryRowStep();

            if (ShouldNavigate(up, ref _navUpNextAt, now))
            {
                MoveSelection(-rowStep, fromPad: true);
            }

            if (ShouldNavigate(down, ref _navDownNextAt, now))
            {
                MoveSelection(rowStep, fromPad: true);
            }
        }

        var pressed = pad.Buttons & ~_previousPadButtons;
        if ((pressed & HostGamepadButtons.Cross) != 0)
        {
            if (_visibleGames.Count == 0)
            {
                StartAddFolderFromTile();
            }
            else
            {
                LaunchSelected();
            }
        }

        if ((pressed & HostGamepadButtons.Triangle) != 0 && _visibleGames.Count > 0)
        {
            OpenSelectedGameSettings();
        }

        if ((pressed & HostGamepadButtons.Square) != 0)
        {
            OpenLibraryMenu();
        }

        _previousPadButtons = pad.Buttons;
    }

    /// <summary>
    /// Edge-triggered with hold-to-repeat: fires on press, then repeats
    /// after 300ms, speeding up from 60ms to one step per frame while held.
    /// </summary>
    private static bool ShouldNavigate(bool held, ref NavigationRepeat repeat, long now)
    {
        if (!held)
        {
            repeat = default;
            return false;
        }

        if (repeat.NextAt == 0)
        {
            repeat = new NavigationRepeat(now + 300, now);
            return true;
        }

        if (now >= repeat.NextAt)
        {
            var interval = Math.Max(16, 60 - (now - repeat.HeldSince - 300) / 15);
            repeat = repeat with { NextAt = now + interval };
            return true;
        }

        return false;
    }

    private record struct NavigationRepeat(long NextAt, long HeldSince);

    private int LibraryRowStep()
    {
        if (GameList.ContainerFromIndex(0) is not { } first)
        {
            return 1;
        }

        var top = first.Bounds.Top;
        var columns = 1;
        for (var index = 1; index < _libraryTiles.Count; index++)
        {
            if (GameList.ContainerFromIndex(index) is not { } container ||
                Math.Abs(container.Bounds.Top - top) > 0.5)
            {
                break;
            }

            columns++;
        }

        return columns;
    }

    private void MoveSelection(int delta, bool fromPad = false)
    {
        var index = GameList.SelectedIndex < 0
            ? 0
            : Math.Clamp(GameList.SelectedIndex + delta, 0, _libraryTiles.Count - 1);
        GameList.SelectedIndex = index;
        GameList.ScrollIntoView(index);
        if (GameList.IsKeyboardFocusWithin && GameList.ContainerFromIndex(index) is { } container)
        {
            container.Focus(fromPad ? NavigationMethod.Directional : NavigationMethod.Unspecified);
        }
    }

    private async Task OnOpenedAsync()
    {
        ReportGuiRenderer();
        LocateEmulator();
        UpdateDiscordPresence();
        _ = LoadLatestCommitAsync();

        if (_settings.CheckForUpdatesOnStartup)
        {
            _ = CheckForUpdatesAsync();
        }

        FocusLibrarySelection();
        await RescanLibraryAsync();
        FocusLibrarySelection();
    }

    private void ShowVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        var display = version is not null ? $"v{version.ToString(3)}" : "v0.0.1";
        display += BuildInfo.CommitSha is null
            ? " · dev"
            : BuildInfo.IsOfficialRelease
                ? $" · {BuildInfo.CommitSha}"
                : $" · UNOFFICIAL {BuildInfo.CommitSha}";
        VersionText.Text = display;
        Title = $"SharpEmu {display}";
        ToolTip.SetTip(VersionText, BuildInfo.Banner);
    }

    // The window opens maximized; giving it the screen's size up front keeps it from first
    // appearing at its 1280x820 design size and then growing.
    private void FillScreenBeforeShowing()
    {
        if (Screens.Primary is not { } screen)
        {
            return;
        }

        var area = screen.WorkingArea;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = area.Position;
        Width = area.Width / screen.Scaling;
        Height = area.Height / screen.Scaling;
    }

    private void ReportGuiRenderer()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var angle = Process.GetCurrentProcess().Modules
                .Cast<ProcessModule>()
                .Any(static module => string.Equals(module.ModuleName, "av_libglesv2.dll", StringComparison.OrdinalIgnoreCase));
            AppendConsoleLine(
                angle ? "[GUI] Renderer: GPU (ANGLE/Direct3D)" : "[GUI] Renderer: software (ANGLE not loaded)",
                angle ? DimLineBrush : WarningLineBrush);
        }
        catch (Exception)
        {
        }
    }

    private void FocusLibrarySelection()
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (_activePageIndex != 0 || _isGameSettingsOpen)
                {
                    return;
                }

                if (GameList.SelectedIndex < 0 && _visibleGames.Count > 0)
                {
                    GameList.SelectedIndex = 0;
                }

                AnchorCarouselSelection(animate: false);
                var method = _gamepadConnected ? NavigationMethod.Directional : NavigationMethod.Unspecified;
                if (_visibleGames.Count == 0)
                {
                    EmptyStateAddFolderButton.Focus(method);
                }
                else if (GameList.SelectedIndex >= 0 && GameList.ContainerFromIndex(GameList.SelectedIndex) is { } container)
                {
                    container.Focus(method);
                }
                else
                {
                    GameList.Focus(method);
                }
            },
            DispatcherPriority.Loaded);
    }

    private void PopulateLanguageBox()
    {
        var languages = Localization.Instance.DiscoverLanguages();
        LanguageBox.ItemsSource = languages;
        LanguageBox.SelectedItem = languages.FirstOrDefault(language =>
            string.Equals(language.Code, _settings.Language, StringComparison.OrdinalIgnoreCase))
            ?? languages.FirstOrDefault();
    }

    private void OnLanguageChanged()
    {
        if (LanguageBox.SelectedItem is not LanguageInfo language)
        {
            return;
        }

        _settings.Language = language.Code;
        Localization.Instance.Load(language.Code);
        ApplyLocalization();
        ScheduleSettingsSave();
    }

    /// <summary>
    /// Recomputes localized strings that also depend on runtime state.
    /// Static labels update automatically through XAML bindings.
    /// </summary>
    private void ApplyLocalization()
    {
        RefreshOptionsNavigationLabels();
        RefreshLocalizedChoices();
        UpdateLogFilePathText();
        RefreshUpdateText();
        RefreshVisibleGames();
        UpdateEmptyStateTexts();
        UpdateLibraryLayoutButton();
        UpdateTitleMusicControls();
        RebuildInputDeviceChoices();
        if (_isGameSettingsOpen || _globalGameSettingsAttached)
        {
            UpdateGameCustomEnvironmentSummary();
            UpdateScopeBadges();
        }

        AutomationProperties.SetName(TitleMusicVolumeSlider, Localization.Instance.Get("Library.Music.Volume"));
        UpdateRunButtons();
    }

    private void RefreshOptionsNavigationLabels()
    {
        var localization = Localization.Instance;
        SetOptionsNavigationLabel(
            OptionsGeneralNav,
            OptionsGeneralNavLabel,
            localization.Get("Options.General"));
        SetOptionsNavigationLabel(
            OptionsLoggingNav,
            OptionsLoggingNavLabel,
            localization.Get("Options.Section.Logging"));
        SetOptionsNavigationLabel(
            OptionsLauncherNav,
            OptionsLauncherNavLabel,
            localization.Get("Options.Section.Launcher"));
        SetOptionsNavigationLabel(
            OptionsAboutNav,
            OptionsAboutNavLabel,
            localization.Get("Options.About"));
        SetOptionsNavigationLabel(OptionsGnmModeNav, OptionsGnmModeNavLabel, "GnmMode");
    }

    private static void SetOptionsNavigationLabel(Button button, TextBlock label, string value)
    {
        var navigationLabel = SectionNavigationLabel(value);
        label.Text = navigationLabel;
        AutomationProperties.SetName(button, navigationLabel);
    }

    private static string SectionNavigationLabel(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Any(char.IsLower))
        {
            return value;
        }

        var lower = value.ToLowerInvariant();
        return char.ToUpperInvariant(lower[0]) + lower[1..];
    }

    // ---- Discord Rich Presence ----

    /// <summary>
    /// Publishes the launcher state to Discord: browsing while idle, the
    /// running game (with elapsed time) during emulation. No-ops when
    /// disabled or when no Discord application ID is configured.
    /// </summary>
    private void UpdateDiscordPresence()
    {
        if (!_settings.DiscordRichPresence || _settings.DiscordClientId.Length == 0)
        {
            _discord?.Dispose();
            _discord = null;
            return;
        }

        _discord ??= new DiscordRichPresence(_settings.DiscordClientId);
        if (_isRunning && _runningGameName is { } gameName)
        {
            _discord.SetPresence(
                Localization.Instance.Format("Discord.Playing", gameName),
                _runningGameTitleId,
                _runningSinceUnixSeconds);
        }
        else
        {
            // Discord does not render activities without timestamps, so the
            // browsing state carries the launcher's start time.
            var gameCount = GameVersions.Group(EnabledGames()).Count();
            var count = gameCount == 1
                ? Localization.Instance.Get("Page.GameCount.One")
                : Localization.Instance.Format("Page.GameCount.Other", gameCount);
            _discord.SetPresence(
                Localization.Instance.Get("Discord.Browsing"),
                count,
                _launcherStartUnixSeconds);
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && _isGameSettingsOpen)
        {
            CloseGameSettings();
            args.Handled = true;
            return;
        }

        if (args.Key == Key.F11 && !_isRunning)
        {
            WindowState = WindowState == WindowState.FullScreen
                ? WindowState.Maximized
                : WindowState.FullScreen;
            args.Handled = true;
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs args)
    {
        // The session runs in its own window and takes keyboard focus with
        // it, so launcher buttons no longer see game input and nothing has to
        // be swallowed here. Kept as the wired handler because the launcher
        // still needs a preview hook for its own shortcuts.
        if (args.KeyDeviceType == KeyDeviceType.Gamepad || args.Handled || Sheets.Top is not null ||
            args.Key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Enter or Key.Escape) ||
            ControllerSettings() is not { } layout ||
            FocusManager?.GetFocusedElement() is TextBox or ComboBoxItem or ComboBox { IsDropDownOpen: true })
        {
            return;
        }

        // The arrow keys drive the settings screens exactly like the D-pad. The first
        // key press only brings focus into the page (onto Launch or the current section).
        var focusedBefore = FocusManager?.GetFocusedElement();
        EnsureControllerFocus(layout.Root);
        if (!ReferenceEquals(focusedBefore, FocusManager?.GetFocusedElement()) && args.Key != Key.Escape)
        {
            args.Handled = true;
        }
        else if (SettingsControllerKey(layout, args.Key))
        {
            args.Handled = true;
        }
        else if (args.Key == Key.Escape && _isGameSettingsOpen)
        {
            CloseGameSettings();
            args.Handled = true;
        }
    }

    private void BeginWindowClosing()
    {
        if (_isClosing)
        {
            return;
        }

        FlushPendingEnvironmentSliderSave();
        _isClosing = true;
        Sheets.CloseAll();
        Interlocked.Increment(ref _libraryScanGeneration);
        Interlocked.Increment(ref _detailLoadGeneration);
        _consoleFlushTimer.Stop();
        _libraryLayoutTimer.Stop();
        _settingsSaveTimer.Stop();
        _environmentSliderSaveTimer.Stop();
        _gamepadTimer.Stop();
    }

    private void CompleteWindowClosing()
    {
        RunShutdownStep("library watcher", _libraryWatcher.Dispose);
        RememberEmbeddedConsoleHeight();
        RunShutdownStep("settings", _settings.Save);
        RunShutdownStep("SDL gamepad", SdlLauncherGamepad.Shutdown);
        RunShutdownStep("title music", _sndPreview.Stop);
        RunShutdownStep("Discord Rich Presence", () => _discord?.Dispose());
        RunShutdownStep("console window", () => _consoleWindow?.Close());
        RunShutdownStep("emulator process", () => _emulator?.Dispose());
        RunShutdownStep("executable session", DisposeLoadExecSession);
        RunShutdownStep("console mirror", () => _consoleMirror?.Dispose());
        RunShutdownStep("pending console output", FlushAllPendingConsoleLines);
        RunShutdownStep("file log", DropFileLog);
    }

    private static void RunShutdownStep(string component, Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"[GUI][WARN] Failed to clean up {component}: {exception}");
        }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual source &&
            source.FindAncestorOfType<Button>(includeSelf: true) is null &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual source &&
            source.FindAncestorOfType<Button>(includeSelf: true) is null)
        {
            ToggleMaximized();
            e.Handled = true;
        }
    }

    private void ToggleMaximized()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void UpdateMaximizeButton()
    {
        if (MaximizeGlyph is not { } glyph || MaximizeButton is not { } button)
        {
            return;
        }

        var state = GetMaximizeButtonState(WindowState);
        glyph.Text = state.Glyph;
        ToolTip.SetTip(button, state.ToolTip);
        AutomationProperties.SetName(button, state.AutomationName);
    }

    internal static WindowMaximizeButtonState GetMaximizeButtonState(WindowState windowState) =>
        windowState == WindowState.Maximized
            ? new("filter_none", "Restore", "Restore window")
            : new("crop_square", "Maximize", "Maximize window");

    private void UpdateWindowChromeState()
    {
        UpdateMaximizeButton();
        var isFullscreen = WindowState == WindowState.FullScreen;

        if (TitleBar is { } titleBar)
        {
            titleBar.IsVisible = !isFullscreen;
        }

        if (ResizeHandles is { } handles)
        {
            handles.IsVisible = CanResize && WindowState == WindowState.Normal;
        }
    }

    private void OnResizeHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState != WindowState.Normal ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            sender is not Control { Tag: string edgeName } ||
            !Enum.TryParse<WindowEdge>(edgeName, out var edge))
        {
            return;
        }

        BeginResizeDrag(edge, e);
        e.Handled = true;
    }

    // ---- Settings ----

    private void InitializeLocalizedChoiceBoxes()
    {
        ConsoleLanguageBox.ItemsSource = _consoleLanguageChoices;
        ThemeBox.ItemsSource = _themeChoices;
    }

    private void RefreshLocalizedChoices()
    {
        RefreshChoices(_consoleLanguageChoices);
        RefreshChoices(_themeChoices);
        RefreshChoices(_logLevelChoices);
        RefreshChoices(_windowModeChoices);
        RefreshChoices(_scalingModeChoices);
        RefreshChoices(_hdrModeChoices);
        RefreshChoices(_gpuReadbackChoices);
        RefreshChoices(_binkPlaybackChoices);
        RefreshChoices(_overlayModeChoices);
        RefreshChoices(_overlayCornerChoices);
        RefreshPssrChoices();
        UpdateHomebrewModuleStatus();
        RefreshEnvironmentSettingChoices();
    }

    private static void RefreshChoices(IEnumerable<LocalizedChoice> choices)
    {
        foreach (var choice in choices)
        {
            choice.Refresh(Localization.Instance);
        }
    }

    private void ApplySettingsToControls()
    {
        ConsoleLanguageBox.SelectedIndex = ChoiceIndex(
            _settings.ConsoleLanguage,
            _consoleLanguageChoices.Select(choice => choice.Value).ToArray());
        ApplyPssrSettingsToControls();
        OverrideLogFileToggle.IsChecked = _settings.OverrideLogFile;
        TitleMusicToggle.IsChecked = _settings.PlayTitleMusic;
        TitleMusicVolumeSlider.Value = _settings.TitleMusicVolume * 100.0;
        _libraryMenu.TileSizeSlider.Value = _settings.LibraryTileScale * 100.0;
        _settingsSaveTimer.Stop();
        _sndPreview.Volume = _settings.TitleMusicVolume;
        UpdateTitleMusicControls();
        TrophySoundToggle.IsChecked = _settings.TrophySound;
        TrophySound.Enabled = _settings.TrophySound;
        SetLibraryLayout(string.Equals(_settings.LibraryLayout, "Grid", StringComparison.OrdinalIgnoreCase));
        DiscordToggle.IsChecked = _settings.DiscordRichPresence;
        AutoUpdateToggle.IsChecked = _settings.CheckForUpdatesOnStartup;
        SetSandboxToggle(_settings.RunInSandbox);
        SyncThemeControls();
        DefaultProfileBox.Text = _settings.DefaultProfile;
        GnmTrophyPackageReader.Configure(_settings.GnmTrophyKey);
        GnmTrophyKeyBox.Text = _settings.GnmTrophyKey;
        PortableDataToggle.IsEnabled = SharpEmu.Libs.SharpEmuPaths.IsPortableMarkerPresent() ||
            SharpEmu.Libs.SharpEmuPaths.CanWriteExecutableDirectory();
        PortableDataToggle.IsChecked = SharpEmu.Libs.SharpEmuPaths.IsPortableMarkerPresent();
        UpdateLogFilePathText();
        _settingsSaveTimer.Stop();
    }

    private static string SelectedComboText(ComboBox comboBox, string fallback) =>
        comboBox.SelectedItem switch
        {
            LocalizedChoice { Value: var value } => value,
            string value => value,
            _ => fallback,
        };

    private static int ChoiceIndex(string value, params string[] choices)
    {
        var index = Array.FindIndex(choices, choice => string.Equals(choice, value, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? 0 : index;
    }

    private async Task OpenUpdateDialogAsync(BuildChannel tab)
    {
        var notifyNightly = _settings.NotifyNightlyUpdates;
        var result = await Sheets.ShowAsync(new UpdateDialog(_settings, ScheduleSettingsSave, tab));
        if (result is true)
        {
            SetUpdateStatus("Updater.Status.Installing");
            Close();
            return;
        }

        if (notifyNightly != _settings.NotifyNightlyUpdates && _settings.CheckForUpdatesOnStartup)
        {
            await CheckForUpdatesAsync();
        }
    }

    private async Task CheckForUpdatesAsync()
    {
        _pendingUpdate = null;
        UpdateNoticeButton.IsVisible = false;
        if (!Updater.IsSupported || BuildInfo.CommitSha is not { } currentSha)
        {
            SetUpdateStatus("Updater.Status.Unofficial");
            return;
        }

        SetUpdateStatus("Updater.Status.Checking");
        try
        {
            _pendingUpdate = await Updater.FindNewestUpdateAsync(currentSha, _settings.NotifyNightlyUpdates);
            UpdateNoticeButton.IsVisible = _pendingUpdate is not null;
            SetUpdateStatus(
                _pendingUpdate is null ? "Updater.Status.Current" : "Updater.Status.Available",
                _pendingUpdate?.Title ?? currentSha);
        }
        catch (OperationCanceledException)
        {
            SetUpdateStatus("Updater.Status.Timeout");
        }
        catch (Updater.RateLimitedException)
        {
            SetUpdateStatus("Updater.Status.RateLimited");
        }
        catch
        {
            SetUpdateStatus("Updater.Status.Failed");
        }
    }

    private void SetUpdateStatus(string key, params object?[] args)
    {
        _updateStatusKey = key;
        _updateStatusArgs = args;
        RefreshUpdateText();
    }

    private void RefreshUpdateText()
    {
        UpdateStatusText.Text = Localization.Instance.Format(_updateStatusKey, _updateStatusArgs);
        UpdateButton.Content = Localization.Instance.Get("Updater.Check");
    }

    private void UpdateLogFilePathText()
    {
        LogFilePathRow.Description = string.IsNullOrWhiteSpace(_settings.LogFilePath)
            ? Localization.Instance.Get("Options.LogFilePath.Default")
            : _settings.LogFilePath;
    }

    /// <summary>
    /// The folder the emulator writes its logs, traces and dumps to: user/logs under the user
    /// data root (next to the executable when portable, the XDG data directory on Linux,
    /// %APPDATA% on Windows), which the emulator child resolves the same way.
    /// </summary>
    private static string EmulatorLogsRoot() =>
        Path.Combine(SharpEmu.Libs.SharpEmuPaths.DataRoot, "user", "logs");

    /// <summary>
    /// Shows the logs folder and how much it holds. Dumps can grow to many
    /// gigabytes, so the size is measured off the UI thread.
    /// </summary>
    private void RefreshLogsFolderText()
    {
        var root = EmulatorLogsRoot();
        LogsFolderRow.Description = root;
        _ = Task.Run(() =>
        {
            long bytes = 0;
            try
            {
                if (Directory.Exists(root))
                {
                    foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions
                             {
                                 RecurseSubdirectories = true,
                                 IgnoreInaccessible = true,
                                 AttributesToSkip = FileAttributes.ReparsePoint,
                             }))
                    {
                        bytes += file.Length;
                    }
                }
            }
            catch (Exception)
            {
                return;
            }

            Dispatcher.UIThread.Post(() => LogsFolderRow.Description =
                Localization.Instance.Format("Options.LogsFolder.Desc", root, GameEntry.FormatSize(bytes)));
        });
    }

    private void OpenLogsFolder()
    {
        OpenFolder(EmulatorLogsRoot());
    }
    private async Task SelectLogFilePathAsync()
    {
        var loc = Localization.Instance;
        SaveFilePickerResult result = await StorageProvider.SaveFilePickerWithResultAsync(new FilePickerSaveOptions
        {
            Title = loc.Get("Dialog.SaveLogFile"),
            SuggestedFileName = "SharpEmuLog",
            DefaultExtension = "log",
            FileTypeChoices =
                [
                    new FilePickerFileType(loc.Get("Dialog.PlainTextFiles")) { Patterns = ["*.txt"] },
                    new FilePickerFileType(loc.Get("Dialog.LogFiles")) { Patterns = ["*.log"] }
                ]
        });

        if (result.File is not null)
        {
            _settings.LogFilePath = result.File.Path.LocalPath;
            UpdateLogFilePathText();
            ScheduleSettingsSave();
        }
    }

    // ---- Emulator discovery ----

    private void LocateEmulator()
    {
        var exeName = OperatingSystem.IsWindows() ? "SharpEmu.exe" : "SharpEmu";
        var baseDirectory = AppContext.BaseDirectory;
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_settings.EmulatorPath))
        {
            candidates.Add(_settings.EmulatorPath);
        }

        // The GUI and CLI share one executable. The selected path is the
        // isolated child executable and also defines the portable data root.
        if (Environment.ProcessPath is { } selfPath &&
            Path.GetFileNameWithoutExtension(selfPath).Equals("SharpEmu", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(selfPath);
        }

        candidates.Add(Path.Combine(baseDirectory, exeName));
        candidates.Add(Path.Combine(baseDirectory, "win-x64", exeName));
        candidates.Add(Path.Combine(baseDirectory, "..", exeName));

        _emulatorExePath = candidates.FirstOrDefault(File.Exists) is { } found
            ? Path.GetFullPath(found)
            : null;

    }

    // ---- Game library ----

    private async Task AddFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Localization.Instance.Get("Dialog.ChooseGameFolder"),
            AllowMultiple = false,
        });

        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var changed = false;
        if (!_settings.GameFolders.Contains(path, GameLibraryPath.Comparer))
        {
            _settings.GameFolders.Add(path);
            changed = true;
        }

        // Adding (or re-adding) a folder is an explicit signal to restore any
        // games beneath it that were removed from the library earlier.
        var prefix = Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
        changed |= _settings.ExcludedGames.RemoveAll(excluded =>
            excluded.StartsWith(prefix, GameLibraryPath.Comparison)) > 0;

        if (changed)
        {
            _settings.Save();
        }

        await RescanLibraryAsync(addingFolder: true);
    }

    private void OnLibraryRefreshRequested(object? sender, EventArgs args)
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!_isClosing)
                {
                    _ = RescanLibraryFromWatcherAsync();
                }
            },
            DispatcherPriority.Background);
    }

    private async Task RescanLibraryFromWatcherAsync()
    {
        try
        {
            await RescanLibraryAsync(showProgress: false);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"[GUI][WARN] Automatic library refresh failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Paints the previous scan's result before the real scan starts. The
    /// scan that follows reconciles over this, so the cache only ever
    /// shortens the blank period; it never decides what the library holds.
    /// </summary>
    private void SeedLibraryFromCache()
    {
        Dispatcher.UIThread.VerifyAccess();

        if (_allGames.Count != 0)
        {
            return;
        }

        var cached = GameLibraryCache.Load(_settings.GameFolders.ToArray());
        if (cached.Count == 0)
        {
            return;
        }

        _allGames.AddRange(cached);
        RefreshVisibleGames(new HashSet<GameEntry>(cached));
        LoadGameDetailsInBackground(cached, cached);
    }

    private async Task RescanLibraryAsync(bool showProgress = true, bool addingFolder = false)
    {
        Dispatcher.UIThread.VerifyAccess();

        var scanGeneration = Interlocked.Increment(ref _libraryScanGeneration);
        var folders = _settings.GameFolders.ToArray();
        var excluded = new HashSet<string>(_settings.ExcludedGames, GameLibraryPath.Comparer);
        _libraryWatcher.Watch(folders);
        var showLoadingState = showProgress && _allGames.Count == 0;
        if (showLoadingState)
        {
            EmptyState.IsVisible = false;
            GameList.IsVisible = false;
            LoadingState.IsVisible = true;
        }
        else if (addingFolder)
        {
            ScanningIndicator.IsVisible = true;
            FadeTo(ScanningIndicator, 1, fromZero: true);
        }

        if (addingFolder)
        {
            _folderScansInFlight++;
        }

        List<GameEntry> games;
        try
        {
            games = await Task.Run(() => ScanFolders(folders, excluded));
        }
        finally
        {
            if (addingFolder && --_folderScansInFlight == 0)
            {
                ScanningIndicator.IsVisible = false;
            }
        }

        if (_isClosing || scanGeneration != Volatile.Read(ref _libraryScanGeneration))
        {
            return;
        }

        Dispatcher.UIThread.VerifyAccess();
        var known = new HashSet<GameEntry>(_allGames);
        var reconciliation = GameLibraryReconciler.Reconcile(_allGames, games);
        _allGames.Clear();
        _allGames.AddRange(reconciliation.Games);
        RefreshVisibleGames(reconciliation.BackgroundsChanged);
        LoadingState.IsVisible = false;
        LoadGameDetailsInBackground(
            reconciliation.CoversToLoad,
            showProgress
                ? reconciliation.Games
                : reconciliation.Games.Where(game => !known.Contains(game) || game.SizeBytes <= 0).ToArray());
        UpdateDiscordPresence();
        GameLibraryCache.Save(folders, reconciliation.Games);
    }

    /// <summary>
    /// Enriches games off the UI thread — decodes cover art and totals each
    /// game's install folder size — posting results back as they become
    /// ready. A newer scan invalidates older loads.
    /// </summary>
    private void LoadGameDetailsInBackground(
        IReadOnlyList<GameEntry> coversToLoad,
        IReadOnlyList<GameEntry> gamesToMeasure)
    {
        var generation = ++_detailLoadGeneration;
        coversToLoad = coversToLoad
            .Concat(_allGames.Where(game => game.Cover is null && game.CoverPath is not null))
            .Distinct()
            .ToArray();
        var shortcutArt = _allGames.Where(game => game.BackgroundPath is not null)
            .Select(game => (game.Path, game.BackgroundPath)).ToArray();
        _ = Task.Run(() =>
        {
            // Covers first: they are cheap and the most visible, so the grid
            // fills with art before the (potentially slow) size pass runs.
            foreach (var game in coversToLoad)
            {
                if (generation != _detailLoadGeneration)
                {
                    return;
                }

                var requestedCoverPath = game.CoverPath;
                if (requestedCoverPath is null)
                {
                    continue;
                }

                try
                {
                    if (GameArtCache.Load(requestedCoverPath, 312) is not { } bitmap)
                    {
                        continue;
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (generation == _detailLoadGeneration
                            && _allGames.Contains(game)
                            && string.Equals(
                                game.CoverPath,
                                requestedCoverPath,
                                StringComparison.Ordinal))
                        {
                            game.Cover = bitmap;
                        }
                        else
                        {
                            bitmap.Dispose();
                        }
                    });
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(
                        $"[GUI][WARN] Could not load cover '{requestedCoverPath}': {exception.Message}");
                }
            }

            // Upgrade existing thumbnail splashes to their lossless originals without blocking the UI.
            foreach (var (path, background) in shortcutArt)
            {
                if (generation != _detailLoadGeneration)
                    return;
                if (File.Exists(ShortcutSplashCache.PathForGame(path)))
                    ShortcutSplashCache.Prepare(path, background);
            }

            foreach (var game in gamesToMeasure)
            {
                if (generation != _detailLoadGeneration)
                {
                    return;
                }

                var size = ComputeInstallSize(game.Path);
                if (size > 0)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (generation == _detailLoadGeneration && _allGames.Contains(game))
                        {
                            game.SizeBytes = size;
                        }
                    });
                }
            }
        });
    }

    /// <summary>
    /// Totals the size of the game's install folder (the directory holding
    /// the eboot), which is far more accurate than the eboot alone.
    /// </summary>
    private static long ComputeInstallSize(string ebootPath)
    {
        // An archive, package or disk image is the whole game; the folder it sits in may hold other games.
        if (ZArchiveCache.IsMountablePath(ebootPath) || ebootPath.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return new FileInfo(ebootPath).Length;
            }
            catch (IOException)
            {
                return 0;
            }
        }

        var directory = Path.GetDirectoryName(ebootPath);
        if (directory is null)
        {
            return 0;
        }

        long total = 0;
        try
        {
            var enumeration = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
            };
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", enumeration))
            {
                total += file.Length;
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"[GUI][WARN] Could not measure game folder '{directory}': {exception.Message}");
        }

        return total;
    }

    internal static List<GameEntry> ScanFolders(IReadOnlyList<string> folders, IReadOnlySet<string> excludedPaths)
    {
        var games = new List<GameEntry>();
        var seen = new HashSet<string>(GameLibraryPath.Comparer);
        var enumeration = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            MaxRecursionDepth = 8,
        };

        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder))
            {
                continue;
            }

            try
            {
                // A game is a folder with eboot.bin, or a .zar archive, .pkg package or .exfat volume of one,
                // run in place.
                foreach (var file in Directory.EnumerateFiles(folder, "eboot.bin", enumeration)
                    .Concat(Directory.EnumerateFiles(folder, "*.zar", enumeration))
                    .Concat(Directory.EnumerateFiles(folder, "*.pkg", enumeration))
                    .Concat(Directory.EnumerateFiles(folder, "*.exfat", enumeration)))
                {
                    var fullPath = Path.GetFullPath(file);
                    if (file.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) && !GamePackage.IsPackagePath(fullPath))
                    {
                        continue;
                    }

                    if (!seen.Add(fullPath) || excludedPaths.Contains(fullPath))
                    {
                        continue;
                    }

                    if (IsLooseExecutable(fullPath) && !HasGameParameters(fullPath))
                    {
                        continue;
                    }

                    // A package that is a patch or DLC, or unreadable, stays hidden.
                    if (file.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) && !IsBasePackage(fullPath))
                    {
                        continue;
                    }

                    games.Add(CreateGameEntry(fullPath));
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(
                    $"[GUI][WARN] Could not scan game folder '{folder}': {exception.Message}");
            }
        }

        games.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        AddBundledDemo(games, excludedPaths);
        return games;
    }

    private static bool IsLooseExecutable(string path) =>
        Path.GetFileName(path).Equals("eboot.bin", StringComparison.OrdinalIgnoreCase);

    private static bool HasGameParameters(string executablePath)
    {
        var sceSys = Path.Combine(Path.GetDirectoryName(executablePath) ?? string.Empty, "sce_sys");
        return File.Exists(Path.Combine(sceSys, "param.json")) || File.Exists(Path.Combine(sceSys, "param.sfo"));
    }

    private static void AddBundledDemo(List<GameEntry> games, IReadOnlySet<string> excludedPaths)
    {
        BundledDemo.RemoveLegacyPackage(AppContext.BaseDirectory);
        var demo = BundledDemo.FindPackage(AppContext.BaseDirectory);
        if (demo is null || excludedPaths.Contains(demo))
        {
            return;
        }

        games.RemoveAll(game => string.Equals(game.Path, demo, GameLibraryPath.Comparison));
        games.Insert(0, CreateGameEntry(demo));
    }

    // True for a package of a base game; patches, DLC and unreadable PS4 packages are not listed. A PS5
    // package that cannot be read stays listed, so launching it reports why.
    private static bool IsBasePackage(string fullPath)
    {
        try
        {
            using var package = GamePackage.OpenInfo(fullPath);
            return package.IsGameApplication;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine(
                $"[GUI][WARN] Could not read package '{fullPath}': {exception.Message}");
            return Ps5PackageSource.IsPackagePath(fullPath);
        }
    }

    private static GameEntry CreateGameEntry(string fullPath)
    {
        long size = 0;
        try
        {
            size = new FileInfo(fullPath).Length;
        }
        catch (IOException exception)
        {
            Console.Error.WriteLine(
                $"[GUI][WARN] Could not inspect executable '{fullPath}': {exception.Message}");
        }

        // An archive's or package's metadata is read from its cache folder, which stands in for the game folder.
        var metadataPath = fullPath;
        if (ZArchiveCache.IsMountablePath(fullPath))
        {
            try
            {
                if (ZArchiveCache.ExtractMetadata(fullPath) is { } cacheRoot)
                {
                    metadataPath = Path.Combine(cacheRoot, "eboot.bin");
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Console.Error.WriteLine(
                    $"[GUI][WARN] Could not read archive '{fullPath}': {exception.Message}");
            }
        }

        var (title, titleId, version, supportsPs5Pro, isHomebrew) = TryReadParamJson(metadataPath);
        var compatibilityMode = title is null && titleId is null && GnmRuntime.UsesCompatibilityMode(fullPath);
        if (compatibilityMode)
            (title, titleId, version) = GnmRuntime.ReadApplicationInfo(fullPath);
        return new GameEntry(
            title ?? GameNameFor(metadataPath), titleId, version, fullPath, size,
            FindCoverFor(metadataPath), FindBackgroundFor(metadataPath), compatibilityMode,
            supportsPs5Pro: !compatibilityMode && supportsPs5Pro,
            isHomebrew: !compatibilityMode && isHomebrew);
    }

    /// <summary>
    /// Reads the game title, title id, content version, PS5 Pro support and whether it is homebrew from
    /// sce_sys/param.json next to the executable, when present.
    /// </summary>
    private static (string? Title, string? TitleId, string? Version, bool SupportsPs5Pro, bool IsHomebrew) TryReadParamJson(string ebootPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(ebootPath);
            if (directory is null)
            {
                return default;
            }

            var paramPath = Path.Combine(directory, "sce_sys", "param.json");
            if (!File.Exists(paramPath))
            {
                return default;
            }

            // ReadAllText handles a UTF-8 BOM, which JsonDocument rejects in
            // raw bytes.
            using var document = JsonDocument.Parse(File.ReadAllText(paramPath));
            var root = document.RootElement;

            string? titleId = null;
            if (root.TryGetProperty("titleId", out var idElement) && idElement.ValueKind == JsonValueKind.String)
            {
                titleId = idElement.GetString();
            }

            // contentVersion carries the installed app version
            // ("01.000.000"); masterVersion is the fallback on older dumps.
            string? version = null;
            if (root.TryGetProperty("contentVersion", out var versionElement) &&
                versionElement.ValueKind == JsonValueKind.String)
            {
                version = versionElement.GetString();
            }
            else if (root.TryGetProperty("masterVersion", out var masterElement) &&
                     masterElement.ValueKind == JsonValueKind.String)
            {
                version = masterElement.GetString();
            }

            string? title = null;
            if (root.TryGetProperty("localizedParameters", out var localized) &&
                localized.ValueKind == JsonValueKind.Object)
            {
                if (localized.TryGetProperty("defaultLanguage", out var language) &&
                    language.ValueKind == JsonValueKind.String &&
                    localized.TryGetProperty(language.GetString()!, out var defaultBlock) &&
                    defaultBlock.ValueKind == JsonValueKind.Object &&
                    defaultBlock.TryGetProperty("titleName", out var titleName) &&
                    titleName.ValueKind == JsonValueKind.String)
                {
                    title = titleName.GetString();
                }
                else
                {
                    foreach (var property in localized.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Object &&
                            property.Value.TryGetProperty("titleName", out var anyTitleName) &&
                            anyTitleName.ValueKind == JsonValueKind.String)
                        {
                            title = anyTitleName.GetString();
                            break;
                        }
                    }
                }
            }

            return (
                string.IsNullOrWhiteSpace(title) ? null : title,
                string.IsNullOrWhiteSpace(titleId) ? null : titleId,
                string.IsNullOrWhiteSpace(version) ? null : version.Trim(),
                Ps5ParamJsonReader.SupportsPs5Pro(root),
                Ps5ParamJsonReader.IsHomebrew(root));
        }
        catch (Exception)
        {
            return default;
        }
    }

    /// <summary>
    /// Finds the cover art shipped with the game: sce_sys/icon0.png next to
    /// the executable (falling back to pic0.png).
    /// </summary>
    private static string? FindCoverFor(string ebootPath)
    {
        var directory = Path.GetDirectoryName(ebootPath);
        if (directory is null)
        {
            return null;
        }

        var sceSys = Path.Combine(directory, "sce_sys");
        foreach (var candidate in new[] { "icon0.png", "pic0.png" })
        {
            var coverPath = Path.Combine(sceSys, candidate);
            if (File.Exists(coverPath))
            {
                return coverPath;
            }
        }

        return null;
    }

    /// <summary>
    /// Finds the key art shipped with the game (sce_sys/pic1.png, falling
    /// back to pic0.png), used as the window backdrop when selected.
    /// </summary>
    private static string? FindBackgroundFor(string ebootPath)
    {
        var directory = Path.GetDirectoryName(ebootPath);
        if (directory is null)
        {
            return null;
        }

        var sceSys = Path.Combine(directory, "sce_sys");
        foreach (var candidate in new[] { "pic1.png", "pic0.png" })
        {
            var backgroundPath = Path.Combine(sceSys, candidate);
            if (File.Exists(backgroundPath))
            {
                return backgroundPath;
            }
        }

        return null;
    }

    private static string GameNameFor(string ebootPath)
    {
        var directory = Path.GetDirectoryName(ebootPath);
        var name = directory is not null ? Path.GetFileName(directory) : null;
        return string.IsNullOrEmpty(name) ? Path.GetFileName(ebootPath) : name;
    }

    // ---- Game context menu ----

    private void OnGameListSelectionChanged()
    {
        // The add-folder tile is selected like a game and opens the picker only when it
        // is activated (Cross, Enter or a click); the backdrop keeps the last game's art.
        if (GameList.SelectedItem is AddFolderTile)
        {
            LibrarySelectedDetails.DataContext = null;
            LibrarySelectedDetails.IsVisible = false;
            _sndPreview.Stop();
            UpdateLibraryMinimumHeight();
            UpdateRunButtons();
        }
        else
        {
            _lastSelectedGame = GameList.SelectedItem as GameEntry;
            UpdateSelectedGame();
        }

        Dispatcher.UIThread.Post(() => AnchorCarouselSelection(animate: true), DispatcherPriority.Loaded);
    }

    private double CarouselItemStride() =>
        (Resources.TryGetValue("LibraryTileWidth", out var width) && width is double tileWidth ? tileWidth : 0) +
        CarouselItemMargin;

    private void UpdateCarouselPadding()
    {
        if (GameList.ItemsPanelRoot is not { } panel)
        {
            return;
        }

        if (_isLibraryGridLayout)
        {
            panel.ClearValue(MarginProperty);
            if (ReferenceEquals(panel.RenderTransform, _carouselTransform))
            {
                panel.RenderTransform = null;
            }

            return;
        }

        panel.Margin = new Thickness(CarouselLeadingPadding, 0, 0, 0);
        if (!ReferenceEquals(panel.RenderTransform, _carouselTransform))
        {
            panel.RenderTransform = _carouselTransform;
        }

        SetCarouselOffset(_carouselOffset);
    }

    private double MaximumCarouselOffset() =>
        Math.Max(0, (_visibleGames.Count - 1) * CarouselItemStride());

    private void SetCarouselOffset(double offset)
    {
        _carouselOffset = Math.Clamp(offset, 0, MaximumCarouselOffset());
        _carouselTransform.X = -_carouselOffset;
    }

    private void AnchorCarouselSelection(bool animate)
    {
        if (_isLibraryGridLayout || GameList.SelectedIndex < 0 || _carouselPointerDown)
        {
            return;
        }

        var target = Math.Clamp(GameList.SelectedIndex * CarouselItemStride(), 0, MaximumCarouselOffset());
        if (!animate)
        {
            _carouselAnimating = false;
            SetCarouselOffset(target);
            return;
        }

        _carouselScrollFrom = _carouselOffset;
        _carouselScrollTo = target;
        _carouselScrollStartedAt = Stopwatch.GetTimestamp();
        if (!_carouselAnimating)
        {
            _carouselAnimating = true;
            RequestAnimationFrame(OnCarouselAnimationFrame);
        }
    }

    private void OnCarouselPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_isLibraryGridLayout || !e.GetCurrentPoint(GameList).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _carouselPointerDown = true;
        _carouselDragging = false;
        _carouselDragStart = e.GetPosition(GameList);
        _carouselDragStartOffset = _carouselOffset;
    }

    private void OnCarouselPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_carouselPointerDown)
        {
            return;
        }

        var deltaX = e.GetPosition(GameList).X - _carouselDragStart.X;
        if (!_carouselDragging)
        {
            if (Math.Abs(deltaX) < 8)
            {
                return;
            }

            _carouselDragging = true;
            _carouselAnimating = false;
            _carouselDragStartOffset = _carouselOffset;
            _carouselDragStart = e.GetPosition(GameList);
            deltaX = 0;
            e.Pointer.Capture(GameList);
        }

        SetCarouselOffset(_carouselDragStartOffset - deltaX);
        e.Handled = true;
    }

    private void OnCarouselPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_carouselPointerDown)
        {
            return;
        }

        var dragged = _carouselDragging;
        EndCarouselDrag(select: true);
        if (dragged)
        {
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void EndCarouselDrag(bool select)
    {
        var dragged = _carouselDragging;
        _carouselPointerDown = false;
        _carouselDragging = false;
        if (!dragged || !select || _visibleGames.Count == 0)
        {
            if (!dragged)
            {
                AnchorCarouselSelection(animate: true);
            }

            return;
        }

        var stride = CarouselItemStride();
        var index = stride <= 0 ? 0 : (int)Math.Round(_carouselOffset / stride);
        index = Math.Clamp(index, 0, _visibleGames.Count - 1);
        if (GameList.SelectedIndex == index)
        {
            AnchorCarouselSelection(animate: true);
        }
        else
        {
            GameList.SelectedIndex = index;
        }
    }

    private void OnCarouselPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_isLibraryGridLayout || _isGameSettingsOpen || _activePageIndex != 0 || _visibleGames.Count == 0)
        {
            return;
        }

        var delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? -e.Delta.X : e.Delta.Y;
        _carouselWheelAccumulator += delta;
        while (Math.Abs(_carouselWheelAccumulator) >= 1)
        {
            var step = _carouselWheelAccumulator > 0 ? -1 : 1;
            _carouselWheelAccumulator += step;
            MoveSelection(step);
        }

        e.Handled = true;
    }

    private void OnCarouselAnimationFrame(TimeSpan frameTime)
    {
        if (!_carouselAnimating || _carouselDragging)
        {
            _carouselAnimating = false;
            return;
        }

        var progress = Math.Min(1.0, Stopwatch.GetElapsedTime(_carouselScrollStartedAt).TotalMilliseconds / 260.0);
        var eased = 1 - Math.Pow(1 - progress, 3);
        SetCarouselOffset(_carouselScrollFrom + (_carouselScrollTo - _carouselScrollFrom) * eased);
        if (progress >= 1)
        {
            _carouselAnimating = false;
            return;
        }

        RequestAnimationFrame(OnCarouselAnimationFrame);
    }

    // One click on the add-folder tile opens the picker; a game needs a double click.
    private void OnGameListTapped(object? sender, TappedEventArgs e)
    {
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item?.DataContext is AddFolderTile)
        {
            e.Handled = true;
            StartAddFolderFromTile();
        }
    }

    private void OnGameListDoubleTapped(object? sender, TappedEventArgs e)
    {
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item?.DataContext is not GameEntry)
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        LaunchSelected();
    }

    private void StartAddFolderFromTile()
    {
        if (_addFolderInProgress)
        {
            return;
        }

        _addFolderInProgress = true;
        _ = AddFolderFromTileAsync();
    }

    private async Task AddFolderFromTileAsync()
    {
        try
        {
            await AddFolderAsync();
        }
        finally
        {
            _addFolderInProgress = false;
        }
    }

    /// <summary>
    /// Selects the tile under the pointer before its context menu opens, and
    /// suppresses the menu on empty grid space.
    /// </summary>
    private void OnGameContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item?.DataContext is not GameEntry game)
        {
            e.Handled = true;
            return;
        }

        GameList.SelectedItem = game;
        CtxLaunch.IsEnabled = !_isRunning;
        CtxLaunchPro.IsVisible = game.HasProVersion &&
            !string.Equals(_settings.ConsoleModel, "PS5Pro", StringComparison.OrdinalIgnoreCase);
        CtxLaunchPro.IsEnabled = !_isRunning;
        CtxLaunchVariables.IsEnabled = !_isRunning;
        CtxCopyTitleId.IsEnabled = game.TitleId is not null;
        CtxGameSettings.IsEnabled = true;
        CtxPackZar.IsEnabled = GameVersions.PackableForGame(EnabledGames(), game).Count > 0;
        CtxInstallPkg.IsVisible = game.IsPackage;
        CtxInstallPkg.IsEnabled = !_isRunning;
        CtxTrophies.IsEnabled = !string.IsNullOrWhiteSpace(game.TitleId);
        CtxPatches.IsEnabled = !string.IsNullOrWhiteSpace(game.TitleId);
    }

    // Packs the selected game's folder into a .zar chosen by the user, beside the folder by default.
    private async Task PackSelectedAsZarAsync()
    {
        if (GameList.SelectedItem is not GameEntry selected)
        {
            return;
        }

        var versions = GameVersions.PackableForGame(EnabledGames(), selected);
        if (await SelectGameVersionAsync(versions, forPacking: selected.HasMultipleVersions) is not { } game)
        {
            return;
        }

        await PackGameAsZarAsync(game);
    }

    // Asks where to put the .zar, then packs the game's folder with the progress sheet.
    private async Task PackGameAsZarAsync(GameEntry game)
    {
        if (Path.GetDirectoryName(game.Path) is not { } gameFolder)
        {
            return;
        }

        var loc = Localization.Instance;
        var options = new FilePickerSaveOptions
        {
            Title = loc.Get("Dialog.SaveZar"),
            SuggestedFileName = SuggestedArchiveName(Path.GetFileName(gameFolder), game.TitleId, game.Version) + ".zar",
            DefaultExtension = "zar",
            FileTypeChoices = [new FilePickerFileType(loc.Get("Dialog.ZarFiles")) { Patterns = ["*.zar"] }],
        };
        if (Path.GetDirectoryName(gameFolder) is { } parent &&
            await StorageProvider.TryGetFolderFromPathAsync(parent) is { } startFolder)
        {
            options.SuggestedStartLocation = startFolder;
        }

        var file = await StorageProvider.SaveFilePickerAsync(options);
        var picked = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(picked))
        {
            return;
        }

        var destination = ArchiveDestination(picked);

        // A running game may hold files in the folder open, so it is never deleted then.
        var displayName = string.IsNullOrWhiteSpace(game.Version) ? game.Name : $"{game.Name} (v{game.Version})";
        var dialog = new ZarPackDialog(displayName, gameFolder, destination, canDeleteSource: !_isRunning);
        dialog.MuteMusicChanged += SetTitleMusicMuted;
        try
        {
            if (await Sheets.ShowAsync(dialog) is true)
            {
                AppendConsoleLine(loc.Format("Status.PackedZar", destination), SuccessLineBrush);
            }
        }
        finally
        {
            SetTitleMusicMuted(false);
        }
    }

    // A version-suffixed name such as PPSA01234-1.001 already ends in what the save dialog takes for
    // an extension, so the dialog keeps it and does not add .zar; the archive then looks like a
    // split-archive part. The extension is added here when it is missing.
    internal static string ArchiveDestination(string path) =>
        path.EndsWith(".zar", StringComparison.OrdinalIgnoreCase) ? path : path + ".zar";

    // TITLEID-version (PPSA01234-1.004): the title id differs between regions of the same game and
    // the version between updates, so each archive gets its own name and cache folder. Without a
    // title id the game folder's name stands in.
    internal static string SuggestedArchiveName(string folderName, string? titleId, string? version)
    {
        var name = string.IsNullOrWhiteSpace(titleId) ? folderName : titleId.Trim();
        var shortVersion = ShortVersion(version);
        if (shortVersion.Length > 0)
        {
            name = $"{name}-{shortVersion}";
        }

        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        return name;
    }

    // "01.004.000" reads as "1.004": the leading zeros of the major number go, and the last part
    // stays only when it is not zero. A version in another form is kept as it is.
    private static string ShortVersion(string? version)
    {
        var text = version?.Trim() ?? string.Empty;
        var parts = text.Split('.');
        if (parts.Length < 2 || !parts.All(part => part.Length > 0 && part.All(char.IsAsciiDigit)))
        {
            return text;
        }

        var major = parts[0].TrimStart('0');
        var shortened = $"{(major.Length == 0 ? "0" : major)}.{parts[1]}";
        return parts.Length > 2 && parts[2].Any(digit => digit != '0')
            ? $"{shortened}.{string.Join('.', parts[2..])}"
            : shortened;
    }

    private void SetTitleMusicMuted(bool muted)
    {
        _sndPreview.Muted = muted;
        if (!muted && WindowState != WindowState.Minimized)
        {
            _sndPreview.Resume();
        }
    }

    private async void OpenSelectedGameFolder()
    {
        if (GameList.SelectedItem is not GameEntry selected ||
            await SelectGameVersionAsync(selected) is not { } game)
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{game.Path}\"",
                    UseShellExecute = false,
                });
            }
            else if (Path.GetDirectoryName(game.Path) is { } directory)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "xdg-open",
                    Arguments = $"\"{directory}\"",
                    UseShellExecute = false,
                });
            }
        }
        catch (Exception ex)
        {
            AppendConsoleLine(
                Localization.Instance.Format("Status.CouldNotOpenFolder", ex.Message),
                WarningLineBrush);
        }
    }

    private async Task CopyToClipboardAsync(string? text)
    {
        if (string.IsNullOrEmpty(text) || Clipboard is null)
        {
            return;
        }

        await Clipboard.SetTextAsync(text);
    }

    private async Task CopySelectedGamePathAsync()
    {
        if (GameList.SelectedItem is GameEntry selected &&
            await SelectGameVersionAsync(selected) is { } game)
        {
            await CopyToClipboardAsync(game.Path);
        }
    }

    private void RemoveSelectedFromLibrary()
    {
        if (GameList.SelectedItem is not GameEntry game)
        {
            return;
        }

        var versions = GameVersions.ForGame(EnabledGames(), game);
        foreach (var version in versions)
        {
            if (!_settings.ExcludedGames.Contains(version.Path, GameLibraryPath.Comparer))
            {
                _settings.ExcludedGames.Add(version.Path);
            }
        }

        _settings.Save();
        _allGames.RemoveAll(candidate => versions.Contains(candidate));
        GameList.SelectedItem = null;
        RefreshVisibleGames();
    }

    private void RefreshVisibleGames(IReadOnlySet<GameEntry>? backgroundsChanged = null)
    {
        var query = SearchBox.Text?.Trim() ?? string.Empty;
        var selectedBefore = GameList.SelectedItem as GameEntry;
        var selectedPath = selectedBefore?.Path;
        var desired = new List<GameEntry>(_allGames.Count);

        foreach (var versions in GameVersions.Group(EnabledGames()))
        {
            var hasProVersion = versions.Any(game => game.SupportsPs5Pro);
            foreach (var version in versions)
            {
                version.SetVersionCount(versions.Count);
                version.SetHasProVersion(hasProVersion);
            }

            if (query.Length == 0 || versions.Any(game =>
                game.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                game.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (game.TitleId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)))
            {
                desired.Add(versions.FirstOrDefault(game => ReferenceEquals(game, selectedBefore)) ?? versions[0]);
            }
        }

        GameLibraryReconciler.ReconcileVisibleGames(_visibleGames, desired);

        var selectedAfter = selectedBefore is null
            ? ResolveLibrarySelection(_visibleGames, selectedPath)
            : _visibleGames.FirstOrDefault(game => GameVersions.SameGame(game, selectedBefore))
                ?? ResolveLibrarySelection(_visibleGames, selectedPath);
        if (!ReferenceEquals(GameList.SelectedItem, selectedAfter))
        {
            GameList.SelectedItem = selectedAfter;
        }

        EmptyState.IsVisible = _visibleGames.Count == 0;
        GameList.IsVisible = _visibleGames.Count != 0;
        UpdateEmptyStateTexts();

        if (!ReferenceEquals(selectedBefore, selectedAfter))
        {
            UpdateSelectedGame();
        }
        else
        {
            UpdateRunButtons();
            if (selectedAfter is not null && backgroundsChanged?.Contains(selectedAfter) == true)
            {
                _ = UpdateBackdropAsync(selectedAfter);
            }
        }
    }

    internal static GameEntry? ResolveLibrarySelection(
        IReadOnlyList<GameEntry> visibleGames,
        string? selectedPath)
    {
        var selected = selectedPath is null
            ? null
            : visibleGames.FirstOrDefault(game =>
                game.Path.Equals(selectedPath, GameLibraryPath.Comparison));
        return selected ?? visibleGames.FirstOrDefault();
    }

    /// <summary>
    /// Refreshes the empty-state title/hint from the current language and
    /// search text; a no-op while the empty state is not showing.
    /// </summary>
    private void UpdateEmptyStateTexts()
    {
        if (_visibleGames.Count != 0)
        {
            return;
        }

        var query = SearchBox.Text?.Trim() ?? string.Empty;
        var hasFilter = query.Length > 0;
        EmptyStateTitle.Text = hasFilter
            ? Localization.Instance.Get("Library.Empty.SearchTitle")
            : Localization.Instance.Get("Library.Empty.Title");
        EmptyStateHint.Text = hasFilter
            ? Localization.Instance.Format("Library.Empty.SearchHint", query)
            : Localization.Instance.Get("Library.Empty.Hint");
    }

    private void UpdateSelectedGame()
    {
        if (GameList.SelectedItem is GameEntry game)
        {
            LibrarySelectedDetails.DataContext = game;
            LibrarySelectedDetails.IsVisible = true;
            _ = UpdateBackdropAsync(game);
            PlaySelectedGamePreview(game);
        }
        else
        {
            LibrarySelectedDetails.DataContext = null;
            LibrarySelectedDetails.IsVisible = false;
            _ = UpdateBackdropAsync(null);
            _sndPreview.Stop();
        }

        UpdateLibraryMinimumHeight();
        UpdateRunButtons();
    }

    /// <summary>
    /// Loops the selected game's sce_sys/snd0.at9 preview music, console
    /// home screen style. Silent while a game is running or when disabled
    /// in the options.
    /// </summary>
    private void PlaySelectedGamePreview(GameEntry game)
    {
        if (_isRunning || !_settings.PlayTitleMusic)
        {
            return;
        }

        var directory = ZArchiveCache.IsMountablePath(game.Path)
            ? ZArchiveCache.GetCacheRoot(game.Path,
                Path.Combine(SharpEmu.Libs.SharpEmuPaths.DataRoot, "user", "zar-cache"))
            : Path.GetDirectoryName(game.Path);
        var sndPath = directory is null ? null : Path.Combine(directory, "sce_sys", "snd0.at9");
        if (sndPath is not null && File.Exists(sndPath))
        {
            _sndPreview.Play(sndPath);
        }
        else
        {
            _sndPreview.Stop();
        }
    }

    private void OnTitleMusicSettingChanged()
    {
        UpdateTitleMusicControls();
        if (!_settings.PlayTitleMusic)
        {
            _sndPreview.Stop();
        }
        else if (GameList.SelectedItem is GameEntry game)
        {
            PlaySelectedGamePreview(game);
        }
    }

    // The Options page and the library menu show the same two title-music settings.
    private void UpdateTitleMusicControls()
    {
        var volume = $"{Math.Round(_settings.TitleMusicVolume * 100)}%";
        TitleMusicVolumeValue.Text = volume;
        _libraryMenu.VolumeValue.Text = volume;
        _libraryMenu.VolumeSlider.Value = _settings.TitleMusicVolume * 100.0;
        _libraryMenu.TitleMusicSwitch.IsChecked = _settings.PlayTitleMusic;
        // Volume only matters while title music plays.
        _libraryMenu.VolumeRow.IsVisible = _settings.PlayTitleMusic;
        TitleMusicVolumeRow.IsVisible = _settings.PlayTitleMusic;
        _libraryMenu.VolumeGlyph.Text = _settings.TitleMusicVolume == 0
            ? "volume_off"
            : _settings.TitleMusicVolume < 0.5 ? "volume_down" : "volume_up";
    }

    /// <summary>Pauses the preview music while the window is minimized.</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
        {
            UpdateWindowChromeState();

            // The XAML WindowState="Maximized" assignment raises this change
            // during InitializeComponent, before named controls are wired up.
            if (WindowState == WindowState.Minimized)
            {
                _sndPreview.Pause();
            }
            else
            {
                _sndPreview.Resume();
            }
        }
    }

    /// <summary>
    /// Fades the window backdrop to the selected game's key art. The image
    /// decodes off the UI thread and is cached on the entry; a newer
    /// selection cancels the fade-in of an older one.
    /// </summary>
    private async Task UpdateBackdropAsync(GameEntry? game)
    {
        var generation = ++_backdropGeneration;
        BackdropImage.Opacity = 0;

        // The bundled key art is the primary backdrop whenever the selection
        // has no art of its own; the window color stays as the last fallback.
        void ShowDefaultBackdrop()
        {
            if (generation == _backdropGeneration && _defaultBackdrop is not null)
            {
                BackdropImage.Source = _defaultBackdrop;
                BackdropImage.Opacity = 1.0;
            }
        }

        if (game?.BackgroundPath is null)
        {
            ShowDefaultBackdrop();
            return;
        }

        if (game.Background is null)
        {
            try
            {
                var path = game.BackgroundPath;
                game.Background = await Task.Run(() => GameArtCache.Load(path, 1600));
                if (game.Background is null)
                {
                    ShowDefaultBackdrop();
                    return;
                }
            }
            catch (Exception)
            {
                ShowDefaultBackdrop(); // undecodable key art
                return;
            }
        }

        if (generation == _backdropGeneration)
        {
            BackdropImage.Source = game.Background;
            BackdropImage.Opacity = 1.0;
        }

        RetainBackground(game);
    }

    private void RetainBackground(GameEntry game)
    {
        _decodedBackgrounds.Remove(game);
        _decodedBackgrounds.Add(game);
        for (var index = 0; _decodedBackgrounds.Count > MaxDecodedBackgrounds && index < _decodedBackgrounds.Count - 1;)
        {
            var oldest = _decodedBackgrounds[index];
            if (oldest.Background is not { } bitmap || ReferenceEquals(BackdropImage.Source, bitmap))
            {
                index++;
                continue;
            }

            _decodedBackgrounds.RemoveAt(index);
            oldest.Background = null;
            bitmap.Dispose();
        }
    }

    // ---- Launching ----

    private async Task OpenFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Localization.Instance.Get("Dialog.OpenExecutable"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(Localization.Instance.Get("Dialog.PsExecutables"))
                    { Patterns = new[] { "eboot.bin", "*.bin", "*.self", "*.elf", "*.zar", "*.pkg", "*.exfat" } },
                FilePickerFileTypes.All,
            },
        });

        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
        {
            Launch(path, Path.GetFileName(path));
        }
    }

    private async void LaunchSelected(bool proMode = false)
    {
        if (!proMode && GameList.SelectedItem is AddFolderTile)
        {
            StartAddFolderFromTile();
            return;
        }

        if (_isRunning || GameList.SelectedItem is not GameEntry selected)
        {
            return;
        }

        var selection = proMode
            ? SelectGameVersionAsync(GameVersions.ProEnhancedForGame(EnabledGames(), selected))
            : SelectGameVersionAsync(selected);
        if (await selection is not { } game || (proMode && !game.SupportsPs5Pro))
        {
            return;
        }

        if (game.IsPackage && PkgZarConverter.FindPendingDestination(game.Path) is { } pending)
        {
            await ResumePendingConversionAsync(game.Path, pending);
            return;
        }

        if (await OfferRecommendedPatchesAsync(game))
        {
            Launch(game.Path, game.Name, game.TitleId, consoleModelOverride: proMode ? "PS5Pro" : null);
        }
    }

    private Task<GameEntry?> SelectGameVersionAsync(GameEntry game) =>
        SelectGameVersionAsync(GameVersions.ForGame(EnabledGames(), game));

    private async Task<GameEntry?> SelectGameVersionAsync(IReadOnlyList<GameEntry> versions, bool forPacking = false)
    {
        if (_isClosing || Sheets.Top is not null || versions.Count == 0)
        {
            return null;
        }

        var chosen = versions.Count == 1 && !forPacking
            ? versions[0]
            : await Sheets.ShowAsync(new GameVersionDialog(versions, forPacking)) as GameEntry;
        return !_isClosing && chosen is not null
            ? EnabledGames().FirstOrDefault(game => game.Path.Equals(chosen.Path, GameLibraryPath.Comparison))
            : null;
    }

    private void Launch(
        string ebootPath,
        string displayName,
        string? titleId = null,
        IReadOnlyList<string>? oneOffVariables = null,
        string? consoleModelOverride = null)
    {
        if (_isRunning || Sheets.Top is InstallProgressDialog)
        {
            return;
        }

        var game = _allGames.FirstOrDefault(entry => entry.Path.Equals(ebootPath, GameLibraryPath.Comparison));
        if (game is not null && !IsGameEnabled(game))
        {
            var reason = Localization.Instance.Get("Options.Homebrew.LaunchDisabled");
            AppendConsoleLine(reason, ErrorLineBrush);
            ShowLaunchFailed(displayName, HomebrewSupport.DisabledExitCode, reason);
            return;
        }

        var resolvedTitleId = string.IsNullOrWhiteSpace(titleId) ? game?.TitleId : titleId;
        // Compatibility-mode (GNM) executables carry their title id outside param.json.
        resolvedTitleId ??= GnmRuntime.ReadApplicationInfo(ebootPath).TitleId;
        var configuration = LaunchConfiguration.Load(ebootPath, resolvedTitleId).WithOneOff(oneOffVariables);
        var effective = configuration.Settings;
        _launchOneOffCount = oneOffVariables?.Count ?? 0;

        _sndPreview.Stop();
        _consoleLines.Clear();
        _allConsoleLines.Clear();

        DropFileLog();
        if (effective.LogToFile)
        {
            OpenFileLog(PerGameSettings.KeyFor(resolvedTitleId, ebootPath));
        }

        if (SharpEmuLog.TryParseLevel(effective.LogLevel, out var logLevel))
        {
            SharpEmuLog.MinimumLevel = logLevel;
        }

        _isRunning = true;
        _isStopping = false;
        _runningGameName = displayName;
        _runningGameTitleId = resolvedTitleId;
        _runningSinceUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        UpdateRunButtons();
        UpdateDiscordPresence();
        ShowLaunchStarting(displayName);

        _pendingLaunch = new PendingLaunch(
            Path.GetFullPath(ebootPath),
            displayName,
            _runningGameTitleId,
            _settings.ConsoleLanguage,
            effective,
            configuration.BuildEnvironment(_settings),
            ConsoleModel: consoleModelOverride ?? _settings.ConsoleModel,
            WithoutSandbox: _launchWithoutSandboxOnce);
        _launchWithoutSandboxOnce = false;

        StartPendingSession();
    }


    private void StopEmulator()
    {
        if (!_isRunning || _isStopping)
        {
            return;
        }

        HideLaunchCard();
        if (_emulator is null)
        {
            // The native host can be created a moment after Launch. Do not
            // let that delayed callback start a session the user already
            // cancelled.
            _pendingLaunch = null;
            OnEmulatorExited(0);
            return;
        }

        _isStopping = true;
        UpdateRunButtons();
        _emulator.Stop();
        _runningGameName = null;
        _runningGameTitleId = null;
        UpdateDiscordPresence();
        UpdateEmbeddedConsoleVisibility();
        Console.Error.WriteLine("[GUI][INFO] Waiting for the game process to exit.");
    }

    private void OnEmulatorExited(int exitCode)
    {
        if (TryRestartGnmSession(exitCode))
            return;
        FlushPendingConsoleLines();
        FlushAllPendingConsoleLines();
        CompileNotice.Dismiss();
        _isRunning = false;
        _isStopping = false;
        _emulator?.Dispose();
        _emulator = null;
        DisposeLoadExecSession();
        _pendingLaunch = null;
        UpdateEmbeddedConsoleVisibility();

        var meaningKey = exitCode switch
        {
            0 => "Exit.Ok",
            1 => "Exit.InvalidArguments",
            2 => "Exit.EbootNotFound",
            3 => "Exit.RuntimeException",
            4 => "Exit.EmulationError",
            -1073741819 => "Exit.EmulationError",
            HomebrewSupport.DisabledExitCode => "Options.Homebrew.LaunchDisabled",
            HomebrewSupport.MissingModuleExitCode => "Options.Homebrew.LaunchMissingModule",
            _ => "Exit.Unknown",
        };
        var stoppedByUser = exitCode == EmulatorProcess.HostStopExitCode;
        var meaning = Localization.Instance.Get(meaningKey);
        var brush = exitCode == 0 || stoppedByUser ? SuccessLineBrush : ErrorLineBrush;
        AppendConsoleLine(
            stoppedByUser
                ? "Game closed by the user."
                : Localization.Instance.Format("Launch.ProcessExited", exitCode, meaning),
            brush);
        CloseFileLogSoon();

        // With the console out of sight, a failure would otherwise pass without a word.
        if (exitCode != 0 && !stoppedByUser && !ConsolePanel.IsVisible && _consoleWindow is null)
        {
            ShowLaunchFailed(_runningGameName ?? string.Empty, exitCode, meaning);
        }
        else
        {
            HideLaunchCard();
        }

        _runningGameName = null;
        _runningGameTitleId = null;
        UpdateRunButtons();
        UpdateDiscordPresence();
    }

    private void StartPendingSession()
    {
        if (_pendingLaunch is not { } launch || _emulator is not null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_emulatorExePath))
        {
            AppendConsoleLine(Localization.Instance.Get("Launch.ExeNotFound"), ErrorLineBrush);
            OnEmulatorExited(3);
            return;
        }

        // The setting, unless this launch was chosen to run without the sandbox once; SHARPEMU_SANDBOX=0/1 still wins.
        var process = new EmulatorProcess
        {
            SandboxEnabled = _settings.RunInSandbox && !launch.WithoutSandbox,
            HomebrewModulePath = _settings.HomebrewEnabled ? HomebrewSupport.LibcPath : null,
        };
        process.OutputReceived += OnEmulatorOutput;
        process.Exited += code => Dispatcher.UIThread.Post(() => OnEmulatorExited(code));
        process.SandboxActionBlocked += () => Dispatcher.UIThread.Post(ShowSandboxBlockedWarning);

        try
        {
            var arguments = BuildEmulatorArguments(launch);
            if (GnmRuntime.UsesCompatibilityMode(launch.EbootPath, out var fixedAddress))
            {
                process.FixedAddressImage = fixedAddress;
                _loadExecSession = GnmLoadExecSession.Create(launch.EbootPath, launch.LoadExec);
                arguments.Add(GnmLoadExecSession.ArgumentPrefix + _loadExecSession.FilePath);
            }
            _activeLaunch = launch;
            _emulator = process;
            _pendingLaunch = null;
            _runningEbootPath = launch.EbootPath;
            process.Start(
                _emulatorExePath,
                arguments,
                Path.GetDirectoryName(_emulatorExePath),
                launch.Environment);
            AppendConsoleLine(
                Localization.Instance.Format("Launch.Command", launch.EbootPath),
                DimLineBrush);
        }
        catch (Exception exception)
        {
            _emulator = null;
            process.Dispose();
            AppendConsoleLine(
                Localization.Instance.Format("Launch.StartFailed", exception.Message),
                ErrorLineBrush);
            OnEmulatorExited(3);
            if (exception is SandboxVolumeException { GameProblem: { } problem })
            {
                ShowSandboxVolumeDialog(launch, problem);
            }
        }
    }

    private List<string> BuildEmulatorArguments(PendingLaunch launch) =>
        new LaunchConfiguration(launch.Settings, []).BuildArguments(
            launch.EbootPath, launch.ConsoleLanguage, launch.ConsoleModel);

    // The sandbox refused the game its first attempt to start another program: say so in the console and in a sheet.
    private async void ShowSandboxBlockedWarning()
    {
        AppendConsoleLine(Localization.Instance.Get("Sandbox.BlockedMessage"), ErrorLineBrush);
        // The game window is in front of the launcher, so the sheet alone would go unseen.
        if (OperatingSystem.IsWindows())
        {
            WindowsBalloonNotification.TryShow(
                Localization.Instance.Get("Sandbox.BlockedTitle"), Localization.Instance.Get("Sandbox.BlockedMessage"));
            if (TryGetPlatformHandle() is { } handle)
            {
                WindowsBalloonNotification.FlashTaskbarButton(handle.Handle);
            }
        }

        await Sheets.ShowAsync(new SandboxWarningDialog());
    }

    private void OnEmulatorOutput(string line, bool isError)
    {
        _pendingLines.Enqueue((line, isError));
        if (EmulatorProcess.IsWindowReadyMessage(line))
        {
            Dispatcher.UIThread.Post(OnGameWindowShown);
        }

        if (SharpEmu.Libs.Np.TrophyCatalog.TryParseUnlockLine(line, out var notice))
        {
            var ebootPath = _runningEbootPath;
            Dispatcher.UIThread.Post(() => ShowTrophyToast(notice, ebootPath));
        }

        if (SharpEmu.HLE.HostCompileStallLog.TryParse(line, out var held))
        {
            Dispatcher.UIThread.Post(() => CompileNotice.Set(held, () => _emulator?.ProcessId ?? 0));
        }
    }

    private void OpenFileLog(string? titleId)
    {
        var filePath = ResolveLogFilePath(titleId);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _fileLog = new StreamWriter(filePath, append: false) { AutoFlush = true };
            AppendConsoleLine(Localization.Instance.Format("Launch.LogFile", filePath), DimLineBrush);
        }
        catch (Exception exception)
        {
            AppendConsoleLine($"[GUI][WARN] Could not open log file: {exception.Message}", WarningLineBrush);
            DropFileLog();
        }
    }

    private string ResolveLogFilePath(string? gameKey) =>
        LaunchConfiguration.ResolveLogFilePath(_settings, gameKey, EmulatorLogsRoot());

    // A solid play or stop shape beside the label. The strings carry a ▶ or ■ text glyph for
    // places that show plain text; on the button it sat high, and the symbol font has only
    // outlined icons, so the shape is drawn and takes the button's text colour.
    private static StackPanel IconLabel(bool stop, string label) => new()
    {
        Orientation = Avalonia.Layout.Orientation.Horizontal,
        Spacing = 8,
        Children =
        {
            new PathIcon
            {
                Data = StreamGeometry.Parse(stop ? "M1,1 H11 V11 H1 Z" : "M1,0 L12,7 L1,14 Z"),
                Width = stop ? 12 : 13,
                Height = stop ? 12 : 14,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            },
            new TextBlock { Text = label.TrimStart('▶', '■', ' ', '\u00A0') },
        },
    };

    private void UpdateRunButtons()
    {
        LaunchButton.Classes.Remove("accent");
        LaunchButton.Classes.Remove("danger");

        if (_isRunning)
        {
            LaunchButton.Classes.Add("danger");
            LaunchButton.Content = _isStopping
                ? Localization.Instance.Get("Launch.Stopping")
                : IconLabel(stop: true, Localization.Instance.Get("Launch.Stop"));
            LaunchButton.IsEnabled = !_isStopping;
        }
        else
        {
            LaunchButton.Classes.Add("accent");
            LaunchButton.Content = IconLabel(stop: false, Localization.Instance.Get("Launch.Launch"));
            LaunchButton.IsEnabled = GameList.SelectedItem is GameEntry;
        }


        LaunchProButton.IsVisible = !_isRunning && GameList.SelectedItem is GameEntry { HasProVersion: true };
        GameSettingsButton.IsEnabled =
            GameList.SelectedItem is GameEntry;
        // Launch variables only mean something before a launch; hidden rather than greyed
        // while a game runs, so the row never shows a control that looks broken.
        LaunchVariablesButton.IsVisible = !_isRunning;
        LaunchVariablesButton.IsEnabled = GameList.SelectedItem is GameEntry;
        _libraryMenu.OpenFileButton.IsEnabled = !_isRunning;
        UpdateUpscalerInstallButtons();
        HomebrewInstallButton.IsEnabled = !_isRunning;
    }

    // ---- Console ----

    private void FlushPendingConsoleLines()
    {
        if (_pendingLines.IsEmpty)
        {
            return;
        }

        var incoming = new List<LogLine>();
        DrainPendingLogLines(_pendingLines, WriteFileLog,
            line => incoming.Add(new LogLine(line, BrushForLine(line))), MaxConsoleLinesPerFlush);

        FlushFileLog();

        _allConsoleLines.AddRange(incoming);

        string query = ConsoleSearchBox.Text ?? string.Empty;

        IEnumerable<LogLine> linesToAdd = incoming;
        if (!string.IsNullOrWhiteSpace(query))
        {
            linesToAdd = incoming.Where(line =>
                line.Text != null &&
                line.Text.Contains(query, StringComparison.OrdinalIgnoreCase));
        }
        _consoleLines.AddRange(linesToAdd);

        var overflow = _consoleLines.Count - MaxConsoleLines;
        while (_allConsoleLines.Count > MaxConsoleLines)
        {
            var droppedLine = _allConsoleLines[0];
            _allConsoleLines.RemoveAt(0);
            if (_consoleLines.Count > 0 && _consoleLines[0] == droppedLine)
            {
                _consoleLines.RemoveAt(0);
            }
        }

        _autoScrollTicks = 3;
    }

    private void AppendConsoleLine(string text, IBrush brush)
    {
        WriteFileLog(text);
        FlushFileLog();

        var line = new LogLine(text, brush);
        _allConsoleLines.Add(line);

        string query = ConsoleSearchBox.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(query) || (text != null && text.Contains(query, StringComparison.OrdinalIgnoreCase)))
        {
            _consoleLines.Add(line);
        }

        while (_allConsoleLines.Count > MaxConsoleLines)
        {
            var droppedLine = _allConsoleLines[0];
            _allConsoleLines.RemoveAt(0);
            if (_consoleLines.Count > 0 && _consoleLines[0] == droppedLine)
            {
                _consoleLines.RemoveAt(0);
            }
        }

        _autoScrollTicks = 3;
        MaybeAutoScroll();
    }

    private void RefreshVisibleConsoleLines()
    {
        string query = ConsoleSearchBox.Text ?? string.Empty;

        _consoleLines.Clear();

        if (string.IsNullOrWhiteSpace(query))
        {
            _consoleLines.AddRange(_allConsoleLines);
        }
        else
        {
            var filtered = _allConsoleLines.Where(line =>
                line.Text != null &&
                line.Text.Contains(query, StringComparison.OrdinalIgnoreCase));

            _consoleLines.AddRange(filtered);
        }
    }

    // ---- Console-to-file mirroring ----

    private void FlushAllPendingConsoleLines()
    {
        while (!_pendingLines.IsEmpty)
        {
            FlushPendingConsoleLines();
        }
    }

    internal static void DrainPendingLogLines(
        ConcurrentQueue<(string Line, bool IsError)> pendingLines,
        Action<string> writeLine,
        Action<string> displayLine,
        int maxLines = int.MaxValue)
    {
        for (var count = 0; count < maxLines && pendingLines.TryDequeue(out var pending); count++)
        {
            writeLine(pending.Line);
            displayLine(pending.Line);
        }
    }

    private void WriteFileLog(string text)
    {
        if (_fileLog is not { } writer)
        {
            return;
        }

        try
        {
            writer.Write('[');
            writer.Write(DateTime.Now.ToString("HH:mm:ss.fff"));
            writer.Write("] ");
            writer.WriteLine(text);
        }
        catch (Exception)
        {
            DropFileLog(); // unwritable (disk full, etc.): stop mirroring
        }
    }

    private void FlushFileLog()
    {
        try
        {
            _fileLog?.Flush();
        }
        catch (Exception)
        {
            DropFileLog();
        }
    }

    private void DropFileLog()
    {
        var writer = _fileLog;
        _fileLog = null;
        try
        {
            writer?.Dispose();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// The pipe reader threads can deliver a final burst after the exit
    /// event, so the file stays open for one more flush cycle.
    /// </summary>
    private void CloseFileLogSoon()
    {
        if (_fileLog is not { } writer)
        {
            return;
        }

        DispatcherTimer.RunOnce(() =>
        {
            if (ReferenceEquals(_fileLog, writer))
            {
                FlushAllPendingConsoleLines();
                DropFileLog();
            }
        }, TimeSpan.FromMilliseconds(400));
    }

    private void MaybeAutoScroll()
    {
        // ScrollToEnd is applied over a few flush-timer ticks because the
        // virtualizing panel re-estimates its extent after large batches, and
        // a single scroll can land short of the true end. A synchronous
        // ScrollIntoView during rapid adds is avoided entirely — it can crash
        // the panel with "Invalid Arrange rectangle".
        if (_autoScrollTicks <= 0 || AutoScrollCheck.IsChecked != true)
        {
            return;
        }

        _autoScrollTicks--;
        (ConsoleList.Scroll as ScrollViewer)?.ScrollToEnd();
    }

    private static IBrush BrushForLine(string line)
    {
        if (line.Contains("[ERROR]", StringComparison.Ordinal) ||
            line.Contains("[CRITICAL]", StringComparison.Ordinal))
        {
            return ErrorLineBrush;
        }

        if (line.Contains("[WARNING]", StringComparison.Ordinal))
        {
            return WarningLineBrush;
        }

        if (line.Contains("[INFO]", StringComparison.Ordinal))
        {
            return InfoLineBrush;
        }

        if (line.Contains("[DEBUG]", StringComparison.Ordinal) ||
            line.Contains("[TRACE]", StringComparison.Ordinal))
        {
            return DimLineBrush;
        }

        return DefaultLineBrush;
    }

    private async Task CopyConsoleAsync()
    {
        if (_consoleLines.Count == 0 || Clipboard is null)
        {
            return;
        }

        var text = string.Join(Environment.NewLine, _consoleLines.Select(line => line.Text));
        await Clipboard.SetTextAsync(text);
    }

    private void UpdateEmbeddedConsoleVisibility()
    {
        var visible = ShouldShowEmbeddedConsole(
            ConsoleToggle.IsChecked == true, _consoleWindow is not null, _activePageIndex, _isGameSettingsOpen);
        if (visible == ConsolePanel.IsVisible)
        {
            return;
        }

        if (!visible)
            RememberEmbeddedConsoleHeight();

        ConsolePanel.IsVisible = visible;
        ConsoleSplitter.IsVisible = visible;
        MainContent.RowDefinitions[2].Height = visible
            ? new GridLength(8)
            : new GridLength(0);
        MainContent.RowDefinitions[3].MinHeight = visible ? 120 : 0;
        MainContent.RowDefinitions[3].Height = visible
            ? new GridLength(Math.Min(_settings.EmbeddedConsoleHeight, MaximumEmbeddedConsoleHeight()))
            : new GridLength(0);
    }

    internal static bool ShouldShowEmbeddedConsole(
        bool requested, bool detached, int activePageIndex, bool gameOptionsOpen) =>
        requested && !detached && activePageIndex == 0 && !gameOptionsOpen;

    private void RememberEmbeddedConsoleHeight()
    {
        if (ConsolePanel.IsVisible && ConsolePanel.Bounds.Height >= 120)
            _settings.EmbeddedConsoleHeight = ConsolePanel.Bounds.Height;
    }

    private void ClampEmbeddedConsoleHeight()
    {
        if (!ConsolePanel.IsVisible)
        {
            return;
        }

        var maximumHeight = MaximumEmbeddedConsoleHeight();
        if (MainContent.RowDefinitions[3].ActualHeight > maximumHeight)
        {
            MainContent.RowDefinitions[3].Height = new GridLength(maximumHeight);
        }
    }

    private double MaximumEmbeddedConsoleHeight()
    {
        const double minimumConsoleHeight = 120;
        const double splitterHeight = 8;
        var toolbarHeight = ContentToolbar.Bounds.Height +
            ContentToolbar.Margin.Top +
            ContentToolbar.Margin.Bottom;
        return Math.Max(
            minimumConsoleHeight,
            MainContent.Bounds.Height -
            toolbarHeight -
            MainContent.RowDefinitions[1].MinHeight -
            splitterHeight);
    }

    private void ShowConsoleWindow()
    {
        if (_consoleWindow is { } window)
        {
            window.Activate();
            return;
        }

        ConsoleSearchBox.Text = string.Empty;
        ConsoleToggle.IsChecked = false;
        UpdateEmbeddedConsoleVisibility();
        _consoleWindow = new ConsoleWindow(
            _consoleLines,
            () => { _consoleLines.Clear(); _allConsoleLines.Clear(); },
            AutoScrollCheck.IsChecked == true,
            _settings);
        _consoleWindow.Closed += (_, _) =>
        {
            _consoleWindow = null;
            if (!_isClosing)
            {
                ConsoleToggle.IsChecked = true;
                UpdateEmbeddedConsoleVisibility();
            }
        };
        _consoleWindow.Show(this);
    }
}
