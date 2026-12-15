using System.Globalization;
using System.Text.RegularExpressions;
using BikeSync.Core.Models;

namespace BikeSync.Core.Services;

/// <summary>
/// 从 intervals.icu 的描述文本中提取负荷、强度以及训练步骤，
/// 用于日历卡片上的迷你功率图。
/// </summary>
public static class IntervalsWorkoutProfileParser
{
    private static readonly Regex TrainingLoadRegex = new(
        @"(\d+)\s+training\s+load",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TssRegex = new(
        @"TSS\s*[≈:=：]?\s*(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IfRegex = new(
        @"IF\s*([0-9]+(?:\.[0-9]+)?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AveragePowerRegex = new(
        @"平均\s*([0-9]+(?:\.[0-9]+)?)\s*%",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TotalMinutesRegex = new(
        @"总时长\s*(\d+)\s*分钟",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SummaryHoursMinutesRegex = new(
        @"(\d+)\s*h\s*(\d+)\s*m",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SummaryHoursRegex = new(
        @"(\d+)\s*h",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SummaryMinutesRegex = new(
        @"(\d+)\s*m",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SummaryMinutesChineseRegex = new(
        @"(\d+)\s*分钟",
        RegexOptions.Compiled);

    private static readonly Regex MultiplierRegex = new(
        @"^(\d+)\s*x$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StepDurationRegex = new(
        @"^(?:(\d+)h)?(?:(\d+)m)?(?:(\d+)s)?",
        RegexOptions.Compiled);

    private static readonly Regex RampRegex = new(
        @"ramp\s+(\d+(?:\.\d+)?)\s*-\s*(\d+(?:\.\d+)?)\s*%",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PowerRegex = new(
        @"(\d+(?:\.\d+)?)\s*%",
        RegexOptions.Compiled);

    private static readonly Regex CadenceRegex = new(
        @"(\d+)\s*rpm",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IntervalsWorkoutProfile Parse(string summary, string description)
    {
        var segments = ParseSegments(description);
        var load = ParseLoad(description);
        var intensity = ParseIntensity(description);
        var duration = ParseSummaryDuration(summary) ??
                       ParseDescriptionDuration(description) ??
                       (segments.Count > 0 ? segments.Sum(segment => segment.DurationSeconds) : null);

        return new IntervalsWorkoutProfile(segments, load, intensity, duration);
    }

    private static List<WorkoutProfileSegment> ParseSegments(string description)
    {
        var lines = (description ?? string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(line => line.Trim())
            .ToList();

        var segments = new List<WorkoutProfileSegment>();
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            if (line.Length == 0)
            {
                continue;
            }

            var multiplierMatch = MultiplierRegex.Match(line);
            if (multiplierMatch.Success &&
                int.TryParse(multiplierMatch.Groups[1].Value, out var multiplier) &&
                multiplier > 0)
            {
                var group = new List<WorkoutProfileSegment>();
                var cursor = index + 1;
                while (cursor < lines.Count && lines[cursor].Length > 0)
                {
                    var segment = ParseStep(lines[cursor]);
                    if (segment is null)
                    {
                        break;
                    }

                    group.Add(segment);
                    cursor++;
                }

                if (group.Count > 0)
                {
                    for (var repeat = 0; repeat < multiplier; repeat++)
                    {
                        segments.AddRange(group);
                    }

                    index = cursor - 1;
                }

                continue;
            }

            if (line.StartsWith('-') || line.StartsWith('–') || line.StartsWith('•'))
            {
                var segment = ParseStep(line);
                if (segment is not null)
                {
                    segments.Add(segment);
                }
            }
        }

        return segments;
    }

    private static WorkoutProfileSegment? ParseStep(string line)
    {
        var text = line.Trim().TrimStart('-', '–', '•').Trim();
        if (text.Length == 0)
        {
            return null;
        }

        var duration = StepDurationRegex.Match(text);
        var hours = ParseGroup(duration, 1);
        var minutes = ParseGroup(duration, 2);
        var seconds = ParseGroup(duration, 3);
        var totalSeconds = hours * 3600 + minutes * 60 + seconds;
        if (totalSeconds <= 0)
        {
            return null;
        }

        double start;
        double end;
        var ramp = RampRegex.Match(text);
        if (ramp.Success)
        {
            start = ParseDouble(ramp.Groups[1].Value);
            end = ParseDouble(ramp.Groups[2].Value);
        }
        else
        {
            var power = PowerRegex.Match(text);
            if (!power.Success)
            {
                return null;
            }

            start = end = ParseDouble(power.Groups[1].Value);
        }

        int? cadence = null;
        var cadenceMatch = CadenceRegex.Match(text);
        if (cadenceMatch.Success &&
            int.TryParse(cadenceMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rpm))
        {
            cadence = rpm;
        }

        return new WorkoutProfileSegment(
            totalSeconds,
            Math.Clamp(start, 0, 300),
            Math.Clamp(end, 0, 300),
            cadence);
    }

    private static int? ParseLoad(string description)
    {
        var trainingLoad = TrainingLoadRegex.Match(description ?? string.Empty);
        if (trainingLoad.Success &&
            int.TryParse(trainingLoad.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var load))
        {
            return load;
        }

        var tss = TssRegex.Match(description ?? string.Empty);
        return tss.Success &&
               int.TryParse(tss.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tssValue)
            ? tssValue
            : null;
    }

    private static int? ParseIntensity(string description)
    {
        var text = description ?? string.Empty;
        var intensity = IfRegex.Match(text);
        if (intensity.Success &&
            double.TryParse(intensity.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return (int)Math.Round(value * 100);
        }

        var average = AveragePowerRegex.Match(text);
        return average.Success &&
               double.TryParse(average.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent)
            ? (int)Math.Round(percent)
            : null;
    }

    private static int? ParseSummaryDuration(string summary)
    {
        var text = summary ?? string.Empty;
        var hoursMinutes = SummaryHoursMinutesRegex.Match(text);
        if (hoursMinutes.Success &&
            int.TryParse(hoursMinutes.Groups[1].Value, out var hours) &&
            int.TryParse(hoursMinutes.Groups[2].Value, out var minutes))
        {
            return hours * 3600 + minutes * 60;
        }

        var hoursOnly = SummaryHoursRegex.Match(text);
        if (hoursOnly.Success && int.TryParse(hoursOnly.Groups[1].Value, out var onlyHours))
        {
            return onlyHours * 3600;
        }

        var minutesOnly = SummaryMinutesRegex.Match(text);
        if (minutesOnly.Success && int.TryParse(minutesOnly.Groups[1].Value, out var onlyMinutes))
        {
            return onlyMinutes * 60;
        }

        var chineseMinutes = SummaryMinutesChineseRegex.Match(text);
        return chineseMinutes.Success && int.TryParse(chineseMinutes.Groups[1].Value, out var chineseValue)
            ? chineseValue * 60
            : null;
    }

    private static int? ParseDescriptionDuration(string description)
    {
        var match = TotalMinutesRegex.Match(description ?? string.Empty);
        return match.Success && int.TryParse(match.Groups[1].Value, out var minutes)
            ? minutes * 60
            : null;
    }

    private static int ParseGroup(Match match, int group)
    {
        var value = match.Groups[group].Value;
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : 0;
    }

    private static double ParseDouble(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number
            : 0;
}
