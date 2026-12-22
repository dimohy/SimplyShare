using Duxel.Core;
using SimplyShare.Models;
using static SimplyShare.AppHost.SimplyShareTheme;

namespace SimplyShare.AppHost;

internal sealed class SimplyShareScreen(SimplyShareController controller) : UiScreen
{
    private const float Margin = 12, Gap = 8, Bar = 64, DirectHeight = 80;
    private static readonly string[] Sides = ["오른쪽", "왼쪽", "위쪽", "아래쪽"];
    private string _invite = "";
    private ScreenSession? _confirm;

    public override void Render(UiImmediateContext ui)
    {
        controller.DrainUiActions();
        Begin(ui);
        ui.PushFontSize(FontSize);
        RenderMainView(ui);
        ui.PopFontSize();
        controller.ConfirmStartup();
    }

    private void RenderMainView(UiImmediateContext ui)
    {
        var canvas = ui.BeginWindowCanvas(WindowBackground(ui));
        var draw = ui.GetWindowDrawList();
        var x = canvas.X + Margin;
        var width = canvas.Width - 2 * Margin;
        var header = new UiRect(canvas.X, canvas.Y, canvas.Width, Bar);
        var status = new UiRect(x, canvas.Y + canvas.Height - 28, width, 28);
        var direct = new UiRect(x, status.Y - DirectHeight, width, DirectHeight);
        var peer = controller.SelectedSession;
        var hasPeer = peer != null;
        var actions = new UiRect(x, direct.Y - 166, width, 166);
        var label = new UiRect(x, header.Y + Bar, width, 36);
        var listTop = label.Y + label.Height;
        var list = new UiRect(canvas.X, listTop, canvas.Width, (hasPeer ? actions.Y : direct.Y) - listTop);
        if (_confirm != peer?.Screen) _confirm = null;

        draw.AddRectFilled(header, Surface(ui), ui.WhiteTextureId);
        DrawHorizontalLine(draw, header.Y + Bar - 1, canvas.X, canvas.Width, Border(ui), ui.WhiteTextureId);
        ShareArtwork.Mark.Draw(ui, new(x, header.Y + 14, 36, 36));
        Label(ui, new(x + 46, header.Y + 9, 110, 24), "SimplyShare", TextPrimary(ui), 17, bold: true);
        if (controller.PendingUpdate != null)
        {
            if (Command(ui, new(x + 150, header.Y + 9, 66, 24), "새 버전", tone: Tone.Tinted)) controller.ShowUpdate = true;
        }
        else Label(ui, new(x + 150, header.Y + 10, 68, 24), Core.AppVersion.Display, TextSecondary(ui), 11);
        var address = $"   ·   {controller.LocalIpAddress}";
        var identity = new UiRect(x + 46, header.Y + 33, width - 124, 20);
        var name = Shorten(ui, controller.Settings.Nickname, identity.Width - ui.CalcTextSize(address, 11).X - 2, 11);
        Label(ui, identity, name + address, TextSecondary(ui), 11);
        if (Command(ui, new(x + width - 70, header.Y + 15, 34, 34), IsDark ? "밝은 테마" : "어두운 테마",
            Symbol.Contrast, Tone.Subtle, iconOnly: true)) controller.ToggleTheme();
        if (Command(ui, new(x + width - 34, header.Y + 15, 34, 34), "설정", Symbol.Settings, Tone.Subtle, iconOnly: true))
            controller.OpenSettingsWindow();

        draw.AddRectFilled(new(canvas.X, label.Y, canvas.Width, label.Height), Surface(ui), ui.WhiteTextureId);
        Label(ui, new(x, label.Y, 64, label.Height), "주변 기기", TextPrimary(ui), 13, bold: true);
        var badge = new UiRect(x + 68, label.Y + 9, 26, 18);
        draw.AddRectFilledRounded(badge, Tint, ui.WhiteTextureId, 9, badge);
        Label(ui, badge, controller.Devices.Count.ToString(), AccentText, 11, UiItemHorizontalAlign.Center, true);
        if (controller.Devices.Count != 0 && Command(ui, new(x + width - 188, label.Y + 5, 92, 26), "빠른 전송", Symbol.Send,
            controller.Quick.Visible && !controller.ShowUpdate ? Tone.Tinted : Tone.Subtle))
        {
            if (!controller.Quick.Visible || !controller.ShowUpdate) controller.Quick.Toggle();
            controller.ShowUpdate = false;
        }
        if (Command(ui, new(x + width - 94, label.Y + 5, 94, 26), "받은 파일", Symbol.Download, Tone.Subtle))
            controller.OpenDownloads();

        RenderDevices(ui, list);
        if (peer != null) RenderActions(ui, actions, peer);
        if (controller.ShowUpdate && controller.PendingUpdate is { } pending) RenderUpdate(ui, direct, pending.Version);
        else if (controller.Quick.Visible) RenderQuick(ui, direct, peer);
        else RenderDirect(ui, direct);
        DrawHorizontalLine(draw, status.Y, canvas.X, canvas.Width, Border(ui), ui.WhiteTextureId);
        var progress = peer?.TransferLabel;
        var text = progress ?? controller.StatusMessage;
        var sending = peer?.SendingFiles == true;
        if (sending && Command(ui, new(status.X + status.Width - 52, status.Y + 2, 52, 24), "취소", tone: Tone.Subtle)) peer!.CancelFiles();
        var message = status with { Width = sending ? status.Width - 58 : status.Width };
        Label(ui, message, Shorten(ui, text, message.Width, 11),
            progress == null ? TextSecondary(ui) : AccentText, 11, UiItemHorizontalAlign.Center);
        ui.EndWindowCanvas();
    }

    private static void Section(UiImmediateContext ui, UiRect content)
    {
        var draw = ui.GetWindowDrawList();
        var band = new UiRect(content.X - Margin, content.Y, content.Width + 2 * Margin, content.Height);
        draw.AddRectFilled(band, Surface(ui), ui.WhiteTextureId);
        DrawHorizontalLine(draw, band.Y, band.X, band.Width, Border(ui), ui.WhiteTextureId);
    }

    private void RenderDevices(UiImmediateContext ui, UiRect area)
    {
        ui.GetWindowDrawList().AddRectFilled(area, Surface(ui), ui.WhiteTextureId);
        if (controller.Devices.Count == 0)
        {
            var mid = area.Y + MathF.Round(area.Height / 2);
            ShareArtwork.Devices.Draw(ui, new(area.X, mid - 67, area.Width, 72));
            Label(ui, new(area.X, mid + 14, area.Width, 24), "주변 기기를 찾고 있습니다", TextPrimary(ui), 13, UiItemHorizontalAlign.Center, true);
            Label(ui, new(area.X, mid + 38, area.Width, 20), "같은 네트워크에서 SimplyShare를 열어 주세요.", TextSecondary(ui), 11, UiItemHorizontalAlign.Center);
            return;
        }
        ui.SetCursorScreenPos(new(area.X, area.Y));
        ui.BeginChild("device-list", new(area.Width, area.Height), border: false);
        var draw = ui.GetWindowDrawList();
        var step = area.Height < 102 ? 47 : 50;
        var width = MathF.Max(1, ui.GetContentRegionAvail().X - (controller.Devices.Count * step > area.Height ? 18 : 0));
        foreach (var device in controller.Devices)
        {
            var start = ui.GetCursorScreenPos();
            var row = new UiRect(start.X, start.Y, width, step);
            var center = row.Y + MathF.Round(row.Height / 2);
            var id = device.DeviceId;
            var peer = controller.Session(id);
            var selected = controller.SelectedDeviceId == id;
            var screen = peer?.Screen?.State;
            var notice = screen?.Requested == true ? "공유 요청" : screen?.Sharing == true ? "공유 중" :
                screen?.Remote != null ? "화면 보기" : controller.HasUnread(id) ? "새 메시지" :
                peer?.IsChatConnected == true ? "연결됨" : "";
            if (ui.InvisibleButton($"device-row##{id}", new(row.Width, row.Height))) controller.SelectDevice(id);
            if (selected || ui.IsItemHovered())
                draw.AddRectFilled(row, selected ? Tint : SelectionHovered(ui), ui.WhiteTextureId, area);
            if (selected)
                draw.AddRectFilledRounded(new(row.X, center - 11, 3, 22), Accent, ui.WhiteTextureId, 2, area);
            Device(ui, new(row.X + Margin, center - 15, 30, 30), device.IsOnline);
            Label(ui, new(row.X + 54, center - 19, width - 138, 20), Shorten(ui, device.Nickname, width - 148, 13), TextPrimary(ui), 13, bold: true);
            Label(ui, new(row.X + 54, center + 1, width - 78, 16), device.IpAddress, TextSecondary(ui), 11);
            var side = row.X + width;
            Label(ui, new(side - 100, row.Y, 64, row.Height), notice, screen?.Sharing == true ? Danger : AccentText,
                11, UiItemHorizontalAlign.Right);
            Icon(ui, new(side - 32, row.Y, 18, row.Height), Symbol.Next, selected ? Accent : TextSecondary(ui), 15);
            ui.SetCursorScreenPos(new(start.X, start.Y + step));
        }
        ui.EndChild();
    }

    private void RenderActions(UiImmediateContext ui, UiRect card, DeviceSession peer)
    {
        Section(ui, card);
        var x = card.X;
        var y = card.Y + 12;
        var width = card.Width;
        var half = MathF.Floor((width - Gap) * .5f);
        var right = x + half + Gap;
        var session = peer.Screen;
        var state = session?.State ?? new();
        var id = peer.TargetDevice.DeviceId;
        var ready = state.Supported && peer.IsChatConnected;

        if (Command(ui, new(x, y, half, 32), "파일 보내기", Symbol.Send, Tone.Primary)) controller.ChooseFiles(peer);
        if (Command(ui, new(right, y, half, 32), controller.HasUnread(id) ? "새 메시지 보기" : "채팅",
                Symbol.Chat, controller.HasUnread(id) ? Tone.Tinted : Tone.Neutral)) controller.OpenChatWindow(id);
        y += 40;
        if (state.Requested || (_confirm != null && ready))
        {
            Label(ui, new(x, y, width - 112, 32), state.Requested ? "주 화면 공유 요청" : "주 화면 전체를 공유할까요?", TextPrimary(ui), 12);
            if (Command(ui, new(x + width - 108, y, 52, 32), state.Requested ? "거절" : "취소"))
            {
                if (state.Requested) session!.Decline();
                _confirm = null;
            }
            if (Command(ui, new(x + width - 50, y, 50, 32), state.Requested ? "수락" : "공유", tone: Tone.Primary,
                enabled: !peer.UnderRemoteControl))
            {
                session!.Start(state.Requested);
                _confirm = null;
            }
        }
        else
        {
            if (state.Sharing)
            {
                if (Command(ui, new(x, y, half, 32), state.Stopping ? "중지 중" : "공유 중지", Symbol.Stop, Tone.Stop, !state.Stopping))
                    session!.Stop();
            }
            else if (Command(ui, new(x, y, half, 32), "내 화면 공유", Symbol.Share, Tone.Tinted, ready && !peer.UnderRemoteControl))
                _confirm = session;
            if (state.Remote != null)
            {
                var viewWidth = state.ViewerSupported ? half - 38 : half;
                if (Command(ui, new(right, y, viewWidth, 32), "화면 보기", Symbol.Expand, Tone.Tinted)) controller.OpenViewer(peer);
                if (state.ViewerSupported && Command(ui, new(right + half - 32, y, 32, 32), "보기 종료", Symbol.Dismiss, Tone.Neutral, iconOnly: true))
                    session!.EndViewing();
            }
            else if (Command(ui, new(right, y, half, 32), state.Waiting ? "요청 취소" : "화면 요청",
                state.Waiting ? Symbol.Dismiss : Symbol.Request, Tone.Tinted, ready)) controller.RequestScreen(peer);
        }
        y += 40;
        DrawHorizontalLine(ui.GetWindowDrawList(), y, x, width, Border(ui), ui.WhiteTextureId);
        y += 6;
        var input = peer.IsInputSharingEnabled;
        var clipboard = peer.IsClipboardSharingEnabled;
        const float height = 30;
        ui.BeginDisabled(!peer.IsChatConnected);
        ui.PushFontSize(12);
        ui.SetCursorScreenPos(new(x + 1, y + (height - 18) / 2));
        if (ui.Checkbox("클립보드", ref clipboard)) controller.SetClipboard(peer, clipboard);
        ui.SetCursorScreenPos(new(x + MathF.Round((width - 86) / 2), y + (height - 18) / 2));
        if (ui.Checkbox("입력 공유", ref input)) controller.SetInput(peer, input);
        var side = (int)peer.BoundarySide;
        if (state.Remote == null && !state.Sharing)
        {
            ui.PushStyleVarY(UiStyleVar.FramePadding, 4);
            ui.SetCursorScreenPos(new(x + width - 86, y + MathF.Round((height - ui.GetFrameHeight()) / 2)));
            ui.SetNextItemWidth(86);
            ui.BeginDisabled(!peer.IsBoundarySideEditable);
            if (ui.Combo(ref side, Sides, 4, "input-side")) peer.SetBoundarySide((BoundarySide)side);
            ui.EndDisabled();
            ui.PopStyleVar();
        }
        else
            Label(ui, new(x + width - 100, y, 100, height), peer.UnderRemoteControl ? "제어받는 중" :
                peer.CanControlScreen ? "제어 가능" : "화면 연결됨", peer.UnderRemoteControl ? Danger : AccentText, 11, UiItemHorizontalAlign.Right);
        ui.PopFontSize();
        ui.EndDisabled();

        var help = !peer.IsChatConnected ? peer.StatusMessage : state.Requested ? "수락하면 주 모니터 전체가 상대에게 보입니다." :
            peer.UnderRemoteControl ? "Ctrl + Esc로 입력 공유를 끌 수 있습니다." :
            state.Sharing ? "주 모니터 전체를 공유하고 있습니다." :
            state.Waiting ? "상대의 화면 공유 수락을 기다리고 있습니다." :
            !string.IsNullOrEmpty(state.Notice) ? state.Notice :
            input && !peer.PeerInputEnabled ? "상대가 입력 공유를 켜면 제어할 수 있습니다." :
            clipboard && !peer.PeerClipboardEnabled ? "상대가 클립보드 공유를 켜면 연결됩니다." :
            state.Remote != null ? (peer.CanControlScreen ? "공유 화면을 클릭해 제어하세요. Esc로 해제합니다." :
                "양쪽에서 입력 공유를 켜면 화면을 제어할 수 있습니다.") :
            input ? $"마우스를 {Sides[side]} 끝으로 옮겨 기기를 제어하세요." : "파일이나 폴더를 이 창에 끌어다 놓아도 됩니다.";
        Label(ui, new(x, y + 32, width, 22), help, peer.UnderRemoteControl || state.Sharing ? Danger : TextSecondary(ui), 11);
    }

    private void RenderQuick(UiImmediateContext ui, UiRect rect, DeviceSession? peer)
    {
        Section(ui, rect);
        var quick = controller.Quick;
        float x = rect.X, y = rect.Y, width = rect.Width, half = (width - Gap) * .5f;
        var left = new UiRect(x, y + 37, half, 32);
        var right = left with { X = x + half + Gap };
        var title = new UiRect(x, y + 5, width, 28);
        if (quick.Sending)
        {
            Label(ui, title, quick.Progress, TextPrimary(ui), 12, bold: true);
            if (Command(ui, right, "전송 취소", Symbol.Dismiss, Tone.Stop)) quick.Cancel();
            return;
        }
        if (quick.Pending is { } draft)
        {
            var destination = Shorten(ui, draft.Destination, width * .36f, 12);
            var prefix = $"{destination}에 보내기   ·   ";
            var details = Shorten(ui, draft.Description, width - ui.CalcTextSize(prefix, 12).X - 10, 12,
                file: draft.Paths?.Length == 1);
            Label(ui, title, prefix + details, TextPrimary(ui), 12, bold: true);
            if (Command(ui, left, "취소")) quick.Cancel();
            if (Command(ui, right, $"{draft.Targets.Length}대에 전송", Symbol.Send, Tone.Primary)) quick.Send();
            return;
        }
        bool all = quick.All;
        var recipient = all ? $"주변 기기 {controller.Devices.Count}대" :
            peer?.TargetDevice.Nickname ?? "기기를 선택해 주세요.";
        Label(ui, title with { Width = width - 162 }, Shorten(ui, recipient, width - 166, 12), TextPrimary(ui), 12, bold: true);
        ui.SetCursorScreenPos(new(x + width - 142, y + 10));
        if (ui.Checkbox("모두 선택", ref all)) quick.All = all;
        if (Command(ui, new(x + width - 28, y + 5, 28, 28), "빠른 전송 닫기", Symbol.Dismiss, Tone.Subtle, iconOnly: true)) quick.Toggle();
        var enabled = all ? controller.Devices.Count != 0 : peer != null;
        if (Command(ui, left, "파일 선택", Symbol.Attach, Tone.Neutral, enabled)) controller.ChooseFiles(peer, quick: true);
        if (Command(ui, right, "클립보드 보내기", Symbol.Copy, Tone.Tinted, enabled && quick.HasText))
            quick.Prepare(controller.Devices,peer?.TargetDevice);
    }

    private void RenderUpdate(UiImmediateContext ui, UiRect rect, string version)
    {
        Section(ui, rect);
        bool ready = controller.CanRestart;
        Label(ui, new(rect.X, rect.Y + 5, rect.Width, 28), ready ? $"v{version} 업데이트 준비 완료 · 서명 확인됨"
            : "전송과 공유를 마치면 업데이트할 수 있습니다.", TextPrimary(ui), 12, bold: true);
        var width = (rect.Width - Gap) / 2;
        if (Command(ui, new(rect.X, rect.Y + 37, width, 32), "나중에")) controller.ShowUpdate = false;
        if (Command(ui, new(rect.X + width + Gap, rect.Y + 37, width, 32), "설치 후 재시작", tone: Tone.Primary, enabled: ready))
            controller.RestartForUpdate();
    }

    private void RenderDirect(UiImmediateContext ui, UiRect rect)
    {
        Section(ui, rect);
        var x = rect.X;
        var y = rect.Y + 5;
        var width = rect.Width;
        Label(ui, new(x, y, width - 126, 28), "직접 연결", TextPrimary(ui), 13, bold: true);
        if (Command(ui, new(x + width - 110, y, 110, 28), "내 코드 복사", Symbol.Copy, Tone.Subtle))
            controller.CopyInvite();
        y += 34;
        ui.PushFontSize(12);
        ui.PushStyleVarY(UiStyleVar.FramePadding, 4);
        ui.SetCursorScreenPos(new(x, y));
        ui.SetNextItemWidth(width - 80);
        ui.InputTextWithHint("##peer-invite", "상대의 초대 코드", ref _invite, Core.Transfer.PeerInvite.MaxLength);
        if (Command(ui, new(x + width - 72, y, 72, ui.GetItemRectSize().Y),
            controller.ConnectingPeer ? "연결 중" : "연결", tone: Tone.Primary,
            enabled: !controller.ConnectingPeer && !string.IsNullOrWhiteSpace(_invite))) controller.Join(_invite);
        ui.PopStyleVar();
        ui.PopFontSize();
    }

    private static void DrawHorizontalLine(UiDrawListBuilder draw, float y, float x, float width, UiColor color, UiTextureId textureId)
        => draw.AddRectFilled(new UiRect(x, y, width, 1), color, textureId);
}
