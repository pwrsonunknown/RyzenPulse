using Microsoft.Win32;

namespace RyzenPulse.Backend;

/// <summary>
/// Handles scenario-based tuning triggers (App Start, AC Plugged In, Battery, Session Resume)
/// and WMI-only periodic thermal/power monitoring (never invokes PawnIO inside polling).
/// </summary>
public sealed class ScenarioManager : IDisposable
{
    private readonly RyzenSmuService _smu;
    private readonly SettingsManager _settings;
    private readonly object _sync = new();
    private System.Threading.Timer? _periodicTimer;
    private PowerLineStatus _lastPowerLine;
    private DateTime _lastThermalAlertUtc = DateTime.MinValue;
    private volatile bool _disposed;

    public event Action<string, string>? ScenarioTriggered;

    internal Func<PowerLineStatus>? PowerStatusProviderOverride { get; set; }

    public ScenarioManager(RyzenSmuService smu, SettingsManager settings)
    {
        _smu = smu;
        _settings = settings;
        var initial = _smu.PowerStatusProviderOverride != null
            ? _smu.PowerStatusProviderOverride()
            : SystemInformation.PowerStatus.PowerLineStatus;
        _lastPowerLine = NormalizePowerLine(initial);

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        _smu.TelemetryRead += OnTelemetryRead;
    }

    internal void SimulatePowerModeChangedForTest(PowerModes mode) =>
        OnPowerModeChanged(this, new PowerModeChangedEventArgs(mode));

    private static PowerLineStatus NormalizePowerLine(PowerLineStatus status) =>
        status == PowerLineStatus.Offline ? PowerLineStatus.Offline : PowerLineStatus.Online;

    public void Start()
    {
        if (_disposed) return;

        var s = _settings.GetSettingsSnapshot();
        if (!string.IsNullOrWhiteSpace(s.OnStartPreset) &&
            _settings.TryGetPreset(s.OnStartPreset, out var startPreset))
        {
            ApplyAndNotify("App Start", s.OnStartPreset, startPreset);
        }
        else
        {
            ApplyAndNotify("Startup Sync", "Active Profile", _settings.GetCurrentTuningSnapshot());
        }

        RestartPeriodicTimer();
    }

    /// <summary>
    /// Runs a WMI-only periodic monitoring timer. Never invokes PawnIO in the polling loop.
    /// </summary>
    public void RestartPeriodicTimer()
    {
        lock (_sync)
        {
            _periodicTimer?.Dispose();
            _periodicTimer = null;
            if (_disposed) return;

            int seconds = _settings.GetSettingsSnapshot().ReApplyIntervalSeconds;
            if (seconds <= 0) return;

            int intervalMs = Math.Clamp(seconds, 5, 600) * 1000;
            _periodicTimer = new System.Threading.Timer(_ =>
            {
                if (_disposed) return;
                try
                {
                    // Strictly WMI-only polling; PawnIO is NEVER called in the periodic loop
                    var snap = _smu.ReadWindowsUserSpaceTelemetry();
                    HandlePowerLineTransition(snap.IsAcPower ? PowerLineStatus.Online : PowerLineStatus.Offline);
                    var clamped = _settings.GetCurrentTuningSnapshot();

                    bool shouldNotify = false;
                    lock (_sync)
                    {
                        if (!_disposed &&
                            clamped.TctlTempEnabled &&
                            snap.TctlTemp > clamped.TctlTemp &&
                            (DateTime.UtcNow - _lastThermalAlertUtc).TotalSeconds >= 60)
                        {
                            _lastThermalAlertUtc = DateTime.UtcNow;
                            shouldNotify = true;
                        }
                    }

                    if (shouldNotify)
                    {
                        ScenarioTriggered?.Invoke(
                            "Thermal Watch (WMI)",
                            $"WMI thermal zone at {snap.TctlTemp:F1}°C (target {clamped.TctlTemp}°C)");
                    }
                }
                catch
                {
                    // Ignore background WMI polling tick failures
                }
            }, null, intervalMs, intervalMs);
        }
    }

    private void OnTelemetryRead(TelemetrySnapshot snap)
    {
        HandlePowerLineTransition(snap.IsAcPower ? PowerLineStatus.Online : PowerLineStatus.Offline);
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (_disposed) return;

        if (e.Mode == PowerModes.StatusChange)
        {
            var current = PowerStatusProviderOverride != null
                ? PowerStatusProviderOverride()
                : (_smu.PowerStatusProviderOverride != null
                    ? _smu.PowerStatusProviderOverride()
                    : SystemInformation.PowerStatus.PowerLineStatus);
            HandlePowerLineTransition(current);
        }
        else if (e.Mode == PowerModes.Resume)
        {
            var s = _settings.GetSettingsSnapshot();
            if (!string.IsNullOrWhiteSpace(s.OnSessionResumePreset) &&
                _settings.TryGetPreset(s.OnSessionResumePreset, out var resumePreset))
            {
                ApplyAndNotify("System Resume", s.OnSessionResumePreset, resumePreset);
            }
        }
    }

    private void HandlePowerLineTransition(PowerLineStatus rawStatus)
    {
        if (_disposed) return;

        var current = NormalizePowerLine(rawStatus);
        lock (_sync)
        {
            if (_disposed || current == _lastPowerLine) return;
            _lastPowerLine = current;
        }

        var s = _settings.GetSettingsSnapshot();
        if (current == PowerLineStatus.Online &&
            !string.IsNullOrWhiteSpace(s.OnAcPluggedInPreset) &&
            _settings.TryGetPreset(s.OnAcPluggedInPreset, out var acPreset))
        {
            ApplyAndNotify("AC Plugged In", s.OnAcPluggedInPreset, acPreset);
        }
        else if (current == PowerLineStatus.Offline &&
            !string.IsNullOrWhiteSpace(s.OnBatteryPreset) &&
            _settings.TryGetPreset(s.OnBatteryPreset, out var batPreset))
        {
            ApplyAndNotify("On Battery", s.OnBatteryPreset, batPreset);
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (_disposed) return;
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            var s = _settings.GetSettingsSnapshot();
            if (!string.IsNullOrWhiteSpace(s.OnSessionResumePreset) &&
                _settings.TryGetPreset(s.OnSessionResumePreset, out var resumePreset))
            {
                ApplyAndNotify("Session Unlock", s.OnSessionResumePreset, resumePreset);
            }
        }
    }

    private void ApplyAndNotify(string trigger, string presetName, TuningValues values)
    {
        if (_disposed) return;

        Task.Run(() =>
        {
            if (_disposed) return;
            var clamped = _settings.UpdateCurrentTuning(values);
            if (_disposed) return;
            var res = _smu.ApplyTuning(clamped);
            if (!_disposed && res.Applied.Count > 0)
            {
                ScenarioTriggered?.Invoke(trigger, $"{presetName}: {res.Message}");
            }
        });
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _periodicTimer?.Dispose();
            _periodicTimer = null;
        }
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _smu.TelemetryRead -= OnTelemetryRead;
    }
}
