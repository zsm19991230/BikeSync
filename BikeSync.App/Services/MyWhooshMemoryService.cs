using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using BikeSync.Core.Models;
using Microsoft.Diagnostics.Runtime;
using Microsoft.Extensions.Logging;

namespace BikeSync.App.Services;

/// <summary>
/// Reads live ride data from the running MyWhoosh process.
/// Sensors (power/cadence/speed/heart rate) are located through the managed
/// heap of MyWhoosh's connectivity module, then polled with raw memory reads.
/// Workout progress is read from the game's workout state object, so timers and
/// pauses match the game exactly. This is a read-only, best-effort integration:
/// a MyWhoosh update can change the internal layout.
/// </summary>
public sealed class MyWhooshMemoryService : IDisposable
{
    private const string SensorTypeName = "BluetoothDevice.BluetoothSensor";
    private const int SensorRefreshSeconds = 60;

    private readonly ILogger<MyWhooshMemoryService> _logger;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private DataTarget? _target;
    private ClrRuntime? _runtime;
    private List<SensorHandle> _sensors = new();
    private long _workoutAddress;
    private MyWhooshWorkoutInfo? _workout;
    private MyWhooshLiveMetrics _metrics = MyWhooshLiveMetrics.Empty;
    private string? _error;
    private bool _attached;

    public MyWhooshMemoryService(ILogger<MyWhooshMemoryService> logger)
    {
        _logger = logger;
    }

    /// <summary>Raised whenever metrics, workout state or the connection status changes.</summary>
    public event EventHandler? Changed;

    public MyWhooshLiveMetrics Metrics => _metrics;

    public MyWhooshWorkoutInfo? Workout => _workout;

    public bool IsAttached => _attached;

    public string? Error => _error;

    public async Task StartAsync()
    {
        if (_pollTask is { IsCompleted: false })
        {
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _pollTask = Task.Run(() => RunAsync(token), token);
        await Task.CompletedTask;
    }

    public void Stop()
    {
        _cts?.Cancel();
        DetachClr();
        _attached = false;
        _error = null;
        RaiseChanged();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var sensorRefreshAt = DateTimeOffset.MinValue;
        var workoutScanAt = DateTimeOffset.MinValue;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!_attached || DateTimeOffset.Now >= sensorRefreshAt)
                {
                    if (!TryAttach())
                    {
                        RaiseChanged();
                        await DelayAsync(cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    sensorRefreshAt = DateTimeOffset.Now.AddSeconds(SensorRefreshSeconds);
                }

                ReadSensors();
                RaiseChanged();

                if (_workoutAddress == 0 && DateTimeOffset.Now >= workoutScanAt)
                {
                    var found = ScanWorkoutState(cancellationToken);
                    if (found != 0)
                    {
                        _workoutAddress = found;
                        _logger.LogInformation("MyWhoosh workout state found at {Address:X}.", found);
                    }
                    else
                    {
                        // Retry later instead of scanning every second.
                        workoutScanAt = DateTimeOffset.Now.AddSeconds(30);
                    }
                }

                if (!ReadWorkout())
                {
                    _workoutAddress = 0;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Reading MyWhoosh memory failed.");
                _attached = false;
            }

            RaiseChanged();
            await DelayAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static Task DelayAsync(CancellationToken cancellationToken) =>
        Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);

    /// <summary>Attaches CLRMD and resolves the live sensor objects and field offsets.</summary>
    private bool TryAttach()
    {
        ResetClr();

        var process = Process.GetProcessesByName("MyWhoosh")
            .FirstOrDefault(p => p.MainWindowHandle != 0)
            ?? Process.GetProcessesByName("MyWhoosh").FirstOrDefault();
        if (process is null)
        {
            _attached = false;
            _error = "未找到 MyWhoosh，请先启动游戏并进入骑行。";
            return false;
        }

        try
        {
            if (_handle == IntPtr.Zero)
            {
                _handle = OpenProcess(0x0410, false, process.Id);
                if (_handle == IntPtr.Zero)
                {
                    _error = "无法打开 MyWhoosh 进程，请尝试以管理员身份运行 BikeSync。";
                    return false;
                }
            }

            _target = DataTarget.AttachToProcess(process.Id, suspend: false);
            if (_target.ClrVersions.Length == 0)
            {
                _error = "MyWhoosh 的托管运行时尚未就绪，请进入骑行后重试。";
                return false;
            }

            _runtime = _target.ClrVersions[0].CreateRuntime();
            _sensors = EnumerateSensors(_runtime);
            if (_sensors.Count == 0)
            {
                _error = "MyWhoosh 还没有连接传感器，请先在游戏里连接骑行台和心率带。";
                return false;
            }

            _attached = true;
            _error = null;
            _logger.LogInformation("Attached to MyWhoosh with {Count} sensors.", _sensors.Count);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Attaching to MyWhoosh failed.");
            _error = "读取 MyWhoosh 失败：" + ex.Message;
            DetachClr();
            return false;
        }
    }

    private static List<SensorHandle> EnumerateSensors(ClrRuntime runtime)
    {
        var result = new List<SensorHandle>();
        foreach (var obj in runtime.Heap.EnumerateObjects())
        {
            var type = obj.Type;
            if (type?.Name != SensorTypeName)
            {
                continue;
            }

            var connectedField = type.GetFieldByName("isConnected");
            if (connectedField is null || !connectedField.Read<bool>(obj.Address, false))
            {
                continue;
            }

            var nameField = type.GetFieldByName("sensorName");
            var name = nameField?.ReadString(obj.Address, false) ?? "传感器";
            var power = type.GetFieldByName("Power");
            var cadence = type.GetFieldByName("Cadence");
            var heart = type.GetFieldByName("Heart");
            var speed = type.GetFieldByName("Speed");
            if (power is null || cadence is null || heart is null || speed is null)
            {
                continue;
            }

            result.Add(new SensorHandle(
                name,
                obj.Address,
                power,
                cadence,
                heart,
                speed,
                connectedField));
        }

        return result;
    }

    private void ReadSensors()
    {
        if (_sensors.Count == 0)
        {
            return;
        }

        int power = 0, cadence = 0, heart = 0;
        double speed = 0;
        var ok = false;

        foreach (var sensor in _sensors)
        {
            try
            {
                if (!sensor.Connected.Read<bool>(sensor.Address, false))
                {
                    continue;
                }

                var p = sensor.Power.Read<long>(sensor.Address, false);
                var c = sensor.Cadence.Read<long>(sensor.Address, false);
                var h = sensor.Heart.Read<long>(sensor.Address, false);
                var v = sensor.Speed.Read<float>(sensor.Address, false);

                ok = true;
                power = Math.Max(power, (int)Math.Clamp(p, 0, 3000));
                cadence = Math.Max(cadence, (int)Math.Clamp(c, 0, 300));
                heart = Math.Max(heart, (int)Math.Clamp(h, 0, 260));
                speed = Math.Max(speed, Math.Clamp(v, 0, 150));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Reading sensor {Name} failed.", sensor.Name);
                _attached = false;
                return;
            }
        }

        if (!ok)
        {
            return;
        }

        _metrics = new MyWhooshLiveMetrics(power, cadence, speed, heart, DateTimeOffset.Now);
    }

    /// <summary>Reads the workout timer fields; returns false when the object moved or ended.</summary>
    private bool ReadWorkout()
    {
        if (_workoutAddress == 0)
        {
            return false;
        }

        var address = (ulong)_workoutAddress;
        if (!TryReadSingle(address, out var totalRemaining) ||
            !TryReadSingle(address + 4, out var stepRemaining) ||
            !TryReadSingle(address + 8, out var stepDuration))
        {
            return false;
        }

        if (totalRemaining is < 0 or > 24 * 3600 ||
            stepDuration is < 1 or > 7200 ||
            stepRemaining < -1 || stepRemaining > stepDuration + 2)
        {
            return false;
        }

        if (!TryReadInt32(address + 100, out var totalSeconds) || totalSeconds is < 10 or > 24 * 3600)
        {
            return false;
        }

        if (!TryReadInt32(address + 136, out var stepCount) || stepCount is < 1 or > 100)
        {
            return false;
        }

        if (!TryReadPointer(address + 152, out var stepsPointer) || stepsPointer == 0)
        {
            return false;
        }

        var steps = new List<MyWhooshWorkoutStep>(stepCount);
        for (var i = 0; i < stepCount; i++)
        {
            var stepAddress = stepsPointer + (ulong)(i * 72);
            if (!TryReadSingle(stepAddress + 40, out var fraction) ||
                !TryReadInt32(stepAddress + 52, out var seconds) ||
                !float.IsFinite(fraction) || fraction is < 0.1f or > 3f ||
                seconds is < 1 or > 7200)
            {
                return false;
            }

            steps.Add(new MyWhooshWorkoutStep(i + 1, Math.Round(fraction, 3), seconds));
        }

        var name = ReadStringPointer(address + 48) ?? "MyWhoosh 课程";
        var elapsed = Math.Max(0, totalSeconds - totalRemaining);
        var index = 0;
        var cumulative = 0d;
        foreach (var step in steps)
        {
            if (elapsed < cumulative + step.Seconds)
            {
                break;
            }

            cumulative += step.Seconds;
            index++;
        }

        index = Math.Clamp(index, 0, steps.Count - 1);
        _workout = new MyWhooshWorkoutInfo(
            name.Trim(),
            totalSeconds,
            steps,
            totalRemaining,
            stepRemaining,
            stepDuration,
            index,
            DateTimeOffset.Now);
        return true;
    }

    /// <summary>
    /// Scans committed memory for the workout state signature:
    /// [totalRemaining, stepRemaining, stepDuration] floats, name pointer at +48,
    /// total seconds at +100, step count at +136 and the step array at +152.
    /// </summary>
    private long ScanWorkoutState(CancellationToken cancellationToken)
    {
        if (_handle == IntPtr.Zero)
        {
            return 0;
        }

        var open = _handle;
        try
        {
            var buffer = new byte[4 * 1024 * 1024];
            long address = 0;
            while (address < 0x7FFFFFFF0000L)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (VirtualQueryEx(open, (IntPtr)address, out var info, (IntPtr)Marshal.SizeOf<MemoryBasicInformation64>()) == 0)
                {
                    address += 0x10000;
                    continue;
                }

                var size = (long)info.RegionSize;
                if (info.State == 0x1000 && info.Type == 0x20000 && info.Protect != 0x01 && (info.Protect & 0x100) == 0)
                {
                    long cursor = 0;
                    while (cursor < size)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var toRead = (int)Math.Min(buffer.Length, size - cursor);
                        if (!ReadProcessMemory(open, (IntPtr)(address + cursor), buffer, (IntPtr)toRead, out var read) ||
                            read == IntPtr.Zero)
                        {
                            cursor += toRead;
                            continue;
                        }

                        var got = (int)read;
                        var found = MatchWorkoutState(buffer.AsSpan(0, got), address + cursor);
                        if (found != 0)
                        {
                            return found;
                        }

                        cursor += got;
                    }
                }

                address += size;
            }
        }
        finally
        {
            // The process handle is owned by the service and closed in DetachClr.
        }

        return 0;
    }

    private long MatchWorkoutState(ReadOnlySpan<byte> data, long baseAddress)
    {
        for (var i = 0; i + 200 <= data.Length; i += 4)
        {
            var totalRemaining = BitConverter.ToSingle(data.Slice(i, 4));
            var stepRemaining = BitConverter.ToSingle(data.Slice(i + 4, 4));
            var stepDuration = BitConverter.ToSingle(data.Slice(i + 8, 4));
            if (!float.IsFinite(totalRemaining) || !float.IsFinite(stepRemaining) || !float.IsFinite(stepDuration) ||
                stepDuration is < 20 or > 3600 ||
                stepRemaining < -0.5f || stepRemaining > stepDuration + 1 ||
                totalRemaining < stepRemaining - 1 || totalRemaining > 24 * 3600)
            {
                continue;
            }

            var total = BitConverter.ToInt32(data.Slice(i + 100, 4));
            var stepCount = BitConverter.ToInt32(data.Slice(i + 136, 4));
            var stepsPointer = BitConverter.ToInt64(data.Slice(i + 152, 8));
            var arrayCount = BitConverter.ToInt32(data.Slice(i + 160, 4));
            if (total is < 10 or > 24 * 3600 || stepCount is < 1 or > 100 ||
                arrayCount != stepCount || stepsPointer is < 0x10000 or > 0x7FFFFFFF0000L)
            {
                continue;
            }

            var name = ReadStringPointer((ulong)(baseAddress + i + 48));
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var stepsValid = true;
            var sum = 0;
            for (var s = 0; s < stepCount; s++)
            {
                if (!TryReadSingle((ulong)stepsPointer + (ulong)(s * 72) + 40, out var fraction) ||
                    !TryReadInt32((ulong)stepsPointer + (ulong)(s * 72) + 52, out var seconds) ||
                    !float.IsFinite(fraction) || fraction is < 0.1f or > 3f ||
                    seconds is < 1 or > 7200)
                {
                    stepsValid = false;
                    break;
                }

                sum += seconds;
            }

            if (stepsValid && Math.Abs(sum - total) <= 2)
            {
                return baseAddress + i;
            }
        }

        return 0;
    }

    private string? ReadStringPointer(ulong pointerAddress)
    {
        if (!TryReadPointer(pointerAddress, out var buffer) || buffer == 0)
        {
            return null;
        }

        if (!TryReadInt32(pointerAddress + 8, out var length) || length is < 1 or > 120)
        {
            return null;
        }

        var bytes = new byte[Math.Min(length * 2, 240)];
        if (!ReadProcessMemory(_handle, (IntPtr)buffer, bytes, (IntPtr)bytes.Length, out _))
        {
            return null;
        }

        var text = Encoding.Unicode.GetString(bytes).TrimEnd('\0', ' ');
        return text.Length == 0 || text.Any(char.IsControl) ? null : text;
    }

    private IntPtr _handle;

    private bool TryReadInt32(ulong address, out int value)
    {
        var buffer = new byte[4];
        if (ReadProcessMemory(_handle, (IntPtr)address, buffer, (IntPtr)4, out _))
        {
            value = BitConverter.ToInt32(buffer);
            return true;
        }

        value = 0;
        return false;
    }

    private bool TryReadSingle(ulong address, out float value)
    {
        var buffer = new byte[4];
        if (ReadProcessMemory(_handle, (IntPtr)address, buffer, (IntPtr)4, out _))
        {
            value = BitConverter.ToSingle(buffer);
            return true;
        }

        value = 0;
        return false;
    }

    private bool TryReadPointer(ulong address, out ulong value)
    {
        var buffer = new byte[8];
        if (ReadProcessMemory(_handle, (IntPtr)address, buffer, (IntPtr)8, out _))
        {
            value = BitConverter.ToUInt64(buffer);
            return true;
        }

        value = 0;
        return false;
    }

    private void ResetClr()
    {
        try
        {
            _target?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Disposing the CLR target failed.");
        }

        _target = null;
        _runtime = null;
        _sensors.Clear();
    }

    private void DetachClr()
    {
        ResetClr();
        _workoutAddress = 0;
        _workout = null;
        CloseHandleQuietly();
    }

    private void CloseHandleQuietly()
    {
        if (_handle != IntPtr.Zero)
        {
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        DetachClr();
    }

    private sealed record SensorHandle(
        string Name,
        ulong Address,
        ClrInstanceField Power,
        ClrInstanceField Cadence,
        ClrInstanceField Heart,
        ClrInstanceField Speed,
        ClrInstanceField Connected);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation64
    {
        public ulong BaseAddress;
        public ulong AllocationBase;
        public uint AllocationProtect;
        public uint Alignment1;
        public ulong RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
        public uint Alignment2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int VirtualQueryEx(IntPtr process, IntPtr address, out MemoryBasicInformation64 info, IntPtr length);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
