using System.Collections.Concurrent;
using Iseberg.Core;
using Xunit;

namespace Iseberg.Tests;

[Collection(PowerShellPolicyCollection.Name)]
public sealed class HostCommandRoutingTests
{
    [Fact]
    public async Task HelpForwardsTextParametersAndOnlyOpensExplicitWindowRequests()
    {
        await using var session = new PowerShellSession();
        var output = Capture(session);
        var windows = new List<CommandHelpDocument>();
        session.HelpWindowRequested += windows.Add;
        await session.InitializeAsync();
        await session.ExecuteAsync("""
            "topic=$((Get-Help Get-Date -Full).Name)"
            "parameters=$(@(Get-Help Get-ChildItem -Parameter Path).Count)"
            Get-Help Get-Process -ShowWindow
            Microsoft.PowerShell.Core\Get-Help Get-Date -ShowWindow
            """).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.DoesNotContain(output, e => e.Kind == OutputKind.Error);
        Assert.Contains(output, e => e.Kind == OutputKind.Output && e.Text.Contains("topic=Get-Date"));
        Assert.Contains(output, e => e.Kind == OutputKind.Output && e.Text.Contains("parameters=1"));
        Assert.Equal(["Get-Process", "Get-Date"], windows.Select(w => w.Name).ToArray());
        Assert.All(windows, w => Assert.NotEmpty(w.Sections));
    }

    [Fact]
    public async Task ScrollableTranscriptHandlesPagingAndPreservesUserCommands()
    {
        await using var session = new PowerShellSession();
        var output = Capture(session);
        await session.InitializeAsync();
        await session.ExecuteAsync("""
            1..100 | oh -Paging
            1..101 | Microsoft.PowerShell.Core\Out-Host -Paging
            function Get-Help { 'user help' }
            Get-Help
            'done'
            """).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.DoesNotContain(output, e => e.Kind == OutputKind.Error);
        var lines = output.Where(e => e.Kind == OutputKind.Output).Select(e => e.Text.Trim()).ToArray();
        Assert.Contains("101", lines);
        Assert.Contains("user help", lines);
        Assert.Contains("done", lines);
    }

    [Fact]
    public async Task InformationHonorsSuppressionRedirectionAndSubsequentOutput()
    {
        await using var session = new PowerShellSession();
        var output = Capture(session);
        await session.InitializeAsync();
        await session.ExecuteAsync("""
            Write-Information 'visible' -InformationAction Continue
            Write-Information 'hidden' -InformationAction SilentlyContinue
            'normal'
            $captured = Write-Information 'redirected' 6>&1
            Write-Host 'host message'
            "record=$($captured.MessageData)"
            """).WaitAsync(TimeSpan.FromSeconds(15));

        var visible = output.Where(e => e.Kind != OutputKind.Command).ToArray();
        Assert.DoesNotContain(visible, e => e.Kind == OutputKind.Error || e.Text.Contains("hidden"));
        Assert.Single(visible, e => e.Kind == OutputKind.Information && e.Text.Trim() == "visible");
        Assert.Contains(visible, e => e.Kind == OutputKind.Output && e.Text.Trim() == "normal");
        Assert.Single(visible, e => e.Text.Trim() == "host message");
        Assert.Single(visible, e => e.Kind == OutputKind.Output && e.Text.Trim() == "record=redirected");
        Assert.DoesNotContain(visible, e => e.Text.Trim() == "redirected");
    }

    private static ConcurrentQueue<OutputEntry> Capture(PowerShellSession session)
    {
        var output = new ConcurrentQueue<OutputEntry>();
        session.Output += output.Enqueue;
        session.InputRequested += request => request.Response.TrySetCanceled();
        return output;
    }
}
