using System.Diagnostics.CodeAnalysis;
using IdlingLightManager.Models;
using IdlingLightManager.Services;
using IdlingLightManager.UI;
using IdlingLightManager.UI.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace IdlingLightManager;

/// <summary>
/// Application entry point.
/// </summary>
[SuppressMessage("Microsoft.Maintainability", "CA1506:AvoidExcessiveClassCoupling", Justification = "Entry point necessarily couples many types.")]
internal static partial class Program
{
    /// <summary>
    /// Application entry point. Integrates the Generic Host with the WinForms message loop.
    /// </summary>
    [STAThread]
    private static void Main()
    {
        // The content root, the relative Serilog path and appsettings.local.json all resolve against the working directory, which a shortcut or startup launch can set elsewhere.
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);

        ApplicationConfiguration.Initialize();

        // Held as a singleton; the target ListView is attached later (see MainForm).
        ListViewSink listViewSink = new();

        IHost host = Host.CreateDefaultBuilder()
            .ConfigureAppConfiguration((_, config) =>
            {
                // Local overlay (git-ignored) that overrides the placeholders in appsettings.json.
                config.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: false);
            })
            .UseSerilog((ctx, cfg) =>
                cfg.ReadFrom.Configuration(ctx.Configuration)
                   .Enrich.FromLogContext()
                   .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                   .WriteTo.Sink(listViewSink))
            .ConfigureServices((ctx, services) =>
            {
                services.AddOptions<IdleDetectionOptions>()
                    .Bind(ctx.Configuration.GetSection("IdleDetection"))
                    .Validate(
                        o => o.RetryIntervalSeconds >= 1 && o.CooldownSeconds >= 0 && Enum.IsDefined(o.PeriodicResendMode),
                        "IdleDetection の設定が不正です: RetryIntervalSeconds は 1 以上、CooldownSeconds は 0 以上、PeriodicResendMode は定義済みの名前にしてください。")
                    .ValidateOnStart();
                services.AddOptions<LightControlOptions>()
                    .Bind(ctx.Configuration.GetSection("LightControl"))
                    .Validate(
                        o => !string.IsNullOrEmpty(o.DeviceId) && !string.IsNullOrEmpty(o.ApiToken),
                        "LightControl の設定が不完全です: DeviceId と ApiToken の設定が必要です。")
                    .ValidateOnStart();

                services.AddLightControlClients();

                services.AddSingleton<InputSourceTracker>();
                services.AddHostedService(sp => sp.GetRequiredService<InputSourceTracker>());

                services.AddSingleton<IdleDetectionService>();
                services.AddHostedService(sp => sp.GetRequiredService<IdleDetectionService>());

                services.AddSingleton(listViewSink);
                services.AddSingleton<MainForm>();
                services.AddSingleton<TrayApplicationContext>();
            })
            .Build();

        ILoggerFactory loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
        ILogger appLogger = loggerFactory.CreateLogger("Program");
        Application.ThreadException += (_, e) =>
            LogThreadException(appLogger, e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogDomainException(appLogger, e.ExceptionObject as Exception);

        // Two instances would control the same light and install the input hooks twice; the handle lives until Main returns
        using Mutex? instanceMutex = TryAcquireInstanceMutex();
        if (instanceMutex is null)
        {
            LogAlreadyRunning(appLogger);
            host.Dispose();
            return;
        }

        // Resolved before RunAsync: the host may already be disposed by the time the message loop ends.
        IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        Task hostTask = host.RunAsync();

        TrayApplicationContext tray = host.Services.GetRequiredService<TrayApplicationContext>();
        Application.Run(tray);

        // RunAsync is the single host shutdown path.
        lifetime.StopApplication();
        hostTask.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Takes the per-session instance mutex without waiting on it.
    /// </summary>
    /// <returns>The mutex to hold until exit, or <see langword="null"/> when another instance already runs in this session.</returns>
    private static Mutex? TryAcquireInstanceMutex()
    {
        try
        {
            var mutex = new Mutex(false, @"Local\IdlingLightManager", out var createdNew);
            if (createdNew)
                return mutex;

            mutex.Dispose();
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // The first instance runs at another integrity level and its mutex denies access, which still means an instance exists
            return null;
        }
    }

    /// <summary>
    /// Logs that another instance already runs in this session, so this one exits.
    /// </summary>
    /// <param name="logger">The logger.</param>
    [LoggerMessage(Level = LogLevel.Warning, Message = "別のインスタンスが既に起動しているため、終了します。")]
    private static partial void LogAlreadyRunning(ILogger logger);

    /// <summary>
    /// Logs an unhandled thread exception at critical level.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="exception">The exception that occurred.</param>
    [LoggerMessage(Level = LogLevel.Critical, Message = "未処理のスレッド例外が発生しました。")]
    private static partial void LogThreadException(ILogger logger, Exception exception);

    /// <summary>
    /// Logs an unhandled domain exception at critical level.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="exception">The exception that occurred; may be <see langword="null"/>.</param>
    [LoggerMessage(Level = LogLevel.Critical, Message = "未処理のドメイン例外が発生しました。")]
    private static partial void LogDomainException(ILogger logger, Exception? exception);
}
