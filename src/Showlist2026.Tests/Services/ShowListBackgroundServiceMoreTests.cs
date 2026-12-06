using Showlist2026.Entities;
using Showlist2026.Tests.TestInfrastructure;
using Xunit;

namespace Showlist2026.Tests.Services;

public class ShowListBackgroundServiceMoreTests : IDisposable
{
    private readonly string _tempRoot;

    public ShowListBackgroundServiceMoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "Showlist2026BgMoreTests_" + Guid.NewGuid());
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort cleanup */ }
    }

    [Fact]
    public void HomePageStats_CountsShowsAndWatchedEpisodes()
    {
        using var db = new TestDb();
        using var ctx = db.CreateContext();
        var show = TestData.NewShow("Show");
        TestData.NewEpisode(show, 1, 1, watched: true);
        TestData.NewEpisode(show, 1, 2);
        ctx.Shows.Add(show);
        ctx.SaveChanges();

        var service = TestFactory.CreateBackgroundService(ctx);
        var stats = service.HomePageStats();

        Assert.Equal(1, stats.shows);
        Assert.Equal(2, stats.episodes);
        Assert.Equal(1, stats.watchedEpisodes);
    }

    [Fact]
    public async Task BacklogPage_ReturnsFalse_WhenNoShowNeedsUpdate()
    {
        using var db = new TestDb();
        using var ctx = db.CreateContext();
        var show = TestData.NewShow("Show");
        show.needsupdate = false;
        ctx.Shows.Add(show);
        ctx.SaveChanges();

        var service = TestFactory.CreateBackgroundService(ctx);

        Assert.False(await service.BacklogPage());
    }

    [Fact]
    public async Task RecheckTouchFiles_IsANoOpThatSucceeds()
    {
        using var db = new TestDb();
        using var ctx = db.CreateContext();
        var service = TestFactory.CreateBackgroundService(ctx);

        Assert.True(await service.RecheckTouchFiles());
    }

    [Fact]
    public async Task PopulateShowFolderNames_FindsFolderMatchingDefaultFolderName()
    {
        // rootfolder is concatenated directly with the attempted folder name (no separator
        // inserted by production code), so it must itself end with a directory separator.
        var rootfolder = _tempRoot + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(Path.Combine(_tempRoot, "My Show"));

        using var db = new TestDb();
        int showId;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("My Show", wanted: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        using (var ctx = db.CreateContext())
        {
            var service = TestFactory.CreateBackgroundService(ctx, TestFactory.Options(tvNameListPath: rootfolder));
            var result = await service.PopulateShowFolderNames();
            Assert.True(result);
        }

        using var verify = db.CreateContext();
        Assert.Equal("My Show", verify.Shows.Find(showId)!.FolderName);
    }

    [Fact]
    public async Task PopulateShowFolderNames_FindsFolderMatchingDefaultNamePlusNetworkCountryCode()
    {
        // The show's own network country code is tried as a "Name XX" suffix.
        var rootfolder = _tempRoot + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(Path.Combine(_tempRoot, "My Show US"));

        using var db = new TestDb();
        int showId;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("My Show", wanted: true);
            var network = TestData.NewNetwork("Some Network", country: TestData.NewCountry("US"));
            show.Networks = network;
            ctx.Shows.Add(show);
            ctx.Networks.Add(network);
            ctx.SaveChanges();
            showId = show.Id;
        }

        using (var ctx = db.CreateContext())
        {
            var service = TestFactory.CreateBackgroundService(ctx, TestFactory.Options(tvNameListPath: rootfolder));
            await service.PopulateShowFolderNames();
        }

        using var verify = db.CreateContext();
        Assert.Equal("My Show US", verify.Shows.Find(showId)!.FolderName);
    }

    [Fact]
    public async Task PopulateShowFolderNames_FindsFolderMatchingDefaultNamePlusWebNetworkCountryCode()
    {
        var rootfolder = _tempRoot + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(Path.Combine(_tempRoot, "My Show GB"));

        using var db = new TestDb();
        int showId;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("My Show", wanted: true);
            var webNetwork = TestData.NewWebNetwork("Some Web Network", country: TestData.NewCountry("GB"));
            show.WebNetworks = webNetwork;
            ctx.Shows.Add(show);
            ctx.WebNetworks.Add(webNetwork);
            ctx.SaveChanges();
            showId = show.Id;
        }

        using (var ctx = db.CreateContext())
        {
            var service = TestFactory.CreateBackgroundService(ctx, TestFactory.Options(tvNameListPath: rootfolder));
            await service.PopulateShowFolderNames();
        }

        using var verify = db.CreateContext();
        Assert.Equal("My Show GB", verify.Shows.Find(showId)!.FolderName);
    }

    [Fact]
    public async Task PopulateShowFolderNames_FindsFolderMatchingDefaultNamePlusPremiereYear()
    {
        var rootfolder = _tempRoot + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(Path.Combine(_tempRoot, "My Show 2015"));

        using var db = new TestDb();
        int showId;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("My Show", wanted: true, premiered: "2015-03-01");
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        using (var ctx = db.CreateContext())
        {
            var service = TestFactory.CreateBackgroundService(ctx, TestFactory.Options(tvNameListPath: rootfolder));
            await service.PopulateShowFolderNames();
        }

        using var verify = db.CreateContext();
        Assert.Equal("My Show 2015", verify.Shows.Find(showId)!.FolderName);
    }

    [Fact]
    public async Task PopulateShowFolderNames_LeavesFolderNameNull_WhenNoMatchingDirectoryExists()
    {
        var rootfolder = _tempRoot + Path.DirectorySeparatorChar;

        using var db = new TestDb();
        int showId;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("No Matching Folder", wanted: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        using (var ctx = db.CreateContext())
        {
            var service = TestFactory.CreateBackgroundService(ctx, TestFactory.Options(tvNameListPath: rootfolder));
            await service.PopulateShowFolderNames();
        }

        using var verify = db.CreateContext();
        Assert.Null(verify.Shows.Find(showId)!.FolderName);
    }

    [Fact]
    public async Task ScanDirectoryFull_SendsOneSummaryNotification_NotOnePerEpisode()
    {
        var scanDir = Path.Combine(_tempRoot, "ScanMany");
        var showFolder = Path.Combine(scanDir, "My.Show", "Season 1");
        Directory.CreateDirectory(showFolder);
        for (int i = 1; i <= 3; i++)
            File.WriteAllBytes(Path.Combine(showFolder, $"My.Show.S01E0{i}.mkv"), new byte[10]);

        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("My Show", wanted: true, folderName: "My.Show");
            for (int i = 1; i <= 3; i++)
                TestData.NewEpisode(show, 1, i, DateTimeOffset.UtcNow.AddDays(-1));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        var notifications = new FakeNotificationService();
        using (var ctx = db.CreateContext())
        {
            Assert.True(await TestFactory.CreateBackgroundService(ctx, notifications: notifications).ScanDirectoryFull(scanDir));
        }

        var sent = Assert.Single(notifications.Sent);
        Assert.Contains("3 episode", sent.Message);
        using var verify = db.CreateContext();
        Assert.All(verify.Episodes.ToList(), e => Assert.True(e.Watched));
    }

    [Fact]
    public async Task ScanDirectoryFull_MatchesEpisodeAndMarksWatched()
    {
        var scanDir = Path.Combine(_tempRoot, "ScanMe");
        var showFolder = Path.Combine(scanDir, "My.Show", "Season 1");
        Directory.CreateDirectory(showFolder);
        File.WriteAllBytes(Path.Combine(showFolder, "My.Show.S01E01.mkv"), new byte[10]);

        using var db = new TestDb();
        int episodeId;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("My Show", wanted: true, folderName: "My.Show");
            var ep = TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-1));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            episodeId = ep.Id;
        }

        using (var ctx = db.CreateContext())
        {
            var service = TestFactory.CreateBackgroundService(ctx);
            var result = await service.ScanDirectoryFull(scanDir);
            Assert.True(result);
        }

        using var verify = db.CreateContext();
        Assert.True(verify.Episodes.Find(episodeId)!.Watched);
    }

    [Fact]
    public async Task ScanDirectoryFull_Throws_WhenDirectoryDoesNotExist()
    {
        using var db = new TestDb();
        using var ctx = db.CreateContext();
        var service = TestFactory.CreateBackgroundService(ctx);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(
            () => service.ScanDirectoryFull(Path.Combine(_tempRoot, "does-not-exist")));
    }
}
