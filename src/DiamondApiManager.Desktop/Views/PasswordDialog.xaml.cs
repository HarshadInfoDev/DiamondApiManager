using System.Windows;

namespace DiamondApiManager.Desktop.Views;

public partial class PasswordDialog
{
    private readonly bool _confirm;
    private readonly bool _allowEmpty;

    public string Password { get; private set; } = string.Empty;

    public PasswordDialog(string title, string message, bool confirm, bool allowEmpty)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        _confirm = confirm;
        _allowEmpty = allowEmpty;
        ConfirmPanel.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => First.Focus();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (First.Password.Length == 0 && !_allowEmpty) { ErrorText.Text = "Please enter a password."; return; }
        if (First.Password.Length is > 0 and < 8) { ErrorText.Text = "Use at least 8 characters."; return; }
        if (_confirm && First.Password != Second.Password) { ErrorText.Text = "The two passwords do not match."; return; }
        Password = First.Password;
        DialogResult = true;
    }
}
