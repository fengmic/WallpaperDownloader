using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using WallpaperDownloader.Core.Formatting;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.App.ViewModels;

public sealed record FilterOption<T>(string Label, T Value)
{
    public override string ToString() => Label;
}

public enum AppNotificationKind
{
    Information,
    Success,
    Error
}

public enum DownloadJobViewKind
{
    Active,
    Failed,
    All
}

public sealed class AppNotificationEventArgs(
    string title,
    string message,
    AppNotificationKind kind = AppNotificationKind.Information) : EventArgs
{
    public string Title { get; } = title;
    public string Message { get; } = message;
    public AppNotificationKind Kind { get; } = kind;
}

public sealed record ConfirmationRequest(
    string Title,
    string Message,
    string ConfirmButtonText,
    bool IsDestructive = false);

public sealed class SelectableFilterOption<T>(string label, T value, bool isSelected = false) : ObservableObject
{
    private bool _isSelected = isSelected;

    public string Label { get; } = label;
    public T Value { get; } = value;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class WallpaperCardViewModel : ObservableObject
{
    private ImageSource? _previewImage;
    private string? _animatedPreviewPath;

    public WallpaperCardViewModel(WallpaperItem item, ImageSource? previewImage = null)
    {
        Item = item;
        _previewImage = previewImage;
    }

    public WallpaperItem Item { get; }
    public ulong PublishedFileId => Item.PublishedFileId;
    public string Title => Item.Title;
    public string Author => Item.Author;
    public string Description => Item.Description;
    public string TagsText => string.Join(" · ", Item.Tags);
    public string FileSizeText => Item.FileSizeText;
    public string UpdatedText => Item.UpdatedAt == default ? "" : Item.UpdatedAt.LocalDateTime.ToString("yyyy-MM-dd");
    public ImageSource? PreviewImage
    {
        get => _previewImage;
        set => SetProperty(ref _previewImage, value);
    }

    public string? AnimatedPreviewPath
    {
        get => _animatedPreviewPath;
        set => SetProperty(ref _animatedPreviewPath, value);
    }

    public void SetPreview(ImageSource? previewImage, string? animatedPreviewPath)
    {
        PreviewImage = previewImage;
        AnimatedPreviewPath = animatedPreviewPath;
    }
}

public sealed class DownloadJobViewModel : ObservableObject
{
    public DownloadJobViewModel(DownloadJob job)
    {
        Job = job;
    }

    public DownloadJob Job { get; private set; }
    public Guid JobId => Job.JobId;
    public string Title => string.IsNullOrWhiteSpace(Job.Title) ? Job.PublishedFileId.ToString() : Job.Title;
    public string PublishedFileIdText => Job.PublishedFileId.ToString();
    public double Progress => Job.Progress;
    public string ProgressText => Job.TotalBytes <= 0
        ? StatusText
        : $"{ByteSizeFormatter.Format(Job.BytesDownloaded)} / {ByteSizeFormatter.Format(Job.TotalBytes)}";
    public string StatusText => Job.Status switch
    {
        DownloadJobStatus.Queued => "等待中",
        DownloadJobStatus.Resolving => "正在解析",
        DownloadJobStatus.Downloading => "正在下载",
        DownloadJobStatus.Paused => "已暂停",
        DownloadJobStatus.Verifying => "正在校验",
        DownloadJobStatus.Completed => "已完成",
        DownloadJobStatus.UpdateAvailable => "有可用更新",
        DownloadJobStatus.Failed => "下载失败",
        _ => Job.Status.ToString()
    };
    public string ErrorMessage => Job.ErrorMessage;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool CanPause => Job.Status is DownloadJobStatus.Queued or DownloadJobStatus.Resolving or DownloadJobStatus.Downloading or DownloadJobStatus.Verifying;
    public bool CanResume => Job.Status == DownloadJobStatus.Paused;
    public bool CanRetry => Job.Status == DownloadJobStatus.Failed;
    public bool IsCompleted => Job.Status == DownloadJobStatus.Completed;

    public void Update(DownloadJob job)
    {
        Job = job;
        OnPropertyChanged(string.Empty);
    }

}

public sealed partial class LocalProjectViewModel : ObservableObject
{
    private readonly string? _packagePath;
    private bool _hasExtractedMedia;

    public LocalProjectViewModel(LocalWallpaperProject project, bool updateAvailable = false)
    {
        Project = project;
        UpdateAvailable = updateAvailable;
        _packagePath = ScenePackageExtractionService.FindPackageFile(project);
        _hasExtractedMedia = ContainsExtractedMedia();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(CanExtractMedia))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    [NotifyPropertyChangedFor(nameof(ExtractionSummary))]
    private bool _isExtracting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(CanExtractMedia))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    private bool _isDeleting;

    public LocalWallpaperProject Project { get; }
    public ulong PublishedFileId => Project.PublishedFileId;
    public string Title => Project.Title;
    public string TypeText => Project.Type switch
    {
        "video" => "视频壁纸",
        "scene" => "场景壁纸",
        "web" => "网页壁纸",
        "application" => "应用壁纸",
        "image" => "图片壁纸",
        _ => "未知类型"
    };
    public string DownloadedText => Project.DownloadedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
    public string? CoverPath => Project.PreviewFile ?? (IsImage ? Project.MainFile : null);
    public Uri? MediaSource => IsVideo && Project.MainFile is not null ? new Uri(Project.MainFile) : null;
    public bool IsImage => MediaFileTypes.IsImage(Project.MainFile);
    public bool IsGif => MediaFileTypes.IsGif(Project.MainFile);
    public bool IsVideo => Project.MainFile is not null &&
                           Project.Type.Equals("video", StringComparison.OrdinalIgnoreCase) &&
                           MediaFileTypes.IsNativeVideo(Project.MainFile);
    public bool IsUnsupported => !IsImage && !IsVideo;
    public bool UpdateAvailable { get; }
    public bool HasPackage => _packagePath is not null;
    public string ExtractedMediaDirectory => Path.Combine(
        Project.Directory,
        ScenePackageExtractionService.OutputDirectoryName);
    public bool HasExtractedMedia => _hasExtractedMedia;
    public bool IsBusy => IsExtracting || IsDeleting;
    public bool CanExtractMedia => _packagePath is not null && File.Exists(_packagePath) && !IsBusy;
    public bool CanDelete => !IsBusy;
    public string ExtractButtonText => HasExtractedMedia ? "重新提取" : "提取媒体";
    public string ExtractionSummary => IsExtracting
        ? "正在提取场景包中的图片和视频…"
        : HasExtractedMedia
            ? "媒体已提取到 pkg提取 文件夹"
            : "场景包可提取为普通图片和视频资源，保存到 pkg提取 文件夹";

    public void RefreshExtractionState()
    {
        _hasExtractedMedia = ContainsExtractedMedia();
        OnPropertyChanged(nameof(HasExtractedMedia));
        OnPropertyChanged(nameof(ExtractButtonText));
        OnPropertyChanged(nameof(ExtractionSummary));
    }

    private bool ContainsExtractedMedia()
    {
        if (!Directory.Exists(ExtractedMediaDirectory))
        {
            return false;
        }

        try
        {
            return Directory.EnumerateFiles(ExtractedMediaDirectory, "*", SearchOption.AllDirectories)
                .Any(MediaFileTypes.IsExtractableMedia);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
