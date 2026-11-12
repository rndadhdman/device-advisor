using System.Windows;

namespace DeviceAdvisor.Views;

public partial class InputDialog : Window
{
    public InputDialog(string title, string prompt, string defaultValue, string okLabel = "OK")
    {
        InitializeComponent();
        Services.ThemeService.Track(this);
        Title = title;
        Heading.Text = title;
        Prompt.Text = prompt;
        Input.Text = defaultValue;
        OkButton.Content = okLabel;
        Loaded += (_, _) =>
        {
            Input.Focus();
            Input.SelectAll();
        };
    }

    public string Value => Input.Text.Trim();

    private void Ok(object sender, RoutedEventArgs e)
    {
        if (Value.Length == 0) return;
        DialogResult = true;
        Close();
    }

    /// <summary>Shows the dialog over the main window and returns the entered text, or null when cancelled.</summary>
    public static string? Ask(string title, string prompt, string defaultValue, string okLabel = "OK")
    {
        var dialog = new InputDialog(title, prompt, defaultValue, okLabel) { Owner = Application.Current.MainWindow };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }
}
