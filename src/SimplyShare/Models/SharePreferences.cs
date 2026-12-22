namespace SimplyShare.Models;

/// <summary>
/// 1:1 공유 기능 동의 상태
/// </summary>
public sealed record SharePreferences
{
    /// <summary>입력 공유 허용 여부</summary>
    public bool InputSharingEnabled { get; init; }

    /// <summary>화면을 공유하지 않을 때 양쪽 모니터의 경계 좌표를 맞출 수 있습니다.</summary>
    public bool BoundaryPositionSupported { get; init; }

    /// <summary>클립보드 공유 허용 여부</summary>
    public bool ClipboardSharingEnabled { get; init; }
}
