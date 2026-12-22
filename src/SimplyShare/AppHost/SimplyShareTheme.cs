using Duxel.App;
using Duxel.Core;
using Duxel.Fluent2;
using System.Runtime.InteropServices;

namespace SimplyShare.AppHost;

internal static partial class SimplyShareTheme
{
    // Compact windows only need one in-flight frame. The viewer keeps its own low-latency pipeline.
    internal static DuxelRendererOptions CompactRenderer { get; } = new()
    {
        Profile = DuxelPerformanceProfile.Display,
        MsaaSamples = 1, MinImageCount = 2, MaxFramesInFlight = 1,
        FontLinearSampling = false
    };
    internal static DuxelRendererOptions ViewerRenderer { get; } = new()
    {
        Profile = DuxelPerformanceProfile.Render, MsaaSamples = 0, FontLinearSampling = false
    };

    internal static DuxelFontOptions CompactFont { get; } = new()
    {
        FontSize = FontSize, FastStartup = true, StartupGlyphs = SimplyShareGlyphCatalog.All,
        AtlasWidth = 512, AtlasHeight = 512, Oversample = 1
    };
    internal static Fluent2Density Density => Fluent2Density.Compact;
    private static readonly UiCompiledDesign Light = Density.Apply(Fluent2Theme.Light);
    private static readonly UiCompiledDesign Dark = Density.Apply(Fluent2Theme.Dark);
    internal static volatile bool IsDark;
    internal static UiCompiledDesign Design => IsDark ? Dark : Light;

    internal static void Begin(UiImmediateContext ui)
    {
        Density.BeginRoot(ui, edgeToEdge: true);
        var current = ui.GetColorU32(UiStyleColor.WindowBg);
        if (((current.Rgba & 255) < 128) != IsDark) ui.RequestTheme(Design.Theme);
    }

    internal static void TitleBar(nint window)
    {
        const int UseImmersiveDarkMode = 20;
        int enabled = IsDark ? 1 : 0;
        if (window != 0) _ = DwmSetWindowAttribute(window, UseImmersiveDarkMode, ref enabled, sizeof(int));
    }

    [LibraryImport("dwmapi")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int bytes);

    internal const int FontSize = 13;

    private static readonly string FontsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);

    internal static UiColor Accent => IsDark ? new(87, 167, 248) : new(15, 108, 189);
    internal static UiColor AccentText => IsDark ? new(162, 211, 255) : new(12, 84, 148);
    internal static UiColor Tint => IsDark ? new(35, 63, 90) : new(230, 241, 253);
    internal static UiColor Danger => IsDark ? new(255, 158, 165) : new(174, 37, 44);
    internal static UiColor White => new(255, 255, 255);
    internal static UiColor WindowBackground(UiImmediateContext ui) => IsDark ? new(25, 27, 31) : new(245, 247, 250);
    internal static UiColor Surface(UiImmediateContext ui) => IsDark ? new(36, 39, 45) : White;
    internal static UiColor TextPrimary(UiImmediateContext ui) => IsDark ? new(243, 245, 248) : new(32, 38, 48);
    internal static UiColor TextSecondary(UiImmediateContext ui) => IsDark ? new(176, 186, 201) : new(88, 99, 117);
    internal static UiColor Border(UiImmediateContext ui) => IsDark ? new(59, 64, 73) : new(224, 228, 235);
    internal static UiColor SelectionHovered(UiImmediateContext ui) => IsDark ? new(52, 56, 64) : new(239, 243, 248);
    internal static UiColor BubbleSent(UiImmediateContext ui) => IsDark ? new(24, 76, 123) : new(216, 235, 255);
    internal static UiColor BubbleReceived(UiImmediateContext ui) => IsDark ? new(46, 50, 57) : White;
    internal static UiColor StatusOnline => IsDark ? new(73, 205, 128) : new(19, 153, 76);
    internal static UiColor StatusOffline => new(143, 151, 164);

    internal static string TitlePrimaryFontPath { get; } = ResolveFontPath("segoeuib.ttf", "seguisb.ttf", "segoeui.ttf");
    internal static string TitleSecondaryFontPath { get; } = ResolveFontPath("malgunbd.ttf", "malgun.ttf");
    internal static string SemiBoldPrimaryFontPath { get; } = ResolveFontPath("seguisb.ttf", "segoeuib.ttf", "segoeui.ttf");
    internal static string SemiBoldSecondaryFontPath => TitleSecondaryFontPath;

    // Fluent System Icons Regular, 20 px catalog shipped by Duxel.Fluent2.
    internal static class Symbol
    {
        internal const string Contrast = "\uE452";
        internal const string Share = "\uEABA", Request = "\uEAAB", Stop = "\uEABF";
        internal const string Expand = "\uE684", Collapse = "\uE687", Dismiss = "\uF369";
        internal const string Attach = "\uF1A9", Send = "\uF699", Copy = "\uF32B";
        internal const string Device = "\uF359", Settings = "\uF6A9", Chat = "\uF286";
        internal const string Connect = "\uF4E4", Transfer = "\uF18D", Document = "\uF378";
        internal const string Devices = "\uE4A8", Download = "\uF150", Next = "\uF2B0";
    }

    // Center the painted glyphs, independent of Korean/Latin font ascenders.
    internal static void Label(UiImmediateContext ui, UiRect bounds, string text, UiColor color, float size = 12,
        UiItemHorizontalAlign align = UiItemHorizontalAlign.Left, bool bold = false)
    {
        if (bold) ui.PushDirectTextFontPaths(SemiBoldPrimaryFontPath, SemiBoldSecondaryFontPath);
        ui.DrawTextAligned(bounds, text, color, align, UiItemVerticalAlign.InkCenter, size);
        if (bold) ui.PopDirectTextFontPaths();
    }

    internal static void Icon(UiImmediateContext ui, UiRect bounds, string icon, UiColor color, float size = 18)
    {
        // The contrast glyph's 20 px face sits a pixel below its measured ink.
        // Adjust only the painted glyph, leaving the 34 px hit target centered.
        if (icon == Symbol.Contrast) bounds = bounds with { Y = bounds.Y - .5f };
        ui.PushDirectTextFontPaths(UiFluentRegularIconFont.Path);
        Label(ui, bounds, icon, color, size, UiItemHorizontalAlign.Center);
        ui.PopDirectTextFontPaths();
    }

    internal static void Device(UiImmediateContext ui, UiRect box, bool online)
    {
        var draw = ui.GetWindowDrawList();
        var center = new UiVector2(box.X + box.Width / 2, box.Y + box.Height / 2);
        var dot = new UiVector2(box.X + box.Width - 4, box.Y + box.Height - 4);
        draw.AddCircleFilled(center, box.Height / 2, Tint, ui.WhiteTextureId);
        Icon(ui, box, Symbol.Device, AccentText, 20);
        draw.AddCircleFilled(dot, 6, Surface(ui), ui.WhiteTextureId);
        draw.AddCircleFilled(dot, 4, online ? StatusOnline : StatusOffline, ui.WhiteTextureId);
    }

    internal enum Tone { Subtle, Neutral, Tinted, Primary, Stop }

    internal static bool Command(UiImmediateContext ui, UiRect rect, string label, string icon = "",
        Tone tone = Tone.Neutral, bool enabled = true, bool iconOnly = false)
    {
        var draw = ui.GetWindowDrawList();
        ui.BeginDisabled(!enabled);
        var press = ui.ButtonAt(label, rect, label);
        var focused = ui.IsItemFocused();
        ui.EndDisabled();
        var down = enabled && press.Held;
        var over = enabled && press.Hovered;
        var fill = tone switch
        {
            Tone.Primary when !enabled => IsDark ? new UiColor(55, 59, 67) : new UiColor(232, 235, 240),
            Tone.Primary when IsDark => down ? new(69, 150, 233) : over ? new(124, 187, 255) : Accent,
            Tone.Stop when IsDark => over ? new(103, 51, 57) : new(85, 45, 52),
            Tone.Tinted when IsDark && enabled => over ? new(43, 79, 113) : Tint,
            Tone.Primary => down ? new(10, 66, 116) : over ? new(17, 94, 163) : Accent,
            Tone.Stop => down ? new(249, 206, 210) : over ? new(253, 220, 222) : new(254, 232, 233),
            Tone.Tinted when enabled => down ? new(194, 222, 250) : over ? new(211, 232, 255) : Tint,
            _ => down ? Border(ui) : over ? SelectionHovered(ui) : Surface(ui)
        };
        var ink = !enabled ? TextSecondary(ui) : tone switch
        {
            Tone.Primary => IsDark ? new(10, 27, 47) : White, Tone.Stop => Danger, Tone.Tinted => AccentText, _ => TextPrimary(ui)
        };
        if (tone != Tone.Subtle || down || over)
            draw.AddRectFilledRounded(rect, fill, ui.WhiteTextureId, 6f, rect);
        if (focused || tone == Tone.Neutral)
            draw.AddRect(rect, focused ? Accent : IsDark ? new UiColor(78, 85, 97) : new UiColor(203, 210, 220), 6f);
        if (iconOnly)
        {
            Icon(ui, rect, icon, ink, 20);
            if (over) ui.SetItemTooltip(label);
        }
        else if (icon.Length == 0)
            Label(ui, rect, label, ink, 12, UiItemHorizontalAlign.Center);
        else
        {
            var width = MathF.Ceiling(ui.CalcTextSize(label, 12).X);
            var start = rect.X + MathF.Round((rect.Width - width - 22) / 2);
            Icon(ui, new(start, rect.Y, 18, rect.Height), icon, ink);
            Label(ui, new(start + 22, rect.Y, width + 2, rect.Height), label, ink);
        }
        return enabled && press.Activated;
    }

    internal static void DialogHeader(UiImmediateContext ui, UiRect canvas, string title, string subtitle, string? icon = null)
    {
        var draw = ui.GetWindowDrawList();
        draw.AddRectFilled(canvas with { Height = 64 }, Surface(ui), ui.WhiteTextureId);
        draw.AddRectFilled(new(canvas.X, canvas.Y + 63, canvas.Width, 1), Border(ui), ui.WhiteTextureId);
        var logo = new UiRect(canvas.X + 18, canvas.Y + 15, 34, 34);
        if (icon == null) ShareArtwork.Mark.Draw(ui, logo);
        else
        {
            draw.AddCircleFilled(new(logo.X + 17, logo.Y + 17), 17, Tint, ui.WhiteTextureId);
            Icon(ui, logo, icon, AccentText, 20);
        }
        var text = new UiRect(logo.X + 45, canvas.Y + 9, canvas.Width - 80, 25);
        Label(ui, text, title, TextPrimary(ui), 15, bold:true);
        Label(ui, text with { Y = canvas.Y + 33, Height = 20 }, Shorten(ui, subtitle, text.Width, 11), TextSecondary(ui), 11);
    }

    // Shorten by measured width. Preserve a file's extension and avoid splitting UTF-16 surrogate pairs.
    internal static string Shorten(UiImmediateContext ui, string text, float width, float size, bool file = false)
    {
        if (ui.CalcTextSize(text, size).X <= width) return text;
        string suffix = "…";
        if (file && Path.GetExtension(text) is { Length: > 0 and <= 15 } extension &&
            ui.CalcTextSize(extension, size).X < width * .5f) suffix += extension;
        int low = 0, high = text.Length - suffix.Length + 1;
        while (low < high)
        {
            int mid = low + (high - low + 1) / 2;
            if (ui.CalcTextSize(text[..mid] + suffix, size).X <= width) low = mid;
            else high = mid - 1;
        }
        if (low > 0 && char.IsHighSurrogate(text[low - 1])) low--;
        return text[..low] + suffix;
    }

    internal static string FormatFileSize(long bytes)
    {
        ReadOnlySpan<string> units = ["B", "KB", "MB", "GB", "TB"];
        var size = (double)bytes;
        var unit = 0;
        while (size >= 1024d && unit < units.Length - 1) { size /= 1024d; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{size:F1} {units[unit]}";
    }

    private static string ResolveFontPath(params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            var path = Path.Combine(FontsDirectory, candidate);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return Path.Combine(FontsDirectory, candidates[^1]);
    }
}
