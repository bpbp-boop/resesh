using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Resesh.App.Interop;

namespace Resesh.AppLogic.Tests;

public sealed class ProcessEfficiencyModeTests
{
    [Fact]
    public void Enables_Only_When_Every_Open_Window_Is_Hidden()
    {
        var calls = new List<bool>();
        var mode = new ProcessEfficiencyMode(enable =>
        {
            calls.Add(enable);
            return true;
        });

        // Initial visible window does not invoke SetProcessInformation.
        mode.Update(openWindowCount: 1, hiddenWindowCount: 0);
        Assert.False(mode.IsEnabled);
        Assert.Empty(calls);

        // Minimizing/locking the sole window turns EcoQoS on once.
        mode.Update(openWindowCount: 1, hiddenWindowCount: 1);
        mode.Update(openWindowCount: 1, hiddenWindowCount: 1);
        Assert.True(mode.IsEnabled);
        Assert.Equal([true], calls);

        // Restoring turns it off once.
        mode.Update(openWindowCount: 1, hiddenWindowCount: 0);
        mode.Update(openWindowCount: 1, hiddenWindowCount: 0);
        Assert.False(mode.IsEnabled);
        Assert.Equal([true, false], calls);
    }

    [Fact]
    public void Multi_Window_And_Shutdown_Transitions()
    {
        var calls = new List<bool>();
        var mode = new ProcessEfficiencyMode(enable =>
        {
            calls.Add(enable);
            return true;
        });

        // One hidden, one visible stays off.
        mode.Update(openWindowCount: 2, hiddenWindowCount: 1);
        Assert.False(mode.IsEnabled);
        Assert.Empty(calls);

        // Closing the visible window leaves only the hidden one -> turns on.
        mode.Update(openWindowCount: 1, hiddenWindowCount: 1);
        Assert.True(mode.IsEnabled);
        Assert.Equal([true], calls);

        // Opening a second (visible) window turns it off.
        mode.Update(openWindowCount: 2, hiddenWindowCount: 1);
        Assert.False(mode.IsEnabled);
        Assert.Equal([true, false], calls);

        // Hiding both turns it on; closing the last window turns it off for prompt shutdown.
        mode.Update(openWindowCount: 2, hiddenWindowCount: 2);
        Assert.True(mode.IsEnabled);
        mode.Update(openWindowCount: 0, hiddenWindowCount: 0);
        Assert.False(mode.IsEnabled);
        Assert.Equal([true, false, true, false], calls);
    }

    [Fact]
    public void Inhibitors_Suspend_Efficiency_Mode_And_Handle_Nesting_And_Double_Dispose()
    {
        var calls = new List<bool>();
        var open = 1;
        var hidden = 1;
        var mode = new ProcessEfficiencyMode(enable =>
        {
            calls.Add(enable);
            return true;
        });
        void Refresh() => mode.Update(open, hidden);

        Refresh();
        Assert.True(mode.IsEnabled);

        // Starting an active transfer drops out of efficiency mode immediately.
        var first = mode.Inhibit(Refresh);
        Assert.False(mode.IsEnabled);
        Assert.Equal([true, false], calls);

        // A second concurrent transfer keeps it off; double-disposing the first must not
        // prematurely release the second.
        var second = mode.Inhibit(Refresh);
        first.Dispose();
        first.Dispose();
        Assert.False(mode.IsEnabled);
        Assert.Equal([true, false], calls);

        // Disposing the last inhibitor while still hidden re-enables efficiency mode.
        second.Dispose();
        Assert.True(mode.IsEnabled);
        Assert.Equal([true, false, true], calls);

        // If the window became visible before an inhibitor ended, releasing stays off.
        var third = mode.Inhibit(Refresh);
        hidden = 0;
        third.Dispose();
        Assert.False(mode.IsEnabled);
        Assert.Equal([true, false, true, false], calls);
    }

    [Fact]
    public void Failed_Apply_Does_Not_Advance_Cached_State()
    {
        var allow = false;
        var prioritySets = new List<uint>();
        var mode = new ProcessEfficiencyMode(
            _ => allow,
            () => 0x20u,
            p => { prioritySets.Add(p); return true; });

        mode.Update(openWindowCount: 1, hiddenWindowCount: 1);
        Assert.False(mode.IsEnabled);
        Assert.Empty(prioritySets);

        allow = true;
        mode.Update(openWindowCount: 1, hiddenWindowCount: 1);
        Assert.True(mode.IsEnabled);
        Assert.Equal([ProcessEfficiencyMode.IdlePriorityClass], prioritySets);
    }

    [Fact]
    public void Priority_Class_Drops_To_Idle_And_Restores_Prior_Class()
    {
        const uint AboveNormal = 0x8000;
        var priority = AboveNormal;
        var setHistory = new List<uint>();
        var mode = new ProcessEfficiencyMode(
            _ => true,
            () => priority,
            p =>
            {
                priority = p;
                setHistory.Add(p);
                return true;
            });

        mode.Update(openWindowCount: 1, hiddenWindowCount: 1);
        Assert.True(mode.IsEnabled);
        Assert.Equal(ProcessEfficiencyMode.IdlePriorityClass, priority);

        // Restoring returns the exact prior priority class, not a hardcoded Normal.
        mode.Update(openWindowCount: 1, hiddenWindowCount: 0);
        Assert.False(mode.IsEnabled);
        Assert.Equal(AboveNormal, priority);
        Assert.Equal([ProcessEfficiencyMode.IdlePriorityClass, AboveNormal], setHistory);
    }

    [Fact]
    public void Priority_Class_Respects_PreExisting_Idle_And_Manual_Overrides()
    {
        const uint Normal = 0x20;
        const uint High = 0x80;

        // Already at IDLE_PRIORITY_CLASS before hiding -> never bump it up on restore.
        var idlePriority = ProcessEfficiencyMode.IdlePriorityClass;
        var idleSets = new List<uint>();
        var alreadyIdle = new ProcessEfficiencyMode(
            _ => true,
            () => idlePriority,
            p => { idlePriority = p; idleSets.Add(p); return true; });

        alreadyIdle.Update(openWindowCount: 1, hiddenWindowCount: 1);
        alreadyIdle.Update(openWindowCount: 1, hiddenWindowCount: 0);
        Assert.Empty(idleSets);
        Assert.Equal(ProcessEfficiencyMode.IdlePriorityClass, idlePriority);

        // User manually raised priority while hidden -> restore leaves the user's priority intact.
        var overriddenPriority = Normal;
        var overrideSets = new List<uint>();
        var overridden = new ProcessEfficiencyMode(
            _ => true,
            () => overriddenPriority,
            p => { overriddenPriority = p; overrideSets.Add(p); return true; });

        overridden.Update(openWindowCount: 1, hiddenWindowCount: 1);
        Assert.Equal(ProcessEfficiencyMode.IdlePriorityClass, overriddenPriority);
        overriddenPriority = High;
        overridden.Update(openWindowCount: 1, hiddenWindowCount: 0);
        Assert.Equal(High, overriddenPriority);
        Assert.Equal([ProcessEfficiencyMode.IdlePriorityClass], overrideSets);
    }

    [Fact]
    public void ApplyToCurrentProcess_RoundTrips_EcoQoS_And_PriorityClass_On_Windows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var originalPriority = ProcessEfficiencyMode.GetCurrentPriorityClass();
        Assert.NotEqual(0u, originalPriority);
        var mode = new ProcessEfficiencyMode();

        try
        {
            mode.Update(openWindowCount: 1, hiddenWindowCount: 1);
            Assert.True(mode.IsEnabled);
            Assert.Equal(ProcessEfficiencyMode.IdlePriorityClass, ProcessEfficiencyMode.GetCurrentPriorityClass());
            if (TryQueryCurrentProcessPowerThrottling(out var enabledState))
            {
                Assert.Equal(1u, enabledState.ControlMask);
                Assert.Equal(1u, enabledState.StateMask);
            }

            mode.Update(openWindowCount: 1, hiddenWindowCount: 0);
            Assert.False(mode.IsEnabled);
            Assert.Equal(originalPriority, ProcessEfficiencyMode.GetCurrentPriorityClass());
            if (TryQueryCurrentProcessPowerThrottling(out var defaultState))
            {
                Assert.Equal(0u, defaultState.ControlMask);
                Assert.Equal(0u, defaultState.StateMask);
            }
        }
        finally
        {
            ProcessEfficiencyMode.SetCurrentPriorityClass(originalPriority);
            ProcessEfficiencyMode.ApplyToCurrentProcess(false);
        }
    }

    private static bool TryQueryCurrentProcessPowerThrottling(out PROCESS_POWER_THROTTLING_STATE state)
    {
        const int ErrorNotSupported = 50;
        const int ErrorInvalidParameter = 87;

        state = new PROCESS_POWER_THROTTLING_STATE { Version = 1 };
        if (GetProcessInformation(
            GetCurrentProcess(),
            4,
            ref state,
            (uint)Unsafe.SizeOf<PROCESS_POWER_THROTTLING_STATE>()))
        {
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        // Windows 10 and Server 2022 support SetProcessInformation(ProcessPowerThrottling)
        // but reject GetProcessInformation for that class with ERROR_INVALID_PARAMETER.
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            && error is ErrorInvalidParameter or ErrorNotSupported)
        {
            return false;
        }

        Assert.Fail($"GetProcessInformation(ProcessPowerThrottling) failed with Win32 error {error}.");
        return false;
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
    private static extern bool GetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        uint processInformationSize);
}
