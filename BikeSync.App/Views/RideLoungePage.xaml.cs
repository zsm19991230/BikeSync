using System.IO;
using System.Windows;
using System.Windows.Controls;
using BikeSync.Core.Services;
using Microsoft.Web.WebView2.Core;

namespace BikeSync.App.Views;

/// <summary>
/// Left: live sensor data. Right: Douyin web inside an embedded WebView2 so the
/// rider can scroll videos while MyWhoosh keeps running in the background.
/// </summary>
public partial class RideLoungePage : UserControl
{
    private const string DouyinUrl = "https://www.douyin.com/";

    private bool _browserReady;
    private bool _initializing;

    public RideLoungePage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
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
        BrowserLoadingPanel.Visibility = Visibility.Visible;
        BrowserErrorPanel.Visibility = Visibility.Collapsed;
        try
        {
            var paths = App.Services?.GetService(typeof(AppPaths)) as AppPaths;
            var userDataFolder = paths?.RidingBrowserDirectory ??
                Path.Combine(Path.GetTempPath(), "BikeSync-browser");
            Directory.CreateDirectory(userDataFolder);

            var environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: userDataFolder,
                options: new CoreWebView2EnvironmentOptions
                {
                    // Douyin autoplays the next clip; do not require a click first.
                    AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required",
                });

            await DouyinWebView.EnsureCoreWebView2Async(environment);
            var core = DouyinWebView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NavigationStarting += OnNavigationStarting;
            core.NavigationCompleted += OnNavigationCompleted;
            core.ProcessFailed += OnProcessFailed;
            core.NewWindowRequested += OnNewWindowRequested;

            _browserReady = true;
            core.Navigate(DouyinUrl);
        }
        catch (Exception ex)
        {
            ShowError(
                "无法启动内嵌浏览器：" + ex.Message +
                "\n\n请确认已安装 Microsoft Edge WebView2 运行时（Windows 11 通常自带）。");
        }
        finally
        {
            _initializing = false;
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e) =>
        BrowserLoadingPanel.Visibility = Visibility.Visible;

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        BrowserLoadingPanel.Visibility = Visibility.Collapsed;
        if (e.IsSuccess)
        {
            BrowserErrorPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ShowError("抖音页面加载失败（" + e.WebErrorStatus + "）。请检查网络后点击重试。");
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e) =>
        ShowError("内嵌浏览器进程异常，请点击重试重新加载。");

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // Keep everything inside this view instead of spawning extra windows.
        e.Handled = true;
        DouyinWebView.CoreWebView2?.Navigate(e.Uri);
    }

    private void ShowError(string message)
    {
        BrowserErrorText.Text = message;
        BrowserErrorPanel.Visibility = Visibility.Visible;
        BrowserLoadingPanel.Visibility = Visibility.Collapsed;
    }

    private void BrowserRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (!_browserReady)
        {
            _ = InitializeBrowserAsync();
            return;
        }

        DouyinWebView.CoreWebView2?.Reload();
    }

    private void BrowserHome_Click(object sender, RoutedEventArgs e)
    {
        if (!_browserReady)
        {
            _ = InitializeBrowserAsync();
            return;
        }

        DouyinWebView.CoreWebView2?.Navigate(DouyinUrl);
    }

    private void BrowserBack_Click(object sender, RoutedEventArgs e)
    {
        var core = DouyinWebView.CoreWebView2;
        if (_browserReady && core is not null && core.CanGoBack)
        {
            core.GoBack();
        }
    }

    private void BrowserRetry_Click(object sender, RoutedEventArgs e)
    {
        if (!_browserReady)
        {
            _ = InitializeBrowserAsync();
            return;
        }

        BrowserErrorPanel.Visibility = Visibility.Collapsed;
        DouyinWebView.CoreWebView2?.Reload();
    }
}
