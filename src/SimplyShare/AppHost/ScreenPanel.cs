using System.Runtime.InteropServices;
using Duxel.Core;
using SimplyShare.Core.Transfer;
using static SimplyShare.AppHost.SimplyShareTheme;

namespace SimplyShare.AppHost;

internal sealed partial class ScreenPanel : UiScreen, IDisposable
{
    internal const int ToolbarHeight = 46;
    private readonly DeviceSession _peer;
    internal ScreenInput Input { get; }
    private NativeWindowHook? _hook;
    private nint _handle;
    private Action? _refresh, _exit;
    private UiTextureId _texture;
    private ScreenSession? _session;
    private int _width, _height;

    internal ScreenPanel(DeviceSession peer)
    {
        _peer = peer;
        Input = new(() => _peer.CanControlScreen, _peer.SendScreenInput, () => _refresh?.Invoke());
    }

    internal void Bind(Action refresh, Action exit)
    {
        _refresh = refresh;
        _exit = exit;
        _peer.ViewerRefresh += refresh;
    }

    internal void Attach(nint handle)
    {
        SimplyShareTheme.TitleBar(handle);
        _handle = handle;
        _hook = new NativeWindowHook(handle, input: Input.Handle);
    }

    public override void Render(UiImmediateContext ui)
    {
        Begin(ui);
        ui.PushFontSize(FontSize);
        var canvas = ui.BeginWindowCanvas(new UiColor(23, 27, 34));
        var toolbar = new UiRect(canvas.X, canvas.Y, canvas.Width, ToolbarHeight);
        var area = new UiRect(canvas.X, canvas.Y + ToolbarHeight, canvas.Width, Math.Max(1, canvas.Height - ToolbarHeight));
        var draw = ui.GetWindowDrawList();
        var session = _peer.Screen;
        ScreenUpload? upload = null;
        var state = session?.TakeView(out upload, _width == 0 || _session != session);
        var frame = state?.Remote;
        _session = session;
        if (_width != 0 && (_width != frame?.Width || _height != frame?.Height))
        {
            ui.QueueTextureUpdate(new(UiTextureUpdateKind.Destroy, _texture, UiTextureFormat.Rgba8Unorm, 0, 0, default));
            _width = _height = 0;
        }
        if (frame != null)
        {
            if (upload != null)
            {
                if (_width == 0) _texture = ui.AllocateOwnedTextureId();
                // The screen already contains opaque RGB colors. Use Duxel's
                // image sampler for both full frames and subsequent patches,
                // otherwise font coverage correction lifts the dark tones.
                ui.QueueTextureUpdate(new(_width == 0 ? UiTextureUpdateKind.Create : UiTextureUpdateKind.Update,
                    _texture, UiTextureFormat.Rgba8Unorm, frame.Width, frame.Height, upload.Memory,
                    upload.X, upload.Y, upload.Width, upload.Height)
                {
                    PixelOwner = upload, IsColorImage = true, PreserveColorChannels = true
                });
                _width = frame.Width;
                _height = frame.Height;
            }
            var image = ScreenInput.Fit(area, frame.Width, frame.Height);
            Input.Arrange(_handle, canvas, image);
            draw.AddImage(_texture, new(image.X, image.Y), new(image.X + image.Width, image.Y + image.Height),
                new(0, 0), new(1, 1), White, area);
            if (Input.Active) draw.AddRect(image, new UiColor(70, 177, 255), 0, 2);
            else if (state?.Pointer is { } pointer)
            {
                var tip = new UiVector2(image.X + pointer.X * (image.Width - 1) / ushort.MaxValue,
                    image.Y + pointer.Y * (image.Height - 1) / ushort.MaxValue);
                draw.AddCircleFilled(tip, 7, new UiColor(0, 0, 0, 116), ui.WhiteTextureId, image);
                draw.AddCircleFilled(tip, 5.5f, White, ui.WhiteTextureId, image);
                draw.AddCircleFilled(tip, 3.5f, new UiColor(0, 103, 192), ui.WhiteTextureId, image);
            }
        }
        else
        {
            Input.Arrange(_handle, canvas, default);
            if (_width == 0 && session?.State.Waiting != true)
                Label(ui, area, "공유가 끝났습니다.", White, 13, UiItemHorizontalAlign.Center);
        }

        draw.AddRectFilled(toolbar, Surface(ui), ui.WhiteTextureId, toolbar);
        Icon(ui, new(toolbar.X + 10, toolbar.Y, 22, toolbar.Height), Symbol.Device, Accent);
        var right = toolbar.X + toolbar.Width - 10;
        var maximized = _handle != 0 && IsZoomed(_handle) != 0;
        var wide = toolbar.Width >= 620;
        var nameWidth = wide ? Math.Min(280, toolbar.Width - 426) : 108;
        Label(ui, new(toolbar.X + 40, toolbar.Y, nameWidth, toolbar.Height),
            Shorten(ui, _peer.TargetDevice.Nickname, nameWidth - 6, 13), TextPrimary(ui), 13, bold: true);
        var detail = Input.Active ? "제어 중  ·  Esc로 해제" : _peer.CanControlScreen ? "화면을 클릭해 제어" :
            _peer.IsInputSharingEnabled ? "상대의 입력 허용 대기 중" : "보기 전용";
        if (frame != null && wide) detail += $"   ·   {frame.Width} × {frame.Height}";
        if (frame != null)
            Label(ui, new(toolbar.X + 48 + nameWidth, toolbar.Y, toolbar.Width - nameWidth - 188, toolbar.Height),
                detail, Input.Active ? AccentText : TextSecondary(ui));
        if (Command(ui, new(right - 126, toolbar.Y + 8, 86, 30), maximized ? "복원" : "최대화",
            maximized ? Symbol.Collapse : Symbol.Expand, Tone.Subtle) && _handle != 0)
            ShowWindowAsync(_handle, maximized ? 9 : 3);
        if (Command(ui, new(right - 34, toolbar.Y + 8, 34, 30), "보기 닫기", Symbol.Dismiss, Tone.Subtle, iconOnly: true))
            _exit?.Invoke();
        ui.EndWindowCanvas();
        ui.PopFontSize();
    }

    public void Dispose()
    {
        _peer.ViewerRefresh -= _refresh;
        Input.Leave();
        _session?.EndViewing();
        _hook?.Dispose();
        _hook = null;
    }

    [LibraryImport("user32")] private static partial int IsZoomed(nint hwnd);
    [LibraryImport("user32")] private static partial int ShowWindowAsync(nint hwnd, int mode);
}
