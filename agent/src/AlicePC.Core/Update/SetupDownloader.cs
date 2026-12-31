using System.Globalization;
using System.Net;
using System.Net.Http;
using AlicePC.SystemIntegration;

namespace AlicePC.Update;

/// <summary>Result of a verified Setup download: the file at <see cref="Path"/> passed size + SHA-256 verification.</summary>
public sealed record SetupDownloadResult(string Path, string MirrorUrl, int Parts, bool MultiPart, long Bytes);

/// <summary>Internal: one mirror attempt failed with a code; the mirror loop decides retry vs fallback.</summary>
internal sealed class SetupMirrorException : Exception
{
    public SetupMirrorException(string code, string message, bool retryable, Exception? inner = null) : base(message, inner)
    {
        Code = code;
        Retryable = retryable;
    }

    public string Code { get; }

    public bool Retryable { get; }
}

/// <summary>
/// v0.7.9: fast, resumable Setup downloader. The measured home link caps one connection at ~100–200 KB/s,
/// so a ~63 MB Setup is fetched in N parallel HTTP Range segments (N = clamp(ceil(size / 16 MiB), 2..6) — 4 for the
/// 62.8 MB Setup), each into its own temp file ("dest.m&lt;mirror&gt;.p&lt;i&gt;"). A server that honours Range is probed
/// with a GET "Range: bytes=0-0" (206 → multi-part, 200 → single-stream; HEAD is not used — SourceCraft's attachment
/// API answers 404 to HEAD). Each request starts again from the original mirror URL and follows the redirects itself
/// (HTTPS only, ≤5 hops), keeping the Range header — the SourceCraft asset URL redirects to a signed storage URL that
/// lives ~60 s, so a signed URL must never be cached: every segment request and every retry obtains a fresh redirect.
/// A broken segment is retried up to 3 times with exponential backoff and resumes from the bytes already in its temp
/// file (Range starts at start+have); a single-stream download has no resume and retries from scratch. The idle timeout
/// is per request ("no bytes for 60 s" cancels that request); the overall deadline (~15 min) bounds the whole download.
/// A mirror that fails (error / timeout / non-standard answer / size or SHA mismatch) is abandoned and the next URL is
/// tried from scratch. After all parts are complete they are concatenated into "dest.part", the total size and the
/// SHA-256 are verified against the feed and only then the file is moved to its destination. Any failure removes the
/// temp files; user cancellation is reported as OperationCanceledException.
/// </summary>
public static class SetupDownloader
{
    /// <summary>Target size of one Range segment: ceil(size / 16 MiB), clamped to 2..6 parts (62.8 MB → 4).</summary>
    public const long SegmentBytes = 16L * 1024 * 1024;
    public const int MinParts = 2;
    public const int MaxParts = 6;

    /// <summary>Attempts for the probe and for each segment/single-stream request (with exponential backoff).</summary>
    public const int MaxAttemptsPerRequest = 3;

    public const int MaxRedirects = 5;
    private const int BufferSize = 64 * 1024;

    /// <summary>Per request: no bytes for this long cancels the request (and it is retried).</summary>
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Whole download (all mirrors) deadline.</summary>
    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromMinutes(15);

    /// <summary>Base backoff between request attempts (attempt 1 → 1×, attempt 2 → 2×).</summary>
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(1);

    public static int PartsForSize(long size)
    {
        if (size <= 0)
        {
            return MinParts;
        }

        var parts = (size + SegmentBytes - 1) / SegmentBytes;
        return (int)Math.Clamp(parts, MinParts, MaxParts);
    }

    /// <summary>Removes the query string (signed URLs carry a signature) for logs; the original mirror URL is logged.</summary>
    public static string RedactUrl(string? url)
    {
        var value = url ?? string.Empty;
        var q = value.IndexOf('?');
        return q < 0 ? value : value[..q];
    }

    /// <summary>v0.7.9: decimal megabytes for the download progress line: "62,8 МБ" (ru, default) / "62.8 MB" (en).</summary>
    public static string FormatMegabytes(long bytes, string? lang)
    {
        var value = bytes / 1_000_000.0;
        return string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase)
            ? value.ToString("0.0", CultureInfo.InvariantCulture) + " MB"
            : value.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU")) + " МБ";
    }

    public static async Task<SetupDownloadResult> DownloadAsync(
        IReadOnlyList<string> urls,
        string destinationPath,
        long expectedSize,
        string expectedSha256,
        ILogger log,
        IProgress<(long Done, long Total)>? progress = null,
        TimeSpan? idleTimeout = null,
        TimeSpan? deadline = null,
        TimeSpan? retryDelay = null,
        HttpMessageHandler? handler = null,
        CancellationToken ct = default)
    {
        if (urls == null || urls.Count == 0)
        {
            throw new AgentUpdateException("download", "no download URLs");
        }

        if (expectedSize <= 0 || !AgentUpdateFeed.IsValidSha256(expectedSha256))
        {
            throw new AgentUpdateException("bad_info", "invalid expected size or SHA-256");
        }

        var idle = idleTimeout ?? DefaultIdleTimeout;
        var total = deadline ?? DefaultDeadline;
        var backoff = retryDelay ?? DefaultRetryDelay;
        var dir = Path.GetDirectoryName(Path.GetFullPath(destinationPath)) ?? ".";
        Directory.CreateDirectory(dir);
        var partPath = destinationPath + ".part";

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(total);
        var deadlineToken = deadlineCts.Token;
        using var ownHandler = handler == null
            ? new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None }
            : null;
        using var client = new HttpClient(handler ?? ownHandler!, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(GitHubUpdateFeed.UserAgent);

        // Monotonic aggregate progress: the sum of bytes received across all segments of the current mirror; a fallback
        // restarts from 0 physically, but the reported value never goes back (Report keeps the maximum).
        long reported = 0;
        object reportSync = new();
        void Report(long done)
        {
            lock (reportSync)
            {
                if (done <= reported)
                {
                    return;
                }

                reported = Math.Min(done, expectedSize);
                // Reported inside the lock: segments finish concurrently, and the consumer must never see a value go
                // backwards (a stale thread reporting an older sum after a newer one).
                progress?.Report((reported, expectedSize));
            }
        }

        var mirrors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in urls)
        {
            var url = (raw ?? string.Empty).Trim();
            if (url.Length > 0 && seen.Add(url))
            {
                mirrors.Add(url);
            }
        }

        if (mirrors.Count == 0)
        {
            throw new AgentUpdateException("download", "no download URLs");
        }

        SetupMirrorException? last = null;
        for (var mi = 0; mi < mirrors.Count; mi++)
        {
            var url = mirrors[mi];
            try
            {
                if (!AgentUpdateFeed.IsUsableHttpsUrl(url))
                {
                    throw new SetupMirrorException("insecure", "refusing non-HTTPS download URL", retryable: false);
                }

                var parts = await DownloadFromMirrorAsync(
                    client, url, destinationPath, partPath, mi, expectedSize, expectedSha256, idle, deadlineToken, ct, backoff, Report).ConfigureAwait(false);

                try
                {
                    File.Move(partPath, destinationPath, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TryDelete(partPath);
                    throw new AgentUpdateException("io", ex.Message, ex);
                }

                Report(expectedSize);
                return new SetupDownloadResult(destinationPath, url, parts.Parts, parts.MultiPart, expectedSize);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                CleanupAll(destinationPath, mirrors.Count, dir);
                TryDelete(partPath);
                throw;
            }
            catch (AgentUpdateException)
            {
                CleanupAll(destinationPath, mirrors.Count, dir);
                TryDelete(partPath);
                throw;
            }
            catch (SetupMirrorException ex)
            {
                last = ex;
                CleanupMirror(destinationPath, mi, dir);
                TryDelete(partPath);
                log.Warn($"AGENT_UPDATE mirror failed url={RedactUrl(url)} code={ex.Code}");
                if (deadlineToken.IsCancellationRequested)
                {
                    CleanupAll(destinationPath, mirrors.Count, dir);
                    throw new AgentUpdateException("timeout", "overall download deadline exceeded", ex);
                }

                if (mi + 1 < mirrors.Count)
                {
                    log.Info($"AGENT_UPDATE fallback url={RedactUrl(mirrors[mi + 1])}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
            {
                last = new SetupMirrorException("download", ex.Message, retryable: true, ex);
                CleanupMirror(destinationPath, mi, dir);
                TryDelete(partPath);
                log.Warn($"AGENT_UPDATE mirror failed url={RedactUrl(url)} code=download");
                if (mi + 1 < mirrors.Count)
                {
                    log.Info($"AGENT_UPDATE fallback url={RedactUrl(mirrors[mi + 1])}");
                }
            }
        }

        CleanupAll(destinationPath, mirrors.Count, dir);
        TryDelete(partPath);
        var finalCode = last?.Code switch
        {
            "timeout" => "timeout",
            "size_mismatch" => "size_mismatch",
            "sha_mismatch" => "sha_mismatch",
            "insecure" => "insecure",
            "io" => "io",
            _ => "download",
        };
        throw new AgentUpdateException(finalCode, last?.Message ?? "download failed", last);
    }

    // ------------------------------------------------------------------ one mirror

    private static async Task<(int Parts, bool MultiPart)> DownloadFromMirrorAsync(
        HttpClient client,
        string url,
        string destinationPath,
        string partPath,
        int mirrorIndex,
        long expectedSize,
        string expectedSha256,
        TimeSpan idle,
        CancellationToken deadlineToken,
        CancellationToken userCt,
        TimeSpan backoff,
        Action<long> report)
    {
        async Task<(int Parts, bool MultiPart)> SingleAsync()
        {
            var tmp = destinationPath + $".m{mirrorIndex}.single";
            await DownloadSingleAsync(client, url, tmp, partPath, expectedSize, expectedSha256, idle, deadlineToken, userCt, backoff, report).ConfigureAwait(false);
            return (1, false);
        }

        var rangeSupported = await ProbeAsync(client, url, expectedSize, idle, deadlineToken, userCt, backoff).ConfigureAwait(false);
        if (!rangeSupported)
        {
            // The server ignores Range: single-stream into dest.part (no resume possible — retries start from scratch).
            return await SingleAsync().ConfigureAwait(false);
        }

        var parts = PartsForSize(expectedSize);
        var segDone = new long[parts];
        var segPaths = new string[parts];
        var starts = new long[parts];
        var ends = new long[parts];
        for (var i = 0; i < parts; i++)
        {
            starts[i] = expectedSize * i / parts;
            ends[i] = expectedSize * (i + 1) / parts - 1;
            segPaths[i] = destinationPath + $".m{mirrorIndex}.p{i}";
        }

        object sync = new();
        long Aggregate()
        {
            lock (sync)
            {
                long sum = 0;
                for (var i = 0; i < segDone.Length; i++)
                {
                    sum += segDone[i];
                }

                return sum;
            }
        }

        var ignoredFlag = 0;
        async Task RunSegmentAsync(int i)
        {
            var rangeIgnored = await DownloadSegmentAsync(
                client, url, segPaths[i], starts[i], ends[i], idle, deadlineToken, userCt, backoff,
                i, segDone, sync, () => report(Aggregate())).ConfigureAwait(false);
            if (rangeIgnored)
            {
                Interlocked.Exchange(ref ignoredFlag, 1);
            }
        }

        var tasks = new Task[parts];
        for (var i = 0; i < parts; i++)
        {
            var index = i;
            tasks[index] = RunSegmentAsync(index);
        }

        async Task<(int Parts, bool MultiPart)> SingleAfterIgnoredRangeAsync()
        {
            // A server that answered the probe with 206 but a segment request with 200: this mirror does not really
            // honour Range. Discard the parts and fetch the whole file single-stream from scratch.
            for (var i = 0; i < parts; i++)
            {
                TryDelete(segPaths[i]);
            }

            return await SingleAsync().ConfigureAwait(false);
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            if (!userCt.IsCancellationRequested && !deadlineToken.IsCancellationRequested && Volatile.Read(ref ignoredFlag) != 0)
            {
                return await SingleAfterIgnoredRangeAsync().ConfigureAwait(false);
            }

            throw;
        }

        if (Volatile.Read(ref ignoredFlag) != 0)
        {
            return await SingleAfterIgnoredRangeAsync().ConfigureAwait(false);
        }

        // Concatenate the parts in order into dest.part, then verify the total size and SHA-256.
        try
        {
            await using (var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                for (var i = 0; i < parts; i++)
                {
                    await using var source = new FileStream(segPaths[i], FileMode.Open, FileAccess.Read, FileShare.Read);
                    await source.CopyToAsync(output, BufferSize, CancellationToken.None).ConfigureAwait(false);
                }

                await output.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(partPath);
            throw new SetupMirrorException("io", ex.Message, retryable: false, ex);
        }
        finally
        {
            for (var i = 0; i < parts; i++)
            {
                TryDelete(segPaths[i]);
            }
        }

        VerifyFile(partPath, expectedSize, expectedSha256);
        return (parts, true);
    }

    private static void VerifyFile(string path, long expectedSize, string expectedSha256)
    {
        var actualSize = new FileInfo(path).Length;
        if (actualSize != expectedSize)
        {
            TryDelete(path);
            throw new SetupMirrorException("size_mismatch", $"size {actualSize} != expected {expectedSize}", retryable: false);
        }

        var actualSha = Sha256Hex(path);
        if (!string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(path);
            throw new SetupMirrorException("sha_mismatch", "SHA-256 does not match the feed", retryable: false);
        }
    }

    private static string Sha256Hex(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = System.Security.Cryptography.SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    // ------------------------------------------------------------------ probe (Range: bytes=0-0)

    private static async Task<bool> ProbeAsync(HttpClient client, string url, long expectedSize, TimeSpan idle, CancellationToken deadlineToken, CancellationToken userCt, TimeSpan backoff)
    {
        SetupMirrorException? last = null;
        for (var attempt = 1; attempt <= MaxAttemptsPerRequest; attempt++)
        {
            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(userCt, deadlineToken);
            idleCts.CancelAfter(idle);
            try
            {
                var (response, _) = await SendWithRedirectsAsync(client, url, "bytes=0-0", idleCts.Token).ConfigureAwait(false);
                using (response)
                {
                    var status = (int)response.StatusCode;
                    if (status == 206)
                    {
                        var cr = response.Content.Headers.ContentRange;
                        if (cr != null && cr.HasLength && cr.Length != expectedSize)
                        {
                            throw new SetupMirrorException("size_mismatch", $"probe total {cr.Length} != expected {expectedSize}", retryable: false);
                        }

                        return true;
                    }

                    if (status == 200)
                    {
                        // The server ignores Range: this mirror is fetched single-stream.
                        return false;
                    }

                    throw HttpFailure(status);
                }
            }
            catch (OperationCanceledException)
            {
                if (userCt.IsCancellationRequested)
                {
                    throw new OperationCanceledException(userCt);
                }

                if (deadlineToken.IsCancellationRequested)
                {
                    throw new SetupMirrorException("timeout", "overall deadline exceeded", retryable: false);
                }

                last = new SetupMirrorException("timeout", "probe: no response within the idle timeout", retryable: true);
            }
            catch (SetupMirrorException ex) when (ex.Retryable)
            {
                last = ex;
            }

            if (attempt < MaxAttemptsPerRequest)
            {
                await DelayAsync(backoff, attempt, userCt).ConfigureAwait(false);
            }
        }

        throw last ?? new SetupMirrorException("download", "probe failed", retryable: false);
    }

    // ------------------------------------------------------------------ one Range segment (resumable)

    private static async Task<bool> DownloadSegmentAsync(
        HttpClient client,
        string url,
        string segPath,
        long start,
        long end,
        TimeSpan idle,
        CancellationToken deadlineToken,
        CancellationToken userCt,
        TimeSpan backoff,
        int index,
        long[] segDone,
        object sync,
        Action onProgress)
    {
        var segLen = end - start + 1;
        SetupMirrorException? last = null;
        for (var attempt = 1; attempt <= MaxAttemptsPerRequest; attempt++)
        {
            long have = File.Exists(segPath) ? new FileInfo(segPath).Length : 0;
            if (have > segLen)
            {
                TryDelete(segPath);
                have = 0;
            }

            if (have == segLen)
            {
                return false;
            }

            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(userCt, deadlineToken);
            idleCts.CancelAfter(idle);
            try
            {
                var (response, _) = await SendWithRedirectsAsync(client, url, $"bytes={start + have}-{end}", idleCts.Token).ConfigureAwait(false);
                using (response)
                {
                    var status = (int)response.StatusCode;
                    if (status == 200)
                    {
                        // Probe said 206 but this request got the whole body: the mirror does not honour Range after all.
                        return true;
                    }

                    if (status != 206)
                    {
                        throw HttpFailure(status);
                    }

                    var cr = response.Content.Headers.ContentRange;
                    if (cr != null && cr.From.HasValue && cr.From.Value != start + have)
                    {
                        throw new SetupMirrorException("bad_range", $"Content-Range from {cr.From} != {start + have}", retryable: true);
                    }

                    await using var stream = await response.Content.ReadAsStreamAsync(idleCts.Token).ConfigureAwait(false);
                    FileStream file;
                    try
                    {
                        file = new FileStream(segPath, FileMode.Append, FileAccess.Write, FileShare.None);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new SetupMirrorException("io", ex.Message, retryable: false, ex);
                    }

                    long remaining = segLen - have;
                    await using (file)
                    {
                        var buffer = new byte[BufferSize];
                        while (remaining > 0)
                        {
                            var toRead = (int)Math.Min(buffer.Length, remaining);
                            int read;
                            try
                            {
                                read = await stream.ReadAsync(buffer.AsMemory(0, toRead), idleCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (IOException ex)
                            {
                                throw new SetupMirrorException("network", ex.Message, retryable: true, ex);
                            }

                            if (read <= 0)
                            {
                                break;
                            }

                            try
                            {
                                await file.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                throw new SetupMirrorException("io", ex.Message, retryable: false, ex);
                            }

                            remaining -= read;
                            lock (sync)
                            {
                                segDone[index] += read;
                            }

                            onProgress();
                            // Bytes arrived: reset the idle timer for this request.
                            idleCts.CancelAfter(idle);
                        }

                        try
                        {
                            await file.FlushAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            throw new SetupMirrorException("io", ex.Message, retryable: false, ex);
                        }
                    }

                    if (remaining > 0)
                    {
                        throw new SetupMirrorException("incomplete", $"segment ended {segLen - remaining}/{segLen}", retryable: true);
                    }

                    return false;
                }
            }
            catch (OperationCanceledException)
            {
                if (userCt.IsCancellationRequested)
                {
                    throw new OperationCanceledException(userCt);
                }

                if (deadlineToken.IsCancellationRequested)
                {
                    throw new SetupMirrorException("timeout", "overall deadline exceeded", retryable: false);
                }

                last = new SetupMirrorException("timeout", "segment: no bytes within the idle timeout", retryable: true);
            }
            catch (SetupMirrorException ex) when (ex.Retryable)
            {
                last = ex;
            }

            if (attempt < MaxAttemptsPerRequest)
            {
                await DelayAsync(backoff, attempt, userCt).ConfigureAwait(false);
            }
        }

        throw last ?? new SetupMirrorException("download", "segment failed", retryable: false);
    }

    // ------------------------------------------------------------------ single-stream (server ignores Range)

    private static async Task DownloadSingleAsync(
        HttpClient client,
        string url,
        string tmp,
        string partPath,
        long expectedSize,
        string expectedSha256,
        TimeSpan idle,
        CancellationToken deadlineToken,
        CancellationToken userCt,
        TimeSpan backoff,
        Action<long> report)
    {
        // tmp is the single-stream temp file chosen by the caller; a retry overwrites it from scratch.
        SetupMirrorException? last = null;
        for (var attempt = 1; attempt <= MaxAttemptsPerRequest; attempt++)
        {
            TryDelete(tmp);
            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(userCt, deadlineToken);
            idleCts.CancelAfter(idle);
            try
            {
                var (response, _) = await SendWithRedirectsAsync(client, url, null, idleCts.Token).ConfigureAwait(false);
                using (response)
                {
                    var status = (int)response.StatusCode;
                    if (status != 200)
                    {
                        throw HttpFailure(status);
                    }

                    var declared = response.Content.Headers.ContentLength;
                    if (declared.HasValue && declared.Value != expectedSize)
                    {
                        throw new SetupMirrorException("size_mismatch", $"Content-Length {declared.Value} != expected {expectedSize}", retryable: false);
                    }

                    await using var stream = await response.Content.ReadAsStreamAsync(idleCts.Token).ConfigureAwait(false);
                    FileStream file;
                    try
                    {
                        file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new SetupMirrorException("io", ex.Message, retryable: false, ex);
                    }

                    await using (file)
                    {
                        var buffer = new byte[BufferSize];
                        long have = 0;
                        while (true)
                        {
                            var toRead = (int)Math.Min(buffer.Length, expectedSize + 1 - have);
                            if (toRead <= 0)
                            {
                                break;
                            }

                            int read;
                            try
                            {
                                read = await stream.ReadAsync(buffer.AsMemory(0, toRead), idleCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (IOException ex)
                            {
                                throw new SetupMirrorException("network", ex.Message, retryable: true, ex);
                            }

                            if (read <= 0)
                            {
                                break;
                            }

                            have += read;
                            if (have > expectedSize)
                            {
                                throw new SetupMirrorException("size_mismatch", "server sent more than the expected size", retryable: false);
                            }

                            try
                            {
                                await file.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                throw new SetupMirrorException("io", ex.Message, retryable: false, ex);
                            }

                            report(have);
                            idleCts.CancelAfter(idle);
                        }

                        try
                        {
                            await file.FlushAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            throw new SetupMirrorException("io", ex.Message, retryable: false, ex);
                        }

                        if (have != expectedSize)
                        {
                            throw new SetupMirrorException("incomplete", $"single stream ended at {have}/{expectedSize}", retryable: true);
                        }
                    }

                    // v0.7.9: the single-stream temp file is verified (size + SHA-256) before it is moved to dest.part.
                    VerifyFile(tmp, expectedSize, expectedSha256);
                    try
                    {
                        File.Move(tmp, partPath, overwrite: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        TryDelete(tmp);
                        throw new SetupMirrorException("io", ex.Message, retryable: false, ex);
                    }

                    return;
                }
            }
            catch (OperationCanceledException)
            {
                if (userCt.IsCancellationRequested)
                {
                    throw new OperationCanceledException(userCt);
                }

                if (deadlineToken.IsCancellationRequested)
                {
                    throw new SetupMirrorException("timeout", "overall deadline exceeded", retryable: false);
                }

                last = new SetupMirrorException("timeout", "single stream: no bytes within the idle timeout", retryable: true);
            }
            catch (SetupMirrorException ex) when (ex.Retryable)
            {
                last = ex;
            }

            if (attempt < MaxAttemptsPerRequest)
            {
                await DelayAsync(backoff, attempt, userCt).ConfigureAwait(false);
            }
        }

        throw last ?? new SetupMirrorException("download", "single stream failed", retryable: false);
    }

    // ------------------------------------------------------------------ HTTP helpers

    private static SetupMirrorException HttpFailure(int status) =>
        status is 408 or 429 or >= 500
            ? new SetupMirrorException("http_status", $"HTTP {status}", retryable: true)
            : new SetupMirrorException("http_status", $"HTTP {status}", retryable: false);

    /// <summary>
    /// v0.7.9 (M1 of the 0.7.9 review): a redirect target is NOT a feed field. <see cref="AgentUpdateFeed.IsUsableHttpsUrl"/>
    /// is the feed validator (≤500 chars, no whitespace in the decoded <c>ToString()</c>) — a real signed storage URL
    /// is longer than 500 chars and its <c>response-content-disposition=…%20filename…</c> decodes to a space, so it
    /// failed that check and the SourceCraft primary was always skipped as "insecure". Redirects (and the starting
    /// URL, already validated by the feed parser / the installer wrapper) only have to be an absolute https:// URI
    /// with a host; the 500-char limit and the whitespace rule stay for setup_url/setup_fallback_url in the feed.
    /// </summary>
    private static bool IsHttpsTarget(Uri? uri) =>
        uri != null && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0;

    /// <summary>Sends one GET (with an optional Range header), following redirects manually: every hop must be HTTPS,
    /// at most 5 hops, and the Range header is sent again on the redirected request. The returned response is for the
    /// caller to dispose.</summary>
    private static async Task<(HttpResponseMessage Response, Uri FinalUri)> SendWithRedirectsAsync(HttpClient client, string url, string? range, CancellationToken token)
    {
        var current = new Uri(url, UriKind.Absolute);
        for (var hop = 0; ; hop++)
        {
            if (!IsHttpsTarget(current))
            {
                throw new SetupMirrorException("insecure", "refusing non-HTTPS URL", retryable: false);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (!string.IsNullOrEmpty(range))
            {
                request.Headers.TryAddWithoutValidation("Range", range);
            }

            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                throw new SetupMirrorException("network", ex.Message, retryable: true, ex);
            }
            catch (IOException ex)
            {
                throw new SetupMirrorException("network", ex.Message, retryable: true, ex);
            }

            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                if (location == null)
                {
                    response.Dispose();
                    throw new SetupMirrorException("redirect", $"HTTP {status} without a Location header", retryable: true);
                }

                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();
                // v0.7.9 (M1): the Uri-based check, not the feed validator — see IsHttpsTarget.
                if (!IsHttpsTarget(next))
                {
                    throw new SetupMirrorException("insecure", "redirect to a non-HTTPS URL refused", retryable: false);
                }

                if (hop >= MaxRedirects)
                {
                    throw new SetupMirrorException("too_many_redirects", $"more than {MaxRedirects} redirects", retryable: false);
                }

                current = next;
                continue;
            }

            return (response, current);
        }
    }

    private static Task DelayAsync(TimeSpan backoff, int attempt, CancellationToken userCt)
    {
        var ms = backoff.TotalMilliseconds * Math.Pow(2, attempt - 1);
        return Task.Delay(TimeSpan.FromMilliseconds(ms), userCt);
    }

    // ------------------------------------------------------------------ cleanup

    private static void CleanupMirror(string destinationPath, int mirrorIndex, string dir)
    {
        var name = Path.GetFileName(destinationPath);
        try
        {
            foreach (var file in Directory.GetFiles(dir, name + $".m{mirrorIndex}.*"))
            {
                TryDelete(file);
            }
        }
        catch
        {
            // best effort
        }
    }

    private static void CleanupAll(string destinationPath, int mirrorCount, string dir)
    {
        for (var i = 0; i < mirrorCount; i++)
        {
            CleanupMirror(destinationPath, i, dir);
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
