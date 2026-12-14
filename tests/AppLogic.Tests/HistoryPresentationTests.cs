using Resesh.App.ViewModels;
using Resesh.Core.History;

namespace Resesh.AppLogic.Tests;

public sealed class HistoryPresentationTests
{
    [Fact]
    public void PickedDateOverridesRelativeRangeAndRetainsSessionNames()
    {
        var day = new DateTimeOffset(new DateTime(2026, 7, 1));
        var id = Guid.NewGuid();
        var names = new Dictionary<Guid, string> { [id] = "renamed" };
        var query = HistoryPresentation.Query("host:renamed", id, 1, 3, day, false, names, day.AddDays(30));
        Assert.Equal(day, query.Since);
        Assert.Equal(day.AddDays(1), query.Until);
        Assert.Equal(CommandHistoryStatus.Failed, query.Status);
        Assert.Same(names, query.SessionNames);
        Assert.Equal(id, query.SessionId);
        Assert.False(query.SearchOutput);
    }

    [Fact]
    public void RefreshKeepsTheCommandOrSkipsTheDayHeaderAfterDeletion()
    {
        string?[] rows = [null, "new", null, "old"];
        Assert.Equal(1, HistoryPresentation.Selection(rows, id => id, "new", 3));
        Assert.Equal(3, HistoryPresentation.Selection(rows, id => id, "gone", 2));
        Assert.Equal(3, HistoryPresentation.Selection(rows, id => id, "gone", 9));
        Assert.Equal(1, HistoryPresentation.Selection(rows, id => id, null, -1));
        Assert.Equal("a   b", HistoryPresentation.OneLine("a\r\n\tb"));
    }
}
