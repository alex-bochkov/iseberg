using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Iseberg.Core;
using System.Management.Automation;
using System.Security;

namespace Iseberg;

public sealed class HostCredentialWindow : Window
{
    public HostCredentialWindow(CredentialRequest request)
    {
        ClassicDialog.Apply(this);
        Title = string.IsNullOrWhiteSpace(request.Caption) ? "PowerShell credential request" : request.Caption;
        Width = 480;
        MinWidth = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;

        var body = new StackPanel { Margin = new(16), Spacing = 10 };
        if (!string.IsNullOrWhiteSpace(request.Message))
            body.Children.Add(new TextBlock { Text = request.Message, TextWrapping = TextWrapping.Wrap });

        var user = new TextBox
        {
            Name = "CredentialUserName", Text = request.UserName, IsReadOnly = request.ReadOnlyUserName,
            MinHeight = 30, Height = 30, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var password = new TextBox
        {
            Name = "CredentialPassword", PasswordChar = '*',
            MinHeight = 30, Height = 30, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(user, "User name");
        AutomationProperties.SetName(password, "Password");
        body.Children.Add(new TextBlock { Text = "User name:" });
        body.Children.Add(user);
        body.Children.Add(new TextBlock { Text = "Password:" });
        body.Children.Add(password);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var ok = new Button { Name = "CredentialSubmit", Content = UiText.Get("OK"), MinWidth = 76, Height = 30, IsDefault = true };
        var cancel = new Button { Name = "CredentialCancel", Content = UiText.Get("Cancel"), MinWidth = 76, Height = 30, IsCancel = true };
        void Update() => ok.IsEnabled = !string.IsNullOrWhiteSpace(user.Text);
        user.TextChanged += (_, _) => Update();
        Update();
        ok.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(user.Text)) return;
            var secure = new SecureString();
            foreach (var character in password.Text ?? "") secure.AppendChar(character);
            secure.MakeReadOnly();
            var credential = new PSCredential(user.Text, secure);
            password.Text = "";
            Close(credential);
        };
        cancel.Click += (_, _) => Close(null);
        Closed += (_, _) => password.Text = "";
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        body.Children.Add(buttons);
        Content = body;
        Dialogs.RegisterNames(this);
        Opened += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(user.Text)) user.Focus();
            else password.Focus();
        };
    }
}
