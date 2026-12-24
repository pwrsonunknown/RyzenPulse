using System.Management;

namespace RyzenPulse.Backend;

public enum RyzenCodeName
{
    Undefined = -1,
    Colfax = 0,
    Renoir = 1,
    Picasso = 2,
    Matisse = 3,
    Threadripper = 4,
    CastlePeak = 5,
    RavenRidge = 6,
    RavenRidge2 = 7,
    SummitRidge = 8,
    PinnacleRidge = 9,
    Rembrandt = 10,
    Vermeer = 11,
    Vangogh = 12,
    Cezanne = 13,
    Milan = 14,
    Dali = 15,
    Raphael = 16,
    GraniteRidge = 17,
    Naples = 18,
    FireFlight = 19,
    Rome = 20,
    Chagall = 21,
    Lucienne = 22,
    Phoenix = 23,
    Phoenix2 = 24,
    Mendocino = 25,
    Genoa = 26,
    StormPeak = 27,
    DragonRange = 28,
    Mero = 29,
    HawkPoint = 30,
    StrixPoint = 31,
    StrixHalo = 32,
    KrackanPoint = 33,
    KrackanPoint2 = 34
}

public sealed class TuningValues
{
    public bool TctlTempEnabled { get; set; }
    public int TctlTemp { get; set; } = 85;

    public bool StapmLimitEnabled { get; set; }
    public int StapmLimit { get; set; } = 25;

    public bool StapmTimeEnabled { get; set; }
    public int StapmTime { get; set; } = 900;

    public bool FastLimitEnabled { get; set; }
    public int FastLimit { get; set; } = 35;

    public bool SlowLimitEnabled { get; set; }
    public int SlowLimit { get; set; } = 25;

    public bool SlowTimeEnabled { get; set; }
    public int SlowTime { get; set; } = 60;

    public bool VrmMaxCurrentEnabled { get; set; }
    public int VrmMaxCurrent { get; set; } = 65;

    public bool VrmSocMaxCurrentEnabled { get; set; }
    public int VrmSocMaxCurrent { get; set; } = 25;

    public bool Psi0CurrentEnabled { get; set; }
    public int Psi0Current { get; set; } = 20;

    public bool MinGfxClkEnabled { get; set; }
    public int MinGfxClk { get; set; } = 400;

    public bool MaxGfxClkEnabled { get; set; }
    public int MaxGfxClk { get; set; } = 2000;

    public bool MinFclkEnabled { get; set; }
    public int MinFclk { get; set; } = 800;

    public bool MaxFclkEnabled { get; set; }
    public int MaxFclk { get; set; } = 1600;

    public bool ApuSkinTempEnabled { get; set; }
    public int ApuSkinTemp { get; set; } = 45;

    public bool CoAllEnabled { get; set; }
    public int CoAll { get; set; } = 0;

    public string PowerProfile { get; set; } = "none"; // none | power_saving | max_performance

    public TuningValues Clone() => (TuningValues)MemberwiseClone();

    /// <summary>
    /// Enforces strict thermal (70-95 C), power (15-45 W), time window, clock, and current bounds,
    /// including cross-parameter invariants (<c>StapmLimit &lt;= SlowLimit &lt;= FastLimit</c> and <c>SlowTime &lt;= StapmTime</c>).
    /// </summary>
    public TuningValues Sanitize()
    {
        TctlTemp = Math.Clamp(TctlTemp, SafePowerCli.MinTctlTempC, SafePowerCli.MaxTctlTempC);

        StapmLimit = Math.Clamp(StapmLimit, SafePowerCli.MinPowerW, SafePowerCli.MaxPowerW);
        SlowLimit = Math.Clamp(SlowLimit, SafePowerCli.MinPowerW, SafePowerCli.MaxPowerW);
        FastLimit = Math.Clamp(FastLimit, SafePowerCli.MinPowerW, SafePowerCli.MaxPowerW);
        if (SlowLimit > FastLimit)
            SlowLimit = FastLimit;
        if (StapmLimit > SlowLimit)
            StapmLimit = SlowLimit;

        StapmTime = Math.Clamp(StapmTime, 10, 1800);
        SlowTime = Math.Clamp(SlowTime, 5, 300);
        if (SlowTime > StapmTime)
            SlowTime = StapmTime;

        VrmMaxCurrent = Math.Clamp(VrmMaxCurrent, 20, 120);
        VrmSocMaxCurrent = Math.Clamp(VrmSocMaxCurrent, 10, 50);
        Psi0Current = Math.Clamp(Psi0Current, 10, 60);
        ApuSkinTemp = Math.Clamp(ApuSkinTemp, 35, 65);

        MinGfxClk = Math.Clamp(MinGfxClk, 200, 2400);
        MaxGfxClk = Math.Clamp(MaxGfxClk, 200, 2400);
        if (MinGfxClk > MaxGfxClk)
            MinGfxClk = MaxGfxClk;

        MinFclk = Math.Clamp(MinFclk, 400, 2000);
        MaxFclk = Math.Clamp(MaxFclk, 400, 2000);
        if (MinFclk > MaxFclk)
            MinFclk = MaxFclk;

        CoAll = Math.Clamp(CoAll, -20, 10);

        PowerProfile = PowerProfile switch
        {
            "power_saving" => "power_saving",
            "max_performance" => "max_performance",
            _ => "none"
        };

        return this;
    }
}

public sealed class TelemetrySnapshot
{
    public bool Connected { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
    public string CodeName { get; set; } = "Unknown";
    public uint SmuVersion { get; set; }
    public uint PmTableVersion { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    public string TelemetrySource { get; set; } = "WMI";
    public bool IsAcPower { get; set; } = true;
    public string PowerSource => IsAcPower ? "AC" : "Battery";
    public bool DryRun { get; set; } = SafePowerCli.DRY_RUN_DEFAULT;
    public bool AntiCheatBlocked { get; set; }
    public string AntiCheatProcesses { get; set; } = string.Empty;

    public float CpuClockMhz { get; set; }
    public float CpuBaseClockMhz { get; set; }
    public float CpuLoadPercent { get; set; }
    public float CpuPerfPercent { get; set; }

    public float TctlTemp { get; set; }
    public float TctlTempLimit { get; set; }
    public float StapmValue { get; set; }
    public float StapmLimit { get; set; }
    public float FastValue { get; set; }
    public float FastLimit { get; set; }
    public float SlowValue { get; set; }
    public float SlowLimit { get; set; }
    public float SocketPower { get; set; }
    public float SocPower { get; set; }
    public float GfxClk { get; set; }
    public float GfxTemp { get; set; }
    public float Fclk { get; set; }
    public float VrmCurrent { get; set; }
    public float VrmMaxCurrent { get; set; }
    public List<RawPmEntry> RawTable { get; set; } = new();
}

public sealed class RawPmEntry
{
    public int Index { get; set; }
    public string Offset { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public float Value { get; set; }
}

public sealed class ApplyResult
{
    public bool Success { get; set; }
    public List<string> Applied { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// Coordinates WMI-only periodic telemetry polling (<see cref="ReadWindowsUserSpaceTelemetry"/>)
/// and delegates bounded thermal/power adjustments to <see cref="SafePowerCli"/>
/// (Windows <c>powercfg.exe</c> + signed <c>PawnIO</c> Cezanne SMU).
/// Never invokes PawnIO inside polling loops.
/// </summary>
public sealed class RyzenSmuService : IDisposable
{
    private readonly SafePowerCli _powerCli;
    private readonly SettingsManager? _settings;
    private readonly object _sync = new();

    public event Action<TelemetrySnapshot>? TelemetryRead;
    internal Func<System.Windows.Forms.PowerLineStatus>? PowerStatusProviderOverride { get; set; }
    internal Func<float?>? HpBiosTempProviderOverride { get; set; }

    private bool _cpuMetaLoaded;
    private string _cpuName = "AMD Ryzen";
    private int _maxClockMhz;
    private RyzenCodeName _codeName = RyzenCodeName.Undefined;

    public RyzenSmuService(SafePowerCli powerCli, SettingsManager? settings = null)
    {
        _powerCli = powerCli;
        _settings = settings;
    }

    public bool EnsureConnected(out string message)
    {
        lock (_sync)
        {
            EnsureCpuMetadata();
            bool acBlocked = SafePowerCli.IsAntiCheatRunning(out var acProcs);
            var pawnIo = _powerCli.GetPawnIoAvailability();
            if (acBlocked)
            {
                message = $"WMI Ready ({_codeName}) · Anti-cheat blocked PawnIO ({string.Join(", ", acProcs)})";
            }
            else if (_powerCli.DryRun)
            {
                message = $"WMI Ready ({_codeName}) · DRY_RUN active";
            }
            else if (pawnIo.DriverInstalled && pawnIo.ModuleAvailable)
            {
                message = $"WMI Ready ({_codeName}) · Signed PawnIO + powercfg active";
            }
            else
            {
                message = $"WMI Ready ({_codeName}) · Driver-free powercfg mode ({pawnIo.StatusSummary})";
            }
            return true;
        }
    }

    /// <summary>
    /// Reads live thermal and processor performance telemetry exclusively via Windows WMI.
    /// Never invokes PawnIO or mutating CLIs.
    /// </summary>
    public TelemetrySnapshot ReadTelemetry() => ReadWindowsUserSpaceTelemetry();

    /// <summary>
    /// Reads live thermal and processor performance telemetry exclusively via Windows WMI.
    /// Never invokes PawnIO or mutating CLIs.
    /// </summary>
    public TelemetrySnapshot ReadWindowsUserSpaceTelemetry()
    {
        var snap = new TelemetrySnapshot();
        lock (_sync)
        {
            EnsureCpuMetadata();

            var clamped = _settings != null
                ? _settings.GetCurrentTuningSnapshot()
                : SafePowerCli.ClampTuning(null);
            bool acBlocked = SafePowerCli.IsAntiCheatRunning(out var acProcs);

            var powerLineStatus = PowerStatusProviderOverride != null
                ? PowerStatusProviderOverride()
                : System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus;
            bool isAcPower = powerLineStatus != System.Windows.Forms.PowerLineStatus.Offline;

            snap.TelemetrySource = "WMI";
            snap.IsAcPower = isAcPower;
            snap.CodeName = _codeName == RyzenCodeName.Undefined ? "Ryzen APU" : _codeName.ToString();
            snap.DryRun = _powerCli.DryRun;
            snap.AntiCheatBlocked = acBlocked;
            snap.AntiCheatProcesses = acProcs.Count > 0 ? string.Join(", ", acProcs) : string.Empty;

            snap.TctlTempLimit = clamped.TctlTemp;
            snap.StapmLimit = clamped.StapmLimit;
            snap.FastLimit = clamped.FastLimit;
            snap.SlowLimit = clamped.SlowLimit;
            snap.CpuBaseClockMhz = _maxClockMhz;

            var rawEntries = new List<RawPmEntry>();
            bool thermalOk = ReadThermalWmi(out float tempC, rawEntries);
            bool cpuOk = ReadCpuPerfWmi(out float cpuClkMhz, out float loadPct, out float perfPct);

            snap.TctlTemp = thermalOk ? tempC : 0f;
            snap.CpuClockMhz = cpuClkMhz;
            snap.CpuLoadPercent = loadPct;
            snap.CpuPerfPercent = perfPct;
            snap.Connected = thermalOk || cpuOk;

            if (acBlocked)
            {
                snap.StatusMessage = $"WMI Telemetry · Anti-Cheat Guard ({snap.AntiCheatProcesses})";
            }
            else if (snap.DryRun)
            {
                snap.StatusMessage = thermalOk
                    ? "WMI Telemetry · Dry-Run Safety Mode"
                    : "WMI Telemetry (no thermal zone exposed) · Dry-Run";
            }
            else
            {
                snap.StatusMessage = thermalOk
                    ? "WMI Telemetry · Live Safe CLI"
                    : "WMI Telemetry (no thermal zone exposed) · Live Safe CLI";
            }

            int idx = rawEntries.Count;
            void AddEntry(string code, string name, float value)
            {
                rawEntries.Add(new RawPmEntry
                {
                    Index = idx++,
                    Offset = code,
                    Name = name,
                    Value = (float)Math.Round(value, 2)
                });
            }

            AddEntry("WMI-CLK", "CPU EFFECTIVE CLOCK (MHz)", snap.CpuClockMhz);
            AddEntry("WMI-BASE", "CPU BASE CLOCK (MHz)", snap.CpuBaseClockMhz);
            AddEntry("WMI-LOAD", "CPU UTILIZATION (%)", snap.CpuLoadPercent);
            AddEntry("WMI-PERF", "CPU PERFORMANCE (%)", snap.CpuPerfPercent);
            AddEntry("CFG-TEMP", "BOUNDED TCTL LIMIT (70-95 °C)", snap.TctlTempLimit);
            AddEntry("CFG-STAPM", "BOUNDED STAPM LIMIT (mW)", clamped.StapmLimit * 1000f);
            AddEntry("CFG-FAST", "BOUNDED FAST LIMIT (mW)", clamped.FastLimit * 1000f);
            AddEntry("CFG-SLOW", "BOUNDED SLOW LIMIT (mW)", clamped.SlowLimit * 1000f);
            AddEntry("SAFE-DRY", "DRY_RUN SAFETY MODE (1=ON, 0=LIVE)", snap.DryRun ? 1f : 0f);
            AddEntry("SAFE-AC", "ANTI-CHEAT BLOCKED (1=BLOCKED)", snap.AntiCheatBlocked ? 1f : 0f);
            AddEntry("PWR-AC", "POWER ADAPTER (1=AC, 0=BATTERY)", snap.IsAcPower ? 1f : 0f);

            snap.RawTable = rawEntries;
        }

        TelemetryRead?.Invoke(snap);
        return snap;
    }

    public ApplyResult ApplyTuning(TuningValues tuning)
    {
        var clamped = SafePowerCli.ClampTuning(tuning);
        return _powerCli.ApplyTuning(clamped);
    }

    public void RestoreDefaults() => _powerCli.RestoreDefaults();

    private void EnsureCpuMetadata()
    {
        if (_cpuMetaLoaded) return;
        _cpuMetaLoaded = true;

        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, MaxClockSpeed FROM Win32_Processor");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    _cpuName = obj["Name"]?.ToString()?.Trim() ?? "AMD Ryzen";
                    _maxClockMhz = Convert.ToInt32(obj["MaxClockSpeed"] ?? 0);
                    _codeName = InferCodeName(_cpuName);
                    break;
                }
            }
        }
        catch
        {
            _codeName = RyzenCodeName.Undefined;
        }
    }

    private bool ReadThermalWmi(out float maxTempC, List<RawPmEntry> raw)
    {
        maxTempC = 0f;
        bool found = false;
        int idx = 0;

        // 1. Fast HP BIOS WMI thermal sensor query (root\WMI, hpqBIntM.hpqBIOSInt128)
        if (TryReadHpBiosWmiTemp(out float hpTempC, raw, ref idx))
        {
            maxTempC = hpTempC;
            return true;
        }

        // 2. Fallback to MSAcpi_ThermalZoneTemperature (root\WMI)
        try
        {
            using var acpiSearcher = new ManagementObjectSearcher(
                @"\\.\root\WMI",
                "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            foreach (ManagementObject obj in acpiSearcher.Get())
            {
                using (obj)
                {
                    if (obj["CurrentTemperature"] != null &&
                        uint.TryParse(obj["CurrentTemperature"].ToString(), out uint dk) &&
                        dk > 2000 && dk < 4500)
                    {
                        float c = (dk / 10.0f) - 273.15f;
                        if (c > 0f && c < 130f)
                        {
                            found = true;
                            if (c > maxTempC) maxTempC = c;
                            string inst = obj["InstanceName"]?.ToString()?.Trim() ?? $"ACPI{idx}";
                            raw.Add(new RawPmEntry
                            {
                                Index = idx++,
                                Offset = "WMI-ACPI",
                                Name = $"ACPI {inst} (°C)",
                                Value = (float)Math.Round(c, 1)
                            });
                        }
                    }
                }
            }
        }
        catch { }

        // 3. Secondary Windows counter fallback if ACPI WMI zone is restricted/unavailable
        if (!found)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT Name, HighPrecisionTemperature, Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation");
                foreach (ManagementObject obj in searcher.Get())
                {
                    using (obj)
                    {
                        string zoneName = obj["Name"]?.ToString()?.Trim() ?? $"Zone{idx}";
                        float c = 0f;

                        if (obj["HighPrecisionTemperature"] != null &&
                            uint.TryParse(obj["HighPrecisionTemperature"].ToString(), out uint hp) &&
                            hp > 2000 && hp < 4500)
                        {
                            c = (hp / 10.0f) - 273.15f;
                        }
                        else if (obj["Temperature"] != null &&
                            uint.TryParse(obj["Temperature"].ToString(), out uint k) &&
                            k > 200 && k < 450)
                        {
                            c = k - 273.15f;
                        }

                        if (c > 0f && c < 130f)
                        {
                            found = true;
                            if (c > maxTempC) maxTempC = c;
                            raw.Add(new RawPmEntry
                            {
                                Index = idx++,
                                Offset = "WMI-TZ",
                                Name = $"THERMAL {zoneName} (°C)",
                                Value = (float)Math.Round(c, 1)
                            });
                        }
                    }
                }
            }
            catch { }
        }

        return found;
    }

    private bool TryReadHpBiosWmiTemp(out float tempC, List<RawPmEntry> raw, ref int idx)
    {
        tempC = 0f;

        if (HpBiosTempProviderOverride != null)
        {
            float? overridden = HpBiosTempProviderOverride();
            if (overridden is > 0f and < 130f)
            {
                tempC = overridden.Value;
                raw.Add(new RawPmEntry
                {
                    Index = idx++,
                    Offset = "WMI-HPBIOS",
                    Name = "HP BIOS THERMAL SENSOR (°C)",
                    Value = (float)Math.Round(tempC, 1)
                });
                return true;
            }
            return false;
        }

        try
        {
            var scope = new ManagementScope(@"\\.\root\WMI");
            scope.Connect();

            using var inDataClass = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), null);
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM hpqBIntM"));
            using var instances = searcher.Get();

            foreach (ManagementObject obj in instances)
            {
                using (obj)
                {
                    if (InvokeHpBiosTempMethod(obj, inDataClass, "hpqBIOSInt128", out tempC) ||
                        InvokeHpBiosTempMethod(obj, inDataClass, "hpqBIOSInt4", out tempC))
                    {
                        raw.Add(new RawPmEntry
                        {
                            Index = idx++,
                            Offset = "WMI-HPBIOS",
                            Name = "HP BIOS THERMAL SENSOR (°C)",
                            Value = (float)Math.Round(tempC, 1)
                        });
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Unsupported system, missing hpqBIntM, or non-elevated access denied -> fall back cleanly
        }

        return false;
    }

    private static bool InvokeHpBiosTempMethod(
        ManagementObject hpqInstance,
        ManagementClass inDataClass,
        string methodName,
        out float tempC)
    {
        tempC = 0f;
        try
        {
            using var inParams = hpqInstance.GetMethodParameters(methodName);
            using var inData = inDataClass.CreateInstance();
            inData["Sign"] = new byte[] { 0x53, 0x45, 0x43, 0x55 }; // "SECU"
            inData["Command"] = 0x20008u;
            inData["CommandType"] = 0x23u; // HP BIOS thermal sensor command
            inData["Size"] = 4u;
            inData["hpqBData"] = new byte[] { 0x01, 0x00, 0x00, 0x00 };
            inParams["InData"] = inData;

            using var outParams = hpqInstance.InvokeMethod(methodName, inParams, null);
            if (outParams?["OutData"] is ManagementBaseObject outData)
            {
                using (outData)
                {
                    uint ret = Convert.ToUInt32(outData["rwReturnCode"] ?? uint.MaxValue);
                    if (ret == 0 && outData["Data"] is byte[] data && data.Length > 0)
                    {
                        float candidate = data[0];
                        if (candidate is >= 15f and < 130f)
                        {
                            tempC = candidate;
                            return true;
                        }
                    }
                }
            }
        }
        catch
        {
            // Method unsupported on this BIOS revision; let fallback handle it
        }

        return false;
    }

    private bool ReadCpuPerfWmi(out float effectiveClockMhz, out float loadPct, out float perfPct)
    {
        effectiveClockMhz = _maxClockMhz;
        loadPct = 0f;
        perfPct = 0f;

        try
        {
            using var perfSearcher = new ManagementObjectSearcher(
                "SELECT ProcessorFrequency, PercentProcessorPerformance, PercentProcessorUtility FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name = '_Total'");
            using var perfResults = perfSearcher.Get();
            foreach (ManagementObject obj in perfResults)
            {
                using (obj)
                {
                    float baseFreq = Convert.ToSingle(obj["ProcessorFrequency"] ?? _maxClockMhz);
                    perfPct = Convert.ToSingle(obj["PercentProcessorPerformance"] ?? 0f);
                    loadPct = Math.Clamp(Convert.ToSingle(obj["PercentProcessorUtility"] ?? 0f), 0f, 100f);

                    if (_maxClockMhz > 0 && perfPct > 0f)
                        effectiveClockMhz = _maxClockMhz * (perfPct / 100f);
                    else if (baseFreq > 0f)
                        effectiveClockMhz = baseFreq;

                    return true;
                }
            }
        }
        catch { }

        try
        {
            using var cpuSearcher = new ManagementObjectSearcher("SELECT CurrentClockSpeed, LoadPercentage FROM Win32_Processor");
            using var cpuResults = cpuSearcher.Get();
            foreach (ManagementObject obj in cpuResults)
            {
                using (obj)
                {
                    effectiveClockMhz = Convert.ToSingle(obj["CurrentClockSpeed"] ?? _maxClockMhz);
                    loadPct = Math.Clamp(Convert.ToSingle(obj["LoadPercentage"] ?? 0f), 0f, 100f);
                    perfPct = _maxClockMhz > 0 ? (effectiveClockMhz / _maxClockMhz) * 100f : 100f;
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    private static RyzenCodeName InferCodeName(string cpuName)
    {
        string n = cpuName.ToUpperInvariant();
        if (n.Contains("5800H") || n.Contains("5600H") || n.Contains("5900H") || n.Contains("5800U") || n.Contains("5600U"))
            return RyzenCodeName.Cezanne;
        if (n.Contains("5700U") || n.Contains("5500U") || n.Contains("5300U"))
            return RyzenCodeName.Lucienne;
        if (n.Contains("4800H") || n.Contains("4600H") || n.Contains("4900H") || n.Contains("4700U") || n.Contains("4500U"))
            return RyzenCodeName.Renoir;
        if (n.Contains("6800H") || n.Contains("6900H") || n.Contains("6600H") || n.Contains("6800U") || n.Contains("7735"))
            return RyzenCodeName.Rembrandt;
        if (n.Contains("7840") || n.Contains("7940") || n.Contains("7640") || n.Contains("Z1"))
            return RyzenCodeName.Phoenix;
        if (n.Contains("8845") || n.Contains("8945") || n.Contains("8645") || n.Contains("8840"))
            return RyzenCodeName.HawkPoint;
        if (n.Contains("AI 9") || n.Contains("HX 370") || n.Contains("365"))
            return RyzenCodeName.StrixPoint;
        if (n.Contains("3500U") || n.Contains("3700U"))
            return RyzenCodeName.Picasso;
        if (n.Contains("2500U") || n.Contains("2700U"))
            return RyzenCodeName.RavenRidge;
        return RyzenCodeName.Undefined;
    }

    public void Dispose()
    {
        _powerCli.CleanupOnExit();
    }
}
