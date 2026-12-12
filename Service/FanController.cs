using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using FanPilot.Core;

namespace FanPilot.Service;

/// <summary>
/// The control loop. Runs once a second while the app is open (or at once when a setting changes) on its own thread
/// and is the only code that touches the fans.
/// The fans follow FanPilot only while the app is open: it checks in every second, and when it exits,
/// or stops checking in, the fans go back to the laptop's own control.
/// Safety rules: never below MinDuty, back to the firmware if sensors fail or the loop stops.
/// </summary>
internal sealed class FanController
{
    const int TickMs = 1000;
    const int IdleCheckMs = 30000;
    const int ReassertSeconds = 10;
    const int RampDownPerTick = 3;
    const int SensorFailTicks = 5;
    const double SaveDelaySeconds = 1.5;
    const double LeaseSeconds = 5;

    readonly object gate = new();
    readonly ManualResetEvent stop = new(false);
    readonly AutoResetEvent wake = new(false);
    AppConfig config;
    StatusDto status;
    Thread? thread;
    volatile bool forceReapply;
    volatile bool configChanged;
    volatile bool releaseRequested;
    double? lastCurveTemp;
    int timingTicks = 3;

    FanHardware? hw;
    int?[] applied = Array.Empty<int?>();
    DateTime lastAssert = DateTime.MinValue;
    int sensorFails;
    bool saveDue;
    DateTime lastChange;
    long lastClientTicks;   // when the app last checked in (UTC ticks); 0 = app closed

    bool AppActive => (DateTime.UtcNow - new DateTime(Interlocked.Read(ref lastClientTicks), DateTimeKind.Utc)).TotalSeconds < LeaseSeconds;

    public FanController(AppConfig initial)
    {
        config = initial.Sanitize();
        status = new StatusDto { Ok = false, Error = "Starting…", Version = AppInfo.Version, Config = config };
    }

    public void Start()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "FanPilot control loop" };
        thread.Start();
    }

    public void Stop()
    {
        stop.Set();
        thread?.Join(8000);
        SaveIfDue(force: true);
    }

    public void ForceReapply()
    {
        forceReapply = true;
        wake.Set();
    }

    bool Sleep(int ms) => WaitHandle.WaitAny(new WaitHandle[] { stop, wake }, ms) == 0;

    void Run()
    {
        hw = new FanHardware();
        try
        {
            // Keep looking (MyASUS may be installed or started later), quietly: Init logs only its first few failures.
            int attempts = 0;
            while (true)
            {
                bool ok = attempts < 3 || attempts % 30 == 0 ? hw.Init() : hw.InitQuiet();
                if (ok) break;
                attempts++;
                Publish(err: hw.Problem);
                if (stop.WaitOne(10000)) return;
            }
            Log.Write($"Fan controller ready, {hw.FanCount} fans, library {hw.LibraryInfo}");
            applied = new int?[hw.FanCount];

            // If an earlier run ended without handing the fans back (a crash, a forced kill), the fans would
            // still be held at its last speed. Hand every fan back once, whatever this run thinks it holds.
            ReleaseAll();
            Log.Write("Fans handed back to firmware at start");

            bool idle = false;
            while (true)
            {
                if (!AppActive && applied.All(a => a == null))
                {
                    // The app is closed and the laptop runs its own fan control: nothing needs the readings,
                    // so the slow library calls stop until the app checks in again (its request wakes this at once).
                    if (!idle)
                    {
                        idle = true;
                        Publish();
                        Log.Write("App closed: sensor reads paused");
                    }
                    SaveIfDue(force: false);
                    bool savePending;
                    lock (gate) savePending = saveDue;
                    // A change made just before the app closed still gets written within SaveDelaySeconds.
                    if (Sleep(savePending ? TickMs : IdleCheckMs)) break;
                    continue;
                }
                idle = false;

                try { Tick(); }
                catch (Exception ex)
                {
                    Log.Write("Tick failed: " + ex);
                    Publish(err: "Control loop error: " + ex.Message);
                }
                SaveIfDue(force: false);
                if (Sleep(TickMs)) break;
            }
        }
        catch (Exception ex)
        {
            Log.Write("Control loop crashed: " + ex);
        }
        finally
        {
            try { ReleaseAll(); } catch (Exception ex) { Log.Write("Release on stop failed: " + ex.Message); }
            try { hw.Dispose(); } catch { }
            Log.Write("Control loop stopped, fans handed back to firmware");
        }
    }

    void Tick()
    {
        var h = hw!;
        h.NextTick();
        AppConfig cfg;
        lock (gate) cfg = config;
        bool reassert = forceReapply || (DateTime.UtcNow - lastAssert).TotalSeconds >= ReassertSeconds;
        forceReapply = false;

        // Every library call is slow (~120 ms), so a new setting is applied between reads, not after all of them.
        var sw = timingTicks > 0 ? Stopwatch.StartNew() : null;
        ApplyIfChanged();
        int? cpu = h.ReadCpuTemp();
        long tCpu = sw?.ElapsedMilliseconds ?? 0;
        ApplyIfChanged();
        int? gpu = h.ReadGpuTemp();
        long tGpu = sw?.ElapsedMilliseconds ?? 0;
        ApplyIfChanged();
        double? power = h.ReadCpuPower();
        long tPower = sw?.ElapsedMilliseconds ?? 0;
        int n = h.FanCount;
        var rpm = new int[n];
        for (int i = 0; i < n; i++)
        {
            ApplyIfChanged();
            rpm[i] = h.ReadRpm(i);
        }
        ApplyIfChanged();
        lock (gate) cfg = config;
        if (sw != null)
        {
            timingTicks--;
            Log.Write($"Read timings (ms, cumulative): cpu {tCpu}, gpu {tGpu}, power {tPower}, rpm {sw.ElapsedMilliseconds}");
        }

        sensorFails = cpu == null && gpu == null ? sensorFails + 1 : 0;
        bool sensorsLost = sensorFails >= SensorFailTicks;
        double? curveTemp = cpu == null && gpu == null ? null : Math.Max(cpu ?? 0, gpu ?? 0);
        if (curveTemp != null) lastCurveTemp = curveTemp;

        string? error = null;
        if (!AppActive || !cfg.Enabled)
        {
            // App closed (or stopped checking in), or fan control switched off: the laptop runs its own fan control.
            if (applied.Any(a => a != null))
            {
                ReleaseAll();
                Log.Write(cfg.Enabled ? "App closed: fans handed back to firmware" : "Fan control off: fans handed back to firmware");
            }
        }
        else if (sensorsLost)
        {
            error = "Temperature sensors stopped responding, so the fans were handed back to ASUS control.";
            if (applied.Any(a => a != null)) ReleaseAll();
        }
        else
        {
            ApplyTargets(cfg, curveTemp, reassert);
            if (reassert) lastAssert = DateTime.UtcNow;
        }

        Publish(error, cpu, gpu, power, rpm, curveTemp);
    }

    /// <summary>Applies a setting that arrived from the window, using the last temperature.</summary>
    void ApplyIfChanged()
    {
        if (releaseRequested)
        {
            releaseRequested = false;
            configChanged = false;
            if (applied.Any(a => a != null))
            {
                ReleaseAll();
                PublishDuty();
                Log.Write("App exited: fans handed back to firmware");
            }
            return;
        }
        if (!configChanged || !AppActive || sensorFails >= SensorFailTicks || lastCurveTemp == null) return;
        configChanged = false;
        AppConfig cfg;
        lock (gate) cfg = config;
        if (!cfg.Enabled)
        {
            if (applied.Any(a => a != null))
            {
                ReleaseAll();
                PublishDuty();
                Log.Write("Fan control switched off: fans handed back to firmware");
            }
            return;
        }
        ApplyTargets(cfg, lastCurveTemp, force: false, userEdit: true);
        PublishDuty();
    }

    /// <summary>
    /// force rewrites every fan, manual mode switch included (the periodic reassert).
    /// userEdit goes straight to the curve's value: the gentle slowdown is only for falling temperatures.
    /// </summary>
    void ApplyTargets(AppConfig cfg, double? curveTemp, bool force, bool userEdit = false)
    {
        for (int i = 0; i < hw!.FanCount; i++)
        {
            int target = cfg.Mode == ControlMode.Fixed ? cfg.FixedDuty
                : userEdit && curveTemp is double t ? cfg.Curve!.Evaluate(t)
                : CurveTarget(cfg, i, curveTemp);
            target = Math.Clamp(target, AppConfig.MinDuty, 100);
            if (applied[i] != target || force)
            {
                hw.SetDuty(i, target, setManualMode: force || applied[i] == null);
                applied[i] = target;
            }
        }
    }

    void PublishDuty()
    {
        lock (gate)
        {
            var s = status;
            status = new StatusDto
            {
                Ok = s.Ok, Error = s.Error, Version = s.Version, Library = s.Library, FanCount = s.FanCount,
                CpuTemp = s.CpuTemp, GpuTemp = s.GpuTemp, CpuPower = s.CpuPower, Rpm = s.Rpm,
                CurveTemp = s.CurveTemp, Duty = applied.ToArray(), Config = config,
            };
        }
    }

    int CurveTarget(AppConfig cfg, int fan, double? temp)
    {
        if (temp is not double t) return 100;
        var curve = cfg.Curve!;
        int up = curve.Evaluate(t);
        int current = applied[fan] ?? up;
        if (up >= current) return up;                       // heating up: respond at once
        int down = curve.Evaluate(t + cfg.Hysteresis);      // cooling: wait for a few degrees of margin
        return down < current ? Math.Max(down, current - RampDownPerTick) : current;
    }

    void ReleaseAll()
    {
        if (hw == null) return;
        for (int i = 0; i < applied.Length; i++)
        {
            hw.Release(i);
            applied[i] = null;
        }
    }

    void SaveIfDue(bool force)
    {
        AppConfig? toSave = null;
        lock (gate)
        {
            if (saveDue && (force || (DateTime.UtcNow - lastChange).TotalSeconds >= SaveDelaySeconds))
            {
                saveDue = false;
                toSave = config;
            }
        }
        if (toSave != null)
        {
            ConfigStore.Save(toSave);
            Log.Write($"Saved: mode {toSave.Mode}, fixed {toSave.FixedDuty}%");
        }
    }

    void Publish(string? err = null, int? cpu = null, int? gpu = null, double? power = null, int[]? rpm = null, double? curveTemp = null)
    {
        lock (gate)
        {
            status = new StatusDto
            {
                Ok = err == null,
                Error = err,
                Version = AppInfo.Version,
                Library = hw?.LibraryInfo,
                FanCount = hw?.FanCount ?? 0,
                CpuTemp = cpu,
                GpuTemp = gpu,
                CpuPower = power,
                Rpm = rpm ?? Array.Empty<int>(),
                Duty = applied.ToArray(),
                CurveTemp = curveTemp,
                Config = config,
            };
        }
    }

    /// <summary>Handles one request line from the window and returns one response line.</summary>
    public string HandleRequest(string line)
    {
        try
        {
            var req = JsonSerializer.Deserialize<IpcRequest>(line, Json.Options) ?? new IpcRequest();
            if (req.Cmd == "open")
            {
                // The app just launched: fan control always starts off, so nothing is applied until the switch is turned on.
                lock (gate)
                {
                    if (config.Enabled)
                    {
                        var c = config.Clone();
                        c.Enabled = false;
                        config = c;
                        status.Config = c;
                        saveDue = true;
                        lastChange = DateTime.UtcNow;
                    }
                }
            }
            if (req.Cmd == "release")
            {
                // The app is exiting: hand the fans back now instead of waiting for the app to stop checking in.
                Interlocked.Exchange(ref lastClientTicks, 0);
                releaseRequested = true;
                wake.Set();
            }
            else
            {
                bool wasActive = AppActive;
                Interlocked.Exchange(ref lastClientTicks, DateTime.UtcNow.Ticks);
                if (!wasActive)
                {
                    // App just opened: take the fans over straight away, not at the next tick.
                    releaseRequested = false;
                    configChanged = true;
                    wake.Set();
                }
            }
            if (req.Cmd == "set" && req.Config != null)
            {
                var c = req.Config.Sanitize();
                lock (gate)
                {
                    config = c;
                    status.Config = c;
                    saveDue = true;
                    lastChange = DateTime.UtcNow;
                }
                configChanged = true;
                wake.Set();   // apply now rather than at the next tick
            }
            StatusDto s;
            lock (gate) s = status;
            return JsonSerializer.Serialize(s, Json.Options);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new StatusDto { Ok = false, Error = "Bad request: " + ex.Message, Version = AppInfo.Version }, Json.Options);
        }
    }
}
