using System.Runtime.InteropServices;

namespace Resesh.Terminal.Native;

internal static unsafe partial class KeyboardLayout
{
    [LibraryImport("user32.dll")] private static partial short GetKeyState(int virtualKey);
    [LibraryImport("user32.dll")] private static partial IntPtr GetKeyboardLayout(uint thread);
    [LibraryImport("user32.dll")]
    private static partial int ToUnicodeEx(uint virtualKey, uint scanCode, byte* keyState, char* buffer, int capacity,
        uint flags, IntPtr layout);

    public static bool Down(int virtualKey) => (GetKeyState(virtualKey) & 0x8000) != 0;
    public static bool Toggled(int virtualKey) => (GetKeyState(virtualKey) & 1) != 0;

    public static int CurrentKeyMods(bool shift, bool control, bool alt) =>
        Win32KeyInput.BuildMods(
            shift, rightShift: Down(0xA1) && !Down(0xA0),
            control, rightControl: Down(0xA3) && !Down(0xA2),
            alt, rightAlt: Down(0xA5) && !Down(0xA4),
            super: Down(0x5B) || Down(0x5C), rightSuper: Down(0x5C) && !Down(0x5B),
            capsLock: Toggled(0x14),
            numLock: Toggled(0x90));

    /// <summary>The text a key types in the current layout with only Shift and Caps Lock
    /// applied (so Ctrl/Alt chords can still be encoded as the character they modify).
    /// Dead keys and unmapped keys return an empty string.</summary>
    public static string TextFor(uint virtualKey, uint scanCode, bool shift)
    {
        var state = stackalloc byte[256];
        if (shift) { state[0x10] = 0x80; state[0xA0] = 0x80; }
        state[0x14] = (byte)(GetKeyState(0x14) & 1);
        var buffer = stackalloc char[8];
        // Flag 4: do not change the keyboard state (keeps pending dead keys intact).
        var n = ToUnicodeEx(virtualKey, scanCode, state, buffer, 8, 4, GetKeyboardLayout(0));
        return n > 0 ? new string(buffer, 0, n) : string.Empty;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetKeyboardState(byte* keyState);

    /// <summary>What the key's WM_CHAR will carry, from the full keyboard state (Ctrl and Alt
    /// included, as TranslateMessage sees them); null for a dead key or an unreadable state.</summary>
    public static string? CharactersTypedBy(uint virtualKey, uint scanCode)
    {
        var state = stackalloc byte[256];
        if (!GetKeyboardState(state))
            return null;
        var buffer = stackalloc char[8];
        var n = ToUnicodeEx(virtualKey, scanCode, state, buffer, 8, 4, GetKeyboardLayout(0));
        return n >= 0 ? new string(buffer, 0, n) : null;
    }
}
