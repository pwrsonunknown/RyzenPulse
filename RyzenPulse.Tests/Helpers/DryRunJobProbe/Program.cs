using System.Runtime.InteropServices;
using RyzenPulse.Backend;

// Runs SafePowerCli in DryRun=true inside a dedicated Win32 Job Object to detect
// ANY spawned child processes (including powercfg.exe) at the kernel level.

IntPtr job = CreateJobObject(IntPtr.Zero, null);
if (job == IntPtr.Zero)
{
    Console.Error.WriteLine($"CreateJobObject failed: {Marshal.GetLastWin32Error()}");
    return 2;
}

if (!AssignProcessToJobObject(job, GetCurrentProcess()))
{
    Console.Error.WriteLine($"AssignProcessToJobObject failed: {Marshal.GetLastWin32Error()}");
    CloseHandle(job);
    return 3;
}

var before = QueryAccounting(job);

using var cli = new SafePowerCli(dryRun: true);
var aggressiveTuning = new TuningValues
{
    TctlTempEnabled = true,
    TctlTemp = 95,
    StapmLimitEnabled = true,
    StapmLimit = 45,
    FastLimitEnabled = true,
    FastLimit = 45,
    SlowLimitEnabled = true,
    SlowLimit = 45,
    ApuSkinTempEnabled = true,
    ApuSkinTemp = 50,
    PowerProfile = "max_performance"
};

var result = cli.ApplyTuning(aggressiveTuning);
var afterApply = QueryAccounting(job);

if (args.Contains("--include-scheme-query"))
{
    cli.GetActivePowerScheme();
}
var afterAll = QueryAccounting(job);

cli.CleanupOnExit();
var afterCleanup = QueryAccounting(job);

CloseHandle(job);

uint spawnedDuringApply = afterApply.TotalProcesses - before.TotalProcesses;
uint spawnedDuringQuery = afterAll.TotalProcesses - afterApply.TotalProcesses;
uint spawnedDuringCleanup = afterCleanup.TotalProcesses - afterAll.TotalProcesses;

Console.WriteLine($"APPLY_SPAWNED={spawnedDuringApply}");
Console.WriteLine($"QUERY_SPAWNED={spawnedDuringQuery}");
Console.WriteLine($"CLEANUP_SPAWNED={spawnedDuringCleanup}");
Console.WriteLine($"SUCCESS={result.Success}");
Console.WriteLine($"APPLIED_COUNT={result.Applied.Count}");
Console.WriteLine($"MESSAGE={result.Message}");
return 0;

static JOBOBJECT_BASIC_ACCOUNTING_INFORMATION QueryAccounting(IntPtr jobHandle)
{
    int size = Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>();
    if (!QueryInformationJobObject(jobHandle, 1, out var info, (uint)size, out _))
    {
        throw new InvalidOperationException($"QueryInformationJobObject failed: {Marshal.GetLastWin32Error()}");
    }
    return info;
}

[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

[DllImport("kernel32.dll")]
static extern IntPtr GetCurrentProcess();

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool QueryInformationJobObject(
    IntPtr hJob,
    int jobObjectInformationClass,
    out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION lpJobObjectInformation,
    uint cbJobObjectInformationLength,
    out uint lpReturnLength);

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool CloseHandle(IntPtr hObject);

[StructLayout(LayoutKind.Sequential)]
struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
{
    public long TotalUserTime;
    public long TotalKernelTime;
    public long ThisPeriodTotalUserTime;
    public long ThisPeriodTotalKernelTime;
    public uint TotalPageFaultCount;
    public uint TotalProcesses;
    public uint ActiveProcesses;
    public uint TotalTerminatedProcesses;
}
