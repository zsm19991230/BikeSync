using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BikeSync.Core.Models;

namespace BikeSync.Core.Services;

/// <summary>解析 intervals.icu 导出的 iCalendar（.ics）订阅内容。</summary>
public static class IntervalsIcsParser
{
    private static readonly Regex DurationPattern = new(
        @"^P(?:(?<days>\d+)D)?(?:T(?:(?<hours>\d+)H)?(?:(?<minutes>\d+)M)?(?:(?<seconds>\d+)S)?)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> HandledProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "DTSTART",
        "DTEND",
        "DURATION",
        "SUMMARY",
        "DESCRIPTION",
        "CATEGORIES",
        "STATUS",
        "LOCATION",
        "URL",
        "UID",
        "LAST-MODIFIED",
    };

    public static IntervalsCalendarFeed Parse(string content)
    {
        var lines = UnfoldLines(content);
        var calendarProperties = new List<IcsProperty>();
        var events = new List<IntervalsCalendarEvent>();
        var eventProperties = new List<IcsProperty>();
        var inEvent = false;

        foreach (var line in lines)
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                eventProperties.Clear();
                continue;
            }

            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent)
                {
                    var calendarEvent = ParseEvent(eventProperties);
                    if (calendarEvent is not null)
                    {
                        events.Add(calendarEvent);
                    }
                }

                inEvent = false;
                continue;
            }

            var property = ParseProperty(line);
            if (property is null)
            {
                continue;
            }

            if (inEvent)
            {
                eventProperties.Add(property);
            }
            else
            {
                calendarProperties.Add(property);
            }
        }

        var name = FirstText(calendarProperties, "X-WR-CALNAME") ??
                   FirstText(calendarProperties, "NAME") ??
                   "intervals.icu";
        var lastModified = ParseFirstDate(calendarProperties, "LAST-MODIFIED");

        return new IntervalsCalendarFeed(
            name,
            lastModified,
            events
                .OrderBy(item => item.Start)
                .ThenBy(item => item.Summary, StringComparer.CurrentCultureIgnoreCase)
                .ToArray());
    }

    private static IntervalsCalendarEvent? ParseEvent(IReadOnlyList<IcsProperty> properties)
    {
        var startProperty = Find(properties, "DTSTART");
        if (startProperty is null ||
            !TryParseDate(startProperty, out var start, out var isAllDay))
        {
            return null;
        }

        DateTimeOffset? end = null;
        var endProperty = Find(properties, "DTEND");
        if (endProperty is not null && TryParseDate(endProperty, out var endValue, out _))
        {
            end = endValue;
        }
        else
        {
            var duration = FirstText(properties, "DURATION");
            if (!string.IsNullOrWhiteSpace(duration) && TryParseDuration(duration, out var span))
            {
                end = start.Add(span);
            }
        }

        var categories = new List<string>();
        foreach (var property in properties.Where(property =>
                     property.Name.Equals("CATEGORIES", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var category in Unescape(property.Value).Split(','))
            {
                var trimmed = category.Trim();
                if (trimmed.Length > 0 &&
                    !categories.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    categories.Add(trimmed);
                }
            }
        }

        var extraFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in properties)
        {
            if (HandledProperties.Contains(property.Name))
            {
                continue;
            }

            var value = Unescape(property.Value);
            if (extraFields.TryGetValue(property.Name, out var existing))
            {
                extraFields[property.Name] = existing + " · " + value;
            }
            else
            {
                extraFields[property.Name] = value;
            }
        }

        var summary = FirstText(properties, "SUMMARY");
        return new IntervalsCalendarEvent(
            FirstText(properties, "UID") ?? Guid.NewGuid().ToString("N"),
            string.IsNullOrWhiteSpace(summary) ? "未命名安排" : summary,
            FirstText(properties, "DESCRIPTION") ?? string.Empty,
            start,
            end,
            isAllDay,
            categories,
            FirstText(properties, "STATUS"),
            FirstText(properties, "LOCATION"),
            FirstText(properties, "URL"),
            ParseFirstDate(properties, "LAST-MODIFIED"),
            extraFields);
    }

    private static bool TryParseDate(
        IcsProperty property,
        out DateTimeOffset value,
        out bool isAllDay)
    {
        value = default;
        isAllDay = false;
        var raw = property.Value.Trim();
        if (raw.Length == 0)
        {
            return false;
        }

        var valueType = property.Parameters.TryGetValue("VALUE", out var type) ? type : string.Empty;
        if (valueType.Equals("DATE", StringComparison.OrdinalIgnoreCase) ||
            (raw.Length == 8 && raw.All(char.IsDigit)))
        {
            if (!DateTime.TryParseExact(
                    raw,
                    "yyyyMMdd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var date))
            {
                return false;
            }

            isAllDay = true;
            var local = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
            value = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
            return true;
        }

        string format;
        if (raw.EndsWith('Z'))
        {
            format = "yyyyMMdd'T'HHmmss'Z'";
            if (!DateTime.TryParseExact(
                    raw,
                    format,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var utc))
            {
                return false;
            }

            value = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
            return true;
        }

        format = "yyyyMMdd'T'HHmmss";
        if (!DateTime.TryParseExact(
                raw,
                format,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var localTime))
        {
            return false;
        }

        localTime = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
        var zone = ResolveZone(property);
        value = new DateTimeOffset(localTime, zone.GetUtcOffset(localTime));
        return true;
    }

    private static TimeZoneInfo ResolveZone(IcsProperty property)
    {
        if (!property.Parameters.TryGetValue("TZID", out var timeZoneId) ||
            string.IsNullOrWhiteSpace(timeZoneId))
        {
            return TimeZoneInfo.Local;
        }

        if (timeZoneId.Equals("UTC", StringComparison.OrdinalIgnoreCase) ||
            timeZoneId.Equals("GMT", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.Local;
        }
        catch (InvalidTimeZoneException)
        {
            return TimeZoneInfo.Local;
        }
    }

    private static bool TryParseDuration(string raw, out TimeSpan duration)
    {
        duration = default;
        var match = DurationPattern.Match(raw.Trim());
        if (!match.Success)
        {
            return false;
        }

        var days = int.TryParse(match.Groups["days"].Value, out var d) ? d : 0;
        var hours = int.TryParse(match.Groups["hours"].Value, out var h) ? h : 0;
        var minutes = int.TryParse(match.Groups["minutes"].Value, out var m) ? m : 0;
        var seconds = int.TryParse(match.Groups["seconds"].Value, out var s) ? s : 0;
        duration = TimeSpan.FromDays(days) +
                   TimeSpan.FromHours(hours) +
                   TimeSpan.FromMinutes(minutes) +
                   TimeSpan.FromSeconds(seconds);
        return true;
    }

    private static IcsProperty? ParseProperty(string line)
    {
        var separator = line.IndexOf(':');
        if (separator <= 0)
        {
            return null;
        }

        var left = line[..separator];
        var value = line[(separator + 1)..];
        var parts = left.Split(';');
        var name = parts[0].Trim().ToUpperInvariant();
        if (name.Length == 0)
        {
            return null;
        }

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 1; index < parts.Length; index++)
        {
            var parameter = parts[index];
            var equals = parameter.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            parameters[parameter[..equals].Trim()] = parameter[(equals + 1)..].Trim().Trim('"');
        }

        return new IcsProperty(name, value, parameters);
    }

    private static string? FirstText(IReadOnlyList<IcsProperty> properties, string name) =>
        properties.FirstOrDefault(property =>
            property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } property
            ? Unescape(property.Value)
            : null;

    private static IcsProperty? Find(IReadOnlyList<IcsProperty> properties, string name) =>
        properties.FirstOrDefault(property =>
            property.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static DateTimeOffset? ParseFirstDate(IReadOnlyList<IcsProperty> properties, string name)
    {
        var property = Find(properties, name);
        return property is not null && TryParseDate(property, out var value, out _) ? value : null;
    }

    private static List<string> UnfoldLines(string content)
    {
        var lines = new List<string>();
        foreach (var line in content
                     .Replace("\r\n", "\n", StringComparison.Ordinal)
                     .Replace('\r', '\n')
                     .Split('\n'))
        {
            if ((line.StartsWith(' ') || line.StartsWith('\t')) && lines.Count > 0)
            {
                lines[^1] += line[1..];
            }
            else
            {
                lines.Add(line.TrimEnd());
            }
        }

        return lines;
    }

    private static string Unescape(string value)
    {
        if (value.IndexOf('\\') < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var current = value[index];
            if (current == '\\' && index + 1 < value.Length)
            {
                index++;
                builder.Append(value[index] switch
                {
                    'n' or 'N' => '\n',
                    't' or 'T' => '\t',
                    ',' => ',',
                    ';' => ';',
                    '\\' => '\\',
                    var other => other,
                });
                continue;
            }

            builder.Append(current);
        }

        return builder.ToString();
    }

    private sealed record IcsProperty(
        string Name,
        string Value,
        IReadOnlyDictionary<string, string> Parameters);
}
