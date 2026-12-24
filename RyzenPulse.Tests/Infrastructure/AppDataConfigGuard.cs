using System.Security.Cryptography;

namespace RyzenPulse.Tests.Infrastructure;

[CollectionDefinition("SequentialBackend", DisableParallelization = true)]
public sealed class SequentialBackendCollection { }

/// <summary>
/// Preserves the portable Data\config.json across untrusted SettingsManager tests
/// and cleans up any test-created backup/temp files on disposal.
/// </summary>
public sealed class AppDataConfigGuard : IDisposable
{
    public string ConfigDir { get; }
    public string ConfigPath { get; }
    private readonly bool _dirExistedOriginally;
    private readonly bool _existedOriginally;
    private readonly byte[]? _originalBytes;
    private readonly HashSet<string> _preExistingFiles;

    public AppDataConfigGuard()
    {
        ConfigDir = Path.Combine(AppContext.BaseDirectory, "Data");
        ConfigPath = Path.Combine(ConfigDir, "config.json");

        _dirExistedOriginally = Directory.Exists(ConfigDir);
        _preExistingFiles = _dirExistedOriginally
            ? new HashSet<string>(Directory.GetFiles(ConfigDir), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _existedOriginally = File.Exists(ConfigPath);
        if (_existedOriginally)
        {
            _originalBytes = File.ReadAllBytes(ConfigPath);
        }
    }

    public void WriteRawConfig(string content)
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(ConfigPath, content);
    }

    public void WriteRawBytes(byte[] bytes)
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllBytes(ConfigPath, bytes);
    }

    public void DeleteConfig()
    {
        if (File.Exists(ConfigPath))
            File.Delete(ConfigPath);
    }

    public void Dispose()
    {
        try
        {
            if (_existedOriginally && _originalBytes != null)
            {
                Directory.CreateDirectory(ConfigDir);
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        File.WriteAllBytes(ConfigPath, _originalBytes);
                        break;
                    }
                    catch (IOException)
                    {
                        Thread.Sleep(50);
                    }
                }
            }
            else if (File.Exists(ConfigPath))
            {
                File.Delete(ConfigPath);
            }

            if (Directory.Exists(ConfigDir))
            {
                foreach (string file in Directory.GetFiles(ConfigDir))
                {
                    if (!_preExistingFiles.Contains(file) &&
                        !string.Equals(file, ConfigPath, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }

                if (!_dirExistedOriginally &&
                    Directory.GetFileSystemEntries(ConfigDir).Length == 0)
                {
                    try { Directory.Delete(ConfigDir, false); } catch { }
                }
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
