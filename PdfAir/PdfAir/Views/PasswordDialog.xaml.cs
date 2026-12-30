using System.Windows;

namespace PdfAir.Views;

public partial class PasswordDialog : Window
{
    private PasswordDialog(string fileName, bool retry)
    {
        InitializeComponent();
        MessageText.Text = $"\"{fileName}\" is password protected. Please enter a password to open the file.";
        ErrorText.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => PasswordInput.Focus();
    }

    /// <summary>Returns the entered password, or null if the user cancelled.</summary>
    public static string? Ask(Window owner, string fileName, bool retry)
    {
        var dialog = new PasswordDialog(fileName, retry) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.PasswordInput.Password : null;
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
