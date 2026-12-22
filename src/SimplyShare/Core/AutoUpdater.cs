using System.Diagnostics;

namespace SimplyShare.Core;

/// <summary>서명된 배포본을 같은 볼륨에서 교체한다. 기존 앱의 복사본이 교체와 복원을 맡는다.</summary>
internal static class AutoUpdater
{
    internal const string Next = "next";
    private const string Previous = "previous";
    private const string Prefix = ".SimplyShare-update-";
    private const string Apply = "--apply-update";
    private const string Started = "--update-started";
    private const string Restored = "--update-restored";
    private const int MaxReplaceRetries = 20;
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(150);
    internal static bool StartingCandidate(string[] args) => args is [Started, _, _];
    internal static bool Restarting(string[] args) => args is [Started or Restored, _, _];
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);

    internal static string CreateStage(string install)
    {
        UpdateBundle.RejectLink(install);
        var job = Path.Combine(install, Prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(job, Next));
        return job;
    }

    private static DirectoryInfo ValidateJob(string job)
    {
        var directory = new DirectoryInfo(job);
        if (directory.Parent == null || !directory.Name.StartsWith(Prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(directory.Name.AsSpan(Prefix.Length), "N", out _))
            throw new InvalidDataException("업데이트 작업 경로가 올바르지 않습니다.");
        UpdateBundle.RejectLink(directory.FullName);
        UpdateBundle.RejectLink(directory.Parent.FullName);
        return directory;
    }

    // Never recursively remove a path provided by a peer or the command line.
    internal static void Discard(string job, bool finished = false)
    {
        try
        {
            var stage = ValidateJob(job).FullName;
            if (!finished && Directory.Exists(Path.Combine(stage, Previous))) return;
            foreach (string part in new[] { Next, Previous })
            {
                string path = Path.Combine(stage, part);
                if (!Directory.Exists(path)) continue;
                UpdateBundle.RejectLink(path);
                foreach (var name in UpdateBundle.Components) File.Delete(Path.Combine(path, name));
                Directory.Delete(path);
            }
            Directory.Delete(stage);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AppLogger.Log(nameof(AutoUpdater), $"임시 배포 파일 정리 실패: {e.Message}");
        }
    }

    internal static void Prepare(string job, string version)
    {
        var stage = ValidateJob(job);
        string install = stage.Parent!.FullName;
        var current = UpdateBundle.Verify(install);
        UpdateBundle.Verify(Path.Combine(job, Next)).RequireUpgrade(current.Version, version);
        string backup = Path.Combine(job, Previous);
        if (Directory.Exists(backup)) throw new IOException("이미 백업이 있습니다.");
        Directory.CreateDirectory(backup);
        foreach (string name in UpdateBundle.Components)
            File.Copy(Path.Combine(install, name), Path.Combine(backup, name));
        if (!UpdateBundle.Verify(backup).SignedData.AsSpan().SequenceEqual(current.SignedData))
            throw new InvalidDataException("백업을 확인할 수 없습니다.");
    }

    internal static void RestartPrepared(string job, string version)
    {
        if (!Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).Equals(ValidateJob(job).Parent!.FullName,
            StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("설치 폴더가 다릅니다.");
        var backup = UpdateBundle.Verify(Path.Combine(job, Previous));
        if (!backup.SignedData.AsSpan().SequenceEqual(UpdateBundle.Verify(AppContext.BaseDirectory).SignedData))
            throw new InvalidDataException("백업과 설치된 버전이 다릅니다.");
        UpdateBundle.Verify(Path.Combine(job, Next)).RequireUpgrade(backup.Version, version);
        using var worker = Start(Path.Combine(job, Previous), Apply, version);
    }

    private static Process Start(string folder, string mode, string value)
    {
        var start = new ProcessStartInfo(Path.Combine(folder, UpdateBundle.Executable))
        {
            UseShellExecute = false,
            WorkingDirectory = folder,
            WindowStyle = mode == Apply ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
            ArgumentList = { mode, Environment.ProcessId.ToString(), value }
        };
        return Process.Start(start) ?? throw new IOException("SimplyShare를 시작할 수 없습니다.");
    }

    private static async Task WaitForExitAsync(int id, CancellationToken token)
    {
        Process process;
        try { process = Process.GetProcessById(id); }
        catch (ArgumentException) { return; } // Already exited.
        using (process) await process.WaitForExitAsync(token).WaitAsync(StartupTimeout, token);
    }

    private static async Task ReplaceAsync(string from, string install, string name, CancellationToken token)
    {
        var path = Path.Combine(install, name);
        UpdateBundle.RejectLink(path);
        string incoming = Path.Combine(from, name);
        UpdateBundle.RejectLink(incoming);
        // Same-volume atomic rename. Keep both the backed-up file and the candidate intact.
        var temp = Path.Combine(from, $"{name}.part");
        File.Copy(incoming, temp);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try { File.Move(temp, path, overwrite: true); return; }
                // Windows can keep a just-exited process image mapped briefly, reporting access denied.
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < MaxReplaceRetries)
                {
                    await Task.Delay(RetryInterval, token);
                }
            }
        }
        finally { File.Delete(temp); }
    }

    internal static async Task<bool> InstallAsync(string job, string version,
        Func<string, CancellationToken, Task<bool>> startAndWait, CancellationToken token)
    {
        var stage = ValidateJob(job);
        string install = stage.Parent!.FullName;
        string next = Path.Combine(job, Next), backup = Path.Combine(job, Previous);
        var saved = UpdateBundle.Verify(backup);
        if (!UpdateBundle.Verify(install).SignedData.AsSpan().SequenceEqual(saved.SignedData))
            throw new InvalidDataException("백업 이후 설치된 파일이 변경됐습니다.");
        var replaced = new List<string>(UpdateBundle.Components.Length);
        try
        {
            var candidate = UpdateBundle.Verify(next);
            candidate.RequireUpgrade(saved.Version, version);
            foreach (string name in UpdateBundle.Components)
            {
                await ReplaceAsync(next, install, name, token);
                replaced.Add(name);
            }
            if (!UpdateBundle.Verify(install).SignedData.AsSpan().SequenceEqual(candidate.SignedData)
                || !await startAndWait(install, token))
                throw new IOException("새 버전이 정상적으로 시작되지 않았습니다.");
            return true;
        }
        catch (Exception error)
        {
            AppLogger.Log(nameof(AutoUpdater), $"이전 버전 복원 중: {error.Message}");
            // Cancellation never interrupts recovery. Restore the seal last, after all files match it.
            await RestorePreviousAsync(job, replaced);
            return false;
        }
    }

    internal static async Task RestorePreviousAsync(string job, IReadOnlyCollection<string> replaced)
    {
        var stage = ValidateJob(job);
        string install = stage.Parent!.FullName;
        string backup = Path.Combine(job, Previous);
        UpdateBundle.RejectLink(backup);
        var saved = UpdateBundle.Verify(backup);
        List<Exception> failures = [];
        foreach (string name in UpdateBundle.Components)
        {
            if (!replaced.Contains(name)) continue;
            if (name == UpdateBundle.Seal && failures.Count != 0) break;
            try { await ReplaceAsync(backup, install, name, CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                failures.Add(new IOException($"복원하지 못한 파일: {name}", ex));
            }
        }
        if (failures.Count > 0) throw new AggregateException($"복구용 백업: {backup}", failures);
        if (!UpdateBundle.Verify(install).SignedData.AsSpan().SequenceEqual(saved.SignedData))
            throw new InvalidDataException($"백업을 보존했습니다. 복구 경로: {backup}");
    }

    private static string ReadyEvent(string id) => @"Local\SimplyShare-Ready-" + id;

    private static async Task<bool> StartAndWaitAsync(string install, string id, CancellationToken token)
    {
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyEvent(id), out bool created);
        if (!created) throw new IOException("이미 업데이트하고 있습니다.");
        using var child = Start(install, Started, id);
        bool confirmed = false;
        try
        {
            var clock = Stopwatch.StartNew();
            while (!child.HasExited && clock.Elapsed < StartupTimeout)
            {
                if (ready.WaitOne(0)) { confirmed = true; return true; }
                await Task.Delay(75, token);
            }
            return false;
        }
        finally
        {
            if (!confirmed && !child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync().WaitAsync(StartupTimeout);
            }
        }
    }

    internal static async Task<bool> RunWorkerAsync(string[] args, CancellationToken token)
    {
        if (args is not [Apply, ..]) return false;
        try
        {
            var source = new DirectoryInfo(AppContext.BaseDirectory);
            if (args is not [Apply, var pid, var version] || !int.TryParse(pid, out int parentId)
                || source.Name != Previous || source.Parent == null) return true;
            var stage = ValidateJob(source.Parent.FullName);
            string id = stage.Name[Prefix.Length..];
            var backup = UpdateBundle.Verify(source.FullName);
            if (backup.Version.ToString() != AppVersion.CurrentString) return true;
            await WaitForExitAsync(parentId, token);
            var ok = await InstallAsync(stage.FullName, version, (path, ct) => StartAndWaitAsync(path, id, ct), token);
            if (!ok)
            {
                using var previous = Start(stage.Parent!.FullName, Restored, id);
            }
        }
        catch (Exception e)
        {
            AppLogger.Log(nameof(AutoUpdater), $"업데이트 중단, 백업 보존: {e}");
            Environment.ExitCode = 1;
        }
        return true;
    }

    // A process launch alone is not proof of success. Acknowledge after the main UI and QUIC server started.
    internal static bool ConfirmStartup(string[] args)
    {
        if (args is not [Started or Restored, var worker, var id] || !int.TryParse(worker, out int pid)
            || !Guid.TryParseExact(id, "N", out _)) return false;
        try
        {
            var job = Path.Combine(AppContext.BaseDirectory, Prefix + id);
            ValidateJob(job);
            if (args[0] == Started)
            {
                using var ready = EventWaitHandle.OpenExisting(ReadyEvent(id));
                ready.Set();
            }
            _ = FinishAsync(job, pid);
            return args[0] == Restored;
        }
        catch (Exception e) when (e is WaitHandleCannotBeOpenedException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AppLogger.Log(nameof(AutoUpdater), e.Message);
            return false;
        }
    }

    private static async Task FinishAsync(string job, int worker)
    {
        try
        {
            await WaitForExitAsync(worker, CancellationToken.None);
            var installed = UpdateBundle.Verify(AppContext.BaseDirectory);
            var backup = UpdateBundle.Verify(Path.Combine(job, Previous));
            var candidate = UpdateBundle.Verify(Path.Combine(job, Next));
            if (installed.SignedData.AsSpan().SequenceEqual(backup.SignedData)
                || installed.SignedData.AsSpan().SequenceEqual(candidate.SignedData)) Discard(job, finished: true);
        }
        catch (Exception e) { AppLogger.Log(nameof(AutoUpdater), $"업데이트 백업 보존: {e.Message}"); }
    }
}
