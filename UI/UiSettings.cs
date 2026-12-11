using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using FanPilot.Service;
using Microsoft.Win32;

namespace FanPilot.UI;

/// <summary>Window preferences, per user.</summary>
internal sealed class UiSettings
{
    /// <summary>Off: closing the window exits the app and the fans go back to ASUS control.</summary>
    public bool KeepInTray { get; set; } = false;

    static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FanPilot", "ui.json");

    public static UiSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(FilePath)) ?? new UiSettings();
        }
        catch { }
        return new UiSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch { }
    }

    public static string ModelName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            var family = (key?.GetValue("SystemFamily") as string ?? "").Replace("ASUS ", "").Trim();
            var board = (key?.GetValue("BaseBoardProduct") as string ?? "").Trim();
            return string.Join(" · ", new[] { family, board }.Where(s => s.Length > 0));
        }
        catch { return ""; }
    }
}

/// <summary>Is this an ASUS laptop, and is MyASUS's "ASUS System Analysis" service (which talks to the fans) installed?</summary>
internal static class SystemCheck
{
    public static readonly string Manufacturer = Read("SystemManufacturer");

    public static bool IsAsus => Manufacturer.Contains("ASUS", StringComparison.OrdinalIgnoreCase);

    public static bool HasMyAsusService
    {
        get
        {
            try
            {
                using var sc = new System.ServiceProcess.ServiceController("ASUSSystemAnalysis");
                _ = sc.Status;
                return true;
            }
            catch { return false; }
        }
    }

    static string Read(string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            return (key?.GetValue(name) as string ?? "").Trim();
        }
        catch { return ""; }
    }
}

/// <summary>"Start with Windows": a per user Run entry that opens FanPilot straight to the tray.</summary>
internal static class Startup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "FanPilot";

    static string ExePath => File.Exists(Installer.InstalledExe) ? Installer.InstalledExe : Environment.ProcessPath!;

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(Name) is string;
    }

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) key.SetValue(Name, $"\"{ExePath}\" --tray");
            else key.DeleteValue(Name, false);
        }
        catch { }
    }
}
