using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;

namespace FanPilot.Service;

/// <summary>
/// Registers or removes the FanPilot service. FanPilot Setup does the actual installing (files, shortcuts,
/// Settings › Apps entry) and calls this with --install / --uninstall; the window calls --install to repair.
/// The app never copies itself anywhere.
/// </summary>
public static class Installer
{
    public const string ServiceName = "FanPilot";
    const string DisplayName = "FanPilot Fan Control";

    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FanPilot");
    public static string InstalledExe => Path.Combine(InstallDir, "FanPilot.exe");
    /// <summary>FanPilot Setup's uninstaller, next to the installed app.</summary>
    public static string SetupUninstaller => Path.Combine(InstallDir, "unins000.exe");

    /// <summary>True when this copy is the one FanPilot Setup installed (in Program Files).</summary>
    public static bool IsInstalledCopy => IsUnderProgramFiles(Environment.ProcessPath);

    public static bool IsServiceInstalled() => ServiceStatus() != null;

    public static ServiceControllerStatus? ServiceStatus()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            return sc.Status;
        }
        catch { return null; }
    }

    static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>
    /// The service runs as SYSTEM, so its exe must sit somewhere only administrators can change.
    /// A copy run from Downloads or the Desktop is refused.
    /// </summary>
    static bool IsUnderProgramFiles(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var full = Path.GetFullPath(path);
        return new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(f => Environment.GetFolderPath(f).TrimEnd('\\') + "\\")
            .Any(root => full.StartsWith(root, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Registers (or repairs) the service for this installed copy and starts it. Exit codes: 0 ok, 1 failed, 3 not installed copy, 5 not admin.</summary>
    public static int Install()
    {
        if (!IsAdmin()) return 5;
        if (!IsInstalledCopy)
        {
            Log.Write($"Install refused: {Environment.ProcessPath} isn't an installed copy. Use FanPilot Setup.");
            return 3;
        }
        try
        {
            PrepareDataDir();
            Log.Write($"Registering service for {Environment.ProcessPath}");
            StopService();

            string binPath = $"\"{Environment.ProcessPath}\" --service";
            if (IsServiceInstalled())
                Sc("config", ServiceName, "binPath=", binPath, "start=", "auto");
            else
                Sc("create", ServiceName, "binPath=", binPath, "start=", "auto", "DisplayName=", DisplayName);
            Sc("description", ServiceName, "Controls the CPU and GPU fans using ASUS's fan interface. Stopping it hands the fans back to the laptop.");
            Sc("failure", ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/10000/restart/30000");

            using (var sc = new ServiceController(ServiceName))
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            }
            Log.Write("Service registered and started");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("Install failed: " + ex);
            return 1;
        }
    }

    /// <summary>Stops the service (which hands the fans back to the laptop) and removes it. Setup's uninstaller removes the files.</summary>
    public static int Uninstall()
    {
        if (!IsAdmin()) return 5;
        try
        {
            StopService();
            if (IsServiceInstalled()) Sc("delete", ServiceName);
            Log.Write("Service removed");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("Uninstall failed: " + ex);
            return 1;
        }
    }

    static void StopService()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            if (sc.Status != ServiceControllerStatus.Stopped)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
            }
        }
        catch (InvalidOperationException) { }   // not installed
    }

    /// <summary>The SYSTEM service writes its config and log here, so only SYSTEM and admins may change it.</summary>
    static void PrepareDataDir()
    {
        var dir = new DirectoryInfo(Paths.DataDir);
        if (!dir.Exists) dir.Create();
        var sec = new DirectorySecurity();
        sec.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        sec.SetAccessRuleProtection(true, false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(sec);
    }

    static void Sc(params string[] args)
    {
        var psi = new ProcessStartInfo("sc.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"sc {args.FirstOrDefault()} failed ({p.ExitCode}): {output.Trim()}");
    }
}
