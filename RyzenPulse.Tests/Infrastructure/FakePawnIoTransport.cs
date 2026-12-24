using System.Collections.Concurrent;
using RyzenPulse.Backend;

namespace RyzenPulse.Tests.Infrastructure;

public sealed record PawnIoMailboxCall(uint CommandId, uint Arg0, DateTimeOffset Timestamp);

/// <summary>
/// Thread-safe simulated <see cref="IPawnIoTransport"/> emulating the signed PawnIO
/// <c>RyzenSMU.bin</c> kernel interface without touching real MSR/SMU registers or requiring elevation.
/// </summary>
public sealed class FakePawnIoTransport : IPawnIoTransport
{
    private readonly ConcurrentDictionary<uint, uint> _registers = new();
    private readonly ConcurrentQueue<PawnIoMailboxCall> _mailboxCalls = new();
    private readonly ConcurrentQueue<string> _overlaps = new();
    private readonly ConcurrentQueue<string> _executeLog = new();

    private int _delayMs;
    private int _inFlightMailbox;
    private int _openCallCount;
    private int _executeCallCount;
    private volatile bool _loaded;
    private volatile bool _disposed;

    public bool DriverInstalled { get; set; } = true;
    public string? ModulePath { get; set; } = @"C:\Program Files\PawnIO\RyzenSMU.bin";
    public PawnIoOpenStatus OpenStatus { get; set; } = PawnIoOpenStatus.Ok;
    public RyzenCodeName CodeName { get; set; } = RyzenCodeName.Cezanne;
    public SmuMailboxStatus MailboxResponseStatus { get; set; } = SmuMailboxStatus.Ok;
    public bool HangMailboxAtBusy { get; set; }
    public bool PreCmdBusy { get; set; }
    public bool TrackOverlap { get; set; } = true;
    public Exception? ThrowOnExecute { get; set; }
    public string? LoadedModulePath { get; private set; }

    public int OpenCallCount => Volatile.Read(ref _openCallCount);
    public int ExecuteCallCount => Volatile.Read(ref _executeCallCount);
    public bool Disposed => _disposed;
    public bool IsModuleLoaded => !_disposed && _loaded;

    public FakePawnIoTransport(int delayMs = 0, bool trackOverlap = true)
    {
        _delayMs = delayMs;
        TrackOverlap = trackOverlap;
        _registers[PawnIoSmuBridge.CezanneMp1RspAddr] = (uint)SmuMailboxStatus.Ok;
    }

    public void SetDelayMs(int delayMs) => Volatile.Write(ref _delayMs, Math.Max(0, delayMs));

    public void PreLoadAsCezanneReady()
    {
        _loaded = true;
        LoadedModulePath = ModulePath;
        _registers[PawnIoSmuBridge.CezanneMp1RspAddr] = (uint)SmuMailboxStatus.Ok;
    }

    public PawnIoMailboxCall[] ReadMailboxCalls() => _mailboxCalls.ToArray();
    public string[] ReadOverlaps() => _overlaps.ToArray();
    public string[] ReadExecuteLog() => _executeLog.ToArray();

    public void ClearLogs()
    {
        while (_mailboxCalls.TryDequeue(out _)) { }
        while (_overlaps.TryDequeue(out _)) { }
        while (_executeLog.TryDequeue(out _)) { }
    }

    public bool IsDriverInstalled() => DriverInstalled;

    public string? FindTrustedRyzenSmuModulePath() => ModulePath;

    public PawnIoOpenStatus OpenAndLoadModule(string modulePath, out string detail)
    {
        Interlocked.Increment(ref _openCallCount);
        if (OpenStatus != PawnIoOpenStatus.Ok)
        {
            detail = $"Simulated OpenAndLoadModule failure: {OpenStatus}";
            return OpenStatus;
        }

        _loaded = true;
        LoadedModulePath = modulePath;
        _registers[PawnIoSmuBridge.CezanneMp1RspAddr] = PreCmdBusy ? 0u : (uint)SmuMailboxStatus.Ok;
        detail = "Loaded (simulated)";
        return PawnIoOpenStatus.Ok;
    }

    public bool Execute(string functionName, ulong[]? input, ulong[]? output)
    {
        Interlocked.Increment(ref _executeCallCount);
        _executeLog.Enqueue(functionName);

        if (ThrowOnExecute != null)
            throw ThrowOnExecute;

        if (_disposed || !_loaded)
            return false;

        switch (functionName)
        {
            case "ioctl_get_code_name":
                if (output is { Length: >= 1 })
                {
                    output[0] = (ulong)(int)CodeName;
                    return true;
                }
                return false;

            case "ioctl_read_smu_register":
                if (input is not { Length: >= 1 } || output is not { Length: >= 1 })
                    return false;

                uint readAddr = (uint)input[0];
                if (readAddr == PawnIoSmuBridge.CezanneMp1RspAddr && PreCmdBusy)
                {
                    output[0] = 0;
                    return true;
                }

                output[0] = _registers.TryGetValue(readAddr, out uint regVal) ? regVal : 0u;
                return true;

            case "ioctl_write_smu_register":
                if (input is not { Length: >= 2 })
                    return false;

                uint writeAddr = (uint)input[0];
                uint writeVal = (uint)input[1];
                _registers[writeAddr] = writeVal;

                if (writeAddr == PawnIoSmuBridge.CezanneMp1CmdAddr)
                {
                    int concurrent = Interlocked.Increment(ref _inFlightMailbox);
                    try
                    {
                        if (TrackOverlap && concurrent > 1)
                        {
                            _overlaps.Enqueue(
                                $"Concurrent PawnIO SMU mailbox execution detected (count={concurrent}, cmd=0x{writeVal:X2}, tid={Environment.CurrentManagedThreadId})");
                        }

                        int delay = Volatile.Read(ref _delayMs);
                        if (delay > 0)
                            Thread.Sleep(delay);

                        uint arg0 = _registers.TryGetValue(PawnIoSmuBridge.CezanneMp1ArgBase, out uint a0) ? a0 : 0u;
                        _mailboxCalls.Enqueue(new PawnIoMailboxCall(writeVal, arg0, DateTimeOffset.UtcNow));

                        if (HangMailboxAtBusy)
                        {
                            _registers[PawnIoSmuBridge.CezanneMp1RspAddr] = 0u;
                        }
                        else
                        {
                            _registers[PawnIoSmuBridge.CezanneMp1RspAddr] = (uint)MailboxResponseStatus;
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _inFlightMailbox);
                    }
                }
                return true;

            default:
                return false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _loaded = false;
    }
}
