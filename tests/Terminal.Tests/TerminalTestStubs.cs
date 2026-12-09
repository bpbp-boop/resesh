namespace Resesh.Terminal;

/// <summary>Minimal WinUI-free stub so TerminalRenderer compiles headless in Terminal.Tests.</summary>
internal static class TerminalSurface
{
    public static Action<string>? TraceHook { get; set; }
}
