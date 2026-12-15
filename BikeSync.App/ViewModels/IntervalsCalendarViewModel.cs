using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using BikeSync.App.Services;
using BikeSync.Core.Models;
using BikeSync.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BikeSync.App.ViewModels;

/// <summary>intervals.icu 月计划日历，卡片展示时长、负荷、强度与迷你功率图。</summary>
public sealed partial class IntervalsCalendarViewModel : ObservableObject, IPageAware
{
    private readonly IntervalsCalendarService _service;
    private readonly AppSettingsService _settings;
    private IntervalsCalendarFeed? _feed;

    public IntervalsCalendarViewModel(
        IntervalsCalendarService service,
        AppSettingsService settings)
    {
        _service = service;
        _settings = settings;
        var today = DateTime.Today;
        DisplayedMonth = new DateTime(today.Year, today.Month, 1);
        BuildMonth();
    }

    public ObservableCollection<IntervalsMonthDayViewModel> MonthDays { get; } = new();

    [ObservableProperty]
    private string _calendarUrl = string.Empty;

    [ObservableProperty]
    private DateTime _displayedMonth;

    [ObservableProperty]
    private string _monthTitle = string.Empty;

    [ObservableProperty]
    private IntervalsEventItemViewModel? _selectedEvent;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _calendarName = string.Empty;

    [ObservableProperty]
    private string _lastSyncText = string.Empty;

    [ObservableProperty]
    private string _eventCountText = "0 项";

    [ObservableProperty]
    private bool _isLoading;

    public bool HasSelectedEvent => SelectedEvent is not null;

    public event EventHandler? CalendarBuilt;

    public async Task OnNavigatedToAsync()
    {
        CalendarUrl = _settings.Current.IntervalsCalendarUrl;
        if (!string.IsNullOrWhiteSpace(CalendarUrl) && _feed is null)
        {
            await LoadAsync();
        }
        else
        {
            BuildMonth();
        }
    }

    partial void OnSelectedEventChanged(IntervalsEventItemViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedEvent));
    }

    private static string GetDayName(DateOnly date) => date.DayOfWeek switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日",
    };

    private void BuildMonth()
    {
        var selectedUid = SelectedEvent?.Model.Uid;
        var first = new DateOnly(DisplayedMonth.Year, DisplayedMonth.Month, 1);
        var mondayOffset = ((int)first.DayOfWeek + 6) % 7;
        var start = first.AddDays(-mondayOffset);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var eventsByDate = _feed?.Events
            .GroupBy(item => item.LocalDate)
            .ToDictionary(
                group => group.Key,
                group => group.ToArray())
            ?? new Dictionary<DateOnly, IntervalsCalendarEvent[]>();

        MonthDays.Clear();
        for (var index = 0; index < 42; index++)
        {
            var date = start.AddDays(index);
            eventsByDate.TryGetValue(date, out var events);
            events ??= Array.Empty<IntervalsCalendarEvent>();

            var day = new IntervalsMonthDayViewModel(date)
            {
                DayName = GetDayName(date),
                DayNumber = date.Day,
                MonthText = $"{date.Month}月",
                IsToday = date == today,
                IsCurrentMonth = date.Month == first.Month && date.Year == first.Year,
                IsWeekend = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday,
            };
            day.SetEvents(
                events.Where(item => !item.IsNote)
                    .OrderBy(item => item.Start)
                    .Select(item => new IntervalsEventItemViewModel(item)),
                events.Where(item => item.IsNote)
                    .OrderBy(item => item.Summary)
                    .Select(item => new IntervalsEventItemViewModel(item)));
            MonthDays.Add(day);
        }

        MonthTitle = $"{DisplayedMonth:yyyy年M月}";
        if (selectedUid is not null)
        {
            SelectedEvent = MonthDays
                .SelectMany(day => day.Workouts.Concat(day.Notes))
                .FirstOrDefault(item => item.Model.Uid == selectedUid);
        }

        CalendarBuilt?.Invoke(this, EventArgs.Empty);
    }

    private async Task LoadAsync()
    {
        var url = CalendarUrl.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusText = "请先填写 intervals.icu 日历订阅地址。";
            return;
        }

        var firstLoad = _feed is null;
        IsLoading = true;
        StatusText = "正在导入 intervals.icu 计划…";
        try
        {
            var result = await _service.LoadAsync(url, CancellationToken.None);
            _feed = result.Feed;
            CalendarName = result.Feed.Name;
            EventCountText = $"{result.Feed.Events.Count} 项";
            LastSyncText = result.LoadedAt.ToString("M月d日 HH:mm", CultureInfo.CurrentCulture) +
                           (result.FromCache ? " · 缓存" : string.Empty);
            StatusText = result.Warning ?? string.Empty;
            if (firstLoad)
            {
                var today = DateTime.Today;
                DisplayedMonth = new DateTime(today.Year, today.Month, 1);
            }

            BuildMonth();
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task SyncAsync()
    {
        var url = CalendarUrl.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusText = "请先填写 intervals.icu 日历订阅地址。";
            return;
        }

        _settings.Current.IntervalsCalendarUrl = url;
        try
        {
            await _settings.SaveAsync(_settings.Current, CancellationToken.None);
        }
        catch (Exception ex)
        {
            StatusText = "保存订阅地址失败：" + ex.Message;
            return;
        }

        await LoadAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await LoadAsync();
    }

    [RelayCommand]
    private void PreviousMonth()
    {
        DisplayedMonth = new DateTime(DisplayedMonth.Year, DisplayedMonth.Month, 1).AddMonths(-1);
        SelectedEvent = null;
        BuildMonth();
    }

    [RelayCommand]
    private void NextMonth()
    {
        DisplayedMonth = new DateTime(DisplayedMonth.Year, DisplayedMonth.Month, 1).AddMonths(1);
        SelectedEvent = null;
        BuildMonth();
    }

    [RelayCommand]
    private void GoThisMonth()
    {
        var today = DateTime.Today;
        DisplayedMonth = new DateTime(today.Year, today.Month, 1);
        SelectedEvent = null;
        BuildMonth();
    }

    [RelayCommand]
    private void SelectEvent(IntervalsEventItemViewModel? item)
    {
        SelectedEvent = item;
    }

    [RelayCommand]
    private void CloseEvent()
    {
        SelectedEvent = null;
    }
}

public sealed class IntervalsMonthDayViewModel
{
    public IntervalsMonthDayViewModel(DateOnly date)
    {
        Date = date;
    }

    public DateOnly Date { get; }
    public string DayName { get; init; } = string.Empty;
    public int DayNumber { get; init; }
    public string MonthText { get; init; } = string.Empty;
    public bool IsToday { get; init; }
    public bool IsCurrentMonth { get; init; }
    public bool IsWeekend { get; init; }
    public double CellOpacity => IsCurrentMonth ? 1 : 0.42;
    public ObservableCollection<IntervalsEventItemViewModel> Workouts { get; } = new();
    public ObservableCollection<IntervalsEventItemViewModel> Notes { get; } = new();

    public void SetEvents(
        IEnumerable<IntervalsEventItemViewModel> workouts,
        IEnumerable<IntervalsEventItemViewModel> notes)
    {
        Workouts.Clear();
        foreach (var workout in workouts)
        {
            Workouts.Add(workout);
        }

        Notes.Clear();
        foreach (var note in notes)
        {
            Notes.Add(note);
        }
    }
}

public sealed class IntervalsEventItemViewModel
{
    private static readonly Regex SummaryLeadingDurationRegex = new(
        @"^\s*\d+\s*h(?:\s*\d+\s*m)?\s*|^\s*\d+\s*m\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public IntervalsEventItemViewModel(IntervalsCalendarEvent model)
    {
        Model = model;
        Profile = IntervalsWorkoutProfileParser.Parse(model.Summary, model.Description);
        CardTitle = CleanSummary(model.Summary);
    }

    public IntervalsCalendarEvent Model { get; }
    public IntervalsWorkoutProfile Profile { get; }
    public string Summary => Model.Summary;
    public string CardTitle { get; }
    public string DateText => Model.DateText;
    public string TimeText => Model.TimeText;
    public string DurationText => Model.DurationText;
    public string CategoryText => Model.CategoryText;
    public string Description => Model.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Model.Description);
    public bool IsNote => Model.IsNote;
    public bool IsWorkout => Model.IsWorkout;
    public string AccentHex => IsNote ? "#2563EB" : "#2F6FED";

    public bool HasProfile => Profile.HasSegments;
    public IReadOnlyList<WorkoutProfileSegment> ProfileSegments => Profile.Segments;

    public string CardDurationText => FormatDuration(
        Profile.DurationSeconds ??
        (Model.End is not null && Model.End > Model.Start
            ? (int)Math.Round((Model.End.Value - Model.Start).TotalSeconds)
            : 0));

    public bool HasLoad => Profile.Load is not null;
    public string LoadText => Profile.Load is null ? string.Empty : $"负荷 {Profile.Load}";

    public bool HasIntensity => Profile.IntensityPercent is not null;
    public string IntensityText => Profile.IntensityPercent is null
        ? string.Empty
        : $"{Profile.IntensityPercent}%";

    public string IntensityColorHex => Profile.IntensityPercent switch
    {
        >= 90 => "#FF6B5E",
        >= 80 => "#FF9A4D",
        _ => "#F5C451",
    };

    public string TimeAndDuration => Model.IsAllDay
        ? "全天"
        : string.IsNullOrWhiteSpace(DurationText)
            ? TimeText
            : $"{TimeText} · {DurationText}";

    public IReadOnlyList<IntervalsMetaItem> MetaItems
    {
        get
        {
            var items = new List<IntervalsMetaItem>
            {
                new("UID", Model.Uid),
            };
            if (!string.IsNullOrWhiteSpace(Model.Status))
            {
                items.Add(new("状态", Model.Status));
            }

            if (!string.IsNullOrWhiteSpace(Model.Location))
            {
                items.Add(new("地点", Model.Location));
            }

            if (!string.IsNullOrWhiteSpace(Model.Url))
            {
                items.Add(new("链接", Model.Url));
            }

            if (Model.LastModified is not null)
            {
                items.Add(new(
                    "最后修改",
                    Model.LastModified.Value.ToLocalTime().ToString(
                        "yyyy-MM-dd HH:mm",
                        CultureInfo.CurrentCulture)));
            }

            foreach (var field in Model.ExtraFields)
            {
                items.Add(new IntervalsMetaItem(field.Key, field.Value));
            }

            return items;
        }
    }

    private static string CleanSummary(string summary)
    {
        var text = summary.Trim();
        if (text.StartsWith("Bike:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[5..].Trim();
        }

        text = SummaryLeadingDurationRegex.Replace(text, string.Empty).Trim();
        return text.Length == 0 ? summary : text;
    }

    private static string FormatDuration(int totalSeconds)
    {
        if (totalSeconds <= 0)
        {
            return string.Empty;
        }

        var hours = totalSeconds / 3600;
        var minutes = totalSeconds % 3600 / 60;
        return hours > 0 ? $"{hours}h{minutes:00}m" : $"{minutes}m";
    }
}

public sealed record IntervalsMetaItem(string Label, string Value);
