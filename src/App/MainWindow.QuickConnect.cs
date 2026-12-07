using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Resesh.App.Controls;
using Resesh.App.Dialogs;
using Resesh.App.Terminal;
using Resesh.App.ViewModels;
using Resesh.Core.Backup;
using Resesh.Core.Input;
using Resesh.Core.Layout;
using Resesh.Core.Models;
using Resesh.Core.Storage;
using Microsoft.UI.Windowing;
using Windows.Graphics;
using Windows.System;

namespace Resesh.App;

// Quick connect: the title-bar search box that matches saved sessions or connects ad hoc.
public sealed partial class MainWindow
{
    // ---- Quick connect ----

    private void QuickConnect_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        UpdateQuickConnectHint();
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
            return;
        var text = sender.Text.Trim();
        var items = new List<QuickConnectSuggestion>();
        if (QuickConnectTarget.TryParse(text, Environment.UserName, out var adhoc))
        {
            items.Add(new QuickConnectSuggestion
            {
                Display = adhoc.IsSerial
                    ? $"Open {SessionEndpoint.Format(adhoc)}"
                    : adhoc.IsTelnet
                    ? $"Connect to {SessionEndpoint.Format(adhoc, new() { ShowDefaultPort = true })} over telnet"
                    : $"Connect to {SessionEndpoint.Format(adhoc, new() { Username = adhoc.Username })}",
                Detail = adhoc.IsSerial ? "serial port" : adhoc.IsTelnet ? "new connection · unencrypted" : "new connection",
                Glyph = "\uE768",
                Session = adhoc,
            });
        }
        if (text.Length > 0)
        {
            items.AddRange(ViewModel.RankedMatches(text).Select(s => new QuickConnectSuggestion
            {
                Display = s.Name,
                Detail = SessionEndpoint.Format(s, new()
                {
                    Username = App.LoginUsername(s),
                    ShowProtocol = true,
                    LocalShell = LocalShellDisplay.FullPath,
                }),
                Glyph = s.IsLocal ? "\uE7F8" : "\uEDA2",
                Session = s,
            }));
        }
        sender.ItemsSource = items;
    }

    private void QuickConnect_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var target = (args.ChosenSuggestion as QuickConnectSuggestion)?.Session;
        if (target is null)
        {
            var text = args.QueryText.Trim();
            if (text.Length == 0)
                return;
            target = QuickConnectTarget.TryParse(text, Environment.UserName, out var adhoc)
                ? adhoc
                : ViewModel.RankedMatches(text).FirstOrDefault();
        }
        if (target is null)
            return;
        sender.IsSuggestionListOpen = false;
        sender.Text = "";
        sender.ItemsSource = null;
        ConnectSession(target);
    }

    private void QuickConnect_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            QuickConnectBox.IsSuggestionListOpen = false;
            QuickConnectBox.Text = "";
            QuickConnectBox.ItemsSource = null;
            FocusActiveTerminal();
            e.Handled = true;
        }
    }

    private void QuickConnect_FocusChanged(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Control { FocusState: FocusState.Pointer or FocusState.Keyboard }
            && QuickConnectHasFocus())
            CancelTerminalFocus();
        UpdateQuickConnectHint();
        CollapseQuickConnectIfIdle();
    }

    private void UpdateQuickConnectHint()
    {
        QuickConnectBox.PlaceholderText = QuickConnectHost.ActualWidth < 360
            ? "user@host" : "ssh user@host, telnet host, or search…";
        QuickConnectHint.Visibility =
            QuickConnectHost.ActualWidth >= 440 &&
            QuickConnectBox.Text.Length == 0 && QuickConnectBox.FocusState == FocusState.Unfocused
                ? Visibility.Visible
                : Visibility.Collapsed;
    }
}
