using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PdfReader.Core;

namespace PdfReader.Views;

public partial class PropertiesDialog : Window
{
    private const string NotAvailable = "Not available";

    private PropertiesDialog(PdfDocument document, PdfProperties properties)
    {
        InitializeComponent();

        AddRow(DescriptionGrid, "File name", Path.GetFileName(document.FilePath));
        AddRow(DescriptionGrid, "File size", Formatting.FileSize(document.FileSize, withExactBytes: true));
        AddRow(DescriptionGrid, "Title", properties.Title);
        AddRow(DescriptionGrid, "Author", properties.Author);
        AddRow(DescriptionGrid, "Subject", properties.Subject);
        AddRow(DescriptionGrid, "Keywords", properties.Keywords);
        AddRow(DescriptionGrid, "Created on", FormatDate(properties.Created));
        AddRow(DescriptionGrid, "Modified on", FormatDate(properties.Modified));
        AddRow(DescriptionGrid, "Creator", properties.Creator);

        AddRow(AdvancedGrid, "PDF producer", properties.Producer);
        AddRow(AdvancedGrid, "PDF version", properties.Version);
        AddRow(AdvancedGrid, "Location", document.FilePath);
        AddRow(AdvancedGrid, "Page count", document.PageCount.ToString("N0", CultureInfo.CurrentCulture));
        AddRow(AdvancedGrid, "Page size", FormatPageSize(document.PageSizes));
        AddRow(AdvancedGrid, "Fast web view", properties.FastWebView ? "Yes" : "No");
    }

    public static async Task ShowAsync(Window owner, PdfDocument document)
    {
        var properties = await document.GetPropertiesAsync();
        new PropertiesDialog(document, properties) { Owner = owner }.ShowDialog();
    }

    private void AddRow(Grid grid, string label, string? value)
    {
        int row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var name = new TextBlock { Text = label + ":", Style = (Style)FindResource("Label") };
        var text = new TextBlock { Text = string.IsNullOrWhiteSpace(value) ? NotAvailable : value, Style = (Style)FindResource("Value") };
        Grid.SetRow(name, row);
        Grid.SetRow(text, row);
        Grid.SetColumn(text, 1);
        grid.Children.Add(name);
        grid.Children.Add(text);
    }

    private static string? FormatDate(DateTimeOffset? date) =>
        date?.ToLocalTime().ToString("G", CultureInfo.CurrentCulture);

    private static string FormatPageSize(Size[] sizes)
    {
        if (sizes.Length == 0) return NotAvailable;
        var first = sizes[0];
        if (sizes.Any(s => Math.Abs(s.Width - first.Width) > 1 || Math.Abs(s.Height - first.Height) > 1))
            return "Varies";
        return $"{first.Width / 72:0.##} × {first.Height / 72:0.##} in ({first.Width * 25.4 / 72:0} × {first.Height * 25.4 / 72:0} mm)";
    }
}
