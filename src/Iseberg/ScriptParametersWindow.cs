using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Iseberg.Core;

namespace Iseberg;

public sealed class ScriptParametersWindow : Window
{
    private readonly CommandFormView view = new() { Name = "ScriptParameterForm" };
    private readonly ComboBox picker = new() { Name = "ScriptPresetPicker", PlaceholderText = "Choose a preset",
        HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 135 };
    private readonly Button delete = new() { Name = "DeleteScriptPreset", Content = "Delete", IsEnabled = false };
    private readonly TextBlock notice = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly CommandFormDescription description;
    private readonly ScriptParameterPresets presets;

    public ScriptParametersWindow(CommandFormDescription description, string target, ScriptParameterPresets presets,
        string? presetWarning = null)
    {
        this.description = description;
        this.presets = presets;
        Title = "Run with Parameters";
        ClassicDialog.Apply(this);
        Width = 670; Height = 690; MinWidth = 500; MinHeight = 440;
        var grid = new Grid { RowDefinitions = new("Auto,Auto,*,Auto,Auto"), Margin = new(16), RowSpacing = 10 };
        var header = new StackPanel { Spacing = 3 };
        header.Children.Add(new TextBlock { Text = target, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        header.Children.Add(new TextBlock { Text = description.InvocationName, TextWrapping = TextWrapping.Wrap });
        header.Children.Add(new TextBlock { Text = "Leave optional fields unchecked to use script defaults. Protected values are requested at run time.",
            TextWrapping = TextWrapping.Wrap });
        grid.Children.Add(header);

        var toolbar = new Grid { ColumnDefinitions = new("*,Auto,Auto,Auto"), ColumnSpacing = 6 };
        AutomationProperties.SetName(picker, "Saved parameter preset");
        var save = new Button { Name = "SaveScriptPreset", Content = "Save preset..." };
        var reset = new Button { Name = "ResetScriptParameters", Content = "Reset" };
        foreach (var control in new Control[] { picker, save, delete, reset })
        {
            Grid.SetColumn(control, toolbar.Children.Count);
            toolbar.Children.Add(control);
        }
        Grid.SetRow(toolbar, 1); grid.Children.Add(toolbar);
        Grid.SetRow(view, 2); grid.Children.Add(view);
        Grid.SetRow(notice, 3); grid.Children.Add(notice);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var run = new Button { Name = "RunScriptParameters", Content = "Run script", MinWidth = 96 };
        var cancel = new Button { Content = UiText.Get("Cancel"), IsCancel = true, MinWidth = 76 };
        buttons.Children.Add(run); buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 4); grid.Children.Add(buttons);
        Content = grid;
        Dialogs.RegisterNames(this);
        view.CommandChanged += () => run.IsEnabled = view.Result?.IsValid == true;
        run.Click += (_, _) => { if (view.Result is { IsValid: true }) Close(view.GetCommand()); };
        cancel.Click += (_, _) => Close(null);
        picker.ItemsSource = presets.Names.ToArray();
        picker.SelectionChanged += (_, _) =>
        {
            delete.IsEnabled = picker.SelectedItem is string;
            if (picker.SelectedItem is not string name) return;
            try { view.ShowCommand(presets.Load(name, description)); notice.IsVisible = false; }
            catch (InvalidOperationException ex) { ShowNotice(ex.Message); }
        };
        reset.Click += (_, _) => { picker.SelectedIndex = -1; view.ShowCommand(new(description)); };
        save.Click += async (_, _) => await ChangePresetsAsync(savePreset: true);
        delete.Click += async (_, _) => await ChangePresetsAsync(savePreset: false);
        if (presetWarning is not null)
        {
            toolbar.IsVisible = false;
            ShowNotice(presetWarning);
        }
        view.ShowCommand(new(description));
    }

    private void ShowNotice(string text)
    {
        notice.Text = text;
        notice.IsVisible = true;
    }

    private async Task ChangePresetsAsync(bool savePreset)
    {
        try
        {
            if (savePreset)
            {
                var form = view.Form!;
                var response = await ChooseFieldsAsync(form, picker.SelectedItem as string);
                if (response is null) return;
                var (name, fields) = response.Value;
                if (presets.Names.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                    await Dialogs.ChooseAsync(this, "Replace preset", $"Replace the saved preset '{name}'?",
                        "Replace", UiText.Get("Cancel")) != "Replace") return;
                await presets.SaveAsync(name, form, fields);
                ShowNotice($"Saved '{name}'. The current form is unchanged.");
            }
            else if (picker.SelectedItem is string name)
            {
                if (await Dialogs.ChooseAsync(this, "Delete preset", $"Delete the saved preset '{name}'?",
                        "Delete", UiText.Get("Cancel")) != "Delete") return;
                await presets.RemoveAsync(name);
                ShowNotice($"Deleted '{name}'. The current form is unchanged.");
            }
            picker.ItemsSource = presets.Names.ToArray();
            picker.SelectedIndex = -1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (IsVisible) ShowNotice(error.Message);
        }
    }

    private async Task<(string Name, HashSet<string> Fields)?> ChooseFieldsAsync(CommandForm form, string? selected)
    {
        var available = form.SelectedSet.Parameters.Where(p => !p.IsSensitive && form.Value(p.Name).Included).ToArray();
        if (available.Length == 0)
        {
            ShowNotice("Include a non-sensitive parameter before saving a preset.");
            return null;
        }
        var dialog = new Window { Title = "Save parameter preset", Width = 440, MinWidth = 340, SizeToContent = SizeToContent.Height };
        ClassicDialog.Apply(dialog);
        var panel = new StackPanel { Spacing = 9, Margin = new Thickness(16) };
        var name = new TextBox { Name = "PresetName", PlaceholderText = "Preset name", Text = selected ?? "", MaxLength = 80 };
        AutomationProperties.SetName(name, "Preset name");
        panel.Children.Add(name);
        panel.Children.Add(new TextBlock
        {
            Text = "Select non-sensitive values only. Presets are stored locally in plain text. Protected parameters are excluded.",
            TextWrapping = TextWrapping.Wrap
        });
        var choices = new StackPanel { Spacing = 2 };
        panel.Children.Add(new ScrollViewer { Content = choices, MaxHeight = 250 });
        var save = new Button { Content = "Save", IsEnabled = false };
        var cancel = new Button { Content = UiText.Get("Cancel"), IsCancel = true };
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Update() => save.IsEnabled = fields.Count > 0 && !string.IsNullOrWhiteSpace(name.Text);
        name.TextChanged += (_, _) => Update();
        foreach (var parameter in available)
        {
            var choice = new CheckBox { Content = parameter.Name };
            choice.IsCheckedChanged += (_, _) =>
            {
                if (choice.IsChecked == true) fields.Add(parameter.Name);
                else fields.Remove(parameter.Name);
                Update();
            };
            choices.Children.Add(choice);
        }
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { save, cancel } });
        save.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = panel;
        dialog.Opened += (_, _) => name.Focus();
        return await dialog.ShowDialog<bool>(this) ? (name.Text!.Trim(), fields) : null;
    }
}
