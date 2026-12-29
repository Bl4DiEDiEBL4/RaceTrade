using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using RaceTrade;
using RaceTrade.Web.Services;

internal static class SectionSelectionRegressionTests
{
    private const string Release = "Modern.Family.S02E17.iNTERNAL.DVDRip.x264-UPRiSiNG";

    internal static async Task Run()
    {
        var originalDirectory = Environment.CurrentDirectory;
        var directory = Path.Combine(Path.GetTempPath(), "RaceTrade-section-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Environment.CurrentDirectory = directory;
            SQLiteHelper.InitializeDatabase();
            var store = new SiteStore();
            foreach (var name in new[] { "SOURCE-SITE", "TARGET-SITE" })
                store.Save(CreateSite(name));

            var config = store.Load("TARGET-SITE");
            var local = await RaceHelper.TestReleaseAgainstSection(JObject.FromObject(config), "TV-DVDRIP", Release);
            Check(local.Allowed, "The site editor test must allow the non-affil DVDRip release.");
            var global = await Filter();
            Check(global.AllowedSites.Contains("TARGET-SITE"),
                "Global test chose the wrong section: " + string.Join("; ", global.Skips.Select(s => s.Detail)));

            config.Sections.Reverse();
            store.Save(config, "TARGET-SITE");
            Check((await Filter()).AllowedSites.Contains("TARGET-SITE"), "Section order must not change which filters apply.");

            var dvd = config.Sections.Single(s => s.IrcName == "TV-DVDRIP");
            dvd.AffilOnly = true;
            store.Save(config, "TARGET-SITE");
            var restricted = await Filter();
            Check(restricted.Skips.Any(s => s.Site == "TARGET-SITE" && s.Section == "TV-DVDRIP" && s.Detail.Contains("affil-only")),
                "Affil-only must still block non-affil releases when enabled on the actual section.");
            dvd.AffilOnly = false;
            store.Save(config, "TARGET-SITE");
            RaceHelper.ClearCaches();
            RaceHelper.LoadAllSiteConfigs();
            Check((await Filter()).AllowedSites.Contains("TARGET-SITE"), "Saving Affil only off must survive a complete engine cache reload.");

            config.RaceSectionsEnabled.Remove("TV-DVDRIP");
            store.Save(config, "TARGET-SITE");
            Check((await Filter()).Skips.Any(s => s.Site == "TARGET-SITE" && s.Section == "TV-DVDRIP" && s.Reason == SkipReason.SectionDisabled),
                "A disabled exact section must not fall through to a different enabled alias.");
            config.RaceSectionsEnabled.Add("TV-DVDRIP");
            dvd.AllowInternal = false;
            store.Save(config, "TARGET-SITE");
            Check((await Filter()).Skips.Any(s => s.Site == "TARGET-SITE" && s.Section == "TV-DVDRIP" && s.Reason == SkipReason.InternalNotAllowed),
                "The selected section's internal-release restriction must still apply.");

            foreach (var name in new[] { "SOURCE-SITE", "TARGET-SITE" })
            {
                var shared = CreateSite(name);
                foreach (var section in shared.Sections)
                    section.Tags[0].MapFxpBackendSection = "TV-SD";
                store.Save(shared, name);
            }
            Check((await Filter("TV-SD", "TV-DVDRIP")).AllowedSites.Contains("TARGET-SITE"),
                "Source section context must select the right alias even when the backend name differs.");
            Check((await Filter("TV-SD", "TV")).Skips.Any(s => s.Site == "TARGET-SITE" && s.Section == "TV" && s.Detail.Contains("affil-only")),
                "A TV announce must not borrow the less restrictive TV-DVDRIP settings.");
            Check((await Filter("TV-SD", "TV-DVDRIP", globalPrebot: true)).AllowedSites.Contains("TARGET-SITE"),
                "Global Prespam Bots must continue using their original IRC section.");
            var ambiguous = await Filter("TV-SD");
            Check(!ambiguous.AllowedSites.Contains("TARGET-SITE") && ambiguous.Skips.Any(s => s.Detail.Contains("ambiguous IRC sections")),
                "Unresolvable aliases must produce an explicit mapping diagnostic, not borrow arbitrary filters.");

            foreach (var name in new[] { "SOURCE-SITE", "TARGET-SITE" })
            {
                var triggered = store.Load(name);
                triggered.Sections.Single(s => s.IrcName == "TV-DVDRIP").Tags[0].TriggerRegex = "(?i)DVDRip";
                triggered.Sections.Single(s => s.IrcName == "TV").Tags[0].TriggerRegex = "(?i)HDTV";
                store.Save(triggered, name);
            }
            Check((await Filter("TV-SD", "OTHER-ANNOUNCE-SECTION")).AllowedSites.Contains("TARGET-SITE"),
                "A unique matching trigger must resolve aliases when source section names differ.");

            // musch3l's real setup: the announce resolves TV-DVDRIP to backend "TV", but on
            // the target site TV-DVDRIP maps to its OWN backend section "TV-DVDRIP" while the
            // affil-only TV section maps to "TV". The target's TV-DVDRIP is then not a
            // candidate for backend "TV", and the old lookup fell through to TV and its
            // affil-only. The same-named section must win and keep its own routing.
            var srcOwn = CreateSite("SOURCE-SITE");
            foreach (var section in srcOwn.Sections) section.Tags[0].MapFxpBackendSection = "TV";
            store.Save(srcOwn, "SOURCE-SITE");
            var tgtOwn = CreateSite("TARGET-SITE");
            tgtOwn.Sections.Single(s => s.IrcName == "TV").Tags[0].MapFxpBackendSection = "TV";
            store.Save(tgtOwn, "TARGET-SITE");
            var ownRouting = await Filter("TV", "TV-DVDRIP");
            Check(ownRouting.AllowedSites.Contains("TARGET-SITE"),
                "A same-named section on the target must be used even when it maps to a different backend section: " +
                string.Join("; ", ownRouting.Skips.Select(s => s.Detail)));
            Check(ownRouting.SiteSections.TryGetValue("TARGET-SITE", out var ownSection) && ownSection == "TV-DVDRIP",
                "The target must keep its own backend section for the spreadjob.");
            Check((await Filter("TV", "-TV-DVDRIP-", prefix: "-", suffix: "-")).AllowedSites.Contains("TARGET-SITE"),
                "NEW announces carry the section prefix/suffix; they must be stripped before matching.");

            // The target's own mapping rules must be evaluated against its own backend
            // section, and a trigger miss must reject the target instead of silently
            // reusing the announce-side backend section.
            foreach (var name in new[] { "SOURCE-SITE", "TARGET-SITE" })
            {
                var mapped = CreateSite(name);
                mapped.Sections.Single(s => s.IrcName == "TV-DVDRIP").Tags[0].MapFxpBackendSection =
                    name == "SOURCE-SITE" ? "TV" : "TV-DVDRIP";
                mapped.Sections.Single(s => s.IrcName == "TV").Tags[0].MapFxpBackendSection = "TV";
                store.Save(mapped, name);
            }

            var targetMapping = store.Load("TARGET-SITE");
            targetMapping.Sections.Single(s => s.IrcName == "TV-DVDRIP").Tags[0].Rules =
                new() { "[group] == UPRiSiNG DROP" };
            store.Save(targetMapping, "TARGET-SITE");
            var mappingDrop = await Filter("TV", "TV-DVDRIP");
            Check(!mappingDrop.AllowedSites.Contains("TARGET-SITE") &&
                  mappingDrop.Skips.Any(s => s.Site == "TARGET-SITE" && s.Reason == SkipReason.Rules),
                "Target mapping DROP rules must be evaluated using that target's own backend section.");

            targetMapping.Sections.Single(s => s.IrcName == "TV-DVDRIP").Tags[0].Rules.Clear();
            targetMapping.Sections.Single(s => s.IrcName == "TV-DVDRIP").Tags[0].TriggerRegex = "(?i)HDTV";
            store.Save(targetMapping, "TARGET-SITE");
            var triggerMiss = await Filter("TV", "TV-DVDRIP");
            Check(!triggerMiss.AllowedSites.Contains("TARGET-SITE") &&
                  triggerMiss.Skips.Any(s => s.Site == "TARGET-SITE" && s.Reason == SkipReason.NoFxpBackendMapping),
                "A target whose mapping trigger does not match must not fall back to the announce backend section.");

            targetMapping.Sections.Single(s => s.IrcName == "TV-DVDRIP").Tags[0].TriggerRegex = "(?i)DVDRip";
            store.Save(targetMapping, "TARGET-SITE");
            var triggerMatch = await Filter("TV", "TV-DVDRIP");
            Check(triggerMatch.AllowedSites.Contains("TARGET-SITE") &&
                  triggerMatch.SiteSections.TryGetValue("TARGET-SITE", out var triggeredSection) && triggeredSection == "TV-DVDRIP",
                "A matching target mapping trigger must preserve that target's backend section.");

            var renamed = CreateSite("TARGET-SITE");
            renamed.Sections.RemoveAll(s => s.IrcName == "TV");
            renamed.Sections[0].IrcName = "LOCAL-TV-RIPS";
            renamed.Sections[0].Tags[0].MapFxpBackendSection = "TV-SD";
            renamed.RaceSectionsEnabled = new() { "LOCAL-TV-RIPS" };
            store.Save(renamed, "TARGET-SITE");
            Check((await Filter("TV-SD", "TV-DVDRIP")).AllowedSites.Contains("TARGET-SITE"),
                "Sites with a single backend mapping must keep supporting different local IRC section names.");
        }
        finally
        {
            RaceHelper.ClearCaches();
            SqliteConnection.ClearAllPools();
            Environment.CurrentDirectory = originalDirectory;
            Directory.Delete(directory, true);
        }
    }

    private static SiteConfig CreateSite(string name)
    {
        var site = SiteStore.NewSite(name);
        site.RaceSectionsEnabled = new() { "TV-DVDRIP", "TV" };
        site.Sections = new()
        {
            new Section { IrcName = "TV-DVDRIP", AffilOnly = false, AllowInternal = true,
                Rules = new(), Tags = new() { new Tag { MapFxpBackendSection = "TV-DVDRIP" } } },
            new Section { IrcName = "TV", AffilOnly = true, AllowInternal = true,
                Rules = new(), Tags = new() { new Tag { MapFxpBackendSection = "TV-DVDRIP" } } }
        };
        return site;
    }

    private static Task<FilterResult> Filter(string backend = "TV-DVDRIP", string source = null, bool globalPrebot = false,
        string prefix = "", string suffix = "") =>
        RaceHelper.FilterAllowedSites(new(), new(), new(), backend, Release, Release, prefix, suffix, "SOURCE-SITE",
            originalIrcSection: globalPrebot ? source : null, sourceIrcSection: source);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
