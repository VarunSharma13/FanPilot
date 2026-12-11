using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Threading;
using FanPilot.Native;
using Microsoft.Win32;

namespace FanPilot.Service;

/// <summary>
/// All calls into the ASUS library. Used only from the control loop's single thread.
/// Each call takes about 120 ms, so the code avoids calls it doesn't need.
/// </summary>
internal sealed class FanHardware : IDisposable
{
    const string AsusServiceName = "ASUSSystemAnalysis";
    const int SensorRetryTicks = 30;

    AsusLib? lib;
    int tick;
    int gpuMisses;

    public int FanCount { get; private set; }
    /// <summary>Why the fans can't be reached, in words for the window. Null once Init succeeds.</summary>
    public string? Problem { get; private set; }
    /// <summary>Which ASUS library is in use, e.g. "1.1.4 (MyASUS)".</summary>
    public string? LibraryInfo { get; private set; }

    bool quiet;

    /// <summary>Same as Init, without writing to the log (for the repeated retries).</summary>
    public bool InitQuiet()
    {
        quiet = true;
        try { return Init(); }
        finally { quiet = false; }
    }

    /// <summary>Finds an ASUS library that answers and reports at least one fan.</summary>
    public bool Init()
    {
        Close();
        var tried = new List<string>();
        foreach (var path in CandidatePaths())
        {
            var candidate = AsusLib.TryLoad(path, out var why);
            if (candidate == null)
            {
                tried.Add($"{path}: {why}");
                continue;
            }
            int fans;
            try
            {
                candidate.Initialize();
                fans = candidate.FanCounts();
            }
            catch (Exception ex)
            {
                tried.Add($"{path}: {ex.Message}");
                candidate.Dispose();
                continue;
            }
            if (fans is >= 1 and <= 4)
            {
                lib = candidate;
                FanCount = fans;
                LibraryInfo = $"{candidate.Version} ({(path.Contains("DriverStore", StringComparison.OrdinalIgnoreCase) ? "MyASUS" : "local copy")})";
                Problem = null;
                Log.Write($"Using ASUS library {path} v{candidate.Version}, {fans} fans");
                return true;
            }
            tried.Add($"{path}: fan count {fans}");
            try { candidate.Shutdown(); } catch { }
            candidate.Dispose();
        }

        Problem = Explain(tried.Count);
        if (!quiet) Log.Write("No usable ASUS library. " + (tried.Count == 0 ? "No candidates found." : string.Join(" | ", tried)));
        return false;
    }

    /// <summary>
    /// The library from the running "ASUS System Analysis" service first (it matches the installed driver),
    /// then any other copy in the driver store, newest first, then one placed next to FanPilot.
    /// </summary>
    static IEnumerable<string> CandidatePaths()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        void Add(string? p)
        {
            if (p != null && File.Exists(p) && seen.Add(Path.GetFullPath(p))) list.Add(p);
        }

        Add(ServiceFolder() is string dir ? Path.Combine(dir, "AsusWinIO64.dll") : null);

        try
        {
            var store = Path.Combine(Environment.SystemDirectory, "DriverStore", "FileRepository");
            var copies = Directory.EnumerateDirectories(store, "asussci*")
                .SelectMany(d => SafeFind(d, "AsusWinIO64.dll"))
                .OrderByDescending(FileVersion);
            foreach (var c in copies) Add(c);
        }
        catch { }

        Add(Path.Combine(AppContext.BaseDirectory, "AsusWinIO64.dll"));
        return list;
    }

    static string? ServiceFolder()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{AsusServiceName}");
            var image = (key?.GetValue("ImagePath") as string)?.Trim().Trim('"');
            if (string.IsNullOrEmpty(image)) return null;
            if (image.StartsWith(@"\??\")) image = image[4..];
            return Path.GetDirectoryName(Environment.ExpandEnvironmentVariables(image));
        }
        catch { return null; }
    }

    static IEnumerable<string> SafeFind(string dir, string name)
    {
        try { return Directory.GetFiles(dir, name, SearchOption.AllDirectories); }
        catch { return Array.Empty<string>(); }
    }

    static Version FileVersion(string path)
    {
        try { return Version.TryParse(FileVersionInfo.GetVersionInfo(path).FileVersion, out var v) ? v : new Version(0, 0); }
        catch { return new Version(0, 0); }
    }

    static string Explain(int candidatesTried)
    {
        ServiceControllerStatus? status = null;
        try
        {
            using var sc = new ServiceController(AsusServiceName);
            status = sc.Status;
        }
        catch { }

        if (status == null)
            return "FanPilot needs MyASUS: its \"ASUS System Analysis\" service is what talks to the fans. Install MyASUS from the Microsoft Store, restart the laptop, then open FanPilot again.";
        if (status != ServiceControllerStatus.Running)
            return "The \"ASUS System Analysis\" service (part of MyASUS) isn't running. Start it in Services, or reinstall MyASUS, then open FanPilot again.";
        if (candidatesTried == 0)
            return "MyASUS is installed but its fan library wasn't found. Update or reinstall MyASUS, then open FanPilot again.";
        return "This laptop's ASUS fan interface didn't respond. FanPilot works on ASUS laptops where the Fan Diagnosis test in MyASUS works.";
    }

    public void NextTick() => tick++;

    public int ReadRpm(int fan)
    {
        lib!.SetFanIndex((byte)fan);
        int rpm = lib.FanRpm();
        return rpm is >= 0 and < 20000 ? rpm : 0;
    }

    public int? ReadCpuTemp() => Valid(lib!.CpuTemperature()) ?? Valid(lib.CpuTemperatureAlt());

    /// <summary>
    /// Laptops without a dedicated GPU have no reading here; after a few misses it's only checked again
    /// every 30 ticks, so it doesn't cost two slow calls every second.
    /// </summary>
    public int? ReadGpuTemp()
    {
        if (gpuMisses >= 5 && tick % SensorRetryTicks != 0) return null;
        var t = Valid(lib!.GpuTemperature()) ?? Valid(lib.GpuTemperatureAlt());
        gpuMisses = t == null ? gpuMisses + 1 : 0;
        return t;
    }

    public double? ReadCpuPower()
    {
        ulong? mw = lib!.CpuPower();
        return mw is > 0 and < 250_000 ? mw.Value / 1000.0 : null;
    }

    /// <summary>The manual mode switch is only sent when needed: when taking a fan over, and on the periodic reassert.</summary>
    public void SetDuty(int fan, int percent, bool setManualMode)
    {
        percent = Math.Clamp(percent, 0, 100);
        lib!.SetFanIndex((byte)fan);
        if (setManualMode) lib.SetTestMode(true);
        lib.SetDuty((short)Math.Round(percent * 2.55));
        Thread.Sleep(10);
    }

    /// <summary>Hands the fan back to the laptop's firmware.</summary>
    public void Release(int fan)
    {
        lib!.SetFanIndex((byte)fan);
        lib.SetTestMode(false);
        lib.SetDuty(0);
        Thread.Sleep(10);
    }

    static int? Valid(ulong? t) => t is > 0 and < 125 ? (int)t.Value : null;

    void Close()
    {
        FanCount = 0;
        LibraryInfo = null;
        if (lib == null) return;
        try { lib.Shutdown(); } catch { }
        lib.Dispose();
        lib = null;
    }

    public void Dispose() => Close();
}
