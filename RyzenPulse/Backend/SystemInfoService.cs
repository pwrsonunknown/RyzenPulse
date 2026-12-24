using System.Diagnostics;
using System.Management;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace RyzenPulse.Backend;

public sealed class SystemDiagnostics
{
    public string CpuName { get; set; } = "Unknown";
    public int PhysicalCores { get; set; }
    public int LogicalProcessors { get; set; }
    public int MaxClockMhz { get; set; }
    public string GpuNames { get; set; } = "Unknown";
    public string TotalMemoryGb { get; set; } = "Unknown";
    public string SystemModel { get; set; } = "Unknown";
    public string BiosVersion { get; set; } = "Unknown";
    public string OsVersion { get; set; } = Environment.OSVersion.ToString();
    public string HardwareHash { get; set; } = "";

    public bool IsElevated { get; set; }
    public bool DryRun { get; set; } = SafePowerCli.DRY_RUN_DEFAULT;
    public bool PowerCfgAvailable { get; set; }
    public bool PawnIoAvailable { get; set; }
    public bool PawnIoDriverInstalled { get; set; }
    public bool PawnIoModuleFound { get; set; }
    public string PawnIoStatus { get; set; } = "Not installed";
    public string PawnIoModulePath { get; set; } = "Not found";
    public string PawnIoInstallHint { get; set; } = "";
    public bool AntiCheatRunning { get; set; }
    public string AntiCheatProcesses { get; set; } = "None";
    public string ActivePowerScheme { get; set; } = "Unknown";

    public bool HvciEnabled { get; set; }
    public bool VulnerableBlocklistEnabled { get; set; }
    public bool LegacyRyzenControllerRunning { get; set; }
    public bool LegacyAutostartPresent { get; set; }
    public string PowerSource { get; set; } = "AC";
}

public sealed class SystemInfoService
{
    private readonly SafePowerCli? _powerCli;
    private readonly object _sync = new();
    private SystemDiagnostics? _cached;

    public SystemInfoService(SafePowerCli? powerCli = null)
    {
        _powerCli = powerCli;
    }

    public SystemDiagnostics GetDiagnostics(bool forceRefresh = false)
    {
        lock (_sync)
        {
            if (_cached != null && !forceRefresh)
            {
                UpdateDynamicFields(_cached);
                return CloneDiagnostics(_cached);
            }

            var d = new SystemDiagnostics();

            try
            {
                using var cpuSearcher = new ManagementObjectSearcher("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor");
                foreach (ManagementObject obj in cpuSearcher.Get())
                {
                    d.CpuName = obj["Name"]?.ToString()?.Trim() ?? "Unknown";
                    d.PhysicalCores = Convert.ToInt32(obj["NumberOfCores"] ?? 0);
                    d.LogicalProcessors = Convert.ToInt32(obj["NumberOfLogicalProcessors"] ?? 0);
                    d.MaxClockMhz = Convert.ToInt32(obj["MaxClockSpeed"] ?? 0);
                    break;
                }
            }
            catch { }

            try
            {
                var gpus = new List<string>();
                using var gpuSearcher = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
                foreach (ManagementObject obj in gpuSearcher.Get())
                {
                    if (obj["Name"]?.ToString() is string name && !string.IsNullOrWhiteSpace(name))
                        gpus.Add(name.Trim());
                }
                if (gpus.Count > 0) d.GpuNames = string.Join(" + ", gpus);
            }
            catch { }

            try
            {
                using var csSearcher = new ManagementObjectSearcher("SELECT Manufacturer, Model, TotalPhysicalMemory FROM Win32_ComputerSystem");
                foreach (ManagementObject obj in csSearcher.Get())
                {
                    string mfg = obj["Manufacturer"]?.ToString()?.Trim() ?? "";
                    string model = obj["Model"]?.ToString()?.Trim() ?? "";
                    d.SystemModel = $"{mfg} {model}".Trim();
                    if (ulong.TryParse(obj["TotalPhysicalMemory"]?.ToString(), out ulong bytes))
                    {
                        d.TotalMemoryGb = $"{Math.Round(bytes / (1024.0 * 1024.0 * 1024.0), 1)} GB";
                    }
                    break;
                }
            }
            catch { }

            try
            {
                using var biosSearcher = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
                foreach (ManagementObject obj in biosSearcher.Get())
                {
                    d.BiosVersion = obj["SMBIOSBIOSVersion"]?.ToString()?.Trim() ?? "Unknown";
                    break;
                }
            }
            catch { }

            try
            {
                using var osSearcher = new ManagementObjectSearcher("SELECT Caption, Version FROM Win32_OperatingSystem");
                foreach (ManagementObject obj in osSearcher.Get())
                {
                    d.OsVersion = $"{obj["Caption"]} ({obj["Version"]})".Trim();
                    break;
                }
            }
            catch { }

            d.HardwareHash = ComputeHash($"{d.SystemModel}|{d.CpuName}|{d.PhysicalCores}|{d.TotalMemoryGb}");
            UpdateDynamicFields(d);
            _cached = d;
            return CloneDiagnostics(d);
        }
    }

    private static SystemDiagnostics CloneDiagnostics(SystemDiagnostics src) => new()
    {
        CpuName = src.CpuName,
        PhysicalCores = src.PhysicalCores,
        LogicalProcessors = src.LogicalProcessors,
        MaxClockMhz = src.MaxClockMhz,
        GpuNames = src.GpuNames,
        TotalMemoryGb = src.TotalMemoryGb,
        SystemModel = src.SystemModel,
        BiosVersion = src.BiosVersion,
        OsVersion = src.OsVersion,
        HardwareHash = src.HardwareHash,
        IsElevated = src.IsElevated,
        DryRun = src.DryRun,
        PowerCfgAvailable = src.PowerCfgAvailable,
        PawnIoAvailable = src.PawnIoAvailable,
        PawnIoDriverInstalled = src.PawnIoDriverInstalled,
        PawnIoModuleFound = src.PawnIoModuleFound,
        PawnIoStatus = src.PawnIoStatus,
        PawnIoModulePath = src.PawnIoModulePath,
        PawnIoInstallHint = src.PawnIoInstallHint,
        AntiCheatRunning = src.AntiCheatRunning,
        AntiCheatProcesses = src.AntiCheatProcesses,
        ActivePowerScheme = src.ActivePowerScheme,
        HvciEnabled = src.HvciEnabled,
        VulnerableBlocklistEnabled = src.VulnerableBlocklistEnabled,
        LegacyRyzenControllerRunning = src.LegacyRyzenControllerRunning,
        LegacyAutostartPresent = src.LegacyAutostartPresent,
        PowerSource = src.PowerSource
    };

    private void UpdateDynamicFields(SystemDiagnostics d)
    {
        using (var id = WindowsIdentity.GetCurrent())
        {
            d.IsElevated = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        d.DryRun = _powerCli?.DryRun ?? SafePowerCli.DRY_RUN_DEFAULT;
        d.PowerCfgAvailable = SafePowerCli.FindPowerCfgPath() != null;

        PawnIoAvailability pawnIoAvail;
        if (_powerCli != null)
        {
            pawnIoAvail = _powerCli.GetPawnIoAvailability();
        }
        else
        {
            using var fallbackBridge = new PawnIoSmuBridge();
            pawnIoAvail = fallbackBridge.CheckAvailability();
        }
        d.PawnIoDriverInstalled = pawnIoAvail.DriverInstalled;
        d.PawnIoModuleFound = pawnIoAvail.ModuleAvailable;
        d.PawnIoAvailable = pawnIoAvail.DriverInstalled && pawnIoAvail.ModuleAvailable;
        d.PawnIoStatus = pawnIoAvail.StatusSummary;
        d.PawnIoModulePath = pawnIoAvail.ModulePath ?? "Not found";
        d.PawnIoInstallHint = pawnIoAvail.InstallHint;

        d.AntiCheatRunning = SafePowerCli.IsAntiCheatRunning(out var acProcs);
        d.AntiCheatProcesses = acProcs.Count > 0 ? string.Join(", ", acProcs) : "None";

        if (_powerCli != null)
        {
            var (_, schemeName) = _powerCli.GetActivePowerScheme();
            d.ActivePowerScheme = string.IsNullOrWhiteSpace(schemeName) ? "Unknown" : schemeName;
        }

        try
        {
            using var ciKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CI\Config");
            d.VulnerableBlocklistEnabled = Convert.ToInt32(ciKey?.GetValue("VulnerableDriverBlocklistEnable") ?? 0) == 1;
        }
        catch { }

        try
        {
            using var dgSearcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\DeviceGuard", "SELECT SecurityServicesRunning FROM Win32_DeviceGuard");
            using var dgResults = dgSearcher.Get();
            foreach (ManagementObject obj in dgResults)
            {
                using (obj)
                {
                    if (obj["SecurityServicesRunning"] is uint[] services && services.Contains(2u))
                        d.HvciEnabled = true;
                    break;
                }
            }
        }
        catch { }

        d.LegacyRyzenControllerRunning = Process.GetProcessesByName("Ryzen Controller").Length > 0;

        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
            d.LegacyAutostartPresent = runKey?.GetValueNames().Any(n => n.Contains("Ryzen Controller", StringComparison.OrdinalIgnoreCase)) ?? false;
        }
        catch { }

        d.PowerSource = SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Offline ? "AC" : "Battery";
    }

    private static string ComputeHash(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
