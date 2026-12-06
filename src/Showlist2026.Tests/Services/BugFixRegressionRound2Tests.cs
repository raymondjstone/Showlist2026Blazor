using System.Text;
using Flurl.Http.Testing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Showlist2026.Data;
using Showlist2026.Entities;
using Showlist2026.Services;
using Showlist2026.Tests.TestInfrastructure;
using Showlist2026.Web.Controllers;
using Xunit;

namespace Showlist2026.Tests.Services;

/// <summary>Regression tests for the second bug sweep (December 2026).</summary>
public class BugFixRegressionRound2Tests
{
    /// <summary>Records which Show columns each SaveChanges marks as modified.</summary>
    private sealed class ModifiedShowColumns : SaveChangesInterceptor
    {
        public HashSet<string> Columns { get; } = new();

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Record(eventData.Context!);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(eventData.Context!);
            return ValueTask.FromResult(result);
        }

        private void Record(DbContext ctx)
        {
            ctx.ChangeTracker.DetectChanges();
            foreach (var e in ctx.ChangeTracker.Entries<Show>().Where(e => e.State == EntityState.Modified))
                foreach (var p in e.Properties.Where(p => p.IsModified))
                    Columns.Add(p.Metadata.Name);
        }
    }

    [Fact]
    public async Task RefreshShows_DoesNotWriteUserOwnedColumns()
    {
        // Regression: _db.Update(s) marked every column modified, so a long refresh wrote back
        // stale Wanted/FolderName/Notes/Priority over edits made in the UI while it ran.
        using var httpTest = new HttpTest();
        httpTest.RespondWithJson(new
        {
            id = 555, name = "Refreshed", status = "Running", updated = 1700000000, weight = 0,
            network = new { id = 9, name = "HBO", country = new { name = "United States", code = "US", timezone = "America/New_York" } },
            genres = new[] { "Drama" }, type = "Scripted", language = "English",
        });
        httpTest.RespondWithJson(Array.Empty<object>());

        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Old", showid: 555, wanted: true, folderName: "Old", priority: 2);
            show.needsupdate = true;
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        var spy = new ModifiedShowColumns();
        var options = new DbContextOptionsBuilder<ShowlistDbContext>(db.Options).AddInterceptors(spy).Options;
        using (var ctx = new ShowlistDbContext(options))
            Assert.True(await TestFactory.CreateBackgroundService(ctx).RefreshShows());

        Assert.Contains(nameof(Show.name), spy.Columns);
        Assert.DoesNotContain(nameof(Show.Wanted), spy.Columns);
        Assert.DoesNotContain(nameof(Show.FolderName), spy.Columns);
        Assert.DoesNotContain(nameof(Show.Notes), spy.Columns);
        Assert.DoesNotContain(nameof(Show.Priority), spy.Columns);
    }

    [Fact]
    public async Task RefreshAllShowPages_Throws_WhenSkippedByTheLock_SoHangfireMarksItFailed()
    {
        using var db = new TestDb();
        using var ctx = db.CreateContext();
        ctx.Shows.Add(TestData.NewShow("Show", showid: 1));
        ctx.SaveChanges();
        var locks = new JobLocks();
        var service = new ShowListBackgroundService(ctx, NullLogger<ShowListBackgroundService>.Instance,
            Options.Create(TestFactory.Options()), new FakeNotificationService(), locks);

        await locks.ShowData.WaitAsync();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefreshAllShowPages());
        }
        finally
        {
            locks.ShowData.Release();
        }
    }

    [Fact]
    public async Task RefreshShows_ShowDeletedOnTvMaze_StopsBeingRetried_AndKeepsItsData()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith("Not Found", 404);

        using var db = new TestDb();
        int showId;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Gone", showid: 4242);
            show.needsupdate = true;
            TestData.NewEpisode(show, 1, 1, episodeid: 1, watched: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        using (var ctx = db.CreateContext())
        {
            Assert.True(await TestFactory.CreateBackgroundService(ctx).RefreshShows());
        }

        using var verify = db.CreateContext();
        var saved = verify.Shows.Include(s => s.Episodes).Single(s => s.Id == showId);
        Assert.False(saved.needsupdate);
        Assert.True(Assert.Single(saved.Episodes!).Watched);
    }

    [Fact]
    public async Task RefreshShows_FetchesFollowedShowsFirst()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith("server error", 500);

        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            // The unfollowed show was updated more recently, so it used to go first.
            var other = TestData.NewShow("Other", showid: 9001, wanted: null);
            other.needsupdate = true; other.updated = "2000000000";
            var followed = TestData.NewShow("Followed", showid: 9002, wanted: true);
            followed.needsupdate = true; followed.updated = "1000000000";
            ctx.Shows.AddRange(other, followed);
            ctx.SaveChanges();
        }

        using (var ctx = db.CreateContext())
        {
            await TestFactory.CreateBackgroundService(ctx).RefreshShows();
        }

        Assert.EndsWith("/shows/9002", httpTest.CallLog.First().Request.Url.ToString());
    }

    [Fact]
    public async Task RefreshShows_TransientError_KeepsTheShowQueued()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith("server error", 500);

        using var db = new TestDb();
        int showId;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Flaky", showid: 4243);
            show.needsupdate = true;
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        using (var ctx = db.CreateContext())
        {
            Assert.True(await TestFactory.CreateBackgroundService(ctx).RefreshShows());
        }

        using var verify = db.CreateContext();
        Assert.True(verify.Shows.Find(showId)!.needsupdate);
    }

    [Fact]
    public async Task RefreshShows_IsSkipped_WhileAnotherShowDataJobHoldsTheLock()
    {
        using var db = new TestDb();
        using var ctx = db.CreateContext();
        var locks = new JobLocks();
        var service = new ShowListBackgroundService(ctx, NullLogger<ShowListBackgroundService>.Instance,
            Options.Create(TestFactory.Options()), new FakeNotificationService(), locks);

        await locks.ShowData.WaitAsync();
        try
        {
            Assert.False(await service.RefreshShows());
            Assert.False(await service.RefreshShowPage(0, 0));
        }
        finally
        {
            locks.ShowData.Release();
        }
    }

    [Fact]
    public async Task ShowDownloadedJob_IsSkipped_WhileAnotherFileJobHoldsTheLock()
    {
        using var db = new TestDb();
        using var ctx = db.CreateContext();
        var locks = new JobLocks();
        var service = new ShowListBackgroundService(ctx, NullLogger<ShowListBackgroundService>.Instance,
            Options.Create(TestFactory.Options()), new FakeNotificationService(), locks);

        await locks.Files.WaitAsync();
        try
        {
            Assert.False(await service.ShowDownloadedJob());
            Assert.False(await service.ResolveAliasFolders());
        }
        finally
        {
            locks.Files.Release();
        }

        // Lock released: the job runs again (no directories configured, so it just succeeds).
        Assert.True(await service.ShowDownloadedJob());
    }

    [Fact]
    public void DefaultFolderName_StripsCurlyApostrophe_LikeStraightOne()
    {
        // Regression: Replace(@"’", "") looked for the six literal characters ’.
        var curly = TestData.NewShow("Grey’s Anatomy");
        var straight = TestData.NewShow("Grey's Anatomy");

        Assert.Equal("Greys Anatomy", curly.DefaultFolderName);
        Assert.Equal(straight.DefaultFolderName, curly.DefaultFolderName);
    }

    [Fact]
    public void WatchedRss_FakeTorrent_UsesUtf8ByteLengthForTheName()
    {
        using var db = new TestDb();
        using var ctx = db.CreateContext();
        var controller = new WatchedRssController(ctx);

        var result = Assert.IsType<FileContentResult>(controller.Torrent(1, "Café.S01E01.torrent"));
        var text = Encoding.UTF8.GetString(result.FileContents);

        // "Café.S01E01" is 11 chars but 12 UTF-8 bytes; bencode needs the byte count.
        Assert.Contains("4:name12:Café.S01E01", text);
    }
}

/// <summary>Regression tests for the third bug sweep (December 2026).</summary>
public class BugFixRegressionRound3Tests
{
    [Fact]
    public void Showlist_HonoursMaxResults()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            for (int i = 0; i < 40; i++)
                ctx.Shows.Add(TestData.NewShow($"The Show {i:D2}", showid: i + 1));
            ctx.SaveChanges();
        }
        var service = TestFactory.CreateAppService(db);

        Assert.Equal(40, service.showlist("The").Count);
        var capped = service.showlist("The", 25);
        Assert.Equal(25, capped.Count);
        Assert.Equal("The Show 00", capped.First().name); // still ordered by name
    }

    [Fact]
    public void LocalShowIdsForTvMazeIds_ReturnsOnlyRequestedIds_PreferringLowestLocalId()
    {
        using var db = new TestDb();
        int firstOf7;
        using (var ctx = db.CreateContext())
        {
            var a = TestData.NewShow("A", showid: 7);
            ctx.Shows.Add(a);
            ctx.SaveChanges();
            firstOf7 = a.Id;
            ctx.Shows.AddRange(TestData.NewShow("A dupe", showid: 7), TestData.NewShow("B", showid: 8));
            ctx.SaveChanges();
        }

        var map = TestFactory.CreateAppService(db).LocalShowIdsForTvMazeIds(new long[] { 7, 99 });

        Assert.Equal(new[] { 7L }, map.Keys.ToArray());
        Assert.Equal(firstOf7, map[7]);
    }

    [Fact]
    public async Task RefreshShowEpisodes_ClearsAirDate_WhenTvMazeDropsIt()
    {
        // Regression: an episode postponed to TBA (airdate now empty) kept its old
        // AirDateOffset2, so it stayed on the calendar and airing/unwatched lists.
        using var httpTest = new Flurl.Http.Testing.HttpTest();
        httpTest.RespondWithJson(new[]
        {
            new { id = 1, name = "Pilot", season = 1, number = 1, airdate = "", airtime = "" },
        });

        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("S", showid: 557);
            var ep = TestData.NewEpisode(show, 1, 1, episodeid: 1);
            ep.airdate = "2026-12-10";
            ep.AirDateOffset2 = new DateTimeOffset(2026, 12, 10, 21, 0, 0, TimeSpan.Zero);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        using (var ctx = db.CreateContext())
        {
            var show = ctx.Shows.Include(s => s.Episodes).Single(s => s.showid == 557);
            Assert.True(await TestFactory.CreateBackgroundService(ctx).RefreshShowEpisodes(show));
            ctx.SaveChanges();
        }

        using var verify = db.CreateContext();
        Assert.Null(verify.Episodes.Single().AirDateOffset2);
    }
}

public class TvSiteSearchUrlTests
{
    [Fact]
    public void BuildSearchUrl_EscapesACustomFolderName()
    {
        // Regression: the folder name went into the link raw, so "Law & Order SVU" sent "q=Law".
        var show = TestData.NewShow("Law & Order: SVU", folderName: "Law & Order SVU");
        var site = new TVSite { URLTemplate = "https://x.test/search?q={URLSearchTermNameOnly}&t=5000" };

        Assert.Equal("https://x.test/search?q=Law%20%26%20Order%20SVU&t=5000", site.BuildSearchUrl(show));
    }

    [Fact]
    public void BuildSearchUrl_KeepsTheTvCategorySuffix_ForURLSearchTerm()
    {
        var show = TestData.NewShow("Doctor Who", folderName: "Doctor Who 2005");
        var site = new TVSite { URLTemplate = "https://x.test/search/{URLSearchTerm}" };

        Assert.Equal("https://x.test/search/Doctor%20Who%202005?t=5000", site.BuildSearchUrl(show));
    }

    [Fact]
    public void BuildSearchUrl_ReturnsEmpty_WhenTheSiteHasNoTemplate()
    {
        Assert.Equal("", new TVSite { URLTemplate = null }.BuildSearchUrl(TestData.NewShow("Any")));
    }
}
