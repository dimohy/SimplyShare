using SimplyShare.Core;
using SimplyShare.Core.Transfer;
using SimplyShare.Models;
using SimplyShare.Services;

namespace SimplyShare.AppHost;

// Recipient list and payload are frozen together, before the user presses Send.
internal sealed class QuickTransfer(ITransferService transfers, IClipboardService clipboard, Action<Action> enqueue,
    Action<string> notify, CancellationToken lifetime)
{
    internal sealed record Draft(DeviceInfo[] Targets, string? Text, string[]? Paths)
    {
        internal string Description => Paths == null ? $"클립보드 텍스트 {Text!.Length:N0}자" :
            Paths.Length == 1 ? Path.GetFileName(Paths[0]) : $"파일·폴더 {Paths.Length}개";
        internal string Destination => Targets.Length == 1 ? Targets[0].Nickname : $"기기 {Targets.Length}대";
    }

    private CancellationTokenSource? _cancel;
    internal bool Visible { get; private set; }
    internal bool All { get; set; }
    internal Draft? Pending { get; private set; }
    internal bool Sending => _cancel != null;
    internal Task Active { get; private set; } = Task.CompletedTask;
    internal string Progress { get; private set; } = "";
    internal bool HasText => clipboard.HasText;

    internal void Toggle()
    {
        if (Sending) return;
        Visible = !Visible;
        All = false;
        Pending = null;
    }

    internal void Prepare(IReadOnlyList<DeviceInfo> devices, DeviceInfo? selected, IReadOnlyList<string>? paths = null)
    {
        if (!Visible || Sending) return;
        DeviceInfo[] targets = All ? devices.ToArray() : selected == null ? [] : [selected];
        if (targets.Length == 0 || targets.Any(d => !d.IsOnline || !QuicTransport.ValidPin(d.CertificateHash)))
        {
            notify("온라인 기기를 선택해 주세요.");
            return;
        }
        string? text = paths == null ? clipboard.CurrentText : null;
        if (paths is { Count: 0 }) return;
        if (paths == null && string.IsNullOrWhiteSpace(text))
        {
            notify("보낼 텍스트를 복사한 후 다시 시도해 주세요.");
            return;
        }
        if (text is { Length: > IClipboardService.MaxTextLength }) { notify("텍스트가 너무 깁니다. 파일로 보내 주세요."); return; }
        Pending = new(targets,text,paths?.ToArray());
        notify($"받는 기기 {string.Join(", ", targets.Select(d => d.Nickname))}");
    }

    internal void Cancel()
    {
        if (_cancel != null) _cancel.Cancel();
        else { Pending = null; notify("전송을 취소했습니다."); }
    }

    internal void Send()
    {
        if (!Visible || Sending || Pending is not { } draft || lifetime.IsCancellationRequested) return;
        Pending = null;
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Progress = $"{draft.Destination}에 전송 중";
        Active = RunAsync(draft,_cancel);
    }

    private async Task RunAsync(Draft draft, CancellationTokenSource cancel)
    {
        int sent=0, declined=0, failed=0;
        int count=draft.Targets.Length;
        try
        {
            await Parallel.ForEachAsync(draft.Targets, new ParallelOptions
            {
                MaxDegreeOfParallelism = 4, CancellationToken = cancel.Token
            }, async (device, token) =>
            {
                try
                {
                    if (draft.Paths != null) await transfers.SendFilesAsync(device,draft.Paths,token);
                    else await transfers.SendTextAsync(device,draft.Text!,token);
                    Interlocked.Increment(ref sent);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (OperationCanceledException) { Interlocked.Increment(ref declined); }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    AppLogger.Log(nameof(QuickTransfer), ex.Message);
                }
                enqueue(() => Progress = $"{count}대 중 {sent+declined+failed}대 처리 · {sent}대 전송 완료");
            });
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        finally
        {
            enqueue(() =>
            {
                int cancelled = count - sent - declined - failed;
                notify($"전송 완료 {sent}대" + (declined > 0 ? $" · 거절 {declined}대" : "")
                    + (failed > 0 ? $" · 실패 {failed}대" : "") + (cancelled > 0 ? $" · 취소 {cancelled}대" : ""));
                Visible = All = false;
                _cancel = null;
                cancel.Dispose();
            });
        }
    }
}
