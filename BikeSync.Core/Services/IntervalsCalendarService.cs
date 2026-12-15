using BikeSync.Core.Models;

namespace BikeSync.Core.Services;

public sealed record IntervalsCalendarLoadResult(
    IntervalsCalendarFeed Feed,
    string? Warning,
    DateTimeOffset LoadedAt,
    bool FromCache);

/// <summary>下载并解析 intervals.icu 日历订阅，网络失败时回退到本地缓存。</summary>
public sealed class IntervalsCalendarService
{
    private readonly HttpClient _http;
    private readonly AppPaths _paths;

    public IntervalsCalendarService(HttpClient http, AppPaths paths)
    {
        _http = http;
        _paths = paths;
    }

    public async Task<IntervalsCalendarLoadResult> LoadAsync(
        string url,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("请填写有效的 intervals.icu 日历订阅地址。");
        }

        try
        {
            using var response = await _http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"日历同步失败：HTTP {(int)response.StatusCode}");
            }

            var content = await response.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(content) ||
                content.IndexOf("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase) < 0)
            {
                throw new InvalidOperationException("返回内容不是有效的 iCalendar 数据。");
            }

            var feed = IntervalsIcsParser.Parse(content);
            await File
                .WriteAllTextAsync(_paths.IntervalsCalendarCacheFile, content, cancellationToken)
                .ConfigureAwait(false);
            return new IntervalsCalendarLoadResult(feed, null, DateTimeOffset.Now, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (File.Exists(_paths.IntervalsCalendarCacheFile))
            {
                var cached = await File
                    .ReadAllTextAsync(_paths.IntervalsCalendarCacheFile, cancellationToken)
                    .ConfigureAwait(false);
                var feed = IntervalsIcsParser.Parse(cached);
                var timestamp = new DateTimeOffset(File.GetLastWriteTime(_paths.IntervalsCalendarCacheFile));
                return new IntervalsCalendarLoadResult(
                    feed,
                    "在线同步失败，已显示上次缓存：" + ex.Message,
                    timestamp,
                    true);
            }

            throw new InvalidOperationException("无法导入 intervals.icu 日历：" + ex.Message, ex);
        }
    }
}
