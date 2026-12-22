using Bunit;
using Flurl.Http.Testing;
using Showlist2026.Entities;
using Showlist2026.Models;
using Showlist2026.Services;
using Showlist2026.Tests.TestInfrastructure;
using Showlist2026.Web.Components.Pages;
using Showlist2026.Web.Components.Shared;
using Xunit;

namespace Showlist2026.Tests.Services;

/// <summary>Regression tests for the December 2026 full-code review (services).</summary>
public class BugFixRegressionRound4Tests : IDisposable
{
    private readonly string _tempRoot = Directory.CreateTempSubdirectory("showlist-r4-").FullName;

    public void Dispose() => Directory.Delete(_tempRoot, true);

    private string NewFile(string relative, int size = 1024)
    {
        var path = Path.Combine(_tempRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    [Theory]
    [InlineData("Show.Name.S03 - E02.mkv", 3, 2)]
    [InlineData("Show.Name.E05.H.264.mkv", 1, 5)]
    [InlineData("Show.Name.Part.2.x.265.mkv", 1, 2)]
    [InlineData("Show.Name.264.mkv", 2, 64)]
    public void Parser_ReadsTheRealMarker(string file, long season, long episode) =>
        Assert.Equal((season, episode), EpisodeNameParser.ParseFirst(file));

    [Fact]
    public void Parser_DoesNotReadLettersInsideAWord() => Assert.Null(EpisodeNameParser.ParseFirst("Se7en.mkv"));

    [Fact]
    public async Task ShowDownloadedJob_MarksEveryEpisodeInAMultiEpisodeFile()
    {
        using var db = new TestDb();
        var tvDir = Path.Combine(_tempRoot, "tv");
        NewFile(@"tv/My Show/Season 1/My.Show.S01E01E02.mkv");
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("My Show", wanted: true);
            for (int i = 1; i <= 3; i++) TestData.NewEpisode(show, 1, i);
            ctx.Shows.Add(show);
            ctx.TVDirectories.Add(new TVDirectories { Name = tvDir, DaysToScan = 5, MinFileSize = 0 });
            ctx.SaveChanges();
        }

        var notifications = new FakeNotificationService();
        using (var ctx = db.CreateContext())
            Assert.True(await TestFactory.CreateBackgroundService(ctx, notifications: notifications).ShowDownloadedJob());

        using var verify = db.CreateContext();
        Assert.Equal(new long?[] { 1, 2 }, verify.Episodes.Where(e => e.Watched).OrderBy(e => e.number).Select(e => e.number));
    }

    [Fact]
    public async Task FullScan_AppliesTheAliasOffset_ToEveryEpisodeInTheFile()
    {
        using var db = new TestDb();
        NewFile(@"tv/Old Show/Season 3/Old.Show.S03E01E02.mkv");
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("New Show", wanted: true);
            TestData.NewEpisode(show, 1, 1);
            TestData.NewEpisode(show, 1, 2);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            ctx.ShowFolderAliases.Add(new ShowFolderAlias { ShowId = show.Id, AliasName = "Old Show", SeasonOffset = 2 });
            ctx.SaveChanges();
        }

        using (var ctx = db.CreateContext())
            Assert.True(await TestFactory.CreateBackgroundService(ctx).ScanDirectoryFull(Path.Combine(_tempRoot, "tv")));

        using var verify = db.CreateContext();
        Assert.Equal(2, verify.Episodes.Count(e => e.Watched));
    }

    [Fact]
    public async Task FriendCopy_LeavesNoPartialFile()
    {
        using var db = new TestDb();
        NewFile(@"tv/My Show/Season 1/My.Show.S01E01.mkv");
        var friendDir = Path.Combine(_tempRoot, "friend");
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("My Show", wanted: true);
            TestData.NewEpisode(show, 1, 1);
            var friend = new Friend { Name = "A", FolderPath = friendDir };
            ctx.AddRange(show, friend, new TVDirectories { Name = Path.Combine(_tempRoot, "tv"), DaysToScan = 5, MinFileSize = 0 });
            ctx.SaveChanges();
            ctx.FriendShows.Add(new FriendShow { FriendId = friend.Id, ShowId = show.Id });
            ctx.SaveChanges();
        }
        // What an interrupted earlier copy leaves behind.
        NewFile(@"friend/My Show/Season 1/My.Show.S01E01.mkv.partial", 10);

        using (var ctx = db.CreateContext())
            Assert.True(await TestFactory.CreateBackgroundService(ctx).ShowDownloadedJob());

        var copied = new FileInfo(Assert.Single(Directory.GetFiles(friendDir, "*", SearchOption.AllDirectories)));
        Assert.Equal("My.Show.S01E01.mkv", copied.Name);
        Assert.Equal(1024, copied.Length);
        using var verify = db.CreateContext();
        Assert.Single(verify.FriendCopies);
    }

    [Fact]
    public async Task RefreshShows_WaitsOutARateLimit_InsteadOfSkippingTheShow()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith("slow down", 429);
        httpTest.RespondWithJson(new { id = 7, name = "Fresh", updated = 5 });
        httpTest.RespondWithJson(new[] { new { id = 70, name = "Ep", season = 1, number = 1, airdate = "2024-01-02" } });

        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Stale", showid: 7);
            show.needsupdate = true;
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }
        using (var ctx = db.CreateContext())
            Assert.True(await TestFactory.CreateBackgroundService(ctx).RefreshShows());

        using var verify = db.CreateContext();
        var after = Assert.Single(verify.Shows);
        Assert.Equal("Fresh", after.name);
        Assert.False(after.needsupdate);
    }

    [Fact]
    public async Task RefreshShows_RefreshesEveryShow_AcrossSeveralChunks()
    {
        using var httpTest = new HttpTest();
        httpTest.ForCallsTo("*/episodes*").RespondWithJson(new[] { new { id = 1, name = "Ep", season = 1, number = 1 } });
        httpTest.ForCallsTo("*/shows/*").RespondWithJson(
            new { id = 7, name = "Fresh", updated = 5, genres = new[] { "Drama" }, language = "English", type = "Scripted" });

        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            for (int i = 1; i <= 60; i++)
            {
                var show = TestData.NewShow("Stale", showid: i);
                show.needsupdate = true;
                ctx.Shows.Add(show);
            }
            ctx.SaveChanges();
        }
        using (var ctx = db.CreateContext())
        {
            Assert.True(await TestFactory.CreateBackgroundService(ctx).RefreshShows());
            Assert.DoesNotContain(ctx.ChangeTracker.Entries(), e => e.Entity is Show or Episode);
        }

        using var verify = db.CreateContext();
        Assert.Equal(60, verify.Shows.Count(s => !s.needsupdate && s.name == "Fresh"));
        Assert.Equal(60, verify.Episodes.Count(e => e.show != null));
        Assert.Equal(60, verify.Genres.Count(g => g.show != null));
        // Lookup rows must be shared between chunks, not duplicated.
        Assert.Single(verify.GenreTexts);
        Assert.Single(verify.Languages);
        Assert.Single(verify.Types);
        Assert.Single(verify.Networks);
    }

    [Theory]
    [InlineData(404, true)]  // past the last page
    [InlineData(500, false)] // TVMaze broken: not a success
    public async Task RefreshShowPage_ReportsAnUnfetchablePage(int status, bool expected)
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith("x", status);
        using var db = new TestDb();
        using var ctx = db.CreateContext();

        Assert.Equal(expected, await TestFactory.CreateBackgroundService(ctx).RefreshShowPage(0, 0));
    }

    [Fact]
    public void GetEstimatedPageMax_WorksOnAnEmptyDatabase()
    {
        using var db = new TestDb();
        using var ctx = db.CreateContext();
        Assert.Equal(1, TestFactory.CreateBackgroundService(ctx).GetEstimatedPageMax());
    }

    [Fact]
    public void TonightsEpisodes_ReturnsTodaysEpisodes_ButNotYesterdaysOrTomorrows()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Wanted", wanted: true);
            var noon = new DateTimeOffset(DateTime.Now.Date.AddHours(12));
            TestData.NewEpisode(show, 2, 1, noon.AddDays(-1));
            TestData.NewEpisode(show, 2, 2, noon);
            TestData.NewEpisode(show, 2, 3, noon.AddDays(1));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        Assert.Equal(2, Assert.Single(TestFactory.CreateAppService(db).TonightsEpisodes()).ep.number);
    }

    [Fact]
    public void AiringAroundNow_LeavesOutGivenUpEpisodes()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Wanted", wanted: true);
            TestData.NewEpisode(show, 2, 1, DateTimeOffset.UtcNow.AddDays(-10), givenUp: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }
        var service = TestFactory.CreateAppService(db);

        Assert.Empty(service.AiringAroundNowForUser());
        Assert.Single(service.AiringAroundNowForUser(includeWatched: true));
    }

    [Fact]
    public void ComingSoon_IncludesTheYearInTheMiddleOfTheWindow()
    {
        // From any date, a two-year window has a whole year between its end years.
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            ctx.Shows.Add(TestData.NewShow("Middle", premiered: $"{DateTime.UtcNow.Year + 1}-06-15"));
            ctx.SaveChanges();
        }

        Assert.Single(TestFactory.CreateAppService(db).ComingSoonForUser(0, 731));
    }

    [Fact]
    public void DownloadProgress_DoesNotCountGivenUpEpisodesAsMissing()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Wanted", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-9), watched: true);
            TestData.NewEpisode(show, 1, 2, DateTimeOffset.UtcNow.AddDays(-8), givenUp: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        var progress = Assert.Single(TestFactory.CreateAppService(db).GetDownloadProgress());
        Assert.Equal(100, progress.PercentComplete);
        Assert.Empty(progress.MissingEpisodes);
    }

    [Fact]
    public void Dedupe_And_Storage_CountAFileOnce_WhenItsDirectoryIsConfiguredTwice()
    {
        using var db = new TestDb();
        var tvDir = Path.Combine(_tempRoot, "tv");
        NewFile(@"tv/My Show/Season 1/My.Show.S01E01.mkv");
        using (var ctx = db.CreateContext())
        {
            ctx.TVDirectories.AddRange(
                new TVDirectories { Name = tvDir, DaysToScan = 5, Filter = "*.mkv" },
                new TVDirectories { Name = tvDir + Path.DirectorySeparatorChar, DaysToScan = 5, Filter = "*.*" },
                new TVDirectories { Name = Path.Combine(tvDir, "My Show"), DaysToScan = 5 });
            ctx.SaveChanges();
        }
        var service = TestFactory.CreateAppService(db);

        Assert.Empty(service.FindDuplicateEpisodeFiles());
        Assert.Equal(1024, service.GetStorageDashboard().Shows.Single(s => s.FolderName == "My Show").SizeBytes);
    }

    [Fact]
    public void Newznab_MatchesYearSeasons_AndSurfacesApiErrors()
    {
        using var db = new TestDb();
        var service = TestFactory.CreateAppService(db);
        var eps = new List<Episode> { new() { season = 2026, number = 105 } };
        var summary = new NzbSiteCrawlSummary();

        Assert.Single(service.ParseNewznabResponse(
            "<rss><channel><item><title>Talk.Show.S2026E105.720p</title></item></channel></rss>", "Site", "http://x", eps, summary));
        Assert.Empty(summary.Errors);

        service.ParseNewznabResponse("<error code=\"100\" description=\"Incorrect user credentials\"/>", "Site", "http://x", eps, summary);
        Assert.Contains("Incorrect user credentials", Assert.Single(summary.Errors));
    }

    [Fact]
    public void DefaultFolderName_HasNoCharactersWindowsRejects() =>
        Assert.Equal("MASH", TestData.NewShow("M*A*S*H").DefaultFolderName);
}

/// <summary>Regression tests for the December 2026 full-code review (pages).</summary>
public class BugFixRegressionRound4PageTests : BlazorTestBase
{
    [Fact]
    public void AiringAroundNow_Loads_WhenTheOnlyDayListedIsTodayWithTwoEpisodes()
    {
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Wanted", wanted: true);
            var noon = new DateTimeOffset(DateTime.Now.Date.AddHours(12));
            TestData.NewEpisode(show, 2, 1, noon);
            TestData.NewEpisode(show, 2, 2, noon);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        var cut = Render<AiringAroundNow>();

        Assert.StartsWith(DateTime.Now.ToString("dd"), Assert.Single(cut.FindAll("button.nav-link")).TextContent.Trim());
        // "#" resolves against <base href="/">, so clicking the episode name went to the home page.
        Assert.Empty(cut.FindAll("a[href='#']"));
    }

    [Fact]
    public void ShowDetail_NextEpisode_IsTheSoonest_NotTheLatestSeasonsPremiere()
    {
        int id;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Show");
            TestData.NewEpisode(show, 1, 9, DateTimeOffset.UtcNow.AddDays(3), name: "Tom & Jerry");
            TestData.NewEpisode(show, 2, 1, DateTimeOffset.UtcNow.AddDays(200), name: "Far Off");
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            id = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(x => x.ShowId, id));

        // Encoded once, not "&amp;amp;".
        Assert.Equal("Tom & Jerry", cut.Find("div.row.bg-light .col-3").TextContent);
    }

    [Fact]
    public void FolderNameModal_KeepsTypedText_WhenTheParentRerenders()
    {
        var show = TestData.NewShow("Show");
        show.Id = 5;
        var cut = Render<FolderNameModal>(p => p.Add(x => x.Show, show));
        cut.Find("input").Change("My Folder");

        cut.Render(p => p.Add(x => x.Show, show));

        Assert.Equal("My Folder", cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public void Calendar_SwitchingToMonth_ShowsTheMonthOfTheWeekPagedTo()
    {
        var cut = Render<Calendar>();
        for (int i = 0; i < 10; i++) cut.Find("i.fa-chevron-right").ParentElement!.Click();
        cut.FindAll("button").Single(b => b.TextContent == "Month").Click();

        Assert.Equal(DateTime.Now.AddDays(70).ToString("MMMM yyyy"), cut.Find("h4").TextContent.Trim());
    }
}
