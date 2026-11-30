using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using BikeSync.Core.Models;
using BikeSync.Core.Services;
using Microsoft.Extensions.Logging;

namespace BikeSync.App.Services;

public sealed record HudTargetWindow(IntPtr Handle, string ProcessName, string Title)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Title)
        ? ProcessName
        : $"{Title} — {ProcessName}";
}

public readonly record struct HudRegion(int X, int Y, int Width, int Height);/// <summary>
/// Keeps a small always-on-top window that mirrors a crop of another window
/// (for example the MyWhoosh data panel) using DWM thumbnails, so the data stays
/// visible while a fullscreen video app covers the original window.
/// </summary>
public sealed class RidingHudService : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private readonly AppSettingsService _settings;
    private readonly ILogger<RidingHudService> _logger;
    private readonly DispatcherTimer _maintainTimer;
    private readonly List<HudWindowEntry> _windows = new();
    private DateTimeOffset _nextAutoAttempt = DateTimeOffset.MinValue;

    public RidingHudService(AppSettingsService settings, ILogger<RidingHudService> logger)
    {
        _settings = settings;
        _logger = logger;
        _maintainTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(3),
        };
        _maintainTimer.Tick += OnMaintainTick;
        _maintainTimer.Start();
    }

    public event EventHandler? StateChanged;

    public bool IsVisible => _windows.Count > 0;
    public string? LastError { get; private set; }

    private sealed record HudWindowEntry(
        RidingHudRegionSettings Settings,
        RidingHudWindow Window);

    /// <summary>Visible top-level windows the user can mirror.</summary>
    public IReadOnlyList<HudTargetWindow> GetCandidateWindows()
    {
        var candidates = new List<HudTargetWindow>();
        var self = Environment.ProcessId;

        HudNative.EnumWindows((hwnd, _) =>
        {
            if (!HudNative.IsWindowVisible(hwnd))
            {
                return true;
            }

            if (HudNative.GetWindowTextLengthW(hwnd) == 0)
            {
                return true;
            }

            HudNative.GetWindowThreadProcessId(hwnd, out var processId);
            if (processId == 0 || processId == (uint)self)
            {
                return true;
            }

            if (HudNative.IsCloaked(hwnd) || !HudNative.GetWindowRect(hwnd, out var rect))
            {
                return true;
            }

            if (rect.Right - rect.Left < 200 || rect.Bottom - rect.Top < 150)
            {
                return true;
            }

            string title;
            string processName;
            try
            {
                title = HudNative.GetWindowTitle(hwnd);
                using var process = Process.GetProcessById((int)processId);
                processName = process.ProcessName;
            }
            catch
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            candidates.Add(new HudTargetWindow(hwnd, processName, title));
            return true;
        }, IntPtr.Zero);

        // One entry per process, keeping its largest window (usually the main one).
        return candidates
            .GroupBy(c => c.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(c =>
                {
                    HudNative.GetWindowRect(c.Handle, out var rect);
                    return (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
                })
                .First())
            .OrderBy(c => c.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public HudTargetWindow? FindTarget(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return null;
        }

        var wanted = processName.Trim();
        return GetCandidateWindows()
            .FirstOrDefault(c => string.Equals(c.ProcessName, wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Creates or recreates one floating window per configured region.</summary>
    public bool Show(HudTargetWindow target, RidingHudSettings settings)
    {
        SnapshotBounds();
        DetachWindows();
        LastError = null;
        settings.Normalize();

        if (settings.Regions.Count == 0)
        {
            LastError = "请先框选要显示的数据区域。";
            StateChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }

        try
        {
            var reference = ResolveReferenceRect(target.Handle, settings);
            for (var index = 0; index < settings.Regions.Count; index++)
            {
                var regionSettings = settings.Regions[index];
                var region = ResolveRegion(target.Handle, regionSettings);
                var width = Math.Clamp(
                    regionSettings.WindowWidth > 0 ? regionSettings.WindowWidth : 420,
                    160,
                    1600);
                var height = Math.Max(
                    80,
                    (int)Math.Round(width * region.Height / (double)region.Width));
                var (left, top) = ResolvePosition(
                    reference,
                    width,
                    height,
                    regionSettings,
                    index);

                var window = new RidingHudWindow(target.Handle, region, left, top, width, height)
                {
                    CloseRequested = OnWindowCloseRequested,
                    ToggleHiddenRequested = OnToggleHiddenRequested,
                    IsTargetHiddenProvider = () => IsTargetHidden,
                    BoundsChanged = (l, t, w, h) =>
                        OnWindowBoundsChanged(regionSettings, l, t, w, h),
                };

                if (!window.TryCreate(out var error))
                {
                    LastError = error;
                    window.Dispose();
                    _logger.LogWarning("Could not create the riding HUD: {Error}", error);
                    DetachWindows();
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    return false;
                }

                _windows.Add(new HudWindowEntry(regionSettings, window));
            }

            _nextAutoAttempt = DateTimeOffset.MinValue;
        }
        catch (Exception ex)
        {
            LastError = "创建悬浮窗失败：" + ex.Message;
            _logger.LogWarning(ex, "Could not create the riding HUD.");
            DetachWindows();
            StateChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Hide()
    {
        DetachWindows();

        var settings = _settings.Current.RidingHud;
        if (settings.Enabled)
        {
            settings.Enabled = false;
            _ = SaveSettingsQuietlyAsync();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Restores the HUD after the app starts, when enabled in settings.</summary>
    public void TryRestore()
    {
        SyncHiddenState();

        var settings = _settings.Current.RidingHud;
        if (!settings.Enabled || !settings.HasRegion)
        {
            return;
        }

        if (FindTarget(settings.TargetProcess) is { } target)
        {
            Show(target, settings);
        }
    }

    /// <summary>True while the game window is parked outside the desktop.</summary>
    public bool IsTargetHidden => _settings.Current.RidingHud.GameHidden;

    /// <summary>
    /// Parks the mirrored game window outside the desktop instead of minimizing
    /// it. The engine keeps rendering, so the overlays stay live while the game
    /// no longer covers other applications.
    /// </summary>
    public bool HideTarget()
    {
        var settings = _settings.Current.RidingHud;
        var target = ResolveTarget();
        if (target is null || !HudNative.GetWindowRect(target.Handle, out var rect))
        {
            return false;
        }

        if (HudNative.IsIconic(target.Handle))
        {
            HudNative.ShowWindow(target.Handle, 9); // SW_RESTORE
        }

        settings.GameLeft = rect.Left;
        settings.GameTop = rect.Top;
        settings.GameWidth = Math.Max(1, rect.Right - rect.Left);
        settings.GameHeight = Math.Max(1, rect.Bottom - rect.Top);
        settings.GameHidden = true;
        MoveTargetOffScreen(target.Handle);
        _ = SaveSettingsQuietlyAsync();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Moves the parked game window back to its previous position.</summary>
    public bool RestoreTarget()
    {
        var settings = _settings.Current.RidingHud;
        var target = ResolveTarget();
        if (target is null)
        {
            settings.GameHidden = false;
            return false;
        }

        MoveTargetOnScreen(target.Handle);
        settings.GameHidden = false;
        _ = SaveSettingsQuietlyAsync();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool ToggleTargetVisibility() =>
        IsTargetHidden ? RestoreTarget() : HideTarget();

    private HudTargetWindow? ResolveTarget()
    {
        var settings = _settings.Current.RidingHud;
        return FindTarget(settings.TargetProcess)
            ?? GetCandidateWindows().FirstOrDefault(w =>
                w.ProcessName.Contains("whoosh", StringComparison.OrdinalIgnoreCase));
    }

    private static void MoveTargetOffScreen(IntPtr handle)
    {
        HudNative.SetWindowPos(
            handle,
            IntPtr.Zero,
            -30000,
            0,
            0,
            0,
            HudNative.SwpNoZorder | HudNative.SwpNoActivate | HudNative.SwpNoSize);
    }

    private void MoveTargetOnScreen(IntPtr handle)
    {
        var settings = _settings.Current.RidingHud;
        var width = Math.Max(1, settings.GameWidth > 0 ? settings.GameWidth : 2560);
        var height = Math.Max(1, settings.GameHeight > 0 ? settings.GameHeight : 1440);
        HudNative.SetWindowPos(
            handle,
            IntPtr.Zero,
            settings.GameLeft,
            settings.GameTop,
            width,
            height,
            HudNative.SwpNoZorder | HudNative.SwpNoActivate);
    }

    /// <summary>
    /// Clears a stale "hidden" flag, e.g. after the app was closed while the game
    /// had already been moved back by the user.
    /// </summary>
    private void SyncHiddenState()
    {
        var settings = _settings.Current.RidingHud;
        if (!settings.GameHidden)
        {
            return;
        }

        if (ResolveTarget() is { } target &&
            HudNative.GetWindowRect(target.Handle, out var rect) &&
            IsOnScreen(rect))
        {
            settings.GameHidden = false;
            _ = SaveSettingsQuietlyAsync();
        }
    }

    private static bool IsOnScreen(HudNative.Rect rect)
    {
        var left = (int)SystemParameters.VirtualScreenLeft;
        var top = (int)SystemParameters.VirtualScreenTop;
        var right = left + (int)SystemParameters.VirtualScreenWidth;
        var bottom = top + (int)SystemParameters.VirtualScreenHeight;
        return rect.Right > left && rect.Left < right && rect.Bottom > top && rect.Top < bottom;
    }

    /// <summary>Allows the background timer to retry after the user changed settings.</summary>
    public void ResetAutoAttach()
    {
        _nextAutoAttempt = DateTimeOffset.MinValue;
    }

    /// <summary>Brings the mirrored window to the foreground before region picking.</summary>
    public void BringTargetToFront(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !HudNative.IsWindow(handle))
        {
            return;
        }

        if (HudNative.IsIconic(handle))
        {
            HudNative.ShowWindow(handle, 9); // SW_RESTORE
        }

        // Windows blocks SetForegroundWindow from a non-foreground process, so
        // temporarily attach to the current foreground thread first.
        var foreground = HudNative.GetForegroundWindow();
        var foregroundThread = HudNative.GetWindowThreadProcessId(foreground, out _);
        var currentThread = HudNative.GetCurrentThreadId();
        var attached = foregroundThread != 0 &&
                       foregroundThread != currentThread &&
                       HudNative.AttachThreadInput(currentThread, foregroundThread, true);

        HudNative.BringWindowToTop(handle);
        HudNative.SetForegroundWindow(handle);

        if (attached)
        {
            HudNative.AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    private void OnMaintainTick(object? sender, EventArgs e)
    {
        var settings = _settings.Current.RidingHud;
        if (_windows.Count == 0)
        {
            if (!settings.Enabled || !settings.HasRegion || DateTimeOffset.Now < _nextAutoAttempt)
            {
                return;
            }

            if (FindTarget(settings.TargetProcess) is { } target && !Show(target, settings))
            {
                _nextAutoAttempt = DateTimeOffset.Now + RetryDelay;
            }

            return;
        }

        if (_windows.Any(entry => !HudNative.IsWindow(entry.Window.SourceHandle)))
        {
            DetachWindows();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnWindowCloseRequested()
    {
        Hide();
    }

    private void OnToggleHiddenRequested()
    {
        ToggleTargetVisibility();
    }

    private void OnWindowBoundsChanged(
        RidingHudRegionSettings settings,
        int left,
        int top,
        int width,
        int height)
    {
        settings.WindowLeft = left;
        settings.WindowTop = top;
        settings.WindowWidth = width;
        settings.WindowHeight = height;
        _ = SaveSettingsQuietlyAsync();
    }

    private void SnapshotBounds()
    {
        foreach (var entry in _windows)
        {
            if (entry.Window.TryGetBounds(out var left, out var top, out var width, out var height))
            {
                entry.Settings.WindowLeft = left;
                entry.Settings.WindowTop = top;
                entry.Settings.WindowWidth = width;
                entry.Settings.WindowHeight = height;
            }
        }
    }

    private void DetachWindows()
    {
        var windows = _windows.ToArray();
        _windows.Clear();
        foreach (var entry in windows)
        {
            entry.Window.Dispose();
        }
    }

    private async Task SaveSettingsQuietlyAsync()
    {
        try
        {
            await _settings.SaveAsync(_settings.Current).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not persist the riding HUD settings.");
        }
    }

    private static HudRegion ResolveRegion(IntPtr source, RidingHudRegionSettings settings)
    {
        HudNative.GetClientRect(source, out var client);
        var clientWidth = Math.Max(1, client.Right);
        var clientHeight = Math.Max(1, client.Bottom);

        if (settings.SourceWidth > 0 && settings.SourceHeight > 0)
        {
            var x = Math.Clamp(settings.SourceX, 0, clientWidth - 1);
            var y = Math.Clamp(settings.SourceY, 0, clientHeight - 1);
            var width = Math.Min(settings.SourceWidth, clientWidth - x);
            var height = Math.Min(settings.SourceHeight, clientHeight - y);
            if (width > 0 && height > 0)
            {
                return new HudRegion(x, y, width, height);
            }
        }

        return new HudRegion(0, 0, clientWidth, clientHeight);
    }

    private static (int Left, int Top) ResolvePosition(
        HudNative.Rect reference,
        int width,
        int height,
        RidingHudRegionSettings settings,
        int index)
    {
        if (settings.WindowLeft != int.MinValue && settings.WindowTop != int.MinValue)
        {
            return (settings.WindowLeft, settings.WindowTop);
        }

        var left = Math.Max(reference.Left + 16, reference.Right - width - 24);
        var top = Math.Max(reference.Top + 16, reference.Top + 70 + index * 30);
        return (left, top);
    }

    private static HudNative.Rect ResolveReferenceRect(
        IntPtr source,
        RidingHudSettings settings)
    {
        if (HudNative.GetWindowRect(source, out var rect) && IsOnScreen(rect))
        {
            return rect;
        }

        var width = Math.Max(1, settings.GameWidth > 0 ? settings.GameWidth : 2560);
        var height = Math.Max(1, settings.GameHeight > 0 ? settings.GameHeight : 1440);
        return new HudNative.Rect
        {
            Left = settings.GameLeft,
            Top = settings.GameTop,
            Right = settings.GameLeft + width,
            Bottom = settings.GameTop + height,
        };
    }

    public void Dispose()
    {
        _maintainTimer.Stop();
        _maintainTimer.Tick -= OnMaintainTick;

        // Never leave the game parked outside the desktop when the app exits.
        if (_settings.Current.RidingHud.GameHidden)
        {
            _settings.Current.RidingHud.GameHidden = false;
            if (ResolveTarget() is { } target)
            {
                MoveTargetOnScreen(target.Handle);
            }
        }

        DetachWindows();
    }
}

/// <summary>Native borderless window that hosts a DWM thumbnail.</summary>
internal sealed class RidingHudWindow : IDisposable
{
    private const string ClassName = "BikeSyncRidingHudWindow";
    private const int WmDestroy = 0x0002;
    private const int WmSize = 0x0005;
    private const int WmSizing = 0x0214;
    private const int WmGetMinMaxInfo = 0x0024;
    private const int WmNcCalcSize = 0x0083;
    private const int WmNcHitTest = 0x0084;
    private const int WmNcLButtonDblClk = 0x00A3;
    private const int WmNcRButtonUp = 0x00A5;
    private const int WmExitSizeMove = 0x0232;
    private const int WmClose = 0x0010;
    private const int HtCaption = 2;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int ResizeGrip = 8;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const int SwShowNoActivate = 4;

    private static readonly Dictionary<IntPtr, RidingHudWindow> Instances = new();
    private static HudNative.WndProcDelegate? _wndProc;
    private static bool _classRegistered;

    private IntPtr _hwnd;
    private IntPtr _thumb;
    private HudRegion _region;

    public RidingHudWindow(
        IntPtr source,
        HudRegion region,
        int left,
        int top,
        int width,
        int height)
    {
        SourceHandle = source;
        _region = region;
        Left = left;
        Top = top;
        Width = width;
        Height = height;
    }

    public IntPtr SourceHandle { get; }
    public int Left { get; }
    public int Top { get; }
    public int Width { get; }
    public int Height { get; }

    public Action? CloseRequested { get; init; }
    public Action? ToggleHiddenRequested { get; init; }
    public Func<bool>? IsTargetHiddenProvider { get; init; }
    public Action<int, int, int, int>? BoundsChanged { get; init; }

    public bool TryCreate(out string? error)
    {
        EnsureClassRegistered();

        _hwnd = HudNative.CreateWindowExW(
            HudNative.WsExTopmost | HudNative.WsExToolWindow | HudNative.WsExNoActivate,
            ClassName,
            "骑行数据",
            HudNative.WsPopup | HudNative.WsThickFrame | HudNative.WsClipChildren,
            Left,
            Top,
            Width,
            Height,
            IntPtr.Zero,
            IntPtr.Zero,
            HudNative.GetModuleHandleW(null),
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            error = "无法创建悬浮窗（Win32 错误 " + Marshal.GetLastWin32Error() + "）。";
            return false;
        }

        Instances[_hwnd] = this;
        var hr = HudNative.DwmRegisterThumbnail(_hwnd, SourceHandle, out _thumb);
        if (hr != 0)
        {
            error = "无法捕获该窗口画面（可能正在使用独占全屏）。请把游戏切换为无边框全屏或窗口化后重试。";
            Dispose();
            return false;
        }

        UpdateThumbnail();
        HudNative.SetRoundedCorners(_hwnd);
        HudNative.ShowWindow(_hwnd, SwShowNoActivate);
        HudNative.SetWindowPos(
            _hwnd,
            HwndTopmost,
            0,
            0,
            0,
            0,
            SwpNoMove | SwpNoSize | SwpNoActivate);

        error = null;
        return true;
    }

    public void UpdateRegion(HudRegion region)
    {
        _region = region;
        UpdateThumbnail();
    }

    public void Dispose()
    {
        var hwnd = _hwnd;
        _hwnd = IntPtr.Zero;
        if (_thumb != IntPtr.Zero)
        {
            HudNative.DwmUnregisterThumbnail(_thumb);
            _thumb = IntPtr.Zero;
        }

        if (hwnd != IntPtr.Zero)
        {
            HudNative.DestroyWindow(hwnd);
            Instances.Remove(hwnd);
        }
    }

    private void UpdateThumbnail()
    {
        if (_thumb == IntPtr.Zero || _hwnd == IntPtr.Zero)
        {
            return;
        }

        HudNative.GetClientRect(_hwnd, out var client);
        var props = new HudNative.DwmThumbnailProperties
        {
            Flags = HudNative.DwmTnpRectDestination | HudNative.DwmTnpRectSource |
                    HudNative.DwmTnpOpacity | HudNative.DwmTnpVisible |
                    HudNative.DwmTnpSourceClientAreaOnly,
            Destination = new HudNative.Rect
            {
                Left = 0,
                Top = 0,
                Right = Math.Max(1, client.Right),
                Bottom = Math.Max(1, client.Bottom),
            },
            Source = new HudNative.Rect
            {
                Left = _region.X,
                Top = _region.Y,
                Right = _region.X + _region.Width,
                Bottom = _region.Y + _region.Height,
            },
            Opacity = 255,
            Visible = true,
            SourceClientAreaOnly = true,
        };

        HudNative.DwmUpdateThumbnailProperties(_thumb, ref props);
    }

    private void OnSizing(int edge, IntPtr lParam)
    {
        var aspect = _region.Width / (double)Math.Max(1, _region.Height);
        var rect = Marshal.PtrToStructure<HudNative.Rect>(lParam);
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;

        switch (edge)
        {
            case 1:
            case 2:
                rect.Bottom = rect.Top + (int)Math.Round(width / aspect);
                break;
            case 3:
            case 6:
                rect.Right = rect.Left + (int)Math.Round(height * aspect);
                break;
            default:
                rect.Bottom = rect.Top + (int)Math.Round(width / aspect);
                break;
        }

        Marshal.StructureToPtr(rect, lParam, false);
    }

    private void OnCloseRequested()
    {
        CloseRequested?.Invoke();
    }

    private void RaiseBoundsChanged()
    {
        if (BoundsChanged is null ||
            !TryGetBounds(out var left, out var top, out var width, out var height))
        {
            return;
        }

        BoundsChanged(left, top, width, height);
    }

    public bool TryGetBounds(out int left, out int top, out int width, out int height)
    {
        if (_hwnd == IntPtr.Zero || !HudNative.GetWindowRect(_hwnd, out var rect))
        {
            left = 0;
            top = 0;
            width = 0;
            height = 0;
            return false;
        }

        left = rect.Left;
        top = rect.Top;
        width = rect.Right - rect.Left;
        height = rect.Bottom - rect.Top;
        return true;
    }

    private static void EnsureClassRegistered()
    {
        if (_classRegistered)
        {
            return;
        }

        _wndProc = StaticWndProc;
        var wc = new HudNative.WndClassEx
        {
            Size = (uint)Marshal.SizeOf<HudNative.WndClassEx>(),
            WndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            Instance = HudNative.GetModuleHandleW(null),
            Cursor = HudNative.LoadCursorW(IntPtr.Zero, 32512),
            Background = HudNative.CreateSolidBrush(0x000000),
            ClassName = ClassName,
        };

        HudNative.RegisterClassExW(ref wc);
        _classRegistered = true;
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        return Instances.TryGetValue(hwnd, out var window)
            ? window.HandleMessage(msg, wParam, lParam)
            : HudNative.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private IntPtr HandleMessage(uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmSize:
                UpdateThumbnail();
                return IntPtr.Zero;
            case WmSizing:
                OnSizing((int)wParam, lParam);
                return IntPtr.Zero;
            case WmGetMinMaxInfo:
            {
                var info = Marshal.PtrToStructure<HudNative.MinMaxInfo>(lParam);
                info.MinTrackSize = new HudNative.Point { X = 160, Y = 90 };
                Marshal.StructureToPtr(info, lParam, false);
                return IntPtr.Zero;
            }
            case WmNcCalcSize:
                // Let the client area cover the whole window so the DWM thumbnail
                // has no white non-client frame around it.
                return IntPtr.Zero;
            case WmNcHitTest:
            {
                var point = new HudNative.Point
                {
                    X = unchecked((short)(long)lParam),
                    Y = unchecked((short)((long)lParam >> 16)),
                };
                HudNative.ScreenToClient(_hwnd, ref point);
                HudNative.GetClientRect(_hwnd, out var client);

                var left = point.X < ResizeGrip;
                var right = point.X >= client.Right - ResizeGrip;
                var top = point.Y < ResizeGrip;
                var bottom = point.Y >= client.Bottom - ResizeGrip;

                return (IntPtr)((left, right, top, bottom) switch
                {
                    (true, _, true, _) => HtTopLeft,
                    (_, true, true, _) => HtTopRight,
                    (true, _, _, true) => HtBottomLeft,
                    (_, true, _, true) => HtBottomRight,
                    (true, _, _, _) => HtLeft,
                    (_, true, _, _) => HtRight,
                    (_, _, true, _) => HtTop,
                    (_, _, _, true) => HtBottom,
                    _ => HtCaption,
                });
            }
            case WmNcLButtonDblClk:
                return IntPtr.Zero;
            case WmNcRButtonUp:
                ShowMenu(lParam);
                return IntPtr.Zero;
            case WmExitSizeMove:
                RaiseBoundsChanged();
                return IntPtr.Zero;
            case WmClose:
                OnCloseRequested();
                return IntPtr.Zero;
            case WmDestroy:
                if (_thumb != IntPtr.Zero)
                {
                    HudNative.DwmUnregisterThumbnail(_thumb);
                    _thumb = IntPtr.Zero;
                }

                return IntPtr.Zero;
            default:
                return HudNative.DefWindowProcW(_hwnd, msg, wParam, lParam);
        }
    }

    private void ShowMenu(IntPtr lParam)
    {
        var menu = HudNative.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        var hidden = IsTargetHiddenProvider?.Invoke() ?? false;
        HudNative.AppendMenuW(
            menu,
            0x0000,
            2,
            hidden ? "恢复 MyWhoosh 窗口" : "隐藏 MyWhoosh（保留刷新）");
        HudNative.AppendMenuW(menu, 0x0800, 0, string.Empty);
        HudNative.AppendMenuW(menu, 0x0000, 1, "关闭悬浮窗");
        var x = unchecked((short)(long)lParam);
        var y = unchecked((short)((long)lParam >> 16));
        HudNative.SetForegroundWindow(_hwnd);
        var command = HudNative.TrackPopupMenu(
            menu,
            0x0002 | 0x0100,
            x,
            y,
            0,
            _hwnd,
            IntPtr.Zero);
        HudNative.DestroyMenu(menu);
        HudNative.PostMessageW(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);

        if (command == 1)
        {
            OnCloseRequested();
        }
        else if (command == 2)
        {
            ToggleHiddenRequested?.Invoke();
        }
    }
}

internal static class HudNative
{
    public const uint WsPopup = 0x80000000;
    public const uint WsThickFrame = 0x00040000;
    public const uint WsClipChildren = 0x02000000;
    public const uint WsExTopmost = 0x00000008;
    public const uint WsExToolWindow = 0x00000080;
    public const uint WsExNoActivate = 0x08000000;

    public const uint DwmTnpRectDestination = 0x1;
    public const uint DwmTnpRectSource = 0x2;
    public const uint DwmTnpOpacity = 0x4;
    public const uint DwmTnpVisible = 0x8;
    public const uint DwmTnpSourceClientAreaOnly = 0x10;

    public const uint SwpNoSize = 0x0001;
    public const uint SwpNoZorder = 0x0004;
    public const uint SwpNoActivate = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MinMaxInfo
    {
        public Point Reserved;
        public Point MaxSize;
        public Point MaxPosition;
        public Point MinTrackSize;
        public Point MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WndClassEx
    {
        public uint Size;
        public uint Style;
        public IntPtr WndProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DwmThumbnailProperties
    {
        public uint Flags;
        public Rect Destination;
        public Rect Source;
        public byte Opacity;

        [MarshalAs(UnmanagedType.Bool)]
        public bool Visible;

        [MarshalAs(UnmanagedType.Bool)]
        public bool SourceClientAreaOnly;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern ushort RegisterClassExW(ref WndClassEx wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowExW(
        uint exStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool GetClientRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(
        IntPtr hwnd,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandleW(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr LoadCursorW(IntPtr instance, int cursorName);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLengthW(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool ScreenToClient(IntPtr hwnd, ref Point point);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    public static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool AppendMenuW(IntPtr menu, uint flags, int itemId, string text);

    [DllImport("user32.dll")]
    public static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    public static extern int TrackPopupMenu(
        IntPtr menu,
        uint flags,
        int x,
        int y,
        int reserved,
        IntPtr hwnd,
        IntPtr rect);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint attachTo, uint attachFrom, bool attach);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    public static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    public static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);

    [DllImport("dwmapi.dll")]
    public static extern int DwmUnregisterThumbnail(IntPtr thumbnail);

    [DllImport("dwmapi.dll")]
    public static extern int DwmUpdateThumbnailProperties(
        IntPtr thumbnail,
        ref DwmThumbnailProperties properties);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static string GetWindowTitle(IntPtr hwnd)
    {
        var length = GetWindowTextLengthW(hwnd);
        if (length <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(length + 1);
        GetWindowTextW(hwnd, builder, builder.Capacity);
        return builder.ToString();
    }

    public static bool IsCloaked(IntPtr hwnd) =>
        DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    public static void SetRoundedCorners(IntPtr hwnd)
    {
        var preference = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33, ref preference, sizeof(int));

        // Remove the default light window border so no white line frames the thumbnail.
        var noBorder = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
        DwmSetWindowAttribute(hwnd, 34, ref noBorder, sizeof(int));
    }
}
