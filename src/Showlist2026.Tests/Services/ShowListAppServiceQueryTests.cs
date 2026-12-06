using Showlist2026.Tests.TestInfrastructure;
using Xunit;

namespace Showlist2026.Tests.Services;

public class ShowListAppServiceQueryTests
{
    [Fact]
    public async Task AiringAroundNow_NewShowDiscovery_DoesNotLeakBeyondRequestedWindow()
    {
        // Regression test: the S01E01 "new show discovery" query used to hard-code a flat
        // 90-day look-back regardless of the caller's window, so a narrow window like
        // TonightsEpisodes() (daysminus=0, daysplus=0) would surface premieres from up to
        // 90 days ago instead of just "tonight". The fix caps the look-back at the caller's
        // own `min` when that's narrower than 90 days.
        using var db = new TestDb();
        await using (var ctx = db.CreateContext())
        {
            var inWindow = TestData.NewShow("New Show In Window"); // undecided
            TestData.NewEpisode(inWindow, 1, 1, DateTimeOffset.UtcNow);

            var outOfWindow = TestData.NewShow("New Show 10 Days Ago"); // undecided
            TestData.NewEpisode(outOfWindow, 1, 1, DateTimeOffset.UtcNow.AddDays(-10));

            ctx.Shows.AddRange(inWindow, outOfWindow);
            await ctx.SaveChangesAsync();
        }

        var service = TestFactory.CreateAppService(db);
        // A narrow +/-1 day window: the old bug would still reach back 90 days for new-show
        // discovery and incorrectly include the show that premiered 10 days ago.
        var results = service.AiringAroundNowForUser(daysminus: -1, daysplus: 1);

        Assert.Contains(results, r => r.ep.show!.name == "New Show In Window");
        Assert.DoesNotContain(results, r => r.ep.show!.name == "New Show 10 Days Ago");
    }

    [Fact]
    public void AiringAroundNow_IncludesWantedShowEpisodesRegardlessOfEpisodeNumber()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Wanted Show", wanted: true);
            TestData.NewEpisode(show, 3, 7, DateTimeOffset.UtcNow); // not a premiere
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        var service = TestFactory.CreateAppService(db);
        var results = service.AiringAroundNowForUser(daysminus: -1, daysplus: 1);

        Assert.Contains(results, r => r.ep.show!.name == "Wanted Show" && r.ep.season == 3 && r.ep.number == 7);
    }

    [Fact]
    public void AiringAroundNow_IncludesMidSeasonEpisodes_ForShowsSelectedThroughEachFilterDimension()
    {
        // Uses S02E05 (not premieres): S01E01s are picked up by the separate "new show" query
        // regardless, so they can't prove the network/genre/country relevance matching works.
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var genre = TestData.NewGenreText("Drama", wanted: true);
            var byGenre = TestData.NewShow("By Genre");
            byGenre.Genres = new List<Showlist2026.Entities.Genre> { new() { genretext = genre, show = byGenre } };
            var shows = new[]
            {
                TestData.NewShow("By Type", type: TestData.NewType("Scripted", wanted: true)),
                TestData.NewShow("By Network", network: TestData.NewNetwork("AMC", wanted: true)),
                TestData.NewShow("By WebNetwork", webNetwork: TestData.NewWebNetwork("Netflix", wanted: true)),
                TestData.NewShow("By Language", language: TestData.NewLanguage("English", wanted: true)),
                TestData.NewShow("By NetCountry", network: TestData.NewNetwork("Canal+",
                    country: new Showlist2026.Entities.Country { code = "FR", name = "FR", Wanted = true })),
                TestData.NewShow("By WebCountry", webNetwork: TestData.NewWebNetwork("Hulu",
                    country: new Showlist2026.Entities.Country { code = "GB", name = "GB", Wanted = true })),
                byGenre,
                TestData.NewShow("Unrelated", network: TestData.NewNetwork("Other")),
            };
            foreach (var sh in shows) TestData.NewEpisode(sh, 2, 5, DateTimeOffset.UtcNow);
            ctx.Shows.AddRange(shows);
            ctx.SaveChanges();
        }

        var names = TestFactory.CreateAppService(db).AiringAroundNowForUser(daysminus: -1, daysplus: 1)
            .Select(r => r.ep.show!.name).OrderBy(n => n).ToArray();

        Assert.Equal(new[] { "By Genre", "By Language", "By NetCountry", "By Network", "By Type",
            "By WebCountry", "By WebNetwork" }, names);
    }

    [Fact]
    public void AiringAroundNow_ExcludesIgnoredShow_UnlessIncludeIgnoredRequested()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Ignored Show", wanted: false);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        var service = TestFactory.CreateAppService(db);

        var withoutIgnored = service.AiringAroundNowForUser(daysminus: -1, daysplus: 1, includeIgnored: false);
        Assert.DoesNotContain(withoutIgnored, r => r.ep.show!.name == "Ignored Show");

        var withIgnored = service.AiringAroundNowForUser(daysminus: -1, daysplus: 1, includeIgnored: true);
        Assert.Contains(withIgnored, r => r.ep.show!.name == "Ignored Show");
    }

    [Fact]
    public void AiringAroundNow_FirstShowOnly_FiltersToSeasonOneEpisodeOne()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Wanted Show", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow);
            TestData.NewEpisode(show, 2, 3, DateTimeOffset.UtcNow);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        var service = TestFactory.CreateAppService(db);
        var results = service.AiringAroundNowForUser(daysminus: -1, daysplus: 1, firstshowOnly: true);

        Assert.Single(results);
        Assert.Equal(1, results[0].ep.season);
        Assert.Equal(1, results[0].ep.number);
    }

    [Fact]
    public void AiringAroundNow_ExcludesWatchedEpisodes_UnlessIncludeWatchedRequested()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Wanted Show", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow, watched: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        var service = TestFactory.CreateAppService(db);

        var withoutWatched = service.AiringAroundNowForUser(daysminus: -1, daysplus: 1);
        Assert.Empty(withoutWatched);

        var withWatched = service.AiringAroundNowForUser(daysminus: -1, daysplus: 1, includeWatched: true);
        Assert.Single(withWatched);
    }

    [Fact]
    public void TonightsEpisodes_ExcludesDistantEpisodes()
    {
        // TonightsEpisodes() hard-codes AiringAroundNowForUser(0, 0). We can't assert exact
        // instant inclusion without a timing race, but a 30-day-old episode must never appear
        // in a same-day window regardless of the few milliseconds between setup and the call.
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Wanted Show", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        var service = TestFactory.CreateAppService(db);
        var results = service.TonightsEpisodes();

        Assert.DoesNotContain(results, r => r.ep.show!.name == "Wanted Show");
    }

    [Fact]
    public void UndecidedShows_ExcludesAlreadyDecidedAndFilteredOutShows()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var decidedWanted = TestData.NewShow("Already Wanted", wanted: true);
            TestData.NewEpisode(decidedWanted, 1, 1, DateTimeOffset.UtcNow.AddDays(-1));

            var decidedExcluded = TestData.NewShow("Already Excluded", wanted: false);
            TestData.NewEpisode(decidedExcluded, 1, 1, DateTimeOffset.UtcNow.AddDays(-1));

            var excludedNetwork = TestData.NewNetwork("Bad Network", wanted: false);
            var networkFiltered = TestData.NewShow("Network Filtered", network: excludedNetwork);
            TestData.NewEpisode(networkFiltered, 1, 1, DateTimeOffset.UtcNow.AddDays(-1));

            ctx.Networks.Add(excludedNetwork);
            ctx.Shows.AddRange(decidedWanted, decidedExcluded, networkFiltered);
            ctx.SaveChanges();
        }

        var service = TestFactory.CreateAppService(db);
        var results = service.UndecidedShows();

        Assert.Empty(results);
    }

    [Fact]
    public void UndecidedShows_ExcludesByEveryFilterDimension_ButKeepsUnfilteredShows()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var past = DateTimeOffset.UtcNow.AddDays(-1);
            var badCountryA = new Showlist2026.Entities.Country { code = "XA", name = "XA", Wanted = false };
            var badCountryB = new Showlist2026.Entities.Country { code = "XB", name = "XB", Wanted = false };
            var shows = new[]
            {
                TestData.NewShow("By Type", type: TestData.NewType("Reality", wanted: false)),
                TestData.NewShow("By WebNetwork", webNetwork: TestData.NewWebNetwork("BadWeb", wanted: false)),
                TestData.NewShow("By Language", language: TestData.NewLanguage("Klingon", wanted: false)),
                TestData.NewShow("By NetCountry", network: TestData.NewNetwork("N", country: badCountryA)),
                TestData.NewShow("By WebCountry", webNetwork: TestData.NewWebNetwork("W", country: badCountryB)),
                TestData.NewShow("Keep Me", network: TestData.NewNetwork("Fine Net")),
            };
            foreach (var sh in shows) TestData.NewEpisode(sh, 1, 1, past);
            ctx.Shows.AddRange(shows);
            ctx.SaveChanges();
        }

        var result = Assert.Single(TestFactory.CreateAppService(db).UndecidedShows());
        Assert.Equal("Keep Me", result.ep.show!.name);
    }

    [Fact]
    public void UndecidedShows_ExcludesShowByGenre_AndAttachesGenres_ToEligibleShow()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var excludedGenre = TestData.NewGenreText("Reality", wanted: false);
            var genreFiltered = TestData.NewShow("Genre Filtered");
            genreFiltered.Genres = new List<Showlist2026.Entities.Genre> { new() { genretext = excludedGenre, show = genreFiltered } };
            TestData.NewEpisode(genreFiltered, 1, 1, DateTimeOffset.UtcNow.AddDays(-1));

            var dramaGenre = TestData.NewGenreText("Drama");
            var eligible = TestData.NewShow("Eligible With Genre");
            eligible.Genres = new List<Showlist2026.Entities.Genre> { new() { genretext = dramaGenre, show = eligible } };
            TestData.NewEpisode(eligible, 1, 1, DateTimeOffset.UtcNow.AddDays(-1));

            ctx.Shows.AddRange(genreFiltered, eligible);
            ctx.SaveChanges();
        }

        var service = TestFactory.CreateAppService(db);
        var results = service.UndecidedShows();

        Assert.DoesNotContain(results, r => r.ep.show!.name == "Genre Filtered");
        var result = Assert.Single(results);
        Assert.Equal("Eligible With Genre", result.ep.show!.name);
        Assert.Contains(result.ep.show.Genres!, g => g.genretext!.genre == "Drama");
    }

    [Fact]
    public void UndecidedShows_ReturnsEligibleShow_WithFirstAndLastEpisodeAttached()
    {
        // Regression coverage: UndecidedShows() used to load its "latest episode per show" via
        // FromSqlRaw, which the InMemory test provider can't execute at all - this whole path
        // (the actual point of the method) was untestable. Rewritten to two portable LINQ
        // queries (max-id-per-group, then load those rows), which InMemory runs the same as any
        // real relational provider.
        using var db = new TestDb();
        int showId;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Undecided Show"); // no wanted decision
            var first = TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30));
            TestData.NewEpisode(show, 1, 2, DateTimeOffset.UtcNow.AddDays(-1)); // latest aired episode

            var decided = TestData.NewShow("Decided Show", wanted: true); // shouldn't appear
            TestData.NewEpisode(decided, 1, 1, DateTimeOffset.UtcNow.AddDays(-1));

            ctx.Shows.AddRange(show, decided);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var service = TestFactory.CreateAppService(db);
        var results = service.UndecidedShows();

        var result = Assert.Single(results);
        Assert.Equal("Undecided Show", result.ep.show!.name);
        Assert.Equal(1, result.ep.number); // S01E01 is the "discovery" episode returned as ep

        // Both the first (S01E01, same as `ep`) and the latest-aired (S01E02) episode should be
        // attached to show.Episodes for the card's first/last display.
        Assert.Equal(2, result.ep.show.Episodes!.Count);
        Assert.Contains(result.ep.show.Episodes, e => e.number == 2);
    }

    [Fact]
    public void MissedEpisodes_ReturnsOnlyAiredUnwatchedNotGivenUpForWantedShows()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var wanted = TestData.NewShow("Wanted", wanted: true);
            TestData.NewEpisode(wanted, 1, 1, DateTimeOffset.UtcNow.AddDays(-5)); // missed
            TestData.NewEpisode(wanted, 1, 2, DateTimeOffset.UtcNow.AddDays(-5), watched: true); // watched, not missed
            TestData.NewEpisode(wanted, 1, 3, DateTimeOffset.UtcNow.AddDays(-5), givenUp: true); // given up, not missed
            TestData.NewEpisode(wanted, 1, 4, DateTimeOffset.UtcNow.AddDays(5)); // not aired yet

            var notWanted = TestData.NewShow("Not Wanted", wanted: false);
            TestData.NewEpisode(notWanted, 1, 1, DateTimeOffset.UtcNow.AddDays(-5));

            ctx.Shows.AddRange(wanted, notWanted);
            ctx.SaveChanges();
        }

        var service = TestFactory.CreateAppService(db);
        var results = service.MissedEpisodes();

        Assert.Single(results);
        Assert.Equal(1, results[0].ep.number);
        Assert.Equal("Wanted", results[0].ep.show!.name);
    }

    [Fact]
    public void MissedEpisodes_ReturnsEmpty_WhenNoShowsAreWanted()
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var notWanted = TestData.NewShow("Not Wanted", wanted: false);
            TestData.NewEpisode(notWanted, 1, 1, DateTimeOffset.UtcNow.AddDays(-5));
            ctx.Shows.Add(notWanted);
            ctx.SaveChanges();
        }

        var service = TestFactory.CreateAppService(db);

        Assert.Empty(service.MissedEpisodes());
    }

    [Theory]
    [InlineData(true, 2L, 1L)]   // regular episode left: it is next, not the old special
    [InlineData(false, 0L, 3L)]  // only the special left: it is next
    public void NextUnwatchedPerShow_PrefersRegularEpisodesOverSpecials(bool withRegular, long expSeason, long expNumber)
    {
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Show", wanted: true);
            TestData.NewEpisode(show, 0, 3, DateTimeOffset.UtcNow.AddDays(-400)); // special
            TestData.NewEpisode(show, 2, 1, DateTimeOffset.UtcNow.AddDays(-3), watched: !withRegular);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        var result = Assert.Single(TestFactory.CreateAppService(db).NextUnwatchedPerShow());
        Assert.Equal(expSeason, result.ep.season);
        Assert.Equal(expNumber, result.ep.number);
    }

    [Fact]
    public void NextUnwatchedPerShow_ReturnsEarliestUnwatchedAndCorrectCounts()
    {
        using var db = new TestDb();
        int showId;
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Show", wanted: true, priority: 5);
            var dramaGenre = TestData.NewGenreText("Drama");
            show.Genres = new List<Showlist2026.Entities.Genre> { new() { genretext = dramaGenre, show = show } };
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-10), watched: true);
            TestData.NewEpisode(show, 1, 2, DateTimeOffset.UtcNow.AddDays(-9)); // earliest unwatched
            TestData.NewEpisode(show, 1, 3, DateTimeOffset.UtcNow.AddDays(-8), givenUp: true);
            TestData.NewEpisode(show, 1, 4, DateTimeOffset.UtcNow.AddDays(10)); // unaired
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var service = TestFactory.CreateAppService(db);
        var results = service.NextUnwatchedPerShow();

        var result = Assert.Single(results);
        Assert.Equal(2, result.ep.number);
        Assert.Equal(1, result.EpisodesBehind); // ep 2 only - ep 3 is given up, i.e. resolved
        Assert.Equal(3, result.TotalAiredEpisodes); // eps 1,2,3 have aired; ep 4 hasn't
        // TotalWatchedEpisodes is populated from a query counting (Watched || GivenUp) together
        // (existing production semantics) - so it's ep1 (watched) + ep3 (given up) = 2.
        Assert.Equal(2, result.TotalWatchedEpisodes);
        Assert.Equal(1, result.TotalGivenUpEpisodes);
        Assert.Equal(5, result.ShowPriority);
        Assert.Contains(result.ep.show!.Genres!, g => g.genretext!.genre == "Drama");
    }

    [Fact]
    public void NextUnwatchedPerShow_SkipsGivenUpEpisodes_WhenPickingTheNextOne()
    {
        // Regression: a given-up episode stayed the "next" one for ever, since only Watched
        // advanced the pointer; giving up S01E01 left the show stuck on S01E01.
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Show", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-10), givenUp: true);
            TestData.NewEpisode(show, 1, 2, DateTimeOffset.UtcNow.AddDays(-9));
            var allGivenUp = TestData.NewShow("All Given Up", wanted: true);
            TestData.NewEpisode(allGivenUp, 1, 1, DateTimeOffset.UtcNow.AddDays(-5), givenUp: true);
            ctx.Shows.AddRange(show, allGivenUp);
            ctx.SaveChanges();
        }

        var result = Assert.Single(TestFactory.CreateAppService(db).NextUnwatchedPerShow());

        Assert.Equal("Show", result.ep.show!.name);
        Assert.Equal(2, result.ep.number);
        Assert.Equal(1, result.EpisodesBehind);
    }

    [Fact]
    public void NextUnwatchedPerShow_WatchedCount_IgnoresEpisodesNotYetAired()
    {
        // Watched/given-up were counted over all episodes but "aired" only over past ones, so an
        // episode marked watched before its stored air date pushed the progress bar past 100%.
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var show = TestData.NewShow("Show", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-2));
            TestData.NewEpisode(show, 1, 2, DateTimeOffset.UtcNow.AddHours(3), watched: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
        }

        var result = Assert.Single(TestFactory.CreateAppService(db).NextUnwatchedPerShow());

        Assert.Equal(1, result.TotalAiredEpisodes);
        Assert.Equal(0, result.TotalWatchedEpisodes);
    }

    [Fact]
    public void AiringAroundNow_SetsPerFieldDecisionFlags_ForShowsDecidedThroughEachFilterDimension()
    {
        // Each of these shows is undecided at the show level (Wanted == null), but becomes
        // "relevant" (and its per-field decision flags set) purely because a *different* entity
        // (type/network/webnetwork/language/genre) was independently marked wanted.
        using var db = new TestDb();
        using (var ctx = db.CreateContext())
        {
            var type = TestData.NewType("Scripted", wanted: true);
            var byType = TestData.NewShow("By Type", type: type);
            TestData.NewEpisode(byType, 1, 1, DateTimeOffset.UtcNow);

            var network = TestData.NewNetwork("AMC", wanted: true);
            var byNetwork = TestData.NewShow("By Network", network: network);
            TestData.NewEpisode(byNetwork, 1, 1, DateTimeOffset.UtcNow);

            var webNetwork = TestData.NewWebNetwork("Netflix", wanted: true);
            var byWebNetwork = TestData.NewShow("By WebNetwork", webNetwork: webNetwork);
            TestData.NewEpisode(byWebNetwork, 1, 1, DateTimeOffset.UtcNow);

            var language = TestData.NewLanguage("English", wanted: true);
            var byLanguage = TestData.NewShow("By Language", language: language);
            TestData.NewEpisode(byLanguage, 1, 1, DateTimeOffset.UtcNow);

            var genre = TestData.NewGenreText("Drama", wanted: true);
            var byGenre = TestData.NewShow("By Genre");
            byGenre.Genres = new List<Showlist2026.Entities.Genre> { new() { genretext = genre, show = byGenre } };
            TestData.NewEpisode(byGenre, 1, 1, DateTimeOffset.UtcNow);

            // WebNetworks.country decides it (Networks has no country at all), exercising the
            // "only set countryinclude via the web-network side" branch.
            var webCountry = new Showlist2026.Entities.Country { code = "GB", name = "GB", Wanted = true };
            var byWebCountry = TestData.NewShow("By WebCountry", webNetwork: TestData.NewWebNetwork("Hulu", country: webCountry));
            TestData.NewEpisode(byWebCountry, 1, 1, DateTimeOffset.UtcNow);

            // Networks.country decides it - the main-network-country branch, checked before the
            // web-network-country one above.
            var netCountry = new Showlist2026.Entities.Country { code = "FR", name = "FR", Wanted = true };
            var byNetCountry = TestData.NewShow("By NetCountry", network: TestData.NewNetwork("Canal+", country: netCountry));
            TestData.NewEpisode(byNetCountry, 1, 1, DateTimeOffset.UtcNow);

            ctx.Shows.AddRange(byType, byNetwork, byWebNetwork, byLanguage, byGenre, byWebCountry, byNetCountry);
            ctx.SaveChanges();
        }

        var service = TestFactory.CreateAppService(db);
        var results = service.AiringAroundNowForUser(-1, 1);

        var byTypeResult = results.Single(r => r.ep.show!.name == "By Type");
        Assert.True(byTypeResult.typeinclude);
        Assert.True(byTypeResult.Activelyselected);

        var byNetworkResult = results.Single(r => r.ep.show!.name == "By Network");
        Assert.True(byNetworkResult.networkinclude);

        var byWebNetworkResult = results.Single(r => r.ep.show!.name == "By WebNetwork");
        Assert.True(byWebNetworkResult.webnetworkinclude);

        var byLanguageResult = results.Single(r => r.ep.show!.name == "By Language");
        Assert.True(byLanguageResult.languageinclude);

        var byGenreResult = results.Single(r => r.ep.show!.name == "By Genre");
        Assert.True(byGenreResult.genreinclude);

        var byWebCountryResult = results.Single(r => r.ep.show!.name == "By WebCountry");
        Assert.True(byWebCountryResult.countryinclude);

        var byNetCountryResult = results.Single(r => r.ep.show!.name == "By NetCountry");
        Assert.True(byNetCountryResult.countryinclude);
        Assert.True(byNetCountryResult.Activelyselected);
    }
}
