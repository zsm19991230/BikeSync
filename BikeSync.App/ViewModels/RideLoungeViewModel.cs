using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using BikeSync.App.Services;
using BikeSync.Core.Models;
using BikeSync.Core.Providers;
using BikeSync.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace BikeSync.App.ViewModels;

/// <summary>One row of the workout interval list.</summary>
public sealed partial class WorkoutStepRowViewModel : ObservableObject
{
    public required int Number { get; init; }
    public required double FtpFraction { get; init; }
    public required int Seconds { get; init; }
    public required int TargetWatts { get; init; }

    [ObservableProperty]
    private bool _isCurrent;

    public string TargetText => TargetWatts > 0 ? $"{TargetWatts} W" : $"{FtpFraction * 100:0}% FTP";

    public string DurationText => Seconds >= 60 ? $"{Seconds / 60} min" : $"{Seconds} s";
}

/// <summary>
/// "边骑边刷" reads everything directly from the running MyWhoosh process:
/// live sensor values (power, cadence, speed, heart rate) and the loaded workout
/// (name, intervals, targets, timers). No OCR and no second sensor connection.
/// </summary>
public sealed partial class RideLoungeViewModel : ObservableObject, IPageAware
{
    private readonly MyWhooshMemoryService _memory;
    private readonly AppSession _session;
    private readonly AppSettingsService _settings;
    private readonly HttpClient _http;
    private readonly ILogger<RideLoungeViewModel> _logger;
    private readonly DispatcherTimer _timer;

    private MyWhooshWorkoutInfo? _workout;
    private double _ftp;
    private DateTimeOffset _lastSample = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastSpeedSample;
    private double _powerSum;
    private int _powerSamples;
    private double _heartSum;
    private int _heartSamples;
    private double _cadenceSum;
    private int _cadenceSamples;
    private double _maxPower;
    private double _distanceKm;
    private bool _started;

    public RideLoungeViewModel(
        MyWhooshMemoryService memory,
        AppSession session,
        AppSettingsService settings,
        HttpClient http,
        ILogger<RideLoungeViewModel> logger)
    {
        _memory = memory;
        _session = session;
        _settings = settings;
        _http = http;
        _logger = logger;
        _memory.Changed += OnMemoryChanged;

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _timer.Tick += (_, _) => RefreshClock();
        _timer.Start();
    }

    public ObservableCollection<WorkoutStepRowViewModel> Steps { get; } = new();

    [ObservableProperty]
    private string _powerText = "--";

    [ObservableProperty]
    private string _heartRateText = "--";

    [ObservableProperty]
    private string _cadenceText = "--";

    [ObservableProperty]
    private string _speedText = "--";

    [ObservableProperty]
    private string _durationText = "00:00:00";

    [ObservableProperty]
    private string _averagePowerText = "--";

    [ObservableProperty]
    private string _maxPowerText = "--";

    [ObservableProperty]
    private string _averageHeartRateText = "--";

    [ObservableProperty]
    private string _averageCadenceText = "--";

    [ObservableProperty]
    private string _distanceText = "0.00";

    [ObservableProperty]
    private string _workoutName = "等待 MyWhoosh 课程";

    [ObservableProperty]
    private string _workoutProgressText = "0/0";

    [ObservableProperty]
    private string _workoutTimeText = "00:00 / 00:00";

    [ObservableProperty]
    private string _currentTargetText = "--";

    [ObservableProperty]
    private string _currentRemainingText = "--:--";

    [ObservableProperty]
    private string _statusText = "正在连接 MyWhoosh…";

    [ObservableProperty]
    private string _ftpInput = string.Empty;

    [ObservableProperty]
    private bool _isConnected;

    public bool HasWorkout => Steps.Count > 0;

    public async Task OnNavigatedToAsync()
    {
        if (_ftp <= 0 && _settings.Current.MyWhooshFtpWatts > 0)
        {
            _ftp = _settings.Current.MyWhooshFtpWatts;
            FtpInput = _ftp.ToString("0");
        }

        if (!_started)
        {
            _started = true;
            _lastSample = DateTimeOffset.MinValue;
            _lastSpeedSample = null;
            await _memory.StartAsync();
        }

        _ = LoadFtpAsync();
    }

    [RelayCommand]
    private async Task ApplyFtpAsync()
    {
        if (!double.TryParse(FtpInput, out var ftp) || ftp is < 50 or > 1000)
        {
            return;
        }

        _ftp = ftp;
        _settings.Current.MyWhooshFtpWatts = ftp;
        await _settings.SaveAsync(_settings.Current);
        RebuildSteps(_workout);
        if (_workout is not null)
        {
            ApplyWorkout(_workout);
        }
    }

    private async Task LoadFtpAsync()
    {
        if (_ftp > 0)
        {
            return;
        }

        var account = _session.Accounts.FirstOrDefault(a =>
            a.Platform == PlatformId.MyWhoosh &&
            !string.IsNullOrWhiteSpace(a.AccessToken));
        if (account?.AccessToken is not { Length: > 0 } token)
        {
            return;
        }

        try
        {
            var api = new MyWhooshApi(_http);
            var profile = await api.GetProfileAsync(token, CancellationToken.None);
            if (profile.Ftp > 0)
            {
                _ftp = profile.Ftp;
                FtpInput = _ftp.ToString("0");
                _settings.Current.MyWhooshFtpWatts = _ftp;
                await _settings.SaveAsync(_settings.Current);
                RebuildSteps(_workout);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Loading the MyWhoosh FTP failed.");
        }
    }

    private void OnMemoryChanged(object? sender, EventArgs e) =>
        Dispatch(ApplySnapshot);

    private void ApplySnapshot()
    {
        IsConnected = _memory.IsAttached;
        if (!IsConnected)
        {
            StatusText = _memory.Error ?? "正在等待 MyWhoosh…";
        }
        else
        {
            StatusText = _ftp > 0
                ? "已连接 MyWhoosh · 直读游戏数据"
                : "已连接 MyWhoosh · 填写 FTP 显示目标瓦数";
        }

        var metrics = _memory.Metrics;
        if (metrics.UpdatedAt != _lastSample)
        {
            Accumulate(metrics);
            _lastSample = metrics.UpdatedAt;
        }

        PowerText = metrics.UpdatedAt == DateTimeOffset.MinValue ? "--" : metrics.PowerWatts.ToString();
        HeartRateText = metrics.UpdatedAt == DateTimeOffset.MinValue ? "--" : metrics.HeartRateBpm.ToString();
        CadenceText = metrics.UpdatedAt == DateTimeOffset.MinValue ? "--" : metrics.CadenceRpm.ToString();
        SpeedText = metrics.UpdatedAt == DateTimeOffset.MinValue ? "--" : metrics.SpeedKmh.ToString("0.0");

        ApplyWorkout(_memory.Workout);
    }

    private void Accumulate(MyWhooshLiveMetrics metrics)
    {
        _powerSum += metrics.PowerWatts;
        _powerSamples++;
        _heartSum += metrics.HeartRateBpm;
        _heartSamples++;
        _cadenceSum += metrics.CadenceRpm;
        _cadenceSamples++;
        _maxPower = Math.Max(_maxPower, metrics.PowerWatts);

        AveragePowerText = (_powerSum / _powerSamples).ToString("0");
        MaxPowerText = _maxPower.ToString("0");
        AverageHeartRateText = (_heartSum / _heartSamples).ToString("0");
        AverageCadenceText = (_cadenceSum / _cadenceSamples).ToString("0");

        if (_lastSpeedSample is { } last)
        {
            var seconds = (metrics.UpdatedAt - last).TotalSeconds;
            if (seconds is > 0 and < 10)
            {
                _distanceKm += metrics.SpeedKmh / 3600 * seconds;
                DistanceText = _distanceKm.ToString("0.00");
            }
        }

        _lastSpeedSample = metrics.UpdatedAt;
    }

    private void ApplyWorkout(MyWhooshWorkoutInfo? workout)
    {
        if (workout is null)
        {
            return;
        }

        var indexChanged = _workout?.CurrentStepIndex != workout.CurrentStepIndex ||
                           _workout?.Steps.Count != workout.Steps.Count;
        _workout = workout;

        WorkoutName = workout.Name;
        WorkoutProgressText = $"{workout.CompletedSteps}/{workout.Steps.Count}";
        WorkoutTimeText = $"{Format(workout.ElapsedSeconds)} / {Format(workout.TotalSeconds)}";

        var step = workout.Steps[Math.Clamp(workout.CurrentStepIndex, 0, workout.Steps.Count - 1)];
        var target = _ftp > 0 ? (int)Math.Round(step.FtpFraction * _ftp, MidpointRounding.AwayFromZero) : 0;
        CurrentTargetText = target > 0 ? $"{target} W" : $"{step.FtpFraction * 100:0}% FTP";
        CurrentRemainingText = Format(workout.StepRemainingSeconds);

        if (indexChanged || Steps.Count != workout.Steps.Count)
        {
            RebuildSteps(workout);
        }
        else if (Steps.Count > 0)
        {
            for (var i = 0; i < Steps.Count; i++)
            {
                Steps[i].IsCurrent = i == workout.CurrentStepIndex;
            }
        }
    }

    private void RebuildSteps(MyWhooshWorkoutInfo? workout)
    {
        workout ??= _workout;
        if (workout is null)
        {
            return;
        }

        Steps.Clear();
        foreach (var step in workout.Steps)
        {
            Steps.Add(new WorkoutStepRowViewModel
            {
                Number = step.Number,
                FtpFraction = step.FtpFraction,
                Seconds = step.Seconds,
                TargetWatts = _ftp > 0
                    ? (int)Math.Round(step.FtpFraction * _ftp, MidpointRounding.AwayFromZero)
                    : 0,
                IsCurrent = step.Number == workout.CurrentStepIndex + 1,
            });
        }

        OnPropertyChanged(nameof(HasWorkout));

        if (_ftp > 0 && workout.Steps.Count > 0)
        {
            var step = workout.Steps[Math.Clamp(workout.CurrentStepIndex, 0, workout.Steps.Count - 1)];
            CurrentTargetText = $"{(int)Math.Round(step.FtpFraction * _ftp, MidpointRounding.AwayFromZero)} W";
        }

        OnPropertyChanged(nameof(HasWorkout));
    }

    private void RefreshClock()
    {
        var metrics = _memory.Metrics;
        if (metrics.UpdatedAt != DateTimeOffset.MinValue &&
            DateTimeOffset.Now - metrics.UpdatedAt > TimeSpan.FromSeconds(5))
        {
            PowerText = "--";
            HeartRateText = "--";
            CadenceText = "--";
            SpeedText = "--";
        }
    }

    [RelayCommand]
    private void ResetSession()
    {
        _powerSum = 0;
        _powerSamples = 0;
        _heartSum = 0;
        _heartSamples = 0;
        _cadenceSum = 0;
        _cadenceSamples = 0;
        _maxPower = 0;
        _distanceKm = 0;
        _lastSpeedSample = null;
        AveragePowerText = "--";
        MaxPowerText = "--";
        AverageHeartRateText = "--";
        AverageCadenceText = "--";
        DistanceText = "0.00";
    }

    private static string Format(double seconds)
    {
        var total = (int)Math.Max(0, seconds);
        var hours = total / 3600;
        var minutes = total % 3600 / 60;
        var secs = total % 60;
        return hours > 0
            ? $"{hours}:{minutes:00}:{secs:00}"
            : $"{minutes:00}:{secs:00}";
    }

    private static void Dispatch(Action action)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(action);
        }
        else
        {
            action();
        }
    }
}
