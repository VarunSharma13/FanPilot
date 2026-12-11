using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FanPilot.Core;

/// <summary>Auto is only read from configs written by version 1.0; it becomes Curve.</summary>
public enum ControlMode { Auto, Curve, Fixed }

public sealed class CurvePoint
{
    public int Temp { get; set; }
    public int Duty { get; set; }

    public CurvePoint() { }
    public CurvePoint(int temp, int duty) { Temp = temp; Duty = duty; }
}

public sealed class FanCurve
{
    public List<CurvePoint> Points { get; set; } = new();

    public FanCurve Clone() => new() { Points = Points.Select(p => new CurvePoint(p.Temp, p.Duty)).ToList() };

    /// <summary>Duty in percent for a temperature, by straight lines between points, flat past either end.</summary>
    public int Evaluate(double temp)
    {
        if (Points.Count == 0) return 100;
        if (temp <= Points[0].Temp) return Points[0].Duty;
        for (int i = 1; i < Points.Count; i++)
        {
            var b = Points[i];
            if (temp <= b.Temp)
            {
                var a = Points[i - 1];
                double f = (temp - a.Temp) / (b.Temp - a.Temp);
                return (int)Math.Round(a.Duty + f * (b.Duty - a.Duty));
            }
        }
        return Points[^1].Duty;
    }
}

public sealed class AppConfig
{
    /// <summary>The fans are never driven below this.</summary>
    public const int MinDuty = 20;
    public const int TempMin = 20;
    public const int TempMax = 100;
    public const int MaxPoints = 8;
    public const int MinPoints = 3;

    /// <summary>Off: the laptop's own fan control runs, even while the app is open.</summary>
    public bool Enabled { get; set; } = true;
    public ControlMode Mode { get; set; } = ControlMode.Curve;
    /// <summary>One curve for both fans, following the hotter of CPU and GPU.</summary>
    public FanCurve? Curve { get; set; }
    public int FixedDuty { get; set; } = 60;
    public int Hysteresis { get; set; } = 3;

    /// <summary>Version 1.0 kept a curve per fan; only read, to carry the first one over.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<FanCurve>? Curves { get; set; }

    public static AppConfig CreateDefault() => new() { Curve = Presets.Balanced() };

    public AppConfig Clone() => new()
    {
        Enabled = Enabled,
        Mode = Mode,
        Curve = Curve?.Clone(),
        FixedDuty = FixedDuty,
        Hysteresis = Hysteresis,
    };

    /// <summary>Clamps every value into a safe range, so a bad or hand edited config can never drive the fans wrongly.</summary>
    public AppConfig Sanitize()
    {
        var c = Clone();
        if (c.Curve == null && Curves is { Count: > 0 } old && old[0] != null) c.Curve = old[0].Clone();
        if (c.Mode != ControlMode.Fixed) c.Mode = ControlMode.Curve;
        c.Curve = SanitizeCurve(c.Curve);
        c.FixedDuty = Math.Clamp(c.FixedDuty, MinDuty, 100);
        c.Hysteresis = Math.Clamp(c.Hysteresis, 0, 10);
        return c;
    }

    static FanCurve SanitizeCurve(FanCurve? curve)
    {
        var pts = (curve?.Points ?? new())
            .Where(p => p != null)
            .Select(p => new CurvePoint(Math.Clamp(p.Temp, TempMin, TempMax), Math.Clamp(p.Duty, MinDuty, 100)))
            .OrderBy(p => p.Temp)
            .ToList();
        var clean = new List<CurvePoint>();
        foreach (var p in pts)
            if (clean.Count == 0 || p.Temp > clean[^1].Temp) clean.Add(p);
        if (clean.Count < 2 || clean.Count > MaxPoints) return Presets.Balanced();
        return new FanCurve { Points = clean };
    }
}

public static class Presets
{
    public static FanCurve Quiet() => Make((45, 20), (55, 25), (65, 35), (75, 50), (85, 75), (92, 100));
    public static FanCurve Balanced() => Make((40, 25), (55, 35), (65, 50), (75, 65), (82, 85), (90, 100));
    public static FanCurve Cool() => Make((40, 40), (55, 55), (65, 70), (72, 85), (80, 100), (90, 100));

    static FanCurve Make(params (int t, int d)[] p) => new() { Points = p.Select(x => new CurvePoint(x.t, x.d)).ToList() };
}

public sealed class StatusDto
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string Version { get; set; } = "";
    /// <summary>The ASUS library in use, e.g. "1.1.4 (MyASUS)".</summary>
    public string? Library { get; set; }
    public int FanCount { get; set; }
    public int? CpuTemp { get; set; }
    public int? GpuTemp { get; set; }
    public double? CpuPower { get; set; }
    public int[] Rpm { get; set; } = Array.Empty<int>();
    /// <summary>Duty FanPilot has set per fan, or null where the firmware is in control.</summary>
    public int?[] Duty { get; set; } = Array.Empty<int?>();
    /// <summary>The temperature the curve is following: the hotter of CPU and GPU.</summary>
    public double? CurveTemp { get; set; }
    public AppConfig Config { get; set; } = AppConfig.CreateDefault();
}

public sealed class IpcRequest
{
    public string Cmd { get; set; } = "status";
    public AppConfig? Config { get; set; }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false,
    };

    public static readonly JsonSerializerOptions Indented = new()
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = true,
    };
}

public static class AppInfo
{
    public static string Version =>
        typeof(AppInfo).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";
}
