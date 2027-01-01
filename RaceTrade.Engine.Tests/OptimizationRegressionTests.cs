using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using RaceTrade;
using RaceTrader;

internal static class OptimizationRegressionTests
{
    internal static async Task Run()
    {
        RuleCachePreservesIsolationAndEdits();
        YearDetectionUsesStandaloneTokens();
        ImdbMatchesRequireTheRequestedTitle();
        StrictLanguageDetectionIgnoresTitleAliases();
        JobMonitorsAreScopedToBackendReleaseAndSection();
        await MetadataIsSharedWithoutSharingSiteDecisions();
        await MetadataPreservesFallbackAndCacheDurations();
        await LookupFallbackNotesMatchDecisions();
        await ExistingDatabaseGetsDuplicateIndex();
    }

    private static void ImdbMatchesRequireTheRequestedTitle()
    {
        var imdb = JArray.Parse(@"[
            {'id':'tt10545296','primaryTitle':'The Hunger Games: The Ballad of Songbirds & Snakes','startYear':2023,'type':'movie'},
            {'id':'tt22695402','primaryTitle':'Hunger','startYear':2023,'type':'movie'}
        ]");
        Check(IMDBHelper.PickBestMovieMatch(imdb, "Hunger", 2023)?["id"]?.ToString() == "tt22695402",
            "IMDb must prefer the exact title over an unrelated movie from the same year.");
        imdb.RemoveAt(1);
        Check(IMDBHelper.PickBestMovieMatch(imdb, "Hunger", 2023) == null,
            "IMDb must not cache an unrelated same-year result.");

        var tmdb = JArray.Parse(@"[
            {'id':1,'title':'The Hunger Games','release_date':'2023-01-01'},
            {'id':2,'title':'Hunger','release_date':'2023-01-01'}
        ]");
        Check(IMDBHelper.PickBestTmdbMatch(tmdb, "Hunger", 2023)?["id"]?.ToString() == "2",
            "TMDb must also match the title, not just the year.");
        Check(IMDBHelper.PickBestTmdbMatch(tmdb, "Hunger", 2022) == null,
            "A different release year must not be accepted.");
    }

    private static void YearDetectionUsesStandaloneTokens()
    {
        var cases = new Dictionary<string, string>
        {
            ["Big_G-Startin_All_Over-(ESA22053)-WEB-1995-BB"] = "1995",
            ["Big_G-Startin_All_Over_(Remixed)-(ESA22084)-WEB-2007-BB"] = "2007"
        };
        var config = JObject.Parse(@"{'sections':[{'irc_name':'MP3','rules':['[year] < 2025 DROP'],'tags':[]}]} ");

        foreach (var (release, expectedYear) in cases)
        {
            var attributes = RaceHelper.BuildRuleInput(release);
            Check(attributes.TryGetValue("year", out var year) && year == expectedYear,
                $"Year detection should return {expectedYear}, not a year embedded in a catalog ID, for '{release}'.");

            var engine = new RulesEngine();
            engine.LoadRulesForIrcSection(config, "MP3", "MP3");
            Check(engine.Evaluate(attributes, "MP3") == "DROP",
                $"The [year] < 2025 rule should drop '{release}' using year {expectedYear}.");
        }

        var catalogOnly = RaceHelper.ParseReleaseName("Big_G-Startin_All_Over-(ESA22084)-WEB-BB");
        Check(!catalogOnly.ContainsKey("year"), "A four-digit substring inside a catalog ID is not a release year.");
    }

    private static void StrictLanguageDetectionIgnoresTitleAliases()
    {
        var previous = Environment.CurrentDirectory;
        var directory = Path.Combine(Path.GetTempPath(), "RaceTrade-strict-language-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Environment.CurrentDirectory = directory;
            ReleaseClassifier.Save(new ReleaseClassifierConfig
            {
                StrictLanguageDetection = true,
                LanguageMappings = new()
                {
                    new() { Code = "ES", Aliases = new() { "SPANISH" } },
                    new() { Code = "TR", Aliases = new() { "TURKiSH" } }
                },
                Rules = new()
                {
                    new() { FromSection = "GENERAL", Match = "[language] exists", SetSection = "LANG-{lang}" }
                }
            });

            const string titleAlias = "Amanda.And.Alans.Spanish.Christmas.Special.2026.1080p.HDTV.H264-FTP";
            var titleAttributes = RaceHelper.BuildRuleInput(titleAlias);
            Check(!titleAttributes.ContainsKey("language") && !titleAttributes.ContainsKey("lang"),
                "Strict mode must not re-add a language alias found in the pre-year title through the legacy parser.");
            Check(ReleaseClassifier.Classify(titleAlias, "GENERAL", SectionDetectionModes.ClassifierOnly).FinalSection == "GENERAL",
                "A title word before the year must not route to a language-specific classifier section.");

            const string taggedLanguage = "The.Valet.2022.TURKiSH.DV.HDR.2160p.WEB.H265-byteFactory";
            var languageAttributes = RaceHelper.BuildRuleInput(taggedLanguage);
            Check(languageAttributes.TryGetValue("lang", out var code) && code == "TR",
                "Strict mode must still detect a configured language alias after the year.");
            Check(ReleaseClassifier.Classify(taggedLanguage, "GENERAL", SectionDetectionModes.ClassifierOnly).FinalSection == "LANG-TR",
                "A language tag after the year must continue to classify into its mapped language section.");
        }
        finally
        {
            Environment.CurrentDirectory = previous;
            Directory.Delete(directory, true);
        }
    }

    private static void JobMonitorsAreScopedToBackendReleaseAndSection()
    {
        var first = FxpBackendRacer.CreateJobMonitorKey("Release-GROUP", "TV", "backend-a.test", "59010");
        Check(first == FxpBackendRacer.CreateJobMonitorKey("Release-GROUP", "TV", "https://backend-a.test", "59010"),
            "Equivalent endpoint spellings must share one progress monitor.");
        Check(first != FxpBackendRacer.CreateJobMonitorKey("Release-GROUP", "TV", "backend-b.test", "59010"),
            "The same release and section on different backend hosts need independent monitors.");
        Check(first != FxpBackendRacer.CreateJobMonitorKey("Release-GROUP", "TV", "backend-a.test", "59011"),
            "Different backend ports need independent monitors.");
        Check(first != FxpBackendRacer.CreateJobMonitorKey("Release-GROUP", "MOVIES", "backend-a.test", "59010"),
            "Different sections need independent monitors.");
        Check(first != FxpBackendRacer.CreateJobMonitorKey("Other-GROUP", "TV", "backend-a.test", "59010"),
            "Different releases need independent monitors.");
    }

    private static void RuleCachePreservesIsolationAndEdits()
    {
        var config = JObject.Parse(@"{'sections':[{'irc_name':'TV','rules':[
            '[release] contains INTERNAL DROP', '[group] == TRUSTED EXCEPT'],
            'tags':[{'cbftp_section':'TV-HD','rules':['[release] contains 1080p ALLOW']}]}]}");
        var input = new Dictionary<string, string>
        {
            ["release"] = "Example.INTERNAL.1080p-TRUSTED", ["group"] = "TRUSTED"
        };
        Parallel.For(0, 38, _ =>
        {
            var engine = new RulesEngine();
            engine.LoadRulesForIrcSection(config, "TV", "TV-HD");
            Check(engine.Evaluate(input, "TV-HD") == "ALLOW", "EXCEPT must still override DROP.");
            engine._sectionRules[1].Value = "OTHER";
            Check(engine.Evaluate(input, "TV-HD") == "DROP", "Evaluator state must remain independent.");
        });

        var fresh = new RulesEngine();
        fresh.LoadRules(config, "TV-HD");
        Check(fresh.Evaluate(input, "TV-HD") == "ALLOW", "Mutable rules must not poison cached rules.");
        config["sections"][0]["rules"][1] = "[group] == OTHER EXCEPT";
        fresh.LoadRulesForIrcSection(config, "TV", "TV-HD");
        Check(fresh.Evaluate(input, "TV-HD") == "DROP", "Config edits must take effect immediately.");
    }

    private static async Task MetadataIsSharedWithoutSharingSiteDecisions()
    {
        var movieCalls = 0;
        var showCalls = 0;
        var lookup = new ReleaseMetadataLookup(
            () =>
            {
                Interlocked.Increment(ref movieCalls);
                return Task.FromResult(new MovieReleaseInfo
                {
                    Movie = new IMDBMovie { Title = "Example", ImdbRating = 7, Languages = new() { "English" } }
                });
            },
            _ =>
            {
                Interlocked.Increment(ref showCalls);
                return Task.FromResult(new TVShowReleaseInfo { Show = new TVMazeShow { Name = "Example", Language = "English" } });
            });
        await Task.WhenAll(Enumerable.Range(0, 38).Select(site => Task.Run(async () =>
        {
            var result = await RaceHelper.ValidateIMDB("Example.1080p-GROUP",
                new JObject { ["min_rating"] = site % 2 == 0 ? 6 : 8 }, "SITE" + site, lookup);
            Check((result == null) == (site % 2 == 0), "Site rating filters must remain independent.");
            Check(await RaceHelper.ValidateTVMaze("Example.1080p-GROUP", new JObject(), "SITE" + site, lookup) == null,
                "TVMaze data must remain usable by every site.");
        })));
        Check(movieCalls == 1 && showCalls == 1, "38 sites must share one lookup per metadata provider.");
    }

    private static async Task MetadataPreservesFallbackAndCacheDurations()
    {
        var showCalls = new List<int>();
        var movieCalls = 0;
        var lookup = new ReleaseMetadataLookup(() =>
        {
            movieCalls++;
            return Task.FromException<MovieReleaseInfo>(new InvalidOperationException("test lookup failure"));
        }, days =>
        {
            showCalls.Add(days);
            return Task.FromResult<TVShowReleaseInfo>(null);
        });
        Check(await RaceHelper.ValidateIMDB("Example-GROUP",
            new JObject { ["bypass_if_matches"] = new JArray("Example*") }, "BYPASS", lookup) == null,
            "Bypassed sites must not perform a lookup.");
        Check(movieCalls == 0, "Bypass must stay lazy.");
        Check(await RaceHelper.ValidateIMDB("Example-GROUP", new JObject(), "ALLOW", lookup) == null,
            "Fallback-on-error must still allow.");
        Check(await RaceHelper.ValidateIMDB("Example-GROUP",
            new JObject { ["fallback_on_error"] = false }, "BLOCK", lookup) != null,
            "Sites disabling fallback must still block the same lookup error.");
        Check(movieCalls == 1, "Lookup failures must not repeat for each site.");
        await lookup.GetShowAsync(7);
        await lookup.GetShowAsync(7);
        await lookup.GetShowAsync(1);
        Check(showCalls.SequenceEqual(new[] { 7, 1 }), "Different TVMaze cache durations must not share results.");
    }

    private static async Task LookupFallbackNotesMatchDecisions()
    {
        var missing = new ReleaseMetadataLookup(() => Task.FromResult<MovieReleaseInfo>(null),
            _ => Task.FromResult<TVShowReleaseInfo>(null));
        var imdbNotes = new List<string>();
        var tvNotes = new List<string>();
        Check(await RaceHelper.ValidateIMDB("Example-GROUP", new JObject(), "TEST", missing, imdbNotes) == null &&
            imdbNotes.Single().Contains("no data found"), "Default IMDb fallback must explicitly report missing data.");
        Check(await RaceHelper.ValidateTVMaze("Example-GROUP", new JObject(), "TEST", missing, tvNotes) == null &&
            tvNotes.Single().Contains("no data found"), "Default TVMaze fallback must explicitly report missing data.");

        var strict = new JObject { ["fallback_on_error"] = false };
        imdbNotes.Clear();
        tvNotes.Clear();
        Check(await RaceHelper.ValidateIMDB("Example-GROUP", strict, "TEST", missing, imdbNotes) != null && imdbNotes.Count == 0,
            "Strict IMDb filtering must block missing data without an allowed-fallback note.");
        Check(await RaceHelper.ValidateTVMaze("Example-GROUP", strict, "TEST", missing, tvNotes) != null && tvNotes.Count == 0,
            "Strict TVMaze filtering must block missing data without an allowed-fallback note.");

        var failed = new ReleaseMetadataLookup(() => Task.FromException<MovieReleaseInfo>(new InvalidOperationException("offline")),
            _ => Task.FromException<TVShowReleaseInfo>(new InvalidOperationException("offline")));
        Check(await RaceHelper.ValidateIMDB("Example-GROUP", new JObject(), "TEST", failed, imdbNotes) == null &&
            imdbNotes.Single().Contains("lookup failed"), "IMDb lookup failures allowed by fallback must be explained.");
        Check(await RaceHelper.ValidateTVMaze("Example-GROUP", new JObject(), "TEST", failed, tvNotes) == null &&
            tvNotes.Single().Contains("lookup failed"), "TVMaze lookup failures allowed by fallback must be explained.");
        Check(await RaceHelper.ValidateIMDB("Example-GROUP", strict, "TEST", failed) != null &&
            await RaceHelper.ValidateTVMaze("Example-GROUP", strict, "TEST", failed) != null,
            "Disabling fallback must still block provider exceptions.");

        imdbNotes.Clear();
        tvNotes.Clear();
        var valid = new ReleaseMetadataLookup(() => Task.FromResult(new MovieReleaseInfo { Movie = new IMDBMovie { Title = "Example" } }),
            _ => Task.FromResult(new TVShowReleaseInfo { Show = new TVMazeShow { Name = "Example" } }));
        Check(await RaceHelper.ValidateIMDB("Example-GROUP", strict, "TEST", valid, imdbNotes) == null && imdbNotes.Count == 0 &&
            await RaceHelper.ValidateTVMaze("Example-GROUP", strict, "TEST", valid, tvNotes) == null && tvNotes.Count == 0,
            "A genuine metadata pass must not be labelled as fallback.");
        var bypass = new JObject { ["fallback_on_error"] = false, ["bypass_if_matches"] = new JArray("Example*") };
        Check(await RaceHelper.ValidateIMDB("Example-GROUP", bypass, "TEST", failed, imdbNotes) == null &&
            imdbNotes.Single().Contains("bypass pattern"), "IMDb bypass must be reported as skipped, not as a metadata pass.");
        Check(await RaceHelper.ValidateTVMaze("Example-GROUP", bypass, "TEST", failed, tvNotes) == null &&
            tvNotes.Single().Contains("bypass pattern"), "TVMaze bypass must be reported as skipped, not as a metadata pass.");
    }

    private static async Task ExistingDatabaseGetsDuplicateIndex()
    {
        var originalDirectory = Environment.CurrentDirectory;
        var testDirectory = Path.Combine(Path.GetTempPath(), "RaceTrade-index-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(testDirectory, "db"));
        try
        {
            Environment.CurrentDirectory = testDirectory;
            SqliteRuntime.EnsureInitialized();
            using (var connection = new SqliteConnection("Data Source=db/Racelog.db"))
            {
                connection.Open();
                using var seed = connection.CreateCommand();
                seed.CommandText = @"CREATE TABLE ProcessedReleases (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT, ReleaseName TEXT NOT NULL,
                    Category TEXT NOT NULL, SiteName TEXT NOT NULL, DateProcessed INTEGER NOT NULL, Pretime INTEGER);
                    INSERT INTO ProcessedReleases (ReleaseName,Category,SiteName,DateProcessed,Pretime)
                    VALUES ('Existing-GROUP','TV','SITEA',1,0),('Existing-GROUP','TV','SITEB',2,0);";
                seed.ExecuteNonQuery();
            }
            SQLiteHelper.InitializeDatabase();
            SQLiteHelper.InitializeDatabase();
            Check(SQLiteHelper.CountProcessedReleases() == 2, "Index migration must preserve old rows and duplicates.");
            Check(await SQLiteHelper.IsReleaseProcessedAsync("Existing-GROUP"), "Existing releases must still be detected.");
            Check(!await SQLiteHelper.IsReleaseProcessedAsync("Missing-GROUP"), "Unseen releases must remain new.");
            using var verify = new SqliteConnection("Data Source=db/Racelog.db;Pooling=False");
            verify.Open();
            using var explain = verify.CreateCommand();
            explain.CommandText = "EXPLAIN QUERY PLAN SELECT 1 FROM ProcessedReleases WHERE ReleaseName = 'Existing-GROUP' LIMIT 1";
            using var reader = explain.ExecuteReader();
            Check(reader.Read(), "Duplicate lookup must have a query plan.");
            var queryPlan = reader.GetString(3);
            Check(queryPlan.Contains("idx_processed_release_name", StringComparison.Ordinal),
                "Duplicate lookup must use the index rather than scan the table: " + queryPlan);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Environment.CurrentDirectory = originalDirectory;
            Directory.Delete(testDirectory, recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
