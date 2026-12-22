#!/usr/bin/env dotnet
#:property TargetFramework=net11.0-windows7.0
#:property UseWindowsForms=true
#:property PublishAot=false
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Xml.Linq;

// Compile the app's own small SVG vocabulary into a Windows multi-size ICO.
// The desktop drawing framework is used only by this developer tool.
if (args is not (["write"] or ["verify"])) throw new ArgumentException("PackIcon.cs -- write | verify");
const string assets = "src/SimplyShare/Assets/";
var svg = XElement.Load(assets + "app.svg");
var box = ((string?)svg.Attribute("viewBox") ?? "").Split(' ').Select(Parse).ToArray();
if (box is not [0, 0, > 0, > 0] || box[2] != box[3]) throw new InvalidDataException("Expected a square logo");
int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
var frames = sizes.Select(Render).ToArray();
using var ico = new MemoryStream();
using var output = new BinaryWriter(ico);
output.Write((ushort)0);
output.Write((ushort)1);
output.Write((ushort)frames.Length);
int offset = 6 + frames.Length * 16;
for (int i = 0; i < frames.Length; i++)
{
    var size = (byte)(sizes[i] % 256);
    output.Write(size);
    output.Write(size);
    output.Write((ushort)0);
    output.Write((ushort)1);
    output.Write((ushort)32);
    output.Write(frames[i].Length);
    output.Write(offset);
    offset += frames[i].Length;
}
foreach (var frame in frames) output.Write(frame);
byte[] bytes = ico.ToArray();
for (int i = 0; i < sizes.Length; i++)
{
    // ICO stores 256 as 0. Check the actual entries, since Icon(Stream, w, h)
    // can return a different preferred size even when an exact entry exists.
    int header = 6 + i * 16;
    int width = bytes[header] == 0 ? 256 : bytes[header];
    int height = bytes[header + 1] == 0 ? 256 : bytes[header + 1];
    using var stream = new MemoryStream(bytes, BitConverter.ToInt32(bytes, header + 12), BitConverter.ToInt32(bytes, header + 8));
    using var decoded = new Bitmap(stream);
    if (width != sizes[i] || height != width || decoded.Width != width || decoded.Height != height ||
        decoded.GetPixel(0, 0).A != 0 || decoded.GetPixel(width / 2, height / 2).A != 255)
        throw new InvalidDataException($"Invalid {sizes[i]}px icon");
}
const string file = assets + "app.ico";
const string logo = "image/README/logo.png";
var preview = frames[Array.IndexOf(sizes, 128)];
if (args[0] == "write")
{
    File.WriteAllBytes(file, bytes);
    File.WriteAllBytes(logo, preview);
}
if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes) || !File.ReadAllBytes(logo).AsSpan().SequenceEqual(preview))
    throw new InvalidDataException("Rebuild app.ico and logo.png with PackIcon.cs -- write");
Console.WriteLine($"PASS app.svg -> app.ico at {string.Join(", ", sizes)} px");

static float Parse(string value) => float.Parse(value, CultureInfo.InvariantCulture);

byte[] Render(int size)
{
    const int sampling = 6;
    int pixels = size * sampling;
    using var large = new Bitmap(pixels, pixels, PixelFormat.Format32bppPArgb);
    using (var g = Graphics.FromImage(large))
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.ScaleTransform(pixels / box[2], pixels / box[3]);
        foreach (var shape in svg.Descendants())
        {
            string Read(string key) => (string?)shape.Attribute(key) ?? (string?)shape.Parent?.Attribute(key)
                ?? throw new InvalidDataException(key);
            float N(string key) => Parse(Read(key));
            switch (shape.Name.LocalName)
            {
                case "g": break;
                case "rect":
                    using (var b = new SolidBrush(ColorTranslator.FromHtml(Read("fill"))))
                    using (var path = new GraphicsPath())
                    {
                        path.AddRoundedRectangle(new RectangleF(N("x"), N("y"), N("width"), N("height")), new SizeF(N("rx"), N("rx")));
                        g.FillPath(b, path);
                    }
                    break;
                case "line" when Read("stroke-linecap") == "round":
                    using (var p = new Pen(ColorTranslator.FromHtml(Read("stroke")), N("stroke-width"))
                        { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawLine(p, N("x1"), N("y1"), N("x2"), N("y2"));
                    break;
                default: throw new InvalidDataException($"Unsupported logo element: {shape.Name}");
            }
        }
    }
    using var target = new Bitmap(size, size, PixelFormat.Format32bppArgb);
    using (var g = Graphics.FromImage(target))
    {
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(large, new Rectangle(0, 0, size, size));
    }
    using var png = new MemoryStream();
    target.Save(png, ImageFormat.Png);
    return png.ToArray();
}
