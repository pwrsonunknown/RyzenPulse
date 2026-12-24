using System.Diagnostics;
using System.Text.Json;

namespace RyzenPulse.Backend;

public sealed class AppSettings
{
    public bool DryRun { get; set; } = SafePowerCli.DRY_RUN_DEFAULT;
    public bool AutoStartOnBoot { get; set; } = true;
    public bool MinimizeOnLaunch { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public int ReApplyIntervalSeconds { get; set; } = 45;
    public int StatusUpdateIntervalMs { get; set; } = 1000;
    public string Theme { get; set; } = "dark"; // dark | light

    public string OnStartPreset { get; set; } = "";
    public string OnAcPluggedInPreset { get; set; } = "";
    public string OnBatteryPreset { get; set; } = "";
    public string OnSessionResumePreset { get; set; } = "";

    public bool SupporterUnlocked { get; set; }
    public int SupportLaunchCount { get; set; }
    public DateTime? LastSupportPromptUtc { get; set; }
}

public sealed class AppConfig
{
    public TuningValues CurrentTuning { get; set; } = new();
    public Dictionary<string, TuningValues> Presets { get; set; } = new();
    public AppSettings Settings { get; set; } = new();
    public bool MigratedFromRyzenController { get; set; }
}

public sealed class SettingsManager
{
    public const int MaxPresetNameLength = 80;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly object _sync = new();
    private readonly bool _isCustomDirectory;

    public string ConfigDirectory { get; }
    public string ConfigPath { get; }
    public AppConfig Config { get; private set; }

    public SettingsManager(string? customDirectory = null)
    {
        _isCustomDirectory = !string.IsNullOrWhiteSpace(customDirectory);
        ConfigDirectory = _isCustomDirectory
            ? Path.GetFullPath(customDirectory!)
            : Path.Combine(AppContext.BaseDirectory, "Data");
        ConfigPath = Path.Combine(ConfigDirectory, "config.json");
        if (!Win32PawnIoTransport.HasReparsePointInPath(ConfigDirectory))
        {
            Directory.CreateDirectory(ConfigDirectory);
        }
        Config = LoadOrMigrate();
    }

    private AppConfig LoadOrMigrate()
    {
        if (!Win32PawnIoTransport.HasReparsePointInPath(ConfigPath) && File.Exists(ConfigPath))
        {
            try
            {
                var json = File.ReadAllText(ConfigPath);
                var loaded = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts);
                if (loaded != null)
                {
                    SanitizeConfig(loaded);
                    return loaded;
                }

                BackupCorruptedConfig();
            }
            catch
            {
                BackupCorruptedConfig();
            }
        }

        var cfg = new AppConfig();
        cfg.Settings.DryRun = SafePowerCli.DRY_RUN_DEFAULT;
        SeedDefaultPresets(cfg);
        if (!_isCustomDirectory)
        {
            TryMigrateFromLegacyRyzenController(cfg);
        }
        SanitizeConfig(cfg);
        Save(cfg);
        return cfg;
    }

    private void BackupCorruptedConfig()
    {
        try
        {
            if (Win32PawnIoTransport.HasReparsePointInPath(ConfigPath) ||
                Win32PawnIoTransport.HasReparsePointInPath(ConfigDirectory))
            {
                return;
            }
            if (!File.Exists(ConfigPath)) return;
            string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            string backupPath = Path.Combine(ConfigDirectory, $"config.json.corrupt.{stamp}.bak");
            if (Win32PawnIoTransport.HasReparsePointInPath(backupPath)) return;
            File.Copy(ConfigPath, backupPath, overwrite: true);
        }
        catch
        {
            // Best-effort backup of corrupted config
        }
    }

    public static void SanitizeConfig(AppConfig cfg)
    {
        cfg.Settings ??= new AppSettings();
        cfg.Settings.ReApplyIntervalSeconds = Math.Clamp(cfg.Settings.ReApplyIntervalSeconds, 0, 600);
        cfg.Settings.StatusUpdateIntervalMs = Math.Clamp(cfg.Settings.StatusUpdateIntervalMs, 500, 10000);
        cfg.Settings.Theme = cfg.Settings.Theme == "light" ? "light" : "dark";

        cfg.CurrentTuning = SafePowerCli.ClampTuning(cfg.CurrentTuning);

        cfg.Presets ??= new Dictionary<string, TuningValues>();
        foreach (string key in cfg.Presets.Keys.ToList())
        {
            cfg.Presets[key] = SafePowerCli.ClampTuning(cfg.Presets[key]);
        }

        static string NormalizeScenarioPreset(string? name, Dictionary<string, TuningValues> presets)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            string trimmed = name.Trim();
            return presets.ContainsKey(trimmed) ? trimmed : "";
        }

        cfg.Settings.OnStartPreset = NormalizeScenarioPreset(cfg.Settings.OnStartPreset, cfg.Presets);
        cfg.Settings.OnAcPluggedInPreset = NormalizeScenarioPreset(cfg.Settings.OnAcPluggedInPreset, cfg.Presets);
        cfg.Settings.OnBatteryPreset = NormalizeScenarioPreset(cfg.Settings.OnBatteryPreset, cfg.Presets);
        cfg.Settings.OnSessionResumePreset = NormalizeScenarioPreset(cfg.Settings.OnSessionResumePreset, cfg.Presets);
    }

    private static void SeedDefaultPresets(AppConfig cfg)
    {
        cfg.Presets["Cool & Quiet (80°C)"] = SafePowerCli.ClampTuning(new TuningValues
        {
            TctlTempEnabled = true,
            TctlTemp = 80,
            StapmLimitEnabled = true,
            StapmLimit = 25,
            PowerProfile = "power_saving"
        });
        cfg.Presets["Balanced Gaming (85°C)"] = SafePowerCli.ClampTuning(new TuningValues
        {
            TctlTempEnabled = true,
            TctlTemp = 85,
            StapmLimitEnabled = true,
            StapmLimit = 35,
            FastLimitEnabled = true,
            FastLimit = 45,
            SlowLimitEnabled = true,
            SlowLimit = 35,
            PowerProfile = "max_performance"
        });
        cfg.Presets["Battery Saver (15W)"] = SafePowerCli.ClampTuning(new TuningValues
        {
            TctlTempEnabled = true,
            TctlTemp = 75,
            StapmLimitEnabled = true,
            StapmLimit = 15,
            FastLimitEnabled = true,
            FastLimit = 20,
            SlowLimitEnabled = true,
            SlowLimit = 15,
            PowerProfile = "power_saving"
        });
    }

    private static void TryMigrateFromLegacyRyzenController(AppConfig cfg)
    {
        try
        {
            string legacyPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ryzen-controller",
                "Settings");

            if (!File.Exists(legacyPath)) return;

            using var doc = JsonDocument.Parse(File.ReadAllText(legacyPath));
            var root = doc.RootElement;
            JsonElement verNode = default;

            if (root.TryGetProperty("2_6_0", out var v26)) verNode = v26;
            else if (root.TryGetProperty("2_5_4", out var v25)) verNode = v25;
            else return;

            if (!verNode.TryGetProperty("appContext", out var ctx)) return;

            if (ctx.TryGetProperty("currentSettings", out var cs))
            {
                cfg.CurrentTuning = ParseLegacyPreset(cs);
            }

            if (ctx.TryGetProperty("settings", out var s))
            {
                if (s.TryGetProperty("autoStartOnBoot", out var b) && b.ValueKind == JsonValueKind.True)
                    cfg.Settings.AutoStartOnBoot = true;
                if (s.TryGetProperty("minimizeOnLaunch", out var ml) && ml.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    cfg.Settings.MinimizeOnLaunch = ml.GetBoolean();
                if (s.TryGetProperty("minimizeToTray", out var mt) && mt.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    cfg.Settings.MinimizeToTray = mt.GetBoolean();
                if (s.TryGetProperty("reApplyPeriodically", out var ra))
                {
                    if (ra.ValueKind == JsonValueKind.String && int.TryParse(ra.GetString(), out int sec))
                        cfg.Settings.ReApplyIntervalSeconds = sec;
                    else if (ra.ValueKind == JsonValueKind.Number)
                        cfg.Settings.ReApplyIntervalSeconds = ra.GetInt32();
                }
                if (s.TryGetProperty("statusUpdateInterval", out var sui) && sui.ValueKind == JsonValueKind.Number)
                    cfg.Settings.StatusUpdateIntervalMs = Math.Max(500, sui.GetInt32());
            }

            if (ctx.TryGetProperty("presets", out var presets) && presets.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in presets.EnumerateObject())
                {
                    cfg.Presets[prop.Name] = ParseLegacyPreset(prop.Value);
                }
            }

            cfg.MigratedFromRyzenController = true;
        }
        catch
        {
            // Ignore malformed legacy settings
        }
    }

    private static TuningValues ParseLegacyPreset(JsonElement el)
    {
        var t = new TuningValues();
        static (bool enabled, int val) Read(JsonElement parent, string key, int fallback)
        {
            if (parent.TryGetProperty(key, out var node))
            {
                bool en = node.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True;
                int v = node.TryGetProperty("value", out var val) && val.TryGetInt32(out int parsed) ? parsed : fallback;
                return (en, v);
            }
            return (false, fallback);
        }

        static int NormalizeWatts(int raw) => raw >= 1000 ? raw / 1000 : raw;

        (t.TctlTempEnabled, t.TctlTemp) = Read(el, "--tctl-temp=", 85);
        (t.StapmLimitEnabled, int rawStapm) = Read(el, "--stapm-limit=", 25);
        t.StapmLimit = NormalizeWatts(rawStapm);
        (t.StapmTimeEnabled, t.StapmTime) = Read(el, "--stapm-time=", 900);
        (t.FastLimitEnabled, int rawFast) = Read(el, "--fast-limit=", 25);
        t.FastLimit = NormalizeWatts(rawFast);
        (t.SlowLimitEnabled, int rawSlow) = Read(el, "--slow-limit=", 25);
        t.SlowLimit = NormalizeWatts(rawSlow);
        (t.SlowTimeEnabled, t.SlowTime) = Read(el, "--slow-time=", 60);
        (t.VrmMaxCurrentEnabled, t.VrmMaxCurrent) = Read(el, "--vrmmax-current=", 45);
        (t.Psi0CurrentEnabled, t.Psi0Current) = Read(el, "--psi0-current=", 20);
        (t.MinGfxClkEnabled, t.MinGfxClk) = Read(el, "--min-gfxclk=", 400);
        (t.MaxGfxClkEnabled, t.MaxGfxClk) = Read(el, "--max-gfxclk=", 2200);
        (t.MinFclkEnabled, t.MinFclk) = Read(el, "--min-fclk-frequency=", 800);
        (t.MaxFclkEnabled, t.MaxFclk) = Read(el, "--max-fclk-frequency=", 1200);

        return SafePowerCli.ClampTuning(t);
    }

    public TuningValues GetCurrentTuningSnapshot()
    {
        lock (_sync)
        {
            return SafePowerCli.ClampTuning(Config.CurrentTuning);
        }
    }

    public AppSettings GetSettingsSnapshot()
    {
        lock (_sync)
        {
            return CloneSettings(Config.Settings);
        }
    }

    public bool TryGetPreset(string? name, out TuningValues preset)
    {
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(name) && Config.Presets.TryGetValue(name, out var found))
            {
                preset = SafePowerCli.ClampTuning(found);
                return true;
            }
            preset = new TuningValues();
            return false;
        }
    }

    public TuningValues UpdateCurrentTuning(TuningValues? tuning)
    {
        lock (_sync)
        {
            var clamped = SafePowerCli.ClampTuning(tuning);
            Config.CurrentTuning = clamped;
            SaveLocked();
            return clamped.Clone();
        }
    }

    public AppSettings UpdateSettings(AppSettings? newSettings)
    {
        lock (_sync)
        {
            Config.Settings = newSettings != null ? CloneSettings(newSettings) : new AppSettings();
            SaveLocked();
            return CloneSettings(Config.Settings);
        }
    }

    public static string NormalizePresetName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Preset name cannot be empty or whitespace.", nameof(name));

        string trimmed = name.Trim();
        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
                throw new ArgumentException("Preset name contains invalid control characters.", nameof(name));
        }

        if (trimmed.Length > MaxPresetNameLength)
            trimmed = trimmed[..MaxPresetNameLength].TrimEnd();

        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("Preset name cannot be empty.", nameof(name));

        return trimmed;
    }

    public Dictionary<string, TuningValues> SavePreset(string name, TuningValues? tuning)
    {
        string safeName = NormalizePresetName(name);
        lock (_sync)
        {
            Config.Presets[safeName] = SafePowerCli.ClampTuning(tuning);
            SaveLocked();
            return ClonePresets(Config.Presets);
        }
    }

    public Dictionary<string, TuningValues> DeletePreset(string name)
    {
        lock (_sync)
        {
            Config.Presets.Remove(name);
            SaveLocked();
            return ClonePresets(Config.Presets);
        }
    }

    public void Save(AppConfig? newConfig = null)
    {
        lock (_sync)
        {
            if (newConfig != null) Config = newConfig;
            SaveLocked();
        }
    }

    private void SaveLocked()
    {
        SanitizeConfig(Config);
        string tempPath = Path.Combine(ConfigDirectory, "config.json.tmp");
        if (Win32PawnIoTransport.HasReparsePointInPath(ConfigDirectory) ||
            Win32PawnIoTransport.HasReparsePointInPath(ConfigPath) ||
            Win32PawnIoTransport.HasReparsePointInPath(tempPath))
        {
            throw new IOException($"Refused config write through NTFS reparse point in '{ConfigDirectory}'.");
        }

        string json = JsonSerializer.Serialize(Config, JsonOpts);
        Directory.CreateDirectory(ConfigDirectory);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, ConfigPath, overwrite: true);
    }

    private static AppSettings CloneSettings(AppSettings s) => new()
    {
        DryRun = s.DryRun,
        AutoStartOnBoot = s.AutoStartOnBoot,
        MinimizeOnLaunch = s.MinimizeOnLaunch,
        MinimizeToTray = s.MinimizeToTray,
        ReApplyIntervalSeconds = s.ReApplyIntervalSeconds,
        StatusUpdateIntervalMs = s.StatusUpdateIntervalMs,
        Theme = s.Theme,
        OnStartPreset = s.OnStartPreset,
        OnAcPluggedInPreset = s.OnAcPluggedInPreset,
        OnBatteryPreset = s.OnBatteryPreset,
        OnSessionResumePreset = s.OnSessionResumePreset,
        SupporterUnlocked = s.SupporterUnlocked,
        SupportLaunchCount = s.SupportLaunchCount,
        LastSupportPromptUtc = s.LastSupportPromptUtc
    };

    private static Dictionary<string, TuningValues> ClonePresets(Dictionary<string, TuningValues> presets)
    {
        var copy = new Dictionary<string, TuningValues>(presets.Count, presets.Comparer);
        foreach (var kv in presets)
        {
            copy[kv.Key] = SafePowerCli.ClampTuning(kv.Value);
        }
        return copy;
    }

    /// <summary>
    /// Registers or removes an elevated Windows Task Scheduler logon task (no VBS scripts!).
    /// </summary>
    public static (bool Ok, string Message) SetAutoStartTask(bool enable, bool dryRun = false)
    {
        const string taskName = "RyzenPulse_AutoStart";
        if (dryRun)
        {
            return (true, enable
                ? "[DRY_RUN] Simulated Task Scheduler auto-start enable."
                : "[DRY_RUN] Simulated Task Scheduler auto-start disable.");
        }

        try
        {
            if (!enable)
            {
                RunSchtasks(new[] { "/Delete", "/TN", taskName, "/F" });
                return (true, "Auto-start disabled.");
            }

            string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (string.IsNullOrEmpty(exePath))
                return (false, "Executable path could not be determined.");

            // Create an elevated ONLOGON task so Windows starts RyzenPulse cleanly without a UAC prompt or VBS hack
            var args = new[]
            {
                "/Create",
                "/TN", taskName,
                "/TR", $"\"{exePath}\" --minimized",
                "/SC", "ONLOGON",
                "/RL", "HIGHEST",
                "/F"
            };
            var (code, output) = RunSchtasks(args);
            return code == 0
                ? (true, "Auto-start enabled via Windows Task Scheduler.")
                : (false, $"Task Scheduler returned {code}: {output}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static (int ExitCode, string Output) RunSchtasks(IEnumerable<string> arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe"),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }
        using var proc = Process.Start(psi)!;
        string outStr = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(true); } catch { }
            return (-2, "schtasks.exe timed out.");
        }
        return (proc.ExitCode, outStr.Trim());
    }
}
