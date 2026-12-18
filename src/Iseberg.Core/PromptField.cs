using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Host;
using System.Security;

namespace Iseberg.Core;

/// <summary>A typed, UI-independent field captured on the PowerShell pipeline thread.</summary>
public sealed class PromptField
{
    private readonly bool ignoreCase;
    private readonly ValidateRangeAttribute? range;
    private readonly ValidateLengthAttribute? length;
    private readonly ValidateCountAttribute? count;
    private readonly object? defaultValue;

    public string Name { get; }
    public string Label { get; }
    public string Help { get; }
    public Type ElementType { get; }
    public bool IsArray { get; }
    public bool IsBoolean => ElementType == typeof(bool) || ElementType == typeof(SwitchParameter);
    public bool IsCredential => ElementType == typeof(PSCredential);
    public bool IsSecret => IsCredential || ElementType == typeof(SecureString);
    public bool Required { get; }
    public IReadOnlyList<string> Choices { get; }
    public string? DefaultText { get; }

    internal PromptField(FieldDescription field, bool plainRead)
    {
        Name = field.Name;
        Label = string.IsNullOrWhiteSpace(field.Label) ? Name : field.Label.Replace("&", "");
        Help = field.HelpMessage ?? "";
        var name = field.ParameterTypeFullName ?? "";
        IsArray = name.EndsWith("[]", StringComparison.Ordinal);
        if (IsArray) name = name[..^2];
        ElementType = ResolveType(name);
        if (!IsSecret && (name.Contains(typeof(PSCredential).FullName!, StringComparison.OrdinalIgnoreCase) ||
                          name.Contains(typeof(SecureString).FullName!, StringComparison.OrdinalIgnoreCase)))
            throw new PSNotSupportedException("This host cannot safely collect the requested nested secret type.");
        Required = field.IsMandatory && !plainRead && !field.Attributes.OfType<AllowEmptyStringAttribute>().Any();
        // ValidateSet can have a script-backed generator. Snapshot it on the pipeline thread.
        var set = field.Attributes.OfType<ValidateSetAttribute>().FirstOrDefault();
        Choices = IsSecret ? [] : set?.ValidValues.ToArray() ?? (ElementType.IsEnum ? Enum.GetNames(ElementType) : []);
        ignoreCase = set?.IgnoreCase ?? true;
        range = field.Attributes.OfType<ValidateRangeAttribute>().FirstOrDefault();
        length = field.Attributes.OfType<ValidateLengthAttribute>().FirstOrDefault();
        count = field.Attributes.OfType<ValidateCountAttribute>().FirstOrDefault();
        if (!IsSecret && field.DefaultValue?.BaseObject is { } initial)
        {
            defaultValue = initial;
            if (!IsArray && (initial is string or decimal or DateTime or Guid or TimeSpan || initial.GetType().IsPrimitive || initial.GetType().IsEnum))
                DefaultText = Convert.ToString(initial, CultureInfo.CurrentCulture);
        }
    }

    private static Type ResolveType(string name)
    {
        if (name == typeof(PSCredential).FullName) return typeof(PSCredential);
        if (name == typeof(SecureString).FullName) return typeof(SecureString);
        if (name == typeof(SwitchParameter).FullName) return typeof(SwitchParameter);
        if (name.StartsWith("System.Nullable`1[[", StringComparison.Ordinal))
            name = name[(name.IndexOf("[[", StringComparison.Ordinal) + 2)..].Split(',')[0];
        // Never load an assembly named by a remote prompt or run a user type converter on the UI thread.
        // Let PowerShell bind custom types from text on the pipeline thread as it ordinarily would.
        if (name.Length == 0 || name.IndexOfAny([',', '[', ']', '\\']) >= 0) return typeof(string);
        var type = typeof(string).Assembly.GetType(name) ??
            AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name)).FirstOrDefault(t => t?.IsEnum == true);
        return type is not null && (type.IsPrimitive || type.IsEnum || type == typeof(DateTime) ||
            type == typeof(decimal) || type == typeof(TimeSpan) || type == typeof(Guid) ||
            type == typeof(DateTimeOffset)) ? type : typeof(string);
    }

    /// <summary>Returns an error that never contains the submitted text. A null error indicates success.</summary>
    public string? TryParse(string text, string? userName, out object? value)
    {
        value = null;
        if (IsCredential)
        {
            if (string.IsNullOrWhiteSpace(userName)) return "Enter a user name.";
            value = new PSCredential(userName, Secret(text));
            return null;
        }
        if (text.Length == 0 && defaultValue is not null && !IsArray)
        {
            if (ElementType.IsInstanceOfType(defaultValue) || ElementType == typeof(string))
            {
                value = defaultValue;
                return null;
            }
            text = DefaultText ?? "";
        }
        if ((text.Length == 0 && Required) ||
            (string.IsNullOrWhiteSpace(text) && !IsSecret && ElementType != typeof(string)))
            return "Enter a value for this field.";
        if (IsSecret)
        {
            value = Secret(text);
            return null;
        }
        if (Choices.Count != 0 && !Choices.Contains(text, ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            return "Select a value from the list.";
        if (length is not null && (text.Length < length.MinLength || text.Length > length.MaxLength))
            return $"Enter between {length.MinLength} and {length.MaxLength} characters.";
        if (IsBoolean)
        {
            // PowerShell treats every nonempty string, including "false", as true.
            var normalized = text.Trim();
            if (normalized.StartsWith('$')) normalized = normalized[1..];
            if (normalized is "0" or "1") normalized = normalized == "1" ? "true" : "false";
            if (!bool.TryParse(normalized, out var flag)) return "Choose True or False.";
            value = ElementType == typeof(bool) ? (object)flag : new SwitchParameter(flag);
        }
        else if (ElementType == typeof(string)) value = text;
        else if (!ElementType.IsEnum && Type.GetTypeCode(ElementType) is >= TypeCode.SByte and <= TypeCode.UInt64)
        {
            // PowerShell's normal conversion can silently round fractional text to an integer.
            try { value = Convert.ChangeType(text, ElementType, CultureInfo.CurrentCulture); }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                return $"Enter a whole number within the {ElementType.Name} range.";
            }
        }
        else if (!LanguagePrimitives.TryConvertTo(text, ElementType, CultureInfo.CurrentCulture, out value))
            return $"Enter a valid {ElementType.Name} value.";
        if (range?.MinRange is { } min && range.MaxRange is { } max && value is IComparable number &&
            LanguagePrimitives.TryConvertTo(min, ElementType, out var lower) &&
            LanguagePrimitives.TryConvertTo(max, ElementType, out var upper) &&
            (number.CompareTo(lower) < 0 || number.CompareTo(upper) > 0))
            return $"Enter a value between {lower} and {upper}.";
        return null;
    }

    public string? TryCombine(IReadOnlyList<object> items, out PSObject? result)
    {
        result = null;
        if (IsArray && count is not null && (items.Count < count.MinLength || items.Count > count.MaxLength))
            return $"Enter between {count.MinLength} and {count.MaxLength} items.";
        if (items.Count == 0 && (Required || !IsArray)) return "Enter at least one value.";
        if (!IsArray) result = PSObject.AsPSObject(items[0]);
        else
        {
            var array = Array.CreateInstance(ElementType, items.Count);
            for (var i = 0; i < items.Count; i++) array.SetValue(items[i], i);
            result = PSObject.AsPSObject(array);
        }
        return null;
    }

    private static SecureString Secret(string text)
    {
        var result = new SecureString();
        foreach (var c in text) result.AppendChar(c);
        result.MakeReadOnly();
        return result;
    }

    /// <summary>Release partially submitted secret answers when a form fails validation or is stopped.</summary>
    public static void DisposeValues(IEnumerable<object> values)
    {
        foreach (var item in values)
            switch (item is PSObject wrapped ? wrapped.BaseObject : item)
            {
                case SecureString secret: secret.Dispose(); break;
                case PSCredential credential: credential.Password.Dispose(); break;
                case SecureString[] secrets: DisposeValues(secrets); break;
                case PSCredential[] credentials: DisposeValues(credentials); break;
            }
    }

    internal static Dictionary<string, PSObject> Read(string caption, string message,
        IEnumerable<FieldDescription> descriptions, Func<InputRequest, string> read,
        Func<CredentialRequest, PSCredential> credential)
    {
        var fields = descriptions.Select(field => new PromptField(field,
            string.IsNullOrEmpty(caption) && string.IsNullOrEmpty(message) && string.IsNullOrEmpty(field.Label) &&
            field.Attributes.Count == 0)).ToArray();
        var result = new Dictionary<string, PSObject>(StringComparer.OrdinalIgnoreCase);
        if (fields.Length == 0) return result;
        if (fields.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length)
            throw new PSArgumentException("The prompt contains duplicate field names.");
        var items = new List<object>();
        try
        {
            foreach (var field in fields)
            {
                var title = $"{message}\n{field.Label}: {field.Help}".Trim();
                if (field.IsCredential && !field.IsArray && (fields.Length == 1 || result.Count > 0))
                {
                    result.Add(field.Name, PSObject.AsPSObject(credential(new(caption, title, ""))));
                    continue;
                }
                string? error = null;
                while (true)
                {
                    var index = field.IsArray ? $" [{items.Count}] (blank to finish)" : "";
                    var request = new InputRequest(caption, $"{title}{index}" + (error is null ? "" : "\n" + error), field.IsSecret)
                    {
                        Fields = result.Count == 0 && items.Count == 0 ? fields : [field],
                        FieldMessage = message
                    };
                    var text = read(request);
                    // A form-capable host submits every field in a single response. Older consumers
                    // continue to use the original string response and get per-item validation.
                    if (request.FieldValues is { } submitted) return submitted;
                    if (field.IsArray && text.Length == 0)
                    {
                        if (field.TryCombine(items, out var array) is { } countError) { error = countError; continue; }
                        result.Add(field.Name, array!);
                        break;
                    }
                    if (field.IsCredential)
                        items.Add(credential(new(caption, title, text)));
                    else
                    {
                        error = field.TryParse(text, null, out var value);
                        if (error is not null) continue;
                        items.Add(value!);
                    }
                    if (field.IsArray) continue;
                    result.Add(field.Name, PSObject.AsPSObject(items[0]));
                    break;
                }
                items.Clear();
            }
            return result;
        }
        catch
        {
            DisposeValues(items);
            DisposeValues(result.Values);
            throw;
        }
    }
}
