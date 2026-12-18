using Avalonia.Controls;
using Avalonia.Interactivity;
using Iseberg.Core;

namespace Iseberg;

public sealed partial class WorkbenchControl
{
    private SessionExecution.Snapshot renderedRun;
    private string? renderedState;

    private Task ExecuteEditorTextAsync(SessionModel session, ScriptTab file, string text, bool selection)
    {
        var offset = !selection ? 0 : ScriptEditor.SelectionLength > 0 ? ScriptEditor.SelectionStart :
            file.Document.GetLineByNumber(ScriptEditor.TextArea.Caret.Line).Offset;
        var origin = file.Document.GetLocation(offset);
        return session.Execution.RunEditorAsync(text,
            new(file.RecoveryId, file.Revision, file.File.Name, origin.Line, origin.Column));
    }

    private void RefreshExecutionDashboard()
    {
        if (windowClosed) return;
        foreach (var tab in Workbench.Sessions) tab.RefreshWaitingBadge();
        var session = displayedSession;
        var run = session?.Execution.Read() ?? default;
        var state = !run.Running ? run.Failure is null ? null : "ExecutionErrors" :
            session!.WaitingForInput ? "ExecutionWaiting" : session.Engine.State switch
            {
                SessionState.Debugging => "ExecutionPaused",
                SessionState.NestedPrompt => "ExecutionNested",
                _ => "ExecutionRunning"
            };

        // Source availability can change even when the pipeline is idle (edit, close or disconnect).
        if (run.Failure is not null) ExecutionJump.IsVisible = FindExecutionSource(session!, run) is not null;
        if (run.Running) ExecutionStop.IsEnabled = !closingInProgress;
        var newFailure = !ReferenceEquals(renderedRun.Failure, run.Failure);
        if (!newFailure && renderedRun == run && renderedState == state) return;
        renderedRun = run;
        renderedState = state;

        ExecutionDashboard.IsVisible = state is not null;
        ExecutionState.Text = state is null ? "" : UiText.Get(state);
        ExecutionTarget.Text = state is null ? "" :
            $"{run.Computer ?? UiText.Get("ExecutionLocal")} · {run.Script ?? UiText.Get("ExecutionCommand")}";
        ExecutionElapsed.Text = $"{run.Seconds / 3600:00}:{run.Seconds / 60 % 60:00}:{run.Seconds % 60:00}";
        ExecutionStop.IsVisible = run.Running;

        DisplayProgress(run.Current);
        ProgressContext.Text = run.Parent is { } parent
            ? parent.Activity + (parent.Percent < 0 ? "" : $" {parent.Percent}%") + " /"
            : run.ActivityCount > 1 ? $"+{run.ActivityCount - 1}" : "";
        ProgressPercent.Text = run.Current is { Percent: >= 0 } progress ? $"{progress.Percent}%" : "";

        ExecutionErrorPanel.IsVisible = run.Failure is not null;
        if (newFailure)
        {
            ExecutionCopy.Content = UiText.Get("ExecutionCopy");
            ExecutionFailure.Text = run.Failure is { } error ? DescribeExecutionFailure(error) : "";
        }
    }

    private static string DescribeExecutionFailure(ExecutionError error)
    {
        var description = $"{error.Category} · {error.Id}";
        if (!string.IsNullOrEmpty(error.ScriptPath)) description += " · " + error.ScriptPath.Split('\\', '/')[^1];
        if (error.Line > 0) description += " · " + string.Format(UiText.Get("ExecutionLocation"), error.Line, error.Column);
        return description;
    }

    // Error records can contain arbitrary paths. Only navigate inside an open document in this session.
    private ScriptTab? FindExecutionSource(SessionModel session, SessionExecution.Snapshot run)
    {
        if (!hostingOptions.ShowScriptPane || run.Failure is not { Line: > 0 } error ||
            run.Runspace != session.Engine.RunspaceId) return null;
        foreach (var tab in session.Files)
        {
            if (error.Line > tab.Document.LineCount) continue;
            if (!string.IsNullOrEmpty(error.ScriptPath))
            {
                if (!tab.File.IsDirty && FileInCurrentRunspace(session, tab) &&
                    SameScript(tab.File.Path, error.ScriptPath, tab.File.IsRemote)) return tab;
            }
            else if (run.Source is { } origin && tab.RecoveryId == origin.Document && tab.Revision == origin.Revision)
                return tab;
        }
        return null;
    }

    private void OnExecutionJump(object? sender, RoutedEventArgs e)
    {
        if (displayedSession is not { } session || renderedRun.Failure is not { } error ||
            !ReferenceEquals(error, session.Execution.Read().Failure) ||
            FindExecutionSource(session, renderedRun) is not { } file) return;
        session.SelectedFile = file;
        DisplayFile();
        var line = file.Document.GetLineByNumber(error.Line);
        var offset = line.Offset + Math.Clamp(error.Column - 1, 0, line.Length);
        foreach (var fold in (folding?.AllFoldings ?? []).Where(f => f.StartOffset < offset && f.EndOffset > offset))
            fold.IsFolded = false;
        ScriptEditor.TextArea.ClearSelection();
        ScriptEditor.CaretOffset = offset;
        ScriptEditor.ScrollTo(ScriptEditor.TextArea.Caret.Line, ScriptEditor.TextArea.Caret.Column);
        ScriptEditor.TextArea.Focus();
    }

    private async void OnExecutionCopy(object? sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        if (renderedRun.Failure is not { } error || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(error.RedactedSummary());
        if (ReferenceEquals(error, renderedRun.Failure)) ExecutionCopy.Content = UiText.Get("ExecutionCopied");
    });

    private void OnExecutionDismiss(object? sender, RoutedEventArgs e)
    {
        if (renderedRun.Failure is { } error) displayedSession?.Execution.Dismiss(error);
        RefreshExecutionDashboard();
    }
}
