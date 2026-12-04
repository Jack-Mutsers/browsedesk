#:package System.Drawing.Common@9.0.0
#pragma warning disable CA1416 // Windows only, like BrowseDesk itself.

// Draws BrowseDesk's icon and writes it as a multi-size .ico (PNG entries) plus a 256 px preview PNG.
// Run from the repository root:  dotnet run build/icon/make-icon.cs
// A blue rounded square (the desk tools' accent), a white globe for the browser and two sound waves for MiniStream.
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

var output = Path.GetFullPath(args.Length > 0 ? args[0] : "src/BrowseDesk.App/Assets");
Directory.CreateDirectory(output);
int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];

var pngs = sizes.Select(size =>
{
    using var bitmap = Draw(size);
    using var stream = new MemoryStream();
    bitmap.Save(stream, ImageFormat.Png);
    if (size == 256)
    {
        bitmap.Save(Path.Combine(output, "browsedesk-256.png"), ImageFormat.Png);
    }

    return (Size: size, Png: stream.ToArray());
}).ToList();

// ICO: a header, one 16-byte directory entry per image, then the PNG data.
using (var ico = new BinaryWriter(File.Create(Path.Combine(output, "browsedesk.ico"))))
{
    ico.Write((short)0);
    ico.Write((short)1);
    ico.Write((short)pngs.Count);
    var offset = 6 + 16 * pngs.Count;
    foreach (var (size, png) in pngs)
    {
        ico.Write((byte)(size >= 256 ? 0 : size));
        ico.Write((byte)(size >= 256 ? 0 : size));
        ico.Write((byte)0);
        ico.Write((byte)0);
        ico.Write((short)1);
        ico.Write((short)32);
        ico.Write(png.Length);
        ico.Write(offset);
        offset += png.Length;
    }

    foreach (var (_, png) in pngs)
    {
        ico.Write(png);
    }
}

Console.WriteLine($"Wrote {Path.Combine(output, "browsedesk.ico")} ({string.Join(", ", sizes)} px)");

// Drawn on a 256 grid and scaled; small sizes get thicker strokes so the globe stays readable.
static Bitmap Draw(int size)
{
    var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bitmap);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
    g.ScaleTransform(size / 256f, size / 256f);

    var small = size <= 24;
    var stroke = small ? 22f : size <= 48 ? 16f : 12f;

    // Background: rounded square with a light-to-dark blue gradient.
    using (var path = RoundedRect(new RectangleF(8, 8, 240, 240), 52))
    using (var fill = new LinearGradientBrush(new PointF(0, 8), new PointF(0, 248), Color.FromArgb(0x3B, 0x8E, 0xF0), Color.FromArgb(0x0F, 0x5C, 0xC0)))
    {
        g.FillPath(fill, path);
    }

    using var white = new Pen(Color.White, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

    // Globe, left of centre.
    var globe = new RectangleF(28, 68, 120, 120);
    g.DrawEllipse(white, globe);
    if (!small)
    {
        var center = new PointF(globe.X + globe.Width / 2, globe.Y + globe.Height / 2);
        g.DrawEllipse(white, center.X - 26, globe.Y, 52, globe.Height);
        g.DrawLine(white, globe.X + 6, center.Y, globe.Right - 6, center.Y);
    }

    // Two sound waves around the globe's centre, on its right.
    using var wave = new Pen(Color.White, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
    foreach (var radius in new[] { 92f, 128f })
    {
        g.DrawArc(wave, 88 - radius, 128 - radius, radius * 2, radius * 2, -40, 80);
    }

    return bitmap;
}

static GraphicsPath RoundedRect(RectangleF r, float radius)
{
    var path = new GraphicsPath();
    var d = radius * 2;
    path.AddArc(r.X, r.Y, d, d, 180, 90);
    path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
    path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
    path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
    path.CloseFigure();
    return path;
}
