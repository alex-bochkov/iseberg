using System.Management.Automation;

namespace Iseberg.Core;

/// <summary>Bounded metadata for error navigation. Never retain the ErrorRecord, target object, or source line.</summary>
public sealed record ExecutionError(string Id, ErrorCategory Category, string? ScriptPath, int Line, int Column)
{
    public static ExecutionError From(ErrorRecord error)
    {
        var info = error.InvocationInfo;
        var id = error.FullyQualifiedErrorId;
        // A bare throw can set FullyQualifiedErrorId to the entire exception message.
        if (string.IsNullOrEmpty(id) || id == error.Exception?.Message || id.Length > 200 || id.Any(char.IsControl))
            id = error.Exception?.GetType().Name ?? error.CategoryInfo.Category.ToString();
        return new(id, error.CategoryInfo.Category, info?.ScriptName,
            Math.Max(0, info?.ScriptLineNumber ?? 0), Math.Max(0, info?.OffsetInLine ?? 0));
    }

    // Error IDs, exception messages, machine names, filenames and source code can all contain user data.
    public string RedactedSummary()
    {
        var summary = $"PowerShell {PSVersionInfo.PSVersion} | {Category}";
        return Line <= 0 ? summary : summary + $" | line {Line}" + (Column > 0 ? $", column {Column}" : "");
    }
}

public sealed partial class PowerShellSession
{
    /// <summary>True while a host prompt, credential request, command dialog or blocking grid awaits a reply.</summary>
    public bool IsWaitingForInput =>
        Volatile.Read(ref pendingInput)?.Response.Task.IsCompleted == false ||
        Volatile.Read(ref pendingCredential)?.Response.Task.IsCompleted == false ||
        Volatile.Read(ref pendingShowCommand)?.Response.Task.IsCompleted == false ||
        Volatile.Read(ref pendingCommandError)?.Response.Task.IsCompleted == false ||
        Volatile.Read(ref pendingGrid) is { Wait: true, Response.Task.IsCompleted: false };
}
