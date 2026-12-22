namespace SimplyShare.Services;

/// <summary>
/// 클립보드 감시 서비스
/// </summary>
public interface IClipboardService
{
    /// <summary>한 번에 공유하는 텍스트의 최대 UTF-16 코드 단위 수입니다.</summary>
    const int MaxTextLength = 1_048_576;

    /// <summary>클립보드 텍스트 변경 이벤트</summary>
    event Action<string>? ClipboardTextChanged;

    /// <summary>현재 클립보드 텍스트</summary>
    string? CurrentText { get; }

    /// <summary>현재 클립보드에서 텍스트를 읽을 수 있는지 확인합니다.</summary>
    bool HasText { get; }

    /// <summary>메인 창에서 Windows 클립보드 변경 알림을 받습니다.</summary>
    bool Start(nint window);

    /// <summary>Windows가 알린 외부 변경을 구독자에게 전달합니다.</summary>
    void NotifyChange();

    /// <summary>감시 중지</summary>
    void Stop();

    /// <summary>텍스트를 클립보드에 복사</summary>
    bool SetText(string text);
}
