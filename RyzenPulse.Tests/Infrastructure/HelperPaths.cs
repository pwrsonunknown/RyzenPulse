using System.Diagnostics;

namespace RyzenPulse.Tests.Infrastructure;

public static class HelperPaths
{
    private static string FindHelperExe(string folderName, string exeName)
    {
        string baseDir = AppContext.BaseDirectory;
        string copied = Path.Combine(baseDir, "Helpers", folderName, exeName);
        if (File.Exists(copied)) return copied;

        // Fallback walk up to RyzenPulse.Tests root
        var dir = new DirectoryInfo(baseDir);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "Helpers", folderName, "bin", "Debug", "net9.0", exeName);
            if (File.Exists(candidate)) return candidate;
            string winCandidate = Path.Combine(dir.FullName, "Helpers", folderName, "bin", "Debug", "net9.0-windows", exeName);
            if (File.Exists(winCandidate)) return winCandidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Test helper '{exeName}' for '{folderName}' not found.");
    }

    public static string VgcSimExe => FindHelperExe("AntiCheatSimVgc", "vgc.exe");
    public static string FaceitSimExe => FindHelperExe("AntiCheatSimFaceit", "faceit.exe");
    public static string DryRunJobProbeExe => FindHelperExe("DryRunJobProbe", "DryRunJobProbe.exe");
}

public sealed class SimulatedProcessScope : IDisposable
{
    private readonly Process _process;
    private readonly string _readyFile;

    public int ProcessId => _process.Id;
    public string ProcessName => _process.ProcessName;

    public SimulatedProcessScope(string exePath)
    {
        _readyFile = Path.Combine(Path.GetTempPath(), $"rp_proc_{Guid.NewGuid():N}.ready");
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(_readyFile);

        _process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exePath}");

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(_readyFile) && !_process.HasExited && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(25);
        }

        if (_process.HasExited)
        {
            string err = _process.StandardError.ReadToEnd();
            throw new InvalidOperationException($"Simulated process {exePath} exited early ({_process.ExitCode}): {err}");
        }

        if (!File.Exists(_readyFile))
        {
            throw new TimeoutException($"Simulated process {exePath} did not signal readiness in time.");
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                try { _process.StandardInput.Close(); } catch { }
                if (!_process.WaitForExit(1000))
                {
                    _process.Kill(true);
                    _process.WaitForExit(2000);
                }
            }
        }
        catch { }
        finally
        {
            _process.Dispose();
            try { if (File.Exists(_readyFile)) File.Delete(_readyFile); } catch { }
        }
    }
}
