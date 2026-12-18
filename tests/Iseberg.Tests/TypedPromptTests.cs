using System.Collections.Concurrent;
using System.Management.Automation;
using System.Security;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Iseberg.Core;
using Xunit;

namespace Iseberg.Tests;

[Collection(PowerShellPolicyCollection.Name)]
public sealed class TypedPromptTests
{
    [Theory]
    [InlineData("false", "False")]
    [InlineData("0", "False")]
    [InlineData("$false", "False")]
    [InlineData("true", "True")]
    [InlineData("1", "True")]
    [InlineData("$true", "True")]
    public async Task TextHostParsesExplicitBooleanValuesAndRetriesUnknownAnswers(string answer, string expected)
    {
        var input = new Queue<string>(["maybe", answer]);
        var result = await RunTextHost("""
            function Test-Input { param([Parameter(Mandatory)][bool]$Proceed) 'value=' + $Proceed }
            Test-Input
            """, input);
        Assert.Empty(input);
        Assert.Contains("value=" + expected, result);
    }

    [Fact]
    public async Task TextHostRetriesInvalidNumbersAndCollectsTypedArraysInOrder()
    {
        var input = new Queue<string>(["", "bad", "1.5", "2147483648", "11", "5", "6", ""]);
        var result = await RunTextHost("""
            function Test-Input {
                param([Parameter(Mandatory)][ValidateRange(1,10)][int]$Port, [Parameter(Mandatory)][int[]]$Values)
                'port=' + $Port + ' values=' + ($Values -join ',') + '/' + $Values.GetType().Name
            }
            Test-Input
            """, input);
        Assert.Empty(input);
        Assert.Contains("port=5 values=6/Int32[]", result);
    }

    [Fact]
    public async Task TextHostSecureArraysStayMaskedAndDoNotEcho()
    {
        var input = new Queue<string>(["secret-token", "secret-token", ""]);
        var result = await RunTextHost("""
            function Test-Input {
                param([Parameter(Mandatory)][SecureString[]]$Secrets)
                'items=' + $Secrets.Count + ' length=' + $Secrets[0].Length
            }
            Test-Input
            """, input, secret: true);
        Assert.Empty(input);
        Assert.Contains("items=2 length=12", result);
        Assert.DoesNotContain("secret-token", result);
    }

    private static async Task<string> RunTextHost(string script, Queue<string> answers, bool secret = false)
    {
        await using var session = new PowerShellSession();
        var log = new ConcurrentQueue<OutputEntry>();
        session.Output += log.Enqueue;
        session.InputRequested += r =>
        {
            Assert.Equal(secret, r.Secret);
            if (answers.TryDequeue(out var answer)) r.Response.TrySetResult(answer);
            else r.Response.TrySetCanceled();
        };
        await session.InitializeAsync();
        await session.ExecuteAsync(script).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(log, e => e.Kind == OutputKind.Error);
        Assert.Equal(Iseberg.Core.SessionState.Ready, session.State);
        return string.Concat(log.Where(e => e.Kind != OutputKind.Command).Select(e => e.Text));
    }

    [Fact]
    public async Task CredentialFieldProducesACredentialWithoutAPreliminaryTextRequest()
    {
        await using var session = new PowerShellSession();
        var log = new ConcurrentQueue<OutputEntry>();
        session.Output += log.Enqueue;
        session.InputRequested += r => r.Response.TrySetCanceled();
        session.CredentialRequested += r => r.Response.TrySetResult(new PSCredential("sample", new SecureString()));
        await session.InitializeAsync();
        await session.ExecuteAsync("""
            $f = [System.Management.Automation.Host.FieldDescription]::new('Account')
            $f.SetParameterType([pscredential])
            $v = $Host.UI.Prompt('Test','Service account',@($f))
            'user=' + $v.Account.UserName
            """).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(log, e => e.Kind == OutputKind.Output && e.Text.Contains("user=sample"));
        Assert.DoesNotContain(log, e => e.Kind == OutputKind.Error);
    }

    [AvaloniaFact]
    public async Task GroupedFieldsPreserveEarlierValuesWhenCorrectingAnInvalidNumber()
    {
        var app = new WorkbenchControl(new() { EnableCommandsPane = false });
        var owner = new Window { Content = app };
        owner.Show();
        try
        {
            await app.InitializeAsync();
            var execution = app.ExecuteAsync("""
                function Test-ConnectionForm {
                    param([Parameter(Mandatory)][ValidateSet('East','West')][string]$Site,
                        [Parameter(Mandatory)][int]$Port, [Parameter(Mandatory)][bool]$Active)
                    $Site + '/' + $Port + '/' + $Active
                }
                Test-ConnectionForm
                """);
            var dialog = await NextForm(owner);
            var site = dialog.FindControl<ComboBox>("HostValue0")!;
            site.SelectedItem = "West";
            var port = dialog.FindControl<TextBox>("HostInput1")!;
            port.Text = "bad";
            var submit = dialog.FindControl<Button>("HostInputSubmit")!;
            submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(dialog.FindControl<TextBlock>("HostValidation1")!.IsVisible);
            Assert.True(dialog.IsVisible);
            Assert.Equal("West", site.SelectedItem);
            port.Text = "1433";
            var no = dialog.FindControl<RadioButton>("HostChoice2_1")!;
            Assert.False(no.IsChecked);
            no.IsChecked = true;
            submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("West/1433/False", app.Workbench.SelectedSession!.ConsoleDocument.Text);
        }
        finally { await app.DisposeAsync(); owner.Close(); }
    }

    [AvaloniaFact]
    public async Task SecretArrayRowsAreIndividuallyMaskedAndClearedOnRemovalAndCancel()
    {
        var app = new WorkbenchControl(new() { EnableCommandsPane = false });
        var owner = new Window { Content = app };
        owner.Show();
        try
        {
            await app.InitializeAsync();
            var execution = app.ExecuteAsync("""
                function Test-Secret { param([Parameter(Mandatory)][SecureString[]]$Tokens) 'should-not-run' }
                Test-Secret
                """);
            var dialog = await NextForm(owner);
            var first = dialog.FindControl<TextBox>("HostInput")!;
            Assert.Equal('*', first.PasswordChar);
            Assert.False(first.IsUndoEnabled);
            first.Text = "fake-secret";
            dialog.FindControl<Button>("HostAdd0")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var next = dialog.FindControl<TextBox>("HostInput0_1")!;
            Assert.Equal('*', next.PasswordChar);
            Assert.False(next.IsUndoEnabled);
            next.Text = "another-fake";
            dialog.FindControl<Button>("HostRemove0")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("", first.Text);
            dialog.FindControl<Button>("HostInputCancel")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("", next.Text);
            var tab = app.Workbench.SelectedSession!;
            Assert.DoesNotContain("fake-secret", tab.ConsoleDocument.Text);
            Assert.DoesNotContain("another-fake", tab.ConsoleDocument.Text);
            Assert.Equal(Iseberg.Core.SessionState.Ready, tab.Engine.State);
        }
        finally { await app.DisposeAsync(); owner.Close(); }
    }

    private static async Task<HostInputWindow> NextForm(Window owner)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (owner.OwnedWindows.OfType<HostInputWindow>().FirstOrDefault(w => w.IsVisible) is { } dialog)
                return dialog;
            await Task.Delay(15);
        }
        throw new TimeoutException("No typed parameter form appeared.");
    }
}
