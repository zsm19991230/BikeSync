using System.Windows;
using BikeSync.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BikeSync.App.ViewModels;

/// <summary>
/// Controls the always-on-top Douyin window: open it, pin it above MyWhoosh and
/// restore its default position. Douyin itself runs in the overlay, not on this page.
/// </summary>
public sealed partial class DouyinOverlayViewModel : ObservableObject, IPageAware
{
    private readonly DouyinOverlayService _overlay;
    private bool _syncing;

    public DouyinOverlayViewModel(DouyinOverlayService overlay)
    {
        _overlay = overlay;
        _overlay.StateChanged += (_, _) => Dispatch(Refresh);
        Refresh();
    }

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private bool _isTopmost = true;

    [ObservableProperty]
    private string _statusText = "悬浮窗未打开";

    public string OpenButtonText => IsOpen ? "关闭悬浮窗" : "打开抖音悬浮窗";

    public Task OnNavigatedToAsync()
    {
        Refresh();
        return Task.CompletedTask;
    }

    partial void OnIsOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(OpenButtonText));
    }

    partial void OnIsTopmostChanged(bool value)
    {
        if (_syncing || value == _overlay.IsTopmost)
        {
            return;
        }

        _overlay.SetTopmost(value);
    }

    [RelayCommand]
    private void ToggleOverlay()
    {
        if (_overlay.IsOpen)
        {
            _overlay.Close();
        }
        else if (!_overlay.Open())
        {
            StatusText = "无法打开悬浮窗，请查看应用日志。";
        }

        Refresh();
    }

    [RelayCommand]
    private void ResetBounds()
    {
        _overlay.ResetBounds();
        StatusText = _overlay.IsOpen
            ? "已恢复默认位置和大小。"
            : "已恢复默认位置和大小，下次打开生效。";
    }

    private void Refresh()
    {
        _syncing = true;
        IsOpen = _overlay.IsOpen;
        IsTopmost = _overlay.IsTopmost;
        _syncing = false;

        StatusText = IsOpen
            ? "悬浮窗已打开：可拖动标题栏移动，拖动边缘缩放，直接点击即可操作抖音。"
            : "悬浮窗未打开。打开后抖音会浮在 MyWhoosh 上方。";
    }

    private static void Dispatch(Action action)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(action);
        }
        else
        {
            action();
        }
    }
}
