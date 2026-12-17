using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BikeSync.Core.Models;
using BikeSync.Core.Services;
using Microsoft.Web.WebView2.Core;

namespace BikeSync.App.Views;

/// <summary>
/// Always-on-top Douyin window. It floats above MyWhoosh so the rider can watch
/// and operate Douyin while the game keeps running underneath.
/// </summary>
public partial class DouyinOverlayWindow : Window
{
    private const string DouyinUrl = "https://www.douyin.com/";
    private static readonly Brush PinnedBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x2C));
    private static readonly Brush UnpinnedBrush = new SolidColorBrush(Color.FromRgb(0xB9, 0xC6, 0xD8));

    private readonly string _userDataFolder;
    private readonly DouyinOverlaySettings _settings;
    private readonly AppSettingsService _settingsService;
    private bool _browserReady;
    private bool _initializing;

    public DouyinOverlayWindow(
        string userDataFolder,
        DouyinOverlaySettings settings,
        AppSettingsService settingsService)
    {
        _userDataFolder = userDataFolder;
        _settings = settings;
        _settingsService = settingsService;

        InitializeComponent();

        WindowStyle = WindowStyle.None;
        Topmost = settings.Topmost;
        ApplyDefaultBounds();
        UpdateTopmostButton();
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Rounded corners and a dark title bar match the rest of the app.
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var preference = 2;
        _ = DwmSetWindowAttribute(handle, 33, ref preference, sizeof(int));
    }

    /// <summary>Restores the saved position and size, or the default spot.</summary>
    public void ApplyDefaultBounds()
    {
        var width = Math.Clamp(_settings.Width > 0 ? _settings.Width : 460, MinWidth, 2400);
        var height = Math.Clamp(_settings.Height > 0 ? _settings.Height : 820, MinHeight, 2400);
        Width = width;
        Height = height;

        var area = SystemParameters.WorkArea;
        var left = _settings.Left == int.MinValue ? area.Right - width - 40 : _settings.Left;
        var top = _settings.Top == int.MinValue ? area.Top + 40 : _settings.Top;

        // Keep the window reachable when the saved position is off screen.
        left = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - 120));
        top = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - 120));
        Left = left;
        Top = top;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_browserReady || _initializing)
        {
            return;
        }

        await InitializeBrowserAsync();
    }

    private async Task InitializeBrowserAsync()
    {
        _initializing = true;
        SetStatus("正在加载抖音…");
        try
        {
            Directory.CreateDirectory(_userDataFolder);
            var environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: _userDataFolder,
                options: new CoreWebView2EnvironmentOptions
                {
                    // Douyin autoplays the next clip; do not require a click first.
                    AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required",
                });

            await DouyinWebView.EnsureCoreWebView2Async(environment);
            var core = DouyinWebView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NavigationStarting += (_, _) => SetStatus("正在加载抖音…");
            core.NavigationCompleted += OnNavigationCompleted;
            core.ProcessFailed += (_, _) => SetStatus("浏览器进程异常，请点「刷新」重试。");
            core.NewWindowRequested += OnNewWindowRequested;

            _browserReady = true;
            core.Navigate(DouyinUrl);
        }
        catch (Exception ex)
        {
            SetStatus("无法启动浏览器：" + ex.Message + "（请确认已安装 WebView2 运行时）");
        }
        finally
        {
            _initializing = false;
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess)
        {
            SetStatus("拖动标题栏移动 · 拖动边缘缩放");
            return;
        }

        SetStatus("抖音加载失败（" + e.WebErrorStatus + "），请检查网络后点「刷新」。");
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // Keep navigation inside the overlay instead of spawning extra windows.
        e.Handled = true;
        DouyinWebView.CoreWebView2?.Navigate(e.Uri);
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
        StatusText.ToolTip = text;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // The mouse button was released before the drag started.
        }
    }

    private void Topmost_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        _settings.Topmost = Topmost;
        UpdateTopmostButton();
        _ = SaveSettingsAsync();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (!_browserReady)
        {
            _ = InitializeBrowserAsync();
            return;
        }

        DouyinWebView.CoreWebView2?.Reload();
    }

    private void Home_Click(object sender, RoutedEventArgs e)
    {
        if (!_browserReady)
        {
            _ = InitializeBrowserAsync();
            return;
        }

        DouyinWebView.CoreWebView2?.Navigate(DouyinUrl);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateTopmostButton()
    {
        TopmostButton.Content = Topmost ? "已置顶" : "置顶";
        TopmostButton.Foreground = Topmost ? PinnedBrush : UnpinnedBrush;
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (WindowState == WindowState.Normal)
        {
            _settings.Left = (int)Math.Round(Left);
            _settings.Top = (int)Math.Round(Top);
            _settings.Width = (int)Math.Round(Width);
            _settings.Height = (int)Math.Round(Height);
        }

        _settings.Topmost = Topmost;
        _ = SaveSettingsAsync();
    }

    private async Task SaveSettingsAsync()
    {
        try
        {
            await _settingsService.SaveAsync(_settingsService.Current).ConfigureAwait(false);
        }
        catch
        {
            // Persisting the window bounds is best effort.
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
