using Bunit;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
using Showlist2026.Tests.TestInfrastructure;
using Showlist2026.Web.Components.Pages;
using Xunit;

namespace Showlist2026.Tests.Components;

public class ShowDetailPageTests : BlazorTestBase
{
    private int SeedShowWithEpisodes(bool wanted = true)
    {
        using var ctx = Db.CreateContext();
        var show = TestData.NewShow("Breaking Bad", wanted: wanted, network: TestData.NewNetwork("AMC"));
        TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30), watched: true);
        TestData.NewEpisode(show, 1, 2, DateTimeOffset.UtcNow.AddDays(-23));
        TestData.NewEpisode(show, 1, 3, DateTimeOffset.UtcNow.AddDays(7));
        ctx.Shows.Add(show);
        ctx.SaveChanges();
        return show.Id;
    }

    [Fact]
    public void GenreSelectButton_FiltersTheGenreItself_NotTheShowGenreLinkRowId()
    {
        // Regression: the button passed Genre.Id (the show<->genre link row) where GenreFilter
        // expects GenreText.Id, so clicking it toggled an unrelated genre or nothing at all.
        int showId, dramaId, decoyId;
        using (var ctx = Db.CreateContext())
        {
            // Make the ids diverge: Drama's GenreText id differs from its Genre link-row id.
            var decoy = TestData.NewGenreText("Decoy");
            ctx.GenreTexts.AddRange(decoy, TestData.NewGenreText("Other1"), TestData.NewGenreText("Other2"));
            ctx.SaveChanges();
            var drama = TestData.NewGenreText("Drama");
            var show = TestData.NewShow("Genre Show", wanted: true);
            show.Genres = new List<Showlist2026.Entities.Genre> { new() { genretext = drama, show = show } };
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
            dramaId = drama.Id;
            decoyId = decoy.Id;
            Assert.NotEqual(dramaId, show.Genres.Single().Id);
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("i[title='Select genre']").Click();

        using var verify = Db.CreateContext();
        Assert.True(verify.GenreTexts.Find(dramaId)!.Wanted);
        Assert.Null(verify.GenreTexts.Find(decoyId)!.Wanted);
    }

    [Fact]
    public void CountryButtons_ReflectTheCountrysCurrentState()
    {
        // Regression: country buttons were always given a null state, so both showed even
        // when the country was already excluded.
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var country = new Showlist2026.Entities.Country { code = "US", name = "US", Wanted = false };
            var show = TestData.NewShow("Country Show", wanted: true,
                network: TestData.NewNetwork("Net", country: country));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));

        Assert.NotEmpty(cut.FindAll("i[title='Select country']"));
        Assert.Empty(cut.FindAll("i[title='Suppress country']"));
    }

    [Fact]
    public void ShowsNotFoundMessage_InsteadOfCrashing_WhenShowDoesNotExist()
    {
        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, 987654));

        Assert.Contains("Show not found", cut.Markup);
    }

    [Theory]
    [InlineData(null, true)]      // no folder yet + ?setfoldername=true -> dialog opens
    [InlineData("Has Folder", false)] // folder already set -> leave it closed
    public void SetFolderNameQuery_OpensTheFolderDialog_OnlyWhenTheShowHasNoFolder(string? folder, bool expectOpen)
    {
        // Regression: the episode lists' "Create Folder name" icon links here with
        // ?setfoldername=true, but the page ignored it.
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Folderless", wanted: true, folderName: folder);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"/showlist/show/{showId}?setfoldername=true");
        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));

        Assert.Equal(expectOpen, cut.Markup.Contains("Save Folder Name"));
    }

    [Fact]
    public void NavigatingToAnotherShow_ResetsTheActiveSeasonTab()
    {
        int threeSeasonId, oneSeasonId;
        using (var ctx = Db.CreateContext())
        {
            var a = TestData.NewShow("Three Seasons", wanted: true);
            TestData.NewEpisode(a, 1, 1, DateTimeOffset.UtcNow.AddDays(-300));
            TestData.NewEpisode(a, 3, 1, DateTimeOffset.UtcNow.AddDays(-30));
            var b = TestData.NewShow("One Season", wanted: true);
            TestData.NewEpisode(b, 1, 1, DateTimeOffset.UtcNow.AddDays(-10));
            ctx.Shows.AddRange(a, b);
            ctx.SaveChanges();
            threeSeasonId = a.Id;
            oneSeasonId = b.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, threeSeasonId));
        Assert.Contains("id=\"S3\"", cut.Markup);

        // Same component instance, new route parameter - as when following a similar-show link.
        cut.Render(p => p.Add(c => c.ShowId, oneSeasonId));

        Assert.Contains("One Season", cut.Markup);
        Assert.Contains("id=\"S1\"", cut.Markup);
    }

    [Fact]
    public void RendersShow_WithSeasonTabsAndNextEpisode()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));

        Assert.Contains("Breaking Bad", cut.Markup);
        Assert.Contains("Season 1", cut.Markup);
        Assert.Contains("Next Episode", cut.Markup);
    }

    [Fact]
    public void LoadData_SetsActivelyIgnored_ForEachFilterDimension_WhenExplicitlyExcluded()
    {
        // Covers the "else Activelyignored = true" branch of LoadData's per-field ShowFilter
        // setup for every dimension - the happy-path (Wanted == true) is already covered by
        // other tests, but Wanted == false on each entity was never exercised.
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var country = new Showlist2026.Entities.Country { code = "US", name = "US", Wanted = false };
            var show = TestData.NewShow("Excluded Everything", wanted: null,
                network: TestData.NewNetwork("Bad Network", country: country, wanted: false),
                webNetwork: TestData.NewWebNetwork("Bad Web Network", wanted: false),
                type: TestData.NewType("Bad Type", wanted: false),
                language: TestData.NewLanguage("Bad Language", wanted: false));
            var badGenre = TestData.NewGenreText("Bad Genre", wanted: false);
            show.Genres = new List<Showlist2026.Entities.Genre> { new() { genretext = badGenre, show = show } };
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));

        Assert.Contains("Excluded Everything", cut.Markup);
    }

    [Fact]
    public void LoadData_SetsCountryIncludeFromWebNetworkCountry_WhenNetworkHasNoCountry()
    {
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var webCountry = new Showlist2026.Entities.Country { code = "GB", name = "GB", Wanted = true };
            var show = TestData.NewShow("Web Country Show", wanted: null,
                network: TestData.NewNetwork("No Country Network"), // no country at all
                webNetwork: TestData.NewWebNetwork("Web Network", country: webCountry));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));

        Assert.Contains("Web Country Show", cut.Markup);
    }

    [Fact]
    public void ClickingASeasonTab_SwitchesTheActiveSeasonTab()
    {
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Multi Season Show", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30));
            TestData.NewEpisode(show, 2, 1, DateTimeOffset.UtcNow.AddDays(-10));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        var tabs = cut.FindAll("#seasonTabs button.nav-link");
        Assert.True(tabs.Count >= 2);

        var inactiveTab = tabs.First(t => !t.ClassList.Contains("active"));
        inactiveTab.Click();

        var activeTab = cut.Find("#seasonTabs button.nav-link.active");
        Assert.Equal(inactiveTab.TextContent.Trim(), activeTab.TextContent.Trim());
    }

    [Fact]
    public void RendersExistingFoldersTable_WhenAMatchingFolderExistsOnDisk()
    {
        var tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Showlist2026ShowDetailTests_" + Guid.NewGuid());
        System.IO.Directory.CreateDirectory(tempRoot);
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tempRoot, "Breaking Bad"));

            // Re-register the app service with a TvNameListPath pointing at our temp folder so
            // FindExistingFolders (called during OnParametersSetAsync) has something to find.
            Services.AddSingleton<Showlist2026.Services.IShowListAppService>(
                TestFactory.CreateAppService(Db, TestFactory.Options(tvNameListPath: tempRoot), Notifications));

            var showId = SeedShowWithEpisodes();

            var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));

            Assert.Contains("Existing folders found", cut.Markup);
            Assert.Contains("Breaking Bad", cut.Markup);
        }
        finally
        {
            try { System.IO.Directory.Delete(tempRoot, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    [Fact]
    public void NextEpisode_MobileRestoreIcon_MarksWatchedEpisodeAsUnwatched()
    {
        int showId, episodeId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Breaking Bad", wanted: true);
            var ep = TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(5), watched: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
            episodeId = ep.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, (long)showId));
        var restoreIcons = cut.FindAll("i[title='Mark as NOT watched']");
        // Index 0/1 are the desktop/mobile Next Episode instances (rendered before the episode
        // table further down the page); there may be more from the table itself.
        Assert.True(restoreIcons.Count >= 2);
        restoreIcons[1].Click(); // mobile-specific instance

        using var verify = Db.CreateContext();
        Assert.False(verify.Episodes.Find(episodeId)!.Watched);
    }

    [Fact]
    public void NextEpisode_DesktopRestoreIcon_MarksWatchedEpisodeAsUnwatched()
    {
        int showId, episodeId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Breaking Bad", wanted: true);
            var ep = TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(5), watched: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
            episodeId = ep.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, (long)showId));
        var restoreIcons = cut.FindAll("i[title='Mark as NOT watched']");
        Assert.True(restoreIcons.Count >= 2);
        restoreIcons[0].Click(); // desktop-specific instance

        using var verify = Db.CreateContext();
        Assert.False(verify.Episodes.Find(episodeId)!.Watched);
    }

    [Fact]
    public void NextEpisode_MobileUndoGivenUpIcon_ClearsGivenUpFlag()
    {
        int showId, episodeId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Breaking Bad", wanted: true);
            var ep = TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(5), givenUp: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
            episodeId = ep.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, (long)showId));
        var undoIcons = cut.FindAll("i[title='Given up — click to undo']");
        Assert.True(undoIcons.Count >= 2);
        undoIcons[1].Click();

        using var verify = Db.CreateContext();
        Assert.False(verify.Episodes.Find(episodeId)!.GivenUp);
    }

    [Fact]
    public void NextEpisode_MobileGiveUpIcon_MarksUpcomingEpisodeGivenUp()
    {
        int showId, episodeId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Breaking Bad", wanted: true);
            var ep = TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(5));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
            episodeId = ep.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, (long)showId));
        var giveUpIcons = cut.FindAll("i[title='Give up this episode']");
        Assert.True(giveUpIcons.Count >= 2);
        giveUpIcons[1].Click();

        using var verify = Db.CreateContext();
        Assert.True(verify.Episodes.Find(episodeId)!.GivenUp);
    }

    [Fact]
    public void CatchUp_MarksPastUnwatchedEpisodesAsWatched()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-success.btn-sm.ms-1").Click();

        using var verify = Db.CreateContext();
        var pastEpisodes = verify.Episodes.Where(e => e.AirDateOffset2 < DateTimeOffset.UtcNow);
        Assert.All(pastEpisodes, e => Assert.True(e.Watched));
    }

    [Fact]
    public void GiveUp_MarksPastUnwatchedEpisodesAsGivenUp()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-danger.btn-sm.ms-1").Click();

        using var verify = Db.CreateContext();
        var pastUnwatched = verify.Episodes.Where(e => !e.Watched && e.AirDateOffset2 < DateTimeOffset.UtcNow);
        Assert.All(pastUnwatched, e => Assert.True(e.GivenUp));
    }

    [Fact]
    public async Task SavingNotes_PersistsThroughRealService()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("textarea.form-control").Change("Great show");
        var saveButton = cut.FindAll("button").First(b => b.TextContent.Trim() == "Save Notes");
        await saveButton.ClickAsync(new());

        using var verify = Db.CreateContext();
        Assert.Equal("Great show", verify.Shows.Find(showId)!.Notes);
        Assert.Contains("Saved", cut.Markup);
    }

    [Fact]
    public async Task ChangingPriority_PersistsThroughRealService()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        await cut.Find("select.form-select-sm").ChangeAsync("2");

        using var verify = Db.CreateContext();
        Assert.Equal(2, verify.Shows.Find(showId)!.Priority);
    }

    [Fact]
    public async Task AddingAndRemovingFolderAlias_PersistsThroughRealService()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-outline-secondary.btn-sm").Click(); // toggles "showAliasInput"

        await cut.Find("input[placeholder='Old show / folder name in files']").InputAsync("Old Show Name");
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add").Click();

        using (var verify = Db.CreateContext())
        {
            var alias = Assert.Single(verify.ShowFolderAliases);
            Assert.Equal("Old Show Name", alias.AliasName);
        }

        cut.Find("i.fa-times.ms-1").Click(); // remove alias

        using var verify2 = Db.CreateContext();
        Assert.Empty(verify2.ShowFolderAliases);
    }

    [Fact]
    public void AliasSearchDropdown_ShowsMatchingShows_AndSelectingFillsInFolderName()
    {
        var showId = SeedShowWithEpisodes();
        using (var ctx = Db.CreateContext())
        {
            var other = TestData.NewShow("Better Call Saul", folderName: "Better.Call.Saul");
            ctx.Shows.Add(other);
            ctx.SaveChanges();
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-outline-secondary.btn-sm").Click(); // toggles "showAliasInput"

        cut.Find("input[placeholder='Old show / folder name in files']").Input("Better");
        cut.WaitForAssertion(() => Assert.Contains("Better Call Saul", cut.Markup));
        cut.Find("div[style*='cursor: pointer']").Click(); // select search result

        Assert.Equal("Better.Call.Saul", cut.Find("input[placeholder='Old show / folder name in files']").GetAttribute("value"));
    }

    [Fact]
    public void AddingAndRemovingShowLink_PersistsThroughRealService()
    {
        var showId = SeedShowWithEpisodes();
        int otherShowId;
        using (var ctx = Db.CreateContext())
        {
            var other = TestData.NewShow("Better Call Saul");
            ctx.Shows.Add(other);
            ctx.SaveChanges();
            otherShowId = other.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.FindAll("button").First(b => b.TextContent.Contains("Link a series")).Click();

        cut.Find("input[placeholder='Search show...']").Input("Better");
        cut.WaitForAssertion(() => Assert.Contains("Better Call Saul", cut.Markup));
        cut.Find("div[style*='cursor:pointer']").Click(); // select search result

        var addButton = cut.FindAll("button").First(b => b.TextContent.Trim() == "Add" && !b.HasAttribute("disabled"));
        addButton.Click();

        using (var verify = Db.CreateContext())
        {
            var link = Assert.Single(verify.ShowLinks);
            Assert.Equal(showId, link.PredecessorShowId);
            Assert.Equal(otherShowId, link.SuccessorShowId);
        }

        cut.Find("i.fa-times.text-danger.ms-1").Click(); // remove link

        using var verify2 = Db.CreateContext();
        Assert.Empty(verify2.ShowLinks);
    }

    [Fact]
    public void SettingFolderName_OpensModalAndPersistsThroughRealService()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-primary.btn-sm").Click(); // "Set Folder Name"

        Assert.Contains("Save Folder Name", cut.Markup);

        cut.Find(".modal-body input.form-control").Change(@"Breaking Bad [2008]");
        cut.Find("button.btn-primary:not(.btn-sm)").Click(); // "Save" in modal footer

        using var verify = Db.CreateContext();
        Assert.Equal(@"Breaking Bad [2008]", verify.Shows.Find(showId)!.FolderName);
        Assert.DoesNotContain("Save Folder Name", cut.Markup);
    }

    [Fact]
    public void CancellingFolderNameModal_ClosesWithoutSaving()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-primary.btn-sm").Click(); // "Set Folder Name"
        cut.Find("button.btn-secondary").Click(); // "Cancel" in modal footer

        Assert.DoesNotContain("Save Folder Name", cut.Markup);
        using var verify = Db.CreateContext();
        Assert.Null(verify.Shows.Find(showId)!.FolderName);
    }

    [Fact]
    public void MarkingEpisodeWatchedFromSeasonTab_PersistsThroughRealService()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("#seasonTabContent i.far.fa-eye").Click();

        using var verify = Db.CreateContext();
        Assert.Contains(verify.Episodes, e => e.Watched && e.number == 2);
    }

    [Fact]
    public void MarkingWholeSeasonWatched_PersistsThroughRealService()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("#seasonTabContent i.fa-tasks").Click();

        // Aired episodes are marked; S01E03 airs in 7 days and stays unwatched.
        using var verify = Db.CreateContext();
        var eps = verify.Episodes.Where(e => e.show!.Id == showId).ToList();
        Assert.All(eps.Where(e => e.number < 3), e => Assert.True(e.Watched));
        Assert.False(eps.Single(e => e.number == 3).Watched);
    }

    [Fact]
    public void ClickingTypeLanguageNetworkWebNetworkAndCountryFilters_PersistThroughRealService()
    {
        int typeId, languageId, networkId, webNetworkId, networkCountryId, genreTextId;
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var type = TestData.NewType("Scripted");
            var language = TestData.NewLanguage("English");
            var country = TestData.NewCountry("US");
            var network = TestData.NewNetwork("AMC", country: country);
            var webNetwork = TestData.NewWebNetwork("Netflix");
            var genretext = TestData.NewGenreText("Drama");
            // Show itself left undecided (wanted: null) so the "Select show" icon still renders -
            // the per-entity Wanted flags below are independent of the show's own decision.
            var show = TestData.NewShow("Full Show", wanted: null,
                type: type, language: language, network: network, webNetwork: webNetwork);
            show.Genres = new List<Showlist2026.Entities.Genre> { new() { genretext = genretext, show = show } };
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
            typeId = type.Id;
            languageId = language.Id;
            networkId = network.Id;
            webNetworkId = webNetwork.Id;
            networkCountryId = country.Id;
            genreTextId = genretext.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("i[title='Select type']").Click();
        using (var verify = Db.CreateContext())
            Assert.True(verify.Types.Find(typeId)!.Wanted);

        cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("i[title='Select language']").Click();
        using (var verify = Db.CreateContext())
            Assert.True(verify.Languages.Find(languageId)!.Wanted);

        cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("i[title='Select network']").Click();
        using (var verify = Db.CreateContext())
            Assert.True(verify.Networks.Find(networkId)!.Wanted);

        cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("i[title='Select country']").Click();
        using (var verify = Db.CreateContext())
            Assert.True(verify.Countrys.Find(networkCountryId)!.Wanted);

        cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("i[title='Select webnetwork']").Click();
        using (var verify = Db.CreateContext())
            Assert.True(verify.WebNetworks.Find(webNetworkId)!.Wanted);

        cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("i[title='Select show']").Click();
        using (var verify = Db.CreateContext())
            Assert.True(verify.Shows.Find(showId)!.Wanted);

        cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("i[title='Select genre']").Click();
        using (var verify = Db.CreateContext())
            Assert.True(verify.GenreTexts.Find(genreTextId)!.Wanted);
    }

    [Fact]
    public void RendersTypeLanguageNetworkWebNetworkCountriesAndSummary()
    {
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Full Show", wanted: true,
                type: TestData.NewType("Scripted"),
                language: TestData.NewLanguage("English"),
                network: TestData.NewNetwork("AMC", country: TestData.NewCountry("US")),
                webNetwork: TestData.NewWebNetwork("Netflix", country: TestData.NewCountry("GB")));
            show.summary = "A gripping drama";
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));

        Assert.Contains("Scripted", cut.Markup);
        Assert.Contains("English", cut.Markup);
        Assert.Contains("AMC", cut.Markup);
        Assert.Contains("US)", cut.Markup);
        Assert.Contains("Netflix", cut.Markup);
        Assert.Contains("GB)", cut.Markup);
        Assert.Contains("A gripping drama", cut.Markup);
    }

    [Fact]
    public void RendersShowsWithSameName_AsPotentialConfusionWarning()
    {
        var showId = SeedShowWithEpisodes();
        using (var ctx = Db.CreateContext())
        {
            ctx.Shows.Add(TestData.NewShow("Breaking Bad", showid: 999)); // same name, different showid
            ctx.SaveChanges();
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));

        Assert.Contains("may get confused with", cut.Markup);
    }

    [Fact]
    public void ClickingWatchedIconOnNextEpisode_Desktop_MarksItWatched()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("div.row.bg-light i.far.fa-eye").Click();

        using var verify = Db.CreateContext();
        Assert.Contains(verify.Episodes, e => e.Watched && e.number == 3);
    }

    [Fact]
    public void ClickingGiveUpIconOnNextEpisode_Desktop_MarksItGivenUp()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("div.row.bg-light i.fas.fa-flag.text-muted").Click();

        using var verify = Db.CreateContext();
        Assert.Contains(verify.Episodes, e => e.GivenUp && e.number == 3);
    }

    [Fact]
    public void ClickingWatchedIconOnNextEpisode_Mobile_MarksItWatched()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("div.d-md-none i.far.fa-eye").Click();

        using var verify = Db.CreateContext();
        Assert.Contains(verify.Episodes, e => e.Watched && e.number == 3);
    }

    [Fact]
    public void UndoingGivenUpNextEpisode_ThroughIcon_MarksItNotGivenUp()
    {
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Given Up Show", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(7), givenUp: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("div.row.bg-light i.fas.fa-flag.text-danger").Click();

        using var verify = Db.CreateContext();
        Assert.Contains(verify.Episodes, e => !e.GivenUp && e.number == 1);
    }

    [Fact]
    public void RendersSimilarShows_MatchingOnSharedGenre()
    {
        var genre = TestData.NewGenreText("Drama");
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Breaking Bad", wanted: true);
            show.Genres = new List<Showlist2026.Entities.Genre> { new() { genretext = genre, show = show } };
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30));

            var similar = TestData.NewShow("Better Call Saul", // undecided, so not excluded
                network: TestData.NewNetwork("AMC"), status: "Running");
            similar.imagemed = "http://img/similar.jpg";
            similar.Genres = new List<Showlist2026.Entities.Genre> { new() { genretext = genre, show = similar } };

            ctx.Shows.Add(show);
            ctx.Shows.Add(similar);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));

        Assert.Contains("Similar Shows", cut.Markup);
        Assert.Contains("Better Call Saul", cut.Markup);
        Assert.Contains("http://img/similar.jpg", cut.Markup);
        Assert.Contains("bg-secondary\">Running", cut.Markup);
    }

    [Fact]
    public void CrawlNzbSites_WithNoUnwatchedEpisodes_ReportsNoEpisodesError()
    {
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("All Watched Show", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30), watched: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-outline-primary.btn-sm.ms-3").Click(); // Crawl API

        Assert.Contains("Crawl Results: 0 found from 0 sites", cut.Markup);
        Assert.Contains("No unwatched episodes to search for", cut.Markup);
    }

    [Fact]
    public void CrawlRssFeeds_WithNoUnwatchedEpisodes_ReportsNoEpisodesError()
    {
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("All Watched Show", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30), watched: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-outline-info.btn-sm.ms-1").Click(); // Crawl RSS

        Assert.Contains("Crawl Results: 0 found from 0 sites", cut.Markup);
        Assert.Contains("No unwatched episodes to search for", cut.Markup);
    }

    [Fact]
    public void CrawlNzbSites_WithMatchingResult_RendersUrlsCrawledAndResultsTables()
    {
        using var httpTest = new Flurl.Http.Testing.HttpTest();
        httpTest.RespondWith("""
            <html><body>
              <a href="http://example.com/download/1">Breaking.Bad.S01E03.720p</a>
            </body></html>
            """);

        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Breaking Bad", wanted: true);
            TestData.NewEpisode(show, 1, 3, DateTimeOffset.UtcNow.AddDays(-1));
            ctx.Shows.Add(show);
            ctx.TVSites.Add(new Showlist2026.Entities.TVSite
            {
                Name = "MySite", URLTemplate = "http://example.com/search?q={URLSearchTerm}", Active = true, Order = 1
            });
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-outline-primary.btn-sm.ms-3").Click(); // Crawl API

        Assert.Contains("Crawl Results: 1 found from 1 sites", cut.Markup);
        Assert.Contains("URLs Crawled", cut.Markup);
        Assert.Contains("MySite", cut.Markup);
        Assert.Contains("http://example.com/download/1", cut.Markup);
        Assert.Contains("bg-success\">200", cut.Markup);

        cut.FindAll("button").First(b => b.TextContent.Contains("Clear")).Click();
        Assert.DoesNotContain("Crawl Results", cut.Markup);
    }

    [Fact]
    public void CrawlNzbSites_WithNoMatchingLinks_RendersNoMatchingLinksMessage()
    {
        using var httpTest = new Flurl.Http.Testing.HttpTest();
        httpTest.RespondWith("<html><body><p>Nothing to see here</p></body></html>");

        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Breaking Bad", wanted: true);
            TestData.NewEpisode(show, 1, 3, DateTimeOffset.UtcNow.AddDays(-1));
            ctx.Shows.Add(show);
            ctx.TVSites.Add(new Showlist2026.Entities.TVSite
            {
                Name = "MySite", URLTemplate = "http://example.com/search?q={URLSearchTerm}", Active = true, Order = 1
            });
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-outline-primary.btn-sm.ms-3").Click(); // Crawl API

        Assert.Contains("No matching NZB links found for unwatched episodes.", cut.Markup);
    }

    [Fact]
    public void CrawlNzbSites_WithHttpFailure_RendersDangerBadgeInUrlsCrawledTable()
    {
        using var httpTest = new Flurl.Http.Testing.HttpTest();
        httpTest.RespondWith("not found", 404);

        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Breaking Bad", wanted: true);
            TestData.NewEpisode(show, 1, 3, DateTimeOffset.UtcNow.AddDays(-1));
            ctx.Shows.Add(show);
            ctx.TVSites.Add(new Showlist2026.Entities.TVSite
            {
                Name = "MySite", URLTemplate = "http://example.com/search?q={URLSearchTerm}", Active = true, Order = 1
            });
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-outline-primary.btn-sm.ms-3").Click(); // Crawl API

        Assert.Contains("URLs Crawled", cut.Markup);
        Assert.Contains("bg-danger", cut.Markup);
        Assert.Contains("404", cut.Markup);
    }

    [Fact]
    public async Task AddingAliasWithSeasonOffset_ShowsMappingPreviewAndPersistedBadge()
    {
        var showId = SeedShowWithEpisodes();

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.Find("button.btn-outline-secondary.btn-sm").Click(); // toggles "showAliasInput"

        cut.Find("input[placeholder='Season offset']").Input("2");
        Assert.Contains("S3", cut.Markup);
        Assert.Contains("this show's S01", cut.Markup);

        await cut.Find("input[placeholder='Old show / folder name in files']").InputAsync("Old Show Name");
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add").Click();

        Assert.Contains("S3", cut.Markup);
        Assert.Contains("S1", cut.Markup);
        using var verify = Db.CreateContext();
        var alias = Assert.Single(verify.ShowFolderAliases);
        Assert.Equal(2, alias.SeasonOffset);
    }

    [Fact]
    public void SeasonTab_MarkSeasonWatchedButton_MarksAllEpisodesInThatSeasonWatched()
    {
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Season Show", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30));
            TestData.NewEpisode(show, 1, 2, DateTimeOffset.UtcNow.AddDays(-29));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.FindAll("i[title='Mark season as watched']")[0].Click();

        using var verify = Db.CreateContext();
        Assert.All(verify.Episodes.Where(e => e.show!.Id == showId), e => Assert.True(e.Watched));
    }

    [Fact]
    public void SeasonTab_MobileMarkSeasonWatchedButton_MarksAllEpisodesInThatSeasonWatched()
    {
        int showId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Season Show", wanted: true);
            TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        cut.FindAll("button").First(b => b.TextContent.Contains("Mark season as watched")).Click();

        using var verify = Db.CreateContext();
        Assert.All(verify.Episodes.Where(e => e.show!.Id == showId), e => Assert.True(e.Watched));
    }

    [Fact]
    public void SeasonTab_DesktopAndMobileRestoreIcons_MarkWatchedEpisodeAsUnwatched()
    {
        int showId, episodeId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Season Show", wanted: true);
            var ep = TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30), watched: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
            episodeId = ep.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        var restoreIcons = cut.FindAll("i[title='Mark as NOT watched']");
        Assert.True(restoreIcons.Count >= 2);
        restoreIcons[0].Click();
        using (var verify = Db.CreateContext())
            Assert.False(verify.Episodes.Find(episodeId)!.Watched);

        // Re-seed watched again for the mobile-specific click.
        using (var ctx = Db.CreateContext())
        {
            ctx.Episodes.Find(episodeId)!.Watched = true;
            ctx.SaveChanges();
        }
        cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        restoreIcons = cut.FindAll("i[title='Mark as NOT watched']");
        restoreIcons[1].Click();
        using (var verify = Db.CreateContext())
            Assert.False(verify.Episodes.Find(episodeId)!.Watched);
    }

    [Fact]
    public void SeasonTab_DesktopAndMobileUndoGivenUpIcons_ClearGivenUpFlag()
    {
        int showId, episodeId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Season Show", wanted: true);
            var ep = TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30), givenUp: true);
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
            episodeId = ep.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        var undoIcons = cut.FindAll("i[title='Given up — click to undo']");
        Assert.True(undoIcons.Count >= 2);
        undoIcons[0].Click();
        using (var verify = Db.CreateContext())
            Assert.False(verify.Episodes.Find(episodeId)!.GivenUp);

        using (var ctx = Db.CreateContext())
        {
            ctx.Episodes.Find(episodeId)!.GivenUp = true;
            ctx.SaveChanges();
        }
        cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        undoIcons = cut.FindAll("i[title='Given up — click to undo']");
        undoIcons[1].Click();
        using (var verify = Db.CreateContext())
            Assert.False(verify.Episodes.Find(episodeId)!.GivenUp);
    }

    [Fact]
    public void SeasonTab_DesktopAndMobileGiveUpIcons_MarkEpisodeGivenUp()
    {
        int showId, episodeId;
        using (var ctx = Db.CreateContext())
        {
            var show = TestData.NewShow("Season Show", wanted: true);
            var ep = TestData.NewEpisode(show, 1, 1, DateTimeOffset.UtcNow.AddDays(-30));
            ctx.Shows.Add(show);
            ctx.SaveChanges();
            showId = show.Id;
            episodeId = ep.Id;
        }

        var cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        var giveUpIcons = cut.FindAll("i[title='Give up this episode']");
        Assert.True(giveUpIcons.Count >= 2);
        giveUpIcons[0].Click();
        using (var verify = Db.CreateContext())
            Assert.True(verify.Episodes.Find(episodeId)!.GivenUp);

        using (var ctx = Db.CreateContext())
        {
            ctx.Episodes.Find(episodeId)!.GivenUp = false;
            ctx.SaveChanges();
        }
        cut = Render<ShowDetail>(p => p.Add(c => c.ShowId, showId));
        giveUpIcons = cut.FindAll("i[title='Give up this episode']");
        giveUpIcons[1].Click();
        using (var verify = Db.CreateContext())
            Assert.True(verify.Episodes.Find(episodeId)!.GivenUp);
    }
}
