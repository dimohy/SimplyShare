using Duxel.Core;
using SimplyShare.Models;
using static SimplyShare.AppHost.SimplyShareTheme;

namespace SimplyShare.AppHost;

internal sealed class SimplyShareTransferRequestScreen(TransferRequest request, Action<bool, bool> complete) : UiScreen
{
    private bool _remember;

    public override void Render(UiImmediateContext ui)
    {
        Begin(ui);
        ui.PushFontSize(FontSize);
        var canvas = ui.BeginWindowCanvas(WindowBackground(ui));
        var isFile = request.Type is TransferType.File or TransferType.Files;
        DialogHeader(ui, canvas, isFile ? "파일 받기" : "텍스트 받기", $"보낸 기기   ·   {request.SenderNickname}", Symbol.Download);
        var x = canvas.X + 20;
        var width = canvas.Width - 40;
        var item = new UiRect(x, canvas.Y + 76, width, 54);
        var draw = ui.GetWindowDrawList();
        draw.AddRectFilledRounded(item, Surface(ui), ui.WhiteTextureId, 6f, item);
        Icon(ui, item with { Width = 42 }, isFile ? Symbol.Document : Symbol.Chat, AccentText, 20);
        var line = new UiRect(x + 42, item.Y + 7, width - 54, 22);
        if (isFile)
        {
            var path = Path.GetFileName(request.Files.FirstOrDefault()?.RelativePath ?? string.Empty);
            var count = request.Files.Count;
            var summary = count > 1 ? $"총 {count}개" : "1개";
            Label(ui, line, Shorten(ui, path, line.Width - 8, 12, file:true), TextPrimary(ui), 12, bold:true);
            Label(ui, line with { Y = line.Y + 22, Height = 17 }, $"{summary}   ·   {FormatFileSize(request.TotalSize)}", TextSecondary(ui), 11);
            ui.SetCursorScreenPos(new(x, canvas.Y + 142));
            ui.Checkbox("앱을 종료할 때까지 이 기기의 파일 자동 수락", ref _remember);
        }
        else
        {
            var text = request.TextContent ?? "";
            var sample = text[..Math.Min(text.Length, 160)].ReplaceLineEndings(" ").Replace('\t',' ');
            Label(ui, line, Shorten(ui, sample, line.Width, 12), TextPrimary(ui));
            Label(ui, line with { Y = line.Y + 22, Height = 17 }, $"{text.Length:N0}자", TextSecondary(ui), 11);
            Label(ui, new(x, canvas.Y + 139, width, 24), "받으면 클립보드에 복사되고 채팅창에도 표시됩니다.", TextSecondary(ui), 11);
        }

        var button = new UiRect(canvas.X + canvas.Width - 100, canvas.Y + canvas.Height - 50, 80, 32);
        if (Command(ui, button with { X = button.X - 88 }, "거절")) complete(false, false);
        if (Command(ui, button, "받기", tone:Tone.Primary)) complete(true, isFile && _remember);
        ui.EndWindowCanvas();
        ui.PopFontSize();
    }
}
