using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Security;
using Language = System.Management.Automation.Language;

namespace Iseberg.Core;

/// <summary>Owns a persistent PowerShell runspace with serialized execution, completion, and debugging.</summary>
public sealed partial class PowerShellSession : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object sync = new();
    private readonly AutoResetEvent debuggerWake = new(false);
    private readonly Runspace localRunspace;
    private readonly WorkbenchHost host;
    private Runspace runspace => pushedRunspace ?? localRunspace;
    private PowerShell? active;
    private InputRequest? pendingInput;
    private CredentialRequest? pendingCredential;
    private ShowCommandRequest? pendingShowCommand;
    private CommandErrorRequest? pendingCommandError;
    private DebuggerResumeAction resumeAction;
    private volatile bool disposed;
    private volatile bool disposing;
    private readonly CancellationTokenSource queryLifetime = new();
    private Task? disposalTask;
    private bool stopRequested;
    private object? iseObjectModel;
    public IseSnippetService Snippets { get; }

    /// <summary>Formatted stream entries, including script errors; callbacks may occur on pipeline threads.</summary>
    public event Action<OutputEntry>? Output;
    /// <summary>Execution-state transitions; marshal callbacks before updating a UI.</summary>
    public event Action<SessionState>? StateChanged;
    /// <summary>Interactive input requiring a host response; do not block or re-enter the engine in the handler.</summary>
    public event Action<InputRequest>? InputRequested;
    /// <summary>Interactive credential requests. Hosts without a handler fall back to separate input prompts.</summary>
    public event Action<CredentialRequest>? CredentialRequested;
    public event Action<ShowCommandRequest>? ShowCommandRequested;
    public event Action<CommandErrorRequest>? CommandErrorRequested;
    public event Action<ProgressUpdate>? ProgressChanged;
    public event Action<CommandHelpDocument>? HelpWindowRequested;
    public event Action<ExecutionError>? ExecutionFailed;
    public string? ExecutingFile { get; private set; }
    public event Action<DebugLocation?>? DebuggerStopped;
    public event Action? ConsoleCleared;
    public SessionState State { get; private set; } = SessionState.Starting;
    public string Prompt { get; private set; } = "PS> ";
    public string Version => PSVersionInfo.PSVersion.ToString();
    public Guid LocalRunspaceId => localRunspace.InstanceId;

    /// <summary>Creates an unopened local runspace with optional custom snippet storage.</summary>
    public PowerShellSession(string? snippetDirectory = null)
    {
        Snippets = new(snippetDirectory);
        host = new WorkbenchHost(entry => Output?.Invoke(entry), ReadInput, ReadCredential,
            update => ProgressChanged?.Invoke(update), () => ConsoleCleared?.Invoke(), ReadShowCommand,
            () => runspace, () => IsRunspacePushed, remote => PushRunspace(remote, false), PopRunspace,
            EnterNestedPrompt, ExitNestedPrompt, ReadCommandError, Snippets, ShowGrid, ShowHelpDocument);
        var initialState = InitialSessionState.CreateDefault2();
        // The default Unix function clears a terminal instead of this graphical host.
        initialState.Commands.Remove("Clear-Host", typeof(SessionStateFunctionEntry));
        initialState.Commands.Add(new SessionStateFunctionEntry("Clear-Host", """
            $rawUI = $Host.UI.RawUI
            $rawUI.SetBufferContents(
                [System.Management.Automation.Host.Rectangle]::new(-1, -1, -1, -1),
                [System.Management.Automation.Host.BufferCell]::new(
                    ' ',
                    $rawUI.ForegroundColor,
                    $rawUI.BackgroundColor,
                    [System.Management.Automation.Host.BufferCellType]::Complete))
            """));
        initialState.Commands.Remove("clear", typeof(SessionStateAliasEntry));
        initialState.Commands.Add(new SessionStateAliasEntry("clear", "Clear-Host"));
        // These binary cmdlets must be available even when Restricted prevents loading module type data.
        initialState.Commands.Add(new SessionStateCmdletEntry("Set-ExecutionPolicy", typeof(Microsoft.PowerShell.Commands.SetExecutionPolicyCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("Get-ExecutionPolicy", typeof(Microsoft.PowerShell.Commands.GetExecutionPolicyCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("Get-Credential", typeof(Microsoft.PowerShell.Commands.GetCredentialCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("Show-IsebergCommand", typeof(ShowCommandCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("Start-IsebergTerminal", typeof(StartTerminalCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("New-IseSnippet", typeof(NewIseSnippetCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("Get-IseSnippet", typeof(GetIseSnippetCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("Import-IseSnippet", typeof(ImportIseSnippetCommand), null));
        // A function keeps precedence when Utility is auto-imported by commands such as Get-Help.
        initialState.Commands.Remove("Show-Command", typeof(SessionStateFunctionEntry));
        initialState.Commands.Add(new SessionStateFunctionEntry("Show-Command", """
            [CmdletBinding()]
            param(
                [Parameter(Position=0)] [ValidateNotNullOrEmpty()] [string] $Name,
                [switch] $PassThru,
                [switch] $NoCommonParameter,
                [switch] $ErrorPopup,
                [ValidateRange(300, [int]::MaxValue)] [int] $Width = 360,
                [ValidateRange(300, [int]::MaxValue)] [int] $Height = 410
            )
            Show-IsebergCommand @PSBoundParameters
            """));
        RegisterWorkbenchCommands(initialState);
        localRunspace = RunspaceFactory.CreateRunspace(host, initialState);
        runspace.ThreadOptions = PSThreadOptions.ReuseThread;
        if (OperatingSystem.IsWindows())
            runspace.ApartmentState = ApartmentState.STA;
    }

    public void ConfigureIseObjectModel(object model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!gate.Wait(0)) throw new InvalidOperationException("Configure the ISE object model before executing commands.");
        try
        {
            ObjectDisposedException.ThrowIf(disposing || disposed, this);
            if (State is not (SessionState.Starting or SessionState.Ready))
                throw new InvalidOperationException("Configure the ISE object model before executing commands.");
            iseObjectModel = model;
            if (localRunspace.RunspaceStateInfo.State == RunspaceState.Opened)
                localRunspace.SessionStateProxy.SetVariable("psISE", model);
        }
        finally { gate.Release(); }
    }

    /// <summary>Opens the local runspace and prepares its host. Profiles are not loaded automatically.</summary>
    public async Task InitializeAsync()
    {
        await gate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(disposing || disposed, this);
            if (State != SessionState.Starting || runspace.RunspaceStateInfo.State != RunspaceState.BeforeOpen)
                throw new InvalidOperationException("This PowerShell tab has already been initialized.");
            await Task.Run(() =>
            {
                runspace.Open();
                InstallCommandRouting(localRunspace);
                runspace.Debugger.SetDebugMode(DebugModes.LocalScript);
                runspace.Debugger.DebuggerStop += OnDebuggerStop;
                var config = OperatingSystem.IsWindows()
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PowerShell")
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "powershell");
                var profile = PSObject.AsPSObject(Path.Combine(config, "Iseberg_profile.ps1"));
                profile.Properties.Add(new PSNoteProperty("CurrentUserCurrentHost", profile.BaseObject));
                profile.Properties.Add(new PSNoteProperty("CurrentUserAllHosts", Path.Combine(config, "profile.ps1")));
                var engineHome = Path.GetDirectoryName(typeof(PSObject).Assembly.Location)!;
                profile.Properties.Add(new PSNoteProperty("AllUsersCurrentHost", Path.Combine(engineHome, "Iseberg_profile.ps1")));
                profile.Properties.Add(new PSNoteProperty("AllUsersAllHosts", Path.Combine(engineHome, "profile.ps1")));
                runspace.SessionStateProxy.SetVariable("PROFILE", profile);
                if (iseObjectModel is not null) runspace.SessionStateProxy.SetVariable("psISE", iseObjectModel);
                RefreshPrompt();
            });
            SetState(SessionState.Ready);
        }
        finally { gate.Release(); }
    }

    /// <summary>Executes text or a named script in the persistent session. Script errors are delivered through Output.</summary>
    public Task ExecuteAsync(string script, string? filePath = null) => ExecuteAsync(script, filePath, null);

    public Task ExecuteMenuActionAsync(ScriptBlock action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (IsRunspacePushed) throw new PSNotSupportedException("ISE Add-ons menu actions require their original local runspace. Exit the remote session first.");
        return ExecuteAsync("ISE Add-ons menu action", null, action);
    }

    /// <summary>Run a command prepared for a saved script without echoing its arguments.</summary>
    public Task ExecuteParameterizedScriptAsync(string invocation, string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(invocation);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (IsRunspacePushed) throw new PSNotSupportedException("Run with Parameters requires a local session.");
        return ExecuteAsync(invocation, filePath, null, configure: shell => shell.AddScript(invocation, useLocalScope: false));
    }

    private async Task ExecuteAsync(string script, string? filePath, ScriptBlock? action,
        Action<PowerShell>? configure = null)
    {
        if (!await gate.WaitAsync(0))
            throw new InvalidOperationException("This PowerShell tab is busy.");
        var started = false;
        try
        {
            EnsureReady();
            BeginOperation();
            started = true;
            ExecutingFile = filePath;
            SetState(SessionState.Running);
            Output?.Invoke(new(Prompt + (filePath ?? script) + Environment.NewLine, OutputKind.Command, Prompt.Length));
            await Task.Run(() =>
            {
                if (IsRunspacePushed && filePath is null && IsExitSessionCommand(script))
                {
                    PopRunspace();
                    RefreshPrompt();
                    return;
                }
                using var shell = CreateShell();
                try
                {
                    if (configure is not null) configure(shell);
                    else if (action is not null)
                        // Keep the original block, including module/session state and GetNewClosure().
                        shell.AddScript(". $args[0]", useLocalScope: false).AddArgument(action);
                    else if (filePath is null)
                        shell.AddScript(script, useLocalScope: false);
                    else
                        shell.AddScript(". '" + Language.CodeGeneration.EscapeSingleQuotedStringContent(filePath) + "'", useLocalScope: false);
                    shell.AddCommand("Out-Default");
                    using var output = new PSDataCollection<PSObject>();
                    IAsyncResult invocation;
                    lock (sync)
                    {
                        if (stopRequested) throw new PipelineStoppedException();
                        invocation = shell.BeginInvoke<PSObject, PSObject>(null, output);
                        active = shell;
                    }
                    shell.EndInvoke(invocation);
                }
                catch (PipelineStoppedException)
                {
                    Output?.Invoke(new("Execution stopped." + Environment.NewLine, OutputKind.Warning));
                }
                catch (RuntimeException exception)
                {
                    ExecutionFailed?.Invoke(ExecutionError.From(exception.ErrorRecord));
                    Output?.Invoke(new(exception.ErrorRecord.ToString() + Environment.NewLine, OutputKind.Error));
                }
                finally
                {
                    lock (sync) active = null;
                    DebuggerStopped?.Invoke(null);
                    RefreshPrompt();
                }
            });
        }
        finally
        {
            if (started) ExecutingFile = null;
            try { if (started && !disposing) SetState(SessionState.Ready); }
            finally { gate.Release(); }
        }
    }

    /// <summary>Requests cancellation of execution, debugger evaluation, and pending interactive host requests.</summary>
    public Task StopAsync()
    {
        lock (sync)
        {
            if (disposed) return Task.CompletedTask;
            stopRequested = true;
            CancelPendingGrid();
            pendingInput?.Response.TrySetCanceled();
            pendingCredential?.Response.TrySetCanceled();
            pendingShowCommand?.Response.TrySetCanceled();
            pendingCommandError?.Response.TrySetCanceled();
            foreach (var frame in nestedFrames) frame.Exit = true;
            resumeAction = DebuggerResumeAction.Stop;
            resumeRequested = true;
            debuggerWake.Set();
            connectingRunspace?.CloseAsync();
            if (runspace.RunspaceStateInfo.State == RunspaceState.Opened)
                runspace.Debugger?.StopProcessCommand();
            if (active is { } shell)
                return shell.StopAsync(null, null);
        }
        return Task.CompletedTask;
    }

    public void Resume(DebuggerResumeAction action)
    {
        lock (sync)
        {
            if (State != SessionState.Debugging)
                throw new InvalidOperationException("The debugger is not paused.");
            resumeAction = action;
            resumeRequested = true;
            debuggerWake.Set();
        }
    }

    public Task SetBreakpointsAsync(string path, IEnumerable<int> lines) =>
        SetLineBreakpointsAsync(path, lines.Select(line => new BreakpointSpec(BreakpointKind.Line, path, Line: line)));

    /// <summary>Completes text at a zero-based cursor offset in the current runspace or paused debugger context.</summary>
    public Task<CompletionSet> CompleteAsync(string text, int cursor, CancellationToken cancellationToken = default) =>
        State == SessionState.NestedPrompt ? NestedQueryAsync(shell =>
        {
            var result = CommandCompletion.CompleteInput(text, cursor, null, shell);
            return new CompletionSet(result.ReplacementIndex, result.ReplacementLength, result.CompletionMatches.ToArray());
        }, cancellationToken) : State == SessionState.Debugging ? CompletePausedAsync(text, cursor, cancellationToken) : QueryAsync(shell =>
        {
            var result = CommandCompletion.CompleteInput(text, cursor, null, shell);
            return new CompletionSet(result.ReplacementIndex, result.ReplacementLength, result.CompletionMatches.ToArray());
        }, cancellationToken);

    public Task<IReadOnlyList<CommandDescription>> GetCommandsAsync(CancellationToken cancellationToken = default) =>
        QueryAsync<IReadOnlyList<CommandDescription>>(shell =>
        {
            shell.AddCommand("Get-Command");
            if (IsRemote)
                shell.AddCommand("Microsoft.PowerShell.Utility\\Select-Object")
                    .AddParameter("Property", new[] { "Name", "ModuleName", "CommandType", "Definition" });
            var commands = shell.Invoke();
            ThrowQueryErrors(shell);
            return commands.Select(command => new CommandDescription(
                command.Properties["Name"].Value.ToString()!, command.Properties["ModuleName"].Value?.ToString() ?? "",
                command.Properties["CommandType"].Value.ToString()!, command.Properties["Definition"].Value?.ToString() ?? ""))
                .OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase).DistinctBy(command => command.Name).ToArray();
        }, cancellationToken);

    internal static IReadOnlyList<CommandDescription> DescribeCommands(IEnumerable<CommandInfo> commands) =>
        commands.OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase)
            .Select(command => new CommandDescription(command.Name, command.ModuleName,
                command.CommandType.ToString(), command.Definition))
            .DistinctBy(command => command.Name).ToArray();

    public Task<string> GetHelpAsync(string name) => QueryAsync(shell =>
    {
        var output = shell.AddCommand("Get-Help").AddParameter("Name", name).AddParameter("Full")
            .AddCommand("Out-String").AddParameter("Width", 100).Invoke<string>();
        ThrowQueryErrors(shell);
        return string.Join(Environment.NewLine, output);
    });

    public Task<CommandHelpDocument> GetHelpDocumentAsync(string name) => QueryAsync(shell =>
    {
        var help = shell.AddCommand("Get-Help").AddParameter("Name", name).AddParameter("Full").Invoke();
        ThrowQueryErrors(shell);
        return CommandHelpDocument.FromHelp(name, help);
    });

    public Task<CommandFormDescription> GetCommandFormAsync(string name, string? module = null,
        CancellationToken cancellationToken = default) => QueryAsync(shell =>
    {
        if (IsRemote) return GetRemoteCommandForm(shell, name, module);
        shell.AddCommand("Get-Command").AddParameter("Name", WildcardPattern.Escape(name));
        if (!string.IsNullOrEmpty(module)) shell.AddParameter("Module", module);
        var commands = shell.Invoke<CommandInfo>();
        ThrowQueryErrors(shell);
        var command = commands.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Command '{name}' was not found in this PowerShell tab.");
        return CommandForm.Describe(command);
    }, cancellationToken, waitForGate: true);

    public Task<Uri?> GetHelpUriAsync(string name) => QueryAsync(shell =>
    {
        var help = shell.AddCommand("Get-Help").AddParameter("Name", name).Invoke();
        ThrowQueryErrors(shell);
        return FindHelpUri(help);
    });

    internal static Uri? FindHelpUri(IEnumerable<PSObject> help)
    {
        foreach (var entry in help)
        {
            if (entry.Properties["RelatedLinks"]?.Value is not PSObject links) continue;
            if (links.Properties["navigationLink"]?.Value is not System.Collections.IEnumerable navigation) continue;
            foreach (var link in navigation)
            {
                var value = PSObject.AsPSObject(link).Properties["uri"]?.Value?.ToString();
                if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http") return uri;
            }
        }
        return null;
    }

    private async Task<T> QueryAsync<T>(Func<PowerShell, T> query, CancellationToken cancellationToken = default,
        bool waitForGate = false)
    {
        if (waitForGate) await gate.WaitAsync(cancellationToken);
        else if (!await gate.WaitAsync(0))
            throw new InvalidOperationException("Wait for the running command to finish.");
        try
        {
            EnsureReady();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, queryLifetime.Token);
            cancellationToken = linked.Token;
            return await Task.Run(() =>
            {
                using var shell = CreateShell();
                using var registration = cancellationToken.Register(() => shell.Stop());
                cancellationToken.ThrowIfCancellationRequested();
                var debugger = shell.Runspace.Debugger;
                var debugMode = debugger.DebugMode;
                debugger.SetDebugMode(DebugModes.None);
                try
                {
                    var result = query(shell);
                    cancellationToken.ThrowIfCancellationRequested();
                    return result;
                }
                catch (Exception error) when (cancellationToken.IsCancellationRequested &&
                    error is RuntimeException or InvalidOperationException)
                {
                    // A stopped Invoke can also report HadErrors with an empty error stream.
                    throw new OperationCanceledException("PowerShell query canceled.", error, cancellationToken);
                }
                finally { debugger.SetDebugMode(debugMode); }
            });
        }
        finally { gate.Release(); }
    }

    private PowerShell CreateShell()
    {
        var shell = PowerShell.Create();
        shell.Runspace = runspace;
        shell.Streams.Error.DataAdded += (_, e) =>
        {
            var error = shell.Streams.Error[e.Index];
            if (State is SessionState.Running or SessionState.Debugging or SessionState.NestedPrompt)
                ExecutionFailed?.Invoke(ExecutionError.From(error));
            Output?.Invoke(new(error.ToString() + Environment.NewLine, OutputKind.Error));
        };
        return shell;
    }

    private static void ThrowQueryErrors(PowerShell shell)
    {
        if (shell.HadErrors)
            throw new InvalidOperationException(string.Join(Environment.NewLine, shell.Streams.Error.Select(e => e.ToString())));
    }

    private void BeginOperation()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposing || disposed, this);
            stopRequested = false;
        }
    }

    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(disposing || disposed, this);
        if (State != SessionState.Ready)
            throw new InvalidOperationException("The PowerShell tab is not ready.");
    }

    private string ReadInput(InputRequest request)
    {
        lock (sync)
        {
            if (stopRequested) throw new PipelineStoppedException();
            pendingInput = request;
        }
        try
        {
            if (InputRequested is null)
                throw new PSNotSupportedException("No input handler is attached to this host.");
            InputRequested.Invoke(request);
            return request.Response.Task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { throw new PipelineStoppedException(); }
        finally { lock (sync) pendingInput = null; }
    }

    private PSCredential ReadCredential(CredentialRequest request)
    {
        var handler = CredentialRequested;
        if (handler is null)
        {
            // Preserve compatibility with hosts that only handle InputRequested.
            var name = request.UserName;
            if (!request.ReadOnlyUserName)
            {
                do
                {
                    var input = ReadInput(new(request.Caption, $"{request.Message}\nUser name ({request.UserName}):"));
                    name = string.IsNullOrWhiteSpace(input) ? request.UserName : input;
                } while (string.IsNullOrWhiteSpace(name));
            }
            var password = new SecureString();
            foreach (var character in ReadInput(new(request.Caption, "Password:", true)))
                password.AppendChar(character);
            password.MakeReadOnly();
            return new PSCredential(name, password);
        }

        lock (sync)
        {
            if (stopRequested) throw new PipelineStoppedException();
            pendingCredential = request;
        }
        try
        {
            handler(request);
            return request.Response.Task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { throw new PipelineStoppedException(); }
        finally { lock (sync) pendingCredential = null; }
    }

    private string? ReadShowCommand(ShowCommandRequest request)
    {
        lock (sync)
        {
            if (stopRequested) throw new PipelineStoppedException();
            pendingShowCommand = request;
        }
        try
        {
            if (ShowCommandRequested is null)
                throw new PSNotSupportedException("No Show-Command handler is attached to this host.");
            ShowCommandRequested.Invoke(request);
            return request.Response.Task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { throw new PipelineStoppedException(); }
        finally { lock (sync) pendingShowCommand = null; }
    }

    private void OnDebuggerStop(object? sender, DebuggerStopEventArgs e)
    {
        var previousState = State;
        lock (sync)
        {
            resumeRequested = stopRequested;
            resumeAction = stopRequested ? DebuggerResumeAction.Stop : DebuggerResumeAction.Continue;
            SetState(SessionState.Debugging);
        }

        var invocation = e.InvocationInfo;
        DebuggerStopped?.Invoke(new(invocation?.ScriptName, invocation?.ScriptLineNumber ?? 0,
            invocation?.OffsetInLine ?? 0, invocation?.PositionMessage ?? "Execution paused without a script location."));
        try
        {
            while (true)
            {
                DebugWork? work;
                lock (sync)
                {
                    if (resumeRequested) break;
                    work = debugWork.Count > 0 ? debugWork.Dequeue() : null;
                }
                if (work is null) debuggerWake.WaitOne();
                else work.Execute();
            }
        }
        finally
        {
            lock (sync)
            {
                e.ResumeAction = resumeAction;
                debugValues.Clear();
                while (debugWork.TryDequeue(out var work))
                    work.Fail(new InvalidOperationException("The debugger has resumed."));
            }
        }
        SetState(previousState);
        DebuggerStopped?.Invoke(null);
    }

    private void ReadCommandError(string message)
    {
        var request = new CommandErrorRequest(message);
        lock (sync)
        {
            if (stopRequested) throw new PipelineStoppedException();
            pendingCommandError = request;
        }
        try
        {
            if (CommandErrorRequested is null)
                throw new PSNotSupportedException("No command error popup handler is attached to this host." + Environment.NewLine + message);
            CommandErrorRequested.Invoke(request);
            request.Response.Task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { throw new PipelineStoppedException(); }
        finally { lock (sync) pendingCommandError = null; }
    }

    private void RefreshPrompt()
    {
        using var shell = PowerShell.Create();
        shell.Runspace = runspace;
        shell.AddScript("prompt", useLocalScope: true);
        var debugger = shell.Runspace.Debugger;
        var debugMode = debugger.DebugMode;
        debugger.SetDebugMode(DebugModes.None);
        try
        {
            IAsyncResult invocation;
            lock (sync)
            {
                if (stopRequested)
                {
                    Prompt = IsRemote ? $"[{RemoteComputerName}]: PS> " : "PS> ";
                    return;
                }
                invocation = shell.BeginInvoke();
                active = shell;
            }
            var values = shell.EndInvoke(invocation);
            if (shell.HadErrors)
            {
                Output?.Invoke(new("The prompt function failed: " + string.Join("; ", shell.Streams.Error) + Environment.NewLine, OutputKind.Error));
                Prompt = "PS> ";
            }
            else
                Prompt = string.Concat(values.Select(v => v.ToString()));
        }
        catch (PipelineStoppedException)
        {
            Prompt = "PS> ";
            Output?.Invoke(new("Prompt evaluation stopped." + Environment.NewLine, OutputKind.Warning));
        }
        catch (RuntimeException exception)
        {
            Prompt = "PS> ";
            Output?.Invoke(new("The prompt function failed: " + exception.Message + Environment.NewLine, OutputKind.Error));
        }
        finally
        {
            lock (sync) active = null;
            debugger.SetDebugMode(debugMode);
        }
        if (IsRemote) Prompt = $"[{RemoteComputerName}]: " + Prompt;
    }

    private void SetState(SessionState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }

    /// <summary>Stops execution and releases the runspace. Repeated and concurrent calls await the same disposal.</summary>
    public ValueTask DisposeAsync()
    {
        lock (sync) return new ValueTask(disposalTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        disposing = true;
        // Queries can own the runspace gate without an active script. Cancel them too.
        var canceled = queryLifetime.CancelAsync();
        try
        {
            await StopAsync();
            await canceled;
        }
        finally
        {
            await gate.WaitAsync();
            try
            {
                lock (sync) disposed = true;
                try
                {
                    if (pushedRunspace is not null) PopRunspace();
                    if (localRunspace.Debugger is { } debugger) debugger.DebuggerStop -= OnDebuggerStop;
                }
                finally { await Task.Run(localRunspace.Dispose); }
            }
            finally
            {
                iseObjectModel = null;
                queryLifetime.Dispose();
                debuggerWake.Dispose();
                try { SetState(SessionState.Disposed); }
                finally { gate.Release(); }
            }
        }
    }
}
