#:package System.Drawing.Common@9.0.0
// Draws the Scanner Master Control icon at several sizes and writes a PNG-compressed .ico.
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

var outPath = args[0];
int[] sizes = [16, 24, 32, 48, 64, 128, 256];
var pngs = sizes.Select(Draw).ToList();

using var fs = File.Create(outPath);
using var w = new BinaryWriter(fs);
w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
var offset = 6 + 16 * sizes.Length;
for (var i = 0; i < sizes.Length; i++)
{
    w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
    w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
    w.Write((byte)0); w.Write((byte)0);
    w.Write((short)1); w.Write((short)32);
    w.Write(pngs[i].Length); w.Write(offset);
    offset += pngs[i].Length;
}
foreach (var p in pngs) w.Write(p);
Console.WriteLine($"wrote {outPath} ({fs.Length} bytes)");

// Also a 256 px PNG for the README.
File.WriteAllBytes(Path.ChangeExtension(outPath, ".png"), pngs[^1]);

static byte[] Draw(int s)
{
    using var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bmp);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    g.Clear(Color.Transparent);
    float u = s / 32f; // design grid is 32x32

    // Body: dark rounded square.
    using (var body = Rounded(new RectangleF(1 * u, 1 * u, 30 * u, 30 * u), 6 * u))
    using (var fill = new SolidBrush(Color.FromArgb(0x1E, 0x22, 0x26)))
    using (var edge = new Pen(Color.FromArgb(0x4A, 0x50, 0x58), Math.Max(1, u)))
    {
        g.FillPath(fill, body);
        g.DrawPath(edge, body);
    }

    // LCD window.
    var lcd = new RectangleF(5 * u, 6 * u, 22 * u, 12 * u);
    using (var lcdPath = Rounded(lcd, 2 * u))
    using (var lcdFill = new SolidBrush(Color.FromArgb(0x0B, 0x0D, 0x0A)))
        g.FillPath(lcdFill, lcdPath);

    // Signal bars in amber, rising left to right.
    using var amber = new SolidBrush(Color.FromArgb(0xFF, 0xB5, 0x47));
    for (var i = 0; i < 4; i++)
    {
        var h = (3 + i * 2) * u;
        g.FillRectangle(amber, (11 + i * 4f) * u, 15.5f * u - h, 2.8f * u, h);
    }

    // RX light, top-left of the LCD.
    using (var rx = new SolidBrush(Color.FromArgb(0x3D, 0xDC, 0x6B)))
        g.FillEllipse(rx, 6.5f * u, 7.5f * u, 3 * u, 3 * u);

    // Knob and two keys under the LCD.
    using var key = new SolidBrush(Color.FromArgb(0x5A, 0x62, 0x6C));
    g.FillEllipse(key, 20 * u, 20.5f * u, 7 * u, 7 * u);
    using (var keyPath1 = Rounded(new RectangleF(5 * u, 21.5f * u, 6 * u, 4.5f * u), 1.2f * u)) g.FillPath(key, keyPath1);
    using (var keyPath2 = Rounded(new RectangleF(12.5f * u, 21.5f * u, 6 * u, 4.5f * u), 1.2f * u)) g.FillPath(key, keyPath2);

    using var ms = new MemoryStream();
    bmp.Save(ms, ImageFormat.Png);
    return ms.ToArray();
}

static GraphicsPath Rounded(RectangleF r, float radius)
{
    var d = radius * 2;
    var p = new GraphicsPath();
    p.AddArc(r.X, r.Y, d, d, 180, 90);
    p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
    p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
    p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
    p.CloseFigure();
    return p;
}
