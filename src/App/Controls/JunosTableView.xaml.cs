using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Resesh.Core.History;

namespace Resesh.App.Controls;

public sealed record JunosDisplayRow(string Name, string Attribute, string State, string Flaps,
    string Details, int DetailsColumn, string Change, Brush? Dot)
{
    public Visibility ChangeVisibility => Change.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public string Description => $"{Name} {Attribute} {State} {Flaps} {Details} {Change}";
}

public sealed partial class JunosTableView : UserControl
{
    private List<JunosDisplayRow> _rows = [];

    public JunosTableView() => InitializeComponent();

    public void Clear()
    {
        Rows.ItemsSource = null;
        _rows = [];
        Filter.Text = "";
        Summary.Text = "";
    }

    public void Show(JunosTable table, JunosTable? previous = null)
    {
        Clear();
        var bgp = table.IsBgp;
        NameHeader.Text = bgp ? "Peer" : "Interface";
        AttributeHeader.Text = bgp ? "AS" : "Admin";
        StateHeader.Text = bgp ? "State" : "Link";
        FlapsHeader.Visibility = bgp ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(DetailsHeader, bgp ? 4 : 3);
        Grid.SetColumnSpan(DetailsHeader, bgp ? 1 : 2);
        DetailsHeader.Text = bgp ? "Last up/down" : "Protocol and address";
        AutomationProperties.SetName(Rows, bgp ? "BGP peers" : "Interfaces");
        var good = ThemeResources.Brush(this, "SessionStatusSuccessBrush");
        var bad = ThemeResources.Brush(this, "SessionStatusCriticalBrush");
        var neutral = ThemeResources.Brush(this, "SessionStatusNeutralBrush");

        JunosDisplayRow Display(JunosRow row, JunosRow? old, JunosChange change)
        {
            string Difference(Func<JunosRow, string> value)
            {
                var after = value(row);
                if (old is null || value(old) == after)
                    return after;
                var before = value(old);
                return $"{(before.Length > 0 ? before : "—")} → {(after.Length > 0 ? after : "—")}";
            }
            var dot = change == JunosChange.Removed || row.Admin == "down" ? neutral : row.IsUp ? good : bad;
            return new(row.Name, Difference(r => bgp ? r.AutonomousSystem : r.Admin), Difference(r => r.State),
                Difference(r => r.Flaps), bgp ? row.LastUpDown : Difference(r => r.Networks), bgp ? 4 : 3,
                change == JunosChange.Unchanged ? "" : change.ToString(), dot);
        }

        if (previous is null)
        {
            var down = table.Rows.Count(r => !r.IsUp);
            var noun = bgp ? "peer" : "interface";
            Summary.Text = $"{table.Rows.Count} {noun}{(table.Rows.Count == 1 ? "" : "s")} · {down} down";
            _rows = table.Rows.Select(row => Display(row, null, JunosChange.Unchanged)).ToList();
        }
        else
        {
            var changes = previous.CompareTo(table);
            Summary.Text = changes.Count == 0 ? "No peers" : string.Join("  ·  ", changes.GroupBy(c => c.Change)
                .OrderByDescending(g => g.Key).Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}"));
            _rows = changes.OrderBy(c => c.Change == JunosChange.Unchanged)
                .Select(c => Display(c.After ?? c.Before!, c.Before, c.Change)).ToList();
        }
        ApplyFilter();
    }

    private void Filter_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        var term = Filter.Text.Trim();
        var matches = term.Length == 0 ? _rows :
            _rows.Where(row => row.Description.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        Rows.ItemsSource = matches;
        Empty.Text = term.Length == 0 ? "No rows" : "No matching rows";
        Empty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (matches.Count > 0)
            Rows.ScrollIntoView(matches[0], ScrollIntoViewAlignment.Leading);
    }

    public void Step(int direction, bool changesOnly)
    {
        if (Rows.ItemsSource is not List<JunosDisplayRow> rows)
            return;
        var count = changesOnly ? rows.TakeWhile(row => row.Change.Length > 0).Count() : rows.Count;
        if (count == 0)
            return;
        var current = Rows.SelectedIndex;
        var next = current < 0 || current >= count ? (direction < 0 ? count - 1 : 0) : (current + direction + count) % count;
        Rows.SelectedIndex = next;
        Rows.ScrollIntoView(rows[next], ScrollIntoViewAlignment.Leading);
    }
}
