namespace Resesh.Terminal.Tests;

internal sealed class WindowsNativeFactAttribute : FactAttribute
{
    public WindowsNativeFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Requires Windows native libraries.";
    }
}
