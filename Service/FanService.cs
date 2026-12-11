using System;
using System.IO;
using System.ServiceProcess;
using System.Text.Json;
using System.Threading;
using FanPilot.Core;

namespace FanPilot.Service;

public sealed class FanService : ServiceBase
{
    FanController? controller;
    CancellationTokenSource? cts;

    public FanService()
    {
        ServiceName = Installer.ServiceName;
        CanStop = true;
        CanShutdown = true;
        CanHandlePowerEvent = true;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        Log.Write($"Service starting, v{AppInfo.Version}");
        cts = new CancellationTokenSource();
        controller = new FanController(ConfigStore.Load());
        controller.Start();
        new PipeServer(controller.HandleRequest).Start(cts.Token);
    }

    protected override void OnStop()
    {
        Log.Write("Service stopping");
        cts?.Cancel();
        controller?.Stop();
    }

    protected override void OnShutdown() => OnStop();

    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        // The firmware may take the fans back during sleep; put our settings back on wake.
        if (powerStatus is PowerBroadcastStatus.ResumeSuspend or PowerBroadcastStatus.ResumeAutomatic)
        {
            Log.Write("Resumed from sleep, reapplying");
            controller?.ForceReapply();
        }
        return true;
    }
}

internal static class Paths
{
    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FanPilot");
}

internal static class ConfigStore
{
    static string FilePath => Path.Combine(Paths.DataDir, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return (JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Json.Options) ?? AppConfig.CreateDefault()).Sanitize();
        }
        catch (Exception ex) { Log.Write("Config load failed, using defaults: " + ex.Message); }
        return AppConfig.CreateDefault();
    }

    public static void Save(AppConfig c)
    {
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(c, Json.Indented));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex) { Log.Write("Config save failed: " + ex.Message); }
    }
}

internal static class Log
{
    static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Paths.DataDir);
                var file = Path.Combine(Paths.DataDir, "service.log");
                if (File.Exists(file) && new FileInfo(file).Length > 512 * 1024)
                    File.Move(file, file + ".old", overwrite: true);
                // Invariant culture: a "/" in a date format otherwise becomes the PC's own date separator.
                var stamp = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
                File.AppendAllText(file, $"{stamp}  {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
