using System.Diagnostics;
using System.Windows.Threading;
using ScreenForge.Windows;

namespace ScreenForge.Tests;

public sealed class RecordingStopSchedulerTests
{
    [Fact]
    public void StopVideoOffUi_ReturnsBeforeJoin_CompletionFollowsStopOnDispatcher()
    {
        WpfRunner.Run(() =>
        {
            int uiId = Environment.CurrentManagedThreadId;
            int stopThreadId = -1;
            int completeThreadId = -1;
            int phase = 0;
            using var stopEntered = new ManualResetEventSlim(false);
            using var releaseStop = new ManualResetEventSlim(false);

            try
            {
                var started = Stopwatch.StartNew();
                RecordingOverlayWindow.StopVideoOffUi(
                    Dispatcher.CurrentDispatcher,
                    () =>
                    {
                        stopThreadId = Environment.CurrentManagedThreadId;
                        Volatile.Write(ref phase, 1);
                        stopEntered.Set();
                        releaseStop.Wait(TimeSpan.FromSeconds(5));
                        Volatile.Write(ref phase, 2);
                    },
                    () =>
                    {
                        completeThreadId = Environment.CurrentManagedThreadId;
                        Assert.Equal(2, Volatile.Read(ref phase));
                        Volatile.Write(ref phase, 3);
                    });
                started.Stop();

                Assert.True(started.ElapsedMilliseconds < 300, $"UI Stop içinde bekledi: {started.ElapsedMilliseconds} ms");
                Assert.True(stopEntered.Wait(TimeSpan.FromSeconds(5)));
                Assert.NotEqual(uiId, stopThreadId);
                Assert.Equal(1, Volatile.Read(ref phase));

                releaseStop.Set();
                WpfRunner.DrainUntil(() => Volatile.Read(ref phase) == 3);
                Assert.Equal(3, Volatile.Read(ref phase));
                Assert.Equal(uiId, completeThreadId);
            }
            finally
            {
                releaseStop.Set();
            }
        });
    }

    [Fact]
    public void StopVideoOffUi_CompletionStillRunsWhenStopThrows()
    {
        WpfRunner.Run(() =>
        {
            int uiId = Environment.CurrentManagedThreadId;
            int completeThreadId = -1;
            int phase = 0;

            RecordingOverlayWindow.StopVideoOffUi(
                Dispatcher.CurrentDispatcher,
                () =>
                {
                    Volatile.Write(ref phase, 1);
                    throw new InvalidOperationException("stop");
                },
                () =>
                {
                    completeThreadId = Environment.CurrentManagedThreadId;
                    Assert.Equal(1, Volatile.Read(ref phase));
                    Volatile.Write(ref phase, 2);
                });

            WpfRunner.DrainUntil(() => Volatile.Read(ref phase) == 2);
            Assert.Equal(2, Volatile.Read(ref phase));
            Assert.Equal(uiId, completeThreadId);
        });
    }
}
