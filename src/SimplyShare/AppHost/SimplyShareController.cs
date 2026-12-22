using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Duxel.App;
using Duxel.Windows.App;
using SimplyShare.Core;
using SimplyShare.Core.Transfer;
using SimplyShare.Models;
using SimplyShare.Services;

namespace SimplyShare.AppHost;

internal sealed class SimplyShareController
{
    private readonly ISettingsService _settingsService;
    private readonly Func<IReadOnlyList<string>, string?> _localAddress;
    private readonly IDiscoveryService _discoveryService;
    private readonly ITransferService _transferService;
    private readonly IClipboardService _clipboardService;
    private readonly ConcurrentQueue<Action> _uiActions = new();
    private readonly Dictionary<string, DuxelModelessWindow> _viewers = [];
    private readonly HashSet<string> _unread = [];
    private readonly HashSet<string> _incomingRequests = [];
    private readonly HashSet<string> _viewWhenReady = [];
    private NativeWindowHook? _mainHook;
    private readonly Dictionary<string, DeviceSession> _sessions = [];
    private readonly Dictionary<string, DuxelModelessWindow> _chatWindows = [];
    private readonly HashSet<string> _remoteUiInterferenceDeviceIds = [];
    private readonly HashSet<string> _autoHiddenChatDeviceIds = [];
    private readonly List<DeviceInfo> _devices = [];
    // Permission follows the authenticated process certificate and expires when either app restarts.
    private readonly ConcurrentDictionary<string, string> _filePermissions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _transferPromptLock = new(1, 1);
    private readonly object _remoteCursorOverlaySync = new();
    private NativeRemoteCursorOverlay? _remoteCursorOverlay;
    private nint _mainWindowHandle;
    private int _isInitialized;
    private int _isUpdating;
    private long _retryUpdateAfter;
    private Task? _updateDownload;
    internal string[] StartupArguments { get; set; } = [];
    internal sealed record UpdateOffer(string Folder, string Version);
    internal UpdateOffer? PendingUpdate { get; private set; }
    private UpdateOffer? _restart;
    internal bool CandidateFailed => AutoUpdater.StartingCandidate(StartupArguments) && _runtimeStarted == 0;
    internal bool ShowUpdate { get; set; }
    internal QuickTransfer Quick { get; }
    internal bool CanRestart => !Quick.Sending && Quick.Pending == null && !_transferService.Transferring && _transferPromptLock.CurrentCount > 0
        && _isSettingsWindowOpen == 0 && !ConnectingPeer && _sessions.Values.All(peer => !peer.BusyForUpdate);
    private int _isSettingsWindowOpen;
    private int _runtimeStarted;
    private readonly CancellationTokenSource _lifetime = new();
    internal bool ConnectingPeer { get; private set; }

    internal void CopyInvite()
    {
        if (!System.Net.IPAddress.TryParse(LocalIpAddress, out _))
        {
            StatusMessage = "네트워크 연결을 확인해 주세요.";
            return;
        }
        if (Settings.BoundTransferPort != Settings.TransferPort)
        {
            StatusMessage = "포트를 변경했습니다. 앱을 다시 시작한 후 복사해 주세요.";
            return;
        }
        var code = PeerInvite.Create(Settings, LocalIpAddress);
        StatusMessage = _clipboardService.SetText(code)
            ? "초대 코드를 복사했습니다. 앱을 다시 켜면 코드가 바뀝니다."
            : "초대 코드를 복사할 수 없습니다.";
    }

    internal void Join(string code)
    {
        if (ConnectingPeer) return;
        if (PeerInvite.Parse(code, Settings) is not { } peer)
        {
            StatusMessage = "상대의 초대 코드와 허용 네트워크 대역을 확인해 주세요.";
            return;
        }
        if (_sessions.TryGetValue(peer.DeviceId, out var existing) && existing.IsChatConnected)
        {
            SelectDevice(peer.DeviceId);
            StatusMessage = $"{existing.TargetDevice.Nickname} 기기와 이미 연결되어 있습니다.";
            return;
        }
        ConnectingPeer = true;
        StatusMessage = "상대 기기에 직접 연결하는 중…";
        _ = JoinAsync(peer, _lifetime.Token);
    }

    private async Task JoinAsync(DeviceInfo peer, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var chat = await _transferService.ConnectChatAsync(peer, timeout.Token);
            if (cancellationToken.IsCancellationRequested)
            {
                chat.Dispose();
                return;
            }
            _discoveryService.AddOrUpdateDevice(peer);
            EnqueueUi(() =>
            {
                ConnectingPeer = false;
                AttachPeer(peer, chat, isInitiator: true);
                StatusMessage = $"{peer.Nickname} 기기와 직접 연결했습니다.";
            });
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(SimplyShareController), $"QUIC 연결 실패: {ex.Message}");
            EnqueueUi(() =>
            {
                ConnectingPeer = false;
                StatusMessage = "연결 실패. 새 초대 코드와 방화벽 설정을 확인해 주세요.";
            });
        }
    }
    private bool _autoHiddenMainWindow;

    public SimplyShareController(
        ISettingsService settingsService,
        IDiscoveryService discoveryService,
        ITransferService transferService,
        IClipboardService clipboardService,
        Func<IReadOnlyList<string>, string?>? localAddress = null)
    {
        _localAddress = localAddress ?? TryGetLocalIpv4;
        _settingsService = settingsService;
        _discoveryService = discoveryService;
        _transferService = transferService;
        _clipboardService = clipboardService;
        Quick = new(transferService, clipboardService, EnqueueUi, text => StatusMessage = text, _lifetime.Token);
    }

    public readonly SettingsDraft SettingsDraft = new();
    public readonly SetupDraft SetupDraft = new();

    public string StatusMessage { get; private set; } = "초기화 중...";
    public string LocalIpAddress { get; private set; } = "감지 중...";
    public string? SelectedDeviceId { get; private set; }
    public TransferProgress? ActiveTransferProgress { get; private set; }
    public string? LastError { get; private set; }

    public AppSettings Settings => _settingsService.Settings;
    public byte[] IconData { get; set; } = [];
    public bool IsSetupRequired => !Settings.IsSetupCompleted;
    public IReadOnlyList<DeviceInfo> Devices => _devices;

    internal DeviceSession? SelectedSession
        => SelectedDeviceId is not null && _sessions.TryGetValue(SelectedDeviceId, out var session)
            ? session
            : null;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _isInitialized, 1) == 1)
        {
            return;
        }

        await _settingsService.LoadAsync(cancellationToken);
        SimplyShareTheme.IsDark = Settings.DarkMode ?? (Duxel.Platform.Windows.WindowsSystemTheme.GetAppColorScheme() == Duxel.Core.UiSystemColorScheme.Dark);
        LoadDraftsFromSettings();
        RefreshLocalIpAddress();

        _discoveryService.DevicesChanged += HandleDevicesChanged;
        _discoveryService.UpdateAvailable += HandleUpdateAvailable;
        _transferService.TransferRequested += HandleTransferRequestedAsync;
        _transferService.ProgressChanged += HandleTransferProgressChanged;
        _transferService.TextReceived += HandleTextReceived;
        _transferService.FilesReceived += HandleFilesReceived;
        _transferService.PeerConnected += HandlePeerConnected;
        _transferService.ChatEstablished += HandleChatEstablished;

        if (!IsSetupRequired)
        {
            try
            {
                const int BusyRetries = 20;
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        await StartRuntimeServicesAsync(cancellationToken);
                        break;
                    }
                    catch (Exception ex) when (AutoUpdater.Restarting(StartupArguments) && attempt < BusyRetries &&
                        ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied })
                    {
                        await Task.Delay(250, cancellationToken);
                    }
                }
            }
            catch (Exception ex) when (ex is System.Net.Quic.QuicException or SocketException or PlatformNotSupportedException)
            {
                AppLogger.Log(nameof(SimplyShareController), ex.Message);
                StatusMessage = LastError = ex is PlatformNotSupportedException
                    ? "QUIC를 사용할 수 없습니다. Windows와 msquic.dll을 확인해 주세요."
                    : "연결을 시작할 수 없습니다. 포트 설정을 확인하고 다시 실행해 주세요.";
                return;
            }
        }

        StatusMessage = IsSetupRequired
            ? "초기 설정을 완료하면 검색과 전송을 시작합니다."
            : "주변 기기를 찾고 있습니다.";
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _isInitialized, 0, 1) != 1)
        {
            return;
        }

        _mainHook?.Dispose();
        _lifetime.Cancel();
        await Quick.Active;
        if (_updateDownload != null) await _updateDownload;
        if (PendingUpdate is { } pending) AutoUpdater.Discard(pending.Folder);
        foreach (var viewer in _viewers.Values) viewer.RequestClose();
        _discoveryService.DevicesChanged -= HandleDevicesChanged;
        _discoveryService.UpdateAvailable -= HandleUpdateAvailable;
        _transferService.TransferRequested -= HandleTransferRequestedAsync;
        _transferService.ProgressChanged -= HandleTransferProgressChanged;
        _transferService.TextReceived -= HandleTextReceived;
        _transferService.FilesReceived -= HandleFilesReceived;
        _transferService.PeerConnected -= HandlePeerConnected;
        _transferService.ChatEstablished -= HandleChatEstablished;
        _clipboardService.Stop();

        var wasRunning = Interlocked.Exchange(ref _runtimeStarted, 0) != 0;

        foreach (var chatWindow in _chatWindows.Values)
        {
            chatWindow.RequestClose();
        }

        foreach (var chatWindowState in _sessions.Values)
        {
            chatWindowState.Dispose();
        }

        _viewers.Clear();
        _chatWindows.Clear();
        _sessions.Clear();
        lock (_remoteCursorOverlaySync)
        {
            _remoteCursorOverlay?.Dispose();
            _remoteCursorOverlay = null;
        }
        if (wasRunning)
        {
            await _transferService.StopServerAsync(cancellationToken);
            await _discoveryService.StopAsync(cancellationToken);
        }
        // Start the installer only after all listeners and sessions have released their handles.
        if (_restart is { } prepared)
        {
            try { AutoUpdater.RestartPrepared(prepared.Folder, prepared.Version); }
            catch (Exception e)
            {
                AppLogger.Log(nameof(SimplyShareController), $"설치 도우미를 시작하지 못했습니다. 백업 보존: {e}");
                Environment.ExitCode = 1;
            }
        }
    }

    public async Task<bool> ShowInitialSetupAsync()
    {
        if (!IsSetupRequired)
        {
            return true;
        }

        var completed = false;
        await DuxelWindowsApp.ShowModalAsync(closeRequested => new DuxelAppOptions
        {
            Design = SimplyShareTheme.Design,
            Window = new DuxelWindowOptions
            {
                Title = "SimplyShare - 초기 설정",
                Width = 400,
                Height = 350,
                MinWidth = 400,
                MinHeight = 350,
                Resizable = false,
                ShowMinimizeButton = false,
                ShowMaximizeButton = false,
                CenterOnScreen = true,
                IconData = IconData,
                WindowCreated = SimplyShareTheme.TitleBar,
            },
            Renderer = SimplyShareTheme.CompactRenderer,
            Font = SimplyShareTheme.CompactFont,
            Screen = new SimplyShareSetupScreen(SetupDraft, () =>
            {
                var error = TryCompleteInitialSetup();
                completed = error is null;
                return error;
            }, closeRequested),
        });

        return completed;
    }

    internal string? TryCompleteInitialSetup()
    {
        try
        {
            LastError = null;
            CompleteSetupAsync().GetAwaiter().GetResult();
            return LastError ?? (IsSetupRequired ? StatusMessage : null);
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(SimplyShareController), $"초기 설정 실패: {ex}");
            return $"초기 설정 실패: {ex.Message}";
        }
    }

    private async Task StartRuntimeServicesAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _runtimeStarted, 1, 0) != 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Settings.DownloadPath);
            await _transferService.StartServerAsync(cancellationToken);
            try { await _discoveryService.StartAsync(cancellationToken); }
            catch
            {
                await _transferService.StopServerAsync(CancellationToken.None);
                throw;
            }
        }
        catch
        {
            Interlocked.Exchange(ref _runtimeStarted, 0);
            throw;
        }
    }

    public void DrainUiActions()
    {
        while (_uiActions.TryDequeue(out var action)) action();
        foreach (var peer in _sessions.Values) peer.DrainUiActions();
    }

    public void SelectDevice(string deviceId)
    {
        if (_devices.FirstOrDefault(device => device.DeviceId == deviceId) is not { } device) return;
        SelectedDeviceId = deviceId;
        GetOrCreateSession(device).EnsureConnected();
    }

    internal bool HasUnread(string id) => _unread.Contains(id);
    internal DeviceSession? Session(string id) => _sessions.GetValueOrDefault(id);
    internal bool ChatIsOpen(string id) => _chatWindows.TryGetValue(id, out var chat) && !chat.IsClosed;

    internal void SetInput(DeviceSession peer, bool enabled)
    {
        if (enabled)
            foreach (var other in _sessions.Values)
                if (other != peer && other.IsInputSharingEnabled) other.SetInputSharingEnabled(false);
        peer.SetInputSharingEnabled(enabled);
    }

    internal void SetClipboard(DeviceSession peer, bool enabled)
    {
        if (enabled)
            foreach (var other in _sessions.Values)
                if (other != peer && other.IsClipboardSharingEnabled) other.SetClipboardSharingEnabled(false);
        peer.SetClipboardSharingEnabled(enabled);
    }

    internal void ChooseFiles(DeviceSession? peer, bool quick = false)
    {
        try
        {
            var files = NativeFileDialog.PickFiles("전송할 파일 선택", _mainWindowHandle);
            if (files.Count == 0) return;
            if (quick) Quick.Prepare(_devices, peer?.TargetDevice, files);
            else SendFiles(peer, files);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            AppLogger.Log(nameof(NativeFileDialog), ex.Message);
            StatusMessage = "파일을 선택하지 못했습니다. 이 창에 끌어다 놓아 주세요.";
        }
    }

    private void SendFiles(DeviceSession? peer, IReadOnlyList<string> paths)
    {
        if (peer == null)
        {
            StatusMessage = "파일을 보낼 기기를 먼저 선택해 주세요.";
            return;
        }
        lock (peer.Sync) peer.BeginSendFiles(paths);
        StatusMessage = $"{peer.TargetDevice.Nickname} 기기로 파일을 보냅니다.";
    }

    internal void OpenDownloads()
    {
        try
        {
            var directory = Directory.CreateDirectory(NormalizePath(Settings.DownloadPath));
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(directory.FullName) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            AppLogger.Log(nameof(SimplyShareController), ex.Message);
            StatusMessage = "받은 파일을 저장한 폴더를 열 수 없습니다.";
        }
    }

    internal void ToggleTheme()
    {
        SimplyShareTheme.IsDark = !SimplyShareTheme.IsDark;
        Settings.DarkMode = SimplyShareTheme.IsDark;
        SimplyShareTheme.TitleBar(_mainWindowHandle);
        foreach (var window in _chatWindows.Values.Concat(_viewers.Values))
            if (!window.IsClosed) SimplyShareTheme.TitleBar(window.WindowHandle);
        foreach (var peer in _sessions.Values) peer.Refresh();
        DuxelApp.RequestFrame();
        _ = SaveThemeAsync();
    }

    private async Task SaveThemeAsync()
    {
        try { await _settingsService.SaveAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(SimplyShareController), ex.Message);
            EnqueueUi(() => StatusMessage = "테마를 저장하지 못했습니다.");
        }
    }

    public void ReloadSettingsDraft()
    {
        LoadDraftsFromSettings();
        StatusMessage = "설정 초안이 현재 저장값으로 되돌아갔습니다.";
    }

    public void AttachMainWindowHandle(nint windowHandle)
    {
        SimplyShareTheme.TitleBar(windowHandle);
        Interlocked.Exchange(ref _mainWindowHandle, windowHandle);
        _mainHook = new NativeWindowHook(windowHandle, paths =>
        {
            var id = SelectedDeviceId;
            EnqueueUi(() =>
            {
                var destination = id == null ? null : Session(id);
                if (Quick.Visible && !ShowUpdate)
                {
                    if (Quick.Pending == null && !Quick.Sending) Quick.Prepare(_devices, destination?.TargetDevice, paths);
                    return;
                }
                SendFiles(destination, paths);
            });
        }, input: (message, _, value) =>
        {
            const uint WmClipboardUpdate = 0x031D;
            if (message == WmClipboardUpdate)
            {
                _clipboardService.NotifyChange();
                if (Quick.Visible) DuxelApp.RequestFrame();
                return true;
            }
            if (!NativeTrayNotification.IsClick(message, value)) return false;
            RestoreMainWindow();
            return true;
        });
        if (!_clipboardService.Start(windowHandle))
            StatusMessage = "클립보드 변경 알림을 켤 수 없습니다.";
        _ = ReleaseIdleBuffersAsync(_lifetime.Token);
    }

    private int _idleGeneration;

    // Duxel loads fonts on first paint and allocates image buffers for each viewer.
    // Reclaim temporary allocations only after the last window change has settled.
    private async Task ReleaseIdleBuffersAsync(CancellationToken token)
    {
        const int SettleMilliseconds = 2000;
        int generation = Interlocked.Increment(ref _idleGeneration);
        try { await Task.Delay(SettleMilliseconds, token); }
        catch (OperationCanceledException) { return; }
        EnqueueUi(() =>
        {
            if (generation != Volatile.Read(ref _idleGeneration) || token.IsCancellationRequested ||
                _viewers.Count != 0 || !CanRestart || _isUpdating != 0) return;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        });
    }

    public void RestoreMainWindow()
    {
        var windowHandle = Interlocked.CompareExchange(ref _mainWindowHandle, nint.Zero, nint.Zero);
        if (windowHandle != nint.Zero)
        {
            DuxelWindowsApp.RestoreWindow(windowHandle);
        }
    }

    public void ExitApplication()
    {
        DuxelApp.Exit();
    }

    public async void OpenSettingsWindow()
    {
        if (Interlocked.CompareExchange(ref _isSettingsWindowOpen, 1, 0) != 0)
        {
            StatusMessage = "설정 창이 이미 열려 있습니다.";
            return;
        }

        try
        {
            var dialogDraft = CloneSettingsDraft(SettingsDraft);
            var ownerWindowHandle = Interlocked.CompareExchange(ref _mainWindowHandle, nint.Zero, nint.Zero);

            await DuxelWindowsApp.ShowModalAsync(closeRequested => new DuxelAppOptions
            {
                Design = SimplyShareTheme.Design,
                Window = new DuxelWindowOptions
                {
                    Title = "SimplyShare - 설정",
                    Width = 420,
                    Height = 450,
                    MinWidth = 420,
                    MinHeight = 450,
                    Resizable = false,
                    ShowMinimizeButton = false,
                    ShowMaximizeButton = false,
                    CenterOnScreen = ownerWindowHandle == nint.Zero,
                    CenterOnOwner = ownerWindowHandle != nint.Zero,
                    OwnerWindowHandle = ownerWindowHandle,
                    IconData = IconData,
                    WindowCreated = SimplyShareTheme.TitleBar,
                },
                Renderer = SimplyShareTheme.CompactRenderer,
                Font = SimplyShareTheme.CompactFont,
                Frame = new DuxelFrameOptions
                {
                    EnableIdleFrameSkip = true,
                    LineHeightScale = 1.2f,
                },
                Screen = new SimplyShareSettingsScreen(dialogDraft, TrySaveSettingsDialog),
            }, ownerWindowHandle);
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(SimplyShareController), $"설정 창 열기 실패: {ex}");
            LastError = ex.Message;
            StatusMessage = $"설정 창 열기 실패: {ex.Message}";
        }
        finally
        {
            Interlocked.Exchange(ref _isSettingsWindowOpen, 0);
            DuxelApp.RequestFrame();
        }
    }

    public void OpenChatWindow(string deviceId)
    {
        if (_devices.FirstOrDefault(device => device.DeviceId == deviceId) is not { } device)
        {
            StatusMessage = "채팅을 열 장치를 찾지 못했습니다.";
            return;
        }

        if (_chatWindows.TryGetValue(deviceId, out var existingWindow) && !existingWindow.IsClosed)
        {
            existingWindow.Restore();
            StatusMessage = $"{device.Nickname} 채팅 창을 활성화했습니다.";
            return;
        }

        var chatWindowState = GetOrCreateSession(device);
        chatWindowState.EnsureConnected();
        _unread.Remove(deviceId);
        Action? refresh = null;
        NativeWindowHook? windowHook = null;
        nint chatWindowHandle = nint.Zero;

        var chatWindow = DuxelWindowsApp.ShowModeless(session => new DuxelAppOptions
        {
            Design = SimplyShareTheme.Design,
            Window = new DuxelWindowOptions
            {
                Title = $"{device.Nickname} ({device.IpAddress})",
                VSync = false,
                Width = 450,
                Height = 600,
                MinWidth = 450,
                MinHeight = 600,
                Resizable = true,
                ShowMinimizeButton = true,
                ShowMaximizeButton = true,
                CenterOnScreen = true,
                IconData = IconData,
                WindowCreated = windowHandle =>
                {
                    SimplyShareTheme.TitleBar(windowHandle);
                    chatWindowHandle = windowHandle;
                    windowHook = new NativeWindowHook(windowHandle, paths => EnqueueUi(() => SendFiles(chatWindowState, paths)));
                    refresh = session.RequestFrame;
                    chatWindowState.ChatRefresh += refresh;
                },
            },
            Renderer = SimplyShareTheme.CompactRenderer,
            Font = SimplyShareTheme.CompactFont,
            Frame = new DuxelFrameOptions
            {
                EnableIdleFrameSkip = true,
                LineHeightScale = 1.2f,
            },
            Screen = new SimplyShareChatScreen(chatWindowState, text => OpenTextViewerWindow(text, chatWindowHandle), () => chatWindowHandle),
        }, () =>
        {
            windowHook?.Dispose();
            chatWindowState.ChatRefresh -= refresh;
            EnqueueUi(() =>
            {
                if (_chatWindows.TryGetValue(deviceId, out var current) && current.WindowHandle == chatWindowHandle)
                    _chatWindows.Remove(deviceId);
                _autoHiddenChatDeviceIds.Remove(deviceId);
            });
        });

        _chatWindows[deviceId] = chatWindow;
        StatusMessage = $"{device.Nickname} 채팅 창을 열었습니다.";
    }

    private void UpdateRemoteCursorOverlayState(bool active)
    {
        lock (_remoteCursorOverlaySync)
        {
            if (active)
            {
                _remoteCursorOverlay ??= new NativeRemoteCursorOverlay();
                _remoteCursorOverlay.Show();
            }
            else
            {
                _remoteCursorOverlay?.Hide();
            }
        }
    }

    private void UpdateRemoteCursorOverlayPosition()
    {
        lock (_remoteCursorOverlaySync)
        {
            _remoteCursorOverlay?.UpdatePosition();
        }
    }

    private void QueueRemoteUiInterferenceChange(string deviceId, bool active)
    {
        _uiActions.Enqueue(() => UpdateRemoteUiInterference(deviceId, active));
        DuxelApp.RequestFrame();
    }

    private void UpdateRemoteUiInterference(string deviceId, bool active)
    {
        if (active)
        {
            _remoteUiInterferenceDeviceIds.Add(deviceId);

            if (_chatWindows.TryGetValue(deviceId, out var chatWindow) &&
                NativeWindowHook.HideIfVisible(chatWindow.WindowHandle))
            {
                _autoHiddenChatDeviceIds.Add(deviceId);
            }
        }
        else
        {
            _remoteUiInterferenceDeviceIds.Remove(deviceId);

            if (_autoHiddenChatDeviceIds.Remove(deviceId) &&
                _chatWindows.TryGetValue(deviceId, out var chatWindow))
            {
                NativeWindowHook.ShowWithoutActivation(chatWindow.WindowHandle);
            }
        }

        UpdateMainWindowRemoteInterference();
    }

    private void UpdateMainWindowRemoteInterference()
    {
        var mainWindowHandle = Interlocked.CompareExchange(ref _mainWindowHandle, nint.Zero, nint.Zero);

        if (_remoteUiInterferenceDeviceIds.Count > 0)
        {
            if (NativeWindowHook.HideIfVisible(mainWindowHandle)) _autoHiddenMainWindow = true;
            return;
        }

        if (_autoHiddenMainWindow)
        {
            _autoHiddenMainWindow = false;
            NativeWindowHook.ShowWithoutActivation(mainWindowHandle);
        }
    }

    public void BeginSaveSettings()
        => _ = SaveSettingsAsync();

    public void BeginCompleteSetup()
        => _ = CompleteSetupAsync();

    private async Task SaveSettingsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await SaveSettingsCoreAsync(SettingsDraft, cancellationToken, reloadDraftsOnSuccess: true);
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(SimplyShareController), $"설정 저장 실패: {ex}");
            LastError = ex.Message;
            StatusMessage = $"설정 저장 실패: {ex.Message}";
        }
    }

    private async Task CompleteSetupAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            string name = ValidateDeviceName(SetupDraft.Nickname);
            var networkRanges = SetupDraft.NetworkRangesText
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (networkRanges.FirstOrDefault(static range => !NetworkRangeFilter.IsValidPattern(range)) is { } invalidRange)
            {
                throw new InvalidOperationException($"올바르지 않은 네트워크 대역입니다: {invalidRange}");
            }

            Directory.CreateDirectory(Settings.DownloadPath);
            var previous = (Settings.Nickname, Settings.NetworkRanges, Settings.IsSetupCompleted);
            Settings.Nickname = name;
            Settings.NetworkRanges = [.. networkRanges];
            Settings.IsSetupCompleted = true;
            try { await _settingsService.SaveAsync(cancellationToken); }
            catch
            {
                (Settings.Nickname, Settings.NetworkRanges, Settings.IsSetupCompleted) = previous;
                throw;
            }
            LoadDraftsFromSettings();
            RefreshLocalIpAddress();
            try
            {
                await StartRuntimeServicesAsync(cancellationToken);
                StatusMessage = "주변 기기를 찾고 있습니다.";
            }
            catch (Exception e) when (e is System.Net.Quic.QuicException or SocketException or PlatformNotSupportedException)
            {
                // The user needs access to the main settings to choose an available port.
                AppLogger.Log(nameof(SimplyShareController), e.Message);
                StatusMessage = e is PlatformNotSupportedException
                    ? "QUIC를 사용할 수 없습니다. Windows와 msquic.dll을 확인해 주세요."
                    : "설정에서 포트를 바꾼 뒤 앱을 다시 실행해 주세요.";
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(SimplyShareController), $"초기 설정 저장 실패: {ex}");
            LastError = ex.Message;
            StatusMessage = $"초기 설정 저장 실패: {ex.Message}";
        }
    }

    internal void HandleDevicesChanged(IReadOnlyList<DeviceInfo> devices)
        => EnqueueUi(() =>
        {
            var previousCount = _devices.Count;
            _devices.Clear();
            foreach (var device in devices)
            {
                var connected = Session(device.DeviceId);
                connected?.UpdateDevice(device);
                _devices.Add(connected?.TargetDevice ?? device);
            }
            // A manually connected peer need not be reachable by broadcast.
            foreach (var state in _sessions.Values)
                if (state.IsChatConnected && !_devices.Any(d => d.DeviceId == state.TargetDevice.DeviceId))
                    _devices.Add(state.TargetDevice with { IsOnline = true });

            if (_devices.Count is 0)
            {
                SelectedDeviceId = null;
                if (previousCount != 0) StatusMessage = "주변 기기를 찾고 있습니다.";
            }
            else
            {
                if (SelectedDeviceId is not null && !_devices.Any(device => device.DeviceId == SelectedDeviceId))
                {
                    SelectedDeviceId = null;
                }

                if (previousCount != _devices.Count) StatusMessage = $"온라인 기기 {_devices.Count}대";
            }

            RefreshLocalIpAddress();
        });

    internal void ConfirmStartup()
    {
        if (StartupArguments.Length == 0 || _runtimeStarted == 0) return;
        var arguments = StartupArguments;
        StartupArguments = [];
        if (AutoUpdater.ConfirmStartup(arguments)) StatusMessage = LastError = "업데이트에 실패해 이전 버전으로 복구했습니다.";
    }

    private void HandleUpdateAvailable(DeviceInfo device)
    {
        if (_lifetime.IsCancellationRequested || !AppVersion.IsNewerThan(device.Version)
            || Environment.TickCount64 < Volatile.Read(ref _retryUpdateAfter)
            || Interlocked.CompareExchange(ref _isUpdating, 1, 0) != 0) return;
        _updateDownload = DownloadUpdateAsync(device, _lifetime.Token);
    }

    private async Task DownloadUpdateAsync(DeviceInfo device, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var folder = await _transferService.RequestUpdateAsync(device, timeout.Token);
            if (folder == null) throw new InvalidDataException("상대 기기에 서명된 배포본이 없습니다.");
            NotifyUpdateReady(folder,device.Version);
            EnqueueUi(() =>
            {
                NativeTrayNotification.Show(Interlocked.CompareExchange(ref _mainWindowHandle, nint.Zero, nint.Zero),
                    "SimplyShare 업데이트", "메인 창에서 새 버전을 확인하고 재시작할 수 있습니다.");
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(SimplyShareController), $"업데이트 중단: {ex.Message}");
            EnqueueUi(() => StatusMessage = LastError = "새 버전을 확인하지 못했습니다. 현재 버전을 계속 사용합니다.");
            Volatile.Write(ref _retryUpdateAfter, Environment.TickCount64 + (long)TimeSpan.FromMinutes(5).TotalMilliseconds);
            Volatile.Write(ref _isUpdating, 0);
        }
    }

    internal void NotifyUpdateReady(string folder, string version)
    {
        PendingUpdate = new(folder, version);
        EnqueueUi(() =>
        {
            ShowUpdate = !Quick.Visible;
            StatusMessage = $"v{version} 배포 서명을 확인했습니다.";
        });
    }

    internal void RestartForUpdate()
    {
        if (PendingUpdate is not { } pending || !CanRestart || !ShowUpdate) return;
        try
        {
            AutoUpdater.Prepare(pending.Folder, pending.Version);
            _restart = pending;
            PendingUpdate = null;
            ExitApplication();
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(SimplyShareController), $"업데이트 준비 실패: {ex}");
            StatusMessage = LastError = "업데이트를 시작하지 못했습니다. 설치 폴더와 배포 파일을 확인해 주세요.";
            AutoUpdater.Discard(pending.Folder);
            PendingUpdate = null;
            ShowUpdate = false;
            Volatile.Write(ref _retryUpdateAfter, Environment.TickCount64 + (long)TimeSpan.FromMinutes(5).TotalMilliseconds);
            Volatile.Write(ref _isUpdating, 0);
        }
    }

    internal bool FileTransferApproved(TransferRequest request) =>
        request.Type is TransferType.File or TransferType.Files && QuicTransport.ValidPin(request.CertificateHash)
        && _filePermissions.TryGetValue(request.SenderDeviceId, out var approved) && approved == request.CertificateHash;

    internal void GrantFilePermission(TransferRequest request) => _filePermissions[request.SenderDeviceId] = request.CertificateHash;

    private async Task<bool> HandleTransferRequestedAsync(TransferRequest request)
    {
        await _transferPromptLock.WaitAsync(_lifetime.Token);
        try
        {
            if (FileTransferApproved(request)) return true;
            RestoreMainWindow();
            var ownerWindowHandle = Interlocked.CompareExchange(ref _mainWindowHandle, nint.Zero, nint.Zero);
            NativeTrayNotification.Show(
                ownerWindowHandle,
                $"{request.SenderNickname}님의 전송 요청",
                request.Type == TransferType.Text ? "텍스트 수신 요청" : $"파일 및 폴더 {request.Files.Count}개 ({SimplyShareTheme.FormatFileSize(request.TotalSize)})");
            var accepted = false;
            bool remember = false;
            await DuxelWindowsApp.ShowModalAsync(closeRequested => new DuxelAppOptions
            {
                Design = SimplyShareTheme.Design,
                Window = new DuxelWindowOptions
                {
                    Title = "전송 요청",
                    Width = 390,
                    Height = 230,
                    MinWidth = 350,
                    MinHeight = 230,
                    Resizable = false,
                    ShowMinimizeButton = false,
                    ShowMaximizeButton = false,
                    CenterOnScreen = ownerWindowHandle == nint.Zero,
                    CenterOnOwner = ownerWindowHandle != nint.Zero,
                    OwnerWindowHandle = ownerWindowHandle,
                    IconData = IconData,
                    WindowCreated = SimplyShareTheme.TitleBar,
                },
                Renderer = SimplyShareTheme.CompactRenderer,
                Font = SimplyShareTheme.CompactFont,
                Screen = new SimplyShareTransferRequestScreen(request, (value, allowMore) =>
                {
                    accepted = value;
                    remember = allowMore;
                    closeRequested();
                }),
            }, ownerWindowHandle);

            if (accepted && remember) GrantFilePermission(request);

            EnqueueUi(() => StatusMessage = accepted
                ? $"{request.SenderNickname}의 전송 요청을 수락했습니다."
                : $"{request.SenderNickname}의 전송 요청을 거부했습니다.");
            return accepted;
        }
        finally
        {
            _transferPromptLock.Release();
        }
    }

    private void HandleTransferProgressChanged(TransferProgress progress)
        => EnqueueUi(() =>
        {
            ActiveTransferProgress = progress;
            StatusMessage = progress.Status switch
            {
                TransferStatus.Completed => $"{progress.PeerNickname} 전송 완료",
                TransferStatus.Failed => $"{progress.PeerNickname} 전송 실패",
                TransferStatus.Cancelled => $"{progress.PeerNickname} 전송 취소",
                TransferStatus.Rejected => $"{progress.PeerNickname} 전송 거부",
                _ => $"{progress.PeerNickname} 전송 {progress.Progress:P0}",
            };
        });

    private void HandleTextReceived(string senderNickname, string senderDeviceId, string text)
        => EnqueueUi(() =>
        {
            var device = FindDevice(senderDeviceId, senderNickname);
            var session = GetOrCreateSession(device);
            var message = new ChatMessage
            {
                Type = ChatMessageType.Text,
                Direction = ChatDirection.Received,
                Text = text,
            };

            session.AddReceivedMessage(message);
            NoteMessage(device);
            StatusMessage = _clipboardService.SetText(text)
                ? $"{senderNickname}에게서 텍스트를 받았습니다."
                : "클립보드에 복사할 수 없습니다. 채팅에서 확인해 주세요.";
        });

    private void HandleFilesReceived(string senderNickname, string senderDeviceId, IReadOnlyList<string> filePaths)
        => EnqueueUi(() =>
        {
            var device = FindDevice(senderDeviceId, senderNickname);
            var session = GetOrCreateSession(device);

            foreach (var filePath in filePaths)
            {
                var message = new ChatMessage
                {
                    Type = ChatMessageType.File,
                    Direction = ChatDirection.Received,
                    FileName = Path.GetFileName(filePath),
                    FileSize = File.Exists(filePath) ? new FileInfo(filePath).Length : 0,
                    FilePath = filePath,
                };

                session.AddReceivedMessage(message);
            }

            StatusMessage = $"{senderNickname}에서 파일 {filePaths.Count}개를 받았습니다.";
            NativeTrayNotification.Show(
                Interlocked.CompareExchange(ref _mainWindowHandle, nint.Zero, nint.Zero),
                "SimplyShare",
                $"{senderNickname}에서 파일 {filePaths.Count}개를 받았습니다.");
        });

    private void HandlePeerConnected(DeviceInfo device)
        => _discoveryService.AddOrUpdateDevice(device);

    private void HandleChatEstablished(ChatConnection chatConnection)
        => EnqueueUi(() =>
        {
            var device = FindDevice(chatConnection.PeerDeviceId, chatConnection.PeerNickname);
            AttachPeer(device, chatConnection, isInitiator: false);
        });

    internal void AttachPeer(DeviceInfo device, ChatConnection chat, bool isInitiator)
    {
        if (!_devices.Any(d => d.DeviceId == device.DeviceId)) _devices.Add(device);
        if (isInitiator || SelectedDeviceId == null) SelectedDeviceId = device.DeviceId;
        GetOrCreateSession(device).AttachIncomingConnection(chat, isInitiator);
    }

    private void LoadDraftsFromSettings()
    {
        SettingsDraft.Nickname = Settings.Nickname;
        SettingsDraft.DownloadPath = Settings.DownloadPath;
        SettingsDraft.RunAtStartup = Settings.RunAtStartup;
        SettingsDraft.DiscoveryPort = Settings.DiscoveryPort;
        SettingsDraft.TransferPort = Settings.TransferPort;
        SettingsDraft.NetworkRangesText = string.Join(Environment.NewLine, Settings.NetworkRanges);

        SetupDraft.Nickname = Settings.Nickname;
        SetupDraft.DownloadPath = Settings.DownloadPath;
        SetupDraft.NetworkRangesText = string.Join(Environment.NewLine, Settings.NetworkRanges);
    }

    private void RefreshLocalIpAddress()
    {
        LocalIpAddress = _localAddress(Settings.NetworkRanges) ?? "네트워크 확인 필요";
    }

    private DeviceSession GetOrCreateSession(DeviceInfo device)
    {
        if (_sessions.TryGetValue(device.DeviceId, out var peer))
        {
            peer.UpdateDevice(device);
            return peer;
        }

        var id = device.DeviceId;
        peer = new DeviceSession(device, _transferService, _settingsService, _clipboardService,
            DuxelApp.RequestFrame, active => QueueRemoteUiInterferenceChange(id, active),
            UpdateRemoteCursorOverlayState, UpdateRemoteCursorOverlayPosition);
        peer.FileStatus += message => EnqueueUi(() => StatusMessage = message);
        peer.MessageReceived += () => EnqueueUi(() => NoteMessage(peer.TargetDevice));
        peer.ScreenChanged += () => EnqueueUi(() => UpdateScreen(peer));
        _sessions.Add(id, peer);
        return peer;
    }

    private void NoteMessage(DeviceInfo device)
    {
        if (ChatIsOpen(device.DeviceId)) return;
        _unread.Add(device.DeviceId);
        StatusMessage = $"{device.Nickname}님의 새 메시지가 있습니다.";
        if (_mainWindowHandle != 0) NativeTrayNotification.Show(_mainWindowHandle, "SimplyShare", StatusMessage);
    }

    private void UpdateScreen(DeviceSession peer)
    {
        var id = peer.TargetDevice.DeviceId;
        var state = peer.Screen?.State;
        if (state?.Requested == true)
        {
            if (_incomingRequests.Add(id))
            {
                StatusMessage = $"{peer.TargetDevice.Nickname}님이 화면 공유를 요청했습니다.";
                RestoreMainWindow();
                if (_mainWindowHandle != 0) NativeTrayNotification.Show(_mainWindowHandle, "SimplyShare", StatusMessage);
            }
        }
        else _incomingRequests.Remove(id);
        if (state?.Remote != null)
        {
            if (_viewWhenReady.Remove(id)) OpenViewer(peer);
        }
        else if (state?.Waiting != true) _viewWhenReady.Remove(id);
    }

    internal void RequestScreen(DeviceSession peer)
    {
        var id = peer.TargetDevice.DeviceId;
        if (peer.Screen == null) return;
        peer.Screen.ToggleRequest();
        if (peer.Screen.State.Waiting) _viewWhenReady.Add(id);
        else _viewWhenReady.Remove(id);
    }

    internal void OpenViewer(DeviceSession peer)
    {
        var id = peer.TargetDevice.DeviceId;
        if (_viewers.TryGetValue(id, out var current) && !current.IsClosed)
        {
            current.Restore();
            return;
        }
        var view = new ScreenPanel(peer);
        var viewer = DuxelWindowsApp.ShowModeless(session =>
        {
            view.Bind(session.RequestFrame, session.Exit);
            return new DuxelAppOptions
            {
                Design = SimplyShareTheme.Design,
                Window = new()
                {
                    Title = $"{peer.TargetDevice.Nickname} · 화면 보기", VSync = false,
                    Width = 1040, Height = 660, MinWidth = 450, MinHeight = 280,
                    Resizable = true, ShowMinimizeButton = true, ShowMaximizeButton = true,
                    CenterOnScreen = true, IconData = IconData, WindowCreated = view.Attach
                },
                Renderer = SimplyShareTheme.ViewerRenderer,
                Font = SimplyShareTheme.CompactFont,
                Frame = new() { EnableIdleFrameSkip = true, LineHeightScale = 1.2f },
                Screen = view
            };
        }, () =>
        {
            view.Dispose();
            EnqueueUi(() =>
            {
                if (_viewers.TryGetValue(id, out var closed) && closed.IsClosed) _viewers.Remove(id);
                if (_viewers.Count == 0) _ = ReleaseIdleBuffersAsync(_lifetime.Token);
            });
        });
        _viewers[id] = viewer;
    }

    private DeviceInfo FindDevice(string senderDeviceId, string senderNickname)
    {
        if (_devices.FirstOrDefault(device => device.DeviceId == senderDeviceId) is { } knownDevice)
        {
            return knownDevice;
        }

        var inferredDevice = new DeviceInfo
        {
            DeviceId = senderDeviceId,
            Nickname = senderNickname,
            IpAddress = "unknown",
            Port = Settings.AdvertisedPort,
            IsOnline = true,
        };

        _devices.Add(inferredDevice);
        return inferredDevice;
    }

    private static string ValidateDeviceName(string value)
    {
        string name = value.Trim();
        if (name.Length == 0) throw new InvalidOperationException("기기 이름을 입력해 주세요.");
        if (name.Length > 128 || name.Any(char.IsControl))
            throw new InvalidOperationException("기기 이름은 한 줄에 128자까지 입력할 수 있습니다.");
        return name;
    }

    private static string NormalizePath(string path)
        => string.IsNullOrWhiteSpace(path)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "SimplyShare")
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim()));

    private static SettingsDraft CloneSettingsDraft(SettingsDraft source)
        => new()
        {
            Nickname = source.Nickname,
            DownloadPath = source.DownloadPath,
            RunAtStartup = source.RunAtStartup,
            DiscoveryPort = source.DiscoveryPort,
            TransferPort = source.TransferPort,
            NetworkRangesText = source.NetworkRangesText,
        };

    internal string? TrySaveSettingsDialog(SettingsDraft dialogDraft)
    {
        try
        {
            SaveSettingsCoreAsync(dialogDraft, CancellationToken.None, reloadDraftsOnSuccess: true).GetAwaiter().GetResult();
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(SimplyShareController), $"설정 대화상자 저장 실패: {ex}");
            EnqueueUi(() =>
            {
                LastError = ex.Message;
                StatusMessage = $"설정 저장 실패: {ex.Message}";
            });

            return $"설정 저장 실패: {ex.Message}";
        }
    }

    private async Task SaveSettingsCoreAsync(SettingsDraft sourceDraft, CancellationToken cancellationToken, bool reloadDraftsOnSuccess)
    {
        string nickname = ValidateDeviceName(sourceDraft.Nickname);

        if (sourceDraft.DiscoveryPort is < 1 or > 65_535 || sourceDraft.TransferPort is < 1 or > 65_535)
        {
            throw new InvalidOperationException("포트는 1부터 65535 사이의 값이어야 합니다.");
        }

        if (sourceDraft.DiscoveryPort == sourceDraft.TransferPort)
            throw new InvalidOperationException("검색 포트와 QUIC 포트는 서로 다르게 입력해 주세요.");

        var networkRanges = sourceDraft.NetworkRangesText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (networkRanges.FirstOrDefault(static range => !NetworkRangeFilter.IsValidPattern(range)) is { } invalidRange)
        {
            throw new InvalidOperationException($"올바르지 않은 네트워크 대역입니다: {invalidRange}");
        }

        var downloadPath = NormalizePath(sourceDraft.DownloadPath);
        Directory.CreateDirectory(downloadPath);
        var previous = (Settings.Nickname, Settings.DownloadPath, Settings.RunAtStartup, Settings.DiscoveryPort,
            Settings.TransferPort, Settings.NetworkRanges);
        Settings.Nickname = nickname;
        Settings.DownloadPath = downloadPath;
        Settings.RunAtStartup = sourceDraft.RunAtStartup;
        Settings.DiscoveryPort = sourceDraft.DiscoveryPort;
        Settings.TransferPort = sourceDraft.TransferPort;
        Settings.NetworkRanges = [.. networkRanges];
        try { await _settingsService.SaveAsync(cancellationToken); }
        catch
        {
            (Settings.Nickname, Settings.DownloadPath, Settings.RunAtStartup, Settings.DiscoveryPort,
                Settings.TransferPort, Settings.NetworkRanges) = previous;
            throw;
        }

        EnqueueUi(() =>
        {
            if (reloadDraftsOnSuccess)
            {
                LoadDraftsFromSettings();
            }

            RefreshLocalIpAddress();
            LastError = null;
            StatusMessage = "설정 저장 완료. 포트 변경은 재시작 시 반영됩니다.";
        });
    }

    private void EnqueueUi(Action action)
    {
        _uiActions.Enqueue(action);
        DuxelApp.RequestFrame();
    }

    private static string? TryGetLocalIpv4(IReadOnlyList<string> networkRanges)
    {
        foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (iface.OperationalStatus is not OperationalStatus.Up)
            {
                continue;
            }

            if (iface.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            foreach (var addr in iface.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily is not AddressFamily.InterNetwork)
                {
                    continue;
                }

                var ip = addr.Address.ToString();
                if (NetworkRangeFilter.IsInRange(ip, networkRanges))
                {
                    return ip;
                }
            }
        }

        return null;
    }

    private async void OpenTextViewerWindow(string text, nint ownerWindowHandle)
    {
        try
        {
            await DuxelWindowsApp.ShowModalAsync(closeRequested => new DuxelAppOptions
            {
                Design = SimplyShareTheme.Design,
                Window = new DuxelWindowOptions
                {
                    Title = "텍스트 보기",
                    Width = 500,
                    Height = 400,
                    MinWidth = 500,
                    MinHeight = 400,
                    Resizable = true,
                    ShowMinimizeButton = false,
                    ShowMaximizeButton = false,
                    CenterOnScreen = ownerWindowHandle == nint.Zero,
                    CenterOnOwner = ownerWindowHandle != nint.Zero,
                    OwnerWindowHandle = ownerWindowHandle,
                    IconData = IconData,
                    WindowCreated = SimplyShareTheme.TitleBar,
                },
                Renderer = SimplyShareTheme.CompactRenderer,
                Font = SimplyShareTheme.CompactFont,
                Frame = new DuxelFrameOptions
                {
                    EnableIdleFrameSkip = true,
                    LineHeightScale = 1.2f,
                },
                Screen = new SimplyShareTextViewerScreen(text, closeRequested),
            }, ownerWindowHandle);
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(SimplyShareController), $"텍스트 보기 창 열기 실패: {ex}");
            EnqueueUi(() => StatusMessage = $"텍스트 보기 실패: {ex.Message}");
        }
    }
}
internal sealed class SettingsDraft
{
    public string Nickname = string.Empty;
    public string DownloadPath = string.Empty;
    public bool RunAtStartup;
    public int DiscoveryPort = NetworkDefaults.DiscoveryPort;
    public int TransferPort = NetworkDefaults.TransferPort;
    public string NetworkRangesText = string.Empty;
}

internal sealed class SetupDraft
{
    public string Nickname = string.Empty;
    public string DownloadPath = string.Empty;
    public string NetworkRangesText = string.Empty;
}
