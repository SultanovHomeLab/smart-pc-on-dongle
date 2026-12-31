using System.Net;
using System.Net.Http;
using System.Text;
using AlicePC.Update;
using Xunit;

namespace AlicePC.Tests;

/// <summary>v0.3.1 (review 0.3.0 m1): the updater's HTTPS-only fetcher — plain http and insecure redirects are
/// refused, redirects are followed only over https, responses are bounded and timeouts are honoured.</summary>
public class HttpFetchTests
{
    private const string UserAgent = "SmartPC/0.3.1-test";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
            : this((request, _) => Task.FromResult(respond(request)))
        {
        }

        public List<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return _respond(request, cancellationToken);
        }
    }

    /// <summary>Stream that reports CanSeek=false so StreamContent sends no Content-Length (chunked/streaming server).</summary>
    private sealed class NonSeekableStream : MemoryStream
    {
        public NonSeekableStream(byte[] data) : base(data, writable: false)
        {
        }

        public override bool CanSeek => false;
    }

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static HttpResponseMessage StreamingOk(byte[] body) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(new NonSeekableStream(body)) };

    [Fact]
    public async Task Http_RefusesPlainHttp_AndInsecureRedirects()
    {
        // Plain http is refused before any request is made.
        var never = new StubHandler(_ => throw new InvalidOperationException("must not be called"));
        var ex = await Assert.ThrowsAsync<HttpFetchException>(() =>
            FirmwareHttp.GetBytesAsync("http://example.org/smartpc-manifest.json", FirmwareHttp.MaxManifestBytes, TimeSpan.FromSeconds(5), UserAgent, handler: never));
        Assert.Equal("insecure_url", ex.Code);
        Assert.Empty(never.Requests);

        var exImage = await Assert.ThrowsAsync<HttpFetchException>(() =>
            FirmwareHttp.GetBytesAsync("http://example.org/smartpc-0.3.1.bin", FirmwareHttp.MaxManifestBytes, TimeSpan.FromSeconds(5), UserAgent, handler: never));
        Assert.Equal("insecure_url", exImage.Code);

        // https → http redirect: the second (insecure) hop must not be requested.
        var toHttp = new StubHandler(_ => Redirect("http://insecure.example.org/smartpc-manifest.json"));
        var ex2 = await Assert.ThrowsAsync<HttpFetchException>(() =>
            FirmwareHttp.GetBytesAsync("https://example.org/smartpc-manifest.json", FirmwareHttp.MaxManifestBytes, TimeSpan.FromSeconds(5), UserAgent, handler: toHttp));
        Assert.Equal("redirect_insecure", ex2.Code);
        Assert.Single(toHttp.Requests);
        Assert.Equal("https://example.org/smartpc-manifest.json", toHttp.Requests[0]);

        // An absolute redirect whose scheme is plain http (also written in upper case) is refused as well.
        var absoluteToHttp = new StubHandler(_ => Redirect("HTTP://insecure.example.org/manifest.json"));
        var ex3 = await Assert.ThrowsAsync<HttpFetchException>(() =>
            FirmwareHttp.GetBytesAsync("https://example.org/smartpc-manifest.json", FirmwareHttp.MaxManifestBytes, TimeSpan.FromSeconds(5), UserAgent, handler: absoluteToHttp));
        Assert.Equal("redirect_insecure", ex3.Code);
        Assert.Single(absoluteToHttp.Requests);
    }

    [Fact]
    public async Task Http_FollowsHttpsRedirects_Only_AndReportsFinalUrl()
    {
        var hop = 0;
        var handler = new StubHandler(request =>
        {
            hop++;
            return hop switch
            {
                1 => Redirect("/releases/smartpc-manifest.json"),
                2 => Redirect("https://cdn.example.org/smartpc-manifest.json"),
                _ => Ok(Encoding.UTF8.GetBytes("{\"ok\":true}")),
            };
        });

        var fetched = await FirmwareHttp.GetBytesAsync("https://example.org/latest", FirmwareHttp.MaxManifestBytes, TimeSpan.FromSeconds(5), UserAgent, handler: handler);
        Assert.Equal("https://cdn.example.org/smartpc-manifest.json", fetched.FinalUrl);
        Assert.Equal("{\"ok\":true}", Encoding.UTF8.GetString(fetched.Bytes));
        Assert.Equal(
            new[]
            {
                "https://example.org/latest",
                "https://example.org/releases/smartpc-manifest.json",
                "https://cdn.example.org/smartpc-manifest.json",
            },
            handler.Requests);

        // A protocol-relative redirect ("//host/path") over an https base stays https and is followed.
        var protocolRelative = new StubHandler(request => request.RequestUri!.AbsoluteUri == "https://example.org/start"
            ? Redirect("//cdn.example.org/manifest.json")
            : Ok(new byte[] { 1, 2, 3 }));
        var fetched2 = await FirmwareHttp.GetBytesAsync("https://example.org/start", 1024, TimeSpan.FromSeconds(5), UserAgent, handler: protocolRelative);
        Assert.Equal("https://cdn.example.org/manifest.json", fetched2.FinalUrl);
        Assert.Equal(new byte[] { 1, 2, 3 }, fetched2.Bytes);
    }

    [Fact]
    public async Task Http_RejectsTooManyRedirects_AndNonSuccessStatuses()
    {
        var loop = new StubHandler(_ => Redirect("/again"));
        var ex = await Assert.ThrowsAsync<HttpFetchException>(() =>
            FirmwareHttp.GetBytesAsync("https://example.org/start", 1024, TimeSpan.FromSeconds(5), UserAgent, handler: loop));
        Assert.Equal("too_many_redirects", ex.Code);
        Assert.Equal(FirmwareHttp.MaxRedirects + 1, loop.Requests.Count);

        var missing = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var ex2 = await Assert.ThrowsAsync<HttpFetchException>(() =>
            FirmwareHttp.GetBytesAsync("https://example.org/missing.json", 1024, TimeSpan.FromSeconds(5), UserAgent, handler: missing));
        Assert.Equal("http_status", ex2.Code);
    }

    [Fact]
    public async Task Http_RejectsOversizedManifestAndImage()
    {
        // Manifest with Content-Length above the cap: refused before the body is read.
        var big = new byte[FirmwareHttp.MaxManifestBytes + 1];
        var declared = new StubHandler(_ => Ok(big));
        var ex = await Assert.ThrowsAsync<HttpFetchException>(() =>
            FirmwareHttp.GetBytesAsync("https://example.org/smartpc-manifest.json", FirmwareHttp.MaxManifestBytes, TimeSpan.FromSeconds(5), UserAgent, handler: declared));
        Assert.Equal("too_large", ex.Code);

        // Streaming server without Content-Length: cut off while streaming at the cap.
        var streaming = new byte[FirmwareHttp.MaxManifestBytes + 20000];
        var chunked = new StubHandler(_ => StreamingOk(streaming));
        var ex2 = await Assert.ThrowsAsync<HttpFetchException>(() =>
            FirmwareHttp.GetBytesAsync("https://example.org/smartpc-manifest.json", FirmwareHttp.MaxManifestBytes, TimeSpan.FromSeconds(5), UserAgent, handler: chunked));
        Assert.Equal("too_large", ex2.Code);

        // Image: the cap is the manifest's app_size (never above MaxImageBytes); one extra byte is refused while
        // streaming and never written past the cap.
        const int imageCap = 70000;
        var bigger = new byte[imageCap + 1];
        var imgHandler = new StubHandler(_ => StreamingOk(bigger));
        using var target = new MemoryStream();
        var ex3 = await Assert.ThrowsAsync<HttpFetchException>(() =>
            FirmwareHttp.DownloadAsync("https://example.org/smartpc-0.3.1.bin", target, imageCap, TimeSpan.FromSeconds(5), UserAgent, handler: imgHandler));
        Assert.Equal("too_large", ex3.Code);
        Assert.True(target.Length <= imageCap, $"wrote {target.Length} bytes, cap {imageCap}");

        Assert.True(FirmwareHttp.MaxImageBytes >= FirmwareUpdate.MaxAppSize);
        Assert.True(FirmwareUpdate.MaxAppSize <= FirmwareHttp.MaxImageBytes);
    }

    [Fact]
    public async Task Http_Timeout_IsReportedAsTimeout()
    {
        var slow = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(1500, ct);
            return Ok(Array.Empty<byte>());
        });
        var ex = await Assert.ThrowsAsync<HttpFetchException>(() =>
            FirmwareHttp.GetBytesAsync("https://example.org/smartpc-manifest.json", 1024, TimeSpan.FromMilliseconds(120), UserAgent, handler: slow));
        Assert.Equal("timeout", ex.Code);
    }

    [Fact]
    public async Task ManifestRedirect_RelativeAppUrl_ResolvesAgainstFinalUrl_AndDownloadsFromFinalLocation()
    {
        // v0.3.2 (review 0.3.1 m3): the manifest URL redirects to a CDN folder; a relative app_url must resolve
        // against the FINAL manifest URL (and the image is then fetched from that CDN folder).
        const string original = "https://example.org/latest/smartpc-manifest.json";
        const string final = "https://cdn.example.org/releases/0.3.2/smartpc-manifest.json";
        const string appUrl = "https://cdn.example.org/releases/0.3.2/smartpc-0.3.2.bin";
        const string sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var image = new byte[] { 0xE9, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09 };
        var manifestJson = $$"""
        {
          "schemaVersion": 1,
          "version": "0.3.2",
          "minVersion": "0.3.0",
          "notes": "Повышена надёжность обновления прошивки; улучшена индикация светодиода.",
          "app_size": 1525216,
          "app_sha256": "{{sha}}",
          "app_url": "smartpc-0.3.2.bin",
          "ota": { "chunk": 128, "window": 8 }
        }
        """;

        var handler = new StubHandler(request =>
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri == original)
            {
                return Redirect(final);
            }

            if (uri == final)
            {
                return Ok(Encoding.UTF8.GetBytes(manifestJson));
            }

            return uri == appUrl ? Ok(image) : new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var fetched = await FirmwareHttp.GetBytesAsync(original, FirmwareHttp.MaxManifestBytes, TimeSpan.FromSeconds(5), UserAgent, handler: handler);
        Assert.Equal(final, fetched.FinalUrl);
        var manifest = FirmwareUpdate.TryParse(Encoding.UTF8.GetString(fetched.Bytes), out var error);
        Assert.NotNull(manifest);
        Assert.Empty(error);
        Assert.Equal("smartpc-0.3.2.bin", manifest!.AppUrl);

        // Resolving against the ORIGINAL URL would point at example.org/latest (wrong folder — the pre-0.3.2 bug);
        // the UI now resolves against fetched.FinalUrl (m3 fix).
        Assert.Equal("https://example.org/latest/smartpc-0.3.2.bin", FirmwareUpdate.ResolveAppLocation(original, manifest.AppUrl));
        var appLocation = FirmwareUpdate.ResolveAppLocation(fetched.FinalUrl, manifest.AppUrl);
        Assert.Equal(appUrl, appLocation);

        using var downloaded = new MemoryStream();
        await FirmwareHttp.DownloadAsync(appLocation, downloaded, manifest.AppSize, TimeSpan.FromSeconds(5), UserAgent, handler: handler);
        Assert.Equal(image, downloaded.ToArray());
        Assert.Equal(new[] { original, final, appUrl }, handler.Requests);
    }
}
