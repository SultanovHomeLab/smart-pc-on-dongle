using System.Net;
using System.Net.Sockets;
using System.Text;
using AlicePC.Connectivity;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.4.0: client side of the dongle AUTH handshake (net_ver=1). Vectors come from
/// tools/ref/wifi_auth_vectors.py; the mock dongle implements the firmware side of alice_net.c.
/// </summary>
public class WifiAuthTests
{
    private const string Token = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const string ClientNonce = "0123456789abcdeffedcba9876543210";
    private const string ServerNonce = "0f1e2d3c4b5a69788796a5b4c3d2e1f0";
    // v0.5.0: AUTH tag HomeLab-AUTH-v1 (was AlicePC-AUTH-v1); vectors match tools/ref/wifi_auth_vectors.py and firmware 0.5.0.
    private const string ServerProof = "bcec5df66951866c2796d67d720b07c88734004a795794bc8a8380a654fbfa74";
    private const string ClientProof = "8b17c9e8686f122d3c3e4e46c4d053dc7d6d9053833c07dc92ec4acc2bcd716b";
    private const string OtherToken = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";

    [Fact]
    public void Vectors_MatchFirmwareReference()
    {
        Assert.Equal(ServerProof, WifiAuth.ServerProofHex(Token, ClientNonce, ServerNonce));
        Assert.Equal(ClientProof, WifiAuth.ClientProofHex(Token, ClientNonce, ServerNonce));
        Assert.True(WifiAuth.FixedTimeHexEquals(ServerProof, ServerProof));
        Assert.False(WifiAuth.FixedTimeHexEquals(ServerProof, ClientProof));
        Assert.False(WifiAuth.FixedTimeHexEquals(ServerProof, ServerProof[..62]));
        Assert.False(WifiAuth.FixedTimeHexEquals(null, ServerProof));
        Assert.False(WifiAuth.FixedTimeHexEquals("zz", "zz"));
    }

    [Fact]
    public void TokenHelpers_Generate64LowercaseHex_AndValidateStrictly()
    {
        var a = WifiAuth.NewTokenHex();
        var b = WifiAuth.NewTokenHex();
        Assert.Equal(64, a.Length);
        Assert.Equal(64, b.Length);
        Assert.NotEqual(a, b);
        Assert.True(WifiAuth.IsValidTokenHex(a));
        Assert.All(a, ch => Assert.True(ch is >= '0' and <= '9' or >= 'a' and <= 'f'));
        Assert.Equal(a, WifiAuth.NormalizeTokenHex("  " + a.ToUpperInvariant() + "  "));
        Assert.True(WifiAuth.IsValidTokenHex(WifiAuth.NormalizeTokenHex(a.ToUpperInvariant())));

        Assert.False(WifiAuth.IsValidTokenHex(""));
        Assert.False(WifiAuth.IsValidTokenHex(a[..63]));
        Assert.False(WifiAuth.IsValidTokenHex(a + "0"));
        Assert.False(WifiAuth.IsValidTokenHex(a[..63] + "g"));
        Assert.Equal(a, WifiAuth.NormalizeTokenHex(a.ToUpperInvariant())); // stored/compared form is lowercase
        Assert.False(WifiAuth.TryDecodeToken("not-hex", out _));
        Assert.True(WifiAuth.TryDecodeToken(Token, out var key));
        Assert.Equal(32, key.Length);

        var nonce = WifiAuth.NewNonceHex();
        Assert.Equal(32, nonce.Length);
        Assert.True(WifiAuth.IsValidTokenHex(Token));
    }

    [Fact]
    public async Task Authenticate_MockDongle_Ok_AndClientProofIsCorrect()
    {
        await using var mock = new MockDongle();
        mock.WifiToken = Token;
        mock.Start();
        using var channel = TcpChannel.TryOpen("127.0.0.1", mock.Port, 1500, CancellationToken.None);
        Assert.NotNull(channel);

        var result = WifiAuth.Authenticate(channel!, Token, 2000, CancellationToken.None);

        Assert.True(result.Ok, $"expected Ok, got {result.Reason}: {result.Detail}");
        Assert.Equal(1, mock.AuthOkCount);
        Assert.Equal(1, mock.ProofReceivedCount);
        Assert.Equal(0, mock.AuthFailCount);
        Assert.Null(result.Reason);
    }

    [Fact]
    public async Task Authenticate_WrongToken_ClosesBeforeSendingProof()
    {
        await using var mock = new MockDongle();
        mock.WifiToken = Token;
        mock.Start();
        using var channel = TcpChannel.TryOpen("127.0.0.1", mock.Port, 1500, CancellationToken.None);
        Assert.NotNull(channel);

        var result = WifiAuth.Authenticate(channel!, OtherToken, 2000, CancellationToken.None);

        // The server proves knowledge of its token: a wrong client token fails on server_proof, before any proof
        // is sent. The dongle never sees a proof and does not count a failed AUTH (no rate-limit oracle).
        Assert.False(result.Ok);
        Assert.Equal("bad_server_proof", result.Reason);
        Assert.Equal(0, mock.ProofReceivedCount);
        Assert.Equal(0, mock.AuthFailCount);
        Assert.Equal(0, mock.AuthOkCount);
    }

    [Fact]
    public async Task Authenticate_ForeignServer_GetsNoProof()
    {
        // A foreign server that does not know the token cannot produce a valid server_proof: the client must close
        // without sending client_proof (so the token cannot be verified/brute-forced through this handshake).
        await using var mock = new MockDongle();
        mock.WifiToken = OtherToken;
        mock.Start();
        using var channel = TcpChannel.TryOpen("127.0.0.1", mock.Port, 1500, CancellationToken.None);
        Assert.NotNull(channel);

        var result = WifiAuth.Authenticate(channel!, Token, 2000, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("bad_server_proof", result.Reason);
        Assert.Equal(0, mock.ProofReceivedCount);
        Assert.Equal(0, mock.AuthFailCount);
    }

    [Fact]
    public async Task Authenticate_DongleErrors_AreMappedToReasons()
    {
        await AssertReasonAsync(mock => { mock.WifiToken = ""; }, "no_token");
        await AssertReasonAsync(mock => { mock.WifiToken = Token; mock.RejectAuthReason = "busy"; }, "busy");
        await AssertReasonAsync(mock => { mock.WifiToken = Token; mock.UsbMounted = true; }, "usb_priority");
        await AssertReasonAsync(mock => { mock.WifiToken = Token; mock.RejectAuthReason = "bad_arg"; }, "bad_arg");
        await AssertReasonAsync(mock => { mock.WifiToken = Token; mock.RejectAuthAtProof = true; }, "bad_auth");
    }

    private static async Task AssertReasonAsync(Action<MockDongle> configure, string expected)
    {
        await using var mock = new MockDongle();
        configure(mock);
        mock.Start();
        using var channel = TcpChannel.TryOpen("127.0.0.1", mock.Port, 1500, CancellationToken.None);
        Assert.NotNull(channel);
        var result = WifiAuth.Authenticate(channel!, Token, 2000, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal(expected, result.Reason);
        if (expected == "bad_auth")
        {
            // bad_auth only happens after the client proof (e.g. the token changed between challenge and proof).
            Assert.Equal(1, mock.ProofReceivedCount);
            Assert.Equal(1, mock.AuthFailCount);
        }
        else
        {
            Assert.Equal(0, mock.ProofReceivedCount);
        }
    }

    [Fact]
    public async Task Authenticate_InvalidToken_ReturnsTokenMissing_WithoutConnecting()
    {
        await using var mock = new MockDongle();
        mock.WifiToken = Token;
        mock.Start();
        using var channel = TcpChannel.TryOpen("127.0.0.1", mock.Port, 1500, CancellationToken.None);
        Assert.NotNull(channel);

        var result = WifiAuth.Authenticate(channel!, "not-a-token", 500, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("token_missing", result.Reason);
        Assert.Equal(0, mock.AuthOkCount);
        Assert.Equal(0, mock.ProofReceivedCount);
    }

    [Fact]
    public async Task Authenticate_SilentServer_TimesOutAsNoAnswer()
    {
        await using var server = new ScriptedServer(_ => null);
        using var channel = TcpChannel.TryOpen("127.0.0.1", server.Port, 1500, CancellationToken.None);
        Assert.NotNull(channel);

        var result = WifiAuth.Authenticate(channel!, Token, 250, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("no_answer", result.Reason);
    }

    [Fact]
    public async Task Authenticate_MalformedChallenge_IsRejectedBeforeCrypto()
    {
        await using var server = new ScriptedServer(line =>
            line.StartsWith("@A|AUTH|", StringComparison.Ordinal)
                ? "@A|AUTH|ver=1|challenge=zzzz|server_proof=" + new string('0', 64)
                : null);
        using var channel = TcpChannel.TryOpen("127.0.0.1", server.Port, 1500, CancellationToken.None);
        Assert.NotNull(channel);

        var result = WifiAuth.Authenticate(channel!, Token, 800, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("bad_challenge", result.Reason);
    }

    [Fact]
    public async Task Authenticate_ConnectionClosed_DoesNotHangOrReportOk()
    {
        await using var server = new ScriptedServer(_ => null, closeImmediately: true);
        using var channel = TcpChannel.TryOpen("127.0.0.1", server.Port, 1500, CancellationToken.None);
        Assert.NotNull(channel);

        var result = WifiAuth.Authenticate(channel!, Token, 800, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains(result.Reason, new[] { "io_error", "bad_challenge", "no_answer", "bad_auth" });
    }

    [Fact]
    public async Task Authenticate_Cancellation_IsHonoured()
    {
        await using var server = new ScriptedServer(_ => null);
        using var channel = TcpChannel.TryOpen("127.0.0.1", server.Port, 1500, CancellationToken.None);
        Assert.NotNull(channel);
        using var cts = new CancellationTokenSource(120);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Task.Run(() => WifiAuth.Authenticate(channel!, Token, 2000, cts.Token)));
    }

    /// <summary>Minimal one-connection TCP server that replies with one scripted line per received line.</summary>
    private sealed class ScriptedServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _task;

        public ScriptedServer(Func<string, string?> onLine, bool closeImmediately = false)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _task = Task.Run(async () =>
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    if (closeImmediately)
                    {
                        return;
                    }

                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
                    using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
                    while (!_cts.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                        if (line == null)
                        {
                            break;
                        }

                        var reply = onLine(line);
                        if (reply == null)
                        {
                            continue;
                        }

                        await writer.WriteLineAsync(reply).ConfigureAwait(false);
                        await writer.FlushAsync().ConfigureAwait(false);
                    }
                }
                catch
                {
                    // test server: shutdown/closed
                }
            });
        }

        public int Port { get; }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
            }
            catch
            {
                // ignore
            }

            try
            {
                await _task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }

            _cts.Dispose();
        }
    }
}
