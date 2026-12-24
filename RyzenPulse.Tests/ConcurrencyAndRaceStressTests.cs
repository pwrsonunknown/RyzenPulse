using System.Collections.Concurrent;
using System.Reflection;
using RyzenPulse.Backend;
using RyzenPulse.Tests.Infrastructure;

namespace RyzenPulse.Tests;

[Collection("SequentialBackend")]
public class ConcurrencyAndRaceStressTests
{
    [Fact]
    public void Contract_UpdateCurrentTuningMethod_ShouldExistForThreadSafeUpdates()
    {
        var onSettings = typeof(SettingsManager).GetMethod("UpdateCurrentTuning", BindingFlags.Public | BindingFlags.Instance);
        var onSmu = typeof(RyzenSmuService).GetMethod("UpdateCurrentTuning", BindingFlags.Public | BindingFlags.Instance);

        Assert.True(
            onSettings != null || onSmu != null,
            "Neither SettingsManager nor RyzenSmuService exposes a thread-safe UpdateCurrentTuning() method.");
    }

    [Fact]
    public void Parallel50Threads_UpdateConfigSave_ApplyTuningDryRun_ReadTelemetry_NoFileLocksDeadlocksOrOverlaps()
    {
        string tempCfgDir = Path.Combine(Path.GetTempPath(), $"rp_conc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempCfgDir);
        using var transport = new FakePawnIoTransport(delayMs: 10, trackOverlap: true);
        transport.PreLoadAsCezanneReady();

        var settings = new SettingsManager(tempCfgDir);
        using var cli = new SafePowerCli(dryRun: true, transport);
        using var smu = new RyzenSmuService(cli, settings);
        using var bridge = new PawnIoSmuBridge(transport);

        try
        {
            const int threadCount = 50;
            const int iterationsPerThread = 5;
            using var startGate = new ManualResetEventSlim(false);
            var exceptions = new ConcurrentBag<Exception>();
            var applyResults = new ConcurrentBag<ApplyResult>();
            var telemetrySnapshots = new ConcurrentBag<TelemetrySnapshot>();

            var threads = Enumerable.Range(0, threadCount).Select(tid => new Thread(() =>
            {
                try
                {
                    if (!startGate.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("Start gate timeout");

                    for (int i = 0; i < iterationsPerThread; i++)
                    {
                        var tuning = SafePowerCli.ClampTuning(new TuningValues
                        {
                            FastLimitEnabled = true,
                            FastLimit = 25 + ((tid + i) % 15),
                            PowerProfile = "none"
                        });

                        int mode = (tid + i) % 4;
                        if (mode == 0)
                        {
                            settings.UpdateCurrentTuning(tuning);
                        }
                        else if (mode == 1)
                        {
                            var res = smu.ApplyTuning(tuning);
                            applyResults.Add(res);
                        }
                        else if (mode == 2)
                        {
                            _ = bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetFastLimit, (uint)(tuning.FastLimit * 1000));
                        }
                        else
                        {
                            var snap = smu.ReadWindowsUserSpaceTelemetry();
                            telemetrySnapshots.Add(snap);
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

            var deadline = DateTime.UtcNow.AddSeconds(45);
            bool allFinished = true;
            foreach (var t in threads)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || !t.Join(remaining))
                {
                    allFinished = false;
                    break;
                }
            }
            Assert.True(allFinished, "Potential deadlock: 50 parallel threads did not complete within 45 seconds.");
            Assert.True(exceptions.IsEmpty, $"Observed {exceptions.Count} concurrency exception(s): " + string.Join("; ", exceptions.Take(5).Select(e => e.Message)));

            var overlaps = transport.ReadOverlaps();
            Assert.True(overlaps.Length == 0, $"Detected {overlaps.Length} overlapping PawnIO SMU mailbox execution(s).");
            Assert.NotEmpty(applyResults);
            Assert.All(applyResults, r => Assert.True(r.Success, r.Message));
            Assert.NotEmpty(telemetrySnapshots);
            Assert.All(telemetrySnapshots, s => Assert.Equal("WMI", s.TelemetrySource));
        }
        finally
        {
            cli.CleanupOnExit();
            try { Directory.Delete(tempCfgDir, true); } catch { }
        }
    }

    [Fact]
    public void ParallelThreads_TelemetryPolling_NeverInvokesPawnIo()
    {
        using var transport = new FakePawnIoTransport();
        using var cli = new SafePowerCli(dryRun: true, transport);
        using var smu = new RyzenSmuService(cli);

        const int threadCount = 8;
        using var startGate = new ManualResetEventSlim(false);
        var exceptions = new ConcurrentBag<Exception>();

        var threads = Enumerable.Range(0, threadCount).Select(_ => new Thread(() =>
        {
            try
            {
                startGate.Wait(TimeSpan.FromSeconds(5));
                for (int i = 0; i < 3; i++)
                {
                    var s1 = smu.ReadWindowsUserSpaceTelemetry();
                    var s2 = smu.ReadTelemetry();
                    Assert.Equal("WMI", s1.TelemetrySource);
                    Assert.Equal("WMI", s2.TelemetrySource);
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        }) { IsBackground = true }).ToArray();

        foreach (var t in threads) t.Start();
        startGate.Set();

        Assert.True(threads.All(t => t.Join(TimeSpan.FromSeconds(60))), "Telemetry polling threads timed out.");
        Assert.Empty(exceptions);
        Assert.Equal(0, transport.OpenCallCount);
        Assert.Equal(0, transport.ExecuteCallCount);
        Assert.Empty(transport.ReadMailboxCalls());
    }

    [Fact]
    public void ParallelThreads_ApplyTuningDryRunAndBridgeSerialization_ShouldNotOverlap()
    {
        using var transport = new FakePawnIoTransport(delayMs: 10, trackOverlap: true);
        transport.PreLoadAsCezanneReady();
        using var cliA = new SafePowerCli(dryRun: true, transport);
        using var cliB = new SafePowerCli(dryRun: true, transport);
        using var bridgeA = new PawnIoSmuBridge(transport);
        using var bridgeB = new PawnIoSmuBridge(transport);

        try
        {
            const int threadCount = 16;
            using var startGate = new ManualResetEventSlim(false);
            var exceptions = new ConcurrentBag<Exception>();

            var threads = Enumerable.Range(0, threadCount).Select(tid => new Thread(() =>
            {
                try
                {
                    startGate.Wait(TimeSpan.FromSeconds(5));
                    var targetCli = tid % 2 == 0 ? cliA : cliB;
                    var res = targetCli.ApplyTuning(new TuningValues
                    {
                        SlowLimitEnabled = true,
                        SlowLimit = 25 + (tid % 10),
                        PowerProfile = "none"
                    });
                    Assert.True(res.Success, res.Message);
                    _ = targetCli.GetActivePowerScheme();

                    var targetBridge = tid % 2 == 0 ? bridgeA : bridgeB;
                    var st = targetBridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetSlowLimit, (uint)((25 + (tid % 10)) * 1000));
                    Assert.Equal(SmuMailboxStatus.Ok, st);
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }) { IsBackground = true }).ToArray();

            foreach (var t in threads) t.Start();
            startGate.Set();

            bool allFinished = threads.All(t => t.Join(TimeSpan.FromSeconds(30)));
            Assert.True(allFinished, "Deadlock across concurrent SafePowerCli/PawnIoSmuBridge instances.");
            Assert.Empty(exceptions);

            var overlaps = transport.ReadOverlaps();
            Assert.True(overlaps.Length == 0, $"Multiple instances executed overlapping PawnIO mailbox writes ({overlaps.Length} overlap(s)).");
            Assert.Equal(threadCount, transport.ReadMailboxCalls().Length);
        }
        finally
        {
            cliA.CleanupOnExit();
            cliB.CleanupOnExit();
        }
    }

    [Fact]
    public void ParallelThreads_SystemInfoServiceGetDiagnostics_NoRacesOrExceptions()
    {
        using var transport = new FakePawnIoTransport();
        using var cli = new SafePowerCli(dryRun: true, transport);
        var sysInfo = new SystemInfoService(cli);

        const int threadCount = 20;
        using var startGate = new ManualResetEventSlim(false);
        var exceptions = new ConcurrentBag<Exception>();
        var results = new ConcurrentBag<SystemDiagnostics>();

        var threads = Enumerable.Range(0, threadCount).Select(tid => new Thread(() =>
        {
            try
            {
                startGate.Wait(TimeSpan.FromSeconds(10));
                results.Add(sysInfo.GetDiagnostics(forceRefresh: tid % 4 == 0));
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        }) { IsBackground = true }).ToArray();

        foreach (var t in threads) t.Start();
        startGate.Set();

        bool allFinished = threads.All(t => t.Join(TimeSpan.FromSeconds(45)));
        Assert.True(allFinished, "SystemInfoService deadlocked under concurrency.");
        Assert.Empty(exceptions);
        Assert.Equal(threadCount, results.Count);
        Assert.All(results, r => Assert.True(r.PawnIoAvailable));
    }
}
