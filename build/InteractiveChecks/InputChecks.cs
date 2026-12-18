using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Iseberg.Core;

internal sealed partial class Suite
{
    private async Task Inputs()
    {
        const string g = "Input";
        await Example("I01", g, "Read-Host with spaces and Unicode",
            "$n=Read-Host 'Server'; 'value=['+$n+']'", "value=[ Montréal 42 ]", "Preserved spaces and Unicode.", Enter(" Montréal 42 ", label: "Server"));
        await Example("I02", g, "Read-Host with empty response",
            "$n=Read-Host 'Blank'; 'length='+$n.Length", "length=0", "Empty input was distinct from Cancel.", Enter(""));
        await Example("I03", g, "Read-Host -AsSecureString",
            "$s=Read-Host 'Test' -AsSecureString; $s.GetType().Name+':'+$s.Length", "SecureString:9",
            "Masked control, Undo off, SecureString returned. No echo.", Enter(Dummy, true));
        await Example("I04", g, "Read-Host -MaskInput",
            "$s=Read-Host -MaskInput 'Test'; $s.GetType().Name+':'+$s.Length", "String:9",
            "Masked control, Undo off, string returned. No echo.", Enter(Dummy, true));
        await Example("I05", g, "Get-Credential",
            "$cred=Get-Credential -Message 'Probe'; $cred.UserName+':'+$cred.Password.Length", "sample-user:9",
            "One dialog, blank user rejected, password masked and cleared.", Credential());
        await Example("I06", g, "Get-Credential -UserName",
            "$cred=Get-Credential -UserName 'prefill' -Message 'Probe'; $cred.UserName+':'+$cred.Password.Length", "prefill:9",
            "The form received the supplied name and returned a credential.", Credential("prefill"));
        await Example("I07", g, "PromptForCredential with locked username",
            "$cred=$Host.UI.PromptForCredential('Check','Probe','locked','test',[System.Management.Automation.PSCredentialTypes]::Default,[System.Management.Automation.PSCredentialUIOptions]::ReadOnlyUserName); $cred.UserName+':'+$cred.Password.Length",
            "locked:9", "Read-only user preserved. No password echo.", Credential("locked", true));
        await Example("I08", g, "Host ReadLine and ReadLineAsSecureString",
            "$n=$Host.UI.ReadLine(); $s=$Host.UI.ReadLineAsSecureString(); $n+':'+$s.GetType().Name+':'+$s.Length",
            "alpha:SecureString:9", "Sequenced ordinary and secure input.", Enter("alpha"), Enter(Dummy, true));
        await Example("I09", g, "Two prompts in one pipeline",
            "$a=Read-Host 'First'; $b=Read-Host 'Second'; $a+' / '+$b", "east / west",
            "Responses reached the correct variables.", Enter("east", label: "First"), Enter("west", label: "Second"));
    }

    private static string Need(string type, string body = "'result='+($value -join '|')") =>
        "function Test-Value { param([Parameter(Mandatory)][" + type + "]$value) " + body + " }; Test-Value";
    private async Task Typed()
    {
        const string g = "Typed parameters";
        await Example("T01", g, "Mandatory integer", Need("int", "$value.GetType().Name+':'+$value"), "Int32:5432",
            "Returned a typed number.", Enter("5432"));
        await Example("T02", g, "Mandatory SecureString", Need("securestring", "$value.GetType().Name+':'+$value.Length"), "SecureString:9",
            "Masked and returned a SecureString.", Enter(Dummy, true));
        await Example("T03", g, "Mandatory date", Need("datetime", "$value.ToString('yyyy-MM-dd')"), "2026-12-17",
            "Converted an ISO date.", Enter("2026-12-17"));
        await Example("T04", g, "Mandatory enum", Need("System.DayOfWeek"), "result=Tuesday",
            "Selected a valid enum by name.", SelectValue("Tuesday"));
        await Example("T05", g, "Mandatory Boolean with true", Need("bool"), "result=True",
            "The True radio button bound to True.", Pick(0));
        await Example("T06", g, "Mandatory Boolean with false", Need("bool"), "result=False",
            "The False radio button bound to False.", Pick(1));
        await VerifyBooleanText("T07", "0");
        await VerifyBooleanText("T08", "$false");

        await Example("T09", g, "Two strings in a required array", Need("string[]"), "result=east|west",
            "Returned two distinct elements.", EnterPair("east", "west"));
        await Example("T10", g, "Two integers in a required array", Need("int[]", "$value.GetType().Name+':'+($value -join '|')"), "Int32[]:10|20",
            "Returned two integers.", EnterPair("10", "20"));
        await Example("T11", g, "Correct an invalid integer", Need("int"), "result=5432",
            "Rejected invalid text and accepted corrected input.", CorrectNumber("bad"));
        await Example("T12", g, "FieldDescription default on blank",
            "$f=[System.Management.Automation.Host.FieldDescription]::new('Port');$f.DefaultValue=5432; $r=$Host.UI.Prompt('Test','Connect',@($f)); 'value=['+$r.Port+']'",
            "value=[5432]", "Honored the supplied default.", Enter(""));
        await Example("T13", g, "PSCredential opens the credential dialog first", Need("pscredential", "'user='+$value.UserName"),
            "user=sample-user", "One credential dialog.", Credential());
        await Example("T14", g, "Mandatory PSCredential binding",
            Need("pscredential", "$value.GetType().Name+':'+$value.UserName+':'+$value.Password.Length"), "PSCredential:sample-user:9",
            "Credential returned with username and secure password.", Credential());
        await Example("T15", g, "Two mandatory parameters",
            "function Test-Pair {param([Parameter(Mandatory)][string]$Server,[Parameter(Mandatory)][int]$Port) $Server+':'+$Port }; Test-Pair",
            "sample:1433", "Both fields returned their typed values in one request.", w =>
            {
                Find<TextBox>(w, "HostInput1").Text = "1433";
                return Enter("sample", label: "Server")(w);
            });
        await Example("T16", g, "ValidateSet with a valid answer",
            "function Test-Site {param([Parameter(Mandatory)][ValidateSet('East','West')][string]$Site) 'site='+$Site}; Test-Site",
            "site=West", "Accepted a valid choice.", SelectValue("West"));
        await VerifyBooleanText("T17", "maybe", "false");
        await Example("T18", g, "SecureString array input protection",
            Need("SecureString[]", "$value.GetType().Name+':'+$value.Count+':'+$value[0].Length"), "SecureString[]:1:9",
            "Masked array input, Undo disabled and no echo.", Enter(Dummy, true));
        await Example("T19", g, "Empty response to mandatory integer", Need("int"), "result=5432",
            "Required a value instead of silently supplying 0.", CorrectNumber(""));
        await Example("T20", g, "FieldDescription label",
            "$f=[System.Management.Automation.Host.FieldDescription]::new('Key1');$f.Label='Database name';$r=$Host.UI.Prompt('Connect','Provide details',@($f));'field='+$r.Key1",
            "field=sample", "Displayed the custom label.", Enter("sample", label: "Database name"));
        await Example("T21", g, "Explicit PSCredential field via Host.UI.Prompt",
            "$f=[System.Management.Automation.Host.FieldDescription]::new('Access'); $f.SetParameterType([pscredential]); $a=$Host.UI.Prompt('Access','Sample',@($f)); 'type='+$a.Access.GetType().Name",
            "type=PSCredential", "Returned a credential object.", Credential());
        await Example("T22", g, "Explicit -Proceed $false",
            "function Test-Flag { param([Parameter(Mandatory)][bool]$Proceed) 'run='+$Proceed }; Test-Flag -Proceed $false",
            "run=False", "Typed argument bypassed the prompt and remained False.");
    }

    // Test raw string answers using the public engine API. Graphical prompts use radio buttons.
    private Task VerifyBooleanText(string id, params string[] values) =>
        Check(id, "Typed parameters", "Host Boolean input " + values[0], async () =>
        {
            await using var session = new PowerShellSession();
            var answers = new Queue<string>(values);
            var accepted = false;
            var requests = 0;
            var errors = false;
            session.InputRequested += request =>
            {
                requests++;
                if (!request.Secret && request.Choices.Count == 0 && answers.TryDequeue(out var value))
                    request.Response.TrySetResult(value);
                else request.Response.TrySetCanceled();
            };
            session.Output += entry =>
            {
                if (entry.Kind == OutputKind.Output && entry.Text.Trim() == "result=False") accepted = true;
                if (entry.Kind == OutputKind.Error) errors = true;
            };
            await session.InitializeAsync().WaitAsync(Limit);
            await session.ExecuteAsync(Need("bool")).WaitAsync(Limit);
            Require(accepted && !errors && requests == values.Length, "Wrong Boolean result or retry count.");
            return requests == 1 ? "String input was parsed as False." : "Invalid text prompted again before returning False.";
        });

    private static Step SelectValue(string value) => w =>
    {
        var picker = Find<ComboBox>(w, "HostValue0");
        picker.SelectedItem = value;
        Require(Equals(picker.SelectedItem, value), "Choice not present in dropdown.");
        return Press("HostInputSubmit")(w);
    };

    private static Step EnterPair(string a, string b) => w =>
    {
        Find<TextBox>(w, "HostInput").Text = a;
        Click(w, "HostAdd0");
        Find<TextBox>(w, "HostInput0_1").Text = b;
        return Press("HostInputSubmit")(w);
    };

    private static Step CorrectNumber(string invalid) => async w =>
    {
        await Enter(invalid)(w);
        await Until(() => w.IsVisible && Find<TextBlock>(w, "HostValidation0") is { IsVisible: true, Text.Length: > 0 },
            "No validation message was shown for an invalid integer.");
        await Enter("5432")(w);
    };

    // Only one expected, simulated prompt can be answered per case. Never accept
    // an unrelated system prompt such as a module trust or help update request.
    private void GuardChoice(InputRequest request)
    {
        if (request.Choices.Count == 0) return;
        var expected = Interlocked.Exchange(ref pendingChoice, null) switch
        {
            "C01" or "C02" or "C03" or "C04" => request.Caption == "Site" && request.Message == "Select"
                && request.Choices.Select(c => c.Label).SequenceEqual(["East", "West", "South"]),
            "C05" or "C06" or "S03" => request.Message.Contains("preview") && request.Message.Contains("demo"),
            "C08" => request.Caption == "Check" && request.Message == "test",
            "C09" => request.Message == "Continue with this operation?"
                && log.Any(e => e.Kind == OutputKind.Warning && e.Text.Contains("sample")),
            "C10" => request.Message.Contains("simulate"),
            _ => false
        };
        if (expected) return;
        unexpectedChoice = true;
        request.Response.TrySetCanceled();
    }

    private async Task Choices()
    {
        const string g = "Choices";
        const string choices = "$items=[System.Management.Automation.Host.ChoiceDescription[]]@('&East','&West','&South'); ";
        const string single = "'choice='+$Host.UI.PromptForChoice('Site','Select',$items,";
        const string multi = "'choices=['+($Host.UI.PromptForChoice('Site','Select',$items,[int[]]@(1)) -join ',')+']'";
        await Example("C01", g, "Single choice with default", choices + single + "1)", "choice=1",
            "Submit preserved the selected default.", Press("HostInputSubmit"));
        await Example("C02", g, "Single choice without default", choices + single + "-1)", "choice=2",
            "Submit stayed disabled until selection.", w =>
            {
                Require(!Find<Button>(w, "HostInputSubmit").IsEnabled, "Submit enabled without selection.");
                return Pick(2)(w);
            });
        await Example("C03", g, "Multiple selections", choices + multi, "choices=[0,1]",
            "Default retained and second item added.", w =>
            {
                Require(Find<CheckBox>(w, "HostChoice1").IsChecked == true, "Default not checked.");
                Find<CheckBox>(w, "HostChoice0").IsChecked = true;
                return Press("HostInputSubmit")(w);
            });
        await Example("C04", g, "Clear all multiple selections", choices + multi, "choices=[]",
            "Explicit empty list was preserved.", w =>
            {
                Find<CheckBox>(w, "HostChoice1").IsChecked = false;
                return Press("HostInputSubmit")(w);
            });
        const string cmd = "function Test-Plan { [CmdletBinding(SupportsShouldProcess)]param() if ($PSCmdlet.ShouldProcess('demo','preview')){'approved'} else {'declined'} }; Test-Plan ";
        await Example("C05", g, "ShouldProcess -Confirm / No", cmd + "-Confirm", "declined", "No declined the simulated action.", Pick(2));
        await Example("C06", g, "ShouldProcess -Confirm / Yes", cmd + "-Confirm", "approved", "Yes approved the simulated action.", Pick(0));
        await Example("C07", g, "ShouldProcess -WhatIf", cmd + "-WhatIf", "declined", "No dialog and no action.", []);
        await Example("C08", g, "ShouldContinue / No",
            "function Test-Ask { [CmdletBinding()]param() 'chosen='+$PSCmdlet.ShouldContinue('test','Check') }; Test-Ask",
            "chosen=False", "Returned False.", Pick(1));
        await Example("C09", g, "WarningAction Inquire / Yes",
            "Write-Warning 'sample' -WarningAction Inquire; 'resumed'", "resumed", "Continued after confirmation.", Pick(0));
        await Example("C10", g, "Confirm / No to All",
            "function Test-Loop { [CmdletBinding(SupportsShouldProcess)]param() $n=0; foreach($v in 1..3){if($PSCmdlet.ShouldProcess([string]$v,'simulate')){$n++}}; 'approved='+$n }; Test-Loop -Confirm",
            "approved=0", "Single prompt declined all three iterations.", Pick(3));
    }
}
