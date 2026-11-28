using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace OmlTerminal.App.Controls;

/// <summary>Shows a plain-language "what now?" message over a list while it has no items, instead of an unexplained blank panel.
/// It lays a TextBlock over the list in the same grid cell, so no view's layout changes; the message disappears as soon as the
/// list gets its first item. Does nothing if the list isn't directly inside a Grid.</summary>
public static class EmptyHint
{
    public static void Attach(ListView list, string message)
    {
        // The list's parent isn't reliably set during the owning view's constructor, so wire up once it is actually in the tree.
        if (list.IsLoaded) { Wire(list, message); return; }
        RoutedEventHandler? onLoaded = null;
        onLoaded = (_, _) => { list.Loaded -= onLoaded; Wire(list, message); };
        list.Loaded += onLoaded;
    }

    private static void Wire(ListView list, string message)
    {
        // The list is usually the direct child of a card Border; wrap it with the hint in a one-cell Grid so nothing else moves.
        Grid? grid = list.Parent as Grid;
        if (grid is null && list.Parent is Border border && ReferenceEquals(border.Child, list))
        {
            grid = new Grid();
            border.Child = null;
            grid.Children.Add(list);
            border.Child = grid;
        }
        if (grid is null) return;
        var hint = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Opacity = 0.6,
            FontSize = 13,
            MaxWidth = 360,
            Margin = new Thickness(16, 32, 16, 16),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        Grid.SetRow(hint, Grid.GetRow(list));
        Grid.SetColumn(hint, Grid.GetColumn(list));
        Grid.SetRowSpan(hint, Grid.GetRowSpan(list));
        Grid.SetColumnSpan(hint, Grid.GetColumnSpan(list));
        grid.Children.Add(hint);
        void Update() => hint.Visibility = list.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        list.Items.VectorChanged += (_, _) => Update();
        list.RegisterPropertyChangedCallback(ItemsControl.ItemsSourceProperty, (_, _) => Update());
        Update();
    }
}
