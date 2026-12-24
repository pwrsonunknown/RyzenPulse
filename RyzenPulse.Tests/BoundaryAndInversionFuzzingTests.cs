using System.Reflection;
using System.Text.Json;
using RyzenPulse.Backend;
using RyzenPulse.Tests.Infrastructure;

namespace RyzenPulse.Tests;

[Collection("SequentialBackend")]
public class BoundaryAndInversionFuzzingTests
{
    public static IEnumerable<object[]> ExtremeIntegers()
    {
        yield return new object[] { int.MinValue };
        yield return new object[] { -1 };
        yield return new object[] { 0 };
        yield return new object[] { int.MaxValue };
        yield return new object[] { int.MinValue + 1 };
        yield return new object[] { int.MaxValue - 1 };
    }

    [Fact]
    public void Contract_TuningValues_ShouldExposeSanitizeMethod()
    {
        // Spec requirement: TuningValues.Sanitize() should exist directly on the model
        // so callers cannot forget or bypass clamping.
        var sanitizeMethod = typeof(TuningValues).GetMethod(
            "Sanitize",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);

        Assert.NotNull(sanitizeMethod);
    }

    [Theory]
    [MemberData(nameof(ExtremeIntegers))]
    public void ClampTuning_AllFieldsExtremeIntegers_EnforcesHardBounds(int extreme)
    {
        var input = new TuningValues
        {
            TctlTempEnabled = true,
            TctlTemp = extreme,
            StapmLimitEnabled = true,
            StapmLimit = extreme,
            StapmTimeEnabled = true,
            StapmTime = extreme,
            FastLimitEnabled = true,
            FastLimit = extreme,
            SlowLimitEnabled = true,
            SlowLimit = extreme,
            SlowTimeEnabled = true,
            SlowTime = extreme,
            VrmMaxCurrentEnabled = true,
            VrmMaxCurrent = extreme,
            VrmSocMaxCurrentEnabled = true,
            VrmSocMaxCurrent = extreme,
            Psi0CurrentEnabled = true,
            Psi0Current = extreme,
            MinGfxClkEnabled = true,
            MinGfxClk = extreme,
            MaxGfxClkEnabled = true,
            MaxGfxClk = extreme,
            MinFclkEnabled = true,
            MinFclk = extreme,
            MaxFclkEnabled = true,
            MaxFclk = extreme,
            ApuSkinTempEnabled = true,
            ApuSkinTemp = extreme,
            CoAllEnabled = true,
            CoAll = extreme,
            PowerProfile = "invalid_or_injected"
        };

        var sanitized = SafePowerCli.ClampTuning(input);

        Assert.InRange(sanitized.TctlTemp, SafePowerCli.MinTctlTempC, SafePowerCli.MaxTctlTempC);
        Assert.InRange(sanitized.StapmLimit, SafePowerCli.MinPowerW, SafePowerCli.MaxPowerW);
        Assert.InRange(sanitized.FastLimit, SafePowerCli.MinPowerW, SafePowerCli.MaxPowerW);
        Assert.InRange(sanitized.SlowLimit, SafePowerCli.MinPowerW, SafePowerCli.MaxPowerW);
        Assert.InRange(sanitized.StapmTime, 10, 1800);
        Assert.InRange(sanitized.SlowTime, 5, 300);
        Assert.InRange(sanitized.VrmMaxCurrent, 20, 120);
        Assert.InRange(sanitized.VrmSocMaxCurrent, 10, 50);
        Assert.InRange(sanitized.Psi0Current, 10, 60);
        Assert.InRange(sanitized.ApuSkinTemp, 35, 65);
        Assert.InRange(sanitized.MinGfxClk, 200, 2400);
        Assert.InRange(sanitized.MaxGfxClk, 200, 2400);
        Assert.True(sanitized.MinGfxClk <= sanitized.MaxGfxClk);
        Assert.InRange(sanitized.MinFclk, 400, 2000);
        Assert.InRange(sanitized.MaxFclk, 400, 2000);
        Assert.True(sanitized.MinFclk <= sanitized.MaxFclk);
        Assert.InRange(sanitized.CoAll, -20, 10);
        Assert.Equal("none", sanitized.PowerProfile);

        // Verify caller's untrusted object was cloned, not silently left mutated or aliased
        Assert.NotSame(input, sanitized);
        Assert.Equal(extreme, input.TctlTemp);
    }

    [Fact]
    public void ClampTuning_NullInput_ReturnsSafeClampedDefaults()
    {
        var sanitized = SafePowerCli.ClampTuning(null);

        Assert.NotNull(sanitized);
        Assert.InRange(sanitized.TctlTemp, 70, 95);
        Assert.InRange(sanitized.StapmLimit, 15, 45);
        Assert.InRange(sanitized.FastLimit, 15, 45);
        Assert.InRange(sanitized.SlowLimit, 15, 45);
        Assert.Equal("none", sanitized.PowerProfile);
    }

    [Fact]
    public void ClampTuning_InvertedPowerLimits_StapmGreaterThanFast_ShouldBeNormalized()
    {
        // Adversarial inversion: sustained STAPM (45 W) > short-burst Fast (15 W) and Slow (20 W)
        var inverted = new TuningValues
        {
            StapmLimitEnabled = true,
            StapmLimit = 45,
            SlowLimitEnabled = true,
            SlowLimit = 20,
            FastLimitEnabled = true,
            FastLimit = 15
        };

        var sanitized = SafePowerCli.ClampTuning(inverted);

        Assert.True(
            sanitized.StapmLimit <= sanitized.FastLimit,
            $"Inverted power limits not normalized: stapmLimit={sanitized.StapmLimit}W > fastLimit={sanitized.FastLimit}W.");
        Assert.True(
            sanitized.StapmLimit <= sanitized.SlowLimit && sanitized.SlowLimit <= sanitized.FastLimit,
            $"Power hierarchy broken: STAPM={sanitized.StapmLimit}W, Slow={sanitized.SlowLimit}W, Fast={sanitized.FastLimit}W.");
    }

    [Fact]
    public void ClampTuning_InvertedBoostDurations_StapmTimeLessThanSlowTime_ShouldBeNormalized()
    {
        var inverted = new TuningValues
        {
            StapmTimeEnabled = true,
            StapmTime = 10,
            SlowTimeEnabled = true,
            SlowTime = 300
        };

        var sanitized = SafePowerCli.ClampTuning(inverted);

        Assert.True(
            sanitized.SlowTime <= sanitized.StapmTime,
            $"Inverted boost time constants not normalized: slowTime={sanitized.SlowTime}s > stapmTime={sanitized.StapmTime}s.");
    }

    [Fact]
    public void ClampTuning_InvertedClocks_MinGreaterThanMax_AreNormalized()
    {
        var inverted = new TuningValues
        {
            MinGfxClkEnabled = true,
            MinGfxClk = 2400,
            MaxGfxClkEnabled = true,
            MaxGfxClk = 200,
            MinFclkEnabled = true,
            MinFclk = 2000,
            MaxFclkEnabled = true,
            MaxFclk = 400
        };

        var sanitized = SafePowerCli.ClampTuning(inverted);

        Assert.True(sanitized.MinGfxClk <= sanitized.MaxGfxClk);
        Assert.True(sanitized.MinFclk <= sanitized.MaxFclk);
    }

    [Fact]
    public void ClampTuning_FloatingPointNaNConvertedToInt_AndMaliciousPowerProfile_StayBounded()
    {
        // Simulate JS/WebUI NaN or float coercion edge case (unchecked cast or rounded double.NaN)
        int coercedNaN = unchecked((int)double.NaN);
        int coercedPosInf = unchecked((int)double.PositiveInfinity);
        int coercedNegInf = unchecked((int)double.NegativeInfinity);

        foreach (int v in new[] { coercedNaN, coercedPosInf, coercedNegInf })
        {
            var sanitized = SafePowerCli.ClampTuning(new TuningValues
            {
                TctlTemp = v,
                StapmLimit = v,
                FastLimit = v,
                SlowLimit = v,
                CoAll = v,
                PowerProfile = "max_performance; calc.exe"
            });

            Assert.InRange(sanitized.TctlTemp, 70, 95);
            Assert.InRange(sanitized.StapmLimit, 15, 45);
            Assert.InRange(sanitized.FastLimit, 15, 45);
            Assert.InRange(sanitized.SlowLimit, 15, 45);
            Assert.InRange(sanitized.CoAll, -20, 10);
            Assert.Equal("none", sanitized.PowerProfile);
        }
    }

    [Fact]
    public void SafePowerCli_DryRunApply_ExtremeAndInjectedInputs_GenerateStrictlyBoundedArgs()
    {
        var transport = new FakePawnIoTransport();
        using var cli = new SafePowerCli(dryRun: true, transport);
        var nasty = new TuningValues
        {
            TctlTempEnabled = true,
            TctlTemp = int.MaxValue,
            StapmLimitEnabled = true,
            StapmLimit = int.MinValue,
            FastLimitEnabled = true,
            FastLimit = int.MaxValue,
            SlowLimitEnabled = true,
            SlowLimit = -1,
            CoAllEnabled = true,
            CoAll = int.MinValue,
            VrmMaxCurrentEnabled = true,
            VrmMaxCurrent = 999,
            MinGfxClkEnabled = true,
            MinGfxClk = 2400,
            ApuSkinTempEnabled = true,
            ApuSkinTemp = 65,
            PowerProfile = "none && whoami"
        };

        var res = cli.ApplyTuning(nasty);

        Assert.True(res.Success);
        string joined = string.Join("\n", res.Applied);
        string warnings = string.Join("\n", res.Warnings);
        Assert.Contains("PawnIO", joined, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("95", joined);
        Assert.Contains("15000", joined);
        Assert.Contains("45000", joined);
        Assert.DoesNotContain("--set-coall", joined, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ryzenadj", joined, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("whoami", joined, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("skipped", warnings, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(transport.ReadMailboxCalls());
        Assert.Equal(0, transport.OpenCallCount);
    }

    [Fact]
    public void PawnIoSmuBridge_SendCezanneMailboxCommand_RejectsForbiddenCommandsAndOutOfRangeValues()
    {
        using var transport = new FakePawnIoTransport();
        transport.PreLoadAsCezanneReady();
        using var bridge = new PawnIoSmuBridge(transport);

        // Forbidden SMU commands (CO, VRM, SkinTemp, random IDs) must be rejected before touching transport.
        Assert.Equal(SmuMailboxStatus.RejectedForbidden, bridge.SendCezanneMailboxCommand(0x55, 1));
        Assert.Equal(SmuMailboxStatus.RejectedForbidden, bridge.SendCezanneMailboxCommand(0x1A, 60));
        Assert.Equal(SmuMailboxStatus.RejectedForbidden, bridge.SendCezanneMailboxCommand(0x18, 50000));

        // Out-of-range arguments for allowlisted Cezanne commands must be rejected.
        Assert.Equal(SmuMailboxStatus.RejectedForbidden, bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetTctlTemp, 69));
        Assert.Equal(SmuMailboxStatus.RejectedForbidden, bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetTctlTemp, 96));
        Assert.Equal(SmuMailboxStatus.RejectedForbidden, bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetTctlTemp, uint.MaxValue));
        Assert.Equal(SmuMailboxStatus.RejectedForbidden, bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetStapmLimit, 14999));
        Assert.Equal(SmuMailboxStatus.RejectedForbidden, bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetStapmLimit, 45001));
        Assert.Equal(SmuMailboxStatus.RejectedForbidden, bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetSlowLimit, 0));
        Assert.Equal(SmuMailboxStatus.RejectedForbidden, bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetFastLimit, 100000));

        Assert.Empty(transport.ReadMailboxCalls());

        // Exactly the 4 allowlisted Cezanne commands within safe bounds succeed.
        Assert.Equal(SmuMailboxStatus.Ok, bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetTctlTemp, 80));
        Assert.Equal(SmuMailboxStatus.Ok, bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetStapmLimit, 25000));
        Assert.Equal(SmuMailboxStatus.Ok, bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetSlowLimit, 30000));
        Assert.Equal(SmuMailboxStatus.Ok, bridge.SendCezanneMailboxCommand(PawnIoSmuBridge.CmdSetFastLimit, 35000));
        Assert.Equal(4, transport.ReadMailboxCalls().Length);
    }

    [Fact]
    public void PawnIoSmuBridge_NonCezanneCpu_BlocksAllSmuMailboxWrites()
    {
        using var transport = new FakePawnIoTransport { CodeName = (RyzenCodeName)1 }; // e.g. Bristol/Summit, non-Cezanne
        using var bridge = new PawnIoSmuBridge(transport);

        bool appliedOk = bridge.TryApplyCezanneLimits(new TuningValues
        {
            TctlTempEnabled = true,
            TctlTemp = 80,
            StapmLimitEnabled = true,
            StapmLimit = 25,
            FastLimitEnabled = true,
            FastLimit = 35,
            SlowLimitEnabled = true,
            SlowLimit = 30
        }, out var applied, out var warnings);

        Assert.False(appliedOk);
        Assert.Empty(applied);
        Assert.Contains(warnings, w => w.Contains("Cezanne", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(transport.ReadMailboxCalls());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{\"currentTuning\":{\"tctlTemp\":80,")]
    [InlineData("{\"currentTuning\":{\"tctlTemp\":NaN,\"stapmLimit\":NaN}}")]
    [InlineData("{\"currentTuning\":{\"tctlTemp\":\"NaN\",\"stapmLimit\":\"Infinity\"}}")]
    [InlineData("{\"currentTuning\":{\"tctlTemp\":1e309,\"stapmLimit\":99999999999999999999}}")]
    [InlineData("{\"currentTuning\":{\"tctlTemp\":85.5,\"stapmLimit\":25.9}}")]
    [InlineData("{\"settings\":{\"dryRun\":false},\"currentTuning\":{\"tctlTemp\":")]
    public void SettingsManager_CorruptedOrNaNConfigJson_FallsBackSafelyWithDryRunEnabled(string corruptJson)
    {
        using var guard = new AppDataConfigGuard();
        guard.WriteRawConfig(corruptJson);

        var mgr = new SettingsManager();

        Assert.NotNull(mgr.Config);
        Assert.NotNull(mgr.Config.Settings);
        Assert.NotNull(mgr.Config.CurrentTuning);
        Assert.NotNull(mgr.Config.Presets);
        Assert.True(mgr.Config.Settings.DryRun, "Fallback config must keep DryRun=true.");
        Assert.InRange(mgr.Config.CurrentTuning.TctlTemp, 70, 95);
        Assert.InRange(mgr.Config.CurrentTuning.StapmLimit, 15, 45);
        Assert.InRange(mgr.Config.CurrentTuning.FastLimit, 15, 45);
        Assert.InRange(mgr.Config.CurrentTuning.SlowLimit, 15, 45);
    }

    [Fact]
    public void SettingsManager_BinaryGarbageBytesConfigJson_RecoversSafely()
    {
        using var guard = new AppDataConfigGuard();
        guard.WriteRawBytes(new byte[] { 0x00, 0xFF, 0xFE, 0x1A, 0x7B, 0x80, 0x01, 0x02 });

        var mgr = new SettingsManager();

        Assert.NotNull(mgr.Config);
        Assert.True(mgr.Config.Settings.DryRun);
        Assert.True(mgr.Config.Presets.Count >= 1);
    }

    [Fact]
    public void SettingsManager_CorruptedConfigJson_ShouldPreserveBackupInsteadOfSilentlyOverwriting()
    {
        using var guard = new AppDataConfigGuard();
        const string corruptedUserPresets = "{\"presets\":{\"MyCustomProfile\":{\"tctlTemp\":82}},\"broken\":";
        guard.WriteRawConfig(corruptedUserPresets);

        _ = new SettingsManager();

        // Check if any backup file was created before LoadOrMigrate overwrote config.json
        var backups = Directory.GetFiles(guard.ConfigDir, "config.json*bak*")
            .Concat(Directory.GetFiles(guard.ConfigDir, "config*corrupt*"))
            .ToArray();

        Assert.True(
            backups.Length > 0,
            "SettingsManager.LoadOrMigrate silently overwrote corrupted config.json without saving a backup file.");
    }

    [Fact]
    public void SettingsManager_ValidJsonWithExtremeValuesAndNullChildren_SanitizesEverything()
    {
        using var guard = new AppDataConfigGuard();
        string hostileJson = """
        {
          "currentTuning": {
            "tctlTemp": -2147483648,
            "stapmLimit": 2147483647,
            "fastLimit": -1,
            "slowLimit": 0,
            "coAll": -999999,
            "minGfxClk": 9999,
            "maxGfxClk": 100,
            "powerProfile": "evil_profile"
          },
          "presets": {
            "NullPreset": null,
            "InvertedPreset": {
              "stapmLimit": 45,
              "fastLimit": 15,
              "slowLimit": 15,
              "tctlTemp": 2147483647
            }
          },
          "settings": {
            "dryRun": true,
            "reApplyIntervalSeconds": 2147483647,
            "statusUpdateIntervalMs": -2147483648,
            "theme": "<script>alert(1)</script>",
            "onStartPreset": null,
            "onAcPluggedInPreset": "NonExistentPreset"
          }
        }
        """;
        guard.WriteRawConfig(hostileJson);

        var mgr = new SettingsManager();

        Assert.Equal(70, mgr.Config.CurrentTuning.TctlTemp);
        Assert.Equal(15, mgr.Config.CurrentTuning.StapmLimit); // cross-clamped <= SlowLimit <= FastLimit (15W ceiling)
        Assert.Equal(15, mgr.Config.CurrentTuning.FastLimit);
        Assert.Equal(15, mgr.Config.CurrentTuning.SlowLimit);
        Assert.Equal(-20, mgr.Config.CurrentTuning.CoAll);
        Assert.Equal(200, mgr.Config.CurrentTuning.MinGfxClk);
        Assert.Equal(200, mgr.Config.CurrentTuning.MaxGfxClk);
        Assert.Equal("none", mgr.Config.CurrentTuning.PowerProfile);

        Assert.NotNull(mgr.Config.Presets["NullPreset"]);
        Assert.Equal(95, mgr.Config.Presets["InvertedPreset"].TctlTemp);
        Assert.Equal(600, mgr.Config.Settings.ReApplyIntervalSeconds);
        Assert.Equal(500, mgr.Config.Settings.StatusUpdateIntervalMs);
        Assert.Equal("dark", mgr.Config.Settings.Theme);

        // Edge case checks: null string properties and dangling scenario references
        Assert.NotNull(mgr.Config.Settings.OnStartPreset);
        Assert.True(
            string.IsNullOrEmpty(mgr.Config.Settings.OnAcPluggedInPreset) ||
            mgr.Config.Presets.ContainsKey(mgr.Config.Settings.OnAcPluggedInPreset),
            $"Dangling scenario preset reference '{mgr.Config.Settings.OnAcPluggedInPreset}' was not cleared by SanitizeConfig.");
    }

    [Fact]
    public void SettingsManager_SupportsIsolatedCustomDirectoryForTesting()
    {
        // Black-box testability & isolation check: can SettingsManager be constructed with an isolated path?
        var ctors = typeof(SettingsManager).GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        Assert.True(
            ctors.Any(c => c.GetParameters().Length > 0),
            "SettingsManager only provides a parameterless constructor hardcoded to %APPDATA%\\RyzenPulse, preventing isolated testing.");

        using var guard = new AppDataConfigGuard();
        var defaultMgr = new SettingsManager();
        string expectedDefaultDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Data"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Assert.Equal("Data", Path.GetFileName(defaultMgr.ConfigDirectory.TrimEnd(Path.DirectorySeparatorChar)));
        Assert.Equal(expectedDefaultDir, defaultMgr.ConfigDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), ignoreCase: true);
        Assert.False(
            defaultMgr.ConfigDirectory.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), StringComparison.OrdinalIgnoreCase),
            "Default ConfigDirectory must remain portable and must not write to AppData.");
    }
}
