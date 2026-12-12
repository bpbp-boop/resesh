using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Resesh.App.Interop;

/// <summary>
/// Opts the process into Windows EcoQoS ("Efficiency mode" in Task Manager) while every open
/// window is hidden (minimized, display-off, locked, or suspended) and no file transfer is
/// running, steering background terminal parsing and keepalives onto efficiency cores. Leaves
/// process priority unchanged so host load never starves SSH keepalives or ConPTY pipes, and
/// hands control back to default OS QoS as soon as any window becomes visible again.
/// </summary>
internal sealed class ProcessEfficiencyMode
{
    private const int ProcessPowerThrottling = 4;
    private const uint CurrentVersion = 1;
    private const uint ExecutionSpeed = 0x1;

    private readonly Func<bool, bool> _apply;
    private bool _enabled;
    private int _inhibitors;

    public ProcessEfficiencyMode()
        : this(ApplyToCurrentProcess)
    {
    }

    internal ProcessEfficiencyMode(Func<bool, bool> apply)
    {
        _apply = apply;
    }

    public bool IsEnabled => _enabled;

    /// <summary>
    /// Efficiency mode applies only while at least one window exists, every open window is
    /// hidden, and no active high-throughput work (such as an SFTP transfer) is running.
    /// Closing the last window leaves efficiency mode off so shutdown finishes promptly.
    /// </summary>
    public static bool ShouldEnable(int openWindowCount, int hiddenWindowCount, int activeInhibitors) =>
        openWindowCount > 0 && hiddenWindowCount == openWindowCount && activeInhibitors <= 0;

    /// <summary>Re-evaluates and applies EcoQoS from the current window counts.</summary>
    public void Update(int openWindowCount, int hiddenWindowCount)
    {
        var desired = ShouldEnable(openWindowCount, hiddenWindowCount, _inhibitors);
        if (desired == _enabled)
            return;
        if (_apply(desired))
            _enabled = desired;
    }

    /// <summary>
    /// Temporarily keeps the process out of efficiency mode (for example during an SFTP
    /// transfer) and re-evaluates once disposed.
    /// </summary>
    public IDisposable Inhibit(Action onReleased)
    {
        _inhibitors++;
        if (_enabled && _apply(false))
            _enabled = false;
        return new InhibitorScope(this, onReleased);
    }

    private void ReleaseInhibitor(Action onReleased)
    {
        if (_inhibitors > 0)
            _inhibitors--;
        onReleased();
    }

    private sealed class InhibitorScope(ProcessEfficiencyMode owner, Action onReleased) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ReleaseInhibitor(onReleased);
        }
    }

    internal static bool ApplyToCurrentProcess(bool enable)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var state = new PROCESS_POWER_THROTTLING_STATE
        {
            Version = CurrentVersion,
            // ControlMask = 0 returns control to default OS QoS instead of forcing HighQoS.
            ControlMask = enable ? ExecutionSpeed : 0,
            StateMask = enable ? ExecutionSpeed : 0,
        };
        try
        {
            return SetProcessInformation(
                GetCurrentProcess(),
                ProcessPowerThrottling,
                ref state,
                (uint)Unsafe.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        uint processInformationSize);
}
