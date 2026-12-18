using System.Management.Automation;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.LogicalTree;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;
using Iseberg.Core;
using SessionState = Iseberg.Core.SessionState;

namespace Iseberg;

public sealed partial class WorkbenchControl : UserControl, IAsyncDisposable
{
    private readonly string[] startupFiles;
    private readonly string? settingsFilePath;
    private readonly DispatcherTimer outputTimer;
    private readonly DispatcherTimer autoSaveTimer;
    private readonly DispatcherTimer completionTimer;
    private readonly DispatcherTimer persistenceTimer;
    private readonly ScriptRecovery recovery;
    private bool recovering;
    private bool autoSaving;
    private Task autoSaveTask = Task.CompletedTask;
    private Control? editTarget;
    private readonly PowerShellColorizer colorizer = new();
    private readonly BreakpointMargin breakpointMargin;
    private FoldingManager? folding;
    private readonly WorkbenchAnalysisProvider scriptAnalysis = new();
    private readonly Dictionary<string, Button> tools = [];
    private bool editRefreshQueued;
    private AccessibleTextEditor ScriptEditor => ScriptEditorControl.TextEditor;
    private UserSettings settings = new();
    private SessionModel? displayedSession;
    private ScriptTab? displayedFile;
    private CompletionWindow? consoleCompletion;
    private CompletionWindow? Completion
    {
        get => consoleCompletion ?? ScriptEditorControl.CompletionPopup;
        set => consoleCompletion = value;
    }
    private int fileNumber;
    private int sessionNumber;
    private bool initialized;
    private bool closingApproved;
    private bool closingInProgress;
    private CancellationTokenSource? commandFormCancellation;
    private readonly CancellationTokenSource windowCancellation = new();
    private bool windowClosed;
    private bool updatingCommandList;
    private readonly Dictionary<SessionModel, Action<ShowCommandRequest>> showCommandHandlers = [];
    private readonly Dictionary<SessionModel, Action<InputRequest>> inputHandlers = [];
    private readonly Dictionary<SessionModel, Action<CredentialRequest>> credentialHandlers = [];
    private readonly Dictionary<SessionModel, Action<CommandErrorRequest>> commandErrorHandlers = [];
    private bool completionPending;
    private TextEditor? automaticCompletionEditor;
    private string? completionNotice;
    private GridLength debuggerDockWidth = new(360);
    private GridLength commandDockWidth = new(290);
    private bool sidePaneLayoutInitialized;
    private bool debuggerDockVisible;
    private bool commandDockVisible;
    /// <summary>Observable sessions, selected session, and documents. Prefer the hosting methods for mutations.</summary>
    public WorkbenchModel Workbench { get; } = new();
    /// <summary>The ISE-compatible scripting object installed as $psISE in owned local sessions.</summary>
    public IseObjectModel Scripting { get; }

    /// <summary>Creates an uninitialized, in-memory workbench with all panes available.</summary>
    public WorkbenchControl() : this(new WorkbenchOptions()) { }

    /// <summary>Creates a workbench using a snapshot of the supplied options.</summary>
    public WorkbenchControl(WorkbenchOptions options) : this(options, false, null, null) { }

    internal WorkbenchControl(WorkbenchOptions options, bool desktop,
        ReleaseUpdateChecker? updateChecker, string? recoveryDirectory, bool persistBeforeInitialization = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Dispatcher.UIThread.VerifyAccess();
        hostingOptions = options with { Preferences = options.Preferences?.Copy(), StartupFiles = options.StartupFiles.ToArray() };
        managesWindow = desktop;
        this.persistBeforeInitialization = persistBeforeInitialization;
        DesktopTheme.Start();
        releaseUpdateChecker = updateChecker ?? new ReleaseUpdateChecker(updateClient);
        settingsFilePath = options.SettingsPath;
        workbenchStore = new(settingsFilePath is null ? null : settingsFilePath + ".workbench.json");
        recovery = new(recoveryDirectory ?? (settingsFilePath is null ? null : settingsFilePath + ".recovery"));
        if (options.Preferences is not null) { settings = options.Preferences.Copy(); settings.Normalize(); }
        startupFiles = options.StartupFiles.ToArray();
        InitializeComponent();
        Styles.Add(new WorkbenchStyles());
        DesktopTheme.ApplyResources(this);
        Scripting = new(this);
        DataContext = Workbench;
        ScriptEditor.FontFamily = new FontFamily("Consolas, Cascadia Code, DejaVu Sans Mono, Menlo, monospace");
        ScriptEditor.FontSize = 16;
        ScriptEditorControl.AnalysisProvider = scriptAnalysis;
        ScriptEditorControl.AnalysisChanged += (_, _) => ApplyScriptAnalysis();
        ScriptEditorControl.CompletionProvider = new WorkbenchCompletionProvider(this);
        ScriptEditorControl.ErrorOccurred += async (_, error) => await ReportErrorAsync(error.Operation, error.Exception);
        CommandForm.CommandChanged += RefreshState;
        Workbench.Sessions.CollectionChanged += (_, e) =>
        {
            foreach (var session in e.OldItems?.OfType<SessionModel>() ?? [])
            {
                Scripting.Remove(session);
                DetachDebugger(session);
                DetachGridView(session);
                DetachHelpWindows(session);
                if (showCommandHandlers.Remove(session, out var handler))
                    session.Engine.ShowCommandRequested -= handler;
                if (inputHandlers.Remove(session, out var inputHandler))
                    session.Engine.InputRequested -= inputHandler;
                if (credentialHandlers.Remove(session, out var credentialHandler))
                    session.Engine.CredentialRequested -= credentialHandler;
                if (commandErrorHandlers.Remove(session, out var errorHandler))
                    session.Engine.CommandErrorRequested -= errorHandler;
            }
            foreach (var session in e.NewItems?.OfType<SessionModel>() ?? [])
            {
                session.Engine.ConfigureIseObjectModel(Scripting);
                AttachDebugger(session);
                AttachGridView(session);
                AttachHelpWindows(session);
                Action<ShowCommandRequest> handler = request =>
                    Dispatcher.UIThread.Post(() => ShowConsoleCommand(session, request));
                showCommandHandlers.Add(session, handler);
                session.Engine.ShowCommandRequested += handler;
                Action<InputRequest> inputHandler = request => Dispatcher.UIThread.Post(() => ShowHostInput(session, request));
                inputHandlers.Add(session, inputHandler);
                session.Engine.InputRequested += inputHandler;
                Action<CredentialRequest> credentialHandler = request => Dispatcher.UIThread.Post(() => ShowHostCredential(session, request));
                credentialHandlers.Add(session, credentialHandler);
                session.Engine.CredentialRequested += credentialHandler;
                Action<CommandErrorRequest> errorHandler = request => Dispatcher.UIThread.Post(() => ShowCommandError(session, request));
                commandErrorHandlers.Add(session, errorHandler);
                session.Engine.CommandErrorRequested += errorHandler;
            }
            RefreshIseMenus();
        };
        ScriptEditor.Options.IndentationSize = 4;
        ScriptEditor.Options.ConvertTabsToSpaces = true;
        ScriptEditor.Options.HighlightCurrentLine = true;
        ScriptEditor.TextArea.TextView.LineTransformers.Add(colorizer);
        ScriptEditor.TextArea.TextView.BackgroundRenderers.Add(new ScriptAdornments(
            () => displayedFile, () => CurrentFileDebugLocation(), () => colorizer.Theme));
        breakpointMargin = new(() => displayedFile, () => CurrentFileDebugLocation(), () => colorizer.Theme)
        {
            Name = "BreakpointGutter",
            Cursor = new Cursor(StandardCursorType.Hand),
            ClipToBounds = true
        };
        AutomationProperties.SetName(breakpointMargin, UiText.Get("BreakpointGutter"));
        ToolTip.SetTip(breakpointMargin, UiText.Get("BreakpointGutterHint"));
        breakpointMargin.BreakpointRequested += async line =>
        {
            if (displayedSession is { } session && displayedFile is { } file)
                await GuardAsync(() => ToggleLineBreakpointAsync(session, file, line));
        };
        ScriptEditor.TextArea.LeftMargins.Insert(0, breakpointMargin);
        ConsoleEditor.TextArea.TextView.LineTransformers.Add(new ConsoleColorizer(() => displayedSession, () => colorizer.Theme));
        ConsoleEditor.Options.AllowScrollBelowDocument = false;
        ConsoleEditor.Options.CutCopyWholeLine = false;
        ConsoleEditor.Options.ConvertTabsToSpaces = true;
        ScriptEditor.PropertyChanged += (_, e) => { if (e.Property == TextEditor.IsReadOnlyProperty) UpdateMenuState(); };
        ConsoleEditor.PropertyChanged += (_, e) => { if (e.Property == TextEditor.IsReadOnlyProperty) UpdateMenuState(); };
        folding = FoldingManager.Install(ScriptEditor.TextArea);
        ScriptEditorControl.AttachedToVisualTree += (_, _) =>
        {
            folding ??= FoldingManager.Install(ScriptEditor.TextArea);
            ApplyScriptAnalysis();
        };
        ScriptEditorControl.DetachedFromVisualTree += (_, _) =>
        {
            if (folding is not null) FoldingManager.Uninstall(folding);
            folding = null;
        };
        outputTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        outputTimer.Tick += (_, _) => FlushOutput();
        autoSaveTimer = new DispatcherTimer();
        autoSaveTimer.Tick += (_, _) =>
        {
            if (autoSaving || closingInProgress || fileOperations.Count > 0 || windowClosed) return;
            autoSaveTask = AutoSaveAsync();
        };
        persistenceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        persistenceTimer.Tick += async (_, _) =>
        {
            if (!initialized || closingInProgress || restoringWorkbench) return;
            await GuardAsync(async () =>
            {
                await SaveWorkbenchAsync();
                if (TopLevel.GetTopLevel(this) is Window { IsActive: true }) await CheckExternalFilesAsync();
            });
        };
        AttachedToVisualTree += (_, _) => AttachHostWindow();
        DetachedFromVisualTree += (_, _) => DetachHostWindow();
        ScriptEditor.TextArea.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && !settings.ScriptCompletionOnEnter) ScriptEditorControl.CloseCompletion();
        }, RoutingStrategies.Tunnel);
        completionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        completionTimer.Tick += async (_, _) =>
        {
            completionTimer.Stop();
            if (automaticCompletionEditor is { IsKeyboardFocusWithin: true } editor)
                await GuardAsync(() => CompleteAfterTypingAsync(editor));
        };
        AddHandler(TextBox.TextChangedEvent, (_, _) => ScheduleEditRefresh(), RoutingStrategies.Bubble);
        ScriptEditor.TextArea.SelectionChanged += (_, _) => { if (!windowClosed) UpdateMenuState(); };
        ConsoleEditor.TextArea.SelectionChanged += (_, _) => { if (!windowClosed) UpdateMenuState(); };
        ScriptEditor.TextChanged += (_, _) =>
        {
            if (windowClosed) return;
            RefreshCaret();
        };
        ScriptEditor.TextArea.Caret.PositionChanged += (_, _) => { completionTimer.Stop(); RefreshCaret(); ScheduleEditRefresh(); };
        ScriptEditor.TextArea.TextEntered += (_, e) => ScheduleCompletion(ScriptEditor, e.Text);
        ConsoleEditor.TextArea.TextEntered += (_, e) => ScheduleCompletion(ConsoleEditor, e.Text);
        ConsoleEditor.TextArea.Caret.PositionChanged += (_, _) => { completionTimer.Stop(); RefreshCaret(); ScheduleEditRefresh(); };
        ConsoleEditor.TextArea.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && !settings.ConsoleCompletionOnEnter) Completion?.Close();
        }, RoutingStrategies.Tunnel);
        AddHandler(InputElement.GotFocusEvent, (_, e) =>
        {
            if (e.Source is not Control source) return;
            var input = source.GetVisualAncestors().Prepend(source).FirstOrDefault(v => v is TextBox or TextEditor);
            if (input is Control control) { editTarget = control; UpdateMenuState(); }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        ConsoleEditor.ContextMenu = CreateEditorMenu(ConsoleEditor);
        ScriptEditor.ContextMenu = CreateEditorMenu(ScriptEditor);
        ConfigureMenus();
        DesktopTheme.Changed += ApplyAppearance;
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        ConsoleEditor.TextArea.AddHandler(KeyDownEvent, OnConsoleKeyDown, RoutingStrategies.Tunnel);
        debuggerDockWidth = new(settings.Geometry.DebuggerWidth);
        commandDockWidth = new(settings.Geometry.CommandsWidth);
        ApplySettings();
        if (!managesWindow) IsEnabled = false;
    }

    private async Task StartAsync()
    {
        try
        {
            if (hostingOptions.EnablePersistence) settings = await UserSettings.LoadAsync(settingsFilePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            if (!managesWindow) throw;
            await ReportErrorAsync("Could not load settings", exception);
        }
        ApplyWindowGeometry();
        debuggerDockWidth = new(settings.Geometry.DebuggerWidth);
        commandDockWidth = new(settings.Geometry.CommandsWidth);
        sidePaneLayoutInitialized = false;
        appliedPaneLayout = null;
        initialized = true;
        ApplySettings();
        PopulateRecentMenu();
        try { if (hostingOptions.EnablePersistence) await RestoreWorkbenchAsync(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            if (!managesWindow) throw;
            await ReportErrorAsync(UiText.Get("RestoreWorkbenchFailed"), exception);
        }
        if (Workbench.Sessions.Count == 0 && hostingOptions.CreateInitialSession) await NewSessionAsync();
        if (hostingOptions.EnablePersistence)
        {
            if (managesWindow) await GuardAsync(RecoverScriptsAsync);
            else await RecoverScriptsAsync();
        }
        foreach (var path in startupFiles.Where(path => !path.StartsWith("--", StringComparison.Ordinal)))
        {
            if (managesWindow) await GuardAsync(() => OpenFileAsync(path));
            else await OpenFileAsync(path);
        }
        ObjectDisposedException.ThrowIf(windowClosed, this);
        outputTimer.Start();
        if (hostingOptions.EnablePersistence) persistenceTimer.Start();
        if (managesWindow) await GuardAsync(() => SaveWorkbenchAsync());
        else await SaveWorkbenchAsync();
        ObjectDisposedException.ThrowIf(windowClosed, this);
        IsEnabled = true;
        if (hostingOptions.ShowScriptPane) ScriptEditor.TextArea.Focus();
        else FocusConsoleInput();
        startupComplete = true;
        await OpenActivatedFilesAsync();
        if (hostingOptions.EnableUpdateChecks && settings.CheckForUpdates)
            Dispatcher.UIThread.Post(async () => await CheckForUpdatesAsync(automatic: true));
    }

    private DebugLocation? CurrentFileDebugLocation() =>
        displayedSession is { } session && displayedFile is { } file && FileInCurrentRunspace(session, file)
            ? session.DebugLocation : null;

    private async Task<SessionModel> NewSessionAsync(System.Management.Automation.Runspaces.RunspaceConnectionInfo? connection = null,
        string? name = null, bool createDocument = true)
    {
        var session = new SessionModel(name ?? $"PowerShell {++sessionNumber}", hostingOptions.SnippetDirectory);
        if (name is not null) sessionNumber = Math.Max(sessionNumber, int.Parse(name["PowerShell ".Length..]));
        Workbench.Sessions.Add(session);
        Workbench.SelectedSession = session;
        if (createDocument) NewFile();
        DisplaySession();
        try
        {
            await session.Engine.InitializeAsync();
            session.Console.HidePrompt();
            session.Console.Append(new($"PowerShell {session.Engine.Version}\nCopyright (c) Microsoft Corporation.\n\n", OutputKind.Output));
            if (settings.LoadProfiles) await LoadProfilesAsync(session);
            await RestoreDebuggerSettingsAsync(session);
            if (connection is not null) await session.Engine.ConnectAsync(connection);
            if (connection is null && hostingOptions.EnableCommandsPane) await RefreshCommandsAsync(session);
        }
        catch (Exception exception) when (exception is RuntimeException or InvalidOperationException or IOException)
        {
            if (!managesWindow) throw;
            session.Console.Append(new($"Session initialization failed: {exception.Message}\n", OutputKind.Error));
            await ReportErrorAsync("Could not initialize PowerShell", exception);
        }
        RefreshState();
        FocusConsoleInput();
        return session;
    }

    private void NewFile()
    {
        if (Workbench.SelectedSession is not { } session) return;
        string name;
        do { name = $"Untitled{++fileNumber}.ps1"; }
        while (Workbench.Sessions.SelectMany(candidate => candidate.Files).Any(tab => tab.File.Name == name));
        var file = new ScriptTab(new ScriptFile(name));
        session.Files.Add(file);
        session.SelectedFile = file;
        DisplayFile();
    }

    private void OnSessionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.Source == SessionTabs) DisplaySession();
    }

    private void OnFileChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.Source != FileTabs) return;
        if (Workbench.SelectedSession is { } session && FileTabs.SelectedItem is ScriptTab file &&
            session.Files.Contains(file) && session.SelectedFile != file)
            session.SelectedFile = file;
        DisplayFile();
    }

    private void DisplaySession()
    {
        var next = Workbench.SelectedSession;
        if (displayedSession == next) return;
        Completion?.Close();
        completionTimer.Stop();
        if (displayedSession is not null)
            displayedSession.ConsoleCaretOffset = ConsoleEditor.CaretOffset;
        displayedSession = next;
        RefreshIseMenus();
        WatchExpression.Text = "";
        RenderDebugger();
        completionNotice = null;
        SetCommandModules();
        RefreshExecutionDashboard();
        if (next is null) return;
        ConsoleEditor.Document = next.ConsoleDocument;
        ConsoleEditor.TextArea.ReadOnlySectionProvider = next.Console;
        ConsoleEditor.CaretOffset = Math.Min(next.ConsoleCaretOffset, next.ConsoleDocument.TextLength);
        DisplayFile();
        RefreshState();
        ConsoleEditor.ScrollToEnd();
    }

    private void DisplayProgress(ProgressUpdate? progress)
    {
        ProgressPanel.IsVisible = progress is not null;
        ScriptProgress.IsIndeterminate = progress is { Percent: < 0 };
        ScriptProgress.Value = Math.Max(0, progress?.Percent ?? 0);
        ProgressText.Text = progress is null ? "" : progress.Activity + " - " + progress.Status;
    }

    private void DisplayFile()
    {
        var next = Workbench.SelectedSession?.SelectedFile;
        if (next == displayedFile) return;
        if (displayedFile is not null)
        {
            displayedFile.File.CaretOffset = ScriptEditorControl.CaretOffset;
            if (ScriptEditor.Document == displayedFile.Document)
                displayedFile.ViewState = ScriptViewState.Capture(ScriptEditor.TextArea, folding);
        }
        displayedFile = next;
        Completion?.Close();
        if (folding is not null) FoldingManager.Uninstall(folding);
        folding = null;
        ScriptEditorControl.Document = next?.Document ?? new TextDocument();
        if (ScriptEditor.Document is not null) folding = FoldingManager.Install(ScriptEditor.TextArea);
        ScriptEditorControl.CaretOffset = Math.Min(next?.File.CaretOffset ?? 0, ScriptEditorControl.Document.TextLength);
        if (next is not null && ScriptEditor.Document == next.Document)
            next.ViewState?.Restore(ScriptEditor.TextArea, settings.ShowOutlining ? folding : null);
        AnalyzeScript();
        RefreshCaret();
        RefreshState();
    }

    private void FlushOutput()
    {
        if (windowClosed) return;
        RefreshExecutionDashboard();
        var refresh = false;
        foreach (var session in Workbench.Sessions)
        {
            if (session.FlushOutput() && session == displayedSession)
            {
                refresh = true;
                if (Completion?.TextArea == ConsoleEditor.TextArea) Completion.Close();
                ConsoleEditor.TextArea.TextView.Redraw();
                ConsoleEditor.ScrollToEnd();
            }
        }
        if (refresh) RefreshState();
    }

    private async void AnalyzeScript()
    {
        if (!windowClosed) await GuardAsync(async () => await ScriptEditorControl.AnalyzeAsync());
    }

    private void ApplyScriptAnalysis()
    {
        if (windowClosed) return;
        var result = ScriptEditorControl.Analysis;
        colorizer.Analysis = result.State == EditorAnalysisState.Available && scriptAnalysis.Version == result.Version
            ? scriptAnalysis.Parsed : null;
        ScriptEditor.TextArea.TextView.Redraw();
        breakpointMargin.InvalidateVisual();
        // Keep collapsed regions in place until the parser can reconcile their ranges.
        if (!settings.ShowOutlining || result.State != EditorAnalysisState.Pending)
            folding?.UpdateFoldings(settings.ShowOutlining && colorizer.Analysis is { } parsed
                ? parsed.Folds.Select(f => new NewFolding(f.Start, f.End)) : [], -1);
        FoldButton.IsEnabled = CanToggleFolds;
        DiagnosticButton.IsVisible = Diagnostics.IsVisible = !result.Diagnostics.IsEmpty;
        var count = result.Diagnostics.Length;
        DiagnosticCount.Text = count == 1 ? UiText.Get("SingleError") : string.Format(UiText.Get("ErrorCount"), count);
        AutomationProperties.SetName(DiagnosticButton, $"{DiagnosticCount.Text}. {UiText.Get("NextDiagnostic")}");
        Diagnostics.Text = string.Join("  |  ", result.Diagnostics.Take(3).Select(
            diagnostic => $"Line {ScriptEditorControl.Document.GetLineByOffset(diagnostic.Span.Start).LineNumber}: {diagnostic.Message}"));
    }

    private void OnNextDiagnostic(object? sender, RoutedEventArgs e)
    {
        var issues = ScriptEditorControl.Analysis.Diagnostics;
        if (issues.IsEmpty) return;
        var caret = ScriptEditor.CaretOffset;
        var offset = issues.Select(item => item.Span.Start).Where(start => start > caret).DefaultIfEmpty(issues[0].Span.Start).Min();
        foreach (var fold in (folding?.AllFoldings ?? []).Where(f => f.StartOffset < offset && f.EndOffset > offset))
            fold.IsFolded = false;
        ScriptEditor.TextArea.ClearSelection();
        ScriptEditor.CaretOffset = Math.Min(ScriptEditor.Document.TextLength, offset);
        ScriptEditor.ScrollTo(ScriptEditor.TextArea.Caret.Line, ScriptEditor.TextArea.Caret.Column);
        ScriptEditor.TextArea.Focus();
    }

    private void RefreshCaret()
    {
        var editor = editTarget as TextEditor ?? ScriptEditor;
        CaretText.Text = string.Format(UiText.Get("Caret"), editor.TextArea.Caret.Line, editor.TextArea.Caret.Column);
        EncodingText.Text = displayedFile?.File.EncodingName ?? "";
        if (managesWindow && hostWindow is not null)
            hostWindow.Title = $"{displayedFile?.File.Title ?? "Iseberg"} - Iseberg - PowerShell 7 ISE";
    }

    private void RefreshState()
    {
        RefreshExecutionDashboard();
        SessionTabs.IsVisible = hostingOptions.ShowSessionTabs && Workbench.ShowSessionTabs;
        var state = displayedSession?.Engine.State ?? SessionState.Starting;
        var ready = state == SessionState.Ready;
        var paused = displayedSession?.Engine.IsDebuggerPaused == true;
        var nested = displayedSession?.Engine.IsNestedPromptActive == true;
        RunLabel.Text = paused ? UiText.Get("Continue").Replace("_", "") : UiText.Get("RunButton");
        RunGlyph.Kind = paused ? "Continue" : "Run";
        var runName = UiText.Get(paused ? "Continue" : "Run").Replace("_", "");
        AutomationProperties.SetName(RunButton, runName);
        ToolTip.SetTip(RunButton, $"{runName} (F5)");
        UpdateStatusDot(state);
        var validCommand = CommandForm.Result is { IsValid: true };
        CommandRunButton.IsEnabled = ready && validCommand;
        CommandCopyButton.IsEnabled = validCommand;
        CommandInsertButton.IsEnabled = validCommand && displayedFile is not null && !paused;
        CommandHelpButton.IsEnabled = ready && CommandList.SelectedItem is not null;
        CommandRefreshButton.IsEnabled = ready;
        CommandList.IsEnabled = ready;
        var canEvaluate = (paused || nested) && displayedSession?.Evaluating != true;
        CallStackList.IsEnabled = paused && canEvaluate;
        ConsoleEditor.IsReadOnly = closingInProgress || !(ready || canEvaluate);
        ScriptEditorControl.IsReadOnly = closingInProgress || paused;
        if (!ready && !canEvaluate)
        {
            completionNotice = null;
            if (Completion?.TextArea == ConsoleEditor.TextArea) Completion.Close();
            displayedSession?.Console.HidePrompt();
        }
        else displayedSession?.FlushOutput();
        StatusText.Text = state switch
        {
            SessionState.Ready => completionNotice ?? updateNotice ?? UiText.Get("Ready"),
            SessionState.Running => UiText.Get(displayedSession?.EditingBreakpoints == true ? "PauseForBreakpointEdit" : "Running"),
            SessionState.Debugging => string.Format(UiText.Get("DebugStatus"), displayedSession?.DebugLocation?.Line),
            SessionState.NestedPrompt => UiText.Get("NestedPromptStatus"),
            SessionState.Disposed => UiText.Get("SessionClosed"),
            _ => UiText.Get("Starting")
        };
        UpdateMenuState();
        UpdateBreakpointControls();
        RefreshCaret();
    }

    private async void OnAction(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string action })
            await GuardAsync(() => ActAsync(action));
    }

    private async Task ActAsync(string action)
    {
        if (closingInProgress) return;
        if (action == "CheckForUpdates" && !hostingOptions.EnableUpdateChecks ||
            action == "Commands" && !hostingOptions.EnableCommandsPane ||
            action == "DebuggerPanes" && !hostingOptions.EnableDebuggerPane)
            throw new NotSupportedException("This feature is disabled by the workbench host.");
        var session = Workbench.SelectedSession;
        switch (action)
        {
            case "New": NewFile(); break;
            case "Open": await PickFilesAsync(); break;
            case "Save": if (displayedFile is not null) await SaveFileAsync(displayedFile); break;
            case "SaveAs": if (displayedFile is not null) await SaveFileAsync(displayedFile, true); break;
            case "Encoding": await ChooseEncodingAsync(); break;
            case "Reload": if (displayedFile is not null) await ReloadFileAsync(displayedFile); break;
            case "SaveAll":
                foreach (var tab in Workbench.Sessions.SelectMany(s => s.Files).ToArray())
                    if (tab.File.IsDirty && !await SaveFileAsync(tab)) break;
                break;
            case "Close": if (session is not null && displayedFile is not null) await CloseFileAsync(session, displayedFile); break;
            case "NewSession": await NewSessionAsync(); break;
            case "NewRemoteSession": await NewRemoteSessionAsync(); break;
            case "OpenRemoteFile": await PickRemoteFileAsync(); break;
            case "ExitRemoteSession": if (session is not null) await session.Engine.ExitRemoteSessionAsync(); break;
            case "CloseSession": if (session is not null) await CloseSessionCoreAsync(session); break;
            case "Exit": CloseRequested?.Invoke(this, EventArgs.Empty); break;
            case "Undo": if (editTarget is TextBox undoBox) undoBox.Undo(); else (editTarget as TextEditor ?? ScriptEditor).Undo(); break;
            case "Redo": if (editTarget is TextBox redoBox) redoBox.Redo(); else (editTarget as TextEditor ?? ScriptEditor).Redo(); break;
            case "Cut": if (editTarget is TextBox cutBox) cutBox.Cut(); else (editTarget as TextEditor ?? ScriptEditor).Cut(); break;
            case "Copy": if (editTarget is TextBox copyBox) copyBox.Copy(); else (editTarget as TextEditor ?? ScriptEditor).Copy(); break;
            case "Paste": if (editTarget is TextBox pasteBox) pasteBox.Paste(); else (editTarget as TextEditor ?? ScriptEditor).Paste(); break;
            case "SelectAll": if (editTarget is TextBox selectBox) selectBox.SelectAll(); else (editTarget as TextEditor ?? ScriptEditor).SelectAll(); break;
            case "Find": ScriptEditorControl.ShowFind(); break;
            case "Replace": await ReplaceAsync(); break;
            case "GoToLine": await GoToLineAsync(); break;
            case "MatchBrace": case "SelectBrace": NavigateBrace(action == "SelectBrace"); break;
            case "Run": if (session?.Engine.State == SessionState.Debugging) session.Engine.Resume(DebuggerResumeAction.Continue); else await RunScriptAsync(false); break;
            case "RunSelection": await RunScriptAsync(true); break;
            case "RunWithParameters": await RunScriptAsync(false, withParameters: true); break;
            case "RunInTerminal": await RunInTerminalAsync(); break;
            case "Stop": if (session is not null) await session.Engine.StopAsync(); break;
            case "Continue": session?.Engine.Resume(DebuggerResumeAction.Continue); break;
            case "BreakAll": session?.Engine.BreakAll(); break;
            case "StepInto": session?.Engine.Resume(DebuggerResumeAction.StepInto); break;
            case "StepOver": session?.Engine.Resume(DebuggerResumeAction.StepOver); break;
            case "StepOut": session?.Engine.Resume(DebuggerResumeAction.StepOut); break;
            case "Breakpoint":
                if (session is not null && displayedFile is not null)
                    await ToggleLineBreakpointAsync(session, displayedFile);
                break;
            case "RemoveBreakpoints":
                if (session is not null)
                {
                    await PrepareBreakpointEditAsync(session);
                    await session.Engine.RemoveAllBreakpointsAsync();
                    foreach (var file in session.Files)
                        file.ClearBreakpoints();
                    await RefreshDebuggerAsync(session);
                }
                ScriptEditor.TextArea.TextView.Redraw();
                break;
            case "DebuggerPanes":
                if (session is not null)
                {
                    session.DebuggerPaneVisible = !session.DebuggerPaneVisible;
                    if (session.DebuggerPaneVisible)
                        await RefreshDebuggerAsync(session);
                    RenderDebugger();
                }
                break;
            case "RefreshDebugger": if (session is not null) await RefreshDebuggerAsync(session); break;
            case "NewBreakpoint": if (session is not null) await EditBreakpointAsync(session, true); break;
            case "EditBreakpoint": if (session is not null) await EditBreakpointAsync(session, false); break;
            case "EnableBreakpoint":
                if (session is not null && BreakpointsList.SelectedItem is DebugBreakpoint breakpoint)
                {
                    await PrepareBreakpointEditAsync(session);
                    await session.Engine.SetBreakpointEnabledAsync(breakpoint.Id, !breakpoint.Spec.Enabled);
                    ApplyBreakpointChange(session, breakpoint.Spec, breakpoint.Spec with { Enabled = !breakpoint.Spec.Enabled });
                    await RefreshDebuggerAsync(session, reconcile: true);
                }
                break;
            case "DeleteBreakpoint":
                if (session is not null && BreakpointsList.SelectedItem is DebugBreakpoint deleted)
                {
                    await PrepareBreakpointEditAsync(session);
                    await session.Engine.RemoveBreakpointAsync(deleted.Id);
                    ApplyBreakpointChange(session, deleted.Spec, null);
                    await RefreshDebuggerAsync(session, reconcile: true);
                }
                break;
            case "AddWatch":
                if (session is not null && !string.IsNullOrWhiteSpace(WatchExpression.Text))
                {
                    session.Watches.Add(WatchExpression.Text);
                    WatchExpression.Text = "";
                    await RefreshDebuggerAsync(session);
                    await SaveDebuggerSettingsAsync(session);
                    RenderDebugger();
                }
                break;
            case "RemoveWatch":
                if (session is not null && WatchesList.SelectedItem is TreeViewItem watch &&
                    WatchesList.Items.Contains(watch))
                {
                    session.Watches.RemoveAt(WatchesList.Items.IndexOf(watch));
                    await RefreshDebuggerAsync(session);
                    await SaveDebuggerSettingsAsync(session);
                    RenderDebugger();
                }
                break;
            case "Complete": await ShowCompletionAsync(); break;
            case "ShowCommand": await ShowCommandAsync(); break;
            case "Snippets": await InsertSnippetAsync(); break;
            case "CreateSnippet": await CreateSnippetAsync(); break;
            case "ImportSnippets": await ImportSnippetsAsync(); break;
            case "ExportSnippets": await ExportSnippetsAsync(); break;
            case "Clear": session?.ClearOutput(); break;
            case "Top": case "Right": case "Maximized": settings.Layout = action; ApplySettings(); break;
            case "Commands": settings.ShowCommands = !settings.ShowCommands; ApplySettings(); break;
            case "LineNumbers": settings.ShowLineNumbers = !settings.ShowLineNumbers; ApplySettings(); break;
            case "WordWrap": settings.WordWrap = !settings.WordWrap; ApplySettings(); break;
            case "ZoomIn": ZoomSlider.Value = Math.Min(400, ZoomSlider.Value + 5); break;
            case "ZoomOut": ZoomSlider.Value = Math.Max(20, ZoomSlider.Value - 5); break;
            case "Fold" when CanToggleFolds: ToggleAllFolds(); break;
            case "FocusScript": ScriptEditor.TextArea.Focus(); break;
            case "FocusConsole": if (settings.Layout == "Maximized") { settings.Layout = "Top"; ApplySettings(); } FocusConsoleInput(); break;
            case "RefreshCommands": if (session is not null) await RefreshCommandsAsync(session); break;
            case "InsertCommand": InsertCommand(); break;
            case "CopyCommand":
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException(UiText.Get("ClipboardUnavailable"));
                await clipboard.SetTextAsync(CommandForm.GetCommand());
                break;
            case "RunCommand":
                if (session is not null)
                {
                    var script = CommandForm.GetCommand();
                    await session.Engine.ExecuteAsync(script);
                    FlushOutput();
                    FocusConsoleInput();
                }
                break;
            case "CommandHelp": if (CommandList.SelectedItem is CommandDescription selected) await ShowHelpAsync(selected.Name); break;
            case "Help": await ShowHelpAsync(ScriptEditor.SelectedText.Length > 0 ? ScriptEditor.SelectedText : CommandAtCaret()); break;
            case "Profiles": if (session is not null) await LoadProfilesAsync(session); break;
            case "AutoProfiles": settings.LoadProfiles = !settings.LoadProfiles; UpdateMenuState(); await SaveSettingsAsync(); break;
            case "ExecutionPolicy":
                if (session is not null && OperatingSystem.IsWindows() &&
                    await Dialogs.ChooseAsync(HostWindow, "Execution policy",
                        "Set RemoteSigned for this application process? Local scripts can run; downloaded scripts still require a trusted signature. Machine and user settings are not changed, and Group Policy still applies.",
                        "Enable", "Cancel") == "Enable")
                    await session.Engine.ExecuteAsync("Set-ExecutionPolicy -Scope Process -ExecutionPolicy RemoteSigned -Force");
                break;
            case "Options": await OptionsAsync(); break;
            case "CheckForUpdates": await CheckForUpdatesAsync(automatic: false); break;
            case "Print": await PrintScriptAsync(); break;
            case "About":
                await Dialogs.ShowTextAsync(HostWindow, "About Iseberg",
                    $"Iseberg {ApplicationVersion}\nA cross-platform PowerShell ISE-style editor and terminal.\n\nPowerShell {session?.Engine.Version}\nAvalonia + AvaloniaEdit + PowerShell SDK\n\nSee README.md for implemented behavior and GitHub issues for remaining work.");
                break;
        }
        if (action is "Copy" or "Cut" or "Paste" or "Undo" or "Redo" or "SelectAll") FocusInput(editTarget);
        if (initialized && !closingInProgress && !windowClosed) await SaveWorkbenchAsync();
    }

    private async Task RunScriptAsync(bool selection, bool withParameters = false)
    {
        var session = displayedSession;
        var file = displayedFile;
        if (session is null || file is null) return;
        var runspaceId = session.Engine.RunspaceId;
        if (file.File.IsRemote && !FileInCurrentRunspace(session, file))
            throw new InvalidOperationException("Reopen this script in its remote connection before running it.");
        if (selection)
        {
            var text = ScriptEditorControl.CaptureText(EditorTextScope.SelectionOrCurrentLine).Text;
            if (session.Engine.State == SessionState.Debugging) await EvaluateConsoleAsync(session, text);
            else if (session.Engine.IsNestedPromptActive) await EvaluateNestedConsoleAsync(session, text);
            else await ExecuteEditorTextAsync(session, file, text, true);
        }
        else
        {
            if (withParameters && (file.File.Path is null || file.File.IsRemote || session.Engine.IsRunspacePushed))
                throw new InvalidOperationException("Run with Parameters requires a saved script in a local PowerShell session.");
            if (session.Engine.IsRemote && file.File.Path is not null && !file.File.IsRemote)
                throw new InvalidOperationException("Open or save the script on the remote machine before running a named script. F8 can run local text remotely.");
            // A host can still change the selected document or edit it behind a modal dialog.
            var document = file.File;
            var requestedText = document.Text;
            var originalPath = document.Path;
            void VerifyRequest()
            {
                VerifyOwnedFile(session, file);
                if (closingInProgress || displayedSession != session || displayedFile != file ||
                    session.Engine.RunspaceId != runspaceId || file.File != document || document.Text != requestedText ||
                    (withParameters && document.Path != originalPath) ||
                    fileOperations.Contains(file))
                    throw new InvalidOperationException("The document or connection changed. Check the script before running again.");
            }
            VerifyRequest();
            string? parameterizedScript = null;
            if (withParameters && file.File.IsDirty)
            {
                var save = await Dialogs.ChooseAsync(HostWindow, "Run with Parameters",
                    $"Save changes to {file.File.Name} before choosing parameters?", "Save", "Cancel");
                if (save != "Save") return;
                VerifyRequest();
            }
            if (!withParameters && settings.PromptToSaveBeforeRun && file.File.IsDirty)
            {
                var answer = await Dialogs.ChooseAsync(HostWindow, "Save before running", $"Save {file.File.Name} before running?", "Save", "Run without saving", "Cancel");
                if (answer is null or "Cancel") return;
                VerifyRequest();
                if (answer == "Save" && !await SaveFileAsync(file)) return;
                VerifyRequest();
                if (answer == "Run without saving")
                {
                    if (file.File.Breakpoints.Count > 0) throw new InvalidOperationException("Save this script to run with breakpoints.");
                    await ExecuteEditorTextAsync(session, file, requestedText, false);
                    await RefreshDebuggerAsync(session, reconcile: true);
                    FlushOutput(); RefreshState(); return;
                }
            }
            if (file.File.Path is not null || file.File.Breakpoints.Count > 0)
            {
                if ((file.File.IsDirty || file.File.Path is null) && !await SaveFileAsync(file)) return;
                VerifyRequest();
                if (withParameters)
                {
                    await VerifyRunTargetAsync(session, file, runspaceId);
                    VerifyRequest();
                    parameterizedScript = await PrepareScriptRunAsync(session, file);
                    if (parameterizedScript is null) return;
                    VerifyRequest();
                }
                foreach (var tab in session.Files.ToArray())
                {
                    if (!session.Files.Contains(tab) || tab.File.Path is not { } path || !FileInCurrentRunspace(session, tab)) continue;
                    var breakpoints = tab.LineBreakpoints;
                    await session.Engine.SetLineBreakpointsAsync(path, breakpoints);
                    VerifyRequest();
                    if (tab.File.Path != path || !breakpoints.SequenceEqual(tab.LineBreakpoints))
                        throw new InvalidOperationException("The breakpoints changed. Check the script before running again.");
                    tab.AcknowledgeBreakpointLines();
                }
            }
            if (file.File.Path is not null) await VerifyRunTargetAsync(session, file, runspaceId);
            VerifyRequest();
            if (parameterizedScript is not null)
                await session.Engine.ExecuteParameterizedScriptAsync(parameterizedScript, file.File.Path!);
            else if (file.File.Path is null)
                await ExecuteEditorTextAsync(session, file, requestedText, false);
            else
                await session.Engine.ExecuteAsync(requestedText, file.File.Path);
        }
        await RefreshDebuggerAsync(session, reconcile: true);
        FlushOutput();
        RefreshState();
    }

    private async void OnConsoleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (displayedSession is not { } session || session.Evaluating ||
            session.Engine.State is not (SessionState.Ready or SessionState.Debugging or SessionState.NestedPrompt)) return;
        if (Completion is not null && (e.Key == Key.Tab || e.Key == Key.Enter && settings.ConsoleCompletionOnEnter)) return;
        if (e.Key == Key.Escape)
        {
            if (Completion is not null) { Completion.Close(); e.Handled = true; return; }
            session.Input = "";
            session.Completion = null;
            FocusConsoleInput();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            if (ConsoleEditor.CaretOffset < session.Console.InputStart)
            {
                var command = session.OutputSpans.FirstOrDefault(s => s.Kind == OutputKind.Command &&
                    s.Start <= ConsoleEditor.CaretOffset && s.End > ConsoleEditor.CaretOffset && s.CodeStart >= 0);
                if (command is not null)
                    session.Input = ConsoleEditor.Document.GetText(command.CodeStart, command.End - command.CodeStart).TrimEnd('\r', '\n');
                FocusConsoleInput();
                return;
            }
            var text = session.Input;
            if (EditorAnalysis.Analyze(text).Errors.Any(error => error.IncompleteInput))
            {
                ConsoleEditor.TextArea.PerformTextInput(Environment.NewLine);
                return;
            }
            if (string.IsNullOrWhiteSpace(text)) return;
            session.Input = "";
            session.Console.HidePrompt();
            Completion?.Close();
            completionTimer.Stop();
            if (session.History.Count == 0 || session.History[^1] != text) session.History.Add(text);
            if (session.History.Count > 1000) session.History.RemoveAt(0);
            session.HistoryIndex = session.History.Count;
            session.DraftInput = "";
            session.Completion = null;
            await GuardAsync(async () =>
            {
                if (session.Engine.State == SessionState.Debugging) await EvaluateConsoleAsync(session, text);
                else if (session.Engine.IsNestedPromptActive) await EvaluateNestedConsoleAsync(session, text);
                else
                {
                    await session.Engine.ExecuteAsync(text);
                    await RefreshDebuggerAsync(session, reconcile: true);
                }
                FlushOutput();
                FocusConsoleInput();
            });
        }
        else if (e.Key is Key.Up or Key.Down && e.KeyModifiers == KeyModifiers.None && !session.Input.Contains('\n') &&
                 ConsoleEditor.CaretOffset >= session.Console.InputStart && Completion is null)
        {
            e.Handled = true;
            if (session.HistoryIndex == session.History.Count) session.DraftInput = session.Input;
            session.HistoryIndex = Math.Clamp(session.HistoryIndex + (e.Key == Key.Up ? -1 : 1), 0, session.History.Count);
            session.Input = session.HistoryIndex == session.History.Count ? session.DraftInput : session.History[session.HistoryIndex];
            FocusConsoleInput();
        }
        else if (e.Key == Key.Tab)
        {
            e.Handled = true;
            if ((session.Engine.State == SessionState.Ready || session.Engine.IsDebuggerPaused || session.Engine.IsNestedPromptActive) && ConsoleEditor.CaretOffset >= session.Console.InputStart)
                await GuardAsync(() => CompleteConsoleAsync(e.KeyModifiers.HasFlag(KeyModifiers.Shift)));
        }
    }

    private void FocusConsoleInput()
    {
        if (!hostingOptions.ShowConsolePane)
        {
            ScriptEditor.TextArea.Focus();
            return;
        }
        ConsoleEditor.TextArea.Focus();
        ConsoleEditor.CaretOffset = ConsoleEditor.Document.TextLength;
        ConsoleEditor.TextArea.ClearSelection();
        ConsoleEditor.ScrollToEnd();
    }

    private async Task CompleteConsoleAsync(bool backwards = false)
    {
        if (displayedSession is not { } session) return;
        if (completionPending) return;
        var text = session.Input;
        var revision = session.DebugRevisionCounter;
        var caret = ConsoleEditor.CaretOffset - session.Console.InputStart;
        var previous = session.Completion;
        var cycling = previous is not null && previous.LastText == text && previous.LastCaret == caret;
        var matches = cycling ? previous!.Results : await GetCompletionAsync(session, text, caret);
        if (matches is null || session != displayedSession || revision != session.DebugRevisionCounter || text != session.Input ||
            caret != ConsoleEditor.CaretOffset - session.Console.InputStart || matches.Matches.Count == 0) return;
        var index = cycling ? (previous!.Index + (backwards ? -1 : 1) + matches.Matches.Count) % matches.Matches.Count : (backwards ? matches.Matches.Count - 1 : 0);
        var original = cycling ? previous!.Original : text;
        var match = matches.Matches[index];
        session.Input = original.Remove(matches.Start, matches.Length).Insert(matches.Start, match.CompletionText);
        ConsoleEditor.CaretOffset = session.Console.InputStart + matches.Start + match.CompletionText.Length;
        session.Completion = new(original, session.Input, ConsoleEditor.CaretOffset - session.Console.InputStart, index, matches);
    }

    private void UpdateStatusDot(SessionState state) => StatusDot.Fill = DesktopTheme.Brush(state switch
    {
        SessionState.Ready => "RunInkBrush",
        SessionState.Debugging or SessionState.NestedPrompt => "ErrorInkBrush",
        SessionState.Disposed => "DisabledTextBrush",
        _ => "AccentInkBrush"
    });

    private void ApplyAppearance()
    {
        DesktopTheme.ApplyResources(this);
        var family = new FontFamily(settings.FontFamily + ", Consolas, DejaVu Sans Mono, Menlo, monospace");
        ScriptEditor.FontFamily = ConsoleEditor.FontFamily = family;
        UpdateStatusDot(displayedSession?.Engine.State ?? SessionState.Starting);
        colorizer.Theme = WorkbenchPalettes.Resolve(settings.Theme);
        IBrush ColorBrush(string key, string system) => DesktopTheme.HighContrast ? DesktopTheme.Brush(system) :
            new SolidColorBrush(Color.Parse(colorizer.Theme.Colors[key]));
        ScriptEditor.Background = ScriptPane.Background = ColorBrush("Script.Background", "WindowBrush");
        ScriptEditor.Foreground = ColorBrush("Script.Foreground", "WindowTextBrush");
        ConsolePane.Background = ColorBrush("Console.Background", "WindowBrush");
        ConsoleEditor.Background = ColorBrush("Console.TextBackground", "WindowBrush");
        ConsoleEditor.Foreground = ColorBrush("Console.Foreground", "WindowTextBrush");
        ScriptEditor.Options.HighlightCurrentLine = !DesktopTheme.HighContrast;
        ScriptEditor.LineNumbersForeground = DesktopTheme.Brush("DisabledTextBrush");
        ScriptEditor.TextArea.SelectionBrush = ConsoleEditor.TextArea.SelectionBrush = DesktopTheme.Brush("SelectionBrush");
        ScriptEditor.TextArea.SelectionForeground = ConsoleEditor.TextArea.SelectionForeground = DesktopTheme.Brush("SelectionTextBrush");
        ScriptEditor.TextArea.Caret.CaretBrush = ScriptEditor.Foreground;
        ConsoleEditor.TextArea.Caret.CaretBrush = ConsoleEditor.Foreground;
        ScriptEditor.TextArea.TextView.Redraw();
        ConsoleEditor.TextArea.TextView.Redraw();
    }

    private ContextMenu CreateEditorMenu(Control editor)
    {
        var menu = new ContextMenu();
        foreach (var action in new[] { "Undo", "Redo", "Cut", "Copy", "Paste", "SelectAll" })
        {
            var item = new MenuItem { Header = UiText.Get(action), Tag = action, Icon = new ToolbarIcon { Kind = action } };
            item.Click += OnAction;
            menu.Items.Add(item);
        }
        menu.Opening += (_, _) =>
        {
            editTarget = editor;
            foreach (var item in menu.Items.OfType<MenuItem>())
                item.IsEnabled = item.Tag is string action && CanEdit(action);
        };
        return menu;
    }

    private IEnumerable<MenuItem> ActionMenus()
    {
        foreach (var top in WorkbenchMenu.Items.OfType<MenuItem>())
            foreach (var item in top.Items.OfType<MenuItem>())
                yield return item;
    }

    private void ConfigureMenus()
    {
        var names = new[] { "FileMenu", "EditMenu", "ViewMenu", "ToolsMenu", "DebugMenu", "AddonsMenu", "HelpMenu" };
        foreach (var (menu, index) in WorkbenchMenu.Items.OfType<MenuItem>().Select((menu, index) => (menu, index)))
        {
            menu.Header = UiText.Get(names[index]);
            menu.SubmenuOpened += (_, _) => UpdateMenuState();
        }
        foreach (var item in ActionMenus())
        {
            if (item == RecentMenu) { item.Header = UiText.Get("RecentFiles"); continue; }
            if (item.Tag is not string action) continue;
            var key = action switch { "Top" => "PaneTop", "Right" => "PaneRight", "Maximized" => "PaneMaximized", "Options" => "OptionsMenu", "CheckForUpdates" => "CheckForUpdatesMenu", _ => action };
            item.Header = UiText.Get(key);
            item.Icon = new ToolbarIcon { Kind = action };
            if (action is "Top" or "Right" or "Maximized" or "Commands" or "LineNumbers" or "WordWrap" or "DebuggerPanes")
                item.ToggleType = MenuItemToggleType.CheckBox;
            AutomationProperties.SetName(item, UiText.Get(key).Replace("_", ""));
        }
        foreach (var button in WorkbenchToolbar.GetLogicalDescendants().OfType<Button>())
        {
            button.Focusable = false;
            if (button.Tag is not string action) continue;
            tools[action] = button;
            var key = action switch
            {
                "Top" => "PaneTop", "Right" => "PaneRight", "Maximized" => "PaneMaximized",
                "Fold" => "FoldAll", _ => action
            };
            var label = UiText.Get(key).Replace("_", "").TrimEnd('.');
            AutomationProperties.SetName(button, label);
            var gesture = ActionMenus().FirstOrDefault(m => m.Tag as string == action)?.InputGesture;
            ToolTip.SetTip(button, action == "Stop" ? $"{label} (Ctrl+Break)" : gesture is null ? label : $"{label} ({gesture})");
        }
    }

    private void UpdateMenuState()
    {
        if (WorkbenchMenu is null) return;
        UpdateIseMenuState(AddonsMenu);
        var state = displayedSession?.Engine.State;
        var ready = state == SessionState.Ready;
        var paused = displayedSession?.Engine.IsDebuggerPaused == true;
        var nested = displayedSession?.Engine.IsNestedPromptActive == true;
        foreach (var item in ActionMenus())
        {
            if (item.Tag is not string action) continue;
            item.IsVisible = action switch
            {
                "Commands" => hostingOptions.EnableCommandsPane,
                "DebuggerPanes" => hostingOptions.EnableDebuggerPane,
                "CheckForUpdates" => hostingOptions.EnableUpdateChecks,
                _ => true
            };
            item.IsChecked = action switch
            {
                "Top" or "Right" or "Maximized" => action == settings.Layout,
                "Commands" => settings.ShowCommands,
                "LineNumbers" => settings.ShowLineNumbers,
                "WordWrap" => settings.WordWrap,
                "AutoProfiles" => settings.LoadProfiles,
                "DebuggerPanes" => displayedSession?.DebuggerPaneVisible == true,
                _ => false
            };
            item.IsEnabled = action switch
            {
                "Run" => displayedFile is not null && (ready || paused) && displayedSession?.Evaluating != true,
                "RunWithParameters" => ready && displayedFile?.File is { Path: not null, IsRemote: false }
                    && displayedSession?.Engine.IsRunspacePushed == false && !closingInProgress,
                "RunInTerminal" => ready && displayedSession?.Engine.IsRunspacePushed == false && !closingInProgress,
                "RunSelection" => displayedFile is not null && (ready || paused || nested) && displayedSession?.Evaluating != true,
                "Stop" => state is SessionState.Running or SessionState.Debugging or SessionState.NestedPrompt,
                "StepInto" or "StepOver" or "StepOut" or "Continue" => paused && displayedSession?.Evaluating != true,
                "BreakAll" => state == SessionState.Running,
                "Breakpoint" or "RemoveBreakpoints" or "NewBreakpoint" => (ready || paused || state == SessionState.Running) &&
                    displayedSession?.Evaluating != true && displayedSession?.EditingBreakpoints != true,
                "Complete" => (ready || paused || nested) && displayedSession?.Evaluating != true,
                "Profiles" or "ShowCommand" => ready,
                "OpenRemoteFile" => (ready || paused) && displayedSession?.Engine.IsRemote == true,
                "ExitRemoteSession" => ready && displayedSession?.Engine.IsRunspacePushed == true,
                "ExecutionPolicy" => ready && OperatingSystem.IsWindows(),
                "Snippets" or "CreateSnippet" => displayedFile is not null && !paused,
                "Fold" => CanToggleFolds,
                "Close" or "CloseSession" => displayedSession is not null,
                "Save" or "SaveAs" or "Print" => displayedFile is not null,
                "Encoding" => displayedFile is not null && ready && !closingInProgress,
                "Reload" => displayedFile?.File.Path is not null && ready && !closingInProgress,
                "Undo" or "Redo" or "Cut" or "Copy" or "Paste" or "SelectAll" => CanEdit(action),
                "Replace" => !paused,
                "CheckForUpdates" => !checkingForUpdates,
                _ => true
            };
            if (!tools.TryGetValue(action, out var tool)) continue;
            tool.IsVisible = item.IsVisible;
            tool.IsEnabled = item.IsEnabled;
            tool.Classes.Set("active", item.IsChecked);
        }
    }

    private void ScheduleEditRefresh()
    {
        if (editRefreshQueued || windowClosed) return;
        editRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            editRefreshQueued = false;
            if (windowClosed) return;
            foreach (var (action, tool) in tools)
                if (action is "Undo" or "Redo" or "Cut" or "Copy" or "Paste") tool.IsEnabled = CanEdit(action);
        }, DispatcherPriority.Background);
    }

    private bool CanEdit(string action)
    {
        var target = editTarget ?? ScriptEditor;
        if (target is TextBox box)
            return action switch
            {
                "Undo" => !box.IsReadOnly && box.CanUndo,
                "Redo" => !box.IsReadOnly && box.CanRedo,
                "Copy" => box.SelectionStart != box.SelectionEnd,
                "Cut" => !box.IsReadOnly && box.SelectionStart != box.SelectionEnd,
                "SelectAll" => !string.IsNullOrEmpty(box.Text),
                "Paste" => !box.IsReadOnly && box.IsEffectivelyEnabled,
                _ => false
            };
        if (target is TextEditor { Document: { } } editor)
            return action switch
            {
                "Undo" => !editor.IsReadOnly && editor.Document.UndoStack.CanUndo,
                "Redo" => !editor.IsReadOnly && editor.Document.UndoStack.CanRedo,
                "Copy" => editor.SelectionLength > 0 || (editor.Options.CutCopyWholeLine && editor.Document.TextLength > 0),
                "Cut" => !editor.IsReadOnly && (editor.SelectionLength > 0
                    ? editor.TextArea.ReadOnlySectionProvider.GetDeletableSegments(new SimpleSegment(editor.SelectionStart, editor.SelectionLength)).Any()
                    : editor.Options.CutCopyWholeLine && editor.TextArea.ReadOnlySectionProvider.CanInsert(editor.CaretOffset)),
                "SelectAll" => editor.Document.TextLength > 0,
                "Paste" => !editor.IsReadOnly && editor.TextArea.ReadOnlySectionProvider.CanInsert(editor.CaretOffset),
                _ => false
            };
        return false;
    }

    private void ApplySettings()
    {
        CapturePaneGeometry();
        ScriptEditor.ShowLineNumbers = settings.ShowLineNumbers;
        ScriptEditor.WordWrap = settings.WordWrap;
        ScriptEditorControl.CompletionAcceptsEnter = settings.ScriptCompletionOnEnter;
        if (!settings.ScriptIntelliSense) Completion?.Close();
        if (!settings.ConsoleIntelliSense && Completion?.TextArea == ConsoleEditor.TextArea) Completion.Close();
        WorkbenchMenu.IsVisible = hostingOptions.ShowMenu;
        WorkbenchToolbar.IsVisible = hostingOptions.ShowToolbar && settings.ShowToolbar;
        WorkbenchStatusBar.IsVisible = hostingOptions.ShowStatusBar;
        SessionTabs.IsVisible = hostingOptions.ShowSessionTabs && Workbench.ShowSessionTabs;
        autoSaveTimer.Stop();
        if (hostingOptions.EnablePersistence && settings.AutoSaveMinutes > 0 && initialized)
        {
            autoSaveTimer.Interval = TimeSpan.FromMinutes(settings.AutoSaveMinutes);
            autoSaveTimer.Start();
        }
        AnalyzeScript();
        ApplyAppearance();
        ZoomSlider.Value = settings.Zoom;
        SetZoom(settings.Zoom);
        ApplySidePaneLayout();
        var right = settings.Layout == "Right";
        var maximized = settings.Layout == "Maximized" || !hostingOptions.ShowConsolePane;
        var consoleOnly = !hostingOptions.ShowScriptPane;
        var ratio = right ? settings.Geometry.RightScriptRatio : settings.Geometry.TopScriptRatio;
        PaneGrid.RowDefinitions = right || maximized || consoleOnly ? new RowDefinitions("*") : new RowDefinitions
        {
            new() { Height = new GridLength(ratio, GridUnitType.Star) },
            new() { Height = new GridLength(5) },
            new() { Height = new GridLength(1 - ratio, GridUnitType.Star) }
        };
        PaneGrid.ColumnDefinitions = !right || consoleOnly || maximized ? new ColumnDefinitions("*") : new ColumnDefinitions
        {
            new() { Width = new GridLength(1 - ratio, GridUnitType.Star) },
            new() { Width = new GridLength(5) },
            new() { Width = new GridLength(ratio, GridUnitType.Star) }
        };
        appliedPaneLayout = settings.Layout;
        Grid.SetRow(ScriptPane, 0);
        Grid.SetColumn(ScriptPane, right && !maximized && !consoleOnly ? 2 : 0);
        Grid.SetRow(ConsolePane, right || consoleOnly ? 0 : 2);
        Grid.SetColumn(ConsolePane, 0);
        Grid.SetRow(PaneSplitter, right ? 0 : 1);
        Grid.SetColumn(PaneSplitter, right ? 1 : 0);
        PaneSplitter.Width = right ? 5 : double.NaN;
        PaneSplitter.Height = right ? double.NaN : 5;
        PaneSplitter.ResizeDirection = right ? GridResizeDirection.Columns : GridResizeDirection.Rows;
        PaneSplitter.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        ScriptPane.IsVisible = hostingOptions.ShowScriptPane;
        ConsolePane.IsVisible = hostingOptions.ShowConsolePane && (!maximized || consoleOnly);
        PaneSplitter.IsVisible = !maximized && !consoleOnly;
        UpdateMenuState();
    }

    private void ApplySidePaneLayout()
    {
        var showDebugger = hostingOptions.EnableDebuggerPane && displayedSession?.DebuggerPaneVisible == true;
        var showCommands = hostingOptions.EnableCommandsPane && settings.ShowCommands;
        if (!sidePaneLayoutInitialized || showDebugger != debuggerDockVisible || showCommands != commandDockVisible)
        {
            if (sidePaneLayoutInitialized)
            {
                if (debuggerDockVisible) debuggerDockWidth = OuterGrid.ColumnDefinitions[Grid.GetColumn(DebuggerPane)].Width;
                if (commandDockVisible) commandDockWidth = OuterGrid.ColumnDefinitions[Grid.GetColumn(CommandsPane)].Width;
            }
            Grid.SetColumn(CommandsPane, showDebugger ? 4 : 2);
            Grid.SetColumn(CommandSplitter, showDebugger ? 3 : 1);
            OuterGrid.ColumnDefinitions = new ColumnDefinitions
            {
                new() { Width = new GridLength(1, GridUnitType.Star) },
                new() { Width = new GridLength(showDebugger || showCommands ? 5 : 0) },
                new() { Width = showDebugger ? debuggerDockWidth : showCommands ? commandDockWidth : new GridLength(0), MinWidth = showDebugger ? 340 : 0 },
                new() { Width = new GridLength(showDebugger && showCommands ? 5 : 0) },
                new() { Width = showDebugger && showCommands ? commandDockWidth : new GridLength(0) }
            };
            debuggerDockVisible = showDebugger;
            commandDockVisible = showCommands;
            sidePaneLayoutInitialized = true;
        }
        DebuggerPane.IsVisible = DebuggerSplitter.IsVisible = showDebugger;
        CommandsPane.IsVisible = CommandSplitter.IsVisible = showCommands;
    }

    private void OnZoomChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!initialized) return;
        settings.Zoom = e.NewValue;
        SetZoom(e.NewValue);
    }

    private void SetZoom(double percent)
    {
        ScriptEditor.FontSize = ConsoleEditor.FontSize = settings.FontSize * 4 / 3 * percent / 100;
        ZoomText.Text = $"{percent:0}%";
    }

    private async Task LoadProfilesAsync(SessionModel session)
    {
        await session.Engine.ExecuteAsync("""
            foreach ($profilePath in @($PROFILE.AllUsersAllHosts, $PROFILE.AllUsersCurrentHost, $PROFILE.CurrentUserAllHosts, $PROFILE.CurrentUserCurrentHost)) {
                if (Test-Path -LiteralPath $profilePath) { . $profilePath }
            }
            """);
    }

    private async Task OptionsAsync()
    {
        completionTimer.Stop();
        Completion?.Close();
        var previousFocus = editTarget;
        var dialog = new OptionsWindow(settings, async updated =>
        {
            CapturePaneGeometry();
            updated.Geometry = settings.Copy().Geometry;
            updated.DebuggerSessions = settings.Copy().DebuggerSessions;
            updated.Normalize();
            await SaveSettingsAsync(updated);
            settings = updated;
            ApplySettings();
            PopulateRecentMenu();
        });
        await dialog.ShowDialog(HostWindow);
        FocusInput(previousFocus);
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (await HandleIseShortcutAsync(e)) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (e.Key == Key.F10 && hostingOptions.ShowMenu && displayedSession?.Engine.State != SessionState.Debugging)
        {
            WorkbenchMenu.SelectedIndex = 0;
            WorkbenchMenu.Items.OfType<MenuItem>().First().Focus(NavigationMethod.Tab);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Tab && ctrl)
        {
            var files = Workbench.SelectedSession?.Files;
            if (files is { Count: > 1 })
            {
                var index = files.IndexOf(Workbench.SelectedSession!.SelectedFile!);
                Workbench.SelectedSession.SelectedFile = files[(index + (shift ? files.Count - 1 : 1)) % files.Count];
                DisplayFile(); ScriptEditor.TextArea.Focus();
            }
            e.Handled = true; return;
        }
        if (e.Key == Key.F6)
        {
            var panes = new Control[] { ScriptEditor, ConsoleEditor, CommandSearch, DebuggerTabs }.Where(c => c.IsEffectivelyVisible && c.IsEffectivelyEnabled).ToArray();
            var index = Array.FindIndex(panes, pane => pane.IsKeyboardFocusWithin);
            if (index < 0) index = Array.IndexOf(panes, editTarget);
            FocusInput(panes[(index + (shift ? panes.Length - 1 : 1) + panes.Length) % panes.Length]);
            e.Handled = true; return;
        }
        string? action = e.Key switch
        {
            Key.F5 => shift ? "Stop" : "Run",
            Key.F8 => "RunSelection",
            Key.F9 => ctrl && shift ? "RemoveBreakpoints" : "Breakpoint",
            Key.F10 when displayedSession?.Engine.State == SessionState.Debugging => "StepOver",
            Key.F11 => shift ? "StepOut" : "StepInto",
            Key.F1 => ctrl ? "ShowCommand" : "Help",
            Key.Pause when ctrl => e.KeyModifiers.HasFlag(KeyModifiers.Alt) ? "BreakAll" : "Stop",
            Key.N when ctrl => "New",
            Key.O when ctrl => "Open",
            Key.P when ctrl => "Print",
            Key.S when ctrl => shift ? "SaveAs" : "Save",
            Key.W when ctrl => shift ? "CloseSession" : "Close",
            Key.T when ctrl => "NewSession",
            Key.F when ctrl => "Find",
            Key.H when ctrl => "Replace",
            Key.G when ctrl => "GoToLine",
            Key.OemCloseBrackets when ctrl => shift ? "SelectBrace" : "MatchBrace",
            Key.J when ctrl => "Snippets",
            Key.L when ctrl => "Clear",
            Key.I when ctrl => "FocusScript",
            Key.D when ctrl => "FocusConsole",
            Key.D1 when ctrl => "Top",
            Key.D2 when ctrl => "Right",
            Key.D3 when ctrl => "Maximized",
            Key.C when ctrl && shift => "Commands",
            Key.C when ctrl && displayedSession?.Engine.State is SessionState.Running or SessionState.Debugging or SessionState.NestedPrompt => "Stop",
            Key.Space when ctrl => "Complete",
            Key.OemPlus or Key.Add when ctrl => "ZoomIn",
            Key.OemMinus or Key.Subtract when ctrl => "ZoomOut",
            _ => null
        };
        if (action is null) return;
        e.Handled = true;
        await GuardAsync(() => ActAsync(action));
    }

    private void FocusInput(Control? target)
    {
        if (target is null || !target.IsEffectivelyVisible || !target.IsEffectivelyEnabled) target = ScriptEditor;
        if (target is TextEditor editor) editor.TextArea.Focus();
        else target.Focus();
    }

    internal async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { /* Superseded editor requests and canceled UI actions are expected. */ }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or RuntimeException or JsonException or NotSupportedException or System.Text.DecoderFallbackException or System.Xml.XmlException or AggregateException or System.ComponentModel.Win32Exception)
        {
            await ReportErrorAsync("Operation failed", exception);
        }
    }

    private async Task ReportErrorAsync(string title, Exception exception)
    {
        System.Diagnostics.Trace.TraceError("{0}: {1}", title, exception);
        ErrorOccurred?.Invoke(this, new WorkbenchErrorEventArgs(title, exception));
        if (windowClosed) return;
        StatusText.Text = title + ": " + exception.Message;
        if (hostingOptions.ShowErrorDialogs) await Dialogs.ChooseAsync(HostWindow, title, exception.Message, "OK");
    }
}
