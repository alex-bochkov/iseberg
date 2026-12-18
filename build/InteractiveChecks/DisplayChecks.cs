using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Iseberg;
using Iseberg.Core;
using State = Iseberg.Core.SessionState;

internal sealed partial class Suite
{
    private async Task Displays()
    {
        const string g = "Display";
        await Example("D01", g, "Show-Command -PassThru",
            "$c=Show-Command Get-Date -PassThru; 'preview='+($c -is [string] -and $c.Contains('Get-Date'))", "preview=True",
            "Returned command text from the built-in form.", Press("ShowCommandRun"));
        await Example("D02", g, "Show-Command with structured output",
            "$c=Show-Command Get-Date; 'type='+$c.GetType().Name", "type=DateTime",
            "Returned a DateTime.", Press("ShowCommandRun"));
        await Check("D03", g, "Show-Command picker and command form", async () =>
        {
            await Drive("$c=Show-Command -PassThru; 'chosen='+$c.Contains('Get-Date')", [async w=>{
                var search=Find<TextBox>(w,"ShowCommandSearch");
                var list=Find<ListBox>(w,"ShowCommandList");
                search.Text="Get-Date";
                await Until(()=>list.ItemCount==1 && list.SelectedItem is CommandDescription {Name: "Get-Date"}, "Picker did not select Get-Date.");
                Click(w,"ShowCommandSelect");
            },Press("ShowCommandRun")]); Expect("chosen=True");
            return "Search, selection and preview succeeded.";
        });
        await Example("D04", g, "Local text help",
            "$h=Get-Help Get-Date; 'help='+$h.Name", "help=Get-Date", "Local help resolved Get-Date.");
        await Example("D05", g, "Format-Table with multiple objects",
            "@([pscustomobject]@{Site='East';Value=10},[pscustomobject]@{Site='West';Value=20}) | Format-Table -AutoSize | Out-String | ForEach-Object { 'table='+($_ -match 'East\\s+10' -and $_ -match 'West\\s+20') }",
            "table=True", "Both rows were formatted.");
        await Check("D06", g, "Format-List in the transcript", async () =>
        {
            await Drive("[pscustomobject]@{Site='East'; Value=20} | Format-List", []);
            Expect("East"); Expect("20");
            Require(tab.ConsoleDocument.Text.Contains("East") && tab.ConsoleDocument.Text.Contains("20"), "Missing formatted list.");
            return "Both fields reached the workbench.";
        });
        await Check("D07", g, "Write-Host color and NoNewline", async () =>
        {
            await Drive("Write-Host 'first' -ForegroundColor Red -NoNewline; Write-Host 'second'", []);
            Expect("firstsecond");
            Require(log.Any(e => e.Style?.Foreground == "#FF0000" && e.Text.Contains("first")), "No red style.");
            Require(tab.ConsoleDocument.Text.Contains("firstsecond"), "NoNewline was lost.");
            return "Joined text with a red first segment.";
        });
        await Check("D08", g, "Warnings, verbose, debug and error streams", async () =>
        {
            await Drive("Write-Warning 'wa'; Write-Verbose 've' -Verbose; Write-Debug 'db' -Debug; Write-Error 'er'; 'tail'", []);
            foreach (var k in new[] { OutputKind.Warning, OutputKind.Verbose, OutputKind.Debug, OutputKind.Error })
                Require(log.Any(e => e.Kind == k), "Missing " + k);
            Require(Output.Contains("tail"), "Pipeline stopped after nonterminating error.");
            return "All four streams were distinguishable and execution continued.";
        });
        await Check("D09", g, "Write-Information classification", async () =>
        {
            await Drive("Write-Information ('note'+'456') -InformationAction Continue", []);
            Require(log.Count(e => e.Kind == OutputKind.Information && e.Text.Contains("note456")) == 1 && !Output.Contains("note456"),
                Output.Contains("note456") ? "Text appeared as ordinary Output, losing Information classification." : "No information text appeared.");
            return "Retained the Information stream.";
        });
        await Check("D10", g, "Clear-Host during output", async () =>
        {
            await Drive("Write-Host ('discard'+'759'); Clear-Host; Write-Host ('retain'+'428')", []);
            Require(!tab.ConsoleDocument.Text.Contains("discard759") && tab.ConsoleDocument.Text.Contains("retain428"), "Transcript reset failed.");
            return "Cleared the old text and retained the new text.";
        });
        var panel = Find<Border>(app, "ProgressPanel");
        var bar = Find<ProgressBar>(app, "ScriptProgress");
        // Use real prompts as synchronization boundaries. Let the dispatcher catch up
        // before the next record instead of assuming a specific rendering rate in CI.
        Step AtPercent(int percent) => async w =>
        {
            await Until(() => panel.IsVisible && bar.Value == percent && Engine.State == State.Running,
                "Progress did not reach " + percent + "% while waiting for input.");
            await Enter("next")(w);
        };

        await Check("D11", g, "Progress clears at end of execution", async () =>
        {
            await Drive("Write-Progress -Activity Test -PercentComplete 42; $null=Read-Host 'Continue'", [AtPercent(42)]);
            await Until(() => !panel.IsVisible, "Bar stayed visible.");
            Require(!Errors, "Progress check returned an error.");
            return "42 percent appeared, then cleared without a completion record.";
        });
        await Check("D12", g, "Parent progress after child completion", async () =>
        {
            await Drive("""
                Write-Progress -Id 1 -Activity Parent -PercentComplete 40
                $null = Read-Host 'Parent is active'
                Write-Progress -Id 2 -ParentId 1 -Activity Child -PercentComplete 20
                $null = Read-Host 'Child is active'
                Write-Progress -Id 2 -Activity Child -Completed
                $null = Read-Host 'Parent is still active'
                Write-Progress -Id 1 -Activity Parent -Completed
                """, [AtPercent(40), AtPercent(20), AtPercent(40)]);
            Require(!Errors, "Nested progress returned an error.");
            return "Parent activity restored after child completion.";
        });
        await Check("D13", g, "Progress survives a tab round trip", async () =>
        {
            var other = await app.CreateSessionAsync();
            app.SelectSession(tab);
            var job = app.ExecuteAsync("Write-Progress -Activity Testing -PercentComplete 63; Start-Sleep -Seconds 30");
            try
            {
                await Until(() => panel.IsVisible && bar.Value == 63, "No progress shown.");
                app.SelectSession(other);
                await Until(() => !panel.IsVisible, "Progress leaked into another session.");
                app.SelectSession(tab);
                await Until(() => panel.IsVisible && bar.Value == 63 && Engine.State == State.Running, "Pending progress was lost after returning to the tab.");
                return "Active progress survived switching tabs.";
            }
            finally { app.SelectSession(tab); if (!job.IsCompleted) await app.StopAsync(); await job.WaitAsync(Limit); }
        });
        await Check("D14", g, "Command form with SecureString parameter", async () =>
        {
            await app.ExecuteAsync("function Test-Sensitive { param([SecureString]$Token) 'secure-size='+$Token.Length }");
            var form = new CommandForm(await Engine.GetCommandFormAsync("Test-Sensitive"));
            var val = form.Value("Token");
            val.Included = true;
            val.Text = Dummy;
            var preview = form.Build();
            var view = new CommandFormView();
            view.ShowCommand(form);
            var field = Find<TextBox>(view, "CommandPreview");
            Require(preview.IsValid && !preview.Script.Contains(Dummy) && !val.Text.Contains(Dummy) && field.Text?.Contains(Dummy) != true,
                "A synthetic token was retained or the form did not generate a safe command.");
            await Drive(preview.Script, [Enter(Dummy, true)]);
            Expect("secure-size=9");
            NoEcho();
            return "Command generated a runtime prompt and retained no literal in the form or transcript.";
        });
        await Check("D15", g, "RawUI.ReadKey capability boundary", async () =>
        {
            await Drive("try { $null=$Host.UI.RawUI.ReadKey('NoEcho,IncludeKeyDown') } catch { 'caught='+$_.Exception.Message }", []);
            Require(Output.Contains("Read-Host"), "No actionable message for unsupported raw input.");
            return "Returned the designed unsupported message. Raw keystrokes are unavailable.";
        });
        await Check("D16", g, "Show-Command -ErrorPopup", async () =>
        {
            await app.ExecuteAsync("function Get-ProbeData { [CmdletBinding()]param() Write-Error 'sample-popup'; [pscustomobject]@{Count=7} }");
            await Drive("$o=Show-Command Get-ProbeData -ErrorPopup; 'count='+$o.Count",
                [Press("ShowCommandRun"), w=>{
                    var message=Find<TextBox>(w,"CommandErrorMessage");
                    Require(message.IsReadOnly && message.Text?.Contains("sample-popup")==true,"Missing error in popup.");
                    w.Close();return Task.CompletedTask;
                }]);
            Expect("count=7"); return "Popup isolated the error and preserved the returned object.";
        });
        await Check("D17", g, "Long paged text through Out-Host -Paging", async () =>
        {
            await Drive("1..55 | Out-Host -Paging; 'finished-paging'", []);
            Require(!Errors && Output.Contains("55") && Output.Contains("finished-paging"),
                log.Any(e => e.Kind == OutputKind.Error && e.Text.Contains("raw keyboard")) ? "Paging requested a raw keystroke, which this host rejects." : "Paged output did not reach the final item without an error.");
            return "All pages reached the host without a raw key error.";
        });
        await Example("D18", g, "Out-Host without paging",
            "1..55 | Out-Host; 'finished-output'", "55", "The normal output path reached item 55.");
        await Check("D19", g, "Unqualified Show-Command after Utility import", async () =>
        {
            await Drive("Import-Module Microsoft.PowerShell.Utility; $formText = Show-Command Get-Date -PassThru; 'ok='+$formText.Contains('Get-Date')", [Press("ShowCommandRun")]);
            Expect("ok=True"); return "Iseberg command form still handled the request.";
        });
    }

    private async Task StateAndStop()
    {
        const string g = "Cancellation and reuse";
        foreach (var (id, title, script, button) in new[] {
            ("S01","Cancel Read-Host","Read-Host 'Name'","HostInputCancel"),
            ("S02","Cancel Get-Credential","Get-Credential","CredentialCancel"),
            ("S03","Cancel -Confirm","Test-Plan -Confirm","HostInputCancel"),
            ("S04","Cancel mandatory input",Need("int"),"HostInputCancel"),
            ("S05","Cancel the second prompt","$first=Read-Host 'First'; Read-Host 'Second'","HostInputCancel")
        })
        {
            await Check(id, g, title, async () =>
            {
                Step[] answers = id == "S05" ? [Enter("one"), Press(button)] : [Press(button)];
                await Drive(script + "; 'unexpected-resume'", answers);
                Require(!Output.Contains("unexpected-resume") && !Output.Contains("approved"), "Execution continued after Cancel.");
                return "No continuation. Session reusable.";
            });
        }
        await Check("S06", g, "Close prompt with the window close action", async () =>
        {
            await Drive("Read-Host 'input'; 'unexpected-resume'", [w => { w.Close(); return Task.CompletedTask; }]);
            Require(!Output.Contains("unexpected-resume"), "Execution continued after closing the window.");
            return "Closing the dialog stopped the pipeline.";
        });
        foreach (var (id, title, script) in new[]{
            ("S07","Stop on secure input","Read-Host -AsSecureString 'Secret'"),
            ("S08","Stop on credential request","Get-Credential"),
            ("S09","Stop inside Show-Command","Show-Command Get-Date"),
            ("S10","Stop inside a nested prompt","$Host.EnterNestedPrompt()")
        })
        {
            await Check(id, g, title, async () =>
            {
                var operation = app.ExecuteAsync(script + "; 'unexpected-resume'");
                try
                {
                    await Until(() => id == "S10" ? Engine.IsNestedPromptActive : owner.OwnedWindows.Any(w => w.IsVisible), "No pending request to stop.");
                    await app.StopAsync().WaitAsync(Limit);
                    await operation.WaitAsync(Limit);
                    await Until(() => !owner.OwnedWindows.Any(w => w.IsVisible), "Stop left a dialog open.");
                    Require(!Output.Contains("unexpected-resume"), "Script continued after Stop.");
                    return "Stop returned the same session to Ready.";
                }
                finally { if (!operation.IsCompleted) await app.StopAsync(); await operation.WaitAsync(Limit); }
            });
        }
        await Check("S11", g, "Evaluate and exit nested scope", async () =>
        {
            var operation = app.ExecuteAsync("function Test-Scope {$count=4; $Host.EnterNestedPrompt(); 'after='+$count}; Test-Scope");
            try
            {
                await Until(() => Engine.IsNestedPromptActive, "Missing nested prompt.");
                await Engine.EvaluateNestedAsync("$count=27").WaitAsync(Limit);
                await Engine.EvaluateNestedAsync("exit").WaitAsync(Limit);
                await operation.WaitAsync(Limit); Expect("after=27"); return "Nested assignment reached suspended scope.";
            }
            finally { if (!operation.IsCompleted) await app.StopAsync(); await operation.WaitAsync(Limit); }
        });
        foreach (var (id, select) in new[] { ("S12", false), ("S13", true) })
        {
            await Check(id, g, select ? "Run current line (F8 path)" : "Run unsaved document (F5 path)", async () =>
            {
                var doc = app.CreateDocument("$answer=Read-Host 'Input'; 'line='+$answer\n'other-line'");
                app.ScriptEditorView.CaretOffset = 0;
                await Drive("", [Enter("sample")], () => app.RunDocumentAsync(select));
                Expect("line=sample");
                Require(Output.Contains("other-line") != select, "Wrong document range executed.");
                return select ? "Only the current line ran, including its prompt." : "Both lines ran, including the prompt.";
            });
        }
    }
}
