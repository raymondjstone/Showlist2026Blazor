using Flurl.Http.Testing;
using Microsoft.EntityFrameworkCore;
using Showlist2026.Entities;
using Showlist2026.Models;
using Showlist2026.Tests.TestInfrastructure;
using Xunit;

namespace Showlist2026.Tests.Services;

/// <summary>Regression tests for bugs found in the December 2026 bug sweep.</summary>
public class BugFixRegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public BugFixRegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "Showlist2026BugFix_" + Guid.NewGuid());
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort cleanup */ }
    }

    private static object ShowJson(string[] genres, object? webChannel = null) => new
    {
        id = 555,
        name = "Refreshed",
        status = "Running",
        updated = 1700000000,
        weight = 0,
        network = new { id = 9, name = "HBO", country = new { name = "United States", code = "US", timezone = "America/New_York" } },
        webChannel,
        genres,
        type = "Scripted",
        language = "English",
    };

    private static int SeedShowWithGenres(TestDb db, params string[] genres)
    {
        using var ctx = db.CreateContext();
        var show = TestData.NewShow("Old", showid: 555);
        show.page = 0;
        show.needsupdate = true;
        show.Genres = genres.Select(g => new Genre { genretext = new GenreText { genre = g }, show = show }).ToList();
        ctx.Shows.Add(show);
        ctx.SaveChanges();
        return show.Id;
    }

    private static List<string> GenresOf(TestDb db, int showId)
    {
        using var verify = db.CreateContext();
        return verify.Genres.Include(g => g.genretext)
            .Where(g => g.show != null && g.show.Id == showId)
            .Select(g => g.genretext!.genre!)
            .OrderBy(g => g)
            .ToList();
    }

    [Fact]
    public async Task RefreshShowPage_KeepsUnchangedGenres_AndDropsRemovedOnes()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWithJson(new[] { ShowJson(new[] { "Drama" }) });
        httpTest.RespondWithJson(Array.Empty<object>());

        using var db = new TestDb();
        var showId = SeedShowWithGenres(db, "Drama", "Comedy");

        using (var ctx = db.CreateContext())
            Assert.True(await TestFactory.CreateBackgroundService(ctx).RefreshShowPage(0, 0));

        Assert.Equal(new[] { "Drama" }, GenresOf(db, showId));
    }

    private static int GenreRowId(TestDb db, int showId, string genre)
    {
        using var verify = db.CreateContext();
        return verify.Genres.Include(g => g.genretext)
            .Single(g => g.show != null && g.show.Id == showId && g.genretext!.genre == genre).Id;
    }

    [Theory]
    [InlineData(true)]  // RefreshShowPage
    [InlineData(false)] // RefreshShows
    public async Task Refresh_ReusesTheShowsExistingGenreRow_AndIgnoresADuplicatedGenre(bool viaPage)
    {
        using var httpTest = new HttpTest();
        var json = ShowJson(new[] { "Drama", "Drama", "Comedy" });
        if (viaPage) httpTest.RespondWithJson(new[] { json });
        else { httpTest.RespondWithJson(json); httpTest.RespondWithJson(Array.Empty<object>()); }

        using var db = new TestDb();
        var showId = SeedShowWithGenres(db, "Drama");
        var dramaRowId = GenreRowId(db, showId, "Drama");

        using (var ctx = db.CreateContext())
        {
            var service = TestFactory.CreateBackgroundService(ctx);
            Assert.True(viaPage ? await service.RefreshShowPage(0, 0) : await service.RefreshShows());
        }

        Assert.Equal(new[] { "Comedy", "Drama" }, GenresOf(db, showId));
        Assert.Equal(dramaRowId, GenreRowId(db, showId, "Drama"));
    }

    [Fact]
    public async Task RefreshShows_KeepsUnchangedGenres_AndDropsRemovedOnes()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWithJson(ShowJson(new[] { "Drama" }));
        httpTest.RespondWithJson(Array.Empty<object>());

        using var db = new TestDb();
        var showId = SeedShowWithGenres(db, "Drama", "Comedy");

        using (var ctx = db.CreateContext())
            Assert.True(await TestFactory.CreateBackgroundService(ctx).RefreshShows());

        Assert.Equal(new[] { "Drama" }, GenresOf(db, showId));
    }

    [Fact]
    public async Task RefreshShowEpisodes_DeletesCulledEpisodeRow_AndUnlinksItsTouchFile()
    {
        using var httpTest = new HttpTest();
        // TVMaze now lists a different episode (S01E02); S01E01 is gone. (An empty list is
        // treated as a glitch and culls nothing - see RefreshShowEpisodes_EmptyResponse_*.)
        httpTest.RespondWithJson(new[] { new { id = 2, name = "Two", season = 1, number = 2 } });

        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("S", showid: 556);
            var ep = TestData.NewEpisode(show, 1, 1, episodeid: 1, watched: true);
            ctx.Shows.Add(show);
            ctx.TouchFiles.Add(new TouchFile { Name = "s.s01e01.mkv", FileDate = DateTime.UtcNow, Episode = ep });
            ctx.SaveChanges();
        }

        using (var ctx = db.CreateContext())
        {
            var show = ctx.Shows.Include(s => s.Episodes).Single(s => s.showid == 556);
            Assert.True(await TestFactory.CreateBackgroundService(ctx).RefreshShowEpisodes(show));
            ctx.SaveChanges();
        }

        using var verify = db.CreateContext();
        Assert.DoesNotContain(verify.Episodes, e => e.episodeid == 1);
        var tf = verify.TouchFiles.Include(t => t.Episode).Single();
        Assert.Null(tf.Episode);
    }

    [Fact]
    public async Task RefreshShowEpisodes_EmptyResponse_KeepsExistingEpisodes_AndReportsFailure()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWithJson(Array.Empty<object>());

        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("S", showid: 557);
            TestData.NewEpisode(show, 1, 1, episodeid: 1, watched: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        using (var ctx = db.CreateContext())
        {
            var show = ctx.Shows.Include(s => s.Episodes).Single(s => s.showid == 557);
            Assert.False(await TestFactory.CreateBackgroundService(ctx).RefreshShowEpisodes(show));
            ctx.SaveChanges();
        }

        using var verify = db.CreateContext();
        Assert.True(Assert.Single(verify.Episodes).Watched);
    }

    [Fact]
    public async Task RefreshShowEpisodes_ReplacementIdAtSameSE_InheritsWatchedStateAndTouchFile()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWithJson(new[] { new { id = 50, name = "Re-entered", season = 1, number = 1 } });

        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("S", showid: 558);
            var ep = TestData.NewEpisode(show, 1, 1, episodeid: 1, watched: true);
            ctx.Shows.Add(show);
            ctx.TouchFiles.Add(new TouchFile { Name = "s.s01e01.mkv", FileDate = DateTime.UtcNow, Episode = ep });
            ctx.SaveChanges();
        }

        using (var ctx = db.CreateContext())
        {
            var show = ctx.Shows.Include(s => s.Episodes).Single(s => s.showid == 558);
            Assert.True(await TestFactory.CreateBackgroundService(ctx).RefreshShowEpisodes(show));
            ctx.SaveChanges();
        }

        using var verify = db.CreateContext();
        var replacement = Assert.Single(verify.Episodes);
        Assert.Equal(50, replacement.episodeid);
        Assert.True(replacement.Watched);
        Assert.Equal(replacement.Id, verify.TouchFiles.Include(t => t.Episode).Single().Episode!.Id);
    }

    [Fact]
    public async Task RefreshShowPage_NewWebNetwork_GetsItsOwnCountry_NotTheBroadcastNetworks()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWithJson(new[]
        {
            ShowJson(new[] { "Drama" },
                webChannel: new { id = 77, name = "Web GB", country = new { name = "United Kingdom", code = "GB", timezone = "Europe/London" } })
        });
        httpTest.RespondWithJson(Array.Empty<object>());

        using var db = new TestDb();
        using (var ctx = db.CreateContext())
            Assert.True(await TestFactory.CreateBackgroundService(ctx).RefreshShowPage(0, 0));

        using var verify = db.CreateContext();
        var wn = verify.WebNetworks.Include(w => w.country).Single(w => w.webid == 77);
        Assert.Equal("GB", wn.country!.code);
        var nw = verify.Networks.Include(n => n.country).Single(n => n.networkid == 9);
        Assert.Equal("US", nw.country!.code);
    }

    [Fact]
    public async Task PopulateShowFolderNames_UsesTheShowsOwnCountry_NotAnyCountryInTheDb()
    {
        var root = _tempRoot + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(Path.Combine(_tempRoot, "Ghosts US"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "Ghosts GB"));

        using var db = new TestDb();
        int usId, gbId;
        using (var ctx = db.CreateContext())
        {
            var us = TestData.NewShow("Ghosts", wanted: true,
                network: TestData.NewNetwork("CBS", TestData.NewCountry("US")));
            var gb = TestData.NewShow("Ghosts", wanted: true,
                network: TestData.NewNetwork("BBC", TestData.NewCountry("GB")));
            ctx.Shows.AddRange(us, gb);
            ctx.SaveChanges();
            usId = us.Id;
            gbId = gb.Id;
        }

        using (var ctx = db.CreateContext())
            await TestFactory.CreateBackgroundService(ctx, TestFactory.Options(tvNameListPath: root)).PopulateShowFolderNames();

        using var verify = db.CreateContext();
        Assert.Equal("Ghosts US", verify.Shows.Find(usId)!.FolderName);
        Assert.Equal("Ghosts GB", verify.Shows.Find(gbId)!.FolderName);
    }

    [Fact]
    public async Task ScanDirectoryFull_FileInMergedAliasSeasonFolder_MatchesFolderSeason_NotFileNameSeason()
    {
        // ResolveAliasFolders moved "Old Show/Season 3" to "New Show/Season 1" (offset 2)
        // without renaming the file, which is still called ...S03E01.
        var scanDir = Path.Combine(_tempRoot, "Scan");
        var seasonDir = Path.Combine(scanDir, "New Show", "Season 1");
        Directory.CreateDirectory(seasonDir);
        File.WriteAllBytes(Path.Combine(seasonDir, "Old.Show.S03E01.mkv"), new byte[10]);

        using var db = new TestDb();
        int s1e1, s3e1;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("New Show", wanted: true, folderName: "New Show");
            var a = TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30));
            var b = TestData.NewEpisode(show, 3, 1, DateTimeOffset.UtcNow.AddDays(-1));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            ctx.ShowFolderAliases.Add(new ShowFolderAlias { ShowId = show.Id, AliasName = "Old Show", SeasonOffset = 2 });
            ctx.SaveChanges();
            s1e1 = a.Id;
            s3e1 = b.Id;
        }

        using (var ctx = db.CreateContext())
            Assert.True(await TestFactory.CreateBackgroundService(ctx).ScanDirectoryFull(scanDir));

        using var verify = db.CreateContext();
        Assert.True(verify.Episodes.Find(s1e1)!.Watched);
        Assert.False(verify.Episodes.Find(s3e1)!.Watched);
    }

    [Fact]
    public void ParseNewznabResponse_DoesNotTruncateThreeDigitEpisodeNumbers()
    {
        var xml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss><channel>
          <item><title>Daily.Show.S01E123.720p.mkv</title><link>http://x/get/1</link></item>
        </channel></rss>
        """;
        using var db = new TestDb();
        var service = TestFactory.CreateAppService(db);
        var unwatched = new List<Episode> { new() { season = 1, number = 12 }, new() { season = 1, number = 123 } };

        var results = service.ParseNewznabResponse(xml, "Site", "http://search", unwatched, new NzbSiteCrawlSummary());

        Assert.Equal("S01E123", Assert.Single(results).EpisodeCode);
    }

    [Fact]
    public void ParseRssFeedResponse_DoesNotTruncateThreeDigitEpisodeNumbers()
    {
        var xml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss><channel>
          <item><title>Daily.Show.S01E123.720p.mkv</title><link>http://x/get/1</link></item>
        </channel></rss>
        """;
        using var db = new TestDb();
        var service = TestFactory.CreateAppService(db);
        var unwatched = new List<Episode> { new() { season = 1, number = 12 } };

        var results = service.ParseRssFeedResponse(xml, "Site", "http://feed?r=k", unwatched, new NzbSiteCrawlSummary());

        Assert.Empty(results);
    }

    [Fact]
    public void ExportUserDataAsCsv_QuotesFolderName()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            ctx.Shows.Add(TestData.NewShow("Show", showid: 1, wanted: true, folderName: "Law, Order"));
            ctx.SaveChanges();
        }

        var csv = TestFactory.CreateAppService(db).ExportUserDataAsCsv();

        Assert.Contains(",True,\"Law, Order\"", csv);
    }

    [Fact]
    public async Task AddShowLink_RefusesToLinkAShowToItself()
    {
        using var db = new TestDb();
        int id;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Show", showid: 1);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            id = show.Id;
        }

        await TestFactory.CreateAppService(db).AddShowLink(id, id);

        using var verify = db.CreateContext();
        Assert.Empty(verify.ShowLinks);
    }

    [Fact]
    public void AdvancedSearch_TreatsPageBelowOneAsFirstPage()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            ctx.Shows.Add(TestData.NewShow("Alpha", showid: 1));
            ctx.SaveChanges();
        }

        var (results, total) = TestFactory.CreateAppService(db).AdvancedSearch(null, null, null, null, page: 0);

        Assert.Equal(1, total);
        Assert.Single(results);
    }
}
