using System.Diagnostics;
using RyzenPulse.Backend;
using RyzenPulse.Tests.Infrastructure;

namespace RyzenPulse.Tests;

[Collection("SequentialBackend")]
public class AntiCheatAndDryRunIsolationTests
{
    [Fact]
    public void DryRunEnabled_DefaultsToTrueAcrossAllBackendModels()
    {
        Assert.True(SafePowerCli.DRY_RUN_DEFAULT);

        using var cli = new SafePowerCli();
        Assert.True(cli.DryRun);
        Assert.True(cli.DRY_RUN);

        var settings = new AppSettings();
        Assert.True(settings.DryRun);

        var snap = new TelemetrySnapshot();
        Assert.True(snap.DryRun);

        var diag = new SystemDiagnostics();
        Assert.True(diag.DryRun);
    }

    [Fact]
    public void DryRunEnabled_SafePowerCliApplyTuning_MustNeverSpawnAnyExternalExecutable()
    {
        string probeExe = HelperPaths.DryRunJobProbeExe;

        var psi = new ProcessStartInfo
        {
            FileName = probeExe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        Assert.True(proc.WaitForExit(10_000), "DryRunJobProbe timed out.");
        Assert.Equal(0, proc.ExitCode);

        var metrics = stdout
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0], parts => parts[1]);

        Assert.Equal("True", metrics["SUCCESS"]);

        uint spawnedDuringApply = uint.Parse(metrics["APPLY_SPAWNED"]);
        Assert.True(
            spawnedDuringApply == 0,
            $"DryRun isolation violated! SafePowerCli.ApplyTuning(dryRun: true) spawned {spawnedDuringApply} external OS child process(es) (e.g. powercfg.exe). Output:\n{stdout}\n{stderr}");
    }

    [Fact]
    public void DryRunEnabled_PawnIoIsNeverExecuted_EvenWithAllFlagsEnabled()
    {
        using var transport = new FakePawnIoTransport();
        using var cli = new SafePowerCli(dryRun: true, transport);

        var res = cli.ApplyTuning(new TuningValues
        {
            TctlTempEnabled = true,
            TctlTemp = 80,
            StapmLimitEnabled = true,
            StapmLimit = 30,
            FastLimitEnabled = true,
            FastLimit = 40,
            SlowLimitEnabled = true,
            SlowLimit = 30,
            ApuSkinTempEnabled = true,
            ApuSkinTemp = 50,
            VrmMaxCurrentEnabled = true,
            VrmMaxCurrent = 70,
            CoAllEnabled = true,
            CoAll = -15,
            PowerProfile = "max_performance"
        });

        Assert.True(res.Success);
        Assert.Contains(res.Applied, s => s.StartsWith("[DRY_RUN]", StringComparison.Ordinal));
        Assert.Equal(0, transport.OpenCallCount);
        Assert.Equal(0, transport.ExecuteCallCount);
        Assert.Empty(transport.ReadMailboxCalls());
    }

    [Fact]
    public void PawnIoMissingDriverOrModule_FallsBackGracefullyToDryRunAndHint_WithoutLivePowerCfg()
    {
        using var transport = new FakePawnIoTransport
        {
            DriverInstalled = true,
            ModulePath = null
        };
        using var cli = new SafePowerCli(dryRun: true, transport);
        using var bridge = new PawnIoSmuBridge(transport);

        var avail = cli.GetPawnIoAvailability();
        Assert.True(avail.DriverInstalled);
        Assert.False(avail.ModuleAvailable);
        Assert.Contains("pawnio.eu", avail.InstallHint, StringComparison.OrdinalIgnoreCase);

        var sysInfo = new SystemInfoService(cli);
        var diag = sysInfo.GetDiagnostics(forceRefresh: true);
        Assert.False(diag.PawnIoAvailable);
        Assert.Contains("pawnio.eu", diag.PawnIoInstallHint, StringComparison.OrdinalIgnoreCase);

        bool applied = bridge.TryApplyCezanneLimits(new TuningValues
        {
            StapmLimitEnabled = true,
            StapmLimit = 25,
            PowerProfile = "power_saving"
        }, out var smuApplied, out var smuWarnings);

        Assert.False(applied);
        Assert.Empty(smuApplied);
        Assert.Contains(smuWarnings, w => w.Contains("RyzenSMU.bin", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(transport.ReadMailboxCalls());
        Assert.Equal(0, transport.OpenCallCount);

        var dryRes = cli.ApplyTuning(new TuningValues
        {
            StapmLimitEnabled = true,
            StapmLimit = 25,
            PowerProfile = "power_saving"
        });
        Assert.True(dryRes.Success);
        Assert.Contains(dryRes.Applied, a => a.StartsWith("[DRY_RUN]", StringComparison.Ordinal));
    }

    [Fact]
    public void AntiCheatSimulatedVgc_DetectedAndBlocksPawnIoExecution_ZeroMutation()
    {
        using var transport = new FakePawnIoTransport();
        using var vgcProc = new SimulatedProcessScope(HelperPaths.VgcSimExe);

        Assert.True(SafePowerCli.IsAntiCheatRunning(out var detected));
        Assert.Contains(detected, p => p.Equals("vgc", StringComparison.OrdinalIgnoreCase));

        using var cli = new SafePowerCli(dryRun: true, transport);
        using var smu = new RyzenSmuService(cli);

        var telemetry = smu.ReadWindowsUserSpaceTelemetry();
        Assert.True(telemetry.AntiCheatBlocked);
        Assert.Contains("vgc", telemetry.AntiCheatProcesses, StringComparison.OrdinalIgnoreCase);

        var applyRes = cli.ApplyTuning(new TuningValues
        {
            FastLimitEnabled = true,
            FastLimit = 30,
            PowerProfile = "none"
        });

        Assert.False(applyRes.Success);
        Assert.Contains(applyRes.Warnings, w => w.Contains("Blocked PawnIO", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(transport.ReadMailboxCalls());
        Assert.Equal(0, transport.OpenCallCount);
    }

    [Fact]
    public void AntiCheatSimulatedFaceit_DetectedAndBlocksPawnIoExecution_ThenAllowsBridgeAfterExit()
    {
        using var transport = new FakePawnIoTransport();
        using var cli = new SafePowerCli(dryRun: true, transport);
        using var smu = new RyzenSmuService(cli);

        using (var faceitProc = new SimulatedProcessScope(HelperPaths.FaceitSimExe))
        {
            Assert.True(SafePowerCli.IsAntiCheatRunning(out var detected));
            Assert.Contains(detected, p => p.StartsWith("faceit", StringComparison.OrdinalIgnoreCase));

            var telemetry = smu.ReadWindowsUserSpaceTelemetry();
            Assert.True(telemetry.AntiCheatBlocked);
            Assert.Contains("faceit", telemetry.AntiCheatProcesses, StringComparison.OrdinalIgnoreCase);

            var blockedRes = cli.ApplyTuning(new TuningValues
            {
                FastLimitEnabled = true,
                FastLimit = 32,
                PowerProfile = "none"
            });

            Assert.False(blockedRes.Success);
            Assert.Contains(blockedRes.Warnings, w => w.Contains("Blocked PawnIO", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(transport.ReadMailboxCalls());
            Assert.Equal(0, transport.OpenCallCount);
        }

        SpinWait.SpinUntil(() => !SafePowerCli.IsAntiCheatRunning(out _), TimeSpan.FromSeconds(5));
        Assert.False(SafePowerCli.IsAntiCheatRunning(out _));

        using var bridge = new PawnIoSmuBridge(transport);
        bool ok = bridge.TryApplyCezanneLimits(new TuningValues
        {
            FastLimitEnabled = true,
            FastLimit = 32,
            PowerProfile = "none"
        }, out var applied, out var warnings);

        Assert.True(ok, string.Join("; ", warnings));
        Assert.Single(applied);
        var call = Assert.Single(transport.ReadMailboxCalls());
        Assert.Equal(PawnIoSmuBridge.CmdSetFastLimit, call.CommandId);
        Assert.Equal(32000u, call.Arg0);
    }

    [Fact]
    public void AntiCheatRunning_WithPowerProfileAndLimits_BlocksPawnIoAndSimulatesPowerCfgOnly()
    {
        using var transport = new FakePawnIoTransport();
        using var vgcProc = new SimulatedProcessScope(HelperPaths.VgcSimExe);
        using var cli = new SafePowerCli(dryRun: true, transport);

        var res = cli.ApplyTuning(new TuningValues
        {
            TctlTempEnabled = true,
            TctlTemp = 80,
            StapmLimitEnabled = true,
            StapmLimit = 25,
            PowerProfile = "power_saving"
        });

        Assert.Empty(transport.ReadMailboxCalls());
        Assert.Equal(0, transport.OpenCallCount);
        Assert.Contains(res.Warnings, w => w.Contains("Blocked PawnIO", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(res.Applied, a => a.Contains("powercfg", StringComparison.OrdinalIgnoreCase));
    }
}
