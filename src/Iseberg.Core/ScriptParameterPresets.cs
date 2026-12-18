using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Iseberg.Core;

/// <summary>Named, opt-in literal values for one saved script. The script path never comes from a preset.</summary>
public sealed class ScriptParameterPresets
{
    private sealed record Item(string Type, string Text, bool Boolean);
    private sealed record Preset(string Set, Dictionary<string, Item> Values);

    private readonly string? storagePath;
    private readonly string scriptPath;
    private readonly Dictionary<string, Preset> presets = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> Names => presets.Keys.Order(StringComparer.OrdinalIgnoreCase);

    private ScriptParameterPresets(string scriptPath, string? storagePath)
    {
        this.scriptPath = scriptPath;
        this.storagePath = storagePath;
    }

    public static async Task<ScriptParameterPresets> OpenAsync(string scriptPath, string? settingsPath)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(scriptPath))));
        var path = settingsPath is null ? null : Path.Combine(settingsPath + ".parameters", hash + ".json");
        var store = new ScriptParameterPresets(scriptPath, path);
        if (path is null || !File.Exists(path)) return store;
        await using var input = File.OpenRead(path);
        if (input.Length > 1_048_576) throw new InvalidDataException("The preset file exceeds 1 MB.");
        var saved = await JsonSerializer.DeserializeAsync<Dictionary<string, Preset>>(input)
            ?? throw new InvalidDataException("The preset file is empty.");
        foreach (var (key, preset) in saved)
        {
            if (preset?.Values is null || string.IsNullOrWhiteSpace(preset.Set) ||
                preset.Values.Values.Any(v => v is null || v.Text is null || v.Type is null)) continue;
            store.presets[key] = preset;
        }
        return store;
    }

    public async Task SaveAsync(string name, CommandForm form, IReadOnlySet<string> approvedFields)
    {
        Validate(form.Description);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 80 || name.Any(char.IsControl))
            throw new ArgumentException("Enter a preset name of up to 80 characters.");
        var items = new Dictionary<string, Item>();
        foreach (var p in form.SelectedSet.Parameters.Where(p => !p.IsSensitive && approvedFields.Contains(p.Name)))
        {
            var value = form.Value(p.Name);
            if (!value.Included || value.IsExpression) continue;
            items.Add(p.Name, new(p.TypeName, value.Text, value.Boolean));
        }
        if (items.Count == 0) throw new InvalidOperationException("Select at least one non-sensitive field.");
        await CommitAsync(name, new(form.SelectedSet.Name, items));
    }

    public Task RemoveAsync(string name) => CommitAsync(name, null);

    private async Task CommitAsync(string name, Preset? preset)
    {
        var snapshot = new Dictionary<string, Preset>(presets, StringComparer.OrdinalIgnoreCase);
        if (preset is null) snapshot.Remove(name);
        else snapshot[name] = preset;
        if (storagePath is not null)
        {
            if (JsonSerializer.SerializeToUtf8Bytes(snapshot).Length > 1_048_576)
                throw new InvalidOperationException("Presets exceed 1 MB. Remove a preset or save fewer fields.");
            await PrivateFile.WriteJsonAsync(storagePath, snapshot);
        }
        if (preset is null) presets.Remove(name);
        else presets[name] = preset;
    }

    public CommandForm Load(string name, CommandFormDescription current)
    {
        Validate(current);
        if (!presets.TryGetValue(name, out var preset) || !current.ParameterSets.Any(set => set.Name == preset.Set))
            throw new InvalidOperationException("This preset or parameter set is no longer available.");
        var form = new CommandForm(current);
        form.SelectSet(preset.Set);
        foreach (var p in form.SelectedSet.Parameters)
        {
            // Re-check current metadata in case the file or the stored JSON changed.
            if (p.IsSensitive || !preset.Values.TryGetValue(p.Name, out var item) || p.TypeName != item.Type) continue;
            var value = form.Value(p.Name);
            value.Included = true;
            value.Text = item.Text;
            value.Boolean = item.Boolean;
        }
        return form;
    }

    private void Validate(CommandFormDescription description)
    {
        if (!description.IsSavedScript || description.InvocationName != scriptPath)
            throw new InvalidOperationException("The preset belongs to another script.");
    }
}
