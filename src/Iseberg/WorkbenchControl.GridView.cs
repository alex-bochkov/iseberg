using Avalonia.Threading;
using Iseberg.Core;

namespace Iseberg;

public sealed partial class WorkbenchControl
{
    private readonly Dictionary<SessionModel, Action<GridViewRequest>> gridViewHandlers = [];
    private readonly Dictionary<GridViewWindow, (SessionModel Session, GridViewRequest Request)> openGridViews = [];

    private void AttachGridView(SessionModel session)
    {
        Action<GridViewRequest> handler = request => Dispatcher.UIThread.Post(() => OpenGridView(session, request));
        gridViewHandlers.Add(session, handler);
        session.Engine.GridViewRequested += handler;
    }

    private void DetachGridView(SessionModel session)
    {
        if (gridViewHandlers.Remove(session, out var handler)) session.Engine.GridViewRequested -= handler;
        foreach (var (window, owner) in openGridViews.Where(pair => pair.Value.Session == session).ToArray())
        {
            owner.Request.Response.TrySetCanceled();
            window.Close();
        }
    }

    private void CloseGridViews()
    {
        foreach (var session in gridViewHandlers.Keys.ToArray()) DetachGridView(session);
    }

    private void OpenGridView(SessionModel session, GridViewRequest request)
    {
        if (request.Response.Task.IsCompleted) return;
        if (windowClosed || !gridViewHandlers.ContainsKey(session))
        {
            request.Response.TrySetCanceled();
            return;
        }
        if (openGridViews.Count >= 12)
        {
            request.Response.TrySetException(new InvalidOperationException("Close an open results window before opening another grid. The limit is 12 windows."));
            return;
        }
        GridViewWindow? window = null;
        try
        {
            window = new GridViewWindow(request, session.DisplayName);
            openGridViews.Add(window, (session, request));
            window.Closed += (_, _) => openGridViews.Remove(window);
            window.Show(HostWindow);
            // Stop can race the dispatcher between the first completion check and Show.
            if (request.Wait || !request.Response.TrySetResult([])) CloseWhenTaskCompletes(window, request.Response.Task);
        }
        catch (Exception error)
        {
            request.Response.TrySetException(error);
            if (window is not null)
            {
                openGridViews.Remove(window);
                window.Close();
            }
        }
    }
}
