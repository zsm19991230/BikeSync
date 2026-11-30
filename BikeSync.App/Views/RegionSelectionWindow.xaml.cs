using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using BikeSync.App.Services;

namespace BikeSync.App.Views;

/// <summary>
/// Full-window overlay that lets the user drag a rectangle over the target
/// window. The selection is returned in the target window's client coordinates.
/// </summary>
public partial class RegionSelectionWindow : Window
{
    private const int SwpShowWindow = 0x0040;

    private readonly IntPtr _target;
    private Point? _startLocal;
    private HudNative.Point _startScreen;
    private bool _dragging;

    public RegionSelectionWindow(IntPtr targetHandle)
    {
        _target = targetHandle;
        InitializeComponent();
    }

    public HudRegion? SelectedRegion { get; private set; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (HudNative.GetWindowRect(_target, out var rect))
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            HudNative.SetWindowPos(
                hwnd,
                new IntPtr(-1),
                rect.Left,
                rect.Top,
                Math.Max(1, rect.Right - rect.Left),
                Math.Max(1, rect.Bottom - rect.Top),
                SwpShowWindow);
            HudNative.SetForegroundWindow(hwnd);
        }

        Activate();
        Focus();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
        }
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!HudNative.GetCursorPos(out _startScreen))
        {
            return;
        }

        _startLocal = e.GetPosition(this);
        _dragging = true;
        CaptureMouse();
        SelectionBorder.Visibility = Visibility.Visible;
        UpdateSelection(_startLocal.Value);
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragging)
        {
            UpdateSelection(e.GetPosition(this));
        }
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        ReleaseMouseCapture();
        SelectionBorder.Visibility = Visibility.Collapsed;
        SizeLabel.Visibility = Visibility.Collapsed;

        if (!HudNative.GetCursorPos(out var endScreen))
        {
            return;
        }

        var left = Math.Min(_startScreen.X, endScreen.X);
        var top = Math.Min(_startScreen.Y, endScreen.Y);
        var right = Math.Max(_startScreen.X, endScreen.X);
        var bottom = Math.Max(_startScreen.Y, endScreen.Y);

        if (HudNative.GetWindowRect(_target, out var targetRect))
        {
            left = Math.Max(left, targetRect.Left);
            top = Math.Max(top, targetRect.Top);
            right = Math.Min(right, targetRect.Right);
            bottom = Math.Min(bottom, targetRect.Bottom);
        }

        if (right - left < 40 || bottom - top < 30)
        {
            return;
        }

        var topLeft = new HudNative.Point { X = left, Y = top };
        var bottomRight = new HudNative.Point { X = right, Y = bottom };
        HudNative.ScreenToClient(_target, ref topLeft);
        HudNative.ScreenToClient(_target, ref bottomRight);

        SelectedRegion = new HudRegion(
            topLeft.X,
            topLeft.Y,
            bottomRight.X - topLeft.X,
            bottomRight.Y - topLeft.Y);
        DialogResult = true;
    }

    private void UpdateSelection(Point current)
    {
        if (_startLocal is not { } start)
        {
            return;
        }

        var left = Math.Min(start.X, current.X);
        var top = Math.Min(start.Y, current.Y);
        var width = Math.Abs(current.X - start.X);
        var height = Math.Abs(current.Y - start.Y);

        SelectionBorder.Margin = new Thickness(left, top, 0, 0);
        SelectionBorder.Width = width;
        SelectionBorder.Height = height;

        SizeLabel.Text = $"{Math.Round(width)} × {Math.Round(height)}";
        var labelLeft = Math.Min(left + width + 8, Math.Max(0, ActualWidth - 130));
        SizeLabel.Margin = new Thickness(labelLeft, Math.Max(top - 26, 0), 0, 0);
        SizeLabel.Visibility = width > 0 && height > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
