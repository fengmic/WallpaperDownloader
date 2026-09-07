using System.Globalization;
using System.Net;
using SteamKit2;
using SteamKit2.Internal;
using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.Core.Services;

public sealed class SteamWorkshopCatalogClient : IWorkshopProtocolCatalogClient
{
    internal const uint PageSize = 30;
    private static readonly TimeSpan SessionReadinessTimeout = TimeSpan.FromSeconds(15);
    private const uint RankedByVote = 0;
    private const uint RankedByPublicationDate = 1;
    private const uint RankedByTrend = 3;
    private const uint RankedByTotalUniqueSubscriptions = 12;
    private static readonly int SelectableWallpaperTypeCount =
        Enum.GetValues<WallpaperType>().Count(type => type != WallpaperType.Any);
    private static readonly int AgeRatingCount = Enum.GetValues<AgeRating>().Length;
    private readonly SteamSessionService _sessionService;
    private readonly PublishedFile _publishedFileService;

    public SteamWorkshopCatalogClient(SteamSessionService sessionService)
    {
        _sessionService = sessionService;
        var unifiedMessages = sessionService.Client.GetHandler<SteamUnifiedMessages>()
                              ?? throw new InvalidOperationException("SteamUnifiedMessages handler 不可用。");
        _publishedFileService = unifiedMessages.CreateService<PublishedFile>();
    }

    public async Task<WorkshopPage?> TryBrowseAsync(
        WorkshopQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await WaitForSessionReadyAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var response = await _publishedFileService
                .QueryFiles(CreateRequest(query))
                .ToTask()
                .WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                .ConfigureAwait(false);
            if (response.Result != EResult.OK)
            {
                return null;
            }

            var items = MapItems(response.Body.publishedfiledetails);
            var totalPages = Math.Max(1, (int)Math.Ceiling(response.Body.total / (double)PageSize));
            return new WorkshopPage(
                items,
                Math.Max(1, query.Page),
                totalPages,
                CreateRequestUri(query));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or AsyncJobFailedException)
        {
            return null;
        }
    }

    private async Task<bool> WaitForSessionReadyAsync(CancellationToken cancellationToken)
    {
        var state = _sessionService.Snapshot.State;
        if (IsSessionReady(state))
        {
            return true;
        }

        if (!IsSessionTransitioning(state))
        {
            return false;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSessionChanged(object? sender, SteamSessionSnapshot snapshot)
        {
            if (IsSessionReady(snapshot.State))
            {
                completion.TrySetResult(true);
            }
            else if (!IsSessionTransitioning(snapshot.State))
            {
                completion.TrySetResult(false);
            }
        }

        _sessionService.SessionChanged += OnSessionChanged;
        try
        {
            OnSessionChanged(_sessionService, _sessionService.Snapshot);
            return await completion.Task
                .WaitAsync(SessionReadinessTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            _sessionService.SessionChanged -= OnSessionChanged;
        }
    }

    private static bool IsSessionReady(SteamSessionState state) =>
        state is SteamSessionState.SignedIn or SteamSessionState.LicenseMissing;

    private static bool IsSessionTransitioning(SteamSessionState state) =>
        state is SteamSessionState.Connecting or
            SteamSessionState.SigningIn or
            SteamSessionState.Reconnecting;

    internal static CPublishedFile_QueryFiles_Request CreateRequest(WorkshopQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var request = new CPublishedFile_QueryFiles_Request
        {
            query_type = query.Sort switch
            {
                WorkshopSort.MostRecent => RankedByPublicationDate,
                WorkshopSort.MostSubscribed => RankedByTotalUniqueSubscriptions,
                WorkshopSort.Popular when query.TimeRange == WorkshopTimeRange.AllTime => RankedByVote,
                _ => RankedByTrend
            },
            page = (uint)Math.Max(1, query.Page),
            numperpage = PageSize,
            creator_appid = WallpaperConstants.AppId,
            appid = WallpaperConstants.AppId,
            search_text = WorkshopCatalogService.PrepareSearchText(query.SearchText, query.ExactSearch),
            return_details = true,
            return_tags = true,
            return_previews = true,
            return_metadata = true,
            strip_description_bbcode = true,
            cache_max_age_seconds = 0
        };

        if (query.Sort == WorkshopSort.Popular && query.TimeRange != WorkshopTimeRange.AllTime)
        {
            request.days = query.TimeRange switch
            {
                WorkshopTimeRange.Today => 1,
                WorkshopTimeRange.Week => 7,
                WorkshopTimeRange.ThreeMonths => 90,
                WorkshopTimeRange.SixMonths => 180,
                WorkshopTimeRange.Year => 365,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(query),
                    query.TimeRange,
                    "不支持的热门时间范围。")
            };
        }

        AddFacetGroup(
            request,
            (query.Types ?? [])
                .Where(type => type != WallpaperType.Any)
                .Select(WorkshopFilterMapping.TypeTag),
            SelectableWallpaperTypeCount);
        AddFacetGroup(request, query.Resolutions ?? []);
        AddFacetGroup(request, query.Genres ?? []);
        AddFacetGroup(
            request,
            (query.AgeRatings ?? [AgeRating.Everyone]).Select(WorkshopFilterMapping.AgeTag),
            AgeRatingCount);
        return request;
    }

    internal static IReadOnlyList<WallpaperItem> MapItems(
        IEnumerable<PublishedFileDetails> details) =>
        details
            .Where(detail =>
                detail.result == (uint)EResult.OK &&
                detail.publishedfileid != 0 &&
                detail.consumer_appid == WallpaperConstants.AppId)
            .Select(detail => new WallpaperItem
            {
                PublishedFileId = detail.publishedfileid,
                HContentFile = detail.hcontent_file,
                Title = string.IsNullOrWhiteSpace(detail.title) ? "未命名壁纸" : detail.title,
                Author = detail.creator == 0
                    ? "未知作者"
                    : detail.creator.ToString(CultureInfo.InvariantCulture),
                Description = WorkshopCatalogService.StripDescription(detail.file_description),
                Tags = detail.tags
                    .Select(tag => tag.tag)
                    .Where(tag => !string.IsNullOrWhiteSpace(tag))
                    .ToArray(),
                PreviewUri = ResolvePreviewUri(detail),
                FileSize = detail.file_size,
                LifetimeSubscriptions = detail.lifetime_subscriptions,
                UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(detail.time_updated),
                WorkshopUri = new Uri(
                    $"https://steamcommunity.com/sharedfiles/filedetails/?id={detail.publishedfileid}")
            })
            .ToArray();

    private static Uri? ResolvePreviewUri(PublishedFileDetails detail) =>
        WorkshopCatalogService.TryUri(detail.preview_url) ??
        WorkshopCatalogService.TryUri(detail.image_url) ??
        detail.previews
            .Select(preview => WorkshopCatalogService.TryUri(preview.url))
            .FirstOrDefault(uri => uri?.Scheme is "https" or "http");

    private static void AddFacetGroup(
        CPublishedFile_QueryFiles_Request request,
        IEnumerable<string> values,
        int? completeSelectionCount = null)
    {
        var tags = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(WorkshopFilterMapping.NormalizeTag)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (tags.Length == 0 || completeSelectionCount == tags.Length)
        {
            return;
        }

        if (tags.Length == 1)
        {
            request.requiredtags.Add(tags[0]);
            return;
        }

        var group = new CPublishedFile_QueryFiles_Request.TagGroup();
        group.tags.AddRange(tags);
        request.taggroups.Add(group);
    }

    private static Uri CreateRequestUri(WorkshopQuery query)
    {
        var parameters = new List<KeyValuePair<string, string>>
        {
            new("appid", WallpaperConstants.AppId.ToString(CultureInfo.InvariantCulture)),
            new("p", Math.Max(1, query.Page).ToString(CultureInfo.InvariantCulture)),
            new("sort", query.Sort.ToString()),
            new("time", query.TimeRange.ToString()),
            new("exact", query.ExactSearch ? "1" : "0"),
            new("searchtext", WorkshopCatalogService.PrepareSearchText(query.SearchText, query.ExactSearch))
        };
        parameters.AddRange((query.Types ?? []).Where(type => type != WallpaperType.Any)
            .Select(type => new KeyValuePair<string, string>("type", WorkshopFilterMapping.TypeTag(type))));
        parameters.AddRange((query.Resolutions ?? [])
            .Select(value => new KeyValuePair<string, string>("resolution", WorkshopFilterMapping.NormalizeTag(value))));
        parameters.AddRange((query.Genres ?? [])
            .Select(value => new KeyValuePair<string, string>("genre", WorkshopFilterMapping.NormalizeTag(value))));
        parameters.AddRange((query.AgeRatings ?? [])
            .Select(value => new KeyValuePair<string, string>("age", WorkshopFilterMapping.AgeTag(value))));
        var queryString = string.Join("&", parameters.Select(pair =>
            $"{WebUtility.UrlEncode(pair.Key)}={WebUtility.UrlEncode(pair.Value)}"));
        return new UriBuilder("https://steamcommunity.com/workshop/browse/")
        {
            Query = queryString
        }.Uri;
    }
}
