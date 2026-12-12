using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FanPilot.Core;
using FanPilot.Service;

namespace FanPilot.UI;

public partial class MainWindow : Window
{
    enum BannerAction { None, Repair, GetMyAsus, Update }

    StatCard? cpuCard, gpuCard;
    readonly List<StatCard> fanCards = new();
    int layoutFans = -1, maxRpm;
    bool layoutGpu, gpuSeen;

    readonly PipeClient client = new();
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly UiSettings settings = UiSettings.Load();
    readonly TrayIcon tray;

    // What the window shows is what the fans run: every change is sent straight away.
    AppConfig local = AppConfig.CreateDefault();
    bool loaded;            // local holds the service's settings
    bool suppress;          // true while code (not the user) moves controls
    bool sending, pending;  // one send in flight; changes made meanwhile go in the next one
    bool polling, exiting, trayHintShown;
    bool opened;            // the service has had this launch's "open" message
    BannerAction bannerAction;

    // Updates: checked at launch and once a day while FanPilot runs.
    readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(24) };
    UpdateInfo? update;
    bool updateDismissed;   // "Later" hides the banner until the next check finds something or Check now is used
    bool updating;          // downloading or starting the installer

    static readonly Brush CoolBrush = Res("Cool"), WarmBrush = Res("Accent"), HotBrush = Res("Hot"), TextBrush = Res("Text"), FaintBrush = Res("Faint");

    static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    public MainWindow()
    {
        suppress = true;    // controls fire change events while the XAML loads; none of them may reach the service
        InitializeComponent();

        ModelText.Text = UiSettings.ModelName();
        KeepInTrayBox.IsChecked = settings.KeepInTray;
        StartupBox.IsChecked = Startup.IsEnabled();

        Editor.CurveChanged += (_, _) =>
        {
            if (!loaded) return;
            local.Curve = new FanCurve { Points = Editor.GetPoints() };
            QueueSend();
        };
        poll.Tick += async (_, _) => await Refresh();

        tray = new TrayIcon();
        tray.OpenRequested += ShowFromTray;
        tray.ExitRequested += ExitApp;
        tray.ModeRequested += SelectMode;
        tray.EnabledRequested += on => { if (loaded) SetEnabled(on); };

        SettingsPopup.Closed += (_, _) => settingsClosedAt = DateTime.UtcNow;
        BuildReadings(2, true);   // placeholder layout until the service says how many fans there are

        LoadIntoUi();
        suppress = false;
        SetControlsEnabled(false);

        SourceInitialized += (_, _) => StyleWindowFrame();
        StateChanged += (_, _) =>
        {
            bool max = WindowState == WindowState.Maximized;
            Root.Margin = max ? new Thickness(7) : new Thickness(0);
            // Same button for both, like other Windows apps: maximize, or restore when maximized.
            MaximizeButton.Content = max ? "" : "";
            MaximizeButton.ToolTip = max ? "Restore" : "Maximize";
            AutomationProperties.SetName(MaximizeButton, max ? "Restore" : "Maximize");
        };

        poll.Start();
        _ = Refresh();

        UpdateText.Text = $"Version {AppInfo.Version}";
        updateTimer.Tick += async (_, _) => await CheckForUpdates(manual: false);
        updateTimer.Start();
        _ = FirstUpdateCheck();
    }

    async Task FirstUpdateCheck()
    {
        await Task.Delay(TimeSpan.FromSeconds(3));   // let the window and the service connection settle first
        await Task.Run(Updater.CleanUp);
        await CheckForUpdates(manual: false);
    }

    // ───────────── status ─────────────

    async Task Refresh()
    {
        if (polling) return;
        polling = true;
        try
        {
            // The first message after launch is "open": the service starts fan control off for this session.
            var st = await client.SendAsync(new IpcRequest { Cmd = opened ? "status" : "open" });
            if (st == null) ShowDisconnected();
            else
            {
                opened = true;
                ApplyStatus(st);
            }
        }
        finally { polling = false; }
    }

    void ShowDisconnected()
    {
        loaded = false;     // reload the service's settings when it's back
        var svc = Installer.ServiceStatus();
        if (!SystemCheck.IsAsus)
        {
            SetBanner($"FanPilot only works on ASUS laptops. This one is made by {SystemCheck.Manufacturer}, so its fans can't be reached this way.",
                null, BannerAction.None, warn: false);
            SetStatus(FaintBrush, "Not an ASUS laptop");
        }
        else if (svc == null && !SystemCheck.HasMyAsusService)
        {
            SetBanner("FanPilot needs MyASUS first: its \"ASUS System Analysis\" service is what talks to the fans. Install MyASUS from the Microsoft Store, restart, then come back here.",
                "Get MyASUS", BannerAction.GetMyAsus, warn: true);
            SetStatus(FaintBrush, "MyASUS needed");
        }
        else if (!Installer.IsInstalledCopy)
        {
            // Not the copy FanPilot Setup installed (for example a stray FanPilot.exe): it can't set itself up.
            SetBanner(svc == null
                    ? "FanPilot isn't installed. Run FanPilot Setup to install it, then open FanPilot from the Start menu."
                    : "This isn't the installed copy of FanPilot. Open FanPilot from the Start menu instead.",
                null, BannerAction.None, warn: true);
            SetStatus(FaintBrush, svc == null ? "Not installed" : "Use the installed copy");
        }
        else if (svc == null)
        {
            SetBanner("FanPilot's background service is missing, so the fans can't be controlled. Repair sets it up again.",
                "Repair", BannerAction.Repair, warn: true);
            SetStatus(HotBrush, "Service missing");
        }
        else
        {
            SetBanner($"FanPilot's background service isn't responding (it's {svc.Value.ToString().ToLowerInvariant()}). Repair restarts it.",
                "Repair", BannerAction.Repair, warn: true);
            SetStatus(HotBrush, "Service not running");
        }
        ServiceInfo.Text = svc == null ? "Not installed" : "Not responding (" + svc.Value.ToString().ToLowerInvariant() + ")";
        ServiceDot.Fill = svc == null ? FaintBrush : HotBrush;
        RepairButton.IsEnabled = Installer.IsInstalledCopy;
        UninstallButton.IsEnabled = System.IO.File.Exists(Installer.SetupUninstaller);
        SetControlsEnabled(false);
        cpuCard?.Clear();
        gpuCard?.Clear();
        foreach (var c in fanCards) c.Clear();
        Editor.LiveTemp = null;
        Editor.InvalidateVisual();
        tray.Update(null, null, local.Mode, local.Enabled, "Service not running");
    }

    void ApplyStatus(StatusDto st)
    {
        if (!st.Ok && st.Error != null)
            SetBanner(st.Error, SystemCheck.HasMyAsusService ? null : "Get MyASUS", SystemCheck.HasMyAsusService ? BannerAction.None : BannerAction.GetMyAsus, warn: false);
        else if (st.Version != AppInfo.Version)
            SetBanner($"The background service is version {st.Version} but FanPilot is {AppInfo.Version}. " +
                      (Installer.IsInstalledCopy ? "Repair brings them in line." : "Open FanPilot from the Start menu instead."),
                Installer.IsInstalledCopy ? "Repair" : null, Installer.IsInstalledCopy ? BannerAction.Repair : BannerAction.None, warn: true);
        else
            ShowUpdateOrHideBanner();

        ServiceInfo.Text = (st.Ok ? "Running" : "Problem") + $" · version {st.Version}" + (st.Library != null ? $" · ASUS library {st.Library}" : "");
        ServiceDot.Fill = st.Ok ? CoolBrush : HotBrush;
        RepairButton.IsEnabled = Installer.IsInstalledCopy;
        UninstallButton.IsEnabled = System.IO.File.Exists(Installer.SetupUninstaller);

        if (!loaded)
        {
            local = st.Config.Clone();
            loaded = true;
            suppress = true;
            LoadIntoUi();
            suppress = false;
        }

        if (!st.Ok) SetStatus(HotBrush, "Problem");
        else if (!local.Enabled) SetStatus(FaintBrush, "ASUS auto");
        else SetStatus(CoolBrush, local.Mode == ControlMode.Fixed ? $"Fixed {local.FixedDuty}%" : "Curve active");

        // Lay the readings out for this laptop: however many fans it has, and a GPU card only if there's a GPU reading.
        if (st.GpuTemp != null) gpuSeen = true;
        int fans = st.FanCount > 0 ? st.FanCount : st.Rpm.Length;
        if (fans > 0 && (fans != layoutFans || gpuSeen != layoutGpu)) BuildReadings(fans, gpuSeen);

        foreach (var r in st.Rpm) maxRpm = Math.Max(maxRpm, r);
        double rpmScale = Math.Max(6000, maxRpm * 1.05);

        SetTemp(cpuCard!, st.CpuTemp, 70, 88);
        cpuCard!.Note.Text = st.CpuPower is double w ? $"{w:0} W" : "";
        if (gpuCard != null) SetTemp(gpuCard, st.GpuTemp, 65, 82);
        for (int i = 0; i < fanCards.Count; i++)
        {
            fanCards[i].Spark.Max = rpmScale;
            SetFan(i, fanCards[i], st);
        }

        Editor.LiveTemp = st.CurveTemp;
        Editor.LiveDuty = st.Duty.Length > 0 ? st.Duty[0] : null;
        Editor.InvalidateVisual();

        SetControlsEnabled(st.Ok);
        tray.Update(st.CpuTemp, st.GpuTemp, local.Mode, local.Enabled, st.Ok ? null : "Problem");
    }

    /// <summary>CPU temp, CPU fan, GPU temp, GPU fan, then any further fans; one fan is just "Fan".</summary>
    void BuildReadings(int fans, bool gpu)
    {
        layoutFans = fans;
        layoutGpu = gpu;
        Readings.Children.Clear();
        fanCards.Clear();

        cpuCard = new StatCard("CPU temp", "°C", 30, 100);
        gpuCard = gpu ? new StatCard("GPU temp", "°C", 30, 100) : null;
        for (int i = 0; i < fans; i++)
        {
            string label = fans == 1 ? "Fan" : i == 0 ? "CPU fan" : i == 1 ? "GPU fan" : $"Fan {i + 1}";
            fanCards.Add(new StatCard(label, "rpm", 0, 6000));
        }

        Readings.Children.Add(cpuCard);
        Readings.Children.Add(fanCards[0]);
        if (gpuCard != null) Readings.Children.Add(gpuCard);
        foreach (var c in fanCards.Skip(1)) Readings.Children.Add(c);
    }

    static void SetTemp(StatCard card, int? t, int warm, int hot)
    {
        card.Value.Text = t?.ToString() ?? "…";
        var brush = t == null ? TextBrush : t >= hot ? HotBrush : t >= warm ? WarmBrush : CoolBrush;
        card.Value.Foreground = brush;
        if (t is int v)
        {
            card.Spark.Color = ((SolidColorBrush)brush).Color;
            card.Spark.Push(v);
        }
    }

    static void SetFan(int i, StatCard card, StatusDto st)
    {
        if (i >= st.Rpm.Length)
        {
            card.Clear();
            return;
        }
        card.Value.Text = st.Rpm[i].ToString("N0");
        int? duty = i < st.Duty.Length ? st.Duty[i] : null;
        card.Note.Text = duty == null ? "ASUS" : $"{duty}%";
        card.Spark.Color = ((SolidColorBrush)WarmBrush).Color;
        card.Spark.Push(st.Rpm[i]);
    }

    void SetStatus(Brush dot, string text)
    {
        StatusDot.Fill = dot;
        StatusText.Text = text;
    }

    /// <summary>warn: amber; neither warn nor info: red; info (a new version): green with a download icon.</summary>
    void SetBanner(string text, string? button, BannerAction action, bool warn, bool info = false)
    {
        bannerAction = action;
        BannerText.Text = text;
        BannerButton.Visibility = button == null ? Visibility.Collapsed : Visibility.Visible;
        if (button != null) BannerButton.Content = button;
        BannerLater.Visibility = action == BannerAction.Update ? Visibility.Visible : Visibility.Collapsed;
        Banner.Background = new SolidColorBrush(info ? Color.FromRgb(0x10, 0x24, 0x1F) : warn ? Color.FromRgb(0x24, 0x1D, 0x10) : Color.FromRgb(0x2A, 0x14, 0x15));
        Banner.BorderBrush = new SolidColorBrush(info ? Color.FromRgb(0x1D, 0x4A, 0x3E) : warn ? Color.FromRgb(0x4A, 0x3B, 0x19) : Color.FromRgb(0x5A, 0x24, 0x26));
        BannerIcon.Foreground = info ? CoolBrush : warn ? WarmBrush : HotBrush;
        BannerIcon.Text = info ? "" : "";   // Download, Warning
        Banner.Visibility = Visibility.Visible;
    }

    void SetControlsEnabled(bool on)
    {
        EnabledBox.IsEnabled = ModeCurve.IsEnabled = ModeFixed.IsEnabled = on;
        Editor.IsEnabled = FixedSlider.IsEnabled = QuickButtons.IsEnabled = FixedMinus.IsEnabled = FixedPlus.IsEnabled = on;
        PresetQuiet.IsEnabled = PresetBalanced.IsEnabled = PresetCool.IsEnabled = on;
    }

    // ───────────── live sending ─────────────

    void QueueSend()
    {
        if (!loaded) return;
        pending = true;
        if (!sending) _ = SendLoop();
    }

    async Task SendLoop()
    {
        sending = true;
        try
        {
            while (pending && loaded)
            {
                pending = false;
                var st = await client.SendAsync(new IpcRequest { Cmd = "set", Config = local.Clone() });
                if (st == null)
                {
                    ShowDisconnected();
                    break;
                }
                ApplyStatus(st);
                await Task.Delay(100);   // while dragging, send about ten updates a second
            }
        }
        finally { sending = false; }
    }

    // ───────────── controls ─────────────

    // Checked/Unchecked rather than Click: fires however the switch is flipped (mouse, keyboard, accessibility tools).
    void Enabled_Changed(object sender, RoutedEventArgs e)
    {
        if (suppress) return;
        SetEnabled(EnabledBox.IsChecked == true);
    }

    void SetEnabled(bool on)
    {
        local.Enabled = on;
        suppress = true;
        EnabledBox.IsChecked = on;
        suppress = false;
        ShowMode(local.Mode);
        QueueSend();
    }

    void LoadIntoUi()
    {
        EnabledBox.IsChecked = local.Enabled;
        ModeCurve.IsChecked = local.Mode != ControlMode.Fixed;
        ModeFixed.IsChecked = local.Mode == ControlMode.Fixed;
        Editor.SetPoints((local.Curve ?? Presets.Balanced()).Points);
        FixedSlider.Value = local.FixedDuty;
        FixedValueText.Text = local.FixedDuty.ToString();
        ShowMode(local.Mode);
    }

    void ShowMode(ControlMode m)
    {
        bool curve = m != ControlMode.Fixed;
        Editor.Visibility = curve ? Visibility.Visible : Visibility.Collapsed;
        PresetBar.Visibility = curve ? Visibility.Visible : Visibility.Collapsed;
        FixedPanel.Visibility = curve ? Visibility.Collapsed : Visibility.Visible;

        bool on = local.Enabled;
        EnabledText.Text = on ? "Fan control on" : "Fan control off";
        Editor.Opacity = FixedPanel.Opacity = PresetBar.Opacity = ModeTabs.Opacity = on ? 1 : 0.45;
        ModeHint.Text = !on
            ? "Fan control is off, so the laptop is running the fans itself. You can still edit below; it takes effect when you turn fan control on."
            : curve
                ? "Both fans follow the hotter of the CPU and GPU. Drag a point and the fans adjust right away. Double click to add a point, right click to remove one."
                : "Both fans hold this speed whatever the temperature. Move the slider and the fans adjust right away.";
    }

    void SelectMode(ControlMode mode)
    {
        if (mode == ControlMode.Auto) mode = ControlMode.Curve;
        local.Mode = mode;
        suppress = true;
        ModeCurve.IsChecked = mode == ControlMode.Curve;
        ModeFixed.IsChecked = mode == ControlMode.Fixed;
        suppress = false;
        ShowMode(mode);
        QueueSend();
    }

    void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (suppress) return;
        SelectMode(sender == ModeFixed ? ControlMode.Fixed : ControlMode.Curve);
    }

    void ApplyPreset(FanCurve preset)
    {
        local.Curve = preset;
        Editor.SetPoints(preset.Points);
        QueueSend();
    }

    void PresetQuiet_Click(object sender, RoutedEventArgs e) => ApplyPreset(Presets.Quiet());
    void PresetBalanced_Click(object sender, RoutedEventArgs e) => ApplyPreset(Presets.Balanced());
    void PresetCool_Click(object sender, RoutedEventArgs e) => ApplyPreset(Presets.Cool());

    void FixedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (FixedValueText == null) return;
        int v = (int)Math.Round(FixedSlider.Value);
        FixedValueText.Text = v.ToString();
        if (suppress || !loaded || v == local.FixedDuty) return;
        local.FixedDuty = v;
        QueueSend();
    }

    void FixedMinus_Click(object sender, RoutedEventArgs e) => FixedSlider.Value = Math.Max(FixedSlider.Minimum, Math.Round(FixedSlider.Value) - 1);

    void FixedPlus_Click(object sender, RoutedEventArgs e) => FixedSlider.Value = Math.Min(FixedSlider.Maximum, Math.Round(FixedSlider.Value) + 1);

    void FixedQuick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int v)) FixedSlider.Value = v;
    }

    // ───────────── settings menu / service ─────────────

    // ───────────── updates ─────────────

    /// <summary>Asks GitHub for a newer release. Automatic checks stay quiet when offline; Check now says so.</summary>
    async Task CheckForUpdates(bool manual)
    {
        if (updating) return;
        try
        {
            var found = await Updater.CheckAsync();
            // A version not seen before shows the banner again, even after "Later".
            bool isNew = found != null && found.Version != update?.Version;
            if (manual || isNew) updateDismissed = false;
            // Running in the tray, the banner isn't seen: say it once from the tray icon.
            if (isNew && !manual && !IsVisible)
                tray.ShowHint($"FanPilot {found!.Version} is available", "Open FanPilot to update.");
            update = found;
            UpdateText.Text = update == null
                ? $"Version {AppInfo.Version}. You're up to date."
                : $"Version {update.Version} is available. You have {AppInfo.Version}.";
            UpdateButton.Content = update == null ? "Check now" : "Update";
        }
        catch (Exception)
        {
            if (manual) UpdateText.Text = $"Version {AppInfo.Version}. Couldn't reach GitHub; check your internet connection.";
        }
        if (Banner.Visibility != Visibility.Visible || bannerAction == BannerAction.Update) ShowUpdateOrHideBanner();
    }

    /// <summary>Called whenever nothing is wrong: shows the update banner if there is one, otherwise hides the banner.</summary>
    void ShowUpdateOrHideBanner()
    {
        if (updating) return;   // keep the download progress on screen
        if (update != null && !updateDismissed)
            SetBanner($"FanPilot {update.Version} is available. You have {AppInfo.Version}.", "Update", BannerAction.Update, warn: false, info: true);
        else
            Banner.Visibility = Visibility.Collapsed;
    }

    void BannerLater_Click(object sender, RoutedEventArgs e)
    {
        updateDismissed = true;
        Banner.Visibility = Visibility.Collapsed;
    }

    async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (update != null)
        {
            SettingsPopup.IsOpen = false;
            await InstallUpdate();
            return;
        }
        UpdateButton.IsEnabled = false;
        UpdateText.Text = "Checking…";
        await CheckForUpdates(manual: true);
        UpdateButton.IsEnabled = true;
    }

    /// <summary>Downloads the new installer, checks it against GitHub, and runs it. Setup closes FanPilot, upgrades it and opens it again.</summary>
    async Task InstallUpdate()
    {
        if (update == null || updating) return;
        if (update.DownloadUrl == null)
        {
            Updater.OpenPage(update.PageUrl);
            return;
        }
        updating = true;
        SetBanner($"Downloading FanPilot {update.Version}…", "Downloading", BannerAction.Update, warn: false, info: true);
        BannerButton.IsEnabled = BannerLater.IsEnabled = UpdateButton.IsEnabled = false;
        try
        {
            var file = await Updater.DownloadAsync(update, new Progress<int>(p => BannerButton.Content = $"{p}%"));
            BannerText.Text = $"Installing FanPilot {update.Version}. Allow the Windows prompt; FanPilot reopens when it's done.";
            BannerButton.Content = "Installing…";
            Updater.RunSetup(file);
            ExitApp();   // hands the fans back; Setup replaces FanPilot and opens the new version
            return;
        }
        catch (Win32Exception)
        {
            // The Windows admin prompt was declined: nothing changed.
        }
        catch (Exception ex)
        {
            var answer = MessageBox.Show(this,
                $"The update couldn't be downloaded ({ex.Message}). Open the download page instead?",
                "FanPilot", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes) Updater.OpenPage(update.PageUrl);
        }
        updating = false;
        BannerButton.IsEnabled = BannerLater.IsEnabled = UpdateButton.IsEnabled = true;
        ShowUpdateOrHideBanner();
    }

    DateTime settingsClosedAt;

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        // Clicking ⚙ while open: the click outside already closed the panel; don't reopen it.
        if (SettingsPopup.IsOpen || (DateTime.UtcNow - settingsClosedAt).TotalMilliseconds < 250)
        {
            SettingsPopup.IsOpen = false;
            return;
        }
        // Line the panel's right edge up with the ⚙ button's, just below it (window units; 12 is the shadow margin).
        const double shadow = 12, panelWidth = 360;
        var buttonCorner = SettingsButton.TranslatePoint(new Point(SettingsButton.ActualWidth, SettingsButton.ActualHeight), Root);
        SettingsPopup.HorizontalOffset = buttonCorner.X - panelWidth - shadow;
        SettingsPopup.VerticalOffset = buttonCorner.Y - shadow + 2;
        SettingsPopup.IsOpen = true;
    }

    async void BannerButton_Click(object sender, RoutedEventArgs e)
    {
        if (bannerAction == BannerAction.None) return;
        if (bannerAction == BannerAction.Update)
        {
            await InstallUpdate();
            return;
        }
        if (bannerAction == BannerAction.GetMyAsus)
        {
            try { Process.Start(new ProcessStartInfo("ms-windows-store://pdp/?ProductId=9N7R5S6B0ZZH") { UseShellExecute = true }); }
            catch { Process.Start(new ProcessStartInfo("https://apps.microsoft.com/detail/9N7R5S6B0ZZH") { UseShellExecute = true }); }
            return;
        }
        await RunRepair("Repairing…");
    }

    async void Repair_Click(object sender, RoutedEventArgs e)
    {
        SettingsPopup.IsOpen = false;
        await RunRepair(null);
    }

    void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        SettingsPopup.IsOpen = false;
        if (!System.IO.File.Exists(Installer.SetupUninstaller)) return;
        var answer = MessageBox.Show(this,
            "Uninstall FanPilot? The fans go back to ASUS control, and FanPilot is removed from this laptop. You can install it again with FanPilot Setup.",
            "Uninstall FanPilot", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK) return;
        try
        {
            // FanPilot Setup's uninstaller removes everything, including this window.
            Process.Start(new ProcessStartInfo(Installer.SetupUninstaller) { UseShellExecute = true });
            ExitApp();
        }
        catch (Win32Exception) { /* UAC prompt declined */ }
    }

    /// <summary>Registers again and restarts the background service for this installed copy (needs admin).</summary>
    async Task RunRepair(string? busyText)
    {
        if (!Installer.IsInstalledCopy) return;
        var oldContent = BannerButton.Content;
        BannerButton.IsEnabled = RepairButton.IsEnabled = UninstallButton.IsEnabled = false;
        if (busyText != null) BannerButton.Content = busyText;
        poll.Stop();
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!, "--install") { UseShellExecute = true, Verb = "runas" };
            using var p = Process.Start(psi);
            if (p != null)
            {
                await p.WaitForExitAsync();
                if (p.ExitCode != 0)
                    MessageBox.Show(this, $"Repair didn't work (code {p.ExitCode}). Running FanPilot Setup again usually fixes it. Details are in C:\\ProgramData\\FanPilot\\service.log.",
                        "FanPilot", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Win32Exception) { /* UAC prompt declined */ }
        finally
        {
            BannerButton.Content = oldContent;
            BannerButton.IsEnabled = true;
            client.Reset();
            loaded = false;
            await Refresh();
            poll.Start();
        }
    }

    void KeepInTray_Click(object sender, RoutedEventArgs e)
    {
        settings.KeepInTray = KeepInTrayBox.IsChecked == true;
        settings.Save();
    }

    void Startup_Click(object sender, RoutedEventArgs e)
    {
        Startup.Set(StartupBox.IsChecked == true);
        StartupBox.IsChecked = Startup.IsEnabled();
    }

    // ───────────── window ─────────────

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!exiting && settings.KeepInTray)
        {
            e.Cancel = true;
            Hide();
            if (!trayHintShown)
            {
                trayHintShown = true;
                tray.ShowHint("FanPilot is still controlling your fans", "It's in the tray. Exit from the tray icon to give the fans back to ASUS control.");
            }
            return;
        }
        base.OnClosing(e);
        if (!e.Cancel) ExitApp();
    }

    /// <summary>Windows is shutting down or signing out, or an installer asked FanPilot to close: always exit.</summary>
    public void ExitForSessionEnd() => ExitApp();

    /// <summary>Exits and hands the fans back to the laptop's own control.</summary>
    async void ExitApp()
    {
        if (exiting) return;
        exiting = true;
        poll.Stop();
        tray.Dispose();
        try
        {
            // If this doesn't get through, the service still hands the fans back once the app stops checking in (5 s).
            await client.SendAsync(new IpcRequest { Cmd = "release" }).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch { }
        client.Dispose();
        Application.Current.Shutdown();
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    void StyleWindowFrame()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1, round = 2, border = 0x00382C27;   // COLORREF is 0x00BBGGRR: #272C38
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));     // DWMWA_USE_IMMERSIVE_DARK_MODE
        DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));    // DWMWA_WINDOW_CORNER_PREFERENCE
        DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));   // DWMWA_BORDER_COLOR
    }
}
