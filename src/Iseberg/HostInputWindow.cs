using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using Avalonia.Layout;
using Avalonia.Media;
using Iseberg.Core;

namespace Iseberg;

public sealed class HostInputWindow : Window
{
    internal Dictionary<string, System.Management.Automation.PSObject>? FieldValues { get; private set; }

    public HostInputWindow(InputRequest request)
    {
        ClassicDialog.Apply(this);
        Title = string.IsNullOrWhiteSpace(request.Caption) ? "PowerShell input" : request.Caption;
        Width = 480;
        MinWidth = 360;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        if (request.Fields.Count != 0)
        {
            ShowFields(request);
            return;
        }
        var body = new StackPanel { Margin = new(16), Spacing = 12 };
        body.Children.Add(new TextBlock { Text = request.Message, TextWrapping = TextWrapping.Wrap });
        var input = new TextBox { Name = "HostInput", IsUndoEnabled = !request.Secret, MinHeight = 30, Height = 30, HorizontalAlignment = HorizontalAlignment.Stretch, PasswordChar = request.Secret ? '*' : '\0' };
        AutomationProperties.SetName(input, request.Message);
        if (request.Secret) Closed += (_, _) => input.Text = "";
        var choices = new List<ToggleButton>();
        if (request.Choices.Count == 0) body.Children.Add(input);
        else
        {
            var list = new StackPanel { Spacing = 6 };
            for (var i = 0; i < request.Choices.Count; i++)
            {
                ToggleButton choice = request.MultipleChoice ? new CheckBox() : new RadioButton { GroupName = "HostChoice" };
                choice.Name = "HostChoice" + i;
                choice.Content = request.Choices[i].Label;
                choice.IsChecked = request.DefaultChoices.Contains(i);
                ToolTip.SetTip(choice, request.Choices[i].Help);
                choices.Add(choice);
                list.Children.Add(choice);
            }
            body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360 });
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var ok = new Button { Name = "HostInputSubmit", Content = UiText.Get("OK"), MinWidth = 76, Height = 30, IsDefault = true };
        var cancel = new Button { Name = "HostInputCancel", Content = UiText.Get("Cancel"), MinWidth = 76, Height = 30, IsCancel = true };
        void Update() => ok.IsEnabled = choices.Count == 0 || request.MultipleChoice || choices.Any(choice => choice.IsChecked == true);
        foreach (var choice in choices) choice.IsCheckedChanged += (_, _) => Update();
        Update();
        ok.Click += (_, _) => Close(choices.Count == 0 ? input.Text ?? "" :
            choices.Any(choice => choice.IsChecked == true)
                ? string.Join(",", choices.Select((choice, i) => (choice, i)).Where(pair => pair.choice.IsChecked == true).Select(pair => pair.i))
                : "-");
        cancel.Click += (_, _) => Close(null);
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        body.Children.Add(buttons);
        Content = body;
        Dialogs.RegisterNames(this);
        Opened += (_, _) =>
        {
            if (choices.Count == 0) input.Focus();
            else (choices.FirstOrDefault(choice => choice.IsChecked == true) ?? choices[0]).Focus();
        };
    }

    private void ShowFields(InputRequest request)
    {
        var form = new StackPanel { Spacing = 16, Margin = new(0, 0, 8, 0) };
        if (!string.IsNullOrWhiteSpace(request.FieldMessage))
            form.Children.Add(new TextBlock { Text = request.FieldMessage, TextWrapping = TextWrapping.Wrap });
        var fields = request.Fields.Select((field, i) => new HostInputField(field, i, () => Dialogs.RegisterNames(this))).ToArray();
        foreach (var field in fields) form.Children.Add(field);
        var submit = new Button { Name = "HostInputSubmit", Content = UiText.Get("OK"), MinWidth = 76, Height = 30, IsDefault = true };
        var cancel = new Button { Name = "HostInputCancel", Content = UiText.Get("Cancel"), MinWidth = 76, Height = 30, IsCancel = true };
        cancel.Click += (_, _) => Close(null);
        submit.Click += (_, _) =>
        {
            var values = new Dictionary<string, System.Management.Automation.PSObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in fields)
            {
                if (field.TryAddValue(values)) continue;
                PromptField.DisposeValues(values.Values);
                return;
            }
            FieldValues = values;
            Close("");
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8,
            Children = { submit, cancel }
        };
        var panel = new Grid { RowDefinitions = new("*,Auto"), Margin = new(16), RowSpacing = 16 };
        panel.Children.Add(new ScrollViewer { Content = form, MaxHeight = 440 });
        Grid.SetRow(buttons, 1);
        panel.Children.Add(buttons);
        Content = panel;
        Dialogs.RegisterNames(this);
        Opened += (_, _) => fields[0].FocusInput();
        Closed += (_, _) => { foreach (var field in fields) field.ClearSecrets(); };
    }
}
