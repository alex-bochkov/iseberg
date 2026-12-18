using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Iseberg.Core;
using System.Management.Automation;
using Xunit;

namespace Iseberg.Tests;

[Collection(PowerShellPolicyCollection.Name)]
public sealed class ExecutionDashboardTests
{
    [AvaloniaFact]
    public async Task CompletingAChildRestoresItsParentAcrossTabChangesAndStopClearsProgress()
    {
        var control = new WorkbenchControl(new() { EnableCommandsPane = false });
        var host = new Window { Content = control };
        try
        {
            host.Show();
            await control.InitializeAsync();
            var idle = control.Workbench.SelectedSession!;
            var active = await control.CreateSessionAsync();
            var panel = control.FindControl<Border>("ExecutionDashboard")!;
            var bar = control.FindControl<ProgressBar>("ScriptProgress")!;
            var execution = control.ExecuteAsync("""
                Write-Progress -Id 1 -Activity Parent -Status Working -PercentComplete 40
                Write-Progress -Id 2 -ParentId 1 -Activity Child -Status Working -PercentComplete 20
                Read-Host 'Continue'
                Write-Progress -Id 2 -Activity Child -Completed
                Start-Sleep -Seconds 30
                """);
            await WaitFor(() => host.OwnedWindows.Any() && active.WaitingForInput && bar.Value == 20);
            Assert.Equal("Waiting for input", control.FindControl<TextBlock>("ExecutionState")!.Text);
            Assert.Contains("Parent 40%", control.FindControl<TextBlock>("ProgressContext")!.Text);
            Assert.Contains("Local", control.FindControl<TextBlock>("ExecutionTarget")!.Text);
            host.OwnedWindows.Single().Close("ok");
            await WaitFor(() => !active.WaitingForInput && bar.Value == 40);
            control.SelectSession(idle);
            Assert.False(panel.IsVisible);
            control.SelectSession(active);
            Assert.True(panel.IsVisible);
            Assert.Equal(40, bar.Value);
            Assert.Equal("Parent - Working", control.FindControl<TextBlock>("ProgressText")!.Text);
            await WaitFor(() => control.FindControl<TextBlock>("ExecutionElapsed")!.Text != "00:00:00");
            control.FindControl<Button>("ExecutionStop")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(panel.IsVisible);
            Assert.False(control.FindControl<Border>("ProgressPanel")!.IsVisible);
            Assert.False(bar.IsIndeterminate);
            Assert.False(active.Engine.IsWaitingForInput);
        }
        finally { await control.DisposeAsync(); host.Close(); }
    }

    [AvaloniaFact]
    public async Task SelectionErrorsUseEditorCoordinatesAndOnlyNavigateInTheOriginalDocument()
    {
        var control = new WorkbenchControl(new() { EnableCommandsPane = false });
        var host = new Window { Content = control };
        try
        {
            host.Show();
            await control.InitializeAsync();
            var first = control.Workbench.SelectedSession!;
            const string prefix = "# header\n    ";
            const string statement = "throw 'private message'";
            var file = control.CreateDocument(prefix + statement);
            control.ScriptEditorView.Select(new(prefix.Length, statement.Length));
            await control.RunDocumentAsync(selection: true);
            var panel = control.FindControl<Grid>("ExecutionErrorPanel")!;
            var jump = control.FindControl<Button>("ExecutionJump")!;
            Assert.True(panel.IsVisible);
            var failure = control.FindControl<TextBlock>("ExecutionFailure")!.Text;
            Assert.Contains("Line 2, column 5", failure);
            Assert.DoesNotContain("private message", failure);
            await control.CreateSessionAsync();
            Assert.False(panel.IsVisible);
            control.SelectSession(first);
            control.CreateDocument("# other");
            Assert.True(jump.IsVisible);
            jump.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Same(file.Document, control.ScriptEditorView.Document);
            Assert.Equal(prefix.Length, control.ScriptEditorView.CaretOffset);
            file.Document.Insert(0, "\n");
            await WaitFor(() => !jump.IsVisible);
            control.FindControl<Button>("ExecutionDismiss")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(panel.IsVisible);
            Assert.False(control.FindControl<Border>("ExecutionDashboard")!.IsVisible);
        }
        finally { await control.DisposeAsync(); host.Close(); }
    }

    [Fact]
    public async Task WaitingFlagTracksCredentialsCommandDialogsAndOnlyBlockingGrids()
    {
        await using var session = new PowerShellSession();
        var observed = new List<string>();
        session.GridViewRequested += request =>
        {
            observed.Add($"grid: {session.IsWaitingForInput}");
            request.Response.TrySetResult([]);
        };
        session.ShowCommandRequested += request =>
        {
            observed.Add($"command: {session.IsWaitingForInput}");
            request.Response.TrySetResult("Write-Error 'test popup'");
        };
        session.CommandErrorRequested += request =>
        {
            observed.Add($"popup: {session.IsWaitingForInput}");
            request.Response.TrySetResult();
        };
        session.CredentialRequested += request =>
        {
            observed.Add($"credential: {session.IsWaitingForInput}");
            request.Response.TrySetCanceled();
        };
        await session.InitializeAsync();
        await session.ExecuteAsync("""
            1,2 | Out-GridView
            1,2 | Out-GridView -PassThru
            Show-Command Get-Process -ErrorPopup
            Get-Credential -UserName 'sample' -Message 'test'
            """).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("grid: False, grid: True, command: True, popup: True, credential: True", string.Join(", ", observed));
        Assert.False(session.IsWaitingForInput);
    }

    [Fact]
    public void RedactedCopyContainsOnlyVersionCategoryAndCoordinates()
    {
        var error = new ExecutionError("sensitive-id", ErrorCategory.InvalidArgument,
            @"C:\Users\private\confidential.ps1", 42, 7);
        Assert.Equal($"PowerShell {PSVersionInfo.PSVersion} | InvalidArgument | line 42, column 7", error.RedactedSummary());
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(condition());
    }
}
