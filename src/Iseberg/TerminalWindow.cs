using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace Iseberg;

internal sealed record TerminalLaunch(string Executable, string[] Arguments, string Directory, bool RunsScript);

internal sealed class TerminalWindow : Window
{
    private enum Target { PowerShell, Script, Program }

    public TerminalWindow(string tab, string directory, string? powerShell, string? script)
    {
        ClassicDialog.Apply(this);
        Name = "TerminalWindow";
        Title = "Run in Terminal";
        Width = 620;
        Height = 575;
        MinWidth = 430;
        MinHeight = 340;
        CanResize = true;

        var body = new StackPanel { Spacing = 9, Margin = new Thickness(0, 0, 10, 0) };
        var mode = new ComboBox
        {
            Name = "TerminalMode", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "New PowerShell session", "Current saved script", "Native application" },
            SelectedIndex = 0
        };
        Target Selected() => (Target)mode.SelectedIndex;
        var explanation = Label("");
        var executable = new TextBox { Name = "TerminalExecutable", Height = 30, IsUndoEnabled = false };
        var browseProgram = new Button { Name = "TerminalBrowseExecutable", Content = "Browse...", MinWidth = 85 };
        var location = new TextBox { Name = "TerminalDirectory", Text = directory, Height = 30 };
        var browseFolder = new Button { Name = "TerminalBrowseFolder", Content = "Browse...", MinWidth = 85 };
        var reset = new Button { Name = "TerminalUseTab", Content = "Tab folder" };
        var useScript = new Button { Name = "TerminalUseScript", Content = "Script folder", IsEnabled = script is not null };
        var keepOpen = new CheckBox { Name = "TerminalKeepOpen", Content = "Keep PowerShell open after the script finishes", IsChecked = true };
        var arguments = new TextBox
        {
            Name = "TerminalArguments", Height = 78, IsUndoEnabled = false, AcceptsReturn = true,
            PlaceholderText = "One argument per line, without surrounding quotes"
        };
        var argumentGroup = new StackPanel
        {
            Spacing = 5,
            Children =
            {
                Label("Arguments"), arguments,
                Label("Each line is a separate argument. The operating system can show arguments in process listings. Enter passwords in the terminal.")
            }
        };
        var problem = Label("");
        problem.Name = "TerminalValidation";
        var go = new Button { Name = "TerminalRun", MinWidth = 106, HorizontalContentAlignment = HorizontalAlignment.Center };
        var cancel = new Button { Name = "TerminalCancel", Content = UiText.Get("Cancel"), IsCancel = true, MinWidth = 76 };

        AutomationProperties.SetName(mode, "Launch target");
        AutomationProperties.SetName(executable, "Executable");
        AutomationProperties.SetName(browseProgram, "Browse for executable");
        AutomationProperties.SetName(location, "Working directory");
        AutomationProperties.SetName(browseFolder, "Browse for working directory");
        AutomationProperties.SetName(arguments, "Arguments, one per line");
        ToolTip.SetTip(reset, directory);
        if (script is not null) ToolTip.SetTip(useScript, Path.GetDirectoryName(script));

        body.Children.Add(Label(tab + "   /   Local computer", bold: true));
        body.Children.Add(mode);
        body.Children.Add(explanation);
        body.Children.Add(Label("Executable"));
        body.Children.Add(PickerRow(executable, browseProgram));
        body.Children.Add(Label("Working directory"));
        body.Children.Add(PickerRow(location, browseFolder));
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { reset, useScript } });
        body.Children.Add(keepOpen);
        body.Children.Add(argumentGroup);
        body.Children.Add(Label("A separate terminal opens with its own variables and modules. This tab waits until you exit. Stop ends the launched process and its children."));
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { go, cancel }
        };
        var grid = new Grid { RowDefinitions = new("*,Auto,Auto"), Margin = new(18), RowSpacing = 10 };
        grid.Children.Add(new ScrollViewer { Content = body });
        Grid.SetRow(problem, 1);
        Grid.SetRow(actions, 2);
        grid.Children.Add(problem);
        grid.Children.Add(actions);
        Content = grid;
        Dialogs.RegisterNames(this);

        void Validate()
        {
            var app = executable.Text?.Trim() ?? "";
            var path = location.Text?.Trim() ?? "";
            var shell = Selected() != Target.Program;
            var issue = Selected() == Target.Script && script is null
                ? "Save a local .ps1 file and reopen this dialog to run it."
                : shell && (app.Length == 0 || !Path.IsPathFullyQualified(app) || !IsPowerShell(app))
                ? "Choose the installed PowerShell 7 executable (pwsh). The embedded engine does not include a terminal."
                : app.Length == 0 || app.Contains('\0')
                ? "Enter an application name or choose an executable."
                : !Path.IsPathFullyQualified(app) && (app.Any(char.IsWhiteSpace) || app.IndexOfAny(['/', '\\']) >= 0)
                ? "Use a full path or a program name. Enter arguments separately."
                : !Path.IsPathFullyQualified(path) || path.Contains('\0')
                ? "Choose a full working directory path."
                : arguments.Text?.Contains('\0') == true
                ? "Arguments cannot contain a NUL character."
                : "";
            problem.Text = issue;
            problem.IsVisible = issue.Length != 0;
            go.IsEnabled = issue.Length == 0;
        }

        void ChangeTarget()
        {
            var target = Selected();
            executable.Text = target == Target.Program ? "" : powerShell ?? "";
            executable.PlaceholderText = target == Target.Program ? "Application name or full path" : "Choose pwsh";
            arguments.Text = "";
            argumentGroup.IsVisible = target != Target.PowerShell;
            keepOpen.IsVisible = target == Target.Script;
            explanation.Text = target switch
            {
                Target.Script when script is not null => "PowerShell will run this file without loading profiles.\n" + script,
                Target.Script => "Only saved local scripts can run here.",
                Target.Program => "Start an interactive program with a real keyboard and console.",
                _ => "Open a clean PowerShell 7 prompt without loading profiles."
            };
            go.Content = target switch
            {
                Target.Script => "Run script",
                Target.Program => "Start application",
                _ => "Open terminal"
            };
            Validate();
        }

        async Task PickAsync(bool folder)
        {
            try
            {
                var path = folder
                    ? (await StorageProvider.OpenFolderPickerAsync(new() { Title = "Working directory", AllowMultiple = false })).FirstOrDefault()?.TryGetLocalPath()
                    : (await StorageProvider.OpenFilePickerAsync(new() { Title = "Select executable", AllowMultiple = false })).FirstOrDefault()?.TryGetLocalPath();
                if (path is null || !IsVisible) return;
                if (folder) location.Text = path;
                else
                {
                    executable.Text = path;
                    if (Selected() != Target.Program && IsPowerShell(path)) powerShell = path;
                }
                Validate();
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
            {
                problem.Text = "The picker is unavailable. Enter the full path in the text field.";
                problem.IsVisible = true;
            }
        }

        browseProgram.Click += async (_, _) => await PickAsync(false);
        browseFolder.Click += async (_, _) => await PickAsync(true);
        reset.Click += (_, _) => location.Text = directory;
        useScript.Click += (_, _) => location.Text = Path.GetDirectoryName(script);
        mode.SelectionChanged += (_, _) => ChangeTarget();
        executable.TextChanged += (_, _) => Validate();
        location.TextChanged += (_, _) => Validate();
        arguments.TextChanged += (_, _) => Validate();
        cancel.Click += (_, _) => Close(null);
        go.Click += (_, _) =>
        {
            Validate();
            if (!go.IsEnabled) return;
            var target = Selected();
            var values = new List<string>();
            if (target != Target.Program) values.AddRange(["-NoLogo", "-NoProfile"]);
            if (target == Target.Script)
            {
                if (keepOpen.IsChecked == true) values.Add("-NoExit");
                values.Add("-File");
                values.Add(script!);
            }
            if (target != Target.PowerShell && arguments.Text is { Length: > 0 } text)
            {
                var lines = text.ReplaceLineEndings("\n");
                if (lines.EndsWith('\n')) lines = lines[..^1];
                values.AddRange(lines.Split('\n'));
            }
            Close(new TerminalLaunch(executable.Text!.Trim(), values.ToArray(), location.Text!.Trim(), target == Target.Script));
        };
        Closed += (_, _) => arguments.Text = "";
        ChangeTarget();
        Opened += (_, _) => mode.Focus();
    }

    private static bool IsPowerShell(string file) => OperatingSystem.IsWindows()
        ? string.Equals(Path.GetFileName(file), "pwsh.exe", StringComparison.OrdinalIgnoreCase)
        : Path.GetFileName(file) == "pwsh";

    private static TextBlock Label(string text, bool bold = false) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal };

    private static Grid PickerRow(TextBox entry, Button browse)
    {
        var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(browse, 1);
        row.Children.Add(entry);
        row.Children.Add(browse);
        return row;
    }
}
