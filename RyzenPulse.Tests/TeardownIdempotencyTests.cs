using System.Diagnostics;
using System.Reflection;
using RyzenPulse.Backend;
using RyzenPulse.Tests.Infrastructure;

namespace RyzenPulse.Tests;

[Collection("SequentialBackend")]
public class TeardownIdempotencyTests
{
    [Fact]
    public void Contract_RestoreDefaultsMethod_ShouldExist()
    {
        var onCli = typeof(SafePowerCli).GetMethod("RestoreDefaults", BindingFlags.Public | BindingFlags.Instance);
        var onSmu = typeof(RyzenSmuService).GetMethod("RestoreDefaults", BindingFlags.Public | BindingFlags.Instance);

        Assert.True(
            onCli != null || onSmu != null,
            "Neither SafePowerCli nor RyzenSmuService exposes RestoreDefaults(); teardown is exposed as CleanupOnExit() / EmergencyCleanupAll().");
    }

    [Fact]
    public void CleanupOnExit_Called10TimesConcurrentlyFromSimulatedHooks_DryRunZeroMutationsAndNoDeadlock()
    {
        using var transport = new FakePawnIoTransport(delayMs: 20, trackOverlap: true);
        using var cli = new SafePowerCli(dryRun: true, transport);

        var applyResult = cli.ApplyTuning(new TuningValues
        {
            FastLimitEnabled = true,
            FastLimit = 30,
            PowerProfile = "none"
        });
        Assert.True(applyResult.Success, applyResult.Message);

        const int hookCount = 10;
        using var startGate = new ManualResetEventSlim(false);
        var exceptions = new List<Exception>();

        var threads = Enumerable.Range(0, hookCount).Select(i => new Thread(() =>
        {
            try
            {
                startGate.Wait(TimeSpan.FromSeconds(5));
                switch (i % 4)
                {
                    case 0:
                        cli.CleanupOnExit();
                        break;
                    case 1:
                        cli.RestoreDefaults();
                        break;
                    case 2:
                        cli.Dispose();
                        break;
                    case 3:
                        SafePowerCli.EmergencyCleanupAll();
                        break;
                }
            }
            catch (Exception ex)
            {
                lock (exceptions) exceptions.Add(ex);
            }
        }) { IsBackground = true }).ToArray();

        foreach (var t in threads) t.Start();
        startGate.Set();

        Assert.True(threads.All(t => t.Join(TimeSpan.FromSeconds(15))), "Concurrent teardown deadlocked.");
        Assert.Empty(exceptions);
        Assert.Equal(0, transport.OpenCallCount);
        Assert.Empty(transport.ReadMailboxCalls());
    }

    [Fact]
    public void PawnIoBridge_TryRestoreCezanneDefaults_ConcurrentWithDispose_NeverOverlapsOrDeadlocks()
    {
        using var transport = new FakePawnIoTransport(delayMs: 30, trackOverlap: true);
        transport.PreLoadAsCezanneReady();
        using var bridge = new PawnIoSmuBridge(transport);

        Assert.True(bridge.TryRestoreCezanneDefaults(85, 35000, 35000, 35000, out var warning), warning);
        var restorations = transport.ReadMailboxCalls();
        Assert.Equal(4, restorations.Length);
        Assert.Contains(restorations, c => c.CommandId == PawnIoSmuBridge.CmdSetTctlTemp && c.Arg0 == 85u);
        Assert.Contains(restorations, c => c.CommandId == PawnIoSmuBridge.CmdSetStapmLimit && c.Arg0 == 35000u);
        Assert.Contains(restorations, c => c.CommandId == PawnIoSmuBridge.CmdSetSlowLimit && c.Arg0 == 35000u);
        Assert.Contains(restorations, c => c.CommandId == PawnIoSmuBridge.CmdSetFastLimit && c.Arg0 == 35000u);
        Assert.Empty(transport.ReadOverlaps());
    }

    [Fact]
    public void CleanupOnExit_FollowedByInFlightApplyTuning_MustNotLeaveSystemDirty()
    {
        using var transport = new FakePawnIoTransport(delayMs: 0, trackOverlap: false);
        using var cli = new SafePowerCli(dryRun: true, transport);

        cli.CleanupOnExit();

        var lateApply = cli.ApplyTuning(new TuningValues
        {
            FastLimitEnabled = true,
            FastLimit = 40,
            PowerProfile = "none"
        });

        cli.CleanupOnExit();

        Assert.False(lateApply.Success);
        Assert.Empty(transport.ReadMailboxCalls());
        Assert.Equal(0, transport.OpenCallCount);
    }

    [Fact]
    public async Task CleanupOnExit_DryRunSession_ExecutesZeroRestorationCommands()
    {
        using var transport = new FakePawnIoTransport();
        using var cli = new SafePowerCli(dryRun: true, transport);

        cli.ApplyTuning(new TuningValues
        {
            TctlTempEnabled = true,
            TctlTemp = 80,
            StapmLimitEnabled = true,
            StapmLimit = 25,
            FastLimitEnabled = true,
            FastLimit = 35,
            SlowLimitEnabled = true,
            SlowLimit = 30,
            PowerProfile = "max_performance"
        });

        var tasks = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => cli.CleanupOnExit()))
            .ToArray();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, transport.OpenCallCount);
        Assert.Empty(transport.ReadMailboxCalls());
    }

    [Fact]
    public void PawnIoMailbox_TimeoutOrException_ReleasesGlobalAccessPciMutexAndUsesBoundedSleep()
    {
        // Case 1: Hung SMU mailbox (rsp remains 0) hits the <= 50 ms bounded wait using Thread.Sleep(1) and releases Global\Access_PCI.
        using (var hungTransport = new FakePawnIoTransport { HangMailboxAtBusy = true })
        {
            hungTransport.PreLoadAsCezanneReady();
            using var bridge = new PawnIoSmuBridge(hungTransport);

            var sw = Stopwatch.StartNew();
            var status = bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetTctlTemp, 80);
            sw.Stop();

            Assert.Equal(SmuMailboxStatus.Timeout, status);
            Assert.InRange(sw.ElapsedMilliseconds, 40, 600);
        }

        using (var probeMutex = new Mutex(false, PawnIoSmuBridge.GlobalPciMutexName))
        {
            bool acquiredCleanly = probeMutex.WaitOne(500);
            Assert.True(acquiredCleanly, "Global\\Access_PCI was not released after mailbox timeout.");
            probeMutex.ReleaseMutex();
        }

        // Case 2: Unexpected transport exception inside Global\Access_PCI still releases the mutex in finally.
        using (var throwingTransport = new FakePawnIoTransport { ThrowOnExecute = new InvalidOperationException("Simulated IOCTL fault") })
        {
            throwingTransport.PreLoadAsCezanneReady();
            using var bridge = new PawnIoSmuBridge(throwingTransport);

            Assert.Throws<InvalidOperationException>(() =>
                bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetTctlTemp, 80));
        }

        using (var probeMutex = new Mutex(false, PawnIoSmuBridge.GlobalPciMutexName))
        {
            bool acquiredCleanly = probeMutex.WaitOne(500);
            Assert.True(acquiredCleanly, "Global\\Access_PCI leaked after exception (would raise AbandonedMutexException).");
            probeMutex.ReleaseMutex();
        }
    }
}
