using System.Windows;
using System.Windows.Media;
using BikeSync.Core.Models;

namespace BikeSync.App.Controls;

/// <summary>课程卡片上的迷你功率分布图。</summary>
public sealed class WorkoutProfileView : FrameworkElement
{
    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(
        nameof(Segments),
        typeof(IReadOnlyList<WorkoutProfileSegment>),
        typeof(WorkoutProfileView),
        new FrameworkPropertyMetadata(
            null,
            FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush LowBrush = Frozen("#8FD0A4");
    private static readonly Brush EnduranceBrush = Frozen("#5BBF9E");
    private static readonly Brush TempoBrush = Frozen("#F2C14E");
    private static readonly Brush ThresholdBrush = Frozen("#F5A142");
    private static readonly Brush HardBrush = Frozen("#F27A3A");
    private static readonly Brush MaxBrush = Frozen("#F26B5E");
    private static readonly Brush BaselineBrush = Frozen("#D5DDE8");
    private static readonly Pen FtpPen = CreateFtpPen();

    public WorkoutProfileView()
    {
        SnapsToDevicePixels = true;
        ClipToBounds = true;
    }

    public IReadOnlyList<WorkoutProfileSegment>? Segments
    {
        get => (IReadOnlyList<WorkoutProfileSegment>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var segments = Segments;
        if (segments is null || segments.Count == 0 || ActualWidth <= 2 || ActualHeight <= 2)
        {
            return;
        }

        var totalSeconds = segments.Sum(segment => Math.Max(0, segment.DurationSeconds));
        if (totalSeconds <= 0)
        {
            return;
        }

        var width = ActualWidth;
        var height = ActualHeight;
        var baseline = height - 1;
        var maxPower = Math.Max(125d, segments.Max(segment =>
            Math.Max(segment.StartPowerPercent, segment.EndPowerPercent)));
        var usableHeight = Math.Max(2, height - 3);

        double Y(double power) =>
            baseline - Math.Clamp(power / maxPower, 0, 1) * usableHeight;

        drawingContext.DrawLine(
            new Pen(BaselineBrush, 1),
            new Point(0, baseline),
            new Point(width, baseline));

        var x = 0d;
        foreach (var segment in segments)
        {
            var segmentWidth = width * Math.Max(0, segment.DurationSeconds) / totalSeconds;
            if (segmentWidth <= 0)
            {
                continue;
            }

            var brush = BrushFor(segment.AveragePowerPercent);
            if (segment.IsRamp)
            {
                var geometry = new StreamGeometry();
                using (var context = geometry.Open())
                {
                    context.BeginFigure(new Point(x, baseline), isFilled: true, isClosed: true);
                    context.LineTo(new Point(x, Y(segment.StartPowerPercent)), true, false);
                    context.LineTo(new Point(x + segmentWidth, Y(segment.EndPowerPercent)), true, false);
                    context.LineTo(new Point(x + segmentWidth, baseline), true, false);
                }

                geometry.Freeze();
                drawingContext.DrawGeometry(brush, null, geometry);
            }
            else
            {
                var y = Y(segment.StartPowerPercent);
                drawingContext.DrawRectangle(
                    brush,
                    null,
                    new Rect(
                        x,
                        y,
                        Math.Max(0.6, segmentWidth - 0.7),
                        Math.Max(0, baseline - y)));
            }

            x += segmentWidth;
        }

        var ftpY = Y(100);
        drawingContext.DrawLine(FtpPen, new Point(0, ftpY), new Point(width, ftpY));
    }

    private static Brush BrushFor(double powerPercent) => powerPercent switch
    {
        < 60 => LowBrush,
        < 75 => EnduranceBrush,
        < 88 => TempoBrush,
        < 98 => ThresholdBrush,
        < 108 => HardBrush,
        _ => MaxBrush,
    };

    private static Pen CreateFtpPen()
    {
        var brush = new SolidColorBrush(Color.FromArgb(150, 0x99, 0xA6, 0xB8));
        brush.Freeze();
        var pen = new Pen(brush, 1)
        {
            DashStyle = new DashStyle(new double[] { 2, 2 }, 0),
        };
        pen.Freeze();
        return pen;
    }

    private static Brush Frozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
