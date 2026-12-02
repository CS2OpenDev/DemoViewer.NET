#region

using DemoViewer.NET.Diagnostics;

#endregion

namespace DemoViewer.NET.AppTests;

/// <summary>
///     The unattended <c>--profile-playback</c> arguments. A script reads the exit code, so a bad argument
///     must be refused with a reason rather than defaulted.
/// </summary>
public class PlaybackProfileOptionsTests
{
    [Test]
    public async Task WithoutTheFlag_ItIsANormalLaunch()
    {
        PlaybackProfileOptions? options = PlaybackProfileOptions.Parse(["some.dem", "--safe-mode"], out string? error);

        await Assert.That(options).IsNull();
        await Assert.That(error).IsNull();
    }

    [Test]
    public async Task EveryOption_IsRead()
    {
        string demo = Path.GetTempFileName();
        try
        {
            PlaybackProfileOptions? options = PlaybackProfileOptions.Parse(
            [
                "--profile-playback", demo, "--seconds", "12.5", "--speed", "2", "--start-tick", "64000",
                "--warmup", "0", "--out", "reports"
            ], out string? error);

            await Assert.That(error).IsNull();
            await Assert.That(options).IsNotNull();
            await Assert.That(options!.DemoPath).IsEqualTo(Path.GetFullPath(demo));
            await Assert.That(options.Seconds).IsEqualTo(12.5);
            await Assert.That(options.Speed).IsEqualTo(2.0);
            await Assert.That(options.StartTick).IsEqualTo(64000);
            await Assert.That(options.WarmupSeconds).IsEqualTo(0.0);
            await Assert.That(options.OutDir).IsEqualTo(Path.GetFullPath("reports"));
        }
        finally
        {
            File.Delete(demo);
        }
    }

    [Test]
    public async Task TheDefaults_AreThirtySecondsAtNormalSpeed()
    {
        string demo = Path.GetTempFileName();
        try
        {
            PlaybackProfileOptions? options = PlaybackProfileOptions.Parse(["--profile-playback", demo], out _);

            await Assert.That(options!.Seconds).IsEqualTo(30.0);
            await Assert.That(options.Speed).IsEqualTo(1.0);
            await Assert.That(options.WarmupSeconds).IsEqualTo(2.0);
            await Assert.That(options.StartTick).IsNull();
            await Assert.That(options.OutDir).IsNull();
        }
        finally
        {
            File.Delete(demo);
        }
    }

    [Test]
    [Arguments("--seconds", "0")]
    [Arguments("--seconds", "abc")]
    [Arguments("--speed", "9")]
    [Arguments("--start-tick", "-1")]
    [Arguments("--warmup", "")]
    public async Task ABadValue_IsRefusedWithAReason(string name, string value)
    {
        string demo = Path.GetTempFileName();
        try
        {
            PlaybackProfileOptions? options =
                PlaybackProfileOptions.Parse(["--profile-playback", demo, name, value], out string? error);

            await Assert.That(options).IsNull();
            await Assert.That(error).Contains(name);
        }
        finally
        {
            File.Delete(demo);
        }
    }

    [Test]
    public async Task AMissingDemo_IsRefused()
    {
        PlaybackProfileOptions? options = PlaybackProfileOptions.Parse(
            ["--profile-playback", Path.Combine(Path.GetTempPath(), "no-such-demo.dem")], out string? error);

        await Assert.That(options).IsNull();
        await Assert.That(error).StartsWith("No demo at");

        options = PlaybackProfileOptions.Parse(["--profile-playback", "--seconds", "5"], out error);
        await Assert.That(options).IsNull();
        await Assert.That(error).Contains("needs a demo path");
    }
}
