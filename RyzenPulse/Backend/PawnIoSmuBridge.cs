using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace RyzenPulse.Backend;

public enum SmuMailboxStatus : uint
{
    Busy = 0x00,
    Ok = 0x01,
    CmdRejectedBusy = 0xFC,
    CmdRejectedPrereq = 0xFD,
    UnknownCmd = 0xFE,
    Failed = 0xFF,
    Timeout = 0xFFFFFF01,
    RejectedForbidden = 0xFFFFFF02,
    UnsupportedCpu = 0xFFFFFF03,
    MutexTimeout = 0xFFFFFF04,
    AccessDenied = 0xFFFFFF05,
    Unavailable = 0xFFFFFF06
}

public enum PawnIoOpenStatus
{
    Ok,
    NotInstalled,
    ModuleMissing,
    ModuleLoadFailed,
    AccessDenied,
    Error
}

public sealed record PawnIoAvailability(
    bool DriverInstalled,
    bool ModuleAvailable,
    string? ModulePath,
    bool DeviceAccessible,
    string StatusSummary,
    string InstallHint);

/// <summary>
/// Low-level transport abstraction over <c>\\?\GLOBALROOT\Device\PawnIO</c> for unit testing.
/// Production uses <see cref="Win32PawnIoTransport"/> directly against the signed PawnIO kernel driver.
/// </summary>
public interface IPawnIoTransport : IDisposable
{
    bool IsDriverInstalled();
    string? FindTrustedRyzenSmuModulePath();
    PawnIoOpenStatus OpenAndLoadModule(string modulePath, out string detail);
    bool IsModuleLoaded { get; }
    bool Execute(string functionName, ulong[]? input, ulong[]? output);
}

/// <summary>
/// Native Win32 transport communicating with the official Microsoft-signed PawnIO kernel driver
/// (<c>\\?\GLOBALROOT\Device\PawnIO</c>) and loading only the signed <c>RyzenSMU.bin</c> module
/// from <c>C:\Program Files\PawnIO</c>.
/// </summary>
public sealed class Win32PawnIoTransport : IPawnIoTransport
{
    public const string DevicePath = @"\\?\GLOBALROOT\Device\PawnIO";
    public const string TrustedInstallDirectory = @"C:\Program Files\PawnIO";
    public const string InstallUrlHint = "https://pawnio.eu/";
    public const string ExpectedRyzenSmuSha256 = "301D9CA397108E09F31BFBD5AC4C9BB4F352A5DE68532C32DB3BA7DDCDE93450";

    private const int FnNameLength = 32;
    private const uint DeviceType = 41394u << 16;              // 0xA1B20000
    private const uint IoctlLoadBinary = DeviceType | (0x821u << 2); // 0xA1B22084
    private const uint IoctlExecuteFn = DeviceType | (0x841u << 2);  // 0xA1B22104

    private const uint GenericRead = 0x80000000u;
    private const uint GenericWrite = 0x40000000u;
    private const uint FileShareRead = 0x00000001u;
    private const uint FileShareWrite = 0x00000002u;
    private const uint OpenExisting = 3u;
    private const uint FileAttributeNormal = 0x00000080u;
    private const int MaxModuleBytes = 4 * 1024 * 1024;

    private readonly object _handleLock = new();
    private SafeFileHandle? _handle;
    private bool _moduleLoaded;
    private bool _disposed;

    public bool IsModuleLoaded
    {
        get
        {
            lock (_handleLock)
                return _moduleLoaded && _handle is { IsInvalid: false, IsClosed: false };
        }
    }

    public bool IsDriverInstalled()
    {
        try
        {
            using var baseKey64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key64 = baseKey64.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            if (key64 != null) return true;
        }
        catch { }

        try
        {
            using var svcKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
            if (svcKey != null) return true;
        }
        catch { }

        return Directory.Exists(TrustedInstallDirectory);
    }

    public string? FindTrustedRyzenSmuModulePath()
    {
        if (!Directory.Exists(TrustedInstallDirectory))
            return null;

        try
        {
            var dirAttrs = File.GetAttributes(TrustedInstallDirectory);
            if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                return null;
        }
        catch
        {
            return null;
        }

        string normalizedRoot = Path.GetFullPath(TrustedInstallDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        string[] candidates =
        {
            Path.Combine(TrustedInstallDirectory, "RyzenSMU.bin"),
            Path.Combine(TrustedInstallDirectory, "modules", "RyzenSMU.bin"),
            Path.Combine(TrustedInstallDirectory, "RyzenSMU.amx")
        };

        foreach (string raw in candidates)
        {
            try
            {
                string full = Path.GetFullPath(raw);
                if (!full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!File.Exists(full))
                    continue;
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                    continue;

                var info = new FileInfo(full);
                if (info.Length <= 0 || info.Length > MaxModuleBytes)
                    continue;

                return full;
            }
            catch
            {
                // Skip inaccessible candidate
            }
        }

        return null;
    }

    public PawnIoOpenStatus OpenAndLoadModule(string modulePath, out string detail)
    {
        lock (_handleLock)
        {
            if (_disposed)
            {
                detail = "PawnIO transport has been disposed.";
                return PawnIoOpenStatus.Error;
            }

            if (_moduleLoaded && _handle is { IsInvalid: false, IsClosed: false })
            {
                detail = "Loaded";
                return PawnIoOpenStatus.Ok;
            }

            string normalizedRoot = Path.GetFullPath(TrustedInstallDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string fullModule = Path.GetFullPath(modulePath);
            if (!fullModule.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(fullModule) ||
                HasReparsePointInPath(fullModule))
            {
                detail = $"Untrusted or missing RyzenSMU module path '{modulePath}'.";
                return PawnIoOpenStatus.ModuleMissing;
            }

            byte[] blob;
            try
            {
                using var fs = new FileStream(fullModule, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length <= 0 || fs.Length > MaxModuleBytes)
                {
                    detail = "Invalid RyzenSMU module size.";
                    return PawnIoOpenStatus.ModuleLoadFailed;
                }
                blob = new byte[fs.Length];
                fs.ReadExactly(blob);
            }
            catch (Exception ex)
            {
                detail = $"Failed to read '{fullModule}': {ex.Message}";
                return PawnIoOpenStatus.ModuleLoadFailed;
            }

            if (!VerifyRyzenSmuSha256(blob, out string actualSha256))
            {
                detail = $"RyzenSMU module SHA-256 verification failed (expected {ExpectedRyzenSmuSha256}, got {actualSha256}); ensure official signed RyzenSMU.bin from {InstallUrlHint}.";
                return PawnIoOpenStatus.ModuleLoadFailed;
            }

            SafeFileHandle? handle = CreateFile(
                DevicePath,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                FileAttributeNormal,
                IntPtr.Zero);

            if (handle == null || handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                handle?.Dispose();
                if (err is 2 or 3)
                {
                    detail = "PawnIO driver device not found.";
                    return PawnIoOpenStatus.NotInstalled;
                }
                if (err == 5)
                {
                    detail = "Access denied opening PawnIO device (Administrator required).";
                    return PawnIoOpenStatus.AccessDenied;
                }
                detail = $"CreateFile({DevicePath}) failed with Win32 error {err}.";
                return PawnIoOpenStatus.Error;
            }

            bool loaded = DeviceIoControl(
                handle,
                IoctlLoadBinary,
                blob,
                (uint)blob.Length,
                null,
                0,
                out _,
                IntPtr.Zero);

            if (!loaded)
            {
                int err = Marshal.GetLastWin32Error();
                handle.Dispose();
                detail = $"PawnIO rejected RyzenSMU module (Win32 error {err}; ensure official signed RyzenSMU.bin from pawnio.eu).";
                return PawnIoOpenStatus.ModuleLoadFailed;
            }

            _handle = handle;
            _moduleLoaded = true;
            detail = "Loaded";
            return PawnIoOpenStatus.Ok;
        }
    }

    public bool Execute(string functionName, ulong[]? input, ulong[]? output)
    {
        lock (_handleLock)
        {
            if (_disposed || !_moduleLoaded || _handle is not { IsInvalid: false, IsClosed: false })
                return false;

            if (string.IsNullOrWhiteSpace(functionName) || functionName.Length >= FnNameLength)
                return false;

            byte[] nameBytes = Encoding.ASCII.GetBytes(functionName);
            int inCount = input?.Length ?? 0;
            byte[] inBuffer = new byte[FnNameLength + inCount * sizeof(ulong)];
            Buffer.BlockCopy(nameBytes, 0, inBuffer, 0, Math.Min(nameBytes.Length, FnNameLength - 1));

            if (input != null && inCount > 0)
            {
                Buffer.BlockCopy(input, 0, inBuffer, FnNameLength, inCount * sizeof(ulong));
            }

            int outCount = output?.Length ?? 0;
            byte[]? outBuffer = outCount > 0 ? new byte[outCount * sizeof(ulong)] : null;

            bool ok = DeviceIoControl(
                _handle,
                IoctlExecuteFn,
                inBuffer,
                (uint)inBuffer.Length,
                outBuffer,
                (uint)(outBuffer?.Length ?? 0),
                out uint bytesReturned,
                IntPtr.Zero);

            if (ok && output != null && outBuffer != null && bytesReturned > 0)
            {
                int copyBytes = (int)Math.Min(bytesReturned, (uint)(outCount * sizeof(ulong)));
                Buffer.BlockCopy(outBuffer, 0, output, 0, copyBytes);
            }

            return ok;
        }
    }

    public void Dispose()
    {
        lock (_handleLock)
        {
            if (_disposed) return;
            _disposed = true;
            _moduleLoaded = false;
            _handle?.Dispose();
            _handle = null;
        }
    }

    internal static bool VerifyRyzenSmuSha256(ReadOnlySpan<byte> blob, out string actualHex)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(blob, digest);
        actualHex = Convert.ToHexString(digest);
        byte[] expectedBytes = Convert.FromHexString(ExpectedRyzenSmuSha256);
        return CryptographicOperations.FixedTimeEquals(digest, expectedBytes);
    }

    internal static bool HasReparsePointInPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        try
        {
            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return true;

            string rel = full[root.Length..].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string current = root;
            foreach (string seg in rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, seg);
                if ((Directory.Exists(current) || File.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        [In] byte[]? lpInBuffer,
        uint nInBufferSize,
        [Out] byte[]? lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}

/// <summary>
/// Strictly bounded Cezanne (Ryzen 7 5800H) SMU mailbox client over the signed PawnIO driver.
/// Allows ONLY <c>TctlTemp</c> (70-95 C), <c>StapmLimit</c> (15-45 W), <c>SlowLimit</c> (15-45 W),
/// and <c>FastLimit</c> (15-45 W), while permanently forbidding CO, VRM/PSI0 current, iGPU/FCLK clocks, and Skin Temp writes.
/// </summary>
public sealed class PawnIoSmuBridge : IDisposable
{
    // Verified Cezanne (Family 19h Model 50h / CPU_Cezanne = 13) MP1 mailbox registers
    public const uint CezanneMp1CmdAddr = 0x03B10528u;
    public const uint CezanneMp1RspAddr = 0x03B10564u;
    public const uint CezanneMp1ArgBase = 0x03B10998u;
    public const int SmuArgCount = 6;

    // Strictly allowlisted Cezanne MP1 SMU command IDs (ONLY these 4)
    public const uint CmdSetStapmLimit = 0x14u;
    public const uint CmdSetFastLimit = 0x15u;
    public const uint CmdSetSlowLimit = 0x16u;
    public const uint CmdSetTctlTemp = 0x19u;

    public const int MaxMailboxTimeoutMs = 50;
    public const string GlobalPciMutexName = @"Global\Access_PCI";

    private static readonly HashSet<uint> AllowedCezanneCommands = new()
    {
        CmdSetStapmLimit,
        CmdSetFastLimit,
        CmdSetSlowLimit,
        CmdSetTctlTemp
    };

    private static readonly HashSet<uint> AllowedCezanneRegisters = new()
    {
        CezanneMp1CmdAddr,
        CezanneMp1RspAddr,
        CezanneMp1ArgBase + 0u,
        CezanneMp1ArgBase + 4u,
        CezanneMp1ArgBase + 8u,
        CezanneMp1ArgBase + 12u,
        CezanneMp1ArgBase + 16u,
        CezanneMp1ArgBase + 20u
    };

    private readonly IPawnIoTransport _transport;
    private readonly bool _ownsTransport;
    private bool _disposed;

    public PawnIoSmuBridge(IPawnIoTransport? transport = null)
    {
        _transport = transport ?? new Win32PawnIoTransport();
        _ownsTransport = transport == null;
    }

    public PawnIoAvailability CheckAvailability()
    {
        bool installed = _transport.IsDriverInstalled();
        string? modulePath = _transport.FindTrustedRyzenSmuModulePath();
        bool moduleFound = modulePath != null;

        if (!installed)
        {
            return new PawnIoAvailability(
                DriverInstalled: false,
                ModuleAvailable: moduleFound,
                ModulePath: modulePath,
                DeviceAccessible: false,
                StatusSummary: "Not installed (driver-free powercfg mode)",
                InstallHint: $"PawnIO driver is not installed. Install signed PawnIO + RyzenSMU.bin into {Win32PawnIoTransport.TrustedInstallDirectory} ({Win32PawnIoTransport.InstallUrlHint}) for Cezanne SMU limits; running in driver-free powercfg.exe mode.");
        }

        if (!moduleFound)
        {
            return new PawnIoAvailability(
                DriverInstalled: true,
                ModuleAvailable: false,
                ModulePath: null,
                DeviceAccessible: false,
                StatusSummary: "RyzenSMU.bin missing (powercfg fallback)",
                InstallHint: $"PawnIO is installed, but signed RyzenSMU.bin was not found in {Win32PawnIoTransport.TrustedInstallDirectory}. Place official signed RyzenSMU.bin ({Win32PawnIoTransport.InstallUrlHint}) into {Win32PawnIoTransport.TrustedInstallDirectory}; running in driver-free powercfg.exe mode.");
        }

        if (_transport.IsModuleLoaded)
        {
            return new PawnIoAvailability(
                DriverInstalled: true,
                ModuleAvailable: true,
                ModulePath: modulePath,
                DeviceAccessible: true,
                StatusSummary: "PawnIO Ready (RyzenSMU)",
                InstallHint: "");
        }

        return new PawnIoAvailability(
            DriverInstalled: true,
            ModuleAvailable: true,
            ModulePath: modulePath,
            DeviceAccessible: true,
            StatusSummary: "PawnIO Installed (RyzenSMU staged)",
            InstallHint: "");
    }

    public static bool HasForbiddenSmuParameters(TuningValues tuning) =>
        tuning.CoAllEnabled
        || tuning.VrmMaxCurrentEnabled
        || tuning.VrmSocMaxCurrentEnabled
        || tuning.Psi0CurrentEnabled
        || tuning.MinGfxClkEnabled
        || tuning.MaxGfxClkEnabled
        || tuning.MinFclkEnabled
        || tuning.MaxFclkEnabled
        || tuning.ApuSkinTempEnabled
        || tuning.StapmTimeEnabled
        || tuning.SlowTimeEnabled;

    public bool TryApplyCezanneLimits(
        TuningValues rawTuning,
        out List<string> applied,
        out List<string> warnings)
    {
        applied = new List<string>();
        warnings = new List<string>();

        if (_disposed)
        {
            warnings.Add("PawnIO bridge is disposed.");
            return false;
        }

        var tuning = SafePowerCli.ClampTuning(rawTuning);

        if (HasForbiddenSmuParameters(rawTuning))
        {
            warnings.Add("Forbidden SMU parameters (CO, VRM/PSI0 current, iGPU/FCLK clocks, APU Skin Temp, boost timers) are permanently disabled and were skipped.");
        }

        bool anyAllowedEnabled = tuning.TctlTempEnabled
            || tuning.StapmLimitEnabled
            || tuning.SlowLimitEnabled
            || tuning.FastLimitEnabled;

        if (!anyAllowedEnabled)
            return true;

        if (!EnsureReadyForCezanne(out string? initHint))
        {
            if (!string.IsNullOrWhiteSpace(initHint))
                warnings.Add(initHint);
            return false;
        }

        var ops = new List<(string Label, uint Cmd, uint Arg)>();
        if (tuning.TctlTempEnabled)
        {
            int tempC = Math.Clamp(tuning.TctlTemp, SafePowerCli.MinTctlTempC, SafePowerCli.MaxTctlTempC);
            ops.Add(($"PawnIO Cezanne TctlTemp={tempC}°C (0x19)", CmdSetTctlTemp, (uint)tempC));
        }

        if (tuning.StapmLimitEnabled)
        {
            int mw = Math.Clamp(tuning.StapmLimit * 1000, SafePowerCli.MinPowerMw, SafePowerCli.MaxPowerMw);
            ops.Add(($"PawnIO Cezanne STAPM={mw}mW (0x14)", CmdSetStapmLimit, (uint)mw));
        }

        if (tuning.SlowLimitEnabled)
        {
            int mw = Math.Clamp(tuning.SlowLimit * 1000, SafePowerCli.MinPowerMw, SafePowerCli.MaxPowerMw);
            ops.Add(($"PawnIO Cezanne Slow={mw}mW (0x16)", CmdSetSlowLimit, (uint)mw));
        }

        if (tuning.FastLimitEnabled)
        {
            int mw = Math.Clamp(tuning.FastLimit * 1000, SafePowerCli.MinPowerMw, SafePowerCli.MaxPowerMw);
            ops.Add(($"PawnIO Cezanne Fast={mw}mW (0x15)", CmdSetFastLimit, (uint)mw));
        }

        bool anySucceeded = false;
        foreach (var (label, cmd, arg) in ops)
        {
            var status = SendCezanneMailboxCommand(cmd, arg);
            if (status == SmuMailboxStatus.Ok)
            {
                anySucceeded = true;
                applied.Add(label);
            }
            else
            {
                warnings.Add($"{label} failed ({status}).");
            }
        }

        return anySucceeded;
    }

    public bool TryRestoreCezanneDefaults(int tempC, int stapmMw, int slowMw, int fastMw, out string? warning)
    {
        warning = null;
        if (_disposed)
        {
            warning = "PawnIO bridge is disposed.";
            return false;
        }

        int clampedTemp = Math.Clamp(tempC, SafePowerCli.MinTctlTempC, SafePowerCli.MaxTctlTempC);
        int clampedFast = Math.Clamp(fastMw, SafePowerCli.MinPowerMw, SafePowerCli.MaxPowerMw);
        int clampedSlow = Math.Clamp(slowMw, SafePowerCli.MinPowerMw, clampedFast);
        int clampedStapm = Math.Clamp(stapmMw, SafePowerCli.MinPowerMw, clampedSlow);

        if (!EnsureReadyForCezanne(out string? initHint))
        {
            warning = initHint;
            return false;
        }

        var s1 = SendCezanneMailboxCommand(CmdSetTctlTemp, (uint)clampedTemp);
        var s2 = SendCezanneMailboxCommand(CmdSetStapmLimit, (uint)clampedStapm);
        var s3 = SendCezanneMailboxCommand(CmdSetSlowLimit, (uint)clampedSlow);
        var s4 = SendCezanneMailboxCommand(CmdSetFastLimit, (uint)clampedFast);

        if (s1 == SmuMailboxStatus.Ok && s2 == SmuMailboxStatus.Ok && s3 == SmuMailboxStatus.Ok && s4 == SmuMailboxStatus.Ok)
            return true;

        warning = $"PawnIO Cezanne restore incomplete (Tctl={s1}, STAPM={s2}, Slow={s3}, Fast={s4}).";
        return false;
    }

    /// <summary>
    /// Executes a single strictly allowlisted Cezanne MP1 SMU mailbox command under <c>Global\Access_PCI</c>
    /// using <see cref="Thread.Sleep(int)"/> with a 50 ms ceiling (never tight spin loops).
    /// </summary>
    public SmuMailboxStatus SendCezanneMailboxCommand(uint commandId, uint arg0)
    {
        if (_disposed || !_transport.IsModuleLoaded)
            return SmuMailboxStatus.Unavailable;

        if (!AllowedCezanneCommands.Contains(commandId))
            return SmuMailboxStatus.RejectedForbidden;

        if (commandId == CmdSetTctlTemp)
        {
            if (arg0 < SafePowerCli.MinTctlTempC || arg0 > SafePowerCli.MaxTctlTempC)
                return SmuMailboxStatus.RejectedForbidden;
        }
        else
        {
            if (arg0 < SafePowerCli.MinPowerMw || arg0 > SafePowerCli.MaxPowerMw)
                return SmuMailboxStatus.RejectedForbidden;
        }

        Mutex? pciMutex = null;
        bool acquired = false;
        try
        {
            try
            {
                pciMutex = new Mutex(false, GlobalPciMutexName);
                try
                {
                    acquired = pciMutex.WaitOne(2000);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }
            }
            catch (UnauthorizedAccessException)
            {
                return SmuMailboxStatus.AccessDenied;
            }

            if (!acquired)
                return SmuMailboxStatus.MutexTimeout;

            if (!WaitMailboxReady(CezanneMp1RspAddr, out uint readyStatus))
                return readyStatus == 0 ? SmuMailboxStatus.CmdRejectedBusy : SmuMailboxStatus.Failed;

            if (!WriteAllowedSmuRegister(CezanneMp1RspAddr, 0))
                return SmuMailboxStatus.Failed;

            for (uint i = 0; i < SmuArgCount; i++)
            {
                uint val = i == 0 ? arg0 : 0u;
                if (!WriteAllowedSmuRegister(CezanneMp1ArgBase + (i * 4u), val))
                    return SmuMailboxStatus.Failed;
            }

            if (!WriteAllowedSmuRegister(CezanneMp1CmdAddr, commandId))
                return SmuMailboxStatus.Failed;

            if (!WaitMailboxReady(CezanneMp1RspAddr, out uint responseStatus))
                return SmuMailboxStatus.Timeout;

            return responseStatus switch
            {
                (uint)SmuMailboxStatus.Ok => SmuMailboxStatus.Ok,
                (uint)SmuMailboxStatus.CmdRejectedBusy => SmuMailboxStatus.CmdRejectedBusy,
                (uint)SmuMailboxStatus.CmdRejectedPrereq => SmuMailboxStatus.CmdRejectedPrereq,
                (uint)SmuMailboxStatus.UnknownCmd => SmuMailboxStatus.UnknownCmd,
                (uint)SmuMailboxStatus.Failed => SmuMailboxStatus.Failed,
                _ => SmuMailboxStatus.Failed
            };
        }
        finally
        {
            if (acquired && pciMutex != null)
            {
                try { pciMutex.ReleaseMutex(); } catch { }
            }
            pciMutex?.Dispose();
        }
    }

    private bool EnsureReadyForCezanne(out string? hintOrError)
    {
        hintOrError = null;

        if (!_transport.IsModuleLoaded)
        {
            var avail = CheckAvailability();
            if (!avail.DriverInstalled || !avail.ModuleAvailable || string.IsNullOrEmpty(avail.ModulePath))
            {
                hintOrError = avail.InstallHint;
                return false;
            }

            var openStatus = _transport.OpenAndLoadModule(avail.ModulePath, out string detail);
            if (openStatus != PawnIoOpenStatus.Ok)
            {
                hintOrError = openStatus switch
                {
                    PawnIoOpenStatus.NotInstalled => avail.InstallHint,
                    PawnIoOpenStatus.AccessDenied => "PawnIO requires Administrator privileges; applied driver-free powercfg.exe mode only.",
                    _ => $"{detail} Falling back to driver-free powercfg.exe mode."
                };
                return false;
            }
        }

        ulong[] codeNameOut = new ulong[1];
        if (!_transport.Execute("ioctl_get_code_name", null, codeNameOut))
        {
            hintOrError = "PawnIO ioctl_get_code_name failed; skipped SMU writes.";
            return false;
        }

        var detected = (RyzenCodeName)(int)codeNameOut[0];
        if (detected != RyzenCodeName.Cezanne)
        {
            hintOrError = $"SMU mailbox writes restricted strictly to Cezanne (Ryzen 7 5800H); detected {detected}. Falling back to powercfg.exe.";
            return false;
        }

        return true;
    }

    private bool WaitMailboxReady(uint rspAddr, out uint status)
    {
        status = 0;
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (!ReadAllowedSmuRegister(rspAddr, out status))
                return false;

            if (status != 0)
                return true;

            if (sw.ElapsedMilliseconds >= MaxMailboxTimeoutMs)
                return false;

            Thread.Sleep(1);
        }
    }

    private bool ReadAllowedSmuRegister(uint regAddr, out uint value)
    {
        value = 0;
        if (!AllowedCezanneRegisters.Contains(regAddr))
            return false;

        ulong[] outBuf = new ulong[1];
        if (!_transport.Execute("ioctl_read_smu_register", new ulong[] { regAddr }, outBuf))
            return false;

        value = (uint)outBuf[0];
        return true;
    }

    private bool WriteAllowedSmuRegister(uint regAddr, uint value)
    {
        if (!AllowedCezanneRegisters.Contains(regAddr))
            return false;

        return _transport.Execute("ioctl_write_smu_register", new ulong[] { regAddr, value }, null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsTransport)
        {
            _transport.Dispose();
        }
    }
}
