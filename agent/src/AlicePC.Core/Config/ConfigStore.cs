using System.Globalization;
using System.Text;
using System.Text.Json;
using AlicePC.SystemIntegration;

namespace AlicePC.Config;

/// <summary>Loads/saves %ProgramData%\SmartPC\config.json atomically (v0.5.0; a clean install under a new AppId — no
/// migration from AlicePC 0.4.x, the legacy %ProgramData%\AlicePC is not touched). Service is the writer; tray only
/// reads as fallback.</summary>
public sealed class ConfigStore
{
    public const string ConfigFileName = "config.json";

    public ConfigStore(string dataDirectory)
    {
        DataDirectory = dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory));
    }

    public string DataDirectory { get; }

    public string ConfigPath => Path.Combine(DataDirectory, ConfigFileName);

    public string LogsDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>Ensures the data and logs directories exist (creating them when possible).</summary>
    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    /// <summary>
    /// Loads config.json; creates defaults when the file is missing. Corrupt files are backed up
    /// (config.json.bad-&lt;timestamp&gt;) and replaced with defaults instead of crashing the service.
    /// </summary>
    public AgentConfig LoadOrCreate(Func<string?>? detectMac, ILogger? log, out bool created)
    {
        EnsureDirectories();
        if (!File.Exists(ConfigPath))
        {
            created = true;
            var fresh = AgentConfig.CreateDefault(SafeDetectMac(detectMac, log));
            Save(fresh);
            log?.Info($"CONFIG created path={ConfigPath}");
            return fresh;
        }

        try
        {
            var json = File.ReadAllText(ConfigPath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<AgentConfig>(json, ConfigJson.Options);
            var normalized = ConfigNormalizer.Normalize(parsed, strict: false);
            foreach (var warning in normalized.Warnings)
            {
                log?.Warn($"CONFIG {warning}");
            }

            if (normalized.Warnings.Count > 0)
            {
                Save(normalized.Config);
            }

            created = false;
            return normalized.Config;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            created = true;
            log?.Error($"CONFIG load failed ({ex.GetType().Name}: {ex.Message}); recreating defaults");
            TryBackupCorrupt();
            var fresh = AgentConfig.CreateDefault(SafeDetectMac(detectMac, log));
            Save(fresh);
            return fresh;
        }
    }

    /// <summary>Reads and normalizes config.json without creating or modifying anything. For tray fallback.</summary>
    public bool TryRead(out AgentConfig? config)
    {
        config = null;
        try
        {
            if (!File.Exists(ConfigPath))
            {
                return false;
            }

            var json = File.ReadAllText(ConfigPath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<AgentConfig>(json, ConfigJson.Options);
            config = ConfigNormalizer.Normalize(parsed, strict: false).Config;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Save(AgentConfig config)
    {
        Directory.CreateDirectory(DataDirectory);
        var json = JsonSerializer.Serialize(config, ConfigJson.Options) + Environment.NewLine;
        var tmp = Path.Combine(DataDirectory, $".config.json.tmp-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, ConfigPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
                // best effort cleanup
            }
        }
    }

    private static string? SafeDetectMac(Func<string?>? detectMac, ILogger? log)
    {
        try
        {
            return detectMac?.Invoke();
        }
        catch (Exception ex)
        {
            log?.Warn($"MAC auto-detect failed: {ex.Message}");
            return null;
        }
    }

    private void TryBackupCorrupt()
    {
        try
        {
            var backup = Path.Combine(
                DataDirectory,
                $"config.json.bad-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.json");
            File.Move(ConfigPath, backup, overwrite: false);
        }
        catch
        {
            try
            {
                File.Copy(ConfigPath, ConfigPath + ".bad", overwrite: true);
            }
            catch
            {
                // best effort
            }
        }
    }
}
