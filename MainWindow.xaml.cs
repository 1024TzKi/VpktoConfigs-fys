using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using VpkToConfigs.Core;

namespace VpkToConfigs;

public partial class MainWindow : Window
{
    private readonly AppSettings settings;
    private readonly ObservableCollection<TranslationRow> rows = [];
    private readonly ICollectionView rowsView;
    private readonly ObservableCollection<WorkshopMapInfo> workshopMaps = [];
    private readonly ICollectionView workshopView;
    private readonly ObservableCollection<RewardStageRow> rewardStages = [];
    private readonly ObservableCollection<MapCfgItem> mapCfgItems = [];
    private readonly ICollectionView mapCfgView;
    private readonly ObservableCollection<BossCounterRow> bossCounters = [];
    private readonly ObservableCollection<BossBreakableRow> bossBreakables = [];
    private readonly ObservableCollection<BossMonsterRow> bossMonsters = [];
    private readonly ObservableCollection<EntWatchItemRow> entWatchItems = [];
    private readonly ObservableCollection<GitChangedFile> gitChanges = [];
    private readonly ObservableCollection<PullRequestSummary> myPullRequests = [];

    private GitRepoInfo? currentGitRepo;
    private string? activeGitHubToken;
    private string? lastPrUrl;
    private string? lastAutoPrTitleAction;
    private string? lastAutoPrTitleMap;
    private PullRequestSummary? activeEditingPr;
    private bool isRefreshingMyPrs;
    private string? lastMyPrsQueryKey;

    private string? activeBossPreviewSection;
    private int activeBossPreviewIndex = -1;
    private int activeEntWatchItemIndex = -1;
    private int activeEntWatchAbilityIndex = -1;
    private string? activeMapsPreviewField;

    private string? currentWorkshopFolder;
    private string? loadedPath;
    private bool loadedIsVpk;
    private string loadedHeader = TextHelper.Header();
    private JsonObject? loadedJsonRoot;
    private string? activeCfgBaseTemplate;
    private string? activeRewardsHeader;
    private string? activeBossesHeader;
    private string? activeEntWatchHeader;
    private IReadOnlyDictionary<string, string>? lastExtractedBossHammerIds;
    private bool hasExistingCfg;
    private bool hasExistingRewards;
    private bool hasExistingBosses;
    private bool hasExistingEntWatch;
    private bool bossesEdited;
    private bool hasExistingMaps;
    private bool hasExistingTranslations;
    private string? lastSyncedRepoMapKey;
    private enum AutoSaveKind { Translations, MapCfg, Rewards, Bosses, EntWatch, MapsJson, MappersJson }

    private readonly HashSet<AutoSaveKind> pendingAutoSaves = [];
    private readonly DispatcherTimer autoSaveTimer;
    private bool isAutoSaving;

    private CancellationTokenSource? activeCts;
    private CancellationTokenSource? workshopAuthorCts;
    private CancellationTokenSource? unpackDesktopCts;
    private string? lastUnpackedDesktopDir;
    private bool isBusy;
    private bool suppressSync;

    public MainWindow(string? initialPath = null)
    {
        settings = AppSettings.Load();
        NetworkHelper.ApplyProxy(settings.Proxy);
        ThemeManager.Apply(settings.Theme);

        InitializeComponent();
        RestoreWindowBounds();

        rowsView = CollectionViewSource.GetDefaultView(rows);
        rowsView.Filter = FilterRow;
        TranslationsGrid.ItemsSource = rowsView;

        workshopView = CollectionViewSource.GetDefaultView(workshopMaps);
        workshopView.Filter = FilterWorkshopMap;
        WorkshopListBox.ItemsSource = workshopView;

        RewardsGrid.ItemsSource = rewardStages;

        mapCfgView = CollectionViewSource.GetDefaultView(mapCfgItems);
        mapCfgView.Filter = FilterMapCfgItem;
        MapCfgGrid.ItemsSource = mapCfgView;

        BossCountersGrid.ItemsSource = bossCounters;
        BossBreakablesGrid.ItemsSource = bossBreakables;
        BossMonstersGrid.ItemsSource = bossMonsters;
        EntWatchItemsGrid.ItemsSource = entWatchItems;

        GitChangesGrid.ItemsSource = gitChanges;
        MyPrsGrid.ItemsSource = myPullRequests;

        autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        autoSaveTimer.Tick += AutoSaveTimer_Tick;

        BuildThemePresetButtons();
        LoadSettingsToUi();
        LoadGitHubSettingsToUi();
        RefreshCacheStats();
        UpdateRepoIndicator();
        UpdatePreviewList();
        UpdateGridStats();
        UpdateBossesPreview();
        UpdateEntWatchPreview();

        SourceInitialized += (_, _) => ThemeManager.Apply(settings.Theme, this);
        Loaded += async (_, _) =>
        {
            if (settings.WindowMaximized)
            {
                WindowState = WindowState.Maximized;
            }

            await RefreshGitInstallStatusAsync();
            await RefreshGitStatusAsync(silent: true);
            if (settings.GitHub.AutoSyncOnStartup && currentGitRepo is not null)
            {
                await AutoSyncRepoOnStartupAsync();
            }
        };
        Closing += (_, _) =>
        {
            activeCts?.Cancel();
            CancelWorkshopAuthorLookup();
            CancelDesktopUnpack();
            FlushPendingAutoSavesSync();
            SaveWindowBounds();
        };

        AppendLog("VpkToConfigs v2.3.3 已就绪。拖入 *_dir.vpk、创意工坊文件夹 或 .jsonc 即可开始。");

        if (!string.IsNullOrWhiteSpace(initialPath))
        {
            Loaded += async (_, _) => await LoadInputAsync(initialPath);
        }
    }

    // ------------------------------------------------------------------ Window Size Memory

    private void RestoreWindowBounds()
    {
        var workArea = SystemParameters.WorkArea;
        var maxW = Math.Max(640, workArea.Width - 24);
        var maxH = Math.Max(480, workArea.Height - 24);

        if (MinWidth > maxW)
        {
            MinWidth = maxW;
        }

        if (MinHeight > maxH)
        {
            MinHeight = maxH;
        }

        var targetW = settings.WindowWidth is > 400 and < 10000 ? settings.WindowWidth.Value : Width;
        var targetH = settings.WindowHeight is > 300 and < 10000 ? settings.WindowHeight.Value : Height;

        Width = Math.Clamp(targetW, MinWidth, maxW);
        Height = Math.Clamp(targetH, MinHeight, maxH);
    }

    private void SaveWindowBounds()
    {
        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height)
            : RestoreBounds;

        if (!double.IsNaN(bounds.Width) && !double.IsInfinity(bounds.Width) && bounds.Width >= 400)
        {
            settings.WindowWidth = Math.Round(bounds.Width);
        }

        if (!double.IsNaN(bounds.Height) && !double.IsInfinity(bounds.Height) && bounds.Height >= 300)
        {
            settings.WindowHeight = Math.Round(bounds.Height);
        }

        settings.WindowMaximized = WindowState == WindowState.Maximized;
        settings.Save();
    }

    // ------------------------------------------------------------------ Theme UI & Logic

    private void BuildThemePresetButtons()
    {
        ThemePresetsPanel.Children.Clear();

        foreach (var preset in ThemeManager.Presets)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };

            var dotBg = new Border
            {
                Width = 14,
                Height = 14,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(ThemeManager.ParseHex(preset.WindowBg, Colors.Black)),
                BorderBrush = new SolidColorBrush(ThemeManager.ParseHex(preset.Text, Colors.Gray)),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var dotAccent = new Border
            {
                Width = 14,
                Height = 14,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(ThemeManager.ParseHex(preset.Accent, Colors.Blue)),
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };

            panel.Children.Add(dotBg);
            panel.Children.Add(dotAccent);
            panel.Children.Add(new TextBlock { Text = preset.Name, VerticalAlignment = VerticalAlignment.Center });

            var btn = new Button
            {
                Content = panel,
                Margin = new Thickness(0, 0, 8, 8),
                Padding = new Thickness(10, 6, 12, 6),
                Tag = preset,
            };
            btn.Click += ThemePreset_Click;
            ThemePresetsPanel.Children.Add(btn);
        }
    }

    private void LoadThemeToUi()
    {
        var theme = settings.Theme;

        suppressSync = true;
        try
        {
            SelectThemeCombo(theme.Mode);

            RbThemeDark.IsChecked = string.Equals(theme.Mode, "Dark", StringComparison.OrdinalIgnoreCase);
            RbThemeLight.IsChecked = string.Equals(theme.Mode, "Light", StringComparison.OrdinalIgnoreCase);
            RbThemeCustom.IsChecked = string.Equals(theme.Mode, "Custom", StringComparison.OrdinalIgnoreCase);

            HexWindowBgBox.Text = theme.CustomWindowBg;
            HexCardBgBox.Text = theme.CustomCardBg;
            HexInputBgBox.Text = theme.CustomInputBg;
            HexAccentBox.Text = theme.CustomAccent;
            HexTextBox.Text = theme.CustomText;

            UpdateThemeSwatches();
        }
        finally
        {
            suppressSync = false;
        }
    }

    private void SelectThemeCombo(string mode)
    {
        for (var i = 0; i < QuickThemeCombo.Items.Count; i++)
        {
            if (QuickThemeCombo.Items[i] is ComboBoxItem item
                && string.Equals(item.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase))
            {
                QuickThemeCombo.SelectedIndex = i;
                return;
            }
        }

        QuickThemeCombo.SelectedIndex = 0;
    }

    private void UpdateThemeSwatches()
    {
        SwatchWindowBg.Background = new SolidColorBrush(ThemeManager.ParseHex(HexWindowBgBox.Text, Color.FromRgb(0x0F, 0x17, 0x2A)));
        SwatchCardBg.Background = new SolidColorBrush(ThemeManager.ParseHex(HexCardBgBox.Text, Color.FromRgb(0x1E, 0x29, 0x3B)));
        SwatchInputBg.Background = new SolidColorBrush(ThemeManager.ParseHex(HexInputBgBox.Text, Color.FromRgb(0x0B, 0x12, 0x20)));
        SwatchAccent.Background = new SolidColorBrush(ThemeManager.ParseHex(HexAccentBox.Text, Color.FromRgb(0x3B, 0x82, 0xF6)));
        SwatchText.Background = new SolidColorBrush(ThemeManager.ParseHex(HexTextBox.Text, Color.FromRgb(0xF8, 0xFA, 0xFC)));
    }

    private void ApplyAndPersistTheme(bool persist)
    {
        ThemeManager.Apply(settings.Theme, this);
        UpdateRepoIndicator();
        UpdateAuthorIndicator();
        RefreshAllPreviewOverlays();

        if (persist)
        {
            settings.Save();
        }
    }

    private void RefreshAllPreviewOverlays()
    {
        MapCfgPreviewOverlay?.RefreshVisual();
        RewardsPreviewOverlay?.RefreshVisual();
        BossesPreviewOverlay?.RefreshVisual();
        EntWatchPreviewOverlay?.RefreshVisual();
        MapsEntryPreviewOverlay?.RefreshVisual();
    }

    private void QuickThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressSync || QuickThemeCombo.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        var mode = item.Tag?.ToString() ?? "Dark";
        settings.Theme.Mode = mode;
        LoadThemeToUi();
        ApplyAndPersistTheme(persist: true);
    }

    private void ThemeModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (suppressSync)
        {
            return;
        }

        settings.Theme.Mode = RbThemeLight.IsChecked == true
            ? "Light"
            : RbThemeCustom.IsChecked == true
                ? "Custom"
                : "Dark";

        suppressSync = true;
        try
        {
            SelectThemeCombo(settings.Theme.Mode);
        }
        finally
        {
            suppressSync = false;
        }

        ApplyAndPersistTheme(persist: true);
    }

    private void ThemePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ThemePreset preset })
        {
            return;
        }

        settings.Theme.Mode = preset.Mode;
        settings.Theme.CustomWindowBg = preset.WindowBg;
        settings.Theme.CustomCardBg = preset.CardBg;
        settings.Theme.CustomInputBg = preset.InputBg;
        settings.Theme.CustomAccent = preset.Accent;
        settings.Theme.CustomText = preset.Text;

        LoadThemeToUi();
        ApplyAndPersistTheme(persist: true);
        AppendLog($"√ 已切换主题配色: {preset.Name}");
        SetStatus($"主题: {preset.Name}", StatusKind.Success);
    }

    private void CustomHexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (suppressSync)
        {
            return;
        }

        var changed = false;

        if (ThemeManager.TryParseHex(HexWindowBgBox.Text, out var w))
        {
            settings.Theme.CustomWindowBg = ThemeManager.ToHex(w);
            changed = true;
        }

        if (ThemeManager.TryParseHex(HexCardBgBox.Text, out var c))
        {
            settings.Theme.CustomCardBg = ThemeManager.ToHex(c);
            changed = true;
        }

        if (ThemeManager.TryParseHex(HexInputBgBox.Text, out var inp))
        {
            settings.Theme.CustomInputBg = ThemeManager.ToHex(inp);
            changed = true;
        }

        if (ThemeManager.TryParseHex(HexAccentBox.Text, out var acc))
        {
            settings.Theme.CustomAccent = ThemeManager.ToHex(acc);
            changed = true;
        }

        if (ThemeManager.TryParseHex(HexTextBox.Text, out var txt))
        {
            settings.Theme.CustomText = ThemeManager.ToHex(txt);
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        settings.Theme.Mode = "Custom";
        suppressSync = true;
        try
        {
            RbThemeCustom.IsChecked = true;
            SelectThemeCombo("Custom");
            UpdateThemeSwatches();
        }
        finally
        {
            suppressSync = false;
        }

        ApplyAndPersistTheme(persist: false);
    }

    private void PickColorInto(string label, TextBox targetBox)
    {
        var dialog = new ColorPickerDialog(label, targetBox.Text) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            targetBox.Text = dialog.SelectedHex;
            settings.Save();
        }
    }

    private void PickWindowBg_Click(object sender, RoutedEventArgs e) => PickColorInto("窗口背景色", HexWindowBgBox);
    private void PickWindowBg_Click(object sender, MouseButtonEventArgs e) => PickColorInto("窗口背景色", HexWindowBgBox);
    private void PickCardBg_Click(object sender, RoutedEventArgs e) => PickColorInto("卡片表面色", HexCardBgBox);
    private void PickCardBg_Click(object sender, MouseButtonEventArgs e) => PickColorInto("卡片表面色", HexCardBgBox);
    private void PickInputBg_Click(object sender, RoutedEventArgs e) => PickColorInto("输入框与日志底色", HexInputBgBox);
    private void PickInputBg_Click(object sender, MouseButtonEventArgs e) => PickColorInto("输入框与日志底色", HexInputBgBox);
    private void PickAccent_Click(object sender, RoutedEventArgs e) => PickColorInto("主题强调色", HexAccentBox);
    private void PickAccent_Click(object sender, MouseButtonEventArgs e) => PickColorInto("主题强调色", HexAccentBox);
    private void PickText_Click(object sender, RoutedEventArgs e) => PickColorInto("主文字颜色", HexTextBox);
    private void PickText_Click(object sender, MouseButtonEventArgs e) => PickColorInto("主文字颜色", HexTextBox);

    private void SaveTheme_Click(object sender, RoutedEventArgs e)
    {
        ApplyAndPersistTheme(persist: true);
        AppendLog($"√ 主题设置已保存（模式: {settings.Theme.Mode}）");
        SetStatus("主题已保存", StatusKind.Success);
    }

    private void ResetThemeDark_Click(object sender, RoutedEventArgs e)
    {
        settings.Theme = new ThemeSettings { Mode = "Dark" };
        LoadThemeToUi();
        ApplyAndPersistTheme(persist: true);
        AppendLog("√ 已重置为默认深色主题。");
    }

    private void ResetThemeLight_Click(object sender, RoutedEventArgs e)
    {
        settings.Theme = new ThemeSettings
        {
            Mode = "Light",
            CustomWindowBg = "#F1F5F9",
            CustomCardBg = "#FFFFFF",
            CustomInputBg = "#F8FAFC",
            CustomAccent = "#2563EB",
            CustomText = "#0F172A",
        };
        LoadThemeToUi();
        ApplyAndPersistTheme(persist: true);
        AppendLog("√ 已重置为默认浅色主题。");
    }

    // ------------------------------------------------------------------ Settings UI Sync

    private void LoadSettingsToUi()
    {
        suppressSync = true;
        try
        {
            RepoPathBox.Text = settings.Repo ?? string.Empty;
            SelectComboValue(QuickProviderCombo, settings.Provider);
            SelectComboValue(SettingsProviderCombo, settings.Provider);
            TargetLangBox.Text = settings.TargetLanguage;
            DelayMsBox.Text = settings.DelayMs.ToString(CultureInfo.InvariantCulture);
            AutoPunctuationCheck.IsChecked = settings.AutoNormalizePunctuation;
            AutoUnpackDesktopCheck.IsChecked = settings.AutoUnpackEntitiesToDesktop;

            BaiduAppIdBox.Text = settings.BaiduAppId ?? string.Empty;
            BaiduSecretBox.Password = SecretStore.Unprotect(settings.BaiduSecretEncrypted) ?? string.Empty;
            TencentIdBox.Text = settings.TencentSecretId ?? string.Empty;
            TencentKeyBox.Password = SecretStore.Unprotect(settings.TencentSecretKeyEncrypted) ?? string.Empty;
            TencentRegionBox.Text = settings.TencentRegion;

            OpenAiEndpointBox.Text = settings.OpenAiEndpoint;
            OpenAiModelBox.Text = settings.OpenAiModel;
            OpenAiKeyBox.Password = SecretStore.Unprotect(settings.OpenAiKeyEncrypted) ?? string.Empty;
            MyMemoryEmailBox.Text = settings.MyMemoryEmail ?? string.Empty;

            LoadConfigDefaultsToUi(settings.MapsDefaults, settings.RewardsDefaults);
            LoadMapCfgToUi(settings.MapCfgDefaults, useAsBaseline: true, isExistingRepoFile: false);
            LoadProxyToUi(settings.Proxy);
            ConfigPathText.Text = $"配置文件: {AppSettings.FilePath}";
        }
        finally
        {
            suppressSync = false;
        }

        LoadThemeToUi();
    }

    private void LoadConfigDefaultsToUi(MapsEntryDefaults maps, RewardDefaults rewards)
    {
        LoadMapsEntryToUi(maps);

        var count = Math.Clamp(rewards.StageCount, 1, 50);
        suppressSync = true;
        try
        {
            RewardStageCountBox.Text = count.ToString(CultureInfo.InvariantCulture);
            rewardStages.Clear();
            for (var i = 1; i <= count; i++)
            {
                var row = RewardStageRow.FromDefaults(i, rewards);
                row.PropertyChanged += RewardStageRow_PropertyChanged;
                rewardStages.Add(row);
            }
        }
        finally
        {
            suppressSync = false;
        }

        UpdateRewardsPreview();
        UpdateMapsEntryPreview();
    }

    // ------------------------------------------------------------------ Auto-Save Engine

    private void ScheduleAutoSave(AutoSaveKind kind)
    {
        if (suppressSync || !IsLoaded)
        {
            return;
        }

        pendingAutoSaves.Add(kind);
        autoSaveTimer.Stop();
        autoSaveTimer.Start();
    }

    private void ClearPendingAutoSaves()
    {
        autoSaveTimer.Stop();
        pendingAutoSaves.Clear();
    }

    private async void AutoSaveTimer_Tick(object? sender, EventArgs e)
    {
        autoSaveTimer.Stop();
        await FlushAutoSavesAsync();
    }

    private void FlushPendingAutoSavesSync()
    {
        autoSaveTimer.Stop();
        if (pendingAutoSaves.Count == 0 || isBusy || isAutoSaving)
        {
            return;
        }

        var kinds = pendingAutoSaves.ToList();
        pendingAutoSaves.Clear();
        ExecuteAutoSaves(kinds);
    }

    private async Task FlushAutoSavesAsync()
    {
        if (pendingAutoSaves.Count == 0 || isAutoSaving)
        {
            return;
        }

        if (isBusy)
        {
            // Retry shortly after current async operation finishes
            autoSaveTimer.Start();
            return;
        }

        var kinds = pendingAutoSaves.ToList();
        pendingAutoSaves.Clear();
        isAutoSaving = true;
        try
        {
            await Task.Yield();
            ExecuteAutoSaves(kinds);
        }
        finally
        {
            isAutoSaving = false;
        }
    }

    private void ExecuteAutoSaves(IReadOnlyList<AutoSaveKind> kinds)
    {
        var map = MapNameBox?.Text?.Trim() ?? string.Empty;
        var repo = RepoPathBox?.Text?.Trim() ?? string.Empty;
        var validRepo = RepoWriter.IsValid(repo) && !string.IsNullOrWhiteSpace(map);
        var savedLabels = new List<string>();

        try
        {
            if (kinds.Contains(AutoSaveKind.MapCfg) && validRepo)
            {
                var applyValues = activeCfgBaseTemplate is not null ? BuildAllMapCfgValues() : BuildMapCfgOverrides();
                RepoWriter.Write(
                    repo,
                    map,
                    new JsonObject(),
                    TextHelper.Header(),
                    [],
                    ReadMapsEntryFromUi(),
                    settings.RewardsDefaults,
                    new WriteSelection
                    {
                        WriteCfg = true,
                        WriteRewards = false,
                        WriteTranslations = false,
                        WriteBosses = false,
                        WriteMapsJson = false,
                        WriteMappersJson = false,
                    },
                    AppendLog,
                    cfgOverrides: applyValues,
                    existingCfgTemplate: activeCfgBaseTemplate);

                activeCfgBaseTemplate = RepoWriter.BuildCfg(map, applyValues, activeCfgBaseTemplate);
                hasExistingCfg = true;
                UpdateMapCfgPreview();
                savedLabels.Add($"{map}.cfg");
            }

            if (kinds.Contains(AutoSaveKind.Rewards) && validRepo && rewardStages.Count > 0)
            {
                var snapshot = rewardStages.ToList();
                RepoWriter.Write(
                    repo,
                    map,
                    new JsonObject(),
                    TextHelper.Header(),
                    [],
                    ReadMapsEntryFromUi(),
                    settings.RewardsDefaults,
                    new WriteSelection
                    {
                        WriteCfg = false,
                        WriteRewards = true,
                        WriteTranslations = false,
                        WriteBosses = false,
                        WriteMapsJson = false,
                        WriteMappersJson = false,
                    },
                    AppendLog,
                    rewardStages: snapshot,
                    existingRewardsHeader: activeRewardsHeader);

                hasExistingRewards = true;
                UpdateRewardsPreview();
                savedLabels.Add($"rewards/{map}.jsonc");
            }

            if (kinds.Contains(AutoSaveKind.Bosses) && validRepo)
            {
                var bossSnapshot = BuildBossConfigData();
                RepoWriter.Write(
                    repo,
                    map,
                    new JsonObject(),
                    TextHelper.Header(),
                    [],
                    ReadMapsEntryFromUi(),
                    settings.RewardsDefaults,
                    new WriteSelection
                    {
                        WriteCfg = false,
                        WriteRewards = false,
                        WriteTranslations = false,
                        WriteBosses = true,
                        WriteMapsJson = false,
                        WriteMappersJson = false,
                    },
                    AppendLog,
                    bossData: bossSnapshot,
                    existingBossesHeader: activeBossesHeader,
                    forceWriteBosses: true);

                hasExistingBosses = true;
                bossesEdited = false;
                UpdateBossesPreview();
                savedLabels.Add($"bosses/{map}.jsonc");
            }

            if (kinds.Contains(AutoSaveKind.EntWatch) && !string.IsNullOrWhiteSpace(map) && entWatchItems.Count > 0)
            {
                var snapshot = entWatchItems.ToList();
                var ciErrs = EntWatchExtractor.ValidateJsonc(EntWatchExtractor.BuildJsonc(snapshot, activeEntWatchHeader))
                    .Count(x => x.Severity == "P0");
                if (ciErrs == 0)
                {
                    var desktopPath = RepoWriter.WriteEntWatchToDesktop(map, snapshot, activeEntWatchHeader, AppendLog);
                    UpdateEntWatchPreview();
                    savedLabels.Add($"桌面/{Path.GetFileName(desktopPath)}");
                }
            }

            if (kinds.Contains(AutoSaveKind.MapsJson) && validRepo)
            {
                RepoWriter.Write(
                    repo,
                    map,
                    new JsonObject(),
                    TextHelper.Header(),
                    [],
                    ReadMapsEntryFromUi(),
                    settings.RewardsDefaults,
                    new WriteSelection
                    {
                        WriteCfg = false,
                        WriteRewards = false,
                        WriteTranslations = false,
                        WriteBosses = false,
                        WriteMapsJson = true,
                        WriteMappersJson = false,
                    },
                    AppendLog);

                hasExistingMaps = true;
                UpdateMapsEntryPreview();
                savedLabels.Add("maps.json");
            }

            if (kinds.Contains(AutoSaveKind.MappersJson) && validRepo)
            {
                var authors = ParseAuthorsOrEmpty();
                if (authors.Length > 0)
                {
                    RepoWriter.Write(
                        repo,
                        map,
                        new JsonObject(),
                        TextHelper.Header(),
                        authors,
                        ReadMapsEntryFromUi(),
                        settings.RewardsDefaults,
                        new WriteSelection
                        {
                            WriteCfg = false,
                            WriteRewards = false,
                            WriteTranslations = false,
                            WriteBosses = false,
                            WriteMapsJson = false,
                            WriteMappersJson = true,
                        },
                        AppendLog);

                    savedLabels.Add("mappers.json");
                }
            }

            if (kinds.Contains(AutoSaveKind.Translations) && rows.Count > 0)
            {
                var writeToRepo = (loadedIsVpk || loadedPath is null) && WriteToRepoCheck.IsChecked == true;
                if (writeToRepo && validRepo)
                {
                    var root = BuildOutputJsonObject();
                    RepoWriter.Write(
                        repo,
                        map,
                        root,
                        loadedHeader,
                        [],
                        ReadMapsEntryFromUi(),
                        settings.RewardsDefaults,
                        new WriteSelection
                        {
                            WriteCfg = false,
                            WriteRewards = false,
                            WriteTranslations = true,
                            WriteBosses = false,
                            WriteMapsJson = false,
                            WriteMappersJson = false,
                        },
                        AppendLog);

                    hasExistingTranslations = true;
                    savedLabels.Add($"translations/{map}.jsonc");
                }
                else if (!loadedIsVpk && loadedPath is not null)
                {
                    var root = BuildOutputJsonObject();
                    var targetPath = ResolveStandaloneOutputPath(map);
                    var body = root.ToJsonString(new System.Text.Json.JsonSerializerOptions
                    {
                        WriteIndented = true,
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    });
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(targetPath))!);
                    File.WriteAllText(targetPath, loadedHeader + body + Environment.NewLine, new System.Text.UTF8Encoding(false));
                    AppendLog($"√ 自动保存 {targetPath}");
                    savedLabels.Add(Path.GetFileName(targetPath));
                }
            }

            if (savedLabels.Count > 0)
            {
                UpdatePreviewList();
                SetStatus($"已自动保存: {string.Join(", ", savedLabels)}", StatusKind.Success);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"× 自动保存失败: {ex.Message}");
            SetStatus("自动保存失败", StatusKind.Warning);
        }
    }

    // ------------------------------------------------------------------ Existing Repo Config Sync

    private void SyncExistingRepoConfigsIfNeeded(bool force = false, bool clearAuthorIfMissing = false)
    {
        CancelWorkshopAuthorLookup();
        var repo = RepoPathBox?.Text?.Trim();
        var map = MapNameBox?.Text?.Trim();

        if (!RepoWriter.IsValid(repo) || string.IsNullOrWhiteSpace(map))
        {
            if (hasExistingCfg || hasExistingRewards || hasExistingBosses || hasExistingEntWatch || hasExistingMaps || hasExistingTranslations)
            {
                activeCfgBaseTemplate = null;
                activeRewardsHeader = null;
                activeBossesHeader = null;
                activeEntWatchHeader = null;
                hasExistingCfg = false;
                hasExistingRewards = false;
                hasExistingBosses = false;
                hasExistingEntWatch = false;
                bossesEdited = false;
                hasExistingMaps = false;
                hasExistingTranslations = false;
                lastSyncedRepoMapKey = null;
                LoadBossConfigToUi(null);
                LoadEntWatchToUi(null);
                UpdateMapCfgPreview();
                UpdateRewardsPreview();
                UpdateBossesPreview();
                UpdateEntWatchPreview();
                UpdateMapsEntryPreview();
                if (TranslationsSourceText is not null)
                {
                    TranslationsSourceText.Text = string.Empty;
                }
            }

            return;
        }

        var key = $"{Path.GetFullPath(repo!)}|{map}";
        if (!force && string.Equals(lastSyncedRepoMapKey, key, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lastSyncedRepoMapKey = key;
        var existing = RepoReader.Load(repo, map);
        ApplyExistingRepoConfigs(existing, map!, clearAuthorIfMissing, syncStandaloneTranslations: loadedPath is null);
    }

    private void ApplyExistingRepoConfigs(ExistingMapConfigs existing, string map, bool clearAuthorIfMissing, bool syncStandaloneTranslations)
    {
        var loadedParts = new List<string>();

        // 1. map-configs/<map>.cfg
        if (existing.CfgText is not null)
        {
            activeCfgBaseTemplate = existing.CfgText;
            hasExistingCfg = true;
            LoadMapCfgToUi(existing.CfgValues, useAsBaseline: true, isExistingRepoFile: true);
            loadedParts.Add("map-configs.cfg");
        }
        else
        {
            activeCfgBaseTemplate = null;
            hasExistingCfg = false;
            LoadMapCfgToUi(settings.MapCfgDefaults, useAsBaseline: true, isExistingRepoFile: false);
        }

        // 2. rewards/<map>.jsonc
        if (existing.RewardStages is { Count: > 0 })
        {
            activeRewardsHeader = existing.RewardsHeader;
            hasExistingRewards = true;
            LoadRewardStagesToUi(existing.RewardStages);
            loadedParts.Add($"rewards({existing.RewardStages.Count}关)");
        }
        else
        {
            activeRewardsHeader = null;
            hasExistingRewards = false;
            var defCount = Math.Clamp(settings.RewardsDefaults.StageCount, 1, 50);
            var defStages = Enumerable.Range(1, defCount)
                                      .Select(i => RewardStageRow.FromDefaults(i, settings.RewardsDefaults))
                                      .ToList();
            LoadRewardStagesToUi(defStages);
        }

        // 3. bosses/<map>.jsonc
        if (existing.BossesData is not null)
        {
            activeBossesHeader = existing.BossesHeader;
            hasExistingBosses = true;
            bossesEdited = false;
            LoadBossConfigToUi(existing.BossesData);
            loadedParts.Add("bosses.jsonc");
        }
        else
        {
            activeBossesHeader = null;
            hasExistingBosses = false;
            bossesEdited = false;
            LoadBossConfigToUi(null);
        }

        // 3.5 entWatches/<map>.jsonc
        if (existing.EntWatchItems is not null)
        {
            activeEntWatchHeader = existing.EntWatchHeader;
            hasExistingEntWatch = true;
            LoadEntWatchToUi(existing.EntWatchItems);
            loadedParts.Add($"entWatches({existing.EntWatchItems.Count}把)");
        }
        else
        {
            activeEntWatchHeader = null;
            hasExistingEntWatch = false;
            LoadEntWatchToUi(null);
        }

        // 4. maps.json
        if (existing.MapsEntry is not null)
        {
            hasExistingMaps = true;
            LoadMapsEntryToUi(existing.MapsEntry);
            loadedParts.Add("maps.json");
        }
        else
        {
            hasExistingMaps = false;
            LoadMapsEntryToUi(settings.MapsDefaults);
        }

        // 4. mappers.json & bosses checkbox state
        suppressSync = true;
        try
        {
            if (existing.Authors is { Length: > 0 })
            {
                AuthorBox.Text = string.Join(", ", existing.Authors.Select(x => x.ToString(CultureInfo.InvariantCulture)));
                loadedParts.Add($"mappers.json({existing.Authors.Length}位)");
            }
            else if (clearAuthorIfMissing)
            {
                AuthorBox.Text = string.Empty;
            }

            // Existing map without bosses config -> do not auto-generate bosses
            ChkBosses.IsChecked = !existing.HasAny || existing.HasBosses;
        }
        finally
        {
            suppressSync = false;
        }

        UpdateAuthorIndicator();

        // 5. translations/<map>.jsonc when browsing existing map without VPK
        if (syncStandaloneTranslations && existing.TranslationsRoot is not null)
        {
            hasExistingTranslations = true;
            loadedHeader = existing.TranslationsHeader ?? TextHelper.Header();
            loadedJsonRoot = existing.TranslationsRoot;
            rows.Clear();
            var idx = 1;
            foreach (var (k, node) in existing.TranslationsRoot)
            {
                if (node is not JsonObject entry || entry["translation"] is not JsonValue val)
                {
                    continue;
                }

                var current = val.GetValue<string>();
                var needs = TextHelper.NeedsTranslation(current);
                var row = new TranslationRow(current, needs ? TranslationRowStatus.Pending : TranslationRowStatus.Translated)
                {
                    Index = idx++,
                    Key = k,
                    SourceValue = current,
                    BackingNode = entry,
                };
                row.SetTranslatedProgrammatically(current, needs ? TranslationRowStatus.Pending : TranslationRowStatus.Translated, "仓库已有");
                rows.Add(row);
            }

            if (TranslationsSourceText is not null)
            {
                TranslationsSourceText.Text = $"已加载仓库现有 translations/{map}.jsonc（修改将直接更新源文件）";
            }

            loadedParts.Add($"translations({rows.Count}条)");
            UpdateGridStats();
        }
        else if (!hasExistingTranslations && TranslationsSourceText is not null)
        {
            TranslationsSourceText.Text = string.Empty;
        }

        UpdateMapCfgPreview();
        UpdateRewardsPreview();
        UpdateBossesPreview();
        UpdateEntWatchPreview();
        UpdateMapsEntryPreview();
        UpdatePreviewList();

        if (loadedParts.Count > 0)
        {
            AppendLog($"√ 检测到仓库已有 {map} 的配置，已实时加载: {string.Join("、", loadedParts)}（修改将直接更新源文件，不生成 .bak）");
        }
    }

    private void LoadRewardStagesToUi(IReadOnlyList<RewardStageRow> stages)
    {
        suppressSync = true;
        try
        {
            foreach (var old in rewardStages)
            {
                old.PropertyChanged -= RewardStageRow_PropertyChanged;
            }

            rewardStages.Clear();
            var idx = 1;
            foreach (var s in stages)
            {
                var row = new RewardStageRow
                {
                    Stage = idx++,
                    RankPasses = s.RankPasses,
                    RankDamage = s.RankDamage,
                    RankIntern = s.RankIntern,
                    EconPasses = s.EconPasses,
                    EconDamage = s.EconDamage,
                    EconIntern = s.EconIntern,
                };
                row.PropertyChanged += RewardStageRow_PropertyChanged;
                rewardStages.Add(row);
            }

            RewardStageCountBox.Text = rewardStages.Count.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            suppressSync = false;
        }
    }

    private void LoadMapsEntryToUi(MapsEntryDefaults maps)
    {
        var prevSuppress = suppressSync;
        suppressSync = true;
        try
        {
            MapsCooldownBox.Text = maps.Cooldown.ToString(CultureInfo.InvariantCulture);
            MapsPriceBox.Text = maps.Price.ToString(CultureInfo.InvariantCulture);
            if (maps.TryGetCertainTimesRange(out var startHour, out var endHour))
            {
                MapsCertainTimesStartBox.Text = startHour.ToString(CultureInfo.InvariantCulture);
                MapsCertainTimesEndBox.Text = endHour.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                MapsCertainTimesStartBox.Text = string.Empty;
                MapsCertainTimesEndBox.Text = string.Empty;
            }

            MapsReqOnlineBox.Text = maps.RequiredOnline.ToString(CultureInfo.InvariantCulture);
            MapsReqPlayersBox.Text = maps.RequiredPlayers.ToString(CultureInfo.InvariantCulture);
            MapsNominationCheck.IsChecked = maps.Nomination;
            MapsAdminCheck.IsChecked = maps.Admin;
        }
        finally
        {
            suppressSync = prevSuppress;
        }
    }

    private MapsEntryDefaults ReadMapsEntryFromUi() => new()
    {
        Cooldown = ParseInt(MapsCooldownBox.Text, 100),
        Price = ParseInt(MapsPriceBox.Text, 300),
        CertainTimes = MapsEntryDefaults.FormatCertainTimesRange(MapsCertainTimesStartBox.Text, MapsCertainTimesEndBox.Text),
        RequiredOnline = ParseInt(MapsReqOnlineBox.Text, 600),
        RequiredPlayers = ParseInt(MapsReqPlayersBox.Text, -1),
        Nomination = MapsNominationCheck.IsChecked == true,
        Admin = MapsAdminCheck.IsChecked == true,
    };

    private void ClearMapsCertainTimes_Click(object sender, RoutedEventArgs e)
    {
        suppressSync = true;
        try
        {
            MapsCertainTimesStartBox.Text = string.Empty;
            MapsCertainTimesEndBox.Text = string.Empty;
        }
        finally
        {
            suppressSync = false;
        }

        activeMapsPreviewField = "certainTimes";
        UpdateMapsEntryPreview();
        SyncMapsEntryPreviewHighlight(scrollIntoView: true);
        ScheduleAutoSave(AutoSaveKind.MapsJson);
    }

    private void MapsControl_FocusOrClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string field } && !string.IsNullOrWhiteSpace(field))
        {
            activeMapsPreviewField = field;
            SyncMapsEntryPreviewHighlight(scrollIntoView: true);
        }
    }

    private void MapsFieldChanged(object sender, RoutedEventArgs e)
    {
        if (!suppressSync && IsLoaded)
        {
            if (sender is FrameworkElement { Tag: string field } && !string.IsNullOrWhiteSpace(field))
            {
                activeMapsPreviewField = field;
            }

            UpdateMapsEntryPreview();
            ScheduleAutoSave(AutoSaveKind.MapsJson);
        }
    }

    private void UpdateMapsEntryPreview()
    {
        if (MapsEntryPreviewBox is null)
        {
            return;
        }

        var map = MapNameBox?.Text?.Trim();
        var effectiveMap = string.IsNullOrWhiteSpace(map) ? "ze_map_name" : map;
        var tag = hasExistingMaps ? "（仓库现有 — 修改将直接更新）" : "（新建默认）";

        var current = ReadMapsEntryFromUi();
        if (MapsCertainTimesSummaryText is not null)
        {
            MapsCertainTimesSummaryText.Text = current.DescribeCertainTimes();
        }

        MapsEntryPreviewTitle.Text = $"maps.json 条目实时预览 {tag}";
        MapsSourceHintText.Text = hasExistingMaps
            ? $"已加载仓库 maps.json 中 {effectiveMap} 的现有配置，保存时直接更新原条目"
            : $"仓库 maps.json 中尚无 {effectiveMap}，保存时将按字母序插入";

        var previewText = "{\n" + RepoWriter.BuildMapsEntry(effectiveMap, current) + "\n}\n";
        SetPreviewTextPreservingView(
            MapsEntryPreviewBox,
            MapsEntryPreviewOverlay,
            previewText,
            () => ResolveMapsEntryHighlightRange(previewText));
    }

    private void CopyMapsPreview_Click(object sender, RoutedEventArgs e)
    {
        UpdateMapsEntryPreview();
        Clipboard.SetText(MapsEntryPreviewBox.Text);
        SetStatus("maps.json 条目已复制", StatusKind.Success);
    }

    private async void WriteMapsEntryOnly_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        var map = MapNameBox.Text.Trim();
        var repo = RepoPathBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(map) || !RepoWriter.IsValid(repo))
        {
            ThemedDialog.Show(this, "请先填写地图名称并配置有效的仓库根目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var entry = ReadMapsEntryFromUi();
        SetBusy(true, "正在写入 maps.json...");
        try
        {
            await Task.Run(() => RepoWriter.Write(
                repo,
                map,
                new JsonObject(),
                TextHelper.Header(),
                [],
                entry,
                settings.RewardsDefaults,
                new WriteSelection
                {
                    WriteCfg = false,
                    WriteRewards = false,
                    WriteTranslations = false,
                    WriteBosses = false,
                    WriteMapsJson = true,
                    WriteMappersJson = false,
                },
                msg => Dispatcher.InvokeAsync(() => AppendLog(msg))));

            hasExistingMaps = true;
            UpdateMapsEntryPreview();
            UpdatePreviewList();
            SetStatus($"maps.json 已更新 {map}", StatusKind.Success);
        }
        catch (Exception ex)
        {
            AppendLog($"× 写入 maps.json 失败: {ex.Message}");
            SetStatus("写入失败", StatusKind.Error);
            ThemedDialog.Show(this, $"写入 maps.json 失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ------------------------------------------------------------------ Map Configs Tab Logic

    private void LoadMapCfgToUi(IReadOnlyDictionary<string, string>? overrides, bool useAsBaseline = true, bool isExistingRepoFile = false)
    {
        suppressSync = true;
        try
        {
            foreach (var old in mapCfgItems)
            {
                old.PropertyChanged -= MapCfgItem_PropertyChanged;
            }

            mapCfgItems.Clear();
            foreach (var item in RepoWriter.LoadCfgItems(overrides, useAsBaseline, isExistingRepoFile))
            {
                item.PropertyChanged += MapCfgItem_PropertyChanged;
                mapCfgItems.Add(item);
            }
        }
        finally
        {
            suppressSync = false;
        }

        UpdateMapCfgPreview();
    }

    private void MapCfgItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!suppressSync && e.PropertyName == nameof(MapCfgItem.Value))
        {
            UpdateMapCfgPreview();
            ScheduleAutoSave(AutoSaveKind.MapCfg);
        }
    }

    private Dictionary<string, string> BuildMapCfgOverrides()
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in mapCfgItems)
        {
            if (item.IsDifferentFromDefault && !string.IsNullOrWhiteSpace(item.Value))
            {
                dict[item.Name] = item.Value;
            }
        }

        return dict;
    }

    private Dictionary<string, string> BuildAllMapCfgValues()
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in mapCfgItems)
        {
            if (!string.IsNullOrWhiteSpace(item.Value))
            {
                dict[item.Name] = item.Value;
            }
        }

        return dict;
    }

    private void UpdateMapCfgPreview()
    {
        if (MapCfgPreviewBox is null)
        {
            return;
        }

        var map = MapNameBox?.Text?.Trim();
        var effectiveMap = string.IsNullOrWhiteSpace(map) ? "{{MAP}}" : map;
        var sourceTag = hasExistingCfg ? "（仓库现有 — 直接更新）" : "（新建模版）";

        MapCfgPreviewTitle.Text = string.IsNullOrWhiteSpace(map)
            ? "map-configs/<map>.cfg 实时预览"
            : $"map-configs/{map}.cfg {sourceTag}";

        var overrides = BuildMapCfgOverrides();
        var applyValues = activeCfgBaseTemplate is not null ? BuildAllMapCfgValues() : overrides;
        var modifiedCount = mapCfgItems.Count(x => x.IsModified);
        var previewText = RepoWriter.BuildCfg(effectiveMap, applyValues, activeCfgBaseTemplate);
        SetPreviewTextPreservingView(
            MapCfgPreviewBox,
            MapCfgPreviewOverlay,
            previewText,
            () => ResolveMapCfgHighlightRange(previewText));
        MapCfgStatsText.Text = hasExistingCfg
            ? $"共 {mapCfgItems.Count} 项参数  |  已加载仓库现有文件（相对现存值已修改 {modifiedCount} 项）"
            : $"共 {mapCfgItems.Count} 项参数  |  已修改 {modifiedCount} 项";
    }

    private void MapCfgFilterChanged(object sender, EventArgs e)
    {
        mapCfgView?.Refresh();
    }

    private bool FilterMapCfgItem(object obj)
    {
        if (obj is not MapCfgItem item)
        {
            return false;
        }

        var category = (MapCfgCategoryCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "全部";
        if (category == "仅看已修改" && !item.IsModified)
        {
            return false;
        }

        if (category != "全部" && category != "仅看已修改"
            && !string.Equals(item.Category, category, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var query = MapCfgSearchBox?.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(query))
        {
            return item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                   || item.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
                   || item.Category.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private void MapCfgGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!suppressSync)
        {
            SyncMapCfgPreviewHighlight(scrollIntoView: true);
        }
    }

    private void RewardsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!suppressSync)
        {
            SyncRewardsPreviewHighlight(scrollIntoView: true);
        }
    }

    private void BossSubTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || suppressSync || !ReferenceEquals(e.OriginalSource, BossSubTabs))
        {
            return;
        }

        switch (BossSubTabs.SelectedIndex)
        {
            case 0:
                activeBossPreviewSection = "Counters";
                activeBossPreviewIndex = BossCountersGrid.SelectedIndex;
                break;
            case 1:
                activeBossPreviewSection = "Breakables";
                activeBossPreviewIndex = BossBreakablesGrid.SelectedIndex;
                break;
            case 2:
                activeBossPreviewSection = "Monsters";
                activeBossPreviewIndex = BossMonstersGrid.SelectedIndex;
                break;
        }

        SyncBossesPreviewHighlight(scrollIntoView: true);
    }

    private void BossCountersGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!suppressSync && BossCountersGrid.SelectedIndex >= 0)
        {
            activeBossPreviewSection = "Counters";
            activeBossPreviewIndex = BossCountersGrid.SelectedIndex;
            SyncBossesPreviewHighlight(scrollIntoView: true);
        }
    }

    private void BossBreakablesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!suppressSync && BossBreakablesGrid.SelectedIndex >= 0)
        {
            activeBossPreviewSection = "Breakables";
            activeBossPreviewIndex = BossBreakablesGrid.SelectedIndex;
            SyncBossesPreviewHighlight(scrollIntoView: true);
        }
    }

    private void BossMonstersGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!suppressSync && BossMonstersGrid.SelectedIndex >= 0)
        {
            activeBossPreviewSection = "Monsters";
            activeBossPreviewIndex = BossMonstersGrid.SelectedIndex;
            SyncBossesPreviewHighlight(scrollIntoView: true);
        }
    }

    private void EntWatchAbilitiesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!suppressSync && EntWatchAbilitiesGrid.SelectedIndex >= 0)
        {
            activeEntWatchItemIndex = EntWatchItemsGrid.SelectedIndex;
            activeEntWatchAbilityIndex = EntWatchAbilitiesGrid.SelectedIndex;
            SyncEntWatchPreviewHighlight(scrollIntoView: true);
        }
    }

    private void PreviewLinkedGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid grid || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        var row = FindAncestor<DataGridRow>(source);
        if (row is null)
        {
            return;
        }

        var clickedItem = row.Item;
        Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(grid.SelectedItem, clickedItem) || row.IsSelected)
            {
                SyncPreviewHighlightForGrid(grid, scrollIntoView: true);
            }
        }, DispatcherPriority.Input);
    }

    private static void SetPreviewTextPreservingView(
        TextBox box,
        PreviewHighlightOverlay? overlay,
        string newText,
        Func<PreviewLineRange?> resolveRange,
        bool scrollToHighlight = false)
    {
        var range = resolveRange();
        if (string.Equals(box.Text, newText, StringComparison.Ordinal))
        {
            overlay?.SetHighlight(range, scrollIntoView: scrollToHighlight);
            return;
        }

        var prevOffset = overlay?.GetVerticalOffset() ?? 0;
        box.Text = newText;
        overlay?.SetHighlight(
            range,
            scrollIntoView: scrollToHighlight,
            restoreOffset: scrollToHighlight ? null : prevOffset,
            ensureVisible: !scrollToHighlight);
    }

    private PreviewLineRange? ResolveMapCfgHighlightRange(string? previewText)
        => MapCfgGrid?.SelectedItem is MapCfgItem item
            ? PreviewSpanLocator.FindMapCfgBlock(previewText, item.Name)
            : null;

    private void SyncMapCfgPreviewHighlight(bool scrollIntoView)
        => MapCfgPreviewOverlay?.SetHighlight(ResolveMapCfgHighlightRange(MapCfgPreviewBox?.Text), scrollIntoView);

    private PreviewLineRange? ResolveRewardsHighlightRange(string? previewText)
    {
        if (RewardsGrid?.SelectedItem is not RewardStageRow row)
        {
            return null;
        }

        var idx = rewardStages.IndexOf(row);
        if (idx < 0)
        {
            return null;
        }

        return PreviewSpanLocator.FindJsonPropertyBlock(
            previewText,
            (idx + 1).ToString(CultureInfo.InvariantCulture),
            rootObjectOnly: true);
    }

    private void SyncRewardsPreviewHighlight(bool scrollIntoView)
        => RewardsPreviewOverlay?.SetHighlight(ResolveRewardsHighlightRange(RewardsPreviewBox?.Text), scrollIntoView);

    private PreviewLineRange? ResolveBossesHighlightRange(string? previewText)
    {
        if (string.IsNullOrEmpty(previewText) || string.IsNullOrWhiteSpace(activeBossPreviewSection))
        {
            return null;
        }

        if (activeBossPreviewSection == "Proxy")
        {
            return PreviewSpanLocator.FindJsonPropertyBlock(previewText, "Proxy", rootObjectOnly: true);
        }

        if (activeBossPreviewIndex >= 0)
        {
            var elem = PreviewSpanLocator.FindJsonArrayElementBlock(previewText, activeBossPreviewSection, activeBossPreviewIndex);
            if (elem is not null)
            {
                return elem;
            }
        }

        return PreviewSpanLocator.FindJsonPropertyBlock(previewText, activeBossPreviewSection, rootObjectOnly: true);
    }

    private void SyncBossesPreviewHighlight(bool scrollIntoView)
        => BossesPreviewOverlay?.SetHighlight(ResolveBossesHighlightRange(BossesPreviewBox?.Text), scrollIntoView);

    private PreviewLineRange? ResolveEntWatchHighlightRange(string? previewText)
    {
        if (string.IsNullOrEmpty(previewText))
        {
            return null;
        }

        var itemIdx = activeEntWatchItemIndex;
        if (itemIdx < 0 && EntWatchItemsGrid?.SelectedIndex >= 0)
        {
            itemIdx = EntWatchItemsGrid.SelectedIndex;
        }

        if (itemIdx < 0 || itemIdx >= entWatchItems.Count)
        {
            return null;
        }

        if (activeEntWatchAbilityIndex >= 0)
        {
            var abRange = PreviewSpanLocator.FindNestedArrayElementBlock(previewText, itemIdx, "abilities", activeEntWatchAbilityIndex);
            if (abRange is not null)
            {
                return abRange;
            }
        }

        return PreviewSpanLocator.FindTopLevelArrayElementBlock(previewText, itemIdx);
    }

    private void SyncEntWatchPreviewHighlight(bool scrollIntoView)
        => EntWatchPreviewOverlay?.SetHighlight(ResolveEntWatchHighlightRange(EntWatchPreviewBox?.Text), scrollIntoView);

    private PreviewLineRange? ResolveMapsEntryHighlightRange(string? previewText)
        => !string.IsNullOrWhiteSpace(activeMapsPreviewField)
            ? PreviewSpanLocator.FindJsonPropertyBlock(previewText, activeMapsPreviewField, rootObjectOnly: false, ignoreCase: true)
            : null;

    private void SyncMapsEntryPreviewHighlight(bool scrollIntoView)
        => MapsEntryPreviewOverlay?.SetHighlight(ResolveMapsEntryHighlightRange(MapsEntryPreviewBox?.Text), scrollIntoView);

    private void SyncPreviewHighlightForGrid(DataGrid grid, bool scrollIntoView)
    {
        if (ReferenceEquals(grid, MapCfgGrid))
        {
            SyncMapCfgPreviewHighlight(scrollIntoView);
        }
        else if (ReferenceEquals(grid, RewardsGrid))
        {
            SyncRewardsPreviewHighlight(scrollIntoView);
        }
        else if (ReferenceEquals(grid, BossCountersGrid))
        {
            activeBossPreviewSection = "Counters";
            activeBossPreviewIndex = BossCountersGrid.SelectedIndex;
            SyncBossesPreviewHighlight(scrollIntoView);
        }
        else if (ReferenceEquals(grid, BossBreakablesGrid))
        {
            activeBossPreviewSection = "Breakables";
            activeBossPreviewIndex = BossBreakablesGrid.SelectedIndex;
            SyncBossesPreviewHighlight(scrollIntoView);
        }
        else if (ReferenceEquals(grid, BossMonstersGrid))
        {
            activeBossPreviewSection = "Monsters";
            activeBossPreviewIndex = BossMonstersGrid.SelectedIndex;
            SyncBossesPreviewHighlight(scrollIntoView);
        }
        else if (ReferenceEquals(grid, EntWatchItemsGrid))
        {
            activeEntWatchItemIndex = EntWatchItemsGrid.SelectedIndex;
            activeEntWatchAbilityIndex = -1;
            SyncEntWatchPreviewHighlight(scrollIntoView);
        }
        else if (ReferenceEquals(grid, EntWatchAbilitiesGrid))
        {
            activeEntWatchItemIndex = EntWatchItemsGrid.SelectedIndex;
            activeEntWatchAbilityIndex = EntWatchAbilitiesGrid.SelectedIndex;
            SyncEntWatchPreviewHighlight(scrollIntoView);
        }
    }

    private void MapCfgGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.InvokeAsync(UpdateMapCfgPreview);
    }

    private void MapCfgValueBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        InlineCell_GotKeyboardFocus(sender, e);
    }

    private void InlineCell_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is DependencyObject dep)
        {
            var grid = SelectOwningDataGridRow(dep);
            if (grid is not null)
            {
                SyncPreviewHighlightForGrid(grid, scrollIntoView: true);
            }
        }

        if (sender is TextBox tb)
        {
            tb.SelectAll();
        }
    }

    private void InlineCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is DependencyObject dep)
        {
            var grid = SelectOwningDataGridRow(dep);
            if (grid is not null)
            {
                SyncPreviewHighlightForGrid(grid, scrollIntoView: true);
            }
        }
    }

    private static DataGrid? SelectOwningDataGridRow(DependencyObject dep)
    {
        var row = FindAncestor<DataGridRow>(dep);
        if (row is not null && !row.IsSelected)
        {
            row.IsSelected = true;
        }

        return FindAncestor<DataGrid>(row ?? dep);
    }

    private static T? FindAncestor<T>(DependencyObject? dep) where T : DependencyObject
    {
        var cur = dep;
        while (cur is not null and not T)
        {
            cur = VisualTreeHelper.GetParent(cur);
        }

        return cur as T;
    }

    private void ResetMapCfg_Click(object sender, RoutedEventArgs e)
    {
        suppressSync = true;
        try
        {
            foreach (var item in mapCfgItems)
            {
                item.Value = item.DefaultValue;
            }
        }
        finally
        {
            suppressSync = false;
        }

        mapCfgView?.Refresh();
        UpdateMapCfgPreview();
        ScheduleAutoSave(AutoSaveKind.MapCfg);
        AppendLog("√ 已将 31 项 map-configs 参数恢复为 v26 默认值。");
    }

    private void ImportMapCfg_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要导入的 map-configs .cfg 文件",
            Filter = "CFG 文件 (*.cfg)|*.cfg|所有文件 (*.*)|*.*",
        };

        var repo = RepoPathBox.Text.Trim();
        var cfgDir = Path.Combine(repo, "csgo", "cfg", "map-configs");
        if (Directory.Exists(cfgDir))
        {
            dialog.InitialDirectory = cfgDir;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var imported = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in File.ReadLines(dialog.FileName))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                var m = System.Text.RegularExpressions.Regex.Match(line, @"^([a-zA-Z0-9_]+)\s+""([^""]*)""");
                if (m.Success)
                {
                    imported[m.Groups[1].Value] = m.Groups[2].Value.Trim();
                }
            }

            var applied = 0;
            suppressSync = true;
            try
            {
                foreach (var item in mapCfgItems)
                {
                    if (imported.TryGetValue(item.Name, out var val))
                    {
                        item.Value = val;
                        applied++;
                    }
                }
            }
            finally
            {
                suppressSync = false;
            }

            mapCfgView?.Refresh();
            UpdateMapCfgPreview();
            if (applied > 0)
            {
                ScheduleAutoSave(AutoSaveKind.MapCfg);
            }

            AppendLog($"√ 已从 {Path.GetFileName(dialog.FileName)} 导入 {applied} 项 ConVar 参数。");
            SetStatus($"已导入 {applied} 项参数", StatusKind.Success);
        }
        catch (Exception ex)
        {
            AppendLog($"× 导入 cfg 失败: {ex.Message}");
            ThemedDialog.Show(this, $"导入 cfg 失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CopyMapCfgPreview_Click(object sender, RoutedEventArgs e)
    {
        MapCfgGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        MapCfgGrid.CommitEdit(DataGridEditingUnit.Row, true);
        UpdateMapCfgPreview();
        Clipboard.SetText(MapCfgPreviewBox.Text);
        SetStatus("cfg 配置已复制", StatusKind.Success);
    }

    private async void WriteMapCfgOnly_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        MapCfgGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        MapCfgGrid.CommitEdit(DataGridEditingUnit.Row, true);
        UpdateMapCfgPreview();

        var map = MapNameBox.Text.Trim();
        var repo = RepoPathBox.Text.Trim();
        var applyValues = activeCfgBaseTemplate is not null ? BuildAllMapCfgValues() : BuildMapCfgOverrides();

        if (!string.IsNullOrWhiteSpace(map) && RepoWriter.IsValid(repo))
        {
            SetBusy(true, "正在写入 map-configs...");
            try
            {
                await Task.Run(() => RepoWriter.Write(
                    repo,
                    map,
                    new JsonObject(),
                    TextHelper.Header(),
                    [],
                    ReadMapsEntryFromUi(),
                    settings.RewardsDefaults,
                    new WriteSelection
                    {
                        WriteCfg = true,
                        WriteRewards = false,
                        WriteTranslations = false,
                        WriteBosses = false,
                        WriteMapsJson = false,
                        WriteMappersJson = false,
                    },
                    msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                    cfgOverrides: applyValues,
                    existingCfgTemplate: activeCfgBaseTemplate));

                activeCfgBaseTemplate = RepoWriter.BuildCfg(map, applyValues, activeCfgBaseTemplate);
                hasExistingCfg = true;
                UpdateMapCfgPreview();
                UpdatePreviewList();
                SetStatus($"已更新 {map}.cfg", StatusKind.Success);
            }
            catch (Exception ex)
            {
                AppendLog($"× 写入 cfg 失败: {ex.Message}");
                SetStatus("写入失败", StatusKind.Error);
                ThemedDialog.Show(this, $"写入 cfg 失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetBusy(false);
            }

            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "保存 map-configs .cfg 文件",
            Filter = "CFG 文件 (*.cfg)|*.cfg|所有文件 (*.*)|*.*",
            FileName = string.IsNullOrWhiteSpace(map) ? "map-config.cfg" : map + ".cfg",
        };

        if (dialog.ShowDialog(this) == true)
        {
            var effectiveMap = string.IsNullOrWhiteSpace(map) ? Path.GetFileNameWithoutExtension(dialog.FileName) : map;
            var content = RepoWriter.BuildCfg(effectiveMap, applyValues, activeCfgBaseTemplate);
            await File.WriteAllTextAsync(dialog.FileName, content, new System.Text.UTF8Encoding(false));
            AppendLog($"√ 已保存 cfg 到 {dialog.FileName}");
            SetStatus("cfg 已保存", StatusKind.Success);
        }
    }

    // ------------------------------------------------------------------ Bosses Tab Logic

    private void LoadBossConfigToUi(BossConfigData? data)
    {
        suppressSync = true;
        try
        {
            foreach (var old in bossCounters) old.PropertyChanged -= BossRow_PropertyChanged;
            foreach (var old in bossBreakables) old.PropertyChanged -= BossRow_PropertyChanged;
            foreach (var old in bossMonsters) old.PropertyChanged -= BossRow_PropertyChanged;

            bossCounters.Clear();
            bossBreakables.Clear();
            bossMonsters.Clear();

            BossProxyCheck.IsChecked = data?.Proxy == true;

            if (data is not null)
            {
                foreach (var c in data.Counters)
                {
                    c.PropertyChanged += BossRow_PropertyChanged;
                    bossCounters.Add(c);
                }

                foreach (var b in data.Breakables)
                {
                    b.PropertyChanged += BossRow_PropertyChanged;
                    bossBreakables.Add(b);
                }

                foreach (var m in data.Monsters)
                {
                    m.PropertyChanged += BossRow_PropertyChanged;
                    bossMonsters.Add(m);
                }
            }
        }
        finally
        {
            suppressSync = false;
        }

        activeBossPreviewSection = null;
        activeBossPreviewIndex = -1;
        UpdateBossesPreview();
    }

    private BossConfigData BuildBossConfigData() => new()
    {
        Proxy = BossProxyCheck.IsChecked == true,
        Counters = bossCounters.ToList(),
        Breakables = bossBreakables.ToList(),
        Monsters = bossMonsters.ToList(),
    };

    private void BossRow_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!suppressSync && IsLoaded)
        {
            bossesEdited = true;
            UpdateBossesPreview();
            ScheduleAutoSave(AutoSaveKind.Bosses);
        }
    }

    private void BossProxyCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!suppressSync && IsLoaded)
        {
            bossesEdited = true;
            activeBossPreviewSection = BossProxyCheck.IsChecked == true ? "Proxy" : null;
            activeBossPreviewIndex = -1;
            UpdateBossesPreview();
            SyncBossesPreviewHighlight(scrollIntoView: true);
            ScheduleAutoSave(AutoSaveKind.Bosses);
        }
    }

    private void BossGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction == DataGridEditAction.Commit)
        {
            Dispatcher.InvokeAsync(() =>
            {
                bossesEdited = true;
                UpdateBossesPreview();
                ScheduleAutoSave(AutoSaveKind.Bosses);
            });
        }
    }

    private void AddBossCounter_Click(object sender, RoutedEventArgs e)
    {
        var row = new BossCounterRow();
        row.PropertyChanged += BossRow_PropertyChanged;
        bossCounters.Add(row);
        BossSubTabs.SelectedIndex = 0;
        BossCountersGrid.SelectedItem = row;
        activeBossPreviewSection = "Counters";
        activeBossPreviewIndex = bossCounters.Count - 1;
        bossesEdited = true;
        UpdateBossesPreview();
        SyncBossesPreviewHighlight(scrollIntoView: true);
        ScheduleAutoSave(AutoSaveKind.Bosses);
    }

    private void AddBossBreakable_Click(object sender, RoutedEventArgs e)
    {
        var row = new BossBreakableRow();
        row.PropertyChanged += BossRow_PropertyChanged;
        bossBreakables.Add(row);
        BossSubTabs.SelectedIndex = 1;
        BossBreakablesGrid.SelectedItem = row;
        activeBossPreviewSection = "Breakables";
        activeBossPreviewIndex = bossBreakables.Count - 1;
        bossesEdited = true;
        UpdateBossesPreview();
        SyncBossesPreviewHighlight(scrollIntoView: true);
        ScheduleAutoSave(AutoSaveKind.Bosses);
    }

    private void AddBossMonster_Click(object sender, RoutedEventArgs e)
    {
        var row = new BossMonsterRow();
        row.PropertyChanged += BossRow_PropertyChanged;
        bossMonsters.Add(row);
        BossSubTabs.SelectedIndex = 2;
        BossMonstersGrid.SelectedItem = row;
        activeBossPreviewSection = "Monsters";
        activeBossPreviewIndex = bossMonsters.Count - 1;
        bossesEdited = true;
        UpdateBossesPreview();
        SyncBossesPreviewHighlight(scrollIntoView: true);
        ScheduleAutoSave(AutoSaveKind.Bosses);
    }

    private void DeleteBossRow_Click(object sender, RoutedEventArgs e)
    {
        var removed = false;
        switch (BossSubTabs.SelectedIndex)
        {
            case 0 when BossCountersGrid.SelectedItem is BossCounterRow c:
                c.PropertyChanged -= BossRow_PropertyChanged;
                bossCounters.Remove(c);
                removed = true;
                break;
            case 1 when BossBreakablesGrid.SelectedItem is BossBreakableRow b:
                b.PropertyChanged -= BossRow_PropertyChanged;
                bossBreakables.Remove(b);
                removed = true;
                break;
            case 2 when BossMonstersGrid.SelectedItem is BossMonsterRow m:
                m.PropertyChanged -= BossRow_PropertyChanged;
                bossMonsters.Remove(m);
                removed = true;
                break;
        }

        if (removed)
        {
            bossesEdited = true;
            UpdateBossesPreview();
            ScheduleAutoSave(AutoSaveKind.Bosses);
        }
    }

    private string? ResolveVpkForBossOperation()
    {
        if (loadedIsVpk && !string.IsNullOrWhiteSpace(loadedPath) && File.Exists(loadedPath))
        {
            return loadedPath;
        }

        var dlg = new OpenFileDialog
        {
            Title = "选择要提取/校验 Boss 的 VPK 文件 (*_dir.vpk)",
            Filter = "Valve VPK 文件 (*.vpk)|*.vpk|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) == true)
        {
            var (resolved, warning, isVpk) = MapExtractor.ResolveInputPath(dlg.FileName);
            if (!string.IsNullOrWhiteSpace(warning)) AppendLog(warning);
            if (isVpk && resolved is not null) return resolved;
        }

        return null;
    }

    private async void ExtractBossesFromVpk_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy) return;

        var vpkPath = ResolveVpkForBossOperation();
        if (vpkPath is null)
        {
            ThemedDialog.Show(this, "请先拖入或选择一个 CS2 地图 VPK 文件。", "未加载 VPK", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        CommitBossGrids();
        var mapHint = MapNameBox.Text.Trim();
        SetBusy(true, "正在从 VPK 智能提取 Boss...");
        MainProgress.IsIndeterminate = true;
        ProgressText.Text = $"正在分析 {Path.GetFileName(vpkPath)} 的 Boss 实体链路...";

        try
        {
            var res = await Task.Run(() => BossExtractor.ExtractFromVpk(
                vpkPath,
                string.IsNullOrWhiteSpace(mapHint) ? null : mapHint,
                msg => Dispatcher.InvokeAsync(() => AppendLog(msg))));

            lastExtractedBossHammerIds = res.EntityHammerIds;

            var extracted = res.Config;
            var bCount = extracted.Counters.Count(c => !string.IsNullOrWhiteSpace(c.Backup));
            var mCount = extracted.Counters.Count(c => string.IsNullOrWhiteSpace(c.Backup) && !string.IsNullOrWhiteSpace(c.Mass));
            var sCount = extracted.Counters.Count - bCount - mCount;

            if (!extracted.HasAnyContent)
            {
                var emptyMsg = res.HasPointScript
                    ? $"已扫描 {res.EntityCount} 个实体，未检测到常规 Boss 实体。\n\n检测到该地图包含 point_script / logic_script 脚本，可能是脚本控制血量的地图，可按需手动勾选「Proxy 代理模式」。"
                    : $"已扫描 {res.EntityCount} 个实体，未在地图 {res.MapName} 中检测到 Boss Counter / Breakable / Monster。";
                BossExtractHintText.Text = res.HasPointScript
                    ? "提示：地图含 point_script/logic_script 且无常规 Counter，请确认是否需要勾选 Proxy"
                    : $"已完成扫描（{res.EntityCount} 个实体），未检出常规 Boss";
                AppendLog($"Boss 提取完成 ({res.MapName}): 0 条结果" + (res.HasPointScript ? "（含 point_script）" : string.Empty));
                SetStatus("未检出常规 Boss", StatusKind.Warning);
                ThemedDialog.Show(this, emptyMsg, "智能提取结果", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Preserve existing Chinese display names on matched iterator / target / identity
            var existingCounterDisplay = bossCounters
                .Where(x => !string.IsNullOrWhiteSpace(x.Iterator) && !string.IsNullOrWhiteSpace(x.Display) && !string.Equals(x.Display, x.Iterator, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.Iterator.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Display.Trim(), StringComparer.OrdinalIgnoreCase);

            var existingBreakableDisplay = bossBreakables
                .Where(x => !string.IsNullOrWhiteSpace(x.Target) && !string.IsNullOrWhiteSpace(x.Display) && !string.Equals(x.Display, x.Target, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.Target.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Display.Trim(), StringComparer.OrdinalIgnoreCase);

            var existingMonsterDisplay = bossMonsters
                .Where(x => !string.IsNullOrWhiteSpace(x.Identity) && !string.IsNullOrWhiteSpace(x.Display))
                .GroupBy(x => x.Identity.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Display.Trim(), StringComparer.OrdinalIgnoreCase);

            foreach (var c in extracted.Counters)
            {
                if (existingCounterDisplay.TryGetValue(c.Iterator, out var oldDisp)) c.Display = oldDisp;
            }
            foreach (var b in extracted.Breakables)
            {
                if (existingBreakableDisplay.TryGetValue(b.Target, out var oldDisp)) b.Display = oldDisp;
            }
            foreach (var m in extracted.Monsters)
            {
                if (existingMonsterDisplay.TryGetValue(m.Identity, out var oldDisp)) m.Display = oldDisp;
            }

            var hasExistingRows = bossCounters.Count > 0 || bossBreakables.Count > 0 || bossMonsters.Count > 0 || BossProxyCheck.IsChecked == true;
            if (hasExistingRows)
            {
                var confirm = ThemedDialog.Show(
                    this,
                    $"已从 {res.MapName}（{res.EntityCount} 个实体）提取出：\n" +
                    $"• Counters: {extracted.Counters.Count}（backup: {bCount} / mass: {mCount} / 单血条: {sCount}）\n" +
                    $"• Breakables: {extracted.Breakables.Count}\n" +
                    $"• Monsters: {extracted.Monsters.Count}\n\n" +
                    "是否用提取结果替换当前 Boss 配置列表？\n（已匹配条目的自定义中文 display 名称会自动保留）",
                    "覆盖当前 Boss 配置？",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes)
                {
                    SetStatus("已取消覆盖", StatusKind.Warning);
                    return;
                }
            }

            if (string.IsNullOrWhiteSpace(MapNameBox.Text))
            {
                suppressSync = true;
                try { MapNameBox.Text = res.MapName; }
                finally { suppressSync = false; }
            }

            LoadBossConfigToUi(extracted);
            bossesEdited = true;
            UpdateBossesPreview();
            ScheduleAutoSave(AutoSaveKind.Bosses);

            if (extracted.Counters.Count > 0) BossSubTabs.SelectedIndex = 0;
            else if (extracted.Breakables.Count > 0) BossSubTabs.SelectedIndex = 1;
            else if (extracted.Monsters.Count > 0) BossSubTabs.SelectedIndex = 2;

            var summary = $"已提取 {res.MapName}: Counters={extracted.Counters.Count} ({bCount} backup / {mCount} mass / {sCount} 单血), Breakables={extracted.Breakables.Count}, Monsters={extracted.Monsters.Count}";
            if (res.HasPointScript) summary += " · 地图含 point_script";
            BossExtractHintText.Text = summary;
            AppendLog("⚡ " + summary);
            ProgressText.Text = summary;
            SetStatus("Boss 提取完成", StatusKind.Success);
        }
        catch (Exception ex)
        {
            AppendLog($"× 智能提取 Boss 失败: {ex.Message}");
            SetStatus("Boss 提取失败", StatusKind.Error);
            ThemedDialog.Show(this, $"提取 Boss 失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            MainProgress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    private async void AuditBossesAgainstVpk_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy) return;

        CommitBossGrids();
        var data = BuildBossConfigData();
        if (!data.HasAnyContent)
        {
            ThemedDialog.Show(this, "当前 Boss 配置为空，请先加载已有配置或点击「⚡ 智能提取 Boss」。", "无需校验", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var vpkPath = ResolveVpkForBossOperation();
        if (vpkPath is null) return;

        var mapHint = MapNameBox.Text.Trim();
        SetBusy(true, "正在对照 VPK 校验 Boss 配置...");
        MainProgress.IsIndeterminate = true;

        try
        {
            var audit = await Task.Run(() => BossExtractor.AuditConfigAgainstVpk(
                data,
                vpkPath,
                string.IsNullOrWhiteSpace(mapHint) ? null : mapHint,
                msg => Dispatcher.InvokeAsync(() => AppendLog(msg))));

            if (audit.Issues.Count == 0)
            {
                BossExtractHintText.Text = $"✔ 校验通过：{audit.MapName}（{audit.EntityCount} 个实体），未发现实体缺失或方向错误";
                AppendLog($"✔ Boss 配置校验通过 ({audit.MapName}): 0 个问题");
                SetStatus("Boss 校验通过", StatusKind.Success);
                ThemedDialog.Show(this, $"对照 {audit.MapName}（{audit.EntityCount} 个实体）校验完成，未发现配置错误！", "校验通过", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var p0 = audit.Issues.Count(i => i.Severity == "P0");
            var p1 = audit.Issues.Count(i => i.Severity == "P1");
            var p2 = audit.Issues.Count(i => i.Severity == "P2");

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"共发现 {audit.Issues.Count} 处问题（P0 严重: {p0} · P1 逻辑: {p1} · P2 建议: {p2}）：");
            sb.AppendLine();
            foreach (var issue in audit.Issues.Take(15))
            {
                sb.AppendLine($"[{issue.Severity}] {issue.Subject}");
                sb.AppendLine($"  问题: {issue.Problem}");
                sb.AppendLine($"  建议: {issue.Suggestion}");
            }
            if (audit.Issues.Count > 15)
            {
                sb.AppendLine($"... 其余 {audit.Issues.Count - 15} 条已输出到下方运行日志。");
            }

            AppendLog($"--- Boss 校验报告 ({audit.MapName}): P0={p0}, P1={p1}, P2={p2} ---");
            foreach (var issue in audit.Issues)
            {
                AppendLog($"  [{issue.Severity}] {issue.Subject} -> {issue.Problem} | {issue.Suggestion}");
            }

            BossExtractHintText.Text = $"⚠ 校验发现 {audit.Issues.Count} 处问题（P0={p0}, P1={p1}, P2={p2}）";
            SetStatus($"发现 {audit.Issues.Count} 处 Boss 问题", p0 > 0 ? StatusKind.Error : StatusKind.Warning);

            ThemedDialog.Show(
                this,
                sb.ToString().TrimEnd(),
                $"Boss 配置校验报告 ({audit.MapName})",
                MessageBoxButton.OK,
                p0 > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"× Boss 校验失败: {ex.Message}");
            SetStatus("校验失败", StatusKind.Error);
            ThemedDialog.Show(this, $"Boss 校验失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            MainProgress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    private async void ConvertBossRowToMonster_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy) return;
        CommitBossGrids();

        string? entityName = null;
        string? display = null;
        string? knownHid = null;
        BossCounterRow? srcCounter = null;
        BossBreakableRow? srcBreakable = null;

        if (BossSubTabs.SelectedIndex == 0 && BossCountersGrid.SelectedItem is BossCounterRow c)
        {
            srcCounter = c;
            entityName = c.Iterator.Trim();
            display = string.IsNullOrWhiteSpace(c.Display) ? entityName : c.Display.Trim();
            knownHid = c.HammerId;
        }
        else if (BossSubTabs.SelectedIndex == 1 && BossBreakablesGrid.SelectedItem is BossBreakableRow b)
        {
            srcBreakable = b;
            entityName = b.Target.Trim();
            display = string.IsNullOrWhiteSpace(b.Display) ? entityName : b.Display.Trim();
            knownHid = b.HammerId;
        }
        else
        {
            ThemedDialog.Show(this, "请先在 Counters 或 Breakables 列表中选中要转换的一行。", "未选中行", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (string.IsNullOrWhiteSpace(knownHid) && !string.IsNullOrWhiteSpace(entityName))
        {
            if (lastExtractedBossHammerIds is not null && lastExtractedBossHammerIds.TryGetValue(entityName, out var cachedHid))
            {
                knownHid = cachedHid;
            }
            else if (loadedIsVpk && !string.IsNullOrWhiteSpace(loadedPath) && File.Exists(loadedPath))
            {
                var vpk = loadedPath;
                var mapHint = MapNameBox.Text.Trim();
                SetBusy(true, "正在查询 HammerUniqueId...");
                try
                {
                    knownHid = await Task.Run(() => BossExtractor.LookupHammerId(vpk, entityName, string.IsNullOrWhiteSpace(mapHint) ? null : mapHint));
                }
                finally
                {
                    SetBusy(false);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(knownHid))
        {
            ThemedDialog.Show(this, $"未能从当前 VPK 中找到实体 '{entityName}' 的 HammerUniqueId。\n请确保已加载对应地图的 VPK，或在 Monsters 页手动填写 identity。", "未找到 HammerID", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (srcCounter is not null)
        {
            srcCounter.PropertyChanged -= BossRow_PropertyChanged;
            bossCounters.Remove(srcCounter);
        }
        else if (srcBreakable is not null)
        {
            srcBreakable.PropertyChanged -= BossRow_PropertyChanged;
            bossBreakables.Remove(srcBreakable);
        }

        var monster = new BossMonsterRow { Identity = knownHid, Display = display ?? entityName ?? knownHid };
        monster.PropertyChanged += BossRow_PropertyChanged;
        bossMonsters.Add(monster);
        BossSubTabs.SelectedIndex = 2;
        BossMonstersGrid.SelectedItem = monster;
        activeBossPreviewSection = "Monsters";
        activeBossPreviewIndex = bossMonsters.Count - 1;
        bossesEdited = true;
        UpdateBossesPreview();
        SyncBossesPreviewHighlight(scrollIntoView: true);
        ScheduleAutoSave(AutoSaveKind.Bosses);
        SetStatus($"已将 {entityName} 转为 Monster (HammerID={knownHid})", StatusKind.Success);
    }

    private void UpdateBossesPreview()
    {
        if (BossesPreviewBox is null)
        {
            return;
        }

        var map = MapNameBox?.Text?.Trim();
        var repo = RepoPathBox?.Text?.Trim();
        var isExisting = !string.IsNullOrWhiteSpace(map) && !string.IsNullOrWhiteSpace(repo) && RepoWriter.IsExistingMap(repo, map);
        var sourceTag = hasExistingBosses
            ? "（仓库现有 — 直接更新）"
            : isExisting ? "（已有地图无 Boss — 修改后自动创建）" : "（新建模版）";

        BossesPreviewTitle.Text = string.IsNullOrWhiteSpace(map)
            ? "bosses/<map>.jsonc 实时预览"
            : $"bosses/{map}.jsonc {sourceTag}";

        BossStatsText.Text = $"Counters: {bossCounters.Count}  ·  Breakables: {bossBreakables.Count}  ·  Monsters: {bossMonsters.Count}";

        var data = BuildBossConfigData();
        var previewText = data.HasAnyContent || hasExistingBosses
            ? RepoWriter.BuildBosses(data, activeBossesHeader)
            : RepoWriter.BuildBosses();
        SetPreviewTextPreservingView(
            BossesPreviewBox,
            BossesPreviewOverlay,
            previewText,
            () => ResolveBossesHighlightRange(previewText));
    }

    private void CopyBossesPreview_Click(object sender, RoutedEventArgs e)
    {
        CommitBossGrids();
        UpdateBossesPreview();
        Clipboard.SetText(BossesPreviewBox.Text);
        SetStatus("Boss 配置已复制", StatusKind.Success);
    }

    private void CommitBossGrids()
    {
        BossCountersGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        BossCountersGrid.CommitEdit(DataGridEditingUnit.Row, true);
        BossBreakablesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        BossBreakablesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        BossMonstersGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        BossMonstersGrid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    private async void WriteBossesOnly_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        CommitBossGrids();
        UpdateBossesPreview();

        var map = MapNameBox.Text.Trim();
        var repo = RepoPathBox.Text.Trim();
        var data = BuildBossConfigData();

        if (!string.IsNullOrWhiteSpace(map) && RepoWriter.IsValid(repo))
        {
            pendingAutoSaves.Remove(AutoSaveKind.Bosses);
            SetBusy(true, "正在写入 bosses...");
            try
            {
                await Task.Run(() => RepoWriter.Write(
                    repo,
                    map,
                    new JsonObject(),
                    TextHelper.Header(),
                    [],
                    ReadMapsEntryFromUi(),
                    settings.RewardsDefaults,
                    new WriteSelection
                    {
                        WriteCfg = false,
                        WriteRewards = false,
                        WriteTranslations = false,
                        WriteBosses = true,
                        WriteMapsJson = false,
                        WriteMappersJson = false,
                    },
                    msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                    bossData: data,
                    existingBossesHeader: activeBossesHeader,
                    forceWriteBosses: true));

                hasExistingBosses = true;
                bossesEdited = false;
                UpdateBossesPreview();
                UpdatePreviewList();
                SetStatus($"已更新 bosses/{map}.jsonc", StatusKind.Success);
            }
            catch (Exception ex)
            {
                AppendLog($"× 写入 bosses 失败: {ex.Message}");
                SetStatus("写入失败", StatusKind.Error);
                ThemedDialog.Show(this, $"写入 bosses 失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetBusy(false);
            }

            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "保存 bosses 配置文件",
            Filter = "JSONC 文件 (*.jsonc)|*.jsonc|所有文件 (*.*)|*.*",
            FileName = string.IsNullOrWhiteSpace(map) ? "bosses.jsonc" : map + ".jsonc",
        };

        if (dialog.ShowDialog(this) == true)
        {
            var content = data.HasAnyContent ? RepoWriter.BuildBosses(data, activeBossesHeader) : RepoWriter.BuildBosses();
            await File.WriteAllTextAsync(dialog.FileName, content, new System.Text.UTF8Encoding(false));
            AppendLog($"√ 已保存 bosses 配置到 {dialog.FileName}");
            SetStatus("bosses 已保存", StatusKind.Success);
        }
    }

    // ------------------------------------------------------------------ EntWatch v28 Tab Logic

    private void LoadEntWatchToUi(List<EntWatchItemRow>? items)
    {
        suppressSync = true;
        try
        {
            foreach (var old in entWatchItems)
            {
                old.PropertyChanged -= EntWatchItem_PropertyChanged;
                foreach (var ab in old.Abilities) ab.PropertyChanged -= EntWatchAbility_PropertyChanged;
            }
            entWatchItems.Clear();

            if (items is not null)
            {
                foreach (var it in items)
                {
                    it.PropertyChanged += EntWatchItem_PropertyChanged;
                    foreach (var ab in it.Abilities) ab.PropertyChanged += EntWatchAbility_PropertyChanged;
                    entWatchItems.Add(it);
                }
            }

            if (entWatchItems.Count > 0)
            {
                EntWatchItemsGrid.SelectedIndex = 0;
                EntWatchAbilitiesGrid.ItemsSource = entWatchItems[0].Abilities;
                activeEntWatchItemIndex = 0;
                activeEntWatchAbilityIndex = -1;
            }
            else
            {
                EntWatchAbilitiesGrid.ItemsSource = null;
                activeEntWatchItemIndex = -1;
                activeEntWatchAbilityIndex = -1;
            }
        }
        finally
        {
            suppressSync = false;
        }

        UpdateEntWatchAbilityHeader();
        UpdateEntWatchPreview();
    }

    private void EntWatchItemsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EntWatchAbilitiesGrid is null) return;
        EntWatchAbilitiesGrid.ItemsSource = EntWatchItemsGrid.SelectedItem is EntWatchItemRow item ? item.Abilities : null;
        UpdateEntWatchAbilityHeader();
        if (!suppressSync)
        {
            activeEntWatchItemIndex = EntWatchItemsGrid.SelectedIndex;
            activeEntWatchAbilityIndex = -1;
            SyncEntWatchPreviewHighlight(scrollIntoView: true);
        }
    }

    private void UpdateEntWatchAbilityHeader()
    {
        if (EntWatchAbilityHeaderText is null) return;
        if (EntWatchItemsGrid?.SelectedItem is EntWatchItemRow item)
        {
            EntWatchAbilityHeaderText.Text = $"「{item.Name}」(weaponId={item.WeaponId}) 的技能列表 ({item.Abilities.Count}) — mode: 0无 1提示 2CD 3次数 4次+CD 5N次CD 6/7燃料 8计数";
        }
        else
        {
            EntWatchAbilityHeaderText.Text = "选中神器的技能列表 (abilities) — mode: 0无 1提示 2CD 3次数 4次+CD 5N次CD 6/7燃料 8计数";
        }
    }

    private void EntWatchItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (suppressSync || (e.PropertyName is not null && e.PropertyName.EndsWith("Text", StringComparison.Ordinal))) return;
        UpdateEntWatchAbilityHeader();
        UpdateEntWatchPreview();
        ScheduleAutoSave(AutoSaveKind.EntWatch);
    }

    private void EntWatchAbility_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (suppressSync || (e.PropertyName is not null && e.PropertyName.EndsWith("Text", StringComparison.Ordinal))) return;
        UpdateEntWatchPreview();
        ScheduleAutoSave(AutoSaveKind.EntWatch);
    }

    private void EntWatchValueBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: EntWatchItemRow item })
        {
            item.NormalizeTexts();
        }
        else if (sender is FrameworkElement { DataContext: EntWatchAbilityRow ab })
        {
            ab.NormalizeTexts();
        }
    }

    private void EntWatchGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            UpdateEntWatchAbilityHeader();
            UpdateEntWatchPreview();
            ScheduleAutoSave(AutoSaveKind.EntWatch);
        }, DispatcherPriority.Background);
    }

    private void CommitEntWatchGrids()
    {
        EntWatchItemsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        EntWatchItemsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        EntWatchAbilitiesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        EntWatchAbilitiesGrid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    private void AddEntWatchItem_Click(object sender, RoutedEventArgs e)
    {
        var item = new EntWatchItemRow
        {
            Name = "新神器",
            ShortName = "神器",
            WeaponId = string.Empty,
            Team = 3,
            Slot = 1,
            Count = 1,
            Ui = true,
        };
        item.PropertyChanged += EntWatchItem_PropertyChanged;
        entWatchItems.Add(item);
        EntWatchItemsGrid.SelectedItem = item;
        EntWatchItemsGrid.ScrollIntoView(item);
        activeEntWatchItemIndex = entWatchItems.Count - 1;
        activeEntWatchAbilityIndex = -1;
        UpdateEntWatchPreview();
        SyncEntWatchPreviewHighlight(scrollIntoView: true);
    }

    private void DeleteEntWatchItem_Click(object sender, RoutedEventArgs e)
    {
        if (EntWatchItemsGrid.SelectedItem is not EntWatchItemRow item) return;
        item.PropertyChanged -= EntWatchItem_PropertyChanged;
        foreach (var ab in item.Abilities) ab.PropertyChanged -= EntWatchAbility_PropertyChanged;
        entWatchItems.Remove(item);
        if (entWatchItems.Count > 0) EntWatchItemsGrid.SelectedIndex = 0;
        else EntWatchAbilitiesGrid.ItemsSource = null;
        UpdateEntWatchAbilityHeader();
        UpdateEntWatchPreview();
        ScheduleAutoSave(AutoSaveKind.EntWatch);
    }

    private void AddEntWatchAbility_Click(object sender, RoutedEventArgs e)
    {
        if (EntWatchItemsGrid.SelectedItem is not EntWatchItemRow item)
        {
            ThemedDialog.Show(this, "请先在上方神器列表中选中一把神器。", "未选中神器", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var ab = new EntWatchAbilityRow
        {
            Type = "button",
            Event = "OnPressed",
            HammerId = string.Empty,
            Mode = 2,
            Cooldown = "60",
            Message = true,
        };
        ab.PropertyChanged += EntWatchAbility_PropertyChanged;
        item.Abilities.Add(ab);
        item.NotifyAbilityCountChanged();
        EntWatchAbilitiesGrid.SelectedItem = ab;
        activeEntWatchItemIndex = EntWatchItemsGrid.SelectedIndex;
        activeEntWatchAbilityIndex = item.Abilities.Count - 1;
        UpdateEntWatchAbilityHeader();
        UpdateEntWatchPreview();
        SyncEntWatchPreviewHighlight(scrollIntoView: true);
        ScheduleAutoSave(AutoSaveKind.EntWatch);
    }

    private void DeleteEntWatchAbility_Click(object sender, RoutedEventArgs e)
    {
        if (EntWatchItemsGrid.SelectedItem is not EntWatchItemRow item) return;
        if (EntWatchAbilitiesGrid.SelectedItem is not EntWatchAbilityRow ab) return;
        ab.PropertyChanged -= EntWatchAbility_PropertyChanged;
        item.Abilities.Remove(ab);
        item.NotifyAbilityCountChanged();
        activeEntWatchAbilityIndex = EntWatchAbilitiesGrid.SelectedIndex;
        UpdateEntWatchAbilityHeader();
        UpdateEntWatchPreview();
        ScheduleAutoSave(AutoSaveKind.EntWatch);
    }

    private void UpdateEntWatchPreview()
    {
        if (EntWatchPreviewBox is null) return;

        var map = MapNameBox?.Text?.Trim()?.ToLowerInvariant();
        var desktopPath = RepoWriter.GetEntWatchDesktopPath(map);
        var existsOnDesktop = !string.IsNullOrWhiteSpace(map) && File.Exists(desktopPath);
        var sourceTag = existsOnDesktop
            ? "（桌面已存在 — 直接更新 · 不加入仓库）"
            : "（生成到本地桌面 · 不加入仓库）";

        EntWatchPreviewTitle.Text = string.IsNullOrWhiteSpace(map)
            ? "桌面/<map>.jsonc (v28 · 不写入仓库)"
            : $"桌面/{map}.jsonc {sourceTag}";

        var hmCnt = entWatchItems.Count(x => x.Team == 3);
        var zmCnt = entWatchItems.Count(x => x.Team == 2);
        var abCnt = entWatchItems.Sum(x => x.Abilities.Count);
        EntWatchStatsText.Text = $"神器: {entWatchItems.Count}  ·  人类: {hmCnt}  ·  僵尸: {zmCnt}  ·  技能: {abCnt}";

        var jsonc = EntWatchExtractor.BuildJsonc(entWatchItems, activeEntWatchHeader);
        SetPreviewTextPreservingView(
            EntWatchPreviewBox,
            EntWatchPreviewOverlay,
            jsonc,
            () => ResolveEntWatchHighlightRange(jsonc));

        if (entWatchItems.Count == 0)
        {
            EntWatchCiBadgeText.Text = "v28 格式就绪";
            EntWatchCiBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            return;
        }

        var issues = EntWatchExtractor.ValidateJsonc(jsonc);
        var p0 = issues.Count(x => x.Severity == "P0");
        var p2 = issues.Count(x => x.Severity == "P2");
        if (p0 == 0 && p2 == 0)
        {
            EntWatchCiBadgeText.Text = "✔ v28 CI 校验通过";
            EntWatchCiBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "TextPreviewAction");
        }
        else if (p0 == 0)
        {
            EntWatchCiBadgeText.Text = $"✔ CI 通过（{p2} 项 HUD 提醒）";
            EntWatchCiBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "TextAccent");
        }
        else
        {
            EntWatchCiBadgeText.Text = $"⚠ 发现 {p0} 项 CI/运行期错误";
            EntWatchCiBadgeText.Foreground = Brushes.IndianRed;
        }
    }

    private void CopyEntWatchPreview_Click(object sender, RoutedEventArgs e)
    {
        CommitEntWatchGrids();
        UpdateEntWatchPreview();
        Clipboard.SetText(EntWatchPreviewBox.Text);
        SetStatus("EntWatch 配置已复制", StatusKind.Success);
    }

    private async void ExtractEntWatchFromVpk_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy) return;

        var vpkPath = ResolveVpkForBossOperation();
        if (vpkPath is null)
        {
            ThemedDialog.Show(this, "请先拖入或选择一个 CS2 地图 VPK 文件。", "未加载 VPK", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        CommitEntWatchGrids();
        var mapHint = MapNameBox.Text.Trim();
        var includePrimary = EntWatchIncludePrimaryCheck.IsChecked == true;
        SetBusy(true, "正在从 VPK 智能提取神器...");
        MainProgress.IsIndeterminate = true;
        ProgressText.Text = $"正在分析 {Path.GetFileName(vpkPath)} 的武器、触发器与技能实体链...";

        try
        {
            var res = await Task.Run(() => EntWatchExtractor.ExtractFromVpk(
                vpkPath,
                string.IsNullOrWhiteSpace(mapHint) ? null : mapHint,
                msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                includePrimary));

            if (res.Items.Count == 0)
            {
                var skipHint = res.SkippedPrimaryCount > 0 ? $"（已跳过 {res.SkippedPrimaryCount} 把主武器，如需读取请勾选「读取主武器」）" : string.Empty;
                EntWatchHintText.Text = $"已扫描 {res.EntityCount} 个实体，未检出神器{skipHint}";
                AppendLog($"EntWatch 提取完成 ({res.MapName}): 0 把武器{skipHint}");
                SetStatus("未检出神器", StatusKind.Warning);
                ThemedDialog.Show(this, $"已扫描 {res.EntityCount} 个实体，未在地图 {res.MapName} 中找到可追踪武器实体。{skipHint}", "提取结果", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Preserve existing custom Chinese names & tags on matched weaponId
            var oldByWid = entWatchItems
                .Where(x => !string.IsNullOrWhiteSpace(x.WeaponId))
                .GroupBy(x => x.WeaponId.Trim(), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (var it in res.Items)
            {
                if (oldByWid.TryGetValue(it.WeaponId, out var prev))
                {
                    if (!string.IsNullOrWhiteSpace(prev.Name) && !prev.Name.StartsWith("[PR#]", StringComparison.Ordinal)) it.Name = prev.Name;
                    if (!string.IsNullOrWhiteSpace(prev.ShortName) && !prev.ShortName.StartsWith("[PR#]", StringComparison.Ordinal)) it.ShortName = prev.ShortName;
                }
            }

            if (entWatchItems.Count > 0)
            {
                var hm = res.Items.Count(x => x.Team == 3);
                var zm = res.Items.Count(x => x.Team == 2);
                var abs = res.Items.Sum(x => x.Abilities.Count);
                var confirm = ThemedDialog.Show(
                    this,
                    $"已从 {res.MapName}（{res.EntityCount} 个实体）提取出：\n" +
                    $"• 神器总数: {res.Items.Count}（人类 {hm} / 僵尸 {zm}）\n" +
                    $"• 技能总数: {abs}\n\n" +
                    "是否用提取结果替换当前神器配置列表？\n（已匹配 weaponId 的自定义中文名称会自动保留）",
                    "覆盖当前神器配置？",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes)
                {
                    SetStatus("已取消覆盖", StatusKind.Warning);
                    return;
                }
            }

            if (string.IsNullOrWhiteSpace(MapNameBox.Text))
            {
                suppressSync = true;
                try { MapNameBox.Text = res.MapName.ToLowerInvariant(); }
                finally { suppressSync = false; }
            }

            LoadEntWatchToUi(res.Items);

            var effectiveMap = string.IsNullOrWhiteSpace(MapNameBox.Text)
                ? res.MapName.ToLowerInvariant()
                : MapNameBox.Text.Trim().ToLowerInvariant();
            var p0 = res.ValidationIssues.Count(i => i.Severity == "P0");
            var summary = $"已提取 {res.MapName}: {res.Items.Count} 把神器 / {res.Items.Sum(x => x.Abilities.Count)} 条技能 · CI 错误={p0}";
            if (res.SkippedPrimaryCount > 0) summary += $" · 已跳过 {res.SkippedPrimaryCount} 把主武器";
            if (p0 == 0)
            {
                pendingAutoSaves.Remove(AutoSaveKind.EntWatch);
                var desktopPath = RepoWriter.WriteEntWatchToDesktop(effectiveMap, res.Items, activeEntWatchHeader, AppendLog);
                UpdateEntWatchPreview();
                summary += $" · 已生成到桌面: {Path.GetFileName(desktopPath)}";
            }
            if (res.HasPointScript) summary += " · 含 point_script（请复核脚本 CD）";
            EntWatchHintText.Text = summary;
            AppendLog("⚡ " + summary);
            ProgressText.Text = summary;
            SetStatus(p0 == 0 ? $"神器已生成到桌面 ({effectiveMap}.jsonc)" : "神器提取完成（存在 CI 错误未自动落盘）", p0 == 0 ? StatusKind.Success : StatusKind.Warning);
        }
        catch (Exception ex)
        {
            AppendLog($"× 智能提取神器失败: {ex.Message}");
            SetStatus("神器提取失败", StatusKind.Error);
            ThemedDialog.Show(this, $"提取神器失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            MainProgress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    private async void AuditEntWatch_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy) return;
        CommitEntWatchGrids();
        UpdateEntWatchPreview();

        var snapshot = entWatchItems.ToList();
        var jsonc = EntWatchExtractor.BuildJsonc(snapshot, activeEntWatchHeader);
        var hasVpk = loadedIsVpk && !string.IsNullOrWhiteSpace(loadedPath) && File.Exists(loadedPath);

        List<EntWatchIssue> issues;
        string scopeLabel;

        if (hasVpk)
        {
            var vpkPath = loadedPath!;
            var mapHint = MapNameBox.Text.Trim();
            var includePrimary = EntWatchIncludePrimaryCheck.IsChecked == true;
            SetBusy(true, "正在执行 EntWatch CI + VPK 交叉校验...");
            MainProgress.IsIndeterminate = true;
            try
            {
                var audit = await Task.Run(() => EntWatchExtractor.AuditAgainstVpk(
                    snapshot,
                    vpkPath,
                    string.IsNullOrWhiteSpace(mapHint) ? null : mapHint,
                    msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                    includePrimary));
                issues = audit.Issues;
                scopeLabel = $"{audit.MapName}（v28 CI + {audit.EntityCount} 个 VPK 实体）";
            }
            catch (Exception ex)
            {
                AppendLog($"× EntWatch 校验失败: {ex.Message}");
                SetStatus("校验失败", StatusKind.Error);
                ThemedDialog.Show(this, $"EntWatch 校验失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            finally
            {
                MainProgress.IsIndeterminate = false;
                SetBusy(false);
            }
        }
        else
        {
            issues = EntWatchExtractor.ValidateJsonc(jsonc);
            scopeLabel = "纯 v28 CI 静态格式校验（未加载 VPK，未核验实体）";
        }

        if (issues.Count == 0)
        {
            EntWatchHintText.Text = $"✔ 校验通过：{scopeLabel}，0 个问题";
            AppendLog($"✔ EntWatch 校验通过 ({scopeLabel}): 0 个问题");
            SetStatus("EntWatch 校验通过", StatusKind.Success);
            ThemedDialog.Show(this, $"校验完成（{scopeLabel}），未发现 CI 格式或实体错误！", "校验通过", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var p0 = issues.Count(i => i.Severity == "P0");
        var p1 = issues.Count(i => i.Severity == "P1");
        var p2 = issues.Count(i => i.Severity == "P2");

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"校验范围: {scopeLabel}");
        sb.AppendLine($"共发现 {issues.Count} 处问题（P0 严重/CI 拦截: {p0} · P1 实体/阵营: {p1} · P2 提醒: {p2}）：");
        sb.AppendLine();
        foreach (var iss in issues.Take(16))
        {
            sb.AppendLine($"[{iss.Severity}][{iss.Code}] {iss.Subject}");
            sb.AppendLine($"  {iss.Detail}");
        }
        if (issues.Count > 16)
        {
            sb.AppendLine($"... 其余 {issues.Count - 16} 条已写入下方运行日志。");
        }

        AppendLog($"--- EntWatch 校验报告 ({scopeLabel}): P0={p0}, P1={p1}, P2={p2} ---");
        foreach (var iss in issues)
        {
            AppendLog($"  [{iss.Severity}][{iss.Code}] {iss.Subject} -> {iss.Detail}");
        }

        EntWatchHintText.Text = $"⚠ 校验发现 {issues.Count} 处问题（P0={p0}, P1={p1}, P2={p2}）";
        SetStatus($"发现 {issues.Count} 处神器问题", p0 > 0 ? StatusKind.Error : StatusKind.Warning);
        ThemedDialog.Show(this, sb.ToString().TrimEnd(), "EntWatch v28 校验报告", MessageBoxButton.OK, p0 > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private void ImportEntWatchJsonc_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy) return;
        var dlg = new OpenFileDialog
        {
            Title = "导入 EntWatch 配置文件 (*.jsonc)",
            Filter = "JSONC 文件 (*.jsonc;*.json)|*.jsonc;*.json|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var rawBytes = File.ReadAllBytes(dlg.FileName);
            var rawText = System.Text.Encoding.UTF8.GetString(rawBytes);
            var (header, parsed) = EntWatchExtractor.ParseJsonc(rawText);
            activeEntWatchHeader = header;
            LoadEntWatchToUi(parsed);

            var issues = EntWatchExtractor.ValidateJsonc(rawText, rawBytes);
            var p0 = issues.Count(i => i.Severity == "P0");
            EntWatchHintText.Text = $"已导入 {Path.GetFileName(dlg.FileName)}（{parsed.Count} 把神器，原文件 P0 问题={p0}）";
            AppendLog($"√ 导入 EntWatch 配置: {dlg.FileName} ({parsed.Count} 把神器)");
            SetStatus("已导入神器配置", StatusKind.Success);
        }
        catch (Exception ex)
        {
            AppendLog($"× 导入 EntWatch 失败: {ex.Message}");
            ThemedDialog.Show(this, $"导入失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void WriteEntWatchOnly_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy) return;
        CommitEntWatchGrids();
        UpdateEntWatchPreview();

        var snapshot = entWatchItems.ToList();
        var jsonc = EntWatchExtractor.BuildJsonc(snapshot, activeEntWatchHeader);
        var p0Issues = EntWatchExtractor.ValidateJsonc(jsonc).Where(i => i.Severity == "P0").ToList();
        if (p0Issues.Count > 0)
        {
            var ans = ThemedDialog.Show(
                this,
                $"当前配置存在 {p0Issues.Count} 项 P0 CI/运行期错误，例如：\n• {p0Issues[0].Subject}: {p0Issues[0].Detail}\n\n确定仍要继续保存吗？",
                "存在 CI 校验错误",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (ans != MessageBoxResult.Yes) return;
        }

        var map = MapNameBox.Text.Trim().ToLowerInvariant();
        pendingAutoSaves.Remove(AutoSaveKind.EntWatch);
        SetBusy(true, "正在生成 EntWatch 配置到桌面...");
        try
        {
            var desktopPath = await Task.Run(() => RepoWriter.WriteEntWatchToDesktop(
                map,
                snapshot,
                activeEntWatchHeader,
                msg => Dispatcher.InvokeAsync(() => AppendLog(msg))));

            UpdateEntWatchPreview();
            EntWatchHintText.Text = $"✔ 已生成到本地桌面（不加入仓库）: {desktopPath}";
            SetStatus($"已生成到桌面: {Path.GetFileName(desktopPath)}", StatusKind.Success);
        }
        catch (Exception ex)
        {
            AppendLog($"× 生成桌面 EntWatch 配置失败: {ex.Message}");
            SetStatus("生成失败", StatusKind.Error);
            ThemedDialog.Show(this, $"生成到桌面失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void SaveAsEntWatch_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy) return;
        CommitEntWatchGrids();
        UpdateEntWatchPreview();

        var snapshot = entWatchItems.ToList();
        var jsonc = EntWatchExtractor.BuildJsonc(snapshot, activeEntWatchHeader);
        var p0Issues = EntWatchExtractor.ValidateJsonc(jsonc).Where(i => i.Severity == "P0").ToList();
        if (p0Issues.Count > 0)
        {
            var ans = ThemedDialog.Show(
                this,
                $"当前配置存在 {p0Issues.Count} 项 P0 CI/运行期错误，例如：\n• {p0Issues[0].Subject}: {p0Issues[0].Detail}\n\n确定仍要继续另存为吗？",
                "存在 CI 校验错误",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (ans != MessageBoxResult.Yes) return;
        }

        var map = MapNameBox.Text.Trim().ToLowerInvariant();
        var dialog = new SaveFileDialog
        {
            Title = "另存为 EntWatch v28 配置文件",
            Filter = "JSONC 文件 (*.jsonc)|*.jsonc|所有文件 (*.*)|*.*",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            FileName = string.IsNullOrWhiteSpace(map) ? "entwatch.jsonc" : map + ".jsonc",
        };

        if (dialog.ShowDialog(this) == true)
        {
            await File.WriteAllTextAsync(dialog.FileName, jsonc.Replace("\r\n", "\n"), new System.Text.UTF8Encoding(false));
            EntWatchHintText.Text = $"✔ 已另存为: {dialog.FileName}";
            AppendLog($"√ 已另存 EntWatch v28 配置到 {dialog.FileName}");
            SetStatus("EntWatch 已另存", StatusKind.Success);
        }
    }

    // ------------------------------------------------------------------ Rewards Tab Logic

    private void RewardStageRow_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!suppressSync && e.PropertyName is not null && !e.PropertyName.EndsWith("Text", StringComparison.Ordinal))
        {
            UpdateRewardsPreview();
            ScheduleAutoSave(AutoSaveKind.Rewards);
        }
    }

    private void RewardValueBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RewardStageRow row })
        {
            row.NormalizeTexts();
        }
    }

    private void SetRewardStageCount(int targetCount)
    {
        targetCount = Math.Clamp(targetCount, 1, 50);

        suppressSync = true;
        try
        {
            var text = targetCount.ToString(CultureInfo.InvariantCulture);
            if (!string.Equals(RewardStageCountBox.Text, text, StringComparison.Ordinal))
            {
                RewardStageCountBox.Text = text;
            }

            var template = rewardStages.Count > 0
                ? new RewardDefaults
                {
                    StageCount = targetCount,
                    RankPasses = rewardStages[^1].RankPasses,
                    RankDamage = rewardStages[^1].RankDamage,
                    RankIntern = rewardStages[^1].RankIntern,
                    EconPasses = rewardStages[^1].EconPasses,
                    EconDamage = rewardStages[^1].EconDamage,
                    EconIntern = rewardStages[^1].EconIntern,
                }
                : settings.RewardsDefaults;

            while (rewardStages.Count < targetCount)
            {
                var row = RewardStageRow.FromDefaults(rewardStages.Count + 1, template);
                row.PropertyChanged += RewardStageRow_PropertyChanged;
                rewardStages.Add(row);
            }

            while (rewardStages.Count > targetCount)
            {
                var last = rewardStages[^1];
                last.PropertyChanged -= RewardStageRow_PropertyChanged;
                rewardStages.RemoveAt(rewardStages.Count - 1);
            }
        }
        finally
        {
            suppressSync = false;
        }

        UpdateRewardsPreview();
        ScheduleAutoSave(AutoSaveKind.Rewards);
    }

    private void RewardStageCountBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (suppressSync || !IsLoaded)
        {
            return;
        }

        if (int.TryParse(RewardStageCountBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1)
        {
            SetRewardStageCount(n);
        }
    }

    private void RewardStageMinus_Click(object sender, RoutedEventArgs e)
    {
        SetRewardStageCount(rewardStages.Count - 1);
    }

    private void RewardStagePlus_Click(object sender, RoutedEventArgs e)
    {
        SetRewardStageCount(rewardStages.Count + 1);
    }

    private void SyncRewardStage1_Click(object sender, RoutedEventArgs e)
    {
        if (rewardStages.Count <= 1)
        {
            return;
        }

        RewardsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RewardsGrid.CommitEdit(DataGridEditingUnit.Row, true);

        var first = rewardStages[0];
        suppressSync = true;
        try
        {
            for (var i = 1; i < rewardStages.Count; i++)
            {
                rewardStages[i].RankPasses = first.RankPasses;
                rewardStages[i].RankDamage = first.RankDamage;
                rewardStages[i].RankIntern = first.RankIntern;
                rewardStages[i].EconPasses = first.EconPasses;
                rewardStages[i].EconDamage = first.EconDamage;
                rewardStages[i].EconIntern = first.EconIntern;
            }
        }
        finally
        {
            suppressSync = false;
        }

        UpdateRewardsPreview();
        ScheduleAutoSave(AutoSaveKind.Rewards);
        AppendLog($"√ 已将第 1 关奖励数值同步到全部 {rewardStages.Count} 关。");
    }

    private void ResetRewardStages_Click(object sender, RoutedEventArgs e)
    {
        var defaults = new RewardDefaults();
        suppressSync = true;
        try
        {
            foreach (var row in rewardStages)
            {
                row.RankPasses = defaults.RankPasses;
                row.RankDamage = defaults.RankDamage;
                row.RankIntern = defaults.RankIntern;
                row.EconPasses = defaults.EconPasses;
                row.EconDamage = defaults.EconDamage;
                row.EconIntern = defaults.EconIntern;
            }
        }
        finally
        {
            suppressSync = false;
        }

        UpdateRewardsPreview();
        ScheduleAutoSave(AutoSaveKind.Rewards);
        AppendLog("√ 已将全部关卡恢复为默认奖励数值（8 / 18000 / 0.4 / 4 / 24000 / 0.32）。");
    }

    private void RewardsGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.InvokeAsync(UpdateRewardsPreview);
    }

    private void UpdateRewardsPreview()
    {
        if (RewardsPreviewBox is null)
        {
            return;
        }

        var count = rewardStages.Count;
        RewardStageHintText.Text = count <= 1 ? "将生成 1 档奖励（\"1\"）" : $"将生成 {count} 关奖励（\"1\" .. \"{count}\"）";

        var map = MapNameBox?.Text?.Trim();
        var sourceTag = hasExistingRewards ? "（仓库现有 — 直接更新）" : "（新建模版）";
        RewardsPreviewTitle.Text = string.IsNullOrWhiteSpace(map)
            ? "rewards/<map>.jsonc 实时预览"
            : $"rewards/{map}.jsonc {sourceTag}";

        var previewText = RepoWriter.BuildRewards(rewardStages, activeRewardsHeader);
        SetPreviewTextPreservingView(
            RewardsPreviewBox,
            RewardsPreviewOverlay,
            previewText,
            () => ResolveRewardsHighlightRange(previewText));
    }

    private void CopyRewardsPreview_Click(object sender, RoutedEventArgs e)
    {
        RewardsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RewardsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        UpdateRewardsPreview();
        Clipboard.SetText(RewardsPreviewBox.Text);
        SetStatus("奖励配置已复制", StatusKind.Success);
    }

    private async void WriteRewardsOnly_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        RewardsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RewardsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        UpdateRewardsPreview();

        var map = MapNameBox.Text.Trim();
        var repo = RepoPathBox.Text.Trim();

        if (!string.IsNullOrWhiteSpace(map) && RepoWriter.IsValid(repo))
        {
            SetBusy(true, "正在写入 rewards...");
            try
            {
                var snapshot = rewardStages.ToList();
                await Task.Run(() => RepoWriter.Write(
                    repo,
                    map,
                    new JsonObject(),
                    TextHelper.Header(),
                    [],
                    settings.MapsDefaults,
                    settings.RewardsDefaults,
                    new WriteSelection
                    {
                        WriteCfg = false,
                        WriteRewards = true,
                        WriteTranslations = false,
                        WriteBosses = false,
                        WriteMapsJson = false,
                        WriteMappersJson = false,
                    },
                    msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                    rewardStages: snapshot,
                    existingRewardsHeader: activeRewardsHeader));

                hasExistingRewards = true;
                UpdateRewardsPreview();
                UpdatePreviewList();
                SetStatus($"已更新 rewards ({snapshot.Count} 关)", StatusKind.Success);
            }
            catch (Exception ex)
            {
                AppendLog($"× 写入 rewards 失败: {ex.Message}");
                SetStatus("写入失败", StatusKind.Error);
                ThemedDialog.Show(this, $"写入 rewards 失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetBusy(false);
            }

            return;
        }

        // If no repo/map configured yet, let user save the rewards jsonc directly anywhere
        var dialog = new SaveFileDialog
        {
            Title = "保存 rewards 配置文件",
            Filter = "JSONC 文件 (*.jsonc)|*.jsonc|所有文件 (*.*)|*.*",
            FileName = string.IsNullOrWhiteSpace(map) ? "rewards.jsonc" : map + ".jsonc",
        };

        if (dialog.ShowDialog(this) == true)
        {
            var content = RepoWriter.BuildRewards(rewardStages);
            await File.WriteAllTextAsync(dialog.FileName, content, new System.Text.UTF8Encoding(false));
            AppendLog($"√ 已保存 rewards 配置到 {dialog.FileName}");
            SetStatus("rewards 已保存", StatusKind.Success);
        }
    }

    private void ReadGeneralSettingsFromUi()
    {
        settings.Repo = NullIfBlank(RepoPathBox.Text);
        settings.Provider = GetComboValue(SettingsProviderCombo, "auto");
        settings.TargetLanguage = string.IsNullOrWhiteSpace(TargetLangBox.Text) ? "zh-CN" : TargetLangBox.Text.Trim();
        settings.DelayMs = int.TryParse(DelayMsBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? Math.Max(0, d) : 250;
        settings.CreateBackup = false;
        settings.AutoNormalizePunctuation = AutoPunctuationCheck.IsChecked == true;

        settings.BaiduAppId = NullIfBlank(BaiduAppIdBox.Text);
        settings.BaiduSecret = null;
        settings.BaiduSecretEncrypted = SecretStore.Protect(NullIfBlank(BaiduSecretBox.Password));
        settings.TencentSecretId = NullIfBlank(TencentIdBox.Text);
        settings.TencentSecretKey = null;
        settings.TencentSecretKeyEncrypted = SecretStore.Protect(NullIfBlank(TencentKeyBox.Password));
        settings.TencentRegion = string.IsNullOrWhiteSpace(TencentRegionBox.Text) ? "ap-guangzhou" : TencentRegionBox.Text.Trim();

        settings.OpenAiEndpoint = string.IsNullOrWhiteSpace(OpenAiEndpointBox.Text) ? "https://api.deepseek.com/v1" : OpenAiEndpointBox.Text.Trim();
        settings.OpenAiModel = string.IsNullOrWhiteSpace(OpenAiModelBox.Text) ? "deepseek-chat" : OpenAiModelBox.Text.Trim();
        settings.OpenAiKey = null;
        settings.OpenAiKeyEncrypted = SecretStore.Protect(NullIfBlank(OpenAiKeyBox.Password));
        settings.MyMemoryEmail = NullIfBlank(MyMemoryEmailBox.Text);
        settings.Proxy = ReadProxyFromUi();
        NetworkHelper.ApplyProxy(settings.Proxy);

        if (!string.IsNullOrWhiteSpace(settings.GetEffectiveOpenAiKey())
            && !PathSafety.IsHttpsOrLocalLoopback(settings.OpenAiEndpoint))
        {
            AppendLog("! 警告：OpenAI Endpoint 使用了非本机明文 HTTP 地址，API Key 可能在传输中暴露，建议改用 https://。");
        }
    }

    // ------------------------------------------------------------------ Network Proxy Logic

    private void LoadProxyToUi(ProxySettings proxy)
    {
        suppressSync = true;
        try
        {
            RbProxySystem.IsChecked = string.Equals(proxy.Mode, "System", StringComparison.OrdinalIgnoreCase);
            RbProxyNone.IsChecked = string.Equals(proxy.Mode, "None", StringComparison.OrdinalIgnoreCase);
            RbProxyCustom.IsChecked = string.Equals(proxy.Mode, "Custom", StringComparison.OrdinalIgnoreCase);

            var loadedProto = string.Equals(proxy.Protocol, "socks5", StringComparison.OrdinalIgnoreCase)
                || string.Equals(proxy.Protocol, "socks5h", StringComparison.OrdinalIgnoreCase)
                ? "socks5"
                : "http";
            SelectComboValue(ProxyProtocolCombo, loadedProto);
            ProxyHostBox.Text = string.IsNullOrWhiteSpace(proxy.Host) ? "127.0.0.1" : proxy.Host;
            ProxyPortBox.Text = Math.Clamp(proxy.Port, 1, 65535).ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            suppressSync = false;
        }

        UpdateProxyUiState();
    }

    private ProxySettings ReadProxyFromUi()
    {
        var mode = RbProxyNone.IsChecked == true
            ? "None"
            : RbProxyCustom.IsChecked == true
                ? "Custom"
                : "System";

        var proto = GetComboValue(ProxyProtocolCombo, "http");
        var host = string.IsNullOrWhiteSpace(ProxyHostBox.Text) ? "127.0.0.1" : ProxyHostBox.Text.Trim();
        var port = int.TryParse(ProxyPortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)
            ? Math.Clamp(p, 1, 65535)
            : 7890;

        return new ProxySettings
        {
            Mode = mode,
            Protocol = proto,
            Host = host,
            Port = port,
        };
    }

    private void UpdateProxyUiState()
    {
        if (ProxyPreviewText is null)
        {
            return;
        }

        var isCustom = RbProxyCustom.IsChecked == true;
        ProxyProtocolCombo.IsEnabled = isCustom;
        ProxyHostBox.IsEnabled = isCustom;
        ProxyPortBox.IsEnabled = isCustom;

        var proxy = ReadProxyFromUi();
        ProxyPreviewText.Text = proxy.Mode switch
        {
            "None" => "当前模式: 直连（不使用代理）",
            "Custom" => $"当前代理: {proxy.BuildUrl()}",
            _ => "当前模式: 跟随系统代理",
        };
    }

    private void ProxyModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (suppressSync || !IsLoaded)
        {
            return;
        }

        UpdateProxyUiState();
    }

    private void ProxyFieldChanged(object sender, EventArgs e)
    {
        if (suppressSync || !IsLoaded)
        {
            return;
        }

        UpdateProxyUiState();
    }

    private void ProxyHostBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (suppressSync || !IsLoaded)
        {
            return;
        }

        var raw = ProxyHostBox.Text.Trim();
        if (raw.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            suppressSync = true;
            try
            {
                var scheme = uri.Scheme.ToLowerInvariant();
                if (scheme is "socks5" or "socks5h")
                {
                    SelectComboValue(ProxyProtocolCombo, "socks5");
                }
                else if (scheme is "http" or "https")
                {
                    SelectComboValue(ProxyProtocolCombo, "http");
                }

                ProxyHostBox.Text = uri.Host;
                if (uri.Port > 0)
                {
                    ProxyPortBox.Text = uri.Port.ToString(CultureInfo.InvariantCulture);
                }
            }
            finally
            {
                suppressSync = false;
            }
        }

        UpdateProxyUiState();
    }

    private void SaveProxy_Click(object sender, RoutedEventArgs e)
    {
        settings.Proxy = ReadProxyFromUi();
        NetworkHelper.ApplyProxy(settings.Proxy);
        settings.Save();
        UpdateProxyUiState();

        var desc = settings.Proxy.Mode == "Custom" ? settings.Proxy.BuildUrl() : settings.Proxy.Mode;
        AppendLog($"√ 网络代理已应用并保存: {desc}");
        SetStatus("代理已应用", StatusKind.Success);
    }

    private async void TestProxy_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        var proxy = ReadProxyFromUi();
        if (proxy.Mode == "Custom" && !int.TryParse(ProxyPortBox.Text.Trim(), out var portVal))
        {
            ThemedDialog.Show(this, "端口号必须是 1 ~ 65535 之间的整数。", "端口无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        BtnTestProxy.IsEnabled = false;
        var label = proxy.Mode == "Custom" ? proxy.BuildUrl() : (proxy.Mode == "None" ? "直连" : "系统代理");
        ProxyTestResultText.Text = $"正在通过 [{label}] 测试连通性 (GitHub API / Bing 翻译)...";
        ProxyTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

        try
        {
            var (gh, bing) = await NetworkHelper.TestConnectivityAsync(proxy);
            var summary = $"[{(gh.Success ? "√" : "×")}] {gh.Name}: {gh.Detail}    |    [{(bing.Success ? "√" : "×")}] {bing.Name}: {bing.Detail}";
            ProxyTestResultText.Text = summary;

            var colorKey = (gh.Success && bing.Success)
                ? "AccentSuccess"
                : (gh.Success || bing.Success) ? "AccentWarning" : "AccentDanger";
            ProxyTestResultText.SetResourceReference(TextBlock.ForegroundProperty, colorKey);

            AppendLog($"代理连通性测试 [{label}]: {summary}");
            SetStatus(gh.Success && bing.Success ? "代理连通正常" : "部分或全部不通",
                gh.Success && bing.Success ? StatusKind.Success : StatusKind.Warning);
        }
        catch (Exception ex)
        {
            ProxyTestResultText.Text = $"× 测试异常: {ex.Message}";
            ProxyTestResultText.SetResourceReference(TextBlock.ForegroundProperty, "AccentDanger");
            AppendLog($"× 代理测试异常: {ex.Message}");
        }
        finally
        {
            BtnTestProxy.IsEnabled = !isBusy;
        }
    }

    private void ReadSettingsFromUi()
    {
        ReadGeneralSettingsFromUi();

        settings.MapsDefaults = ReadMapsEntryFromUi();

        var firstReward = rewardStages.Count > 0 ? rewardStages[0] : new RewardStageRow();
        settings.RewardsDefaults = new RewardDefaults
        {
            StageCount = Math.Clamp(rewardStages.Count, 1, 50),
            RankPasses = firstReward.RankPasses,
            RankDamage = firstReward.RankDamage,
            RankIntern = firstReward.RankIntern,
            EconPasses = firstReward.EconPasses,
            EconDamage = firstReward.EconDamage,
            EconIntern = firstReward.EconIntern,
        };

        settings.MapCfgDefaults = BuildMapCfgOverrides();
    }

    private void QuickProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressSync || QuickProviderCombo.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        suppressSync = true;
        try
        {
            var value = item.Content?.ToString() ?? "auto";
            SelectComboValue(SettingsProviderCombo, value);
            settings.Provider = value;
            settings.Save();
        }
        finally
        {
            suppressSync = false;
        }
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        ReadSettingsFromUi();
        suppressSync = true;
        try
        {
            SelectComboValue(QuickProviderCombo, settings.Provider);
        }
        finally
        {
            suppressSync = false;
        }

        settings.Save();
        if (!hasExistingCfg)
        {
            foreach (var item in mapCfgItems)
            {
                item.SetBaseline(item.Value, isExistingBaseline: false);
            }

            mapCfgView?.Refresh();
            UpdateMapCfgPreview();
        }

        AppendLog($"√ 设置已保存到 {AppSettings.FilePath}");
        SetStatus("设置已保存", StatusKind.Success);
    }

    private void ResetConfigDefaults_Click(object sender, RoutedEventArgs e)
    {
        LoadMapsEntryToUi(new MapsEntryDefaults());
        UpdateMapsEntryPreview();
        ScheduleAutoSave(AutoSaveKind.MapsJson);
        AppendLog("已恢复 maps.json 预定默认参数（在线时长默认 600，时段不限 [-1]；点击「保存为默认」可持久化为全局默认）。");
    }

    // ------------------------------------------------------------------ Drag & Drop / Browse

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (isBusy || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            await LoadInputAsync(paths[0]);
        }
    }

    private async void BrowseVpk_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 CS2 地图 *_dir.vpk",
            Filter = "VPK 文件 (*.vpk)|*.vpk|所有文件 (*.*)|*.*",
        };

        if (dialog.ShowDialog(this) == true)
        {
            await LoadInputAsync(dialog.FileName);
        }
    }

    private async void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择地图文件夹或创意工坊总目录（如 workshop\\content\\730）",
        };

        var initialDir = currentWorkshopFolder ?? settings.LastWorkshopFolder;
        if (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir))
        {
            dialog.InitialDirectory = initialDir;
        }

        if (dialog.ShowDialog(this) == true)
        {
            await HandleFolderInputAsync(dialog.FolderName);
        }
    }

    // ------------------------------------------------------------------ Workshop Folder Browser

    private async Task HandleFolderInputAsync(string folderPath)
    {
        if (isBusy)
        {
            return;
        }

        var full = Path.GetFullPath(folderPath);
        var directVpk = MapExtractor.FindDirectMapVpk(full);

        if (directVpk is not null)
        {
            var (title, _, _) = MapExtractor.ReadPublishData(full);
            AppendLog($"已从文件夹自动定位 VPK: {Path.GetFileName(directVpk)}" + (title is not null ? $"（publish_data.txt title: {title}）" : string.Empty));
            await LoadResolvedFileAsync(directVpk, isVpk: true, publishTitle: title);
            return;
        }

        await ScanAndShowWorkshopFolderAsync(full);
    }

    private async Task ScanAndShowWorkshopFolderAsync(string rootFolder)
    {
        if (isBusy)
        {
            return;
        }

        SetBusy(true, "正在扫描目录...");
        MainProgress.IsIndeterminate = true;
        ProgressText.Text = $"正在扫描 {rootFolder} 下的地图与 publish_data.txt ...";

        try
        {
            var maps = await Task.Run(() => MapExtractor.ScanWorkshopFolder(rootFolder));

            if (maps.Count == 0)
            {
                AppendLog($"! 目录 {rootFolder} 及其直接子文件夹中未找到包含 VPK 的地图。");
                ProgressText.Text = "未发现可用地图";
                SetStatus("未发现地图", StatusKind.Warning);
                ThemedDialog.Show(this,
                    $"在以下目录及其直接子文件夹中未找到包含 VPK 的地图：\n{rootFolder}\n\n请选择单个地图文件夹（内含 *_dir.vpk），或创意工坊总目录（子文件夹内含 *_dir.vpk 与 publish_data.txt）。",
                    "未发现地图", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            currentWorkshopFolder = rootFolder;
            settings.LastWorkshopFolder = rootFolder;
            settings.Save();

            workshopMaps.Clear();
            foreach (var map in maps)
            {
                workshopMaps.Add(map);
            }

            ApplyWorkshopSort();

            WorkshopFolderText.Text = rootFolder;
            WorkshopFolderText.ToolTip = rootFolder;
            WorkshopCountText.Text = maps.Count.ToString(CultureInfo.InvariantCulture);
            BtnToggleMapList.Content = $"地图列表 ({maps.Count})";
            BtnToggleMapList.Visibility = Visibility.Visible;
            SetSidebarVisible(true);

            var withTitle = maps.Count(m => m.HasPublishTitle);
            AppendLog($"--- 扫描目录完成: {rootFolder} ---");
            AppendLog($"共发现 {maps.Count} 张地图（其中 {withTitle} 张从 publish_data.txt 读取到 title）：");

            foreach (var m in maps.Take(30))
            {
                AppendLog($"  · {m.Title}  [{m.FolderName}]");
            }

            if (maps.Count > 30)
            {
                AppendLog($"  ... 其余 {maps.Count - 30} 张请在左侧「目录地图列表」中搜索查看");
            }

            if (loadedPath is null)
            {
                InputTypeText.Text = "目录";
                InputTypeText.SetResourceReference(TextBlock.ForegroundProperty, "TextOnAccent");
                InputTypePill.SetResourceReference(Border.BackgroundProperty, "AccentPrimary");
                InputSummaryText.Text = $"已扫描目录，发现 {maps.Count} 张地图 — 点击左侧列表中的任意地图即可加载";
                InputPathText.Text = rootFolder;
            }

            ProgressText.Text = $"已发现 {maps.Count} 张地图，点击左侧列表加载";
            SetStatus($"发现 {maps.Count} 张地图", StatusKind.Success);
        }
        catch (Exception ex)
        {
            AppendLog($"× 扫描目录失败: {ex.Message}");
            SetStatus("扫描失败", StatusKind.Error);
            ThemedDialog.Show(this, $"扫描目录失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            MainProgress.IsIndeterminate = false;
            MainProgress.Value = 0;
            SetBusy(false);
        }
    }

    private void SetSidebarVisible(bool visible)
    {
        WorkshopSidebar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.Width = visible ? new GridLength(290) : new GridLength(0);
    }

    private void ToggleMapList_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarVisible(WorkshopSidebar.Visibility != Visibility.Visible);
    }

    private void CloseMapList_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarVisible(false);
    }

    private async void RefreshWorkshop_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(currentWorkshopFolder) && Directory.Exists(currentWorkshopFolder))
        {
            await ScanAndShowWorkshopFolderAsync(currentWorkshopFolder);
        }
    }

    private void WorkshopFilterChanged(object sender, TextChangedEventArgs e)
    {
        workshopView?.Refresh();
    }

    private void WorkshopSortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        ApplyWorkshopSort();
    }

    private void ApplyWorkshopSort()
    {
        if (workshopView is null)
        {
            return;
        }

        using (workshopView.DeferRefresh())
        {
            workshopView.SortDescriptions.Clear();
            switch (WorkshopSortCombo?.SelectedIndex ?? 0)
            {
                case 1:
                    workshopView.SortDescriptions.Add(new SortDescription(nameof(WorkshopMapInfo.Title), ListSortDirection.Ascending));
                    break;
                case 2:
                    workshopView.SortDescriptions.Add(new SortDescription(nameof(WorkshopMapInfo.FolderName), ListSortDirection.Ascending));
                    break;
                default:
                    workshopView.SortDescriptions.Add(new SortDescription(nameof(WorkshopMapInfo.PublishTimeUnix), ListSortDirection.Descending));
                    workshopView.SortDescriptions.Add(new SortDescription(nameof(WorkshopMapInfo.Title), ListSortDirection.Ascending));
                    break;
            }
        }
    }

    private bool FilterWorkshopMap(object obj)
    {
        if (obj is not WorkshopMapInfo item)
        {
            return false;
        }

        var query = WorkshopSearchBox?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        return item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.FolderName.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private async void WorkshopListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (isBusy || WorkshopListBox.SelectedItem is not WorkshopMapInfo selected)
        {
            return;
        }

        await LoadResolvedFileAsync(selected.VpkPath, isVpk: true, publishTitle: selected.HasPublishTitle ? selected.Title : null);
    }

    private async void BrowseJsonc_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 SayText 翻译文件 (.jsonc)",
            Filter = "JSONC / JSON 文件 (*.jsonc;*.json)|*.jsonc;*.json|所有文件 (*.*)|*.*",
        };

        if (dialog.ShowDialog(this) == true)
        {
            await LoadInputAsync(dialog.FileName);
        }
    }

    private void BrowseRepo_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择 CS2 配置仓库根目录（形如 D:\\CS2Configs\\cs2\\2001）",
        };

        if (Directory.Exists(RepoPathBox.Text))
        {
            dialog.InitialDirectory = RepoPathBox.Text;
        }

        if (dialog.ShowDialog(this) == true)
        {
            RepoPathBox.Text = dialog.FolderName;
            if (RepoWriter.IsValid(dialog.FolderName))
            {
                settings.Repo = dialog.FolderName;
                settings.Save();
                AppendLog($"√ 已记住配置仓库路径: {dialog.FolderName}");
            }
        }
    }

    private void OpenRepo_Click(object sender, RoutedEventArgs e)
    {
        var path = RepoPathBox.Text.Trim();
        if (Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        else
        {
            ThemedDialog.Show(this, "仓库目录不存在，请先选择有效的配置仓库路径。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "选择独立输出 .jsonc 文件路径",
            Filter = "JSONC 文件 (*.jsonc)|*.jsonc|所有文件 (*.*)|*.*",
            FileName = string.IsNullOrWhiteSpace(MapNameBox.Text) ? "translation.jsonc" : MapNameBox.Text.Trim() + ".jsonc",
        };

        if (dialog.ShowDialog(this) == true)
        {
            StandaloneOutputBox.Text = dialog.FileName;
            UpdatePreviewList();
        }
    }

    // ------------------------------------------------------------------ Load & Extract

    private async Task LoadInputAsync(string rawPath)
    {
        if (isBusy)
        {
            return;
        }

        if (Directory.Exists(rawPath))
        {
            await HandleFolderInputAsync(rawPath);
            return;
        }

        var (resolved, warning, isVpk) = MapExtractor.ResolveInputPath(rawPath);

        if (warning is not null)
        {
            AppendLog(warning);
        }

        if (resolved is null)
        {
            SetStatus("输入无效", StatusKind.Error);
            ThemedDialog.Show(this, warning ?? $"无法识别的路径: {rawPath}", "输入无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string? publishTitle = null;
        if (isVpk && Path.GetDirectoryName(resolved) is { } parentDir)
        {
            publishTitle = MapExtractor.ReadPublishData(parentDir).Title;
        }

        await LoadResolvedFileAsync(resolved, isVpk, publishTitle);
    }

    private async Task LoadResolvedFileAsync(string resolved, bool isVpk, string? publishTitle = null)
    {
        if (isBusy)
        {
            return;
        }

        CancelWorkshopAuthorLookup();
        CancelDesktopUnpack();
        FlushPendingAutoSavesSync();

        SetBusy(true, isVpk ? "正在解析 VPK..." : "正在读取 JSONC...");
        MainProgress.IsIndeterminate = true;
        ProgressText.Text = isVpk ? $"正在提取 {Path.GetFileName(resolved)} ..." : $"正在读取 {Path.GetFileName(resolved)} ...";

        try
        {
            rows.Clear();
            loadedJsonRoot = null;
            lastExtractedBossHammerIds = null;
            loadedPath = resolved;
            loadedIsVpk = isVpk;

            if (isVpk)
            {
                AppendLog($"--- 加载 VPK: {resolved} ---");
                var extraction = await Task.Run(() => MapExtractor.Extract(resolved, msg => Dispatcher.InvokeAsync(() => AppendLog(msg))));

                ReadGeneralSettingsFromUi();
                var repo = RepoPathBox.Text.Trim();
                var existing = await Task.Run(() => RepoReader.Load(repo, extraction.PrimaryName));

                var cache = Cache.Load();
                var chain = Translator.Chain(settings.ToOptions(resolved));

                var idx = 1;
                if (existing.TranslationsRoot is not null)
                {
                    hasExistingTranslations = true;
                    loadedHeader = existing.TranslationsHeader ?? TextHelper.Header();
                    loadedJsonRoot = existing.TranslationsRoot;

                    var seenKeys = new HashSet<string>(StringComparer.Ordinal);

                    // First add VPK entries, reusing existing repo translations & backing nodes where present
                    foreach (var (key, value) in extraction.Entries)
                    {
                        seenKeys.Add(key);
                        if (existing.TranslationsRoot[key] is JsonObject existingNode
                            && existingNode["translation"] is JsonValue existingVal)
                        {
                            var current = existingVal.GetValue<string>();
                            var needs = TextHelper.NeedsTranslation(current);
                            var row = new TranslationRow(current, needs ? TranslationRowStatus.Pending : TranslationRowStatus.Translated)
                            {
                                Index = idx++,
                                Key = key,
                                SourceValue = value,
                                BackingNode = existingNode,
                            };
                            row.SetTranslatedProgrammatically(current, needs ? TranslationRowStatus.Pending : TranslationRowStatus.Translated, "仓库已有");
                            rows.Add(row);
                            continue;
                        }

                        var newNode = new JsonObject { ["translation"] = value };
                        existing.TranslationsRoot[key] = newNode;

                        if (!TextHelper.NeedsTranslation(value))
                        {
                            rows.Add(new TranslationRow(value, TranslationRowStatus.Skipped)
                            {
                                Index = idx++,
                                Key = key,
                                SourceValue = value,
                                BackingNode = newNode,
                            });
                        }
                        else if (cache.TryGetAnyWithProvider(chain, value, out var cached, out var provider))
                        {
                            var row = new TranslationRow(cached, TranslationRowStatus.Cached)
                            {
                                Index = idx++,
                                Key = key,
                                SourceValue = value,
                                BackingNode = newNode,
                            };
                            row.SetTranslatedProgrammatically(cached, TranslationRowStatus.Cached, provider);
                            rows.Add(row);
                        }
                        else
                        {
                            rows.Add(new TranslationRow(value, TranslationRowStatus.Pending)
                            {
                                Index = idx++,
                                Key = key,
                                SourceValue = value,
                                BackingNode = newNode,
                            });
                        }
                    }

                    // Preserve any extra keys already present in the repo translations file
                    foreach (var (repoKey, node) in existing.TranslationsRoot)
                    {
                        if (seenKeys.Contains(repoKey)
                            || node is not JsonObject entryNode
                            || entryNode["translation"] is not JsonValue valNode)
                        {
                            continue;
                        }

                        var current = valNode.GetValue<string>();
                        var row = new TranslationRow(current, TranslationRowStatus.Translated)
                        {
                            Index = idx++,
                            Key = repoKey,
                            SourceValue = current,
                            BackingNode = entryNode,
                        };
                        row.SetTranslatedProgrammatically(current, TranslationRowStatus.Translated, "仓库已有");
                        rows.Add(row);
                    }

                    TranslationsSourceText.Text = $"已合并仓库现有 translations/{extraction.PrimaryName}.jsonc（保留已有译文与扩展字段，直接更新源文件）";
                }
                else
                {
                    hasExistingTranslations = false;
                    loadedHeader = TextHelper.Header();
                    TranslationsSourceText.Text = string.Empty;

                    foreach (var (key, value) in extraction.Entries)
                    {
                        if (!TextHelper.NeedsTranslation(value))
                        {
                            rows.Add(new TranslationRow(value, TranslationRowStatus.Skipped)
                            {
                                Index = idx++,
                                Key = key,
                                SourceValue = value,
                            });
                        }
                        else if (cache.TryGetAnyWithProvider(chain, value, out var cached, out var provider))
                        {
                            var row = new TranslationRow(cached, TranslationRowStatus.Cached)
                            {
                                Index = idx++,
                                Key = key,
                                SourceValue = value,
                            };
                            row.SetTranslatedProgrammatically(cached, TranslationRowStatus.Cached, provider);
                            rows.Add(row);
                        }
                        else
                        {
                            rows.Add(new TranslationRow(value, TranslationRowStatus.Pending)
                            {
                                Index = idx++,
                                Key = key,
                                SourceValue = value,
                            });
                        }
                    }
                }

                suppressSync = true;
                try
                {
                    MapNameBox.Text = extraction.PrimaryName;
                }
                finally
                {
                    suppressSync = false;
                }

                lastSyncedRepoMapKey = RepoWriter.IsValid(repo) ? $"{Path.GetFullPath(repo)}|{extraction.PrimaryName}" : null;
                ApplyExistingRepoConfigs(existing, extraction.PrimaryName, clearAuthorIfMissing: true, syncStandaloneTranslations: false);

                WriteToRepoCheck.IsEnabled = true;
                InputTypeText.Text = "VPK";
                InputTypeText.SetResourceReference(TextBlock.ForegroundProperty, "TextOnAccent");
                InputTypePill.SetResourceReference(Border.BackgroundProperty, "AccentPrimary");

                var displayHeader = !string.IsNullOrWhiteSpace(publishTitle)
                    && !string.Equals(publishTitle, extraction.PrimaryName, StringComparison.OrdinalIgnoreCase)
                    ? $"{publishTitle}  [{extraction.PrimaryName}]"
                    : publishTitle ?? extraction.PrimaryName;

                InputSummaryText.Text = $"{displayHeader}  （合并 {extraction.Sources} 个包，共 {rows.Count} 条 SayText）";
                InputPathText.Text = resolved;

                AppendLog($"提取完成: 主图 {extraction.PrimaryName}，共 {rows.Count} 条文本（其中 {rows.Count(r => r.Status == TranslationRowStatus.Pending)} 条待翻译，{rows.Count(r => r.Status == TranslationRowStatus.Cached)} 条命中缓存）。");
                ProgressText.Text = $"已提取 {rows.Count} 条文本";
                SetStatus(existing.HasAny ? "VPK 已加载（同步仓库现有配置）" : "VPK 已加载", StatusKind.Success);
                FillPrTemplateFromContext();

                // Newly added map not yet in repo -> auto-query Steam Workshop author 64-bit ID(s)
                if (!existing.HasAny)
                {
                    var workshopId = SteamWorkshopService.TryExtractWorkshopId(resolved);
                    if (workshopId is not null)
                    {
                        _ = QueryWorkshopAuthorsAsync(resolved, extraction.PrimaryName, workshopId, manualTrigger: false);
                    }
                }

                // Auto-unpack entity JSONC files (VpkEntities format) to Desktop\<vpkName>\ when enabled
                if (AutoUnpackDesktopCheck.IsChecked == true)
                {
                    _ = UnpackEntitiesToDesktopInternalAsync(resolved, manualTrigger: false);
                }
            }
            else
            {
                AppendLog($"--- 加载 JSONC: {resolved} ---");
                var text = await File.ReadAllTextAsync(resolved);
                var (header, json) = TextHelper.SplitHeader(text);
                var root = JsonNode.Parse(json)?.AsObject() ?? throw new InvalidDataException("JSON 内容为空或不是对象");

                loadedHeader = header;
                loadedJsonRoot = root;

                var idx = 1;
                foreach (var (key, node) in root)
                {
                    if (node is not JsonObject entry || entry["translation"] is not JsonValue val)
                    {
                        continue;
                    }

                    var current = val.GetValue<string>();
                    var needs = TextHelper.NeedsTranslation(current);
                    rows.Add(new TranslationRow(current, needs ? TranslationRowStatus.Pending : TranslationRowStatus.Skipped)
                    {
                        Index = idx++,
                        Key = key,
                        SourceValue = current,
                        BackingNode = entry,
                    });
                }

                MapNameBox.Text = Path.GetFileNameWithoutExtension(resolved);
                WriteToRepoCheck.IsChecked = false;
                WriteToRepoCheck.IsEnabled = false;
                StandaloneOutputBox.Text = resolved;
                InputTypeText.Text = "JSONC";
                InputTypeText.Foreground = Brushes.White;
                InputTypePill.SetResourceReference(Border.BackgroundProperty, "AccentSuccess");
                InputSummaryText.Text = $"{Path.GetFileName(resolved)}  （共 {rows.Count} 条，待翻译 {rows.Count(r => r.Status == TranslationRowStatus.Pending)} 条）";
                InputPathText.Text = resolved;

                AppendLog($"加载 JSONC 完成: 共 {rows.Count} 条，其中 {rows.Count(r => r.Status == TranslationRowStatus.Pending)} 条待翻译。");
                ProgressText.Text = $"已加载 {rows.Count} 条文本";
                SetStatus("JSONC 已加载", StatusKind.Success);
            }

            UpdatePreviewList();
            UpdateGridStats();
        }
        catch (Exception ex)
        {
            AppendLog($"× 加载失败: {ex.Message}");
            ProgressText.Text = "加载失败";
            SetStatus("加载失败", StatusKind.Error);
            ThemedDialog.Show(this, $"加载失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            MainProgress.IsIndeterminate = false;
            MainProgress.Value = 0;
            SetBusy(false);
        }
    }

    // ------------------------------------------------------------------ Translate & Write Actions

    private async void RunAll_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureLoaded() || !ValidateBeforeWrite())
        {
            return;
        }

        var ok = await RunTranslateAsync(onlyFailed: false, bypassCache: false);
        if (!ok)
        {
            return;
        }

        await RunWriteAsync();
    }

    private async void TranslateOnly_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureLoaded())
        {
            return;
        }

        if (await RunTranslateAsync(onlyFailed: false, bypassCache: false))
        {
            ScheduleAutoSave(AutoSaveKind.Translations);
        }
    }

    private async void RetryFailed_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureLoaded())
        {
            return;
        }

        if (await RunTranslateAsync(onlyFailed: true, bypassCache: true))
        {
            ScheduleAutoSave(AutoSaveKind.Translations);
        }
    }

    private async void ForceRetranslate_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureLoaded())
        {
            return;
        }

        if (await RunTranslateAsync(onlyFailed: false, bypassCache: true))
        {
            ScheduleAutoSave(AutoSaveKind.Translations);
        }
    }

    private async void WriteOnly_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureLoaded() || !ValidateBeforeWrite())
        {
            return;
        }

        await RunWriteAsync();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        activeCts?.Cancel();
        AppendLog("! 正在停止当前任务...");
        SetStatus("正在停止...", StatusKind.Warning);
    }

    private void NormalizePunctuation_Click(object sender, RoutedEventArgs e)
    {
        var count = 0;
        foreach (var row in rows)
        {
            var normalized = TextHelper.NormalizePunctuation(row.Translation);
            if (!string.Equals(normalized, row.Translation, StringComparison.Ordinal))
            {
                row.SetTranslatedProgrammatically(normalized, row.Status, row.Provider);
                count++;
            }
        }

        AppendLog(count > 0 ? $"√ 已规范 {count} 条译文的中文标点为英文标点。" : "所有译文标点均已规范。");
        if (count > 0)
        {
            ScheduleAutoSave(AutoSaveKind.Translations);
        }

        UpdateGridStats();
    }

    private async Task<bool> RunTranslateAsync(bool onlyFailed, bool bypassCache)
    {
        if (isBusy || (loadedPath is null && rows.Count == 0))
        {
            return false;
        }

        ReadGeneralSettingsFromUi();
        settings.Save();

        var targetRows = rows.Where(r =>
        {
            if (onlyFailed)
            {
                return r.Status == TranslationRowStatus.Failed;
            }

            if (bypassCache)
            {
                return TextHelper.NeedsTranslation(r.SourceValue) && r.Status != TranslationRowStatus.Edited;
            }

            return r.Status is TranslationRowStatus.Pending or TranslationRowStatus.Failed;
        }).ToList();

        if (targetRows.Count == 0)
        {
            AppendLog(onlyFailed ? "没有失败的条目需要重试。" : "所有条目均已完成翻译或已命中缓存。");
            return true;
        }

        activeCts = new CancellationTokenSource();
        var ct = activeCts.Token;
        SetBusy(true, "正在翻译...");
        MainProgress.IsIndeterminate = false;
        MainProgress.Maximum = targetRows.Count;
        MainProgress.Value = 0;
        ProgressText.Text = $"准备翻译 {targetRows.Count} 条...";

        var options = settings.ToOptions(loadedPath ?? MapNameBox.Text.Trim());
        var sources = targetRows.Select(r => r.SourceValue).ToList();
        var lookup = targetRows.GroupBy(r => r.SourceValue, StringComparer.Ordinal)
                               .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        try
        {
            var summary = await Translator.TranslateAllAsync(
                options,
                sources,
                bypassCache: bypassCache,
                log: msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                onItemTranslated: (src, dst, provider, done, total) =>
                {
                    var finalDst = settings.AutoNormalizePunctuation ? TextHelper.NormalizePunctuation(dst) : dst;
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (lookup.TryGetValue(src, out var matched))
                        {
                            foreach (var row in matched)
                            {
                                row.SetTranslatedProgrammatically(finalDst, TranslationRowStatus.Translated, provider);
                            }
                        }

                        MainProgress.Maximum = Math.Max(1, total);
                        MainProgress.Value = Math.Min(done, total);
                        ProgressText.Text = $"正在翻译 ({provider}): {done}/{total}";
                        SetStatus($"翻译中 {done}/{total}", StatusKind.Working);
                        UpdateGridStats();
                    });
                },
                ct: ct);

            foreach (var row in targetRows)
            {
                if (summary.FailedSources.Contains(row.SourceValue))
                {
                    row.SetTranslatedProgrammatically(row.SourceValue, TranslationRowStatus.Failed, string.Empty);
                }
                else if (summary.CachedSources.Contains(row.SourceValue) && summary.Translated.TryGetValue(row.SourceValue, out var cachedVal))
                {
                    var text = settings.AutoNormalizePunctuation ? TextHelper.NormalizePunctuation(cachedVal) : cachedVal;
                    var prov = summary.ProvidersUsed.TryGetValue(row.SourceValue, out var p) ? p : "cache";
                    row.SetTranslatedProgrammatically(text, TranslationRowStatus.Cached, prov);
                }
                else if (summary.Translated.TryGetValue(row.SourceValue, out var val))
                {
                    var text = settings.AutoNormalizePunctuation ? TextHelper.NormalizePunctuation(val) : val;
                    var prov = summary.ProvidersUsed.TryGetValue(row.SourceValue, out var p) ? p : options.Provider;
                    row.SetTranslatedProgrammatically(text, TranslationRowStatus.Translated, prov);
                }
            }

            MainProgress.Value = MainProgress.Maximum;
            ProgressText.Text = $"翻译完成：成功 {summary.Translated.Count - summary.Failed}/{summary.Translated.Count}，失败 {summary.Failed}";
            SetStatus(summary.Failed == 0 ? "翻译完成" : $"翻译完成（{summary.Failed} 条失败）",
                summary.Failed == 0 ? StatusKind.Success : StatusKind.Warning);

            RefreshCacheStats();
            UpdateGridStats();
            return true;
        }
        catch (OperationCanceledException)
        {
            AppendLog("! 翻译已手动取消（已完成的部分已写入缓存）。");
            ProgressText.Text = "翻译已取消";
            SetStatus("已取消", StatusKind.Warning);
            RefreshCacheStats();
            UpdateGridStats();
            return false;
        }
        catch (Exception ex)
        {
            AppendLog($"× 翻译异常: {ex.Message}");
            ProgressText.Text = "翻译失败";
            SetStatus("翻译失败", StatusKind.Error);
            ThemedDialog.Show(this, $"翻译过程中出错:\n{ex.Message}", "翻译失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            activeCts?.Dispose();
            activeCts = null;
            SetBusy(false);
        }
    }

    private async Task RunWriteAsync()
    {
        if (isBusy || (loadedPath is null && rows.Count == 0 && string.IsNullOrWhiteSpace(MapNameBox.Text)))
        {
            return;
        }

        TranslationsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        TranslationsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        RewardsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RewardsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        MapCfgGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        MapCfgGrid.CommitEdit(DataGridEditingUnit.Row, true);
        CommitBossGrids();

        ClearPendingAutoSaves();
        ReadGeneralSettingsFromUi();
        settings.Save();

        var map = MapNameBox.Text.Trim();
        var writeToRepo = (loadedIsVpk || loadedPath is null) && WriteToRepoCheck.IsChecked == true;
        var repo = RepoPathBox.Text.Trim();
        var authors = ParseAuthorsOrEmpty();
        var selection = GetWriteSelection();
        var rewardSnapshot = rewardStages.ToList();
        var cfgSnapshot = activeCfgBaseTemplate is not null ? BuildAllMapCfgValues() : BuildMapCfgOverrides();
        var mapsEntry = ReadMapsEntryFromUi();
        var bossSnapshot = BuildBossConfigData();
        var forceBoss = bossesEdited;

        SetBusy(true, "正在写入文件...");
        try
        {
            var root = BuildOutputJsonObject();

            if (writeToRepo)
            {
                AppendLog($"--- 写入配置仓库: {repo}（地图: {map}，rewards 关卡数: {rewardSnapshot.Count}，不生成 .bak） ---");
                await Task.Run(() => RepoWriter.Write(
                    repo,
                    map,
                    root,
                    loadedHeader,
                    authors,
                    mapsEntry,
                    settings.RewardsDefaults,
                    selection,
                    msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                    rewardStages: rewardSnapshot,
                    cfgOverrides: cfgSnapshot,
                    existingCfgTemplate: activeCfgBaseTemplate,
                    existingRewardsHeader: activeRewardsHeader,
                    bossData: bossSnapshot,
                    existingBossesHeader: activeBossesHeader,
                    forceWriteBosses: forceBoss));

                if (selection.WriteBosses && (forceBoss || File.Exists(Path.Combine(repo, "sharp", "configs", "bosses", map + ".jsonc"))))
                {
                    hasExistingBosses = true;
                    bossesEdited = false;
                }

                if (selection.WriteCfg)
                {
                    activeCfgBaseTemplate = RepoWriter.BuildCfg(map, cfgSnapshot, activeCfgBaseTemplate);
                    hasExistingCfg = true;
                }

                if (selection.WriteRewards)
                {
                    hasExistingRewards = true;
                }

                if (selection.WriteMapsJson)
                {
                    hasExistingMaps = true;
                }

                if (selection.WriteTranslations)
                {
                    hasExistingTranslations = true;
                }

                ProgressText.Text = $"已写入配置仓库 ({map})";
                SetStatus("写入仓库完成", StatusKind.Success);
                UpdateMapCfgPreview();
                UpdateRewardsPreview();
                UpdateBossesPreview();
                UpdateMapsEntryPreview();
                UpdatePreviewList();
                await RefreshGitStatusAsync(silent: true);
                FillPrTemplateFromContext();
            }
            else
            {
                var targetPath = ResolveStandaloneOutputPath(map);
                await TextHelper.WriteJsoncAsync(targetPath, loadedHeader, root, AppendLog);
                ProgressText.Text = $"已保存到 {targetPath}";
                SetStatus("保存完成", StatusKind.Success);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"× 写入失败: {ex.Message}");
            SetStatus("写入失败", StatusKind.Error);
            ThemedDialog.Show(this, $"写入文件失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private JsonObject BuildOutputJsonObject()
    {
        if (loadedJsonRoot is not null)
        {
            foreach (var row in rows)
            {
                var text = settings.AutoNormalizePunctuation
                    ? TextHelper.NormalizePunctuation(row.Translation)
                    : row.Translation;

                if (row.BackingNode is not null)
                {
                    row.BackingNode["translation"] = JsonValue.Create(text);
                }
            }

            return loadedJsonRoot;
        }

        var root = new JsonObject();
        foreach (var row in rows)
        {
            var text = settings.AutoNormalizePunctuation
                ? TextHelper.NormalizePunctuation(row.Translation)
                : row.Translation;
            root[row.Key] = new JsonObject { ["translation"] = text };
        }

        return root;
    }

    private string ResolveStandaloneOutputPath(string map)
    {
        var custom = StandaloneOutputBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(custom))
        {
            return Directory.Exists(custom) ? Path.Combine(custom, map + ".jsonc") : custom;
        }

        if (!loadedIsVpk && loadedPath is not null)
        {
            return loadedPath;
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), map + ".jsonc");
    }

    private bool EnsureLoaded()
    {
        if (loadedPath is not null || rows.Count > 0)
        {
            return true;
        }

        ThemedDialog.Show(this, "请先拖入或选择一个 *_dir.vpk、地图文件夹 或 .jsonc 文件。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private bool ValidateBeforeWrite()
    {
        if ((loadedIsVpk || loadedPath is null) && string.IsNullOrWhiteSpace(MapNameBox.Text))
        {
            ThemedDialog.Show(this, "地图名称不能为空。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if ((loadedIsVpk || loadedPath is null) && WriteToRepoCheck.IsChecked == true)
        {
            var repo = RepoPathBox.Text.Trim();
            if (!RepoWriter.IsValid(repo))
            {
                ThemedDialog.Show(this, "配置仓库路径无效：需要同时包含 sharp\\configs 和 csgo\\cfg\\map-configs。\n\n请先选择正确的仓库路径，或取消勾选「写入配置仓库」。",
                    "配置仓库无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            var authorText = AuthorBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(authorText) && TextHelper.ParseAuthors(authorText) is null)
            {
                ThemedDialog.Show(this, "作者64位id 格式不正确：应为 17 位数字且以 7656 开头（多个用逗号分隔），或留空跳过。",
                    "作者64位id 无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }

        return true;
    }

    // ------------------------------------------------------------------ Reactive Indicators & Filter

    private void RepoPathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateRepoIndicator();
        if (!suppressSync && IsLoaded)
        {
            SyncExistingRepoConfigsIfNeeded(force: true);
        }

        UpdatePreviewList();
    }

    private bool UpdateAuthorIndicator()
    {
        if (AuthorValidText is null)
        {
            return false;
        }

        var text = AuthorBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            AuthorValidText.Text = "可选";
            AuthorValidText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            UpdatePreviewList();
            return false;
        }

        if (TextHelper.ParseAuthors(text) is { Length: > 0 } ids)
        {
            AuthorValidText.Text = $"✓ {ids.Length} 位作者";
            AuthorValidText.SetResourceReference(TextBlock.ForegroundProperty, "AccentSuccess");
            UpdatePreviewList();
            return true;
        }

        AuthorValidText.Text = "× 需17位7656开头";
        AuthorValidText.SetResourceReference(TextBlock.ForegroundProperty, "AccentDanger");
        UpdatePreviewList();
        return false;
    }

    private void AuthorBox_TextChanged(object sender, TextChangedEventArgs? e)
    {
        var validAuthors = UpdateAuthorIndicator();
        if (validAuthors && e is not null && !suppressSync && IsLoaded)
        {
            ScheduleAutoSave(AutoSaveKind.MappersJson);
        }
    }

    private void CancelWorkshopAuthorLookup()
    {
        var old = workshopAuthorCts;
        workshopAuthorCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }

        if (BtnQueryWorkshopAuthor is not null)
        {
            BtnQueryWorkshopAuthor.IsEnabled = true;
        }
    }

    private void AutoUnpackDesktopCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (suppressSync || !IsLoaded)
        {
            return;
        }

        settings.AutoUnpackEntitiesToDesktop = AutoUnpackDesktopCheck.IsChecked == true;
        settings.Save();
    }

    private void CancelDesktopUnpack()
    {
        var old = unpackDesktopCts;
        unpackDesktopCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }

        if (BtnUnpackDesktopNow is not null)
        {
            BtnUnpackDesktopNow.IsEnabled = true;
        }
    }

    private async void UnpackEntitiesToDesktop_Click(object sender, RoutedEventArgs e)
    {
        if (!loadedIsVpk || string.IsNullOrWhiteSpace(loadedPath) || !File.Exists(loadedPath))
        {
            ThemedDialog.Show(this, "请先选择或拖入一张 VPK 地图文件。", "未加载地图", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await UnpackEntitiesToDesktopInternalAsync(loadedPath, manualTrigger: true);
    }

    private void OpenUnpackDir_Click(object sender, RoutedEventArgs e)
    {
        var target = lastUnpackedDesktopDir;
        if (string.IsNullOrWhiteSpace(target) && loadedIsVpk && !string.IsNullOrWhiteSpace(loadedPath))
        {
            target = EntityUnpacker.GetDesktopOutputDirectory(loadedPath);
        }

        if (!string.IsNullOrWhiteSpace(target) && Directory.Exists(target))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
        }
        else
        {
            ThemedDialog.Show(this, "桌面上尚无当前地图的解包目录，请先加载地图或点击「立即解包」。", "目录不存在", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async Task UnpackEntitiesToDesktopInternalAsync(string vpkPath, bool manualTrigger)
    {
        CancelDesktopUnpack();

        var cts = new CancellationTokenSource();
        unpackDesktopCts = cts;
        var token = cts.Token;

        if (BtnUnpackDesktopNow is not null)
        {
            BtnUnpackDesktopNow.IsEnabled = false;
        }

        var vpkFileName = Path.GetFileName(vpkPath);
        AppendLog($"正在解包实体至桌面: {vpkFileName} ...");

        try
        {
            var res = await EntityUnpacker.UnpackToDirectoryAsync(
                vpkPath,
                outputRoot: null,
                log: msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                ct: token);

            if (token.IsCancellationRequested)
            {
                return;
            }

            lastUnpackedDesktopDir = res.OutputDirectory;
            var action = manualTrigger ? "已解包" : "已自动解包";
            AppendLog($"√ {action}实体至桌面: {res.OutputDirectory}（{res.MapPackages} 个地图包 / {res.LumpCount} 个实体块 / {res.EntityCount} 个实体）");
            SetStatus($"实体已解包至桌面 ({Path.GetFileName(res.OutputDirectory)})", StatusKind.Success);
        }
        catch (OperationCanceledException)
        {
            // Cancelled because user switched to another map or closed window
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                AppendLog($"× 解包实体至桌面失败: {ex.Message}");
                if (manualTrigger)
                {
                    ThemedDialog.Show(this, $"解包地图实体失败:\n{ex.Message}", "解包失败", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
        finally
        {
            if (ReferenceEquals(unpackDesktopCts, cts))
            {
                unpackDesktopCts = null;
                if (BtnUnpackDesktopNow is not null)
                {
                    BtnUnpackDesktopNow.IsEnabled = true;
                }
            }

            cts.Dispose();
        }
    }

    private async void QueryWorkshopAuthor_Click(object sender, RoutedEventArgs e)
    {
        if (!loadedIsVpk || string.IsNullOrWhiteSpace(loadedPath))
        {
            ThemedDialog.Show(this, "请先加载创意工坊地图的 VPK 文件或地图文件夹。", "未加载地图", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var workshopId = SteamWorkshopService.TryExtractWorkshopId(loadedPath);
        if (workshopId is null)
        {
            ThemedDialog.Show(
                this,
                "未能从当前 VPK 路径或所在文件夹名称中识别出创意工坊数字 ID（例如 3839631167）。\n\n请加载位于创意工坊 ID 文件夹中的 VPK，或手动输入 17 位作者64位id。",
                "未识别到创意工坊 ID",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        await QueryWorkshopAuthorsAsync(loadedPath, MapNameBox.Text.Trim(), workshopId, manualTrigger: true);
    }

    private async Task QueryWorkshopAuthorsAsync(string targetVpkPath, string targetMapName, string workshopId, bool manualTrigger)
    {
        CancelWorkshopAuthorLookup();

        var cts = new CancellationTokenSource();
        workshopAuthorCts = cts;
        var token = cts.Token;

        if (BtnQueryWorkshopAuthor is not null)
        {
            BtnQueryWorkshopAuthor.IsEnabled = false;
        }

        if (AuthorValidText is not null)
        {
            AuthorValidText.Text = "查询中...";
            AuthorValidText.SetResourceReference(TextBlock.ForegroundProperty, "TextPreviewAction");
        }

        AppendLog($"正在查询创意工坊 ({workshopId}) 作者64位id ...");

        try
        {
            var result = await SteamWorkshopService.FetchAuthorsAsync(workshopId, forceRefresh: manualTrigger, token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            // Discard stale result if user switched to another VPK or map
            if (!string.Equals(loadedPath, targetVpkPath, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(MapNameBox.Text.Trim(), targetMapName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Do not overwrite if user manually typed an ID while automatic lookup was running
            if (!manualTrigger && !string.IsNullOrWhiteSpace(AuthorBox.Text))
            {
                UpdateAuthorIndicator();
                return;
            }

            if (result.Authors.Length > 0)
            {
                var joined = string.Join(", ", result.Authors.Select(x => x.ToString(CultureInfo.InvariantCulture)));
                suppressSync = true;
                try
                {
                    AuthorBox.Text = joined;
                }
                finally
                {
                    suppressSync = false;
                }

                UpdateAuthorIndicator();
                var action = manualTrigger ? "查询到" : "自动填入";
                AppendLog($"√ 已从创意工坊 ({workshopId}) {action}作者64位id [{result.Source}]: {joined}");
                SetStatus($"已获取作者64位id ({result.Authors.Length} 位)", StatusKind.Success);
            }
            else
            {
                UpdateAuthorIndicator();
                var err = result.Error ?? "未找到有效的作者64位id";
                AppendLog($"! 未能从创意工坊 ({workshopId}) 获取作者64位id: {err}");
                if (manualTrigger)
                {
                    ThemedDialog.Show(
                        this,
                        $"未能从创意工坊 ({workshopId}) 查询到作者64位id：\n{err}\n\n请检查网络或代理设置后重试，或手动填写。",
                        "查询失败",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled due to switching maps or window closing
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                UpdateAuthorIndicator();
                AppendLog($"× 查询创意工坊作者64位id异常: {ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(workshopAuthorCts, cts))
            {
                workshopAuthorCts = null;
                if (BtnQueryWorkshopAuthor is not null)
                {
                    BtnQueryWorkshopAuthor.IsEnabled = true;
                }

                if (AuthorValidText is not null && AuthorValidText.Text == "查询中...")
                {
                    UpdateAuthorIndicator();
                }
            }

            cts.Dispose();
        }
    }

    private void TargetSettingChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || suppressSync)
        {
            return;
        }

        if (ReferenceEquals(sender, MapNameBox))
        {
            ClearPendingAutoSaves();
            SyncExistingRepoConfigsIfNeeded();
            FillPrTemplateFromContext();
        }

        UpdatePreviewList();
        UpdateRewardsPreview();
        UpdateMapCfgPreview();
        UpdateBossesPreview();
        UpdateEntWatchPreview();
        UpdateMapsEntryPreview();
    }

    private void UpdateRepoIndicator()
    {
        if (RepoValidText is null)
        {
            return;
        }

        var path = RepoPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            RepoValidText.Text = "未设置";
            RepoValidText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        }
        else if (RepoWriter.IsValid(path))
        {
            RepoValidText.Text = "✓ 有效仓库";
            RepoValidText.SetResourceReference(TextBlock.ForegroundProperty, "AccentSuccess");
        }
        else
        {
            RepoValidText.Text = "× 缺少 sharp\\configs 或 map-configs";
            RepoValidText.SetResourceReference(TextBlock.ForegroundProperty, "AccentDanger");
        }
    }

    private void UpdatePreviewList()
    {
        if (PreviewList is null)
        {
            return;
        }

        var map = MapNameBox.Text.Trim();
        var writeToRepo = (loadedIsVpk || loadedPath is null) && WriteToRepoCheck.IsChecked == true;

        if (writeToRepo)
        {
            var repo = RepoPathBox.Text.Trim();
            if (!RepoWriter.IsValid(repo) || string.IsNullOrWhiteSpace(map))
            {
                PreviewList.ItemsSource = new[]
                {
                    new TargetFilePreview
                    {
                        Label = "提示",
                        RelativePath = "加载 VPK 或填写地图名并配置有效仓库路径后显示写入预览",
                        ActionText = string.Empty,
                        WillBackup = false,
                        WillSkip = true,
                    },
                };
                return;
            }

            PreviewList.ItemsSource = RepoWriter.Preview(repo, map, ParseAuthorsOrEmpty(), GetWriteSelection());
            return;
        }

        if (loadedPath is null)
        {
            PreviewList.ItemsSource = new[]
            {
                new TargetFilePreview
                {
                    Label = "提示",
                    RelativePath = "拖入 VPK 或 JSONC 文件后显示目标文件预览",
                    ActionText = string.Empty,
                    WillBackup = false,
                    WillSkip = true,
                },
            };
            return;
        }

        var outPath = ResolveStandaloneOutputPath(string.IsNullOrWhiteSpace(map) ? "output" : map);
        var exists = File.Exists(outPath);
        PreviewList.ItemsSource = new[]
        {
            new TargetFilePreview
            {
                Label = "独立输出",
                RelativePath = outPath,
                ActionText = exists ? "已存在 → 直接更新" : "新增文件",
                WillBackup = false,
                WillSkip = false,
            },
        };
    }

    private void FilterChanged(object sender, EventArgs e)
    {
        rowsView?.Refresh();
    }

    private void TranslationsGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction == DataGridEditAction.Commit)
        {
            Dispatcher.InvokeAsync(() =>
            {
                UpdateGridStats();
                ScheduleAutoSave(AutoSaveKind.Translations);
            });
        }
    }

    private bool FilterRow(object obj)
    {
        if (obj is not TranslationRow row)
        {
            return false;
        }

        var filterStatus = (StatusFilterCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "全部";
        if (filterStatus != "全部" && !string.Equals(row.StatusText, filterStatus, StringComparison.Ordinal))
        {
            return false;
        }

        var query = SearchBox?.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(query))
        {
            return row.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                   || row.Translation.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private void UpdateGridStats()
    {
        if (GridStatsText is null)
        {
            return;
        }

        if (rows.Count == 0)
        {
            GridStatsText.Text = "尚未加载条目";
            return;
        }

        var pending = rows.Count(r => r.Status == TranslationRowStatus.Pending);
        var translated = rows.Count(r => r.Status == TranslationRowStatus.Translated);
        var cached = rows.Count(r => r.Status == TranslationRowStatus.Cached);
        var edited = rows.Count(r => r.Status == TranslationRowStatus.Edited);
        var failed = rows.Count(r => r.Status == TranslationRowStatus.Failed);
        var skipped = rows.Count(r => r.Status == TranslationRowStatus.Skipped);

        GridStatsText.Text = $"共 {rows.Count} 条  |  待翻译 {pending}  ·  已翻译 {translated}  ·  缓存复用 {cached}  ·  手动修改 {edited}  ·  跳过 {skipped}  ·  失败 {failed}";
    }

    // ------------------------------------------------------------------ Cache & Logs

    private void RefreshCacheStats()
    {
        var cache = Cache.Load();
        CacheStatsText.Text = $"本地翻译缓存: {cache.Count} 条记录";
    }

    private void OpenDataDir_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppSettings.DataDir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppSettings.DataDir}\"") { UseShellExecute = true });
    }

    private void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        var confirm = ThemedDialog.Show(this, "确定要清空本地翻译缓存吗？下次翻译相同文本将重新调用在线引擎。",
            "确认清空缓存", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        Cache.Load().Clear();
        RefreshCacheStats();
        AppendLog("√ 本地翻译缓存已清空。");
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(LogBox.Text))
        {
            Clipboard.SetText(LogBox.Text);
            SetStatus("日志已复制", StatusKind.Success);
        }
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        LogBox.Clear();
    }

    private void AppendLog(string line)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        LogBox.AppendText($"[{stamp}] {line}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }

    // ------------------------------------------------------------------ Git Environment & Install

    private async Task RefreshGitInstallStatusAsync()
    {
        try
        {
            var status = await GitService.DetectGitAsync();
            if (status.Installed)
            {
                GitInstallStatusText.Text = $"✓ 已安装 {status.VersionText}  （{status.ExecutablePath}）";
                GitInstallStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AccentSuccess");
                BtnInstallGitWinget.Content = "更新 / 重装 Git (winget)";
            }
            else
            {
                GitInstallStatusText.Text = "× 未检测到 Git（使用「GitHub / PR」推送前请点击右侧按钮安装 Git）";
                GitInstallStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AccentWarning");
                BtnInstallGitWinget.Content = "一键安装 Git (winget)";
            }
        }
        catch (Exception ex)
        {
            GitInstallStatusText.Text = $"检测 Git 失败: {ex.Message}";
        }
    }

    private async void RecheckGit_Click(object sender, RoutedEventArgs e)
    {
        await RefreshGitInstallStatusAsync();
        await RefreshGitStatusAsync(silent: false);
    }

    private void OpenGitWebsite_Click(object sender, RoutedEventArgs e)
    {
        OpenExternalUrl("https://git-scm.com/downloads/win", "git-scm.com");
    }

    private async void InstallGitWinget_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        // Apply latest UI proxy settings before running winget
        settings.Proxy = ReadProxyFromUi();
        NetworkHelper.ApplyProxy(settings.Proxy);

        // winget's --proxy only supports http/https; if user selected socks5, seamlessly use our proxy-aware installer downloader
        if (string.Equals(settings.Proxy.Mode, "Custom", StringComparison.OrdinalIgnoreCase)
            && string.Equals(settings.Proxy.Protocol, "socks5", StringComparison.OrdinalIgnoreCase))
        {
            AppendLog($"! winget 原生不支持 socks5 代理（{settings.Proxy.BuildUrl()}），自动改用支持 socks5 的官方安装包下载流程。");
            DownloadGitInstaller_Click(sender, e);
            return;
        }

        var current = await GitService.DetectGitAsync();
        var forceReinstall = current.Installed;

        var opCt = BeginActiveOperation();
        SetBusy(true, forceReinstall ? "正在通过 winget 更新/重装 Git..." : "正在通过 winget 安装 Git...");
        MainProgress.IsIndeterminate = true;
        var proxyDesc = settings.Proxy.Mode == "Custom" ? $"（代理: {settings.Proxy.BuildUrl()}）" : string.Empty;
        GitInstallStatusText.Text = $"正在通过 winget 下载并安装 Git for Windows{proxyDesc}，请稍候（若弹出 UAC 授权请点击“是”）...";
        GitInstallStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AppendLog($"--- 开始通过 winget {(forceReinstall ? "更新/重装" : "安装")} Git for Windows{proxyDesc} ---");

        try
        {
            var (ok, output) = await GitService.InstallViaWingetAsync(forceReinstall, msg => Dispatcher.InvokeAsync(() => AppendLog(msg)), opCt);
            await RefreshGitInstallStatusAsync();
            await RefreshGitStatusAsync(silent: true);

            var detected = await GitService.DetectGitAsync();
            if (ok || (!forceReinstall && detected.Installed))
            {
                AppendLog($"√ Git 已就绪: {detected.VersionText}");
                SetStatus("Git 安装/更新完成", StatusKind.Success);
                ThemedDialog.Show(this, $"Git 已就绪：\n{detected.VersionText}\n\n无需重启软件即可使用「GitHub / PR」功能。",
                    "Git 安装完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                AppendLog($"× winget 安装未成功: {output}");
                SetStatus("winget 安装失败", StatusKind.Warning);
                ThemedDialog.Show(this,
                    $"winget 安装未能完成：\n{output}\n\n建议点击旁边的「下载安装包」通过当前代理直接下载官方安装程序。",
                    "安装提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog("! 已取消 winget 安装 Git。");
            SetStatus("已取消", StatusKind.Warning);
        }
        catch (Exception ex)
        {
            AppendLog($"× 安装 Git 异常: {ex.Message}");
            SetStatus("安装 Git 失败", StatusKind.Error);
            ThemedDialog.Show(this, $"安装 Git 失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndActiveOperation();
            MainProgress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    private async void DownloadGitInstaller_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        // Apply latest UI proxy settings before downloading
        settings.Proxy = ReadProxyFromUi();
        NetworkHelper.ApplyProxy(settings.Proxy);

        var opCt = BeginActiveOperation();
        SetBusy(true, "正在下载 Git 安装包...");
        MainProgress.IsIndeterminate = false;
        MainProgress.Maximum = 100;
        MainProgress.Value = 0;
        var proxyDesc = settings.Proxy.Mode == "Custom" ? $"（代理: {settings.Proxy.BuildUrl()}）" : string.Empty;
        GitInstallStatusText.Text = $"正在获取 Git for Windows 最新 64 位安装包{proxyDesc}...";
        GitInstallStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AppendLog($"--- 开始下载 Git for Windows 最新安装包{proxyDesc} ---");

        try
        {
            var installerPath = await GitService.DownloadLatestGitInstallerAsync(pct =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    MainProgress.Value = pct;
                    GitInstallStatusText.Text = $"正在下载 Git 安装包... {pct}%";
                    SetStatus($"下载 Git {pct}%", StatusKind.Working);
                });
            }, opCt);

            AppendLog($"√ 安装包 SHA256 校验通过，已下载到: {installerPath}，正在启动安装程序...");
            GitInstallStatusText.Text = "正在运行 Git 安装程序，完成后将自动检测...";

            var proc = Process.Start(new ProcessStartInfo(installerPath) { UseShellExecute = true });
            if (proc is not null)
            {
                await proc.WaitForExitAsync();
            }

            await RefreshGitInstallStatusAsync();
            await RefreshGitStatusAsync(silent: true);
            SetStatus("Git 检测已更新", StatusKind.Success);
        }
        catch (OperationCanceledException)
        {
            AppendLog("! 已取消下载 Git 安装包。");
            SetStatus("已取消", StatusKind.Warning);
        }
        catch (Exception ex)
        {
            AppendLog($"× 下载或运行 Git 安装包失败: {ex.Message}");
            SetStatus("下载 Git 失败", StatusKind.Error);
            ThemedDialog.Show(this,
                $"下载 Git 安装包失败:\n{ex.Message}\n\n若无法直连 GitHub，请先在上方「网络代理设置」中配置代理，或点击「官网下载」。",
                "下载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            EndActiveOperation();
            MainProgress.Value = 0;
            SetBusy(false);
        }
    }

    // ------------------------------------------------------------------ Fork & Clone Remote Repo

    private void BrowseForkSaveDir_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择克隆仓库的保存位置（将在其下创建 cs2 文件夹）",
        };

        if (!string.IsNullOrWhiteSpace(ForkSaveDirBox.Text) && Directory.Exists(ForkSaveDirBox.Text))
        {
            dialog.InitialDirectory = ForkSaveDirBox.Text;
        }

        if (dialog.ShowDialog(this) == true)
        {
            ForkSaveDirBox.Text = dialog.FolderName;
        }
    }

    private async void ForkAndClone_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        // Apply latest proxy settings from UI before network operations
        settings.Proxy = ReadProxyFromUi();
        NetworkHelper.ApplyProxy(settings.Proxy);

        if (string.IsNullOrWhiteSpace(activeGitHubToken) || string.IsNullOrWhiteSpace(settings.GitHub.Username))
        {
            ThemedDialog.Show(this, "请先切换到「GitHub / PR」标签页登录 GitHub 账号后再执行 Fork 与克隆。",
                "尚未登录 GitHub", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var gitStatus = await GitService.DetectGitAsync();
        if (!gitStatus.Installed)
        {
            ThemedDialog.Show(this, "未检测到 Git，请先点击上方的「一键安装 Git (winget)」或「下载安装包」安装 Git。",
                "未安装 Git", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!TryParseOwnerRepo(ForkSourceRepoBox.Text, out var sourceOwner, out var sourceRepo))
        {
            ThemedDialog.Show(this, "远端源仓库格式不正确，请填写如 https://github.com/fyscs/cs2 或 fyscs/cs2。",
                "仓库地址无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var saveBase = ForkSaveDirBox.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(saveBase))
        {
            ThemedDialog.Show(this, "请先选择或填写本地保存位置。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var fullSaveBase = Path.GetFullPath(saveBase);
        string destDir;
        if (Directory.Exists(fullSaveBase)
            && string.Equals(Path.GetFileName(fullSaveBase.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), sourceRepo, StringComparison.OrdinalIgnoreCase)
            && !Directory.EnumerateFileSystemEntries(fullSaveBase).Any())
        {
            // User already picked an empty folder named after the repo
            destDir = fullSaveBase;
        }
        else
        {
            destDir = Path.Combine(fullSaveBase, sourceRepo);
        }

        if (Directory.Exists(destDir) && Directory.EnumerateFileSystemEntries(destDir).Any())
        {
            ThemedDialog.Show(this, $"目标文件夹已存在且不为空：\n{destDir}\n\n请选择一个空目录或其他保存位置。",
                "目标目录非空", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var token = activeGitHubToken!;
        var ghUser = settings.GitHub.Username!;
        var upstreamUrl = $"https://github.com/{sourceOwner}/{sourceRepo}.git";

        var opCt = BeginActiveOperation();
        SetBusy(true, "正在 Fork 并克隆仓库...");
        MainProgress.IsIndeterminate = true;
        ForkCloneStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

        try
        {
            ForkResult fork;
            if (string.Equals(ghUser, sourceOwner, StringComparison.OrdinalIgnoreCase))
            {
                fork = new ForkResult
                {
                    ForkOwner = sourceOwner,
                    ForkRepo = sourceRepo,
                    CloneUrl = upstreamUrl,
                    HtmlUrl = $"https://github.com/{sourceOwner}/{sourceRepo}",
                    DefaultBranch = await GitHubService.GetDefaultBranchAsync(token, sourceOwner, sourceRepo, opCt) ?? "master",
                };
                AppendLog($"当前登录账号即仓库所有者 {sourceOwner}，跳过 Fork，直接克隆源仓库。");
            }
            else
            {
                ForkCloneStatusText.Text = $"步骤 1/2：正在 Fork {sourceOwner}/{sourceRepo} 到 @{ghUser} ...";
                fork = await GitHubService.ForkRepositoryAsync(
                    token,
                    sourceOwner,
                    sourceRepo,
                    msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                    opCt);
            }

            ForkCloneStatusText.Text = $"步骤 2/2：正在克隆 {fork.ForkOwner}/{fork.ForkRepo} 到 {destDir} ...";
            AppendLog($"开始克隆 {fork.CloneUrl} -> {destDir}");

            await GitService.CloneWithUpstreamAsync(
                fork.CloneUrl,
                upstreamUrl,
                destDir,
                token,
                line => Dispatcher.InvokeAsync(() =>
                {
                    ForkCloneStatusText.Text = $"克隆中: {line}";
                    AppendLog("  [git] " + line);
                }),
                opCt);

            // Auto-detect the 2001 config directory inside the cloned repo
            var candidate2001 = Path.Combine(destDir, "2001");
            var detectedConfigDir = RepoWriter.IsValid(candidate2001)
                ? candidate2001
                : RepoWriter.IsValid(destDir) ? destDir : null;

            if (detectedConfigDir is not null)
            {
                RepoPathBox.Text = detectedConfigDir;
                settings.Repo = detectedConfigDir;
            }

            GhHeadRepoBox.Text = $"{fork.ForkOwner}/{fork.ForkRepo}";
            GhBaseRepoBox.Text = $"{sourceOwner}/{sourceRepo}";
            GhBaseBranchBox.Text = fork.DefaultBranch;
            settings.GitHub.HeadOwner = fork.ForkOwner;
            settings.GitHub.HeadRepo = fork.ForkRepo;
            settings.GitHub.BaseOwner = sourceOwner;
            settings.GitHub.BaseRepo = sourceRepo;
            settings.GitHub.BaseBranch = fork.DefaultBranch;
            settings.Save();

            await RefreshGitStatusAsync(silent: true);

            var doneMsg = detectedConfigDir is not null
                ? $"√ 克隆完成！已自动设置配置仓库为 {detectedConfigDir}，PR 目标为 {sourceOwner}/{sourceRepo}:{fork.DefaultBranch}"
                : $"√ 克隆完成：{destDir}（已关联 origin={fork.ForkOwner}/{fork.ForkRepo}，upstream={sourceOwner}/{sourceRepo}）";

            ForkCloneStatusText.Text = doneMsg;
            ForkCloneStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AccentSuccess");
            AppendLog(doneMsg);
            SetStatus("Fork 与克隆完成", StatusKind.Success);

            ThemedDialog.Show(this,
                $"Fork 并克隆已完成！\n\n本地路径：{destDir}\nFork (origin)：{fork.ForkOwner}/{fork.ForkRepo}\n源仓库 (upstream)：{sourceOwner}/{sourceRepo}\n"
                + (detectedConfigDir is not null ? $"已自动配置仓库目录：{detectedConfigDir}" : string.Empty),
                "克隆完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            ForkCloneStatusText.Text = "! 已取消 Fork / 克隆操作";
            ForkCloneStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AccentWarning");
            AppendLog("! 已取消 Fork / 克隆操作。");
            SetStatus("已取消", StatusKind.Warning);
        }
        catch (Exception ex)
        {
            ForkCloneStatusText.Text = $"× 操作失败: {ex.Message}";
            ForkCloneStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AccentDanger");
            AppendLog($"× Fork/克隆失败: {ex.Message}");
            SetStatus("Fork/克隆失败", StatusKind.Error);
            ThemedDialog.Show(this, $"Fork 并克隆失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndActiveOperation();
            MainProgress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    // ------------------------------------------------------------------ GitHub & PR Tab Logic

    private void LoadGitHubSettingsToUi()
    {
        var gh = settings.GitHub;
        activeGitHubToken = SecretStore.Unprotect(gh.TokenEncrypted);

        if (!string.IsNullOrWhiteSpace(gh.HeadOwner) && !string.IsNullOrWhiteSpace(gh.HeadRepo))
        {
            GhHeadRepoBox.Text = $"{gh.HeadOwner}/{gh.HeadRepo}";
        }

        if (!string.IsNullOrWhiteSpace(gh.BaseOwner) && !string.IsNullOrWhiteSpace(gh.BaseRepo))
        {
            GhBaseRepoBox.Text = $"{gh.BaseOwner}/{gh.BaseRepo}";
        }

        GhBaseBranchBox.Text = string.IsNullOrWhiteSpace(gh.BaseBranch) ? "master" : gh.BaseBranch;
        ChkAutoCreateBranch.IsChecked = gh.AutoCreateBranch;
        ChkSwitchBackBranch.IsChecked = gh.SwitchBackAfterPush;
        suppressSync = true;
        try
        {
            ChkAutoSyncOnStartup.IsChecked = gh.AutoSyncOnStartup;
        }
        finally
        {
            suppressSync = false;
        }

        UpdateGitHubAuthUi();
    }

    private void ChkAutoSyncOnStartup_Changed(object sender, RoutedEventArgs e)
    {
        if (suppressSync || !IsLoaded)
        {
            return;
        }

        settings.GitHub.AutoSyncOnStartup = ChkAutoSyncOnStartup.IsChecked == true;
        settings.Save();
    }

    private async Task AutoSyncRepoOnStartupAsync()
    {
        if (currentGitRepo is null || isBusy)
        {
            return;
        }

        var gitRoot = currentGitRepo.GitRoot;
        var baseBranch = string.IsNullOrWhiteSpace(GhBaseBranchBox.Text) ? "master" : GhBaseBranchBox.Text.Trim();
        SetStatus("正在同步上游仓库...", StatusKind.Working);

        try
        {
            var result = await GitService.SyncLocalRepoToLatestAsync(
                gitRoot,
                baseBranch,
                activeGitHubToken,
                msg => Dispatcher.InvokeAsync(() => AppendLog(msg)));

            if (!result.Success)
            {
                AppendLog($"! 启动自动同步未成功（可稍后点击「同步上游」重试）: {result.Message}");
                SetStatus("就绪（未同步上游）", StatusKind.Warning);
                return;
            }

            if (result.Updated)
            {
                SyncExistingRepoConfigsIfNeeded(force: true);
                await RefreshGitStatusAsync(silent: true);
                SetStatus($"仓库已同步 (+{result.CommitsPulled})", StatusKind.Success);
            }
            else
            {
                AppendLog($"√ 启动检查：{result.Message}");
                SetStatus("仓库已是最新", StatusKind.Success);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"! 启动自动同步异常: {ex.Message}");
            SetStatus("就绪", StatusKind.Ready);
        }
    }

    private void UpdateGitHubAuthUi()
    {
        var gh = settings.GitHub;
        var loggedIn = !string.IsNullOrWhiteSpace(activeGitHubToken) && !string.IsNullOrWhiteSpace(gh.Username);

        if (loggedIn)
        {
            GhUserBadgeText.Text = $"已登录: @{gh.Username}";
            GhUserBadgeText.Foreground = Brushes.White;
            GhUserBadge.SetResourceReference(Border.BackgroundProperty, "AccentSuccess");
            GhAccountDetailText.Text = string.IsNullOrWhiteSpace(gh.DisplayName)
                ? $"账号 @{gh.Username}（{gh.Email ?? "noreply"}）已通过本地 DPAPI 加密保存，可直接推送分支并创建 PR。"
                : $"账号 {gh.DisplayName} (@{gh.Username}) 已通过本地 DPAPI 加密保存，可直接推送分支并创建 PR。";
            BtnGhLogout.IsEnabled = true;
        }
        else
        {
            GhUserBadgeText.Text = "未登录";
            GhUserBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            GhUserBadge.SetResourceReference(Border.BackgroundProperty, "PillNeutralBg");
            GhAccountDetailText.Text = "点击「生成 Token」在浏览器一键创建带 repo 权限的 PAT，粘贴后点击「登录验证」即可。";
            BtnGhLogout.IsEnabled = false;
        }
    }

    private async void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !ReferenceEquals(e.Source, MainTabs))
        {
            return;
        }

        if (ReferenceEquals(MainTabs.SelectedItem, GitHubTabItem) && !isBusy)
        {
            FlushPendingAutoSavesSync();
            await RefreshGitStatusAsync(silent: true);
            await RefreshMyPrsAsync(silent: true, force: false);
        }
    }

    private async void GitLeftTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !ReferenceEquals(e.OriginalSource, GitLeftTabs))
        {
            return;
        }

        if (ReferenceEquals(GitLeftTabs.SelectedItem, MyPrsSubTab) && !isBusy)
        {
            await RefreshMyPrsAsync(silent: true, force: false);
        }
    }

    private void GhCreateToken_Click(object sender, RoutedEventArgs e)
    {
        const string url = "https://github.com/settings/tokens/new?scopes=repo&description=VpkToConfigs";
        OpenExternalUrl(url, "github.com");
    }

    private async void GhLogin_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        var token = GitHubTokenBox.Password.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            ThemedDialog.Show(this, "请先在 Token 输入框中粘贴 GitHub Personal Access Token。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SetBusy(true, "正在验证 GitHub 登录...");
        try
        {
            var user = await GitHubService.GetCurrentUserAsync(token);
            activeGitHubToken = token;
            settings.GitHub.TokenEncrypted = SecretStore.Protect(token);
            settings.GitHub.Username = user.Login;
            settings.GitHub.DisplayName = user.Name;
            settings.GitHub.Email = user.EffectiveEmail;
            settings.Save();

            GitHubTokenBox.Clear();
            UpdateGitHubAuthUi();
            AppendLog($"√ GitHub 登录成功: @{user.Login}（权限: {user.Scopes}）");
            SetStatus($"GitHub: @{user.Login}", StatusKind.Success);

            // Auto-detect upstream default branch if base repo is known
            if (TryParseOwnerRepo(GhBaseRepoBox.Text, out var bOwner, out var bRepo))
            {
                var defBranch = await GitHubService.GetDefaultBranchAsync(token, bOwner, bRepo);
                if (!string.IsNullOrWhiteSpace(defBranch))
                {
                    GhBaseBranchBox.Text = defBranch;
                }
            }

            await RefreshMyPrsAsync(silent: true, force: true);
        }
        catch (Exception ex)
        {
            AppendLog($"× GitHub 登录失败: {ex.Message}");
            SetStatus("GitHub 登录失败", StatusKind.Error);
            ThemedDialog.Show(this, ex.Message, "GitHub 登录失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void GhLogout_Click(object sender, RoutedEventArgs e)
    {
        activeGitHubToken = null;
        GitHubTokenBox.Clear();
        settings.GitHub.TokenEncrypted = null;
        settings.GitHub.Username = null;
        settings.GitHub.DisplayName = null;
        settings.GitHub.Email = null;
        settings.Save();

        UpdateGitHubAuthUi();
        myPullRequests.Clear();
        lastMyPrsQueryKey = null;
        MyPrsSubTab.Header = "我的 PR (0)";
        MyPrsStatusText.Text = "登录后将显示当前账号提交到主仓库的 PR";
        MyPrDetailBox.Clear();
        BtnOpenSelectedPr.IsEnabled = false;
        BtnContinueEditPr.IsEnabled = false;
        if (activeEditingPr is not null)
        {
            ExitEditPrMode(refillTemplate: true);
        }

        AppendLog("已退出 GitHub 登录并清除本地加密凭据。");
        SetStatus("已退出 GitHub", StatusKind.Ready);
    }

    private async void GhRefreshStatus_Click(object sender, RoutedEventArgs e)
    {
        if (!isBusy)
        {
            await RefreshGitStatusAsync(silent: false);
            await RefreshMyPrsAsync(silent: true, force: true);
        }
    }

    private async Task RefreshGitStatusAsync(bool silent)
    {
        var repoPath = RepoPathBox?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            currentGitRepo = null;
            GitRepoHeaderText.Text = "本地 Git 与 PR 目标仓库（请先设置仓库根目录）";
            BtnSwitchToBaseBranch.Visibility = Visibility.Collapsed;
            gitChanges.Clear();
            GitChangesTitleText.Text = "本地变更文件（0 项）";
            GitChangesSubTab.Header = "本地变更文件 (0)";
            GitDiffPreviewBox.Clear();
            return;
        }

        try
        {
            var info = await GitService.InspectRepoAsync(repoPath);
            currentGitRepo = info;

            if (info is null)
            {
                GitRepoHeaderText.Text = "当前仓库目录不是 Git 仓库（或未安装 git）";
                BtnSwitchToBaseBranch.Visibility = Visibility.Collapsed;
                gitChanges.Clear();
                GitChangesTitleText.Text = "本地变更文件（0 项）";
                GitChangesSubTab.Header = "本地变更文件 (0)";
                GitDiffPreviewBox.Clear();
                if (!silent)
                {
                    AppendLog($"! 目录 {repoPath} 不是有效的 Git 仓库，或系统 PATH 中未找到 git。");
                }

                return;
            }

            var expectedBase = string.IsNullOrWhiteSpace(GhBaseBranchBox.Text) ? "master" : GhBaseBranchBox.Text.Trim();
            var onBaseBranch = string.Equals(info.CurrentBranch, expectedBase, StringComparison.OrdinalIgnoreCase);
            if (onBaseBranch)
            {
                GitRepoHeaderText.Text = $"Git: {info.GitRoot}（分支: {info.CurrentBranch}）";
                BtnSwitchToBaseBranch.Visibility = Visibility.Collapsed;
            }
            else
            {
                GitRepoHeaderText.Text = $"Git: {info.GitRoot}（当前在 {info.CurrentBranch}，非 {expectedBase}）";
                BtnSwitchToBaseBranch.Content = $"切回 {expectedBase}";
                BtnSwitchToBaseBranch.Visibility = Visibility.Visible;
            }

            if (string.IsNullOrWhiteSpace(GhHeadRepoBox.Text)
                && !string.IsNullOrWhiteSpace(info.OriginOwner)
                && !string.IsNullOrWhiteSpace(info.OriginRepo))
            {
                GhHeadRepoBox.Text = $"{info.OriginOwner}/{info.OriginRepo}";
            }

            if (string.IsNullOrWhiteSpace(GhBaseRepoBox.Text))
            {
                if (info.HasUpstream)
                {
                    GhBaseRepoBox.Text = $"{info.UpstreamOwner}/{info.UpstreamRepo}";
                }
                else if (!string.IsNullOrWhiteSpace(info.OriginOwner) && !string.IsNullOrWhiteSpace(info.OriginRepo))
                {
                    GhBaseRepoBox.Text = $"{info.OriginOwner}/{info.OriginRepo}";
                }
            }

            var previouslyUnselected = new HashSet<string>(
                gitChanges.Where(x => !x.IsSelected).Select(x => x.RelativePath),
                StringComparer.OrdinalIgnoreCase);

            var files = await GitService.GetChangedFilesAsync(info.GitRoot);
            foreach (var old in gitChanges)
            {
                old.PropertyChanged -= GitChangedFile_PropertyChanged;
            }

            gitChanges.Clear();
            foreach (var f in files)
            {
                if (previouslyUnselected.Contains(f.RelativePath))
                {
                    f.IsSelected = false;
                }

                f.PropertyChanged += GitChangedFile_PropertyChanged;
                gitChanges.Add(f);
            }

            GitChangesTitleText.Text = $"本地变更文件（{gitChanges.Count} 项）";
            GitChangesSubTab.Header = $"本地变更文件 ({gitChanges.Count})";
            GitDiffPreviewBox.Clear();

            if (activeEditingPr is { } editPr
                && !string.Equals(info.CurrentBranch, editPr.HeadBranch, StringComparison.Ordinal))
            {
                AppendLog($"! 检测到本地分支已切换为 {info.CurrentBranch}（原继续修改 PR #{editPr.Number} 分支为 {editPr.HeadBranch}），已自动退出继续修改模式。");
                ExitEditPrMode(refillTemplate: false);
            }

            // Do not overwrite PR title/body when switching tabs or refreshing status
            FillPrTemplateFromContext(overwriteExistingTitleAndBody: false);

            if (!silent)
            {
                AppendLog($"√ Git 状态已刷新：当前分支 {info.CurrentBranch}，检测到 {gitChanges.Count} 个变更文件。");
            }
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                AppendLog($"× 读取 Git 状态失败: {ex.Message}");
            }
        }
    }

    private async void GitChangesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (currentGitRepo is null || GitChangesGrid.SelectedItem is not GitChangedFile file)
        {
            return;
        }

        GitDiffPreviewBox.Text = "正在读取 Diff ...";
        try
        {
            GitDiffPreviewBox.Text = await GitService.GetFileDiffAsync(currentGitRepo.GitRoot, file);
        }
        catch (Exception ex)
        {
            GitDiffPreviewBox.Text = $"读取 Diff 失败: {ex.Message}";
        }
    }

    private void GitChangedFile_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!suppressSync && e.PropertyName == nameof(GitChangedFile.IsSelected))
        {
            FillPrTemplateFromContext(overwriteExistingTitleAndBody: true, preserveExistingBody: true);
        }
    }

    private void GhSelectAllChanges_Click(object sender, RoutedEventArgs e)
    {
        suppressSync = true;
        try
        {
            foreach (var f in gitChanges)
            {
                f.IsSelected = true;
            }
        }
        finally
        {
            suppressSync = false;
        }

        FillPrTemplateFromContext(overwriteExistingTitleAndBody: true, preserveExistingBody: true);
    }

    private void GhUnselectAllChanges_Click(object sender, RoutedEventArgs e)
    {
        suppressSync = true;
        try
        {
            foreach (var f in gitChanges)
            {
                f.IsSelected = false;
            }
        }
        finally
        {
            suppressSync = false;
        }

        FillPrTemplateFromContext(overwriteExistingTitleAndBody: true, preserveExistingBody: true);
    }

    private async void GhDiscardSelectedChanges_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        if (currentGitRepo is null)
        {
            await RefreshGitStatusAsync(silent: false);
            if (currentGitRepo is null)
            {
                return;
            }
        }

        var selected = gitChanges.Where(f => f.IsSelected).ToList();
        if (selected.Count == 0)
        {
            ThemedDialog.Show(this, "请先勾选要丢弃改动的文件。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var previewLines = selected
            .Take(15)
            .Select(f =>
            {
                var action = f.StatusCode.Trim() is "??" or "A" or "AM" or "AD" ? "删除新增" : "还原修改";
                return $"  [{action}] {f.RelativePath}";
            })
            .ToList();

        if (selected.Count > 15)
        {
            previewLines.Add($"  ... 等共 {selected.Count} 个文件");
        }

        var confirm = ThemedDialog.Show(
            this,
            $"确定要丢弃以下 {selected.Count} 个文件的未提交改动吗？\n\n{string.Join("\n", previewLines)}\n\n此操作将还原已修改/删除的文件，并永久删除未跟踪的新增文件，无法撤销。",
            "确认丢弃选中改动",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        // Cancel any pending auto-save timers before discarding so they won't recreate discarded files
        ClearPendingAutoSaves();

        var gitRoot = currentGitRepo.GitRoot;
        SetBusy(true, $"正在丢弃 {selected.Count} 个文件的改动...");
        try
        {
            AppendLog($"--- 开始丢弃选中的 {selected.Count} 个文件改动 ---");
            await GitService.DiscardChangesAsync(
                gitRoot,
                selected,
                msg => Dispatcher.InvokeAsync(() => AppendLog(msg)));

            ClearPendingAutoSaves();
            SyncExistingRepoConfigsIfNeeded(force: true);
            await RefreshGitStatusAsync(silent: true);

            AppendLog($"√ 已丢弃 {selected.Count} 个文件的未提交改动。");
            SetStatus($"已丢弃 {selected.Count} 个改动", StatusKind.Success);
        }
        catch (Exception ex)
        {
            AppendLog($"× 丢弃改动失败: {ex.Message}");
            SetStatus("丢弃改动失败", StatusKind.Error);
            ThemedDialog.Show(this, $"丢弃选中改动失败：\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void GhFillPrTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (activeEditingPr is { } editPr)
        {
            var (action, map) = SplitPrTitle(editPr.Title);
            PrTitleActionBox.Text = action;
            PrTitleMapBox.Text = map;
            PrBodyBox.Text = editPr.Body;
            SetStatus($"已恢复 PR #{editPr.Number} 原标题与说明", StatusKind.Success);
            return;
        }

        FillPrTemplateFromContext(overwriteExistingTitleAndBody: true, preserveExistingBody: false);
    }

    private void FillPrTemplateFromContext(bool overwriteExistingTitleAndBody = true, bool preserveExistingBody = false)
    {
        var selected = gitChanges.Where(f => f.IsSelected).ToList();
        var map = MapNameBox?.Text?.Trim();

        if (string.IsNullOrWhiteSpace(map))
        {
            map = InferMapNameFromChanges(selected);
        }

        var mapTitle = map ?? string.Empty;
        var now = DateTime.Now;

        // While continuing to edit an existing PR, never overwrite its locked branch, title, or body automatically
        if (activeEditingPr is { } editPr)
        {
            PrBranchBox.Text = editPr.HeadBranch;
            if (string.IsNullOrWhiteSpace(PrCommitMsgBox.Text))
            {
                PrCommitMsgBox.Text = !string.IsNullOrWhiteSpace(mapTitle)
                    ? $"update {mapTitle} {now:yyyy-MM-dd HH:mm}"
                    : $"update pr #{editPr.Number} {now:yyyy-MM-dd HH:mm}";
            }

            return;
        }

        var actionTitle = BuildPrActionTitle(selected);

        if (overwriteExistingTitleAndBody || string.IsNullOrWhiteSpace(PrBranchBox.Text))
        {
            PrBranchBox.Text = $"configs/update-{now:MMdd-HHmm}";
        }

        if (overwriteExistingTitleAndBody || string.IsNullOrWhiteSpace(PrCommitMsgBox.Text))
        {
            PrCommitMsgBox.Text = !string.IsNullOrWhiteSpace(mapTitle)
                ? $"{mapTitle} {now:yyyy-MM-dd HH:mm}"
                : $"update {now:yyyy-MM-dd HH:mm}";
        }

        var currentAction = PrTitleActionBox.Text.Trim();
        if (overwriteExistingTitleAndBody
            || string.IsNullOrWhiteSpace(currentAction)
            || (lastAutoPrTitleAction is not null && string.Equals(currentAction, lastAutoPrTitleAction, StringComparison.Ordinal)))
        {
            PrTitleActionBox.Text = actionTitle;
            lastAutoPrTitleAction = actionTitle;
        }

        var currentMap = PrTitleMapBox.Text.Trim();
        if (overwriteExistingTitleAndBody
            || string.IsNullOrWhiteSpace(currentMap)
            || (lastAutoPrTitleMap is not null && string.Equals(currentMap, lastAutoPrTitleMap, StringComparison.Ordinal)))
        {
            PrTitleMapBox.Text = mapTitle;
            lastAutoPrTitleMap = mapTitle;
        }

        if ((overwriteExistingTitleAndBody && !preserveExistingBody) || string.IsNullOrWhiteSpace(PrBodyBox.Text))
        {
            PrBodyBox.Text = BuildPrBodyFromTemplate(mapTitle);
        }
    }

    private string BuildPrBodyFromTemplate(string? map)
    {
        const string fallbackTemplate = """
            ## 该PR作用的地图是(仅英文小写)

            ## 为什么要增加/修改这个东西

            ## 在提交PR前请确认已完成以下工作

            - 我已经阅读了``OP手册`` 和 ``参数修改公约``.
            - 我已经遵守了手册和公约的指导.
            - 我已经自检过以确认没有错误的符号拼写和非法字符.
            - 我已经按照公约的要求正确填写PR的标题.
            - 我在提交PR前已将分支更新到最新.
            - 我确认该PR中**仅包含**一张地图的内容.

            ## Agent 参与声明
            """;

        string template = fallbackTemplate;
        if (currentGitRepo is not null)
        {
            var localTemplatePath = Path.Combine(currentGitRepo.GitRoot, ".github", "pull_request_template.md");
            if (File.Exists(localTemplatePath))
            {
                try
                {
                    var text = File.ReadAllText(localTemplatePath);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        template = text;
                    }
                }
                catch
                {
                    // fallback to built-in template
                }
            }
        }

        var mapLower = string.IsNullOrWhiteSpace(map) ? string.Empty : map.Trim().ToLowerInvariant();
        var lines = template.TrimStart('\uFEFF').Replace("\r\n", "\n").Split('\n').ToList();

        // Insert lowercase map name right under "## 该PR作用的地图是..."
        var mapHeadingIdx = lines.FindIndex(l => l.TrimStart('\uFEFF', ' ', '\t').StartsWith("## 该PR作用的地图", StringComparison.Ordinal));
        if (mapHeadingIdx >= 0 && !string.IsNullOrWhiteSpace(mapLower))
        {
            lines.Insert(mapHeadingIdx + 1, mapLower);
        }

        // 1 blank line before "## 为什么要...", 2 blank lines before "## 在提交PR前..."
        EnsureBlankLinesBefore(lines, "## 为什么要", 1);
        EnsureBlankLinesBefore(lines, "## 在提交PR前", 2);

        // Remove HTML comment line(s) under "## Agent 参与声明" and insert Agent declaration directly below it
        var agentHeadingIdx = lines.FindIndex(l => l.TrimStart('\uFEFF', ' ', '\t').StartsWith("## Agent", StringComparison.OrdinalIgnoreCase));
        if (agentHeadingIdx >= 0)
        {
            var nextIdx = agentHeadingIdx + 1;
            while (nextIdx < lines.Count && lines[nextIdx].TrimStart().StartsWith("<!--", StringComparison.Ordinal))
            {
                lines.RemoveAt(nextIdx);
            }

            lines.Insert(nextIdx, "VpktoConfigs-fys by Gemini");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static void EnsureBlankLinesBefore(List<string> lines, string headingPrefix, int blankCount)
    {
        var idx = lines.FindIndex(l => l.TrimStart('\uFEFF', ' ', '\t').StartsWith(headingPrefix, StringComparison.Ordinal));
        if (idx <= 0)
        {
            return;
        }

        var firstBlank = idx;
        while (firstBlank > 0 && string.IsNullOrWhiteSpace(lines[firstBlank - 1]))
        {
            firstBlank--;
        }

        if (firstBlank < idx)
        {
            lines.RemoveRange(firstBlank, idx - firstBlank);
        }

        for (var i = 0; i < blankCount; i++)
        {
            lines.Insert(firstBlank, string.Empty);
        }
    }

    internal static bool IsAddedGitStatus(string? statusCode)
    {
        var code = (statusCode ?? string.Empty).Trim();
        return code is "??" or "A" or "AM"
            || (code.StartsWith("A", StringComparison.Ordinal) && !code.Contains('D', StringComparison.Ordinal));
    }

    internal static string ComposePrTitle(string? actionPart, string? mapPart)
    {
        var action = (actionPart ?? string.Empty).Trim();
        var map = (mapPart ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(action))
        {
            return map;
        }

        if (string.IsNullOrWhiteSpace(map))
        {
            return action;
        }

        var normalizedAction = action.TrimEnd(':', '：').TrimEnd();
        return string.IsNullOrWhiteSpace(normalizedAction)
            ? map
            : $"{normalizedAction}: {map}";
    }

    internal static (string Action, string Map) SplitPrTitle(string? fullTitle)
    {
        var raw = (fullTitle ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return (string.Empty, string.Empty);
        }

        var asciiIdx = raw.IndexOf(':');
        var cnIdx = raw.IndexOf('：');
        var sepIdx = asciiIdx >= 0 && cnIdx >= 0
            ? Math.Min(asciiIdx, cnIdx)
            : Math.Max(asciiIdx, cnIdx);

        if (sepIdx < 0)
        {
            return (raw, string.Empty);
        }

        var action = raw[..sepIdx].Trim();
        var map = raw[(sepIdx + 1)..].Trim();
        return (action, map);
    }

    internal static string? InferMapNameFromPr(PullRequestSummary pr, IReadOnlyList<PullRequestFileEntry>? files)
    {
        if (files is { Count: > 0 })
        {
            foreach (var f in files)
            {
                var path = f.Filename.Replace('\\', '/').ToLowerInvariant();
                if (path.Contains("/map-configs/", StringComparison.Ordinal)
                    || path.StartsWith("map-configs/", StringComparison.Ordinal)
                    || path.Contains("/rewards/", StringComparison.Ordinal)
                    || path.StartsWith("rewards/", StringComparison.Ordinal)
                    || path.Contains("/translations/", StringComparison.Ordinal)
                    || path.StartsWith("translations/", StringComparison.Ordinal)
                    || path.Contains("/bosses/", StringComparison.Ordinal)
                    || path.StartsWith("bosses/", StringComparison.Ordinal))
                {
                    var stem = Path.GetFileNameWithoutExtension(f.Filename);
                    if (!string.IsNullOrWhiteSpace(stem))
                    {
                        return stem;
                    }
                }
            }
        }

        var (_, mapPart) = SplitPrTitle(pr.Title);
        if (!string.IsNullOrWhiteSpace(mapPart))
        {
            var token = mapPart.Split([' ', '\t', '('], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            if (!string.IsNullOrWhiteSpace(token) && token.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.'))
            {
                return token;
            }
        }

        return null;
    }

    internal static string BuildPrActionTitle(IReadOnlyList<GitChangedFile> files)
    {
        var hasAddedMapConfig = false;
        var hasCfg = false;
        var hasRewards = false;
        var hasTranslations = false;
        var hasBosses = false;
        var hasMapData = false;

        foreach (var file in files)
        {
            var path = file.RelativePath.Replace('\\', '/').ToLowerInvariant();
            var fileName = Path.GetFileName(path);

            var isMapConfigDir = path.Contains("/map-configs/", StringComparison.Ordinal)
                || path.StartsWith("map-configs/", StringComparison.Ordinal);

            if (isMapConfigDir && path.EndsWith(".cfg", StringComparison.Ordinal) && IsAddedGitStatus(file.StatusCode))
            {
                hasAddedMapConfig = true;
            }

            if (isMapConfigDir || path.EndsWith(".cfg", StringComparison.Ordinal))
            {
                hasCfg = true;
            }
            else if (path.Contains("/rewards/", StringComparison.Ordinal) || path.StartsWith("rewards/", StringComparison.Ordinal))
            {
                hasRewards = true;
            }
            else if (path.Contains("/translations/", StringComparison.Ordinal) || path.StartsWith("translations/", StringComparison.Ordinal))
            {
                hasTranslations = true;
            }
            else if (path.Contains("/bosses/", StringComparison.Ordinal) || path.StartsWith("bosses/", StringComparison.Ordinal))
            {
                hasBosses = true;
            }
            else if (fileName is "maps.json" or "mappers.json")
            {
                hasMapData = true;
            }
        }

        if (hasAddedMapConfig)
        {
            return "新增地图";
        }

        var labels = new List<string>();
        if (hasCfg) labels.Add("参数");
        if (hasRewards) labels.Add("奖励");
        if (hasTranslations) labels.Add("翻译");
        if (hasBosses) labels.Add("Boss");
        if (hasMapData) labels.Add("数据");

        return labels.Count == 0
            ? "修改地图参数"
            : "修改地图" + string.Join("/", labels);
    }

    internal static string? InferMapNameFromChanges(IReadOnlyList<GitChangedFile> files)
    {
        foreach (var file in files)
        {
            var path = file.RelativePath.Replace('\\', '/').ToLowerInvariant();
            if (path.Contains("/map-configs/", StringComparison.Ordinal)
                || path.StartsWith("map-configs/", StringComparison.Ordinal)
                || path.Contains("/rewards/", StringComparison.Ordinal)
                || path.StartsWith("rewards/", StringComparison.Ordinal)
                || path.Contains("/translations/", StringComparison.Ordinal)
                || path.StartsWith("translations/", StringComparison.Ordinal)
                || path.Contains("/bosses/", StringComparison.Ordinal)
                || path.StartsWith("bosses/", StringComparison.Ordinal))
            {
                return Path.GetFileNameWithoutExtension(file.RelativePath);
            }
        }

        return null;
    }

    private async void GhSwitchToBaseBranch_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        FlushPendingAutoSavesSync();
        if (currentGitRepo is null)
        {
            await RefreshGitStatusAsync(silent: false);
            if (currentGitRepo is null)
            {
                return;
            }
        }

        var baseBranch = string.IsNullOrWhiteSpace(GhBaseBranchBox.Text) ? "master" : GhBaseBranchBox.Text.Trim();
        SetBusy(true, $"正在切换回 {baseBranch}...");
        try
        {
            if (!await GitService.LocalBranchExistsAsync(currentGitRepo.GitRoot, baseBranch))
            {
                ThemedDialog.Show(this, $"本地不存在分支 {baseBranch}，请检查「目标分支」填写是否正确。", "分支不存在", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            await GitService.SwitchBranchAsync(currentGitRepo.GitRoot, baseBranch);
            ClearPendingAutoSaves();
            if (activeEditingPr is not null)
            {
                ExitEditPrMode(refillTemplate: true);
            }

            SyncExistingRepoConfigsIfNeeded(force: true);
            await RefreshGitStatusAsync(silent: true);
            AppendLog($"√ 已切换回主分支: {baseBranch}");
            SetStatus($"已切回 {baseBranch}", StatusKind.Success);
        }
        catch (Exception ex)
        {
            AppendLog($"× 切换分支失败: {ex.Message}");
            SetStatus("切换分支失败", StatusKind.Error);
            ThemedDialog.Show(this,
                $"切换到 {baseBranch} 失败：\n{ex.Message}\n\n若工作区存在未提交的修改与主分支冲突，请先提交或还原修改后再切换。",
                "切换分支失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void GhFetchUpstream_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        FlushPendingAutoSavesSync();
        if (currentGitRepo is null)
        {
            await RefreshGitStatusAsync(silent: false);
            if (currentGitRepo is null)
            {
                return;
            }
        }

        var baseBranch = string.IsNullOrWhiteSpace(GhBaseBranchBox.Text) ? "master" : GhBaseBranchBox.Text.Trim();
        var opCt = BeginActiveOperation();
        SetBusy(true, "正在同步上游仓库...");
        try
        {
            var result = await GitService.SyncLocalRepoToLatestAsync(
                currentGitRepo.GitRoot,
                baseBranch,
                activeGitHubToken,
                msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                opCt);

            if (!result.Success)
            {
                throw new InvalidOperationException(result.Message);
            }

            AppendLog($"√ 同步完成：{result.Message}");
            SetStatus(result.Updated ? $"已更新 +{result.CommitsPulled} 个提交" : "仓库已是最新", StatusKind.Success);
            if (result.Updated)
            {
                SyncExistingRepoConfigsIfNeeded(force: true);
            }

            await RefreshGitStatusAsync(silent: true);
        }
        catch (OperationCanceledException)
        {
            AppendLog("! 已取消同步上游。");
            SetStatus("已取消", StatusKind.Warning);
        }
        catch (Exception ex)
        {
            AppendLog($"× 同步上游失败: {ex.Message}");
            SetStatus("同步失败", StatusKind.Error);
            ThemedDialog.Show(this, ex.Message, "同步上游失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndActiveOperation();
            SetBusy(false);
        }
    }

    // ------------------------------------------------------------------ My Submitted PRs & Continue Editing

    private async void GhRefreshMyPrs_Click(object sender, RoutedEventArgs e)
    {
        if (!isBusy)
        {
            await RefreshMyPrsAsync(silent: false, force: true);
        }
    }

    private async void MyPrsFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || isBusy)
        {
            return;
        }

        await RefreshMyPrsAsync(silent: true, force: true);
    }

    private async Task RefreshMyPrsAsync(bool silent, bool force)
    {
        if (isRefreshingMyPrs || MyPrsSubTab is null)
        {
            return;
        }

        var token = activeGitHubToken;
        var username = settings.GitHub.Username;
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(username))
        {
            myPullRequests.Clear();
            MyPrsSubTab.Header = "我的 PR (0)";
            MyPrsStatusText.Text = "请先在上方登录 GitHub 账号以查看已提交的 PR";
            MyPrDetailBox.Clear();
            BtnOpenSelectedPr.IsEnabled = false;
            BtnContinueEditPr.IsEnabled = false;
            return;
        }

        if (!TryParseOwnerRepo(GhBaseRepoBox.Text, out var baseOwner, out var baseRepo))
        {
            myPullRequests.Clear();
            MyPrsSubTab.Header = "我的 PR (0)";
            MyPrsStatusText.Text = "请先在右上角填写「源仓库 (PR目标)」(owner/repo)";
            return;
        }

        var includeClosed = (MyPrsFilterCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "all";
        var queryKey = $"{baseOwner}/{baseRepo}|{username}|{(includeClosed ? "all" : "open")}";
        if (!force && string.Equals(queryKey, lastMyPrsQueryKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        isRefreshingMyPrs = true;
        if (BtnRefreshMyPrs is not null)
        {
            BtnRefreshMyPrs.IsEnabled = false;
        }

        MyPrsStatusText.Text = $"正在查询 @{username} 在 {baseOwner}/{baseRepo} 的 PR ...";
        try
        {
            var prevSelectedNumber = (MyPrsGrid.SelectedItem as PullRequestSummary)?.Number;
            var list = await GitHubService.ListUserPullRequestsAsync(token, baseOwner, baseRepo, username, includeClosed);

            myPullRequests.Clear();
            foreach (var pr in list)
            {
                myPullRequests.Add(pr);
            }

            lastMyPrsQueryKey = queryKey;
            var openCount = list.Count(p => p.IsOpen);
            MyPrsSubTab.Header = includeClosed
                ? $"我的 PR ({openCount}/{list.Count})"
                : $"我的 PR ({openCount})";

            MyPrsStatusText.Text = list.Count == 0
                ? $"在 {baseOwner}/{baseRepo} 暂无 @{username} 的{(includeClosed ? "" : "进行中")} PR"
                : $"{baseOwner}/{baseRepo} · 共 {list.Count} 个 PR（进行中 {openCount} 个）";

            // Sync currently editing PR metadata if still in list
            if (activeEditingPr is { } editPr)
            {
                var updated = list.FirstOrDefault(p => p.Number == editPr.Number);
                if (updated is not null)
                {
                    if (!updated.IsOpen)
                    {
                        AppendLog($"! 正在编辑的 PR #{editPr.Number} 在远端状态已变为「{updated.StateLabel}」，已自动退出继续修改模式。");
                        ExitEditPrMode(refillTemplate: false);
                    }
                    else
                    {
                        editPr.Title = updated.Title;
                        editPr.Body = updated.Body;
                        editPr.HeadSha = updated.HeadSha;
                    }
                }
            }

            if (prevSelectedNumber.HasValue)
            {
                var reselect = myPullRequests.FirstOrDefault(p => p.Number == prevSelectedNumber.Value);
                if (reselect is not null)
                {
                    MyPrsGrid.SelectedItem = reselect;
                }
            }
            else if (myPullRequests.Count > 0)
            {
                MyPrsGrid.SelectedIndex = 0;
            }
            else
            {
                MyPrDetailBox.Text = "暂无符合条件的 PR。\n\n提示：可切换左上角下拉框为「全部历史 (All)」查看已合并/已关闭的历史 PR。";
                BtnOpenSelectedPr.IsEnabled = false;
                BtnContinueEditPr.IsEnabled = false;
            }

            if (!silent)
            {
                AppendLog($"√ 已刷新 {baseOwner}/{baseRepo} 的个人 PR 列表：共 {list.Count} 个（进行中 {openCount} 个）。");
                SetStatus($"已加载 {list.Count} 个 PR", StatusKind.Success);
            }
        }
        catch (Exception ex)
        {
            MyPrsStatusText.Text = $"查询 PR 失败: {ex.Message}";
            if (!silent)
            {
                AppendLog($"× 获取主仓库 PR 列表失败: {ex.Message}");
                SetStatus("获取 PR 列表失败", StatusKind.Error);
            }
        }
        finally
        {
            isRefreshingMyPrs = false;
            if (BtnRefreshMyPrs is not null)
            {
                BtnRefreshMyPrs.IsEnabled = true;
            }
        }
    }

    private async void MyPrsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MyPrsGrid.SelectedItem is not PullRequestSummary pr)
        {
            BtnOpenSelectedPr.IsEnabled = false;
            BtnContinueEditPr.IsEnabled = false;
            MyPrDetailBox.Clear();
            return;
        }

        BtnOpenSelectedPr.IsEnabled = !string.IsNullOrWhiteSpace(pr.HtmlUrl);
        BtnContinueEditPr.IsEnabled = pr.IsOpen;
        RenderPrDetailSummary(pr, loadingFiles: pr.CachedFiles is null);

        var token = activeGitHubToken;
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(pr.BaseOwner) || string.IsNullOrWhiteSpace(pr.BaseRepo))
        {
            return;
        }

        if (pr.CachedFiles is not null && !string.IsNullOrWhiteSpace(pr.HeadBranch))
        {
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(pr.HeadBranch))
            {
                var detail = await GitHubService.GetPullRequestDetailAsync(token, pr.BaseOwner, pr.BaseRepo, pr.Number);
                pr.Title = detail.Title;
                pr.Body = detail.Body;
                pr.BaseBranch = detail.BaseBranch;
                pr.HeadOwner = detail.HeadOwner;
                pr.HeadRepo = detail.HeadRepo;
                pr.HeadBranch = detail.HeadBranch;
                pr.HeadSha = detail.HeadSha;
                MyPrsGrid.Items.Refresh();
            }

            pr.CachedFiles ??= await GitHubService.GetPullRequestFilesAsync(token, pr.BaseOwner, pr.BaseRepo, pr.Number);

            if (ReferenceEquals(MyPrsGrid.SelectedItem, pr))
            {
                RenderPrDetailSummary(pr, loadingFiles: false);
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(MyPrsGrid.SelectedItem, pr))
            {
                MyPrDetailBox.Text = $"读取 PR #{pr.Number} 详情失败: {ex.Message}";
            }
        }
    }

    private void RenderPrDetailSummary(PullRequestSummary pr, bool loadingFiles)
    {
        var inferredMap = InferMapNameFromPr(pr, pr.CachedFiles);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"PR #{pr.Number}  [{pr.StateLabel}]  {pr.Title}");
        var headDesc = !string.IsNullOrWhiteSpace(pr.HeadBranch)
            ? $"{pr.HeadOwner}/{pr.HeadRepo}:{pr.HeadBranch}"
            : "(读取中...)";
        sb.AppendLine($"分支: {headDesc}  ->  {pr.BaseOwner}/{pr.BaseRepo}:{pr.BaseBranch}");
        if (!string.IsNullOrWhiteSpace(inferredMap))
        {
            sb.AppendLine($"识别地图: {inferredMap}");
        }

        sb.AppendLine($"链接: {pr.HtmlUrl}");
        sb.AppendLine();

        if (loadingFiles)
        {
            sb.AppendLine("正在加载此 PR 的变更文件列表...");
        }
        else if (pr.CachedFiles is { Count: > 0 } files)
        {
            sb.AppendLine($"包含文件 ({files.Count} 项):");
            foreach (var f in files)
            {
                sb.AppendLine($"  [{f.StatusTag}] {f.Filename}  (+{f.Additions}/-{f.Deletions})");
            }
        }
        else
        {
            sb.AppendLine("包含文件: (无记录)");
        }

        if (!string.IsNullOrWhiteSpace(pr.Body))
        {
            sb.AppendLine();
            sb.AppendLine("--- PR 说明 ---");
            sb.AppendLine(pr.Body.Trim());
        }

        MyPrDetailBox.Text = sb.ToString().TrimEnd();
    }

    private void GhOpenSelectedPr_Click(object sender, RoutedEventArgs e)
    {
        if (MyPrsGrid.SelectedItem is PullRequestSummary pr && !string.IsNullOrWhiteSpace(pr.HtmlUrl))
        {
            OpenExternalUrl(pr.HtmlUrl, "github.com");
        }
    }

    private async void MyPrsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (MyPrsGrid.SelectedItem is PullRequestSummary pr && pr.IsOpen)
        {
            await ContinueEditSelectedPrAsync(pr);
        }
    }

    private async void GhContinueEditPr_Click(object sender, RoutedEventArgs e)
    {
        if (MyPrsGrid.SelectedItem is PullRequestSummary pr)
        {
            await ContinueEditSelectedPrAsync(pr);
        }
    }

    private async Task ContinueEditSelectedPrAsync(PullRequestSummary pr)
    {
        if (isBusy)
        {
            return;
        }

        FlushPendingAutoSavesSync();

        if (string.IsNullOrWhiteSpace(activeGitHubToken) || string.IsNullOrWhiteSpace(settings.GitHub.Username))
        {
            ThemedDialog.Show(this, "请先登录 GitHub 账号。", "尚未登录", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!pr.IsOpen)
        {
            ThemedDialog.Show(this, $"PR #{pr.Number} 当前状态为「{pr.StateLabel}」，无法向已合并或已关闭的 PR 追加 Commit。", "无法继续修改", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (currentGitRepo is null)
        {
            await RefreshGitStatusAsync(silent: false);
            if (currentGitRepo is null)
            {
                ThemedDialog.Show(this, "请先在工作台设置有效的本地 Git 配置仓库根目录。", "Git 不可用", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        var token = activeGitHubToken!;
        var gitRoot = currentGitRepo.GitRoot;

        var opCt = BeginActiveOperation();
        SetBusy(true, $"正在检出 PR #{pr.Number} 分支...");
        MainProgress.IsIndeterminate = true;
        try
        {
            // Fetch latest PR detail & changed files from GitHub
            var latest = await GitHubService.GetPullRequestDetailAsync(token, pr.BaseOwner, pr.BaseRepo, pr.Number, opCt);
            if (!latest.IsOpen)
            {
                ThemedDialog.Show(this, $"PR #{latest.Number} 在 GitHub 上已变为「{latest.StateLabel}」，无法继续修改。", "PR 状态已变更", MessageBoxButton.OK, MessageBoxImage.Information);
                await RefreshMyPrsAsync(silent: true, force: true);
                return;
            }

            if (!latest.CanContinueEditing)
            {
                ThemedDialog.Show(this, $"PR #{latest.Number} 的源分支仓库信息缺失（可能 Fork 已被删除），无法检出继续修改。", "无法检出源分支", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var prFiles = await GitHubService.GetPullRequestFilesAsync(token, latest.BaseOwner, latest.BaseRepo, latest.Number, opCt);
            latest.CachedFiles = prFiles;

            // Protect uncommitted local changes before switching branches
            var dirtyCount = await GitService.CountUncommittedChangesAsync(gitRoot, opCt);
            if (dirtyCount > 0 && !string.Equals(currentGitRepo.CurrentBranch, latest.HeadBranch, StringComparison.Ordinal))
            {
                SetBusy(false);
                MainProgress.IsIndeterminate = false;
                var choice = ThemedDialog.Show(
                    this,
                    $"本地仓库当前有 {dirtyCount} 个未提交的文件改动。\n\n是否先通过 git stash 自动暂存这些改动，再切换到 PR #{latest.Number} 的分支 ({latest.HeadBranch})？\n（选择「否」将取消本次切换，保留当前改动）",
                    "工作区存在未提交改动",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);

                if (choice != MessageBoxResult.Yes)
                {
                    return;
                }

                SetBusy(true, $"正在暂存本地改动并检出 PR #{latest.Number}...");
                MainProgress.IsIndeterminate = true;
                await GitService.StashWorkingTreeAsync(
                    gitRoot,
                    $"vpktoconfigs-before-pr-{latest.Number}",
                    msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                    opCt);
            }

            AppendLog($"--- 开始检出 PR #{latest.Number}: {latest.Title} ---");
            var headSha = await GitService.CheckoutPrBranchAsync(
                gitRoot,
                latest.HeadOwner,
                latest.HeadRepo,
                latest.HeadBranch,
                token,
                msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                opCt);

            ClearPendingAutoSaves();

            var inferredMap = InferMapNameFromPr(latest, prFiles);
            EnterEditPrMode(latest, inferredMap);

            // Sync all editor tabs to reflect the checked-out PR branch's config files
            var repoDir = RepoPathBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(inferredMap) && RepoWriter.IsValid(repoDir))
            {
                var prevMap = MapNameBox.Text.Trim();
                var mapSwitched = !string.Equals(prevMap, inferredMap, StringComparison.OrdinalIgnoreCase);

                suppressSync = true;
                try
                {
                    MapNameBox.Text = inferredMap;
                }
                finally
                {
                    suppressSync = false;
                }

                lastSyncedRepoMapKey = $"{Path.GetFullPath(repoDir)}|{inferredMap}";
                var existing = RepoReader.Load(repoDir, inferredMap);
                ApplyExistingRepoConfigs(existing, inferredMap, clearAuthorIfMissing: true, syncStandaloneTranslations: loadedPath is null || mapSwitched);
            }
            else
            {
                SyncExistingRepoConfigsIfNeeded(force: true);
            }

            await RefreshGitStatusAsync(silent: true);
            GitLeftTabs.SelectedItem = GitChangesSubTab;

            var mapNotice = !string.IsNullOrWhiteSpace(inferredMap) ? $"并加载地图 {inferredMap} 的现有配置" : "并同步仓库配置";
            AppendLog($"√ 已进入继续修改 PR #{latest.Number} 模式（分支 {latest.HeadBranch} @ {headSha}），{mapNotice}。现在可直接前往各标签页修改，完成后回到本页点击「提交新 Commit 并更新 PR #{latest.Number}」。");
            SetStatus($"正在修改 PR #{latest.Number}", StatusKind.Success);
        }
        catch (OperationCanceledException)
        {
            AppendLog($"! 已取消检出 PR #{pr.Number}。");
            SetStatus("已取消", StatusKind.Warning);
        }
        catch (Exception ex)
        {
            AppendLog($"× 检出 PR #{pr.Number} 失败: {ex.Message}");
            SetStatus("检出 PR 失败", StatusKind.Error);
            ThemedDialog.Show(this, $"检出 PR #{pr.Number} 分支失败：\n{ex.Message}", "检出 PR 失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndActiveOperation();
            MainProgress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    private void EnterEditPrMode(PullRequestSummary pr, string? inferredMap)
    {
        activeEditingPr = pr;
        var (action, map) = SplitPrTitle(pr.Title);
        PrTitleActionBox.Text = action;
        PrTitleMapBox.Text = !string.IsNullOrWhiteSpace(map) ? map : (inferredMap ?? string.Empty);
        PrBodyBox.Text = pr.Body;

        var now = DateTime.Now;
        PrCommitMsgBox.Text = !string.IsNullOrWhiteSpace(inferredMap)
            ? $"update {inferredMap} {now:yyyy-MM-dd HH:mm}"
            : $"update pr #{pr.Number} {now:yyyy-MM-dd HH:mm}";

        UpdateEditPrModeUi();
    }

    private void ExitEditPrMode(bool refillTemplate)
    {
        activeEditingPr = null;
        UpdateEditPrModeUi();
        if (refillTemplate)
        {
            FillPrTemplateFromContext(overwriteExistingTitleAndBody: true, preserveExistingBody: false);
        }
    }

    private void UpdateEditPrModeUi()
    {
        if (activeEditingPr is { } pr)
        {
            PrFormTitleText.Text = $"继续修改 Pull Request #{pr.Number}";
            BtnFillPrTemplate.Content = "恢复 PR 原标题/说明";
            EditPrBannerTitleText.Text = $"正在继续修改 PR #{pr.Number}（{pr.BaseOwner}/{pr.BaseRepo}）";
            EditPrBannerDetailText.Text = $"分支 {pr.HeadBranch} -> {pr.BaseBranch} · 新 Commit 直接追加到此 PR";
            EditPrBanner.Visibility = Visibility.Visible;

            PrBranchBox.Text = pr.HeadBranch;
            PrBranchBox.IsReadOnly = true;
            ChkAutoCreateBranch.IsChecked = false;
            ChkAutoCreateBranch.IsEnabled = false;
            ChkAutoCreateBranch.ToolTip = $"正在继续修改 PR #{pr.Number}，将直接提交到现有分支 {pr.HeadBranch}";
            BtnCreatePr.Content = $"提交新 Commit 并更新 PR #{pr.Number}";
        }
        else
        {
            PrFormTitleText.Text = "提交并创建 Pull Request";
            BtnFillPrTemplate.Content = "按当前地图填充";
            EditPrBanner.Visibility = Visibility.Collapsed;

            PrBranchBox.IsReadOnly = false;
            ChkAutoCreateBranch.IsEnabled = true;
            ChkAutoCreateBranch.IsChecked = settings.GitHub.AutoCreateBranch;
            ChkAutoCreateBranch.ToolTip = null;
            BtnCreatePr.Content = "提交并推送 PR 到源仓库";
        }
    }

    private void OpenEditingPr_Click(object sender, RoutedEventArgs e)
    {
        if (activeEditingPr is { } pr && !string.IsNullOrWhiteSpace(pr.HtmlUrl))
        {
            OpenExternalUrl(pr.HtmlUrl, "github.com");
        }
    }

    private async void ExitEditPrMode_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy || activeEditingPr is null)
        {
            return;
        }

        var pr = activeEditingPr;
        var baseBranch = string.IsNullOrWhiteSpace(GhBaseBranchBox.Text) ? "master" : GhBaseBranchBox.Text.Trim();
        var shouldSwitchBack = false;

        if (currentGitRepo is not null && string.Equals(currentGitRepo.CurrentBranch, pr.HeadBranch, StringComparison.Ordinal))
        {
            var dirty = await GitService.CountUncommittedChangesAsync(currentGitRepo.GitRoot);
            if (dirty == 0 && await GitService.LocalBranchExistsAsync(currentGitRepo.GitRoot, baseBranch))
            {
                var ans = ThemedDialog.Show(
                    this,
                    $"即将退出继续修改 PR #{pr.Number} 模式。\n当前工作区干净，是否同时切回主分支 ({baseBranch})？",
                    "退出继续修改模式",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question,
                    MessageBoxResult.Yes);

                if (ans == MessageBoxResult.Cancel)
                {
                    return;
                }

                shouldSwitchBack = ans == MessageBoxResult.Yes;
            }
        }

        ExitEditPrMode(refillTemplate: true);

        if (shouldSwitchBack && currentGitRepo is not null)
        {
            try
            {
                await GitService.SwitchBranchAsync(currentGitRepo.GitRoot, baseBranch);
                ClearPendingAutoSaves();
                SyncExistingRepoConfigsIfNeeded(force: true);
                await RefreshGitStatusAsync(silent: true);
                AppendLog($"√ 已退出继续修改 PR #{pr.Number} 并切回主分支: {baseBranch}");
                SetStatus($"已切回 {baseBranch}", StatusKind.Success);
                return;
            }
            catch (Exception ex)
            {
                AppendLog($"! 已退出编辑模式，但切回 {baseBranch} 失败: {ex.Message}");
            }
        }

        AppendLog($"已退出继续修改 PR #{pr.Number} 模式，恢复为新建 PR 模式。");
        SetStatus("已退出 PR 编辑模式", StatusKind.Ready);
    }

    private async void GhCommitAndPr_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }

        FlushPendingAutoSavesSync();

        if (string.IsNullOrWhiteSpace(activeGitHubToken) || string.IsNullOrWhiteSpace(settings.GitHub.Username))
        {
            ThemedDialog.Show(this, "请先在上方输入 GitHub Token 并点击「登录验证」。", "尚未登录 GitHub", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (currentGitRepo is null)
        {
            await RefreshGitStatusAsync(silent: true);
            if (currentGitRepo is null)
            {
                ThemedDialog.Show(this, "当前配置仓库目录不是有效的 Git 仓库（或未安装 git）。", "Git 不可用", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        var token = activeGitHubToken!;
        var gitRoot = currentGitRepo.GitRoot;
        var origBranch = currentGitRepo.CurrentBranch;
        var ghUser = settings.GitHub.Username;
        var ghEmail = settings.GitHub.Email;
        var switchBack = ChkSwitchBackBranch.IsChecked == true;

        var commitMsg = PrCommitMsgBox.Text.Trim();
        var prTitleAction = PrTitleActionBox.Text.Trim();
        var prTitleMap = PrTitleMapBox.Text.Trim();
        var prTitle = ComposePrTitle(prTitleAction, prTitleMap);
        var prBody = PrBodyBox.Text;
        var selectedFiles = gitChanges.Where(f => f.IsSelected).Select(f => f.RelativePath).ToList();

        // ---------------- Mode A: Continue editing an existing PR ----------------
        if (activeEditingPr is { } editPr)
        {
            var titleChanged = !string.Equals(prTitle, editPr.Title, StringComparison.Ordinal);
            var bodyChanged = !string.Equals(
                prBody.Replace("\r\n", "\n"),
                (editPr.Body ?? string.Empty).Replace("\r\n", "\n"),
                StringComparison.Ordinal);

            if (string.IsNullOrWhiteSpace(prTitleAction))
            {
                ThemedDialog.Show(this, "请填写 PR 标题（操作类型）。", "信息不完整", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (selectedFiles.Count == 0)
            {
                if (!titleChanged && !bodyChanged)
                {
                    ThemedDialog.Show(this, "没有勾选任何待提交的变更文件，且 PR 标题与说明均未修改。\n请先在配置标签页修改内容并刷新状态。", "无可提交更改", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                SetBusy(true, $"正在更新 PR #{editPr.Number} 标题与说明...");
                MainProgress.IsIndeterminate = true;
                try
                {
                    var updatedPr = await GitHubService.UpdatePullRequestAsync(
                        token, editPr.BaseOwner, editPr.BaseRepo, editPr.Number, prTitle, prBody);

                    editPr.Title = prTitle;
                    editPr.Body = prBody;
                    lastPrUrl = !string.IsNullOrWhiteSpace(updatedPr.HtmlUrl) ? updatedPr.HtmlUrl : editPr.HtmlUrl;
                    PrResultTitleText.Text = $"√ 已更新 PR #{editPr.Number} 的标题与说明";
                    PrResultUrlText.Text = lastPrUrl;
                    PrResultBanner.Visibility = Visibility.Visible;

                    AppendLog($"√ 已更新 PR #{editPr.Number} 标题/说明: {lastPrUrl}");
                    SetStatus($"PR #{editPr.Number} 已更新", StatusKind.Success);
                    await RefreshMyPrsAsync(silent: true, force: true);
                }
                catch (Exception ex)
                {
                    AppendLog($"× 更新 PR #{editPr.Number} 失败: {ex.Message}");
                    SetStatus("更新 PR 失败", StatusKind.Error);
                    ThemedDialog.Show(this, ex.Message, $"更新 PR #{editPr.Number} 失败", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally
                {
                    MainProgress.IsIndeterminate = false;
                    SetBusy(false);
                }

                return;
            }

            if (string.IsNullOrWhiteSpace(commitMsg))
            {
                ThemedDialog.Show(this, "请填写本次追加提交的 Commit 信息。", "信息不完整", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            settings.GitHub.SwitchBackAfterPush = switchBack;
            settings.Save();

            var opCt = BeginActiveOperation();
            SetBusy(true, $"正在提交新 Commit 并更新 PR #{editPr.Number}...");
            MainProgress.IsIndeterminate = true;
            try
            {
                AppendLog($"--- 开始向 PR #{editPr.Number} 追加 Commit ({editPr.HeadOwner}/{editPr.HeadRepo}:{editPr.HeadBranch}) ---");

                var commitHash = await GitService.CommitAndPushToExistingPrBranchAsync(
                    gitRoot,
                    editPr.HeadBranch,
                    editPr.BaseBranch,
                    selectedFiles,
                    commitMsg,
                    editPr.HeadOwner,
                    editPr.HeadRepo,
                    token,
                    ghUser,
                    ghEmail,
                    switchBack,
                    msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                    opCt);

                ClearPendingAutoSaves();

                if (titleChanged || bodyChanged)
                {
                    AppendLog($"正在同步更新 PR #{editPr.Number} 的标题与说明 ...");
                    await GitHubService.UpdatePullRequestAsync(
                        token, editPr.BaseOwner, editPr.BaseRepo, editPr.Number, prTitle, prBody, opCt);
                    editPr.Title = prTitle;
                    editPr.Body = prBody;
                }

                lastPrUrl = editPr.HtmlUrl;
                PrResultTitleText.Text = $"√ 已追加 Commit ({commitHash}) 并更新 PR #{editPr.Number}";
                PrResultUrlText.Text = editPr.HtmlUrl;
                PrResultBanner.Visibility = Visibility.Visible;

                AppendLog($"√ 新 Commit ({commitHash}) 已推送至 PR #{editPr.Number}: {editPr.HtmlUrl}");
                SetStatus($"PR #{editPr.Number} 已更新 ({commitHash})", StatusKind.Success);

                SyncExistingRepoConfigsIfNeeded(force: true);
                await RefreshGitStatusAsync(silent: true);

                // If still in edit mode (e.g. switchBack is unchecked), refresh default commit message for next commit
                if (activeEditingPr is not null)
                {
                    var curMap = MapNameBox?.Text?.Trim();
                    PrCommitMsgBox.Text = !string.IsNullOrWhiteSpace(curMap)
                        ? $"update {curMap} {DateTime.Now:yyyy-MM-dd HH:mm}"
                        : $"update pr #{editPr.Number} {DateTime.Now:yyyy-MM-dd HH:mm}";
                }

                await RefreshMyPrsAsync(silent: true, force: true);
            }
            catch (OperationCanceledException)
            {
                AppendLog($"! 已取消更新 PR #{editPr.Number}。");
                SetStatus("已取消", StatusKind.Warning);
            }
            catch (Exception ex)
            {
                AppendLog($"× 更新 PR #{editPr.Number} 失败: {ex.Message}");
                SetStatus("更新 PR 失败", StatusKind.Error);
                ThemedDialog.Show(this, ex.Message, $"更新 PR #{editPr.Number} 失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                EndActiveOperation();
                MainProgress.IsIndeterminate = false;
                SetBusy(false);
            }

            return;
        }

        // ---------------- Mode B: Create a brand-new PR ----------------
        if (!TryParseOwnerRepo(GhHeadRepoBox.Text, out var headOwner, out var headRepo))
        {
            ThemedDialog.Show(this, "「推送到 (Fork)」格式不正确，应为 owner/repo（例如 yourname/cs2）。", "仓库格式错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!TryParseOwnerRepo(GhBaseRepoBox.Text, out var baseOwner, out var baseRepo))
        {
            ThemedDialog.Show(this, "「源仓库 (PR目标)」格式不正确，应为 owner/repo（例如 fyscs/cs2）。", "仓库格式错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var baseBranch = string.IsNullOrWhiteSpace(GhBaseBranchBox.Text) ? "master" : GhBaseBranchBox.Text.Trim();
        var targetBranch = PrBranchBox.Text.Trim();

        if (selectedFiles.Count == 0)
        {
            ThemedDialog.Show(this, "没有勾选任何待提交的变更文件。请先写入配置并点击「刷新状态」。", "无变更文件", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (string.IsNullOrWhiteSpace(targetBranch) || string.IsNullOrWhiteSpace(commitMsg) || string.IsNullOrWhiteSpace(prTitleAction))
        {
            ThemedDialog.Show(this, "请填写推送分支名、Commit 信息和 PR 标题（操作类型）。", "信息不完整", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Persist user's GitHub PR preferences
        settings.GitHub.HeadOwner = headOwner;
        settings.GitHub.HeadRepo = headRepo;
        settings.GitHub.BaseOwner = baseOwner;
        settings.GitHub.BaseRepo = baseRepo;
        settings.GitHub.BaseBranch = baseBranch;
        settings.GitHub.AutoCreateBranch = ChkAutoCreateBranch.IsChecked == true;
        settings.GitHub.SwitchBackAfterPush = switchBack;
        settings.Save();

        var autoBranch = ChkAutoCreateBranch.IsChecked == true;

        var createOpCt = BeginActiveOperation();
        SetBusy(true, "正在提交并推送 PR...");
        MainProgress.IsIndeterminate = true;
        try
        {
            AppendLog($"--- 开始提交并推送 PR: {headOwner}/{headRepo} -> {baseOwner}/{baseRepo}:{baseBranch} ---");

            var (branchUsed, commitHash) = await GitService.CommitAndPushAsync(
                gitRoot,
                origBranch,
                baseBranch,
                targetBranch,
                autoBranch,
                selectedFiles,
                commitMsg,
                headOwner,
                headRepo,
                token,
                ghUser,
                ghEmail,
                switchBack,
                msg => Dispatcher.InvokeAsync(() => AppendLog(msg)),
                createOpCt);

            // Prevent any stale pending auto-save from rewriting committed edits back onto the clean base branch
            ClearPendingAutoSaves();

            AppendLog($"正在向 {baseOwner}/{baseRepo} 创建 Pull Request ...");
            var pr = await GitHubService.CreateOrFindPullRequestAsync(
                token,
                baseOwner,
                baseRepo,
                baseBranch,
                headOwner,
                branchUsed,
                prTitle,
                prBody,
                createOpCt);

            lastPrUrl = pr.HtmlUrl;
            PrResultTitleText.Text = pr.AlreadyExisted
                ? $"√ 已更新现有 PR #{pr.Number}（{commitHash}）"
                : $"√ 已创建 PR #{pr.Number}（{commitHash}）";
            PrResultUrlText.Text = pr.HtmlUrl;
            PrResultBanner.Visibility = Visibility.Visible;

            AppendLog(pr.AlreadyExisted
                ? $"√ 推送已追加到现有 PR #{pr.Number}: {pr.HtmlUrl}"
                : $"√ Pull Request #{pr.Number} 创建成功: {pr.HtmlUrl}");
            SetStatus($"PR #{pr.Number} 已推送", StatusKind.Success);

            SyncExistingRepoConfigsIfNeeded(force: true);
            await RefreshGitStatusAsync(silent: true);
            await RefreshMyPrsAsync(silent: true, force: true);
        }
        catch (OperationCanceledException)
        {
            AppendLog("! 已取消提交/推送 PR。");
            SetStatus("已取消", StatusKind.Warning);
        }
        catch (Exception ex)
        {
            AppendLog($"× 提交/推送 PR 失败: {ex.Message}");
            SetStatus("推送 PR 失败", StatusKind.Error);
            ThemedDialog.Show(this, ex.Message, "提交并推送 PR 失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndActiveOperation();
            MainProgress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    private void OpenLastPr_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(lastPrUrl))
        {
            OpenExternalUrl(lastPrUrl, "github.com");
        }
    }

    private void OpenExternalUrl(string? url, params string[] allowedHosts)
    {
        if (!PathSafety.IsSafeHttpsUrl(url, allowedHosts))
        {
            AppendLog($"! 已拦截不安全的外部链接: {url}");
            ThemedDialog.Show(this, "该链接未通过安全校验（仅允许官方 HTTPS 链接），已阻止打开。", "安全提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Process.Start(new ProcessStartInfo(url!.Trim()) { UseShellExecute = true });
    }

    private CancellationToken BeginActiveOperation()
    {
        activeCts?.Cancel();
        activeCts?.Dispose();
        activeCts = new CancellationTokenSource();
        return activeCts.Token;
    }

    private void EndActiveOperation()
    {
        activeCts?.Dispose();
        activeCts = null;
    }

    private void CopyLastPr_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(lastPrUrl))
        {
            Clipboard.SetText(lastPrUrl);
            SetStatus("PR 链接已复制", StatusKind.Success);
        }
    }

    private static bool TryParseOwnerRepo(string? text, out string owner, out string repo)
    {
        owner = string.Empty;
        repo = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.Contains("github.com", StringComparison.OrdinalIgnoreCase))
        {
            var (o, r) = GitService.ParseGitHubRemote(trimmed);
            if (!string.IsNullOrWhiteSpace(o) && !string.IsNullOrWhiteSpace(r))
            {
                owner = o;
                repo = r;
                return true;
            }
        }

        var parts = trimmed.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2)
        {
            owner = parts[0].Trim();
            repo = parts[1].Trim().EndsWith(".git", StringComparison.OrdinalIgnoreCase)
                ? parts[1].Trim()[..^4]
                : parts[1].Trim();
            return owner.Length > 0 && repo.Length > 0;
        }

        return false;
    }

    // ------------------------------------------------------------------ Helpers

    private enum StatusKind { Ready, Working, Success, Warning, Error }

    private void SetBusy(bool busy, string? statusText = null)
    {
        isBusy = busy;
        BtnRunAll.IsEnabled = !busy;
        BtnTranslateOnly.IsEnabled = !busy;
        BtnWriteOnly.IsEnabled = !busy;
        BtnTabTranslate.IsEnabled = !busy;
        BtnRetryFailed.IsEnabled = !busy;
        BtnForceRetranslate.IsEnabled = !busy;
        BtnTabWrite.IsEnabled = !busy;
        BtnGhLogin.IsEnabled = !busy;
        BtnSwitchToBaseBranch.IsEnabled = !busy;
        BtnSyncUpstream.IsEnabled = !busy;
        BtnDiscardChanges.IsEnabled = !busy;
        BtnCreatePr.IsEnabled = !busy;
        BtnTestProxy.IsEnabled = !busy;
        BtnInstallGitWinget.IsEnabled = !busy;
        BtnDownloadGitInstaller.IsEnabled = !busy;
        BtnForkAndClone.IsEnabled = !busy;
        BtnCancel.IsEnabled = busy;

        if (statusText is not null)
        {
            SetStatus(statusText, busy ? StatusKind.Working : StatusKind.Ready);
        }
    }

    private void SetStatus(string text, StatusKind kind)
    {
        StatusBadgeText.Text = text;
        var key = kind switch
        {
            StatusKind.Working => "AccentPrimary",
            StatusKind.Success => "AccentSuccess",
            StatusKind.Warning => "AccentWarning",
            StatusKind.Error => "AccentDanger",
            _ => "AccentSuccess",
        };
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, key);
    }

    private WriteSelection GetWriteSelection() => new()
    {
        WriteCfg = ChkCfg.IsChecked == true,
        WriteRewards = ChkRewards.IsChecked == true,
        WriteTranslations = ChkTranslations.IsChecked == true,
        WriteBosses = ChkBosses.IsChecked == true,
        WriteMapsJson = ChkMaps.IsChecked == true,
        WriteMappersJson = ChkMappers.IsChecked == true,
    };

    private long[] ParseAuthorsOrEmpty()
    {
        var text = AuthorBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        return TextHelper.ParseAuthors(text) ?? [];
    }

    private static void SelectComboValue(ComboBox combo, string value)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }

        combo.SelectedIndex = 0;
    }

    private static string GetComboValue(ComboBox combo, string fallback)
        => (combo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? fallback;

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int ParseInt(string text, int fallback)
        => int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) ? val : fallback;

    private static double ParseDouble(string text, double fallback)
        => double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ? val : fallback;
}
