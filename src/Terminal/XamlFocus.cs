using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace Resesh.Terminal;

/// <summary>Safe wrappers for WinUI focus queries whose <see cref="XamlRoot"/> parameter is
/// projected non-nullable by C#/WinRT even though <see cref="UIElement.XamlRoot"/> is null
/// before a window's content loads and after unload.</summary>
public static class XamlFocus
{
    /// <summary>Returns the currently focused element in <paramref name="xamlRoot"/>, or null
    /// when the root has not loaded or has been torn down.</summary>
    public static object? GetFocusedElement(XamlRoot? xamlRoot)
    {
        if (xamlRoot is null)
            return null;
#pragma warning disable RS0030 // the one place FocusManager.GetFocusedElement is wrapped
        return FocusManager.GetFocusedElement(xamlRoot);
#pragma warning restore RS0030
    }
}
