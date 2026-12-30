using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WallpaperDownloader.App.Views;

// Let the page own scrolling. Otherwise the NavigationView shares one offset across pages.
internal sealed class PageViewport
{
    private ScrollViewer? _outer;
    private ScrollBarVisibility _previous;

    public void Attach(Page page)
    {
        if (_outer is not null) return;
        for (DependencyObject? node = page; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer scroll) continue;
            _outer = scroll;
            _previous = scroll.VerticalScrollBarVisibility;
            scroll.ScrollToTop();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            break;
        }
    }

    public void Detach()
    {
        if (_outer is null) return;
        _outer.VerticalScrollBarVisibility = _previous;
        _outer = null;
    }
}
