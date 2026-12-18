using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Security;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Iseberg.Core;
using Xunit;

namespace Iseberg.Tests;

[Collection(PowerShellPolicyCollection.Name)]
public sealed class ScriptParameterTests
{
    private static readonly string ScriptPath = Path.GetFullPath("O'Brien.ps1");
    private const string Script = """
        [CmdletBinding(DefaultParameterSetName='ByServer')]
        param(
            [Parameter(Mandatory,ParameterSetName='ById')][int]$Id,
            [Parameter(Mandatory,ParameterSetName='ByServer',HelpMessage='Database server')][Alias('Srv')][string]$Server,
            [ValidateSet('Fast', 'Safe', IgnoreCase=$false)] [string]$Mode='Safe',
            [ValidateRange(1,65535)][int]$Port=1433,
            [bool]$Go,
            [switch]$Force,
            [System.DayOfWeek]$Day,
            [string[]]$Names,
            [SecureString[]]$Keys,
            [PSCredential]$Credential,
            [string]$SecretCode='never-preview-this',
            [ValidateScript({throw 'must not validate yet'})][int]$Dynamic=$(throw 'do not evaluate')
        )
        throw 'must not execute while discovering parameters'
        """;

    [Fact]
    public void StaticMetadataHonorsParameterSetsAndNeverEvaluatesDefaultsOrValidators()
    {
        var form = new CommandForm(ScriptParameterForm.Describe(ScriptPath, Script));
        Assert.Equal("ByServer", form.SelectedSet.Name);
        Assert.Equal(new[] { "Server" }, form.Build().MissingParameters);
        var parameters = form.SelectedSet.Parameters;
        var server = Assert.Single(parameters, p => p.Name == "Server");
        Assert.Equal("Database server", server.HelpMessage);
        Assert.Contains("Srv", server.Aliases);
        Assert.Contains(parameters, p => p.Name == "Mode" && p.DefaultHint == "'Safe'" && !p.ChoicesIgnoreCase);
        Assert.Contains(parameters, p => p.Name == "Day" && p.Choices.Contains("Friday"));
        Assert.Contains(parameters, p => p.Name == "SecretCode" && p.IsSensitive && p.DefaultHint is null);
        Assert.DoesNotContain(parameters, p => p.DefaultHint?.Contains("throw") == true);
        Assert.DoesNotContain(parameters, p => p.Name == "Id");
        Set(form, "Server", "O'Brien'; throw 'test");
        Set(form, "Force").Boolean = false;
        Set(form, "Go").Boolean = false;
        Set(form, "Names", "one\r\ntwo's\n$literal");
        var invocation = form.Build();
        Assert.True(invocation.IsValid);
        Assert.StartsWith(". '", invocation.Script);
        Assert.Contains("O''Brien.ps1' -Server 'O''Brien''; throw ''test'", invocation.Script);
        Assert.Contains("-Go $false -Force:$false -Names @('one', 'two''s', '$literal')", invocation.Script);
        Assert.DoesNotContain("-Mode", invocation.Script);
        Assert.DoesNotContain("-Dynamic", invocation.Script);
        Assert.DoesNotContain("never-preview-this", invocation.Script);
        form.SelectSet("ById");
        Assert.Equal(new[] { "Id" }, form.Build().MissingParameters);
        Assert.DoesNotContain("-Server", form.Build().Script);
        Set(form, "Id", "not an integer");
        Assert.Contains("Id", form.Build().InvalidChoices);
        Set(form, "Id", "44");
        Set(form, "Port", "65536");
        Set(form, "Mode", "fast");
        Assert.Contains("Port", form.Build().InvalidChoices);
        Assert.Contains("Mode", form.Build().InvalidChoices);
        Set(form, "Port", "65535");
        Set(form, "Mode", "Fast");
        Assert.True(form.Build().IsValid);
        Set(form, "Names", "throw 'unsafe'").IsExpression = true;
        Assert.False(form.Build().IsValid);
        Assert.DoesNotContain("unsafe", form.Build().Script);
    }

    [Fact]
    public void AllPowerShellSingleQuoteVariantsRemainLiteralInGeneratedArguments()
    {
        foreach (var apostrophe in new[] { '\'', '\u2018', '\u2019', '\u201a', '\u201b' })
        {
            var form = new CommandForm(ScriptParameterForm.Describe(ScriptPath, Script));
            var text = "name" + apostrophe + "; throw 42; " + apostrophe + "\n$(throw 'not evaluated')";
            Set(form, "Server", text);
            var ast = Parser.ParseInput(form.Build().Script, out _, out var errors);
            Assert.Empty(errors);
            var pipeline = Assert.IsType<PipelineAst>(Assert.Single(ast.EndBlock!.Statements));
            var command = Assert.IsType<CommandAst>(Assert.Single(pipeline.PipelineElements));
            Assert.Equal(text, Assert.IsType<StringConstantExpressionAst>(command.CommandElements.Last()).Value);
        }
    }

    [Fact]
    public void SensitiveNamesAndAliasesAreRecognizedAcrossSeparators()
    {
        var description = ScriptParameterForm.Describe(ScriptPath,
            "param($Pwd, $Api_Key, $" + "{Access-Key}, $Authorization, $Cookie, [Alias('App_Secret')]$Value)");
        Assert.All(Assert.Single(description.ParameterSets).Parameters, p => Assert.True(p.IsSensitive));
    }

    [Fact]
    public void UnsafeOrUnavailableMetadataFailsBeforeGeneratingAnInvocation()
    {
        Assert.Throws<InvalidOperationException>(() => ScriptParameterForm.Describe("relative.ps1", Script));
        Assert.Throws<InvalidOperationException>(() => ScriptParameterForm.Describe(ScriptPath, "param("));
        Assert.Throws<InvalidOperationException>(() => ScriptParameterForm.Describe(ScriptPath, "42"));
        Assert.Throws<NotSupportedException>(() => ScriptParameterForm.Describe(ScriptPath, "param($p) dynamicparam { throw 'never' } end {}"));
        Assert.Throws<NotSupportedException>(() => ScriptParameterForm.Describe(ScriptPath, "param([string]$" + "{a;break})"));
    }

    [Fact]
    public async Task ProtectedCommandParametersUseMaskedRuntimePromptsAndNeverCacheLiterals()
    {
        await using var session = new PowerShellSession();
        await session.InitializeAsync();
        await session.ExecuteAsync("""
            function Test-IsebergProtected {
                param([SecureString[]]$Keys, [PSCredential]$Account, [string]$AccessToken)
                "count=$($Keys.Count); user=$($Account.UserName); length=$($AccessToken.Length)"
            }
            """);
        var form = new CommandForm(await session.GetCommandFormAsync("Test-IsebergProtected"));
        foreach (var name in new[] { "Keys", "Account", "AccessToken" })
        {
            var value = Set(form, name, "never-serialize-this");
            value.IsExpression = true;
            Assert.Empty(value.Text);
        }
        form.Value("Keys").PromptCount = 2;
        var result = form.Build();
        Assert.True(result.IsValid);
        Assert.DoesNotContain("never-serialize-this", result.Script);
        Assert.Contains("-AsSecureString", result.Script);
        Assert.Contains("-MaskInput", result.Script);
        Assert.Contains("PromptForCredential", result.Script);
        var inputs = new ConcurrentQueue<InputRequest>();
        var output = new ConcurrentQueue<OutputEntry>();
        session.Output += output.Enqueue;
        session.InputRequested += q =>
        {
            inputs.Enqueue(q);
            if (q.Secret && q.Choices.Count == 0) q.Response.TrySetResult("dummy");
            else q.Response.TrySetCanceled();
        };
        using var password = new SecureString();
        password.AppendChar('x');
        session.CredentialRequested += q => q.Response.TrySetResult(new PSCredential("testuser", password));
        await session.ExecuteAsync(result.Script);
        Assert.Equal(3, inputs.Count);
        Assert.All(inputs, q => Assert.True(q.Secret));
        Assert.Contains(output, e => e.Kind == OutputKind.Output && e.Text.Contains("count=2; user=testuser; length=5"));
        Assert.DoesNotContain(output, e => e.Kind == OutputKind.Error || e.Text.Contains("dummy"));
    }

    [Fact]
    public async Task PresetsRoundTripOnlyExplicitlyApprovedLiteralsForTheSameScriptAndType()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var settings = Path.Combine(directory.FullName, "settings.json");
            var description = ScriptParameterForm.Describe(ScriptPath, Script);
            var form = new CommandForm(description);
            form.SelectSet("ById");
            Set(form, "Id", "12");
            Set(form, "Go").Boolean = false;
            Set(form, "Names", "unapproved");
            Set(form, "Mode", "expression").IsExpression = true;
            Set(form, "SecretCode", "protected-value");
            var store = await ScriptParameterPresets.OpenAsync(ScriptPath, settings);
            await store.SaveAsync("Test", form, new HashSet<string> { "Id", "Go", "Mode", "SecretCode" });
            var data = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(settings + ".parameters")));
            Assert.DoesNotContain("unapproved", data);
            Assert.DoesNotContain("expression", data);
            Assert.DoesNotContain("protected-value", data);
            Assert.DoesNotContain("SecretCode", data);
            Assert.DoesNotContain(ScriptPath, data);
            var restored = await ScriptParameterPresets.OpenAsync(ScriptPath, settings);
            var loaded = restored.Load("test", description);
            Assert.Equal("ById", loaded.SelectedSet.Name);
            Assert.EndsWith("-Id '12' -Go $false", loaded.Build().Script);
            var changed = ScriptParameterForm.Describe(ScriptPath, Script.Replace("[int]$Id", "[string]$Id"));
            Assert.False(restored.Load("Test", changed).Value("Id").Included);
            var other = Path.GetFullPath("another.ps1");
            Assert.Empty((await ScriptParameterPresets.OpenAsync(other, settings)).Names);
            Assert.Throws<InvalidOperationException>(() => restored.Load("Test", ScriptParameterForm.Describe(other, Script)));
            await restored.RemoveAsync("Test");
            Assert.Empty((await ScriptParameterPresets.OpenAsync(ScriptPath, settings)).Names);
        }
        finally { directory.Delete(true); }
    }

    [AvaloniaFact]
    public async Task RunButtonBindsLiteralArgumentsAndDefaultsWithoutEchoingTheInvocation()
    {
        var directory = Directory.CreateTempSubdirectory();
        var control = new WorkbenchControl(new() { EnableCommandsPane = false, SnippetDirectory = directory.FullName });
        var host = new Window { Content = control };
        var previousPolicy = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference");
        try
        {
            host.Show();
            await control.InitializeAsync();
            var engine = control.Workbench.SelectedSession!.Engine;
            if (OperatingSystem.IsWindows())
                await engine.ExecuteAsync("Set-ExecutionPolicy -Scope Process -ExecutionPolicy RemoteSigned -Force");
            var script = control.CreateDocument("""
                param([Parameter(Mandatory)][string]$Server, [int]$Count = 3)
                if ($Server -ceq 'O''Brien $(throw 42)' -and $Count -eq 3 -and $PSCommandPath -and $PSScriptRoot) {
                    'literal-and-default-ok'
                }
                """);
            var path = Path.Combine(directory.FullName, "Check O'Brien.ps1");
            Assert.True(await control.SaveDocumentAsync(script, path));
            var output = new ConcurrentQueue<OutputEntry>();
            engine.Output += output.Enqueue;
            var pending = control.RunWithParametersAsync();
            var dialog = await FindDialogAsync(host);
            var view = dialog.FindControl<CommandFormView>("ScriptParameterForm")!;
            var server = view.GetLogicalDescendants().OfType<TextBox>()
                .Single(c => AutomationProperties.GetName(c) == "Server");
            server.Text = "O'Brien $(throw 42)";
            Dispatcher.UIThread.RunJobs();
            var run = dialog.FindControl<Button>("RunScriptParameters")!;
            Assert.True(run.IsEnabled);
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pending.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Single(output, e => e.Kind == OutputKind.Output && e.Text.Trim() == "literal-and-default-ok");
            Assert.DoesNotContain(output, e => e.Kind == OutputKind.Error || e.Text.Contains("throw 42"));
            Assert.Contains(output, e => e.Kind == OutputKind.Command && e.Text.Contains(path));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", previousPolicy);
            await control.DisposeAsync();
            host.Close();
            directory.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task CancelOrExternalEditWhileTheParameterDialogIsOpenPreventsExecution()
    {
        var directory = Directory.CreateTempSubdirectory();
        var control = new WorkbenchControl(new() { EnableCommandsPane = false, SnippetDirectory = directory.FullName });
        var host = new Window { Content = control };
        try
        {
            host.Show();
            await control.InitializeAsync();
            var script = control.CreateDocument("param([Parameter(Mandatory)][string]$Server,[SecureString]$Key) 'unexpected-run'");
            await Assert.ThrowsAsync<InvalidOperationException>(control.RunWithParametersAsync);
            var path = Path.Combine(directory.FullName, "example.ps1");
            Assert.True(await control.SaveDocumentAsync(script, path));
            var cancelled = control.RunWithParametersAsync();
            (await FindDialogAsync(host)).Close(null);
            await cancelled;
            var pending = control.RunWithParametersAsync();
            var dialog = await FindDialogAsync(host);
            var view = dialog.FindControl<CommandFormView>("ScriptParameterForm")!;
            var run = dialog.FindControl<Button>("RunScriptParameters")!;
            Assert.False(run.IsEnabled);
            var inputs = view.GetLogicalDescendants().OfType<TextBox>();
            Assert.DoesNotContain(inputs, c => AutomationProperties.GetName(c) == "Key");
            inputs.Single(c => AutomationProperties.GetName(c) == "Server").Text = "example";
            Dispatcher.UIThread.RunJobs();
            Assert.True(run.IsEnabled);
            await File.WriteAllTextAsync(path, "'unexpected-replacement'");
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
            var output = control.Workbench.SelectedSession!.ConsoleDocument.Text;
            Assert.DoesNotContain("unexpected-run", output);
            Assert.DoesNotContain("unexpected-replacement", output);
        }
        finally { await control.DisposeAsync(); host.Close(); directory.Delete(true); }
    }

    private static async Task<ScriptParametersWindow> FindDialogAsync(Window host)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!host.OwnedWindows.OfType<ScriptParametersWindow>().Any() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        return Assert.Single(host.OwnedWindows.OfType<ScriptParametersWindow>());
    }

    private static CommandParameterValue Set(CommandForm form, string name, string text = "")
    {
        var value = form.Value(name);
        value.Included = true;
        value.Text = text;
        return value;
    }
}
