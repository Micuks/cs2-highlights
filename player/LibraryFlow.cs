using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CsHighlights.Player;

internal sealed partial class PlayerWindow
{
    private interface ILibraryItem { Movie Clip { get; } }

    // Keep the first visible movie and the fraction already scrolled past it.
    // Pixel offsets alone drift when a new edit arrives or the column count changes.
    private readonly record struct BrowsePosition(int Index, string? File = null, double Fraction = 0, bool End = false);
    private BrowsePosition filmPosition;
    private BrowsePosition? historyPosition;
    private int cardColumns = 3;

    private static ScrollViewer? Viewport(ListBox list) =>
        list.Template?.FindName("PART_ScrollViewer", list) as ScrollViewer;

    private BrowsePosition PositionOf(ListBox list, ILibraryItem[] items)
    {
        if (items.Length == 0 || list.Items.Count == 0 ||
            Viewport(list) is not { VerticalOffset: > 0, ExtentHeight: > 0 } scroll) return default;
        if (scroll.ScrollableHeight - scroll.VerticalOffset < 1)
            return new(items.Length - 1, End: true);
        double row = scroll.VerticalOffset * list.Items.Count / scroll.ExtentHeight;
        int index = Math.Min((int)row * (list == Matches ? 1 : cardColumns), items.Length - 1);
        return new(index, items[index].Clip.Name, row - (int)row);
    }

    private void Populate<T>(ListBox list, T[] items, BrowsePosition position) where T : class, ILibraryItem
    {
        // One virtualized item per row. WPF recycles the row and only evaluates
        // cover bindings in the viewport and its one-row lookahead.
        int columns = list == Matches ? 1 : cardColumns;
        list.ItemsSource = columns == 1 ? items : items.Chunk(columns).ToArray();
        if (items.Length == 0) return;
        if (position == default) { Viewport(list)?.ScrollToTop(); return; }
        int moved = position.File == null ? -1 : Array.FindIndex(items, item => item.Clip.Name == position.File);
        int row = Math.Clamp(moved >= 0 ? moved : position.Index, 0, items.Length - 1) / columns;
        list.UpdateLayout();
        if (Viewport(list) is not { ExtentHeight: > 0 } scroll)
            list.ScrollIntoView(list.Items[row]);
        else if (position.End) scroll.ScrollToBottom();
        else scroll.ScrollToVerticalOffset((row + position.Fraction) * scroll.ExtentHeight / list.Items.Count);
    }

    private void FitCards(double width)
    {
        int columns = Math.Max(3, (int)(width / 300));
        if (columns == cardColumns) return;
        var gallery = PositionOf(GalleryList, visibleFilms);
        var history = PositionOf(HistoryCards, visibleMatches);
        GalleryList.Tag = HistoryCards.Tag = cardColumns = columns;
        if (GalleryList.ItemsSource != null) Populate(GalleryList, visibleFilms, gallery);
        if (HistoryCards.ItemsSource != null) Populate(HistoryCards, visibleMatches, history);
    }

    private void OpenCard(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Film film } && GalleryTab.IsSelected) OpenFilm(film);
        else OpenMatch(sender, e);
    }

    private bool ScrollLibrary(Key key)
    {
        if (PwPanel.IsVisible) return false;
        var list = GalleryTab.IsSelected ? GalleryList : HistoryTab.IsSelected ? HistoryList : null;
        if (list == null || Viewport(list) is not { ScrollableHeight: > 0 } scroll) return false;
        switch (key)
        {
            case Key.PageUp: scroll.PageUp(); break;
            case Key.PageDown: scroll.PageDown(); break;
            case Key.Home: scroll.ScrollToTop(); break;
            case Key.End: scroll.ScrollToBottom(); break;
            default: return false;
        }
        return true;
    }
}
