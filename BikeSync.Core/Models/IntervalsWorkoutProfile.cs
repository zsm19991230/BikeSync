namespace BikeSync.Core.Models;

public sealed record WorkoutProfileSegment(
    int DurationSeconds,
    double StartPowerPercent,
    double EndPowerPercent,
    int? Cadence)
{
    public double AveragePowerPercent => (StartPowerPercent + EndPowerPercent) / 2d;
    public bool IsRamp => Math.Abs(StartPowerPercent - EndPowerPercent) > 0.5;
}

public sealed record IntervalsWorkoutProfile(
    IReadOnlyList<WorkoutProfileSegment> Segments,
    int? Load,
    int? IntensityPercent,
    int? DurationSeconds)
{
    public bool HasSegments => Segments.Count > 0;

    public int SegmentTotalSeconds => Segments.Sum(segment => segment.DurationSeconds);

    public double MaxPowerPercent => Segments.Count == 0
        ? 0
        : Segments.Max(segment => Math.Max(segment.StartPowerPercent, segment.EndPowerPercent));
}
