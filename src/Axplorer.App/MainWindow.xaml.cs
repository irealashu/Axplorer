using System.Collections.ObjectModel;
using Axplorer.App.Models;
using Axplorer.App.Services;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace Axplorer.App;

public sealed partial class MainWindow : Window
{
    private readonly AxilEngineService _engine = new();
    private readonly SettingsService _settings = new();
    private readonly ThumbnailService _thumbnails = new();
    private readonly SearchIndexService _searchIndex;
    private List<FileSystemItem> _visibleItems = [];
    private List<FileSystemItem> _splitItems = [];
    private string _splitPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private readonly ObservableCollection<BreadcrumbSegment> _breadcrumbs = [];
    private readonly List<QuickAccessItem> _quickAccess = [];
    private List<DriveItem> _drives = [];

    private ExplorerViewMode _viewMode = ExplorerViewMode.Details;
    private SortColumn _sortColumn = SortColumn.Name;
    private GroupByMode _groupBy = GroupByMode.None;
    private bool _sortAscending = true;
    private bool _showHidden;
    private bool _showFileExtensions = true;
    private bool _isGlobalIndexSearch;

    private List<string> _clipboardPaths = [];
    private bool _clipboardIsCut;
    private readonly Stack<(string Src, string Dst)> _undoMoveStack = new();

    private FileSystemWatcher? _watcher;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _watcherDebounceTimer;
    private string? _pendingWatchPath;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _transferCts;
    private bool _isUpdatingTabs;
    private bool _isDialogOpen;

    private static bool IsReadOnlyVirtualLocation(string? path) =>
        string.IsNullOrEmpty(path) ||
        path == "HOME" ||
        path == RecycleBinService.VirtualPath ||
        ZipBrowserService.IsZipVirtualPath(path);

    public MainWindow(string? initialPath = null)
    {
        InitializeComponent();
        _searchIndex = new SearchIndexService(_engine);

        // True Windows 11 Mica Alt Backdrop
        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };

        // Extended Custom TitleBar for Tabs + App Icon
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        AppWindow.Resize(new SizeInt32(1400, 860));
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "axplorer.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        var pngPath = Path.Combine(AppContext.BaseDirectory, "Assets", "axplorer.png");
        if (File.Exists(pngPath)) TitleBarBrandIcon.Source = new BitmapImage(new Uri(pngPath));

        // Bind PathBreadcrumb & save tab session on close
        PathBreadcrumb.ItemsSource = _breadcrumbs;
        Closed += (_, _) =>
        {
            SaveTabSession();
            _thumbCts?.Cancel();
            _transferCts?.Cancel();
            _engine.Dispose();
        };

        // Debounced FileSystemWatcher timer (250 ms prevents reload storms)
        _watcherDebounceTimer = DispatcherQueue.CreateTimer();
        _watcherDebounceTimer.Interval = TimeSpan.FromMilliseconds(250);
        _watcherDebounceTimer.IsRepeating = false;
        _watcherDebounceTimer.Tick += (_, _) =>
        {
            if (_pendingWatchPath is not null &&
                ActiveTab is { IsDeepSearch: false } tab &&
                string.Equals(tab.CurrentPath, _pendingWatchPath, StringComparison.OrdinalIgnoreCase))
            {
                _ = NavigateToAsync(_pendingWatchPath, recordHistory: false, recordRecent: false);
            }
        };

        // Restore persisted user preferences
        ApplySavedSettings();

        InitializeQuickAccess();
        RefreshPinnedAndRecentUI();

        RootGrid.ActualThemeChanged += (_, _) => UpdateTitleBarColors();
        UpdateTitleBarColors();

        // Restore saved tab session (or open CLI path / HOME)
        if (!string.IsNullOrWhiteSpace(initialPath))
        {
            AddNewTab(initialPath);
        }
        else if (_settings.Current.OpenTabs.Count > 0)
        {
            foreach (var t in _settings.Current.OpenTabs.Take(8))
            {
                if (t == "HOME" || Directory.Exists(t))
                    AddNewTab(t);
            }
            if (ExplorerTabs.TabItems.Count == 0) AddNewTab("HOME");
        }
        else
        {
            AddNewTab("HOME");
        }

        _ = RefreshDrivesAsync();

        // Kick off background instant search index on user folders
        var userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _searchIndex.StartBackgroundIndex(new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Path.Combine(userProf, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(userProf, "GitHub"),
            Path.Combine(userProf, "Axplorer")
        }.Concat(_settings.Current.PinnedFolders));
    }

    private void SaveTabSession()
    {
        try
        {
            _settings.Current.OpenTabs = ExplorerTabs.TabItems
                .OfType<TabViewItem>()
                .Select(t => (t.Tag as ExplorerTabState)?.CurrentPath)
                .Where(p => !string.IsNullOrEmpty(p) && !ZipBrowserService.IsZipVirtualPath(p!))
                .Cast<string>()
                .Take(8)
                .ToList();
            _settings.Save();
        }
        catch { }
    }

    private void ApplySavedSettings()
    {
        var s = _settings.Current;
        if (Enum.TryParse<ExplorerViewMode>(s.ViewMode, out var mode))
            _viewMode = mode;

        _showHidden = s.ShowHidden;
        MenuShowHidden.IsChecked = _showHidden;
        _showFileExtensions = s.ShowFileExtensions;
        MenuShowExtensions.IsChecked = _showFileExtensions;

        if (Enum.TryParse<GroupByMode>(s.GroupBy, out var grp))
            _groupBy = grp;

        BtnToggleSplit.IsChecked = s.SplitViewEnabled;
        if (s.SplitViewEnabled)
        {
            RightSplitPane.Visibility = Visibility.Visible;
            SplitPaneColumn.Width = new GridLength(1, GridUnitType.Star);
            _ = LoadSplitPaneAsync(_splitPath);
        }

        BtnToggleInspector.IsChecked = s.ShowInspector;
        InspectorPane.Visibility = s.ShowInspector ? Visibility.Visible : Visibility.Collapsed;
        InspectorColumn.Width = s.ShowInspector ? new GridLength(308) : new GridLength(0);

        RootGrid.RequestedTheme = s.Theme switch
        {
            "Dark" => ElementTheme.Dark,
            "Light" => ElementTheme.Light,
            _ => ElementTheme.Default
        };
        ThemeIcon.Glyph = RootGrid.RequestedTheme == ElementTheme.Dark ? "\uE706" : "\uE708";
        ApplyTypography(s.UiFontFamily, s.MonoFontFamily);
    }

    private static string BuildUniversalFallbackStack(string primaryFont)
    {
        var primary = string.IsNullOrWhiteSpace(primaryFont) ? "Segoe UI Variable" : primaryFont.Trim();
        return $"{primary}, Segoe UI Variable, Segoe UI, Segoe UI Emoji, Nirmala UI, Yu Gothic UI, Microsoft YaHei UI, Malgun Gothic, Arial";
    }

    private void ApplyTypography(string uiFont, string monoFont)
    {
        var uiStack = new FontFamily(BuildUniversalFallbackStack(uiFont));
        var monoStack = new FontFamily($"{(string.IsNullOrWhiteSpace(monoFont) ? "Cascadia Mono" : monoFont.Trim())}, Cascadia Mono, Consolas, Segoe UI Emoji, Nirmala UI");

        Application.Current.Resources["ContentControlThemeFontFamily"] = uiStack;
        if (InspectorTextPreview is not null) InspectorTextPreview.FontFamily = monoStack;
        if (AxilAnalysisOutput is not null) AxilAnalysisOutput.FontFamily = monoStack;
    }

    private void UpdateTitleBarColors()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var tb = AppWindow.TitleBar;
        bool isDark = RootGrid.ActualTheme == ElementTheme.Dark;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = isDark ? Colors.White : Color.FromArgb(255, 24, 24, 27);
        tb.ButtonHoverForegroundColor = isDark ? Colors.White : Colors.Black;
        tb.ButtonHoverBackgroundColor = isDark
            ? Color.FromArgb(24, 255, 255, 255)
            : Color.FromArgb(18, 0, 0, 0);
    }

    private void InitializeQuickAccess()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _quickAccess.Clear();
        AddQuickAccessIfExists("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "\uE8FC");
        AddQuickAccessIfExists("Downloads", Path.Combine(userProfile, "Downloads"), "\uE896");
        AddQuickAccessIfExists("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "\uE8A5");
        AddQuickAccessIfExists("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "\uE91B");
        AddQuickAccessIfExists("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "\uE8D6");
        AddQuickAccessIfExists("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "\uE714");
        AddQuickAccessIfExists("User Profile", userProfile, "\uE77B");

        var oneDrive = Environment.GetEnvironmentVariable("OneDrive");
        if (!string.IsNullOrWhiteSpace(oneDrive) && Directory.Exists(oneDrive))
            AddQuickAccessIfExists("OneDrive", oneDrive, "\uE753");

        if (Directory.Exists(@"\\wsl.localhost") || Directory.Exists(@"\\wsl$"))
            _quickAccess.Add(new QuickAccessItem { Name = "Linux (WSL)", Path = Directory.Exists(@"\\wsl.localhost") ? @"\\wsl.localhost" : @"\\wsl$", Glyph = "\uE756" });

        SidebarQuickAccess.ItemsSource = _quickAccess;
        HomeQuickAccessGrid.ItemsSource = _quickAccess;
    }

    private void AddQuickAccessIfExists(string name, string path, string glyph)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            _quickAccess.Add(new QuickAccessItem { Name = name, Path = path, Glyph = glyph });
    }

    private void RefreshPinnedAndRecentUI()
    {
        var pinned = _settings.Current.PinnedFolders
            .Where(Directory.Exists)
            .Select(p => new QuickAccessItem
            {
                Name = Path.GetFileName(p.TrimEnd('\\')) is { Length: > 0 } n ? n : p,
                Path = p,
                Glyph = "\uE735",
                IsPinnedCustom = true
            })
            .ToList();

        SidebarPinnedList.ItemsSource = pinned;
        SidebarPinnedSection.Visibility = pinned.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var recent = _settings.Current.RecentFolders
            .Where(Directory.Exists)
            .Select(p => new QuickAccessItem
            {
                Name = Path.GetFileName(p.TrimEnd('\\')) is { Length: > 0 } n ? n : p,
                Path = p,
                Glyph = "\uE81C"
            })
            .ToList();

        HomeRecentList.ItemsSource = recent;
        HomeRecentSection.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePinStarIcon();
    }

    private void UpdatePinStarIcon()
    {
        var path = ActiveTab?.CurrentPath;
        bool canPin = !IsReadOnlyVirtualLocation(path);
        BtnPinCurrent.IsEnabled = canPin;
        bool isPinned = canPin && _settings.IsPinned(path!);
        PinStarIcon.Glyph = isPinned ? "\uE735" : "\uE734";
        PinStarIcon.Foreground = isPinned
            ? new SolidColorBrush(Color.FromArgb(255, 245, 194, 66))
            : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    }

    private async Task RefreshDrivesAsync()
    {
        var (drives, _) = await _engine.GetDrivesAsync();
        _drives = drives;
        SidebarDrives.ItemsSource = _drives;
        HomeDrivesGrid.ItemsSource = _drives;
    }

    // ==================== TAB MANAGEMENT ====================
    private ExplorerTabState? ActiveTab => (ExplorerTabs.SelectedItem as TabViewItem)?.Tag as ExplorerTabState;

    private void AddNewTab(string initialPath)
    {
        var state = new ExplorerTabState { CurrentPath = initialPath };
        var tab = new TabViewItem
        {
            Header = state.HeaderTitle,
            Tag = state,
            IconSource = new FontIconSource { Glyph = initialPath == "HOME" ? "\uE80F" : "\uE8B7" }
        };

        _isUpdatingTabs = true;
        ExplorerTabs.TabItems.Add(tab);
        ExplorerTabs.SelectedItem = tab;
        _isUpdatingTabs = false;

        _ = NavigateToAsync(initialPath, recordHistory: false);
    }

    private void ExplorerTabs_AddTabButtonClick(TabView sender, object args) => AddNewTab("HOME");

    private void ExplorerTabs_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        if (sender.TabItems.Count <= 1) { Close(); return; }
        sender.TabItems.Remove(args.Tab);
    }

    private void ExplorerTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingTabs || ActiveTab is null) return;
        SearchBox.Text = ActiveTab.SearchQuery;
        BtnDeepSearch.IsChecked = ActiveTab.IsDeepSearch;
        _ = NavigateToAsync(ActiveTab.CurrentPath, recordHistory: false, recordRecent: false);
    }

    private void UpdateActiveTabHeader()
    {
        if (ExplorerTabs.SelectedItem is TabViewItem tvi && tvi.Tag is ExplorerTabState state)
        {
            tvi.Header = state.HeaderTitle;
            tvi.IconSource = new FontIconSource { Glyph = state.CurrentPath == "HOME" ? "\uE80F" : "\uE8B7" };
            Title = state.CurrentPath == "HOME" ? "Axplorer" : $"{state.HeaderTitle} — Axplorer";
        }
    }

    // ==================== NAVIGATION ====================
    private async Task NavigateToAsync(string path, bool recordHistory = true, bool recordRecent = true)
    {
        var tab = ActiveTab;
        if (tab is null) return;

        path = NormalizePath(path);

        if (recordHistory && !string.Equals(tab.CurrentPath, path, StringComparison.OrdinalIgnoreCase))
        {
            tab.BackStack.Push(tab.CurrentPath);
            tab.ForwardStack.Clear();
        }

        tab.CurrentPath = path;
        UpdateActiveTabHeader();
        UpdateNavigationButtons();
        UpdateBreadcrumbs(path);
        UpdatePinStarIcon();

        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        StopWatcher();

        if (path == "HOME")
        {
            RecycleBinActionBar.Visibility = Visibility.Collapsed;
            GitBranchPill.Visibility = Visibility.Collapsed;
            HomeDashboardView.Visibility = Visibility.Visible;
            DetailsViewContainer.Visibility = Visibility.Collapsed;
            FileTilesView.Visibility = Visibility.Collapsed;
            FileGridView.Visibility = Visibility.Collapsed;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
            StatusItemCount.Text = $"{_drives.Count} drives • {_quickAccess.Count} quick access";
            StatusSelection.Text = "";
            ResetInspector();
            RefreshPinnedAndRecentUI();
            await RefreshDrivesAsync();
            return;
        }

        // Native In-App Recycle Bin view!
        if (path == RecycleBinService.VirtualPath)
        {
            GitBranchPill.Visibility = Visibility.Collapsed;
            HomeDashboardView.Visibility = Visibility.Collapsed;
            _viewMode = ExplorerViewMode.Details;
            ApplyViewModeVisibility();
            RecycleBinActionBar.Visibility = Visibility.Visible;
            LoadingRing.Visibility = Visibility.Visible;
            LoadingRing.IsActive = true;
            try
            {
                var binItems = await Task.Run(() => RecycleBinService.ListRecycleBinItems(_engine), ct);
                if (ct.IsCancellationRequested) return;
                tab.AllItems = binItems;
                ApplyFilterAndSort();
                if (binItems.Count == 0)
                {
                    EmptyStateText.Text = "Recycle Bin is empty";
                    EmptyStatePanel.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                LoadingRing.IsActive = false;
                LoadingRing.Visibility = Visibility.Collapsed;
            }
            return;
        }

        RecycleBinActionBar.Visibility = Visibility.Collapsed;

        // Virtual .zip archive browsing!
        if (ZipBrowserService.IsZipVirtualPath(path))
        {
            GitBranchPill.Visibility = Visibility.Collapsed;
            HomeDashboardView.Visibility = Visibility.Collapsed;
            ApplyViewModeVisibility();
            try
            {
                var zipItems = await Task.Run(() => ZipBrowserService.ListZipEntries(path), ct);
                if (ct.IsCancellationRequested) return;
                tab.AllItems = zipItems;
                ApplyFilterAndSort();
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("Archive Error", ex.Message);
            }
            return;
        }

        if (!Directory.Exists(path))
        {
            await ShowMessageAsync("Location Not Found", $"Cannot find '{path}'.");
            return;
        }

        // Update Git branch pill asynchronously
        _ = Task.Run(() => GitStatusService.TryGetGitInfo(path), ct).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && !ct.IsCancellationRequested)
            {
                var (branch, _) = t.Result;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!string.IsNullOrEmpty(branch))
                    {
                        GitBranchText.Text = $"⎇ {branch}";
                        GitBranchPill.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        GitBranchPill.Visibility = Visibility.Collapsed;
                    }
                });
            }
        });

        if (recordRecent)
        {
            _settings.RecordRecent(path);
        }

        HomeDashboardView.Visibility = Visibility.Collapsed;
        ApplyViewModeVisibility();
        LoadingRing.Visibility = Visibility.Visible;
        LoadingRing.IsActive = true;
        EmptyStatePanel.Visibility = Visibility.Collapsed;

        try
        {
            DirectoryLoadResult result;
            if (_isGlobalIndexSearch && !string.IsNullOrWhiteSpace(tab.SearchQuery))
                result = _searchIndex.SearchInstant(tab.SearchQuery);
            else if (tab.IsDeepSearch && !string.IsNullOrWhiteSpace(tab.SearchQuery))
                result = await _engine.DeepSearchAsync(path, tab.SearchQuery, ct);
            else
                result = await _engine.ListDirectoryAsync(path, ct);

            if (ct.IsCancellationRequested) return;

            tab.AllItems = result.Items;
            tab.LastEngineMs = result.ElapsedMs;
            tab.LastEngineSource = result.EngineName;

            ApplyFilterAndSort();
            if (!tab.IsDeepSearch && !_isGlobalIndexSearch) StartWatcher(path);
        }
        catch (OperationCanceledException) { }
        finally
        {
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    private static string NormalizePath(string path)
    {
        path = path.Trim();
        if (string.IsNullOrEmpty(path) || path.Equals("HOME", StringComparison.OrdinalIgnoreCase))
            return "HOME";
        if (path.Equals(RecycleBinService.VirtualPath, StringComparison.OrdinalIgnoreCase))
            return RecycleBinService.VirtualPath;
        if (path == "~")
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        path = Environment.ExpandEnvironmentVariables(path);
        if (path.Length == 2 && path[1] == ':')
            path += "\\";
        return path;
    }

    private void UpdateNavigationButtons()
    {
        var tab = ActiveTab;
        if (tab is null) return;
        BtnBack.IsEnabled = tab.BackStack.Count > 0;
        BtnForward.IsEnabled = tab.ForwardStack.Count > 0;
        BtnUp.IsEnabled = tab.CurrentPath != "HOME";
    }

    private void UpdateBreadcrumbs(string path)
    {
        _breadcrumbs.Clear();
        _breadcrumbs.Add(new BreadcrumbSegment { Name = "Home", FullPath = "HOME" });
        if (path == "HOME") return;
        if (path == RecycleBinService.VirtualPath)
        {
            _breadcrumbs.Add(new BreadcrumbSegment { Name = "Recycle Bin", FullPath = RecycleBinService.VirtualPath });
            return;
        }

        // Virtual .zip path breadcrumbs: C:\dir\archive.zip::sub/folder
        if (ZipBrowserService.IsZipVirtualPath(path))
        {
            var (zipFile, inner) = ZipBrowserService.SplitVirtualPath(path);
            AddRealPathBreadcrumbs(zipFile, isZipRoot: true);
            if (!string.IsNullOrEmpty(inner))
            {
                string accInner = "";
                foreach (var seg in inner.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    accInner = string.IsNullOrEmpty(accInner) ? seg : $"{accInner}/{seg}";
                    _breadcrumbs.Add(new BreadcrumbSegment
                    {
                        Name = seg,
                        FullPath = ZipBrowserService.CombineVirtualPath(zipFile, accInner)
                    });
                }
            }
            return;
        }

        AddRealPathBreadcrumbs(path, isZipRoot: false);
    }

    private void AddRealPathBreadcrumbs(string path, bool isZipRoot)
    {
        bool isUnc = path.StartsWith(@"\\", StringComparison.Ordinal);
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        string acc = string.Empty;
        for (int i = 0; i < parts.Length; i++)
        {
            if (isUnc)
                acc = i == 0 ? @"\\" + parts[0] : acc + @"\" + parts[i];
            else
                acc = i == 0 ? parts[0] + @"\" : Path.Combine(acc, parts[i]);

            string targetPath = (isZipRoot && i == parts.Length - 1)
                ? ZipBrowserService.CombineVirtualPath(acc, "")
                : acc;
            _breadcrumbs.Add(new BreadcrumbSegment { Name = parts[i], FullPath = targetPath });
        }
    }

    private void UpdateSortHeaderLabels()
    {
        string arrow = _sortAscending ? " ▲" : " ▼";
        ColHeaderName.Content = _sortColumn == SortColumn.Name ? $"Name{arrow}" : "Name";
        ColHeaderDate.Content = _sortColumn == SortColumn.DateModified ? $"Date modified{arrow}" : "Date modified";
        ColHeaderType.Content = _sortColumn == SortColumn.Type ? $"Type{arrow}" : "Type";
        ColHeaderSize.Content = _sortColumn == SortColumn.Size ? $"Size{arrow}" : "Size";
    }

    private void ApplyFilterAndSort()
    {
        var tab = ActiveTab;
        if (tab is null) return;

        UpdateSortHeaderLabels();

        IEnumerable<FileSystemItem> q = tab.AllItems;

        if (!_showHidden)
            q = q.Where(x => !x.IsHidden && !x.IsSystem);

        if (!_isGlobalIndexSearch && !tab.IsDeepSearch && !string.IsNullOrWhiteSpace(tab.SearchQuery))
        {
            var term = tab.SearchQuery.Trim();
            q = q.Where(x => x.Name.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        IOrderedEnumerable<FileSystemItem> ordered = _groupBy switch
        {
            GroupByMode.Type => q.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.TypeDescription, StringComparer.OrdinalIgnoreCase),
            GroupByMode.DateModified => q.OrderByDescending(x => x.LastModified.Date),
            GroupByMode.Size => q.OrderByDescending(x => x.SizeBytes >= 10_000_000 ? 3 : x.SizeBytes >= 1_000_000 ? 2 : x.SizeBytes > 0 ? 1 : 0),
            _ => q.OrderByDescending(x => x.IsDirectory)
        };
        ordered = (_sortColumn, _sortAscending) switch
        {
            (SortColumn.Name, true) => ordered.ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            (SortColumn.Name, false) => ordered.ThenByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase),
            (SortColumn.DateModified, true) => ordered.ThenBy(x => x.LastModified),
            (SortColumn.DateModified, false) => ordered.ThenByDescending(x => x.LastModified),
            (SortColumn.Type, true) => ordered.ThenBy(x => x.TypeDescription, StringComparer.OrdinalIgnoreCase),
            (SortColumn.Type, false) => ordered.ThenByDescending(x => x.TypeDescription, StringComparer.OrdinalIgnoreCase),
            (SortColumn.Size, true) => ordered.ThenBy(x => x.SizeBytes),
            (SortColumn.Size, false) => ordered.ThenByDescending(x => x.SizeBytes),
            _ => ordered.ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
        };

        var resultList = new List<FileSystemItem>(tab.AllItems.Count);
        foreach (var item in ordered)
        {
            item.HideExtension = !_showFileExtensions;
            resultList.Add(item);
        }
        _visibleItems = resultList;
        FileListView.ItemsSource = _visibleItems;
        FileTilesView.ItemsSource = _visibleItems;
        FileGridView.ItemsSource = _visibleItems;

        if (_viewMode != ExplorerViewMode.Details)
            StartThumbnailLoad(_visibleItems);

        StatusItemCount.Text = _visibleItems.Count == 1 ? "1 item" : $"{_visibleItems.Count:N0} items";
        StatusSelection.Text = "";

        if (_visibleItems.Count == 0 && tab.CurrentPath != "HOME")
        {
            EmptyStateText.Text = string.IsNullOrWhiteSpace(tab.SearchQuery)
                ? "This folder is empty"
                : $"No matches for \"{tab.SearchQuery}\"";
            EmptyStatePanel.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }
    }

    // ==================== DEBOUNCED FILE SYSTEM WATCHER ====================
    private void StartWatcher(string path)
    {
        try
        {
            _watcher = new FileSystemWatcher(path)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };
            void ScheduleRefresh()
            {
                _pendingWatchPath = path;
                DispatcherQueue.TryEnqueue(() =>
                {
                    _watcherDebounceTimer?.Stop();
                    _watcherDebounceTimer?.Start();
                });
            }
            _watcher.Created += (_, _) => ScheduleRefresh();
            _watcher.Deleted += (_, _) => ScheduleRefresh();
            _watcher.Renamed += (_, _) => ScheduleRefresh();
        }
        catch { /* ignore restricted dirs */ }
    }

    private void StopWatcher()
    {
        _watcherDebounceTimer?.Stop();
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
    }

    // ==================== SELECTION & INSPECTOR ====================
    private ListViewBase ActiveFileView => _viewMode switch
    {
        ExplorerViewMode.Details => FileListView,
        ExplorerViewMode.Tiles => FileTilesView,
        _ => FileGridView
    };

    private List<FileSystemItem> GetSelectedItems() =>
        ActiveFileView.SelectedItems.OfType<FileSystemItem>().ToList();

    private void FileView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, ActiveFileView)) return;
        var selected = GetSelectedItems();
        if (selected.Count == 0)
        {
            StatusSelection.Text = "";
            ResetInspector();
            return;
        }

        long totalBytes = selected.Where(x => !x.IsDirectory).Sum(x => x.SizeBytes);
        StatusSelection.Text = selected.Count == 1
            ? (selected[0].IsDirectory ? "1 folder selected" : $"1 item selected • {FileSystemItem.FormatBytes(totalBytes)}")
            : $"{selected.Count} items selected • {FileSystemItem.FormatBytes(totalBytes)}";

        _ = UpdateInspectorAsync(selected[0]);
    }

    private void ResetInspector()
    {
        InspectorIcon.Glyph = "\uE8B7";
        InspectorName.Text = "Select an item";
        InspectorType.Text = "Details & live preview";
        ImagePreviewContainer.Visibility = Visibility.Collapsed;
        FontPreviewContainer.Visibility = Visibility.Collapsed;
        TextPreviewContainer.Visibility = Visibility.Collapsed;
        MetadataCard.Visibility = Visibility.Collapsed;
        AxilAnalysisCard.Visibility = Visibility.Collapsed;
        AxilAnalysisOutput.Text = "";
    }

    private async Task UpdateInspectorAsync(FileSystemItem item)
    {
        InspectorIcon.Glyph = item.Glyph;
        InspectorIcon.Foreground = item.IconBrush;
        InspectorName.Text = item.Name;
        InspectorType.Text = item.TypeDescription;

        MetadataCard.Visibility = Visibility.Visible;
        AxilAnalysisCard.Visibility = Visibility.Visible;
        AxilAnalysisOutput.Text = "";
        BtnAxilAnalyze.Content = item.IsDirectory
            ? "Calculate folder size"
            : "Compute checksums";

        MetaSize.Text = item.IsDirectory ? "Folder" : $"{item.SizeDisplay} ({item.SizeBytes:N0} B)";
        MetaModified.Text = item.ModifiedDisplay;
        MetaAttrs.Text = BuildAttributesLabel(item);
        MetaPath.Text = item.IsRecycleBinItem ? (item.RecycleOriginalPath ?? item.FullPath) : item.FullPath;

        ImagePreviewContainer.Visibility = Visibility.Collapsed;
        FontPreviewContainer.Visibility = Visibility.Collapsed;
        TextPreviewContainer.Visibility = Visibility.Collapsed;

        if (item.IsFontFile && File.Exists(item.FullPath))
        {
            var meta = await Task.Run(() => FontMetadataService.ReadMetadata(item.FullPath));
            FontPreviewHeader.Text = meta?.FullName ?? item.Name;
            FontMetaSummary.Text = meta is not null
                ? $"{meta.Format} • {meta.SubfamilyName}" +
                  (meta.GlyphCount > 0 ? $" • {meta.GlyphCount:N0} glyphs" : "") +
                  (!string.IsNullOrWhiteSpace(meta.Version) ? $"\n{meta.Version}" : "")
                : item.TypeDescription;

            FontInstallStatus.Text = "";
            BtnInstallFont.Visibility = FontMetadataService.IsLivePreviewableFont(item.Extension) || item.Extension == ".fon"
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (FontMetadataService.IsLivePreviewableFont(item.Extension) && meta is not null)
            {
                try
                {
                    var uriPath = item.FullPath.Replace('\\', '/');
                    var ff = new FontFamily($"{uriPath}#{meta.FamilyName}");
                    FontSpecimenLarge.FontFamily = ff;
                    FontSpecimenMedium.FontFamily = ff;
                    FontSpecimenSmall.FontFamily = ff;
                }
                catch { }
            }
            else
            {
                var fallback = new FontFamily(BuildUniversalFallbackStack(_settings.Current.UiFontFamily));
                FontSpecimenLarge.FontFamily = fallback;
                FontSpecimenMedium.FontFamily = fallback;
                FontSpecimenSmall.FontFamily = fallback;
            }

            UpdateFontSpecimenText();
            FontPreviewContainer.Visibility = Visibility.Visible;
        }
        else if (item.IsImageFile && File.Exists(item.FullPath))
        {
            try
            {
                var bmp = new BitmapImage { DecodePixelWidth = 280 };
                bmp.UriSource = new Uri(item.FullPath);
                InspectorImagePreview.Source = bmp;
                ImagePreviewContainer.Visibility = Visibility.Visible;
            }
            catch { }
        }
        else if (item.IsTextPreviewable && File.Exists(item.FullPath))
        {
            try
            {
                string preview = await Task.Run(() =>
                {
                    using var fs = new FileStream(item.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs);
                    char[] buf = new char[4096];
                    int read = sr.Read(buf, 0, buf.Length);
                    return new string(buf, 0, read);
                });
                InspectorTextPreview.Text = preview;
                TextPreviewContainer.Visibility = Visibility.Visible;
            }
            catch { }
        }
    }

    private static string BuildAttributesLabel(FileSystemItem item)
    {
        var flags = new List<string>();
        if (item.IsDirectory) flags.Add("DIR");
        if (item.IsHidden) flags.Add("HID");
        if (item.IsSystem) flags.Add("SYS");
        if ((item.RawAttributes & 0x01) != 0) flags.Add("RO");
        if ((item.RawAttributes & 0x20) != 0) flags.Add("ARC");
        return flags.Count == 0 ? "Normal" : string.Join(" · ", flags);
    }

    private async void BtnAxilAnalyze_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is null) return;

        AxilAnalysisOutput.Text = "Calculating...";
        if (item.IsDirectory)
        {
            var stats = await _engine.GetFolderStatsAsync(item.FullPath);
            AxilAnalysisOutput.Text =
                $"Files:   {stats.Files:N0}\n" +
                $"Folders: {stats.Directories:N0}\n" +
                $"Total:   {FileSystemItem.FormatBytes(stats.TotalBytes)}";
        }
        else
        {
            var fnvTask = _engine.ComputeFnv1aHashAsync(item.FullPath);
            var shaTask = AxilEngineService.ComputeSha256Async(item.FullPath);
            await Task.WhenAll(fnvTask, shaTask);
            var res = fnvTask.Result;
            var sha = shaTask.Result;
            AxilAnalysisOutput.Text = res.Success
                ? $"FNV-1a:  0x{res.Fnv1a64:X16}\nSHA-256: {sha}"
                : $"SHA-256: {sha}";
        }
    }

    private void CtxAxilAnalyze_Click(object sender, RoutedEventArgs e) => BtnAxilAnalyze_Click(sender, e);

    private void UpdateFontSpecimenText()
    {
        var sample = string.IsNullOrWhiteSpace(FontSampleInput.Text)
            ? "The quick brown fox jumps over the lazy dog 0123456789"
            : FontSampleInput.Text;
        FontSpecimenLarge.Text = sample.Length > 28 ? sample[..28] : sample;
        FontSpecimenMedium.Text = sample;
        FontSpecimenSmall.Text = "नमस्ते • こんにちは • مرحبا • Ω∑π • ⚡📁";
    }

    private void FontSampleInput_TextChanged(object sender, TextChangedEventArgs e) => UpdateFontSpecimenText();

    private async void BtnInstallFont_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is null || !item.IsFontFile) return;

        BtnInstallFont.IsEnabled = false;
        FontInstallStatus.Text = "Installing font...";
        var (ok, msg) = await Task.Run(() => FontMetadataService.InstallFontForCurrentUser(item.FullPath));
        FontInstallStatus.Text = ok ? $"✓ {msg}" : $"Error: {msg}";
        BtnInstallFont.IsEnabled = true;
    }

    // ==================== DOUBLE-CLICK & CONTEXT MENU ====================
    private void FileView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => OpenSelectedItem();

    private void FileView_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is FileSystemItem item)
        {
            var view = ActiveFileView;
            if (!view.SelectedItems.Contains(item))
                view.SelectedItem = item;
        }
    }

    private async void OpenSelectedItem()
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is null) return;

        if (item.IsRecycleBinItem)
        {
            await ShowNativePropertiesDialogAsync(item);
            return;
        }

        if (item.IsArchiveEntry)
        {
            if (item.IsDirectory)
            {
                _ = NavigateToAsync(item.FullPath);
            }
            else
            {
                var extracted = await Task.Run(() => ZipBrowserService.ExtractEntryToTemp(item.FullPath));
                if (!string.IsNullOrEmpty(extracted))
                    AxilEngineService.OpenWithDefaultApp(extracted);
            }
            return;
        }

        if (item.IsDirectory)
        {
            _ = NavigateToAsync(item.FullPath);
        }
        else if (item.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            _ = NavigateToAsync(ZipBrowserService.CombineVirtualPath(item.FullPath, ""));
        }
        else
        {
            var (ok, err) = AxilEngineService.OpenWithDefaultApp(item.FullPath);
            if (!ok) await ShowMessageAsync("Could not open file", err ?? "Unknown error.");
        }
    }

    private void CtxOpen_Click(object sender, RoutedEventArgs e) => OpenSelectedItem();

    private void CtxOpenWith_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is not null && !item.IsDirectory)
            AxilEngineService.OpenWithDialog(item.FullPath);
    }

    private async void CtxProperties_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is null)
        {
            var cur = ActiveTab?.CurrentPath;
            if (string.IsNullOrEmpty(cur) || cur == "HOME" || cur == RecycleBinService.VirtualPath || ZipBrowserService.IsZipVirtualPath(cur))
                return;
            var di = new DirectoryInfo(cur);
            item = new FileSystemItem
            {
                Name = di.Name,
                FullPath = di.FullName,
                IsDirectory = true,
                RawAttributes = (uint)di.Attributes,
                IsHidden = (di.Attributes & FileAttributes.Hidden) != 0,
                IsSystem = (di.Attributes & FileAttributes.System) != 0,
                LastModified = di.LastWriteTime
            };
        }

        await ShowNativePropertiesDialogAsync(item);
    }

    private async Task ShowNativePropertiesDialogAsync(FileSystemItem item)
    {
        if (_isDialogOpen) return;
        _isDialogOpen = true;
        try
        {
        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        headerRow.Children.Add(new FontIcon { Glyph = item.Glyph, FontSize = 28, Foreground = item.IconBrush, VerticalAlignment = VerticalAlignment.Center });

        var nameBox = new TextBox
        {
            Text = item.Name,
            IsReadOnly = item.IsRecycleBinItem || item.IsArchiveEntry,
            Width = 340,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerRow.Children.Add(nameBox);

        string createdStr = "—", modifiedStr = item.ModifiedDisplay, accessedStr = "—";
        FileAttributes origAttrs = FileAttributes.Normal;
        bool existsOnDisk = !item.IsArchiveEntry && (item.IsDirectory ? Directory.Exists(item.FullPath) : File.Exists(item.FullPath));
        if (existsOnDisk)
        {
            try
            {
                FileSystemInfo fsi = item.IsDirectory ? new DirectoryInfo(item.FullPath) : new FileInfo(item.FullPath);
                origAttrs = fsi.Attributes;
                createdStr = fsi.CreationTime.ToString("yyyy-MM-dd  HH:mm:ss");
                modifiedStr = fsi.LastWriteTime.ToString("yyyy-MM-dd  HH:mm:ss");
                accessedStr = fsi.LastAccessTime.ToString("yyyy-MM-dd  HH:mm:ss");
            }
            catch { }
        }

        var sizeText = new TextBlock
        {
            Text = item.IsDirectory ? "Calculating..." : $"{item.SizeDisplay} ({item.SizeBytes:N0} bytes)",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap
        };

        var checksumText = new TextBlock
        {
            Text = item.IsDirectory ? "" : "Computing FNV-1a & SHA-256...",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };

        var chkReadOnly = new CheckBox
        {
            Content = "Read-only",
            IsChecked = (origAttrs & FileAttributes.ReadOnly) != 0,
            IsEnabled = existsOnDisk && !item.IsRecycleBinItem
        };
        var chkHidden = new CheckBox
        {
            Content = "Hidden",
            IsChecked = (origAttrs & FileAttributes.Hidden) != 0,
            IsEnabled = existsOnDisk && !item.IsRecycleBinItem
        };

        var attrRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        attrRow.Children.Add(chkReadOnly);
        attrRow.Children.Add(chkHidden);

        static Grid MakeRow(string label, UIElement val)
        {
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var lbl = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            };
            Grid.SetColumn(lbl, 0);
            Grid.SetColumn(val as FrameworkElement, 1);
            g.Children.Add(lbl);
            g.Children.Add(val);
            return g;
        }

        var panel = new StackPanel { Spacing = 10, Width = 420 };
        panel.Children.Add(headerRow);
        panel.Children.Add(new MenuFlyoutSeparator());
        panel.Children.Add(MakeRow("Type:", new TextBlock { Text = item.TypeDescription, FontSize = 12.5 }));
        panel.Children.Add(MakeRow(
            item.IsRecycleBinItem ? "Original path:" : "Location:",
            new TextBlock
            {
                Text = item.IsRecycleBinItem ? (item.RecycleOriginalPath ?? "") : (Path.GetDirectoryName(item.FullPath) ?? item.FullPath),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            }));
        panel.Children.Add(MakeRow("Size:", sizeText));
        panel.Children.Add(new MenuFlyoutSeparator());
        panel.Children.Add(MakeRow("Created:", new TextBlock { Text = createdStr, FontSize = 12 }));
        panel.Children.Add(MakeRow(item.IsRecycleBinItem ? "Deleted:" : "Modified:", new TextBlock { Text = modifiedStr, FontSize = 12 }));
        panel.Children.Add(MakeRow("Accessed:", new TextBlock { Text = accessedStr, FontSize = 12 }));
        panel.Children.Add(new MenuFlyoutSeparator());
        panel.Children.Add(MakeRow("Attributes:", attrRow));
        if (!item.IsDirectory && existsOnDisk)
        {
            panel.Children.Add(new MenuFlyoutSeparator());
            panel.Children.Add(checksumText);
        }

        // Kick off Axil Stage 8 native folder stats or file checksums asynchronously
        if (item.IsDirectory && existsOnDisk)
        {
            _ = _engine.GetFolderStatsAsync(item.FullPath).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    var st = t.Result;
                    DispatcherQueue.TryEnqueue(() =>
                        sizeText.Text = $"{FileSystemItem.FormatBytes(st.TotalBytes)} ({st.TotalBytes:N0} bytes)\n{st.Files:N0} files, {st.Directories:N0} folders");
                }
            });
        }
        else if (!item.IsDirectory && existsOnDisk)
        {
            _ = Task.Run(async () =>
            {
                var fnv = await _engine.ComputeFnv1aHashAsync(item.FullPath);
                var sha = await AxilEngineService.ComputeSha256Async(item.FullPath);
                DispatcherQueue.TryEnqueue(() =>
                    checksumText.Text = fnv.Success
                        ? $"FNV-1a:  0x{fnv.Fnv1a64:X16}\nSHA-256: {sha}"
                        : $"SHA-256: {sha}");
            });
        }

        var dlg = new ContentDialog
        {
            Title = "Properties",
            Content = new ScrollViewer { Content = panel, MaxHeight = 480 },
            PrimaryButtonText = (existsOnDisk && !item.IsRecycleBinItem) ? "OK" : null,
            CloseButtonText = (existsOnDisk && !item.IsRecycleBinItem) ? "Cancel" : "Close",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        var res = await dlg.ShowAsync();
        if (res == ContentDialogResult.Primary && existsOnDisk && !item.IsRecycleBinItem)
        {
            try
            {
                string currentPath = item.FullPath;
                // Apply rename if changed
                var newName = nameBox.Text.Trim();
                if (!string.IsNullOrEmpty(newName) && !string.Equals(newName, item.Name, StringComparison.Ordinal))
                {
                    var dir = Path.GetDirectoryName(currentPath) ?? "";
                    var dst = Path.Combine(dir, newName);
                    await _engine.MovePathAsync(currentPath, dst);
                    currentPath = dst;
                }

                // Apply ReadOnly / Hidden attributes if changed
                var updated = origAttrs;
                if (chkReadOnly.IsChecked == true) updated |= FileAttributes.ReadOnly;
                else updated &= ~FileAttributes.ReadOnly;
                if (chkHidden.IsChecked == true) updated |= FileAttributes.Hidden;
                else updated &= ~FileAttributes.Hidden;

                if (updated != origAttrs)
                    File.SetAttributes(currentPath, updated);

                if (ActiveTab is not null)
                    await NavigateToAsync(ActiveTab.CurrentPath, recordHistory: false, recordRecent: false);
            }
            catch (Exception ex)
            {
                _isDialogOpen = false;
                await ShowMessageAsync("Could not apply properties", ex.Message);
            }
        }
        }
        finally { _isDialogOpen = false; }
    }

    private async void CtxCompressZip_Click(object sender, RoutedEventArgs e)
    {
        var tab = ActiveTab;
        var items = GetSelectedItems();
        if (tab is null || tab.CurrentPath == "HOME" || items.Count == 0) return;

        string baseName = items.Count == 1 ? Path.GetFileNameWithoutExtension(items[0].Name) : "Archive";
        var zipName = await ShowPromptAsync("Compress to ZIP", "Archive name", $"{baseName}.zip");
        if (string.IsNullOrWhiteSpace(zipName)) return;
        if (!zipName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) zipName += ".zip";

        try
        {
            var destZip = Path.Combine(tab.CurrentPath, zipName.Trim());
            await AxilEngineService.CompressToZipAsync(items.Select(i => i.FullPath).ToList(), destZip);
            await NavigateToAsync(tab.CurrentPath, recordHistory: false, recordRecent: false);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Compression failed", ex.Message);
        }
    }

    private async void CtxExtractZip_Click(object sender, RoutedEventArgs e)
    {
        var tab = ActiveTab;
        var item = GetSelectedItems().FirstOrDefault();
        if (tab is null || item is null || !item.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            await ShowMessageAsync("Extract All", "Select a .zip archive to extract.");
            return;
        }

        var defaultDir = Path.Combine(Path.GetDirectoryName(item.FullPath) ?? tab.CurrentPath, Path.GetFileNameWithoutExtension(item.Name));
        var dest = await ShowPromptAsync("Extract All", "Destination folder", defaultDir);
        if (string.IsNullOrWhiteSpace(dest)) return;

        try
        {
            await AxilEngineService.ExtractZipAsync(item.FullPath, dest.Trim());
            await NavigateToAsync(tab.CurrentPath, recordHistory: false, recordRecent: false);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Extraction failed", ex.Message);
        }
    }

    private async void CtxPermanentDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = GetSelectedItems();
        var tab = ActiveTab;
        if (items.Count == 0 || tab is null) return;

        var dialog = new ContentDialog
        {
            Title = "Delete permanently",
            Content = items.Count == 1
                ? $"Permanently delete \"{items[0].Name}\"? This cannot be undone."
                : $"Permanently delete {items.Count} selected items? This cannot be undone.",
            PrimaryButtonText = "Delete permanently",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            await Task.Run(() =>
            {
                foreach (var item in items)
                    AxilEngineService.DeletePermanently(item.FullPath);
            });
            await NavigateToAsync(tab.CurrentPath, recordHistory: false, recordRecent: false);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Delete failed", ex.Message);
        }
    }

    private void SidebarRecycleBin_Click(object sender, RoutedEventArgs e) =>
        _ = NavigateToAsync(RecycleBinService.VirtualPath);

    private async void BtnRecycleRestoreSelected_Click(object sender, RoutedEventArgs e)
    {
        var items = GetSelectedItems().Where(i => i.IsRecycleBinItem).ToList();
        if (items.Count == 0) return;
        try
        {
            foreach (var item in items)
                await RecycleBinService.RestoreItemAsync(item, _engine);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Restore failed", ex.Message);
        }
        await NavigateToAsync(RecycleBinService.VirtualPath, recordHistory: false, recordRecent: false);
    }

    private async void BtnRecycleRestoreAll_Click(object sender, RoutedEventArgs e)
    {
        var items = _visibleItems.Where(i => i.IsRecycleBinItem).ToList();
        if (items.Count == 0) return;
        try
        {
            foreach (var item in items)
                await RecycleBinService.RestoreItemAsync(item, _engine);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Restore failed", ex.Message);
        }
        await NavigateToAsync(RecycleBinService.VirtualPath, recordHistory: false, recordRecent: false);
    }

    private async void BtnRecycleEmpty_Click(object sender, RoutedEventArgs e)
    {
        if (_visibleItems.Count == 0 || _isDialogOpen) return;
        _isDialogOpen = true;
        try
        {
            var dlg = new ContentDialog
            {
                Title = "Empty Recycle Bin",
                Content = $"Permanently delete all {_visibleItems.Count} item(s) in the Recycle Bin?",
                PrimaryButtonText = "Empty Recycle Bin",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootGrid.XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        }
        finally { _isDialogOpen = false; }

        await Task.Run(RecycleBinService.EmptyAll);
        await NavigateToAsync(RecycleBinService.VirtualPath, recordHistory: false, recordRecent: false);
    }

    private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(RootGrid).Properties;
        if (props.IsXButton1Pressed) { BtnBack_Click(sender, e); e.Handled = true; }
        else if (props.IsXButton2Pressed) { BtnForward_Click(sender, e); e.Handled = true; }
    }

    private async void FileView_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var dragged = e.Items.OfType<FileSystemItem>().ToList();
        if (dragged.Count == 0) return;

        var storageItems = new List<Windows.Storage.IStorageItem>();
        foreach (var item in dragged)
        {
            try
            {
                if (item.IsDirectory)
                    storageItems.Add(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(item.FullPath));
                else
                    storageItems.Add(await Windows.Storage.StorageFile.GetFileFromPathAsync(item.FullPath));
            }
            catch { }
        }
        if (storageItems.Count > 0)
        {
            e.Data.SetStorageItems(storageItems);
            e.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
        }
    }

    private void FileView_DragOver(object sender, DragEventArgs e)
    {
        if (!IsReadOnlyVirtualLocation(ActiveTab?.CurrentPath) &&
            e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
        }
    }

    private async void FileView_Drop(object sender, DragEventArgs e)
    {
        var tab = ActiveTab;
        if (tab is null || IsReadOnlyVirtualLocation(tab.CurrentPath)) return;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var si in items)
            {
                if (string.IsNullOrEmpty(si.Path)) continue;
                var srcDir = Path.GetDirectoryName(si.Path);
                if (string.Equals(srcDir, tab.CurrentPath, StringComparison.OrdinalIgnoreCase)) continue;
                var dst = GetUniqueDestination(tab.CurrentPath, Path.GetFileName(si.Path));
                if (Directory.Exists(si.Path))
                    await Task.Run(() => AxilEngineService.CopyDirectoryRecursive(si.Path, dst));
                else if (File.Exists(si.Path))
                    await Task.Run(() => File.Copy(si.Path, dst));
            }
            await NavigateToAsync(tab.CurrentPath, recordHistory: false, recordRecent: false);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Drop failed", ex.Message);
        }
    }

    private void CtxOpenNewTab_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is null) return;
        AddNewTab(item.IsDirectory ? item.FullPath : (Path.GetDirectoryName(item.FullPath) ?? "HOME"));
    }

    private void CtxPinFolder_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        var path = item?.IsDirectory == true ? item.FullPath : ActiveTab?.CurrentPath;
        if (string.IsNullOrEmpty(path) || path == "HOME") return;
        _settings.TogglePin(path);
        RefreshPinnedAndRecentUI();
    }

    private void BtnPinCurrent_Click(object sender, RoutedEventArgs e)
    {
        var path = ActiveTab?.CurrentPath;
        if (string.IsNullOrEmpty(path) || path == "HOME") return;
        _settings.TogglePin(path);
        RefreshPinnedAndRecentUI();
    }

    private void CtxCopyPath_Click(object sender, RoutedEventArgs e)
    {
        var items = GetSelectedItems();
        if (items.Count == 0) return;
        var dp = new DataPackage();
        dp.SetText(string.Join(Environment.NewLine, items.Select(i => i.FullPath)));
        Clipboard.SetContent(dp);
    }

    // ==================== COMMAND PALETTE (CTRL+K) ====================
    private async void BtnCommandPalette_Click(object sender, RoutedEventArgs e)
    {
        var entries = new List<(string Label, string Subtitle, Action Run)>();

        entries.Add(("Home", "Go to Home / This PC Dashboard", () => _ = NavigateToAsync("HOME")));
        foreach (var d in _drives)
            entries.Add((d.DisplayTitle, d.SpaceSummary, () => _ = NavigateToAsync(d.RootPath)));
        foreach (var p in _settings.Current.PinnedFolders.Where(Directory.Exists))
            entries.Add(($"★ {Path.GetFileName(p.TrimEnd('\\'))}", p, () => _ = NavigateToAsync(p)));
        foreach (var q in _quickAccess)
            entries.Add((q.Name, q.Path, () => _ = NavigateToAsync(q.Path)));
        foreach (var r in _settings.Current.RecentFolders.Where(Directory.Exists))
            entries.Add(($"Recent: {Path.GetFileName(r.TrimEnd('\\'))}", r, () => _ = NavigateToAsync(r)));

        entries.Add(("Action: New Tab", "Ctrl+T", () => AddNewTab("HOME")));
        entries.Add(("Action: Toggle Split View", "F3", () => BtnToggleSplit.IsChecked = !(BtnToggleSplit.IsChecked == true)));
        entries.Add(("Action: Toggle Dark / Light Theme", "Switch app appearance", () => BtnThemeToggle_Click(this, new RoutedEventArgs())));
        entries.Add(("Action: Toggle Hidden Files", "Show or hide hidden/system items", () =>
        {
            MenuShowHidden.IsChecked = !MenuShowHidden.IsChecked;
            MenuShowHidden_Click(this, new RoutedEventArgs());
        }));
        entries.Add(("Action: Toggle Inspector Pane", "Alt+P", () => BtnToggleInspector.IsChecked = !(BtnToggleInspector.IsChecked == true)));

        var filterBox = new TextBox { PlaceholderText = "Jump to folder, drive, or run command..." };
        var listBox = new ListView
        {
            Height = 280,
            SelectionMode = ListViewSelectionMode.Single
        };

        List<(string Label, string Subtitle, Action Run)> filtered = [.. entries];
        void RefreshList(string q)
        {
            filtered = string.IsNullOrWhiteSpace(q)
                ? [.. entries]
                : entries.Where(x =>
                    x.Label.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    x.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

            listBox.ItemsSource = filtered.Select(x => $"{x.Label}   —   {x.Subtitle}").ToList();
            if (filtered.Count > 0) listBox.SelectedIndex = 0;
        }

        RefreshList("");
        filterBox.TextChanged += (_, _) => RefreshList(filterBox.Text);

        var panel = new StackPanel { Spacing = 10, Width = 460 };
        panel.Children.Add(filterBox);
        panel.Children.Add(listBox);

        var dialog = new ContentDialog
        {
            Title = "Quick Jump & Commands",
            Content = panel,
            PrimaryButtonText = "Go",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        filterBox.KeyDown += (_, ke) =>
        {
            if (ke.Key == VirtualKey.Down && listBox.SelectedIndex < filtered.Count - 1)
            {
                listBox.SelectedIndex++;
                ke.Handled = true;
            }
            else if (ke.Key == VirtualKey.Up && listBox.SelectedIndex > 0)
            {
                listBox.SelectedIndex--;
                ke.Handled = true;
            }
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary &&
            listBox.SelectedIndex >= 0 && listBox.SelectedIndex < filtered.Count)
        {
            filtered[listBox.SelectedIndex].Run();
        }
    }

    // ==================== NAVIGATION & TOOLBAR EVENTS ====================
    private void NavHome_Click(object sender, RoutedEventArgs e) => _ = NavigateToAsync("HOME");

    private void SidebarLocation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
            _ = NavigateToAsync(path);
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e)
    {
        var tab = ActiveTab;
        if (tab is null || tab.BackStack.Count == 0) return;
        tab.ForwardStack.Push(tab.CurrentPath);
        var prev = tab.BackStack.Pop();
        _ = NavigateToAsync(prev, recordHistory: false);
    }

    private void BtnForward_Click(object sender, RoutedEventArgs e)
    {
        var tab = ActiveTab;
        if (tab is null || tab.ForwardStack.Count == 0) return;
        tab.BackStack.Push(tab.CurrentPath);
        var next = tab.ForwardStack.Pop();
        _ = NavigateToAsync(next, recordHistory: false);
    }

    private void BtnUp_Click(object sender, RoutedEventArgs e)
    {
        var tab = ActiveTab;
        if (tab is null || tab.CurrentPath == "HOME") return;
        if (tab.CurrentPath == RecycleBinService.VirtualPath)
        {
            _ = NavigateToAsync("HOME");
            return;
        }
        if (ZipBrowserService.IsZipVirtualPath(tab.CurrentPath))
        {
            var (zipFile, inner) = ZipBrowserService.SplitVirtualPath(tab.CurrentPath);
            if (string.IsNullOrEmpty(inner))
            {
                var dir = Path.GetDirectoryName(zipFile);
                _ = NavigateToAsync(string.IsNullOrEmpty(dir) ? "HOME" : dir);
            }
            else
            {
                int lastSlash = inner.LastIndexOf('/');
                var parentInner = lastSlash > 0 ? inner[..lastSlash] : "";
                _ = NavigateToAsync(ZipBrowserService.CombineVirtualPath(zipFile, parentInner));
            }
            return;
        }
        var parent = Directory.GetParent(tab.CurrentPath.TrimEnd('\\'));
        _ = NavigateToAsync(parent is null ? "HOME" : parent.FullName);
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is not null)
            _ = NavigateToAsync(ActiveTab.CurrentPath, recordHistory: false, recordRecent: false);
    }

    private void PathBreadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Item is BreadcrumbSegment seg)
            _ = NavigateToAsync(seg.FullPath);
    }

    private void AddressBarBorder_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.OriginalSource is Border or Grid)
            EnterPathEditMode();
    }

    private void BtnEditPath_Click(object sender, RoutedEventArgs e) => EnterPathEditMode();

    private void EnterPathEditMode()
    {
        PathBreadcrumb.Visibility = Visibility.Collapsed;
        PathTextBox.Visibility = Visibility.Visible;
        PathTextBox.Text = ActiveTab?.CurrentPath == "HOME" ? "" : (ActiveTab?.CurrentPath ?? "");
        PathTextBox.Focus(FocusState.Programmatic);
        PathTextBox.SelectAll();
    }

    private void ExitPathEditMode()
    {
        PathTextBox.Visibility = Visibility.Collapsed;
        PathBreadcrumb.Visibility = Visibility.Visible;
    }

    private void PathTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            var target = PathTextBox.Text;
            ExitPathEditMode();
            _ = NavigateToAsync(target);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            ExitPathEditMode();
            e.Handled = true;
        }
    }

    private void PathTextBox_LostFocus(object sender, RoutedEventArgs e) => ExitPathEditMode();

    // ==================== SEARCH ====================
    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (ActiveTab is null) return;
        ActiveTab.SearchQuery = sender.Text;
        if (_isGlobalIndexSearch)
        {
            if (string.IsNullOrWhiteSpace(sender.Text))
            {
                _ = NavigateToAsync(ActiveTab.CurrentPath, recordHistory: false, recordRecent: false);
            }
            else
            {
                HomeDashboardView.Visibility = Visibility.Collapsed;
                ApplyViewModeVisibility();
                var res = _searchIndex.SearchInstant(sender.Text);
                ActiveTab.AllItems = res.Items;
                ApplyFilterAndSort();
            }
        }
        else if (!ActiveTab.IsDeepSearch)
        {
            ApplyFilterAndSort();
        }
    }

    private void BtnGlobalIndexSearch_Changed(object sender, RoutedEventArgs e)
    {
        _isGlobalIndexSearch = BtnGlobalIndexSearch.IsChecked == true;
        if (_isGlobalIndexSearch) BtnDeepSearch.IsChecked = false;
        if (ActiveTab is not null)
        {
            if (_isGlobalIndexSearch && !string.IsNullOrWhiteSpace(ActiveTab.SearchQuery))
            {
                HomeDashboardView.Visibility = Visibility.Collapsed;
                ApplyViewModeVisibility();
                var res = _searchIndex.SearchInstant(ActiveTab.SearchQuery);
                ActiveTab.AllItems = res.Items;
                ApplyFilterAndSort();
            }
            else
            {
                _ = NavigateToAsync(ActiveTab.CurrentPath, recordHistory: false, recordRecent: false);
            }
        }
    }

    private void StartThumbnailLoad(List<FileSystemItem> items)
    {
        _thumbCts?.Cancel();
        _thumbCts = new CancellationTokenSource();
        var ct = _thumbCts.Token;
        int thumbSize = _viewMode == ExplorerViewMode.LargeIcons ? 96 : 48;

        _ = Task.Run(async () =>
        {
            int loaded = 0;
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested || loaded >= 120) break;
                if (!item.SupportsShellThumbnail || item.Thumbnail is not null) continue;
                var bmp = await _thumbnails.GetThumbnailAsync(item.FullPath, thumbSize, DispatcherQueue, ct);
                if (bmp is not null && !ct.IsCancellationRequested)
                {
                    DispatcherQueue.TryEnqueue(() => item.Thumbnail = bmp);
                    loaded++;
                }
            }
        }, ct);
    }

    // ==================== DUAL-PANE SPLIT VIEW ====================
    private void BtnToggleSplit_Changed(object sender, RoutedEventArgs e)
    {
        if (RightSplitPane is null || SplitPaneColumn is null) return;
        bool show = BtnToggleSplit.IsChecked == true;
        RightSplitPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SplitPaneColumn.Width = show ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        _settings.Current.SplitViewEnabled = show;
        _settings.Save();
        if (show)
        {
            if (ActiveTab is { CurrentPath: not "HOME" } t && Directory.Exists(t.CurrentPath))
                _splitPath = t.CurrentPath;
            _ = LoadSplitPaneAsync(_splitPath);
        }
    }

    private async Task LoadSplitPaneAsync(string path)
    {
        path = NormalizePath(path);
        if (path == "HOME" || !Directory.Exists(path))
            path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _splitPath = path;
        SplitPathBox.Text = path;
        var res = await _engine.ListDirectoryAsync(path);
        _splitItems = res.Items
            .Where(x => _showHidden || (!x.IsHidden && !x.IsSystem))
            .OrderByDescending(x => x.IsDirectory)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        SplitListView.ItemsSource = _splitItems;
    }

    private void SplitUp_Click(object sender, RoutedEventArgs e)
    {
        var p = Directory.GetParent(_splitPath.TrimEnd('\\'));
        if (p is not null) _ = LoadSplitPaneAsync(p.FullName);
    }

    private void SplitRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadSplitPaneAsync(_splitPath);

    private void SplitPathBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            _ = LoadSplitPaneAsync(SplitPathBox.Text);
            e.Handled = true;
        }
    }

    private void SplitListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (SplitListView.SelectedItem is FileSystemItem item)
        {
            if (item.IsDirectory) _ = LoadSplitPaneAsync(item.FullPath);
            else AxilEngineService.OpenWithDefaultApp(item.FullPath);
        }
    }

    private async void SplitCopyToRight_Click(object sender, RoutedEventArgs e)
    {
        var items = GetSelectedItems();
        if (items.Count == 0 || !Directory.Exists(_splitPath)) return;
        await RunTransferWithProgressAsync(items.Select(i => i.FullPath).ToList(), _splitPath, isMove: false);
        await LoadSplitPaneAsync(_splitPath);
    }

    private async void SplitMoveToRight_Click(object sender, RoutedEventArgs e)
    {
        var items = GetSelectedItems();
        if (items.Count == 0 || !Directory.Exists(_splitPath)) return;
        await RunTransferWithProgressAsync(items.Select(i => i.FullPath).ToList(), _splitPath, isMove: true);
        if (ActiveTab is not null) await NavigateToAsync(ActiveTab.CurrentPath, recordHistory: false, recordRecent: false);
        await LoadSplitPaneAsync(_splitPath);
    }

    private void BtnCancelTransfer_Click(object sender, RoutedEventArgs e) => _transferCts?.Cancel();

    private async Task RunTransferWithProgressAsync(List<string> sourcePaths, string destDir, bool isMove)
    {
        _transferCts?.Cancel();
        _transferCts = new CancellationTokenSource();
        TransferProgressBar.Visibility = Visibility.Visible;
        TransferProgress.Value = 0;

        var progress = new Progress<TransferProgressInfo>(p =>
        {
            TransferTitleText.Text = p.OperationTitle;
            TransferItemText.Text = p.CurrentItemName;
            TransferProgress.Value = p.Percent;
            TransferSpeedText.Text = p.SpeedMbps > 0.1 ? $"{p.SpeedMbps:0.0} MB/s" : $"{p.DoneItems}/{p.TotalItems}";
        });

        try
        {
            await FileTransferService.CopyOrMoveAsync(sourcePaths, destDir, isMove, _engine, GetUniqueDestination, progress, _transferCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await ShowMessageAsync("Transfer failed", ex.Message);
        }
        finally
        {
            TransferProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    // ==================== QUICK LOOK (SPACEBAR) ====================
    private async Task ShowQuickLookAsync()
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is null || _isDialogOpen) return;
        _isDialogOpen = true;
        try
        {

        UIElement content;
        if (item.IsImageFile && File.Exists(item.FullPath))
        {
            var img = new Image { MaxHeight = 460, MaxWidth = 680, Stretch = Stretch.Uniform };
            var bmp = new BitmapImage { DecodePixelWidth = 680, UriSource = new Uri(item.FullPath) };
            img.Source = bmp;
            content = img;
        }
        else if (item.IsTextPreviewable && File.Exists(item.FullPath))
        {
            string text = await Task.Run(() =>
            {
                using var fs = new FileStream(item.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs);
                char[] buf = new char[16384];
                int n = sr.Read(buf, 0, buf.Length);
                return new string(buf, 0, n);
            });
            content = new ScrollViewer
            {
                MaxHeight = 460,
                Width = 640,
                Content = new TextBlock
                {
                    Text = text,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 12,
                    IsTextSelectionEnabled = true,
                    TextWrapping = TextWrapping.NoWrap
                }
            };
        }
        else
        {
            var sp = new StackPanel { Spacing = 8, Width = 380 };
            sp.Children.Add(new TextBlock { Text = $"Type: {item.TypeDescription}", FontSize = 13 });
            sp.Children.Add(new TextBlock { Text = $"Size: {(item.IsDirectory ? "Folder" : $"{item.SizeDisplay} ({item.SizeBytes:N0} B)")}", FontSize = 13 });
            sp.Children.Add(new TextBlock { Text = $"Modified: {item.ModifiedDisplay}", FontSize = 13 });
            sp.Children.Add(new TextBlock { Text = item.FullPath, FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });
            content = sp;
        }

        var dlg = new ContentDialog
        {
            Title = item.Name,
            Content = content,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot
        };
        await dlg.ShowAsync();
        }
        finally { _isDialogOpen = false; }
    }

    private void GroupByMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string g } && Enum.TryParse<GroupByMode>(g, out var mode))
        {
            _groupBy = mode;
            _settings.Current.GroupBy = mode.ToString();
            _settings.Save();
            ApplyFilterAndSort();
        }
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (ActiveTab is null) return;
        ActiveTab.SearchQuery = args.QueryText;
        if (ActiveTab.IsDeepSearch)
            _ = NavigateToAsync(ActiveTab.CurrentPath, recordHistory: false, recordRecent: false);
        else
            ApplyFilterAndSort();
    }

    private void BtnDeepSearch_Changed(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is null) return;
        ActiveTab.IsDeepSearch = BtnDeepSearch.IsChecked == true;
        if (ActiveTab.CurrentPath != "HOME")
            _ = NavigateToAsync(ActiveTab.CurrentPath, recordHistory: false, recordRecent: false);
    }

    // ==================== FILE OPERATIONS ====================
    private async void BtnNewFolder_Click(object sender, RoutedEventArgs e)
    {
        var tab = ActiveTab;
        if (tab is null || IsReadOnlyVirtualLocation(tab.CurrentPath)) return;

        var name = await ShowPromptAsync("New Folder", "Folder name", "New folder");
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            var full = Path.Combine(tab.CurrentPath, name.Trim());
            await _engine.CreateDirectoryAsync(full);
            await NavigateToAsync(tab.CurrentPath, recordHistory: false, recordRecent: false);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not create folder", ex.Message);
        }
    }

    private async void MenuNewFile_Click(object sender, RoutedEventArgs e)
    {
        var tab = ActiveTab;
        if (tab is null || IsReadOnlyVirtualLocation(tab.CurrentPath)) return;
        string ext = (sender as MenuFlyoutItem)?.Tag as string ?? "";
        string defaultName = string.IsNullOrEmpty(ext) ? "untitled.txt" : $"new_file{ext}";

        var name = await ShowPromptAsync("New File", "File name", defaultName);
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            var full = Path.Combine(tab.CurrentPath, name.Trim());
            if (!File.Exists(full))
            {
                string initial = full.EndsWith(".axil", StringComparison.OrdinalIgnoreCase)
                    ? "# Axil v3.0\n\"Hello from Axplorer!\\n\" | $\n"
                    : "";
                await File.WriteAllTextAsync(full, initial);
            }
            await NavigateToAsync(tab.CurrentPath, recordHistory: false, recordRecent: false);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not create file", ex.Message);
        }
    }

    private async void BtnCut_Click(object sender, RoutedEventArgs e)
    {
        var items = GetSelectedItems();
        if (items.Count == 0) return;
        _clipboardPaths = items.Select(i => i.FullPath).ToList();
        _clipboardIsCut = true;
        BtnPaste.IsEnabled = true;
        await SyncToSystemClipboardAsync(_clipboardPaths, isCut: true);
    }

    private async void BtnCopy_Click(object sender, RoutedEventArgs e)
    {
        var items = GetSelectedItems();
        if (items.Count == 0) return;
        _clipboardPaths = items.Select(i => i.FullPath).ToList();
        _clipboardIsCut = false;
        BtnPaste.IsEnabled = true;
        await SyncToSystemClipboardAsync(_clipboardPaths, isCut: false);
    }

    private static async Task SyncToSystemClipboardAsync(List<string> paths, bool isCut)
    {
        try
        {
            var storageItems = new List<Windows.Storage.IStorageItem>();
            foreach (var p in paths)
            {
                if (Directory.Exists(p))
                    storageItems.Add(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(p));
                else if (File.Exists(p))
                    storageItems.Add(await Windows.Storage.StorageFile.GetFileFromPathAsync(p));
            }
            if (storageItems.Count > 0)
            {
                var dp = new DataPackage { RequestedOperation = isCut ? DataPackageOperation.Move : DataPackageOperation.Copy };
                dp.SetStorageItems(storageItems);
                Clipboard.SetContent(dp);
            }
        }
        catch { }
    }

    private async void BtnDuplicate_Click(object sender, RoutedEventArgs e)
    {
        var tab = ActiveTab;
        var items = GetSelectedItems();
        if (tab is null || IsReadOnlyVirtualLocation(tab.CurrentPath) || items.Count == 0) return;

        try
        {
            foreach (var item in items)
            {
                var dir = Path.GetDirectoryName(item.FullPath) ?? tab.CurrentPath;
                var dst = GetUniqueDestination(dir, item.Name);
                if (item.IsDirectory)
                    await Task.Run(() => AxilEngineService.CopyDirectoryRecursive(item.FullPath, dst));
                else
                    await Task.Run(() => File.Copy(item.FullPath, dst));
            }
            await NavigateToAsync(tab.CurrentPath, recordHistory: false, recordRecent: false);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Duplicate failed", ex.Message);
        }
    }

    private async void BtnPaste_Click(object sender, RoutedEventArgs e)
    {
        var tab = ActiveTab;
        if (tab is null || IsReadOnlyVirtualLocation(tab.CurrentPath)) return;

        var pathsToPaste = new List<string>(_clipboardPaths);
        bool isCut = _clipboardIsCut;

        // Also support pasting files copied from Windows Explorer / Desktop
        if (pathsToPaste.Count == 0)
        {
            try
            {
                var view = Clipboard.GetContent();
                if (view.Contains(StandardDataFormats.StorageItems))
                {
                    var items = await view.GetStorageItemsAsync();
                    pathsToPaste = items.Where(i => !string.IsNullOrEmpty(i.Path)).Select(i => i.Path).ToList();
                    isCut = view.RequestedOperation == DataPackageOperation.Move;
                }
            }
            catch { }
        }

        if (pathsToPaste.Count == 0) return;

        await RunTransferWithProgressAsync(pathsToPaste, tab.CurrentPath, isCut);
        if (isCut)
        {
            _clipboardPaths.Clear();
            BtnPaste.IsEnabled = false;
        }
        await NavigateToAsync(tab.CurrentPath, recordHistory: false, recordRecent: false);
    }

    private static string GetUniqueDestination(string dir, string name)
    {
        var dst = Path.Combine(dir, name);
        if (!File.Exists(dst) && !Directory.Exists(dst)) return dst;

        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 1; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} - Copy ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
        return dst;
    }

    private async void BtnRename_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        var tab = ActiveTab;
        if (item is null || tab is null || IsReadOnlyVirtualLocation(tab.CurrentPath)) return;

        var newName = await ShowPromptAsync("Rename", "New name", item.Name, selectStemOnly: !item.IsDirectory);
        if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == item.Name) return;

        try
        {
            var dir = Path.GetDirectoryName(item.FullPath) ?? tab.CurrentPath;
            var dst = Path.Combine(dir, newName.Trim());
            await _engine.MovePathAsync(item.FullPath, dst);
            _undoMoveStack.Push((dst, item.FullPath));
            await NavigateToAsync(tab.CurrentPath, recordHistory: false, recordRecent: false);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Rename failed", ex.Message);
        }
    }

    private async void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = GetSelectedItems();
        var tab = ActiveTab;
        if (items.Count == 0 || tab is null || tab.CurrentPath == "HOME" || ZipBrowserService.IsZipVirtualPath(tab.CurrentPath) || _isDialogOpen) return;

        bool inBin = tab.CurrentPath == RecycleBinService.VirtualPath;
        _isDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = inBin ? "Delete from Recycle Bin" : "Move to Recycle Bin",
                Content = inBin
                    ? (items.Count == 1 ? $"Permanently delete \"{items[0].Name}\" from Recycle Bin?" : $"Permanently delete {items.Count} selected items from Recycle Bin?")
                    : (items.Count == 1 ? $"Move \"{items[0].Name}\" to the Recycle Bin?" : $"Move {items.Count} selected items to the Recycle Bin?"),
                PrimaryButtonText = inBin ? "Delete permanently" : "Move to Recycle Bin",
                CloseButtonText = "Cancel",
                DefaultButton = inBin ? ContentDialogButton.Close : ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        finally { _isDialogOpen = false; }

        await Task.Run(() =>
        {
            foreach (var item in items)
            {
                if (item.IsRecycleBinItem) RecycleBinService.DeleteFromRecycleBin(item);
                else AxilEngineService.SendToRecycleBin(item.FullPath);
            }
        });
        await NavigateToAsync(tab.CurrentPath, recordHistory: false, recordRecent: false);
    }

    // ==================== SORT, VIEW & THEME ====================
    private void SortHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string colTag } && Enum.TryParse<SortColumn>(colTag, out var col))
        {
            if (_sortColumn == col) _sortAscending = !_sortAscending;
            else { _sortColumn = col; _sortAscending = true; }
            ApplyFilterAndSort();
        }
    }

    private void SortMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string colTag } && Enum.TryParse<SortColumn>(colTag, out var col))
        {
            _sortColumn = col;
            ApplyFilterAndSort();
        }
    }

    private void SortOrder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string ord })
        {
            _sortAscending = ord == "Asc";
            ApplyFilterAndSort();
        }
    }

    private void ViewModeMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string mode } && Enum.TryParse<ExplorerViewMode>(mode, out var parsed))
            SetViewMode(parsed);
    }

    private void QuickView_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode } && Enum.TryParse<ExplorerViewMode>(mode, out var parsed))
            SetViewMode(parsed);
    }

    private void SetViewMode(ExplorerViewMode mode)
    {
        _viewMode = mode;
        _settings.Current.ViewMode = mode.ToString();
        _settings.Save();
        if (ActiveTab?.CurrentPath != "HOME")
        {
            ApplyViewModeVisibility();
            if (_viewMode != ExplorerViewMode.Details)
                StartThumbnailLoad(_visibleItems);
        }
    }

    private void ApplyViewModeVisibility()
    {
        DetailsViewContainer.Visibility = _viewMode == ExplorerViewMode.Details ? Visibility.Visible : Visibility.Collapsed;
        FileTilesView.Visibility = _viewMode == ExplorerViewMode.Tiles ? Visibility.Visible : Visibility.Collapsed;
        FileGridView.Visibility = _viewMode == ExplorerViewMode.LargeIcons ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MenuShowHidden_Click(object sender, RoutedEventArgs e)
    {
        _showHidden = MenuShowHidden.IsChecked;
        _settings.Current.ShowHidden = _showHidden;
        _settings.Save();
        ApplyFilterAndSort();
    }

    private void MenuShowExtensions_Click(object sender, RoutedEventArgs e)
    {
        _showFileExtensions = MenuShowExtensions.IsChecked;
        _settings.Current.ShowFileExtensions = _showFileExtensions;
        _settings.Save();
        ApplyFilterAndSort();
    }

    private async Task UndoLastMoveAsync()
    {
        if (_undoMoveStack.Count == 0) return;
        var (current, original) = _undoMoveStack.Pop();
        try
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                await _engine.MovePathAsync(current, original);
                if (ActiveTab is not null)
                    await NavigateToAsync(ActiveTab.CurrentPath, recordHistory: false, recordRecent: false);
            }
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Undo failed", ex.Message);
        }
    }

    private void BtnToggleInspector_Changed(object sender, RoutedEventArgs e)
    {
        if (InspectorPane is null || InspectorColumn is null) return;
        bool show = BtnToggleInspector.IsChecked == true;
        InspectorPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        InspectorColumn.Width = show ? new GridLength(308) : new GridLength(0);
        _settings.Current.ShowInspector = show;
        _settings.Save();
    }

    private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        var next = RootGrid.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        RootGrid.RequestedTheme = next;
        ThemeIcon.Glyph = next == ElementTheme.Dark ? "\uE706" : "\uE708";
        _settings.Current.Theme = next == ElementTheme.Dark ? "Dark" : "Light";
        _settings.Save();
        UpdateTitleBarColors();
    }

    // ==================== FOCUS-AWARE KEYBOARD SHORTCUTS ====================
    private bool IsTextInputFocused() =>
        FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox or AutoSuggestBox;

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        bool inText = IsTextInputFocused();

        if (ctrl && e.Key == VirtualKey.K) { BtnCommandPalette_Click(sender, e); e.Handled = true; return; }
        if (ctrl && e.Key == VirtualKey.T) { AddNewTab("HOME"); e.Handled = true; return; }
        if (ctrl && e.Key == VirtualKey.W)
        {
            if (ExplorerTabs.TabItems.Count > 1 && ExplorerTabs.SelectedItem is TabViewItem t)
                ExplorerTabs.TabItems.Remove(t);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == VirtualKey.Tab && ExplorerTabs.TabItems.Count > 1)
        {
            int idx = ExplorerTabs.SelectedIndex;
            ExplorerTabs.SelectedIndex = shift
                ? (idx - 1 + ExplorerTabs.TabItems.Count) % ExplorerTabs.TabItems.Count
                : (idx + 1) % ExplorerTabs.TabItems.Count;
            e.Handled = true;
            return;
        }
        if ((ctrl && e.Key == VirtualKey.L) || e.Key == VirtualKey.F4) { EnterPathEditMode(); e.Handled = true; return; }
        if (ctrl && e.Key == VirtualKey.F) { SearchBox.Focus(FocusState.Programmatic); e.Handled = true; return; }
        if (ctrl && shift && e.Key == VirtualKey.N) { BtnNewFolder_Click(sender, e); e.Handled = true; return; }
        if (alt && e.Key == VirtualKey.Left) { BtnBack_Click(sender, e); e.Handled = true; return; }
        if (alt && e.Key == VirtualKey.Right) { BtnForward_Click(sender, e); e.Handled = true; return; }
        if (alt && e.Key == VirtualKey.Up) { BtnUp_Click(sender, e); e.Handled = true; return; }
        if (alt && e.Key == VirtualKey.P) { BtnToggleInspector.IsChecked = !(BtnToggleInspector.IsChecked == true); e.Handled = true; return; }
        if (e.Key == VirtualKey.F3) { BtnToggleSplit.IsChecked = !(BtnToggleSplit.IsChecked == true); e.Handled = true; return; }
        if (e.Key == VirtualKey.F5) { BtnRefresh_Click(sender, e); e.Handled = true; return; }

        if (inText) return;

        if (e.Key == VirtualKey.Space && GetSelectedItems().Count > 0) { _ = ShowQuickLookAsync(); e.Handled = true; }
        else if (ctrl && e.Key == VirtualKey.A) { ActiveFileView.SelectAll(); e.Handled = true; }
        else if (ctrl && shift && e.Key == VirtualKey.C) { CtxCopyPath_Click(sender, e); e.Handled = true; }
        else if (ctrl && e.Key == VirtualKey.C) { BtnCopy_Click(sender, e); e.Handled = true; }
        else if (ctrl && e.Key == VirtualKey.X) { BtnCut_Click(sender, e); e.Handled = true; }
        else if (ctrl && e.Key == VirtualKey.V) { BtnPaste_Click(sender, e); e.Handled = true; }
        else if (ctrl && e.Key == VirtualKey.Z) { _ = UndoLastMoveAsync(); e.Handled = true; }
        else if (ctrl && e.Key == VirtualKey.D) { BtnDuplicate_Click(sender, e); e.Handled = true; }
        else if (alt && e.Key == VirtualKey.Enter) { CtxProperties_Click(sender, e); e.Handled = true; }
        else if (e.Key == VirtualKey.F2) { BtnRename_Click(sender, e); e.Handled = true; }
        else if (shift && e.Key == VirtualKey.Delete) { CtxPermanentDelete_Click(sender, e); e.Handled = true; }
        else if (e.Key == VirtualKey.Delete) { BtnDelete_Click(sender, e); e.Handled = true; }
        else if (e.Key == VirtualKey.Back) { BtnUp_Click(sender, e); e.Handled = true; }
        else if (e.Key == VirtualKey.Enter && GetSelectedItems().Count > 0) { OpenSelectedItem(); e.Handled = true; }
    }

    // ==================== DIALOG HELPERS ====================
    private async Task<string?> ShowPromptAsync(string title, string placeholder, string initialValue, bool selectStemOnly = false)
    {
        if (_isDialogOpen) return null;
        _isDialogOpen = true;
        try
        {
            var tb = new TextBox { PlaceholderText = placeholder, Text = initialValue };
            if (selectStemOnly)
            {
                int dot = initialValue.LastIndexOf('.');
                if (dot > 0) tb.Select(0, dot);
                else tb.SelectAll();
            }
            else
            {
                tb.SelectAll();
            }
            var dialog = new ContentDialog
            {
                Title = title,
                Content = tb,
                PrimaryButtonText = "OK",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary ? tb.Text : null;
        }
        finally { _isDialogOpen = false; }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        if (_isDialogOpen) return;
        _isDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = "OK",
                XamlRoot = RootGrid.XamlRoot
            };
            await dialog.ShowAsync();
        }
        finally { _isDialogOpen = false; }
    }
}
