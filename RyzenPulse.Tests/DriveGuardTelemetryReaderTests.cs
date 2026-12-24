using System.Text;
using System.Text.Json;
using RyzenPulse.Backend;

namespace RyzenPulse.Tests;

public class DriveGuardTelemetryReaderTests : IDisposable
{
    private readonly string _tempDir;

    public DriveGuardTelemetryReaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"rp_dg_bridge_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private string StatusPath => Path.Combine(_tempDir, "status.json");

    private static string BuildSampleJson(
        DateTime timestampUtc,
        int pid = 12345,
        string overallStatus = "HEALTHY",
        int pagingErrors = 0,
        int extraPaddingBytes = 0)
    {
        var pad = extraPaddingBytes > 0 ? new string('x', extraPaddingBytes) : "";
        var payload = new
        {
            schema_version = "1.0",
            timestamp_utc = timestampUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            daemon = new
            {
                pid,
                version = "1.0.0",
                is_admin = false,
                uptime_seconds = 120,
                overall_status = overallStatus,
                status_summary = $"Summary {overallStatus} {pad}"
            },
            drives = new[]
            {
                new
                {
                    physical_index = 0,
                    model = "SAMSUNG MZVL2512HCJQ-00BH1",
                    drive_letters = new[] { "C:", "D:", "E:" },
                    role = "OS_PRIMARY",
                    health_state = overallStatus == "STOPPED" ? "HEALTHY" : overallStatus,
                    temperature_c = 41,
                    wear_percent = 11,
                    remaining_life_percent = 89,
                    free_space_gb = 44.1,
                    total_space_gb = 249.0,
                    free_space_percent = 17.7,
                    has_pagefile = true,
                    uncorrected_read_errors = 0,
                    uncorrected_write_errors = 0
                }
            },
            counters_24h = new
            {
                disk_51_paging_errors = pagingErrors,
                disk_157_surprise_removals = 0,
                stornvme_129_153_resets = 1,
                whea_17_pcie_errors = 0
            },
            recovery_readiness = new
            {
                boot_vault_last_snapshot_utc = timestampUtc.AddMinutes(-30).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                boot_vault_age_hours = 0.5,
                system_restore_enabled = true,
                winre_in_sync = false,
                winre_note = "OS Build 26300 newer than WinRE 22621"
            },
            active_alerts = Array.Empty<object>()
        };
        return JsonSerializer.Serialize(payload);
    }

    [Fact]
    public void ReadSnapshot_FreshHeartbeatAndAlivePid_ReturnsOnlineTelemetry()
    {
        var now = new DateTime(2026, 12, 4, 16, 40, 0, DateTimeKind.Utc);
        File.WriteAllText(StatusPath, BuildSampleJson(now.AddSeconds(-10), pid: 4242, overallStatus: "WARNING", pagingErrors: 2));

        var reader = new DriveGuardTelemetryReader(StatusPath, () => now, pid => pid == 4242);
        var snap = reader.ReadSnapshot();

        Assert.True(snap.IsOnline);
        Assert.Equal("WARNING", snap.Status);
        Assert.Equal(10, snap.AgeSeconds);
        Assert.Single(snap.Drives);
        Assert.True(snap.Drives[0].HasPagefile);
        Assert.Equal(89, snap.Drives[0].RemainingLifePercent);
        Assert.Equal(2, snap.Counters24h.Disk51PagingErrors);
        Assert.Equal(1, snap.Counters24h.Stornvme129153Resets);
        Assert.Equal(0.5, snap.RecoveryReadiness.BootVaultAgeHours);
        Assert.False(snap.RecoveryReadiness.WinReInSync);
    }

    [Fact]
    public void ReadSnapshot_StaleHeartbeatOver90Seconds_SwitchesToOfflineWithoutFalseGreen()
    {
        var now = new DateTime(2026, 12, 4, 16, 40, 0, DateTimeKind.Utc);
        File.WriteAllText(StatusPath, BuildSampleJson(now.AddSeconds(-95), pid: 4242, overallStatus: "HEALTHY"));

        var reader = new DriveGuardTelemetryReader(StatusPath, () => now, _ => true);
        var snap = reader.ReadSnapshot();

        Assert.False(snap.IsOnline);
        Assert.Equal("OFFLINE", snap.Status);
        Assert.Contains("stale", snap.StatusSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadSnapshot_ExitedDaemonPid_SwitchesToOfflineImmediately()
    {
        var now = new DateTime(2026, 12, 4, 16, 40, 0, DateTimeKind.Utc);
        File.WriteAllText(StatusPath, BuildSampleJson(now.AddSeconds(-5), pid: 999999, overallStatus: "HEALTHY"));

        var reader = new DriveGuardTelemetryReader(StatusPath, () => now, _ => false);
        var snap = reader.ReadSnapshot();

        Assert.False(snap.IsOnline);
        Assert.Equal("OFFLINE", snap.Status);
        Assert.Contains("exited", snap.StatusSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadSnapshot_CleanStoppedStatus_SwitchesToOfflineImmediately()
    {
        var now = new DateTime(2026, 12, 4, 16, 40, 0, DateTimeKind.Utc);
        File.WriteAllText(StatusPath, BuildSampleJson(now, pid: 4242, overallStatus: "STOPPED"));

        var reader = new DriveGuardTelemetryReader(StatusPath, () => now, _ => true);
        var snap = reader.ReadSnapshot();

        Assert.False(snap.IsOnline);
        Assert.Equal("OFFLINE", snap.Status);
        Assert.Contains("stopped", snap.StatusSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadSnapshot_FileExceeding64KbCap_IsRejectedSafelyAsOffline()
    {
        var now = new DateTime(2026, 12, 4, 16, 40, 0, DateTimeKind.Utc);
        File.WriteAllText(StatusPath, BuildSampleJson(now, pid: 4242, extraPaddingBytes: 70_000), Encoding.UTF8);

        var reader = new DriveGuardTelemetryReader(StatusPath, () => now, _ => true);
        var snap = reader.ReadSnapshot();

        Assert.False(snap.IsOnline);
        Assert.Equal("OFFLINE", snap.Status);
        Assert.Contains("64 KB", snap.StatusSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadSnapshot_MissingOrCorruptTornJson_ReturnsOfflineWithoutThrowing()
    {
        var reader = new DriveGuardTelemetryReader(StatusPath);
        var missing = reader.ReadSnapshot();
        Assert.False(missing.IsOnline);
        Assert.Equal("OFFLINE", missing.Status);

        File.WriteAllText(StatusPath, "{\"schema_version\": \"1.0\", \"daemon\": {"); // Torn write simulation
        var corrupt = reader.ReadSnapshot();
        Assert.False(corrupt.IsOnline);
        Assert.Equal("OFFLINE", corrupt.Status);
    }

    [Fact]
    public void ReadSnapshot_ConcurrentAtomicSwapAndSharedRead_NeverThrows()
    {
        var now = DateTime.UtcNow;
        File.WriteAllText(StatusPath, BuildSampleJson(now, pid: Environment.ProcessId));
        var reader = new DriveGuardTelemetryReader(StatusPath, () => DateTime.UtcNow, pid => pid == Environment.ProcessId);

        using var stop = new ManualResetEventSlim(false);
        var exceptions = new List<Exception>();

        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 60; i++)
            {
                try
                {
                    var tmp = StatusPath + ".tmp";
                    File.WriteAllText(tmp, BuildSampleJson(DateTime.UtcNow, pid: Environment.ProcessId));
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        try
                        {
                            File.Move(tmp, StatusPath, overwrite: true);
                            break;
                        }
                        catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 9)
                        {
                            Thread.Sleep(5);
                        }
                    }
                    Thread.Sleep(5);
                }
                catch (Exception ex)
                {
                    lock (exceptions) exceptions.Add(ex);
                }
            }
            stop.Set();
        });

        var readerTask = Task.Run(() =>
        {
            while (!stop.IsSet)
            {
                try
                {
                    var snap = reader.ReadSnapshot();
                    Assert.True(snap.Status is "HEALTHY" or "OFFLINE");
                }
                catch (Exception ex)
                {
                    lock (exceptions) exceptions.Add(ex);
                }
            }
        });

        Task.WaitAll(writer, readerTask);
        Assert.Empty(exceptions);
    }

    [Fact]
    public void MainForm_DriveGuardTimerInterval_IsBetween5And10Seconds_AndDecoupledFromThermalLoop()
    {
        Assert.Equal(1000, MainForm.TelemetryTimerIntervalMs);
        Assert.InRange(MainForm.DriveGuardTimerIntervalMs, 5000, 10000);
    }

    [Fact]
    public void ReadSnapshot_ParsesCriticalStatusAndSystemHealthTelemetry()
    {
        var now = new DateTime(2026, 12, 4, 18, 0, 0, DateTimeKind.Utc);
        var payload = new
        {
            schema_version = "1.0",
            timestamp_utc = now.AddSeconds(-5).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            daemon = new
            {
                pid = 7777,
                version = "1.0.0",
                is_admin = true,
                uptime_seconds = 90,
                overall_status = "CRITICAL",
                status_summary = "CRITICAL CRASH / FAULT RISK — Imminent Commit Exhaustion (94.2%)"
            },
            drives = Array.Empty<object>(),
            counters_24h = new { },
            recovery_readiness = new { },
            active_alerts = new[]
            {
                new { severity = "CRITICAL", source = "MemoryPressure", hardware = "System Virtual Memory", signal = "Imminent Commit Exhaustion (94.2%)", count = 1, is_simulated = false }
            },
            system_health = new
            {
                commit_used_percent = 94.2,
                commit_total_gb = 18.84,
                commit_limit_gb = 20.0,
                physical_used_percent = 95.1,
                available_physical_mb = 420.0,
                kernel_nonpaged_mb = 512.0,
                recent_dump_count = 1
            }
        };
        File.WriteAllText(StatusPath, JsonSerializer.Serialize(payload));

        var reader = new DriveGuardTelemetryReader(StatusPath, () => now, pid => pid == 7777);
        var snap = reader.ReadSnapshot();

        Assert.True(snap.IsOnline);
        Assert.Equal("CRITICAL", snap.Status);
        Assert.NotNull(snap.SystemHealth);
        Assert.Equal(94.2, snap.SystemHealth!.CommitUsedPercent);
        Assert.Equal(1, snap.SystemHealth.RecentDumpCount);
        Assert.Single(snap.ActiveAlerts);
        Assert.Equal("CRITICAL", snap.ActiveAlerts[0].Severity);
    }
}
