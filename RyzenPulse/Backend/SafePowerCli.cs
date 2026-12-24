using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RyzenPulse.Backend;

/// <summary>
/// Safe power and thermal controller wrapping Windows <c>powercfg.exe</c> and the signed <c>PawnIO</c> driver (<c>RyzenSMU</c>).
/// Enforces strict Cezanne limits (70-95 C, 15000-45000 mW across STAPM/Slow/Fast/TctlTemp only),
/// defaults to DRY_RUN on first launch, blocks PawnIO writes whenever anti-cheat processes are active,
/// and tracks applied state for guaranteed synchronous exit/crash/signal restoration.
/// </summary>
public sealed class SafePowerCli : IDisposable
{
    public const bool DRY_RUN_DEFAULT = true;

    public const int MinTctlTempC = 70;
    public const int MaxTctlTempC = 95;
    public const int MinPowerMw = 15000;
    public const int MaxPowerMw = 45000;
    public const int MinPowerW = MinPowerMw / 1000; // 15 W
    public const int MaxPowerW = MaxPowerMw / 1000; // 45 W

    public const int FallbackRestoreTempC = 85;
    public const int FallbackRestorePowerMw = 35000;

    public const int MinProcThrottlePct = 5;
    public const int MaxProcThrottleMinPct = 100;
    public const int MinProcThrottleMaxPct = 50;
    public const int MaxProcThrottleMaxPct = 100;

    private const int CliTimeoutMs = 5000;
    private const int CleanupTimeoutMs = 2500;

    private const string ProcThrottleMinGuid = "893dee8e-2bef-41e0-89c6-b55d0929964c";
    private const string ProcThrottleMaxGuid = "bc5038f7-23e0-4960-96da-33abaf5935ec";
    private const string PerfBoostModeGuid = "be337238-0d82-4146-a960-4f3749d470c7";

    private static readonly HashSet<string> AllowedPowerCfgSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "PROCTHROTTLEMIN",
        "PROCTHROTTLEMAX",
        "PERFBOOSTMODE"
    };

    private static readonly object RegistryLock = new();
    private static readonly object GlobalCliLock = new();
    private static readonly List<WeakReference<SafePowerCli>> LiveInstances = new();

    private readonly PawnIoSmuBridge _pawnIo;
    private volatile bool _dryRun = DRY_RUN_DEFAULT;
    private bool _baselineCaptured;
    private int _baselineMinAc = 5;
    private int _baselineMinDc = 5;
    private int _baselineMaxAc = 100;
    private int _baselineMaxDc = 100;
    private int? _baselineBoostAc;
    private int? _baselineBoostDc;
    private bool _powerCfgModifiedInSession;
    private bool _perfBoostModifiedInSession;
    private bool _pawnIoAppliedInSession;
    private bool _cleanedUp;

    public bool DRY_RUN
    {
        get => _dryRun;
        set { lock (GlobalCliLock) _dryRun = value; }
    }

    public bool DryRun
    {
        get => DRY_RUN;
        set => DRY_RUN = value;
    }

    public SafePowerCli(bool dryRun = DRY_RUN_DEFAULT) : this(dryRun, null)
    {
    }

    public SafePowerCli(bool dryRun, IPawnIoTransport? pawnIoTransport)
    {
        _dryRun = dryRun;
        _pawnIo = new PawnIoSmuBridge(pawnIoTransport);
        lock (RegistryLock)
        {
            LiveInstances.RemoveAll(wr => !wr.TryGetTarget(out _));
            LiveInstances.Add(new WeakReference<SafePowerCli>(this));
        }
    }

    public PawnIoAvailability GetPawnIoAvailability() => _pawnIo.CheckAvailability();

    /// <summary>
    /// Enforces strict thermal (70-95 C), power (15-45 W / 15000-45000 mW), and cross-parameter bounds.
    /// </summary>
    public static TuningValues ClampTuning(TuningValues? input)
    {
        var t = input?.Clone() ?? new TuningValues();
        return t.Sanitize();
    }

    /// <summary>
    /// Checks live OS processes for Riot Vanguard (<c>vgc</c> / <c>vgtray</c>) or FACEIT Anti-Cheat (<c>faceit*</c>).
    /// </summary>
    public static bool IsAntiCheatRunning(out IReadOnlyList<string> detectedProcesses)
    {
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Process[] procs = Array.Empty<Process>();
        try
        {
            procs = Process.GetProcesses();
            foreach (var proc in procs)
            {
                try
                {
                    string name = proc.ProcessName;
                    if (IsBlockedAntiCheatProcess(name))
                    {
                        matches.Add(name);
                    }
                }
                catch
                {
                    // Process may have exited during enumeration
                }
            }
        }
        catch
        {
            // Ignore enumeration failures cleanly
        }
        finally
        {
            foreach (var proc in procs)
            {
                try { proc.Dispose(); } catch { }
            }
        }

        detectedProcesses = matches.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        return detectedProcesses.Count > 0;
    }

    private static bool IsBlockedAntiCheatProcess(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        return processName.Equals("vgc", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("vgtray", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("faceit", StringComparison.OrdinalIgnoreCase)
            || processName.StartsWith("faceit", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("EasyAntiCheat", StringComparison.OrdinalIgnoreCase)
            || processName.StartsWith("EasyAntiCheat", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("BEService", StringComparison.OrdinalIgnoreCase)
            || processName.StartsWith("BEService", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("BEDaisy", StringComparison.OrdinalIgnoreCase);
    }

    public static string? FindPowerCfgPath()
    {
        string sysPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "powercfg.exe");
        return File.Exists(sysPath) ? sysPath : null;
    }

    public (string Guid, string Name) GetActivePowerScheme()
    {
        lock (GlobalCliLock)
        {
            if (_dryRun)
                return ("", "Dry-Run Mode");

            string? powerCfg = FindPowerCfgPath();
            if (powerCfg == null) return ("", "Unavailable");

            var (exitCode, output) = RunProcess(powerCfg, new[] { "/getactivescheme" }, Path.GetDirectoryName(powerCfg)!, CliTimeoutMs);
            if (exitCode != 0 || string.IsNullOrWhiteSpace(output))
                return ("", "Unknown");

            var m = Regex.Match(output, @"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\s*\(([^)]+)\)");
            if (m.Success)
                return (m.Groups[1].Value, m.Groups[2].Value.Trim());

            var guidOnly = Regex.Match(output, @"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})");
            return guidOnly.Success ? (guidOnly.Groups[1].Value, "Active Plan") : ("", output.Trim());
        }
    }

    public ApplyResult ApplyTuning(TuningValues rawTuning)
    {
        var result = new ApplyResult();
        var tuning = ClampTuning(rawTuning);

        lock (GlobalCliLock)
        {
            if (_cleanedUp)
            {
                result.Success = false;
                result.Warnings.Add("Aborted ApplyTuning: SafePowerCli teardown has already started.");
                result.Message = "Aborted: teardown in progress or completed.";
                return result;
            }

            bool dryRun = _dryRun;
            if (dryRun)
            {
                ApplyBoundedPowerCfg(tuning, dryRun: true, result);
                ApplyBoundedPawnIo(rawTuning, tuning, dryRun: true, result, out bool dryRunAcBlocked);

                result.Success = !dryRunAcBlocked;
                result.Message = dryRunAcBlocked
                    ? string.Join("; ", result.Warnings)
                    : (result.Applied.Count > 0
                        ? $"[DRY_RUN] Simulated {result.Applied.Count} bounded command(s) — no hardware changes made."
                        : "[DRY_RUN] No enabled tuning parameters to simulate.");
                return result;
            }

            CapturePowerCfgBaselineIfNeeded();
            ApplyBoundedPowerCfg(tuning, dryRun: false, result);
            ApplyBoundedPawnIo(rawTuning, tuning, dryRun: false, result, out bool pawnIoBlocked);

            result.Success = !pawnIoBlocked && (result.Applied.Count > 0 || result.Warnings.Count == 0);
            if (pawnIoBlocked)
            {
                result.Message = result.Applied.Count > 0
                    ? $"Partial apply (PawnIO blocked by anti-cheat; powercfg applied): {string.Join("; ", result.Warnings)}"
                    : string.Join("; ", result.Warnings);
            }
            else
            {
                result.Message = result.Applied.Count > 0
                    ? $"Applied {result.Applied.Count} bounded control operation(s)."
                    : (result.Warnings.Count > 0 ? string.Join("; ", result.Warnings) : "No enabled parameters to apply.");
            }
            return result;
        }
    }

    private void ApplyBoundedPowerCfg(TuningValues tuning, bool dryRun, ApplyResult result)
    {
        bool shouldTouchPowerCfg = tuning.PowerProfile != "none"
            || tuning.TctlTempEnabled
            || tuning.StapmLimitEnabled
            || tuning.FastLimitEnabled
            || tuning.SlowLimitEnabled;

        if (!shouldTouchPowerCfg) return;

        var (minAc, minDc, maxAc, maxDc, boostMode) = ComputeBoundedPowerCfgTargets(tuning);
        var commands = new List<string[]>
        {
            BuildPowerCfgIndexArgs(ac: true, "PROCTHROTTLEMIN", minAc),
            BuildPowerCfgIndexArgs(ac: false, "PROCTHROTTLEMIN", minDc),
            BuildPowerCfgIndexArgs(ac: true, "PROCTHROTTLEMAX", maxAc),
            BuildPowerCfgIndexArgs(ac: false, "PROCTHROTTLEMAX", maxDc),
        };

        if (boostMode.HasValue)
        {
            commands.Add(BuildPowerCfgIndexArgs(ac: true, "PERFBOOSTMODE", boostMode.Value));
            commands.Add(BuildPowerCfgIndexArgs(ac: false, "PERFBOOSTMODE", boostMode.Value));
        }

        if (dryRun)
        {
            foreach (var args in commands)
            {
                result.Applied.Add($"[DRY_RUN] powercfg.exe {string.Join(' ', args)}");
            }
            result.Applied.Add("[DRY_RUN] powercfg.exe /setactive SCHEME_CURRENT");
            return;
        }

        string? powerCfg = FindPowerCfgPath();
        if (powerCfg == null)
        {
            result.Warnings.Add("powercfg.exe not found in System32.");
            return;
        }

        string workDir = Path.GetDirectoryName(powerCfg)!;
        int succeeded = 0;

        foreach (var args in commands)
        {
            bool isPerfBoost = args.Contains("PERFBOOSTMODE", StringComparer.OrdinalIgnoreCase);
            var (code, errOut) = RunProcess(powerCfg, args, workDir, CliTimeoutMs);
            if (code == 0)
            {
                succeeded++;
                _powerCfgModifiedInSession = true;
                if (isPerfBoost)
                    _perfBoostModifiedInSession = true;
            }
            else if (!isPerfBoost)
            {
                result.Warnings.Add($"powercfg {args[2]} failed ({code}): {errOut}");
            }
        }

        var (actCode, actErr) = RunProcess(powerCfg, new[] { "/setactive", "SCHEME_CURRENT" }, workDir, CliTimeoutMs);
        if (actCode == 0 && succeeded > 0)
        {
            result.Applied.Add($"powercfg PROCTHROTTLEMIN={minAc}%/{minDc}%, MAX={maxAc}%/{maxDc}%");
        }
        else if (actCode != 0)
        {
            result.Warnings.Add($"powercfg /setactive failed ({actCode}): {actErr}");
        }
    }

    private void ApplyBoundedPawnIo(
        TuningValues rawTuning,
        TuningValues clampedTuning,
        bool dryRun,
        ApplyResult result,
        out bool blockedByAntiCheat)
    {
        blockedByAntiCheat = false;

        if (PawnIoSmuBridge.HasForbiddenSmuParameters(rawTuning))
        {
            result.Warnings.Add("Forbidden SMU parameters (CO, VRM/PSI0 current, iGPU/FCLK clocks, APU Skin Temp, boost timers) are permanently disabled and were skipped.");
        }

        var previewOps = BuildAllowedPawnIoPreviewList(clampedTuning);
        if (previewOps.Count == 0) return;

        // Hard process guard: block PawnIO SMU writes whenever anti-cheat is active
        if (IsAntiCheatRunning(out var acProcs))
        {
            blockedByAntiCheat = true;
            result.Warnings.Add($"Blocked PawnIO SMU write: anti-cheat active ({string.Join(", ", acProcs)}).");
            return;
        }

        if (dryRun)
        {
            foreach (string op in previewOps)
            {
                result.Applied.Add($"[DRY_RUN] {op}");
            }
            return;
        }

        // Re-check immediately prior to PawnIO mailbox transaction to minimize TOCTOU window
        if (IsAntiCheatRunning(out var lateAcProcs))
        {
            blockedByAntiCheat = true;
            result.Warnings.Add($"Blocked PawnIO SMU write: anti-cheat active ({string.Join(", ", lateAcProcs)}).");
            return;
        }

        // Pass sanitized tuning (forbidden flags cleared) to bridge so it executes ONLY the 4 allowed Cezanne limits
        var safeOnlyTuning = new TuningValues
        {
            TctlTempEnabled = clampedTuning.TctlTempEnabled,
            TctlTemp = clampedTuning.TctlTemp,
            StapmLimitEnabled = clampedTuning.StapmLimitEnabled,
            StapmLimit = clampedTuning.StapmLimit,
            SlowLimitEnabled = clampedTuning.SlowLimitEnabled,
            SlowLimit = clampedTuning.SlowLimit,
            FastLimitEnabled = clampedTuning.FastLimitEnabled,
            FastLimit = clampedTuning.FastLimit,
            PowerProfile = clampedTuning.PowerProfile
        };

        bool anyApplied = _pawnIo.TryApplyCezanneLimits(safeOnlyTuning, out var smuApplied, out var smuWarnings);
        if (anyApplied)
        {
            _pawnIoAppliedInSession = true;
            result.Applied.AddRange(smuApplied);
        }

        foreach (string w in smuWarnings)
        {
            result.Warnings.Add(w);
        }
    }

    private static List<string> BuildAllowedPawnIoPreviewList(TuningValues tuning)
    {
        var ops = new List<string>();

        if (tuning.TctlTempEnabled)
        {
            int tempC = Math.Clamp(tuning.TctlTemp, MinTctlTempC, MaxTctlTempC);
            ops.Add($"PawnIO Cezanne TctlTemp={tempC}°C (cmd=0x19)");
        }

        if (tuning.StapmLimitEnabled)
        {
            int mw = Math.Clamp(tuning.StapmLimit * 1000, MinPowerMw, MaxPowerMw);
            ops.Add($"PawnIO Cezanne StapmLimit={mw}mW (cmd=0x14)");
        }

        if (tuning.SlowLimitEnabled)
        {
            int mw = Math.Clamp(tuning.SlowLimit * 1000, MinPowerMw, MaxPowerMw);
            ops.Add($"PawnIO Cezanne SlowLimit={mw}mW (cmd=0x16)");
        }

        if (tuning.FastLimitEnabled)
        {
            int mw = Math.Clamp(tuning.FastLimit * 1000, MinPowerMw, MaxPowerMw);
            ops.Add($"PawnIO Cezanne FastLimit={mw}mW (cmd=0x15)");
        }

        return ops;
    }

    private static (int MinAc, int MinDc, int MaxAc, int MaxDc, int? BoostMode) ComputeBoundedPowerCfgTargets(TuningValues tuning)
    {
        int minAc = 5;
        int minDc = 5;
        int maxAc = 100;
        int maxDc = 100;
        int? boostMode = null;

        if (tuning.PowerProfile == "power_saving")
        {
            minAc = 5;
            minDc = 5;
            maxAc = 95;
            maxDc = 85;
            boostMode = 4; // Efficient Enabled
        }
        else if (tuning.PowerProfile == "max_performance")
        {
            minAc = 5;
            minDc = 5;
            maxAc = 100;
            maxDc = 100;
            boostMode = 2; // Aggressive
        }
        else if (tuning.TctlTempEnabled || tuning.StapmLimitEnabled)
        {
            if ((tuning.TctlTempEnabled && tuning.TctlTemp <= 75) || (tuning.StapmLimitEnabled && tuning.StapmLimit <= 20))
            {
                maxAc = 98;
                maxDc = 90;
            }
        }

        return (
            Math.Clamp(minAc, MinProcThrottlePct, MaxProcThrottleMinPct),
            Math.Clamp(minDc, MinProcThrottlePct, MaxProcThrottleMinPct),
            Math.Clamp(maxAc, MinProcThrottleMaxPct, MaxProcThrottleMaxPct),
            Math.Clamp(maxDc, MinProcThrottleMaxPct, MaxProcThrottleMaxPct),
            boostMode.HasValue ? Math.Clamp(boostMode.Value, 0, 4) : null
        );
    }

    private static string[] BuildPowerCfgIndexArgs(bool ac, string settingAlias, int value)
    {
        if (!AllowedPowerCfgSettings.Contains(settingAlias))
            throw new ArgumentException($"Unsupported powercfg setting '{settingAlias}'.", nameof(settingAlias));

        int clamped = settingAlias.ToUpperInvariant() switch
        {
            "PROCTHROTTLEMIN" => Math.Clamp(value, MinProcThrottlePct, MaxProcThrottleMinPct),
            "PROCTHROTTLEMAX" => Math.Clamp(value, MinProcThrottleMaxPct, MaxProcThrottleMaxPct),
            "PERFBOOSTMODE" => Math.Clamp(value, 0, 4),
            _ => throw new ArgumentOutOfRangeException(nameof(settingAlias))
        };

        return new[]
        {
            ac ? "/setacvalueindex" : "/setdcvalueindex",
            "SCHEME_CURRENT",
            "SUB_PROCESSOR",
            settingAlias,
            clamped.ToString(CultureInfo.InvariantCulture)
        };
    }

    private void CapturePowerCfgBaselineIfNeeded()
    {
        if (_baselineCaptured) return;
        _baselineCaptured = true;

        string? powerCfg = FindPowerCfgPath();
        if (powerCfg == null) return;

        try
        {
            var (code, output) = RunProcess(
                powerCfg,
                new[] { "/q", "SCHEME_CURRENT", "SUB_PROCESSOR" },
                Path.GetDirectoryName(powerCfg)!,
                CliTimeoutMs);

            if (code != 0 || string.IsNullOrWhiteSpace(output)) return;

            if (TryParsePowerSettingAcDc(output, ProcThrottleMinGuid, out int minAc, out int minDc))
            {
                _baselineMinAc = Math.Clamp(minAc, MinProcThrottlePct, MaxProcThrottleMinPct);
                _baselineMinDc = Math.Clamp(minDc, MinProcThrottlePct, MaxProcThrottleMinPct);
            }

            if (TryParsePowerSettingAcDc(output, ProcThrottleMaxGuid, out int maxAc, out int maxDc))
            {
                _baselineMaxAc = Math.Clamp(maxAc, MinProcThrottleMaxPct, MaxProcThrottleMaxPct);
                _baselineMaxDc = Math.Clamp(maxDc, MinProcThrottleMaxPct, MaxProcThrottleMaxPct);
            }

            var (boostCode, boostOutput) = RunProcess(
                powerCfg,
                new[] { "/q", "SCHEME_CURRENT", "SUB_PROCESSOR", "PERFBOOSTMODE" },
                Path.GetDirectoryName(powerCfg)!,
                CliTimeoutMs);

            if (boostCode == 0 &&
                !string.IsNullOrWhiteSpace(boostOutput) &&
                TryParsePowerSettingAcDc(boostOutput, PerfBoostModeGuid, out int boostAc, out int boostDc))
            {
                _baselineBoostAc = Math.Clamp(boostAc, 0, 4);
                _baselineBoostDc = Math.Clamp(boostDc, 0, 4);
            }
        }
        catch
        {
            // Keep safe defaults (5% min, 100% max)
        }
    }

    private static bool TryParsePowerSettingAcDc(string output, string settingGuid, out int acValue, out int dcValue)
    {
        acValue = 0;
        dcValue = 0;

        int idx = output.IndexOf(settingGuid, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;

        string tail = output[idx..];
        int nextSetting = tail.IndexOf("Power Setting GUID:", 20, StringComparison.OrdinalIgnoreCase);
        int nextSubgroup = tail.IndexOf("Subgroup GUID:", 20, StringComparison.OrdinalIgnoreCase);
        int end = tail.Length;
        if (nextSetting > 0) end = Math.Min(end, nextSetting);
        if (nextSubgroup > 0) end = Math.Min(end, nextSubgroup);

        string block = tail[..end];
        var hexMatches = Regex.Matches(block, @"0x([0-9a-fA-F]{8})");
        if (hexMatches.Count < 2) return false;

        string acHex = hexMatches[^2].Groups[1].Value;
        string dcHex = hexMatches[^1].Groups[1].Value;
        return int.TryParse(acHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out acValue)
            && int.TryParse(dcHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out dcValue);
    }

    /// <summary>
    /// Idempotently restores modified powercfg and PawnIO Cezanne SMU bounds to baseline (or conservative defaults).
    /// </summary>
    public void RestoreDefaults() => CleanupOnExit();

    /// <summary>
    /// Synchronously and idempotently restores modified powercfg and PawnIO SMU bounds on exit, crash, or OS signal.
    /// All concurrent callers block until restoration completes.
    /// </summary>
    public void CleanupOnExit()
    {
        lock (GlobalCliLock)
        {
            if (_cleanedUp)
                return;

            _cleanedUp = true;

            try
            {
                if (_powerCfgModifiedInSession)
                {
                    try
                    {
                        string? powerCfg = FindPowerCfgPath();
                        if (powerCfg != null)
                        {
                            string workDir = Path.GetDirectoryName(powerCfg)!;
                            RunProcess(powerCfg, BuildPowerCfgIndexArgs(true, "PROCTHROTTLEMIN", _baselineMinAc), workDir, CleanupTimeoutMs);
                            RunProcess(powerCfg, BuildPowerCfgIndexArgs(false, "PROCTHROTTLEMIN", _baselineMinDc), workDir, CleanupTimeoutMs);
                            RunProcess(powerCfg, BuildPowerCfgIndexArgs(true, "PROCTHROTTLEMAX", _baselineMaxAc), workDir, CleanupTimeoutMs);
                            RunProcess(powerCfg, BuildPowerCfgIndexArgs(false, "PROCTHROTTLEMAX", _baselineMaxDc), workDir, CleanupTimeoutMs);
                            if (_perfBoostModifiedInSession)
                            {
                                int boostAc = _baselineBoostAc ?? 2;
                                int boostDc = _baselineBoostDc ?? 2;
                                RunProcess(powerCfg, BuildPowerCfgIndexArgs(true, "PERFBOOSTMODE", boostAc), workDir, CleanupTimeoutMs);
                                RunProcess(powerCfg, BuildPowerCfgIndexArgs(false, "PERFBOOSTMODE", boostDc), workDir, CleanupTimeoutMs);
                            }
                            RunProcess(powerCfg, new[] { "/setactive", "SCHEME_CURRENT" }, workDir, CleanupTimeoutMs);
                        }
                    }
                    catch { }
                    finally
                    {
                        _powerCfgModifiedInSession = false;
                        _perfBoostModifiedInSession = false;
                    }
                }

                if (_pawnIoAppliedInSession)
                {
                    try
                    {
                        if (!IsAntiCheatRunning(out _))
                        {
                            _pawnIo.TryRestoreCezanneDefaults(
                                FallbackRestoreTempC,
                                FallbackRestorePowerMw,
                                FallbackRestorePowerMw,
                                FallbackRestorePowerMw,
                                out _);
                        }
                    }
                    catch { }
                    finally
                    {
                        _pawnIoAppliedInSession = false;
                    }
                }
            }
            finally
            {
                _powerCfgModifiedInSession = false;
                _perfBoostModifiedInSession = false;
                _pawnIoAppliedInSession = false;
            }
        }
    }

    public static void EmergencyCleanupAll()
    {
        List<SafePowerCli> snapshot = new();
        lock (RegistryLock)
        {
            for (int i = LiveInstances.Count - 1; i >= 0; i--)
            {
                if (LiveInstances[i].TryGetTarget(out var inst))
                    snapshot.Add(inst);
                else
                    LiveInstances.RemoveAt(i);
            }
        }

        foreach (var inst in snapshot)
        {
            try { inst.CleanupOnExit(); } catch { }
        }
    }

    private static (int ExitCode, string Output) RunProcess(string filePath, IEnumerable<string> arguments, string workingDirectory, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = filePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi);
        if (proc == null)
            return (-1, $"Failed to start {Path.GetFileName(filePath)}.");

        string stdout = "";
        string stderr = "";
        var outTask = Task.Run(() => { try { stdout = proc.StandardOutput.ReadToEnd(); } catch { } });
        var errTask = Task.Run(() => { try { stderr = proc.StandardError.ReadToEnd(); } catch { } });

        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(true); } catch { }
            return (-2, $"{Path.GetFileName(filePath)} timed out after {timeoutMs} ms.");
        }

        Task.WaitAll(new[] { outTask, errTask }, 500);
        string combined = (stdout + Environment.NewLine + stderr).Trim();
        return (proc.ExitCode, combined);
    }

    public void Dispose()
    {
        CleanupOnExit();
        _pawnIo.Dispose();
    }
}
