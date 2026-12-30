using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using WallpaperDownloader.App.Imaging;
using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.App.ViewModels;

public partial class ShellViewModel
{
    private bool _hasNextPage;
    private int _lastRequestedPage = 1;

    [RelayCommand]
    private Task RetryCatalogAsync() => SearchAsync(_lastRequestedPage);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDirectError))]
    private string _directError = "";

    [ObservableProperty]
    private string _filterSummary = "";

    [ObservableProperty]
    private bool _showCatalogNotice;

    [ObservableProperty]
    private bool _catalogLoadFailed;

    [ObservableProperty]
    private string _loadingLabel = "";

    public bool HasDirectError => DirectError.Length > 0;
    partial void OnDirectInputChanged(string value) => DirectError = "";

    [RelayCommand]
    private async Task ClearSearchAsync()
    {
        SearchText = "";
        await SearchAsync();
    }

    [RelayCommand]
    private void ClearFacet(string group)
    {
        switch (group)
        {
            case "类型": RestoreSelections(TypeFilterOptions, []); break;
            case "分辨率": RestoreSelections(ResolutionFilterOptions, []); break;
            case "题材": RestoreSelections(GenreFilterOptions, []); break;
            case "年龄分级": RestoreSelections(AgeFilterOptions, [AgeRating.Everyone]); break;
        }
    }

    [RelayCommand]
    private async Task ApplyFiltersAsync()
    {
        CommitFilterDraft();
        await TrySaveSettingsAsync(WithBrowseFilters);
        await SearchAsync();
    }

    [RelayCommand]
    private async Task SearchCurrentAsync()
    {
        await SearchAsync();
    }

    public void BeginFilterEdit()
    {
        SelectedSort = _appliedSort;
        SelectedTime = _appliedTime;
        IsExactSearch = _appliedExactSearch;
        RestoreSelections(TypeFilterOptions, _appliedTypes);
        RestoreSelections(ResolutionFilterOptions, _appliedResolutions, StringComparer.OrdinalIgnoreCase);
        RestoreSelections(GenreFilterOptions, _appliedGenres, StringComparer.OrdinalIgnoreCase);
        RestoreSelections(AgeFilterOptions, _appliedAgeRatings);
    }

    [RelayCommand]
    private void ResetFilterDraft()
    {
        SelectedSort = SortOptions[0];
        SelectedTime = TimeOptions[1];
        IsExactSearch = false;
        RestoreSelections(TypeFilterOptions, []);
        RestoreSelections(ResolutionFilterOptions, [], StringComparer.OrdinalIgnoreCase);
        RestoreSelections(GenreFilterOptions, [], StringComparer.OrdinalIgnoreCase);
        RestoreSelections(AgeFilterOptions, [AgeRating.Everyone]);
    }

    public bool CanPreviousPage => !IsCatalogBusy && _currentPage > 1;
    public bool CanNextPage => !IsCatalogBusy && _hasNextPage;

    partial void OnIsCatalogBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPreviousPage));
        OnPropertyChanged(nameof(CanNextPage));
    }

    private async Task SearchAsync(int requestedPage = 1)
    {
        _lastRequestedPage = requestedPage;
        var request = _searchCoordinator.Begin();
        ShowCatalogNotice = false;
        CatalogLoadFailed = false;
        LoadingLabel = string.IsNullOrWhiteSpace(SearchText)
            ? $"正在加载创意工坊第 {requestedPage} 页…"
            : $"正在搜索“{SearchText}” · 第 {requestedPage} 页…";
        IsCatalogBusy = true;
        CatalogMessage = "正在加载创意工坊...";
        try
        {
            var query = new WorkshopQuery(
                SearchText: SearchText,
                ExactSearch: _appliedExactSearch,
                Sort: _appliedSort?.Value ?? WorkshopSort.Popular,
                TimeRange: _appliedTime?.Value ?? WorkshopTimeRange.Week,
                Types: _appliedTypes,
                Resolutions: _appliedResolutions,
                Genres: _appliedGenres,
                AgeRatings: _appliedAgeRatings,
                Page: requestedPage);
            var page = await _services.CatalogService.BrowseAsync(query, request.Token);
            if (!_searchCoordinator.IsCurrent(request))
            {
                return;
            }

            var cards = page.Items.Select(item => new WallpaperCardViewModel(item)).ToArray();
            var previewCancellation = new CancellationTokenSource();
            var previousPreview = Interlocked.Exchange(ref _previewCancellation, previewCancellation);
            previousPreview?.Cancel();
            Wallpapers.Clear();
            foreach (var card in cards)
            {
                Wallpapers.Add(card);
            }

            _currentPage = page.CurrentPage;
            _totalPages = page.TotalPages;
            _hasNextPage = page.CanContinue;
            ShowCatalogNotice = cards.Length == 0;
            PageText = _totalPages is { } total ? $"第 {_currentPage} / {total} 页" : $"第 {_currentPage} 页";
            CatalogMessage = cards.Length == 0
                ? page.FilteredPageEmpty && _hasNextPage ? "本页无匹配，可继续查找或调整筛选。" : "没有更多匹配的壁纸，请调整关键词或筛选。"
                : page.ClientFiltered
                    ? "Steam 协议筛选暂不可用；当前页使用本地筛选，页数不精确。"
                    : "";
            SelectedWallpaper = cards.FirstOrDefault();
            _ = RunPreviewPipelineAsync(cards, previewCancellation);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (_searchCoordinator.IsCurrent(request))
            {
                CatalogMessage = exception.Message;
                CatalogLoadFailed = true;
                ShowCatalogNotice = true;
            }
        }
        finally
        {
            if (_searchCoordinator.IsCurrent(request))
            {
                IsCatalogBusy = false;
            }

            _searchCoordinator.Complete(request);
        }
    }

    [RelayCommand]
    private async Task PreviousPageAsync()
    {
        if (!CanPreviousPage)
        {
            return;
        }

        await SearchAsync(_currentPage - 1);
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (!CanNextPage)
        {
            return;
        }

        await SearchAsync(_currentPage + 1);
    }

    [RelayCommand]
    private async Task OpenDirectAsync()
    {
        var input = DirectInput;
        DirectError = "";
        if (!_services.CatalogService.TryParsePublishedFileId(DirectInput, out var id))
        {
            DirectError = "请输入创意工坊链接或纯数字 ID，例如 1234567890。";
            return;
        }

        try
        {
            var item = (await _services.CatalogService.GetDetailsAsync([id], _lifetime.Token)).SingleOrDefault();
            if (input != DirectInput || _disposed) return;
            if (item is null)
            {
                DirectError = "项目可能已删除、设为私有或无权访问。";
                return;
            }

            ShowCatalogNotice = false;
            var card = new WallpaperCardViewModel(item);
            var existing = Wallpapers.FirstOrDefault(value => value.PublishedFileId == id);
            if (existing is null)
            {
                Wallpapers.Insert(0, card);
                SelectedWallpaper = card;
                await LoadPreviewAsync(card, _lifetime.Token);
            }
            else
            {
                SelectedWallpaper = existing;
            }

        }
        catch (Exception exception)
        {
            if (input == DirectInput && !_disposed) DirectError = exception.Message;
        }
    }

    [RelayCommand]
    private async Task DownloadSelectedAsync()
    {
        var selected = SelectedWallpaper;
        if (selected is null)
        {
            return;
        }

        if (!CanDownload)
        {
            await ResolveSessionCommand.ExecuteAsync(null);
            return;
        }

        if (string.IsNullOrWhiteSpace(DownloadRoot))
        {
            OpenSettings();
            return;
        }

        try
        {
            var job = await _services.QueueService.EnqueueAsync(selected.Item, DownloadRoot);
            if (!string.Equals(Path.GetDirectoryName(job.TargetDirectory), Path.TrimEndingDirectorySeparator(DownloadRoot),
                    StringComparison.OrdinalIgnoreCase))
            {
                CatalogMessage = $"此项目已有任务，位置为 {job.TargetDirectory}";
                RequestNotification("已有下载任务", CatalogMessage, AppNotificationKind.Information);
                return;
            }
            StatusMessage = $"已加入下载队列：{selected.Title}";
            CatalogMessage = StatusMessage;
            RequestNotification("已加入下载队列", selected.Title, AppNotificationKind.Success);
        }
        catch (Exception exception)
        {
            StatusMessage = $"加入下载队列失败：{exception.Message}";
            CatalogMessage = StatusMessage;
            RequestNotification("加入下载队列失败", exception.Message, AppNotificationKind.Error);
        }
    }

    [RelayCommand]
    private void CloseWallpaperDetails() => SelectedWallpaper = null;

    private AppSettings WithBrowseFilters(AppSettings settings) => settings with
    {
        AgeRating = _appliedAgeRatings.FirstOrDefault(AgeRating.Everyone),
        ExactSearch = _appliedExactSearch,
        BrowseSort = _appliedSort.Value,
        BrowseTimeRange = _appliedTime.Value,
        BrowseTypes = [.. _appliedTypes],
        BrowseResolutions = [.. _appliedResolutions],
        BrowseGenres = [.. _appliedGenres],
        BrowseAgeRatings = [.. _appliedAgeRatings]
    };

    private void CommitFilterDraft()
    {
        _appliedExactSearch = IsExactSearch;
        _appliedSort = SelectedSort ?? SortOptions[0];
        _appliedTime = SelectedTime ?? TimeOptions[1];
        _appliedTypes = TypeFilterOptions.Where(option => option.IsSelected).Select(option => option.Value).ToArray();
        _appliedResolutions = ResolutionFilterOptions.Where(option => option.IsSelected).Select(option => option.Value).ToArray();
        _appliedGenres = GenreFilterOptions.Where(option => option.IsSelected).Select(option => option.Value).ToArray();
        _appliedAgeRatings = AgeFilterOptions.Where(option => option.IsSelected).Select(option => option.Value).ToArray();
        UpdateActiveFilterCount();
        var groups = new List<string> { _appliedSort.Label };
        if (_appliedSort.Value == WorkshopSort.Popular) groups.Add(_appliedTime.Label);
        if (_appliedExactSearch) groups.Add("精准匹配");
        if (_appliedTypes.Length > 0 && _appliedTypes.Length < TypeFilterOptions.Count)
            groups.Add(string.Join(" / ", TypeFilterOptions.Where(x => x.IsSelected).Select(x => x.Label)));
        if (_appliedResolutions.Length > 0) groups.Add($"{_appliedResolutions.Length} 种分辨率");
        if (_appliedGenres.Length > 0) groups.Add($"{_appliedGenres.Length} 个题材");
        var age = _appliedAgeRatings.Length == 0 || _appliedAgeRatings.Length == AgeFilterOptions.Count
            ? "全部分级（含成人）" : string.Join(" / ", AgeFilterOptions.Where(x => x.IsSelected).Select(x => x.Label));
        FilterSummary = $"分级 · {age}     {string.Join("  ·  ", groups)}";
    }

    private void UpdateActiveFilterCount()
    {
        var selectedTypes = TypeFilterOptions.Count(option => option.IsSelected);
        var selectedAgeRatings = AgeFilterOptions.Count(option => option.IsSelected);
        ActiveFilterCount = (selectedTypes == TypeFilterOptions.Count ? 0 : selectedTypes) +
                            ResolutionFilterOptions.Count(option => option.IsSelected) +
                            GenreFilterOptions.Count(option => option.IsSelected) +
                            (selectedAgeRatings == AgeFilterOptions.Count
                                ? 0
                                : AgeFilterOptions.Count(option =>
                                    option.IsSelected && option.Value != AgeRating.Everyone)) +
                            (IsExactSearch ? 1 : 0) +
                            (SelectedSort?.Value != WorkshopSort.Popular ? 1 : 0) +
                            (SelectedSort?.Value == WorkshopSort.Popular && SelectedTime?.Value != WorkshopTimeRange.Week ? 1 : 0);
    }

    private static void RestoreSelections<T>(
        IEnumerable<SelectableFilterOption<T>> options,
        IEnumerable<T>? selectedValues,
        IEqualityComparer<T>? comparer = null)
    {
        var selected = selectedValues is null
            ? new HashSet<T>(comparer)
            : new HashSet<T>(selectedValues, comparer);
        foreach (var option in options)
        {
            option.IsSelected = selected.Contains(option.Value);
        }
    }

    private async Task LoadPreviewAsync(WallpaperCardViewModel card, CancellationToken cancellationToken)
    {
        var path = await _services.ThumbnailCache.GetAsync(card.Item.PreviewUri, cancellationToken);
        if (path is null)
        {
            return;
        }

        await _previewDecodeSlots.WaitAsync(cancellationToken);
        try
        {
            var decoded = await Task.Run(
                () => new DecodedPreview(
                    DecodePreview(path),
                    GifImageSourceFactory.IsGifFile(path) ? path : null),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                card.SetPreview(decoded.Poster, decoded.AnimationPath);
            }
            else
            {
                await dispatcher.InvokeAsync(
                        () => card.SetPreview(decoded.Poster, decoded.AnimationPath),
                        DispatcherPriority.Background,
                        cancellationToken)
                    .Task
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            _previewDecodeSlots.Release();
        }
    }

    private async Task LoadPreviewsInBackgroundAsync(
        IReadOnlyList<WallpaperCardViewModel> cards,
        CancellationToken cancellationToken)
    {
        try
        {
            await Parallel.ForEachAsync(
                cards,
                new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken },
                (card, token) => new ValueTask(LoadPreviewAsync(card, token)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"缩略图后台加载失败: {exception}");
        }
    }

    private async Task RunPreviewPipelineAsync(
        IReadOnlyList<WallpaperCardViewModel> cards,
        CancellationTokenSource cancellation)
    {
        try
        {
            await LoadPreviewsInBackgroundAsync(cards, cancellation.Token);
        }
        finally
        {
            Interlocked.CompareExchange(ref _previewCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private static BitmapSource? DecodePreview(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnDemand);
            var frame = SelectRepresentativeFrame(decoder.Frames);
            var scale = Math.Min(
                1d,
                Math.Min(384d / Math.Max(1, frame.PixelWidth), 384d / Math.Max(1, frame.PixelHeight)));
            BitmapSource prepared = frame;
            if (scale < 1d)
            {
                prepared = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
            }

            var detached = new WriteableBitmap(prepared);
            detached.Freeze();
            return detached;
        }
        catch (Exception exception) when (exception is
            IOException or
            UnauthorizedAccessException or
            NotSupportedException or
            FileFormatException or
            ArgumentException or
            InvalidOperationException)
        {
            return null;
        }
    }

    private sealed record DecodedPreview(ImageSource? Poster, string? AnimationPath);

    private static BitmapFrame SelectRepresentativeFrame(IReadOnlyList<BitmapFrame> frames)
    {
        if (frames.Count <= 1)
        {
            return frames[0];
        }

        const int maximumCandidates = 9;
        var candidateCount = Math.Min(maximumCandidates, frames.Count);
        var bestFrame = frames[0];
        var bestScore = double.MinValue;
        for (var candidate = 0; candidate < candidateCount; candidate++)
        {
            var index = candidateCount == 1
                ? 0
                : (int)Math.Round(candidate * (frames.Count - 1d) / (candidateCount - 1d));
            var score = ComputeFrameInformationScore(frames[index]);
            if (score > bestScore)
            {
                bestScore = score;
                bestFrame = frames[index];
            }
        }

        return bestFrame;
    }

    private static double ComputeFrameInformationScore(BitmapSource frame)
    {
        var scale = Math.Min(
            1d,
            64d / Math.Max(1, Math.Max(frame.PixelWidth, frame.PixelHeight)));
        BitmapSource sample = frame;
        if (scale < 1d)
        {
            sample = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        }

        if (sample.Format != PixelFormats.Bgra32)
        {
            sample = new FormatConvertedBitmap(sample, PixelFormats.Bgra32, null, 0);
        }

        var stride = sample.PixelWidth * 4;
        var pixels = GC.AllocateUninitializedArray<byte>(stride * sample.PixelHeight);
        sample.CopyPixels(pixels, stride, 0);
        long red = 0;
        long green = 0;
        long blue = 0;
        long squared = 0;
        var visible = 0;
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            if (pixels[offset + 3] <= 8)
            {
                continue;
            }

            var b = pixels[offset];
            var g = pixels[offset + 1];
            var r = pixels[offset + 2];
            blue += b;
            green += g;
            red += r;
            squared += (long)b * b + (long)g * g + (long)r * r;
            visible++;
        }

        if (visible == 0)
        {
            return 0;
        }

        var meanSquared =
            (double)red * red / visible +
            (double)green * green / visible +
            (double)blue * blue / visible;
        var variance = Math.Max(0d, squared - meanSquared);
        var coverage = visible / (double)(sample.PixelWidth * sample.PixelHeight);
        return variance / visible * coverage;
    }

}
