using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Iseberg;

internal sealed partial class Suite
{
    // The launcher starts each case in a separate process. This catches native window
    // thread failures, hangs and exits that occur after a PowerShell pipeline has returned.
    private async Task WindowCheck(string id)
    {
        const string group = "Graphical commands";
        switch (id)
        {
            case "W01":
                await Check(id, group, "Out-GridView modeless and -Wait", async () =>
                {
                    var operation = app.ExecuteAsync("1,2 | Out-GridView -Title 'Grid probe'; 'modeless-returned'");
                    await operation.WaitAsync(Limit);
                    Expect("modeless-returned");
                    await Until(() => owner.OwnedWindows.Any(w => w.IsVisible), "No modeless results window.");
                    var modeless = owner.OwnedWindows.Single(w => w.IsVisible);
                    var rows = Find<ListBox>(modeless, "GridRows");
                    await Until(() => rows.ItemCount == 2, "Grid did not receive both rows.");
                    Require(modeless.Title?.Contains("Grid probe") == true, "Grid title was lost.");
                    Click(modeless, "GridCancel");
                    await Until(() => !modeless.IsVisible, "Grid failed to close.");
                    await Drive(@"1,2 | Microsoft.PowerShell.Utility\Out-GridView -Wait; 'wait-returned'", [w =>
                    {
                        Require(!Output.Contains("wait-returned"), "Wait released the caller before the window closed.");
                        Require(Find<ListBox>(w, "GridRows").ItemCount == 2, "Missing rows in qualified grid.");
                        return Press("GridCancel")(w);
                    }]);
                    Expect("wait-returned");
                    return "Default mode returned immediately. Qualified -Wait completed on close.";
                });
                break;
            case "W02":
                await Example(id, group, "Out-GridView -PassThru after filtering", """
                    $rows = @([pscustomobject]@{ Site = 'West'; Id = 11 },[pscustomobject]@{ Site = 'East'; Id = 12 })
                    $selected = @($rows | Out-GridView -PassThru)
                    if ($selected.Count -ne 1 -or $selected[0].Id -isnot [int] -or $selected[0].Id -ne 12) { throw 'Wrong object' }
                    $selected[0].Id = 19
                    'original=' + $rows[1].Id
                    """, "original=19", "Returned the original typed object after filtering.", async w =>
                {
                    var rows = Find<ListBox>(w, "GridRows");
                    await Until(() => rows.ItemCount == 2, "Grid did not receive both objects.");
                    Find<TextBox>(w, "GridFilter").Text = "East";
                    await Until(() => rows.ItemCount == 1, "Expected one filtered row.");
                    rows.SelectedIndex = 0;
                    await Until(() => Find<Button>(w, "GridSubmit").IsEnabled, "Grid selection cannot be submitted.");
                    Click(w, "GridSubmit");
                });
                break;
            case "W03":
                await Check(id, group, "Get-Help -ShowWindow", async () =>
                {
                    foreach (var command in new[] { "Get-Help", @"Microsoft.PowerShell.Core\Get-Help" })
                    {
                        await app.ExecuteAsync(command + " Get-Date -ShowWindow").WaitAsync(Limit);
                        await Until(() => owner.OwnedWindows.OfType<CommandHelpWindow>().Any(w => w.IsVisible), "No Iseberg help window.");
                        var window = owner.OwnedWindows.OfType<CommandHelpWindow>().Single(w => w.IsVisible);
                        var content = Find<AvaloniaEdit.TextEditor>(window, "HelpContent");
                        Require(!Errors && content.IsReadOnly && content.Text.Contains("Get-Date", StringComparison.OrdinalIgnoreCase),
                            "Help viewer did not contain the requested topic.");
                        window.Close();
                        await Until(() => !window.IsVisible, "Help window did not close.");
                    }
                    return "Both forms opened the local help viewer.";
                });
                break;
            case "W04":
                await Example(id, group, "Module-qualified Show-Command", """
                    Import-Module Microsoft.PowerShell.Utility
                    $preview = Microsoft.PowerShell.Utility\Show-Command Get-Date -PassThru
                    'preview=' + ($preview -is [string] -and $preview.Contains('Get-Date'))
                    """, "preview=True", "The qualified command reached the Iseberg form.", w =>
                {
                    Require(w is ShowCommandWindow, "Unexpected command dialog type.");
                    return Press("ShowCommandRun")(w);
                });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(id));
        }
    }
}
