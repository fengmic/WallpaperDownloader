using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WallpaperDownloader.App.ViewModels;

namespace WallpaperDownloader.App.Views;

public partial class DiscoverPage : Page
{
    private ScrollViewer? _outerScrollViewer;
    private Window? _hostWindow;
    private ScrollBarVisibility _previousOuterScrollMode;
    private bool _isFilterComboBoxInteractionActive;

    public DiscoverPage()
    {
        InitializeComponent();
        DataContext = ((App)Application.Current).ViewModel;
    }

    private void OnDiscoverPageLoaded(object sender, RoutedEventArgs e)
    {
        _outerScrollViewer = FindAncestor<ScrollViewer>(this);
        if (_outerScrollViewer is not null)
        {
            _previousOuterScrollMode = _outerScrollViewer.VerticalScrollBarVisibility;
            _outerScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        }

        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null)
        {
            _hostWindow.PreviewMouseLeftButtonDown += OnHostWindowPreviewMouseLeftButtonDown;
            _hostWindow.PreviewKeyDown += OnHostWindowPreviewKeyDown;
            _hostWindow.Deactivated += OnHostWindowDeactivated;
        }

        UpdateDetailsLayout(ActualWidth);
    }

    private void OnDiscoverPageUnloaded(object sender, RoutedEventArgs e)
    {
        FilterPopup.IsOpen = false;

        if (_hostWindow is not null)
        {
            _hostWindow.PreviewMouseLeftButtonDown -= OnHostWindowPreviewMouseLeftButtonDown;
            _hostWindow.PreviewKeyDown -= OnHostWindowPreviewKeyDown;
            _hostWindow.Deactivated -= OnHostWindowDeactivated;
            _hostWindow = null;
        }

        if (_outerScrollViewer is not null)
        {
            _outerScrollViewer.VerticalScrollBarVisibility = _previousOuterScrollMode;
            _outerScrollViewer = null;
        }

        _isFilterComboBoxInteractionActive = false;
    }

    private void OnFilterButtonClick(object sender, RoutedEventArgs e)
    {
        if (!FilterPopup.IsOpen && DataContext is ShellViewModel viewModel)
        {
            viewModel.BeginFilterEdit();
        }

        FilterPopup.IsOpen = !FilterPopup.IsOpen;
    }

    private void OnApplyFiltersClick(object sender, RoutedEventArgs e) =>
        FilterPopup.IsOpen = false;

    private void OnHostWindowPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!FilterPopup.IsOpen || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (IsFilterComboBoxInteractionActive())
        {
            return;
        }

        if (!IsDescendantOf(source, FilterButton) &&
            !IsDescendantOf(source, FilterPopupContent))
        {
            FilterPopup.IsOpen = false;
        }
    }

    private void OnHostWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (FilterPopup.IsOpen && e.Key == Key.Escape)
        {
            FilterPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        if (!IsFilterComboBoxInteractionActive())
        {
            FilterPopup.IsOpen = false;
        }
    }

    private void OnFilterComboBoxPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _isFilterComboBoxInteractionActive = true;

    private void OnFilterComboBoxDropDownOpened(object sender, EventArgs e) =>
        _isFilterComboBoxInteractionActive = true;

    private void OnFilterComboBoxDropDownClosed(object sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            _isFilterComboBoxInteractionActive = false);

    private bool IsFilterComboBoxInteractionActive() =>
        _isFilterComboBoxInteractionActive ||
        SortFilterComboBox.IsDropDownOpen ||
        TimeFilterComboBox.IsDropDownOpen;

    private void OnDiscoverPageSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateDetailsLayout(e.NewSize.Width);

    private void UpdateDetailsLayout(double width)
    {
        var compact = width < 900;
        if (compact)
        {
            DetailsColumn.Width = new GridLength(0);
            Grid.SetColumn(DetailsPanel, 0);
            Grid.SetColumnSpan(DetailsPanel, 2);
            DetailsPanel.HorizontalAlignment = HorizontalAlignment.Right;
            Panel.SetZIndex(DetailsPanel, 10);
        }
        else
        {
            DetailsColumn.Width = new GridLength(220);
            Grid.SetColumn(DetailsPanel, 1);
            Grid.SetColumnSpan(DetailsPanel, 1);
            DetailsPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
            Panel.SetZIndex(DetailsPanel, 0);
        }
    }

    private static T? FindAncestor<T>(DependencyObject source) where T : DependencyObject
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }

    private static bool IsDescendantOf(DependencyObject source, DependencyObject ancestor)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

}
