using System.Text;

namespace Iseberg.Core;

public enum GridViewOutputMode { None, Single, Multiple }

internal readonly record struct GridCell(string? Text, IComparable? Key = null);

/// <summary>A display-only snapshot. Index is stable under sorting and filtering.</summary>
public sealed class GridViewRow
{
    private readonly GridCell[] cells;
    public int Index { get; }
    internal GridViewRow(int index, GridCell[] cells) { Index = index; this.cells = cells; }

    internal GridCell Cell(int column) => (uint)column < cells.Length ? cells[column] : default;
    public string this[int column] => Cell(column).Text ?? "";

    internal bool Contains(string value, int column) => column >= 0
        ? this[column].Contains(value, StringComparison.OrdinalIgnoreCase)
        : cells.Any(c => c.Text?.Contains(value, StringComparison.OrdinalIgnoreCase) == true);
}

/// <summary>
/// Safe display values only. Complete Response with source row indices, or null to dismiss.
/// For a non-waiting view acknowledge the opened window with an empty selection.
/// </summary>
public sealed class GridViewRequest
{
    public string Title { get; }
    public bool Wait { get; }
    public GridViewOutputMode OutputMode { get; }
    public IReadOnlyList<string> Columns { get; }
    public IReadOnlyList<GridViewRow> Rows { get; }
    public bool DisplayLimited { get; }
    public TaskCompletionSource<IReadOnlyList<int>?> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal GridViewRequest(string title, bool wait, GridViewOutputMode mode,
        List<string> columns, List<GridViewRow> rows, bool limited)
    {
        Title = title;
        Wait = wait || mode != GridViewOutputMode.None;
        OutputMode = mode;
        Columns = columns.AsReadOnly();
        Rows = rows.AsReadOnly();
        DisplayLimited = limited;
    }

    /// <summary>Match all search terms, with optional double quotes and Column:value qualifiers.</summary>
    public IReadOnlyList<GridViewRow> Query(string filter, int sortColumn = -1, bool descending = false,
        CancellationToken cancellationToken = default)
    {
        if (sortColumn < -1 || sortColumn >= Columns.Count) throw new ArgumentOutOfRangeException(nameof(sortColumn));
        var terms = SearchTerms(filter).ToArray();
        if (terms.Length == 0 && sortColumn < 0) return Rows;
        var result = new List<GridViewRow>(Rows.Count);
        foreach (var row in Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (terms.All(t => row.Contains(t.Value, t.Column))) result.Add(row);
        }

        if (sortColumn >= 0)
            result.Sort((a, b) =>
            {
                var left = a.Cell(sortColumn);
                var right = b.Cell(sortColumn);
                // Missing values sort last. Original order breaks ties, including duplicate objects.
                if (left.Text is null || right.Text is null)
                    return left.Text == right.Text ? a.Index.CompareTo(b.Index) : left.Text is null ? 1 : -1;
                // Keep mixed columns transitive. Comparing a pair numerically and the next
                // pair as text without a type ordering can make List.Sort fail.
                int order = SortGroup(left.Key).CompareTo(SortGroup(right.Key));
                if (order == 0)
                    order = left.Key is not null ? left.Key.CompareTo(right.Key)
                        : StringComparer.CurrentCultureIgnoreCase.Compare(left.Text, right.Text);
                else if (left.Key is double or decimal && right.Key is double or decimal)
                {
                    // Compare mixed numeric representations by value. Keep the type
                    // order on a tie so rounded large integers still sort consistently.
                    var numeric = Convert.ToDouble(left.Key).CompareTo(Convert.ToDouble(right.Key));
                    if (numeric != 0) order = numeric;
                }
                return order == 0 ? a.Index.CompareTo(b.Index) : descending ? -Math.Sign(order) : Math.Sign(order);
            });
        return result;
    }

    private static int SortGroup(IComparable? key) => key switch
    {
        decimal => 0, double => 1, long => 2, int => 3, _ => 4
    };

    private IEnumerable<(int Column, string Value)> SearchTerms(string text)
    {
        bool quoted = false;
        var term = new StringBuilder();
        for (int i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] == '"') { quoted = !quoted; continue; }
            if (i < text.Length && (quoted || !char.IsWhiteSpace(text[i]))) { term.Append(text[i]); continue; }
            if (term.Length == 0) continue;
            var value = term.ToString();
            term.Clear();
            var separator = value.IndexOf(':');
            int column = -1;
            if (separator > 0)
            {
                var prefix = value[..separator];
                for (int c = 0; c < Columns.Count; c++)
                    if (Columns[c].Equals(prefix, StringComparison.OrdinalIgnoreCase)) { column = c; break; }
            }
            yield return (column, column < 0 ? value : value[(separator + 1)..]);
        }
    }

    /// <summary>Export the current view, never the original live objects, as UTF-8 CSV.</summary>
    public async Task WriteCsvAsync(Stream destination, IReadOnlyList<GridViewRow> view, CancellationToken token = default)
    {
        await using var writer = new StreamWriter(destination, new UTF8Encoding(true), 65536, leaveOpen: true)
        {
            NewLine = "\r\n"
        };
        await writer.WriteLineAsync(string.Join(",", Columns.Select(name => Quote(name))).AsMemory(), token).ConfigureAwait(false);
        var line = new StringBuilder();
        foreach (var row in view)
        {
            token.ThrowIfCancellationRequested();
            line.Clear();
            for (int c = 0; c < Columns.Count; c++)
            {
                if (c > 0) line.Append(',');
                line.Append(Quote(row[c], row.Cell(c).Key is decimal or double));
            }
            await writer.WriteLineAsync(line.ToString().AsMemory(), token).ConfigureAwait(false);
        }
    }

    private static string Quote(string text, bool numeric = false)
    {
        // CSV quoting alone does not prevent spreadsheet formulas. Protect headers too.
        var trimmed = text.AsSpan().TrimStart();
        if (!numeric && (!trimmed.IsEmpty && trimmed[0] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠' ||
            text.Length > 0 && text[0] is '\t' or '\r' or '\n'))
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
