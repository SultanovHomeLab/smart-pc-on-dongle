using System.Net;
using System.Net.Http;

namespace AlicePC.Update;

/// <summary>Failure of an HTTPS fetch with a machine-readable code (log/detail) and a message for the log.</summary>
public sealed class HttpFetchException : Exception
{
    public HttpFetchException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>
/// v0.3.1 (review 0.3.0 m1): HTTPS-only fetcher for the updater. Remote manifests/app images are fetched only
/// over HTTPS; plain http:// is refused before any request, and every redirect hop is validated so an
/// https → http downgrade is refused without following it (AllowAutoRedirect=false, manual hops, max 5).
/// Responses are streamed and bounded: manifest ≤ 256 KiB, image ≤ the slot limit (+ small reserve). A
/// Content-Length over the limit fails before reading the body; a chunked/lying server is cut off while streaming.
/// The optional handler parameter exists for tests (fake responses without TLS); production uses a non-redirecting
/// HttpClientHandler with the system TLS stack.
/// </summary>
public static class FirmwareHttp
{
    /// <summary>Max manifest size read into memory (alicepc-manifest.json is ~1-8 KiB).</summary>
    public const int MaxManifestBytes = 256 * 1024;

    /// <summary>Max app image the updater will ever download: the OTA slot (0x1E0000) + 64 KiB reserve. The
    /// manifest's own app_size (≤ slot) is used as the tighter limit for the actual download.</summary>
    public const int MaxImageBytes = FirmwareUpdate.MaxAppSize + 64 * 1024;

    public const int MaxRedirects = 5;
    private const int BufferSize = 64 * 1024;

    public sealed record FetchResult(byte[] Bytes, string FinalUrl);

    public static bool IsHttpsUrl(string? value) => FirmwareUpdate.IsHttpsUrl(value);

    /// <summary>Fetches a small resource (manifest) into memory with a hard size cap and a total timeout.</summary>
    public static async Task<FetchResult> GetBytesAsync(
        string url,
        long maxBytes,
        TimeSpan timeout,
        string userAgent,
        CancellationToken ct = default,
        HttpMessageHandler? handler = null)
    {
        using var buffer = new MemoryStream();
        var finalUrl = await DownloadAsync(url, buffer, maxBytes, timeout, userAgent, ct, handler).ConfigureAwait(false);
        return new FetchResult(buffer.ToArray(), finalUrl);
    }

    /// <summary>Streams a URL into <paramref name="destination"/>; returns the final (post-redirect) URL.</summary>
    public static async Task<string> DownloadAsync(
        string url,
        Stream destination,
        long maxBytes,
        TimeSpan timeout,
        string userAgent,
        CancellationToken ct = default,
        HttpMessageHandler? handler = null)
    {
        if (!IsHttpsUrl(url))
        {
            throw new HttpFetchException("insecure_url", $"refusing non-HTTPS URL: {url}");
        }

        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        using var ownHandler = handler == null
            ? new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None }
            : null;
        using var client = new HttpClient(handler ?? ownHandler!, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            var current = new Uri(url, UriKind.Absolute);
            for (var hop = 0; ; hop++)
            {
                if (!IsHttpsUrl(current.ToString()))
                {
                    throw new HttpFetchException("redirect_insecure", $"refusing non-HTTPS URL: {current}");
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;

                if (status is 301 or 302 or 303 or 307 or 308)
                {
                    var location = response.Headers.Location;
                    if (location == null)
                    {
                        throw new HttpFetchException("redirect", $"HTTP {status} without a Location header");
                    }

                    if (hop >= MaxRedirects)
                    {
                        throw new HttpFetchException("too_many_redirects", $"more than {MaxRedirects} redirects");
                    }

                    var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if (!IsHttpsUrl(next.ToString()))
                    {
                        // Do not follow: the next request would go over plain HTTP.
                        throw new HttpFetchException("redirect_insecure", $"redirect to non-HTTPS URL refused: {next}");
                    }

                    current = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpFetchException("http_status", $"HTTP {status}");
                }

                var declared = response.Content.Headers.ContentLength;
                if (declared.HasValue && declared.Value > maxBytes)
                {
                    throw new HttpFetchException("too_large", $"response is {declared.Value} bytes, limit is {maxBytes}");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                var buffer = new byte[BufferSize];
                long total = 0;
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), timeoutCts.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    total += read;
                    if (total > maxBytes)
                    {
                        throw new HttpFetchException("too_large", $"response exceeds the limit of {maxBytes} bytes");
                    }

                    await destination.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token).ConfigureAwait(false);
                }

                await destination.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                return current.ToString();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpFetchException("timeout", $"no complete response within {timeout.TotalSeconds:0.#} s");
        }
        catch (HttpRequestException ex)
        {
            throw new HttpFetchException("network", ex.Message);
        }
        catch (IOException ex)
        {
            throw new HttpFetchException("network", ex.Message);
        }
    }
}
