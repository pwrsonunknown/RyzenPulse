using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;
using RyzenPulse.Backend;

namespace RyzenPulse;

public sealed class MainForm : Form
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public const int TelemetryTimerIntervalMs = 1000;
    public const int DriveGuardTimerIntervalMs = 8000;

    private readonly WebView2 _webView;
    private readonly NotifyIcon _trayIcon;
    private readonly SafePowerCli _powerCli;
    private readonly RyzenSmuService _smu;
    private readonly SettingsManager _settings;
    private readonly SystemInfoService _sysInfo;
    private readonly ScenarioManager _scenarios;
    private readonly DriveGuardTelemetryReader _driveGuardReader;
    private readonly System.Windows.Forms.Timer _telemetryTimer;
    private readonly System.Windows.Forms.Timer _driveGuardTimer;
    private int _telemetryTickInFlight;
    private int _driveGuardTickInFlight;
    private volatile bool _allowExit;
    private int _cleanedUp;

    public MainForm(bool startMinimized)
    {
        _settings = new SettingsManager();
        _powerCli = new SafePowerCli(_settings.Config.Settings.DryRun);
        _smu = new RyzenSmuService(_powerCli, _settings);
        _sysInfo = new SystemInfoService(_powerCli);
        _scenarios = new ScenarioManager(_smu, _settings);
        _driveGuardReader = new DriveGuardTelemetryReader();

        Program.RegisterCleanup(CleanupOnExit);

        Text = "RyzenPulse — Safe Thermal & Power Controller";
        Size = new Size(1160, 760);
        MinimumSize = new Size(920, 620);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(18, 20, 26);
        Icon = CreateAppIcon();

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(18, 20, 26)
        };
        Controls.Add(_webView);

        _trayIcon = new NotifyIcon
        {
            Icon = Icon,
            Text = "RyzenPulse — Safe Thermal & Power Guard",
            Visible = true,
            ContextMenuStrip = BuildTrayMenu()
        };
        _trayIcon.DoubleClick += (_, _) => RestoreWindow();

        _scenarios.ScenarioTriggered += (trigger, msg) =>
        {
            PostEvent("scenarioTriggered", new
            {
                trigger,
                message = msg,
                currentTuning = _settings.GetCurrentTuningSnapshot()
            });
        };

        _telemetryTimer = new System.Windows.Forms.Timer
        {
            Interval = TelemetryTimerIntervalMs
        };
        _telemetryTimer.Tick += OnTelemetryTimerTick;

        _driveGuardTimer = new System.Windows.Forms.Timer
        {
            Interval = DriveGuardTimerIntervalMs
        };
        _driveGuardTimer.Tick += OnDriveGuardTimerTick;

        Load += async (_, _) =>
        {
            await InitializeWebViewAsync();
            var initSettings = _settings.GetSettingsSnapshot();
            if (initSettings.AutoStartOnBoot)
            {
                SettingsManager.SetAutoStartTask(true, initSettings.DryRun);
            }
            _scenarios.Start();
            _telemetryTimer.Start();
            _driveGuardTimer.Start();
            if (startMinimized)
            {
                BeginInvoke(() =>
                {
                    if (_settings.GetSettingsSnapshot().MinimizeToTray)
                        Hide();
                    else
                        WindowState = FormWindowState.Minimized;
                });
            }
        };

        var showThread = new Thread(() =>
        {
            using var showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, @"Global\RyzenPulse_ShowEvent");
            while (!_allowExit)
            {
                if (showEvt.WaitOne(1000) && !_allowExit)
                {
                    try { BeginInvoke(RestoreWindow); } catch { }
                }
            }
        }) { IsBackground = true };
        showThread.Start();

        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized && _settings.Config.Settings.MinimizeToTray)
            {
                Hide();
            }
        };

        FormClosing += (_, e) =>
        {
            bool systemShutdown = e.CloseReason is CloseReason.WindowsShutDown
                or CloseReason.TaskManagerClosing
                or CloseReason.ApplicationExitCall;

            if (!systemShutdown && !_allowExit && _settings.Config.Settings.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
                return;
            }

            _allowExit = true;
            _trayIcon.Visible = false;
            CleanupOnExit();
        };
    }

    private ContextMenuStrip BuildTrayMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open RyzenPulse", null, (_, _) => RestoreWindow());
        menu.Items.Add("Re-apply Active Profile", null, (_, _) =>
        {
            Task.Run(() =>
            {
                var res = _smu.ApplyTuning(_settings.GetCurrentTuningSnapshot());
                if (!_allowExit && !IsDisposed)
                {
                    try
                    {
                        BeginInvoke(() =>
                        {
                            if (!_trayIcon.Visible) return;
                            var icon = res.Warnings.Count > 0 || !res.Success ? ToolTipIcon.Warning : ToolTipIcon.Info;
                            _trayIcon.ShowBalloonTip(2000, "RyzenPulse", res.Message, icon);
                        });
                    }
                    catch { }
                }
            });
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) =>
        {
            _allowExit = true;
            _trayIcon.Visible = false;
            CleanupOnExit();
            Close();
        });
        return menu;
    }

    private void RestoreWindow()
    {
        if (IsDisposed) return;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private async Task InitializeWebViewAsync()
    {
        string userDataFolder = Path.Combine(AppContext.BaseDirectory, "Data", "WebView2");
        Directory.CreateDirectory(userDataFolder);

        var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
        await _webView.EnsureCoreWebView2Async(env);

        _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        _webView.CoreWebView2.Settings.IsZoomControlEnabled = false;

        string webUiPath = Path.Combine(AppContext.BaseDirectory, "WebUI");
        _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "app.ryzenpulse.local",
            webUiPath,
            CoreWebView2HostResourceAccessKind.Allow);

        _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
        _webView.Source = new Uri("https://app.ryzenpulse.local/index.html");
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string id = "";
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            string action = root.GetProperty("action").GetString() ?? "";
            JsonElement payload = root.TryGetProperty("payload", out var pEl) ? pEl : default;

            object? result = action switch
            {
                "getInitialState" => new
                {
                    config = _settings.Config,
                    diagnostics = _sysInfo.GetDiagnostics(true),
                    telemetry = await Task.Run(() => _smu.ReadTelemetry()),
                    driveGuard = await Task.Run(() => _driveGuardReader.ReadSnapshot())
                },
                "getTelemetry" => await Task.Run(() => _smu.ReadTelemetry()),
                "getDriveGuardTelemetry" => await Task.Run(() => _driveGuardReader.ReadSnapshot()),
                "openDriveGuard" => HandleOpenDriveGuard(),
                "getDiagnostics" => _sysInfo.GetDiagnostics(true),
                "applyTuning" => await Task.Run(() => HandleApplyTuning(payload)),
                "savePreset" => HandleSavePreset(payload),
                "deletePreset" => HandleDeletePreset(payload),
                "applyPreset" => await Task.Run(() => HandleApplyPreset(payload)),
                "updateSettings" => HandleUpdateSettings(payload),
                "cleanupLegacy" => HandleCleanupLegacy(),
                _ => new { error = $"Unknown action '{action}'" }
            };

            Reply(id, true, result);
        }
        catch (Exception ex)
        {
            Reply(id, false, new { error = ex.Message });
        }
    }

    private object HandleApplyTuning(JsonElement payload)
    {
        var raw = JsonSerializer.Deserialize<TuningValues>(payload.GetRawText(), JsonOpts) ?? new TuningValues();
        var clamped = _settings.UpdateCurrentTuning(raw);
        var res = _smu.ApplyTuning(clamped);
        return new
        {
            success = res.Success,
            applied = res.Applied,
            warnings = res.Warnings,
            message = res.Message,
            currentTuning = clamped,
            diagnostics = _sysInfo.GetDiagnostics(false)
        };
    }

    private object HandleSavePreset(JsonElement payload)
    {
        string? rawName = payload.GetProperty("name").GetString();
        string name;
        try
        {
            name = SettingsManager.NormalizePresetName(rawName);
        }
        catch (ArgumentException ex)
        {
            return new { success = false, message = ex.Message };
        }
        var raw = JsonSerializer.Deserialize<TuningValues>(payload.GetProperty("tuning").GetRawText(), JsonOpts) ?? new TuningValues();
        var presets = _settings.SavePreset(name, raw);
        return new { success = true, presets };
    }

    private object HandleDeletePreset(JsonElement payload)
    {
        string name = payload.GetProperty("name").GetString() ?? "";
        var presets = _settings.DeletePreset(name);
        return new { success = true, presets };
    }

    private object HandleApplyPreset(JsonElement payload)
    {
        string name = payload.GetProperty("name").GetString() ?? "";
        if (!_settings.TryGetPreset(name, out var preset))
            return new { result = new ApplyResult { Success = false, Message = $"Preset '{name}' not found." } };

        var clamped = _settings.UpdateCurrentTuning(preset);
        var res = _smu.ApplyTuning(clamped);
        return new
        {
            result = res,
            currentTuning = clamped,
            diagnostics = _sysInfo.GetDiagnostics(false)
        };
    }

    private object HandleUpdateSettings(JsonElement payload)
    {
        var newSettings = JsonSerializer.Deserialize<AppSettings>(payload.GetRawText(), JsonOpts);
        if (newSettings == null) return new { success = false, message = "Invalid settings payload." };

        var prevSettings = _settings.GetSettingsSnapshot();
        var savedSettings = _settings.UpdateSettings(newSettings);

        bool autoStartChanged = savedSettings.AutoStartOnBoot != prevSettings.AutoStartOnBoot;
        bool intervalChanged = savedSettings.ReApplyIntervalSeconds != prevSettings.ReApplyIntervalSeconds;

        _powerCli.DryRun = savedSettings.DryRun;

        string autoStartMsg = "";
        if (autoStartChanged)
        {
            var (ok, msg) = SettingsManager.SetAutoStartTask(savedSettings.AutoStartOnBoot, savedSettings.DryRun);
            autoStartMsg = ok ? msg : $"Auto-start warning: {msg}";
        }

        if (intervalChanged)
        {
            _scenarios.RestartPeriodicTimer();
        }

        return new
        {
            success = true,
            settings = savedSettings,
            diagnostics = _sysInfo.GetDiagnostics(false),
            message = string.IsNullOrEmpty(autoStartMsg) ? "Settings saved." : autoStartMsg
        };
    }

    private object HandleCleanupLegacy()
    {
        var notes = new List<string>();
        try
        {
            foreach (var proc in Process.GetProcessesByName("Ryzen Controller"))
            {
                try
                {
                    proc.Kill(true);
                    notes.Add("Stopped legacy Ryzen Controller process.");
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            notes.Add($"Could not stop process: {ex.Message}");
        }

        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
            if (runKey != null)
            {
                foreach (var valName in runKey.GetValueNames().Where(n => n.Contains("Ryzen Controller", StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    runKey.DeleteValue(valName, false);
                    notes.Add($"Removed legacy startup entry '{valName}'.");
                }
            }
        }
        catch (Exception ex)
        {
            notes.Add($"Registry cleanup note: {ex.Message}");
        }

        return new
        {
            success = true,
            message = notes.Count > 0 ? string.Join(" ", notes) : "Legacy Ryzen Controller is already clean.",
            diagnostics = _sysInfo.GetDiagnostics(true)
        };
    }

    private void Reply(string id, bool ok, object? data)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => Reply(id, ok, data)); } catch { }
            return;
        }
        if (_webView.IsDisposed || _webView.CoreWebView2 == null) return;
        string json = JsonSerializer.Serialize(new { id, ok, data }, JsonOpts);
        _webView.CoreWebView2.PostWebMessageAsJson(json);
    }

    private void PostEvent(string eventName, object? data)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => PostEvent(eventName, data)); } catch { }
            return;
        }
        if (_webView.IsDisposed || _webView.CoreWebView2 == null) return;
        string json = JsonSerializer.Serialize(new { @event = eventName, data }, JsonOpts);
        _webView.CoreWebView2.PostWebMessageAsJson(json);
    }

    private object HandleOpenDriveGuard()
    {
        var (ok, msg) = _driveGuardReader.TryFocusOrLaunchDriveGuard();
        return new { success = ok, message = msg };
    }

    private void OnDriveGuardTimerTick(object? sender, EventArgs e)
    {
        if (_allowExit || IsDisposed || Disposing) return;
        if (Interlocked.CompareExchange(ref _driveGuardTickInFlight, 1, 0) != 0)
            return;

        Task.Run(() =>
        {
            try
            {
                if (_allowExit || IsDisposed) return;
                var dg = _driveGuardReader.ReadSnapshot();
                PostEvent("driveGuardTelemetry", dg);
            }
            catch
            {
                // Silent exception handling per Warning 5
            }
            finally
            {
                Interlocked.Exchange(ref _driveGuardTickInFlight, 0);
            }
        });
    }

    private void OnTelemetryTimerTick(object? sender, EventArgs e)
    {
        if (_allowExit || IsDisposed || Disposing) return;
        if (Interlocked.CompareExchange(ref _telemetryTickInFlight, 1, 0) != 0)
            return;

        Task.Run(() =>
        {
            try
            {
                if (_allowExit || IsDisposed) return;
                var snap = _smu.ReadWindowsUserSpaceTelemetry();
                PostEvent("telemetry", snap);
            }
            catch
            {
                // Ignore background telemetry push errors during shutdown/sleep transitions
            }
            finally
            {
                Interlocked.Exchange(ref _telemetryTickInFlight, 0);
            }
        });
    }

    private void CleanupOnExit()
    {
        if (Interlocked.Exchange(ref _cleanedUp, 1) != 0)
            return;

        _allowExit = true;
        try { _telemetryTimer.Stop(); } catch { }
        try { _driveGuardTimer.Stop(); } catch { }
        try { _scenarios.Dispose(); } catch { }
        try { _powerCli.CleanupOnExit(); } catch { }
    }

    private static Icon CreateAppIcon()
    {
        using var bmp = new Bitmap(64, 64);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var bgBrush = new LinearGradientBrush(new Rectangle(0, 0, 64, 64), Color.FromArgb(255, 108, 71), Color.FromArgb(230, 57, 70), 45f);
        using var path = new GraphicsPath();
        path.AddArc(2, 2, 16, 16, 180, 90);
        path.AddArc(46, 2, 16, 16, 270, 90);
        path.AddArc(46, 46, 16, 16, 0, 90);
        path.AddArc(2, 46, 16, 16, 90, 90);
        path.CloseFigure();
        g.FillPath(bgBrush, path);

        using var pen = new Pen(Color.White, 4.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, new[]
        {
            new PointF(12, 34),
            new PointF(22, 34),
            new PointF(28, 17),
            new PointF(35, 47),
            new PointF(42, 28),
            new PointF(46, 34),
            new PointF(53, 34)
        });

        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CleanupOnExit();
            _telemetryTimer.Dispose();
            _driveGuardTimer.Dispose();
            _smu.Dispose();
            _trayIcon.Dispose();
            _webView.Dispose();
        }
        base.Dispose(disposing);
    }
}
