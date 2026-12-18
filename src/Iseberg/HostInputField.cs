using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Iseberg.Core;
using System.Management.Automation;

namespace Iseberg;

/// <summary>One prompt field. Array items each have their own typed input and retain insertion order.</summary>
internal sealed class HostInputField : StackPanel
{
    private readonly PromptField field;
    private readonly int index;
    private readonly Action register;
    private readonly StackPanel rows = new() { Spacing = 6 };
    private readonly TextBlock validation;
    private readonly List<Entry> entries = [];
    private int next;

    private sealed record Entry(Control View, Control FocusTarget, Func<string> Text, TextBox? Secret = null, TextBox? User = null);

    public HostInputField(PromptField field, int index, Action register)
    {
        this.field = field;
        this.index = index;
        this.register = register;
        Spacing = 6;
        var title = field.Label + (field.Required ? " *" : "");
        Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(field.Help))
            Children.Add(new TextBlock { Text = field.Help, TextWrapping = TextWrapping.Wrap });
        Children.Add(rows);
        validation = new TextBlock
        {
            Name = "HostValidation" + index, TextWrapping = TextWrapping.Wrap,
            Foreground = DesktopTheme.Brush("ErrorInkBrush"), IsVisible = false
        };
        AddRow();
        if (field.IsArray)
        {
            var add = new Button { Name = "HostAdd" + index, Content = "Add value", MinHeight = 28 };
            AutomationProperties.SetName(add, "Add another value for " + field.Label);
            add.Click += (_, _) =>
            {
                AddRow();
                register();
                entries[^1].FocusTarget.Focus();
            };
            Children.Add(add);
        }
        Children.Add(validation);
    }

    private void AddRow()
    {
        int item = next++;
        string suffix = index + (item == 0 ? "" : "_" + item);
        string label = field.Label + (field.IsArray ? $" ({item + 1})" : "");
        Entry entry;
        if (field.IsBoolean)
        {
            RadioButton Option(string name, int n)
            {
                var option = new RadioButton
                {
                    Name = "HostChoice" + (index == 0 && item == 0 ? "" : suffix + "_") + n,
                    GroupName = "Field" + suffix, Content = name,
                    IsChecked = string.Equals(field.DefaultText, name, StringComparison.OrdinalIgnoreCase)
                };
                AutomationProperties.SetName(option, label + " " + name);
                return option;
            }
            var yes = Option("True", 0);
            var no = Option("False", 1);
            var choices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18, Children = { yes, no } };
            entry = new(choices, no.IsChecked == true ? no : yes,
                () => yes.IsChecked == true ? "True" : no.IsChecked == true ? "False" : "");
        }
        else if (field.Choices.Count > 0)
        {
            var choice = new ComboBox
            {
                Name = "HostValue" + suffix, ItemsSource = field.Choices, MinHeight = 30,
                SelectedItem = field.Choices.FirstOrDefault(s => string.Equals(s, field.DefaultText, StringComparison.OrdinalIgnoreCase)),
                HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Select a value"
            };
            AutomationProperties.SetName(choice, label);
            entry = new(choice, choice, () => choice.SelectedItem as string ?? "");
        }
        else
        {
            var input = new TextBox
            {
                Name = "HostInput" + (index == 0 && item == 0 ? "" : suffix),
                IsUndoEnabled = !field.IsSecret, MinHeight = 30, Height = 30,
                HorizontalAlignment = HorizontalAlignment.Stretch, PasswordChar = field.IsSecret ? '*' : '\0',
                PlaceholderText = field.IsCredential ? "Password" : field.DefaultText is { } d ? $"Default: {d}" :
                    field.ElementType == typeof(string) || field.IsSecret ? "" : field.ElementType.Name
            };
            AutomationProperties.SetName(input, label + (field.IsCredential ? " password" : ""));
            if (field.IsCredential)
            {
                var user = new TextBox { Name = "HostUser" + suffix, PlaceholderText = "User name", MinHeight = 30 };
                AutomationProperties.SetName(user, label + " user name");
                var pair = new StackPanel { Spacing = 4, Children = { user, input } };
                entry = new(pair, user, () => input.Text ?? "", input, user);
            }
            else entry = new(input, input, () => input.Text ?? "", field.IsSecret ? input : null);
        }

        entries.Add(entry);
        if (!field.IsArray) rows.Children.Add(entry.View);
        else
        {
            var line = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
            var remove = new Button { Name = "HostRemove" + suffix, Content = "Remove", MinHeight = 28 };
            AutomationProperties.SetName(remove, "Remove " + label);
            remove.Click += (_, _) =>
            {
                if (entry.Secret is { } password) password.Text = "";
                rows.Children.Remove(line);
                entries.Remove(entry);
                if (field.Required && entries.Count == 0) AddRow();
                register();
                FocusInput();
            };
            line.Children.Add(entry.View);
            Grid.SetColumn(remove, 1);
            line.Children.Add(remove);
            rows.Children.Add(line);
        }
    }

    public void FocusInput() => entries.FirstOrDefault()?.FocusTarget.Focus();

    public void ClearSecrets()
    {
        foreach (var entry in entries)
            if (entry.Secret is { } input) input.Text = "";
    }

    public bool TryAddValue(Dictionary<string, PSObject> values)
    {
        validation.IsVisible = false;
        var items = new List<object>();
        foreach (var entry in entries)
        {
            var error = field.TryParse(entry.Text(), entry.User?.Text, out var item);
            if (error is not null) return Invalid(error, entry);
            items.Add(item!);
        }
        if (field.TryCombine(items, out var result) is { } problem)
            return Invalid(problem, entries.LastOrDefault());
        values.Add(field.Name, result!);
        return true;

        bool Invalid(string message, Entry? entry)
        {
            PromptField.DisposeValues(items);
            validation.Text = message;
            validation.IsVisible = true;
            entry?.FocusTarget.Focus();
            return false;
        }
    }
}
