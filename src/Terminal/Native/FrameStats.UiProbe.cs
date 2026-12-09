using System.Globalization;

namespace Resesh.Terminal.Native;

internal static partial class FrameStats
{
    private static int s_uiProbeStarted;

    /// <summary>
    /// Measures how long the UI thread takes to get to new work, which is what typing and
    /// clicking feel like: every 10 ms a background thread posts a timestamped callback and
    /// logs how late it ran to <c>ui-&lt;pid&gt;.csv</c>. One probe per process.
    /// </summary>
    public static void StartUiProbe(Microsoft.UI.Dispatching.DispatcherQueue queue)
    {
        if (!Enabled || Interlocked.Exchange(ref s_uiProbeStarted, 1) == 1)
            return;
        var thread = new Thread(() =>
        {
            while (true)
            {
                var posted = Now();
                queue.TryPost(() =>
                {
                    var ran = Now();
                    var line = string.Create(CultureInfo.InvariantCulture,
                        $"{Microseconds(Start, posted) / 1000:F3},{Microseconds(posted, ran):F1}\n");
                    lock (Gate)
                        Ui.Append(line);
                });
                Thread.Sleep(10);
            }
        }) { IsBackground = true, Name = "UI lag probe" };
        thread.Start();
    }
}
