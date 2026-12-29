using System.ComponentModel;
using System.Diagnostics;
using Kugutsu.Contracts;
using Kugutsu.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kugutsu.App;

/// <summary>
/// 新しいFirefoxプロファイルへ入れる起動用キャッシュのひな型を管理する。
/// Firefoxは初回起動でこのキャッシュを低い優先度で書き、その間メインスレッドが止まる（ADR 0004）。
/// </summary>
internal sealed class FirefoxProfileSeed(KugutsuOptions settings, InstallationPaths paths,
    IHostApplicationLifetime lifetime, ILogger<FirefoxProfileSeed> logger)
{
    private const string CompatibilityFile = "compatibility.ini";
    private const string CacheDirectory = "startupCache";
    private const string CachePattern = "startupCache.*.little";
    private const long CacheLimit = 64 * 1024 * 1024;
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan LaunchWait = TimeSpan.FromSeconds(12);
    private readonly SemaphoreSlim _files = new(1, 1);
    private readonly object _gate = new();
    private string? _attempted;
    private Task _build = Task.CompletedTask;

    private string Parent => Path.Combine(paths.DataDirectory, "firefox-seed");
    private string Current => Path.Combine(Parent, "current");

    /// <summary>設定済みのFirefoxに合うひな型がなければ、同じ版につき1回だけ裏で作成を始める。</summary>
    internal Task EnsureAsync()
    {
        if (!settings.BrowserLaunchTargets.TryGetValue("firefox", out var id)
            || settings.AllowedLaunchTargets.FirstOrDefault(item => item.Id == id) is not { Arguments.Length: 0 } target)
        { return Task.CompletedTask; }
        var directory = Path.GetDirectoryName(target.ExecutablePath)!;
        lock (_gate)
        {
            if (!_build.IsCompleted) { return _build; }
            if (ReadBuild(directory) is not { } build || build == _attempted || IsCurrent(directory, build)) { return Task.CompletedTask; }
            _attempted = build;
            _build = Task.Run(() => BuildAsync(id, directory, build, lifetime.ApplicationStopping));
            return _build;
        }
    }

    /// <summary>作成中なら短時間だけ待ち、版の合うひな型を新しいプロファイルへ写す。使えない場合は何もしない。</summary>
    internal async ValueTask ApplyAsync(string profile, string firefoxPath, CancellationToken token)
    {
        try { await EnsureAsync().WaitAsync(LaunchWait, token); }
        catch (TimeoutException) { logger.LogDebug("[FirefoxSeed] Build still running."); return; }
        var directory = Path.GetDirectoryName(firefoxPath)!;
        await _files.WaitAsync(token);
        try
        {
            if (ReadBuild(directory) is { } build && IsCurrent(directory, build)) { CopySeed(Current, profile); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WindowReferenceException)
        {
            // 片方だけ残っても、Firefoxは版の合わないキャッシュを作り直すため起動は続けられる。
            logger.LogWarning("[FirefoxSeed] Copy failed.");
        }
        finally { _files.Release(); }
    }

    private async Task BuildAsync(string id, string directory, string build, CancellationToken stopping)
    {
        var work = Path.Combine(Parent, "work-" + Guid.NewGuid().ToString("N"));
        try
        {
            BrowserLaunchOperation.EnsureNormalDirectory(paths.DataDirectory);
            Directory.CreateDirectory(Parent);
            BrowserLaunchOperation.EnsureNormalDirectory(Parent);
            // 前回の異常終了で残った作業フォルダーを片付ける。
            foreach (var old in Directory.GetDirectories(Parent, "work-*")) { DeleteWork(old); }
            var profile = Directory.CreateDirectory(Path.Combine(work, "profile")).FullName;
            // 実行ファイルの固定は作成ごとに独立させ、browser.launch側の照合状態へ影響させない。
            using (var lease = await new LaunchTargetRegistry(settings).ResolveAsync(id, stopping))
            { await RunAsync(lease.Target.ExecutablePath, profile, Path.Combine(work, "seed.png"), stopping); }
            if (!Matches(profile, directory, build)) { throw new IOException("The Firefox seed is incomplete."); }
            var ready = Directory.CreateDirectory(Path.Combine(work, "ready")).FullName;
            CopySeed(profile, ready);
            await _files.WaitAsync(stopping);
            try
            {
                if (Directory.Exists(Current))
                {
                    BrowserLaunchOperation.EnsureNormalDirectory(Current);
                    Directory.Delete(Current, true);
                }
                Directory.Move(ready, Current);
            }
            finally { _files.Release(); }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { logger.LogDebug("[FirefoxSeed] Build cancelled."); }
        catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException
            or Win32Exception or InvalidOperationException or WindowReferenceException)
        { logger.LogWarning("[FirefoxSeed] Build failed: {Type}", error.GetType().Name); }
        finally { DeleteWork(work); }
    }

    /// <summary>画面なしの撮影機能で専用プロファイルを初期化する。Firefoxは撮影後に自分で終了する。</summary>
    private async Task RunAsync(string executable, string profile, string image, CancellationToken stopping)
    {
        using var process = new Process { StartInfo = new(executable)
        {
            UseShellExecute = false, ErrorDialog = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        } };
        foreach (var argument in new[] { "--headless", "--no-remote", "--profile", profile, "--screenshot", image, "about:blank" })
        { process.StartInfo.ArgumentList.Add(argument); }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(BuildTimeout);
        if (!process.Start()) { throw new IOException("Firefox did not start."); }
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) { throw new IOException("Firefox seed run failed."); }
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(true); // ひな型を作るためだけに起動した専用プロセスとその子。
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                }
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or TimeoutException or AggregateException)
            { logger.LogWarning("[FirefoxSeed] Process cleanup failed."); }
        }
    }

    private bool IsCurrent(string directory, string build)
    {
        try { return Matches(Current, directory, build); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool Matches(string profile, string directory, string build)
    {
        var file = Path.Combine(profile, CompatibilityFile);
        return File.Exists(file) && FindCache(profile) is not null
            && ReadValue(file, "LastVersion")?.StartsWith(build + "/", StringComparison.Ordinal) == true
            && string.Equals(ReadValue(file, "LastPlatformDir"), directory, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindCache(string profile)
    {
        var directory = Path.Combine(profile, CacheDirectory);
        var files = Directory.Exists(directory) ? Directory.GetFiles(directory, CachePattern) : [];
        return files.Length == 1 && new FileInfo(files[0]).Length is > 0 and <= CacheLimit ? files[0] : null;
    }

    private static void CopySeed(string source, string destination)
    {
        BrowserLaunchOperation.EnsureNormalDirectory(source);
        var cache = FindCache(source) ?? throw new IOException("The Firefox seed cache is missing.");
        var target = Directory.CreateDirectory(Path.Combine(destination, CacheDirectory)).FullName;
        File.Copy(cache, Path.Combine(target, Path.GetFileName(cache)));
        File.Copy(Path.Combine(source, CompatibilityFile), Path.Combine(destination, CompatibilityFile));
    }

    /// <summary>Firefoxがcompatibility.iniのLastVersionへ書く形（版_ビルドID）で返す。</summary>
    private static string? ReadBuild(string directory)
    {
        var file = Path.Combine(directory, "application.ini");
        try
        {
            return File.Exists(file) && ReadValue(file, "Version") is { Length: > 0 } version
                && ReadValue(file, "BuildID") is { Length: > 0 } build ? version + "_" + build : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? ReadValue(string file, string key) => File.ReadLines(file).Take(200)
        .FirstOrDefault(line => line.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..].Trim();

    private void DeleteWork(string path)
    {
        try
        {
            if (!Directory.Exists(path)) { return; }
            BrowserLaunchOperation.EnsureNormalDirectory(path);
            Directory.Delete(path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WindowReferenceException)
        { logger.LogDebug("[FirefoxSeed] Work directory remains."); }
    }
}

/// <summary>本体の起動時にひな型の作成を始め、最初のbrowser.launchまでに間に合わせる。</summary>
internal sealed class FirefoxProfileSeedService(FirefoxProfileSeed seed) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => seed.EnsureAsync();
}
