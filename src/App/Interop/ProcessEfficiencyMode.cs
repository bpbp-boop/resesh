using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Resesh.App.Interop;

/// <summary>
/// Opts the process into Windows Efficiency Mode (EcoQoS + <c>IDLE_PRIORITY_CLASS</c>, matching
/// Task Manager's green-leaf Efficiency Mode) while every open window is hidden (minimized,
/// display-off, locked, or suspended) and no file transfer or launch is running. Saves and
/// restores the prior process priority class and hands QoS control back to Windows as soon as
/// any window becomes visible again, a transfer starts, or the last window closes.
/// </summary>
internal sealed class ProcessEfficiencyMode
{
    private const int ProcessPowerThrottling = 4;
    private const uint CurrentVersion = 1;
    private const uint ExecutionSpeed = 0x1;
    internal const uint IdlePriorityClass = 0x00000040;

    private readonly Func<bool, bool> _applyEcoQoS;
    private readonly Func<uint>? _getPriorityClass;
    private readonly Func<uint, bool>? _setPriorityClass;
    private bool _ecoQoSEnabled;
    private bool _priorityApplied;
    private uint _savedPriorityClass;
    private int _inhibitors;

    public ProcessEfficiencyMode()
        : this(ApplyToCurrentProcess, GetCurrentPriorityClass, SetCurrentPriorityClass)
    {
    }

    internal ProcessEfficiencyMode(Func<bool, bool> applyEcoQoS)
    {
        _applyEcoQoS = applyEcoQoS;
    }

    internal ProcessEfficiencyMode(
        Func<bool, bool> applyEcoQoS,
        Func<uint> getPriorityClass,
        Func<uint, bool> setPriorityClass)
    {
        _applyEcoQoS = applyEcoQoS;
        _getPriorityClass = getPriorityClass;
        _setPriorityClass = setPriorityClass;
    }

    public bool IsEnabled => _ecoQoSEnabled;

    /// <summary>
    /// Efficiency mode applies only while at least one window exists, every open window is
    /// hidden, and no active high-throughput work (such as an SFTP transfer) is running.
    /// Closing the last window leaves efficiency mode off so shutdown finishes promptly.
    /// </summary>
    public static bool ShouldEnable(int openWindowCount, int hiddenWindowCount, int activeInhibitors) =>
        openWindowCount > 0 && hiddenWindowCount == openWindowCount && activeInhibitors <= 0;

    /// <summary>Re-evaluates and applies Efficiency Mode from the current window counts.</summary>
    public void Update(int openWindowCount, int hiddenWindowCount)
    {
        var desired = ShouldEnable(openWindowCount, hiddenWindowCount, _inhibitors);
        ApplyState(desired);
    }

    /// <summary>
    /// Temporarily keeps the process out of efficiency mode (for example during an SFTP
    /// transfer or redirected launch) and re-evaluates once disposed.
    /// </summary>
    public IDisposable Inhibit(Action onReleased)
    {
        _inhibitors++;
        if (_ecoQoSEnabled || _savedPriorityClass != 0)
            ApplyState(false);
        return new InhibitorScope(this, onReleased);
    }

    private void ApplyState(bool enable)
    {
        if (enable)
        {
            if (!_ecoQoSEnabled)
            {
                if (!_applyEcoQoS(true))
                    return;
                _ecoQoSEnabled = true;
            }

            if (_getPriorityClass is null || _setPriorityClass is null || _priorityApplied)
                return;

            // Task Manager only marks a process with the green Efficiency Mode leaf when both
            // EcoQoS and IDLE_PRIORITY_CLASS are active. Save the prior class so restore puts
            // back whatever priority the process had (and leaves pre-existing idle alone).
            var current = _getPriorityClass();
            if (current == 0)
                return;
            if (current == IdlePriorityClass)
            {
                _priorityApplied = true;
                return;
            }
            if (_setPriorityClass(IdlePriorityClass))
            {
                _savedPriorityClass = current;
                _priorityApplied = true;
            }
            return;
        }

        // Restore priority first so cleanup/restore work immediately runs unthrottled, unless
        // the user manually raised priority while the process was hidden. Retain the saved
        // value if SetPriorityClass fails so a later Update or Inhibit can retry restoration.
        if (_savedPriorityClass != 0 && _getPriorityClass is not null && _setPriorityClass is not null)
        {
            var current = _getPriorityClass();
            if (current != 0 && current != IdlePriorityClass)
            {
                _savedPriorityClass = 0;
                _priorityApplied = false;
            }
            else if (_setPriorityClass(_savedPriorityClass))
            {
                _savedPriorityClass = 0;
                _priorityApplied = false;
            }
        }
        else
        {
            _priorityApplied = false;
        }

        if (_ecoQoSEnabled && _applyEcoQoS(false))
            _ecoQoSEnabled = false;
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

    internal static uint GetCurrentPriorityClass() =>
        OperatingSystem.IsWindows() ? GetPriorityClass(GetCurrentProcess()) : 0;

    internal static bool SetCurrentPriorityClass(uint priorityClass) =>
        OperatingSystem.IsWindows() && SetPriorityClass(GetCurrentProcess(), priorityClass);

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
    private static extern uint GetPriorityClass(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        uint processInformationSize);
}
