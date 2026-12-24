using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RyzenPulse.Tests.Infrastructure;

public static class PowerCfgHelper
{
    private static string PowerCfgExe =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "powercfg.exe");

    public static (int MinAc, int MinDc, int MaxAc, int MaxDc) ReadCurrentMinMax()
    {
        string output = RunPowerCfg("/q", "SCHEME_CURRENT", "SUB_PROCESSOR");
        var (minAc, minDc) = ParseAcDc(output, "893dee8e-2bef-41e0-89c6-b55d0929964c");
        var (maxAc, maxDc) = ParseAcDc(output, "bc5038f7-23e0-4960-96da-33abaf5935ec");
        return (minAc, minDc, maxAc, maxDc);
    }

    public static void RestoreMinMax(int minAc, int minDc, int maxAc, int maxDc)
    {
        RunPowerCfg("/setacvalueindex", "SCHEME_CURRENT", "SUB_PROCESSOR", "PROCTHROTTLEMIN", minAc.ToString(CultureInfo.InvariantCulture));
        RunPowerCfg("/setdcvalueindex", "SCHEME_CURRENT", "SUB_PROCESSOR", "PROCTHROTTLEMIN", minDc.ToString(CultureInfo.InvariantCulture));
        RunPowerCfg("/setacvalueindex", "SCHEME_CURRENT", "SUB_PROCESSOR", "PROCTHROTTLEMAX", maxAc.ToString(CultureInfo.InvariantCulture));
        RunPowerCfg("/setdcvalueindex", "SCHEME_CURRENT", "SUB_PROCESSOR", "PROCTHROTTLEMAX", maxDc.ToString(CultureInfo.InvariantCulture));
        RunPowerCfg("/setactive", "SCHEME_CURRENT");
    }

    private static (int Ac, int Dc) ParseAcDc(string output, string guid)
    {
        int idx = output.IndexOf(guid, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) throw new InvalidOperationException($"GUID {guid} not found in powercfg output.");

        string tail = output[idx..];
        int nextSetting = tail.IndexOf("Power Setting GUID:", 20, StringComparison.OrdinalIgnoreCase);
        int end = nextSetting > 0 ? nextSetting : tail.Length;
        string block = tail[..end];

        var matches = Regex.Matches(block, @"0x([0-9a-fA-F]{8})");
        if (matches.Count < 2) throw new InvalidOperationException($"AC/DC hex values not found for {guid}.");

        int ac = int.Parse(matches[^2].Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int dc = int.Parse(matches[^1].Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (ac, dc);
    }

    private static string RunPowerCfg(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = PowerCfgExe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(5000);
        return stdout;
    }
}
