using System.Collections.Concurrent;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Iseberg.Core;
using Xunit;

namespace Iseberg.Tests;

[Collection(PowerShellPolicyCollection.Name)]
public sealed class GridViewTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("Out-GridView -PassThru")]
    [InlineData("ogv -OutputMode Multiple")]
    [InlineData(@"Microsoft.PowerShell.Utility\Out-GridView -OutputMode Single")]
    public async Task SelectionUsesOriginalObjectsAfterNumericSortAndFilter(string invocation)
    {
        await using var session = new PowerShellSession();
        var output = new ConcurrentQueue<OutputEntry>();
        session.Output += output.Enqueue;
        GridViewRequest? received = null;
        session.GridViewRequested += request =>
        {
            received = request;
            var view = request.Query("Site:\"New York\" active", 0);
            request.Response.TrySetResult(view.Take(1).Select(row => row.Index).ToArray());
        };
        await session.InitializeAsync();
        await session.ExecuteAsync($$"""
            $a = [pscustomobject]@{Id=14;Site='New York';State='Active'}
            $b = [pscustomobject]@{Id=2.5;Site='New York';State='Active'}
            $c = [pscustomobject]@{Id=1;Site='Chicago';State='Active'}
            $r = $a,$b,$c | {{invocation}} -Title Sample
            'same=' + [object]::ReferenceEquals($r,$b)
            """).WaitAsync(Timeout);
        Assert.NotNull(received);
        Assert.True(received.Wait);
        Assert.Equal("Sample", received.Title);
        Assert.Equal(3, received.Rows.Count);
        Assert.Equal([2, 1, 0], received.Query("", 0).Select(row => row.Index).ToArray());
        Assert.Contains(output, entry => entry.Kind == OutputKind.Output && entry.Text.Contains("same=True"));
        Assert.DoesNotContain(output, entry => entry.Kind == OutputKind.Error);
    }

    [Fact]
    public async Task DisplaySnapshotsAndCsvProtectSecretValuesAndSpreadsheetFormulas()
    {
        await using var session = new PowerShellSession();
        GridViewRequest? received = null;
        session.GridViewRequested += request => { received = request; request.Response.TrySetResult([]); };
        await session.InitializeAsync();
        await session.ExecuteAsync("""
            [pscustomobject]@{
                Name='a,"b"'
                Formula='  =123'
                '@heading'='@data'
                Number=-13
                Access_Token='never-save'
                Passphrase='never-save'
                Code=[securestring]::new()
                Account=[pscredential]::new('never-save',[securestring]::new())
                Nested=[pscustomobject]@{Password='never-save'}
            } | Out-GridView
            """).WaitAsync(Timeout);
        Assert.NotNull(received);
        Assert.False(received.Wait);
        Assert.Equal(GridViewOutputMode.None, received.OutputMode);
        Assert.Empty(received.Query("never-save"));
        await using var stream = new MemoryStream();
        await received.WriteCsvAsync(stream, received.Rows);
        var csv = Encoding.UTF8.GetString(stream.ToArray());
        Assert.DoesNotContain("never-save", csv);
        Assert.Contains("\"a,\"\"b\"\"\"", csv);
        Assert.Contains("\"'  =123\"", csv);
        Assert.Contains("\"'@heading\"", csv);
        Assert.Contains("\"'@data\"", csv);
        Assert.Contains("\"-13\"", csv);
        Assert.Equal(4, csv.Split("[redacted]").Length - 1);
    }

    [Fact]
    public async Task CollectionPassedDirectlyIsOneRowAndDuplicateObjectsAreIndependentRows()
    {
        await using var session = new PowerShellSession();
        var output = new ConcurrentQueue<OutputEntry>();
        session.Output += output.Enqueue;
        session.GridViewRequested += request => request.Response.TrySetResult(request.Rows.Select(row => row.Index).ToArray());
        await session.InitializeAsync();
        await session.ExecuteAsync("""
            $values = @(1,2)
            $answer = Out-GridView -InputObject $values -OutputMode Single
            'same=' + [object]::ReferenceEquals($answer,$values)
            $node = [pscustomobject]@{Id=123}
            $results = @($node,$node | Out-GridView -PassThru)
            'rows=' + $results.Count
            """).WaitAsync(Timeout);
        Assert.Contains(output, entry => entry.Kind == OutputKind.Output && entry.Text.Contains("same=True"));
        Assert.Contains(output, entry => entry.Kind == OutputKind.Output && entry.Text.Contains("rows=2"));
        Assert.DoesNotContain(output, entry => entry.Kind == OutputKind.Error);
    }

    [Fact]
    public async Task BoundsAndInvalidSelectionNeverEmitPartialResults()
    {
        await using var session = new PowerShellSession();
        var output = new ConcurrentQueue<OutputEntry>();
        int requests = 0;
        session.Output += output.Enqueue;
        session.GridViewRequested += request => { requests++; request.Response.TrySetResult([0, 2]); };
        await session.InitializeAsync();
        await session.ExecuteAsync("1..50001 | Out-GridView -PassThru").WaitAsync(Timeout);
        Assert.Equal(0, requests);
        Assert.Contains(output, entry => entry.Kind == OutputKind.Error && entry.Text.Contains("50,000"));
        await session.ExecuteAsync("1,2 | Out-GridView -PassThru").WaitAsync(Timeout);
        Assert.Equal(1, requests);
        Assert.Contains(output, entry => entry.Kind == OutputKind.Error && entry.Text.Contains("invalid selection"));
        Assert.DoesNotContain(output, entry => entry.Kind == OutputKind.Output && entry.Text.Trim() == "1");
        Assert.Equal(SessionState.Ready, session.State);
    }

    [AvaloniaFact]
    public async Task WorkbenchVirtualizesAndKeepsObjectIdentityOnSortAndFilter()
    {
        var app = new WorkbenchControl(new() { EnableCommandsPane = false });
        var owner = new Window { Content = app };
        owner.Show();
        try
        {
            await app.InitializeAsync();
            var session = app.Workbench.SelectedSession!;
            var execution = app.ExecuteAsync("""
                $source = @(1..2500 | ForEach-Object { [pscustomobject]@{Id=$_; Site=('North' + $_)} })
                $item = $source | Out-GridView -PassThru
                'returned=' + [object]::ReferenceEquals($item,$source[1])
                """);
            await Until(() => Find(owner) is not null);
            var grid = Find(owner)!;
            var rows = grid.FindControl<ListBox>("GridRows")!;
            Assert.Equal(2500, rows.ItemCount);
            await Until(() => rows.GetVisualDescendants().OfType<ListBoxItem>().Any());
            Assert.True(rows.GetVisualDescendants().OfType<ListBoxItem>().Count() < 2500);
            rows.Selection.SelectAll();
            Press(grid, "GridColumn0");
            Press(grid, "GridColumn0");
            await Until(() => Assert.IsType<GridViewRow>(rows.Items[0])[0] == "2500" && rows.Selection.Count == 2500);
            rows.Selection.Clear();
            rows.SelectedIndex = 2498;
            grid.FindControl<TextBox>("GridFilter")!.Text = "Site:North2";
            await Until(() => rows.ItemCount == 612 && rows.SelectedIndex == 611);
            Assert.Equal("2", Assert.IsType<GridViewRow>(rows.SelectedItem)[0]);
            Press(grid, "GridSubmit");
            await execution.WaitAsync(Timeout);
            Assert.Contains("returned=True", session.ConsoleDocument.Text);
        }
        finally { await app.DisposeAsync(); owner.Close(); }
    }

    [AvaloniaFact]
    public async Task ModelessViewReturnsImmediatelyWhileStopCancelsWaitAndReleasesSession()
    {
        var app = new WorkbenchControl(new() { EnableCommandsPane = false });
        var owner = new Window { Content = app };
        owner.Show();
        try
        {
            await app.InitializeAsync();
            var session = app.Workbench.SelectedSession!;
            await app.ExecuteAsync("1,2 | Out-GridView").WaitAsync(Timeout);
            var first = Assert.Single(owner.OwnedWindows.OfType<GridViewWindow>());
            Assert.Equal(SessionState.Ready, session.Engine.State);
            var execution = app.ExecuteAsync("$retained = 14; 1,2 | Out-GridView -Wait; $retained = 28");
            await Until(() => owner.OwnedWindows.OfType<GridViewWindow>().Count() == 2);
            Assert.False(execution.IsCompleted);
            await app.StopAsync().WaitAsync(Timeout);
            await execution.WaitAsync(Timeout);
            await Until(() => owner.OwnedWindows.OfType<GridViewWindow>().Count() == 1);
            Assert.Same(first, Find(owner));
            await app.ExecuteAsync("'retained=' + $retained");
            Assert.Contains("retained=14", session.ConsoleDocument.Text);
            await app.DisposeAsync();
            Assert.Null(Find(owner));
        }
        finally { await app.DisposeAsync(); owner.Close(); }
    }

    private static GridViewWindow? Find(Window owner) =>
        owner.OwnedWindows.OfType<GridViewWindow>().FirstOrDefault(w => w.IsVisible);

    private static void Press(Window window, string name) =>
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task Until(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!ready())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Grid did not reach the expected state.");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }
}
