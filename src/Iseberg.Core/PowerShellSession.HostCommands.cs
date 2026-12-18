using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Microsoft.PowerShell.Commands;

namespace Iseberg.Core;

public sealed partial class PowerShellSession
{
    private static void RegisterWorkbenchCommands(InitialSessionState state)
    {
        state.Commands.Add(new SessionStateCmdletEntry("Out-IsebergGridView", typeof(OutGridViewCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Out-IsebergHost", typeof(TranscriptCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Show-IsebergHelpWindow", typeof(HelpWindowCommand), null));
        state.Commands.Add(new SessionStateAliasEntry("Out-GridView", "Out-IsebergGridView"));
        state.Commands.Remove("ogv", typeof(SessionStateAliasEntry));
        state.Commands.Add(new SessionStateAliasEntry("ogv", "Out-IsebergGridView"));
        state.Commands.Add(new SessionStateFunctionEntry("Get-IsebergHelp", HelpProxy));
    }

    // Redirect resolved built-ins, including module-qualified calls and aliases. User
    // functions and unrelated modules with the same names keep their normal precedence.
    private static void InstallCommandRouting(Runspace local)
    {
        var commands = local.SessionStateProxy.InvokeCommand;
        var grid = commands.GetCommand("Out-IsebergGridView", CommandTypes.Cmdlet);
        var show = commands.GetCommand("Show-IsebergCommand", CommandTypes.Cmdlet);
        var transcript = commands.GetCommand("Out-IsebergHost", CommandTypes.Cmdlet);
        var help = commands.GetCommand("Get-IsebergHelp", CommandTypes.Function);
        commands.PostCommandLookupAction += (_, args) =>
        {
            var command = args.Command is AliasInfo alias ? alias.ResolvedCommand : args.Command;
            if (command is not CmdletInfo native) return;
            if (native.ImplementingType == typeof(GetHelpCommand)) args.Command = help;
            else if (native.ImplementingType == typeof(OutHostCommand)) args.Command = transcript;
            else if (native.ModuleName.Equals("Microsoft.PowerShell.Utility", StringComparison.OrdinalIgnoreCase))
            {
                if (native.Name.Equals("Out-GridView", StringComparison.OrdinalIgnoreCase)) args.Command = grid;
                else if (native.Name.Equals("Show-Command", StringComparison.OrdinalIgnoreCase)) args.Command = show;
            }
        };
    }

    // Use the SDK's own signature and pipeline binding. Invoke the original CommandInfo
    // directly so the proxy cannot call itself or bind an imported replacement.
    private static readonly string HelpProxy = BuildHelpProxy();

    private static string BuildHelpProxy()
    {
        var metadata = new CommandMetadata(typeof(GetHelpCommand));
        return ProxyCommand.GetCmdletBindingAttribute(metadata) + "\nparam(\n" +
            ProxyCommand.GetParamBlock(metadata) + "\n)\n" + """
            begin {
                $native = $Host.PrivateData.NativeHelp
                $null = $PSBoundParameters.Remove('ShowWindow')
                if ($ShowWindow) {
                    $PSBoundParameters['Full'] = $true
                    $forward = { & $native @PSBoundParameters | Show-IsebergHelpWindow -Topic $Name }
                } else {
                    $forward = { & $native @PSBoundParameters }
                }
                $pipeline = $forward.GetSteppablePipeline($MyInvocation.CommandOrigin)
                $pipeline.Begin($PSCmdlet)
            }
            process { $pipeline.Process($_) }
            end { $pipeline.End() }
            clean { if ($null -ne $pipeline) { $pipeline.Clean() } }
            # .ForwardHelpTargetName Microsoft.PowerShell.Core\Get-Help
            # .ForwardHelpCategory Cmdlet
            """;
    }

    private void ShowHelpDocument(CommandHelpDocument document)
    {
        var handler = HelpWindowRequested ?? throw new PSNotSupportedException(
            "This host has no help window. Use Get-Help without -ShowWindow.");
        handler(document);
    }
}

// A transcript scrolls independently of the pipeline and cannot answer console
// ReadKey requests. Retain PowerShell's native formatting and input binding.
[Cmdlet(VerbsData.Out, "IsebergHost")]
public sealed class TranscriptCommand : OutHostCommand
{
    protected override void BeginProcessing()
    {
        Paging = false;
        base.BeginProcessing();
    }
}

[Cmdlet(VerbsCommon.Show, "IsebergHelpWindow")]
public sealed class HelpWindowCommand : PSCmdlet
{
    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    [Parameter]
    public string? Topic { get; set; }

    private readonly List<PSObject> entries = [];

    protected override void ProcessRecord()
    {
        if (InputObject is not null) entries.Add(InputObject);
    }

    protected override void EndProcessing()
    {
        if (entries.Count == 0) return;
        if (Host.PrivateData?.BaseObject is not WorkbenchHostServices services)
            throw new PSNotSupportedException("The built-in help window requires the Iseberg workbench.");
        var topic = string.IsNullOrWhiteSpace(Topic) ? "PowerShell Help" : Topic;
        try { services.ShowHelp(CommandHelpDocument.FromHelp(topic, entries)); }
        catch (InvalidDataException)
        {
            // Broad topic searches can return a list of names without full help sections.
            var names = entries.Select(e => e.Properties["Name"]?.Value?.ToString() ?? e.ToString());
            services.ShowHelp(new(topic, [new(HelpSectionKind.Remarks, string.Join(Environment.NewLine, names))]));
        }
    }
}
