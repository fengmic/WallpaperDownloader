using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WallpaperDownloader.App.ViewModels;

namespace WallpaperDownloader.App.Views;

public partial class DiscoverPage : Page
{
    private readonly PageViewport _viewport = new();
    private Window? _hostWindow;
    private bool _restoreCardFocus;
    private bool _descriptionExpanded;
    private ShellViewModel Model => (ShellViewModel)DataContext;
    private bool _isFilterComboBoxInteractionActive;

    public DiscoverPage()
    {
        InitializeComponent();
        DataContext = ((App)Application.Current).ViewModel;
    }

    private void OnDiscoverPageLoaded(object sender, RoutedEventArgs e)
    {
        _viewport.Attach(this);
        Model.PropertyChanged += OnModelChanged;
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

        _viewport.Detach();
        Model.PropertyChanged -= OnModelChanged;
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

    private void OnApplyFiltersClick(object sender, RoutedEventArgs e)
    {
        if (!Model.ApplyFiltersCommand.CanExecute(null)) return;
        Model.ApplyFiltersCommand.Execute(null);
        FilterPopup.IsOpen = false;
    }

    private void OnFilterClosed(object? sender, EventArgs e) => Model.BeginFilterEdit();

    private void OnModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.SelectedWallpaper))
        {
            SetDescriptionExpanded(false);
            DescriptionScroll.ScrollToTop();
        }
        if (e.PropertyName == nameof(ShellViewModel.HasSelectedWallpaper))
            UpdateDetailsLayout(ActualWidth);
    }

    private void OnExpandDescription(object sender, RoutedEventArgs e) =>
        SetDescriptionExpanded(!_descriptionExpanded);

    private void SetDescriptionExpanded(bool expanded)
    {
        _descriptionExpanded = expanded;
        PreviewRow.Height = new GridLength(expanded ? 38 : 98);
        DetailsPreview.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        ExpandDescription.Content = expanded ? "收起描述" : "展开描述";
        UpdateDetailsLayout(ActualWidth);
    }

    private void OnCopyDetails(object sender, RoutedEventArgs e)
    {
        if (Model.SelectedWallpaper is not { } card) return;
        try
        {
            Clipboard.SetText($"{card.Title} — {card.Author}\n{card.PublishedFileId}");
            Model.CatalogMessage = "已复制标题、作者和工坊 ID。";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            Model.CatalogMessage = "剪贴板忙，请稍后再试。";
        }
    }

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
        if (e.Key != Key.Escape || IsFilterComboBoxInteractionActive()) return;
        if (FilterPopup.IsOpen)
        {
            FilterPopup.IsOpen = false;
            e.Handled = true;
        }
        else if (_descriptionExpanded)
        {
            SetDescriptionExpanded(false);
            e.Handled = true;
        }
        else if (Model.SelectedWallpaper is { } card)
        {
            e.Handled = true;
            Model.CloseWallpaperDetailsCommand.Execute(null);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (!IsLoaded || !Model.Wallpapers.Contains(card) || Model.HasSelectedWallpaper) return;
                WallpaperList.ScrollIntoView(card);
                WallpaperList.UpdateLayout();
                if (WallpaperList.ItemContainerGenerator.ContainerFromItem(card) is ListBoxItem item)
                {
                    _restoreCardFocus = true;
                    try { item.Focus(); }
                    finally { _restoreCardFocus = false; }
                }
            });
        }
    }

    private void OnCardFocus(object sender, SelectionChangedEventArgs e)
    {
        if (_restoreCardFocus) WallpaperList.SelectedItem = null;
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

    private void OnDiscoverPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is ShellViewModel) UpdateDetailsLayout(e.NewSize.Width);
    }

    private void UpdateDetailsLayout(double width)
    {
        var desired = _descriptionExpanded ? Math.Clamp(width * .55, 320, 680) : Math.Clamp(width * .27, 224, 340);
        DetailsColumn.Width = new GridLength(Model.HasSelectedWallpaper ? desired : 0);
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
