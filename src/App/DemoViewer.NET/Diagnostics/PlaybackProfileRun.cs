#region

using System.Globalization;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.VisualTree;
using DemoViewer.NET.Extensions.Sdk;
using DemoViewer.NET.Modules.Playback2D;
using DemoViewer.NET.Playback2D.Pipeline.Benchmarking;
using DemoViewer.NET.Services;
using DemoViewer.NET.ViewModels.Playback;
using DemoViewer.NET.ViewModels.Shell;

#endregion

namespace DemoViewer.NET.Diagnostics;

/// <summary>What an unattended 2D playback profile run does. Parsed from the desktop command line.</summary>
/// <param name="DemoPath">The demo to play, as an absolute path.</param>
/// <param name="Seconds">How long to measure, after the warm-up.</param>
/// <param name="Speed">Playback speed, 0.25 to 8.</param>
/// <param name="StartTick">The tick to start from, or null for a third of the way in.</param>
/// <param name="WarmupSeconds">Played and thrown away before measuring: JIT, caches, the first fit.</param>
/// <param name="OutDir">
///     Where the reports go, or null for the config folder's logs. The desktop entry point fills in the
///     working directory when the config folder is a throwaway one, which is deleted on exit.
/// </param>
public sealed record PlaybackProfileOptions(
    string DemoPath,
    double Seconds,
    double Speed,
    int? StartTick,
    double WarmupSeconds,
    string? OutDir)
{
    /// <summary>The flag that selects the mode. Its value is the demo.</summary>
    public const string Flag = "--profile-playback";

    /// <summary>The command-line help for the mode.</summary>
    public const string Usage =
        "DemoViewer.NET.Desktop --profile-playback <demo.dem> [--seconds 30] [--speed 1] [--start-tick N]\n" +
        "                       [--warmup 2] [--out <dir>]\n" +
        "Plays the demo in the 2D Playback tab with the live capture armed, writes playback2d-<time>.txt/.csv/.json\n" +
        "and exits. Exit codes: 0 measured, 1 the run failed, 2 bad arguments, 3 another instance holds the\n" +
        "config folder. Runs in a throwaway config folder unless DEMOVIEWER_CONFIG_DIR is set. Without --out,\n" +
        "the reports go to the current folder (to the config folder's logs when DEMOVIEWER_CONFIG_DIR is set).";

    /// <summary>
    ///     Reads the mode's options. Null when <see cref="Flag" /> is absent: a normal launch. An
    ///     <paramref name="error" /> when it is present but the rest does not parse.
    /// </summary>
    /// <param name="args">The process arguments.</param>
    /// <param name="error">Why the arguments were refused, or null.</param>
    public static PlaybackProfileOptions? Parse(IReadOnlyList<string> args, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        error = null;

        int at = IndexOf(args, Flag);
        if (at < 0)
        {
            return null;
        }

        if (at + 1 >= args.Count || args[at + 1].StartsWith("--", StringComparison.Ordinal))
        {
            error = $"{Flag} needs a demo path.";
            return null;
        }

        string demo = Path.GetFullPath(args[at + 1]);
        if (!File.Exists(demo))
        {
            error = $"No demo at {demo}.";
            return null;
        }

        double seconds = 30, speed = 1, warmup = 2;
        int? startTick = null;
        if (!Number(args, "--seconds", ref seconds, 1, 3600, ref error) ||
            !Number(args, "--speed", ref speed, 0.25, 8, ref error) ||
            !Number(args, "--warmup", ref warmup, 0, 600, ref error))
        {
            return null;
        }

        int tickAt = IndexOf(args, "--start-tick");
        if (tickAt >= 0)
        {
            if (tickAt + 1 >= args.Count ||
                !int.TryParse(args[tickAt + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int tick) ||
                tick < 0)
            {
                error = "--start-tick needs a tick, 0 or more.";
                return null;
            }

            startTick = tick;
        }

        int outAt = IndexOf(args, "--out");
        string? outDir = null;
        if (outAt >= 0)
        {
            if (outAt + 1 >= args.Count)
            {
                error = "--out needs a folder.";
                return null;
            }

            outDir = Path.GetFullPath(args[outAt + 1]);
        }

        return new PlaybackProfileOptions(demo, seconds, speed, startTick, warmup, outDir);
    }

    private static bool Number(IReadOnlyList<string> args, string name, ref double value, double min, double max,
        ref string? error)
    {
        int at = IndexOf(args, name);
        if (at < 0)
        {
            return true;
        }

        if (at + 1 < args.Count &&
            double.TryParse(args[at + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            parsed >= min && parsed <= max)
        {
            value = parsed;
            return true;
        }

        error = string.Create(CultureInfo.InvariantCulture, $"{name} needs a number from {min} to {max}.");
        return false;
    }

    private static int IndexOf(IReadOnlyList<string> args, string name)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }
}

/// <summary>
///     The unattended 2D playback profile: the real shell, the real 2D tab, the real GPU path, driven
///     without input so a script or an agent can measure playback the way a user sees it.
///     <para>
///         <b>Why the real app and not <c>dv2d</c>.</b> <c>dv2d bench --perf</c> renders the same scene
///         offline, which is the right tool for layer cost. It never runs Avalonia's UI and render
///         threads, the dispatcher timer or the compositor, which is where a hitch or a blank frame
///         happens.
///     </para>
/// </summary>
public static class PlaybackProfileRun
{
    /// <summary>The run measured something.</summary>
    public const int ExitMeasured = 0;

    /// <summary>The demo did not load, the tab did not open, or nothing was drawn.</summary>
    public const int ExitFailed = 1;

    /// <summary>The arguments did not parse.</summary>
    public const int ExitUsage = 2;

    /// <summary>Another instance holds the config folder.</summary>
    public const int ExitBusy = 3;

    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     Prepares a config folder for the run: the one <c>DEMOVIEWER_CONFIG_DIR</c> names, or a fresh one
    ///     under the temp folder, so the run never shares state with a copy of the app that is open. A
    ///     folder with no settings yet is seeded so nothing waits for a person: no first-run wizard, no
    ///     update check. Call before anything reads <see cref="AppPaths.ConfigRoot" />.
    /// </summary>
    /// <returns>The folder, and whether this call created it (and the caller should delete it).</returns>
    public static (string Root, bool Created) PrepareConfigRoot()
    {
        string? root = Environment.GetEnvironmentVariable(AppPaths.ConfigDirEnvVar);
        bool created = false;
        if (string.IsNullOrEmpty(root))
        {
            root = Path.Combine(Path.GetTempPath(), "DemoViewer.NET-profile",
                Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
            Environment.SetEnvironmentVariable(AppPaths.ConfigDirEnvVar, root);
            created = true;
        }

        Directory.CreateDirectory(root);
        string settings = Path.Combine(root, "settings.json");
        if (!File.Exists(settings))
        {
            File.WriteAllText(settings, """
                {
                  "FirstRunCompleted": true,
                  "Updates": { "CheckAutomatically": false }
                }
                """);
        }

        return (root, created);
    }

    /// <summary>Runs the profile against a shell that is up. UI thread.</summary>
    /// <param name="shell">The main view-model.</param>
    /// <param name="options">The run.</param>
    /// <param name="log">Progress and the report paths; the console when launched from a terminal.</param>
    /// <returns>The process exit code.</returns>
    public static async Task<int> RunAsync(MainViewModel shell, PlaybackProfileOptions options, TextWriter log)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(log);

        log.WriteLine($"profile-playback: loading {options.DemoPath}");
        await shell.LoadDemoFromPathAsync(options.DemoPath);
        if (!string.Equals(shell.LoadedDemoPath, options.DemoPath, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(log, "the demo did not load: " + shell.StatusText);
        }

        if (!shell.TrySelectTab(HostIds.Playback2DTab))
        {
            return Fail(log, "the 2D Playback tab is not available");
        }

        PlaybackController playback = shell.Playback;
        if (!await WaitUntil(() => playback.TotalFrames > 0 && TrackerReady(playback)))
        {
            return Fail(log, "playback never became ready");
        }

        int start = StartFrame(playback, options.StartTick);
        playback.SeekToFrame(start);
        if (!await WaitUntil(() => TrackerReady(playback) && playback.CurrentFrameIndex == start))
        {
            return Fail(log, "the seek to the start never landed");
        }

        playback.Speed = options.Speed;

        // Where the scene is on screen, in physical pixels, so a recorder started beside the run (ffmpeg
        // gdigrab, for one) can crop to it. Printed before play: the warm-up gives it time to start.
        string? sceneRect = SceneScreenRect();
        if (sceneRect is not null)
        {
            log.WriteLine("profile-playback: scene " + sceneRect);
        }

        LivePlaybackCapture capture = PlaybackProfiling.Start();
        try
        {
            playback.Play();
            log.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"profile-playback: playing from tick {playback.CurrentTick} at {options.Speed}x"));

            await Task.Delay(TimeSpan.FromSeconds(options.WarmupSeconds));
            capture.Reset();
            await Task.Delay(TimeSpan.FromSeconds(options.Seconds));
            playback.Pause();
        }
        finally
        {
            PlaybackProfiling.Stop();
        }

        LivePlaybackReport report = capture.Snapshot();
        string? dir = options.OutDir ?? AppPaths.LogsDir;
        if (dir is null)
        {
            return Fail(log, "no folder to write the report to");
        }

        Directory.CreateDirectory(dir);
        string stem = Path.Combine(dir,
            "playback2d-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Dictionary<string, object?> run = new()
        {
            ["demo"] = options.DemoPath,
            ["startTick"] = options.StartTick,
            ["speed"] = options.Speed,
            ["seconds"] = options.Seconds,
            ["warmupSeconds"] = options.WarmupSeconds,
            ["endTick"] = playback.CurrentTick,
            ["processors"] = Environment.ProcessorCount,
            ["os"] = Environment.OSVersion.VersionString,
            ["sceneScreenRect"] = sceneRect
        };
        await File.WriteAllTextAsync(stem + ".txt", report.ToText());
        await File.WriteAllTextAsync(stem + ".csv", report.ToCsv());
        await File.WriteAllTextAsync(stem + ".json", report.ToJson(run));

        log.WriteLine($"profile-playback: report {stem}.json");
        log.WriteLine($"profile-playback: report {stem}.txt");
        log.WriteLine($"profile-playback: timeline {stem}.csv");
        log.WriteLine(report.ToText());

        return report.Renders > 0 ? ExitMeasured : Fail(log, "nothing was drawn: is the window visible?");
    }

    // A third of the way in skips warmup and the first buy time, which is where most of a demo's
    // interesting playback is not. A tick past the end clamps to the last frame.
    private static int StartFrame(PlaybackController playback, int? startTick)
    {
        IReadOnlyList<CS2DemoKit.Parser.DemoFrame> frames = playback.Frames!;
        if (startTick is not { } tick)
        {
            return frames.Count / 3;
        }

        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i].ServerTick >= tick)
            {
                return i;
            }
        }

        return frames.Count - 1;
    }

    // "x y width height" of the visible 2D scene, in screen pixels; null when there is none.
    private static string? SceneScreenRect()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime
            {
                MainWindow: { } window
            })
        {
            return null;
        }

        Scene2DHost? host = window.GetVisualDescendants().OfType<Scene2DHost>()
            .FirstOrDefault(h => h.IsEffectivelyVisible && h.Bounds.Width > 0);
        if (host is null)
        {
            return null;
        }

        PixelPoint topLeft = host.PointToScreen(new Point(0, 0));
        PixelPoint bottomRight = host.PointToScreen(new Point(host.Bounds.Width, host.Bounds.Height));
        return string.Create(CultureInfo.InvariantCulture,
            $"{topLeft.X} {topLeft.Y} {bottomRight.X - topLeft.X} {bottomRight.Y - topLeft.Y}");
    }

    private static bool TrackerReady(PlaybackController playback) =>
        playback.AuthoritativeTracker is { } tracker && tracker.CurrentFrameIndex == playback.CurrentFrameIndex;

    private static async Task<bool> WaitUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + ReadyTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            await Task.Delay(100);
        }

        return true;
    }

    private static int Fail(TextWriter log, string why)
    {
        log.WriteLine("profile-playback: failed: " + why);
        return ExitFailed;
    }
}
