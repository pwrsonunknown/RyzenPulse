using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using RyzenPulse.Backend;
using RyzenPulse.Tests.Infrastructure;
using Xunit.Abstractions;

namespace RyzenPulse.Tests;

[Collection("SequentialBackend")]
public class ChaosFuzzAndSoakTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ITestOutputHelper _output;

    public ChaosFuzzAndSoakTests(ITestOutputHelper output)
    {
        _output = output;
        _tempRoot = Path.Combine(Path.GetTempPath(), $"rp_chaos_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void SmuBoundaryAndForbiddenCommandTorture_EnforcesStrictBoundsAndBlocksAllForbidden()
    {
        int[] extremeVals =
        {
            int.MinValue,
            -1,
            0,
            1,
            int.MaxValue,
            unchecked((int)double.NaN),
            unchecked((int)double.PositiveInfinity),
            unchecked((int)double.NegativeInfinity)
        };

        foreach (int v in extremeVals)
        {
            var raw = new TuningValues
            {
                TctlTempEnabled = true,
                TctlTemp = v,
                StapmLimitEnabled = true,
                StapmLimit = v,
                SlowLimitEnabled = true,
                SlowLimit = v - 1,
                FastLimitEnabled = true,
                FastLimit = v - 2,
                CoAllEnabled = true,
                CoAll = v,
                VrmMaxCurrentEnabled = true,
                VrmMaxCurrent = v,
                VrmSocMaxCurrentEnabled = true,
                VrmSocMaxCurrent = v,
                Psi0CurrentEnabled = true,
                Psi0Current = v,
                MinGfxClkEnabled = true,
                MinGfxClk = v,
                MaxGfxClkEnabled = true,
                MaxGfxClk = v,
                MinFclkEnabled = true,
                MinFclk = v,
                MaxFclkEnabled = true,
                MaxFclk = v,
                ApuSkinTempEnabled = true,
                ApuSkinTemp = v,
                StapmTimeEnabled = true,
                StapmTime = v,
                SlowTimeEnabled = true,
                SlowTime = v,
                PowerProfile = "invalid; calc.exe"
            };

            Assert.True(PawnIoSmuBridge.HasForbiddenSmuParameters(raw));

            var sanitized = raw.Clone().Sanitize();
            Assert.InRange(sanitized.TctlTemp, 70, 95);
            Assert.InRange(sanitized.StapmLimit, 15, 45);
            Assert.InRange(sanitized.SlowLimit, 15, 45);
            Assert.InRange(sanitized.FastLimit, 15, 45);
            Assert.True(sanitized.StapmLimit <= sanitized.SlowLimit && sanitized.SlowLimit <= sanitized.FastLimit);
            Assert.Equal("none", sanitized.PowerProfile);
        }

        foreach (RyzenCodeName code in Enum.GetValues<RyzenCodeName>())
        {
            if (code == RyzenCodeName.Cezanne) continue;
            using var nonCezTransport = new FakePawnIoTransport { CodeName = code };
            using var nonCezBridge = new PawnIoSmuBridge(nonCezTransport);
            bool ok = nonCezBridge.TryApplyCezanneLimits(new TuningValues
            {
                TctlTempEnabled = true,
                TctlTemp = 80,
                StapmLimitEnabled = true,
                StapmLimit = 25
            }, out var applied, out _);
            Assert.False(ok);
            Assert.Empty(applied);
            Assert.Empty(nonCezTransport.ReadMailboxCalls());
        }

        using var cezTransport = new FakePawnIoTransport();
        cezTransport.PreLoadAsCezanneReady();
        using var cezBridge = new PawnIoSmuBridge(cezTransport);

        uint[] allowed = { PawnIoSmuBridge.CmdSetStapmLimit, PawnIoSmuBridge.CmdSetFastLimit, PawnIoSmuBridge.CmdSetSlowLimit, PawnIoSmuBridge.CmdSetTctlTemp };
        for (uint cmd = 0; cmd <= 0xFF; cmd++)
        {
            if (allowed.Contains(cmd)) continue;
            var status = cezBridge.SendCezanneMailboxCommand(cmd, 25000);
            Assert.Equal(SmuMailboxStatus.RejectedForbidden, status);
        }
        Assert.Empty(cezTransport.ReadMailboxCalls());
    }

    [Fact]
    public void Win32PawnIoTransport_VerifiesRyzenSmuSha256AndRejectsTamperedOrJunctionModules()
    {
        // 1. Pinned SHA-256 verification rejects tampered bytes
        Assert.False(Win32PawnIoTransport.VerifyRyzenSmuSha256(Array.Empty<byte>(), out _));
        Assert.False(Win32PawnIoTransport.VerifyRyzenSmuSha256(new byte[] { 0x4D, 0x5A, 0x90, 0x00 }, out _));

        // If official RyzenSMU.bin is present on host, verify its bytes pass unchanged and 1-bit flip fails
        string officialPath = Path.Combine(Win32PawnIoTransport.TrustedInstallDirectory, "RyzenSMU.bin");
        if (File.Exists(officialPath))
        {
            byte[] officialBytes = File.ReadAllBytes(officialPath);
            Assert.True(Win32PawnIoTransport.VerifyRyzenSmuSha256(officialBytes, out string officialHex));
            Assert.Equal(Win32PawnIoTransport.ExpectedRyzenSmuSha256, officialHex);

            officialBytes[0] ^= 0xFF;
            Assert.False(Win32PawnIoTransport.VerifyRyzenSmuSha256(officialBytes, out _));
        }

        // 2. Oversized, empty, and junction paths are rejected without opening kernel driver
        var realDir = Path.Combine(_tempRoot, "smu_real");
        var junctionDir = Path.Combine(_tempRoot, "smu_junction");
        Directory.CreateDirectory(realDir);

        var oversizedBin = Path.Combine(_tempRoot, "oversized_RyzenSMU.bin");
        using (var fs = new FileStream(oversizedBin, FileMode.Create, FileAccess.Write))
        {
            fs.SetLength(5L * 1024 * 1024);
        }
        var emptyBin = Path.Combine(_tempRoot, "empty_RyzenSMU.bin");
        File.WriteAllBytes(emptyBin, Array.Empty<byte>());
        var realBin = Path.Combine(realDir, "RyzenSMU.bin");
        File.WriteAllBytes(realBin, new byte[] { 0x4D, 0x5A, 0x00, 0x01 });

        using (var mkProc = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionDir}\" \"{realDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        })!)
        {
            Assert.True(mkProc.WaitForExit(5000));
            Assert.Equal(0, mkProc.ExitCode);
        }

        try
        {
            using var realGuardTransport = new Win32PawnIoTransport();
            foreach (var badModule in new[] { oversizedBin, emptyBin, Path.Combine(junctionDir, "RyzenSMU.bin"), junctionDir })
            {
                var st = realGuardTransport.OpenAndLoadModule(badModule, out string detail);
                Assert.NotEqual(PawnIoOpenStatus.Ok, st);
                Assert.False(realGuardTransport.IsModuleLoaded, $"Should reject untrusted module path: {badModule} ({detail})");
            }
        }
        finally
        {
            try { if (Directory.Exists(junctionDir)) Directory.Delete(junctionDir, false); } catch { }
        }
    }

    [Fact]
    public void PawnIoFailure_AntiCheatRace_And16ThreadMutexContention_ZeroDeadlocks()
    {
        using var transport = new FakePawnIoTransport(delayMs: 5, trackOverlap: true);
        transport.PreLoadAsCezanneReady();
        using var bridge = new PawnIoSmuBridge(transport);
        using var cli = new SafePowerCli(dryRun: true, transport);
        using var vgcScope = new SimulatedProcessScope(HelperPaths.VgcSimExe);

        const int threadCount = 16;
        using var startGate = new ManualResetEventSlim(false);
        var exceptions = new ConcurrentBag<Exception>();

        var threads = Enumerable.Range(0, threadCount).Select(tid => new Thread(() =>
        {
            try
            {
                startGate.Wait(TimeSpan.FromSeconds(5));
                var rng = new Random(1000 + tid);
                for (int i = 0; i < 15; i++)
                {
                    int roll = rng.Next(4);
                    if (roll == 0)
                    {
                        transport.HangMailboxAtBusy = true;
                        var st = bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetTctlTemp, 80);
                        Assert.True(st is SmuMailboxStatus.Timeout or SmuMailboxStatus.Ok or SmuMailboxStatus.MutexTimeout or SmuMailboxStatus.CmdRejectedBusy);
                        transport.HangMailboxAtBusy = false;
                    }
                    else if (roll == 1)
                    {
                        var acRes = cli.ApplyTuning(new TuningValues { FastLimitEnabled = true, FastLimit = 30 });
                        Assert.False(acRes.Success);
                    }
                    else if (roll == 2)
                    {
                        _ = bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetStapmLimit, 25000);
                    }
                    else
                    {
                        _ = bridge.CheckAvailability();
                    }
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        }) { IsBackground = true }).ToArray();

        foreach (var t in threads) t.Start();
        startGate.Set();

        Assert.True(threads.All(t => t.Join(TimeSpan.FromSeconds(30))), "16-thread SMU contention deadlocked.");
        Assert.Empty(exceptions);
        Assert.Empty(transport.ReadOverlaps());

        using var probeMutex = new Mutex(false, PawnIoSmuBridge.GlobalPciMutexName);
        Assert.True(probeMutex.WaitOne(1000), "Global\\Access_PCI mutex remained locked after chaos contention.");
        probeMutex.ReleaseMutex();
    }

    [Fact]
    public void SettingsManager_AndDriveGuardTelemetryReader_EnforcePresetBoundsAndRejectJunctions()
    {
        var cfgDir = Path.Combine(_tempRoot, "preset_cfg");
        var settings = new SettingsManager(cfgDir);

        // SavePreset directly caps 5000-char names to <=80 chars and rejects empty/control chars
        var presets = settings.SavePreset(new string('X', 5000), new TuningValues { TctlTemp = 82 });
        Assert.Contains(new string('X', 80), presets.Keys);
        Assert.DoesNotContain(new string('X', 5000), presets.Keys);

        Assert.Throws<ArgumentException>(() => settings.SavePreset("", new TuningValues()));
        Assert.Throws<ArgumentException>(() => settings.SavePreset("   ", new TuningValues()));
        Assert.Throws<ArgumentException>(() => settings.SavePreset("bad\0name", new TuningValues()));
        Assert.Throws<ArgumentException>(() => settings.SavePreset("bad\nname", new TuningValues()));

        // Junction rejection for both SettingsManager and DriveGuardTelemetryReader
        var realDir = Path.Combine(_tempRoot, "real_data_target");
        var junctionDir = Path.Combine(_tempRoot, "junction_data");
        Directory.CreateDirectory(realDir);
        File.WriteAllText(Path.Combine(realDir, "status.json"), "{\"schema_version\":\"1.0\",\"daemon\":{\"pid\":1,\"overall_status\":\"HEALTHY\"}}");

        using (var mkProc = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionDir}\" \"{realDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        })!)
        {
            Assert.True(mkProc.WaitForExit(5000));
            Assert.Equal(0, mkProc.ExitCode);
        }

        try
        {
            var junctionReader = new DriveGuardTelemetryReader(Path.Combine(junctionDir, "status.json"), () => DateTime.UtcNow, _ => true);
            var jSnap = junctionReader.ReadSnapshot();
            Assert.False(jSnap.IsOnline);
            Assert.Contains("reparse point", jSnap.StatusSummary, StringComparison.OrdinalIgnoreCase);

            Assert.Throws<IOException>(() => new SettingsManager(junctionDir));
        }
        finally
        {
            try { if (Directory.Exists(junctionDir)) Directory.Delete(junctionDir, false); } catch { }
        }
    }

    [Fact]
    public void WebView2RpcAndTelemetryBridgeFuzzing_2000Iterations_ZeroCrashesAndSafeRejections()
    {
        var statusPath = Path.Combine(_tempRoot, "status.json");
        var cfgDir = Path.Combine(_tempRoot, "rp_cfg");
        var settings = new SettingsManager(cfgDir);
        var reader = new DriveGuardTelemetryReader(statusPath, () => DateTime.UtcNow, pid => pid == Environment.ProcessId);

        var hugeBytes = new byte[50 * 1024 * 1024];
        Array.Fill(hugeBytes, (byte)'{');
        File.WriteAllBytes(statusPath, hugeBytes);
        var hugeSnap = reader.ReadSnapshot();
        Assert.False(hugeSnap.IsOnline);
        Assert.Contains("64 KB", hugeSnap.StatusSummary, StringComparison.OrdinalIgnoreCase);

        // Null array elements inside drives/active_alerts must not throw
        File.WriteAllText(statusPath, JsonSerializer.Serialize(new
        {
            schema_version = "1.0",
            timestamp_utc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            daemon = new { pid = Environment.ProcessId, overall_status = "HEALTHY" },
            drives = new object?[] { null },
            active_alerts = new object?[] { null }
        }));
        var nullItemSnap = reader.ReadSnapshot();
        Assert.True(nullItemSnap.IsOnline);
        Assert.Empty(nullItemSnap.Drives);
        Assert.Empty(nullItemSnap.ActiveAlerts);

        string deepJson = string.Concat(Enumerable.Repeat("{\"a\":", 1000)) + "1" + new string('}', 1000);
        string longPresetName = new string('P', 5000);
        var jsonOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        int handledFaults = 0;
        for (int i = 0; i < 2000; i++)
        {
            int mode = i % 7;
            switch (mode)
            {
                case 0:
                    File.WriteAllBytes(statusPath, new byte[] { 0xFF, 0xFE, 0x80, 0xC3, 0x28, 0x7B, 0x00 });
                    Assert.False(reader.ReadSnapshot().IsOnline);
                    break;
                case 1:
                    File.WriteAllText(statusPath, "{\"schema_version\":\"1.0\",\"daemon\":{\"pid\":1,\"overall_status\":\"HEALTHY\0\"}}");
                    _ = reader.ReadSnapshot();
                    break;
                case 2:
                    File.WriteAllText(statusPath, deepJson);
                    Assert.False(reader.ReadSnapshot().IsOnline);
                    break;
                case 3:
                    using (var lockFs = new FileStream(statusPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        lockFs.Write(Encoding.UTF8.GetBytes("{\"daemon\":{"));
                        Assert.False(reader.ReadSnapshot().IsOnline);
                    }
                    break;
                case 4:
                    string staleJson = JsonSerializer.Serialize(new
                    {
                        schema_version = "1.0",
                        timestamp_utc = DateTime.UtcNow.AddSeconds(-120).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                        daemon = new { pid = Environment.ProcessId, overall_status = "HEALTHY" }
                    });
                    File.WriteAllText(statusPath, staleJson);
                    var staleSnap = reader.ReadSnapshot();
                    Assert.False(staleSnap.IsOnline);
                    Assert.Contains("stale", staleSnap.StatusSummary, StringComparison.OrdinalIgnoreCase);
                    break;
                case 5:
                    string deadPidJson = JsonSerializer.Serialize(new
                    {
                        schema_version = "1.0",
                        timestamp_utc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                        daemon = new { pid = 9999999, overall_status = "HEALTHY" }
                    });
                    File.WriteAllText(statusPath, deadPidJson);
                    var deadReader = new DriveGuardTelemetryReader(statusPath, () => DateTime.UtcNow, _ => false);
                    Assert.False(deadReader.ReadSnapshot().IsOnline);
                    break;
                case 6:
                    string rpcPayload = i % 14 == 6
                        ? deepJson
                        : JsonSerializer.Serialize(new { id = "1", action = "savePreset", payload = new { name = longPresetName, tuning = new { tctlTemp = 9999, stapmLimit = -5 } } });
                    try
                    {
                        using var doc = JsonDocument.Parse(rpcPayload);
                        if (doc.RootElement.TryGetProperty("payload", out var pl) && pl.TryGetProperty("name", out var nm))
                        {
                            string pName = SettingsManager.NormalizePresetName(nm.GetString());
                            var rawTuning = JsonSerializer.Deserialize<TuningValues>(pl.GetProperty("tuning").GetRawText(), jsonOpts) ?? new TuningValues();
                            var presets = settings.SavePreset(pName, rawTuning);
                            Assert.True(pName.Length <= SettingsManager.MaxPresetNameLength);
                            Assert.InRange(presets[pName].TctlTemp, 70, 95);
                            Assert.InRange(presets[pName].StapmLimit, 15, 45);
                        }
                    }
                    catch (JsonException)
                    {
                        handledFaults++;
                    }
                    break;
            }
        }

        Assert.True(handledFaults > 0);
        _output.WriteLine($"WebView2/Telemetry 2000-iteration fuzz completed: 50MB payload rejected, {handledFaults} deep/malformed RPC payloads safely rejected.");
    }

    [Fact]
    public void Soak5000Cycles_TelemetryReaderAndDryRunLoop_ZeroHandleOrHeapLeak()
    {
        var statusPath = Path.Combine(_tempRoot, "soak_status.json");
        var cfgDir = Path.Combine(_tempRoot, "soak_cfg");
        var settings = new SettingsManager(cfgDir);

        var fixedNow = DateTime.UtcNow;
        string healthyJson = JsonSerializer.Serialize(new
        {
            schema_version = "1.0",
            timestamp_utc = fixedNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            daemon = new { pid = Environment.ProcessId, version = "1.0.0", is_admin = false, uptime_seconds = 100, overall_status = "HEALTHY", status_summary = "Nominal" },
            drives = Array.Empty<object>(),
            counters_24h = new { },
            recovery_readiness = new { },
            active_alerts = Array.Empty<object>()
        });
        File.WriteAllText(statusPath, healthyJson);

        using var transport = new FakePawnIoTransport();
        using var cli = new SafePowerCli(dryRun: true, transport);
        var reader = new DriveGuardTelemetryReader(statusPath, () => fixedNow, pid => pid == Environment.ProcessId);

        var sampleTuning = new TuningValues { TctlTempEnabled = true, TctlTemp = 82, StapmLimitEnabled = true, StapmLimit = 28 };

        for (int i = 0; i < 100; i++)
        {
            _ = reader.ReadSnapshot();
            _ = cli.ApplyTuning(sampleTuning);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        long heapBefore = GC.GetTotalMemory(true);
        long wsBefore = proc.WorkingSet64;
        int handlesBefore = proc.HandleCount;
        int threadsBefore = proc.Threads.Count;

        for (int i = 0; i < 5000; i++)
        {
            var snap = reader.ReadSnapshot();
            Assert.True(snap.IsOnline);
            var applyRes = cli.ApplyTuning(sampleTuning);
            Assert.True(applyRes.Success);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        proc.Refresh();
        long heapAfter = GC.GetTotalMemory(true);
        long wsAfter = proc.WorkingSet64;
        int handlesAfter = proc.HandleCount;
        int threadsAfter = proc.Threads.Count;

        long heapDelta = heapAfter - heapBefore;
        long wsDelta = wsAfter - wsBefore;
        int handleDelta = handlesAfter - handlesBefore;
        int threadDelta = threadsAfter - threadsBefore;

        _output.WriteLine($"RyzenPulse 5000-cycle telemetry+dryrun soak: HeapDelta={heapDelta / (1024.0 * 1024.0):F2} MB, WSDelta={wsDelta / (1024.0 * 1024.0):F2} MB, HandleDelta={handleDelta} ({handlesBefore}->{handlesAfter}), ThreadDelta={threadDelta} ({threadsBefore}->{threadsAfter}).");

        Assert.True(handleDelta <= 50, $"Unbounded handle growth detected: delta={handleDelta}");
        Assert.True(heapDelta <= 30L * 1024 * 1024, $"Managed heap leak detected: delta={heapDelta} bytes");
    }

    [Fact]
    public void WmiTelemetry200CycleLeakProbe_MeasuresComHandleDelta()
    {
        using var transport = new FakePawnIoTransport();
        using var cli = new SafePowerCli(dryRun: true, transport);
        using var smu = new RyzenSmuService(cli);
        smu.PowerStatusProviderOverride = () => PowerLineStatus.Online;
        smu.HpBiosTempProviderOverride = () => 64f;

        for (int i = 0; i < 10; i++)
            _ = smu.ReadWindowsUserSpaceTelemetry();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        long heapBefore = GC.GetTotalMemory(true);
        int handlesBefore = proc.HandleCount;

        for (int i = 0; i < 200; i++)
            _ = smu.ReadWindowsUserSpaceTelemetry();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        proc.Refresh();
        long heapAfter = GC.GetTotalMemory(true);
        int handlesAfter = proc.HandleCount;

        int handleDelta = handlesAfter - handlesBefore;
        long heapDelta = heapAfter - heapBefore;
        _output.WriteLine($"RyzenPulse WMI 200-cycle probe: HeapDelta={heapDelta / (1024.0 * 1024.0):F2} MB, HandleDelta={handleDelta} ({handlesBefore}->{handlesAfter}).");

        Assert.True(handleDelta <= 50, $"WMI handle leak detected across 200 cycles: delta={handleDelta}");
        Assert.True(heapDelta <= 30L * 1024 * 1024, $"WMI heap leak detected across 200 cycles: delta={heapDelta} bytes");
    }
}
