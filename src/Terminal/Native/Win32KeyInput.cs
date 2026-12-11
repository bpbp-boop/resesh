namespace Resesh.Terminal.Native;

/// <summary>Key press metadata kept until the matching KeyUp so win32-input-mode releases
/// repeat the press's scan code, extended flag and character (matching conhost).</summary>
internal readonly record struct Win32PressedKey(
    ushort VirtualKey,
    ushort ScanCode,
    bool Extended,
    bool HasUnicodeChar,
    ushort UnicodeChar,
    string Utf8,
    uint UnshiftedCodepoint);

/// <summary>Physical key identity for win32-input-mode press/release pairing: distinguishes
/// keys that share a virtual key code, such as main vs keypad Enter (Extended) and left vs
/// right Shift (ScanCode).</summary>
internal readonly record struct Win32KeyId(ushort VirtualKey, ushort ScanCode, bool Extended);

/// <summary>
/// Tracks live win32-input-mode (mode 9001) key state for one terminal surface: which physical
/// keys were sent as presses (so KeyUp only releases keys the terminal actually received, never
/// app shortcuts, consumed Escape cancellations, or focus-switch keys) and whether a dead key
/// is pending composition through the hidden TextBox.
/// </summary>
internal sealed class Win32KeyInput
{
    private readonly Dictionary<Win32KeyId, Win32PressedKey> _pressed = [];

    public bool PendingDeadKey { get; private set; }

    public void NoteDeadKey() => PendingDeadKey = true;

    public bool ConsumePendingDeadKey()
    {
        if (!PendingDeadKey)
            return false;
        PendingDeadKey = false;
        return true;
    }

    public void RecordPress(Win32PressedKey key) =>
        _pressed[new Win32KeyId(key.VirtualKey, key.ScanCode, key.Extended)] = key;

    public bool TryRelease(ushort virtualKey, ushort scanCode, bool extended, out Win32PressedKey key)
    {
        if (_pressed.Remove(new Win32KeyId(virtualKey, scanCode, extended), out key))
            return true;
        // Synthetic KeyUp events may omit the scan code; fall back to the same (VK, Extended) pair.
        if (scanCode == 0)
        {
            foreach (var id in _pressed.Keys)
            {
                if (id.VirtualKey == virtualKey && id.Extended == extended)
                    return _pressed.Remove(id, out key);
            }
        }
        key = default;
        return false;
    }

    /// <summary>Returns every key still held down and clears all state (focus loss, input lock).</summary>
    public Win32PressedKey[] DrainAll()
    {
        PendingDeadKey = false;
        if (_pressed.Count == 0)
            return [];
        var keys = new Win32PressedKey[_pressed.Count];
        _pressed.Values.CopyTo(keys, 0);
        _pressed.Clear();
        return keys;
    }

    public void Clear()
    {
        _pressed.Clear();
        PendingDeadKey = false;
    }

    /// <summary>Builds libghostty-vt's GhosttyMods bitmask with side and lock bits so win32
    /// records carry accurate LEFT/RIGHT_CTRL, LEFT/RIGHT_ALT, CAPS_LOCK and NUM_LOCK flags.</summary>
    public static int BuildMods(
        bool shift, bool rightShift,
        bool control, bool rightControl,
        bool alt, bool rightAlt,
        bool super, bool rightSuper,
        bool capsLock, bool numLock)
    {
        var mods = 0;
        if (shift)
        {
            mods |= GhosttyNative.ModShift;
            if (rightShift) mods |= GhosttyNative.ModShiftSide;
        }
        if (control)
        {
            mods |= GhosttyNative.ModCtrl;
            if (rightControl) mods |= GhosttyNative.ModCtrlSide;
        }
        if (alt)
        {
            mods |= GhosttyNative.ModAlt;
            if (rightAlt) mods |= GhosttyNative.ModAltSide;
        }
        if (super)
        {
            mods |= GhosttyNative.ModSuper;
            if (rightSuper) mods |= GhosttyNative.ModSuperSide;
        }
        if (capsLock) mods |= GhosttyNative.ModCapsLock;
        if (numLock) mods |= GhosttyNative.ModNumLock;
        return mods;
    }

    /// <summary>
    /// Resolves the UTF-16 character and printable UTF-8 text for a win32-input-mode record.
    /// Plain Alt chords (not AltGr) take <paramref name="shiftOnlyText"/> because ToUnicodeEx with
    /// VK_MENU down returns empty while Windows WM_SYSCHAR carries the key's shifted character.
    /// C0 controls and DEL are never placed in <c>Utf8</c> (libghostty-vt forbids control bytes
    /// in key event text), though they stay in <c>UnicodeChar</c> as conhost reports them.
    /// </summary>
    public static (bool HasUnicodeChar, ushort UnicodeChar, string Utf8) ResolveUnicodeChar(
        string? typedCharacters, string shiftOnlyText, bool control, bool alt)
    {
        if (alt && !control)
        {
            if (shiftOnlyText.Length == 0)
                return (true, 0, "");
            var ch = shiftOnlyText[0];
            return (true, ch, IsPrintable(ch) ? shiftOnlyText : "");
        }
        if (typedCharacters is null)
            return (false, 0, "");
        if (typedCharacters.Length == 0)
            return (true, 0, "");
        var typed = typedCharacters[0];
        return (true, typed, IsPrintable(typed) ? typedCharacters : "");
    }

    private static bool IsPrintable(char ch) => ch >= 0x20 && ch != 0x7F;
}
