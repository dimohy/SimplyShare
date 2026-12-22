using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using SimplyShare.Core;
using SimplyShare.Core.Input;
using SimplyShare.Core.Transfer;
using SimplyShare.Models;
using SimplyShare.Services;

namespace SimplyShare.AppHost;

internal sealed class DeviceSession : IDisposable
{
    private static readonly TimeSpan ConnectionRetryDelay = TimeSpan.FromSeconds(5);
    private readonly ITransferService _transferService;
    private readonly ISettingsService _settingsService;
    private readonly IClipboardService _clipboardService;
    private readonly Action _requestFrame;
    internal readonly object Sync = new();
    internal event Action? ChatRefresh;
    internal event Action? ViewerRefresh;
    internal event Action? MessageReceived;
    internal event Action? ScreenChanged;
    internal event Action<string>? FileStatus;

    internal void Refresh()
    {
        _requestFrame();
        ChatRefresh?.Invoke();
        ViewerRefresh?.Invoke();
    }

    private void OnScreenChanged()
    {
        if (!CanReceiveScreenInput()) _screenReceiver.Release();
        // Boundary control and viewer control need separate consent. Do not fall back to
        // remote edge control when the last shared frame disappears.
        if (IsInputSharingEnabled && _screenInputMode != HasScreen) RevokeInput();
        else if (_screenInputMode && IsInputSharingEnabled)
            EnqueueUi(UpdateEmergencyShortcut);
        ScreenChanged?.Invoke();
        Refresh();
    }
    private readonly Action<bool> _remoteUiInterferenceChanged;
    private readonly Action<bool> _remoteControlStateChanged;
    private readonly Action _remoteCursorActivity;
    private readonly ConcurrentQueue<Action> _uiActions = new();
    private ChatConnection? _chatConnection;
    internal ScreenSession? Screen { get; private set; }
    private readonly ScreenInputReceiver _screenReceiver;
    private readonly BoundaryInputReceiver _boundaryReceiver;
    private volatile bool _screenInputMode, _inputRevoked;
    private Action? _disconnected;
    private int _retry;
    private readonly Func<ScreenFrame>? _capture;
    internal bool UnderRemoteControl => _isBeingRemoteControlled || _screenReceiver.Active;
    internal bool CanControlScreen => CanInputShare && !_screenReceiver.Active &&
        Screen?.State is { ControlSupported: true, Remote: not null };
    private bool CanReceiveScreenInput() => CanInputShare && !_isDisposed &&
        Screen?.State is { ControlSupported: true, Sharing: true, Stopping: false };
    private bool HasScreen => Screen?.State is { Remote: not null } or { Sharing: true };
    internal bool PeerInputEnabled => _isPeerInputSharingEnabled;
    internal bool PeerClipboardEnabled => _isPeerClipboardSharingEnabled;

    internal void SendScreenInput(InputEvent packet)
    {
        if (packet.Kind == InputEventKind.ScreenLeave || CanControlScreen) EnqueueInputEvent(packet);
    }
    private bool _clipboardSubscribed;
    private bool _isConnecting;
    private volatile bool _isDisposed;
    private bool _isBoundaryMaster;
    private volatile bool _isPeerClipboardSharingEnabled;
    private volatile bool _isPeerInputSharingEnabled;

    // ── 리모트 입력 ──
    private readonly IInputDesktop _desktop;
    private readonly LocalInputHandlers _handlers;
    private volatile bool _isRemoteInputMode;
    private volatile bool _isBeingRemoteControlled;
    private volatile bool _isChatConnected;
    private volatile bool _isInputSharingEnabled;
    private System.Drawing.Rectangle _boundaryScreenBounds;
    private bool _leftCtrlDown;
    private bool _rightCtrlDown;
    private bool _remoteStopInProgress;
    private volatile bool _peerLeftChat;
    private long _lastRemoteCursorActivityTick;

    // ── 입력 채널/배치 ──
    private readonly Channel<InputEvent> _inputEventChannel = Channel.CreateUnbounded<InputEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });
    private readonly CancellationTokenSource _inputSendCts = new();
    private readonly Task _inputSendLoopTask;

    private readonly record struct PendingInput(int Generation, InputEvent Event);
    private readonly Channel<PendingInput> _incomingInputChannel = Channel.CreateUnbounded<PendingInput>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });
    private readonly CancellationTokenSource _inputInjectCts = new();
    private readonly Task _inputInjectLoopTask;

    private readonly List<InputEvent> _inputBatchBuffer = [];
    private readonly List<InputEvent> _incomingInjectBatchBuffer = [];
    private volatile bool _peerSupportsBoundaryPosition;
    private MonitorBoundary Edge => new(_boundaryScreenBounds, BoundarySide);

    private const int MaxInputBatchSize = 24;
    private const int MaxInjectBatchSize = 48;

    public DeviceSession(
        DeviceInfo device,
        ITransferService transferService,
        ISettingsService settingsService,
        IClipboardService clipboardService,
        Action requestFrame,
        Action<bool> remoteUiInterferenceChanged,
        Action<bool> remoteControlStateChanged,
        Action remoteCursorActivity,
        Action<IReadOnlyList<InputEvent>>? screenInjection = null,
        Func<ScreenFrame>? capture = null,
        IInputDesktop? desktop = null)
    {
        _screenReceiver = new(screenInjection ?? InputInjector.InjectBatch);
        _boundaryReceiver = new(screenInjection ?? InputInjector.InjectBatch);
        _capture = capture;
        TargetDevice = device;
        _transferService = transferService;
        _settingsService = settingsService;
        _clipboardService = clipboardService;
        _requestFrame = requestFrame;
        _remoteUiInterferenceChanged = remoteUiInterferenceChanged;
        _remoteControlStateChanged = remoteControlStateChanged;
        _remoteCursorActivity = remoteCursorActivity;

        BoundarySide = BoundarySide.Right;
        StatusMessage = "연결 대기 중...";

        _transferService.ProgressChanged += HandleProgressChanged;

        // 입력 전송/주입 루프 시작
        _inputSendLoopTask = Task.Run(() => InputSendLoopAsync(_inputSendCts.Token));
        _inputInjectLoopTask = Task.Run(() => InputInjectLoopAsync(_inputInjectCts.Token));

        _desktop = desktop ?? new InputDesktop();
        _handlers = new(OnLocalMouseDelta, OnLocalMouseButton, OnLocalMouseWheel, OnLocalKey,
            () => CanInputShare && !HasScreen && _isRemoteInputMode);
    }

    public DeviceInfo TargetDevice { get; private set; }
    internal void UpdateDevice(DeviceInfo value)
    {
        if (!IsChatConnected || TargetDevice.CertificateHash == value.CertificateHash) TargetDevice = value;
    }

    public List<ChatMessage> Messages { get; } = [];

    public string InputText = string.Empty;

    public string StatusMessage { get; private set; }
    internal string? TransferLabel { get; private set; }
    internal bool BusyForUpdate
    {
        get
        {
            lock (Sync)
                return HasScreen || IsInputSharingEnabled || Screen?.State is { Waiting: true } or { Requested: true }
                    || Messages.Exists(message => message.Status == ChatMessageStatus.Sending);
        }
    }

    public bool IsChatConnected
    {
        get => _isChatConnected;
        private set => _isChatConnected = value;
    }

    private volatile bool _isClipboardSharingEnabled;
    public bool IsClipboardSharingEnabled
    {
        get => _isClipboardSharingEnabled;
        private set => _isClipboardSharingEnabled = value;
    }

    public bool IsInputSharingEnabled
    {
        get => _isInputSharingEnabled;
        private set => _isInputSharingEnabled = value;
    }

    public string InputModeLabel { get; private set; } = string.Empty;

    public BoundarySide BoundarySide { get; private set; }

    public bool IsBoundarySideEditable { get; private set; }

    public string Title => $"{TargetDevice.Nickname} ({TargetDevice.IpAddress})";

    public void DrainUiActions()
    {
        lock (Sync)
        while (_uiActions.TryDequeue(out var action))
        {
            action();
        }
    }

    public void EnsureConnected()
    {
        if (_isDisposed || IsChatConnected || _isConnecting)
        {
            return;
        }

        _peerLeftChat = false;
        _isConnecting = true;
        var attempt = ++_retry;
        StatusMessage = "연결 시도 중...";
        Refresh();

        _ = Task.Run(async () =>
        {
            try
            {
                var chatConnection = await _transferService.ConnectChatAsync(TargetDevice, _inputSendCts.Token);
                EnqueueUi(() => AttachConnectionCore(chatConnection, isInitiator: true, startReceiveLoop: true));
            }
            catch (OperationCanceledException) when (_inputSendCts.IsCancellationRequested)
            {
                // 창 종료 시 연결과 재시도를 함께 중단한다.
            }
            catch (Exception ex)
            {
                AppLogger.Log(nameof(DeviceSession), $"채팅 연결 실패: {ex.Message}");
                EnqueueUi(() =>
                {
                    if (IsChatConnected || _isDisposed) return;
                    if (attempt >= 2)
                    {
                        _isConnecting = false;
                        _retry = 0;
                        StatusMessage = "연결 실패 · 기기를 다시 선택하면 재시도합니다.";
                    }
                    else StatusMessage = $"연결 실패 · {ConnectionRetryDelay.TotalSeconds:0}초 후 재시도";
                });

                try
                {
                    if (attempt >= 2) return;
                    await Task.Delay(ConnectionRetryDelay, _inputSendCts.Token);
                    EnqueueUi(() =>
                    {
                        if (!IsChatConnected && _isConnecting && _retry == attempt)
                        {
                            _isConnecting = false;
                            EnsureConnected();
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    // 창 종료 시 정상 취소.
                }
            }
        });
    }

    public void AttachIncomingConnection(ChatConnection chatConnection, bool isInitiator)
        => EnqueueUi(() => AttachConnectionCore(chatConnection, isInitiator, startReceiveLoop: true));

    public void AddReceivedMessage(ChatMessage message)
        => EnqueueUi(() => Messages.Add(message));

    public void SetBoundarySide(BoundarySide side)
    {
        if (BoundarySide == side || !Enum.IsDefined(side) || _isRemoteInputMode || _isBeingRemoteControlled)
        {
            return;
        }

        BoundarySide = side;
        Refresh();

        if (_isBoundaryMaster && IsChatConnected)
        {
            _ = SendChatConfigAsync(side);
        }
    }

    public void SetClipboardSharingEnabled(bool enabled)
    {
        if (IsClipboardSharingEnabled == enabled)
        {
            return;
        }

        IsClipboardSharingEnabled = enabled;

        UpdateClipboardSubscription();
        _ = SendSharePreferencesAsync();
        Refresh();
    }

    private void UpdateClipboardSubscription()
    {
        var enabled = !_isDisposed && IsClipboardSharingEnabled && _isPeerClipboardSharingEnabled;
        if (enabled == _clipboardSubscribed) return;
        if (enabled) _clipboardService.ClipboardTextChanged += HandleClipboardTextChanged;
        else _clipboardService.ClipboardTextChanged -= HandleClipboardTextChanged;
        _clipboardSubscribed = enabled;
    }

    private void RevokeInput()
    {
        _inputRevoked = true;
        _screenReceiver.Release();
        _boundaryReceiver.Release();
        EnqueueUi(() => SetInputSharingEnabled(false));
    }

    private void UpdateEmergencyShortcut()
    {
        if (!IsInputSharingEnabled || !_screenInputMode) return;
        try
        {
            if (Screen?.State is { Sharing: true, Stopping: false }) _desktop.Start(_handlers, keyboardOnly: true);
            else _desktop.Stop();
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(DeviceSession), $"입력 해제 단축키 등록 실패: {ex.Message}");
            SetInputSharingEnabled(false);
        }
    }

    public void SetInputSharingEnabled(bool enabled)
    {
        if (IsInputSharingEnabled == enabled || (enabled && !IsChatConnected)) return;
        if (enabled)
        {
            _screenInputMode = HasScreen;
            _inputRevoked = false;
            IsInputSharingEnabled = true;
            if (_screenInputMode)
                UpdateEmergencyShortcut();
            else
            {
                try
                {
                    _boundaryScreenBounds = _desktop.Monitor;
                    _desktop.Start(_handlers);
                }
                catch (Exception ex)
                {
                    AppLogger.Log(nameof(DeviceSession), $"입력 훅 시작 실패: {ex.Message}");
                    SetInputSharingEnabled(false);
                    return;
                }
            }
        }
        else
        {
            IsInputSharingEnabled = false;
            _screenInputMode = false;
            _screenReceiver.Release();
            _desktop.Stop();
            _leftCtrlDown = _rightCtrlDown = false;
            _ = DisableRemoteControlBothSidesAsync(notifyPeer: true);
        }
        UpdateInputModeLabel();
        _ = SendSharePreferencesAsync();
        Refresh();
    }

    public void BeginSendText()
    {
        var text = InputText;
        if (text.Length is 0)
        {
            return;
        }

        var message = new ChatMessage
        {
            Type = ChatMessageType.Text,
            Direction = ChatDirection.Sent,
            Text = text,
            Status = ChatMessageStatus.Sending,
            Progress = 0,
        };

        Messages.Add(message);
        InputText = string.Empty;
        StatusMessage = "텍스트 전송 중...";
        Refresh();

        _ = Task.Run(async () =>
        {
            try
            {
                if (_chatConnection is { IsConnected: true })
                {
                    await _chatConnection.SendTextAsync(
                        text,
                        _settingsService.Settings.Nickname,
                        _settingsService.Settings.DeviceId,
                        _settingsService.Settings.AdvertisedPort);
                }
                else
                {
                    await _transferService.SendTextAsync(TargetDevice, text);
                }


                EnqueueUi(() =>
                {
                    message.Status = ChatMessageStatus.Completed;
                    message.Progress = 1;
                    StatusMessage = "전송 완료";
                });
            }
            catch (Exception ex)
            {
                AppLogger.Log(nameof(DeviceSession), $"텍스트 전송 실패: {ex}");
                EnqueueUi(() =>
                {
                    message.Status = ChatMessageStatus.Failed;
                    StatusMessage = $"전송 실패: {ex.Message}";
                });
            }
        });
    }

    internal void FileDialogFailed(Exception ex)
    {
        Core.AppLogger.Log(nameof(NativeFileDialog), ex.Message);
        Messages.Add(new ChatMessage { Type = ChatMessageType.System, Direction = ChatDirection.Sent, Text = "파일 선택 창을 열지 못했습니다. 파일을 대화창에 끌어다 놓아 주세요." });
        Refresh();
    }

    private readonly HashSet<CancellationTokenSource> _outgoing = [];
    internal bool SendingFiles { get { lock (Sync) return _outgoing.Count != 0; } }
    internal void CancelFiles()
    {
        lock (Sync)
            foreach (var send in _outgoing) send.Cancel();
    }

    public void BeginSendFiles(IReadOnlyList<string> paths)
    {
        if (_isDisposed || paths.Count is 0)
        {
            return;
        }

        var destination = TargetDevice;
        var batch = new List<ChatMessage>();
        foreach (var path in paths)
        {
            var source = new FileInfo(path);
            batch.Add(new ChatMessage
            {
                Type = ChatMessageType.File,
                Direction = ChatDirection.Sent,
                FileName = Path.GetFileName(path),
                FileSize = source.Exists ? source.Length : 0,
                FilePath = path,
                Status = ChatMessageStatus.Sending,
                Progress = 0,
            });
        }

        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_inputSendCts.Token);
        lock (Sync) _outgoing.Add(cancel);
        Messages.AddRange(batch);
        StatusMessage = $"파일 {paths.Count}개 전송 중...";
        Refresh();

        _ = Task.Run(async () =>
        {
            try
            {
                await _transferService.SendFilesAsync(destination, paths, cancel.Token);
                EnqueueUi(() =>
                {
                    foreach (var message in batch)
                    {
                        message.Status = ChatMessageStatus.Completed;
                        message.Progress = 1;
                    }
                    StatusMessage = "파일 전송 완료";
                    FileStatus?.Invoke($"{destination.Nickname}에 파일을 보냈습니다.");
                });
            }
            catch (OperationCanceledException)
            {
                var reason = cancel.IsCancellationRequested ? "전송을 취소했습니다." : "상대가 파일 수신을 거절했습니다.";
                EnqueueUi(() =>
                {
                    TransferLabel = null;
                    foreach (var message in batch) message.Status = ChatMessageStatus.Cancelled;
                    StatusMessage = reason;
                    FileStatus?.Invoke(reason);
                });
            }
            catch (Exception ex)
            {
                AppLogger.Log(nameof(DeviceSession), $"파일 전송 실패: {ex}");
                EnqueueUi(() =>
                {
                    TransferLabel = null;
                    foreach (var message in batch) message.Status = ChatMessageStatus.Failed;
                    StatusMessage = $"파일 전송 실패: {ex.Message}";
                    FileStatus?.Invoke(StatusMessage);
                });
            }
            finally
            {
                lock (Sync) _outgoing.Remove(cancel);
                cancel.Dispose();
                Refresh();
            }
        });
    }

    public void OpenReceivedFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(DeviceSession), $"수신 파일 열기 실패: {ex}");
            StatusMessage = $"파일 열기 실패: {ex.Message}";
            Refresh();
        }
    }

    private void AttachConnectionCore(ChatConnection chatConnection, bool isInitiator, bool startReceiveLoop)
    {
        _isConnecting = false;
        _retry = 0;
        // If both devices dial at once, retain the same connection on both ends.
        bool preferOutbound = string.CompareOrdinal(_settingsService.Settings.DeviceId, TargetDevice.DeviceId) < 0;
        if (_isDisposed || !chatConnection.IsConnected ||
            (_chatConnection is { IsConnected: true } existing && existing.PeerCertificateHash != chatConnection.PeerCertificateHash) ||
            (_chatConnection is { IsConnected: true }
            && (isInitiator == _isBoundaryMaster || isInitiator != preferOutbound || BusyForUpdate || IsClipboardSharingEnabled)))
        {
            chatConnection.Dispose();
            return;
        }

        if (_chatConnection != null)
        {
            IsChatConnected = false;
            SetInputSharingEnabled(false);
            SetClipboardSharingEnabled(false);
            Detach();
        }
        _isPeerInputSharingEnabled = _isPeerClipboardSharingEnabled = false;
        _chatConnection = chatConnection;
        if (TargetDevice.CertificateHash != chatConnection.PeerCertificateHash)
            TargetDevice = TargetDevice with { CertificateHash = chatConnection.PeerCertificateHash, IpAddress = chatConnection.PeerAddress };
        Screen = new ScreenSession(chatConnection, OnScreenChanged, _capture, present: () => ViewerRefresh?.Invoke());
        _chatConnection.TextReceived += HandleChatTextReceived;
        _chatConnection.ClipboardTextReceived += HandleClipboardTextReceived;
        _chatConnection.ChatConfigReceived += HandleChatConfigReceived;
        _chatConnection.SharePreferencesReceived += HandleSharePreferencesReceived;
        _chatConnection.ChatCloseRequested += HandleChatCloseRequested;
        _disconnected = () => HandleChatDisconnected(chatConnection);
        _chatConnection.Disconnected += _disconnected;
        _chatConnection.InputEventReceived += HandleInputEventReceived;
        _chatConnection.RemoteControlStopReceived += HandleRemoteControlStopReceived;

        _peerLeftChat = false;
        IsChatConnected = true;
        StatusMessage = "연결됨";
        _isBoundaryMaster = isInitiator;
        IsBoundarySideEditable = isInitiator;
        UpdateInputModeLabel();

        if (startReceiveLoop)
        {
            _chatConnection.StartReceiveLoop();
        }

        if (_isBoundaryMaster)
        {
            _ = SendChatConfigAsync(BoundarySide);
        }

        _ = SendSharePreferencesAsync();
        Refresh();
    }

    private void HandleChatTextReceived(string senderNickname, string senderDeviceId, string text)
    {
        _ = senderNickname;
        _ = senderDeviceId;

        EnqueueUi(() =>
        {
            Messages.Add(new ChatMessage
            {
                Type = ChatMessageType.Text,
                Direction = ChatDirection.Received,
                Text = text,
            });
            StatusMessage = "새 메시지 도착";
            MessageReceived?.Invoke();
        });
    }

    private void HandleClipboardTextReceived(string senderNickname, string senderDeviceId, string text)
    {
        _ = senderNickname;
        _ = senderDeviceId;

        if (!IsClipboardSharingEnabled || !_isPeerClipboardSharingEnabled)
        {
            return;
        }

        try
        {
            if (text != _clipboardService.CurrentText && !_clipboardService.SetText(text))
                EnqueueUi(() => StatusMessage = "상대의 텍스트를 클립보드에 복사할 수 없습니다.");
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(DeviceSession), $"클립보드 반영 실패: {ex}");
        }
    }

    private void HandleChatConfigReceived(ChatConfig config)
    {
        if (_isBoundaryMaster)
        {
            return;
        }

        if (Enum.IsDefined(config.BoundarySide))
            EnqueueUi(() => SetBoundarySide(Mirror(config.BoundarySide)));
    }

    private void HandleSharePreferencesReceived(SharePreferences preferences)
    {
        _peerSupportsBoundaryPosition = preferences.BoundaryPositionSupported;
        _isPeerInputSharingEnabled = preferences.InputSharingEnabled;
        _isPeerClipboardSharingEnabled = preferences.ClipboardSharingEnabled;
        if (!_isPeerInputSharingEnabled)
        {
            _screenReceiver.Release();
            _boundaryReceiver.Release();
        }
        EnqueueUi(() =>
        {
            UpdateClipboardSubscription();
            UpdateInputModeLabel();
            if (!_isPeerInputSharingEnabled && (_isRemoteInputMode || _isBeingRemoteControlled))
                _ = DisableRemoteControlBothSidesAsync();
        });
    }

    private void HandleChatCloseRequested()
    {
        EnqueueUi(() =>
        {
            Screen?.Dispose();
            _peerLeftChat = true;
            SetInputSharingEnabled(false);
            SetClipboardSharingEnabled(false);
            var exitMessage = $"{TargetDevice.Nickname}님이 나갔습니다.";
            if (!Messages.Any(message => message.Type is ChatMessageType.System && message.Text == exitMessage))
            {
                Messages.Add(new ChatMessage
                {
                    Type = ChatMessageType.System,
                    Direction = ChatDirection.Received,
                    Text = exitMessage,
                });
            }
            IsChatConnected = false;
            IsBoundarySideEditable = false;
            StatusMessage = exitMessage;
            UpdateInputModeLabel();
        });
    }

    private void HandleChatDisconnected(ChatConnection source)
    {
        if (_chatConnection != source) return;
        _isPeerInputSharingEnabled = _isPeerClipboardSharingEnabled = false;
        _screenReceiver.Release();
        _boundaryReceiver.Release();
        EnqueueUi(() =>
        {
            if (_chatConnection != source) return;
            // 원격 입력 정리
            ExitRemoteMode();
            SetBeingRemoteControlled(false);
            _desktop.Stop();

            IsChatConnected = false;
            IsBoundarySideEditable = false;
            _screenInputMode = IsInputSharingEnabled = false;
            _isPeerInputSharingEnabled = false;
            _isPeerClipboardSharingEnabled = false;
            SetClipboardSharingEnabled(false);
            StatusMessage = _peerLeftChat
                ? $"{TargetDevice.Nickname}님이 나갔습니다."
                : "연결 끊김";
            UpdateInputModeLabel();
        });
    }

    private void HandleClipboardTextChanged(string text)
    {
        if (_isDisposed || !IsClipboardSharingEnabled || !_isPeerClipboardSharingEnabled ||
            _chatConnection is not { IsConnected: true } connection || text.Length is 0 or > IClipboardService.MaxTextLength)
            return;
        _ = SendClipboardAsync(connection, text);
    }

    private async Task SendClipboardAsync(ChatConnection connection, string text)
    {
        try
        {
            var settings = _settingsService.Settings;
            await connection.SendClipboardTextAsync(text, settings.Nickname, settings.DeviceId, settings.AdvertisedPort, _inputSendCts.Token);
        }
        catch (OperationCanceledException) when (_isDisposed) { }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(DeviceSession), $"클립보드 전송 실패: {ex.Message}");
        }
    }

    private async Task SendChatConfigAsync(BoundarySide side)
    {
        if (_chatConnection is not { IsConnected: true })
        {
            return;
        }

        try
        {
            await _chatConnection.SendChatConfigAsync(
                new ChatConfig { BoundarySide = side },
                _settingsService.Settings.Nickname,
                _settingsService.Settings.DeviceId,
                _settingsService.Settings.AdvertisedPort);
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(DeviceSession), $"채팅 설정 전송 실패: {ex}");
        }
    }

    private async Task SendSharePreferencesAsync()
    {
        if (_chatConnection is not { IsConnected: true })
        {
            return;
        }

        try
        {
            await _chatConnection.SendSharePreferencesAsync(
                new SharePreferences
                {
                    ClipboardSharingEnabled = IsClipboardSharingEnabled,
                    InputSharingEnabled = IsInputSharingEnabled,
                    BoundaryPositionSupported = true,
                },
                _settingsService.Settings.Nickname,
                _settingsService.Settings.DeviceId,
                _settingsService.Settings.AdvertisedPort);
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(DeviceSession), $"공유 설정 전송 실패: {ex}");
        }
    }

    private void HandleProgressChanged(TransferProgress progress)
    {
        if (!string.Equals(progress.PeerDeviceId, TargetDevice.DeviceId, StringComparison.Ordinal))
        {
            return;
        }

        EnqueueUi(() =>
        {
            TransferLabel = progress.Status == TransferStatus.InProgress ? $"파일 전송 중  {progress.Progress:P0}" : null;
            StatusMessage = progress.Status switch
            {
                TransferStatus.InProgress => $"{progress.CurrentFileName} 전송 중... {progress.Progress:P0}",
                TransferStatus.Completed => "전송 완료",
                TransferStatus.Failed => "전송 실패",
                TransferStatus.Cancelled => "전송 취소",
                TransferStatus.Rejected => "전송 거부",
                _ => StatusMessage,
            };
        });
    }

    private void UpdateInputModeLabel()
    {
        InputModeLabel = IsInputSharingEnabled
            ? (_isPeerInputSharingEnabled ? "입력 모드: 로컬" : "입력 모드: 대기")
            : string.Empty;
    }

    private void EnqueueUi(Action action)
    {
        _uiActions.Enqueue(action);
        Refresh();
    }

    private static BoundarySide Mirror(BoundarySide side)
        => side switch
        {
            BoundarySide.Right => BoundarySide.Left,
            BoundarySide.Left => BoundarySide.Right,
            BoundarySide.Top => BoundarySide.Bottom,
            BoundarySide.Bottom => BoundarySide.Top,
            _ => BoundarySide.Left,
        };

    private bool CanInputShare
        => !_isDisposed && IsInputSharingEnabled && !_inputRevoked && _isPeerInputSharingEnabled && IsChatConnected
            && _screenInputMode == HasScreen;

    private bool CanReceiveBoundaryInput() => CanInputShare && !HasScreen;

    // ── 리모트 입력 모드 ──

    private void EnterRemoteMode(ushort position)
    {
        if (_isRemoteInputMode || !CanInputShare)
            return;

        _isRemoteInputMode = true;
        _desktop.Capture(Edge);
        if (_peerSupportsBoundaryPosition)
            EnqueueInputEvent(new() { Kind = InputEventKind.BoundaryEnter, Arg1 = position });
        InputModeLabel = "입력 모드: 원격";
        NotifyRemoteUiInterferenceChanged();
        Refresh();
    }

    private void ExitRemoteMode()
    {
        if (!_isRemoteInputMode)
            return;

        _isRemoteInputMode = false;
        _desktop.Release();
        InputModeLabel = "입력 모드: 로컬";
        NotifyRemoteUiInterferenceChanged();
        Refresh();
    }

    private void SetBeingRemoteControlled(bool value)
    {
        if (_isBeingRemoteControlled == value)
            return;

        _isBeingRemoteControlled = value;
        _remoteControlStateChanged(value);
        NotifyRemoteUiInterferenceChanged();
    }

    private void NotifyRemoteUiInterferenceChanged()
        => _remoteUiInterferenceChanged(_isRemoteInputMode || _isBeingRemoteControlled);

    private async Task DisableRemoteControlBothSidesAsync(bool notifyPeer = false, ushort? returnAt = null)
    {
        _boundaryReceiver.Release();
        ExitRemoteMode();
        SetBeingRemoteControlled(false);

        if (notifyPeer && _chatConnection is { IsConnected: true })
        {
            try
            {
                var settings = _settingsService.Settings;
                await _chatConnection.SendRemoteControlStopAsync(
                    settings.Nickname,
                    settings.DeviceId,
                    settings.AdvertisedPort,
                    CancellationToken.None, returnAt);
            }
            catch (Exception ex)
            {
                AppLogger.Log(nameof(DeviceSession), $"RemoteControlStop 전송 실패: {ex.Message}");
            }
        }
    }

    private void TryTriggerRemoteBoundaryReturn(int dx, int dy)
    {
        if (!_isBeingRemoteControlled)
            return;

        if (_remoteStopInProgress)
            return;

        if (!NativeCursor.TryGetCursorPosition(out var x, out var y))
            return;

        var bounds = ScreenInfo.VirtualScreen;

        var shouldStop = BoundarySide switch
        {
            BoundarySide.Left => dx < 0 && x <= bounds.Left + 1,
            BoundarySide.Right => dx > 0 && x >= bounds.Right - 2,
            BoundarySide.Top => dy < 0 && y <= bounds.Top + 1,
            BoundarySide.Bottom => dy > 0 && y >= bounds.Bottom - 2,
            _ => false
        };

        if (!shouldStop)
            return;

        _remoteStopInProgress = true;
        _ = DisableRemoteControlBothSidesAsync(notifyPeer: true).ContinueWith(_ =>
        {
            _remoteStopInProgress = false;
        }, TaskScheduler.Default);
    }

    // ── 로컬 입력 이벤트 핸들러 ──

    private void OnLocalKey(int vk, bool isDown)
    {

        if (vk is 0x11 or 0xA2) _leftCtrlDown = isDown;
        if (vk is 0xA3) _rightCtrlDown = isDown;

        var ctrlDown = _leftCtrlDown || _rightCtrlDown;

        // Ctrl+Esc: 양쪽 원격 제어 즉시 해제
        if (isDown && vk is 0x1B && ctrlDown && IsInputSharingEnabled)
        {
            RevokeInput();
            return;
        }

        if (!CanInputShare || HasScreen || _isBeingRemoteControlled)
            return;

        if (!_isRemoteInputMode)
            return;

        EnqueueInputEvent(new InputEvent
        {
            Kind = isDown ? InputEventKind.KeyDown : InputEventKind.KeyUp,
            Arg1 = vk,
            Arg3 = Environment.TickCount
        });
    }

    private void OnLocalMouseDelta(int dx, int dy)
    {
        if (!CanInputShare || HasScreen || _isBeingRemoteControlled)
            return;

        if (!_isRemoteInputMode)
        {
            if (_desktop.Position is { } p && Edge.Crossed(p.X, p.Y, dx, dy))
                EnterRemoteMode(Edge.Position(p.X, p.Y));
            return;
        }

        if (dx is 0 && dy is 0)
            return;

        EnqueueInputEvent(new InputEvent
        {
            Kind = InputEventKind.MouseMove,
            Arg1 = dx,
            Arg2 = dy,
            Arg3 = Environment.TickCount
        });
    }

    private void OnLocalMouseWheel(int delta)
    {
        if (_isBeingRemoteControlled)
            return;

        if (!CanInputShare || HasScreen || _isBeingRemoteControlled)
            return;

        if (!_isRemoteInputMode)
            return;

        EnqueueInputEvent(new InputEvent
        {
            Kind = InputEventKind.MouseWheel,
            Arg1 = delta,
            Arg3 = Environment.TickCount
        });
    }

    private void OnLocalMouseButton(int button, bool isDown)
    {
        if (_isBeingRemoteControlled)
            return;

        if (!CanInputShare || HasScreen || _isBeingRemoteControlled)
            return;

        if (!_isRemoteInputMode)
            return;

        EnqueueInputEvent(new InputEvent
        {
            Kind = isDown ? InputEventKind.MouseDown : InputEventKind.MouseUp,
            Arg1 = button,
            Arg3 = Environment.TickCount
        });
    }

    // ── 입력 큐잉/배치/전송/주입 루프 ──

    private void EnqueueInputEvent(InputEvent inputEvent)
    {
        if (!_isDisposed) _inputEventChannel.Writer.TryWrite(inputEvent);
    }

    private async Task InputSendLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var queuedEvent in _inputEventChannel.Reader.ReadAllAsync(cancellationToken))
            {
                _inputBatchBuffer.Clear();

                // Preserve the order of moves, button transitions and keystrokes.
                // Batching only affects the number of writes to the QUIC stream.
                _inputBatchBuffer.Add(queuedEvent);
                while (_inputBatchBuffer.Count < MaxInputBatchSize && _inputEventChannel.Reader.TryRead(out var next))
                    _inputBatchBuffer.Add(next);

                _inputBatchBuffer.RemoveAll(packet => packet.Kind != InputEventKind.ScreenLeave &&
                    (!CanInputShare || (packet.IsViewerInput ? !CanControlScreen : HasScreen || !_isRemoteInputMode)));
                if (_inputBatchBuffer.Count == 0) continue;

                try
                {
                    var settings = _settingsService.Settings;
                    if (_chatConnection is not { IsConnected: true })
                        continue;

                    if (_inputBatchBuffer.Count is 1)
                    {
                        await _chatConnection.SendInputEventAsync(
                            _inputBatchBuffer[0],
                            settings.Nickname, settings.DeviceId, settings.AdvertisedPort,
                            cancellationToken);
                    }
                    else
                    {
                        await _chatConnection.SendInputEventsAsync(
                            _inputBatchBuffer,
                            settings.Nickname, settings.DeviceId, settings.AdvertisedPort,
                            cancellationToken);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AppLogger.Log(nameof(DeviceSession), $"입력 이벤트 전송 실패: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 정상 종료
        }
    }

    private async Task InputInjectLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var inputEvent in _incomingInputChannel.Reader.ReadAllAsync(cancellationToken))
            {
                if (!CanInputShare || HasScreen)
                    continue;

                _incomingInjectBatchBuffer.Clear();
                _incomingInjectBatchBuffer.Add(inputEvent.Event);

                while (_incomingInjectBatchBuffer.Count < MaxInjectBatchSize &&
                       _incomingInputChannel.Reader.TryPeek(out var next) && next.Generation == inputEvent.Generation &&
                       _incomingInputChannel.Reader.TryRead(out var nextInputEvent))
                {
                    _incomingInjectBatchBuffer.Add(nextInputEvent.Event);
                }

                if (!CanInputShare || HasScreen) continue;

                try
                {
                    bool positioned = _peerSupportsBoundaryPosition;
                    if (!_boundaryReceiver.Receive(inputEvent.Generation, _incomingInjectBatchBuffer,
                            CanReceiveBoundaryInput, positioned ? Edge : null,
                            positioned ? ScreenInfo.VirtualScreen : default, out var returnAt))
                        continue;

                    if (returnAt is { } position)
                    {
                        await DisableRemoteControlBothSidesAsync(notifyPeer: true, returnAt: position);
                        continue;
                    }
                    int moveDx = 0, moveDy = 0;
                    bool moved = false;
                    foreach (var item in _incomingInjectBatchBuffer)
                    {
                        if (item.Kind == InputEventKind.BoundaryEnter) moved = true;
                        if (item.Kind != InputEventKind.MouseMove) continue;
                        moved = true;
                        moveDx += item.Arg1;
                        moveDy += item.Arg2;
                    }
                    if (moved)
                    {
                        if (!positioned) TryTriggerRemoteBoundaryReturn(moveDx, moveDy);
                        var now = Environment.TickCount64;
                        if (now - _lastRemoteCursorActivityTick >= 16)
                        {
                            _lastRemoteCursorActivityTick = now;
                            _remoteCursorActivity();
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Log(nameof(DeviceSession), $"수신 입력 배치 주입 실패: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 정상 종료
        }
    }

    // ── 수신 이벤트 핸들러 ──

    private void HandleInputEventReceived(InputEvent inputEvent)
    {
        if (inputEvent.IsViewerInput)
        {
            var before = _screenReceiver.Active;
            _screenReceiver.Receive(inputEvent, CanReceiveScreenInput);
            if (_screenReceiver.Active != before) Refresh();
            return;
        }
        int generation = _boundaryReceiver.Generation;
        if (!CanReceiveBoundaryInput() || _isRemoteInputMode) return;
        if (inputEvent.Kind == InputEventKind.BoundaryEnter)
        {
            if (!_peerSupportsBoundaryPosition || (uint)inputEvent.Arg1 > ushort.MaxValue || _isBeingRemoteControlled) return;
        }
        else if (inputEvent.Kind is < InputEventKind.MouseMove or > InputEventKind.KeyUp ||
                 (_peerSupportsBoundaryPosition && !_isBeingRemoteControlled)) return;
        SetBeingRemoteControlled(true);
        _incomingInputChannel.Writer.TryWrite(new(generation, inputEvent));
    }

    private void HandleRemoteControlStopReceived(ushort? position)
    {
        _screenReceiver.Release();
        _boundaryReceiver.Release();
        EnqueueUi(() =>
        {
            bool returning = _isRemoteInputMode && _peerSupportsBoundaryPosition && CanReceiveBoundaryInput();
            _ = DisableRemoteControlBothSidesAsync();
            if (returning && position is { } offset)
                _desktop.Reposition(Edge.Landing(offset));
        });
    }

    /// <summary>피어에게 RemoteControlStop + ChatCloseRequest를 순차 전송 후 로컬 상태 해제</summary>
    internal async Task NotifyPeerAndCloseAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (_chatConnection is { IsConnected: true })
            {
                var settings = _settingsService.Settings;
                await _chatConnection.SendRemoteControlStopAsync(
                    settings.Nickname, settings.DeviceId, settings.AdvertisedPort, cancellationToken);
                await _chatConnection.SendChatCloseRequestAsync(
                    settings.Nickname, settings.DeviceId, settings.AdvertisedPort, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(DeviceSession), $"피어 종료 알림 실패: {ex.Message}");
        }
        finally
        {
            ExitRemoteMode();
            SetBeingRemoteControlled(false);
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _screenReceiver.Release();
        _boundaryReceiver.Release();

        // 원격 입력 정리
        ExitRemoteMode();
        _inputSendCts.Cancel();
        _inputInjectCts.Cancel();
        _inputEventChannel.Writer.TryComplete();
        _incomingInputChannel.Writer.TryComplete();

        _desktop.Dispose();

        _transferService.ProgressChanged -= HandleProgressChanged;

        UpdateClipboardSubscription();
        Detach();
        IsInputSharingEnabled = false;
        IsClipboardSharingEnabled = false;
        IsChatConnected = false;
        InputModeLabel = string.Empty;
    }

    private void Detach()
    {
        Screen?.Dispose();
        Screen = null;
        if (_chatConnection is not null)
        {
            _chatConnection.TextReceived -= HandleChatTextReceived;
            _chatConnection.ClipboardTextReceived -= HandleClipboardTextReceived;
            _chatConnection.ChatConfigReceived -= HandleChatConfigReceived;
            _chatConnection.SharePreferencesReceived -= HandleSharePreferencesReceived;
            _chatConnection.ChatCloseRequested -= HandleChatCloseRequested;
            _chatConnection.Disconnected -= _disconnected;
            _chatConnection.InputEventReceived -= HandleInputEventReceived;
            _chatConnection.RemoteControlStopReceived -= HandleRemoteControlStopReceived;
            _chatConnection.Dispose();
            _chatConnection = null;
        }
    }
}
