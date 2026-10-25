using ScreenForge.Subtitle;

namespace ScreenForge.Tests;

public sealed class SubtitleGrabberTests
{
    [Fact]
    public void Timeouts_DoNotLatchGdi()
    {
        int timeouts = 0;
        int faults = 0;
        bool forceGdi = false;

        for (int i = 0; i < 9; i++)
        {
            bool fallback = SubtitleGrabber.NoteMiss(timedOut: true, dxgiSource: true, ref timeouts, ref faults, ref forceGdi);
            Assert.False(fallback);
            Assert.False(forceGdi);
            Assert.Equal(0, faults);
        }

        Assert.Equal(0, timeouts);
    }

    [Fact]
    public void DeviceFaults_KeepGdiFallback()
    {
        int timeouts = 0;
        int faults = 0;
        bool forceGdi = false;

        Assert.False(SubtitleGrabber.NoteMiss(false, true, ref timeouts, ref faults, ref forceGdi));
        Assert.False(SubtitleGrabber.NoteMiss(false, true, ref timeouts, ref faults, ref forceGdi));
        Assert.False(forceGdi);
        Assert.True(SubtitleGrabber.NoteMiss(false, true, ref timeouts, ref faults, ref forceGdi));
        Assert.True(forceGdi);

        Assert.False(SubtitleGrabber.NoteMiss(true, true, ref timeouts, ref faults, ref forceGdi));
        Assert.True(forceGdi);
    }
}
