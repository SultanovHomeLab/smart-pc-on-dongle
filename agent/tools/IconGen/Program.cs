using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Text;

namespace IconGen;

/// <summary>
/// Reproducible generator for Smart PC app/tray icons and Inno Setup wizard images (Home Lab).
/// Usage: IconGen &lt;assets-output-dir&gt;
/// </summary>
internal static class Program
{
    private static readonly Color AccentA = Color.FromArgb(37, 99, 235);
    private static readonly Color AccentB = Color.FromArgb(79, 70, 229);
    private static readonly Color Connected = Color.FromArgb(34, 197, 94);
    private static readonly Color Disconnected = Color.FromArgb(245, 158, 11);
    private static readonly Color Unavailable = Color.FromArgb(239, 68, 68);

    private static int Main(string[] args)
    {
        var outDir = args.Length > 0 ? args[0] : Path.Combine("..", "..", "src", "AlicePC.App", "Assets");
        Directory.CreateDirectory(outDir);

        var sizes = new[] { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        WriteIco(Path.Combine(outDir, "alicepc.ico"), sizes.Select(DrawAppIcon).ToList());
        // v0.7.13: tray icons use the whole tile with a coloured status ring around the rounded square,
        // not the big bottom-right status dot that covered most of the power glyph at 16-24 px.
        WriteIco(Path.Combine(outDir, "tray-connected.ico"), sizes.Where(s => s <= 128).Select(s => DrawTrayIcon(s, Connected)).ToList());
        WriteIco(Path.Combine(outDir, "tray-disconnected.ico"), sizes.Where(s => s <= 128).Select(s => DrawTrayIcon(s, Disconnected)).ToList());
        WriteIco(Path.Combine(outDir, "tray-unavailable.ico"), sizes.Where(s => s <= 128).Select(s => DrawTrayIcon(s, Unavailable)).ToList());

        using (var png = DrawAppIcon(256))
        {
            png.Save(Path.Combine(outDir, "alicepc-256.png"), ImageFormat.Png);
        }

        // Inno Setup 6.6+ default wizard image areas at 100%: 202x386 (left image) and 58x58 (small top-right image).
        using (var image = DrawWizardImage(202, 386))
        {
            image.Save(Path.Combine(outDir, "wizard-image.bmp"), ImageFormat.Bmp);
            image.Save(Path.Combine(outDir, "wizard-image-preview.png"), ImageFormat.Png);
        }

        using (var small = DrawWizardSmall(58))
        {
            small.Save(Path.Combine(outDir, "wizard-small.bmp"), ImageFormat.Bmp);
        }

        Console.WriteLine($"Generated icons + wizard images in {Path.GetFullPath(outDir)}");
        return 0;
    }

    /// <summary>
    /// v0.7.13: tray icon = the app tile filling the canvas + a coloured status ring along the rounded-square
    /// outline instead of a status dot. Green = connected, orange = disconnected, red = unavailable.
    /// The ring is drawn inside the same tile bounds, so the tile is larger than the old 89% one and the
    /// power glyph stays fully visible at 16-24 px. The app/wizard icon is unaffected.
    /// </summary>
    private static Bitmap DrawTrayIcon(int size, Color status)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        // The tile fills almost the whole canvas (only a 2% outer margin for antialiasing).
        var inset = size * 0.02f;
        var rect = new RectangleF(inset, inset, size - 2 * inset, size - 2 * inset);
        var radius = size * 0.24f;
        using (var path = RoundedRect(rect, radius))
        using (var brush = new LinearGradientBrush(rect, AccentA, AccentB, 45f))
        {
            g.FillPath(brush, path);
        }

        if (size >= 32)
        {
            using var highlight = new LinearGradientBrush(new RectangleF(0, 0, size, size * 0.55f), Color.FromArgb(55, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f);
            using var path = RoundedRect(rect, radius);
            g.FillPath(highlight, path);
        }

        // White power glyph, centred and slightly larger than in the plain app icon.
        var cx = size / 2f;
        var cy = size / 2f;
        var r = size * 0.225f;
        var penWidth = Math.Max(1.5f, size * 0.085f);
        using (var pen = new Pen(Color.White, penWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawArc(pen, cx - r, cy - r + size * 0.02f, 2 * r, 2 * r, 302f, 296f);
            g.DrawLine(pen, cx, cy - r * 1.18f, cx, cy - r * 0.10f);
        }

        // Coloured status ring inside the tile edge (no extra padding, no covering dot).
        var ringWidth = Math.Max(1.5f, size * 0.085f);
        var ringInset = inset + ringWidth / 2f;
        var ringRect = new RectangleF(ringInset, ringInset, size - 2 * ringInset, size - 2 * ringInset);
        var ringRadius = Math.Max(1f, radius - ringWidth / 2f);
        using (var ringPath = RoundedRect(ringRect, ringRadius))
        using (var ringPen = new Pen(status, ringWidth) { LineJoin = LineJoin.Round })
        {
            g.DrawPath(ringPen, ringPath);
        }

        return bmp;
    }

    private static Bitmap DrawAppIcon(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        var inset = size * 0.055f;
        var rect = new RectangleF(inset, inset, size - 2 * inset, size - 2 * inset);
        var radius = size * 0.23f;
        using (var path = RoundedRect(rect, radius))
        using (var brush = new LinearGradientBrush(rect, AccentA, AccentB, 45f))
        {
            g.FillPath(brush, path);
        }

        // Soft top highlight for a slightly glossy look
        if (size >= 32)
        {
            using var highlight = new LinearGradientBrush(new RectangleF(0, 0, size, size * 0.55f), Color.FromArgb(55, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f);
            using var path = RoundedRect(rect, radius);
            g.FillPath(highlight, path);
        }

        // Power glyph
        var cx = size / 2f;
        var cy = size / 2f;
        var r = size * 0.215f;
        var penWidth = Math.Max(1.4f, size * 0.082f);
        using (var pen = new Pen(Color.White, penWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawArc(pen, cx - r, cy - r + size * 0.02f, 2 * r, 2 * r, 302f, 296f);
            g.DrawLine(pen, cx, cy - r * 1.18f, cx, cy - r * 0.10f);
        }

        return bmp;
    }

    private static Bitmap DrawWizardImage(int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        using (var bg = new LinearGradientBrush(new Rectangle(0, 0, width, height), Color.FromArgb(15, 23, 42), Color.FromArgb(67, 56, 202), 65f))
        {
            g.FillRectangle(bg, 0, 0, width, height);
        }

        // Decorative circles
        using (var glow = new SolidBrush(Color.FromArgb(30, 255, 255, 255)))
        {
            g.FillEllipse(glow, width * 0.45f, height * 0.62f, width * 1.2f, width * 1.2f);
            g.FillEllipse(glow, -width * 0.7f, height * 0.08f, width * 1.1f, width * 1.1f);
        }

        // Icon badge in the middle-upper area
        var iconSize = 92;
        var iconTop = height * 0.22f;
        using (var icon = DrawAppIcon(iconSize))
        {
            g.DrawImage(icon, (width - iconSize) / 2f, iconTop, iconSize, iconSize);
        }

        using (var titleFont = new Font("Segoe UI", 24f, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var subFont = new Font("Segoe UI", 13f, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var white = new SolidBrush(Color.White))
        using (var soft = new SolidBrush(Color.FromArgb(200, 255, 255, 255)))
        using (var center = new StringFormat { Alignment = StringAlignment.Center })
        {
            g.DrawString("Smart PC", titleFont, white, new RectangleF(0, iconTop + iconSize + 24, width, 36), center);
            g.DrawString("Home Lab\nRemote power for your PC", subFont, soft, new RectangleF(0, iconTop + iconSize + 62, width, 52), center);
        }

        return bmp;
    }

    private static Bitmap DrawWizardSmall(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.Clear(Color.Transparent);
        using var icon = DrawAppIcon(size);
        g.DrawImage(icon, 0, 0, size, size);
        return bmp;
    }

    private static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>Writes a multi-size .ico with PNG-compressed entries (supported since Windows Vista).</summary>
    private static void WriteIco(string path, List<Bitmap> images)
    {
        var pngs = new List<byte[]>();
        foreach (var image in images)
        {
            using var ms = new MemoryStream();
            image.Save(ms, ImageFormat.Png);
            pngs.Add(ms.ToArray());
            image.Dispose();
        }

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var writer = new BinaryWriter(fs);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)images.Count);

        var offset = 6 + 16 * images.Count;
        for (var i = 0; i < images.Count; i++)
        {
            var bmp = pngs[i];
            // We need the dimensions: re-read from the PNG header (width at bytes 16..19, height at 20..23, big-endian).
            var w = (bmp[16] << 24) | (bmp[17] << 16) | (bmp[18] << 8) | bmp[19];
            var h = (bmp[20] << 24) | (bmp[21] << 16) | (bmp[22] << 8) | bmp[23];
            writer.Write((byte)(w >= 256 ? 0 : w));
            writer.Write((byte)(h >= 256 ? 0 : h));
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write((uint)bmp.Length);
            writer.Write((uint)offset);
            offset += bmp.Length;
        }

        foreach (var bmp in pngs)
        {
            writer.Write(bmp);
        }
    }
}
