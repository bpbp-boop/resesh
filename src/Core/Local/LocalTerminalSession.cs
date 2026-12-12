using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Resesh.Core.Backend;
using Resesh.Core.Models;
using Resesh.Core.ShellIntegration;

namespace Resesh.Core.Local;

/// <summary>Launch of a local shell failed (bad executable, missing directory, Win32 error).</summary>
public sealed class LocalSessionException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>
/// One live local shell hosted in a Windows pseudoconsole (ConPTY): the child process,
/// its I/O pipes, and a Job Object that owns the whole descendant tree so closing the
/// tab can never leave orphaned processes. No console window is created — output flows
/// through the pseudoconsole into the pipe reader. All calls are safe from any thread;
/// events fire on background threads.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class LocalTerminalSession : ITerminalBackend
{
    private readonly Func<IntPtr, SafeProcessHandle, bool> _assignProcessToJob;

    public LocalTerminalSession() : this(AssignProcessToJobObject) { }

    internal LocalTerminalSession(Func<IntPtr, SafeProcessHandle, bool> assignProcessToJob) =>
        _assignProcessToJob = assignProcessToJob;

    private SafeFileHandle? _inputWrite;   // us -> shell
    private SafeFileHandle? _outputRead;   // shell -> us
    private FileStream? _inputStream;
    private IntPtr _console;               // HPCON
    private bool _useSideloadedConPty;
    private IntPtr _job;
    private nuint _jobCompletionKey;
    private SafeProcessHandle? _process;
    private int _processId;
    private Thread? _readerThread;
    private Thread? _exitThread;
    private long _lastOutputTicks;
    // Exited is the lifecycle's remote close: raised under its lock, which Stop also takes,
    // so a Stop waits out an Exited in flight and none follows it.
    private readonly BackendLifecycle _lifecycle = new();
    private volatile bool _processExited;

    public event TerminalOutputHandler? OutputReceived;

    /// <summary>Raised once when the process ends on its own, with its exit code.
    /// Never raised for a local <see cref="Stop"/>/<see cref="Dispose"/>.</summary>
    public event Action<int>? Exited;

    /// <summary>Best-effort notification raised on the shared job-monitor thread when a process
    /// starts or exits inside this shell's job object. Windows does not guarantee delivery of
    /// every job completion packet under load, so callers treat this as the fast path and pair
    /// it with low-frequency reconciliation.</summary>
    public event Action? JobProcessesChanged;

    /// <summary>True when Windows job-object completion notifications are active for this shell
    /// and <see cref="JobProcessesChanged"/> provides best-effort process arrival/exit events.</summary>
    public bool SupportsJobProcessEvents { get; private set; }

    /// <summary>Diagnostic hook (DEBUG builds wire this to a trace log).</summary>
    public static Action<string>? TraceHook { get; set; }

    public int ProcessId => _processId;
    public string? ShellIntegrationMessage { get; private set; }
    internal bool UsingSideloadedConPty => _useSideloadedConPty;
    internal static bool HasSideloadedConPty => s_sideloadedConPty.Value;

    /// <summary>
    /// From a successful <see cref="Start"/> until <see cref="Exited"/> is raised or the
    /// session is stopped. Deliberately still true while the final output drains after the
    /// process ends (see <see cref="HasExited"/>): the tab must not offer a relaunch before
    /// the exit notice has landed after that output.
    /// </summary>
    public bool IsRunning => _process is not null && _lifecycle.IsOpen;

    /// <summary>The process has ended; its last output may still be draining before
    /// <see cref="Exited"/>.</summary>
    public bool HasExited => _processExited;

    /// <summary>
    /// Starts the shell described by the session's <see cref="LocalTarget"/> at the given
    /// terminal size. Blocking (fast) — throws <see cref="LocalSessionException"/> on failure,
    /// leaving the instance fully cleaned up.
    /// </summary>
    public void Start(Session session, int columns, int rows)
    {
        if (_lifecycle.State != BackendLifecycleState.NotStarted)
            throw _lifecycle.CannotConnect();
        var target = session.Local
            ?? throw new ArgumentException("Session has no local target.", nameof(session));
        if (string.IsNullOrWhiteSpace(target.Executable))
            throw new LocalSessionException("No executable is set for this profile.");
        if (target.StartingDirectory is null || target.Arguments is null
            || target.Arguments.Any(argument => argument is null))
            throw new LocalSessionException("The local profile contains an invalid directory or argument list.");

        var executable = Environment.ExpandEnvironmentVariables(target.Executable.Trim());
        var directory = Environment.ExpandEnvironmentVariables(target.StartingDirectory.Trim());
        if (directory.Length == 0)
            directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Directory.Exists(directory))
            throw new LocalSessionException($"Starting directory not found: {directory}");

        // After validation, which builds nothing and leaves the instance usable.
        if (!_lifecycle.TryBeginConnect())
            throw _lifecycle.CannotConnect();
        SafeFileHandle? inputRead = null, outputWrite = null;
        var attributes = IntPtr.Zero;
        var attributesInitialized = false;
        var environment = IntPtr.Zero;
        var processThread = IntPtr.Zero;
        var published = false;
        try
        {
            if (!CreatePipe(out inputRead, out _inputWrite, IntPtr.Zero, 0)
                || !CreatePipe(out _outputRead, out outputWrite, IntPtr.Zero, 0))
                throw new LocalSessionException("Could not create console pipes.", new Win32Exception());

            var size = new COORD { X = (short)Math.Clamp(columns, 1, short.MaxValue), Y = (short)Math.Clamp(rows, 1, short.MaxValue) };
            var hr = CreateConsole(size, inputRead, outputWrite, out _console, out _useSideloadedConPty);
            if (hr != 0)
                throw new LocalSessionException($"Could not create the pseudoconsole (HRESULT 0x{hr:x8}).");

            // The console duplicated its ends; ours would only hold the pipe open past exit.
            inputRead.Dispose();
            inputRead = null;
            outputWrite.Dispose();
            outputWrite = null;

            // Attribute list carrying the pseudoconsole into CreateProcess. Per the
            // documented ConPTY usage, the HPCON itself is passed as the value pointer.
            var listSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref listSize);
            attributes = Marshal.AllocHGlobal(listSize);
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref listSize))
                throw new LocalSessionException("Could not prepare the process attributes.", new Win32Exception());
            attributesInitialized = true;
            if (!UpdateProcThreadAttribute(attributes, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    _console, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new LocalSessionException("Could not prepare the process attributes.", new Win32Exception());

            var plan = LocalShellIntegration.CreatePlan(executable,
                target.Arguments.Select(Environment.ExpandEnvironmentVariables).ToArray(),
                session.ShellIntegration,
                MergeEnvironment(target.Environment, includeInboxOsc7501Defaults: !_useSideloadedConPty));
            ShellIntegrationMessage = plan.Message;
            environment = SerializeEnvironment(plan.Environment);

            // STARTF_USESTDHANDLES with null handles is load-bearing (same trick Windows
            // Terminal uses): without it, CreateProcess duplicates any redirected std
            // handles of THIS process into the child, whose output then bypasses the
            // pseudoconsole entirely (observed under test runners and `dotnet run`).
            // With it, the console client opens its console's own in/out on attach.
            var startup = new STARTUPINFOEX
            {
                StartupInfo = { cb = Marshal.SizeOf<STARTUPINFOEX>(), dwFlags = STARTF_USESTDHANDLES },
                lpAttributeList = attributes,
            };
            var commandLine = new StringBuilder(Quote(executable));
            foreach (var argument in plan.Arguments)
                commandLine.Append(' ').Append(Quote(argument));

            // Suspended so the whole tree is inside the kill-on-close job before it runs.
            // NORMAL_PRIORITY_CLASS keeps shells from inheriting IDLE_PRIORITY_CLASS if the
            // host enters Windows Efficiency Mode before this background worker runs.
            var flags = EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT | CREATE_SUSPENDED | NORMAL_PRIORITY_CLASS;
            if (!CreateProcessW(null, commandLine, IntPtr.Zero, IntPtr.Zero, false, flags,
                    environment, directory, ref startup, out var process))
            {
                var error = new Win32Exception();
                throw new LocalSessionException($"Could not start {executable}: {error.Message}", error);
            }

            processThread = process.hThread;
            _process = new SafeProcessHandle(process.hProcess, ownsHandle: true);
            _processId = process.dwProcessId;

            _job = CreateJobObjectW(IntPtr.Zero, null);
            if (_job == IntPtr.Zero)
                throw new LocalSessionException("Could not create the process job.", new Win32Exception());
            var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE },
            };
            if (!SetInformationJobObject(_job, JobObjectExtendedLimitInformation,
                    ref limits, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>())
                || !_assignProcessToJob(_job, _process))
                throw new LocalSessionException("Could not secure the process tree.", new Win32Exception());
            SupportsJobProcessEvents = TryAttachJobCompletionPort(_job);
            if (ResumeThread(processThread) == uint.MaxValue)
                throw new LocalSessionException("Could not start the shell thread.", new Win32Exception());
            CloseHandle(processThread);
            processThread = IntPtr.Zero;

            _lastOutputTicks = Environment.TickCount64;
            _inputStream = new FileStream(_inputWrite!, FileAccess.Write);
            // Before the threads: the exit thread can only raise Exited for an open session.
            // A Stop from another thread before this left the cleanup to us (below).
            if (!_lifecycle.TryPublishOpen())
                throw new OperationCanceledException("The session was stopped while it was starting.");
            published = true;
            var outputRead = _outputRead!;
            _readerThread = new Thread(() => ReadLoop(outputRead)) { IsBackground = true, Name = "conpty-read" };
            _readerThread.Start();
            // Pin before launching the waiter: Stop may dispose the SafeHandle before the
            // thread is scheduled, but the native handle must survive both wait and exit-code read.
            var processHandle = _process;
            var pinned = false;
            processHandle.DangerousAddRef(ref pinned);
            try
            {
                _exitThread = new Thread(() => WaitForExit(processHandle)) { IsBackground = true, Name = "conpty-wait" };
                _exitThread.Start();
            }
            catch
            {
                if (pinned)
                    processHandle.DangerousRelease();
                throw;
            }
            TraceHook?.Invoke($"local start: pid {_processId} conpty={(_useSideloadedConPty ? "openconsole" : "inbox")} {commandLine}");
        }
        catch
        {
            inputRead?.Dispose();
            outputWrite?.Dispose();
            if (published)
            {
                Stop();
            }
            else
            {
                // Still Connecting, or stopped while connecting: Stop leaves either to us.
                _lifecycle.BeginStop();
                Cleanup();
            }
            throw;
        }
        finally
        {
            if (processThread != IntPtr.Zero)
                CloseHandle(processThread);
            if (attributes != IntPtr.Zero)
            {
                if (attributesInitialized)
                    DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
            if (environment != IntPtr.Zero)
                Marshal.FreeHGlobal(environment);
        }
    }

    private void ReadLoop(SafeFileHandle outputRead)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            using var stream = new FileStream(outputRead, FileAccess.Read);
            while (true)
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    break; // conhost closed its write end: the console is gone
                Interlocked.Exchange(ref _lastOutputTicks, Environment.TickCount64);
                if (!_lifecycle.IsStopped)
                    OutputReceived?.Invoke(buffer.AsSpan(0, read));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Pipe torn down during Stop/Dispose, or broken by console teardown.
        }
        TraceHook?.Invoke($"local read loop exit: pid {_processId}");
    }

    private void WaitForExit(SafeProcessHandle process)
    {
        uint code;
        try
        {
            var handle = process.DangerousGetHandle(); // pinned by Start
            WaitForSingleObject(handle, INFINITE);
            GetExitCodeProcess(handle, out code);
        }
        finally
        {
            process.Dispose();
            process.DangerousRelease();
        }
        _processExited = true;
        // conhost renders the client's final output asynchronously; closing the console too
        // early drops it (observed: a fast `cmd /c echo` lost its line). Wait for the output
        // stream to go quiet, then close — which EOFs the reader — and drain it, so the exit
        // notice lands after the process's final output.
        var deadline = Environment.TickCount64 + 2000;
        while (!_lifecycle.IsStopped && Environment.TickCount64 < deadline
            && Environment.TickCount64 - Interlocked.Read(ref _lastOutputTicks) < 200)
        {
            Thread.Sleep(50);
        }
        CloseConsole();
        try { _readerThread?.Join(TimeSpan.FromSeconds(5)); } catch (ThreadStateException) { }
        _lifecycle.TryRaiseRemoteClose(() =>
        {
            TraceHook?.Invoke($"local exit: pid {_processId} code {code}");
            Exited?.Invoke(unchecked((int)code));
        });
    }

    /// <summary>Closes the pseudoconsole exactly once (exit path and Stop/Dispose both land here).</summary>
    private void CloseConsole()
    {
        IntPtr console;
        bool sideloaded;
        lock (_consoleGate)
        {
            console = _console;
            sideloaded = _useSideloadedConPty;
            _console = IntPtr.Zero;
        }
        if (console != IntPtr.Zero)
        {
            if (sideloaded)
                ConptyClosePseudoConsole(console);
            else
                ClosePseudoConsole(console);
        }
    }

    private readonly object _consoleGate = new();
    private readonly object _writeGate = new();

    public void Write(byte[] data)
    {
        lock (_writeGate)
        {
            try
            {
                var stream = _inputStream;
                if (stream is null || _lifecycle.IsStopped)
                    return;
                stream.Write(data, 0, data.Length);
                stream.Flush();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
    }

    public bool Resize(int columns, int rows, int pixelWidth = 0, int pixelHeight = 0)
    {
        lock (_consoleGate)
        {
            if (_lifecycle.IsStopped || _console == IntPtr.Zero)
                return false;
            var size = new COORD
            {
                X = (short)Math.Clamp(columns, 1, short.MaxValue),
                Y = (short)Math.Clamp(rows, 1, short.MaxValue),
            };
            var hr = _useSideloadedConPty
                ? ConptyResizePseudoConsole(_console, size)
                : ResizePseudoConsole(_console, size);
            return hr >= 0;
        }
    }

    /// <summary>
    /// Names of the processes currently inside this shell's job object — the shell itself
    /// plus everything it started. Agent awareness (Phase 6.2) uses this as the local
    /// identity signal: job membership is authoritative in both directions, unlike a
    /// prompt guess, and each lookup uses <c>QueryFullProcessImageNameW</c> directly on the
    /// PID rather than <c>Process.GetProcessById().ProcessName</c> (which snapshots every
    /// process and thread on the machine via <c>NtQuerySystemInformation</c>).
    /// Empty when the shell is gone or the query fails; never throws.
    /// </summary>
    public IReadOnlyList<string> GetJobProcessNames()
    {
        var ids = GetJobProcessIds();
        if (ids.Count == 0)
            return [];
        var names = new List<string>(ids.Count);
        foreach (var id in ids)
        {
            if (TryGetProcessName(id) is { Length: > 0 } name)
                names.Add(name);
        }
        return names;
    }

    private static string? TryGetProcessName(int processId)
    {
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (handle == IntPtr.Zero)
            return null;
        try
        {
            for (var capacity = 512; capacity <= 32768; capacity *= 4)
            {
                var buffer = ArrayPool<char>.Shared.Rent(capacity);
                try
                {
                    var length = (uint)buffer.Length;
                    if (QueryFullProcessImageNameW(handle, 0, buffer, ref length))
                    {
                        if (length == 0)
                            return null;
                        return Path.GetFileNameWithoutExtension(buffer.AsSpan(0, (int)length)).ToString();
                    }
                    if (Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER)
                        return null;
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(buffer);
                }
            }
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>Reads the shell process's live Windows current directory. This does not
    /// send terminal input, so it works for cmd and PowerShell without shell integration.</summary>
    public string? TryGetCurrentDirectory()
    {
        var process = _process;
        if (_lifecycle.IsStopped || process is null || IntPtr.Size != 8)
            return null;
        var pinned = false;
        try
        {
            process.DangerousAddRef(ref pinned);
            return ReadCurrentDirectory(process.DangerousGetHandle());
        }
        catch (ObjectDisposedException)
        {
            return null; // Stop or the exit waiter disposed it before we could pin it.
        }
        finally
        {
            if (pinned)
                process.DangerousRelease();
        }
    }

    private static string? ReadCurrentDirectory(IntPtr process)
    {
        if (NtQueryInformationProcess(
                process, ProcessBasicInformation, out var basic, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(),
                out _) != 0 ||
            basic.PebBaseAddress == IntPtr.Zero)
            return null;

        // The supported x64 and ARM64 Windows targets use the same native structure
        // offsets: PEB.ProcessParameters at 0x20, then CurrentDirectory at 0x38.
        if (!TryReadPointer(process, basic.PebBaseAddress + PebProcessParametersOffset, out var parameters) ||
            parameters == IntPtr.Zero)
            return null;

        var descriptor = new byte[UnicodeString64Size];
        if (!ReadProcessMemory(
                process, parameters + ProcessParametersCurrentDirectoryOffset,
                descriptor, descriptor.Length, out var descriptorBytes) ||
            descriptorBytes != (nuint)descriptor.Length)
            return null;

        var byteLength = BitConverter.ToUInt16(descriptor, 0);
        var buffer = new IntPtr(BitConverter.ToInt64(descriptor, UnicodeString64BufferOffset));
        if (byteLength == 0 || (byteLength & 1) != 0 || buffer == IntPtr.Zero)
            return null;

        var pathBytes = new byte[byteLength];
        if (!ReadProcessMemory(process, buffer, pathBytes, pathBytes.Length, out var pathByteCount) ||
            pathByteCount != (nuint)pathBytes.Length)
            return null;

        var path = Encoding.Unicode.GetString(pathBytes).TrimEnd('\0');
        try
        {
            return Path.IsPathFullyQualified(path) && Directory.Exists(path)
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryReadPointer(IntPtr process, IntPtr address, out IntPtr value)
    {
        var bytes = new byte[IntPtr.Size];
        if (!ReadProcessMemory(process, address, bytes, bytes.Length, out var read) ||
            read != (nuint)bytes.Length)
        {
            value = IntPtr.Zero;
            return false;
        }
        value = new IntPtr(BitConverter.ToInt64(bytes));
        return true;
    }

    private IReadOnlyList<int> GetJobProcessIds()
    {
        lock (_jobGate)
        {
            if (_lifecycle.IsStopped || _job == IntPtr.Zero)
                return [];
            // The list is variable length; ask with room for a typical shell tree and grow
            // once if the kernel says there are more.
            for (var capacity = 32; capacity <= 512; capacity *= 4)
            {
                var size = (2 * sizeof(uint)) + (capacity * IntPtr.Size);
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!QueryInformationJobObject(_job, JobObjectBasicProcessIdList, buffer, size, IntPtr.Zero))
                    {
                        if (Marshal.GetLastWin32Error() == ERROR_MORE_DATA && capacity < 512)
                            continue; // buffer was too small for the whole tree
                        return [];
                    }
                    var assigned = (int)(uint)Marshal.ReadInt32(buffer);
                    var returned = (int)(uint)Marshal.ReadInt32(buffer, sizeof(uint));
                    if (returned < assigned && assigned <= 512)
                        continue; // buffer was too small for the whole tree
                    var ids = new List<int>(returned);
                    for (var i = 0; i < returned; i++)
                    {
                        var value = Marshal.ReadIntPtr(buffer, (2 * sizeof(uint)) + (i * IntPtr.Size));
                        ids.Add((int)value);
                    }
                    return ids;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            return [];
        }
    }

    private readonly object _jobGate = new();

    // One shared IOCP + blocked kernel listener thread serves every live local shell:
    // zero polling timers and zero wakeups while shells sit idle.
    private static readonly object s_jobMonitorGate = new();
    private static readonly Dictionary<nuint, LocalTerminalSession> s_jobSessions = [];
    private static IntPtr s_jobIocp;
    private static Thread? s_jobMonitorThread;
    private static nuint s_nextJobKey;

    private bool TryAttachJobCompletionPort(IntPtr job)
    {
        lock (s_jobMonitorGate)
        {
            if (s_jobIocp == IntPtr.Zero)
            {
                var iocp = CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1);
                if (iocp == IntPtr.Zero)
                    return false;
                s_jobIocp = iocp;
                s_jobMonitorThread = new Thread(JobMonitorLoop)
                {
                    IsBackground = true,
                    Name = "conpty-job-monitor",
                };
                s_jobMonitorThread.Start();
            }

            var key = ++s_nextJobKey;
            if (key == 0)
                key = ++s_nextJobKey;
            var port = new JOBOBJECT_ASSOCIATE_COMPLETION_PORT
            {
                CompletionKey = (IntPtr)key,
                CompletionPort = s_jobIocp,
            };
            if (!SetInformationJobObject(job, JobObjectAssociateCompletionPortInformation,
                    ref port, Marshal.SizeOf<JOBOBJECT_ASSOCIATE_COMPLETION_PORT>()))
                return false;

            _jobCompletionKey = key;
            s_jobSessions[key] = this;
            return true;
        }
    }

    private void DetachJobCompletionPort()
    {
        lock (s_jobMonitorGate)
        {
            if (_jobCompletionKey != 0)
            {
                s_jobSessions.Remove(_jobCompletionKey);
                _jobCompletionKey = 0;
            }
        }
    }

    private static void JobMonitorLoop()
    {
        while (true)
        {
            if (!GetQueuedCompletionStatus(s_jobIocp, out var message, out var key, out _, INFINITE))
                continue;
            if (message is not (JOB_OBJECT_MSG_NEW_PROCESS or JOB_OBJECT_MSG_EXIT_PROCESS or JOB_OBJECT_MSG_ABNORMAL_EXIT_PROCESS))
                continue;

            LocalTerminalSession? session;
            lock (s_jobMonitorGate)
                s_jobSessions.TryGetValue(key, out session);
            if (session is null || session._lifecycle.IsStopped)
                continue;
            try
            {
                session.JobProcessesChanged?.Invoke();
            }
            catch (Exception ex)
            {
                TraceHook?.Invoke($"job monitor callback: {ex.Message}");
            }
        }
    }

    /// <summary>Kills the process tree without raising <see cref="Exited"/> (a user-initiated
    /// stop is reported by the caller). Idempotent; also the Dispose path.</summary>
    public void Stop()
    {
        if (!_lifecycle.BeginStop(out var previous))
            return;
        // Start is still building on another thread. It is quick and never blocks on the
        // shell, so rather than tear handles out from under it, it finds the stop when it
        // tries to publish and cleans up itself.
        if (previous == BackendLifecycleState.Connecting)
            return;
        Cleanup();
    }

    private void Cleanup()
    {
        // Order: kill the tree, close the console (conhost exits), then release the pipes.
        lock (_jobGate)
        {
            if (_job != IntPtr.Zero)
                TerminateJobObject(_job, 1);
            // Also terminate the shell if job creation/assignment failed during launch.
            if (_process is { IsClosed: false } process)
            {
                try { TerminateProcess(process, 1); } catch (ObjectDisposedException) { }
            }
        }
        CloseConsole();
        lock (_writeGate)
        {
            try { _inputStream?.Dispose(); } catch (IOException) { }
            _inputStream = null;
        }
        _inputWrite?.Dispose();
        _inputWrite = null;
        _outputRead?.Dispose(); // unblocks the reader thread
        _outputRead = null;
        DetachJobCompletionPort();
        lock (_jobGate)
        {
            if (_job != IntPtr.Zero)
            {
                CloseHandle(_job);
                _job = IntPtr.Zero;
            }
        }
        // Dispose releases ownership, not a waiter's or cwd reader's pinned reference.
        // The last user closes the native handle without making Stop wait for the thread.
        _process?.Dispose();
    }

    public void Dispose() => Stop();

    // ---- command line and environment ----

    /// <summary>Standard Windows argument quoting (CommandLineToArgvW rules).</summary>
    internal static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '"']) < 0)
            return argument;
        var sb = new StringBuilder(argument.Length + 2).Append('"');
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }
            sb.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        return sb.Append('\\', backslashes * 2).Append('"').ToString();
    }

    // Sideloaded conpty.dll + OpenConsole.exe (Microsoft.Windows.Console.ConPTY) runs in
    // full passthrough mode and forwards DA1 queries and inbound OSC replies (OSC 7501,
    // OSC 11, OSC 52) verbatim. Only use it when OpenConsole.exe is actually present beside
    // conpty.dll — otherwise conpty.dll silently falls back to inbox conhost.exe.
    private static readonly Lazy<bool> s_sideloadedConPty = new(ProbeSideloadedConPty);

    private static bool ProbeSideloadedConPty()
    {
        if (!NativeLibrary.TryLoad("conpty.dll", typeof(LocalTerminalSession).Assembly, searchPath: null, out var handle))
            return false;

        if (HasOpenConsoleBeside(handle))
            return true;

        NativeLibrary.Free(handle);
        return false;
    }

    private static bool HasOpenConsoleBeside(IntPtr moduleHandle)
    {
        var buffer = new char[1024];
        var length = GetModuleFileNameW(moduleHandle, buffer, (uint)buffer.Length);
        if (length == 0 || length >= buffer.Length)
            return false;
        var directory = Path.GetDirectoryName(new string(buffer, 0, (int)length));
        if (string.IsNullOrEmpty(directory))
            return false;

        var archDir = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => null,
        };
        if (archDir is not null && File.Exists(Path.Combine(directory, archDir, "OpenConsole.exe")))
            return true;
        return File.Exists(Path.Combine(directory, "OpenConsole.exe"));
    }

    private static int CreateConsole(
        COORD size, SafeFileHandle inputRead, SafeFileHandle outputWrite,
        out IntPtr console, out bool sideloaded)
    {
        if (s_sideloadedConPty.Value)
        {
            var hr = ConptyCreatePseudoConsole(size, inputRead, outputWrite, PSEUDOCONSOLE_GLYPH_WIDTH_GRAPHEMES, out console);
            if (hr != 0)
                hr = ConptyCreatePseudoConsole(size, inputRead, outputWrite, 0, out console);
            if (hr == 0)
            {
                sideloaded = true;
                return 0;
            }
            TraceHook?.Invoke($"sideloaded conpty create failed (0x{hr:x8}); falling back to inbox conpty");
        }
        sideloaded = false;
        return CreatePseudoConsole(size, inputRead, outputWrite, 0, out console);
    }

    // Inbox Windows ConPTY strips OSC sequences on its VT input pipe, so local CLIs
    // that probe `OSC 7501 ; ?` never receive libghostty-vt's reply. Sideloaded
    // OpenConsole.exe passes OSC replies through natively; these defaults apply only
    // when falling back to inbox ConPTY, and any user or profile value still wins.
    internal static readonly IReadOnlyList<(string Name, string Value)> ConPtyProgramStatusDefaults =
    [
        ("AGY_CLI_OSC7501", "on"),
        ("PI_PROGRAM_STATUS", "1"),
        ("QODER_PROGRAM_STATUS", "1"),
    ];

    /// <summary>Inherited environment plus optional inbox-ConPTY OSC 7501 defaults and the
    /// profile's overrides (empty value = remove). Integration changes are applied afterwards
    /// so generated empty values survive.</summary>
    internal static IReadOnlyDictionary<string, string> MergeEnvironment(
        IReadOnlyDictionary<string, string>? overrides,
        IReadOnlyDictionary<string, string>? inherited = null,
        bool includeInboxOsc7501Defaults = false)
    {
        var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (inherited is not null)
        {
            foreach (var (key, value) in inherited)
            {
                if (key.Length > 0)
                    merged[key] = value ?? "";
            }
        }
        else
        {
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && key.Length > 0)
                    merged[key] = entry.Value as string ?? "";
            }
        }
        if (includeInboxOsc7501Defaults)
        {
            foreach (var (name, value) in ConPtyProgramStatusDefaults)
                merged.TryAdd(name, value);
        }
        foreach (var (key, value) in overrides ?? new Dictionary<string, string>())
        {
            if (string.IsNullOrWhiteSpace(key))
                continue;
            if (string.IsNullOrEmpty(value))
                merged.Remove(key.Trim());
            else
                merged[key.Trim()] = Environment.ExpandEnvironmentVariables(value);
        }

        return merged;
    }

    private static IntPtr SerializeEnvironment(IReadOnlyDictionary<string, string> environment)
    {
        var block = new StringBuilder();
        foreach (var (key, value) in environment.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            block.Append(key).Append('=').Append(value).Append('\0');
        // StringToHGlobalUni appends the final terminator, completing the double null.
        return Marshal.StringToHGlobalUni(block.ToString());
    }

    // ---- interop ----

    private const uint PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
    private const uint PSEUDOCONSOLE_GLYPH_WIDTH_GRAPHEMES = 0x08;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint NORMAL_PRIORITY_CLASS = 0x00000020;
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private const int JobObjectExtendedLimitInformation = 9;
    private const int JobObjectAssociateCompletionPortInformation = 7;
    private const int JobObjectBasicProcessIdList = 3;
    private const int ERROR_MORE_DATA = 234;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const uint JOB_OBJECT_MSG_NEW_PROCESS = 6;
    private const uint JOB_OBJECT_MSG_EXIT_PROCESS = 7;
    private const uint JOB_OBJECT_MSG_ABNORMAL_EXIT_PROCESS = 8;
    private const uint INFINITE = 0xFFFFFFFF;
    private const int ProcessBasicInformation = 0;
    private const int PebProcessParametersOffset = 0x20;
    private const int ProcessParametersCurrentDirectoryOffset = 0x38;
    private const int UnicodeString64Size = 16;
    private const int UnicodeString64BufferOffset = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr Reserved3;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle, int processInformationClass,
        out PROCESS_BASIC_INFORMATION processInformation, int processInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        IntPtr process, IntPtr baseAddress, [Out] byte[] buffer, int size, out nuint bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(
        out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, int nSize);

    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(
        COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll")]
    private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("conpty.dll")]
    private static extern int ConptyCreatePseudoConsole(
        COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("conpty.dll")]
    private static extern int ConptyResizePseudoConsole(IntPtr hPC, COORD size);

    [DllImport("conpty.dll")]
    private static extern void ConptyClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileNameW(IntPtr hModule, [Out] char[] lpFilename, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue,
        IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment,
        string? lpCurrentDirectory, ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_ASSOCIATE_COMPLETION_PORT
    {
        public IntPtr CompletionKey;
        public IntPtr CompletionPort;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob, int jobObjectInfoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
        int cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob, int jobObjectInfoClass, ref JOBOBJECT_ASSOCIATE_COMPLETION_PORT lpJobObjectInfo,
        int cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateIoCompletionPort(
        IntPtr fileHandle, IntPtr existingCompletionPort, UIntPtr completionKey, uint numberOfConcurrentThreads);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetQueuedCompletionStatus(
        IntPtr completionPort, out uint lpNumberOfBytesTransferred, out nuint lpCompletionKey,
        out IntPtr lpOverlapped, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(
        IntPtr hJob, int jobObjectInfoClass, IntPtr lpJobObjectInfo, int cbJobObjectInfoLength,
        IntPtr lpReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, SafeProcessHandle hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
