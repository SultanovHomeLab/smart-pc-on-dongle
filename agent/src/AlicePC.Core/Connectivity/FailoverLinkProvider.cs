using AlicePC.Config;

namespace AlicePC.Connectivity;

/// <summary>
/// v0.4.0: USB-first failover link provider. USB (SerialLinkProvider, 303A:82A0) is always tried first;
/// if no USB channel is available and Wi‑Fi is enabled, WifiLinkProvider (discovery/manual + AUTH) is tried.
/// Exactly one channel is returned — the engine holds one link; USB and Wi‑Fi never control the dongle in
/// parallel (the firmware also rejects TCP while USB is mounted: usb_priority). When USB appears while a Wi‑Fi
/// session is active, the dongle closes the TCP connection and the engine reconnects through this provider,
/// which picks USB first. When USB disappears, the next attempt falls through to Wi‑Fi.
/// </summary>
public sealed class FailoverLinkProvider : IDongleLinkProvider, IWifiLinkInfo
{
    private readonly IDongleLinkProvider _usb;
    private readonly WifiLinkProvider _wifi;
    private string _transport = "none";

    /// <summary><paramref name="usb"/> is the SerialLinkProvider in production; tests inject a fake USB provider.</summary>
    public FailoverLinkProvider(IDongleLinkProvider usb, WifiLinkProvider wifi)
    {
        _usb = usb ?? throw new ArgumentNullException(nameof(usb));
        _wifi = wifi ?? throw new ArgumentNullException(nameof(wifi));
    }

    /// <summary>Transport of the last attempt: "usb", "wifi" or "none".</summary>
    public string TransportName => _transport;

    public string? LastAttemptDetail { get; private set; }

    public WifiLinkSnapshot WifiSnapshot => _wifi.WifiSnapshot;

    public IByteChannel? TryOpen(AgentConfig config, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 1. USB always has priority.
        IByteChannel? channel = null;
        try
        {
            channel = _usb.TryOpen(config, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            channel = null;
        }

        if (channel != null)
        {
            _transport = "usb";
            LastAttemptDetail = "USB: " + (_usb.LastAttemptDetail ?? "connected");
            return channel;
        }

        var usbDetail = _usb.LastAttemptDetail ?? "no USB dongle";

        // 2. Wi‑Fi fallback (only when enabled in the config).
        if (config?.Wifi?.Enabled == true)
        {
            try
            {
                channel = _wifi.TryOpen(config, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                channel = null;
            }

            if (channel != null)
            {
                _transport = "wifi";
                LastAttemptDetail = "Wi-Fi: " + (_wifi.LastAttemptDetail ?? "connected");
                return channel;
            }

            _transport = "none";
            LastAttemptDetail = $"USB: {usbDetail}; Wi-Fi: {_wifi.LastAttemptDetail ?? "no dongle"}";
            return null;
        }

        _transport = "none";
        LastAttemptDetail = $"USB: {usbDetail}; Wi-Fi: disabled";
        return null;
    }

    /// <summary>v0.6.0 (B1): the resume hint goes to the Wi‑Fi fallback (USB has no discovery cooldown).</summary>
    public void NoteResume(TimeSpan fastWindow) => _wifi.NoteResume(fastWindow);

    /// <summary>v0.7.0: the OTA-reboot fast discovery hint goes to the Wi‑Fi fallback.</summary>
    public void NoteOtaReboot(TimeSpan fastWindow) => _wifi.NoteOtaReboot(fastWindow);
}
