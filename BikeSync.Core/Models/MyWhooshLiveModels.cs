namespace BikeSync.Core.Models;

/// <summary>One step of the workout that MyWhoosh currently has loaded.</summary>
public sealed record MyWhooshWorkoutStep(
    int Number,
    double FtpFraction,
    int Seconds);

/// <summary>
/// Live workout state read from the MyWhoosh process: timer values come straight
/// from the game, so pauses and resumes match the game exactly.
/// </summary>
public sealed record MyWhooshWorkoutInfo(
    string Name,
    int TotalSeconds,
    IReadOnlyList<MyWhooshWorkoutStep> Steps,
    double TotalRemainingSeconds,
    double StepRemainingSeconds,
    double StepDurationSeconds,
    int CurrentStepIndex,
    DateTimeOffset UpdatedAt)
{
    public double ElapsedSeconds => Math.Max(0, TotalSeconds - TotalRemainingSeconds);

    public int CompletedSteps => Math.Clamp(CurrentStepIndex, 0, Steps.Count);
}

/// <summary>Live values taken from the sensors MyWhoosh is connected to.</summary>
public sealed record MyWhooshLiveMetrics(
    int PowerWatts,
    int CadenceRpm,
    double SpeedKmh,
    int HeartRateBpm,
    DateTimeOffset UpdatedAt)
{
    public static readonly MyWhooshLiveMetrics Empty = new(0, 0, 0, 0, DateTimeOffset.MinValue);
}
