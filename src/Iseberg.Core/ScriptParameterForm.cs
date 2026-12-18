using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Language;

namespace Iseberg.Core;

/// <summary>Reads static script parameters without importing modules, invoking defaults or running validators.</summary>
public static class ScriptParameterForm
{
    private const string AllSets = "__AllParameterSets";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static CommandFormDescription Describe(string path, string script)
    {
        if (!Path.IsPathFullyQualified(path) || !Names.Equals(Path.GetExtension(path), ".ps1"))
            throw new InvalidOperationException("Choose a saved .ps1 script.");
        var ast = Parser.ParseInput(script, out _, out var errors);
        if (errors.Length > 0)
            throw new InvalidOperationException($"Fix the syntax error on line {errors[0].Extent.StartLineNumber} before running.");
        if (ast.DynamicParamBlock is not null)
            throw new NotSupportedException("This script uses dynamic parameters. Run it with F5 to let PowerShell request them.");
        if (ast.ParamBlock is not { Parameters.Count: > 0 } block)
            throw new InvalidOperationException("This script has no parameters. Use F5 to run it.");

        var binding = block.Attributes.FirstOrDefault(a => IsAttribute(a, "CmdletBinding"));
        var defaultSet = NamedString(binding, "DefaultParameterSetName");
        var sets = block.Parameters.SelectMany(Declarations).Select(a => NamedString(a, "ParameterSetName"))
            .OfType<string>().Where(s => !Names.Equals(s, AllSets)).Distinct(Names).ToList();
        if (sets.Count == 0) sets.Add(AllSets);
        var descriptions = new List<CommandParameterSetDescription>();
        foreach (var set in sets)
        {
            var parameters = new List<CommandParameterDescription>();
            foreach (var parameter in block.Parameters)
            {
                var declarations = Declarations(parameter).ToArray();
                var active = declarations.FirstOrDefault(a => Names.Equals(NamedString(a, "ParameterSetName"), set))
                    ?? declarations.FirstOrDefault(a => Names.Equals(NamedString(a, "ParameterSetName") ?? AllSets, AllSets));
                if (declarations.Length > 0 && active is null) continue;
                parameters.Add(DescribeParameter(parameter, active, ast));
            }
            descriptions.Add(new(set, Names.Equals(set, defaultSet), parameters.OrderByDescending(p => p.IsMandatory).ToList()));
        }
        return new(Path.GetFileName(path), path, descriptions) { IsSavedScript = true };
    }

    private static CommandParameterDescription DescribeParameter(ParameterAst source, AttributeAst? active, ScriptBlockAst script)
    {
        var name = source.Name.VariablePath.UserPath;
        // Parameter names become PowerShell syntax. Reject unusual braced names instead of interpolating them.
        if (name.Length == 0 || !char.IsLetterOrDigit(name[0]) && name[0] != '_' ||
            name.Any(c => !char.IsLetterOrDigit(c) && c is not ('_' or '-')))
            throw new NotSupportedException("This parameter name requires manual invocation. Run the script with F5.");
        var typeName = source.Attributes.OfType<TypeConstraintAst>().FirstOrDefault()?.TypeName.FullName ?? "object";
        var array = typeName.EndsWith("[]", StringComparison.Ordinal);
        var element = array ? typeName[..^2] : typeName;
        var attributes = source.Attributes.OfType<AttributeAst>().ToArray();
        var validation = attributes.FirstOrDefault(a => IsAttribute(a, "ValidateSet"));
        var choices = validation?.PositionalArguments.OfType<StringConstantExpressionAst>().Select(s => s.Value).ToArray()
            ?? EnumChoices(script, element);
        var kind = element.ToLowerInvariant() switch
        {
            "bool" or "boolean" or "system.boolean" => CommandParameterKind.Boolean,
            "switch" or "switchparameter" or "system.management.automation.switchparameter" when !array => CommandParameterKind.Switch,
            _ when choices.Length > 0 => CommandParameterKind.Choice,
            _ => CommandParameterKind.Text
        };
        if (kind == CommandParameterKind.Boolean && array) choices = ["True", "False"];
        var aliases = attributes.Where(a => IsAttribute(a, "Alias")).SelectMany(a => a.PositionalArguments)
            .OfType<StringConstantExpressionAst>().Select(s => s.Value).ToArray();
        var range = attributes.FirstOrDefault(a => IsAttribute(a, "ValidateRange"));
        var limits = range?.PositionalArguments;
        (decimal Min, decimal Max)? bounds = null;
        if (limits is { Count: 2 } && Number(limits[0].Extent.Text, out var min) && Number(limits[1].Extent.Text, out var max))
            bounds = (min, max);
        var help = NamedString(active, "HelpMessage") ?? "";
        if (bounds is { } b) help = $"{help} Allowed range {b.Min} to {b.Max}.".Trim();
        var description = new CommandParameterDescription(name, typeName, kind, Flag(active, "Mandatory"), null,
            array, false, attributes.Any(a => IsAttribute(a, "AllowEmptyString")),
            Flag(active, "ValueFromPipeline") || Flag(active, "ValueFromPipelineByPropertyName"),
            help, aliases, choices, Flag(validation, "IgnoreCase", true)) { Range = bounds };
        if (description.IsSensitive || source.DefaultValue is null) return description;
        var hint = source.DefaultValue switch
        {
            ConstantExpressionAst literal when literal.Extent.Text.Length <= 80 => literal.Extent.Text,
            VariableExpressionAst variable when variable.VariablePath.UserPath.ToLowerInvariant() is "true" or "false" or "null"
                => variable.Extent.Text,
            _ => "evaluated by PowerShell at run time"
        };
        return description with { DefaultHint = hint };
    }

    private static string[] EnumChoices(ScriptBlockAst script, string typeName)
    {
        var local = script.EndBlock?.Statements.OfType<TypeDefinitionAst>().FirstOrDefault(t => t.IsEnum && Names.Equals(t.Name, typeName));
        if (local is not null) return local.Members.Select(m => m.Name).ToArray();
        // Never resolve arbitrary script-provided type names or instantiate attributes.
        if (typeName.Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or '_'))) return [];
        var type = typeof(object).Assembly.GetType(typeName.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            ? typeName : "System." + typeName, throwOnError: false, ignoreCase: true);
        return type is { IsEnum: true, IsPublic: true } ? Enum.GetNames(type) : [];
    }

    private static IEnumerable<AttributeAst> Declarations(ParameterAst p) =>
        p.Attributes.OfType<AttributeAst>().Where(a => IsAttribute(a, "Parameter"));

    private static bool IsAttribute(AttributeAst attr, string name)
    {
        var actual = attr.TypeName.Name.Split('.').Last();
        return Names.Equals(actual, name) || Names.Equals(actual, name + "Attribute");
    }

    private static NamedAttributeArgumentAst? Argument(AttributeAst? attr, string name) =>
        attr?.NamedArguments.FirstOrDefault(a => Names.Equals(a.ArgumentName, name));

    private static string? NamedString(AttributeAst? attr, string name) =>
        (Argument(attr, name)?.Argument as StringConstantExpressionAst)?.Value;

    private static bool Flag(AttributeAst? attr, string name, bool fallback = false)
    {
        var argument = Argument(attr, name);
        if (argument is null) return fallback;
        return argument.ExpressionOmitted || Names.Equals(argument.Argument.Extent.Text, "$true") ||
               argument.Argument.Extent.Text == "1";
    }

    private static bool Number(string value, out decimal result) =>
        decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);

    internal static bool IsValidLiteral(CommandParameterDescription parameter, CommandParameterValue value)
    {
        if (parameter.Kind == CommandParameterKind.Switch ||
            parameter.Kind == CommandParameterKind.Boolean && !parameter.IsArray) return true;
        var type = parameter.TypeName.TrimEnd('[', ']').ToLowerInvariant() switch
        {
            "int" or "int32" or "system.int32" => typeof(int),
            "long" or "int64" or "system.int64" => typeof(long),
            "short" or "int16" or "system.int16" => typeof(short),
            "uint" or "uint32" or "system.uint32" => typeof(uint),
            "byte" or "system.byte" => typeof(byte),
            "float" or "single" or "system.single" => typeof(float),
            "double" or "system.double" => typeof(double),
            "decimal" or "system.decimal" => typeof(decimal),
            "datetime" or "system.datetime" => typeof(DateTime),
            "guid" or "system.guid" => typeof(Guid),
            _ => null
        };
        foreach (var entry in parameter.IsArray ? value.Text.Replace("\r\n", "\n").Split('\n') : [value.Text])
        {
            if (type is not null && (string.IsNullOrWhiteSpace(entry) ||
                !LanguagePrimitives.TryConvertTo(entry, type, CultureInfo.InvariantCulture, out _))) return false;
            if (parameter.Range is { } limits && (!Number(entry, out var number) || number < limits.Min || number > limits.Max))
                return false;
        }
        return true;
    }
}
