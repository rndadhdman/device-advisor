using System.Windows;

namespace DeviceAdvisor.Views;

public partial class PasswordDialog : Window
{
    public PasswordDialog(string account)
    {
        InitializeComponent();
        Services.ThemeService.Track(this);
        Heading.Text = "Set password for " + account;
        Loaded += (_, _) => Password1.Focus();
    }

    public string Password => Password1.Password;
    public bool MustChange => MustChangeBox.IsChecked == true;

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        var p1 = Password1.Password;
        var p2 = Password2.Password;
        if (p1.Length == 0)
        {
            Hint.Text = "";
            OkButton.IsEnabled = false;
        }
        else if (p2.Length > 0 && p1 != p2)
        {
            Hint.Text = "The passwords do not match.";
            OkButton.IsEnabled = false;
        }
        else
        {
            Hint.Text = "";
            OkButton.IsEnabled = p1 == p2;
        }
    }

    private void Ok(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
