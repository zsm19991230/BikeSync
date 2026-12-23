using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using BikeSync.App.Services;
using BikeSync.App.Views;
using BikeSync.Core.Models;
using BikeSync.Core.Services;
using BikeSync.Core.Updates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace BikeSync.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IPageAware
{
    private readonly AppSession _session;
    private readonly AppPaths _paths;
    private readonly NotificationService _notifications;
    private readonly UpdateService _updates;
    private readonly ThemeService _themeService;
    private readonly RidingHudService _hud;
    private UpdateInfo? _availableUpdate;
    private string _selectedThemeId = "ember";
    private bool _suppressThemeApply;

    public SettingsViewModel(
        AppSession session,
        AppPaths paths,
        NotificationService notifications,
        UpdateService updates,
        ThemeService themeService,
        RidingHudService hud)
    {
        _session = session;
        _paths = paths;
        _notifications = notifications;
        _updates = updates;
        _themeService = themeService;
        _hud = hud;
        _hud.StateChanged += (_, _) => OnHudStateChanged();

        Themes = new ObservableCollection<ThemeOptionViewModel>(
            themeService.Available.Select(palette => new ThemeOptionViewModel
            {
                Id = palette.Id,
                Name = palette.Name,
                Description = palette.Description,
                AccentHex = palette.AccentHex,
                BackgroundHex = palette.BackgroundHex,
                IsSelected = palette.Id == themeService.CurrentId,
            }));

        LoadFromSettings();
    }

    public ObservableCollection<ThemeOptionViewModel> Themes { get; }
    public ObservableCollection<HudTargetWindow> HudTargets { get; } = new();
    public ObservableCollection<HudRegionItem> HudRegions { get; } = new();

    [ObservableProperty]
    private ThemeOptionViewModel? _selectedTheme;

    [ObservableProperty]
    private HudTargetWindow? _selectedHudTarget;

    [ObservableProperty]
    private string _hudStatus = string.Empty;

    [ObservableProperty]
    private string _stravaClientId = string.Empty;

    [ObservableProperty]
    private string _stravaClientSecret = string.Empty;

    [ObservableProperty]
    private string _downloadDirectory = string.Empty;

    [ObservableProperty]
    private bool _saveActivityCopies = true;

    [ObservableProperty]
    private bool _isSaving;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isCheckingUpdate;

    [ObservableProperty]
    private bool _isInstallingUpdate;

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    private string _updateStatus = "检查是否有新版本。";

    [ObservableProperty]
    private string _latestVersionText = string.Empty;

    [ObservableProperty]
    private string _updateNotes = string.Empty;

    [ObservableProperty]
    private double _updateProgress;

    [ObservableProperty]
    private string _updateProgressText = string.Empty;

    public string CurrentVersionText => _updates.CurrentVersionText;
    public bool CanInstallUpdate =>
        IsUpdateAvailable && _availableUpdate?.DownloadUri is not null && !IsInstallingUpdate;

    public string CallbackUrl => StravaAppSettings.DefaultRedirectUri;
    public string DataRoot => _paths.RootDirectory;
    public string LogDirectory => _paths.LogDirectory;
    public string AppVersion => "v" + (Assembly.GetExecutingAssembly()
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion.Split('+')[0] ?? "1.0.0");

    public bool IsStravaConfigured =>
        !string.IsNullOrWhiteSpace(StravaClientId) && !string.IsNullOrWhiteSpace(StravaClientSecret);

    public string StravaConfigStatus => IsStravaConfigured ? "已配置" : "未配置";

    public bool HudIsVisible => _hud.IsVisible;
    public string HudStateText => HudIsVisible ? "运行中" : "已关闭";
    public string HudStateColor => HudIsVisible ? "#34D399" : "#66798E";
    public string HudToggleText => HudIsVisible ? "关闭悬浮窗" : "开启悬浮窗";
    public string HudGameActionText => _session.Settings.Current.RidingHud.GameHidden
        ? "恢复游戏窗口"
        : "隐藏游戏";
    public bool HasHudRegion => _session.Settings.Current.RidingHud.HasRegion;
    public string HudRegionText => HasHudRegion
        ? $"{_session.Settings.Current.RidingHud.Regions.Count} 个区域"
        : "未框选";

    partial void OnSelectedHudTargetChanged(HudTargetWindow? value) => UpdateHudStatus();

    partial void OnIsUpdateAvailableChanged(bool value) =>
        OnPropertyChanged(nameof(CanInstallUpdate));

    partial void OnIsInstallingUpdateChanged(bool value) =>
        OnPropertyChanged(nameof(CanInstallUpdate));

    partial void OnStravaClientIdChanged(string value)
    {
        OnPropertyChanged(nameof(IsStravaConfigured));
        OnPropertyChanged(nameof(StravaConfigStatus));
    }

    partial void OnStravaClientSecretChanged(string value)
    {
        OnPropertyChanged(nameof(IsStravaConfigured));
        OnPropertyChanged(nameof(StravaConfigStatus));
    }

    partial void OnSelectedThemeChanged(ThemeOptionViewModel? value)
    {
        if (value is null)
        {
            return;
        }

        foreach (var theme in Themes)
        {
            theme.IsSelected = theme.Id == value.Id;
        }

        if (_suppressThemeApply)
        {
            return;
        }

        _selectedThemeId = value.Id;
        _themeService.Apply(value.Id);
        _ = PersistThemeAsync(value);
    }

    public Task OnNavigatedToAsync()
    {
        LoadFromSettings();
        return Task.CompletedTask;
    }

    private void LoadFromSettings()
    {
        var settings = _session.Settings.Current;
        StravaClientId = settings.Strava.ClientId;
        StravaClientSecret = settings.Strava.ClientSecret;
        DownloadDirectory = settings.DownloadDirectory;
        SaveActivityCopies = settings.SaveActivityCopies;

        _selectedThemeId = ThemeService.Normalize(settings.Theme);
        _suppressThemeApply = true;
        SelectedTheme = Themes.FirstOrDefault(theme => theme.Id == _selectedThemeId);
        foreach (var theme in Themes)
        {
            theme.IsSelected = theme.Id == _selectedThemeId;
        }

        _suppressThemeApply = false;
        StatusText = string.Empty;
        RefreshHudRegionList();
        RefreshHudTargets();
        UpdateHudStatus();
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsSaving)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(DownloadDirectory))
        {
            StatusText = "请选择活动文件保存目录。";
            return;
        }

        IsSaving = true;
        StatusText = "正在保存…";
        try
        {
            Directory.CreateDirectory(DownloadDirectory);
            var settings = new AppSettings
            {
                DownloadDirectory = DownloadDirectory.Trim(),
                SaveActivityCopies = SaveActivityCopies,
                Theme = _selectedThemeId,
                IntervalsCalendarUrl = _session.Settings.Current.IntervalsCalendarUrl,
                Strava = new StravaAppSettings
                {
                    ClientId = StravaClientId.Trim(),
                    ClientSecret = StravaClientSecret,
                    RedirectUri = StravaAppSettings.DefaultRedirectUri,
                },
                RidingHud = _session.Settings.Current.RidingHud,
            };

            await _session.Settings.SaveAsync(settings);
            StatusText = "设置已保存。";
            _notifications.Success("设置已保存，敏感信息已使用 Windows DPAPI 加密。");
        }
        catch (Exception ex)
        {
            StatusText = "保存失败：" + ex.Message;
            _notifications.Error("保存设置失败：" + ex.Message);
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void RefreshHudTargets()
    {
        var previous = SelectedHudTarget?.ProcessName
            ?? _session.Settings.Current.RidingHud.TargetProcess;
        var windows = _hud.GetCandidateWindows();

        HudTargets.Clear();
        foreach (var window in windows)
        {
            HudTargets.Add(window);
        }

        SelectedHudTarget = HudTargets.FirstOrDefault(w =>
                string.Equals(w.ProcessName, previous, StringComparison.OrdinalIgnoreCase))
            ?? HudTargets.FirstOrDefault(w =>
                w.ProcessName.Contains("whoosh", StringComparison.OrdinalIgnoreCase))
            ?? HudTargets.FirstOrDefault();

        UpdateHudStatus();
    }

    [RelayCommand]
    private async Task PickHudRegionAsync()
    {
        if (SelectedHudTarget is null)
        {
            _notifications.Warning("请先选择要显示的程序窗口。");
            return;
        }

        var target = _hud.FindTarget(SelectedHudTarget.ProcessName);
        if (target is null)
        {
            _notifications.Warning("目标窗口已经关闭，请刷新窗口列表。");
            RefreshHudTargets();
            return;
        }

        // The overlay must be placed over the game, so bring a parked window back first.
        if (_session.Settings.Current.RidingHud.GameHidden)
        {
            _hud.RestoreTarget();
        }

        // Minimize our own window so it does not overlap the game underneath the
        // translucent selection overlay, then bring the target to the front.
        var main = Application.Current?.MainWindow;
        var previousState = main?.WindowState ?? WindowState.Normal;
        RegionSelectionWindow? picker = null;
        var accepted = false;
        try
        {
            // Minimize our window first; minimizing the foreground window makes
            // Windows reactivate the previously used app, so switch to the game
            // afterwards (BringTargetToFront uses AttachThreadInput to bypass the
            // foreground lock).
            if (main is not null && main.WindowState != WindowState.Minimized)
            {
                main.WindowState = WindowState.Minimized;
            }

            _hud.BringTargetToFront(target.Handle);

            picker = new RegionSelectionWindow(target.Handle);
            accepted = picker.ShowDialog() == true;
        }
        finally
        {
            if (main is not null && previousState != WindowState.Minimized)
            {
                main.WindowState = previousState;
                main.Activate();
            }
        }

        if (!accepted || picker?.SelectedRegion is not { } region)
        {
            return;
        }

        var settings = _session.Settings.Current.RidingHud;
        settings.Normalize();
        settings.TargetProcess = target.ProcessName;
        settings.Enabled = true;

        var windowWidth = Math.Clamp(region.Width, 220, 640);
        settings.Regions.Add(new RidingHudRegionSettings
        {
            SourceX = region.X,
            SourceY = region.Y,
            SourceWidth = region.Width,
            SourceHeight = region.Height,
            WindowWidth = windowWidth,
            WindowHeight = Math.Max(
                80,
                (int)Math.Round(windowWidth * region.Height / (double)region.Width)),
        });

        await PersistRidingHudAsync();
        RefreshHudRegionList();

        _hud.ResetAutoAttach();
        if (!_hud.Show(target, settings))
        {
            _notifications.Error(_hud.LastError ?? "无法创建悬浮窗。");
            NotifyHudChanged();
            return;
        }

        NotifyHudChanged();
        _notifications.Success(
            $"已添加第 {settings.Regions.Count} 个镜像区域。拖动边缘可缩放，右键可关闭。");
    }

    [RelayCommand]
    private async Task RemoveHudRegionAsync(HudRegionItem? item)
    {
        if (item is null)
        {
            return;
        }

        var settings = _session.Settings.Current.RidingHud;
        if (!settings.Regions.Remove(item.Settings))
        {
            return;
        }

        await PersistRidingHudAsync();

        if (settings.Regions.Count == 0)
        {
            settings.Enabled = false;
            await PersistRidingHudAsync();
            _hud.Hide();
        }
        else if (_hud.IsVisible)
        {
            var target = _hud.FindTarget(settings.TargetProcess);
            if (target is null)
            {
                _hud.Hide();
            }
            else
            {
                _hud.Show(target, settings);
            }
        }

        RefreshHudRegionList();
        NotifyHudChanged();
    }

    [RelayCommand]
    private void ToggleGameVisibility()
    {
        var settings = _session.Settings.Current.RidingHud;
        if (settings.GameHidden)
        {
            if (!_hud.RestoreTarget())
            {
                _notifications.Warning("没有找到正在运行的 MyWhoosh 窗口。");
                return;
            }

            _notifications.Success("已恢复 MyWhoosh 窗口。");
        }
        else
        {
            if (!_hud.HideTarget())
            {
                _notifications.Warning("没有找到正在运行的 MyWhoosh 窗口。");
                return;
            }

            _notifications.Success(
                "已隐藏 MyWhoosh，悬浮窗继续实时刷新；点「恢复游戏窗口」可回到游戏。");
        }

        NotifyHudChanged();
    }

    [RelayCommand]
    private async Task ToggleHudAsync()
    {
        if (_hud.IsVisible)
        {
            _hud.Hide();
            NotifyHudChanged();
            return;
        }

        if (SelectedHudTarget is null)
        {
            _notifications.Warning("请先选择要显示的程序窗口。");
            return;
        }

        var settings = _session.Settings.Current.RidingHud;
        if (!settings.HasRegion)
        {
            _notifications.Warning("请先点「框选数据区域」，在 MyWhoosh 上拖出要显示的部分。");
            return;
        }

        var target = _hud.FindTarget(SelectedHudTarget.ProcessName);
        if (target is null)
        {
            _notifications.Warning("目标窗口已经关闭，请刷新窗口列表。");
            RefreshHudTargets();
            return;
        }

        settings.TargetProcess = target.ProcessName;
        settings.Enabled = true;
        await PersistRidingHudAsync();
        _hud.ResetAutoAttach();

        if (!_hud.Show(target, settings))
        {
            _notifications.Error(_hud.LastError ?? "无法创建悬浮窗。");
        }

        RefreshHudRegionList();
        NotifyHudChanged();
    }

    private void OnHudStateChanged()
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(OnHudStateChanged);
            return;
        }

        NotifyHudChanged();
    }

    private void NotifyHudChanged()
    {
        OnPropertyChanged(nameof(HudIsVisible));
        OnPropertyChanged(nameof(HudStateText));
        OnPropertyChanged(nameof(HudStateColor));
        OnPropertyChanged(nameof(HudToggleText));
        OnPropertyChanged(nameof(HudGameActionText));
        OnPropertyChanged(nameof(HasHudRegion));
        OnPropertyChanged(nameof(HudRegionText));
        UpdateHudStatus();
    }

    private void UpdateHudStatus()
    {
        var settings = _session.Settings.Current.RidingHud;
        var count = settings.Regions.Count;
        if (_hud.IsVisible)
        {
            HudStatus = $"悬浮窗运行中 · {count} 个区域";
        }
        else if (SelectedHudTarget is null)
        {
            HudStatus = "未检测到可用窗口，请先启动 MyWhoosh 后点击刷新。";
        }
        else if (!settings.HasRegion)
        {
            HudStatus = "已选择窗口，尚未框选数据区域。每次框选会新增一个镜像窗口。";
        }
        else if (!string.IsNullOrWhiteSpace(_hud.LastError))
        {
            HudStatus = _hud.LastError!;
        }
        else
        {
            HudStatus = $"已就绪 · {count} 个区域";
        }
    }

    private void RefreshHudRegionList()
    {
        var settings = _session.Settings.Current.RidingHud;
        settings.Normalize();
        HudRegions.Clear();
        for (var index = 0; index < settings.Regions.Count; index++)
        {
            HudRegions.Add(new HudRegionItem(index + 1, settings.Regions[index]));
        }
    }

    private async Task PersistRidingHudAsync()
    {
        try
        {
            await _session.Settings.SaveAsync(_session.Settings.Current);
        }
        catch (Exception ex)
        {
            _notifications.Error("保存悬浮窗设置失败：" + ex.Message);
        }
    }

    private async Task PersistThemeAsync(ThemeOptionViewModel theme)    {
        try
        {
            var current = _session.Settings.Current;
            var settings = new AppSettings
            {
                DownloadDirectory = current.DownloadDirectory,
                SaveActivityCopies = current.SaveActivityCopies,
                Theme = theme.Id,
                IntervalsCalendarUrl = current.IntervalsCalendarUrl,
                Strava = current.Strava,
                RidingHud = current.RidingHud,
            };

            await _session.Settings.SaveAsync(settings);
            StatusText = $"已切换为「{theme.Name}」主题。";
        }
        catch (Exception ex)
        {
            _notifications.Error("保存主题设置失败：" + ex.Message);
        }
    }

    [RelayCommand]
    private void BrowseDownloadDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择活动文件保存目录",
            InitialDirectory = Directory.Exists(DownloadDirectory)
                ? DownloadDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Multiselect = false,
        };

        if (dialog.ShowDialog() == true)
        {
            DownloadDirectory = dialog.FolderName;
        }
    }

    [RelayCommand]
    private void OpenDownloadDirectory()
    {
        var directory = string.IsNullOrWhiteSpace(DownloadDirectory)
            ? _paths.DefaultDownloadDirectory
            : DownloadDirectory;
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex)
        {
            _notifications.Error("无法创建导出目录：" + ex.Message);
            return;
        }

        TryOpen(directory);
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (IsCheckingUpdate)
        {
            return;
        }

        IsCheckingUpdate = true;
        UpdateStatus = "正在检查更新…";
        UpdateProgress = 0;
        UpdateProgressText = string.Empty;
        try
        {
            var update = await _updates.CheckAsync(CancellationToken.None);
            if (update is null)
            {
                _availableUpdate = null;
                IsUpdateAvailable = false;
                LatestVersionText = string.Empty;
                UpdateNotes = string.Empty;
                UpdateStatus = $"当前已是最新版本 {_updates.CurrentVersionText}。";
                return;
            }

            _availableUpdate = update;
            IsUpdateAvailable = true;
            LatestVersionText = $"{update.Tag} · {update.Source}";
            UpdateNotes = TrimNotes(update.Notes);
            UpdateStatus = update.DownloadUri is null
                ? "发现新版本，请打开发布页手动下载。"
                : "发现新版本，可以直接下载并安装。";
        }
        catch (Exception ex)
        {
            UpdateStatus = "检查更新失败：" + ex.Message;
            _notifications.Error("检查更新失败：" + ex.Message);
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (_availableUpdate is null || IsInstallingUpdate)
        {
            return;
        }

        if (_availableUpdate.DownloadUri is null)
        {
            OpenReleasePage();
            return;
        }

        IsInstallingUpdate = true;
        UpdateStatus = "正在下载更新…";
        UpdateProgress = 0;
        var progress = new Progress<double>(value =>
        {
            UpdateProgress = value;
            UpdateProgressText = $"{value:0}%";
        });
        try
        {
            var prepared = await _updates.PrepareAsync(
                _availableUpdate,
                progress,
                CancellationToken.None);
            UpdateStatus = "下载完成，正在重启并应用更新…";
            _updates.LaunchInstaller(prepared);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateStatus = "更新安装失败：" + ex.Message;
            _notifications.Error("更新安装失败：" + ex.Message);
        }
        finally
        {
            IsInstallingUpdate = false;
        }
    }

    [RelayCommand]
    private void OpenReleasePage()
    {
        var url = _availableUpdate?.ReleaseUri.ToString() ?? UpdateService.GiteeReleases.ToString();
        TryOpen(url);
    }

    [RelayCommand]
    private void OpenDataDirectory() => TryOpen(_paths.RootDirectory);

    [RelayCommand]
    private void OpenLogDirectory() => TryOpen(_paths.LogDirectory);

    [RelayCommand]
    private void OpenStravaApi() =>
        TryOpen("https://www.strava.com/settings/api");

    [RelayCommand]
    private void OpenIntervalsSettings() =>
        TryOpen("https://intervals.icu/settings");

    [RelayCommand]
    private void OpenRideWithGpsApi() =>
        TryOpen("https://ridewithgps.com/api/api_clients");

    [RelayCommand]
    private void CopyCallbackUrl()
    {
        try
        {
            Clipboard.SetText(CallbackUrl);
            _notifications.Success("回调地址已复制。");
        }
        catch
        {
            _notifications.Error("无法写入剪贴板。");
        }
    }

    private static string TrimNotes(string notes)
    {
        var value = notes.Trim();
        return value.Length <= 1200 ? value : value[..1200] + "…";
    }

    private void TryOpen(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"")
                {
                    UseShellExecute = true,
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
        }
        catch
        {
            _notifications.Error("无法打开目标位置。");
        }
    }
}

public sealed class HudRegionItem
{
    public HudRegionItem(int index, RidingHudRegionSettings settings)
    {
        Index = index;
        Settings = settings;
    }

    public int Index { get; }
    public RidingHudRegionSettings Settings { get; }

    public string Label => $"区域 {Index} · {Settings.SourceWidth} × {Settings.SourceHeight}";
}
