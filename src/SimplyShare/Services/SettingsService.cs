using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using SimplyShare.Core;
using SimplyShare.Models;

namespace SimplyShare.Services;

/// <summary>
/// JSON 파일 기반 설정 관리 서비스
/// </summary>
public sealed class SettingsService : ISettingsService
{
    private const string StartupRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "SimplyShare";
    private readonly string _directory, _path;
    private readonly Action<bool> _applyStartup;

    /// <summary>현재 Windows 사용자의 앱 설정을 관리합니다.</summary>
    public SettingsService() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "SimplyShare"), ApplyStartupRegistration) { }

    internal SettingsService(string directory, Action<bool> applyStartup)
    {
        _directory = directory;
        _path = Path.Combine(directory, "settings.json");
        _applyStartup = applyStartup;
    }

    private readonly SemaphoreSlim _saving = new(1, 1);
    public AppSettings Settings { get; private set; } = new();

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path))
            return;

        await using var stream = File.OpenRead(_path);
        var loaded = await JsonSerializer.DeserializeAsync(
            stream,
            AppJsonContext.Default.AppSettings,
            cancellationToken);

        if (loaded is not null)
            Settings = loaded;
    }

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        await _saving.WaitAsync(cancellationToken);
        try { await SaveCoreAsync(cancellationToken); }
        finally { _saving.Release(); }
    }

    private async Task SaveCoreAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_directory);
        var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    Settings,
                    AppJsonContext.Default.AppSettings,
                    cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            _applyStartup(Settings.RunAtStartup);
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static void ApplyStartupRegistration(bool enabled)
    {
        using var startupKey = Registry.CurrentUser.CreateSubKey(StartupRegistryPath, writable: true)
            ?? throw new InvalidOperationException("Windows 시작프로그램 레지스트리를 열 수 없습니다.");

        if (!enabled)
        {
            startupKey.DeleteValue(StartupValueName, throwOnMissingValue: false);
            return;
        }

        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new InvalidOperationException("현재 실행 파일 경로를 확인할 수 없습니다.");
        }

        startupKey.SetValue(StartupValueName, $"\"{executablePath}\"", RegistryValueKind.String);
    }
}
