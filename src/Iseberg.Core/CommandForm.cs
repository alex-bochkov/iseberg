using System.Management.Automation;
using System.Management.Automation.Language;

namespace Iseberg.Core;

public enum CommandParameterKind { Text, Switch, Boolean, Choice }

public sealed record CommandParameterDescription(
    string Name, string TypeName, CommandParameterKind Kind, bool IsMandatory, int? Position,
    bool IsArray, bool IsCommon, bool AllowsEmptyString, bool AcceptsPipelineInput,
    string HelpMessage, IReadOnlyList<string> Aliases, IReadOnlyList<string> Choices, bool ChoicesIgnoreCase = true)
{
    // Derived locally, including for remote descriptors received over JSON.
    public bool RequestsCredential => TypeName.Contains("PSCredential", StringComparison.OrdinalIgnoreCase);
    public bool RequestsSecureString => TypeName.Contains("SecureString", StringComparison.OrdinalIgnoreCase);
    public bool IsSensitive => RequestsCredential || RequestsSecureString ||
        Kind is not (CommandParameterKind.Boolean or CommandParameterKind.Switch) &&
        (HasSensitiveName(Name) || Aliases.Any(HasSensitiveName));

    public string? DefaultHint { get; init; }
    internal (decimal Min, decimal Max)? Range { get; init; }

    internal static bool HasSensitiveName(string name)
    {
        var key = name.Replace("_", "").Replace("-", "").Replace(" ", "");
        return key.Equals("Pwd", StringComparison.OrdinalIgnoreCase) ||
            SensitiveNames.Any(part => key.Contains(part, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] SensitiveNames =
        ["Password", "Passphrase", "Passwd", "Secret", "Token", "Credential", "Authorization",
         "ApiKey", "AccessKey", "PrivateKey", "ConnectionString", "Cookie"];
}

public sealed record CommandParameterSetDescription(
    string Name, bool IsDefault, IReadOnlyList<CommandParameterDescription> Parameters)
{
    public override string ToString() => Name;
}

public sealed record CommandFormDescription(
    string Name, string InvocationName, IReadOnlyList<CommandParameterSetDescription> ParameterSets)
{
    public bool IsSavedScript { get; internal init; }
}

public sealed class CommandParameterValue
{
    public CommandParameterValue() { }
    internal CommandParameterValue(bool sensitive) => this.sensitive = sensitive;
    private readonly bool sensitive;
    private string text = "";
    public bool Included { get; set; }
    // Even programmatic callers cannot leave a literal in the per-session form cache.
    public string Text { get => text; set => text = sensitive ? "" : value; }
    public int PromptCount { get; set; } = 1;
    public bool IsExpression { get; set; }
    public bool Boolean { get; set; } = true;
}

public sealed record CommandFormResult(string Script, IReadOnlyList<string> MissingParameters,
    IReadOnlyList<string> InvalidExpressions, IReadOnlyList<string> InvalidChoices)
{
    public bool IsValid => MissingParameters.Count == 0 && InvalidExpressions.Count == 0 && InvalidChoices.Count == 0;
}

public sealed class CommandForm
{
    private readonly Dictionary<string, CommandParameterValue> values = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> sensitive;
    public CommandFormDescription Description { get; }
    public CommandParameterSetDescription SelectedSet { get; private set; }

    public CommandForm(CommandFormDescription description)
    {
        if (description.ParameterSets.Count == 0)
            throw new ArgumentException("A command form must have at least one parameter set.", nameof(description));
        Description = description;
        sensitive = description.ParameterSets.SelectMany(s => s.Parameters).Where(p => p.IsSensitive)
            .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        SelectedSet = description.ParameterSets.FirstOrDefault(set => set.IsDefault) ?? description.ParameterSets[0];
    }

    public void SelectSet(string name) =>
        SelectedSet = Description.ParameterSets.First(set => set.Name == name);

    public CommandParameterValue Value(string name)
    {
        if (!values.TryGetValue(name, out var value)) values.Add(name, value = new(sensitive.Contains(name)));
        return value;
    }

    public CommandFormResult Build()
    {
        var parts = new List<string>
        {
            (Description.IsSavedScript ? ". " : "& ") + Quote(Description.InvocationName)
        };
        var missing = new List<string>();
        var invalid = new List<string>();
        var invalidChoices = new List<string>();
        foreach (var parameter in SelectedSet.Parameters)
        {
            var value = Value(parameter.Name);
            if (sensitive.Contains(parameter.Name))
            {
                if (parameter.IsMandatory && !value.Included) missing.Add(parameter.Name);
                if (value.Included)
                {
                    var count = parameter.IsArray ? value.PromptCount : 1;
                    if (count is < 1 or > 64) { invalidChoices.Add(parameter.Name); continue; }
                    var prompts = Enumerable.Range(1, count).Select(i => Prompt(parameter, i));
                    var argumentText = parameter.IsArray ? "@(" + string.Join(", ", prompts) + ")" : prompts.Single();
                    parts.Add("-" + parameter.Name + " " + argumentText);
                }
                continue;
            }
            if (parameter.IsMandatory && (!value.Included ||
                (parameter.IsArray || parameter.Kind is not (CommandParameterKind.Switch or CommandParameterKind.Boolean)) &&
                value.Text.Length == 0 && !parameter.AllowsEmptyString))
                missing.Add(parameter.Name);
            if (!value.Included) continue;
            if (Description.IsSavedScript && (value.IsExpression || !ScriptParameterForm.IsValidLiteral(parameter, value)))
            {
                invalidChoices.Add(parameter.Name);
                continue;
            }
            if (!value.IsExpression && parameter.Choices.Count > 0)
            {
                var entries = parameter.IsArray ? value.Text.Replace("\r\n", "\n").Split('\n') : [value.Text];
                var comparer = parameter.ChoicesIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                if (entries.Any(entry => !parameter.Choices.Contains(entry, comparer))) invalidChoices.Add(parameter.Name);
            }
            if (parameter.Kind == CommandParameterKind.Switch)
            {
                parts.Add("-" + parameter.Name + (value.Boolean ? "" : ":$false"));
                continue;
            }
            string argument;
            if (parameter.Kind == CommandParameterKind.Boolean && !parameter.IsArray)
                argument = value.Boolean ? "$true" : "$false";
            else if (value.IsExpression)
            {
                argument = "(" + value.Text + "\n)";
                Parser.ParseInput(argument, out _, out var errors);
                if (string.IsNullOrWhiteSpace(value.Text) || errors.Length > 0) invalid.Add(parameter.Name);
            }
            else if (parameter.IsArray)
                argument = "@(" + string.Join(", ", value.Text.Replace("\r\n", "\n").Split('\n').Select(entry =>
                    parameter.Kind == CommandParameterKind.Boolean && bool.TryParse(entry, out var boolean)
                        ? boolean ? "$true" : "$false" : Quote(entry))) + ")";
            else
                argument = Quote(value.Text);
            parts.Add("-" + parameter.Name + " " + argument);
        }
        return new(string.Join(" ", parts), missing, invalid, invalidChoices);
    }

    private static string Quote(string text) => "'" + CodeGeneration.EscapeSingleQuotedStringContent(text) + "'";

    private static string Prompt(CommandParameterDescription parameter, int index)
    {
        var label = Quote(parameter.Name + (parameter.IsArray ? $" [{index}]" : ""));
        return parameter.RequestsCredential
            ? $"($Host.UI.PromptForCredential('PowerShell credential', {label}, '', ''))"
            : $"(Microsoft.PowerShell.Utility\\Read-Host -Prompt {label} {(parameter.RequestsSecureString ? "-AsSecureString" : "-MaskInput")} -ErrorAction Stop)";
    }

    internal static CommandFormDescription Describe(CommandInfo command)
    {
        var resolved = command;
        while (resolved is AliasInfo alias)
            resolved = alias.ResolvedCommand ?? throw new InvalidOperationException($"Cannot resolve alias '{command.Name}'.");
        var sets = resolved.ParameterSets.Select(set => new CommandParameterSetDescription(set.Name, set.IsDefault,
            set.Parameters.OrderByDescending(p => p.IsMandatory).ThenBy(p => p.Position < 0 ? int.MaxValue : p.Position)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(DescribeParameter).ToArray())).ToArray();
        return new(command.Name, string.IsNullOrEmpty(command.ModuleName) ? command.Name : command.ModuleName + "\\" + command.Name,
            sets.Length == 0 ? [new("__AllParameterSets", true, [])] : sets);
    }

    private static CommandParameterDescription DescribeParameter(CommandParameterInfo parameter)
    {
        var type = parameter.ParameterType;
        var element = type.IsArray ? type.GetElementType()! : type;
        element = Nullable.GetUnderlyingType(element) ?? element;
        var validation = parameter.Attributes.OfType<ValidateSetAttribute>().FirstOrDefault();
        var choices = validation?.ValidValues.ToArray()
            ?? (element.IsEnum ? Enum.GetNames(element) : type.IsArray && element == typeof(bool) ? ["True", "False"] : []);
        var kind = !type.IsArray && element == typeof(SwitchParameter) ? CommandParameterKind.Switch
            : element == typeof(bool) ? CommandParameterKind.Boolean
            : choices.Length > 0 ? CommandParameterKind.Choice : CommandParameterKind.Text;
        return new(parameter.Name, type.Name, kind, parameter.IsMandatory,
            parameter.Position < 0 ? null : parameter.Position, type.IsArray, CommonParameters.Contains(parameter.Name),
            parameter.Attributes.OfType<AllowEmptyStringAttribute>().Any(),
            parameter.ValueFromPipeline || parameter.ValueFromPipelineByPropertyName,
            parameter.Attributes.OfType<ParameterAttribute>().FirstOrDefault(a => !string.IsNullOrEmpty(a.HelpMessage))?.HelpMessage ?? "",
            parameter.Aliases.ToArray(), choices, validation?.IgnoreCase ?? true);
    }

    private static readonly HashSet<string> CommonParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "Verbose", "Debug", "ErrorAction", "WarningAction", "InformationAction", "ProgressAction",
        "ErrorVariable", "WarningVariable", "InformationVariable", "OutVariable", "OutBuffer", "PipelineVariable",
        "WhatIf", "Confirm"
    };
}
