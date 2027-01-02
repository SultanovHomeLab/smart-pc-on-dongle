using System.Globalization;
using System.Reflection;
using System.Text;

namespace AlicePC.SystemIntegration;

public interface ILogger
{
    void Debug(string message);
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}

/// <summary>v0.7.14 (review m2): optional strict INFO write for lines that must be persisted before a protocol
/// action (the dongle journal ACK). <see cref="TryInfo"/> returns false when the line was NOT written (disk full, ACL,
/// ...). A logger that does not implement this interface cannot report a failure; callers then fall back to
/// <see cref="ILogger.Info"/> (the pre-review behaviour).</summary>
public interface ITryLogger
{
    bool TryInfo(string message);
}

public sealed class NullLogger : ILogger
{
    public static readonly NullLogger Instance = new();

    public void Debug(string message)
    {
    }

    public void Info(string message)
    {
    }

    public void Warn(string message)
    {
    }

    public void Error(string message)
    {
    }
}

public sealed class ConsoleLogger : ILogger, ITryLogger
{
    private readonly object _lock = new();
    private readonly bool _includeDebug;

    public ConsoleLogger(bool includeDebug = false)
    {
        _includeDebug = includeDebug;
    }

    public void Debug(string message)
    {
        if (_includeDebug)
        {
            Write("DEBUG", message);
        }
    }

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message) => Write("ERROR", message);

    /// <summary>v0.7.14 (review m2): strict INFO — false when the console write failed (no console attached).</summary>
    public bool TryInfo(string message) => Write("INFO", message);

    private bool Write(string level, string message)
    {
        lock (_lock)
        {
            try
            {
                Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}");
                return true;
            }
            catch
            {
                // no console attached
                return false;
            }
        }
    }
}

public sealed class CompositeLogger : ILogger, ITryLogger
{
    private readonly ILogger[] _loggers;

    public CompositeLogger(params ILogger[] loggers)
    {
        _loggers = loggers ?? Array.Empty<ILogger>();
    }

    public void Debug(string message)
    {
        foreach (var logger in _loggers)
        {
            logger.Debug(message);
        }
    }

    public void Info(string message)
    {
        foreach (var logger in _loggers)
        {
            logger.Info(message);
        }
    }

    public void Warn(string message)
    {
        foreach (var logger in _loggers)
        {
            logger.Warn(message);
        }
    }

    public void Error(string message)
    {
        foreach (var logger in _loggers)
        {
            logger.Error(message);
        }
    }

    /// <summary>v0.7.14 (review m2): strict INFO — true only when every part that can report a failure
    /// succeeded; a part that is not an <see cref="ITryLogger"/> is written best-effort (Info) and cannot fail the result
    /// (an exception from it still counts as a failure).</summary>
    public bool TryInfo(string message)
    {
        var ok = true;
        foreach (var logger in _loggers)
        {
            if (logger is ITryLogger strict)
            {
                if (!strict.TryInfo(message))
                {
                    ok = false;
                }
            }
            else
            {
                try
                {
                    logger.Info(message);
                }
                catch
                {
                    ok = false;
                }
            }
        }

        return ok;
    }
}

/// <summary>
/// Thread-safe file logger with size-based rotation. Current file: &lt;name&gt;.log; backups:
/// &lt;base&gt;.1.log .. &lt;base&gt;.N.log. Logging failures never crash the caller.
/// </summary>
public sealed class FileLogger : ILogger, ITryLogger
{
    private readonly object _lock = new();
    private readonly string _path;
    private readonly string _baseName;
    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly int _maxBackups;
    private readonly bool _includeDebug;

    public FileLogger(string path, long maxBytes = 5 * 1024 * 1024, int maxBackups = 5, bool includeDebug = true)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _baseName = Path.GetFileNameWithoutExtension(path);
        _directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        _maxBytes = Math.Max(1024, maxBytes);
        _maxBackups = Math.Max(0, maxBackups);
        _includeDebug = includeDebug;
    }

    public string FilePath => _path;

    public void Debug(string message)
    {
        if (_includeDebug)
        {
            Write("DEBUG", message);
        }
    }

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message) => Write("ERROR", message);

    /// <summary>v0.7.14 (review m2): strict INFO — returns false when the line was NOT written (the regular
    /// Info swallows the error so a logger never takes the service down; this method makes the failure observable for
    /// callers that must not continue — e.g. the dongle journal ACK waits for a successful write).</summary>
    public bool TryInfo(string message) => Write("INFO", message);

    private bool Write(string level, string message)
    {
        // Strip CR/LF and other control characters (ESC/ANSI sequences from dongle debug lines) so every record
        // stays a single plain-text line; tabs are kept. This is log hygiene only, not protocol filtering.
        var raw = message ?? string.Empty;
        var chars = new char[raw.Length];
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            chars[i] = ch == '\t' ? '\t' : (ch < 0x20 || ch == 0x7F) ? ' ' : ch;
        }

        var clean = new string(chars);
        if (clean.Length > 4000)
        {
            clean = clean[..4000] + "...";
        }

        var line = $"{DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)} [{level}] {clean}{Environment.NewLine}";
        var bytes = Encoding.UTF8.GetByteCount(line);

        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                RotateIfNeeded(bytes);
                File.AppendAllText(_path, line, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                return true;
            }
            catch
            {
                // A logger must never take the service down (e.g. disk full or ACL issue).
                return false;
            }
        }
    }

    private void RotateIfNeeded(long incomingBytes)
    {
        var info = new FileInfo(_path);
        if (!info.Exists || info.Length + incomingBytes <= _maxBytes)
        {
            return;
        }

        if (_maxBackups == 0)
        {
            File.Delete(_path);
            return;
        }

        var oldest = BackupPath(_maxBackups);
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var i = _maxBackups - 1; i >= 1; i--)
        {
            var from = BackupPath(i);
            var to = BackupPath(i + 1);
            if (File.Exists(from))
            {
                File.Move(from, to, overwrite: true);
            }
        }

        File.Move(_path, BackupPath(1), overwrite: true);
    }

    private string BackupPath(int index) => Path.Combine(_directory, $"{_baseName}.{index}.log");

    public IEnumerable<string> GetFiles()
    {
        yield return _path;
        for (var i = 1; i <= _maxBackups; i++)
        {
            yield return BackupPath(i);
        }
    }
}

public static class BuildInfo
{
    /// <summary>Product version from the assembly informational version (without "+metadata").</summary>
    public static string Version { get; } = ResolveVersion();

    public static string FullVersion { get; } = ResolveFullVersion();

    // v0.5.0: brand/manufacturer "Home Lab", device "Smart PC On Dongle", program "Smart PC".
    public const string ProductName = "Smart PC";

    private static string ResolveVersion()
    {
        var full = ResolveFullVersion();
        var plus = full.IndexOf('+');
        return plus > 0 ? full[..plus] : full;
    }

    private static string ResolveFullVersion()
    {
        try
        {
            var assembly = typeof(BuildInfo).Assembly;
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                return informational.Trim();
            }

            return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }
        catch
        {
            return "0.0.0";
        }
    }
}

public static class AppPaths
{
    /// <summary>v0.5.0: %ProgramData%\SmartPC. Since 0.5.0 the product is a clean install under a new AppId: there is
    /// no migration from AlicePC 0.4.x — the legacy %ProgramData%\AlicePC (if still present) is neither copied nor
    /// touched by the installer/deinstaller, and the agent never reads or writes the old directory.</summary>
    public const string ProductDirectoryName = "SmartPC";

    /// <summary>%ProgramData%\SmartPC — the real data directory used by the service.</summary>
    public static string DefaultDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), ProductDirectoryName);

    public static string DefaultLogsDirectory => Path.Combine(DefaultDataDirectory, "logs");

    /// <summary>Fallback for the tray log when ProgramData is not writable.</summary>
    public static string TrayFallbackLogsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ProductDirectoryName, "logs");

    public static string ConfigPath(string dataDirectory) => Path.Combine(dataDirectory, "config.json");

    public static string LogsDirectory(string dataDirectory) => Path.Combine(dataDirectory, "logs");
}
