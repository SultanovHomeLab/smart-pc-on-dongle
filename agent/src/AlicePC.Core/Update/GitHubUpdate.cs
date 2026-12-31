using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AlicePC.SystemIntegration;

namespace AlicePC.Update;

/// <summary>
/// v0.7.7 (; user decisions 31.12 11:04–11:20): the GitHub repository is the single source of updates for
/// both the agent and the dongle firmware. All owner/repo/branch/feed paths live here — one place to change when
/// the repository moves. The repository serves two small JSON feeds from the raw host over HTTPS:
///   updates/firmware.json — the firmware release manifest, schema v1 (the same shape as smartpc-manifest.json),
///     with absolute https:// URLs into the same repository (app_url — the app-only OTA image, full_url/segments —
///     the full image for the board flasher);
///   updates/agent.json    — the agent release feed: schemaVersion, version, notes?, setup_url/setup_size/
///     setup_sha256, exe_url/exe_size/exe_sha256 (the exe_* trio is optional but must be complete when present).
/// Binaries live under releases/… in the same repository. Only HTTPS is ever fetched (FirmwareHttp).
/// </summary>
public static class GitHubUpdateFeed
{
    // Final repository: SultanovHomeLab/smart-pc-on-dongle. One place — change here only.
    public const string Owner = "SultanovHomeLab";
    public const string Repository = "smart-pc-on-dongle";
    public const string Branch = "main";

    /// <summary>raw.githubusercontent.com base for the repository/branch; feeds and binaries are addressed from here.</summary>
    public const string RawBaseUrl = "https://raw.githubusercontent.com/" + Owner + "/" + Repository + "/" + Branch + "/";

    public const string FirmwareFeedPath = "updates/firmware.json";
    public const string AgentFeedPath = "updates/agent.json";
    public const string FirmwareFeedUrl = RawBaseUrl + FirmwareFeedPath;
    public const string AgentFeedUrl = RawBaseUrl + AgentFeedPath;

    /// <summary>The agent feed is a few hundred bytes; 64 KiB is a hard cap (the firmware feed uses the manifest cap).</summary>
    public const int MaxAgentFeedBytes = 64 * 1024;

    /// <summary>Per-feed fetch timeout of the background check (the two feeds are fetched in parallel).</summary>
    public static readonly TimeSpan FeedTimeout = TimeSpan.FromSeconds(8);

    public static string UserAgent => "SmartPC/" + BuildInfo.Version;

    /// <summary>Firmware source: the config key update.source is an override (https URL or a local manifest/release
    /// folder); empty/whitespace means the GitHub firmware feed. Since 0.7.7 the value is not edited in the UI.</summary>
    public static string ResolveFirmwareSource(string? overrideSource)
    {
        var trimmed = (overrideSource ?? string.Empty).Trim();
        return trimmed.Length == 0 ? FirmwareFeedUrl : trimmed;
    }
}

/// <summary>One entry of updates/agent.json (schema v1): the newest published agent build.</summary>
public sealed class AgentUpdateInfo
{
    public int SchemaVersion { get; set; } = 1;
    public string Version { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public string SetupUrl { get; set; } = string.Empty;
    /// <summary>v0.7.9: optional fallback mirror for the Setup (e.g. GitHub raw when setup_url is a
    /// SourceCraft release asset URL). The downloader tries setup_url first and falls back to this URL on failure.</summary>
    public string? SetupFallbackUrl { get; set; }
    public long SetupSize { get; set; }
    public string SetupSha256 { get; set; } = string.Empty;
    public string? ExeUrl { get; set; }
    public long? ExeSize { get; set; }
    public string? ExeSha256 { get; set; }
}

/// <summary>
/// v0.7.7: parser/validator of the agent feed updates/agent.json. Required: schemaVersion=1, version
/// (x.y.z), setup_url (absolute https:/), setup_size (1 MiB..160 MiB — the real Setup is ~60 MiB), setup_sha256
/// (64 hex). v0.7.9: optional setup_fallback_url — one absolute https:// URL tried after setup_url
/// (empty/absent = no fallback). Optional exe_url/exe_size/exe_sha256 — either all three valid or all absent.
/// Unknown fields are ignored.
/// </summary>
public static class AgentUpdateFeed
{
    public const int MinSetupSize = 1 * 1024 * 1024;
    public const int MaxSetupSize = 160 * 1024 * 1024;
    public const int MaxUrlLength = 500;
    public const int MaxNotesLength = 2000;

    // v0.7.8 (N4 of the 0.7.7 review): \A...\z, not ^...$ — in .NET "$" also matches before a trailing newline, so a
    // SHA with a trailing "\n" would pass the parser (and only fail later as a mismatch). Now it is rejected here.
    private static readonly Regex ShaRegex = new(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);

    public static bool IsValidSetupSize(long size) => size >= MinSetupSize && size <= MaxSetupSize;

    public static bool IsValidSha256(string? value) => !string.IsNullOrEmpty(value) && ShaRegex.IsMatch(value);

    /// <summary>An absolute https:// URL without whitespace/control characters and with a host.</summary>
    public static bool IsUsableHttpsUrl(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxUrlLength)
        {
            return false;
        }

        foreach (var ch in value)
        {
            // No control characters and no spaces: a feed URL is a single clean token.
            if (ch <= 0x20 || ch == 0x7F)
            {
                return false;
            }
        }

        return FirmwareUpdate.IsHttpsUrl(value)
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.Host.Length > 0;
    }

    public static AgentUpdateInfo? TryParse(string json, out string error)
    {
        error = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "feed is not a JSON object";
                return null;
            }

            var schema = root.TryGetProperty("schemaVersion", out var schemaEl) && schemaEl.TryGetInt32(out var s) ? s : 0;
            if (schema != 1)
            {
                error = $"unsupported agent feed schemaVersion={schema}";
                return null;
            }

            var version = GetString(root, "version");
            if (!FirmwareUpdate.IsValidVersion(version))
            {
                error = "invalid or missing version";
                return null;
            }

            var setupUrl = GetString(root, "setup_url");
            if (!IsUsableHttpsUrl(setupUrl))
            {
                error = "setup_url must be an absolute https:// URL";
                return null;
            }

            var setupSize = root.TryGetProperty("setup_size", out var sizeEl) && sizeEl.TryGetInt64(out var size) ? size : 0;
            if (!IsValidSetupSize(setupSize))
            {
                error = $"setup_size {setupSize} is out of range {MinSetupSize}..{MaxSetupSize}";
                return null;
            }

            var setupSha = GetString(root, "setup_sha256");
            if (!IsValidSha256(setupSha))
            {
                error = "invalid or missing setup_sha256";
                return null;
            }

            // v0.7.9: optional fallback mirror (GitHub raw when setup_url is a SourceCraft release asset URL).
            // One clean absolute https:// URL; absent or empty means "no fallback".
            var setupFallback = GetString(root, "setup_fallback_url");
            if (setupFallback.Length > 0 && !IsUsableHttpsUrl(setupFallback))
            {
                error = "setup_fallback_url must be an absolute https:// URL";
                return null;
            }

            // Optional exe (the portable SmartPC.exe published next to the Setup): either the complete trio or nothing.
            var exeUrl = GetString(root, "exe_url");
            long exeSize = 0;
            var exeSizePresent = root.TryGetProperty("exe_size", out var exeSizeEl) && exeSizeEl.TryGetInt64(out exeSize);
            var exeSha = GetString(root, "exe_sha256");
            var exeAny = exeUrl.Length > 0 || exeSizePresent || exeSha.Length > 0;
            long? exeSizeValue = null;
            if (exeAny)
            {
                if (!IsUsableHttpsUrl(exeUrl))
                {
                    error = "exe_url must be an absolute https:// URL (exe_url/exe_size/exe_sha256 must be complete)";
                    return null;
                }

                if (!exeSizePresent || !IsValidSetupSize(exeSize))
                {
                    error = "exe_size is missing or out of range (exe_url/exe_size/exe_sha256 must be complete)";
                    return null;
                }

                if (!IsValidSha256(exeSha))
                {
                    error = "exe_sha256 is missing or invalid (exe_url/exe_size/exe_sha256 must be complete)";
                    return null;
                }

                exeSizeValue = exeSize;
            }

            var notes = GetStringOrNull(root, "notes");
            if (notes != null && notes.Length > MaxNotesLength)
            {
                notes = null;
            }

            return new AgentUpdateInfo
            {
                SchemaVersion = schema,
                Version = version,
                Notes = notes,
                SetupUrl = setupUrl.Trim(),
                SetupFallbackUrl = setupFallback.Length > 0 ? setupFallback.Trim() : null,
                SetupSize = setupSize,
                SetupSha256 = setupSha.ToLowerInvariant(),
                ExeUrl = exeAny ? exeUrl.Trim() : null,
                ExeSize = exeSizeValue,
                ExeSha256 = exeAny ? exeSha.ToLowerInvariant() : null,
            };
        }
        catch (JsonException ex)
        {
            error = $"invalid JSON: {ex.Message}";
            return null;
        }
    }

    private static string GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? string.Empty : string.Empty;

    private static string? GetStringOrNull(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = el.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}

/// <summary>Result of checking the agent feed: Agent is set only when the feed version is newer than current.
/// Checked=true means the feed was parsed and compared (Error is null then); Checked=false carries Error.
/// v0.7.9: Latest is the parsed feed entry regardless of whether it is newer — "Update agent from file…"
/// compares the picked Setup with the published feed entry (version, size, SHA-256) even when the feed version is
/// not newer than the installed agent.</summary>
public sealed record AgentFeedCheck(AgentUpdateInfo? Agent, string? Error, bool Checked, AgentUpdateInfo? Latest = null);

/// <summary>Result of checking the firmware feed against the current dongle firmware. Firmware is set only when
/// the feed version is newer. Checked=true means the manifest was parsed and compared (Error is null then).</summary>
public sealed record FirmwareFeedCheck(FirmwareManifest? Firmware, string? Error, bool Checked);

/// <summary>v0.7.7: the latest background/manual availability snapshot (agent + firmware).</summary>
public sealed class UpdateAvailability
{
    public DateTime CheckedUtc { get; init; }
    public FirmwareManifest? Firmware { get; init; }
    public AgentUpdateInfo? Agent { get; init; }
    /// <summary>v0.7.9: the latest parsed agent feed entry even when it is not newer (file verification).</summary>
    public AgentUpdateInfo? AgentLatest { get; init; }

    /// <summary>Machine-ish error token of the firmware check ("fetch: timeout", "parse: …", "no_firmware", …).</summary>
    public string? FirmwareError { get; init; }

    /// <summary>Machine-ish error token of the agent check ("fetch: http_status", "parse: …", …).</summary>
    public string? AgentError { get; init; }

    public bool FirmwareChecked { get; init; }
    public bool AgentChecked { get; init; }
    public bool AnyAvailable => Firmware != null || Agent != null;
}

/// <summary>
/// v0.7.7: light-weight GitHub feed check used by the tray's background auto-check (non-blocking,
/// 15 s after start, then every 6 h; see <see cref="AutoUpdateSchedule"/>) and by the "Check for updates" button.
/// Both feeds are fetched in parallel; every failure is captured in the result (never thrown) and limited to a
/// per-feed timeout — an offline PC or a missing feed never blocks the UI and never produces a dialog.
/// The firmware manifest is taken as-is only when its version is newer than the connected dongle's firmware; a
/// manifest of the same/older version is not "available" (the update tab separately offers a same-version reinstall).
/// </summary>
public static class GitHubUpdateChecker
{
    public static async Task<AgentFeedCheck> CheckAgentAsync(
        string? currentAgentVersion,
        HttpMessageHandler? handler = null,
        TimeSpan? feedTimeout = null,
        CancellationToken ct = default)
    {
        var timeout = feedTimeout ?? GitHubUpdateFeed.FeedTimeout;
        try
        {
            var fetched = await FirmwareHttp.GetBytesAsync(
                GitHubUpdateFeed.AgentFeedUrl,
                GitHubUpdateFeed.MaxAgentFeedBytes,
                timeout,
                GitHubUpdateFeed.UserAgent,
                ct,
                handler).ConfigureAwait(false);
            var info = AgentUpdateFeed.TryParse(Encoding.UTF8.GetString(fetched.Bytes), out var parseError);
            if (info == null)
            {
                return new AgentFeedCheck(null, "parse: " + parseError, false);
            }

            return FirmwareVersions.IsNewer(info.Version, currentAgentVersion)
                ? new AgentFeedCheck(info, null, true, info)
                : new AgentFeedCheck(null, null, true, info);
        }
        catch (HttpFetchException ex)
        {
            return new AgentFeedCheck(null, "fetch: " + ex.Code, false);
        }
        catch (OperationCanceledException)
        {
            return new AgentFeedCheck(null, "cancelled", false);
        }
        catch (Exception ex)
        {
            return new AgentFeedCheck(null, "error: " + ex.GetType().Name, false);
        }
    }

    public static async Task<FirmwareFeedCheck> CheckFirmwareAsync(
        string? currentFirmwareVersion,
        string? firmwareSourceOverride = null,
        HttpMessageHandler? handler = null,
        TimeSpan? feedTimeout = null,
        CancellationToken ct = default)
    {
        var timeout = feedTimeout ?? GitHubUpdateFeed.FeedTimeout;
        try
        {
            // Without a connected dongle (or a parseable version) there is nothing to compare against: the update tab
            // itself tells the user to connect the dongle. Not an error of the feed.
            if (!FirmwareVersions.TryParse(currentFirmwareVersion, out _, out _, out _))
            {
                return new FirmwareFeedCheck(null, "no_firmware", false);
            }

            var source = GitHubUpdateFeed.ResolveFirmwareSource(firmwareSourceOverride);
            string json;
            if (FirmwareUpdate.IsRemoteUrl(source))
            {
                if (!FirmwareUpdate.IsHttpsUrl(source))
                {
                    return new FirmwareFeedCheck(null, "insecure_source", false);
                }

                var fetched = await FirmwareHttp.GetBytesAsync(
                    source,
                    FirmwareHttp.MaxManifestBytes,
                    timeout,
                    GitHubUpdateFeed.UserAgent,
                    ct,
                    handler).ConfigureAwait(false);
                json = Encoding.UTF8.GetString(fetched.Bytes);
            }
            else
            {
                var location = FirmwareUpdate.ResolveManifestLocation(source);
                if (!File.Exists(location))
                {
                    return new FirmwareFeedCheck(null, "missing", false);
                }

                json = await File.ReadAllTextAsync(location, ct).ConfigureAwait(false);
            }

            var manifest = FirmwareUpdate.TryParse(json, out var parseError);
            if (manifest == null)
            {
                return new FirmwareFeedCheck(null, "parse: " + parseError, false);
            }

            return FirmwareVersions.IsNewer(manifest.Version, currentFirmwareVersion)
                ? new FirmwareFeedCheck(manifest, null, true)
                : new FirmwareFeedCheck(null, null, true);
        }
        catch (HttpFetchException ex)
        {
            return new FirmwareFeedCheck(null, "fetch: " + ex.Code, false);
        }
        catch (OperationCanceledException)
        {
            return new FirmwareFeedCheck(null, "cancelled", false);
        }
        catch (Exception ex)
        {
            return new FirmwareFeedCheck(null, "error: " + ex.GetType().Name, false);
        }
    }

    public static async Task<UpdateAvailability> CheckAsync(
        string? currentAgentVersion,
        string? currentFirmwareVersion,
        string? firmwareSourceOverride = null,
        HttpMessageHandler? handler = null,
        TimeSpan? feedTimeout = null,
        CancellationToken ct = default)
    {
        var checkedUtc = DateTime.UtcNow;
        var firmwareTask = CheckFirmwareAsync(currentFirmwareVersion, firmwareSourceOverride, handler, feedTimeout, ct);
        var agentTask = CheckAgentAsync(currentAgentVersion, handler, feedTimeout, ct);
        await Task.WhenAll(firmwareTask, agentTask).ConfigureAwait(false);
        var firmware = firmwareTask.Result;
        var agent = agentTask.Result;
        return new UpdateAvailability
        {
            CheckedUtc = checkedUtc,
            Firmware = firmware.Firmware,
            FirmwareError = firmware.Error,
            FirmwareChecked = firmware.Checked,
            Agent = agent.Agent,
            AgentLatest = agent.Latest,
            AgentError = agent.Error,
            AgentChecked = agent.Checked,
        };
    }
}

/// <summary>Failure of the agent self-update with a machine-readable code and a message for the log.</summary>
public sealed class AgentUpdateException : Exception
{
    public AgentUpdateException(string code, string message, Exception? inner = null) : base(message, inner)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>
/// v0.7.7: "Update agent" — download the published SmartPC-Setup-&lt;ver&gt;.exe into the per-user updates
/// folder (%LOCALAPPDATA%\SmartPC\updates — writable for a non-elevated tray, unlike ProgramData), verify its size
/// and SHA-256 against updates/agent.json, and launch it silently: /VERYSILENT /SUPPRESSMSGBOXES /NORESTART via
/// ShellExecute with Verb=runas, so Windows asks the user for elevation (UAC). The installer (0.7.6+) stops the old
/// service, updates files, restarts the service and starts the new tray; a cancelled UAC prompt or any error before
/// launching leaves the installed version untouched (the Setup is verified before it is started).
/// </summary>
public static class AgentUpdateInstaller
{
    public const string SilentArguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART";

    /// <summary>%LOCALAPPDATA%\SmartPC\updates — the per-user folder the tray can always write to.</summary>
    public static string GetUpdatesDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppPaths.ProductDirectoryName, "updates");

    public static string SetupFileName(string version) => $"SmartPC-Setup-{version}.exe";

    public static string SetupPath(AgentUpdateInfo info, string? directory = null) =>
        Path.Combine(directory ?? GetUpdatesDirectory(), SetupFileName(info.Version));

    public static string Sha256FileHex(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// v0.7.9: downloads and verifies the Setup with the multi-part Range downloader
    /// (<see cref="SetupDownloader"/>). Returns the full path of the verified file. A file already present with the
    /// expected size and SHA-256 is reused (no download). The URLs are tried in order: setup_url (the SourceCraft
    /// release asset URL) first, then setup_fallback_url (GitHub raw) when present — the fallback starts from scratch.
    /// timeout is the per-request idle timeout (no bytes for that long → the request is retried), not the whole
    /// download: the overall deadline is <see cref="SetupDownloader.DefaultDeadline"/>. Any failure deletes the
    /// partial files and throws <see cref="AgentUpdateException"/>: insecure / bad_info / download / timeout /
    /// size_mismatch / sha_mismatch / io / cancelled.
    /// </summary>
    public static async Task<string> DownloadVerifiedSetupAsync(
        AgentUpdateInfo info,
        ILogger log,
        string? directory = null,
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default,
        IProgress<(long Done, long Total)>? progress = null,
        TimeSpan? retryDelay = null)
    {
        if (info == null || !FirmwareUpdate.IsValidVersion(info.Version) || !AgentUpdateFeed.IsValidSetupSize(info.SetupSize) || !AgentUpdateFeed.IsValidSha256(info.SetupSha256))
        {
            throw new AgentUpdateException("bad_info", "agent update info is incomplete or invalid");
        }

        if (!AgentUpdateFeed.IsUsableHttpsUrl(info.SetupUrl))
        {
            throw new AgentUpdateException("insecure", "refusing non-HTTPS setup URL");
        }

        if (info.SetupFallbackUrl != null && !AgentUpdateFeed.IsUsableHttpsUrl(info.SetupFallbackUrl))
        {
            throw new AgentUpdateException("insecure", "refusing non-HTTPS fallback setup URL");
        }

        var dir = directory ?? GetUpdatesDirectory();
        var path = SetupPath(info, dir);
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn($"AGENT_UPDATE mkdir failed dir={dir}: {ex.GetType().Name}: {ex.Message}");
            throw new AgentUpdateException("io", ex.Message, ex);
        }

        if (File.Exists(path) && new FileInfo(path).Length == info.SetupSize &&
            string.Equals(Sha256FileHex(path), info.SetupSha256, StringComparison.OrdinalIgnoreCase))
        {
            log.Info($"AGENT_UPDATE cached version={info.Version} size={info.SetupSize} path={path}");
            return path;
        }

        var urls = new List<string> { info.SetupUrl };
        if (!string.IsNullOrEmpty(info.SetupFallbackUrl) &&
            !string.Equals(info.SetupFallbackUrl, info.SetupUrl, StringComparison.OrdinalIgnoreCase))
        {
            urls.Add(info.SetupFallbackUrl);
        }

        var idle = timeout ?? SetupDownloader.DefaultIdleTimeout;
        log.Info($"AGENT_UPDATE download start version={info.Version} size={info.SetupSize} url={SetupDownloader.RedactUrl(info.SetupUrl)}" +
                 (urls.Count > 1 ? $" fallback={SetupDownloader.RedactUrl(info.SetupFallbackUrl!)}" : string.Empty));
        log.Info($"AGENT_UPDATE download parts={SetupDownloader.PartsForSize(info.SetupSize)} idle_timeout={(int)idle.TotalSeconds}s " +
                 $"deadline={(int)SetupDownloader.DefaultDeadline.TotalSeconds}s mirrors={urls.Count}");
        try
        {
            var result = await SetupDownloader.DownloadAsync(
                urls,
                path,
                info.SetupSize,
                info.SetupSha256,
                log,
                progress,
                idleTimeout: idle,
                retryDelay: retryDelay,
                handler: handler,
                ct: ct).ConfigureAwait(false);
            log.Info($"AGENT_UPDATE download done version={info.Version} size={info.SetupSize} path={path} " +
                     $"mirror={SetupDownloader.RedactUrl(result.MirrorUrl)} parts={result.Parts} multi={(result.MultiPart ? 1 : 0)}");
            return path;
        }
        catch (AgentUpdateException ex)
        {
            log.Warn($"AGENT_UPDATE download failed code={ex.Code}: {ex.Message}");
            throw;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            log.Warn($"AGENT_UPDATE download cancelled: {ex.Message}");
            throw new AgentUpdateException("cancelled", ex.Message, ex);
        }
    }

    /// <summary>The Setup start info: silent install/upgrade, no restart, UAC prompt (runas) confirmed by the user.</summary>
    public static ProcessStartInfo CreateSetupStartInfo(string setupPath) => new()
    {
        FileName = setupPath,
        Arguments = SilentArguments,
        UseShellExecute = true,
        Verb = "runas",
        WorkingDirectory = Path.GetDirectoryName(setupPath) ?? string.Empty,
    };

    /// <summary>
    /// Starts the verified Setup. Error is "" on success, "missing_setup", "uac_cancelled" (the user declined the UAC
    /// prompt — nothing was started) or "launch_failed". The old version stays installed in every failure case.
    /// </summary>
    public static bool TryLaunch(string setupPath, out string error) => TryLaunch(setupPath, psi => Process.Start(psi), out error);

    public static bool TryLaunch(string setupPath, Func<ProcessStartInfo, Process?> start, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(setupPath) || !File.Exists(setupPath))
        {
            error = "missing_setup";
            return false;
        }

        try
        {
            var process = start(CreateSetupStartInfo(setupPath));
            if (process == null)
            {
                error = "launch_failed";
                return false;
            }

            process.Dispose();
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            error = "uac_cancelled";
            return false;
        }
        catch (Exception)
        {
            error = "launch_failed";
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // best effort
        }
    }
}

/// <summary>v0.7.7: pure rules for the "Update agent" button and action (unit-tested; SettingsForm passes
/// its UI state). Firmware OTA being blocked on Wi‑Fi (old firmware) does not block the agent update — the agent
/// installer is independent of the dongle. A PC action/countdown or a running OTA does block it (the installer stops
/// the service, which would cancel a pending power action).</summary>
public static class AgentUpdateRules
{
    public static bool ButtonEnabled(bool serviceReady, bool busy, bool otaPolling, bool otaRunning, bool agentBusy, bool hasUpdate) =>
        serviceReady && !busy && !otaPolling && !otaRunning && !agentBusy && hasUpdate;

    public static bool CanStart(bool built, bool serviceReady, bool busy, bool otaPolling, bool otaRunning, bool agentBusy, bool hasUpdate) =>
        built && serviceReady && !busy && !otaPolling && !otaRunning && !agentBusy && hasUpdate;

    /// <summary>v0.7.9: "Update agent from file…" needs no known feed update — only a ready service and no
    /// busy work (an OTA, a power action/countdown or another agent update in progress).</summary>
    public static bool FileButtonEnabled(bool serviceReady, bool busy, bool otaPolling, bool otaRunning, bool agentBusy) =>
        serviceReady && !busy && !otaPolling && !otaRunning && !agentBusy;

    public static bool CanStartFile(bool built, bool serviceReady, bool busy, bool otaPolling, bool otaRunning, bool agentBusy) =>
        built && serviceReady && !busy && !otaPolling && !otaRunning && !agentBusy;
}

/// <summary>
/// v0.7.7: tray background auto-check schedule — the first check 15 s after the tray starts (after the
/// first status polls), then every 6 hours. A check never starts while the previous one is still running or the
/// tray is exiting; the check itself runs off the UI thread (Task.Run) and posts its result back (SynchronizationContext).
/// </summary>
public static class AutoUpdateSchedule
{
    public const int FirstCheckDelayMs = 15_000;
    public const int IntervalMs = 6 * 60 * 60 * 1000;

    public static bool ShouldStart(bool busy, bool exiting) => !busy && !exiting;
}
