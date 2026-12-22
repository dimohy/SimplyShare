using Duxel.Core;
using static SimplyShare.AppHost.SimplyShareTheme;

namespace SimplyShare.AppHost;

internal sealed class SimplyShareSetupScreen(
    SetupDraft draft,
    Func<string?> save,
    Action close) : UiScreen
{
    private string? _error;

    public override void Render(UiImmediateContext ui)
    {
        Begin(ui);
        ui.PushFontSize(FontSize);
        var canvas = ui.BeginWindowCanvas(WindowBackground(ui));
        DialogHeader(ui, canvas, "SimplyShare 시작하기", "다른 기기에 표시할 이름을 정해 주세요.");
        float x = canvas.X + 20, width = canvas.Width - 40;
        var row = new UiRect(x, canvas.Y + 79, width, 22);
        Label(ui, row, "기기 이름", TextPrimary(ui), 13, bold:true);
        ui.SetCursorScreenPos(new(x, row.Y + 25));
        ui.SetNextItemWidth(width);
        ui.InputText("##setup-nickname", ref draft.Nickname, 128);
        ui.SetItemDefaultFocus();

        row = row with { Y = row.Y + 74 };
        Label(ui, row, "허용할 네트워크 대역 (선택)", TextPrimary(ui), 13, bold:true);
        ui.SetCursorScreenPos(new(x, row.Y + 25));
        ui.SetNextItemWidth(width);
        ui.InputTextMultiline("##setup-network-ranges", ref draft.NetworkRangesText, 512, 60f);
        Label(ui, row with { Y = row.Y + 91 }, "192.168.100.*처럼 한 줄에 하나씩 입력하세요.", TextSecondary(ui), 11);
        Label(ui, row with { Y = row.Y + 110 }, "비워 두면 모든 대역에서 연결할 수 있습니다.", TextSecondary(ui), 11);
        var button = new UiRect(x + width - 108, canvas.Y + canvas.Height - 50, 108, 32);
        if (!string.IsNullOrWhiteSpace(_error))
            Label(ui, button with { X = x, Width = width - 116 }, _error, Danger, 11);
        if (Command(ui, button, "시작하기", Symbol.Next, Tone.Primary, !string.IsNullOrWhiteSpace(draft.Nickname)))
        {
            _error = save();
            if (string.IsNullOrWhiteSpace(_error)) close();
        }
        ui.EndWindowCanvas();
        ui.PopFontSize();
    }
}
