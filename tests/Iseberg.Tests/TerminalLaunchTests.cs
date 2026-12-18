using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Iseberg.Core;
using Xunit;

namespace Iseberg.Tests;

[Collection(PowerShellPolicyCollection.Name)]
public sealed class TerminalLaunchTests
{
    [Fact]
    public async Task WindowsBatchFilesCannotImplicitlyReinterpretLiteralArguments()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var extension in new[] { ".cmd", ".BAT" })
        {
            var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + extension);
            try
            {
                await File.WriteAllTextAsync(file, "@exit /b 0");
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    TerminalApplication.RunAsync(file, ["a %TEMP% & b"], Path.GetTempPath()));
                Assert.Contains("command interpreter", error.Message);
            }
            finally { File.Delete(file); }
        }
    }

    [Fact]
    public async Task LauncherUsesTheTabsLocationAndBindsArgumentsWithoutEchoOrFunctionLookup()
    {
        var folder = Directory.CreateTempSubdirectory("iseberg-terminal-");
        try
        {
            await using var session = new PowerShellSession();
            var output = new ConcurrentQueue<OutputEntry>();
            session.Output += output.Enqueue;
            await session.InitializeAsync();
            await session.ExecuteAsync($"Set-Location -LiteralPath '{folder.FullName.Replace("'", "''")}'; " +
                "function Start-IsebergTerminal { 'intercepted' }");
            var defaults = await session.GetTerminalDefaultsAsync();
            Assert.Equal(folder.Name, Path.GetFileName(defaults.Directory));
            output.Clear();
            await session.RunInTerminalAsync("iseberg-missing-" + Guid.NewGuid().ToString("N"),
                ["'; Write-Output 'argument-marker'", "with space", ""], defaults.Directory).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains(output, item => item.Kind == OutputKind.Error && item.Text.Contains("was not found"));
            Assert.DoesNotContain(output, item => item.Text.Contains("argument-marker") || item.Text.Contains("intercepted"));
            Assert.Equal(SessionState.Ready, session.State);
            await session.ExecuteAsync("'after-terminal'");
            Assert.Contains(output, item => item.Kind == OutputKind.Output && item.Text.Contains("after-terminal"));
        }
        finally { folder.Delete(); }
    }

    [AvaloniaFact]
    public async Task PickerChecksSavedScriptAndProgramTargetsAndCancelClearsArguments()
    {
        var control = new WorkbenchControl(new() { EnableCommandsPane = false });
        var host = new Window { Content = control };
        try
        {
            host.Show();
            await control.InitializeAsync();
            control.CreateDocument("'unsaved'");
            var opening = control.RunInTerminalAsync();
            var dialog = await WaitForPickerAsync(host, opening);
            var mode = dialog.FindControl<ComboBox>("TerminalMode")!;
            var run = dialog.FindControl<Button>("TerminalRun")!;
            Assert.False(run.IsDefault);
            mode.SelectedIndex = 1;
            Assert.False(run.IsEnabled);
            Assert.False(dialog.FindControl<Button>("TerminalUseScript")!.IsEnabled);
            mode.SelectedIndex = 2;
            Assert.False(run.IsEnabled);
            var arguments = dialog.FindControl<TextBox>("TerminalArguments")!;
            Assert.False(arguments.IsUndoEnabled);
            arguments.Text = "one; two\n$env:PATH";
            dialog.FindControl<TextBox>("TerminalExecutable")!.Text = "iseberg-missing";
            Dispatcher.UIThread.RunJobs();
            Assert.True(run.IsEnabled);
            dialog.FindControl<Button>("TerminalCancel")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await opening.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(string.IsNullOrEmpty(arguments.Text));
            Assert.Equal(SessionState.Ready, control.Workbench.SelectedSession!.Engine.State);
        }
        finally { await control.DisposeAsync(); host.Close(); }
    }

    [AvaloniaFact]
    public async Task WindowsPickerLaunchesTheSavedScriptOnceWithLiteralArgumentsAndReturnsItsExitCode()
    {
        if (!OperatingSystem.IsWindows()) return;
        var control = new WorkbenchControl(new() { EnableCommandsPane = false });
        var host = new Window { Content = control };
        var folder = Directory.CreateTempSubdirectory("iseberg-terminal-");
        var path = Path.Combine(folder.FullName, "test [1] & 2.ps1");
        var result = Path.Combine(folder.FullName, "result.txt");
        var previousPolicy = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference");
        try
        {
            host.Show();
            await control.InitializeAsync();
            var engine = control.Workbench.SelectedSession!.Engine;
            await engine.ExecuteAsync("Set-ExecutionPolicy -Scope Process -ExecutionPolicy RemoteSigned -Force");
            var tab = control.CreateDocument(
                "[IO.File]::AppendAllText((Join-Path $PSScriptRoot 'result.txt'), ($args -join '|')); exit 5");
            Assert.True(await control.SaveDocumentAsync(tab, path));
            var entries = new ConcurrentQueue<OutputEntry>();
            engine.Output += entries.Enqueue;
            var opening = control.RunInTerminalAsync();
            var dialog = await WaitForPickerAsync(host, opening);
            dialog.FindControl<ComboBox>("TerminalMode")!.SelectedIndex = 1;
            dialog.FindControl<TextBox>("TerminalArguments")!.Text = "argument-marker & $env:PATH\r\narg 2\r\n";
            dialog.FindControl<CheckBox>("TerminalKeepOpen")!.IsChecked = false;
            dialog.FindControl<Button>("TerminalUseScript")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var run = dialog.FindControl<Button>("TerminalRun")!;
            Assert.True(run.IsEnabled);
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await opening.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("argument-marker & $env:PATH|arg 2", await File.ReadAllTextAsync(result));
            Assert.DoesNotContain(entries, entry => entry.Text.Contains("argument-marker"));
            await engine.ExecuteAsync("'status=' + $LASTEXITCODE");
            Assert.Contains(entries, entry => entry.Kind == OutputKind.Output && entry.Text.Contains("status=5"));
            Assert.Equal(SessionState.Ready, engine.State);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", previousPolicy);
            await control.DisposeAsync();
            host.Close();
            File.Delete(result);
            File.Delete(path);
            folder.Delete();
        }
    }

    [AvaloniaFact]
    public async Task PickerRejectsAnEditAfterTheDialogOpens()
    {
        var control = new WorkbenchControl(new() { EnableCommandsPane = false });
        var host = new Window { Content = control };
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + " test.ps1");
        try
        {
            host.Show();
            await control.InitializeAsync();
            var tab = control.CreateDocument("'saved'");
            Assert.True(await control.SaveDocumentAsync(tab, path));
            var opening = control.RunInTerminalAsync();
            var dialog = await WaitForPickerAsync(host, opening);
            dialog.FindControl<ComboBox>("TerminalMode")!.SelectedIndex = 1;
            dialog.FindControl<TextBox>("TerminalExecutable")!.Text = Path.Combine(
                Path.GetTempPath(), Guid.NewGuid().ToString("N"), OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh");
            dialog.FindControl<Button>("TerminalUseScript")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Path.GetDirectoryName(path), dialog.FindControl<TextBox>("TerminalDirectory")!.Text);
            var run = dialog.FindControl<Button>("TerminalRun")!;
            Assert.True(run.IsEnabled);
            tab.Document.Text = "'edited'";
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => opening.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("script changed", error.Message);
            Assert.Equal(SessionState.Ready, control.Workbench.SelectedSession!.Engine.State);
        }
        finally { await control.DisposeAsync(); host.Close(); File.Delete(path); }
    }

    private static async Task<Window> WaitForPickerAsync(Window host, Task opening)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (host.OwnedWindows.FirstOrDefault(window => window.Name == "TerminalWindow") is { } dialog) return dialog;
            if (opening.IsCompleted)
            {
                await opening;
                throw new InvalidOperationException("The terminal picker did not open.");
            }
            await Task.Delay(10, timeout.Token);
        }
    }
}
