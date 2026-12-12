using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using FanPilot.Core;

namespace FanPilot.UI;

/// <summary>A newer FanPilot release on GitHub. DownloadUrl is null when the release has no installer attached.</summary>
internal sealed record UpdateInfo(Version Version, string PageUrl, string? DownloadUrl, long Size, string? Sha256);

/// <summary>
/// Looks for a newer release on FanPilot's GitHub page, downloads its installer and runs it.
/// The request carries nothing about the user or the laptop, only FanPilot's version in the User Agent.
/// </summary>
internal static class Updater
{
    const string Repo = "VarunSharma13/FanPilot";
    const string LatestUrl = "https://api.github.com/repos/" + Repo + "/releases/latest";
    const string DownloadPrefix = "https://github.com/" + Repo + "/releases/download/";
    public const string ReleasesPage = "https://github.com/" + Repo + "/releases/latest";

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"FanPilot/{AppInfo.Version}");
        return http;
    }

    static Version Current => Version.Parse(AppInfo.Version);

    /// <summary>The newer release, or null when this is the latest. Throws when GitHub can't be reached.</summary>
    public static async Task<UpdateInfo?> CheckAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestUrl);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await Http.SendAsync(request, cts.Token);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
        var root = doc.RootElement;

        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest) || latest <= Current) return null;
        string page = root.TryGetProperty("html_url", out var h) && h.GetString() is string p ? p : ReleasesPage;

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            string name = asset.GetProperty("name").GetString() ?? "";
            string url = asset.GetProperty("browser_download_url").GetString() ?? "";
            if (!name.StartsWith("FanPilot_Setup", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            // Only ever an installer from FanPilot's own releases.
            if (!url.StartsWith(DownloadPrefix, StringComparison.Ordinal)) continue;
            string? digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
            string? sha = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : null;
            return new UpdateInfo(latest, page, url, asset.GetProperty("size").GetInt64(), sha);
        }
        return new UpdateInfo(latest, page, null, 0, null);
    }

    static string DownloadDir => Path.Combine(Path.GetTempPath(), "FanPilot");

    /// <summary>Deletes installers left from earlier updates (FanPilot runs this at launch, after Setup has finished).</summary>
    public static void CleanUp()
    {
        try
        {
            if (!Directory.Exists(DownloadDir)) return;
            foreach (var old in Directory.GetFiles(DownloadDir, "FanPilot_Setup_*"))
                try { File.Delete(old); } catch { }
            try { Directory.Delete(DownloadDir); } catch { }   // only goes if it's empty
        }
        catch { }
    }

    /// <summary>Downloads the installer to the user's temp folder and checks its size and SHA256 against GitHub's.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo update, IProgress<int> progress)
    {
        CleanUp();
        var dir = DownloadDir;
        Directory.CreateDirectory(dir);

        var file = Path.Combine(dir, $"FanPilot_Setup_{update.Version}.exe");
        var part = file + ".part";
        using (var response = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync();
            await using var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            long done = 0;
            int read, lastPercent = -1;
            while ((read = await source.ReadAsync(buffer)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read));
                done += read;
                int percent = update.Size > 0 ? (int)(done * 100 / update.Size) : 0;
                if (percent != lastPercent) progress.Report(lastPercent = percent);
            }
        }

        if (new FileInfo(part).Length != update.Size)
            throw new IOException("The download was incomplete.");
        if (update.Sha256 != null)
        {
            await using var check = File.OpenRead(part);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(check));
            if (!hash.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The download doesn't match the release on GitHub.");
        }
        File.Move(part, file, overwrite: true);
        return file;
    }

    /// <summary>
    /// Runs the installer quietly (it asks for admin rights). It closes FanPilot, upgrades it, keeps the settings
    /// and opens FanPilot again. Throws Win32Exception when the admin prompt is declined.
    /// </summary>
    public static void RunSetup(string file)
    {
        var psi = new ProcessStartInfo(file, "/SILENT /SUPPRESSMSGBOXES /NORESTART /RELAUNCH=1") { UseShellExecute = true, Verb = "runas" };
        using var _ = Process.Start(psi);
    }

    public static void OpenPage(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
