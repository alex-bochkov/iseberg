using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Iseberg;

public sealed class ToolbarIcon : Control
{
    public static readonly StyledProperty<string> KindProperty = AvaloniaProperty.Register<ToolbarIcon, string>(nameof(Kind), "New");
    public string Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    static ToolbarIcon() => AffectsRender<ToolbarIcon>(KindProperty);
    public ToolbarIcon() { Width = 18; Height = 18; }
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        DesktopTheme.Changed += InvalidateVisual;
    }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DesktopTheme.Changed -= InvalidateVisual;
        base.OnDetachedFromVisualTree(e);
    }

    // Only the fixed path strings below are cached. Arbitrary Kind values share the fallback.
    private static readonly Dictionary<string, Geometry> Shapes = [];

    public override void Render(DrawingContext context)
    {
        var path = PathFor(Kind);
        if (!Shapes.TryGetValue(path, out var shape)) Shapes[path] = shape = Geometry.Parse(path);
        var ink = DesktopTheme.Brush(Kind switch
        {
            "Run" or "Continue" or "RunSelection" or "Selection" or "RunWithParameters" or "RunInTerminal" => "RunInkBrush",
            "Stop" or "Breakpoint" or "BreakAll" or "Diagnostic" => "ErrorInkBrush",
            "NewSession" or "Save" or "SaveAll" or "Commands" or "DebuggerPanes" => "AccentInkBrush",
            _ => "ControlTextBrush"
        });
        if (DesktopTheme.HighContrast)
            ink = Avalonia.Controls.Documents.TextElement.GetForeground(this) ?? DesktopTheme.Brush("ControlTextBrush");
        var filled = Kind is "Run" or "Stop" or "Breakpoint";
        using var scale = context.PushTransform(Matrix.CreateScale(Bounds.Width / 20, Bounds.Height / 20));
        context.DrawGeometry(filled ? ink : null, new Pen(ink, 1.55, lineCap: PenLineCap.Round,
            lineJoin: PenLineJoin.Round), shape);
    }

    private static string PathFor(string kind) => kind switch
    {
        "New" => "M4 2H12L16 6V18H4Z M12 2V6H16 M7 12H13 M10 9V15",
        "Open" or "OpenRemoteFile" => "M2 16V4H8L10 6H16V9 M2 16L5 9H18L15 16Z",
        "Save" => "M3 2H14L17 5V18H3Z M6 2V7H13V2 M6 18V11H14V18",
        "SaveAll" => "M5 2H15L18 5V15H5Z M8 2V6H14V2 M8 15V10H15V15 M2 6V18H14",
        "SaveAs" => "M8 17H2V2H13L16 5V7 M5 2V7H12V2 M10 18L11 15L17 9L19 11L13 17Z",
        "Encoding" => "M2 15L6 5L10 15 M4 12H8 M13 6H18 M13 10H17 M13 14H18",
        "Print" => "M5 7V2H15V7 M5 14H2V7H18V14H15 M5 11H15V18H5Z M13 9H15",
        "Reload" or "CheckForUpdates" => "M16 7A7 7 0 1 0 17 12 M16 2V7H11",
        "Close" or "CloseSession" => "M5 5L15 15 M15 5L5 15",
        "Exit" or "ExitRemoteSession" => "M9 3H3V17H9 M7 10H18 M14 6L18 10L14 14",
        "NewSession" => "M17 9V3H2V16H9 M5 7L8 10L5 13 M11 14H19 M15 10V18",
        "NewRemoteSession" => "M2 3H18V14H2Z M5 6L8 8.5L5 11 M10 11H14 M10 14V17 M6 17H14",
        "Copy" => "M7 7H17V18H7Z M4 13H3V2H13V4",
        "Paste" => "M6 4H3V18H17V4H14 M7 2H13V6H7Z M7 10H13 M7 14H11",
        "Cut" => "M7 5A2.5 2.5 0 1 1 2 5A2.5 2.5 0 1 1 7 5 M7 15A2.5 2.5 0 1 1 2 15A2.5 2.5 0 1 1 7 15 M6.5 6.5L17 17 M6.5 13.5L17 3",
        "Undo" => "M7 3L2 8L7 13 M2 8H12Q18 8 18 14V16",
        "Redo" => "M13 3L18 8L13 13 M18 8H8Q2 8 2 14V16",
        "Find" => "M14 8A6 6 0 1 1 2 8A6 6 0 1 1 14 8 M12.5 12.5L18 18",
        "Replace" => "M2 6H17L13 2 M18 14H3L7 18",
        "GoToLine" => "M2 10H11 M7 6L11 10L7 14 M14 4H18 M14 10H18 M14 16H18",
        "Run" => "M5 3L17 10L5 17Z",
        "RunWithParameters" => "M2 4H5 M8 4H18 M5 2V6H8V2Z M2 10H7 M2 16H7 M11 8L18 13L11 18Z",
        "RunInTerminal" => "M2 3H18V17H2Z M5 7L8 10L5 13 M10 13H15",
        "Continue" => "M3 3L14 10L3 17Z M17 3V17",
        "Selection" or "RunSelection" => "M2 4H13 M2 9H7 M2 14H7 M10 8L18 13L10 18Z",
        "Stop" => "M4 4H16V16H4Z",
        "BreakAll" => "M6 4V16 M14 4V16",
        "Breakpoint" => "M16 10A6 6 0 1 1 4 10A6 6 0 1 1 16 10",
        "RemoveBreakpoints" => "M3 3L17 17 M5 14A6 6 0 0 0 14 15 M6 5A6 6 0 0 1 15 6",
        "NewBreakpoint" => "M17 10A7 7 0 1 1 3 10A7 7 0 1 1 17 10 M7 10H13 M10 7V13",
        "StepInto" => "M10 2V13 M6 9L10 13L14 9 M4 17H16",
        "StepOut" => "M10 14V3 M6 7L10 3L14 7 M4 17H16",
        "StepOver" => "M3 11C3 1 17 1 17 11 M13 8L17 12L19 7 M8 16H12",
        "Options" => "M2 6H6 M10 6H18 M6 4H10V8H6Z M2 14H10 M14 14H18 M10 12H14V16H10Z",
        "Snippets" or "Complete" or "MatchBrace" or "SelectBrace" => "M6 5L2 10L6 15 M14 5L18 10L14 15 M12 2L8 18",
        "CreateSnippet" => "M5 5L1 10L5 15 M8 5L12 10L8 15 M13 14H19 M16 11V17",
        "ImportSnippets" => "M10 2V12 M6 8L10 12L14 8 M3 12V17H17V12",
        "ExportSnippets" => "M10 12V2 M6 6L10 2L14 6 M3 12V17H17V12",
        "Clear" => "M2 12L12 2L18 8L9 17H7Z M7 7L13 13 M9 17H18",
        "Profiles" or "AutoProfiles" => "M14 6A4 4 0 1 1 6 6A4 4 0 1 1 14 6 M3 18C3 10 17 10 17 18",
        "ExecutionPolicy" => "M10 2L17 5V10Q16 15 10 18Q4 15 3 10V5Z M7 10L9 12L13 8",
        "SelectAll" => "M3 7V3H7 M13 3H17V7 M17 13V17H13 M7 17H3V13 M7 7H13V13H7Z",
        "ZoomIn" => "M14 8A6 6 0 1 1 2 8A6 6 0 1 1 14 8 M12.5 12.5L18 18 M5 8H11 M8 5V11",
        "ZoomOut" => "M14 8A6 6 0 1 1 2 8A6 6 0 1 1 14 8 M12.5 12.5L18 18 M5 8H11",
        "Fold" => "M5 3L10 8L15 3 M5 17L10 12L15 17",
        "LineNumbers" => "M3 4H4V8 M8 6H18 M3 12Q6 11 4 14L3 16H6 M8 14H18",
        "WordWrap" => "M2 4H18 M2 9H14A3 3 0 0 1 14 15H9 M11 12L8 15L11 18 M2 15H5",
        "Top" => "M2 3H18V17H2Z M2 11H18",
        "Right" => "M2 3H18V17H2Z M9 3V17",
        "Maximized" => "M2 3H18V17H2Z M2 6H18",
        "Commands" or "ShowCommand" => "M2 3H18V17H2Z M12 3V17 M5 7L8 10L5 13 M15 7V8 M15 12V13",
        "FocusScript" => "M3 4H17 M3 9H17 M3 14H12",
        "FocusConsole" => "M3 4L9 10L3 16 M10 16H17",
        "DebuggerPanes" => "M6 4L4 2 M14 4L16 2 M5 9A5 5 0 0 1 15 9V13A5 5 0 0 1 5 13Z M2 7L5 9H15L18 7 M2 12H5 M15 12H18 M2 17L5 15 M15 15L18 17 M10 9V17",
        "Diagnostic" => "M10 2L19 17H1Z M10 7V11 M10 14V14.2",
        "About" => "M18 10A8 8 0 1 1 2 10A8 8 0 1 1 18 10 M10 9V14 M10 6V6.2",
        _ => "M18 10A8 8 0 1 1 2 10A8 8 0 1 1 18 10 M7 7C7 3.5 14 4 13 8Q13 9 10 11 M10 14V14.2"
    };
}
