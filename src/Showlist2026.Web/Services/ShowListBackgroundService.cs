using System.Text.RegularExpressions;
using Flurl.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Showlist2026.Configuration;
using Showlist2026.Data;
using Showlist2026.Entities;
using Showlist2026.Models;
using Showlist2026.TVMaze.TVMazeEpisodes;
using Showlist2026.TVMaze.TVMazePage;
using Country = Showlist2026.Entities.Country;
using Network = Showlist2026.Entities.Network;
using Type = Showlist2026.Entities.Type;

namespace Showlist2026.Services
{
    public class ShowListBackgroundService : IShowListBackgroundService
    {
        private readonly ShowlistDbContext _db;
        private readonly ILogger<ShowListBackgroundService> _logger;
        private readonly ShowlistOptions _options;
        private readonly INotificationService _notifications;
        private readonly JobLocks _locks;

        /// <summary>
        /// How long to back off when TVMaze answers 429 (it allows about 20 calls per 10 seconds).
        /// Settable so tests don't have to sit through it.
        /// </summary>
        internal TimeSpan RateLimitDelay { get; set; } = TimeSpan.FromSeconds(10);
        private const int MaxRateLimitRetries = 3;

        // `locks` is the app-wide singleton in production; when omitted (tests, ad-hoc use) the
        // instance gets its own private gates.
        public ShowListBackgroundService(ShowlistDbContext db, ILogger<ShowListBackgroundService> logger,
            IOptions<ShowlistOptions> options, INotificationService notifications, JobLocks? locks = null)
        {
            _db = db;
            _logger = logger;
            _options = options.Value;
            _notifications = notifications;
            _locks = locks ?? new JobLocks();
        }

        /// <summary>
        /// Runs <paramref name="work"/> only if no other job holding <paramref name="gate"/> is
        /// running. By default a busy gate means skip (returns false) - the next scheduled run
        /// picks the work up. Pass <paramref name="wait"/> for jobs that must not be starved.
        /// </summary>
        private async Task<bool> RunExclusive(SemaphoreSlim gate, string jobName, Func<Task<bool>> work,
            TimeSpan? wait = null)
        {
            if (!await gate.WaitAsync(wait ?? TimeSpan.Zero))
            {
                _logger.LogInformation("{Job} skipped: a conflicting job is still running", jobName);
                return false;
            }
            try
            {
                return await work();
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// GETs JSON from TVMaze, waiting and retrying when it rate-limits us. Only the episode
        /// fetch used to do this: every other call just failed on a 429 and went straight on to the
        /// next one, so a refresh skipped long runs of networks and shows - and as followed shows
        /// are first in the queue, they were the ones skipped. Other errors go to the caller.
        /// </summary>
        private async Task<T> GetTvMazeJson<T>(string url)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await url.GetJsonAsync<T>();
                }
                catch (FlurlHttpException ex) when (ex.StatusCode == 429 && attempt <= MaxRateLimitRetries)
                {
                    await Task.Delay(RateLimitDelay);
                }
            }
        }

        /// <summary>
        /// Stops tracking shows, their episodes and genres once they have been saved. A refresh
        /// covers tens of thousands of shows in one DbContext; keeping them all tracked made every
        /// periodic save re-scan everything loaded so far and held it in memory for hours.
        /// The small lookup tables (networks, genres' texts, ...) stay tracked.
        /// </summary>
        private void ForgetSavedShows()
        {
            foreach (var entry in _db.ChangeTracker.Entries()
                         .Where(e => e.Entity is Show or Episode or Genre or TouchFile)
                         .ToList())
                entry.State = EntityState.Detached;
        }

        public Task<bool> RefreshNetworks() =>
            RunExclusive(_locks.ShowData, "RefreshNetworks", () => RefreshNetworksCore());
        public Task<bool> RefreshShows() =>
            RunExclusive(_locks.ShowData, "RefreshShows", () => RefreshShowsCore());
        // Only writes FolderName, which the refresh jobs no longer touch, so it needs no gate.
        public Task<bool> PopulateShowFolderNames() => PopulateShowFolderNamesCore();
        // Hourly and cheap, but it is what queues work for RefreshShows: if it simply skipped
        // whenever a long refresh was running it could be starved for hours, so it waits.
        public Task<bool> RefreshShowDates() =>
            RunExclusive(_locks.ShowData, "RefreshShowDates", () => RefreshShowDatesCore(), TimeSpan.FromMinutes(30));
        public Task<bool> ShowDownloadedJob() =>
            RunExclusive(_locks.Files, "ShowDownloadedJob", () => ShowDownloadedJobCore());
        public Task<bool> ScanDirectoryFull(string directory) =>
            RunExclusive(_locks.Files, "ScanDirectoryFull", () => ScanDirectoryFullCore(directory));
        public Task<bool> ResolveAliasFolders() =>
            RunExclusive(_locks.Files, "ResolveAliasFolders", () => ResolveAliasFoldersCore());
        /// <summary>
        /// Refreshes every TVMaze show page (at least 200). Can take hours, so the Admin page
        /// queues it on Hangfire rather than running it inside the browser connection.
        /// </summary>
        public async Task<bool> RefreshAllShowPages()
        {
            int max = GetEstimatedPageMax();
            if (max < 200) max = 200;
            // Hangfire records any job that returns as Succeeded, whatever it returns. Throw so a
            // run that didn't happen (another show-data job held the lock) or missed pages shows
            // as Failed on the dashboard, and Hangfire's automatic retry runs it again later.
            if (!await RefreshShowPage(0, max))
                throw new InvalidOperationException(
                    "Refresh Show Pages did not complete: another show-data job was running, or some pages could not be fetched from TVMaze (see the log). Hangfire will retry it.");
            return true;
        }
        public Task<bool> RefreshShowPage(int pagenofrom, int pagenoto) =>
            RunExclusive(_locks.ShowData, "RefreshShowPage", () => RefreshShowPageCore(pagenofrom, pagenoto));


        public HomePageStats HomePageStats()
        {
            HomePageStats hps = new HomePageStats();

            hps.shows = _db.Shows.Count();
            hps.episodes = _db.Episodes.Count();

            hps.watchedEpisodes = _db.Episodes.Count(e => e.Watched);

            return hps;
        }


        // Takes in a page number and processes the 250 shows per page
        private async Task<bool> RefreshNetworksCore()
        {
            List<Network> nlist = _db.Networks.ToList();
            List<Country> clist = _db.Countrys.ToList();

            long maxnet = 1800; // max networks in origin db at time of writing, used for initial load

            if (nlist.Any(a => a.networkid > maxnet))
            {
                maxnet = nlist.Max(a => a.networkid) + 50; //Allow for 50 new per path (the seq often jumps)
            }


            long i = 0;
                while (i < maxnet)
                {
                    i++;
                    try
                    {
                        TVMaze.TVMazePage.Network nwork = await GetTvMazeJson<TVMaze.TVMazePage.Network>(
                            $"{_options.TvMazeBaseUrl}/networks/{i}");
                        Network s = nlist.FirstOrDefault(a => a.networkid == nwork.Id);
                        if (nwork.Country == null)
                        {
                            nwork.Country = new TVMaze.TVMazePage.Country(){Code="??", Name="Unknown", Timezone = "Unknown"};
                        }
                        Country c = clist.FirstOrDefault(a => a.code == nwork.Country.Code);

                        if (c == null)
                        {
                            c = new Country() { code = nwork.Country.Code, name = nwork.Country.Name };
                            clist.Add(c);
                        }


                    if (s == null)
                        {
                            Network snew = new Network()
                            {
                                networkid = nwork.Id,
                                name = nwork.Name,
                                timezone = nwork.Country.Timezone,
                                country = c

                            };
                            _db.Add(snew);
                        }
                        else
                        {
                            s.name = nwork.Name;
                            s.timezone = nwork.Country.Timezone;
                            if (s.country == null && nwork.Country != null)
                            {
                                s.country = c;
                            }
                            // s is tracked (loaded above), so only the changed columns are saved.
                            // _db.Update(s) would mark every column modified and write back a
                            // stale Wanted if the user changed this network's filter mid-run.
                        }
                    }
                    catch (FlurlHttpException e) when (e.StatusCode == 404)
                    {
                        // Ids have gaps; a missing one is normal.
                        _logger.LogDebug("No TVMaze network with id {NetworkId}", i);
                    }
                    catch (Exception e)
                    {
                        _logger.LogWarning(e, "Failed to refresh network {NetworkId}", i);
                    }
                }


            await _db.SaveChangesAsync();
            return true;

        }
        public async Task<bool> RefreshWebNetworks()
        {
            return true;
        }


        public async Task<bool> RefreshShowEpisodes(Show show)
        {
            List<EpisodeData> eps= new List<EpisodeData>();
            // Always request specials - the cull below deletes any stored episode missing from
            // the response, so a fetch without specials would wipe them (and their watched state).
            var episodesUrl = $"{_options.TvMazeBaseUrl}/shows/" + show.showid.ToString() + "/episodes?specials=1";
            try
            {
                eps = await GetTvMazeJson<List<EpisodeData>>(episodesUrl);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Failed to fetch episodes for show {ShowId} ({ShowName})", show.showid, show.name);
                return false;
            }

            //Cull removed episodes
            if (show.Episodes == null)
            {
                show.Episodes = new List<Episode>();
            }

            // An empty list for a show that has episodes is almost always a TVMaze hiccup, not
            // every episode being withdrawn - culling on it deleted the whole show's episodes and
            // their watched state. Keep what we have and retry on the next run.
            if (eps.Count == 0 && show.Episodes.Count > 0)
            {
                _logger.LogWarning("TVMaze returned no episodes for show {ShowId} ({ShowName}), which has {Count}; keeping them",
                    show.showid, show.name, show.Episodes.Count);
                return false;
            }

            var tvMazeIds = eps.Select(x => x.Id).ToHashSet();
            List<Episode> showstodelete = show.Episodes.Where(xe => !tvMazeIds.Contains(xe.episodeid)).ToList();

            // TVMaze sometimes replaces an episode with a new id at the same S/E (re-entered or
            // merged). Remember the user's state and file links by S/E so the replacement inherits
            // them instead of the episode silently reverting to unwatched.
            var carriedState = new Dictionary<(long? season, long? number), (bool watched, bool givenUp)>();
            var carriedTouchFiles = new Dictionary<(long? season, long? number), List<TouchFile>>();
            foreach (var xe in showstodelete)
                if (xe.Watched || xe.GivenUp)
                    carriedState.TryAdd((xe.season, xe.number), (xe.Watched, xe.GivenUp));

            if (showstodelete.Count > 0)
            {
                // Episode.show is an optional FK, so merely removing from show.Episodes would just
                // null showId and leave an orphaned row behind. Delete the rows outright, first
                // detaching any TouchFiles that point at them (the FK has no cascade).
                var deleteById = showstodelete.Where(x => x.Id != 0).ToDictionary(x => x.Id);
                if (deleteById.Count > 0)
                {
                    var deleteIds = deleteById.Keys.ToList();
                    var touchFiles = _db.TouchFiles
                        .Where(t => t.Episode != null && deleteIds.Contains(t.Episode.Id))
                        .Select(t => new { TouchFile = t, EpisodeId = t.Episode!.Id })
                        .ToList();
                    foreach (var x in touchFiles)
                    {
                        var t = x.TouchFile;
                        // Null the FK itself: the navigation may not be loaded, in which
                        // case assigning null to it would not register as a change.
                        t.Episode = null;
                        _db.Entry(t).Property("EpisodeId").CurrentValue = null;

                        var old = deleteById[x.EpisodeId];
                        var key = (old.season, old.number);
                        if (!carriedTouchFiles.TryGetValue(key, out var list))
                            carriedTouchFiles[key] = list = new List<TouchFile>();
                        list.Add(t);
                    }
                }

                foreach (Episode xe in showstodelete)
                {
                    show.Episodes.Remove(xe);
                    if (_db.Entry(xe).State != EntityState.Detached)
                        _db.Remove(xe);
                }
            }

            // Dictionary lookup: FirstOrDefault per TVMaze episode was O(n^2) - tens of millions of
            // comparisons for long-running soaps with thousands of episodes.
            var byTvMazeId = new Dictionary<long, Episode>();
            foreach (var x in show.Episodes) byTvMazeId.TryAdd(x.episodeid, x);

            foreach (EpisodeData e in eps)
            {
                if (!byTvMazeId.TryGetValue(e.Id, out var dbe))
                {
                    dbe = new Episode();
                    show.Episodes.Add(dbe);
                    byTvMazeId[e.Id] = dbe;

                    var key = (e.Season, (long?)(e.Number ?? 0));
                    if (carriedState.Remove(key, out var state))
                    {
                        dbe.Watched = state.watched;
                        dbe.GivenUp = state.givenUp;
                    }
                    if (carriedTouchFiles.Remove(key, out var files))
                        foreach (var t in files) t.Episode = dbe;
                }

                string med="";
                string orig = "";
                if (e.Image != null && e.Image.Medium != null)
                {
                    med = e.Image.Medium.ToString();
                }
                if (e.Image != null && e.Image.Original != null)
                {
                    orig = e.Image.Original.ToString();
                }

                try
                {
                    dbe.episodeid = e.Id;
                    dbe.name = e.Name;
                    dbe.imagemedium = med;
                    dbe.imageoriginal = orig;
                    dbe.summary = e.Summary;
                    dbe.links = e.Links?.Self?.Href;

                    dbe.season = e.Season;
                    dbe.number = e.Number??0;
                    dbe.airdate = e.Airdate;
                    dbe.airtime = e.Airtime?.ToString();
                    dbe.runtime = e.Runtime?.ToString();
                    try
                    {
                        // Clear first: when TVMaze drops an episode's date (postponed to TBA) the
                        // old date used to survive, keeping it on the calendar / airing lists.
                        dbe.AirDateOffset2 = null;
                        if (!string.IsNullOrEmpty(dbe.airdate))
                        {
                            dbe.AirDateOffset2 = DateTimeOffset.Parse(dbe.airdate);
                            DateTimeOffset? oldd = dbe.AirDateOffset2;
                            try
                            {

                                if (!String.IsNullOrEmpty(dbe.airtime))
                                {
                                string[] s = dbe.airtime.Split(":");
                                if (s.Length == 2)
                                {
                                    int h = 0;
                                    int m = 0;
                                    int.TryParse(s[0], out h);
                                    int.TryParse(s[1], out m);
                                    m += (h * 60);
                                    dbe.AirDateOffset2 = dbe.AirDateOffset2?.AddMinutes(m);

                                    }
                                }
                            }
                            catch (Exception exception)
                            {
                                _logger.LogWarning(exception, "Failed to parse airtime for episode {EpisodeId}", e.Id);
                            }
                        }
                    }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(exception, "Failed to parse airdate for episode {EpisodeId}", e.Id);
                    }
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Failed to update episode {EpisodeId} for show {ShowId}", e.Id, show.showid);
                }

                //show.Episodes.Add(dbe);
            }

            return true;
        }

        public Task<bool> BacklogPage() =>
            RunExclusive(_locks.ShowData, nameof(BacklogPage), async () =>
            {
                Show? s = _db.Shows.FirstOrDefault(a => a.needsupdate);
                if (s == null) return false;
                return await RefreshShowPageCore((int)s.page, (int)s.page);
            });

        [Serializable]
        public class Jobparams
        {
            public int Pageno { get; set; }
        }


        public Task<bool> RefreshShowBatch() =>
            RunExclusive(_locks.ShowData, nameof(RefreshShowBatch), RefreshShowBatchCore);

        private async Task<bool> RefreshShowBatchCore()
        {
           long? pmax = _db.Shows.Max(a => a.page);
           var pmaxint = (int)(pmax?? 0);

            //TODO the page limit is not something that should be hardcoded.
            bool ok = true;
            for (int pageno = 0; pageno < pmaxint+1; pageno++)
            {
                // TODO: Previously used background job manager to enqueue PageJob.
                // Now calling RefreshShowPage directly.
                ok &= await RefreshShowPageCore(pageno, pageno);
            }
            return ok;
        }



        public async Task<bool> RefreshShowPage(int pageno)
        {
            return await RefreshShowPage(pageno, pageno);
        }

        // Takes in a page number and processes the 250 shows per page
        private async Task<bool> RefreshShowPageCore(int pagenofrom, int pagenoto)
        {

            // (Previously pre-loaded every show in the page range with all navigations here,
            // but it was never used — the per-show lookup below re-queries. Dropped to save
            // a heavy split query on each call.)
            List<Type> typelist = _db.Types.ToList();
            List<Timezone> timezonelist = _db.Timezones.ToList();
            List<Language> languagelist = _db.Languages.ToList();
            List<GenreText> genretextlist = _db.GenreTexts.ToList();
            List<Network> networklist = _db.Networks
                                .Include(s => s.country).ToList();
            List<WebNetwork> webnetworklist = _db.WebNetworks
                                .Include(s => s.country).ToList();
;
            List<Country> countrylist = _db.Countrys.ToList();


            bool allPagesFetched = true;
            while (pagenofrom <= pagenoto)
            {
                List<TVMazeShowData> shows;
                try
                {
                    shows = await GetTvMazeJson<List<TVMazeShowData>>(
                        $"{_options.TvMazeBaseUrl}/shows?page={pagenofrom}");
                }
                catch (FlurlHttpException ex) when (ex.StatusCode == 404)
                {
                    shows = []; // past the last page: normal, the estimated maximum rounds up
                }
                catch (Exception ex)
                {
                    // Used to be swallowed, so a run with TVMaze unreachable reported success.
                    _logger.LogWarning(ex, "Failed to fetch TVMaze show page {Page}", pagenofrom);
                    allPagesFetched = false;
                    shows = [];
                }

                // One light query says which of the page's shows need no work. Every show used to
                // be loaded with all its episodes (250 heavy queries a page) just to check a flag.
                var pageShowIds = shows.Select(x => x.Id).ToList();
                var upToDate = _db.Shows
                    .Where(x => pageShowIds.Contains(x.showid))
                    .Select(x => new { x.Id, x.showid, x.needsupdate })
                    .ToList()
                    .GroupBy(x => x.showid)
                    .Where(g => !g.OrderBy(x => x.Id).First().needsupdate)
                    .Select(g => g.Key)
                    .ToHashSet();

                foreach (var su in shows)
                {
                    if (upToDate.Contains(su.Id)) continue;

                    Show s = _db.Shows
                        .Where(s => s.showid == su.Id )
                .Include(s => s.Types)
                .Include(s => s.Genres)
                .Include(s => s.WebNetworks)
                .Include(s => s.Networks)
                .Include(s => s.Networks.country)
                .Include(s => s.WebNetworks.country)
                .Include(s => s.Episodes)
                .OrderBy(s => s.Id)
                .AsSplitQuery()
                .FirstOrDefault();


                    if (s == null || s.needsupdate)
                    {


                        if (su.Network == null)
                        {
                            su.Network = new TVMaze.TVMazePage.Network() {Id = -1, Name = "", Country = null};
                        }

                        if (su.WebChannel == null)
                        {
                            su.WebChannel = new TVMaze.TVMazePage.Network() {Id = -1, Name = "", Country = null};
                        }


                        if (su.Network.Country == null)
                        {
                            su.Network.Country = new TVMaze.TVMazePage.Country()
                                {Code = "??", Name = "Unknown", Timezone = "Unknown"};
                        }

                        if (su.WebChannel.Country == null)
                        {
                            su.WebChannel.Country = new TVMaze.TVMazePage.Country()
                                {Code = "??", Name = "Unknown", Timezone = "Unknown"};
                        }


                        if (su.Network.Country.Timezone == null)
                        {
                            // getTimezone never returns null (this NRE'd with no "Unknown" row).
                            su.Network.Country.Timezone = getTimezone(timezonelist, su.Network.Country.Code).timezone;
                        }
                        if (su.WebChannel.Country.Timezone == null)
                        {
                            su.WebChannel.Country.Timezone = getTimezone(timezonelist, su.WebChannel.Country.Code).timezone;
                        }



                        Country c = countrylist.FirstOrDefault(a => a.code == su.Network.Country.Code);
                        if (c == null)
                        {
                            c = new Country() {code = su.Network.Country.Code, name = su.Network.Country.Name};
                            countrylist.Add(c);
                        }

                        Network nw = networklist.FirstOrDefault(a => a.networkid == su.Network.Id);
                        if (nw == null)
                        {
                            nw = new Network()
                            {
                                networkid = su.Network.Id, name = su.Network.Name,
                                timezone = su.Network.Country.Timezone,
                                country = c,
                                tz = getTimezone(timezonelist, su.Network.Country.Code)
                            };
                            networklist.Add(nw);
                        }

                        WebNetwork wnw = webnetworklist.FirstOrDefault(a => a.webid == su.WebChannel.Id);
                        if (wnw == null)
                        {
                            wnw = new WebNetwork()
                            {
                                webid = su.WebChannel.Id, name = su.WebChannel.Name,
                                timezone = su.WebChannel.Country.Timezone,
                                country = GetOrAddCountry(countrylist, su.WebChannel.Country),
                                tz = getTimezone(timezonelist, su.WebChannel.Country.Code)
                            };
                            webnetworklist.Add(wnw);
                        }

                        List<Genre> thisgenre = new List<Genre>();
                        if (su.Genres != null)
                        {
                            foreach (var gx in su.Genres)
                            {
                                Genre g = null;
                                GenreText gt = genretextlist.FirstOrDefault(a => a.genre == gx);
                                if (gt == null)
                                {
                                    gt = new GenreText() { genre = gx };
                                    genretextlist.Add(gt);
                                    _db.Add(gt);
                                    _db.SaveChanges();
                                }

                                // The show's own genres are Included above; this used to scan a list
                                // of every show/genre link in the DB for each genre of each show.
                                g = thisgenre.FirstOrDefault(a => a.genretext == gt)
                                    ?? s?.Genres?.FirstOrDefault(a => a.genretext != null && a.genretext.Id == gt.Id);
                                if (g == null)
                                {
                                    g = new Genre() { genretext = gt, show = s };
                                }

                                if (!thisgenre.Contains(g)) thisgenre.Add(g);
                            }
                        }

                        Type t = typelist.FirstOrDefault(a => a.type == su.Type);
                        if (t == null)
                        {
                            t = new Type() {type = su.Type};
                            typelist.Add(t);
                        }

                        Language l = languagelist.FirstOrDefault(a => a.name == su.Language);
                        if (l == null)
                        {
                            l = new Language() {name = su.Language};
                            languagelist.Add(l);
                        }

                        string url = "";
                        string med = "";
                        string orig = "";
                        if (su.Url != null)
                        {
                            url = su.Url.ToString();
                        }

                        if (su.Image != null && su.Image.Medium != null)
                        {
                            med = su.Image.Medium.ToString();
                        }

                        if (su.Image != null && su.Image.Original != null)
                        {
                            orig = su.Image.Original.ToString();
                        }

                        string days = "";
                        string comma = "";
                        if (su.Schedule != null && su.Schedule.Days != null)
                        {
                            foreach (var d in su.Schedule.Days)
                            {
                                days += comma + d;
                                comma = ",";
                            }
                        }

                        //Show s = slist.FirstOrDefault(a => a.showid == su.Id);
                        bool isNewShow = s == null;
                        if (s == null)
                        {
                            s = new Show()
                            {
                                showid = su.Id,
                                page = pagenofrom,
                                name = su.Name,
                                status = su.Status,
                                updated = su.Updated.ToString(),
                                needsupdate = true,
                                Networks = nw, WebNetworks = wnw,
                                summary = su.Summary,
                                Genres = thisgenre,
                                Types = t,
                                Languages = l,
                                url = url,
                                scheduletime = su.Schedule?.Time,
                                scheduledays = days,
                                premiered = su.Premiered?.ToString(),
                                imagemed = med,
                                imageorig = orig,
                            };
                            // Fix up genre references now that the show exists
                            foreach (var g in thisgenre)
                            {
                                g.show = s;
                            }

                            //Externals contains keys to match other systems
                            if (su.Externals != null)
                            {
                                try
                                {
                                    s.tvrage = su.Externals.Tvrage?.ToString();
                                    s.imdb = su.Externals.Imdb;
                                    s.thetvdb = su.Externals.Thetvdb?.ToString();

                                    if (string.IsNullOrEmpty(s.tvrage)) s.tvrage = null;
                                    if (string.IsNullOrEmpty(s.thetvdb)) s.thetvdb = null;
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "Failed to parse externals for show {ShowId}", su.Id);
                                }
                            }


                        }

                        if (s.needsupdate)
                        {
                            // Remove genres the show no longer has (skip for new shows). Genres that are
                            // still present were reused into thisgenre above and must NOT be removed:
                            // EF keeps a Deleted entity deleted even when re-assigned to s.Genres.
                            if (!isNewShow)
                            {
                                RemoveDroppedGenres(s, thisgenre);
                            }

                            s.name = su.Name;
                            s.status = su.Status;
                            s.updated = su.Updated.ToString();
                            s.page = pagenofrom;
                            s.Networks = nw;
                            s.WebNetworks = wnw;
                            s.summary = su.Summary;
                            s.Genres = thisgenre;
                            s.Types = t;
                            s.Languages = l;

                            s.url = url;
                            s.scheduletime = su.Schedule?.Time;
                            s.scheduledays = days;
                            s.premiered = su.Premiered?.ToString();
                            s.imagemed = med;
                            s.imageorig = orig;

                            //Externals contains keys to match other systems
                            if (su.Externals != null)
                            {
                                try
                                {
                                    s.tvrage = su.Externals.Tvrage?.ToString();
                                    s.imdb = su.Externals.Imdb;
                                    s.thetvdb = su.Externals.Thetvdb?.ToString();

                                    if (string.IsNullOrEmpty(s.tvrage)) s.tvrage = null;
                                    if (string.IsNullOrEmpty(s.thetvdb)) s.thetvdb = null;
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "Failed to parse externals for show {ShowId}", su.Id);
                                }
                            }


                            var epsok = await RefreshShowEpisodes(s);
                            if (epsok)
                            {
                                s.needsupdate = false;
                            }

                            // Existing shows are tracked, so change detection saves just the
                            // columns refreshed here. _db.Update(s) marked EVERY column modified,
                            // writing back stale Wanted/FolderName/Notes/Priority over any edit
                            // made in the UI while this (long) job was running.
                            if (isNewShow)
                                _db.Add(s);
                        }
                    }
                }

                // Save per page: a full refresh is 200+ pages over hours, and saving only at
                // the end lost all of it to any failure or restart part-way through.
                await _db.SaveChangesAsync();
                ForgetSavedShows();
                pagenofrom++;

            }

            return allPagesFetched;

        }


        private async Task<bool> RefreshShowsCore()
        {
            try
            {
                // Only the ids up front; the shows themselves are loaded a chunk at a time below.
                List<int> queue = _db.Shows
                    .Where(s => s.needsupdate)
                    // Followed shows first: the queue covers the whole TVMaze mirror, so a
                    // followed show's new episodes could wait behind thousands of others.
                    .OrderByDescending(s => s.Wanted == true)
                    .ThenByDescending(s => s.updated).ThenBy(s => s.Id)
                    .Take(10000)
                    .Select(s => s.Id)
                    .ToList();

                List<Type> typelist = _db.Types.ToList();
                List<Timezone> timezonelist = _db.Timezones.ToList();
                List<Language> languagelist = _db.Languages.ToList();
                List<GenreText> genretextlist = _db.GenreTexts.ToList();
                List<Network> networklist = _db.Networks.ToList();
                List<WebNetwork> webnetworklist = _db.WebNetworks.ToList();
                List<Country> countrylist = _db.Countrys.ToList();


                // Load, refresh and save SaveEvery shows at a time: a batch can be thousands of
                // shows and take hours under TVMaze's rate limit. Saving only at the end lost the
                // lot to any failure, and loading all of them (with every episode) at the start
                // held it all in memory and worked from hours-old data by the end.
                const int SaveEvery = 25;
                foreach (var chunk in queue.Chunk(SaveEvery))
                {
                List<int> chunkIds = chunk.ToList();
                List<Show> slist = _db.Shows
                    .Where(s => chunkIds.Contains(s.Id) && s.needsupdate)
                    // Genres + Episodes in one query would be their cross product.
                    .AsSplitQuery()
                    .Include(s => s.Types)
                    .Include(s => s.Genres)
                    .Include(s => s.WebNetworks)
                    .Include(s => s.Networks)
                    .Include(s => s.Networks.country)
                    .Include(s => s.WebNetworks.country)
                    .Include(s => s.Episodes)
                    .ToList();

                foreach (Show s in slist.OrderBy(s => chunkIds.IndexOf(s.Id)))
                {
                    TVMazeShowData su = new TVMazeShowData();
                    try
                    {
                        su = await GetTvMazeJson<TVMazeShowData>($"{_options.TvMazeBaseUrl}/shows/{s.showid}");
                    }
                    catch (FlurlHttpException ex) when (ex.StatusCode == 404)
                    {
                        // TVMaze has deleted the show. Without this it kept needsupdate and was
                        // fetched again on every run (every 20 minutes) forever. Its local data and
                        // watched state are kept; only the retry stops.
                        _logger.LogWarning("Show {ShowId} ({ShowName}) no longer exists on TVMaze; no longer refreshing it",
                            s.showid, s.name);
                        s.needsupdate = false;
                        su = null;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Failed to fetch show {ShowId}; will retry next run", s.showid);
                        su = null;
                    }

                    if (su != null && su.Id != 0)
                    {


                        if (s == null || s.needsupdate)
                        {

                            if (su.Network == null)
                            {
                                su.Network = new TVMaze.TVMazePage.Network() {Id = -1, Name = "", Country = null};
                            }

                            if (su.WebChannel == null)
                            {
                                su.WebChannel = new TVMaze.TVMazePage.Network() {Id = -1, Name = "", Country = null};
                            }


                            if (su.Network.Country == null)
                            {
                                su.Network.Country = new TVMaze.TVMazePage.Country()
                                    {Code = "??", Name = "Unknown", Timezone = "Unknown"};
                            }

                            if (su.WebChannel.Country == null)
                            {
                                su.WebChannel.Country = new TVMaze.TVMazePage.Country()
                                    {Code = "??", Name = "Unknown", Timezone = "Unknown"};
                            }
                            if (su.Network.Country.Timezone == null)
                            {
                                Timezone t1 = getTimezone(timezonelist, su.Network.Country.Code);
                                su.Network.Country.Timezone = t1.timezone;
                            }
                            if (su.WebChannel.Country.Timezone == null)
                            {
                                Timezone t1 = getTimezone(timezonelist, su.WebChannel.Country.Code);
                                su.WebChannel.Country.Timezone = t1.timezone;
                            }


                            Country c = countrylist.FirstOrDefault(a => a.code == su.Network.Country.Code);
                            if (c == null)
                            {
                                c = new Country() {code = su.Network.Country.Code, name = su.Network.Country.Name};
                                countrylist.Add(c);
                            }

                            Network nw = networklist.FirstOrDefault(a => a.networkid == su.Network.Id);
                            if (nw == null)
                            {
                                Timezone t1 = getTimezone(timezonelist, su.Network.Country.Code);

                                nw = new Network()
                                {
                                    networkid = su.Network.Id,
                                    name = su.Network.Name,
                                    timezone = su.Network.Country.Timezone,
                                    country = c,
                                    tz = t1

                                };
                                networklist.Add(nw);
                            }

                            WebNetwork wnw = webnetworklist.FirstOrDefault(a => a.webid == su.WebChannel.Id);
                            if (wnw == null)
                            {
                                Timezone t1 = getTimezone(timezonelist, su.WebChannel.Country.Code);
                                wnw = new WebNetwork()
                                {
                                    webid = su.WebChannel.Id,
                                    name = su.WebChannel.Name,
                                    timezone = su.WebChannel.Country.Timezone,
                                    country = GetOrAddCountry(countrylist, su.WebChannel.Country),
                                    tz = t1

                                };
                                webnetworklist.Add(wnw);
                            }

                            List<Genre> thisgenre = new List<Genre>();
                            if (su.Genres != null)
                            {
                                foreach (var gx in su.Genres)
                                {
                                    Genre g = null;
                                    GenreText gt = genretextlist.FirstOrDefault(a => a.genre == gx);
                                    if (gt == null)
                                    {
                                        gt = new GenreText() {genre = gx};
                                        genretextlist.Add(gt);
                                        _db.Add(gt);
                                        _db.SaveChanges();
                                    }

                                    // The show's own genres are Included in slist; this used to scan a list
                                    // of every show/genre link in the DB for each genre of each show.
                                    g = thisgenre.FirstOrDefault(a => a.genretext == gt)
                                        ?? s?.Genres?.FirstOrDefault(a => a.genretext != null && a.genretext.Id == gt.Id);

                                    if (g == null)
                                    {
                                        g = new Genre() {genretext = gt, show = s};
                                    }

                                    if (!thisgenre.Contains(g)) thisgenre.Add(g);
                                }
                            }

                            Type t = typelist.FirstOrDefault(a => a.type == su.Type);
                            if (t == null)
                            {
                                t = new Type() {type = su.Type};
                                typelist.Add(t);
                            }

                            Language l = languagelist.FirstOrDefault(a => a.name == su.Language);
                            if (l == null)
                            {
                                l = new Language() {name = su.Language};
                                languagelist.Add(l);
                            }

                            string url = "";
                            string med = "";
                            string orig = "";
                            if (su.Url != null)
                            {
                                url = su.Url.ToString();
                            }

                            if (su.Image != null && su.Image.Medium != null)
                            {
                                med = su.Image.Medium.ToString();
                            }

                            if (su.Image != null && su.Image.Original != null)
                            {
                                orig = su.Image.Original.ToString();
                            }

                            string days = "";
                            string comma = "";
                            if (su.Schedule != null && su.Schedule.Days != null)
                            {
                                foreach (var d in su.Schedule.Days)
                                {
                                    days += comma + d;
                                    comma = ",";
                                }
                            }


                            if (s.needsupdate)
                            {
                                // Remove only genres the show no longer has; unchanged ones were reused
                                // into thisgenre and deleting them would strip the show's genres.
                                RemoveDroppedGenres(s, thisgenre);

                                s.name = su.Name;
                                s.status = su.Status;
                                s.updated = su.Updated.ToString();
                                s.Networks = nw;
                                s.WebNetworks = wnw;
                                s.summary = su.Summary;
                                s.Genres = thisgenre;
                                s.Types = t;
                                s.Languages = l;

                                s.url = url;
                                s.scheduletime = su.Schedule?.Time;
                                s.scheduledays = days;
                                s.premiered = su.Premiered?.ToString();
                                s.imagemed = med;
                                s.imageorig = orig;

                                //Externals contains keys to match other systems
                                if (su.Externals != null)
                                {
                                    try
                                    {
                                        s.tvrage = su.Externals.Tvrage?.ToString();
                                        s.imdb = su.Externals.Imdb;
                                        s.thetvdb = su.Externals.Thetvdb?.ToString();

                                        if (string.IsNullOrEmpty(s.tvrage)) s.tvrage = null;
                                        if (string.IsNullOrEmpty(s.thetvdb)) s.thetvdb = null;
                                    }
                                    catch (Exception ex)
                                    {
                                        _logger.LogWarning(ex, "Failed to parse externals for show {ShowId}", su.Id);
                                    }
                                }


                                var epsok = await RefreshShowEpisodes(s);
                                if (epsok && su.Name != null)
                                {
                                    s.needsupdate = false;
                                }

                                // s is tracked; no _db.Update(s) - that would overwrite user
                                // edits (Wanted, FolderName, Notes, Priority) made mid-run.
                            }
                        }
                    }

                }

                await _db.SaveChangesAsync();
                ForgetSavedShows();
                }
            }
            catch (Exception e)
            {
                // Log the exception itself (stack trace included) and report the failure, like
                // the other jobs - this used to return true, so failures looked like successes.
                _logger.LogError(e, "Refresh shows job failed");
                return false;
            }

            return true;

        }



        private async Task<bool> PopulateShowFolderNamesCore()
        {
            try
            {
                // Wanted filter in SQL: this used to load every folder-less show - most of the
                // TVMaze mirror, with networks/countries, tracked - and keep the wanted ones.
                List<Show> slist = _db.Shows
                    .Where(s => s.Wanted == true && String.IsNullOrEmpty(s.FolderName))
                    .Include(s => s.WebNetworks)
                    .Include(s => s.Networks)
                    .Include(s => s.Networks.country)
                    .Include(s => s.WebNetworks.country)
                    .ToList();

                string rootfolder = _options.TvNameListPath;

                foreach (Show s in slist.OrderByDescending(s => s.updated))
                {
                    // Candidates in priority order. Only the show's OWN network/web-network
                    // country codes are tried - trying every country in the DB meant e.g. both
                    // "Ghosts" (US) and "Ghosts" (GB) could be assigned whichever folder came last.
                    var candidates = new List<string>();
                    var netCode = s.Networks?.country?.code;
                    var webCode = s.WebNetworks?.country?.code;
                    if (IsRealCountryCode(netCode))
                        candidates.Add($"{s.DefaultFolderName} {netCode}");
                    if (IsRealCountryCode(webCode))
                        candidates.Add($"{s.DefaultFolderName} {webCode}");
                    if (s.ShowStart.Year > 1960)
                        candidates.Add($"{s.DefaultFolderName} {s.ShowStart.Year}");
                    candidates.Add(s.DefaultFolderName);

                    string foundname = candidates.FirstOrDefault(c =>
                        !string.IsNullOrEmpty(c) && Directory.Exists(Path.Combine(rootfolder, c)));

                    if (!String.IsNullOrEmpty(foundname))
                    {
                        s.FolderName = foundname.ToString(); // tracked: saves only FolderName
                    }


                }

            }
            catch (Exception e)
            {
                _logger.LogError(e, "FolderName for shows job failed");
                await _db.SaveChangesAsync(); // keep the folders already found
                return false;
            }
            await _db.SaveChangesAsync();
            return true;
        }


        public int GetEstimatedPageMax()
        {
            // Nullable: Max over an empty table throws, so on a fresh database the very job that
            // does the initial load (Refresh Show Pages) failed.
            double x = _db.Shows.Max(a => (long?)a.showid) ?? 0;
            x = Math.Floor(x / 250);
            return (int) (x + 1);
        }

        private async Task<bool> RefreshShowDatesCore()
        {
            Dictionary<string, long> showupdates;
            try
            {
                showupdates = await GetTvMazeJson<Dictionary<string, long>>($"{_options.TvMazeBaseUrl}/updates/shows");
            }
            catch (Exception e)
            {
                // Used to log just the message, carry on, and report success.
                _logger.LogError(e, "Refresh show dates failed: could not fetch the TVMaze updates feed");
                return false;
            }

            // Compare against a light projection, then load (tracked) only the shows that actually
            // changed. This used to load every show as a full tracked row - summaries, image
            // URLs and all, for the whole TVMaze mirror - every hour, to compare four columns.
            var byShowId = _db.Shows
                .Select(a => new { a.Id, a.showid, a.updated, a.page })
                .ToList()
                .GroupBy(a => a.showid)
                .ToDictionary(g => g.Key, g => g.OrderBy(a => a.Id).First());

            var changes = new Dictionary<int, (long page, string updated)>();
            foreach (var su in showupdates)
            {
                if (!long.TryParse(su.Key, out long sux)) continue;
                long p = (long)Math.Floor((double)sux / 250);
                var updated = su.Value.ToString();

                if (byShowId.TryGetValue(sux, out var existing))
                {
                    if (existing.updated != updated || existing.page != p)
                        changes[existing.Id] = (p, updated);
                }
                else
                {
                    _db.Add(new Show
                    {
                        page = p,
                        showid = sux,
                        updated = updated,
                        needsupdate = true,
                    });
                }
            }

            if (changes.Count > 0)
            {
                var ids = changes.Keys.ToList();
                foreach (var s in _db.Shows.Where(a => ids.Contains(a.Id)).ToList())
                {
                    var (p, updated) = changes[s.Id];
                    s.page = p;
                    s.updated = updated;
                    s.needsupdate = true;
                }
            }

            await _db.SaveChangesAsync();
            _logger.LogInformation("RefreshShowDates: {Changed} shows marked for update, {New} new",
                changes.Count, showupdates.Count(su => long.TryParse(su.Key, out var id) && !byShowId.ContainsKey(id)));
            return true;
        }


        public async Task<bool> Notificationtest()
        {
            await _notifications.SendAsync("Showlist2026 Test", "This is a test notification from Showlist2026.");
            return true;
        }

        private async Task CopyFilesToFriends(List<FriendCopyCandidate> candidates)
        {
            if (candidates.Count == 0) return;

            var friends = _db.Friends
                .Include(f => f.InterestedShows)
                .Where(f => !string.IsNullOrEmpty(f.FolderPath))
                .ToList();

            if (friends.Count == 0) return;

            foreach (var friend in friends)
            {
                var interestedShowIds = friend.InterestedShows.Select(fs => fs.ShowId).ToHashSet();
                if (interestedShowIds.Count == 0) continue;

                var alreadyCopied = _db.FriendCopies
                    .Where(c => c.FriendId == friend.Id)
                    .Select(c => c.FileName)
                    .ToList()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var c in candidates)
                {
                    var fileinfo = c.File;
                    if (alreadyCopied.Contains(fileinfo.Name)) continue;
                    if (!interestedShowIds.Contains(c.Show.Id)) continue;

                    try
                    {
                        // Whitespace-only FolderName put the season folder straight into the friend's root.
                        var showFolderName = string.IsNullOrWhiteSpace(c.Show.FolderName)
                            ? c.Show.DefaultFolderName
                            : c.Show.FolderName.Trim();

                        // Alias continuation: the source folder carries the old show's season
                        // number, so name the folder after the episode's real season. Otherwise
                        // keep the source season folder, capitalised ("season 3" -> "Season 3");
                        // a file sitting directly in the show folder goes in the show folder.
                        string? seasonFolderName = c.AliasEpisode?.season is long realSeason
                            ? $"Season {realSeason}"
                            : c.SeasonFolder is null
                                ? null
                                : System.Globalization.CultureInfo.CurrentCulture.TextInfo
                                    .ToTitleCase(c.SeasonFolder.Trim().ToLower());
                        var destDir = seasonFolderName == null
                            ? Path.Combine(friend.FolderPath!, showFolderName)
                            : Path.Combine(friend.FolderPath!, showFolderName, seasonFolderName);

                        // Ensure the full destination path exists (root + show + season)
                        if (!Directory.Exists(friend.FolderPath))
                        {
                            _logger.LogInformation("Creating friend root folder '{FolderPath}' for '{FriendName}'",
                                friend.FolderPath, friend.Name);
                            Directory.CreateDirectory(friend.FolderPath!);
                        }
                        Directory.CreateDirectory(destDir);

                        var destFile = Path.Combine(destDir, fileinfo.Name);
                        if (!File.Exists(destFile))
                        {
                            // Copy under a temporary name and rename when complete: a copy cut
                            // short (share dropped, disk full, app stopped) left a truncated file
                            // under the real name, which the next run took as already copied.
                            var partFile = destFile + ".partial";
                            File.Copy(fileinfo.FullName, partFile, overwrite: true);
                            File.Move(partFile, destFile);
                            _logger.LogInformation("Copied '{FileName}' to friend '{FriendName}' at '{Dest}'",
                                fileinfo.Name, friend.Name, destFile);
                        }
                        _db.FriendCopies.Add(new FriendCopy
                        {
                            FriendId = friend.Id,
                            FileName = fileinfo.Name,
                            CopiedAt = DateTime.UtcNow
                        });
                        alreadyCopied.Add(fileinfo.Name);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to copy '{FileName}' to friend '{FriendName}'",
                            fileinfo.Name, friend.Name);
                    }
                }
            }
        }

        private async Task<List<FileInfo>> Dirlist(string dirName, int daysOldToAllow, string filter = "*.*", int minSizeAllowed = 50000)
        {
            List<FileInfo> filesList = new List<FileInfo>();
            DateTime oldest = DateTime.Now.AddDays(0 - daysOldToAllow);
            try
            {
                // IgnoreInaccessible: one locked sub-folder (e.g. System Volume Information when a
                // TV directory is a drive root) used to throw here and empty the whole scan.
                // Win32 matching keeps the SearchOption overload's pattern semantics.
                var files = Directory.GetFiles(dirName, filter, new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MatchType = MatchType.Win32,
                    AttributesToSkip = 0
                }).ToList();
                foreach (var f in files)
                {
                    // Per-file guard: a file moved/deleted/locked after the listing (e.g. by
                    // ResolveAliasFolders or a download client) must not drop the rest of the scan.
                    try
                    {
                        var fi = new FileInfo(f);
                        if (daysOldToAllow < 0 || fi.LastWriteTime >= oldest)
                        {
                            if (fi.Length >= minSizeAllowed)
                            {
                                filesList.Add(fi);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogDebug(ex, "Skipping unreadable file {File}", f);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to scan directory {DirName}", dirName);
            }
            return filesList.OrderByDescending(f => f.LastWriteTime).ToList();

        }


        /// <summary>
        /// Resolves which show and episode a scanned file belongs to, given its show folder name.
        /// Handles continuation shows: a file under an old show's folder (e.g. "Foo/Season 3/...")
        /// can belong to a different show via a <see cref="ShowFolderAlias"/> with a SeasonOffset
        /// (showSeason = fileSeason - SeasonOffset). Direct (own-folder) matches win over
        /// continuation matches.
        /// </summary>
        /// <returns>
        /// matchedShow/matchedEpisode = the resolved owner (null episode when none found);
        /// directShow = the show matched purely by folder name (for logging);
        /// parsed = the parsed (season, episode) from the filename (null when unparseable).
        /// </returns>
        private (Show? matchedShow, Episode? matchedEpisode, Show? directShow, (long season, long episode)? parsed)
            ResolveShowEpisode(string showdir, string fileName, List<Show> userShows, List<ShowFolderAlias> aliases,
                Dictionary<int, Dictionary<(long season, long number), Episode>> episodesByShow, string? seasonDir = null)
        {
            var key = showdir.ToLower().Trim();

            Show? directShow = userShows.FirstOrDefault(u => !string.IsNullOrEmpty(u.FolderName) && u.FolderName.ToLower().Trim() == key);
            if (directShow == null)
                directShow = userShows.FirstOrDefault(u => !string.IsNullOrEmpty(u.name) && u.name.ToLower() == key);
            if (directShow == null)
                directShow = userShows.FirstOrDefault(u => u.DefaultFolderName.ToLower().Trim() == key);

            var parsed = EpisodeNameParser.ParseFirst(fileName);
            if (parsed == null)
                return (null, null, directShow, null);

            var season = parsed.Value.season;
            var ep = parsed.Value.episode;

            // 0) Merged continuation folder: ResolveAliasFolders renames an alias's "Season N"
            //    folder to "Season {N - offset}" under the real show's folder but leaves the
            //    file names alone, so a file named S03E01 can sit in "Season 1". When the season
            //    folder disagrees with the file name by exactly one of the show's alias offsets,
            //    the folder's season is the right one. Checked before (1) so the file can't be
            //    matched to the show's own, unrelated S03E01.
            if (directShow != null && seasonDir != null)
            {
                var folderMatch = SeasonFolderRegex.Match(seasonDir.Trim());
                if (folderMatch.Success
                    && long.TryParse(folderMatch.Groups["num"].Value, out var folderSeason)
                    && folderSeason != season
                    && aliases.Any(a => a.ShowId == directShow.Id && a.SeasonOffset != 0
                                        && season - a.SeasonOffset == folderSeason)
                    && episodesByShow.TryGetValue(directShow.Id, out var mergedEps)
                    && mergedEps.TryGetValue((folderSeason, ep), out var mergedEp))
                {
                    return (directShow, mergedEp, directShow, parsed);
                }
            }

            // 1) Direct show at the parsed season wins.
            if (directShow != null
                && episodesByShow.TryGetValue(directShow.Id, out var directEps)
                && directEps.TryGetValue((season, ep), out var directEp))
            {
                return (directShow, directEp, directShow, parsed);
            }

            // 2) Continuation candidates: aliases whose name matches this folder, with a season offset.
            foreach (var alias in aliases.Where(a => a.Show != null
                         && !string.IsNullOrEmpty(a.AliasName)
                         && a.AliasName.ToLower().Trim() == key))
            {
                var effectiveSeason = season - alias.SeasonOffset;
                if (effectiveSeason < 1) continue;
                if (episodesByShow.TryGetValue(alias.Show!.Id, out var contEps)
                    && contEps.TryGetValue((effectiveSeason, ep), out var contEp))
                {
                    return (alias.Show, contEp, directShow, parsed);
                }
            }

            // Parsed fine, but no episode matched anywhere.
            return (directShow, null, directShow, parsed);
        }

        /// <summary>
        /// The other episodes in a multi-episode file (S01E01E02, S01E01-E03) whose first episode
        /// resolved to <paramref name="first"/>. Only the first used to be marked, so the rest
        /// stayed on Missed / Next Unwatched although downloaded.
        /// </summary>
        private static IEnumerable<Episode> FurtherEpisodes(string fileName, Show show, Episode first,
            Dictionary<int, Dictionary<(long season, long number), Episode>> episodesByShow)
        {
            var parsed = EpisodeNameParser.Parse(fileName);
            if (parsed == null || parsed.Count < 2 || first.season == null
                || !episodesByShow.TryGetValue(show.Id, out var eps))
                yield break;

            // `first` may be in a different season from the file name (alias offset, merged
            // continuation folder); the rest of the file is in that same season.
            foreach (var (_, number) in parsed.Skip(1))
                if (eps.TryGetValue((first.season.Value, number), out var ep) && ep != first)
                    yield return ep;
        }

        /// <summary>
        /// Loads every episode for the given shows once, keyed by show id then (season, number),
        /// so the per-file scan in <see cref="ShowDownloadedJob"/> / <see cref="ScanDirectoryFull"/>
        /// can resolve episodes from memory instead of issuing a DB query per file.
        /// Episodes are tracked so callers can flip Watched and have it persisted on SaveChanges.
        /// </summary>
        private Dictionary<int, Dictionary<(long season, long number), Episode>> BuildEpisodeLookup(IEnumerable<int> showIds)
        {
            var idSet = showIds.ToHashSet();
            var result = new Dictionary<int, Dictionary<(long, long), Episode>>();
            if (idSet.Count == 0) return result;

            var eps = _db.Episodes
                .Where(e => idSet.Contains(e.show.Id))
                .Include(e => e.show)
                .ToList();

            foreach (var e in eps)
            {
                if (e.show == null) continue;
                if (!result.TryGetValue(e.show.Id, out var inner))
                {
                    inner = new Dictionary<(long, long), Episode>();
                    result[e.show.Id] = inner;
                }
                var k = (e.season ?? -1, e.number ?? -1);
                // First match wins, mirroring the old FirstOrDefault behaviour.
                inner.TryAdd(k, e);
            }

            return result;
        }

        private HashSet<int> RelevantShowIds(List<Show> userShows, List<ShowFolderAlias> aliases)
        {
            var ids = new HashSet<int>(userShows.Select(s => s.Id));
            foreach (var a in aliases)
                if (a.Show != null) ids.Add(a.Show.Id);
            return ids;
        }

        /// <summary>
        /// Loads all existing TouchFiles once, keyed by name (case-insensitive, matching SQL's
        /// default collation). Tracked, so callers can mutate and persist on SaveChanges.
        /// Replaces a per-file "SELECT ... WHERE Name = @n" query during the scan.
        /// </summary>
        private Dictionary<string, TouchFile> LoadTouchFilesByName(IEnumerable<string>? onlyNames = null)
        {
            var map = new Dictionary<string, TouchFile>(StringComparer.OrdinalIgnoreCase);
            var query = _db.TouchFiles.Where(t => t.Name != null);
            if (onlyNames != null)
            {
                var names = onlyNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                query = query.Where(t => names.Contains(t.Name!));
            }
            foreach (var t in query.ToList())
                map.TryAdd(t.Name!, t);
            return map;
        }

        /// <summary>Existing TouchFolder names, loaded once instead of a query per folder.</summary>
        private HashSet<string> LoadTouchFolderNames()
        {
            return _db.TouchFolder
                .Where(t => t.Name != null)
                .Select(t => t.Name!)
                .ToList()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private async Task<bool> ShowDownloadedJobCore()
        {
            var foundShowFolder = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = _db.TVDirectories
                .Where(d => d.DaysToScan != 0)
                .OrderByDescending(d =>d.MinFileSize)
                .ThenByDescending(d=>d.DaysToScan)
                .ToList(); // materialise: don't hold a DataReader open across the directory scans

            List<FileInfo> filesToScan = new List<FileInfo>();
            try
            {
                foreach (var tvdir in dirs)
                {
                    var _dirlist = await Dirlist(@tvdir.Name.Trim(), tvdir.DaysToScan,
                        string.IsNullOrWhiteSpace(tvdir.Filter) ? "*.*" : tvdir.Filter, tvdir.MinFileSize);
                    filesToScan.AddRange(_dirlist);
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Failed to scan TV directories");
            }
            _logger.LogInformation("ShowDownloadedJob: {FileCount} files to scan", filesToScan.Count);

            // This runs every 10 minutes and usually finds nothing new. It used to load every
            // TouchFile ever recorded plus every episode of every wanted show before even looking
            // at the disk; now the directories are listed first and the lookups are sized to
            // what was found.
            if (filesToScan.Count == 0)
                return true;

            var UserShows = _db.Shows.Where(s => s.Wanted == true).AsNoTracking().ToList();
            var FolderAliases = _db.ShowFolderAliases.Include(a => a.Show).ToList();
            var episodesByShow = BuildEpisodeLookup(RelevantShowIds(UserShows, FolderAliases));
            var touchFilesByName = LoadTouchFilesByName(filesToScan.Select(f => f.Name));
            var existingFolderNames = LoadTouchFolderNames();

            // Sent only after SaveChanges succeeds: sending inside the loop meant a failed save
            // (or friend copy) left the episodes unwatched, so the same "new episode" messages
            // went out again every 10 minutes until the save worked.
            var pendingNotifications = new List<(string title, string message, string showName)>();
            var friendCopyCandidates = new List<FriendCopyCandidate>();

            int filenum = 0;
            foreach (var f in filesToScan)
            {
                filenum++;
                var fileinfo = f;
#if DEBUG
                Console.WriteLine($"{filenum} of {filesToScan.Count} {fileinfo.Name}");
#endif

                var (showFolderName, seasonFolder) = SplitShowFolder(fileinfo.DirectoryName);

                foundShowFolder.Add(showFolderName);

                bool updateTouchrecord = false;
                if (!touchFilesByName.TryGetValue(fileinfo.Name, out var tf))
                {
                    tf = new TouchFile
                    {
                        Name = fileinfo.Name,
                        FileDate = fileinfo.CreationTimeUtc,
                        WasRealFile = (fileinfo.Length > 200)
                    };
                    updateTouchrecord = true;
                    touchFilesByName[fileinfo.Name] = tf;
                }

                var tfprev = tf.WasRealFile;
                tf.WasRealFile = (tf.WasRealFile || fileinfo.Length > 200);

                if (tfprev != tf.WasRealFile)
                {
                    updateTouchrecord = true;
                }


                Episode episode = null;
                Show show = null;
                if (fileinfo != null && fileinfo.DirectoryName != null && fileinfo.DirectoryName.Length > 5)
                {
                    {
                        String showdir = showFolderName;
                        String seasondir = seasonFolder?.ToLower();

                        var (matchedShow, matchedEpisode, directShow, parsed) =
                            ResolveShowEpisode(showdir, fileinfo.Name, UserShows, FolderAliases, episodesByShow, seasondir);
                        show = matchedShow;
                        episode = matchedEpisode;

                        // Friend copies use the same resolution, so a file under an alias folder
                        // reaches friends following the continuation show. Via an alias the
                        // episode's own season names the destination folder.
                        var copyShow = matchedShow ?? directShow;
                        if (copyShow != null)
                        {
                            var viaAlias = matchedShow != null && (directShow == null || matchedShow.Id != directShow.Id);
                            friendCopyCandidates.Add(new FriendCopyCandidate(fileinfo, copyShow,
                                viaAlias ? matchedEpisode : null, seasonFolder));
                        }

                        if (directShow == null)
                        {
                            _logger.LogWarning("ShowDownloadedJob: No show match for folder '{ShowDir}' (file: {FileName})", showdir, fileinfo.Name);
                        }
                        else if (parsed == null)
                        {
                            _logger.LogWarning("ShowDownloadedJob: Failed to parse episode from '{FileName}' for show '{ShowName}'", fileinfo.Name, directShow.name);
                        }
                        else if (episode == null)
                        {
                            _logger.LogWarning("ShowDownloadedJob: No episode found for {ShowName} S{Season}E{Episode} (file: {FileName})",
                                directShow.name, parsed.Value.season, parsed.Value.episode, fileinfo.Name);
                        }

                        if (show != null)
                        {
                            if (episode != null)
                            {
                                if (tf.Episode is null)
                                {
                                    updateTouchrecord = true;
                                }
                                tf.Episode = episode;
                            }

                            if (episode != null)
                            {
                                var newlyDownloaded = FurtherEpisodes(fileinfo.Name, show, episode, episodesByShow)
                                    .Prepend(episode)
                                    .Where(e => !e.Watched)
                                    .ToList();
                                foreach (var ep in newlyDownloaded)
                                {
                                    pendingNotifications.Add(($"{show.FolderName ?? show.name}",
                                        $"{ep.EpNumberFormatted} {ep.name}", show.name));
                                    //This will set the episode to being watched
                                    ep.Watched = true;
                                    ep.GivenUp = false;
                                }
                            }
                        }
                    }
                }
                if (updateTouchrecord)
                {
                    if (tf.Id == 0)
                    {
                        _db.Add(tf);
                    }
                    else
                    {
                        _db.Update(tf);
                    }
                }
            }


            foreach (var f in foundShowFolder)
            {
                // existingFolderNames.Add returns false when the folder is already recorded.
                if (existingFolderNames.Add(f))
                {
                    _db.Add(new TouchFolder { Name = f, FileDate = DateTime.UtcNow });
                }
            }

            await _db.SaveChangesAsync();

            foreach (var (title, message, showName) in pendingNotifications)
            {
                try
                {
                    await _notifications.SendAsync(title, message);
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "Failed to send download notification for {ShowName}", showName);
                }
            }

            // Last, after the downloads are saved and announced: copying big files to a slow share
            // can take hours, and an interruption used to lose the whole run's results.
            await CopyFilesToFriends(friendCopyCandidates);
            await _db.SaveChangesAsync();

            return true;
        }

        private async Task<bool> ScanDirectoryFullCore(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                throw new ArgumentException("Directory path is required.");

            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException($"Directory not found: {directory}");

            var foundShowFolder = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var UserShows = _db.Shows.Where(s => s.Wanted == true).AsNoTracking().ToList();
            var FolderAliases = _db.ShowFolderAliases.Include(a => a.Show).ToList();
            var episodesByShow = BuildEpisodeLookup(RelevantShowIds(UserShows, FolderAliases));
            var touchFilesByName = LoadTouchFilesByName();
            var existingFolderNames = LoadTouchFolderNames();

            var filesToScan = await Dirlist(directory.Trim(), -1, "*.*", 0);

            // A full scan of an archive can mark hundreds of episodes at once; one notification
            // per episode flooded every channel (Pushover caps monthly messages), so send a
            // single summary after the save instead.
            int newlyMarked = 0;

            int filenum = 0;
            foreach (var f in filesToScan)
            {
                filenum++;
                var fileinfo = f;
#if DEBUG
                Console.WriteLine($"{filenum} of {filesToScan.Count} {fileinfo.Name}");
#endif

                var (showFolderName, seasonFolder) = SplitShowFolder(fileinfo.DirectoryName);

                foundShowFolder.Add(showFolderName);

                bool updateTouchrecord = false;
                if (!touchFilesByName.TryGetValue(fileinfo.Name, out var tf))
                {
                    tf = new TouchFile
                    {
                        Name = fileinfo.Name,
                        FileDate = fileinfo.CreationTimeUtc,
                        WasRealFile = (fileinfo.Length > 200)
                    };
                    updateTouchrecord = true;
                    touchFilesByName[fileinfo.Name] = tf;
                }

                var tfprev = tf.WasRealFile;
                tf.WasRealFile = (tf.WasRealFile || fileinfo.Length > 200);

                if (tfprev != tf.WasRealFile)
                {
                    updateTouchrecord = true;
                }

                Episode episode = null;
                Show show = null;
                if (fileinfo != null && fileinfo.DirectoryName != null && fileinfo.DirectoryName.Length > 5)
                {
                    {
                        String showdir = showFolderName;
                        String seasondir = seasonFolder?.ToLower();

                        var (matchedShow, matchedEpisode, _, _) =
                            ResolveShowEpisode(showdir, fileinfo.Name, UserShows, FolderAliases, episodesByShow, seasondir);
                        show = matchedShow;
                        episode = matchedEpisode;

                        if (show != null)
                        {
                            if (episode != null)
                            {
                                if (tf.Episode is null)
                                {
                                    updateTouchrecord = true;
                                }
                                tf.Episode = episode;
                            }

                            if (episode != null)
                            {
                                var newlyDownloaded = FurtherEpisodes(fileinfo.Name, show, episode, episodesByShow)
                                    .Prepend(episode)
                                    .Where(e => !e.Watched)
                                    .ToList();
                                foreach (var ep in newlyDownloaded)
                                {
                                    newlyMarked++;
                                    ep.Watched = true;
                                    ep.GivenUp = false;
                                }
                            }
                        }
                    }
                }
                if (updateTouchrecord)
                {
                    if (tf.Id == 0)
                    {
                        _db.Add(tf);
                    }
                    else
                    {
                        _db.Update(tf);
                    }
                }
            }

            foreach (var f in foundShowFolder)
            {
                if (existingFolderNames.Add(f))
                {
                    _db.Add(new TouchFolder { Name = f, FileDate = DateTime.UtcNow });
                }
            }

            await _db.SaveChangesAsync();

            if (newlyMarked > 0)
            {
                try
                {
                    await _notifications.SendAsync("Full directory scan",
                        $"{newlyMarked} episode(s) marked as downloaded in {directory.Trim()}");
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "Failed to send full-scan summary notification");
                }
            }

            return true;
        }

        public async Task<bool> RecheckTouchFiles()
        {
            // NOTE: Re-linking of orphaned TouchFiles to episodes is not yet implemented.
            // Previously this method scanned unlinked touch files but the loop body was empty
            // (a no-op). Left as an explicit no-op until the re-link logic is written, rather
            // than silently iterating and doing nothing.
            await Task.CompletedTask;
            return true;
        }

        /// <summary>
        /// Deletes the show's existing Genre rows that are not part of <paramref name="keep"/>
        /// (the genre list being assigned from the latest TVMaze data).
        /// </summary>
        private void RemoveDroppedGenres(Show s, List<Genre> keep)
        {
            if (s.Genres == null || s.Genres.Count == 0) return;
            var dropped = s.Genres.Where(g => !keep.Contains(g)).ToList();
            if (dropped.Count > 0)
                _db.Genres.RemoveRange(dropped);
        }

        /// <summary>True for a usable country code (not empty and not the "??" placeholder).</summary>
        private static bool IsRealCountryCode(string? code) =>
            !string.IsNullOrEmpty(code) && code != "??";

        /// <summary>
        /// Finds the Country for a TVMaze country by code, creating (and caching) one if needed.
        /// Used so a web channel gets its own country rather than the broadcast network's.
        /// </summary>
        private static Country GetOrAddCountry(List<Country> countrylist, TVMaze.TVMazePage.Country tvc)
        {
            var c = countrylist.FirstOrDefault(a => a.code == tvc.Code);
            if (c == null)
            {
                c = new Country() { code = tvc.Code, name = tvc.Name };
                countrylist.Add(c);
            }
            return c;
        }

        private Timezone getTimezone(List<Timezone> timezonelist, string countrycode)
        {
            Timezone t1 =
                timezonelist.FirstOrDefault(a => a.countrycode == countrycode);

            if (t1 == null)
            {
                t1 =
                    timezonelist.FirstOrDefault(a => a.timezone == "Unknown");
            }

            // Never return null: callers dereference .timezone / assign to nav props.
            // Fall back to any known timezone, or a synthetic "Unknown" as a last resort.
            t1 ??= timezonelist.FirstOrDefault() ?? new Timezone { timezone = "Unknown", countrycode = "??" };
            return t1;
        }

        /// <summary>
        /// Scans aliasable TV directories for folders matching show aliases.
        /// When an alias folder is found, renames it to the real show folder name.
        /// If the real folder already exists, merges contents (moves season/show sub-folders).
        /// </summary>
        private async Task<bool> ResolveAliasFoldersCore()
        {
            try
            {
                var aliasableDirs = _db.TVDirectories
                    .Where(d => d.Aliasable)
                    .ToList();

                if (!aliasableDirs.Any())
                {
                    _logger.LogInformation("ResolveAliasFolders: No aliasable directories configured.");
                    return true;
                }

                var aliases = _db.ShowFolderAliases
                    .Include(a => a.Show)
                    .Where(a => a.Show != null)
                    .ToList();

                if (!aliases.Any())
                {
                    _logger.LogInformation("ResolveAliasFolders: No aliases defined.");
                    return true;
                }

                foreach (var tvDir in aliasableDirs)
                {
                    // Trim like every other directory scan: a stray space in the setting made
                    // Directory.Exists fail and silently disabled alias resolution for it.
                    if (string.IsNullOrWhiteSpace(tvDir.Name) || !Directory.Exists(tvDir.Name.Trim()))
                    {
                        _logger.LogWarning("ResolveAliasFolders: Directory does not exist: {Dir}", tvDir.Name);
                        continue;
                    }

                    var rootPath = tvDir.Name.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                    foreach (var alias in aliases)
                    {
                        try
                        {
                            var realFolderName = string.IsNullOrWhiteSpace(alias.Show!.FolderName)
                                ? alias.Show.DefaultFolderName
                                : alias.Show.FolderName.Trim();
                            if (string.IsNullOrEmpty(realFolderName)) continue;

                            var aliasPath = Path.Combine(rootPath, alias.AliasName);
                            if (!Directory.Exists(aliasPath)) continue;

                            var realPath = Path.Combine(rootPath, realFolderName);

                            // An alias that names the show's own folder (or differs only in case,
                            // which is the same folder on Windows) would "merge" a folder into
                            // itself - and with a season offset rename Season N down by the offset
                            // on every run (every 10 minutes) until it hit Season 1.
                            if (string.Equals(Path.GetFullPath(aliasPath), Path.GetFullPath(realPath), StringComparison.OrdinalIgnoreCase))
                            {
                                _logger.LogWarning("ResolveAliasFolders: Alias '{Alias}' is the show's own folder; skipping", alias.AliasName);
                                continue;
                            }

                            _logger.LogInformation("ResolveAliasFolders: Found alias folder '{Alias}' -> '{Real}' (season offset {Offset}) in {Dir}",
                                alias.AliasName, realFolderName, alias.SeasonOffset, tvDir.Name);

                            // Always merge (even when the real folder doesn't exist yet) so the
                            // season offset gets applied consistently to "Season N" sub-folders.
                            Directory.CreateDirectory(realPath);
                            MergeDirectory(aliasPath, realPath, alias.SeasonOffset);
                            _logger.LogInformation("ResolveAliasFolders: Merged '{Alias}' into '{Real}'",
                                aliasPath, realPath);
                        }
                        catch (Exception ex)
                        {
                            // Don't let one bad alias (locked file, cross-volume move, permission error, etc.)
                            // block every other alias from being processed this run.
                            _logger.LogError(ex, "ResolveAliasFolders: Failed to resolve alias '{Alias}' in {Dir}",
                                alias.AliasName, tvDir.Name);
                        }
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ResolveAliasFolders failed");
                return false;
            }
        }

        // Season-folder forms recognised under a show folder. Only "Season N" used to count, so
        // files in "S01", "Series 1" or "Specials" folders - or directly in the show folder -
        // were recorded but never matched to an episode or copied to friends.
        private static readonly Regex SeasonLikeFolderRegex =
            new(@"^(?:(?:Season|Series|S)\s*\d+|Specials)$", RegexOptions.IgnoreCase);

        /// <summary>
        /// Splits a file's directory into (show folder, season folder). The show folder is
        /// lower-cased for matching; the season folder keeps its case (null when the file sits
        /// directly in the show folder).
        /// </summary>
        private static (string showFolder, string? seasonFolder) SplitShowFolder(string directoryName)
        {
            var parts = directoryName.Split(Path.DirectorySeparatorChar);
            var last = parts[^1];
            if (parts.Length >= 2 && SeasonLikeFolderRegex.IsMatch(last.Trim()))
                return (parts[^2].ToLower(), last);
            return (last.ToLower(), null);
        }

        private sealed record FriendCopyCandidate(FileInfo File, Show Show, Episode? AliasEpisode, string? SeasonFolder);

        private static readonly Regex SeasonFolderRegex = new(@"^(?<prefix>[Ss]eason)\s*(?<num>\d+)$", RegexOptions.IgnoreCase);

        /// <summary>
        /// Recursively moves all contents from source into destination, then removes the empty source directory.
        /// When <paramref name="seasonOffset"/> is non-zero, "Season N" sub-folders directly under
        /// <paramref name="source"/> are renamed to "Season {N - seasonOffset}" to match the real show's
        /// season numbering (showSeason = fileSeason - SeasonOffset, see <see cref="ShowFolderAlias.SeasonOffset"/>).
        /// </summary>
        private void MergeDirectory(string source, string destination, int seasonOffset = 0)
        {
            // Move files
            foreach (var file in Directory.GetFiles(source))
            {
                var destFile = Path.Combine(destination, Path.GetFileName(file));
                if (!File.Exists(destFile))
                {
                    File.Move(file, destFile);
                }
                else
                {
                    _logger.LogWarning("ResolveAliasFolders: File already exists, skipping: {File}", destFile);
                }
            }

            // Move sub-directories (season folders)
            foreach (var dir in Directory.GetDirectories(source))
            {
                var dirName = Path.GetFileName(dir);
                var destDirName = dirName;

                if (seasonOffset != 0)
                {
                    var match = SeasonFolderRegex.Match(dirName);
                    if (match.Success && int.TryParse(match.Groups["num"].Value, out var seasonNum))
                    {
                        var mappedSeason = seasonNum - seasonOffset;
                        if (mappedSeason < 1)
                        {
                            _logger.LogWarning("ResolveAliasFolders: Skipping '{Dir}', season offset {Offset} produces invalid season {Mapped}",
                                dir, seasonOffset, mappedSeason);
                            continue;
                        }
                        destDirName = $"{match.Groups["prefix"].Value} {mappedSeason}";
                    }
                }

                var destDir = Path.Combine(destination, destDirName);

                if (!Directory.Exists(destDir))
                {
                    Directory.Move(dir, destDir);
                }
                else
                {
                    // Recursively merge sub-directory contents (offset already applied at this level)
                    MergeDirectory(dir, destDir);
                }
            }

            // Remove the now-empty alias folder
            if (!Directory.EnumerateFileSystemEntries(source).Any())
            {
                Directory.Delete(source);
            }
            else
            {
                _logger.LogWarning("ResolveAliasFolders: Source folder not empty after merge, skipping delete: {Dir}", source);
            }
        }

    }
}
