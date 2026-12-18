using Avalonia.Threading;
using Iseberg.Core;

namespace Iseberg;

public sealed partial class WorkbenchControl
{
    private readonly Dictionary<SessionModel, Action<CommandHelpDocument>> helpHandlers = [];
    private readonly Dictionary<SessionModel, CommandHelpWindow> helpWindows = [];

    private void AttachHelpWindows(SessionModel session)
    {
        void Open(CommandHelpDocument document) => Dispatcher.UIThread.Post(() =>
        {
            if (windowClosed || !helpHandlers.ContainsKey(session)) return;
            try
            {
                if (helpWindows.Remove(session, out var prior)) prior.Close();
                var window = new CommandHelpWindow(document, settings.HelpView, SaveHelpViewAsync);
                window.Title = PromptTitle(session, window.Title);
                window.Closed += (_, _) =>
                {
                    if (helpWindows.GetValueOrDefault(session) == window) helpWindows.Remove(session);
                };
                window.Show(HostWindow);
                helpWindows[session] = window;
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or NotSupportedException)
            {
                session.Console.Append(new("Could not show help. " + exception.Message + Environment.NewLine, OutputKind.Error));
            }
        });
        helpHandlers.Add(session, Open);
        session.Engine.HelpWindowRequested += Open;
    }

    private void DetachHelpWindows(SessionModel session)
    {
        if (helpHandlers.Remove(session, out var handler)) session.Engine.HelpWindowRequested -= handler;
        if (helpWindows.Remove(session, out var window)) window.Close();
    }
}
