using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using AlicePC.Firmware;

namespace AlicePC.Tray;

/// <summary>
/// v0.6.0: renders the embedded pairing QR (<c>pairing-qr.png</c>, the same resource the flash wizard uses)
/// at a crisp size for the Status / Pairing tabs. The QR is never regenerated here — the embedded PNG is the single
/// source (528×528 = 33 modules × 16 px: a 25×25 QR code plus a 4-module quiet zone; payload
/// MT:-24J0S0.038Y617P910 / code 12863436235).
/// v0.7.0 (0.6.0 review N5): the display size is 198×198 = 33 × 6 px, an exact integer module size, and the image is
/// scaled with NearestNeighbor so every module stays a hard-edged 6×6 square at 100 %, 125 %, 150 % (bicubic at
/// 180 px produced fractional modules and soft edges; scanning from the screen was not verified in 0.6.0). The caller
/// shows it unscaled (PictureBoxSizeMode.Normal); the quiet zone is already in the PNG.
/// </summary>
internal static class PairingQr
{
    public static Bitmap? Create(int size) => Create(size, out _);

    public static Bitmap? Create(int size, out string? error)
    {
        error = null;
        try
        {
            using var stream = new MemoryStream(EmbeddedFirmware.PairingQrPng);
            using var source = new Bitmap(stream);
            var target = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(target))
            {
                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.SmoothingMode = SmoothingMode.None;
                g.CompositingQuality = CompositingQuality.AssumeLinear;
                g.DrawImage(source, new Rectangle(0, 0, size, size));
            }

            return target;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }
}
