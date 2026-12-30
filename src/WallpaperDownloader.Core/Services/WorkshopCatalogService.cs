using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.Core.Services;

public sealed class WorkshopCatalogService : IWorkshopCatalogService
{
    private static readonly Uri BrowseBaseUri = new("https://steamcommunity.com/workshop/browse/");
    private static readonly Uri DetailsUri = new("https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/");
    private static readonly Regex PublishedFileLinkPattern = new(
        @"(?:sharedfiles|workshop)/filedetails/?\?id=(?<id>[1-9][0-9]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex EmbeddedPublishedFileIdPattern = new(
        @"(?:publishedfileid|published_file_id)\\*""\s*:\s*\\*""(?<id>[1-9][0-9]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex EmbeddedTotalPagesPattern = new(
        @"total_pages\\*""\s*:\s*(?<pages>[1-9][0-9]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex EmbeddedEmptyResultPattern = new(
        @"total_count\\*""\s*:\s*0(?:[^0-9]|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly int SelectableWallpaperTypeCount =
        Enum.GetValues<WallpaperType>().Count(type => type != WallpaperType.Any);
    private static readonly int AgeRatingCount = Enum.GetValues<AgeRating>().Length;
    private readonly HttpClient _httpClient;
    private readonly IWorkshopProtocolCatalogClient? _protocolCatalogClient;

    public WorkshopCatalogService(
        HttpClient httpClient,
        IWorkshopProtocolCatalogClient? protocolCatalogClient = null)
    {
        _httpClient = httpClient;
        _protocolCatalogClient = protocolCatalogClient;
    }

    public Uri BuildBrowseUri(WorkshopQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return BuildBrowseUri(query, CreateTagFilterPlan(query));
    }

    private static Uri BuildBrowseUri(WorkshopQuery query, TagFilterPlan tagFilterPlan)
    {
        var preparedSearchText = PrepareSearchText(query.SearchText, query.ExactSearch);
        var browseSort = query.Sort switch
        {
            WorkshopSort.Popular => "trend",
            WorkshopSort.MostRecent when preparedSearchText.Length > 0 => "textsearch",
            WorkshopSort.MostSubscribed when preparedSearchText.Length > 0 => "textsearch",
            WorkshopSort.MostRecent => "mostrecent",
            WorkshopSort.MostSubscribed => "totaluniquesubscribers",
            _ => "trend"
        };
        var parameters = new List<KeyValuePair<string, string>>
        {
            new("appid", WallpaperConstants.AppId.ToString()),
            new("section", "readytouseitems"),
            new("browsesort", browseSort),
            new("days", query.Sort == WorkshopSort.Popular ? query.TimeRange switch
            {
                WorkshopTimeRange.Today => "1",
                WorkshopTimeRange.Week => "7",
                WorkshopTimeRange.ThreeMonths => "90",
                WorkshopTimeRange.SixMonths => "180",
                WorkshopTimeRange.Year => "365",
                _ => "-1"
            } : "-1"),
            new("p", Math.Max(1, query.Page).ToString())
        };

        Add(parameters, "searchtext", preparedSearchText);
        foreach (var tag in tagFilterPlan.ServerRequiredTags)
        {
            AddTag(parameters, tag);
        }

        var queryString = string.Join("&", parameters.Select(pair =>
            $"{WebUtility.UrlEncode(pair.Key)}={WebUtility.UrlEncode(pair.Value)}"));
        return new UriBuilder(BrowseBaseUri) { Query = queryString }.Uri;
    }

    public async Task<WorkshopPage> BrowseAsync(WorkshopQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (_protocolCatalogClient is not null)
        {
            var protocolPage = await _protocolCatalogClient
                .TryBrowseAsync(query, cancellationToken)
                .ConfigureAwait(false);
            if (protocolPage is not null)
            {
                return protocolPage;
            }
        }

        var tagFilterPlan = CreateTagFilterPlan(query);
        var uri = BuildBrowseUri(query, tagFilterPlan);
        string html;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            html = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new WorkshopCatalogException(
                WorkshopCatalogError.ServiceUnavailable,
                "无法连接 Steam 创意工坊，请检查网络后重试。",
                exception);
        }

        var parsed = ParseBrowseHtml(html, uri, Math.Max(1, query.Page));
        if (parsed.Items.Count == 0 && !ContainsEmptyResultMarker(html))
        {
            throw new WorkshopCatalogException(
                WorkshopCatalogError.PageStructureChanged,
                "Steam 浏览页面结构可能已变化。仍可粘贴创意工坊链接或 ID 下载。");
        }

        if (parsed.Items.Count == 0)
        {
            return parsed with
            {
                ServerFiltered = tagFilterPlan.ClientAnyTagGroups.Length == 0,
                ClientFiltered = tagFilterPlan.ClientAnyTagGroups.Length > 0,
                TotalPages = tagFilterPlan.ClientAnyTagGroups.Length > 0 ? null : parsed.TotalPages
            };
        }

        var detailed = await GetDetailsAsync(
            parsed.Items.Select(item => item.PublishedFileId),
            cancellationToken).ConfigureAwait(false);
        var detailsById = detailed.ToDictionary(item => item.PublishedFileId);
        var merged = parsed.Items
            .Select(item =>
            {
                if (!detailsById.TryGetValue(item.PublishedFileId, out var detail))
                {
                    return item;
                }

                return detail with
                {
                    Author = item.Author == "未知作者" ? detail.Author : item.Author,
                    PreviewUri = detail.PreviewUri ?? item.PreviewUri
                };
            })
            .Where(item => MatchesDeferredTagGroups(item, tagFilterPlan.ClientAnyTagGroups))
            .ToArray();
        var clientFiltered = tagFilterPlan.ClientAnyTagGroups.Length > 0;
        return parsed with
        {
            Items = ApplySearchResultOrdering(query, merged),
            ServerFiltered = !clientFiltered,
            ClientFiltered = clientFiltered,
            FilteredPageEmpty = clientFiltered && merged.Length == 0,
            SourceExhausted = parsed.TotalPages is { } last && parsed.CurrentPage >= last,
            TotalPages = clientFiltered ? null : parsed.TotalPages
        };
    }

    public async Task<IReadOnlyList<WallpaperItem>> GetDetailsAsync(
        IEnumerable<ulong> publishedFileIds,
        CancellationToken cancellationToken = default)
    {
        var ids = publishedFileIds.Distinct().Where(id => id != 0).ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        var items = new List<WallpaperItem>(ids.Length);
        foreach (var batch in ids.Chunk(100))
        {
            var requested = batch.ToHashSet();
            var form = new List<KeyValuePair<string, string>>(batch.Length + 1)
            {
                new("itemcount", batch.Length.ToString())
            };
            for (var index = 0; index < batch.Length; index++)
            {
                form.Add(new($"publishedfileids[{index}]", batch[index].ToString()));
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var request = new HttpRequestMessage(HttpMethod.Post, DetailsUri)
                {
                    Content = new FormUrlEncodedContent(form)
                };
                using var response = await _httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        timeout.Token)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var payload = await JsonSerializer.DeserializeAsync<DetailsEnvelope>(
                    stream,
                    JsonOptions,
                    timeout.Token).ConfigureAwait(false);
                foreach (var detail in payload?.Response?.Details ?? [])
                {
                    if (detail is null || detail.Result != 1)
                    {
                        continue;
                    }

                    if (detail.ConsumerAppId != WallpaperConstants.AppId ||
                        !ulong.TryParse(detail.PublishedFileId, out var publishedFileId) ||
                        !requested.Remove(publishedFileId))
                    {
                        continue;
                    }

                    _ = ulong.TryParse(detail.HContentFile, out var contentId);
                    _ = ulong.TryParse(detail.FileSize, out var fileSize);
                    items.Add(new WallpaperItem
                    {
                        PublishedFileId = publishedFileId,
                        HContentFile = contentId,
                        Title = detail.Title ?? "未命名壁纸",
                        Author = detail.Creator ?? "未知作者",
                        Description = StripDescription(detail.Description),
                        Tags = detail.Tags?.Select(tag => tag?.Tag ?? "").Where(tag => tag.Length > 0).ToArray() ?? [],
                        PreviewUri = TryUri(detail.PreviewUrl),
                        FileSize = fileSize,
                        LifetimeSubscriptions = detail.LifetimeSubscriptions,
                        UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(detail.TimeUpdated, 0, DateTimeOffset.MaxValue.ToUnixTimeSeconds())),
                        WorkshopUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={publishedFileId}")
                    });
                }
            }
            catch (JsonException exception)
            {
                throw new WorkshopCatalogException(
                    WorkshopCatalogError.ServiceUnavailable,
                    "Steam 返回了无法识别的项目详情。",
                    exception);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException ||
                exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                throw new WorkshopCatalogException(
                    WorkshopCatalogError.ServiceUnavailable,
                    "无法获取创意工坊项目详情。",
                    exception);
            }
        }

        return items;
    }

    public bool TryParsePublishedFileId(string input, out ulong publishedFileId)
    {
        publishedFileId = 0;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        input = input.Trim();
        if (ulong.TryParse(input, out publishedFileId) && publishedFileId != 0)
        {
            return true;
        }

        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 ||
            !IsSteamCommunityHost(uri.Host) ||
            !IsPublishedFilePath(uri.AbsolutePath))
        {
            return false;
        }

        var query = ParseQuery(uri.Query);
        return query.TryGetValue("id", out var value) &&
               ulong.TryParse(value, out publishedFileId) &&
               publishedFileId != 0;
    }

    internal static WorkshopPage ParseBrowseHtml(string html, Uri requestUri, int currentPage)
    {
        var document = new HtmlParser().ParseDocument(html);
        var items = new Dictionary<ulong, WallpaperItem>();
        foreach (var node in document.QuerySelectorAll(".workshopItem, [data-publishedfileid]"))
        {
            if (!TryReadId(node, out var id) || items.ContainsKey(id))
            {
                continue;
            }

            var title = Text(node, ".workshopItemTitle, .workshopItemTitleText");
            var author = Text(node, ".workshopItemAuthorName a");
            if (string.IsNullOrWhiteSpace(author))
            {
                author = Text(node, ".workshopItemAuthorName");
            }

            if (author.StartsWith("by ", StringComparison.OrdinalIgnoreCase))
            {
                author = author[3..].Trim();
            }
            var preview = Attribute(node, ".workshopItemPreviewImage, img", "src") ??
                          Attribute(node, ".workshopItemPreviewImage, img", "data-src");
            items[id] = new WallpaperItem
            {
                PublishedFileId = id,
                Title = string.IsNullOrWhiteSpace(title) ? "未命名壁纸" : title,
                Author = string.IsNullOrWhiteSpace(author) ? "未知作者" : author,
                PreviewUri = TryUri(preview),
                WorkshopUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={id}")
            };
        }

        // Steam's current SSR browse page uses generated CSS class names. Keep the
        // legacy selectors above, then fall back to stable link and image semantics.
        AddSemanticBrowseItems(document, items);
        if (items.Count == 0)
        {
            AddEmbeddedBrowseItems(html, items);
        }

        var pageValues = ReadPageValues(document).ToArray();
        int? totalPages = null;
        if (pageValues.Length > 0)
        {
            totalPages = pageValues.Max();
        }
        else if (TryReadEmbeddedTotalPages(html, out var embeddedTotalPages))
        {
            totalPages = embeddedTotalPages;
        }

        return new WorkshopPage(items.Values.ToArray(), currentPage, totalPages, requestUri);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static TagFilterPlan CreateTagFilterPlan(WorkshopQuery query)
    {
        var selectedTypes = (query.Types ?? [])
            .Where(type => type != WallpaperType.Any)
            .Distinct()
            .ToArray();
        var selectedAgeRatings = (query.AgeRatings ?? [AgeRating.Everyone])
            .Distinct()
            .ToArray();
        string[][] tagGroups =
        [
            selectedTypes.Length == SelectableWallpaperTypeCount
                ? []
                : NormalizeTags(selectedTypes.Select(WorkshopFilterMapping.TypeTag)),
            NormalizeTags(query.Resolutions ?? []),
            NormalizeTags(query.Genres ?? []),
            selectedAgeRatings.Length == AgeRatingCount
                ? []
                : NormalizeTags(selectedAgeRatings.Select(WorkshopFilterMapping.AgeTag))
        ];

        // Steam treats repeated requiredtags[] values as AND. Multi-select facets use OR locally.
        var serverRequiredTags = tagGroups
            .Where(group => group.Length == 1)
            .Select(group => group[0])
            .ToArray();
        var clientAnyTagGroups = tagGroups
            .Where(group => group.Length > 1)
            .Select(group => group.ToHashSet(StringComparer.OrdinalIgnoreCase))
            .ToArray();
        return new TagFilterPlan(serverRequiredTags, clientAnyTagGroups);
    }

    private static string[] NormalizeTags(IEnumerable<string> tags) =>
        tags
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Select(WorkshopFilterMapping.NormalizeTag)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static bool MatchesDeferredTagGroups(
        WallpaperItem item,
        IReadOnlyList<HashSet<string>> clientAnyTagGroups)
    {
        if (clientAnyTagGroups.Count == 0)
        {
            return true;
        }

        var itemTags = item.Tags
            .Select(WorkshopFilterMapping.NormalizeTag)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return clientAnyTagGroups.All(group => group.Overlaps(itemTags));
    }

    private static IReadOnlyList<WallpaperItem> ApplySearchResultOrdering(
        WorkshopQuery query,
        WallpaperItem[] items)
    {
        if (PrepareSearchText(query.SearchText, query.ExactSearch).Length == 0)
        {
            return items;
        }

        return query.Sort switch
        {
            WorkshopSort.MostRecent => items
                .OrderByDescending(item => item.UpdatedAt)
                .ThenByDescending(item => item.PublishedFileId)
                .ToArray(),
            WorkshopSort.MostSubscribed => items
                .OrderByDescending(item => item.LifetimeSubscriptions)
                .ThenByDescending(item => item.UpdatedAt)
                .ThenByDescending(item => item.PublishedFileId)
                .ToArray(),
            _ => items
        };
    }

    private static void Add(ICollection<KeyValuePair<string, string>> parameters, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            parameters.Add(new(key, value.Trim()));
        }
    }

    internal static string PrepareSearchText(string? searchText, bool exactSearch)
    {
        var normalized = searchText?.Trim() ?? "";
        if (!exactSearch || normalized.Length == 0)
        {
            return normalized;
        }

        var phrase = new string(normalized
            .Where(character => character is not '"' and not '“' and not '”')
            .ToArray())
            .Trim();
        return phrase.Length == 0 ? "" : $"\"{phrase}\"";
    }

    private static void AddTag(ICollection<KeyValuePair<string, string>> parameters, string? tag) =>
        Add(parameters, "requiredtags[]", tag);

    private static bool ContainsEmptyResultMarker(string html) =>
        html.Contains("no_items", StringComparison.OrdinalIgnoreCase) ||
        html.Contains("No matching", StringComparison.OrdinalIgnoreCase) ||
        html.Contains("没有符合", StringComparison.OrdinalIgnoreCase) ||
        EmbeddedEmptyResultPattern.IsMatch(html);

    private static bool TryReadId(IElement node, out ulong id)
    {
        id = 0;
        var raw = node.GetAttribute("data-publishedfileid");
        if (ulong.TryParse(raw, out id) && id != 0)
        {
            return true;
        }

        foreach (var link in node.QuerySelectorAll("a[href*='id=']"))
        {
            if (TryReadPublishedFileLink(link, out id))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddSemanticBrowseItems(
        IDocument document,
        IDictionary<ulong, WallpaperItem> items)
    {
        var linksById = new Dictionary<ulong, List<IElement>>();
        foreach (var link in document.QuerySelectorAll("a[href]"))
        {
            if (!TryReadPublishedFileLink(link, out var id))
            {
                continue;
            }

            if (!linksById.TryGetValue(id, out var links))
            {
                links = [];
                linksById[id] = links;
            }

            links.Add(link);
        }

        foreach (var (id, links) in linksById)
        {
            if (items.ContainsKey(id))
            {
                continue;
            }

            var container = FindSemanticItemContainer(links[0], id);
            var preview = links
                .Select(link => link.QuerySelector("img"))
                .FirstOrDefault(image => image is not null) ??
                container?.QuerySelector("img");
            var title = links
                .Select(link => CleanText(link.TextContent))
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            if (string.IsNullOrWhiteSpace(title))
            {
                title = CleanText(preview?.GetAttribute("alt"));
            }

            var authorLink = container?.QuerySelectorAll("a[href]")
                .FirstOrDefault(IsAuthorWorkshopLink);
            var author = NormalizeAuthor(CleanText(authorLink?.TextContent));
            var previewValue = preview?.GetAttribute("src") ?? preview?.GetAttribute("data-src");

            items[id] = new WallpaperItem
            {
                PublishedFileId = id,
                Title = string.IsNullOrWhiteSpace(title) ? "未命名壁纸" : title,
                Author = string.IsNullOrWhiteSpace(author) ? "未知作者" : author,
                PreviewUri = TryUri(previewValue),
                WorkshopUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={id}")
            };
        }
    }

    private static void AddEmbeddedBrowseItems(
        string html,
        IDictionary<ulong, WallpaperItem> items)
    {
        AddIds(PublishedFileLinkPattern.Matches(html), items);
        if (items.Count == 0)
        {
            AddIds(EmbeddedPublishedFileIdPattern.Matches(html), items);
        }
    }

    private static void AddIds(
        MatchCollection matches,
        IDictionary<ulong, WallpaperItem> items)
    {
        foreach (Match match in matches)
        {
            if (!ulong.TryParse(match.Groups["id"].Value, out var id) ||
                id == 0 ||
                items.ContainsKey(id))
            {
                continue;
            }

            items[id] = new WallpaperItem
            {
                PublishedFileId = id,
                Title = "未命名壁纸",
                Author = "未知作者",
                WorkshopUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={id}")
            };
        }
    }

    private static bool TryReadEmbeddedTotalPages(string html, out int totalPages)
    {
        totalPages = 0;
        var match = EmbeddedTotalPagesPattern.Match(html);
        return match.Success &&
               int.TryParse(
                   match.Groups["pages"].Value,
                   NumberStyles.None,
                   CultureInfo.InvariantCulture,
                   out totalPages) &&
               totalPages > 0;
    }

    private static IElement? FindSemanticItemContainer(IElement link, ulong id)
    {
        var fallback = link.ParentElement;
        var candidate = fallback;
        for (var depth = 0; candidate is not null && depth < 10; depth++, candidate = candidate.ParentElement)
        {
            var matchingLinks = candidate.QuerySelectorAll("a[href]")
                .Count(itemLink => TryReadPublishedFileLink(itemLink, out var itemId) && itemId == id);
            var hasImage = candidate.QuerySelector("img") is not null;
            var hasAuthor = candidate.QuerySelectorAll("a[href]").Any(IsAuthorWorkshopLink);
            if (hasImage && (matchingLinks >= 2 || hasAuthor))
            {
                return candidate;
            }
        }

        return fallback;
    }

    private static IEnumerable<int> ReadPageValues(IDocument document)
    {
        foreach (var element in document.QuerySelectorAll(".pagelink, [role='button']"))
        {
            if (TryParsePageNumber(element.TextContent, out var page))
            {
                yield return page;
            }
        }

        foreach (var link in document.QuerySelectorAll("a[href*='p=']"))
        {
            if (TryCreateAbsoluteSteamUri(link.GetAttribute("href"), out var uri) &&
                ParseQuery(uri.Query).TryGetValue("p", out var value) &&
                TryParsePageNumber(value, out var page))
            {
                yield return page;
            }
        }
    }

    private static bool TryParsePageNumber(string? value, out int page)
    {
        var normalized = CleanText(value).Replace(",", "", StringComparison.Ordinal);
        return int.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out page) && page > 0;
    }

    private static bool TryReadPublishedFileLink(IElement link, out ulong id)
    {
        id = 0;
        return TryCreateAbsoluteSteamUri(link.GetAttribute("href"), out var uri) &&
               IsPublishedFilePath(uri.AbsolutePath) &&
               ParseQuery(uri.Query).TryGetValue("id", out var value) &&
               ulong.TryParse(value, out id) &&
               id != 0;
    }

    private static bool TryCreateAbsoluteSteamUri(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) &&
            !Uri.TryCreate(BrowseBaseUri, value, out parsed))
        {
            return false;
        }

        uri = parsed;
        return IsSteamCommunityHost(uri.Host);
    }

    private static bool IsSteamCommunityHost(string host) =>
        host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".steamcommunity.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsPublishedFilePath(string path) =>
        path.Equals("/sharedfiles/filedetails", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/sharedfiles/filedetails/", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/workshop/filedetails", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/workshop/filedetails/", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuthorWorkshopLink(IElement link)
    {
        var href = link.GetAttribute("href");
        return !string.IsNullOrWhiteSpace(href) &&
               href.Contains("/myworkshopfiles/", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeAuthor(string value)
    {
        if (value.StartsWith("by ", StringComparison.OrdinalIgnoreCase))
        {
            return value[3..].Trim();
        }

        var separator = value.IndexOfAny(['：', ':']);
        return separator is >= 0 and < 32 ? value[(separator + 1)..].Trim() : value;
    }

    private static string CleanText(string? value) =>
        WebUtility.HtmlDecode(value ?? "").Trim();

    private static string Text(IElement node, string selector) =>
        WebUtility.HtmlDecode(node.QuerySelector(selector)?.TextContent ?? "").Trim();

    private static string? Attribute(IElement node, string selector, string name) =>
        node.QuerySelector(selector)?.GetAttribute(name);

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            result[WebUtility.UrlDecode(parts[0])] = parts.Length == 2 ? WebUtility.UrlDecode(parts[1]) : "";
        }

        return result;
    }

    internal static Uri? TryUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;

    private sealed record TagFilterPlan(
        string[] ServerRequiredTags,
        HashSet<string>[] ClientAnyTagGroups);

    internal static string StripDescription(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        var document = new HtmlParser().ParseDocument(value);
        return WebUtility.HtmlDecode(document.Body?.TextContent ?? value).Trim();
    }

    private sealed class DetailsEnvelope
    {
        [JsonPropertyName("response")]
        public DetailsResponse? Response { get; init; }
    }

    private sealed class DetailsResponse
    {
        [JsonPropertyName("publishedfiledetails")]
        public Detail[]? Details { get; init; }
    }

    private sealed class Detail
    {
        [JsonPropertyName("publishedfileid")]
        public string? PublishedFileId { get; init; }

        [JsonPropertyName("result")]
        public int Result { get; init; }

        [JsonPropertyName("consumer_app_id")]
        public uint ConsumerAppId { get; init; }

        [JsonPropertyName("hcontent_file")]
        public string? HContentFile { get; init; }

        [JsonPropertyName("title")]
        public string? Title { get; init; }

        [JsonPropertyName("description")]
        public string? Description { get; init; }

        [JsonPropertyName("creator")]
        public string? Creator { get; init; }

        [JsonPropertyName("preview_url")]
        public string? PreviewUrl { get; init; }

        [JsonPropertyName("file_size")]
        public string? FileSize { get; init; }

        [JsonPropertyName("time_updated")]
        public long TimeUpdated { get; init; }

        [JsonPropertyName("lifetime_subscriptions")]
        public ulong LifetimeSubscriptions { get; init; }

        [JsonPropertyName("tags")]
        public DetailTag[]? Tags { get; init; }
    }

    private sealed class DetailTag
    {
        [JsonPropertyName("tag")]
        public string? Tag { get; init; }
    }
}
