using System.Globalization;
using System.Xml.Linq;
using Duxel.Core;

namespace SimplyShare.AppHost;

// Only the three primitives in our embedded artwork. Read once, then let
// Duxel draw the same SVG geometry at the current display scale.
internal sealed class ShareArtwork
{
    internal static readonly ShareArtwork Mark = new("app.svg");
    internal static readonly ShareArtwork Devices = new("FindDevices.svg");
    private readonly float _width, _height;
    private readonly List<Shape> _shapes = [];
    private readonly record struct Shape(string Name, float X, float Y, float W, float H, float Radius, UiColor Color);

    private ShareArtwork(string file)
    {
        using var stream = typeof(ShareArtwork).Assembly.GetManifestResourceStream(file) ?? throw new FileNotFoundException(file);
        var svg = XElement.Load(stream);
        static float Read(string text) => float.Parse(text, CultureInfo.InvariantCulture);
        var box = ((string?)svg.Attribute("viewBox") ?? throw new InvalidDataException(file)).Split(' ');
        _width = Read(box[2]);
        _height = Read(box[3]);
        foreach (var node in svg.Descendants())
        {
            var name = node.Name.LocalName;
            if (name == "g") continue;
            string Attr(string key) => (string?)node.Attribute(key) ?? (string?)node.Parent?.Attribute(key)
                ?? throw new InvalidDataException($"{file} / {key}");
            float N(string key) => Read(Attr(key));
            var rgb = Convert.FromHexString(Attr(name == "line" ? "stroke" : "fill").AsSpan(1));
            var c = new UiColor(rgb[0], rgb[1], rgb[2]);
            _shapes.Add(name switch
            {
                "rect" => new(name, N("x"), N("y"), N("width"), N("height"), (float?)node.Attribute("rx") ?? 0, c),
                "circle" => new(name, N("cx"), N("cy"), 0, 0, N("r"), c),
                "line" => new(name, N("x1"), N("y1"), N("x2"), N("y2"), N("stroke-width") / 2, c),
                _ => throw new InvalidDataException($"{file} / {name}")
            });
        }
    }

    internal void Draw(UiImmediateContext ui, UiRect area)
    {
        var scale = MathF.Min(area.Width / _width, area.Height / _height);
        var x = area.X + (area.Width - _width * scale) / 2;
        var y = area.Y + (area.Height - _height * scale) / 2;
        var draw = ui.GetWindowDrawList();
        foreach (var shape in _shapes)
        {
            var a = new UiVector2(x + shape.X * scale, y + shape.Y * scale);
            var radius = shape.Radius * scale;
            if (shape.Name == "rect")
            {
                draw.AddRectFilledRounded(new(a.X, a.Y, shape.W * scale, shape.H * scale), shape.Color, ui.WhiteTextureId, radius, area);
                continue;
            }
            draw.AddCircleFilled(a, radius, shape.Color, ui.WhiteTextureId, area);
            if (shape.Name != "line") continue;
            var b = new UiVector2(x + shape.W * scale, y + shape.H * scale);
            draw.AddLine(a, b, shape.Color, radius * 2, ui.WhiteTextureId);
            draw.AddCircleFilled(b, radius, shape.Color, ui.WhiteTextureId, area);
        }
    }
}
