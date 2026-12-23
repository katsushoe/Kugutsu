using Microsoft.Extensions.Logging;

using Kugutsu.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Kugutsu.App;

internal static class Program
{
    private static int _failureReported;
    private static int _startupCompleted;

    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--ensure-mcp-credential")
        {
            try { CredentialLoader.EnsureCreated(); return 0; }
            catch (Exception) { return 1; }
        }
        if (args.Length == 1 && args[0] == "--detect-launch-targets")
        {
            try
            {
                var paths = InstallationPaths.FromExecutableDirectory(AppContext.BaseDirectory);
                LaunchTargetDetector.WriteConfiguration(paths);
                return 0;
            }
            catch (Exception) { return 1; }
        }
        if (args.Length == 1 && args[0] == "--install-webdrivers")
        {
            try
            {
                var paths = InstallationPaths.FromExecutableDirectory(AppContext.BaseDirectory);
                return await WebDriverInstaller.RunAsync(paths);
            }
            catch (Exception) { return 1; }
        }
        if (args.Length == 1 && args[0] == "--cleanup-setup-artifacts")
        {
            try
            {
                var paths = InstallationPaths.FromExecutableDirectory(AppContext.BaseDirectory);
                return SetupArtifactCleaner.Run(paths);
            }
            catch (Exception) { return 1; }
        }
        if (args.Length == 2 && args[0] == "--register-startup-task") { return StartupTask.Register(args[1]); }
        if (args.Length == 1 && args[0] == "--unregister-startup-task") { return StartupTask.Unregister(); }
        if (args.Length == 1 && args[0] == "--shutdown")
        {
            try { return ShutdownRequest.Run(); }
            catch (Exception) { return 1; }
        }
        if (args.Length != 0) { return 2; }
        using var logProvider = new StructuredLogProvider(LogComponent.App,
            static line => System.Diagnostics.Trace.WriteLine(line), static () => Environment.Exit(1));
        using var loggerFactory = LoggerFactory.Create(builder =>
            builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logProvider));
        var logger = loggerFactory.CreateLogger("Kugutsu.Startup");

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            ReportFailure(logger, args.ExceptionObject as Exception
                ?? new InvalidOperationException("Unhandled non-exception failure."));
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
            ReportFailure(logger, args.Exception);
        };
        try
        {
            var paths = InstallationPaths.FromExecutableDirectory(AppContext.BaseDirectory);
            logProvider.OpenFile(paths);
            var settings = SettingsLoader.Load(paths);
            logProvider.ApplySettings(settings);
            logger.WriteEvent(LogLevel.Information, LogEvent.Startup, LogOutcome.Started);
            using var instanceLease = MeasureStartupStage(logger, LogFailureStage.StartupInstanceLease,
                SingleInstanceLease.TryAcquire);
            if (instanceLease is null)
            {
                logger.WriteEvent(LogLevel.Error, LogEvent.StartupFailure, LogOutcome.Failed,
                    error: LogError.InstanceAlreadyRunning);
                logger.WriteEvent(LogLevel.Error, LogEvent.Shutdown, LogOutcome.Failed);
                return 1;
            }
            // --shutdownからの終了要求を、ホスト停止と同じ通常終了経路へ渡す。
            using var shutdownListener = ShutdownRequest.CreateListener();
            using var shutdownRequested = new CancellationTokenSource();
            var shutdownWait = ThreadPool.RegisterWaitForSingleObject(shutdownListener,
                static (state, _) => ((CancellationTokenSource)state!).Cancel(), shutdownRequested, Timeout.Infinite, true);
            try
            {
                using var credential = MeasureStartupStage(logger, LogFailureStage.StartupCredential,
                    CredentialLoader.Load);
                await using (var host = MeasureStartupStage(logger, LogFailureStage.StartupHostCreate,
                    () => HttpHost.Create(settings, paths, logProvider, credential)))
                {
                    await MeasureStartupStageAsync(logger, LogFailureStage.StartupHostStart,
                        () => HttpHost.StartAsync(host));
                    logger.WriteEvent(LogLevel.Information, LogEvent.Startup, LogOutcome.Succeeded);
                    Volatile.Write(ref _startupCompleted, 1);
                    using var stopping = CancellationTokenSource.CreateLinkedTokenSource(
                        host.Lifetime.ApplicationStopping, shutdownRequested.Token);
                    await RunTrayMessageLoopAsync(logger, host.Services.GetRequiredService<OperationRequestQueue>(),
                        stopping.Token);
                    await HttpHost.StopAsync(host);
                }
            }
            finally { shutdownWait.Unregister(null); }
            logger.WriteEvent(LogLevel.Information, LogEvent.Shutdown, LogOutcome.Succeeded);
            return 0;
        }
        catch (HttpHostShutdownException exception)
        {
            logger.WriteEvent(LogLevel.Error, LogEvent.Shutdown, LogOutcome.Failed, error: exception.Reason);
            return 1;
        }
        catch (HttpHostException exception)
        {
            logger.WriteEvent(LogLevel.Error, LogEvent.StartupFailure, LogOutcome.Failed, error: exception.Reason);
            logger.WriteEvent(LogLevel.Error, LogEvent.Shutdown, LogOutcome.Failed);
            return 1;
        }
        catch (CredentialException exception)
        {
            logger.WriteEvent(LogLevel.Error, LogEvent.StartupFailure, LogOutcome.Failed, error: exception.Reason);
            logger.WriteEvent(LogLevel.Error, LogEvent.Shutdown, LogOutcome.Failed);
            return 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or FormatException or InvalidDataException or InvalidOperationException)
        {
            logger.WriteEvent(LogLevel.Error, LogEvent.StartupFailure, LogOutcome.Failed,
                error: AuditLog.Classify(exception));
            logger.WriteEvent(LogLevel.Error, LogEvent.Shutdown, LogOutcome.Failed);
            return 1;
        }
        catch (Exception exception)
        {
            ReportFailure(logger, exception);
            return 1;
        }
    }

    private static Task RunTrayMessageLoopAsync(ILogger logger, OperationRequestQueue queue,
        CancellationToken hostStopping)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            try
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (_, args) => ReportFailure(logger, args.Exception);
                ApplicationConfiguration.Initialize();
                using (var tray = new TrayApplicationContext(queue, hostStopping))
                { Application.Run(tray); }
                completion.TrySetResult();
            }
            catch (Exception exception) { completion.TrySetException(exception); }
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        return completion.Task;
    }

    /// <summary>
    /// 起動の1段階の所要時間と成否を記録する。起動失敗の原因段階をログから特定するため、失敗時も記録してから例外を戻す。
    /// </summary>
    private static T MeasureStartupStage<T>(ILogger logger, LogFailureStage stage, Func<T> action)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        T result;
        try { result = action(); }
        catch (Exception)
        {
            logger.WriteStartupStage(stage, LogOutcome.Failed,
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        logger.WriteStartupStage(stage, LogOutcome.Succeeded,
            (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return result;
    }

    /// <summary>非同期の起動段階について、所要時間と成否を同じ形式で記録する。</summary>
    private static async Task MeasureStartupStageAsync(ILogger logger, LogFailureStage stage, Func<Task> action)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { await action(); }
        catch (Exception)
        {
            logger.WriteStartupStage(stage, LogOutcome.Failed,
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        logger.WriteStartupStage(stage, LogOutcome.Succeeded,
            (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    private static void ReportFailure(ILogger logger, Exception exception)
    {
        if (Interlocked.Exchange(ref _failureReported, 1) != 0)
        {
            Environment.Exit(1);
            return;
        }

        logger.WriteEvent(LogLevel.Critical, LogEvent.UnhandledFailure, LogOutcome.Failed,
            error: LogError.UnexpectedFailure);
        logger.WriteEvent(LogLevel.Critical, LogEvent.Shutdown, LogOutcome.Failed);
        // 起動完了後の失敗では、MessageBoxの表示中もプロセスと単一起動の占有が残り、
        // 次の起動や--shutdownの待機が利用者の操作まで止まるため、表示せずに終了する。
        if (Volatile.Read(ref _startupCompleted) != 0)
        {
            Environment.Exit(1);
            return;
        }
        MessageBox.Show(
            "Kugutsuの初期化に失敗しました。アプリケーションを終了します。",
            "Kugutsu",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
        Environment.Exit(1);
    }
}
