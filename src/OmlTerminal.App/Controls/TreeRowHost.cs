using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OmlTerminal.App.Controls;

/// <summary>Hosts one sidebar tree row. A TreeView recycles its row containers as you scroll, expand and refresh; if the row's UI
/// is a single pre-built element, the old container can still own it when the new one asks for it, and the new one then shows
/// nothing - a folder or session row that is "there" (chevron, selection) but blank. So the tree nodes carry only a small
/// descriptor (its <c>Tag</c> is the folder or session), and each container asks <see cref="Factory"/> for a brand-new row.</summary>
public sealed class TreeRowHost : ContentControl
{
    /// <summary>Builds a fresh row element for a descriptor tag (a SessionTreeFolder or SessionProfile).</summary>
    public static Func<object?, FrameworkElement>? Factory { get; set; }

    public static readonly DependencyProperty SourceProperty =
        DependencyProperty.Register(nameof(Source), typeof(object), typeof(TreeRowHost), new PropertyMetadata(null, (d, _) => ((TreeRowHost)d).Rebuild()));

    /// <summary>The node's descriptor element (its Tag identifies the row).</summary>
    public object? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    public TreeRowHost()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Center;
        Padding = new Thickness(0);
        IsTabStop = false;
    }

    private void Rebuild()
    {
        Content = Source is FrameworkElement { Tag: { } tag } && Factory is { } make ? make(tag) : null;
    }
}
