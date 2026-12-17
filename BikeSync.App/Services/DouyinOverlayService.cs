using BikeSync.Core.Models;
using BikeSync.Core.Services;
using Microsoft.Extensions.Logging;

namespace BikeSync.App.Services;

/// <summary>
/// Owns the single always-on-top Douyin window. Keeping it in one place means the
/// page can open, close and re-pin it without creating duplicate browser windows.
/// </summary>
public sealed class DouyinOverlayService : IDisposable
{
    private readonly AppPaths _paths;
    private readonly AppSettingsService _settings;
    private readonly ILogger<DouyinOverlayService> _logger;
    private Views.DouyinOverlayWindow? _window;

    public DouyinOverlayService(
        AppPaths paths,
        AppSettingsService settings,
        ILogger<DouyinOverlayService> logger)
    {
        _paths = paths;
        _settings = settings;
        _logger = logger;
    }

    public event EventHandler? StateChanged;

    public bool IsOpen => _window is not null;

    public bool IsTopmost => _settings.Current.DouyinOverlay.Topmost;

    public bool Open()
    {
        if (_window is not null)
        {
            _window.Activate();
            return true;
        }

        try
        {
            var window = new Views.DouyinOverlayWindow(
                _paths.RidingBrowserDirectory,
                _settings.Current.DouyinOverlay,
                _settings);
            window.Closed += OnWindowClosed;
            _window = window;
            window.Show();
            window.Activate();
            StateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open the Douyin overlay window.");
            _window = null;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }
    }

    public void Close()
    {
        _window?.Close();
    }

    public void SetTopmost(bool topmost)
    {
        _settings.Current.DouyinOverlay.Topmost = topmost;
        if (_window is not null)
        {
            _window.Topmost = topmost;
        }

        _ = SaveSettingsQuietlyAsync();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Moves the window back to the default spot with the default size.</summary>
    public void ResetBounds()
    {
        var overlay = _settings.Current.DouyinOverlay;
        overlay.Left = int.MinValue;
        overlay.Top = int.MinValue;
        overlay.Width = 460;
        overlay.Height = 820;

        if (_window is not null)
        {
            _window.ApplyDefaultBounds();
        }

        _ = SaveSettingsQuietlyAsync();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_window is not null)
        {
            _window.Closed -= OnWindowClosed;
            _window = null;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task SaveSettingsQuietlyAsync()
    {
        try
        {
            await _settings.SaveAsync(_settings.Current).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not persist the Douyin overlay settings.");
        }
    }

    public void Dispose()
    {
        if (_window is not null)
        {
            _window.Closed -= OnWindowClosed;
            _window.Close();
            _window = null;
        }
    }
}
