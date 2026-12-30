using System.Net;
using System.Text;
using SteamKit2;
using SteamKit2.Internal;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.Tests;

public sealed class WorkshopCatalogTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void EmptyPage_OnlyAllowsAdvancingWhenLocalFiltersHidePossibleMatches(
        bool filtered, bool last, bool canAdvance)
    {
        var page = new WorkshopPage([], 1, null, new Uri("https://example.invalid/"))
        {
            FilteredPageEmpty = filtered, SourceExhausted = last
        };
        Assert.Equal(canAdvance, page.CanContinue);
    }

    [Fact]
    public void BuildBrowseUri_MapsFiltersAndPaging()
    {
        var service = new WorkshopCatalogService(new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException())));

        var uri = service.BuildBrowseUri(new WorkshopQuery(
            SearchText: "neon city",
            Sort: WorkshopSort.Popular,
            TimeRange: WorkshopTimeRange.ThreeMonths,
            Types: [WallpaperType.Video],
            Resolutions: ["3840 x 2160"],
            Genres: ["Cyberpunk"],
            AgeRatings: [AgeRating.Mature],
            Page: 3));

        Assert.Equal("steamcommunity.com", uri.Host);
        Assert.Contains("appid=431960", uri.Query);
        Assert.Contains("browsesort=trend", uri.Query);
        Assert.Contains("days=90", uri.Query);
        Assert.Contains("p=3", uri.Query);
        Assert.Contains("searchtext=neon+city", uri.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("requiredtags%5B%5D=Video", uri.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("3840+x+2160", uri.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("requiredtags%5B%5D=Cyberpunk", uri.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("requiredtags%5B%5D=Mature", uri.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, WebUtility.UrlDecode(uri.Query).Split("requiredtags[]=", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void BuildBrowseUri_WithoutSearchHonorsSelectedSort()
    {
        var service = new WorkshopCatalogService(new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException())));

        var uri = service.BuildBrowseUri(new WorkshopQuery(
            Sort: WorkshopSort.MostRecent,
            AgeRatings: []));

        Assert.Contains("browsesort=mostrecent", uri.Query);
    }

    [Fact]
    public void BuildBrowseUri_SearchWithNonTrendSortUsesRelevantCandidatesAndIgnoresTimeRange()
    {
        var service = new WorkshopCatalogService(new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException())));

        var uri = service.BuildBrowseUri(new WorkshopQuery(
            SearchText: "kurumi",
            Sort: WorkshopSort.MostSubscribed,
            TimeRange: WorkshopTimeRange.Today));

        Assert.Contains("browsesort=textsearch", uri.Query);
        Assert.Contains("days=-1", uri.Query);
    }

    [Fact]
    public void SteamQueryRequest_MapsAllTimeExactSearchAndFacetGroups()
    {
        var request = SteamWorkshopCatalogClient.CreateRequest(new WorkshopQuery(
            SearchText: "狂三",
            ExactSearch: true,
            Sort: WorkshopSort.Popular,
            TimeRange: WorkshopTimeRange.AllTime,
            Types: [WallpaperType.Scene, WallpaperType.Video],
            Resolutions: ["1920 x 1080", "3840 x 2160"],
            Genres: ["Anime"],
            AgeRatings: [AgeRating.Everyone, AgeRating.Questionable, AgeRating.Mature],
            Page: 4));

        Assert.Equal(0U, request.query_type);
        Assert.Equal(4U, request.page);
        Assert.Equal(SteamWorkshopCatalogClient.PageSize, request.numperpage);
        Assert.False(request.ShouldSerializedays());
        Assert.Equal("\"狂三\"", request.search_text);
        Assert.Contains("Anime", request.requiredtags);
        Assert.Equal(2, request.taggroups.Count);
        Assert.Contains(request.taggroups, group => group.tags.SequenceEqual(["Scene", "Video"]));
        Assert.Contains(request.taggroups, group => group.tags.SequenceEqual(["1920 x 1080", "3840 x 2160"]));
        Assert.DoesNotContain(request.requiredtags, tag => tag is "Everyone" or "Questionable" or "Mature");
    }

    [Theory]
    [InlineData(WorkshopTimeRange.Today, 1U)]
    [InlineData(WorkshopTimeRange.Week, 7U)]
    [InlineData(WorkshopTimeRange.ThreeMonths, 90U)]
    [InlineData(WorkshopTimeRange.SixMonths, 180U)]
    [InlineData(WorkshopTimeRange.Year, 365U)]
    public void SteamQueryRequest_MapsPopularTrendRange(WorkshopTimeRange timeRange, uint expectedDays)
    {
        var request = SteamWorkshopCatalogClient.CreateRequest(new WorkshopQuery(
            Sort: WorkshopSort.Popular,
            TimeRange: timeRange,
            AgeRatings: []));

        Assert.Equal(3U, request.query_type);
        Assert.Equal(expectedDays, request.days);
        Assert.True(request.ShouldSerializedays());
    }

    [Theory]
    [InlineData(WorkshopSort.MostRecent, 1U)]
    [InlineData(WorkshopSort.MostSubscribed, 12U)]
    public void SteamQueryRequest_MapsNonTrendSortAndOmitsDays(WorkshopSort sort, uint expectedQueryType)
    {
        var request = SteamWorkshopCatalogClient.CreateRequest(new WorkshopQuery(
            SearchText: "kurumi",
            Sort: sort,
            TimeRange: WorkshopTimeRange.Today,
            AgeRatings: []));

        Assert.Equal(expectedQueryType, request.query_type);
        Assert.False(request.ShouldSerializedays());
    }

    [Fact]
    public async Task BrowseAsync_HtmlMultiSelectMarksClientFilteringAndOmitsExactPages()
    {
        const string html = """
        <html><body>
          <div class="workshopItem" data-publishedfileid="10"><div class="workshopItemTitle">scene</div></div>
          <a class="pagelink">8</a>
        </body></html>
        """;
        const string json = """
        {"response":{"publishedfiledetails":[{
          "publishedfileid":"10","result":1,"consumer_app_id":431960,
          "hcontent_file":"100","title":"scene","tags":[{"tag":"Scene"}]
        }]}}
        """;
        var handler = new StubHttpHandler(request => request.Method == HttpMethod.Get ? Html(html) : Json(json));
        var service = new WorkshopCatalogService(new HttpClient(handler));

        var page = await service.BrowseAsync(new WorkshopQuery(
            Types: [WallpaperType.Scene, WallpaperType.Video],
            AgeRatings: []));

        Assert.True(page.ClientFiltered);
        Assert.False(page.ServerFiltered);
        Assert.Null(page.TotalPages);
    }

    [Fact]
    public async Task BrowseAsync_UsesSteamProtocolResultWhenAvailable()
    {
        var expected = new WorkshopPage(
            [new WallpaperItem { PublishedFileId = 42, Title = "protocol" }],
            1,
            2,
            new Uri("https://example.invalid/protocol"));
        var protocolClient = new StubProtocolCatalogClient(expected);
        var service = new WorkshopCatalogService(
            new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException("HTTP fallback should not run."))),
            protocolClient);

        var actual = await service.BrowseAsync(new WorkshopQuery(SearchText: "query"));

        Assert.Same(expected, actual);
        Assert.Equal(1, protocolClient.CallCount);
    }

    [Fact]
    public void SteamQueryResult_MapsDownloadMetadataAndFiltersInvalidItems()
    {
        var valid = new PublishedFileDetails
        {
            result = (uint)EResult.OK,
            publishedfileid = 42,
            creator = 76561198000000000,
            consumer_appid = 431960,
            hcontent_file = 99,
            title = "mapped",
            file_description = "<b>plain</b>",
            preview_url = "https://images.example/preview.jpg",
            file_size = 2048,
            lifetime_subscriptions = 123,
            time_updated = 1700000000
        };
        valid.tags.Add(new PublishedFileDetails.Tag { tag = "Video" });
        var wrongApp = new PublishedFileDetails
        {
            result = (uint)EResult.OK,
            publishedfileid = 43,
            consumer_appid = 999
        };

        var items = SteamWorkshopCatalogClient.MapItems([valid, wrongApp]);

        var item = Assert.Single(items);
        Assert.Equal(42UL, item.PublishedFileId);
        Assert.Equal(99UL, item.HContentFile);
        Assert.Equal("mapped", item.Title);
        Assert.Equal("plain", item.Description);
        Assert.Equal(["Video"], item.Tags);
        Assert.Equal(123UL, item.LifetimeSubscriptions);
    }

    [Fact]
    public void SteamQueryResult_UsesAdditionalPreviewWhenPrimaryUrlsAreMissing()
    {
        var detail = new PublishedFileDetails
        {
            result = (uint)EResult.OK,
            publishedfileid = 42,
            consumer_appid = 431960,
            title = "additional preview"
        };
        detail.previews.Add(new PublishedFileDetails.Preview
        {
            url = "https://images.example/additional.gif"
        });

        var item = Assert.Single(SteamWorkshopCatalogClient.MapItems([detail]));

        Assert.Equal(new Uri("https://images.example/additional.gif"), item.PreviewUri);
    }

    [Fact]
    public async Task BrowseAsync_PreservesHtmlPreviewWhenDetailsOmitPreviewUrl()
    {
        const string html = """
        <html><body>
          <div class="workshopItem" data-publishedfileid="10">
            <div class="workshopItemTitle">preview fallback</div>
            <img src="https://images.example/from-page.jpg">
          </div>
        </body></html>
        """;
        const string json = """
        {"response":{"publishedfiledetails":[{
          "publishedfileid":"10","result":1,"consumer_app_id":431960,
          "hcontent_file":"100","title":"preview fallback"
        }]}}
        """;
        var handler = new StubHttpHandler(request => request.Method == HttpMethod.Get ? Html(html) : Json(json));
        var service = new WorkshopCatalogService(new HttpClient(handler));

        var page = await service.BrowseAsync(new WorkshopQuery());

        Assert.Equal(new Uri("https://images.example/from-page.jpg"), Assert.Single(page.Items).PreviewUri);
    }

    [Theory]
    [InlineData(WorkshopSort.MostRecent, 12UL, 11UL, 10UL)]
    [InlineData(WorkshopSort.MostSubscribed, 11UL, 10UL, 12UL)]
    public async Task BrowseAsync_SearchReordersRelevantCandidates(
        WorkshopSort sort,
        ulong first,
        ulong second,
        ulong third)
    {
        const string html = """
        <html><body>
          <div class="workshopItem" data-publishedfileid="10"><div class="workshopItemTitle">ten</div></div>
          <div class="workshopItem" data-publishedfileid="11"><div class="workshopItemTitle">eleven</div></div>
          <div class="workshopItem" data-publishedfileid="12"><div class="workshopItemTitle">twelve</div></div>
        </body></html>
        """;
        const string json = """
        {
          "response": {
            "publishedfiledetails": [
              {
                "publishedfileid": "10", "result": 1, "consumer_app_id": 431960,
                "hcontent_file": "100", "title": "ten", "time_updated": 100,
                "lifetime_subscriptions": 200
              },
              {
                "publishedfileid": "11", "result": 1, "consumer_app_id": 431960,
                "hcontent_file": "101", "title": "eleven", "time_updated": 200,
                "lifetime_subscriptions": 300
              },
              {
                "publishedfileid": "12", "result": 1, "consumer_app_id": 431960,
                "hcontent_file": "102", "title": "twelve", "time_updated": 300,
                "lifetime_subscriptions": 100
              }
            ]
          }
        }
        """;
        var handler = new StubHttpHandler(request =>
            request.Method == HttpMethod.Get ? Html(html) : Json(json));
        var service = new WorkshopCatalogService(new HttpClient(handler));

        var page = await service.BrowseAsync(new WorkshopQuery(
            SearchText: "query",
            Sort: sort,
            AgeRatings: []));

        Assert.Equal([first, second, third], page.Items.Select(item => item.PublishedFileId));
    }

    [Fact]
    public void BuildBrowseUri_MultiSelectFacetsAvoidImpossibleSteamAndFilters()
    {
        var service = new WorkshopCatalogService(new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException())));

        var uri = service.BuildBrowseUri(new WorkshopQuery(
            Types: [WallpaperType.Video, WallpaperType.Scene],
            Resolutions: ["1920 x 1080", "3840 x 2160"],
            Genres: ["Anime", "Cyberpunk"],
            AgeRatings: [AgeRating.Everyone, AgeRating.Mature]));

        var decodedQuery = WebUtility.UrlDecode(uri.Query);
        Assert.DoesNotContain("requiredtags[]=", decodedQuery, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Video", decodedQuery, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Scene", decodedQuery, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BrowseAsync_MultiSelectTypesMatchAnyTypeAndAllAgeRatingsDoNotFilter()
    {
        const string html = """
        <html><body>
          <div class="workshopItem" data-publishedfileid="10"><div class="workshopItemTitle">scene</div></div>
          <div class="workshopItem" data-publishedfileid="11"><div class="workshopItemTitle">video</div></div>
          <div class="workshopItem" data-publishedfileid="12"><div class="workshopItemTitle">web</div></div>
        </body></html>
        """;
        const string json = """
        {
          "response": {
            "publishedfiledetails": [
              {
                "publishedfileid": "10", "result": 1, "consumer_app_id": 431960,
                "hcontent_file": "100", "title": "scene", "tags": [{"tag":"Scene"}]
              },
              {
                "publishedfileid": "11", "result": 1, "consumer_app_id": 431960,
                "hcontent_file": "101", "title": "video", "tags": [{"tag":"Video"}]
              },
              {
                "publishedfileid": "12", "result": 1, "consumer_app_id": 431960,
                "hcontent_file": "102", "title": "web", "tags": [{"tag":"Web"}]
              }
            ]
          }
        }
        """;
        Uri? browseUri = null;
        var handler = new StubHttpHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                browseUri = request.RequestUri;
                return Html(html);
            }

            return Json(json);
        });
        var service = new WorkshopCatalogService(new HttpClient(handler));

        var page = await service.BrowseAsync(new WorkshopQuery(
            Types: [WallpaperType.Scene, WallpaperType.Video],
            AgeRatings: [AgeRating.Everyone, AgeRating.Questionable, AgeRating.Mature]));

        Assert.NotNull(browseUri);
        Assert.DoesNotContain("Scene", WebUtility.UrlDecode(browseUri.Query), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Video", WebUtility.UrlDecode(browseUri.Query), StringComparison.OrdinalIgnoreCase);
        Assert.Equal([10UL, 11UL], page.Items.Select(item => item.PublishedFileId));
    }

    [Theory]
    [InlineData("铃兰")]
    [InlineData("\"铃兰\"")]
    [InlineData("“铃兰”")]
    public void BuildBrowseUri_ExactSearchWrapsOneNormalizedPhrase(string searchText)
    {
        var service = new WorkshopCatalogService(new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException())));

        var uri = service.BuildBrowseUri(new WorkshopQuery(
            SearchText: searchText,
            ExactSearch: true));

        Assert.Contains("searchtext=\"铃兰\"", WebUtility.UrlDecode(uri.Query));
    }

    [Fact]
    public void BuildBrowseUri_ExactSearchOmitsEmptyPhrase()
    {
        var service = new WorkshopCatalogService(new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException())));

        var uri = service.BuildBrowseUri(new WorkshopQuery(
            SearchText: "  \"\"  ",
            ExactSearch: true));

        Assert.DoesNotContain("searchtext=", uri.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("3782754696", 3782754696UL)]
    [InlineData("https://steamcommunity.com/sharedfiles/filedetails/?id=3782754696", 3782754696UL)]
    [InlineData("https://steamcommunity.com/workshop/filedetails/?id=1234567890&searchtext=x", 1234567890UL)]
    public void TryParsePublishedFileId_AcceptsIdAndSteamLinks(string input, ulong expected)
    {
        var service = new WorkshopCatalogService(new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException())));

        Assert.True(service.TryParsePublishedFileId(input, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("https://example.com/?id=3782754696")]
    [InlineData("https://evilsteamcommunity.com/sharedfiles/filedetails/?id=3782754696")]
    [InlineData("https://steamcommunity.com/discussions/?id=3782754696")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://steamcommunity.com/sharedfiles/filedetails/?id=123")]
    [InlineData("https://user@steamcommunity.com/sharedfiles/filedetails/?id=123")]
    public void TryParsePublishedFileId_RejectsInvalidInput(string input)
    {
        var service = new WorkshopCatalogService(new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException())));

        Assert.False(service.TryParsePublishedFileId(input, out _));
    }

    [Fact]
    public void ParseBrowseHtml_ReadsModernSsrItemsWithoutCssClassNames()
    {
        var html = ReadFixture("workshop-page-modern.html");
        var uri = new Uri("https://steamcommunity.com/workshop/browse/?appid=431960&p=1");

        var page = WorkshopCatalogService.ParseBrowseHtml(html, uri, 1);

        Assert.Equal(2, page.Items.Count);
        Assert.Equal(1000, page.TotalPages);
        Assert.Equal(3782754696UL, page.Items[0].PublishedFileId);
        Assert.Equal("现代壁纸", page.Items[0].Title);
        Assert.Equal("现代作者", page.Items[0].Author);
        Assert.Equal(new Uri("https://images.example/modern.jpg"), page.Items[0].PreviewUri);
        Assert.Equal("Relative link item", page.Items[1].Title);
    }

    [Fact]
    public void ParseBrowseHtml_ReadsItemsAndPagination()
    {
        var html = ReadFixture("workshop-page.html");
        var uri = new Uri("https://steamcommunity.com/workshop/browse/?appid=431960&p=1");

        var page = WorkshopCatalogService.ParseBrowseHtml(html, uri, 1);

        Assert.Equal(2, page.Items.Count);
        Assert.Equal(8, page.TotalPages);
        Assert.Equal(3782754696UL, page.Items[0].PublishedFileId);
        Assert.Equal("霓虹城市", page.Items[0].Title);
        Assert.Equal("测试作者", page.Items[0].Author);
        Assert.Equal(new Uri("https://images.example/one.jpg"), page.Items[0].PreviewUri);
    }

    [Fact]
    public void ParseBrowseHtml_FallsBackToEmbeddedSsrData()
    {
        const string html = """
        <html><body><script>
        window.payload="{\\\"total_pages\\\":42,\\\"results\\\":[{\\\"publishedfileid\\\":\\\"123456\\\"},{\\\"publishedfileid\\\":\\\"789012\\\"}]}";
        </script></body></html>
        """;
        var uri = new Uri("https://steamcommunity.com/workshop/browse/?appid=431960&p=1");

        var page = WorkshopCatalogService.ParseBrowseHtml(html, uri, 1);

        Assert.Equal([123456UL, 789012UL], page.Items.Select(item => item.PublishedFileId));
        Assert.Equal(42, page.TotalPages);
    }

    [Fact]
    public async Task BrowseAsync_RecognizesEmbeddedEmptyResult()
    {
        const string html = """
        <html><body><script>window.payload="{\\\"total_count\\\":0,\\\"results\\\":[]}";</script></body></html>
        """;
        var service = new WorkshopCatalogService(new HttpClient(new StubHttpHandler(_ => Html(html))));

        var page = await service.BrowseAsync(new WorkshopQuery());

        Assert.Empty(page.Items);
        Assert.False(page.CanContinue);
    }

    [Fact]
    public async Task BrowseAsync_WhenStructureChanges_ReturnsActionableFallbackError()
    {
        var handler = new StubHttpHandler(_ => Html(ReadFixture("workshop-page-changed.html")));
        var service = new WorkshopCatalogService(new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<WorkshopCatalogException>(() =>
            service.BrowseAsync(new WorkshopQuery()));

        Assert.Equal(WorkshopCatalogError.PageStructureChanged, exception.Error);
        Assert.Contains("链接", exception.Message);
    }

    [Fact]
    public async Task GetDetailsAsync_FiltersWrongAppAndPrivateItemsButKeepsEmptyContentMetadata()
    {
        const string json = """
        {
          "response": {
            "publishedfiledetails": [
              {
                "publishedfileid": "10", "result": 1, "consumer_app_id": 431960,
                "hcontent_file": "99", "title": "ok", "description": "<b>plain</b>",
                "creator": "7656119", "preview_url": "https://images.example/a.jpg",
                "file_size": "2048", "time_updated": 1700000000,
                "tags": [{"tag":"Video"}]
              },
              {
                "publishedfileid": "11", "result": 1, "consumer_app_id": 999,
                "hcontent_file": "100", "title": "wrong app"
              },
              {
                "publishedfileid": "12", "result": 9, "consumer_app_id": 431960,
                "hcontent_file": "101", "title": "private"
              },
              {
                "publishedfileid": "13", "result": 1, "consumer_app_id": 431960,
                "hcontent_file": "", "title": "metadata only", "file_size": "0"
              }
            ]
          }
        }
        """;
        var handler = new StubHttpHandler(request =>
            request.Method == HttpMethod.Post ? Json(json) : throw new InvalidOperationException());
        var service = new WorkshopCatalogService(new HttpClient(handler));

        var items = await service.GetDetailsAsync([10, 11, 12, 13]);

        Assert.Equal(2, items.Count);
        Assert.Equal(99UL, items.Single(item => item.PublishedFileId == 10).HContentFile);
        Assert.Equal("plain", items.Single(item => item.PublishedFileId == 10).Description);
        Assert.False(items.Single(item => item.PublishedFileId == 13).IsDownloadable);
    }

    [Fact]
    public async Task Details_IgnoresUnrequestedAndDuplicateItems()
    {
        using var http = new HttpClient(new StubHttpHandler(_ => Json("""
            {"response":{"publishedfiledetails":[
                {"publishedfileid":"1","result":1,"consumer_app_id":431960},
                {"publishedfileid":"2","result":1,"consumer_app_id":431960,"time_updated":999999999999},
                {"publishedfileid":"2","result":1,"consumer_app_id":431960}
            ]}}
            """)));
        var service = new WorkshopCatalogService(http);
        Assert.Equal(2UL, Assert.Single(await service.GetDetailsAsync([2])).PublishedFileId);
    }

    [Fact]
    public async Task Catalog_DoesNotTranslateUserCancellationIntoNetworkErrors()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var http = new HttpClient(new StubHttpHandler(_ => throw new TaskCanceledException()));
        var service = new WorkshopCatalogService(http);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetDetailsAsync([2], cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.BrowseAsync(new WorkshopQuery(), cancelled.Token));
    }

    private static string ReadFixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(html, Encoding.UTF8, "text/html")
    };

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(responseFactory(request));
    }

    private sealed class StubProtocolCatalogClient(WorkshopPage? page) : IWorkshopProtocolCatalogClient
    {
        public int CallCount { get; private set; }

        public Task<WorkshopPage?> TryBrowseAsync(
            WorkshopQuery query,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(page);
        }
    }
}
