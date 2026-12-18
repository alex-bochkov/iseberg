using Iseberg.Core;

namespace Iseberg;

internal static class RuntimeCheck
{
    public static async Task RunAsync()
    {
        await using var session = new PowerShellSession();
        var output = new List<OutputEntry>();
        session.Output += output.Add;
        await session.InitializeAsync();
        await session.ExecuteAsync("""
            $ErrorActionPreference = 'Stop'
            Import-Module Microsoft.PowerShell.Management, Microsoft.PowerShell.Utility
            $null = Get-Process -Id $PID
            $value = [pscustomobject]@{ Answer = 42 } | ConvertTo-Json -Compress | ConvertFrom-Json
            if ($value.Answer -ne 42) { throw 'JSON cmdlets failed' }
            Add-Type -TypeDefinition 'public static class IsebergRuntimeProbe { public static int Answer => 42; }'
            if ([IsebergRuntimeProbe]::Answer -ne 42) { throw 'Dynamic compilation failed' }
            'iseberg-runtime-ok'
            """);
        if (output.Any(entry => entry.Kind == OutputKind.Error) ||
            !output.Any(entry => entry.Kind == OutputKind.Output && entry.Text.Trim() == "iseberg-runtime-ok"))
            throw new InvalidOperationException("PowerShell runtime check failed: " + string.Concat(output.Select(entry => entry.Text)));
        var commands = await session.GetCommandsAsync();
        if (!commands.Any(command => command.Name == "Get-Process"))
            throw new InvalidOperationException("PowerShell command discovery failed.");
        var completion = await session.CompleteAsync("Get-Pro", 7);
        if (completion.Matches.Count == 0)
            throw new InvalidOperationException("PowerShell completion failed.");
        if (EditorAnalysis.CommandNameAtCaret("Get-Process", 5) != "Get-Process")
            throw new InvalidOperationException("PowerShell parser failed.");
        _ = await session.GetCommandFormAsync("Get-Process");
        _ = await session.GetHelpDocumentAsync("Get-Process");
        await CheckInteractiveHostAsync(session, output);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.DebuggerStopped += location => { if (location is not null) paused.TrySetResult(); };
        await session.AddBreakpointAsync(new(BreakpointKind.Command, Target: "Write-Output"));
        var execution = session.ExecuteAsync("Write-Output 42");
        try
        {
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var inspection = await session.InspectAsync(["6 * 7"]).WaitAsync(TimeSpan.FromSeconds(10));
            if (inspection.Watches.Single().Value != "42")
                throw new InvalidOperationException("PowerShell debugger inspection failed.");
            session.Resume(System.Management.Automation.DebuggerResumeAction.Continue);
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await session.StopAsync();
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
        }
        _ = new UserSettings().Copy();
        Console.WriteLine($"Iseberg runtime check passed: PowerShell {session.Version}, .NET {Environment.Version}.");
    }

    // Runs inside the distributed executable, including the trimmed single-file package.
    // The separate Windows workbench suite drives the actual Avalonia controls.
    private static async Task CheckInteractiveHostAsync(PowerShellSession session, List<OutputEntry> output)
    {
        var answers = new Queue<string>(["false", "sample"]);
        string? help = null;
        var grid = false;
        void Answer(InputRequest request)
        {
            if (request.Choices.Count == 0 && answers.TryDequeue(out var value) && request.Secret == (value == "sample"))
                request.Response.TrySetResult(value);
            else
                request.Response.TrySetCanceled();
        }
        void Pick(GridViewRequest request)
        {
            grid = request.Rows.Count == 2 && request.OutputMode == GridViewOutputMode.Multiple;
            request.Response.TrySetResult([1]);
        }
        void ShowHelp(CommandHelpDocument document) => help = document.Name;
        void Preview(ShowCommandRequest request) => request.Response.TrySetResult("Get-Date");

        output.Clear();
        session.InputRequested += Answer;
        session.GridViewRequested += Pick;
        session.HelpWindowRequested += ShowHelp;
        session.ShowCommandRequested += Preview;
        try
        {
            await session.ExecuteAsync("""
                function Test-IsebergInput { param([Parameter(Mandatory)][bool]$Proceed) $Proceed }
                $flag = Test-IsebergInput
                if ($flag -isnot [bool] -or $flag) { throw 'Boolean conversion failed' }
                $secure = Read-Host 'Sample' -AsSecureString
                if ($secure -isnot [securestring] -or $secure.Length -ne 6) { throw 'Secure prompt failed' }
                $secure.Dispose()
                $selected = 101,202 | Out-GridView -PassThru
                if ($selected -isnot [int] -or $selected -ne 202) { throw 'Grid selection failed' }
                Get-Help Get-Date -ShowWindow
                if ((Microsoft.PowerShell.Utility\Show-Command Get-Date -PassThru) -ne 'Get-Date') { throw 'Command preview failed' }
                1..55 | Out-Host -Paging
                'iseberg-interactive-ok'
                """).WaitAsync(TimeSpan.FromSeconds(20));
            if (answers.Count != 0 || !grid || !string.Equals(help, "Get-Date", StringComparison.OrdinalIgnoreCase) ||
                output.Any(entry => entry.Kind == OutputKind.Error) ||
                !output.Any(entry => entry.Kind == OutputKind.Output && entry.Text.Trim() == "iseberg-interactive-ok"))
                throw new InvalidOperationException("PowerShell interactive check failed. " +
                    string.Join(Environment.NewLine, output.Where(entry => entry.Kind == OutputKind.Error).Select(entry => entry.Text)));
        }
        finally
        {
            session.InputRequested -= Answer;
            session.GridViewRequested -= Pick;
            session.HelpWindowRequested -= ShowHelp;
            session.ShowCommandRequested -= Preview;
        }
    }
}
