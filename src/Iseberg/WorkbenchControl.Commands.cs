using System.Management.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Iseberg.Core;
using SessionState = Iseberg.Core.SessionState;
using AvaloniaEdit;

namespace Iseberg;

public sealed partial class WorkbenchControl
{
    private async Task RefreshCommandsAsync(SessionModel session)
    {
        if (windowClosed || !Workbench.Sessions.Contains(session)) return;
        var version = ++session.CommandRequestVersion;
        var runspaceId = session.Engine.RunspaceId;
        IReadOnlyList<CommandDescription> commands;
        try { commands = await session.Engine.GetCommandsAsync(windowCancellation.Token); }
        catch (OperationCanceledException) when (windowCancellation.IsCancellationRequested) { return; }
        if (windowClosed || !Workbench.Sessions.Contains(session) || session.Engine.State == SessionState.Disposed ||
            runspaceId != session.Engine.RunspaceId || version != session.CommandRequestVersion) return;
        session.Commands = commands;
        session.CommandForms.Clear();
        if (session == displayedSession) SetCommandModules();
    }

    private void SetCommandModules()
    {
        if (windowClosed) return;
        updatingCommandList = true;
        ModuleFilter.ItemsSource = new[] { "All" }.Concat((displayedSession?.Commands ?? [])
            .Select(c => c.Module).Where(m => m.Length > 0).Distinct().Order());
        ModuleFilter.SelectedIndex = 0;
        updatingCommandList = false;
        FilterCommands();
    }

    private void FilterCommands()
    {
        if (CommandList is null) return;
        var name = CommandSearch.Text ?? "";
        var module = ModuleFilter.SelectedItem as string;
        updatingCommandList = true;
        CommandList.ItemsSource = displayedSession?.Commands.Where(c =>
            c.Name.Contains(name, StringComparison.OrdinalIgnoreCase) && (module is null or "All" || c.Module == module)).ToArray();
        CommandList.SelectedItem = CommandList.ItemsSource?.Cast<CommandDescription>()
            .FirstOrDefault(c => c.Name == displayedSession?.SelectedCommand);
        updatingCommandList = false;
        SelectCommand();
    }

    private void OnCommandFilterChanged(object? sender, SelectionChangedEventArgs e) { if (!updatingCommandList) FilterCommands(); }
    private void OnCommandSearchChanged(object? sender, TextChangedEventArgs e) => FilterCommands();
    private void OnCommandSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (updatingCommandList) return;
        SelectCommand();
    }
    private async void SelectCommand()
    {
        if (windowClosed) return;
        await GuardAsync(LoadCommandFormAsync);
    }
    private async Task LoadCommandFormAsync()
    {
        if (windowClosed) return;
        commandFormCancellation?.Cancel();
        commandFormCancellation?.Dispose();
        var cancellation = commandFormCancellation = CancellationTokenSource.CreateLinkedTokenSource(windowCancellation.Token);
        var session = displayedSession;
        var runspaceId = session?.Engine.RunspaceId;
        var command = CommandList.SelectedItem as CommandDescription;
        if (session is not null) session.SelectedCommand = command?.Name;
        CommandForm.ShowMessage(UiText.Get(command is null ? "SelectCommand" : "LoadingCommand"));
        if (session is null || command is null) return;
        try
        {
            if (!session.CommandForms.TryGetValue(command.Name, out var form))
            {
                var description = await session.Engine.GetCommandFormAsync(command.Name, command.Module, cancellation.Token);
                form = new(description);
                if (windowClosed || cancellation.IsCancellationRequested || session.Engine.RunspaceId != runspaceId) return;
                session.CommandForms[command.Name] = form;
            }
            if (!cancellation.IsCancellationRequested && displayedSession == session && ReferenceEquals(CommandList.SelectedItem, command))
                CommandForm.ShowCommand(form);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is InvalidOperationException or RuntimeException)
        {
            if (!cancellation.IsCancellationRequested && displayedSession == session && ReferenceEquals(CommandList.SelectedItem, command))
            {
                CommandForm.ShowMessage(UiText.Get("CommandFormFailed") + ": " + exception.Message);
                throw;
            }
            System.Diagnostics.Trace.TraceError("Superseded command metadata request failed: {0}", exception);
        }
    }
    private async void OnInsertCommand(object? sender, TappedEventArgs e) =>
        await GuardAsync(() => { InsertCommand(); return Task.CompletedTask; });
    private void InsertCommand()
    {
        if (displayedFile is null || ScriptEditor.IsReadOnly)
            throw new InvalidOperationException(UiText.Get("ReadOnlyReplace"));
        InsertCommandText(CommandForm.GetCommand());
    }

    private void InsertCommandText(string script)
    {
        ScriptEditor.Document.Replace(ScriptEditor.SelectionStart, ScriptEditor.SelectionLength, script + " ");
        if (hostingOptions.ShowScriptPane) ScriptEditor.TextArea.Focus();
        else FocusConsoleInput();
    }

    private async Task ShowCommandAsync()
    {
        if (displayedSession is not { } session) return;
        var editor = editTarget as TextEditor ?? ScriptEditor;
        var name = editor.SelectedText.Length > 0
            ? EditorAnalysis.CommandNameAtCaret(editor.SelectedText, 0) ?? editor.SelectedText.Trim()
            : EditorAnalysis.CommandNameAtCaret(editor.Text, editor.CaretOffset);
        if (string.IsNullOrWhiteSpace(name))
            name = await Dialogs.AskAsync(HostWindow, UiText.Get("ShowCommand").Replace("_", "").TrimEnd('.'), UiText.Get("CommandName"));
        if (string.IsNullOrWhiteSpace(name)) return;
        var description = await session.Engine.GetCommandFormAsync(name);
        var window = new ShowCommandWindow(new Core.CommandForm(description), displayedFile is not null && !ScriptEditor.IsReadOnly,
            owner => ShowHelpAsync(description.Name, owner));
        window.Title = PromptTitle(session, window.Title);
        var result = await window.ShowDialog<ShowCommandResult?>(HostWindow);
        if (result is null) return;
        if (result.Run)
        {
            await session.Engine.ExecuteAsync(result.Script);
            FlushOutput();
            FocusConsoleInput();
        }
        else InsertCommandText(result.Script);
    }

    private async void ShowConsoleCommand(SessionModel session, ShowCommandRequest request)
    {
        if (request.Response.Task.IsCompleted) return;
        if (windowClosed || !Workbench.Sessions.Contains(session)) { request.Response.TrySetCanceled(); return; }
        try
        {
            Workbench.SelectedSession = session;
            DisplaySession();
            RefreshExecutionDashboard();
            if (request.Command is null)
            {
                var picker = new ShowCommandPickerWindow(request.Commands);
                picker.Title = PromptTitle(session, picker.Title);
                CloseWhenRequestCompletes(picker, request);
                request.Response.TrySetResult(await picker.ShowDialog<string?>(HostWindow));
                return;
            }
            var window = new ShowCommandWindow(new Core.CommandForm(request.Command),
                displayedFile is not null && !ScriptEditor.IsReadOnly,
                async owner =>
                {
                    if (settings.UseLocalHelp)
                    {
                        var document = request.HelpDocument ?? throw new InvalidOperationException(UiText.Get("HelpDocumentUnavailable"));
                        var helpWindow = new CommandHelpWindow(document, settings.HelpView, SaveHelpViewAsync);
                        CloseWhenRequestCompletes(helpWindow, request);
                        await helpWindow.ShowDialog(owner);
                    }
                    else
                    {
                        var uri = request.HelpUri ?? throw new InvalidOperationException(
                            "This command does not publish an online help URL. Enable local help in Options.");
                        if (!await Launcher.LaunchUriAsync(uri))
                            throw new InvalidOperationException("The system could not open the online help URL.");
                    }
                }, request.PassThru)
            {
                Width = request.Width, Height = request.Height
            };
            window.Title = PromptTitle(session, window.Title);
            CloseWhenRequestCompletes(window, request);
            var result = await window.ShowDialog<ShowCommandResult?>(HostWindow);
            if (!request.Response.Task.IsCompleted && result is { Run: false })
                InsertCommandText(result.Script);
            request.Response.TrySetResult(result is { Run: true } ? result.Script : null);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or NotSupportedException or RuntimeException)
        {
            System.Diagnostics.Trace.TraceError("Console Show-Command failed: {0}", exception);
            request.Response.TrySetException(exception);
        }
    }

    private static void CloseWhenRequestCompletes(Window window, ShowCommandRequest request) =>
        _ = request.Response.Task.ContinueWith(_ => Dispatcher.UIThread.Post(window.Close),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    private string CommandAtCaret()
    {
        var offset = ScriptEditor.CaretOffset;
        var token = colorizer.Analysis?.Tokens.FirstOrDefault(t => t.Extent.StartOffset <= offset && t.Extent.EndOffset >= offset);
        return token?.Text ?? "Get-Help";
    }

    private async Task ShowHelpAsync(string command, Window? owner = null)
    {
        if (displayedSession is null) return;
        if (!settings.UseLocalHelp)
        {
            var uri = await displayedSession.Engine.GetHelpUriAsync(command);
            if (uri is null) throw new InvalidOperationException("This command does not publish an online help URL. Enable local help in Options.");
            if (!await Launcher.LaunchUriAsync(uri)) throw new InvalidOperationException("The system could not open the online help URL.");
            return;
        }
        var document = await displayedSession.Engine.GetHelpDocumentAsync(command);
        await new CommandHelpWindow(document, settings.HelpView, SaveHelpViewAsync).ShowDialog(owner ?? HostWindow);
    }

    private async Task SaveHelpViewAsync(HelpViewSettings preferences)
    {
        var snapshot = settings.Copy();
        snapshot.HelpView = preferences.Copy();
        snapshot.Normalize();
        await SaveSettingsAsync(snapshot);
        settings = snapshot;
    }
}
