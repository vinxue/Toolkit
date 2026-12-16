using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PdfReader.Controls;

/// <summary>
/// Browser-style tab row: tabs share the width (up to <see cref="MaxTabWidth"/>) and shrink to
/// <see cref="MinTabWidth"/>; beyond that whole tabs scroll with the wheel and the selected
/// tab is kept in view.
/// </summary>
public sealed class TabStripPanel : Panel
{
    public const double MaxTabWidth = 220;
    public const double MinTabWidth = 120;

    private int _first;
    private int _reveal = -1;

    public TabStripPanel()
    {
        ClipToBounds = true;
        Background = System.Windows.Media.Brushes.Transparent;
        // ListBox.ScrollIntoView and selection end up here; there is no ScrollViewer to handle them.
        AddHandler(RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(OnRequestBringIntoView));
    }

    private void OnRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        for (var element = e.TargetObject as DependencyObject; element != null; element = System.Windows.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is UIElement child && System.Windows.Media.VisualTreeHelper.GetParent(child) == this)
            {
                _reveal = InternalChildren.IndexOf(child);
                InvalidateArrange();
                e.Handled = true;
                return;
            }
        }
    }

    private static (double Width, int Visible) Layout(double available, int count)
    {
        if (count == 0) return (0, 0);
        if (available / count >= MinTabWidth) return (Math.Min(available / count, MaxTabWidth), count);
        int visible = Math.Max(1, (int)(available / MinTabWidth));
        return (available / visible, visible);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = InternalChildren.Count;
        double available = double.IsInfinity(availableSize.Width) ? count * MaxTabWidth : availableSize.Width;
        var (width, visible) = Layout(available, count);
        double height = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(width, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(visible * width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int count = InternalChildren.Count;
        var (width, visible) = Layout(finalSize.Width, count);

        if (_reveal >= 0 && _reveal < count)
        {
            if (_reveal < _first) _first = _reveal;
            else if (_reveal >= _first + visible) _first = _reveal - visible + 1;
        }
        _reveal = -1;
        _first = Math.Clamp(_first, 0, Math.Max(0, count - visible));

        for (int i = 0; i < count; i++)
            InternalChildren[i].Arrange(new Rect((i - _first) * width, 0, width, finalSize.Height));
        return finalSize;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        _first += e.Delta > 0 ? -1 : 1;
        InvalidateArrange();
        e.Handled = true;
    }
}
