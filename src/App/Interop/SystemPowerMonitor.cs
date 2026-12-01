using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace Resesh.App.Interop;

/// <summary>
/// Tracks display-off, session-lock, and suspend/Modern Standby transitions so a window can
/// stop rendering, cursor blinking, animations, and background polling even while Windows
/// still reports it as visible and restored.
/// Uses direct Win32 callbacks with <see cref="UnmanagedCallersOnlyAttribute"/> (Native AOT safe).
/// </summary>
internal sealed unsafe class SystemPowerMonitor : IDisposable
{
    private const uint DeviceNotifyCallback = 2;
    private const uint PbtApmSuspend = 0x0004;
    private const uint PbtApmResumeSuspend = 0x0007;
    private const uint PbtApmResumeAutomatic = 0x0012;
    private const uint PbtPowerSettingChange = 0x8013;

    private const uint WmWtsSessionChange = 0x02B1;
    private const uint WmNcDestroy = 0x0082;
    private const int WtsSessionLock = 0x7;
    private const int WtsSessionUnlock = 0x8;
    private const uint NotifyForThisSession = 0;
    private const nuint SubclassId = 0x5253504D; // "RSPM"

    private static readonly Guid GuidConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private static readonly Guid GuidSessionDisplayStatus = new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");

    private readonly IntPtr _hwnd;
    private readonly DispatcherQueue _dispatcher;
    private GCHandle _self;
    // powrprof.dll retains the pointer to DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS until unregistered,
    // so both blocks live in unmanaged memory rather than on the constructor's stack.
    private DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS* _suspendParams;
    private DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS* _displayParams;
    private IntPtr _suspendHandle;
    private IntPtr _consoleDisplayHandle;
    private IntPtr _sessionDisplayHandle;
    private bool _wtsRegistered;
    private bool _subclassed;
    private volatile bool _disposed;

    private volatile bool _consoleDisplayOff;
    private volatile bool _sessionDisplayOff;
    private volatile bool _isSessionLocked;
    private volatile bool _isSuspended;
    private int _notifyQueued;

    /// <summary>Raised on the UI thread when display-off, lock, or suspend state changes.</summary>
    public event Action? Changed;

    public bool IsDisplayOff => _consoleDisplayOff || _sessionDisplayOff;
    public bool IsSessionLocked => _isSessionLocked;
    public bool IsSuspended => _isSuspended;

    /// <summary>True whenever the user cannot see the screen or the system is sleeping.</summary>
    public bool IsSystemInactive => IsDisplayOff || _isSessionLocked || _isSuspended;

    public SystemPowerMonitor(IntPtr hwnd, DispatcherQueue dispatcher)
    {
        _hwnd = hwnd;
        _dispatcher = dispatcher;
        _self = GCHandle.Alloc(this);
        var context = GCHandle.ToIntPtr(_self);

        try
        {
            _suspendParams = (DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS*)NativeMemory.Alloc((nuint)sizeof(DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS));
            *_suspendParams = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = &OnSuspendResumeCallback,
                Context = context,
            };
            if (PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, _suspendParams, out var suspendHandle) == 0)
                _suspendHandle = suspendHandle;

            _displayParams = (DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS*)NativeMemory.Alloc((nuint)sizeof(DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS));
            *_displayParams = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = &OnPowerSettingCallback,
                Context = context,
            };
            var consoleGuid = GuidConsoleDisplayState;
            if (PowerSettingRegisterNotification(in consoleGuid, DeviceNotifyCallback, _displayParams, out var consoleHandle) == 0)
                _consoleDisplayHandle = consoleHandle;

            var sessionGuid = GuidSessionDisplayStatus;
            if (PowerSettingRegisterNotification(in sessionGuid, DeviceNotifyCallback, _displayParams, out var sessionHandle) == 0)
                _sessionDisplayHandle = sessionHandle;

            if (hwnd != IntPtr.Zero)
            {
                _subclassed = SetWindowSubclass(hwnd, &WindowSubclassProc, SubclassId, (nuint)(nint)context);
                if (_subclassed)
                    _wtsRegistered = WTSRegisterSessionNotification(hwnd, NotifyForThisSession);
            }
        }
        catch
        {
            // Power/lock notifications are best-effort; never fail window creation.
        }
    }

    private void QueueChanged()
    {
        if (_disposed || Interlocked.Exchange(ref _notifyQueued, 1) != 0)
            return;
        if (!_dispatcher.TryPost(() =>
            {
                Volatile.Write(ref _notifyQueued, 0);
                if (!_disposed)
                    Changed?.Invoke();
            }))
        {
            Volatile.Write(ref _notifyQueued, 0);
        }
    }

    private void OnSuspendResume(uint type)
    {
        var before = _isSuspended;
        if (type == PbtApmSuspend)
            _isSuspended = true;
        else if (type is PbtApmResumeAutomatic or PbtApmResumeSuspend)
            _isSuspended = false;
        if (_isSuspended != before)
            QueueChanged();
    }

    private void OnPowerSetting(IntPtr settingPtr)
    {
        if (settingPtr == IntPtr.Zero)
            return;
        var setting = *(POWERBROADCAST_SETTING*)settingPtr;
        if (setting.DataLength < sizeof(uint))
            return;
        var value = *(uint*)((byte*)settingPtr + Marshal.SizeOf<POWERBROADCAST_SETTING>());
        var off = value == 0;
        var before = IsDisplayOff;
        if (setting.PowerSetting == GuidConsoleDisplayState)
            _consoleDisplayOff = off;
        else if (setting.PowerSetting == GuidSessionDisplayStatus)
            _sessionDisplayOff = off;
        if (IsDisplayOff != before)
            QueueChanged();
    }

    private void OnSessionChange(int eventType)
    {
        var before = _isSessionLocked;
        if (eventType == WtsSessionLock)
            _isSessionLocked = true;
        else if (eventType == WtsSessionUnlock)
            _isSessionLocked = false;
        if (_isSessionLocked != before)
            QueueChanged();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static uint OnSuspendResumeCallback(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            if (context != IntPtr.Zero && GCHandle.FromIntPtr(context).Target is SystemPowerMonitor monitor && !monitor._disposed)
                monitor.OnSuspendResume(type);
        }
        catch
        {
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static uint OnPowerSettingCallback(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            if (type == PbtPowerSettingChange && context != IntPtr.Zero
                && GCHandle.FromIntPtr(context).Target is SystemPowerMonitor monitor && !monitor._disposed)
                monitor.OnPowerSetting(setting);
        }
        catch
        {
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static IntPtr WindowSubclassProc(
        IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, nuint subclassId, nuint refData)
    {
        if (msg == WmWtsSessionChange && refData != 0)
        {
            try
            {
                if (GCHandle.FromIntPtr((IntPtr)(nint)refData).Target is SystemPowerMonitor monitor && !monitor._disposed)
                    monitor.OnSessionChange((int)wParam);
            }
            catch
            {
            }
        }
        else if (msg == WmNcDestroy)
        {
            RemoveWindowSubclass(hwnd, &WindowSubclassProc, subclassId);
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_suspendHandle != IntPtr.Zero)
        {
            PowerUnregisterSuspendResumeNotification(_suspendHandle);
            _suspendHandle = IntPtr.Zero;
        }
        if (_consoleDisplayHandle != IntPtr.Zero)
        {
            PowerSettingUnregisterNotification(_consoleDisplayHandle);
            _consoleDisplayHandle = IntPtr.Zero;
        }
        if (_sessionDisplayHandle != IntPtr.Zero)
        {
            PowerSettingUnregisterNotification(_sessionDisplayHandle);
            _sessionDisplayHandle = IntPtr.Zero;
        }
        if (_suspendParams != null)
        {
            NativeMemory.Free(_suspendParams);
            _suspendParams = null;
        }
        if (_displayParams != null)
        {
            NativeMemory.Free(_displayParams);
            _displayParams = null;
        }
        if (_wtsRegistered)
        {
            WTSUnRegisterSessionNotification(_hwnd);
            _wtsRegistered = false;
        }
        if (_subclassed)
        {
            RemoveWindowSubclass(_hwnd, &WindowSubclassProc, SubclassId);
            _subclassed = false;
        }
        if (_self.IsAllocated)
            _self.Free();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint> Callback;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerRegisterSuspendResumeNotification(
        uint flags, DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS* recipient, out IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingRegisterNotification(
        in Guid settingGuid, uint flags, DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS* recipient, out IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(IntPtr hWnd, uint dwFlags);

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd,
        delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, nuint, nuint, IntPtr> pfnSubclass,
        nuint uIdSubclass,
        nuint dwRefData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(
        IntPtr hWnd,
        delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, nuint, nuint, IntPtr> pfnSubclass,
        nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
}
