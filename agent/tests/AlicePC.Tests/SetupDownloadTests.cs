using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using AlicePC.Update;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.9: the multi-part Range downloader of the agent Setup. All HTTP is mocked; nothing is fetched from
/// the network, installed or launched. Covered: the part count / URL redaction / MB formatting; Range segments +
/// exact concatenation + monotonic progress; a server that ignores Range → single stream; a dropped segment resumed
/// from the bytes already on disk (Range starts in the middle); the per-request idle timeout → retry; the primary
/// mirror failing → fallback to the second URL; size/SHA mismatch → no final file and no temp files; cancellation;
/// a redirecting asset URL (fresh 302 per request and on retry — the signed storage URL is never cached, Range kept
/// on every hop); a redirect to http:// refused; more than 5 redirects refused.
/// </summary>
public class SetupDownloadTests
{
    private const string AssetUrl = "https://sourcecraft.dev/api/attachments/42";
    private const string FallbackUrl = "https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/releases/agent-0.7.9/SmartPC-Setup-0.7.9.exe";
    private const string StorageBase = "https://storage.yandexcloud.net/bucket/SmartPC-Setup-0.7.9.exe";

    // ------------------------------------------------------------------ helpers

    private sealed record Request(string Url, string? Range);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
            : this((request, _) => Task.FromResult(respond(request)))
        {
        }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

        private readonly List<Request> _requests = new();

        public List<Request> Requests
        {
            get
            {
                lock (_requests)
                {
                    return _requests.ToList();
                }
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var range = request.Headers.TryGetValues("Range", out var values) ? string.Join(",", values) : null;
            lock (_requests)
            {
                _requests.Add(new Request(request.RequestUri!.ToString(), range));
            }

            return _respond(request, cancellationToken);
        }
    }

    private sealed class ProgressCollector : IProgress<(long Done, long Total)>
    {
        private readonly List<(long Done, long Total)> _reports = new();

        public List<(long Done, long Total)> Reports
        {
            get
            {
                lock (_reports)
                {
                    return _reports.ToList();
                }
            }
        }

        public void Report((long Done, long Total) value)
        {
            lock (_reports)
            {
                _reports.Add(value);
            }
        }
    }

    private static byte[] Body(int size, byte seed = 7)
    {
        var bytes = new byte[size];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 31 + seed) & 0xFF);
        }

        return bytes;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string? RangeHeader(HttpRequestMessage request) =>
        request.Headers.TryGetValues("Range", out var values) ? string.Join(",", values) : null;

    private static (long Start, long End)? TryRange(HttpRequestMessage request)
    {
        var header = RangeHeader(request);
        if (header == null || !header.StartsWith("bytes=", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = header["bytes=".Length..].Split('-');
        if (parts.Length != 2 || !long.TryParse(parts[0], out var start) || !long.TryParse(parts[1], out var end) || start < 0 || end < start)
        {
            return null;
        }

        return (start, end);
    }

    /// <summary>A server over <paramref name="body"/>: Range request → 206 with Content-Range; otherwise → 200 full.</summary>
    private static HttpResponseMessage RangeResponse(byte[] body, HttpRequestMessage request, bool honourRange = true)
    {
        var range = honourRange ? TryRange(request) : null;
        if (range == null)
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        }

        var (start, end) = range.Value;
        end = Math.Min(end, body.Length - 1);
        var slice = body.AsSpan((int)start, (int)(end - start + 1)).ToArray();
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, body.Length);
        return response;
    }

    private static HttpResponseMessage PartialWithStream(byte[] data, long start, long end, long total, Stream stream)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, total);
        return response;
    }

    private static AgentUpdateInfo SetupInfo(byte[] body, string url = AssetUrl, string? fallback = null, string? sha = null, long? size = null, string version = "0.7.9") =>
        new()
        {
            Version = version,
            SetupUrl = url,
            SetupFallbackUrl = fallback,
            SetupSize = size ?? body.Length,
            SetupSha256 = sha ?? Sha(body),
        };

    /// <summary>A stream that delivers the data and then throws IOException (a dropped connection) instead of EOF.</summary>
    private sealed class FaultyStream : Stream
    {
        private readonly MemoryStream _inner;
        private int _left;

        public FaultyStream(byte[] data, int failAfter)
        {
            _inner = new MemoryStream(data, writable: false);
            _left = failAfter;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_left <= 0)
            {
                throw new IOException("simulated connection drop");
            }

            var take = Math.Min(count, _left);
            var read = _inner.Read(buffer, offset, take);
            _left -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (_left <= 0)
            {
                throw new IOException("simulated connection drop");
            }

            var take = Math.Min(buffer.Length, _left);
            var read = _inner.Read(buffer.Span[..take]);
            _left -= read;
            return read;
        }
    }

    /// <summary>Blocks the first read for <paramref name="delay"/> (the idle timeout cancels it), then delivers the data.</summary>
    private sealed class SlowStream : Stream
    {
        private readonly MemoryStream _inner;
        private readonly TimeSpan _delay;

        public SlowStream(byte[] data, TimeSpan delay)
        {
            _inner = new MemoryStream(data, writable: false);
            _delay = delay;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(_delay, cancellationToken).ConfigureAwait(false);
            var take = Math.Min(buffer.Length, (int)(_inner.Length - _inner.Position));
            return take <= 0 ? 0 : _inner.Read(buffer.Span[..take]);
        }
    }

    /// <summary>Never delivers a byte; waits until the caller's token is cancelled.</summary>
    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    // ------------------------------------------------------------------ pure helpers

    [Fact]
    public void PartsForSize_IsTheCeilingOf16MiB_ClampedTo2Through6()
    {
        Assert.Equal(2, SetupDownloader.PartsForSize(0));
        Assert.Equal(2, SetupDownloader.PartsForSize(-1));
        Assert.Equal(2, SetupDownloader.PartsForSize(1024 * 1024));            // 1 MiB → 1 part → clamp 2
        Assert.Equal(2, SetupDownloader.PartsForSize(16L * 1024 * 1024));       // exactly 16 MiB → 1 part → clamp 2
        Assert.Equal(2, SetupDownloader.PartsForSize(16L * 1024 * 1024 + 1));   // just over 16 MiB → ceil = 2
        Assert.Equal(3, SetupDownloader.PartsForSize(33L * 1024 * 1024));       // 33 MiB → ceil = 3
        Assert.Equal(4, SetupDownloader.PartsForSize(62_830_959));              // the real Setup: ceil(62.8 MiB / 16 MiB) = 4
        Assert.Equal(6, SetupDownloader.PartsForSize(160L * 1024 * 1024));      // 10 parts → clamp 6
    }

    [Fact]
    public void RedactUrl_RemovesOnlyTheQueryString()
    {
        Assert.Equal("https://sourcecraft.dev/api/attachments/42", SetupDownloader.RedactUrl("https://sourcecraft.dev/api/attachments/42"));
        Assert.Equal("https://storage.yandexcloud.net/bucket/obj", SetupDownloader.RedactUrl("https://storage.yandexcloud.net/bucket/obj?signature=abc&expires=1"));
        Assert.Equal("https://example.org/", SetupDownloader.RedactUrl("https://example.org/?a=1"));
        Assert.Equal(string.Empty, SetupDownloader.RedactUrl(null));
        Assert.Equal(string.Empty, SetupDownloader.RedactUrl(string.Empty));
    }

    [Fact]
    public void FormatMegabytes_UsesDecimalMegabytes_AndTheLanguageSeparator()
    {
        Assert.Equal("62,8 МБ", SetupDownloader.FormatMegabytes(62_830_959, "ru"));
        Assert.Equal("62.8 MB", SetupDownloader.FormatMegabytes(62_830_959, "en"));
        Assert.Equal("0,0 МБ", SetupDownloader.FormatMegabytes(0, "ru"));
        Assert.Equal("0.0 MB", SetupDownloader.FormatMegabytes(0, "en"));
        Assert.Equal("1,0 МБ", SetupDownloader.FormatMegabytes(1_000_000, "ru"));
    }

    // ------------------------------------------------------------------ multi-part Range download

    [Fact]
    public async Task MultiPart_DownloadsRangeSegments_ConcatenatesExactBytes_AndReportsMonotonicProgress()
    {
        var body = Body(1_500_000); // 1.5 MB → ceil(1.5 MiB / 16 MiB) = 1 → clamp → 2 parts
        var info = SetupInfo(body);
        var log = new RecordingLogger();
        var progress = new ProgressCollector();
        using var dir = new TempDir();
        var handler = new StubHandler(request => RangeResponse(body, request));

        var path = await AgentUpdateInstaller.DownloadVerifiedSetupAsync(
            info, log, dir.Path, handler, progress: progress, retryDelay: TimeSpan.FromMilliseconds(1));

        Assert.Equal(Path.Combine(dir.Path, "SmartPC-Setup-0.7.9.exe"), path);
        Assert.Equal(body, await File.ReadAllBytesAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(dir.Path));

        // One GET probe (Range: bytes=0-0 → 206) and one GET per segment, each with its own Range.
        var requests = handler.Requests;
        Assert.Equal(3, requests.Count);
        Assert.Equal("bytes=0-0", requests[0].Range);
        var ranges = requests.Skip(1).Select(r => r.Range).ToList();
        Assert.Contains("bytes=0-749999", ranges);
        Assert.Contains("bytes=750000-1499999", ranges);
        Assert.All(requests, r => Assert.Equal(AssetUrl, r.Url));

        // Progress: monotonic, never above the total, and ends exactly at (total, total).
        var reports = progress.Reports;
        Assert.True(reports.Count >= 2, "the downloader must report progress while the bytes arrive");
        Assert.All(reports, p => Assert.Equal(body.Length, p.Total));
        for (var i = 1; i < reports.Count; i++)
        {
            Assert.True(reports[i].Done >= reports[i - 1].Done, $"progress went backwards: {reports[i - 1].Done} → {reports[i].Done}");
        }

        Assert.Equal((body.Length, body.Length), reports[^1]);
        Assert.Contains("AGENT_UPDATE download done version=0.7.9", log.All);
        Assert.Contains("parts=2 multi=1", log.All);
    }

    [Fact]
    public async Task ServerIgnoringRange_IsFetchedAsOneSingleStream()
    {
        var body = Body(1_500_000);
        using var dir = new TempDir();
        var log = new RecordingLogger();
        var dest = Path.Combine(dir.Path, "SmartPC-Setup-0.7.9.exe");
        var handler = new StubHandler(request => RangeResponse(body, request, honourRange: false)); // always 200 + full body

        var result = await SetupDownloader.DownloadAsync(
            new[] { AssetUrl }, dest, body.Length, Sha(body), log, retryDelay: TimeSpan.FromMilliseconds(1), handler: handler);

        Assert.False(result.MultiPart);
        Assert.Equal(1, result.Parts);
        Assert.Equal(body, await File.ReadAllBytesAsync(dest));
        Assert.Equal(new[] { dest }, Directory.GetFiles(dir.Path));

        // GET probe (Range: bytes=0-0 → 200) + one plain GET without Range.
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("bytes=0-0", handler.Requests[0].Range);
        Assert.Null(handler.Requests[1].Range);
        Assert.All(handler.Requests, r => Assert.Equal(AssetUrl, r.Url));
    }

    [Fact]
    public async Task DroppedSegment_IsResumedFromTheBytesAlreadyOnDisk()
    {
        var body = Body(1_500_000);
        var info = SetupInfo(body);
        var log = new RecordingLogger();
        using var dir = new TempDir();
        var dropped = 0;
        var handler = new StubHandler(request =>
        {
            var range = TryRange(request);
            if (range is { } r && r.Start == 0 && r.End > 0 && Interlocked.Exchange(ref dropped, 1) == 0)
            {
                // First attempt of the first segment: deliver 100 000 bytes, then drop the connection.
                var data = body.AsSpan((int)r.Start, (int)(Math.Min(r.End, body.Length - 1) - r.Start + 1)).ToArray();
                return PartialWithStream(data, r.Start, r.End, body.Length, new FaultyStream(data, failAfter: 100_000));
            }

            return RangeResponse(body, request);
        });

        var path = await AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, log, dir.Path, handler, retryDelay: TimeSpan.FromMilliseconds(1));

        Assert.Equal(body, await File.ReadAllBytesAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(dir.Path));

        var ranges = handler.Requests.Select(r => r.Range).ToList();
        Assert.Equal("bytes=0-0", ranges[0]);
        Assert.Contains("bytes=0-749999", ranges);            // the first attempt
        Assert.Contains("bytes=100000-749999", ranges);       // resumed from the 100 000 bytes already on disk
        Assert.Contains("bytes=750000-1499999", ranges);      // the other segment
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task SegmentWithNoBytesWithinTheIdleTimeout_IsRetried()
    {
        var body = Body(1_500_000);
        var info = SetupInfo(body);
        var log = new RecordingLogger();
        using var dir = new TempDir();
        var slowOnce = 0;
        var handler = new StubHandler(request =>
        {
            var range = TryRange(request);
            if (range is { } r && r.Start == 0 && r.End > 0 && Interlocked.Exchange(ref slowOnce, 1) == 0)
            {
                var data = body.AsSpan((int)r.Start, (int)(Math.Min(r.End, body.Length - 1) - r.Start + 1)).ToArray();
                return PartialWithStream(data, r.Start, r.End, body.Length, new SlowStream(data, TimeSpan.FromMilliseconds(300)));
            }

            return RangeResponse(body, request);
        });

        var path = await AgentUpdateInstaller.DownloadVerifiedSetupAsync(
            info, log, dir.Path, handler, timeout: TimeSpan.FromMilliseconds(100), retryDelay: TimeSpan.FromMilliseconds(1));

        Assert.Equal(body, await File.ReadAllBytesAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(dir.Path));
        // The slow request timed out without a byte → the same range was asked again (idle timeout is per request).
        Assert.Equal(2, handler.Requests.Count(r => r.Range == "bytes=0-749999"));
        Assert.Equal(4, handler.Requests.Count);
    }

    // ------------------------------------------------------------------ mirrors

    [Fact]
    public async Task PrimaryMirrorFails_TheSecondUrlIsUsedFromScratch()
    {
        var body = Body(1_500_000);
        var info = SetupInfo(body, AssetUrl, FallbackUrl);
        var log = new RecordingLogger();
        using var dir = new TempDir();
        var handler = new StubHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url == AssetUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("nope") };
            }

            return url == FallbackUrl ? RangeResponse(body, request) : new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var path = await AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, log, dir.Path, handler, retryDelay: TimeSpan.FromMilliseconds(1));

        Assert.Equal(body, await File.ReadAllBytesAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(dir.Path));

        // The primary got 3 probe attempts (500 is retryable), then the fallback was fetched in 3 requests (probe + 2 segments).
        Assert.Equal(3, handler.Requests.Count(r => r.Url == AssetUrl));
        Assert.Equal(3, handler.Requests.Count(r => r.Url == FallbackUrl));
        Assert.Contains($"AGENT_UPDATE mirror failed url={AssetUrl} code=http_status", log.All);
        Assert.Contains($"AGENT_UPDATE fallback url={FallbackUrl}", log.All);
        Assert.Contains($"AGENT_UPDATE download start version=0.7.9 size={body.Length} url={AssetUrl} fallback={FallbackUrl}", log.All);
        Assert.Contains("AGENT_UPDATE download parts=2 idle_timeout=60s deadline=900s mirrors=2", log.All);
        Assert.Contains($"AGENT_UPDATE download done version=0.7.9 size={body.Length} path={path} mirror={FallbackUrl} parts=2 multi=1", log.All);
    }

    // ------------------------------------------------------------------ size / SHA mismatch, cancellation

    [Fact]
    public async Task ShaMismatch_ThrowsAndLeavesNoFinalOrTempFiles()
    {
        var body = Body(1_500_000);
        var wrong = Body(1_500_000, seed: 9);
        using var dir = new TempDir();
        var log = new RecordingLogger();
        var dest = Path.Combine(dir.Path, "SmartPC-Setup-0.7.9.exe");
        var handler = new StubHandler(request => RangeResponse(body, request));

        var ex = await Assert.ThrowsAsync<AgentUpdateException>(() => SetupDownloader.DownloadAsync(
            new[] { AssetUrl }, dest, body.Length, Sha(wrong), log, retryDelay: TimeSpan.FromMilliseconds(1), handler: handler));

        Assert.Equal("sha_mismatch", ex.Code);
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task SizeMismatch_ThrowsAndLeavesNoFinalOrTempFiles()
    {
        var body = Body(1_500_000);
        using var dir = new TempDir();
        var log = new RecordingLogger();
        var dest = Path.Combine(dir.Path, "SmartPC-Setup-0.7.9.exe");
        var handler = new StubHandler(request => RangeResponse(body, request));

        // The server reports a different total in Content-Range → size_mismatch at the probe.
        var ex = await Assert.ThrowsAsync<AgentUpdateException>(() => SetupDownloader.DownloadAsync(
            new[] { AssetUrl }, dest, body.Length + 16, Sha(body), log, retryDelay: TimeSpan.FromMilliseconds(1), handler: handler));

        Assert.Equal("size_mismatch", ex.Code);
        Assert.Empty(Directory.GetFiles(dir.Path));
        Assert.Contains($"AGENT_UPDATE mirror failed url={AssetUrl} code=size_mismatch", log.All);
    }

    [Fact]
    public async Task Cancellation_IsMappedToCancelled_AndDeletesTempFiles()
    {
        var body = Body(1_500_000);
        var info = SetupInfo(body);
        var log = new RecordingLogger();
        using var dir = new TempDir();
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(request =>
        {
            var range = TryRange(request);
            return range is { } r && r.End > 0
                ? PartialWithStream(Array.Empty<byte>(), r.Start, r.End, body.Length, new HangingStream())
                : RangeResponse(body, request);
        });

        cts.CancelAfter(150);
        var ex = await Assert.ThrowsAsync<AgentUpdateException>(() => AgentUpdateInstaller.DownloadVerifiedSetupAsync(
            info, log, dir.Path, handler, timeout: TimeSpan.FromSeconds(30), ct: cts.Token, retryDelay: TimeSpan.FromMilliseconds(1)));

        Assert.Equal("cancelled", ex.Code);
        Assert.Empty(Directory.GetFiles(dir.Path));
        Assert.Contains("AGENT_UPDATE download cancelled", log.All);
    }

    // ------------------------------------------------------------------ redirects: a fresh signed URL per request

    [Fact]
    public async Task AssetRedirect_FollowsAFresh302ForEveryRangeRequest_AndOnRetry_KeepingRangeOnEveryHop()
    {
        var body = Body(1_500_000);
        var info = SetupInfo(body, AssetUrl);
        var log = new RecordingLogger();
        using var dir = new TempDir();
        var signed = 0;
        var dropped = 0;
        var handler = new StubHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url == AssetUrl)
            {
                // Every request to the asset URL gets a NEW signed storage URL (the real URL lives ~60 s and must not
                // be cached by the downloader).
                var n = Interlocked.Increment(ref signed);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri($"{StorageBase}?signature=sig{n}");
                return redirect;
            }

            if (url.StartsWith(StorageBase, StringComparison.Ordinal))
            {
                var range = TryRange(request);
                if (range is { } r && r.Start == 0 && r.End > 0 && Interlocked.Exchange(ref dropped, 1) == 0)
                {
                    // The first segment's storage request drops after 100 000 bytes → the retry must go back to the
                    // asset URL for a fresh 302 (and keep Range), resuming from the bytes already on disk.
                    var data = body.AsSpan((int)r.Start, (int)(Math.Min(r.End, body.Length - 1) - r.Start + 1)).ToArray();
                    return PartialWithStream(data, r.Start, r.End, body.Length, new FaultyStream(data, failAfter: 100_000));
                }

                Assert.NotNull(RangeHeader(request));
                return RangeResponse(body, request);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var path = await AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, log, dir.Path, handler, retryDelay: TimeSpan.FromMilliseconds(1));

        Assert.Equal(body, await File.ReadAllBytesAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(dir.Path));

        // probe + segment 0 + segment 0 retry + segment 1, each starting at the asset URL.
        var toAsset = handler.Requests.Where(r => r.Url == AssetUrl).ToList();
        Assert.Equal(4, toAsset.Count);
        Assert.All(toAsset, r => Assert.NotNull(r.Range));            // Range is sent on the request to the asset URL…
        Assert.Contains(toAsset, r => r.Range == "bytes=100000-749999");

        // …and again on the redirected storage request (same Range per hop).
        var toStorage = handler.Requests.Where(r => r.Url.StartsWith(StorageBase, StringComparison.Ordinal)).ToList();
        Assert.Equal(4, toStorage.Count);
        Assert.All(toStorage, r => Assert.NotNull(r.Range));
        Assert.Contains(toStorage, r => r.Range == "bytes=100000-749999");
        Assert.Equal(4, signed);                                     // a fresh signed URL for every request
        Assert.Equal(4, toStorage.Select(r => r.Url).Distinct().Count());
    }

    [Fact]
    public async Task AssetRedirect_WithALongSignedUrlAndEncodedSpaces_IsFollowed_NotRefusedAsInsecure()
    {
        // v0.7.9 (M1 of the 0.7.9 review): the real SourceCraft asset 302 points to a signed storage URL of ~531 chars
        // whose response-content-disposition decodes to a space (…attachment%3B%20filename%3D…). A redirect target is
        // not a feed field: it must be followed (Range kept on the storage hop, exact bytes), not refused by the feed
        // validator's 500-char/no-whitespace rule — the old bug turned the SourceCraft primary into "insecure" and sent
        // every download to the GitHub fallback.
        var body = Body(1_500_000);
        var info = SetupInfo(body, AssetUrl);
        var log = new RecordingLogger();
        using var dir = new TempDir();
        const string signedPrefix = "https://storage.yandexcloud.net/yc-sourcecraft-attachments-storage/releaseAsset_158789027074456457?response-content-disposition=attachment%3B%20filename%3D%22SmartPC-Setup-0.7.9.exe%22&response-content-type=application%2Foctet-stream&X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=YCAJEvExample%2F20261231%2Fru-central1%2Fs3%2Faws4_request&X-Amz-Date=20261231T122000Z&X-Amz-Expires=3600&X-Amz-SignedHeaders=host&X-Amz-Signature=";
        var longStorage = signedPrefix + new string('a', 64) + "&signature=sig";
        Assert.True(longStorage.Length > AgentUpdateFeed.MaxUrlLength);
        Assert.Contains("%20", longStorage);
        // The decoded form (what Uri.ToString() gives, and what the feed validator used to see) is longer than 500 and
        // contains a space → the feed validator (rightly) rejects it; the redirect check must not use that validator.
        var decoded = new Uri(longStorage).ToString();
        Assert.True(decoded.Length > AgentUpdateFeed.MaxUrlLength);
        Assert.Contains(" ", decoded);
        Assert.False(AgentUpdateFeed.IsUsableHttpsUrl(decoded));

        var assetHits = 0;
        var handler = new StubHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url == AssetUrl)
            {
                Interlocked.Increment(ref assetHits);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(longStorage); // the >500-char, %20-encoding signed URL
                return redirect;
            }

            if (url.StartsWith("https://storage.yandexcloud.net/", StringComparison.Ordinal))
            {
                return RangeResponse(body, request);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var path = await AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, log, dir.Path, handler, retryDelay: TimeSpan.FromMilliseconds(1));

        Assert.Equal(body, await File.ReadAllBytesAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(dir.Path));
        Assert.Equal(3, assetHits); // probe + 2 segments, each starting at the asset URL
        var toStorage = handler.Requests.Where(r => r.Url.StartsWith("https://storage.yandexcloud.net/", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, toStorage.Count);
        Assert.All(toStorage, r => Assert.NotNull(r.Range)); // Range is sent on the redirected storage hop

        // The primary mirror is NOT refused as insecure: no "mirror failed"/"insecure" at all, done via the asset URL.
        Assert.DoesNotContain("code=insecure", log.All);
        Assert.DoesNotContain("mirror failed", log.All);
        Assert.Contains($"AGENT_UPDATE download done version=0.7.9 size={body.Length} path={path} mirror={AssetUrl} parts=2 multi=1", log.All);

        // The initial feed field keeps its limit: a >500-char https setup_url is still refused by the installer wrapper
        // (before any request) — the relaxed rule is for redirect targets only.
        var longInitial = new AgentUpdateInfo { Version = "0.7.9", SetupUrl = longStorage, SetupSize = body.Length, SetupSha256 = Sha(body) };
        var never = new StubHandler(_ => throw new InvalidOperationException("must not be called"));
        var refused = await Assert.ThrowsAsync<AgentUpdateException>(() =>
            AgentUpdateInstaller.DownloadVerifiedSetupAsync(longInitial, log, dir.Path, never));
        Assert.Equal("insecure", refused.Code);
        Assert.Empty(never.Requests);
    }

    [Fact]
    public async Task RedirectToHttp_IsRefused_AsInsecure()
    {
        var body = Body(1_500_000);
        using var dir = new TempDir();
        var log = new RecordingLogger();
        var dest = Path.Combine(dir.Path, "SmartPC-Setup-0.7.9.exe");
        var handler = new StubHandler(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri("http://storage.example/SmartPC-Setup-0.7.9.exe?signature=sig");
            return redirect;
        });

        var ex = await Assert.ThrowsAsync<AgentUpdateException>(() => SetupDownloader.DownloadAsync(
            new[] { AssetUrl }, dest, body.Length, Sha(body), log, retryDelay: TimeSpan.FromMilliseconds(1), handler: handler));

        Assert.Equal("insecure", ex.Code);
        Assert.Empty(Directory.GetFiles(dir.Path));
        Assert.Contains($"AGENT_UPDATE mirror failed url={AssetUrl} code=insecure", log.All);
        Assert.Single(handler.Requests); // one request to the https asset URL; the http:// hop is refused before any request
    }

    [Fact]
    public async Task MoreThanFiveRedirects_IsRefused()
    {
        var body = Body(1_500_000);
        using var dir = new TempDir();
        var log = new RecordingLogger();
        var dest = Path.Combine(dir.Path, "SmartPC-Setup-0.7.9.exe");
        var handler = new StubHandler(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://loop.example/next");
            return redirect;
        });

        var ex = await Assert.ThrowsAsync<AgentUpdateException>(() => SetupDownloader.DownloadAsync(
            new[] { AssetUrl }, dest, body.Length, Sha(body), log, retryDelay: TimeSpan.FromMilliseconds(1), handler: handler));

        Assert.Equal("download", ex.Code); // too_many_redirects is not retryable; the mirror loop maps it to "download"
        Assert.Empty(Directory.GetFiles(dir.Path));
        Assert.Contains("code=too_many_redirects", log.All);
        Assert.Equal(SetupDownloader.MaxRedirects + 1, handler.Requests.Count);
    }
}
