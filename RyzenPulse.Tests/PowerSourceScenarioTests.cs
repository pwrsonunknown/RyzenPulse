using System.Collections.Concurrent;
using System.Windows.Forms;
using Microsoft.Win32;
using RyzenPulse.Backend;
using RyzenPulse.Tests.Infrastructure;

namespace RyzenPulse.Tests;

[Collection("SequentialBackend")]
public class PowerSourceScenarioTests
{
    [Fact]
    public void ReadWindowsUserSpaceTelemetry_AlwaysReadsPowerLineStatusAndReportsIsAcPower()
    {
        using var transport = new FakePawnIoTransport();
        using var cli = new SafePowerCli(dryRun: true, transport);
        using var smu = new RyzenSmuService(cli);

        var currentStatus = PowerLineStatus.Online;
        smu.PowerStatusProviderOverride = () => currentStatus;

        var acSnap = smu.ReadWindowsUserSpaceTelemetry();
        Assert.True(acSnap.IsAcPower);
        Assert.Equal("AC", acSnap.PowerSource);

        currentStatus = PowerLineStatus.Offline;
        var batSnap = smu.ReadWindowsUserSpaceTelemetry();
        Assert.False(batSnap.IsAcPower);
        Assert.Equal("Battery", batSnap.PowerSource);

        currentStatus = PowerLineStatus.Unknown;
        var unknownSnap = smu.ReadWindowsUserSpaceTelemetry();
        Assert.True(unknownSnap.IsAcPower);
        Assert.Equal("AC", unknownSnap.PowerSource);

        // Live Windows SystemInformation.PowerStatus path also executes cleanly
        smu.PowerStatusProviderOverride = null;
        var liveSnap = smu.ReadWindowsUserSpaceTelemetry();
        bool expectedLiveAc = SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Offline;
        Assert.Equal(expectedLiveAc, liveSnap.IsAcPower);
        Assert.Equal(0, transport.ExecuteCallCount);
    }

    [Fact]
    public async Task ScenarioManager_PowerTransitionViaTelemetry_TriggersOnBatteryAndOnAcPluggedInOncePerTransition()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"rp_scenario_{Guid.NewGuid():N}");
        try
        {
            var settings = new SettingsManager(tempDir);
            settings.SavePreset("BatteryCool", new TuningValues
            {
                StapmLimitEnabled = true,
                StapmLimit = 20,
                SlowLimitEnabled = true,
                SlowLimit = 22,
                FastLimitEnabled = true,
                FastLimit = 25,
                TctlTempEnabled = true,
                TctlTemp = 78
            });
            settings.SavePreset("AcBoost", new TuningValues
            {
                StapmLimitEnabled = true,
                StapmLimit = 40,
                SlowLimitEnabled = true,
                SlowLimit = 42,
                FastLimitEnabled = true,
                FastLimit = 45,
                TctlTempEnabled = true,
                TctlTemp = 90
            });
            var s = settings.GetSettingsSnapshot();
            s.DryRun = true;
            s.OnBatteryPreset = "BatteryCool";
            s.OnAcPluggedInPreset = "AcBoost";
            settings.UpdateSettings(s);

            using var transport = new FakePawnIoTransport();
            using var cli = new SafePowerCli(dryRun: true, transport);
            using var smu = new RyzenSmuService(cli, settings);

            var currentStatus = PowerLineStatus.Online;
            smu.PowerStatusProviderOverride = () => currentStatus;

            using var scenarios = new ScenarioManager(smu, settings);
            var events = new ConcurrentQueue<(string Trigger, string Message)>();
            using var evtSignal = new SemaphoreSlim(0);
            scenarios.ScenarioTriggered += (trigger, msg) =>
            {
                events.Enqueue((trigger, msg));
                evtSignal.Release();
            };

            // Unplug -> telemetry detects Offline and fires OnBatteryPreset once
            currentStatus = PowerLineStatus.Offline;
            _ = smu.ReadWindowsUserSpaceTelemetry();
            Assert.True(await evtSignal.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(events.TryDequeue(out var batEvt));
            Assert.Equal("On Battery", batEvt.Trigger);
            Assert.Contains("BatteryCool", batEvt.Message);
            Assert.Equal(20, settings.GetCurrentTuningSnapshot().StapmLimit);

            // Duplicate Offline telemetry tick must NOT re-trigger
            _ = smu.ReadWindowsUserSpaceTelemetry();
            Assert.False(await evtSignal.WaitAsync(TimeSpan.FromMilliseconds(200)));

            // Replug -> telemetry detects Online and fires OnAcPluggedInPreset once
            currentStatus = PowerLineStatus.Online;
            _ = smu.ReadWindowsUserSpaceTelemetry();
            Assert.True(await evtSignal.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(events.TryDequeue(out var acEvt));
            Assert.Equal("AC Plugged In", acEvt.Trigger);
            Assert.Contains("AcBoost", acEvt.Message);
            Assert.Equal(40, settings.GetCurrentTuningSnapshot().StapmLimit);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task ScenarioManager_PowerModeChangedStatusChange_TriggersAndUnsubscribesCleanlyOnDispose()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"rp_powermode_{Guid.NewGuid():N}");
        try
        {
            var settings = new SettingsManager(tempDir);
            settings.SavePreset("BatQuiet", new TuningValues
            {
                StapmLimitEnabled = true,
                StapmLimit = 18,
                SlowLimitEnabled = true,
                SlowLimit = 20,
                FastLimitEnabled = true,
                FastLimit = 22
            });
            settings.SavePreset("AcPerf", new TuningValues
            {
                StapmLimitEnabled = true,
                StapmLimit = 42,
                SlowLimitEnabled = true,
                SlowLimit = 44,
                FastLimitEnabled = true,
                FastLimit = 45
            });
            var s = settings.GetSettingsSnapshot();
            s.DryRun = true;
            s.OnBatteryPreset = "BatQuiet";
            s.OnAcPluggedInPreset = "AcPerf";
            settings.UpdateSettings(s);

            using var transport = new FakePawnIoTransport();
            using var cli = new SafePowerCli(dryRun: true, transport);
            using var smu = new RyzenSmuService(cli, settings);

            var currentStatus = PowerLineStatus.Online;
            smu.PowerStatusProviderOverride = () => currentStatus;

            var scenarios = new ScenarioManager(smu, settings);
            scenarios.PowerStatusProviderOverride = () => currentStatus;

            var events = new ConcurrentQueue<string>();
            using var evtSignal = new SemaphoreSlim(0);
            scenarios.ScenarioTriggered += (trigger, _) =>
            {
                events.Enqueue(trigger);
                evtSignal.Release();
            };

            currentStatus = PowerLineStatus.Offline;
            scenarios.SimulatePowerModeChangedForTest(PowerModes.StatusChange);
            Assert.True(await evtSignal.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(events.TryDequeue(out var t1) && t1 == "On Battery");

            currentStatus = PowerLineStatus.Online;
            scenarios.SimulatePowerModeChangedForTest(PowerModes.StatusChange);
            Assert.True(await evtSignal.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(events.TryDequeue(out var t2) && t2 == "AC Plugged In");

            scenarios.Dispose();

            currentStatus = PowerLineStatus.Offline;
            scenarios.SimulatePowerModeChangedForTest(PowerModes.StatusChange);
            _ = smu.ReadWindowsUserSpaceTelemetry();
            Assert.False(await evtSignal.WaitAsync(TimeSpan.FromMilliseconds(200)));
            Assert.Equal(42, settings.GetCurrentTuningSnapshot().StapmLimit);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void ReadWindowsUserSpaceTelemetry_HpBiosWmiTempUsedFirst_AndFallsBackAutomaticallyWhenUnsupported()
    {
        using var transport = new FakePawnIoTransport();
        using var cli = new SafePowerCli(dryRun: true, transport);
        using var smu = new RyzenSmuService(cli);

        // 1. HP BIOS WMI thermal sensor succeeds -> prioritizes WMI-HPBIOS reading
        smu.HpBiosTempProviderOverride = () => 73f;
        var hpSnap = smu.ReadWindowsUserSpaceTelemetry();
        Assert.True(hpSnap.Connected);
        Assert.Equal(73f, hpSnap.TctlTemp);
        Assert.Contains(hpSnap.RawTable, r => r.Offset == "WMI-HPBIOS" && Math.Abs(r.Value - 73f) < 0.01f);

        // 2. HP BIOS WMI fails / unsupported -> falls back to MSAcpi_ThermalZoneTemperature / ThermalZoneInformation
        smu.HpBiosTempProviderOverride = () => null;
        var fallbackSnap = smu.ReadWindowsUserSpaceTelemetry();
        Assert.True(fallbackSnap.Connected);
        Assert.DoesNotContain(fallbackSnap.RawTable, r => r.Offset == "WMI-HPBIOS");
        Assert.Equal(0, transport.ExecuteCallCount);
    }

    [Fact]
    public void TelemetryTimer_AndDefaultPollingInterval_Are1000Ms()
    {
        Assert.Equal(1000, RyzenPulse.MainForm.TelemetryTimerIntervalMs);
        Assert.Equal(1000, new AppSettings().StatusUpdateIntervalMs);
    }
}
