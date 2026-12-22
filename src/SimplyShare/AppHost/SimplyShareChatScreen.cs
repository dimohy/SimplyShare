using Duxel.Core;
using SimplyShare.Models;
using System.Text;
using static SimplyShare.AppHost.SimplyShareTheme;

namespace SimplyShare.AppHost;

internal sealed class SimplyShareChatScreen(DeviceSession state, Action<string> openTextViewer, Func<nint>? owner = null) : UiScreen
{
    private const string MessagesChildId = "chat-messages";
    private readonly UiTextScrollState _scroll = new();
    private string _previousText = "";
    private float _previousWidth, _composerHeight;
    private const int VisibleLines = 6;
    private static float LineHeight => UiFluentType200.LineHeight;
    private static float MaxInputHeight => ComposerSize.Height + LineHeight * (VisibleLines - 1);
    private int _knownMessageCount;
    private bool _wasAtMessageBottom = true;
    private bool _scrollToMessageBottom = true;
    private bool _showScrollToBottom;

    public override void Render(UiImmediateContext ui)
    {
        lock (state.Sync)
        {
            Begin(ui);
            ui.PushFontSize(FontSize);
            var canvas = ui.BeginWindowCanvas(WindowBackground(ui));
            var draw = ui.GetWindowDrawList();
            const float header = 56, inset = 12;
            var inputHeight = GetComposerInputHeight(state.InputText, canvas.Width);
            var inputY = canvas.Y + canvas.Height - inputHeight - inset;
            var footer = new UiRect(canvas.X, inputY - 30, canvas.Width, inputHeight + 42);
            var top = new UiRect(canvas.X, canvas.Y, canvas.Width, header);
            var content = new UiRect(canvas.X + 4, top.Y + header + 6, canvas.Width - 8, footer.Y - top.Y - header - 12);

            draw.AddRectFilled(top, Surface(ui), ui.WhiteTextureId);
            draw.AddRectFilled(footer, Surface(ui), ui.WhiteTextureId);
            DrawHorizontalLine(draw, top.Y + header - 1, top.X, top.Width, Border(ui), ui.WhiteTextureId);
            DrawHorizontalLine(draw, footer.Y, footer.X, footer.Width, Border(ui), ui.WhiteTextureId);
            Device(ui, new(top.X + inset, top.Y + 11, 34, 34), state.IsChatConnected);
            var peerWidth = top.Width - 214;
            Label(ui, new(top.X + 56, top.Y + 8, peerWidth, 21),
                Shorten(ui, state.TargetDevice.Nickname, peerWidth - 6, 14), TextPrimary(ui), 14, bold: true);
            Label(ui, new(top.X + 56, top.Y + 29, peerWidth, 17), state.TargetDevice.IpAddress, TextSecondary(ui), 11);
            Label(ui, new(top.X + top.Width - 148, top.Y, 132, header),
                state.IsChatConnected ? "QUIC  ·  직접 연결" : Shorten(ui, state.StatusMessage, 130, 11),
                TextSecondary(ui), 11, UiItemHorizontalAlign.Right);

            if (state.Messages.Count == 0)
            {
                var mid = content.Y + MathF.Round(content.Height / 2);
                Icon(ui, new(content.X, mid - 36, content.Width, 36), Symbol.Chat, Accent, 30);
                Label(ui, new(content.X, mid + 6, content.Width, 22), "첫 메시지를 보내 보세요.", TextSecondary(ui), 12, UiItemHorizontalAlign.Center);
            }
            else RenderMessages(ui, content);

            Label(ui, new(footer.X + inset, footer.Y, canvas.Width - 168, 30),
                state.TransferLabel ?? "파일이나 폴더를 이 창에 끌어다 놓으세요.", TextSecondary(ui), 11);
            Label(ui, new(footer.X + canvas.Width - 140, footer.Y, 128, 30),
                "Ctrl + Enter로 전송", TextSecondary(ui), 11, UiItemHorizontalAlign.Right);
            RenderComposer(ui, new(footer.X + inset, inputY, footer.Width - inset * 2, inputHeight));
            ui.EndWindowCanvas();
            ui.PopFontSize();
        }
    }

    private readonly struct ComposerSize : IUiTextareaSize
    {
        public static float Height => 40;
        public static float HorizontalPadding => 9;
        public static float VerticalPadding => 9;
        public static UiControlTypographyScope BeginText(UiControlContext context)
            => context.BeginTypography<UiRegularTypeface, UiFluentType200>();
    }

    private void RenderComposer(UiImmediateContext ui, UiRect rect)
    {
        const float button = 36, send = 76, gap = 6;
        var inputWidth = rect.Width - button - send - 2 * gap;
        var buttonY = rect.Y + MathF.Round((rect.Height - button) * .5f);
        ui.SetCursorScreenPos(new(rect.X, rect.Y));
        ui.InputTextMultiline<UiFluentMultilineInputBehavior, UiFluentTextareaPresentation<ComposerSize, UiFluentOutlineInput>>(
            "##chat-input", ref state.InputText, 4_096, new UiMultilineInputOptions { Placeholder = "메시지 입력", ScrollState = _scroll }, inputWidth, rect.Height);
        if (_scroll.MaximumOffset > 0 && _composerHeight < MaxInputHeight)
        {
            // The editor measures visual lines after shaping and wrapping, including IME preedit.
            var overflow = MathF.Ceiling(_scroll.MaximumOffset) + 1;
            _composerHeight = Math.Min(MaxInputHeight, _composerHeight + overflow);
            state.Refresh();
        }
        ui.SetItemDefaultFocus();
        var shortcut = ui.IsItemFocused() && ui.Shortcut(UiKey.Enter, KeyModifiers.Ctrl);
        if (Command(ui, new(rect.X + inputWidth + gap, buttonY, button, button), "파일 첨부", Symbol.Attach, Tone.Subtle, iconOnly: true))
        {
            try
            {
                var files = NativeFileDialog.PickFiles("전송할 파일 선택", owner?.Invoke() ?? 0);
                if (files.Count > 0) state.BeginSendFiles(files);
            }
            catch (System.ComponentModel.Win32Exception ex) { state.FileDialogFailed(ex); }
        }
        var enabled = !string.IsNullOrWhiteSpace(state.InputText) && state.IsChatConnected;
        if (Command(ui, new(rect.X + rect.Width - send, buttonY, send, button), "전송", Symbol.Send, Tone.Primary, enabled)
            || (enabled && shortcut)) state.BeginSendText();
    }

    private void RenderMessages(UiImmediateContext ui, UiRect messageRect)
    {
        if (state.Messages.Count != _knownMessageCount)
        {
            if (_wasAtMessageBottom)
            {
                _scrollToMessageBottom = true;
            }
            else
            {
                _showScrollToBottom = true;
            }

            _knownMessageCount = state.Messages.Count;
        }

        var draw = ui.GetWindowDrawList();
        ui.SetCursorScreenPos(new UiVector2(messageRect.X, messageRect.Y));
        _ = ui.BeginChild(MessagesChildId, new UiVector2(messageRect.Width, messageRect.Height), border: false);
        var contentOrigin = ui.GetCursorScreenPos();
        var contentWidth = MathF.Max(1f, ui.GetContentRegionAvail().X - 12f);

        foreach (var message in state.Messages)
        {
            var start = ui.GetCursorScreenPos();
            if (message.Type is ChatMessageType.System)
            {
                var systemRect = new UiRect(contentOrigin.X + 28f, start.Y + 5f, MathF.Max(1f, contentWidth - 56f), 16f);
                ui.DrawTextAligned(systemRect, message.Text ?? string.Empty, SimplyShareTheme.TextSecondary(ui), UiItemHorizontalAlign.Center, UiItemVerticalAlign.InkCenter, 10f);
                ui.SetCursorScreenPos(new UiVector2(contentOrigin.X, start.Y + 28f));
                continue;
            }

            const float bubblePadX = 10f;
            const float bubblePadY = 6f;
            const float bubbleMarginOuter = 6f;
            if (message.Type is ChatMessageType.Text)
            {
                var maxTextWidth = MathF.Max(56f, MathF.Min(280f, contentWidth - 88f));
                var wrapped = WrapText(ui, message.Text ?? string.Empty, maxTextWidth, 5);
                var textBubbleWidth = Math.Clamp(wrapped.Width + (bubblePadX * 2f), 52f, MathF.Min(300f, contentWidth - 68f));
                var textBubbleX = message.Direction is ChatDirection.Sent
                    ? contentOrigin.X + contentWidth - textBubbleWidth - bubbleMarginOuter
                    : contentOrigin.X + bubbleMarginOuter;
                var bubbleHeight = (wrapped.LineCount * 18f) + (bubblePadY * 2f);
                var bubbleRect = new UiRect(textBubbleX, start.Y + 2f, textBubbleWidth, bubbleHeight);

                ui.SetCursorScreenPos(new UiVector2(bubbleRect.X, bubbleRect.Y));
                _ = ui.InvisibleButton($"text-message##{message.Id}", new UiVector2(bubbleRect.Width, bubbleRect.Height));
                if (ui.IsItemHovered() && ui.IsMouseDoubleClicked((int)UiMouseButton.Left))
                {
                    openTextViewer(message.Text ?? string.Empty);
                }

                DrawMessageBubble(draw, bubbleRect, GetBubbleColor(ui, message), message.Direction, ui.WhiteTextureId, messageRect);
                Label(ui, new(bubbleRect.X + bubblePadX, bubbleRect.Y, bubbleRect.Width - bubblePadX * 2, bubbleRect.Height),
                    wrapped.Text, TextPrimary(ui), 13);
                DrawTimestamp(ui, message, bubbleRect);
                ui.SetCursorScreenPos(new UiVector2(contentOrigin.X, bubbleRect.Y + bubbleRect.Height + 17f));
                continue;
            }

            const float fileBubbleHeight = 56f;
            var fileTextWidth = ui.CalcTextSize(message.FileName ?? string.Empty, 12f).X;
            var fileBubbleWidth = Math.Clamp(fileTextWidth + 58f, 176f, MathF.Min(300f, contentWidth - 68f));
            var fileBubbleX = message.Direction is ChatDirection.Sent
                ? contentOrigin.X + contentWidth - fileBubbleWidth - bubbleMarginOuter
                : contentOrigin.X + bubbleMarginOuter;
            var fileRect = new UiRect(fileBubbleX, start.Y + 2f, fileBubbleWidth, fileBubbleHeight);
            ui.SetCursorScreenPos(new UiVector2(fileRect.X, fileRect.Y));
            var filePressed = ui.InvisibleButton($"file-message##{message.Id}", new UiVector2(fileRect.Width, fileRect.Height));
            if (filePressed && message.Direction is ChatDirection.Received && !string.IsNullOrWhiteSpace(message.FilePath))
            {
                state.OpenReceivedFile(message.FilePath);
            }

            DrawMessageBubble(draw, fileRect, GetBubbleColor(ui, message), message.Direction, ui.WhiteTextureId, messageRect);
            Icon(ui, new(fileRect.X + 8, fileRect.Y, 26, fileRect.Height), Symbol.Document, Accent, 20);
            var fileName = Shorten(ui, message.FileName ?? string.Empty, MathF.Max(1f, fileRect.Width - 50f), 12f, file:true);
            ui.PushDirectTextFontPaths(SimplyShareTheme.SemiBoldPrimaryFontPath, SimplyShareTheme.SemiBoldSecondaryFontPath);
            ui.DrawTextAligned(new UiRect(fileRect.X + 40f, fileRect.Y + 7f, fileRect.Width - 50f, 18f), fileName, SimplyShareTheme.TextPrimary(ui), fontSize: 12f);
            ui.PopDirectTextFontPaths();
            ui.DrawTextAligned(new UiRect(fileRect.X + 40f, fileRect.Y + 27f, fileRect.Width - 50f, 14f), FormatFileSize(message.FileSize), SimplyShareTheme.TextSecondary(ui), fontSize: 10f);
            if (message.Direction is ChatDirection.Received && !string.IsNullOrWhiteSpace(message.FilePath))
            {
                ui.DrawTextAligned(new UiRect(fileRect.X + 40f, fileRect.Y + 40f, fileRect.Width - 50f, 12f), "클릭하여 열기", ui.GetColorU32(UiStyleColor.CheckMark), fontSize: 9f);
            }
            DrawTimestamp(ui, message, fileRect);
            ui.SetCursorScreenPos(new UiVector2(contentOrigin.X, fileRect.Y + fileRect.Height + 17f));
        }

        if (_scrollToMessageBottom)
        {
            ui.SetScrollY(ui.GetScrollMaxY());
            _scrollToMessageBottom = false;
            _wasAtMessageBottom = true;
            _showScrollToBottom = false;
        }
        else
        {
            var maximumScroll = ui.GetScrollMaxY();
            _wasAtMessageBottom = maximumScroll <= 0f || ui.GetScrollY() >= maximumScroll - 4f;
            if (_wasAtMessageBottom)
            {
                _showScrollToBottom = false;
            }
        }

        ui.EndChild();

        if (_showScrollToBottom)
        {
            const float buttonWidth = 36f;
            const float buttonHeight = 28f;
            ui.SetCursorScreenPos(new UiVector2(
                messageRect.X + messageRect.Width - buttonWidth - 14f,
                messageRect.Y + messageRect.Height - buttonHeight - 12f));
            if (ui.Button("↓##scroll-chat-bottom", new UiVector2(buttonWidth, buttonHeight)))
            {
                _scrollToMessageBottom = true;
            }
        }
    }

    private static UiColor GetBubbleColor(UiImmediateContext ui, ChatMessage message)
        => message.Direction is ChatDirection.Sent ? SimplyShareTheme.BubbleSent(ui) : SimplyShareTheme.BubbleReceived(ui);

    private static void DrawTimestamp(UiImmediateContext ui, ChatMessage message, UiRect bubbleRect)
    {
        var timestampRect = message.Direction is ChatDirection.Sent
            ? new UiRect(bubbleRect.X + bubbleRect.Width - 44f, bubbleRect.Y + bubbleRect.Height + 1f, 40f, 12f)
            : new UiRect(bubbleRect.X + 4f, bubbleRect.Y + bubbleRect.Height + 1f, 40f, 12f);
        var label = message.Status switch
        {
            ChatMessageStatus.Failed => "전송 실패",
            ChatMessageStatus.Cancelled => "전송 취소",
            ChatMessageStatus.Sending => "전송 중",
            _ => message.Timestamp.ToString("HH:mm")
        };
        Label(ui, timestampRect, label, message.Status == ChatMessageStatus.Failed ? Danger : TextSecondary(ui), 10f);
    }

    private static WrappedText WrapText(UiImmediateContext ui, string text, float maxWidth, int maxLines)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new WrappedText(string.Empty, 1, 0f);
        }

        var lines = new List<string>(maxLines);
        var current = new StringBuilder();
        var truncated = false;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '\r')
            {
                continue;
            }

            if (character == '\n')
            {
                lines.Add(current.ToString());
                current.Clear();
                if (lines.Count == maxLines)
                {
                    truncated = index < text.Length - 1;
                    break;
                }

                continue;
            }

            current.Append(character);
            if (current.Length > 1 && ui.CalcTextSize(current.ToString(), 13f).X > maxWidth)
            {
                current.Length--;
                lines.Add(current.ToString());
                current.Clear();
                current.Append(character);
                if (lines.Count == maxLines)
                {
                    truncated = true;
                    break;
                }
            }
        }

        if (!truncated && current.Length > 0 && lines.Count < maxLines)
        {
            lines.Add(current.ToString());
        }

        if (lines.Count == 0)
        {
            lines.Add(string.Empty);
        }

        if (truncated)
        {
            var lastLine = lines[^1];
            while (lastLine.Length > 0 && ui.CalcTextSize($"{lastLine}…", 13f).X > maxWidth)
            {
                lastLine = lastLine[..^1];
            }

            lines[^1] = $"{lastLine}…";
        }

        var width = lines.Select(line => ui.CalcTextSize(line, 13f).X).DefaultIfEmpty(0f).Max();
        return new WrappedText(string.Join('\n', lines), lines.Count, width);
    }

    private readonly record struct WrappedText(string Text, int LineCount, float Width);

    private float GetComposerInputHeight(string text, float width)
    {
        if (width != _previousWidth || text.Length < _previousText.Length || text.Length == 0)
            _composerHeight = 0;
        _previousWidth = width;
        _previousText = text;
        var natural = ComposerSize.Height + LineHeight * text.AsSpan().Count('\n');
        return _composerHeight = Math.Min(MaxInputHeight, Math.Max(natural, _composerHeight));
    }

    private static void DrawMessageBubble(
        UiDrawListBuilder draw,
        UiRect rect,
        UiColor color,
        ChatDirection direction,
        UiTextureId textureId,
        UiRect clipRect)
    {
        const float radius = 10f;
        draw.AddRectFilledRounded(rect, color, textureId, radius, clipRect);

        var squareCorner = direction is ChatDirection.Sent
            ? new UiRect(rect.X + rect.Width - radius, rect.Y + rect.Height - radius, radius, radius)
            : new UiRect(rect.X, rect.Y + rect.Height - radius, radius, radius);
        draw.AddRectFilled(squareCorner, color, textureId, clipRect);
    }

    private static void DrawHorizontalLine(UiDrawListBuilder draw, float y, float x, float width, UiColor color, UiTextureId textureId)
        => draw.AddRectFilled(new UiRect(x, y, width, 1f), color, textureId);
}
