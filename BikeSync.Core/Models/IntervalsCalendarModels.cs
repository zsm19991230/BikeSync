using System.Globalization;

namespace BikeSync.Core.Models;

/// <summary>intervals.icu 日历中的一个计划、活动或备注。</summary>
public sealed record IntervalsCalendarEvent(
    string Uid,
    string Summary,
    string Description,
    DateTimeOffset Start,
    DateTimeOffset? End,
    bool IsAllDay,
    IReadOnlyList<string> Categories,
    string? Status,
    string? Location,
    string? Url,
    DateTimeOffset? LastModified,
    IReadOnlyDictionary<string, string> ExtraFields)
{
    public DateOnly LocalDate => DateOnly.FromDateTime(Start.LocalDateTime);

    public string TimeText => IsAllDay
        ? "全天"
        : Start.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);

    public string DateText => Start.LocalDateTime.ToString(
        "yyyy年M月d日 dddd",
        CultureInfo.GetCultureInfo("zh-CN"));

    public string CategoryText => Categories.Count == 0
        ? string.Empty
        : string.Join(" · ", Categories);

    public bool IsNote => Categories.Any(category =>
        category.Equals("NOTE", StringComparison.OrdinalIgnoreCase));

    public bool IsWorkout => Categories.Any(category =>
        category.Equals("WORKOUT", StringComparison.OrdinalIgnoreCase));

    public string DurationText
    {
        get
        {
            if (IsAllDay)
            {
                return "全天";
            }

            if (End is null || End.Value <= Start)
            {
                return string.Empty;
            }

            var totalMinutes = (int)Math.Round((End.Value - Start).TotalMinutes);
            return totalMinutes >= 60
                ? $"{totalMinutes / 60}小时{totalMinutes % 60:00}分"
                : $"{totalMinutes}分钟";
        }
    }
}

public sealed record IntervalsCalendarFeed(
    string Name,
    DateTimeOffset? LastModified,
    IReadOnlyList<IntervalsCalendarEvent> Events);
