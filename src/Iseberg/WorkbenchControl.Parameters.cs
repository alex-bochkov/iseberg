using System.Text.Json;
using Avalonia.Threading;
using Iseberg.Core;

namespace Iseberg;

public sealed partial class WorkbenchControl
{
    private readonly Dictionary<string, ScriptParameterPresets> memoryPresets = [];

    /// <summary>Shows the parameter form for the selected saved local script, then runs it after confirmation.</summary>
    public Task RunWithParametersAsync()
    {
        VerifyInitialized();
        return RunScriptAsync(selection: false, withParameters: true);
    }

    private async Task<string?> PrepareScriptRunAsync(SessionModel session, ScriptTab file)
    {
        var document = file.File;
        if (document.Path is not { } path || document.IsRemote || session.Engine.IsRunspacePushed || document.IsDirty)
            throw new InvalidOperationException("Save the script in a local PowerShell tab before running with parameters.");
        var text = file.Document.Text;
        var version = document.SavedVersion;
        var runspace = session.Engine.RunspaceId;
        var description = await Task.Run(() => ScriptParameterForm.Describe(path, text));
        string? warning = null;
        ScriptParameterPresets presets;
        if (settingsFilePath is null)
        {
            if (!memoryPresets.TryGetValue(path, out var known))
                memoryPresets[path] = known = await ScriptParameterPresets.OpenAsync(path, null);
            presets = known;
        }
        else
        {
            try { presets = await ScriptParameterPresets.OpenAsync(path, settingsFilePath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                warning = "Saved presets are unavailable. " + error.Message;
                presets = await ScriptParameterPresets.OpenAsync(path, null);
            }
        }
        void VerifyTarget()
        {
            VerifyOwnedFile(session, file);
            if (windowClosed || closingInProgress || displayedSession != session || displayedFile != file ||
                session.Engine.RunspaceId != runspace || session.Engine.State != SessionState.Ready ||
                file.File != document || document.Path != path || document.SavedVersion != version || document.IsDirty ||
                file.Document.Text != text || fileOperations.Contains(file))
                throw new InvalidOperationException("The script or session changed. Check the target and try again.");
        }
        VerifyTarget();
        var dialog = new ScriptParametersWindow(description, $"{session.DisplayName} | Local | {Environment.MachineName}", presets, warning);
        using var cancel = windowCancellation.Token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close();
        }));
        var command = await dialog.ShowDialog<string?>(HostWindow);
        if (command is not null) VerifyTarget();
        return command;
    }
}
