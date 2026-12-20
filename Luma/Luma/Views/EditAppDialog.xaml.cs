using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Luma.Models;
using Luma.Services;
using Microsoft.Win32;

namespace Luma.Views;

public partial class EditAppDialog : Window
{
    public string AppName { get; private set; } = string.Empty;
    public string AppPath { get; private set; } = string.Empty;
    public string AppAliases { get; private set; } = string.Empty;
    public string AppArguments { get; private set; } = string.Empty;

    public EditAppDialog(AppItem? existing = null, string? presetName = null)
    {
        InitializeComponent();
        DwmBackdrop.AttachAcrylic(this);
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.CaretIndex = NameBox.Text.Length;
        };

        if (existing is not null)
        {
            Title = "Edit App";
            TitleText.Text = "Edit App";
            NameBox.Text = existing.Name;
            PathBox.Text = existing.Path;
            AliasesBox.Text = existing.Aliases;
            ArgumentsBox.Text = existing.Arguments;
        }
        else if (!string.IsNullOrWhiteSpace(presetName))
        {
            NameBox.Text = presetName.Trim();
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is Border or TextBlock)
        {
            DragMove();
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Application or File",
            Filter = "Applications (*.exe;*.lnk;*.bat;*.cmd)|*.exe;*.lnk;*.bat;*.cmd|All Files (*.*)|*.*",
            DereferenceLinks = false
        };

        if (dialog.ShowDialog(this) == true)
        {
            PathBox.Text = dialog.FileName;
            if (string.IsNullOrWhiteSpace(NameBox.Text))
            {
                NameBox.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
            }
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string name = NameBox.Text.Trim();
        string path = PathBox.Text.Trim();

        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(path))
        {
            MessageDialog.Show(this, "Please enter both Name and Path.", "Luma", MessageBoxImage.Information);
            return;
        }

        AppName = name;
        AppPath = path;
        AppAliases = AliasesBox.Text.Trim();
        AppArguments = ArgumentsBox.Text.Trim();
        DialogResult = true;
    }
}
