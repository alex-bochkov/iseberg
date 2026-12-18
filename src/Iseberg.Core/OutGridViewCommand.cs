using System.Globalization;
using System.Management.Automation;
using System.Net;
using System.Security;

namespace Iseberg.Core;

[Cmdlet(VerbsData.Out, "IsebergGridView", DefaultParameterSetName = "PassThru")]
[OutputType(typeof(PSObject))]
public sealed class OutGridViewCommand : PSCmdlet
{
    private const int MaxRows = 50_000, MaxColumns = 64, MaxCells = 500_000, MaxChars = 32_000_000;
    private readonly List<string> columns = [];
    private readonly Dictionary<string, int> columnIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<GridViewRow> rows = [];
    private readonly List<PSObject> source = [];
    private int characters;
    private bool limited;

    [Parameter(ValueFromPipeline = true)]
    [AllowNull]
    public PSObject? InputObject { get; set; }

    [Parameter]
    public string? Title { get; set; }

    [Parameter(ParameterSetName = "PassThru")]
    public SwitchParameter PassThru { get; set; }

    [Parameter(ParameterSetName = "OutputMode")]
    public GridViewOutputMode OutputMode { get; set; }

    [Parameter(ParameterSetName = "Wait")]
    public SwitchParameter Wait { get; set; }

    private GridViewOutputMode Mode => PassThru ? GridViewOutputMode.Multiple : OutputMode;

    protected override void ProcessRecord()
    {
        if (InputObject is null) return;
        var value = InputObject.BaseObject;
        if (value is null) return;
        if (value.GetType().Namespace == "Microsoft.PowerShell.Commands.Internal.Format")
            throw new PSInvalidOperationException("Pipe objects to Out-GridView before formatting. Use Select-Object to choose properties.");
        if (rows.Count >= MaxRows) throw TooLarge();

        // Snapshot on the runspace thread. Neither the view nor the exporter touches live PSObjects.
        var cells = new GridCell[columns.Count];
        void Add(string name, object? item)
        {
            if (!columnIndex.TryGetValue(name, out var index))
            {
                if (columns.Count >= MaxColumns || name.Length > 512) { limited = true; return; }
                columnIndex.Add(name, index = columns.Count);
                columns.Add(name);
                Array.Resize(ref cells, columns.Count);
            }
            var cell = Display(item);
            characters += cell.Text?.Length ?? 0;
            if (characters > MaxChars) throw TooLarge();
            cells[index] = cell;
        }

        if (IsScalar(value) || value is SecureString or PSCredential or NetworkCredential or Array)
            Add("Value", value);
        else
        {
            var any = false;
            foreach (var property in InputObject.Properties)
            {
                if (Stopping) throw new PipelineStoppedException();
                if (!property.IsGettable || property is PSScriptProperty or PSCodeProperty) continue;
                if (columns.Count >= MaxColumns && !columnIndex.ContainsKey(property.Name)) { limited = true; continue; }
                object? member;
                try { member = CommandParameterDescription.HasSensitiveName(property.Name) ? "[redacted]" : property.Value; }
                catch (Exception ex) when (ex is RuntimeException or InvalidOperationException or NotSupportedException)
                { member = "[unavailable]"; }
                Add(property.Name, member);
                any = true;
            }
            if (!any || columns.Count == 0) Add("Value", value);
        }
        if ((rows.Count + 1) * columns.Count > MaxCells) throw TooLarge();
        rows.Add(new GridViewRow(rows.Count, cells));
        if (Mode != GridViewOutputMode.None) source.Add(InputObject);
    }

    protected override void EndProcessing()
    {
        if (rows.Count == 0 || Stopping) return;
        if (Host.PrivateData?.BaseObject is not WorkbenchHostServices host || host.IsRunspacePushed())
            throw new PSNotSupportedException("Out-GridView requires a local Iseberg session.");
        var request = new GridViewRequest(string.IsNullOrWhiteSpace(Title) ? "Out-GridView" : Title,
            Wait, Mode, columns, rows, limited);
        host.ShowGrid(request);
        if (Mode == GridViewOutputMode.None || Stopping) return;
        var selected = request.Response.Task.GetAwaiter().GetResult()?.ToArray();
        if (selected is null) return;
        if (Mode == GridViewOutputMode.Single && selected.Length > 1 ||
            selected.Any(i => (uint)i >= source.Count) || selected.Distinct().Count() != selected.Length)
            throw new PSInvalidOperationException("The grid returned an invalid selection.");
        foreach (var index in selected)
        {
            if (Stopping) throw new PipelineStoppedException();
            WriteObject(source[index], enumerateCollection: false);
        }
    }

    private static PSInvalidOperationException TooLarge() => new(
        "Out-GridView exceeded its limit of 50,000 rows, 500,000 cells or 32 million characters. Use Where-Object or Select-Object to narrow the results.");

    private static bool IsScalar(object value) =>
        value.GetType().IsPrimitive || value is string or decimal or Enum or Guid or DateTime or DateTimeOffset
            or TimeSpan or Version or DateOnly or TimeOnly or IPAddress;

    private GridCell Display(object? value)
    {
        if (value is PSObject wrapped) value = wrapped.BaseObject;
        if (value is null or DBNull) return default;
        if (value is SecureString or PSCredential or NetworkCredential) return new("[redacted]");
        if (value is Array array) return new($"[{array.Length} items]");
        // Do not serialize nested objects or evaluate arbitrary ToString overrides for CSV/display.
        if (!IsScalar(value)) return new("[" + value.GetType().Name + "]");
        var text = Convert.ToString(value, CultureInfo.CurrentCulture) ?? "";
        if (text.Length > 4096)
        {
            int end = char.IsHighSurrogate(text[4094]) ? 4094 : 4095;
            text = text[..end] + "…";
            limited = true;
        }
        IComparable? key = value switch
        {
            sbyte or byte or short or ushort or int or uint or long or ulong or decimal =>
                Convert.ToDecimal(value, CultureInfo.InvariantCulture),
            float or double => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            DateTime v => v.Ticks,
            DateTimeOffset v => v.UtcTicks,
            DateOnly v => v.DayNumber,
            TimeOnly v => v.Ticks,
            TimeSpan v => v.Ticks,
            _ => null
        };
        return new(text, key);
    }
}

public sealed partial class PowerShellSession
{
    private GridViewRequest? pendingGrid;
    public event Action<GridViewRequest>? GridViewRequested;

    private void CancelPendingGrid() => pendingGrid?.Response.TrySetCanceled();

    private void ShowGrid(GridViewRequest request)
    {
        lock (sync)
        {
            if (stopRequested || disposing || disposed) throw new PipelineStoppedException();
            pendingGrid = request;
        }
        try
        {
            var handler = GridViewRequested ?? throw new PSNotSupportedException("No grid view handler is attached to this host.");
            handler(request);
            request.Response.Task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { throw new PipelineStoppedException(); }
        finally { lock (sync) pendingGrid = null; }
    }
}
