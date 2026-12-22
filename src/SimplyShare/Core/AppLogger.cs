using System.IO;

namespace SimplyShare.Core;

/// <summary>
/// 오류를 파일에 기록합니다. 일반 동작은 디버그 빌드에서만 기록합니다.
/// %LOCALAPPDATA%/SimplyShare/logs/ 에 기록
/// </summary>
public static class AppLogger
{
    private static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SimplyShare", "logs");

    private static readonly string LogFile = Path.Combine(
        LogDir, $"log_{DateTime.Now:yyyyMMdd_HHmmss}.txt");

    private static readonly object Lock = new();

    /// <summary>디버그 빌드에서만 일반 진단을 출력합니다.</summary>
    [System.Diagnostics.Conditional("DEBUG")]
    internal static void Trace(string tag, string message) => Log(tag, message);

    /// <summary>오류를 기록합니다. 로그 경로 오류가 실행을 중단시키지 않게 합니다.</summary>
    public static void Log(string tag, string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{tag}] {message}";

        lock (Lock)
        {
            try
            {
                System.Diagnostics.Debug.WriteLine(line);
                Directory.CreateDirectory(LogDir);
                File.AppendAllText(LogFile, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
        }
    }
}
