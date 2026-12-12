using Resesh.Terminal.Native;

namespace Resesh.Terminal.Tests;

public sealed class Win32KeyInputTests
{
    [Fact]
    public void BuildMods_SetsSideBitsOnlyWhenModifierIsActive()
    {
        Assert.Equal(0, Win32KeyInput.BuildMods(false, true, false, true, false, true, false, true, false, false));

        // AltGr = Left Ctrl + Right Alt.
        var altGr = Win32KeyInput.BuildMods(
            shift: false, rightShift: false,
            control: true, rightControl: false,
            alt: true, rightAlt: true,
            super: false, rightSuper: false,
            capsLock: false, numLock: false);
        Assert.Equal(GhosttyNative.ModCtrl | GhosttyNative.ModAlt | GhosttyNative.ModAltSide, altGr);

        var locks = Win32KeyInput.BuildMods(
            shift: true, rightShift: true,
            control: false, rightControl: false,
            alt: false, rightAlt: false,
            super: true, rightSuper: true,
            capsLock: true, numLock: true);
        Assert.Equal(
            GhosttyNative.ModShift | GhosttyNative.ModShiftSide
            | GhosttyNative.ModSuper | GhosttyNative.ModSuperSide
            | GhosttyNative.ModCapsLock | GhosttyNative.ModNumLock,
            locks);
    }

    [Fact]
    public void ResolveUnicodeChar_HandlesPlainAltCtrlAltGrControlsAndSurrogates()
    {
        Assert.Equal((true, (ushort)'a', "a"), Win32KeyInput.ResolveUnicodeChar("a", "a", control: false, alt: false));
        Assert.Equal((true, (ushort)'A', "A"), Win32KeyInput.ResolveUnicodeChar("A", "A", control: false, alt: false));

        // Ctrl+C / Ctrl+Enter / Ctrl+Backspace keep their Windows uChar but emit empty UTF-8 text.
        Assert.Equal((true, (ushort)0x03, ""), Win32KeyInput.ResolveUnicodeChar("\x03", "c", control: true, alt: false));
        Assert.Equal((true, (ushort)0x0A, ""), Win32KeyInput.ResolveUnicodeChar("\n", "\r", control: true, alt: false));
        Assert.Equal((true, (ushort)0x7F, ""), Win32KeyInput.ResolveUnicodeChar("\x7F", "\b", control: true, alt: false));
        Assert.Equal((true, (ushort)' ', " "), Win32KeyInput.ResolveUnicodeChar(" ", " ", control: true, alt: false));

        // Plain Alt uses shiftOnlyText (matching WM_SYSCHAR) since ToUnicodeEx with VK_MENU returns empty.
        Assert.Equal((true, (ushort)'a', "a"), Win32KeyInput.ResolveUnicodeChar("", "a", control: false, alt: true));
        Assert.Equal((true, (ushort)'\r', ""), Win32KeyInput.ResolveUnicodeChar("", "\r", control: false, alt: true));
        Assert.Equal((true, (ushort)0, ""), Win32KeyInput.ResolveUnicodeChar("", "", control: false, alt: true));

        // AltGr (Ctrl+RightAlt) uses typedCharacters directly.
        Assert.Equal((true, (ushort)'€', "€"), Win32KeyInput.ResolveUnicodeChar("€", "e", control: true, alt: true));

        // Non-BMP surrogate pair keeps full UTF-8 string and lead UTF-16 code unit.
        const string grin = "\U0001F600";
        Assert.Equal((true, (ushort)grin[0], grin), Win32KeyInput.ResolveUnicodeChar(grin, grin, control: false, alt: false));

        // Null typedCharacters (dead key / unreadable state) falls back to encoder heuristics.
        Assert.Equal((false, (ushort)0, ""), Win32KeyInput.ResolveUnicodeChar(null, "", control: false, alt: false));
    }

    [Fact]
    public void PressedKeys_ReleasesOnlyRecordedKeysAndDrainsOnFocusLoss()
    {
        var input = new Win32KeyInput();
        Assert.False(input.TryRelease('A', 0x1E, false, out _));

        var keyA = new Win32PressedKey('A', 0x1E, false, true, 'a', "a", 'a');
        var keyShift = new Win32PressedKey(0x10, 0x2A, false, true, 0, "", 0);
        input.RecordPress(keyA);
        input.RecordPress(keyShift);

        Assert.True(input.TryRelease('A', 0x1E, false, out var released));
        Assert.Equal(keyA, released);
        Assert.False(input.TryRelease('A', 0x1E, false, out _));

        // Focus loss drains still-held keys and resets dead-key state.
        input.NoteDeadKey();
        Assert.True(input.PendingDeadKey);
        var held = input.DrainAll();
        Assert.Equal([keyShift], held);
        Assert.False(input.PendingDeadKey);
        Assert.Empty(input.DrainAll());
    }

    [Fact]
    public void PressedKeys_TracksMainAndKeypadEnterAndLeftRightModifiersSeparately()
    {
        var input = new Win32KeyInput();
        var mainEnter = new Win32PressedKey(0x0D, 0x1C, false, true, '\r', "", '\r');
        var keypadEnter = new Win32PressedKey(0x0D, 0x1C, true, true, '\r', "", '\r');
        input.RecordPress(mainEnter);
        input.RecordPress(keypadEnter);

        Assert.True(input.TryRelease(0x0D, 0x1C, false, out var releasedMain));
        Assert.Equal(mainEnter, releasedMain);
        Assert.False(input.TryRelease(0x0D, 0x1C, false, out _));
        Assert.True(input.TryRelease(0x0D, 0x1C, true, out var releasedKeypad));
        Assert.Equal(keypadEnter, releasedKeypad);

        var leftShift = new Win32PressedKey(0x10, 0x2A, false, true, 0, "", 0);
        var rightShift = new Win32PressedKey(0x10, 0x36, false, true, 0, "", 0);
        input.RecordPress(leftShift);
        input.RecordPress(rightShift);

        Assert.True(input.TryRelease(0x10, 0x2A, false, out var releasedLeft));
        Assert.Equal(leftShift, releasedLeft);
        Assert.True(input.TryRelease(0x10, 0x36, false, out var releasedRight));
        Assert.Equal(rightShift, releasedRight);

        // Synthetic release with scanCode 0 matches by (VK, Extended).
        input.RecordPress(keypadEnter);
        Assert.False(input.TryRelease(0x0D, 0, false, out _));
        Assert.True(input.TryRelease(0x0D, 0, true, out var synthetic));
        Assert.Equal(keypadEnter, synthetic);
    }

    [Fact]
    public void DeadKey_ConsumesOnceAndClearsOnReset()
    {
        var input = new Win32KeyInput();
        Assert.False(input.ConsumePendingDeadKey());

        input.NoteDeadKey();
        Assert.True(input.PendingDeadKey);
        Assert.True(input.ConsumePendingDeadKey());
        Assert.False(input.PendingDeadKey);
        Assert.False(input.ConsumePendingDeadKey());

        input.NoteDeadKey();
        input.RecordPress(new Win32PressedKey('X', 0x2D, false, true, 'x', "x", 'x'));
        input.Clear();
        Assert.False(input.PendingDeadKey);
        Assert.False(input.TryRelease('X', 0x2D, false, out _));
    }
}
