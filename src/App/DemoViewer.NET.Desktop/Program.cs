#region

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CS2DemoKit.Analysis.Diagnostics;
using DemoViewer.NET.Configuration;
using DemoViewer.NET.Diagnostics;
using DemoViewer.NET.Extensions;
using DemoViewer.NET.Extensions.Loading;
using DemoViewer.NET.Extensions.StratBook;
using DemoViewer.NET.LiveSync;
using DemoViewer.NET.Services;
using DemoViewer.NET.Services.Startup;
using DemoViewer.NET.ViewModels.Diagnostics;
using DemoViewer.NET.ViewModels.Shell;
using Microsoft.Extensions.Options;
using Velopack;

#endregion

namespace DemoViewer.NET.Desktop;

internal static class Program
{
    // Set by Restart, started by Main once the lifetime has returned: the old process saves, tears down
    // and flushes first, so the new one does not race it on settings.json or a patched CS2 install.
    private static ProcessStartInfo? s_pendingRestart;
    private static int s_profileExitCode = PlaybackProfileRun.ExitFailed;

    // Avalonia configuration, don't remove; also used by visual designer.
    /// <summary>Build avalonia app.</summary>
    [UsedImplicitly]
    public static AppBuilder BuildAvaloniaApp()
    {
        // The XAML previewer calls this without Main, so it declares the same packs; a no-op after Main.
        // Behind a factory: after Main a staged copy may be the configured one, and the shipped type must
        // then stay untouched.
        FeaturePacks.ConfigureIfUnset(static () => [new StratBookPack()]);
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
    }

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    /// <summary>Main.</summary>
    [STAThread]
    public static void Main(string[] args)
    {
        // Velopack install/update/uninstall hook handling (docs/distribution). MUST be the very
        // first thing Main does: on a hook invocation (--veloapp-install, etc.) it runs the hook and
        // exits the process before any Avalonia/CSVG/SynchronizationContext init would run. On a
        // normal launch it returns immediately. Unpackaged/dev runs (no Velopack metadata) are a
        // no-op, so this is safe under `dotnet run` and the headless UI-capture host too.
        // The after-update hook carries the pre-v2 graph-breakpoint file forward. Those records
        // identify a node by NAME, which rewrites exactly to the new game-scope key form, so the user
        // keeps the breakpoints and the conditions they authored on them.
        //
        // Velopack's install/update hooks are WINDOWS-ONLY (CA1416), so this is the ideal path, not the
        // only one: GraphBreakpointStore's constructor makes the same call on every platform. Nothing
        // reads the old file either way, the store having moved to GraphBreakpoints.v2.json, so this is
        // housekeeping and a hook that never fires costs nothing.
        VelopackApp builder = VelopackApp.Build();
        if (OperatingSystem.IsWindows())
        {
            builder = builder.OnAfterUpdateFastCallback(static _ => GraphBreakpointStore.MigrateLegacyFile());
        }

        builder.Run();

        // --profile-playback: an unattended 2D playback measurement for scripts and agents (see
        // PlaybackProfileRun). It runs in its own config folder unless DEMOVIEWER_CONFIG_DIR names one, so it
        // neither hands off to nor writes over a copy the user has open. Decided before the instance claim,
        // because the folder decides which instance is claimed.
        PlaybackProfileOptions? profile = PlaybackProfileOptions.Parse(args, out string? profileError);
        if (profileError is not null)
        {
            Console.Error.WriteLine("profile-playback: " + profileError);
            Console.Error.WriteLine(PlaybackProfileOptions.Usage);
            Environment.ExitCode = PlaybackProfileRun.ExitUsage;
            return;
        }

        (string Root, bool Created)? profileConfig = profile is null ? null : PlaybackProfileRun.PrepareConfigRoot();
        if (profile is { OutDir: null } && profileConfig is { Created: true })
        {
            // The throwaway folder, logs and all, is deleted on exit: the reports must land somewhere else.
            profile = profile with { OutDir = Environment.CurrentDirectory };
        }

        // One instance per config root: the stores under it load once and write their whole state back, so a
        // second process would write its stale copy over the first's changes. A second launch hands its demo
        // (or just the request to come forward) to the running window and exits before it writes anything,
        // the launch-state file included. A relaunch waits for the old process to let go: see SingleInstance.
        SingleInstanceClaim claim = SingleInstance.Claim(AppPaths.ConfigRoot,
            profile is null ? SingleInstance.DemoArgument(args) : null);
        if (claim.HandedOff)
        {
            if (profile is not null)
            {
                Console.Error.WriteLine(
                    $"profile-playback: DemoViewer.NET is already running for {AppPaths.ConfigRoot}. Close it, or unset DEMOVIEWER_CONFIG_DIR to run in a throwaway folder.");
                Environment.ExitCode = PlaybackProfileRun.ExitBusy;
            }

            return;
        }

        if (claim.Blocked)
        {
            // Held by a process that is alive but does not answer; starting beside it would clobber its stores.
            Console.Error.WriteLine(
                $"DemoViewer.NET is already running for {AppPaths.ConfigRoot} and did not respond. Close it and try again.");
            Environment.ExitCode = 1;
            return;
        }

        using SingleInstance? instance = claim.Instance;

        // Answer later launches now, not after the slow start below: what they send waits for the window.
        instance?.Listen();

        // The extensions this build ships, each replaced by a newer copy staged
        // under <config root>/extensions/ when one is compatible and trusted. The app assembly
        // references none of them; the composition root and the static registries read this list, so it is
        // declared before anything Avalonia-side runs. The shipped pack sits behind a factory: a method that
        // mentions StratBookPack loads the shipped assembly when it is compiled, and the loader must decide
        // before that happens, so nothing else in Main may name the type.
        //
        // Safe mode loads none of them, the shipped one included: --safe-mode asks for it, and the launch
        // guard turns it on when the previous launch never finished starting, crashed inside an extension or
        // froze until it was killed. Third-party extensions load beside the shipped one, and an unverified
        // copy only while the user has allowed unverified extensions in Settings.
        LaunchGuard launch = LaunchGuard.Begin(AppPaths.ConfigRoot, args).Install();
        bool allowUnverified = ExtensionStartup.ReadAllowUnverified(AppPaths.SettingsFile);
        ExtensionStartupResult extensions = ExtensionStartup.Resolve(
            AppPaths.ConfigRoot,
            [ShippedPack.BesideApp(StratBookPack.PackId, static () => new StratBookPack())],
            ExtensionHost.Current,
            TrustPolicy.ForLaunch(allowUnverified),
            PublisherKeys.Current,
            allowUnverified,
            launch.Decision.IsActive);
        FeaturePacks.ConfigureResolved(extensions.Statuses, extensions.ExternalRejected, extensions.ClaimedRulesets,
            extensions.ShippedIds, extensions.RemovedAtStart);

        // One fault tracker for the process, before anything runs extension code: the composition root takes
        // it, and the UI-thread and unobserved-task backstops attribute through it.
        ExtensionFaults faults = ExtensionFaults.For(FeaturePacks.Statuses).Install();

        // Last-chance crash log: an unhandled exception aborts the process, and on macOS the OS
        // report (.ips) carries only unsymbolicated JIT frames. Persist the MANAGED stack, and tell the
        // launch guard which extension it was in, if any.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            WriteCrashLog(e.ExceptionObject);
            if (e.ExceptionObject is Exception ex)
            {
                launch.RecordCrash(ex, faults.Scopes.Select(sc =>
                    new ExtensionIdentity(sc.Assembly, sc.Name, sc.FeatureId, sc.LoadContext)));
            }
        };

        AppHostHooks.Restart = Restart;

        // CSVG live sync: the engine lives in the desktop-only
        // DemoViewer.NET.LiveSync project (CSVG + ASP.NET Core: the App/Browser projects must
        // never reference it), so this host injects its factory through the AppHostHooks static
        // seam before the lifetime starts. App.axaml.cs invokes it once the shell exists.
        AppHostHooks.LiveSyncFactory = static shell => new LiveSyncService(shell);

        // Reel generation: same seam. The concrete LiveSyncService
        // is handed through so the single-CS2 interlock can suspend an active sync session;
        // job log lines surface in the Output panel's "Live Sync" channel.
        AppHostHooks.ReelJobFactory = static (shell, liveSync) => new ReelJobService(
            liveSync as LiveSyncService,
            App.Services?.GetService(typeof(HeavyJobGate))
                as HeavyJobGate,
            App.Services?.GetService(typeof(IOptionsMonitor<AppSettings>))
                as IOptionsMonitor<AppSettings>,
            line => Dispatcher.UIThread.Post(() =>
                shell.Output.BuildTest.Append(new OutputRow(
                    -1, "REEL", "INFO", line))));

        // In-app updater, same static seam, same reason: the Velopack package is referenced only by
        // this project, so nothing Velopack-typed may appear in the App project (WASM poison for the
        // Browser head). VelopackApp.Build().Run() above handles install/update HOOKS only; it never
        // contacts a server. Without this factory the published releases.{channel}.json feeds would
        // go on being written and never read, which is exactly the state v0.5.1 shipped in.
        // Kept here so the update a user accepted is applied after the lifetime returns, below.
        VelopackUpdateService? updater = null;
        AppHostHooks.UpdateServiceFactory = () => updater ??= new VelopackUpdateService(static () =>
            (App.Services?.GetService(typeof(IOptionsMonitor<AppSettings>)) as IOptionsMonitor<AppSettings>)
            ?.CurrentValue.Updates.SubscribeToBeta ?? false);

        // CS2DEMOKIT_PROFILE=1 attaches the analysis profiling listeners (Meter counters + phase-timeline
        // spans) for the whole app session and dumps a combined (session-aggregate) report on exit.
        // Default (env unset): a null session, no listeners, no cost. The report goes to Console.Out, so
        // on Windows (this is a WinExe) it only appears when launched from a terminal or via `dotnet run`.
        // Live / per-moment capture without any of this is available via dotnet-counters / dotnet-trace.
        using ProfilingSession? session = ProfilingSession.StartFromEnvironment();
        // Requests reach the handler once Avalonia is set up: it posts to the UI dispatcher, which must not be
        // first reached from the listener's pool thread before the platform exists. Earlier ones are held.
        BuildAvaloniaApp()
            .AfterSetup(_ =>
            {
                instance?.Listen(static demoPath => Dispatcher.UIThread.Post(() => Activate(demoPath, 0)));
                if (profile is not null)
                {
                    Dispatcher.UIThread.Post(() => StartProfile(profile, 0));
                }
            })
            .StartWithClassicDesktopLifetime(args);
        launch.MarkExited();

        if (profile is not null)
        {
            Environment.ExitCode = s_profileExitCode;
            instance?.Dispose();
            if (profileConfig is { Created: true } config)
            {
                try
                {
                    Directory.Delete(config.Root, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A throwaway folder under temp; one that is still locked is left for the OS to clear.
                }
            }

            return;
        }

        // Let go before the relaunch below starts, so it takes the lock at once rather than waiting out this
        // process. Everything that writes under the config root has flushed by now.
        instance?.Dispose();

        // After ShutdownRequested has saved the session and torn down live sync, reels and exports.
        // Velopack restarts the app itself after applying a staged update, so a requested restart only
        // starts the replacement when nothing is staged; otherwise two instances would launch.
        updater?.ApplyStagedUpdate();
        if (s_pendingRestart is { } restart && updater?.HasStagedUpdate != true)
        {
            using Process? started = Process.Start(restart);
        }
    }

    // The same executable with the same arguments minus --safe-mode. Under `dotnet run` the process is the
    // dotnet host, whose first argument is the app's own assembly. The exit is a posted TryShutdown, not
    // Shutdown: a forced Shutdown raises no ShutdownRequested, and that handler saves the session, tears
    // down live sync, reels and exports and flushes the stores. Main marks the clean exit and starts the
    // replacement after the lifetime returns.
    private static void Restart()
    {
        if (Environment.ProcessPath is not { } executable)
        {
            return;
        }

        string[] commandLine = Environment.GetCommandLineArgs();
        ProcessStartInfo start = new(executable) { UseShellExecute = false };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(commandLine[0]);
        }

        foreach (string arg in commandLine.Skip(1).Where(a => !LaunchGuard.IsSafeModeArgument(a)))
        {
            start.ArgumentList.Add(arg);
        }

        s_pendingRestart = start;
        Dispatcher.UIThread.Post(static () =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.TryShutdown();
            }
        });
    }

    // Waits for the shell the way Activate does, runs the profile, then shuts down with its exit code.
    private static void StartProfile(PlaybackProfileOptions profile, int attempt)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime
            {
                MainWindow: { IsVisible: true, DataContext: MainViewModel shell }
            } desktop)
        {
            if (attempt < 240)
            {
                DispatcherTimer.RunOnce(() => StartProfile(profile, attempt + 1), TimeSpan.FromMilliseconds(250));
            }
            else
            {
                Console.Error.WriteLine("profile-playback: failed: the main window never came up");
                ShutDown();
            }

            return;
        }

        _ = Run();

        async Task Run()
        {
            try
            {
                s_profileExitCode = await PlaybackProfileRun.RunAsync(shell, profile, Console.Out);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("profile-playback: failed: " + ex);
                s_profileExitCode = PlaybackProfileRun.ExitFailed;
            }

            desktop.TryShutdown(s_profileExitCode);
        }

        static void ShutDown()
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
            {
                lifetime.TryShutdown(PlaybackProfileRun.ExitFailed);
            }
        }
    }

    // A later launch's request: bring the window forward and open its demo, if it named one. One that arrives
    // before the window is up waits for it, for a few seconds.
    private static void Activate(string? demoPath, int attempt)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime
            {
                MainWindow: { IsVisible: true } window
            })
        {
            if (attempt < 40)
            {
                DispatcherTimer.RunOnce(() => Activate(demoPath, attempt + 1), TimeSpan.FromMilliseconds(250));
            }

            return;
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        // A background process may not take the foreground on Windows; topmost for a moment brings it over
        // the window the user launched from.
        window.Topmost = true;
        window.Topmost = false;
        window.Activate();

        if (demoPath is not null && window.DataContext is MainViewModel shell)
        {
            _ = shell.LoadDemoFromPathAsync(demoPath);
        }
    }

    private static void WriteCrashLog(object exceptionObject)
    {
        try
        {
            string? path = AppPaths.CrashLogFile;
            if (path is null)
            {
                return; // no filesystem (WASM), never on desktop, but be safe
            }

            File.AppendAllText(path,
                $"──── {DateTime.Now:yyyy-MM-dd HH:mm:ss} ────{Environment.NewLine}{exceptionObject}{Environment.NewLine}");
        }
        catch
        {
            // last-chance logging must never mask the original crash
        }
    }
}
