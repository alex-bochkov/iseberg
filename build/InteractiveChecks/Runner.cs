using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Iseberg;
using Iseberg.Core;
using State = Iseberg.Core.SessionState;

internal static class Runner
{
    [STAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        var worker = args.SingleOrDefault();
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (!e.IsTerminating) return;
            Console.Error.WriteLine("Unhandled exception in " + (worker ?? "workbench") + ": " + e.ExceptionObject);
            Console.Error.Flush();
            Environment.Exit(86); // Do not wait for a system crash dialog in CI.
        };
        AppBuilder.Configure<Iseberg.App>().UsePlatformDetect().SetupWithoutStarting();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(worker is null ? 210 : 40));
        int status = 2;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                // Only windows in this test process are affected. No desktop input is sent.
                Window.WindowOpenedEvent.AddClassHandler<Window>((w, _) => { w.ShowInTaskbar = false; w.Opacity = 0; });
                var suite = new Suite();
                await suite.Run(worker);
                status = 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); }
            finally { deadline.Cancel(); }
        });
        Dispatcher.UIThread.MainLoop(deadline.Token);
        return status;
    }

    internal static void Report(string id, string group, string name, string status, string evidence) =>
        Console.WriteLine("CASE " + JsonSerializer.Serialize(new { id, group, name, status, evidence }));
}

internal sealed partial class Suite
{
    private readonly WorkbenchControl app = new(new WorkbenchOptions
    {
        EnableCommandsPane = false,
        EnablePersistence = false,
        EnableUpdateChecks = false,
        SnippetDirectory = Path.Combine(AppContext.BaseDirectory, "test-snippets"),
        Preferences = new UserSettings { LoadProfiles = false, PromptToSaveBeforeRun = false }
    });
    private readonly Window owner = new()
    {
        ShowInTaskbar = false,
        ShowActivated = false,
        Opacity = 0,
        Width = 1040,
        Height = 720,
        Title = "Iseberg compatibility checks"
    };
    private SessionModel tab = null!;
    private PowerShellSession Engine => tab.Engine;
    private readonly ConcurrentQueue<OutputEntry> log = new();
    private string? pendingChoice;
    private volatile bool unexpectedChoice;

    private string Output => string.Concat(log.Where(e => e.Kind == OutputKind.Output).Select(e => e.Text));
    private bool Errors => log.Any(e => e.Kind == OutputKind.Error);
    private const string Dummy = "Probe_9x7";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private const string FollowUp = "if ($script:probeMarker -eq 2657) { 'REUSE-OK' }";

    public async Task Run(string? worker)
    {
        owner.Content = app;
        owner.Show();
        try
        {
            await app.InitializeAsync().WaitAsync(Limit);
            tab = app.Workbench.SelectedSession!;
            Engine.Output += log.Enqueue;
            Engine.InputRequested += GuardChoice;
            Console.WriteLine($"Engine {Engine.Version} | .NET {Environment.Version}");
            await app.ExecuteAsync("$script:probeMarker = 2657");
            if (worker is not null)
            {
                await WindowCheck(worker);
                return;
            }

            await Inputs();
            await Typed();
            await Choices();
            await Displays();
            await StateAndStop();
        }
        finally { await app.DisposeAsync(); owner.Close(); }
    }

    private static void Require(bool ok, string note)
    {
        if (!ok) throw new CheckFailure(note);
    }
    private sealed class CheckFailure(string message) : Exception(message);
    private static T Find<T>(Control c, string id) where T : Control =>
        c.FindControl<T>(id) ?? throw new CheckFailure("Missing control " + id);
    private static void Click(Window window, string id)
    {
        var b = Find<Button>(window, id);
        Require(b.IsEnabled, id + " is disabled");
        b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    private static async Task Until(Func<bool> condition, string message, int ms = 6000)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.ElapsedMilliseconds > ms) throw new CheckFailure(message);
            await Task.Delay(15);
        }
    }

    private async Task Check(string id, string group, string name, Func<Task<string>> test)
    {
        tab.ClearOutput();
        log.Clear();
        unexpectedChoice = false;
        pendingChoice = id;
        string evidence; string status;
        try
        {
            evidence = await test();
            Require(Engine.State == State.Ready, "Session did not return to Ready.");
            await Until(() => !owner.OwnedWindows.Any(w => w.IsVisible), "A dialog stayed open.");
            status = "PASS";
        }
        catch (CheckFailure e) { status = "FAIL"; evidence = e.Message; }
        catch (Exception e) { status = "ERROR"; evidence = e.GetType().Name + " in test runner"; Console.Error.WriteLine(e); }
        finally { pendingChoice = null; }

        if (Engine.State != State.Ready) await Engine.StopAsync().WaitAsync(Limit);
        await Until(() => Engine.State == State.Ready, "Failed to recover session.");
        foreach (var w in owner.OwnedWindows.Where(w => w.IsVisible).ToArray()) w.Close();
        log.Clear();
        await app.ExecuteAsync(FollowUp).WaitAsync(Limit);
        if (Errors || !Output.Contains("REUSE-OK")) { status = "FAIL"; evidence += " Session reuse failed."; }
        if (unexpectedChoice) { status = "FAIL"; evidence += " Canceled an unexpected choice prompt."; }
        Runner.Report(id, group, name, status, evidence);
    }

    private delegate Task Step(Window window);
    private static Step Enter(string answer, bool secret = false, string? label = null) => w =>
    {
        Require(w is HostInputWindow, "Expected a text prompt. Received " + w.GetType().Name);
        var input = Find<TextBox>(w, "HostInput");
        Require((input.PasswordChar != '\0') == secret, "Wrong masking mode.");
        if (secret) Require(!input.IsUndoEnabled, "Secret input can be restored with Undo.");
        if (label is not null)
            Require(Avalonia.Automation.AutomationProperties.GetName(input)?.Contains(label) == true, "Prompt did not show the requested field.");
        input.Text = answer;
        Click(w, "HostInputSubmit");
        return Task.CompletedTask;
    };
    private static Step Credential(string initial = "", bool readOnly = false) => async w =>
    {
        Require(w is HostCredentialWindow, "First dialog was " + w.GetType().Name + " instead of the credential form.");
        var user = Find<TextBox>(w, "CredentialUserName");
        var pass = Find<TextBox>(w, "CredentialPassword");
        Require(user.Text == initial && user.IsReadOnly == readOnly, "Incorrect username or read-only state.");
        Require(pass.PasswordChar != '\0' && !pass.IsUndoEnabled, "Password masking or Undo was incorrect.");
        if (initial == "")
        {
            Require(!Find<Button>(w, "CredentialSubmit").IsEnabled, "Blank username accepted.");
            user.Text = "sample-user";
        }
        pass.Text = Dummy;
        await Until(() => Find<Button>(w, "CredentialSubmit").IsEnabled, "Credential OK stayed disabled.");
        Click(w, "CredentialSubmit");
        Require(string.IsNullOrEmpty(pass.Text), "Password field was not cleared.");
    };
    private static Step Pick(int n) => w =>
    {
        Find<RadioButton>(w, "HostChoice" + n).IsChecked = true;
        Click(w, "HostInputSubmit");
        return Task.CompletedTask;
    };
    private static Step Press(string id) => w => { Click(w, id); return Task.CompletedTask; };

    private async Task Drive(string code, Step[] steps, Func<Task>? start = null)
    {
        var operation = start?.Invoke() ?? app.ExecuteAsync(code);
        var handled = new HashSet<Window>();
        Window? Next() => owner.OwnedWindows.FirstOrDefault(w => w.IsVisible && !handled.Contains(w));
        try
        {
            foreach (var step in steps)
            {
                await Until(() => operation.IsCompleted || Next() != null, "Timed out waiting for prompt.", 10000);
                if (Next() is not Window dialog)
                    throw new CheckFailure($"Only {handled.Count} of {steps.Length} prompts appeared." + (Errors ? " PowerShell reported an error." : ""));
                handled.Add(dialog);
                await step(dialog);
            }
            await Until(() => operation.IsCompleted || Next() != null, "No return from command.", 10000);
            Require(Next() == null, "Unexpected additional dialog " + Next()?.GetType().Name + ".");
            await operation;
            tab.FlushOutput();
        }
        finally
        {
            if (!operation.IsCompleted) await Engine.StopAsync().WaitAsync(Limit);
            await operation.WaitAsync(Limit);
        }
    }
    private void Expect(string marker)
    {
        Require(!Errors, "PowerShell reported an error in the tested command.");
        Require(Output.Contains(marker, StringComparison.Ordinal), "Missing expected result " + marker + ".");
    }
    private void NoEcho()
    {
        Require(!tab.ConsoleDocument.Text.Contains(Dummy) && !log.Any(e => e.Text.Contains(Dummy)), "Synthetic secret appeared in transcript.");
    }
    private Task Example(string id, string group, string name, string script, string marker, string pass, params Step[] steps) =>
        Check(id, group, name, async () => { await Drive(script, steps); Expect(marker); NoEcho(); return pass; });

}
