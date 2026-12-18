using System.Diagnostics;
using Iseberg.Core;

namespace Iseberg;

/// <summary>Pipeline callbacks update this per-tab state. The UI samples it on the existing output timer.</summary>
internal sealed class SessionExecution
{
    private const int MaxActivities = 512;
    private readonly object sync = new();
    private readonly PowerShellSession engine;
    private readonly Dictionary<(long Source, int Activity), LinkedListNode<ProgressUpdate>> active = [];
    private readonly LinkedList<ProgressUpdate> recent = [];
    private readonly AsyncLocal<EditorSource?> pendingSource = new();
    private EditorSource? source;
    private long? started;
    private long elapsed;
    private string? script;
    private string? computer;
    private Guid runspace;
    private ExecutionError? failure;

    internal sealed record EditorSource(Guid Document, long Revision, string Name, int Line, int Column);
    internal readonly record struct Snapshot(bool Running, long Seconds, string? Script, string? Computer, Guid Runspace,
        EditorSource? Source, ExecutionError? Failure, ProgressUpdate? Current, ProgressUpdate? Parent, int ActivityCount);

    public SessionExecution(PowerShellSession engine)
    {
        this.engine = engine;
        engine.StateChanged += OnStateChanged;
        engine.ProgressChanged += OnProgress;
        engine.ExecutionFailed += OnFailure;
    }

    // An async-local associates the captured source only with this invocation, even when a busy tab rejects it.
    public async Task RunEditorAsync(string text, EditorSource captured)
    {
        pendingSource.Value = captured;
        try { await engine.ExecuteAsync(text); }
        finally { pendingSource.Value = null; }
    }

    private void OnStateChanged(SessionState state)
    {
        lock (sync)
        {
            if (state == SessionState.Running && started is null)
            {
                started = Stopwatch.GetTimestamp();
                source = pendingSource.Value;
                script = source?.Name ?? engine.ExecutingFile?.Split('\\', '/')[^1];
                computer = engine.RemoteComputerName;
                runspace = engine.RunspaceId;
                failure = null;
            }
            if (state is SessionState.Ready or SessionState.Disposed)
            {
                if (started is { } start) elapsed = (long)Stopwatch.GetElapsedTime(start).TotalSeconds;
                started = null;
                // A pipeline can finish, fail or stop without sending Completed records.
                recent.Clear();
                active.Clear();
                if (state == SessionState.Disposed) failure = null;
            }
        }
    }

    private void OnFailure(ExecutionError error)
    {
        lock (sync)
        {
            if (started is null) return;
            if (source is { } origin && string.IsNullOrEmpty(error.ScriptPath) && error.Line > 0)
                error = error with
                {
                    Line = error.Line + origin.Line - 1,
                    Column = error.Line == 1 && error.Column > 0 ? error.Column + origin.Column - 1 : error.Column
                };
            failure = error;
        }
    }

    public void Dismiss(ExecutionError error)
    {
        lock (sync)
            if (ReferenceEquals(error, failure)) failure = null;
    }

    private void OnProgress(ProgressUpdate update)
    {
        lock (sync)
        {
            if (started is null) return;
            var key = (update.SourceId, update.ActivityId);
            // A script controls the text in every record. Retain at most one short line per field.
            var activity = ProgressLabel(update.Activity, 256);
            var status = ProgressLabel(update.Status, 512);
            if (activity != update.Activity || status != update.Status)
                update = update with { Activity = activity, Status = status };
            if (active.TryGetValue(key, out var node))
            {
                recent.Remove(node);
                if (update.Completed) { active.Remove(key); return; }
                node.Value = update;
                recent.AddLast(node);
                return;
            }
            if (update.Completed) return;
            if (active.Count == MaxActivities)
            {
                var oldest = recent.First!.Value;
                active.Remove((oldest.SourceId, oldest.ActivityId));
                recent.RemoveFirst();
            }
            active.Add(key, recent.AddLast(update));
        }
    }

    private static string ProgressLabel(string? text, int limit)
    {
        if (text is null) return "";
        if (text.Length > limit) text = text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)] + "…";
        return text.ReplaceLineEndings(" ");
    }

    public Snapshot Read()
    {
        lock (sync)
        {
            var current = recent.Last?.Value;
            ProgressUpdate? parent = null;
            if (current is { ParentActivityId: >= 0 } && current.ActivityId != current.ParentActivityId &&
                active.TryGetValue((current.SourceId, current.ParentActivityId), out var node))
                parent = node.Value;
            var seconds = started is { } start ? (long)Stopwatch.GetElapsedTime(start).TotalSeconds : elapsed;
            return new(started.HasValue, seconds, script, computer, runspace, source, failure, current, parent, active.Count);
        }
    }
}
