using System.Text.Json;
using BikeSync.Core.Services;

namespace BikeSync.Tests;

public class IntervalsIcsParserTests
{
    [Fact]
    public void Parse_reads_all_day_and_timed_events_with_full_details()
    {
        var ics = """
            BEGIN:VCALENDAR
            VERSION:2.0
            NAME:Test Calendar
            LAST-MODIFIED:20261207T142533Z
            BEGIN:VEVENT
            UID:event-1
            DTSTART;VALUE=DATE:20261208
            DTEND;VALUE=DATE:20261209
            SUMMARY:Bike: 1h25m W01
            DESCRIPTION:Line one\n\nWarmup\n- 15m ramp 42-76%\n\n88 training
              load
            CATEGORIES:WORKOUT
            CATEGORIES:Ride
            LAST-MODIFIED:20261207T142519Z
            X-CUSTOM:hello
            END:VEVENT
            BEGIN:VEVENT
            UID:event-2
            DTSTART:20261209T060000Z
            DTEND:20261209T071500Z
            SUMMARY:Timed ride
            DESCRIPTION:Timed
            CATEGORIES:NOTE
            END:VEVENT
            END:VCALENDAR
            """;

        var feed = IntervalsIcsParser.Parse(ics);

        Assert.Equal("Test Calendar", feed.Name);
        Assert.Equal(2, feed.Events.Count);

        var allDay = feed.Events[0];
        Assert.Equal("Bike: 1h25m W01", allDay.Summary);
        Assert.True(allDay.IsAllDay);
        Assert.Equal(new DateOnly(2026, 12, 8), allDay.LocalDate);
        Assert.Equal("全天", allDay.TimeText);
        Assert.Contains("Warmup", allDay.Description);
        Assert.Contains("88 training load", allDay.Description);
        Assert.Equal(new[] { "WORKOUT", "Ride" }, allDay.Categories);
        Assert.Equal("hello", allDay.ExtraFields["X-CUSTOM"]);

        var timed = feed.Events[1];
        Assert.False(timed.IsAllDay);
        Assert.True(timed.IsNote);
        Assert.Equal(TimeSpan.FromMinutes(75), timed.End!.Value - timed.Start);
        Assert.Equal("1小时15分", timed.DurationText);
    }

    [Fact]
    public void Parse_handles_duration_and_time_zone()
    {
        var ics = """
            BEGIN:VCALENDAR
            BEGIN:VEVENT
            UID:event-3
            DTSTART;TZID=Asia/Shanghai:20261209T180000
            DURATION:PT45M
            SUMMARY:晚课
            CATEGORIES:WORKOUT
            END:VEVENT
            END:VCALENDAR
            """;

        var feed = IntervalsIcsParser.Parse(ics);

        var item = Assert.Single(feed.Events);
        Assert.False(item.IsAllDay);
        Assert.Equal(TimeSpan.FromMinutes(45), item.End!.Value - item.Start);
        Assert.Equal("45分钟", item.DurationText);
    }
}

public class IntervalsWorkoutProfileParserTests
{
    [Fact]
    public void Parse_extracts_load_if_and_expanded_steps()
    {
        const string summary = "Bike: 1h15m W01 周三 | 有氧耐力 75'";
        const string description = """
            第1周（第一阶段）。总时长 75 分钟，预估 TSS 59，IF 0.69。
            Warmup
            - 10m ramp 45-72%

            - 22m30s 72% 88rpm

            3x
            - 1m 90% 105rpm
            - 3m 70% 92rpm

            - 22m30s 72% 88rpm

            Cooldown
            - 8m ramp 60-38%


            61 training load
            """;

        var profile = IntervalsWorkoutProfileParser.Parse(summary, description);

        Assert.Equal(61, profile.Load);
        Assert.Equal(69, profile.IntensityPercent);
        Assert.Equal(75 * 60, profile.DurationSeconds);
        Assert.Equal(10, profile.Segments.Count);
        Assert.Equal(75 * 60, profile.SegmentTotalSeconds);

        var warmup = profile.Segments[0];
        Assert.Equal(600, warmup.DurationSeconds);
        Assert.Equal(45, warmup.StartPowerPercent);
        Assert.Equal(72, warmup.EndPowerPercent);
        Assert.True(warmup.IsRamp);

        var interval = profile.Segments[2];
        Assert.Equal(60, interval.DurationSeconds);
        Assert.Equal(90, interval.AveragePowerPercent);
        Assert.Equal(105, interval.Cadence);
    }

    [Fact]
    public void Parse_falls_back_to_tss_and_average_power()
    {
        var profile = IntervalsWorkoutProfileParser.Parse(
            "户外长途 150 分钟 · TSS≈124",
            "有氧长途。平均 70%FTP，TSS≈124。");

        Assert.Equal(124, profile.Load);
        Assert.Equal(70, profile.IntensityPercent);
        Assert.Equal(150 * 60, profile.DurationSeconds);
        Assert.Empty(profile.Segments);
        Assert.False(profile.HasSegments);
    }

    [Fact]
    public void Parse_returns_empty_profile_for_notes()
    {
        var profile = IntervalsWorkoutProfileParser.Parse(
            "W01 周三 | 核心 A · 抗旋转与髋稳定",
            "1. 死虫 Dead Bug — 3 × 8/侧\n2. 侧平板 — 3 × 30 秒/侧");

        Assert.Null(profile.Load);
        Assert.Null(profile.IntensityPercent);
        Assert.Empty(profile.Segments);
    }
}
