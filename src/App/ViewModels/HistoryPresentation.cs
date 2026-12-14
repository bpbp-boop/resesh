using System.Globalization;
using Resesh.Core.History;

namespace Resesh.App.ViewModels;

internal static class HistoryPresentation
{
    public static CommandHistoryQuery Query(string text, Guid? sessionId, int statusIndex,
        int timeIndex, DateTimeOffset? pickedDate, bool searchOutput,
        IReadOnlyDictionary<Guid, string> names, DateTimeOffset now)
    {
        // A picked day replaces the relative time range; the two are kept exclusive.
        DateTimeOffset? day = pickedDate is { } picked
            ? new DateTimeOffset(picked.LocalDateTime.Date)
            : null;
        return new CommandHistoryQuery
        {
            Text = text,
            SessionId = sessionId,
            Status = statusIndex switch
            {
                1 => CommandHistoryStatus.Failed,
                2 => CommandHistoryStatus.Succeeded,
                _ => CommandHistoryStatus.Any,
            },
            Until = day?.AddDays(1),
            Since = day ?? timeIndex switch
            {
                1 => now.AddHours(-1),
                2 => new DateTimeOffset(now.LocalDateTime.Date),
                3 => now.AddDays(-7),
                4 => now.AddDays(-30),
                _ => null,
            },
            SearchOutput = searchOutput,
            SessionNames = names,
        };
    }

    /// <summary>Keep the selected command across refreshes. If it was deleted, take
    /// the next command at that position, skipping day headers, or the last command.</summary>
    public static int Selection<T>(IReadOnlyList<T> rows, Func<T, string?> commandId, string? previousId, int previousIndex)
    {
        var fallback = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (commandId(rows[i]) is not { } id)
                continue;
            if (id == previousId)
                return i;
            if (fallback < previousIndex || fallback < 0)
                fallback = i;
        }
        return fallback;
    }

    public static string CountText(CommandHistoryResults results) => results.TotalMatches switch
        {
            0 => "",
            1 => "1 command",
            var total when total > results.Hits.Count =>
                $"Newest {results.Hits.Count:N0} of {total:N0} commands",
            var total => $"{total:N0} commands",
        };

    public static string OneLine(string text) => text.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');

    public static string DayLabel(DateTime date)
    {
        var today = DateTime.Today;
        if (date == today)
            return "Today";
        if (date == today.AddDays(-1))
            return "Yesterday";
        var format = date.Year == today.Year ? "dddd, d MMMM" : "dddd, d MMMM yyyy";
        return date.ToString(format, CultureInfo.CurrentCulture);
    }
}
