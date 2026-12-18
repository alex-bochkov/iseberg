using System.Management.Automation;

namespace Iseberg.Core;

public sealed partial class PowerShellSession
{
    /// <summary>Returns this local tab's filesystem directory and the installed PowerShell application, if available.</summary>
    public Task<(string Directory, string? PowerShell)> GetTerminalDefaultsAsync(CancellationToken cancellationToken = default) =>
        QueryAsync(_ =>
        {
            RequireLocalTerminal();
            var state = localRunspace.SessionStateProxy;
            var name = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
            var pwsh = state.InvokeCommand.GetCommand(name, CommandTypes.Application) as ApplicationInfo;
            return (state.Path.CurrentFileSystemLocation.ProviderPath, pwsh?.Path);
        }, cancellationToken);

    /// <summary>Runs the built-in terminal command, binding literal values outside script text and history.</summary>
    public Task RunInTerminalAsync(string executable, IReadOnlyList<string> arguments, string workingDirectory)
    {
        RequireLocalTerminal();
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        var copy = arguments.ToArray();
        if (copy.Any(s => s is null || s.Contains('\0')))
            throw new ArgumentException("Terminal arguments cannot be null or contain NUL.", nameof(arguments));

        // Bind the cmdlet itself so a function or alias created in the tab cannot intercept arguments.
        return ExecuteAsync("# Run in terminal", null, null, configure: shell =>
        {
            RequireLocalTerminal();
            shell.AddCommand(new CmdletInfo("Start-IsebergTerminal", typeof(StartTerminalCommand)))
                .AddParameter(nameof(StartTerminalCommand.FilePath), executable)
                .AddParameter(nameof(StartTerminalCommand.WorkingDirectory), workingDirectory)
                .AddParameter(nameof(StartTerminalCommand.ArgumentList), copy);
        });
    }

    private void RequireLocalTerminal()
    {
        if (IsRunspacePushed)
            throw new PSNotSupportedException("Use a local PowerShell tab to open a system terminal.");
    }
}
