using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RyzenPulse.Backend;

public sealed class DriveGuardBridgeSnapshot
{
    public string Status { get; set; } = "OFFLINE"; // HEALTHY | WARNING | CRITICAL | OFFLINE
    public bool IsOnline { get; set; }
    public string StatusSummary { get; set; } = "Watchdog Inactive";
    public string TimestampUtc { get; set; } = "";
    public long AgeSeconds { get; set; } = -1;
    public int? DaemonPid { get; set; }
    public bool? DaemonIsAdmin { get; set; }
    public string DaemonVersion { get; set; } = "";
    public List<DriveGuardDriveView> Drives { get; set; } = new();
    public DriveGuardCounters24hView Counters24h { get; set; } = new();
    public DriveGuardRecoveryView RecoveryReadiness { get; set; } = new();
    public List<DriveGuardAlertView> ActiveAlerts { get; set; } = new();
    public DriveGuardSystemHealthView? SystemHealth { get; set; }
}

public sealed class DriveGuardSystemHealthView
{
    public double CommitUsedPercent { get; set; }
    public double CommitTotalGb { get; set; }
    public double CommitLimitGb { get; set; }
    public double PhysicalUsedPercent { get; set; }
    public double AvailablePhysicalMb { get; set; }
    public double KernelNonpagedMb { get; set; }
    public int RecentDumpCount { get; set; }
}

public sealed class DriveGuardDriveView
{
    public int PhysicalIndex { get; set; }
    public string Model { get; set; } = "";
    public List<string> DriveLetters { get; set; } = new();
    public string Role { get; set; } = "";
    public string HealthState { get; set; } = "HEALTHY";
    public int? TemperatureC { get; set; }
    public int? WearPercent { get; set; }
    public int? RemainingLifePercent { get; set; }
    public double FreeSpaceGb { get; set; }
    public double TotalSpaceGb { get; set; }
    public double FreeSpacePercent { get; set; }
    public bool HasPagefile { get; set; }
    public ulong UncorrectedReadErrors { get; set; }
    public ulong UncorrectedWriteErrors { get; set; }
}

public sealed class DriveGuardCounters24hView
{
    public int Disk51PagingErrors { get; set; }
    public int Disk157SurpriseRemovals { get; set; }
    public int Stornvme129153Resets { get; set; }
    public int Whea17PcieErrors { get; set; }
}

public sealed class DriveGuardRecoveryView
{
    public string? BootVaultLastSnapshotUtc { get; set; }
    public double? BootVaultAgeHours { get; set; }
    public bool? SystemRestoreEnabled { get; set; }
    public bool? WinReInSync { get; set; }
    public string WinReNote { get; set; } = "";
}

public sealed class DriveGuardAlertView
{
    public string Severity { get; set; } = "";
    public string Source { get; set; } = "";
    public int? EventId { get; set; }
    public string Hardware { get; set; } = "";
    public string Signal { get; set; } = "";
    public string LastOccurrenceUtc { get; set; } = "";
    public int Count { get; set; }
    public bool IsSimulated { get; set; }
}

/// <summary>
/// Strictly read-only subscriber for DriveGuard's %LOCALAPPDATA%\DriveGuard\telemetry\status.json.
/// Enforces FileShare.ReadWrite | FileShare.Delete, a 64 KB size cap, 90-second heartbeat staleness detection,
/// and daemon PID liveness checks so RyzenPulse never renders stale "False Green" storage status.
/// </summary>
public sealed class DriveGuardTelemetryReader
{
    public const int MaxTelemetryBytes = 65536; // Strict < 64 KB cap
    public const int StaleHeartbeatThresholdSeconds = 90;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _statusFilePath;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<int, bool> _isPidAlive;

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public static string DefaultStatusFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DriveGuard",
        "telemetry",
        "status.json");

    public DriveGuardTelemetryReader(
        string? statusFilePath = null,
        Func<DateTime>? utcNowProvider = null,
        Func<int, bool>? pidAliveChecker = null)
    {
        _statusFilePath = string.IsNullOrWhiteSpace(statusFilePath)
            ? DefaultStatusFilePath
            : statusFilePath;
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        _isPidAlive = pidAliveChecker ?? DefaultIsDriveGuardPidAlive;
    }

    public DriveGuardBridgeSnapshot ReadSnapshot()
    {
        try
        {
            if (Win32PawnIoTransport.HasReparsePointInPath(_statusFilePath))
            {
                return OfflineSnapshot("OFFLINE (Untrusted reparse point in telemetry path)");
            }

            string json;
            using (var fs = new FileStream(
                _statusFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length <= 0)
                {
                    return OfflineSnapshot("OFFLINE (Watchdog Inactive — empty telemetry file)");
                }

                if (fs.Length > MaxTelemetryBytes)
                {
                    return OfflineSnapshot($"OFFLINE (Telemetry exceeds {MaxTelemetryBytes / 1024} KB safety cap)");
                }

                using var ms = new MemoryStream((int)Math.Min(fs.Length, MaxTelemetryBytes));
                byte[] buffer = new byte[4096];
                int totalRead = 0;
                int bytesRead;
                while ((bytesRead = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    totalRead += bytesRead;
                    if (totalRead > MaxTelemetryBytes)
                    {
                        return OfflineSnapshot($"OFFLINE (Telemetry exceeds {MaxTelemetryBytes / 1024} KB safety cap)");
                    }
                    ms.Write(buffer, 0, bytesRead);
                }

                json = Encoding.UTF8.GetString(ms.ToArray());
            }

            var raw = JsonSerializer.Deserialize<RawStatusPayload>(json, JsonOpts);
            if (raw?.Daemon == null)
            {
                return OfflineSnapshot("OFFLINE (Watchdog Inactive — invalid telemetry format)");
            }

            if (string.Equals(raw.Daemon.OverallStatus, "STOPPED", StringComparison.OrdinalIgnoreCase))
            {
                return new DriveGuardBridgeSnapshot
                {
                    Status = "OFFLINE",
                    IsOnline = false,
                    StatusSummary = "OFFLINE (DriveGuard stopped cleanly)",
                    TimestampUtc = raw.TimestampUtc ?? "",
                    DaemonPid = raw.Daemon.Pid,
                    DaemonIsAdmin = raw.Daemon.IsAdmin,
                    DaemonVersion = raw.Daemon.Version ?? ""
                };
            }

            if (!DateTime.TryParse(
                    raw.TimestampUtc,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var parsedUtc))
            {
                return OfflineSnapshot("OFFLINE (Watchdog Inactive — invalid timestamp)");
            }

            var ageSeconds = (long)Math.Max(0, (_utcNow() - parsedUtc).TotalSeconds);
            if (ageSeconds > StaleHeartbeatThresholdSeconds)
            {
                return new DriveGuardBridgeSnapshot
                {
                    Status = "OFFLINE",
                    IsOnline = false,
                    StatusSummary = $"OFFLINE (Watchdog Inactive — heartbeat stale {ageSeconds}s ago)",
                    TimestampUtc = raw.TimestampUtc ?? "",
                    AgeSeconds = ageSeconds,
                    DaemonPid = raw.Daemon.Pid,
                    DaemonIsAdmin = raw.Daemon.IsAdmin,
                    DaemonVersion = raw.Daemon.Version ?? ""
                };
            }

            if (raw.Daemon.Pid <= 0 || !_isPidAlive(raw.Daemon.Pid))
            {
                return new DriveGuardBridgeSnapshot
                {
                    Status = "OFFLINE",
                    IsOnline = false,
                    StatusSummary = $"OFFLINE (Watchdog Inactive — PID {raw.Daemon.Pid} exited)",
                    TimestampUtc = raw.TimestampUtc ?? "",
                    AgeSeconds = ageSeconds,
                    DaemonPid = raw.Daemon.Pid,
                    DaemonIsAdmin = raw.Daemon.IsAdmin,
                    DaemonVersion = raw.Daemon.Version ?? ""
                };
            }

            string normalizedStatus = (raw.Daemon.OverallStatus ?? "HEALTHY").Trim().ToUpperInvariant() switch
            {
                "CRITICAL" => "CRITICAL",
                "WARNING" => "WARNING",
                "HEALTHY" => "HEALTHY",
                _ => "WARNING"
            };

            return new DriveGuardBridgeSnapshot
            {
                Status = normalizedStatus,
                IsOnline = true,
                StatusSummary = string.IsNullOrWhiteSpace(raw.Daemon.StatusSummary)
                    ? normalizedStatus
                    : raw.Daemon.StatusSummary,
                TimestampUtc = raw.TimestampUtc ?? "",
                AgeSeconds = ageSeconds,
                DaemonPid = raw.Daemon.Pid,
                DaemonIsAdmin = raw.Daemon.IsAdmin,
                DaemonVersion = raw.Daemon.Version ?? "1.0.0",
                Drives = raw.Drives?.Where(d => d != null).Select(d => new DriveGuardDriveView
                {
                    PhysicalIndex = d.PhysicalIndex,
                    Model = d.Model ?? "Unknown NVMe",
                    DriveLetters = d.DriveLetters ?? new List<string>(),
                    Role = d.Role ?? "",
                    HealthState = (d.HealthState ?? "HEALTHY").ToUpperInvariant(),
                    TemperatureC = d.TemperatureC,
                    WearPercent = d.WearPercent,
                    RemainingLifePercent = d.RemainingLifePercent,
                    FreeSpaceGb = d.FreeSpaceGb,
                    TotalSpaceGb = d.TotalSpaceGb,
                    FreeSpacePercent = d.FreeSpacePercent,
                    HasPagefile = d.HasPagefile,
                    UncorrectedReadErrors = d.UncorrectedReadErrors,
                    UncorrectedWriteErrors = d.UncorrectedWriteErrors
                }).ToList() ?? new List<DriveGuardDriveView>(),
                Counters24h = new DriveGuardCounters24hView
                {
                    Disk51PagingErrors = raw.Counters24h?.Disk51PagingErrors ?? 0,
                    Disk157SurpriseRemovals = raw.Counters24h?.Disk157SurpriseRemovals ?? 0,
                    Stornvme129153Resets = raw.Counters24h?.Stornvme129153Resets ?? 0,
                    Whea17PcieErrors = raw.Counters24h?.Whea17PcieErrors ?? 0
                },
                RecoveryReadiness = new DriveGuardRecoveryView
                {
                    BootVaultLastSnapshotUtc = raw.RecoveryReadiness?.BootVaultLastSnapshotUtc,
                    BootVaultAgeHours = raw.RecoveryReadiness?.BootVaultAgeHours,
                    SystemRestoreEnabled = raw.RecoveryReadiness?.SystemRestoreEnabled,
                    WinReInSync = raw.RecoveryReadiness?.WinReInSync,
                    WinReNote = raw.RecoveryReadiness?.WinReNote ?? ""
                },
                ActiveAlerts = raw.ActiveAlerts?.Where(a => a != null).Take(5).Select(a => new DriveGuardAlertView
                {
                    Severity = a.Severity ?? "WARNING",
                    Source = a.Source ?? "",
                    EventId = a.EventId,
                    Hardware = a.Hardware ?? "",
                    Signal = a.Signal ?? "",
                    LastOccurrenceUtc = a.LastOccurrenceUtc ?? "",
                    Count = a.Count,
                    IsSimulated = a.IsSimulated
                }).ToList() ?? new List<DriveGuardAlertView>(),
                SystemHealth = raw.SystemHealth == null ? null : new DriveGuardSystemHealthView
                {
                    CommitUsedPercent = raw.SystemHealth.CommitUsedPercent,
                    CommitTotalGb = raw.SystemHealth.CommitTotalGb,
                    CommitLimitGb = raw.SystemHealth.CommitLimitGb,
                    PhysicalUsedPercent = raw.SystemHealth.PhysicalUsedPercent,
                    AvailablePhysicalMb = raw.SystemHealth.AvailablePhysicalMb,
                    KernelNonpagedMb = raw.SystemHealth.KernelNonpagedMb,
                    RecentDumpCount = raw.SystemHealth.RecentDumpCount
                }
            };
        }
        catch
        {
            // Warning 5: silent exception handling so torn files or disk spikes never stutter RyzenPulse
            return OfflineSnapshot("OFFLINE (Watchdog Inactive)");
        }
    }

    /// <summary>
    /// Passive link action: focuses a running DriveGuard instance or launches DriveGuard.exe
    /// dynamically discovered across active drives (never hardcoding F:).
    /// </summary>
    public (bool Success, string Message) TryFocusOrLaunchDriveGuard()
    {
        try
        {
            var running = Process.GetProcessesByName("DriveGuard");
            if (running.Length > 0)
            {
                bool signaled = false;
                try
                {
                    using var evt = EventWaitHandle.OpenExisting("Local\\DriveGuard_ShowEvent");
                    evt.Set();
                    signaled = true;
                }
                catch { }

                foreach (var p in running)
                {
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero)
                        {
                            ShowWindow(p.MainWindowHandle, 9); // SW_RESTORE
                            SetForegroundWindow(p.MainWindowHandle);
                            signaled = true;
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }

                return (true, signaled
                    ? "Focused running DriveGuard dashboard."
                    : "DriveGuard is running in the system tray.");
            }
        }
        catch { }

        var exePath = FindDriveGuardExecutable();
        if (string.IsNullOrEmpty(exePath))
        {
            return (false, "DriveGuard.exe not found in local workspace (dist/dist_out) or %LOCALAPPDATA%\\DriveGuard.");
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--show",
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
                UseShellExecute = true
            };
            Process.Start(psi);
            return (true, $"Launched DriveGuard ({exePath}).");
        }
        catch (Exception ex)
        {
            return (false, $"Could not launch DriveGuard: {ex.Message}");
        }
    }

    public static string? FindDriveGuardExecutable()
    {
        var relativeCandidates = new[]
        {
            @"ai\nvme-early-warning\dist\DriveGuard.exe",
            @"ai\nvme-early-warning\dist_out\DriveGuard.exe",
            @"ai\nvme-early-warning\src\DriveGuard\bin\Release\net8.0-windows\win-x64\DriveGuard.exe",
            @"ai\nvme-early-warning\src\DriveGuard\bin\Release\net8.0-windows\DriveGuard.exe"
        };

        foreach (var driveRoot in new[] { "C:\\", "D:\\", "E:\\", "F:\\", "G:\\" })
        {
            foreach (var rel in relativeCandidates)
            {
                try
                {
                    var full = Path.Combine(driveRoot, rel);
                    if (File.Exists(full))
                        return full;
                }
                catch { }
            }
        }

        try
        {
            var localApp = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DriveGuard",
                "DriveGuard.exe");
            if (File.Exists(localApp))
                return localApp;
        }
        catch { }

        return null;
    }

    private static bool DefaultIsDriveGuardPidAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited &&
                   proc.ProcessName.Contains("DriveGuard", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch
        {
            // Fallback for cross-integrity checks
            var procs = Process.GetProcessesByName("DriveGuard");
            try
            {
                return procs.Any(p => p.Id == pid);
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
    }

    private static DriveGuardBridgeSnapshot OfflineSnapshot(string reason) => new()
    {
        Status = "OFFLINE",
        IsOnline = false,
        StatusSummary = reason
    };

    private sealed class RawStatusPayload
    {
        [JsonPropertyName("schema_version")]
        public string? SchemaVersion { get; set; }

        [JsonPropertyName("timestamp_utc")]
        public string? TimestampUtc { get; set; }

        [JsonPropertyName("daemon")]
        public RawDaemonInfo? Daemon { get; set; }

        [JsonPropertyName("drives")]
        public List<RawDriveInfo>? Drives { get; set; }

        [JsonPropertyName("counters_24h")]
        public RawCounters24h? Counters24h { get; set; }

        [JsonPropertyName("recovery_readiness")]
        public RawRecoveryReadiness? RecoveryReadiness { get; set; }

        [JsonPropertyName("active_alerts")]
        public List<RawActiveAlert>? ActiveAlerts { get; set; }

        [JsonPropertyName("system_health")]
        public RawSystemHealth? SystemHealth { get; set; }
    }

    private sealed class RawSystemHealth
    {
        [JsonPropertyName("commit_used_percent")]
        public double CommitUsedPercent { get; set; }

        [JsonPropertyName("commit_total_gb")]
        public double CommitTotalGb { get; set; }

        [JsonPropertyName("commit_limit_gb")]
        public double CommitLimitGb { get; set; }

        [JsonPropertyName("physical_used_percent")]
        public double PhysicalUsedPercent { get; set; }

        [JsonPropertyName("available_physical_mb")]
        public double AvailablePhysicalMb { get; set; }

        [JsonPropertyName("kernel_nonpaged_mb")]
        public double KernelNonpagedMb { get; set; }

        [JsonPropertyName("recent_dump_count")]
        public int RecentDumpCount { get; set; }
    }

    private sealed class RawDaemonInfo
    {
        [JsonPropertyName("pid")]
        public int Pid { get; set; }

        [JsonPropertyName("version")]
        public string? Version { get; set; }

        [JsonPropertyName("is_admin")]
        public bool IsAdmin { get; set; }

        [JsonPropertyName("overall_status")]
        public string? OverallStatus { get; set; }

        [JsonPropertyName("status_summary")]
        public string? StatusSummary { get; set; }
    }

    private sealed class RawDriveInfo
    {
        [JsonPropertyName("physical_index")]
        public int PhysicalIndex { get; set; }

        [JsonPropertyName("model")]
        public string? Model { get; set; }

        [JsonPropertyName("drive_letters")]
        public List<string>? DriveLetters { get; set; }

        [JsonPropertyName("role")]
        public string? Role { get; set; }

        [JsonPropertyName("health_state")]
        public string? HealthState { get; set; }

        [JsonPropertyName("temperature_c")]
        public int? TemperatureC { get; set; }

        [JsonPropertyName("wear_percent")]
        public int? WearPercent { get; set; }

        [JsonPropertyName("remaining_life_percent")]
        public int? RemainingLifePercent { get; set; }

        [JsonPropertyName("free_space_gb")]
        public double FreeSpaceGb { get; set; }

        [JsonPropertyName("total_space_gb")]
        public double TotalSpaceGb { get; set; }

        [JsonPropertyName("free_space_percent")]
        public double FreeSpacePercent { get; set; }

        [JsonPropertyName("has_pagefile")]
        public bool HasPagefile { get; set; }

        [JsonPropertyName("uncorrected_read_errors")]
        public ulong UncorrectedReadErrors { get; set; }

        [JsonPropertyName("uncorrected_write_errors")]
        public ulong UncorrectedWriteErrors { get; set; }
    }

    private sealed class RawCounters24h
    {
        [JsonPropertyName("disk_51_paging_errors")]
        public int Disk51PagingErrors { get; set; }

        [JsonPropertyName("disk_157_surprise_removals")]
        public int Disk157SurpriseRemovals { get; set; }

        [JsonPropertyName("stornvme_129_153_resets")]
        public int Stornvme129153Resets { get; set; }

        [JsonPropertyName("whea_17_pcie_errors")]
        public int Whea17PcieErrors { get; set; }
    }

    private sealed class RawRecoveryReadiness
    {
        [JsonPropertyName("boot_vault_last_snapshot_utc")]
        public string? BootVaultLastSnapshotUtc { get; set; }

        [JsonPropertyName("boot_vault_age_hours")]
        public double? BootVaultAgeHours { get; set; }

        [JsonPropertyName("system_restore_enabled")]
        public bool? SystemRestoreEnabled { get; set; }

        [JsonPropertyName("winre_in_sync")]
        public bool? WinReInSync { get; set; }

        [JsonPropertyName("winre_note")]
        public string? WinReNote { get; set; }
    }

    private sealed class RawActiveAlert
    {
        [JsonPropertyName("severity")]
        public string? Severity { get; set; }

        [JsonPropertyName("source")]
        public string? Source { get; set; }

        [JsonPropertyName("event_id")]
        public int? EventId { get; set; }

        [JsonPropertyName("hardware")]
        public string? Hardware { get; set; }

        [JsonPropertyName("signal")]
        public string? Signal { get; set; }

        [JsonPropertyName("last_occurrence_utc")]
        public string? LastOccurrenceUtc { get; set; }

        [JsonPropertyName("count")]
        public int Count { get; set; }

        [JsonPropertyName("is_simulated")]
        public bool IsSimulated { get; set; }
    }
}
