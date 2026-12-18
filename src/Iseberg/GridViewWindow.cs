using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Iseberg.Core;

namespace Iseberg;

/// <summary>Owned modeless window. Only the requesting pipeline waits for interactive results.</summary>
public sealed class GridViewWindow : Window
{
    private readonly GridViewRequest request;
    private readonly TextBox filter = new() { Name = "GridFilter", PlaceholderText = "Filter rows or enter Column:value", MaxLength = 320, Height = 30 };
    private readonly ListBox rows = new() { Name = "GridRows", Padding = new(0), BorderThickness = new(0) };
    private readonly TextBlock status = new() { Name = "GridStatus", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Button submit = new() { Name = "GridSubmit", Content = "OK", Height = 30, MinWidth = 78, IsDefault = true };
    private readonly Button export = new() { Name = "GridExport", Content = "Export CSV...", Height = 30, MinWidth = 100 };
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<TextBlock> headers = [];
    private readonly double[] widths;
    private IReadOnlyList<GridViewRow> visible;
    private CancellationTokenSource? query;
    private bool exporting;
    private bool descending;
    private int sortBy = -1;

    public GridViewWindow(GridViewRequest request, string sessionName)
    {
        this.request = request;
        ClassicDialog.Apply(this);
        Title = request.Title + " (" + sessionName + ")";
        Width = 940 * DesktopTheme.TextScale;
        Height = 570 * DesktopTheme.TextScale;
        MinWidth = 510;
        MinHeight = 295;
        CanResize = true;
        bool selecting = request.OutputMode != GridViewOutputMode.None;
        visible = request.Rows;
        widths = request.Columns.Select((name, i) => Math.Clamp(
            Math.Max(name.Length + 3, visible.Take(40).Max(row => row[i].Length)) * 7 + 34, 130, 370)
            * DesktopTheme.TextScale).ToArray();
        var clear = new Button { Name = "GridClear", Content = "Clear", Height = 30, MinWidth = 66 };
        var cancel = new Button { Name = "GridCancel", Content = selecting ? UiText.Get("Cancel") : "Close", Height = 30, MinWidth = 78, IsCancel = true };
        var toolbar = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 8 };
        toolbar.Children.Add(filter);
        Grid.SetColumn(clear, 1); toolbar.Children.Add(clear);
        Grid.SetColumn(export, 2); toolbar.Children.Add(export);

        var heading = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(4,0,4,0) };
        for (int i = 0; i < request.Columns.Count; i++)
        {
            int column = i;
            var text = new TextBlock { Text = request.Columns[i], TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeight.SemiBold };
            headers.Add(text);
            var button = new Button { Name = "GridColumn" + i, Content = text, Width = widths[i], Height = 31, Padding = new(8,0) };
            AutomationProperties.SetName(button, "Sort by " + request.Columns[i]);
            ToolTip.SetTip(button, request.Columns[i] + " (click to sort)");
            button.Click += (_, _) =>
            {
                descending = column == sortBy && !descending;
                sortBy = column;
                for (int j = 0; j < headers.Count; j++)
                    headers[j].Text = request.Columns[j] + (j == sortBy ? descending ? " ▼" : " ▲" : "");
                Refresh(debounce: false);
            };
            heading.Children.Add(button);
        }
        var headerScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = heading, Background = DesktopTheme.Brush("ControlBrush")
        };
        rows.SelectionMode = request.OutputMode == GridViewOutputMode.Single ? SelectionMode.Single : SelectionMode.Multiple;
        rows.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        rows.AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
        {
            if (e.Source is ScrollViewer body) headerScroll.Offset = new(body.Offset.X, 0);
        });
        // Avalonia sends null when detaching a recycled presenter during sort/filter.
        rows.ItemTemplate = new FuncDataTemplate<GridViewRow>((row, _) => row is null ? null : MakeRow(row));
        rows.ItemsSource = visible;
        var table = new Grid { RowDefinitions = new("Auto,*") };
        table.Children.Add(headerScroll);
        Grid.SetRow(rows, 1); table.Children.Add(rows);
        var frame = new Border { BorderBrush = DesktopTheme.Brush("BorderBrush"), BorderThickness = new(1), Child = table };

        var footer = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 8 };
        footer.Children.Add(status);
        if (selecting) { Grid.SetColumn(submit, 1); footer.Children.Add(submit); }
        Grid.SetColumn(cancel, 2); footer.Children.Add(cancel);
        var layout = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10, Margin = new(14) };
        layout.Children.Add(toolbar);
        Grid.SetRow(frame, 1); layout.Children.Add(frame);
        Grid.SetRow(footer, 2); layout.Children.Add(footer);
        Content = layout;
        Dialogs.RegisterNames(this);
        AutomationProperties.SetName(filter, "Filter results");
        AutomationProperties.SetName(rows, "Results");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        UpdateStatus();
        clear.Click += (_, _) => { filter.Text = ""; filter.Focus(); };
        filter.TextChanged += (_, _) => Refresh(debounce: true);
        export.Click += async (_, _) => await ExportAsync();
        rows.SelectionChanged += (_, _) => UpdateStatus();
        cancel.Click += (_, _) => Close();
        submit.Click += (_, _) =>
        {
            if (!selecting || query is not null) return;
            var selection = Selected();
            request.Response.TrySetResult(visible.Where(row => selection.Contains(row.Index)).Select(row => row.Index).ToArray());
            Close();
        };
        Opened += (_, _) => filter.Focus();
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
            request.Response.TrySetResult(null);
        };
        KeyDown += (_, e) =>
        {
            if (e is { Key: Key.F, KeyModifiers: KeyModifiers.Control })
            {
                filter.Focus(); filter.SelectAll(); e.Handled = true;
            }
        };
    }

    private StackPanel MakeRow(GridViewRow row)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        for (int c = 0; c < widths.Length; c++)
        {
            var value = row[c];
            var cell = new TextBlock
            {
                Width = widths[c], Padding = new(8,3), TextTrimming = TextTrimming.CharacterEllipsis,
                Text = value.ReplaceLineEndings(" "), MaxLines = 1
            };
            if (value.Length > 0) ToolTip.SetTip(cell, value);
            AutomationProperties.SetName(cell, request.Columns[c] + ": " + value);
            panel.Children.Add(cell);
        }
        return panel;
    }

    private HashSet<int> Selected() => rows.SelectedItems?.OfType<GridViewRow>().Select(row => row.Index).ToHashSet() ?? [];

    private void UpdateStatus()
    {
        export.IsEnabled = !exporting && query is null && visible.Count > 0;
        submit.IsEnabled = query is null && !exporting;
        string mode = request.OutputMode switch
        {
            GridViewOutputMode.Single => "Select one",
            GridViewOutputMode.Multiple => "Ctrl or Shift for multiple",
            _ => "View only"
        };
        status.Text = query is not null ? "Filtering..." : exporting ? "Exporting..." :
            $"{visible.Count:N0} of {request.Rows.Count:N0} rows   |   {rows.SelectedItems?.Count ?? 0:N0} selected   |   {mode}" +
            (request.DisplayLimited ? "\nSome columns or values were truncated. CSV uses the displayed values." : "");
    }

    private async void Refresh(bool debounce)
    {
        if (lifetime.IsCancellationRequested) return;
        query?.Cancel();
        using var current = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        query = current;
        bool failed = false;
        UpdateStatus();
        try
        {
            if (debounce) await Task.Delay(160, current.Token);
            var search = filter.Text ?? "";
            int column = sortBy;
            bool reverse = descending;
            var next = await Task.Run(() => request.Query(search, column, reverse, current.Token), current.Token);
            if (current.IsCancellationRequested) return;
            var selected = Selected();
            rows.SelectedIndex = -1;
            rows.ItemsSource = visible = next;
            if (selected.Count > 0)
            {
                // Repeated SelectedItems.Add searches the entire source for each item.
                // Restore contiguous ranges by view index and publish one change.
                var selection = rows.Selection;
                selection.BeginBatchUpdate();
                try
                {
                    for (int i = 0; i < next.Count; i++)
                    {
                        if (!selected.Contains(next[i].Index)) continue;
                        int start = i;
                        while (i + 1 < next.Count && selected.Contains(next[i + 1].Index)) i++;
                        if (start == i) selection.Select(i);
                        else selection.SelectRange(start, i);
                    }
                }
                finally { selection.EndBatchUpdate(); }
            }
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            failed = true;
            System.Diagnostics.Trace.TraceError("Grid view refresh failed: {0}", error.GetType().Name);
        }
        finally
        {
            if (query == current)
            {
                query = null;
                if (!current.IsCancellationRequested)
                {
                    UpdateStatus();
                    if (failed)
                    {
                        status.Text = "Unable to refresh results. Change the filter or close this window.";
                        submit.IsEnabled = export.IsEnabled = false;
                    }
                }
            }
        }
    }

    private async Task ExportAsync()
    {
        if (!export.IsEnabled) return;
        var snapshot = visible;
        var token = lifetime.Token;
        exporting = true;
        UpdateStatus();
        string? message = null;
        try
        {
            var result = await StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "Export filtered rows", SuggestedFileName = "Results.csv", DefaultExtension = "csv",
                ShowOverwritePrompt = true, FileTypeChoices = [new("CSV file") { Patterns = ["*.csv"] }]
            });
            if (result is null || token.IsCancellationRequested) return;
            var path = result.TryGetLocalPath() ?? throw new IOException("Choose a local file.");
            await Task.Run(() => ExportFileAsync(path, snapshot, token), token);
            message = $"Exported {snapshot.Count:N0} rows.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException)
        { message = "Could not export rows. " + ex.Message; }
        finally
        {
            exporting = false;
            if (!token.IsCancellationRequested)
            {
                UpdateStatus();
                if (message is not null) status.Text = message;
            }
        }
    }

    private async Task ExportFileAsync(string destination, IReadOnlyList<GridViewRow> snapshot, CancellationToken token)
    {
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, Options = FileOptions.Asynchronous | FileOptions.SequentialScan };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options))
            {
                created = true;
                await request.WriteCsvAsync(stream, snapshot, token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (created) File.Delete(temporary); }
    }
}
