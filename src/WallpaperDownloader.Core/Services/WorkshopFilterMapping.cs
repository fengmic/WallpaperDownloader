using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.Core.Services;

internal static class WorkshopFilterMapping
{
    public static string TypeTag(WallpaperType type) => type switch
    {
        WallpaperType.Scene => "Scene",
        WallpaperType.Video => "Video",
        WallpaperType.Web => "Web",
        WallpaperType.Application => "Application",
        _ => ""
    };

    public static string AgeTag(AgeRating rating) => rating switch
    {
        AgeRating.Everyone => "Everyone",
        AgeRating.Questionable => "Questionable",
        AgeRating.Mature => "Mature",
        _ => ""
    };

    public static string NormalizeTag(string value) => value.Trim() switch
    {
        "1920x1080" or "1920 X 1080" => "1920 x 1080",
        "2560x1440" or "2560 X 1440" => "2560 x 1440",
        "3840x2160" or "3840 X 2160" => "3840 x 2160",
        "3440x1440" or "3440 X 1440" => "3440 x 1440",
        "5120x1440" or "5120 X 1440" => "5120 x 1440",
        var normalized => normalized
    };
}
