#region

using CS2DemoKit.Parser;
using CS2DemoKit.Parser.EntityTracking;
using Avalonia.Threading;
using DemoViewer.NET.Configuration;
using DemoViewer.NET.Services;
using DemoViewer.NET.Services.DemoProcessing;
using DemoViewer.NET.TestSupport;
using DemoViewer.NET.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

#endregion

namespace DemoViewer.NET.AppTests;

/// <summary>
///     Background processing waits while a demo plays: a background parse allocates heavily, and the
///     collections it triggers stalled playback for 300 ms at a time. The park is a hold, apart from the
///     user's Pause in the status strip, and <c>ProcessingQueue.PauseDuringPlayback</c> turns it off.
/// </summary>
[NotInParallel]
[Category("Integration")]
public class PlaybackQueueHoldTests
{
    [Test]
    public async Task Playing_HoldsBackgroundWork_UntilPlaybackStops() =>
        await WithPlayingShell(true, async (vm, queue) =>
        {
            TaskCompletionSource ran = Submit(queue);
            await Assert.That(await Within(ran.Task, 500)).IsFalse().Because("playback holds the queue");
            await Assert.That(queue.IsPaused).IsFalse().Because("a hold is not the user's pause");

            vm.Playback.Pause();

            await Assert.That(await Within(ran.Task, 5000)).IsTrue().Because("stopping playback releases it");
        });

    [Test]
    public async Task WithTheSettingOff_BackgroundWorkRunsDuringPlayback() =>
        await WithPlayingShell(false, async (_, queue) =>
        {
            TaskCompletionSource ran = Submit(queue);
            await Assert.That(await Within(ran.Task, 5000)).IsTrue();
        });

    [Test]
    public async Task StoppingPlayback_LeavesTheUsersOwnPause() =>
        await WithPlayingShell(true, async (vm, queue) =>
        {
            queue.Pause();
            vm.Playback.Pause();

            await Assert.That(queue.IsPaused).IsTrue().Because("the user paused the queue; playback did not");
        });

    private static async Task WithPlayingShell(bool pauseDuringPlayback,
        Func<MainViewModel, DemoProcessingQueue, Task> body)
    {
        string path = DemoTestHelper.RequireDemo();
        IReadOnlyList<DemoFrame> frames = DemoTestHelper.GetOrParse(path).Frames;

        string dir = Path.Combine(Path.GetTempPath(), "dvplayhold_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            SettingsService settings = new(dir);
            settings.Write(s => s.ProcessingQueue.PauseDuringPlayback = pauseDuringPlayback);
            ServiceCollection services = new();
            services.Configure<AppSettings>(settings.Configuration);
            await using ServiceProvider sp = services.BuildServiceProvider();
            IOptionsMonitor<AppSettings> monitor = sp.GetRequiredService<IOptionsMonitor<AppSettings>>();

            await HeadlessSession.RunOnUi(async () =>
            {
                using HeavyJobGate gate = new();
                // Changes posted to the UI thread, as in the app: an inline post ran the shell's status rows
                // on the job's thread, racing the UI thread.
                using DemoProcessingQueue queue = new(gate, a => Dispatcher.UIThread.Post(a),
                    compactHeap: () => Task.CompletedTask);
                MainViewModel vm = new(library: TestLibraries.Empty(), settings: monitor, heavyJobGate: gate,
                    processingQueue: queue);

                vm.Playback.LoadDemo(frames, 64);
                vm.Playback.ApplySeek = idx =>
                {
                    EntityTracker t = new();
                    t.ReplayToIndex(idx, frames);
                    vm.Playback.PublishTracker(t);
                };
                vm.Playback.SeekToFrame(frames.Count / 3);
                vm.Playback.Play();
                await Assert.That(vm.Playback.IsPlaying).IsTrue();

                try
                {
                    await body(vm, queue);
                }
                finally
                {
                    vm.Playback.Pause();
                }
            });
        }
        finally
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }

    private static TaskCompletionSource Submit(DemoProcessingQueue queue)
    {
        TaskCompletionSource ran = new(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.SubmitJob(new QueueJobRequest(QueueJobKind.DataTransfer, "Later", "test",
            DemoJobPriority.Background, _ =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            }));
        return ran;
    }

    private static async Task<bool> Within(Task task, int ms) =>
        await Task.WhenAny(task, Task.Delay(ms)) == task;
}
