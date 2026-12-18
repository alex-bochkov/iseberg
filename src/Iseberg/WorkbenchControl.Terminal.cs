using Avalonia.Threading;
using Iseberg.Core;

namespace Iseberg;

public sealed partial class WorkbenchControl
{
    /// <summary>Opens the local terminal picker. Only explicit submission can start a process.</summary>
    public async Task RunInTerminalAsync()
    {
        VerifyInitialized();
        if (displayedSession is not { } session || session.Engine.IsRunspacePushed)
            throw new InvalidOperationException("Select a local PowerShell tab to open a terminal.");
        var runspace = session.Engine.RunspaceId;

        void VerifySession()
        {
            if (windowClosed || closingInProgress || !Workbench.Sessions.Contains(session) ||
                displayedSession != session || Workbench.SelectedSession != session ||
                session.Engine.RunspaceId != runspace || session.Engine.State != SessionState.Ready)
                throw new InvalidOperationException("Select the original, idle PowerShell tab before launching a terminal.");
        }

        var defaults = await session.Engine.GetTerminalDefaultsAsync(windowCancellation.Token);
        VerifySession();
        var tab = displayedFile;
        var file = tab?.File;
        var version = file?.SavedVersion;
        var script = file is { IsDirty: false, IsRemote: false, Path: { } path } &&
            string.Equals(Path.GetExtension(path), ".ps1", StringComparison.OrdinalIgnoreCase) ? path : null;
        var dialog = new TerminalWindow(session.DisplayName, defaults.Directory, defaults.PowerShell, script);
        TerminalLaunch? launch;
        using (windowCancellation.Token.Register(() => Dispatcher.UIThread.Post(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            })))
            launch = await dialog.ShowDialog<TerminalLaunch?>(HostWindow);
        if (launch is null) return;
        VerifySession();
        if (launch.RunsScript)
        {
            void VerifyScript()
            {
                if (tab is null || file is null || script is null || displayedFile != tab || session.SelectedFile != tab ||
                    tab.File != file || file.IsDirty || file.IsRemote || file.Path != script || file.SavedVersion != version)
                    throw new InvalidOperationException("The selected script changed. Check the file before launching it.");
            }

            VerifyScript();
            await VerifyRunTargetAsync(session, tab!, runspace);
            VerifySession();
            VerifyScript();
        }

        try { await session.Engine.RunInTerminalAsync(launch.Executable, launch.Arguments, launch.Directory); }
        finally
        {
            if (!windowClosed) { FlushOutput(); RefreshState(); }
        }
    }
}
