namespace SimplyShare.Models;

/// <summary>
/// 원격 입력 공유 이벤트 (ChatConnection 전용)
/// </summary>
public sealed record InputEvent
{
    /// <summary>이벤트 종류</summary>
    public required InputEventKind Kind { get; init; }

    internal bool IsViewerInput => Kind is >= InputEventKind.ScreenMove and <= InputEventKind.ScreenLeave;

    // A local desktop coordinate resolved by the receiver. Never read from the wire.
    internal System.Drawing.Point? DesktopPosition { get; init; }

    /// <summary>인자 1 (종류별 의미 다름)</summary>
    public int Arg1 { get; init; }

    /// <summary>인자 2 (종류별 의미 다름)</summary>
    public int Arg2 { get; init; }

    /// <summary>인자 3 (종류별 의미 다름)</summary>
    public int Arg3 { get; init; }
}

/// <summary>
/// 입력 이벤트 종류
/// </summary>
public enum InputEventKind
{
    MouseMove,
    MouseDown,
    MouseUp,
    MouseWheel,
    KeyDown,
    KeyUp,
    /// <summary>주 모니터의 정규화 좌표(0~65535)로 커서를 이동합니다.</summary>
    ScreenMove,
    /// <summary>공유 화면에서 마우스 버튼을 누릅니다. Arg3은 버튼 번호입니다.</summary>
    ScreenDown,
    /// <summary>공유 화면에서 마우스 버튼을 놓습니다.</summary>
    ScreenUp,
    /// <summary>공유 화면에서 휠을 돌립니다. Arg3은 이동량입니다.</summary>
    ScreenWheel,
    /// <summary>영상에 포커스가 있는 동안 누른 키입니다.</summary>
    ScreenKeyDown,
    /// <summary>영상에 포커스가 있는 동안 놓은 키입니다.</summary>
    ScreenKeyUp,
    /// <summary>이 연결이 누른 모든 키와 버튼을 놓습니다.</summary>
    ScreenLeave,
    /// <summary>모니터 경계를 넘은 위치입니다. Arg1은 해당 변을 따라 잰 비율(0~65535)입니다.</summary>
    BoundaryEnter
}
