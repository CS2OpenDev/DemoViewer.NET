#region

using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DemoViewer.NET.Configuration;
using DemoViewer.NET.Extensions;
using DemoViewer.NET.Modules.Playback2D;
using DemoViewer.NET.Playback2D;
using DemoViewer.NET.Playback2D.Annotations;
using DemoViewer.NET.Playback2D.Levels;
using DemoViewer.NET.Playback2D.Pipeline.Export;
using DemoViewer.NET.Playback2D.Pipeline.Ffmpeg;
using DemoViewer.NET.Services;
using DemoViewer.NET.Services.DemoProcessing;
using DemoViewer.NET.Services.Export;
using DemoViewer.NET.Services.Export.Pack;
using DemoViewer.NET.ViewModels.Playback2D;
using DemoViewer.NET.ViewModels.Shell;
using DemoViewer.NET.Views.Playback2D;
using SkiaSharp;
using TUnit.Core.Exceptions;

#endregion

namespace DemoViewer.NET.AppTests;

/// <summary>
///     The export pane, through the surface rather than through the view-model.
///     <para>
///         Every rule the export dialog applies was already covered by a suite that instantiated the
///         view-model directly, which never exercised view resolution, so the pane had no view and
///         nothing caught it. <c>Playback2DView</c> mounts it as a bare <c>ContentControl</c>, resolution
///         goes through the app <c>ViewLocator</c>, and the locator matches on <c>ViewModelBase</c> while
///         the view-model derived from <c>ObservableObject</c>. The whole pane rendered as one line of
///         fully-qualified type name next to a Close button, for the life of the feature.
///     </para>
///     <para>
///         The assertion is therefore the real view type in the real visual tree, plus a named control
///         inside it. "Is the ContentControl there" would have passed on the broken tree; it was there the
///         whole time.
///     </para>
/// </summary>
[NotInParallel]
[Category("Render")]
public class Playback2DExportPaneMountTests
{
    [Test]
    public async Task TheExportPane_MountsItsRealView_NotItsTypeName()
    {
        await HeadlessSession.RunOnUi(async () =>
        {
            (Playback2DTabViewModel vm, Playback2DFakeContext _) = Playback2DTimelineHarness.Tab();
            (Window window, Playback2DView view) = Playback2DTimelineHarness.Show(vm);

            try
            {
                vm.ExportDialog = Dialog();
                Playback2DTimelineHarness.Pump();

                Playback2DExportDialogView[] mounted =
                    [.. view.GetVisualDescendants().OfType<Playback2DExportDialogView>()];

                await Assert.That(mounted.Length).IsEqualTo(1)
                    .Because("ViewLocator.Match is `data is ViewModelBase`, and the pane's VM has to be one");

                // A named control INSIDE the view: proof the template was applied, not that a
                // control of the right type was constructed.
                await Assert.That(mounted[0].FindControl<Button>("ExportStartButton")).IsNotNull();

                // The failure signature, asserted directly: a ToString() fallback renders the VM's
                // fully-qualified type name as the ContentControl's only text.
                bool rendersTypeName = view.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text?.Contains("Playback2DExportDialogViewModel", StringComparison.Ordinal)
                        == true);
                await Assert.That(rendersTypeName).IsFalse();
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    ///     The eleven labels sit at the edge of the palette's contrast floor: app-chrome <c>TextDim</c> on
    ///     a <c>Pb2dPanelBg</c> host measures 1.71:1 in Dark. Asserted on the resolved brushes rather than on
    ///     the XAML text, so a token renamed out from under the pane fails here too.
    /// </summary>
    [Test]
    public async Task TheExportPanesDimLabels_ResolveTheViewportPalette_NotTheAppChromeOne()
    {
        await HeadlessSession.RunOnUi(async () =>
        {
            (Playback2DTabViewModel vm, Playback2DFakeContext _) = Playback2DTimelineHarness.Tab();
            (Window window, Playback2DView view) = Playback2DTimelineHarness.Show(vm);

            try
            {
                vm.ExportDialog = Dialog();
                Playback2DTimelineHarness.Pump();

                Playback2DExportDialogView pane =
                    view.GetVisualDescendants().OfType<Playback2DExportDialogView>().Single();

                object? chrome = Find(pane, "TextDim");
                object? viewport = Find(pane, "Pb2dTextDim");
                await Assert.That(viewport).IsNotNull().Because("the pane lives in the viewport column");
                await Assert.That(chrome).IsNotNull();
                await Assert.That(chrome!.Equals(viewport)).IsFalse()
                    .Because("if the two tokens resolved identically this test would be vacuous");

                // Every dim label in the pane: the section captions and the two hint lines.
                TextBlock[] dim =
                [
                    .. pane.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.Foreground is not null && t.Foreground.Equals(viewport))
                ];

                await Assert.That(dim.Length).IsGreaterThanOrEqualTo(6)
                    .Because("the pane's captions are all dim labels");

                bool anyChrome = pane.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Foreground is not null && t.Foreground.Equals(chrome));
                await Assert.That(anyChrome).IsFalse()
                    .Because("TextDim on Pb2dPanelBg is 1.71:1 — it is not a contrast ratio");
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static object? Find(Control control, string key) =>
        control.TryFindResource(key, control.ActualThemeVariant, out object? value) ? value : null;

    private static Playback2DExportDialogViewModel Dialog() =>
        new([new ExportRangeOption("Current round", 100, 400)],
            new Playback2DSettings(),
            ffmpegLocator: () => new FfmpegLocation(true, "/usr/bin", FfmpegOrigin.SystemPath),
            fileExists: _ => false);
}

/// <summary>
///     The export's status chip. <c>ExportJobService</c> marshalled phase, frame counts, throughput,
///     elapsed and the error to the UI thread and raised <c>StatusChanged</c> on every one of them, and
///     nothing anywhere subscribed: <c>ExportStatus</c> appeared in two lines repo-wide, no
///     <c>.axaml</c> bound it, and <c>CancelAsync</c> had zero production call sites, so a started export
///     could not be stopped and a failed one reported nothing.
///     <para>
///         These go through the bound surface, not the mapper: asserting <c>service.Status.Phase</c> on
///         the service proves nothing about the binding.
///     </para>
/// </summary>
[NotInParallel]
[Category("Render")]
public class Playback2DExportStatusSurfaceTests
{
    [Test]
    public async Task AStatusChange_ReachesTheBoundFlyout()
    {
        await HeadlessSession.RunOnUi(async () =>
        {
            FakeExportJob job = new();
            Playback2DExportStatusViewModel status = new(job);
            (Window window, Playback2DExportStatusView view) = Show(status);

            try
            {
                TextBlock headline = view.FindControl<TextBlock>("ExportHeadline")!;
                await Assert.That(headline.Text ?? "").IsEmpty().Because("nothing has run yet");

                job.Push(new ExportJobStatus(ExportPhase.Rendering, 300, 1200, 118, TimeSpan.FromMinutes(1),
                    "clip.webm", null, TimeSpan.FromMinutes(3)));
                Playback2DTimelineHarness.Pump();

                await Assert.That(headline.Text!).Contains("Rendering");
                await Assert.That(status.Chip.Label).IsEqualTo("Export · 25%");
                await Assert.That(status.ProgressFraction).IsEqualTo(0.25);

                // The ETA the session computes but the App contract had nowhere to put.
                await Assert.That(status.Detail).Contains("left");
                await Assert.That(status.Detail).Contains("118 fps");

                // Cancel is REACHABLE: a visible, enabled button whose command reaches the job.
                Button cancel = view.FindControl<Button>("CancelExportButton")!;
                await Assert.That(cancel.IsVisible).IsTrue();
                await Assert.That(cancel.IsEffectivelyEnabled).IsTrue();

                await status.CancelCommand.ExecuteAsync(null);
                await Assert.That(job.Cancels).IsEqualTo(1);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Test]
    public async Task AFailedExport_SurfacesItsErrorAndTheEncoderLog()
    {
        await HeadlessSession.RunOnUi(async () =>
        {
            FakeExportJob job = new();
            Playback2DExportStatusViewModel status = new(job);
            (Window window, Playback2DExportStatusView view) = Show(status);

            try
            {
                // The runner's log sink: the other optional parameter production omitted, which is why a
                // dead ffmpeg used to report its exception message and nothing else.
                status.AppendLog("video encoder: av1_nvenc (hardware)");
                status.AppendLog("[libvpx] Error: could not open the output pipe");

                job.Push(new ExportJobStatus(ExportPhase.Failed, 40, 1200, 12, TimeSpan.FromSeconds(9),
                    "clip.webm", "ffmpeg exited with code 1"));
                Playback2DTimelineHarness.Pump();

                SelectableTextBlock error = view.FindControl<SelectableTextBlock>("ExportErrorText")!;
                await Assert.That(error.IsVisible).IsTrue();
                await Assert.That(error.Text!).Contains("exited with code 1");

                await Assert.That(status.Chip.Label).IsEqualTo("Export · failed");
                await Assert.That(status.HasLog).IsTrue();

                // The copy block is a self-contained report: how far it got, what broke, and the tail
                // ffmpeg actually printed.
                await Assert.That(status.CopyDiagnosticsText).Contains("40 of 1200");
                await Assert.That(status.CopyDiagnosticsText).Contains("av1_nvenc");
                await Assert.That(status.CopyDiagnosticsText).Contains("could not open the output pipe");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    ///     The shell half: the chip appears when a job runs and goes away when it is dismissed. Mirrors
    ///     <c>ReelChipShellReconcileTests</c>, because it is the same contract with a different job.
    ///     <para>
    ///         On the UI thread like every other body in this file. Constructing
    ///         <see cref="MainViewModel" /> selects a tab, which builds <c>LibraryTabView</c>, and
    ///         Avalonia 12 enforces the thread affinity on <c>ItemCollection.Add</c> that 11 did not.
    ///         Off-thread it throws "The calling thread cannot access this object" out of the
    ///         constructor. Same fix #19 applied to <c>WhatsNewGateTests</c>.
    ///     </para>
    /// </summary>
    [Test]
    public async Task TheChip_JoinsTheStrip_WhileRunning_AndLeavesOnDismiss() =>
        await HeadlessSession.RunOnUi(async () =>
        {
            FakeExportJob job = new();
            Playback2DExportStatusViewModel status = new(job);
            MainViewModel shell = new();

            shell.AttachPlayback2DExportStatus(status);
            await Assert.That(shell.Chips.Contains(status.Chip)).IsFalse()
                .Because("attaching happens when the pane first opens, long before any Start");

            job.Push(new ExportJobStatus(ExportPhase.Rendering, 1, 100, 0, TimeSpan.Zero, "clip.webm", null));
            await Assert.That(shell.Chips.Contains(status.Chip)).IsTrue();

            job.Push(new ExportJobStatus(ExportPhase.Completed, 100, 100, 60, TimeSpan.FromMinutes(1),
                "clip.webm", null));
            await Assert.That(shell.Chips.Contains(status.Chip)).IsTrue()
                .Because("a finished result stays until the user dismisses it");

            status.DismissCommand.Execute(null);
            await Assert.That(shell.Chips.Contains(status.Chip)).IsFalse();

            // A fresh export un-dismisses, so the chip comes back rather than staying gone for the session.
            job.Push(new ExportJobStatus(ExportPhase.Preparing, 0, 100, 0, TimeSpan.Zero, "clip2.webm", null));
            await Assert.That(shell.Chips.Contains(status.Chip)).IsTrue();
        });

    /// <summary>
    ///     An export takes minutes with no input, like a reel render, so it holds idle off the same way: idle
    ///     closes the demo, and that must not happen under an encode. The exit path already counts it as work
    ///     in flight. Covers the 2D tab's export and an extension's mounted export alike.
    /// </summary>
    [Test]
    public async Task ARunningExport_HoldsOffIdle() =>
        await HeadlessSession.RunOnUi(async () =>
        {
            FakeExportJob tabJob = new();
            FakeExportJob mountedJob = new();
            using Playback2DExportStatusViewModel tabStatus = new(tabJob);
            using Playback2DExportStatusViewModel mountedStatus = new(mountedJob);
            MainViewModel shell = new();
            try
            {
                shell.AttachPlayback2DExportStatus(tabStatus);
                shell.MountExportStatus("test.export", "test.feature", mountedStatus);
                bool before = shell.IsIdleBlocked();

                tabJob.Push(new ExportJobStatus(ExportPhase.Rendering, 1, 100, 0, TimeSpan.Zero, "clip.webm", null));
                bool tabRunning = shell.IsIdleBlocked();
                tabJob.Push(new ExportJobStatus(ExportPhase.Completed, 100, 100, 60, TimeSpan.FromMinutes(1),
                    "clip.webm", null));
                bool tabDone = shell.IsIdleBlocked();

                mountedJob.Push(new ExportJobStatus(ExportPhase.Rendering, 1, 100, 0, TimeSpan.Zero, "s.webm", null));
                bool mountedRunning = shell.IsIdleBlocked();

                using (Assert.Multiple())
                {
                    await Assert.That(before).IsFalse().Because("an attached but idle export is no work at all");
                    await Assert.That(tabRunning).IsTrue();
                    await Assert.That(tabDone).IsFalse().Because("a finished export no longer holds idle off");
                    await Assert.That(mountedRunning).IsTrue();
                }
            }
            finally
            {
                shell.Dispose();
            }
        });

    /// <summary>
    ///     A Pack Export runs as a queue job with no status chip, and exit already counts it as an export; idle has
    ///     to as well, or a long pack render is the one export idle closes the demo under.
    /// </summary>
    [Test]
    public async Task ARunningPackExport_HoldsOffIdle() =>
        await HeadlessSession.RunOnUi(async () =>
        {
            using HeavyJobGate gate = new();
            // The queue posts its changes to the UI thread, as the app's does. An inline post raised them on the
            // job's thread, where the shell's status rows synced while the UI thread disposed them.
            using DemoProcessingQueue queue = new(gate, a => Dispatcher.UIThread.Post(a));
            MainViewModel shell = new(processingQueue: queue);
            try
            {
                bool before = shell.IsIdleBlocked();
                TaskCompletionSource running = new(TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenSource stop = new();
                Task<int> pack = PackExportQueue.RunAsync(queue, "Pack export", null, async (_, ct) =>
                {
                    running.SetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return 0;
                }, null, stop.Token);
                await running.Task.WaitAsync(TimeSpan.FromSeconds(10));
                bool packRunning = await Settles(() => shell.IsIdleBlocked());

                await stop.CancelAsync();
                try
                {
                    await pack.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (OperationCanceledException)
                {
                    // The cancel is the point.
                }

                using (Assert.Multiple())
                {
                    await Assert.That(before).IsFalse();
                    await Assert.That(packRunning).IsTrue();
                    await Assert.That(await Settles(() => !shell.IsIdleBlocked())).IsTrue()
                        .Because("an ended pack no longer holds idle off");
                }
            }
            finally
            {
                shell.Dispose();
            }
        });

    // The queue's state reaches the shell through posted changes, so it lands a dispatcher turn or two after
    // the job does. Yields the UI thread until the condition holds, for up to five seconds.
    private static async Task<bool> Settles(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        return condition();
    }

    /// <summary>
    ///     Exit cancels every export that owns an ffmpeg child and a half-written file, not only the 2D tab's: an
    ///     extension's mounted export and a Pack Export running on the processing queue are cancelled and waited
    ///     for too.
    /// </summary>
    [Test]
    public async Task Exit_CancelsTheTabsTheMountedAndThePackExports() =>
        await HeadlessSession.RunOnUi(async () =>
        {
            FakeExportJob tabJob = new();
            FakeExportJob mountedJob = new();
            using Playback2DExportStatusViewModel tabStatus = new(tabJob);
            using Playback2DExportStatusViewModel mountedStatus = new(mountedJob);
            using HeavyJobGate gate = new();
            // The queue posts its changes to the UI thread, as the app's does. An inline post raised them on the
            // job's thread, where the shell's status rows synced while the UI thread disposed them.
            using DemoProcessingQueue queue = new(gate, a => Dispatcher.UIThread.Post(a));
            MainViewModel shell = new(processingQueue: queue);
            try
            {
                shell.MountExportStatus("test.export", "test.feature", mountedStatus);
                mountedJob.Push(new ExportJobStatus(ExportPhase.Rendering, 1, 100, 0, TimeSpan.Zero, "s.webm", null));
                bool mountedOnly = shell.HasRunningExport();

                shell.AttachPlayback2DExportStatus(tabStatus);
                tabJob.Push(new ExportJobStatus(ExportPhase.Rendering, 1, 100, 0, TimeSpan.Zero, "clip.webm", null));
                TaskCompletionSource running = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Task<int> pack = PackExportQueue.RunAsync(queue, "Pack export", null, async (_, ct) =>
                {
                    running.SetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return 0;
                }, null, CancellationToken.None);
                await running.Task.WaitAsync(TimeSpan.FromSeconds(10));

                await shell.CancelRunningExportsAsync(TimeSpan.FromSeconds(10));
                DemoQueueItemSnapshot item = queue.Snapshot().Single(s => s.Kind == QueueJobKind.PackExport);

                using (Assert.Multiple())
                {
                    await Assert.That(mountedOnly).IsTrue().Because("a mounted export is work exit must tear down");
                    await Assert.That(tabJob.Cancels).IsEqualTo(1);
                    await Assert.That(mountedJob.Cancels).IsEqualTo(1);
                    await Assert.That(item.State).IsEqualTo(DemoQueueItemState.Cancelled)
                        .Because("the pack export is cancelled and waited for before the app exits");
                    await Assert.That(pack.IsCanceled).IsTrue();
                }
            }
            finally
            {
                shell.Dispose();
            }
        });

    private static (Window Window, Playback2DExportStatusView View) Show(
        Playback2DExportStatusViewModel status)
    {
        Playback2DExportStatusView view = new() { DataContext = status };
        Window window = new() { Width = 420, Height = 420, Content = view };
        window.Show();
        Playback2DTimelineHarness.Pump();
        return (window, view);
    }

    /// <summary>A job that only publishes what a test tells it to. The seam the chip is built on.</summary>
    private sealed class FakeExportJob : IExportJobService
    {
        public int Cancels { get; private set; }

        public ExportJobStatus Status { get; private set; } = ExportJobStatus.Idle;

        public event EventHandler<ExportJobStatus>? StatusChanged;

        public void Start(Scene2DExportRequest request)
        {
        }

        public Task CancelAsync()
        {
            Cancels++;
            return Task.CompletedTask;
        }

        public void Push(ExportJobStatus status)
        {
            Status = status;
            StatusChanged?.Invoke(this, status);
        }
    }
}

/// <summary>
///     What the tab hands the runner for one export. See
///     <see cref="Playback2DExportDialogTests.EachStart_CarriesItsOwnInk" /> for why this rides the
///     request rather than a tab-level field.
/// </summary>
public class Playback2DExportSetupTests
{
    // A GOTV demo of a long-running server has a server tick twenty minutes ahead of the game clock. The
    // live HUD subtracts the context's settled base; the export used to read the raw tick and burned a
    // 22:17 round timer into every clip after round one.
    [Test]
    public async Task TheSetupCarriesTheContextsClockBase_SoExportTimersMatchTheLiveHud() =>
        await HeadlessSession.RunOnUi(async () =>
        {
            (Playback2DTabViewModel vm, Playback2DFakeContext ctx) = Playback2DTimelineHarness.Tab();
            ctx.ClockBaseSeconds = 1222.5;
            Playback2DExportHost host = new(() => null, null, null, null);

            await Assert.That(vm.BuildExportSetup(host).ClockBaseSeconds).IsEqualTo(1222.5);

            ctx.ClockBaseSeconds = 0;
            await Assert.That(vm.BuildExportSetup(host).ClockBaseSeconds).IsEqualTo(0);
        });

    // Stays on the UI thread only because the ink assertion needs no particular thread. The thread
    // production really builds on is the export's pool thread, pinned by
    // TheSetup_BuildsOffTheUiThread_LikeTheRunnerDoes below.
    [Test]
    public async Task TheSetupTakesItsInkFromTheRequest_NotFromTheTab() =>
        await HeadlessSession.RunOnUi(async () =>
        {
            Playback2DTabViewModel vm = new();
            Playback2DExportHost host = new(
                () => null, null, null, null);

            Scene2DExportRequest first = Request(vm.SnapshotInkForExport());
            vm.Annotations.Session.Document.Apply(new DocDelta.Add(Stroke(), 0));
            Scene2DExportRequest second = Request(vm.SnapshotInkForExport());

            // Two runs, two documents, and the setup is a pure function of the run it was handed.
            await Assert.That(vm.BuildExportSetup(host, first).Annotations!.Document.Elements.Count)
                .IsEqualTo(0);
            await Assert.That(vm.BuildExportSetup(host, second).Annotations!.Document.Elements.Count)
                .IsEqualTo(1);

            // And with no request at all (the design-preview path) there is simply no ink, rather than
            // whatever the last export left behind.
            await Assert.That(vm.BuildExportSetup(host).Annotations).IsNull();
        });

    /// <summary>
    ///     The setup must build on a POOL thread, because that is the only place production ever builds it:
    ///     <c>SceneExportRunner.RunAsync</c> calls the factory after the job has been handed to
    ///     <c>Task.Run</c> and has awaited the heavy-job gate.
    ///     <para>
    ///         It used to resolve the palette from <c>Application.Current.ActualThemeVariant</c> (a styled
    ///         property) and threw "Call from invalid thread" for every user who pressed Export. The
    ///         application must be BUILT for this test to mean anything: with no <c>Application.Current</c>
    ///         the affinity check has nothing to verify and the old code passed off-thread too.
    ///     </para>
    /// </summary>
    [Test]
    public async Task TheSetup_BuildsOffTheUiThread_LikeTheRunnerDoes() =>
        // The hop to the pool happens INSIDE the session: the headless harness builds an isolated
        // application per dispatch, so Application.Current exists only for the life of this delegate. Off
        // the pool thread outside it there is nothing for VerifyAccess to object to, and the unfixed code
        // passes.
        await HeadlessSession.RunOnUi(async () =>
        {
            Playback2DTabViewModel vm = new();
            Playback2DExportHost host = new(
                () => null, null, null, null);

            await Assert.That(Application.Current).IsNotNull()
                .Because("with no Application there is no affinity to violate and this proves nothing");

            ScenePalette captured = vm.CaptureExportPalette(); // what Start does, on the UI thread
            Scene2DExportRequest request = Request(null) with { Palette = captured };

            // Task.Run, not the dispatcher: this is the runner's thread.
            ExportSceneSetup setup = await Task.Run(() => vm.BuildExportSetup(host, request));

            await Assert.That(setup.Palette).IsEqualTo(captured)
                .Because("the palette is resolved at Start and travels on the request; the READ is what "
                    + "is thread-affine, never the value");
        });

    private static Scene2DExportRequest Request(AnnotationSession? ink) =>
        new(new ExportRequest(0, 9, 60, new SKSizeI(320, 240), 1.0, ExportFormats.WebM,
                new HashSet<string>(StringComparer.Ordinal),
                new CameraScript.Fixed(new Dictionary<MapLevelId, ViewportTransform>())),
            "out.webm", "demo.dem", Ink: ink);

    private static AnnotationElement Stroke() => new(
        Guid.NewGuid(), AnnotationKind.Freehand, AnnotationStyle.Default,
        new SpaceRef.World(0), TimeEnvelope.Static,
        [new InkPoint(0, 0, 0.5f), new InkPoint(50, 50, 0.5f)], null);
}

/// <summary>
///     The export's hold on the map art. Serial with the other suites that count holds on the process-wide
///     bundle registry, and on de_overpass, which none of them use.
/// </summary>
[NotInParallel]
public class Playback2DExportMapHoldTests
{
    private const string Map = "de_overpass";

    // The setup used to carry the tab's own bundle, unowned. Opening a demo on another map mid-export
    // gave the tab's hold back, and as the last one that disposed the radar images the render thread
    // was still drawing.
    [Test]
    public async Task TheSetupHoldsItsOwnMapArt_SoATabThatMovesToAnotherMapDoesNotReleaseIt() =>
        await HeadlessSession.RunOnUi(async () =>
        {
            if (MapBundleLeases.Acquire(Map) is not { } probe)
            {
                throw new SkipTestException($"no {Map} bundle in this checkout");
            }

            probe.Dispose();

            // Deltas, not absolutes: the registry is process-wide.
            int before = MapBundleLeases.HoldersOf(Map);
            Playback2DFakeContext ctx = new() { MapName = Map, Gate = new FakeModuleFeatureGate() };
            ctx.AddPlayer(0, "Alpha", 2);
            Playback2DTabViewModel vm = new();
            vm.OnActivated(ctx);
            await Assert.That(MapBundleLeases.HoldersOf(Map)).IsEqualTo(before + 1);

            Playback2DExportHost host = new(() => null, null, null, null);
            ExportSceneSetup setup = vm.BuildExportSetup(host);
            try
            {
                await Assert.That(setup.MapAssets).IsNotNull();

                // The user opens a demo with no bundle while the export renders.
                ctx.MapName = null;
                ctx.RaiseDemoReset();

                await Assert.That(vm.MapAsset).IsNull();
                await Assert.That(MapBundleLeases.HoldersOf(Map)).IsEqualTo(before + 1)
                    .Because("the run still draws this map, whatever the tab now shows");
                await Assert.That(setup.Owned).IsNotNull()
                    .Because("the runner releases the hold through Owned when the run ends");
            }
            finally
            {
                setup.Owned?.Dispose();
                vm.OnDeactivated();
                vm.Dispose();
            }

            await Assert.That(MapBundleLeases.HoldersOf(Map)).IsEqualTo(before);
        });

    // The hold is taken before the rest of the setup is read off the host and the tab. A setup that never
    // came to be has no runner to release it, so the bundle stayed in memory for the life of the process.
    [Test]
    public async Task ASetupThatFailsToBuild_GivesItsHoldBack() =>
        await HeadlessSession.RunOnUi(async () =>
        {
            if (MapBundleLeases.Acquire(Map) is not { } probe)
            {
                throw new SkipTestException($"no {Map} bundle in this checkout");
            }

            probe.Dispose();

            int before = MapBundleLeases.HoldersOf(Map);
            Playback2DFakeContext ctx = new() { MapName = Map, Gate = new FakeModuleFeatureGate() };
            ctx.AddPlayer(0, "Alpha", 2);
            Playback2DTabViewModel vm = new();
            vm.OnActivated(ctx);
            try
            {
                Playback2DExportHost host = new(() => throw new InvalidOperationException("no frames"), null, null,
                    null);
                bool threw = false;
                try
                {
                    vm.BuildExportSetup(host);
                }
                catch (InvalidOperationException)
                {
                    threw = true;
                }

                await Assert.That(threw).IsTrue();
                await Assert.That(MapBundleLeases.HoldersOf(Map)).IsEqualTo(before + 1)
                    .Because("only the tab's own hold is left");
            }
            finally
            {
                vm.OnDeactivated();
                vm.Dispose();
            }

            await Assert.That(MapBundleLeases.HoldersOf(Map)).IsEqualTo(before);
        });
}

/// <summary>
///     The export pane's lifetime against the tab's. Its ranges are frame indices of the demo open when
///     it was built, and it owns the ffmpeg download it started.
/// </summary>
[NotInParallel]
public class Playback2DExportDialogLifetimeTests
{
    private static readonly HeavyJobGate _gate = new();

    // Opened on one demo and started after another was loaded, the pane applied the first demo's round
    // boundaries to the second demo's frames and wrote a video of an arbitrary span of it.
    [Test]
    public async Task ANewDemo_ClosesThePane_WhoseRangesBelongToTheOldOne() =>
        await HeadlessSession.RunOnUi(async () =>
        {
            (Playback2DTabViewModel vm, Playback2DFakeContext ctx) = Activate("a.dem");
            try
            {
                vm.OpenExportCommand.Execute(null);
                await Assert.That(vm.ExportDialog).IsNotNull();

                ctx.DemoPath = "b.dem";
                ctx.RaiseDemoReset();

                await Assert.That(vm.ExportDialog).IsNull();
            }
            finally
            {
                vm.OnDeactivated();
                vm.Dispose();
            }
        });

    // The swap that happened while the tab was away has no reset signal; the next activation sees it.
    [Test]
    public async Task ADemoSwappedWhileDeactivated_ClosesThePaneOnReturn() =>
        await HeadlessSession.RunOnUi(async () =>
        {
            (Playback2DTabViewModel vm, Playback2DFakeContext ctx) = Activate("a.dem");
            try
            {
                vm.OpenExportCommand.Execute(null);
                vm.OnDeactivated();
                await Assert.That(vm.ExportDialog).IsNotNull().Because("a tab switch alone keeps the pane");

                ctx.DemoPath = "b.dem";
                vm.OnActivated(ctx);

                await Assert.That(vm.ExportDialog).IsNull();
            }
            finally
            {
                vm.OnDeactivated();
                vm.Dispose();
            }
        });

    // The toolbar button stays visible while the pane is open. A second click replaced the dialog without
    // closing it, so its ffmpeg download kept running unanswered and its Start still closed the new pane.
    [Test]
    public async Task OpeningTheExportAgain_ClosesTheDialogItReplaces() =>
        await HeadlessSession.RunOnUi(async () =>
        {
            (Playback2DTabViewModel vm, Playback2DFakeContext _) = Activate("a.dem");
            try
            {
                vm.OpenExportCommand.Execute(null);
                Playback2DExportDialogViewModel first = vm.ExportDialog!;

                vm.OpenExportCommand.Execute(null);

                await Assert.That(vm.ExportDialog).IsNotSameReferenceAs(first);
                await Assert.That(StartRequestedHandlers(first)).IsEqualTo(0)
                    .Because("CloseExport unhooks and disposes the dialog it lets go of");
            }
            finally
            {
                vm.OnDeactivated();
                vm.Dispose();
            }
        });

    private static (Playback2DTabViewModel, Playback2DFakeContext) Activate(string demo)
    {
        Playback2DFakeContext ctx = new() { DemoPath = demo };
        ctx.SetService(new Playback2DExportHost(() => null, new FirstPartyExports(_gate, null!), null, null));
        ctx.AddPlayer(0, "Alpha", 2);
        Playback2DTabViewModel vm = new();
        vm.OnActivated(ctx);
        return (vm, ctx);
    }

    // The field-like event's backing field: the dialog's only observable trace of having been let go.
    private static int StartRequestedHandlers(Playback2DExportDialogViewModel dialog) =>
        (typeof(Playback2DExportDialogViewModel)
            .GetField(nameof(Playback2DExportDialogViewModel.StartRequested),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(dialog) as Delegate)?.GetInvocationList().Length ?? 0;
}
