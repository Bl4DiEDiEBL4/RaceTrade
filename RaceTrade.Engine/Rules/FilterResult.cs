using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RaceTrade
{
    /// <summary>
    /// Represents the result of filtering allowed sites for a release.
    /// Provides clear status codes instead of ambiguous null returns.
    /// </summary>
    public class FilterResult
    {
        /// <summary>
        /// List of sites allowed to race this release.
        /// Null if Status != Success.
        /// </summary>
        public List<string> AllowedSites { get; set; }

        /// <summary>
        /// Subset of AllowedSites that are download-only for this release because
        /// the release group is in the site's affils list. These sites still race
        /// (download side) but are not upload targets. Never null.
        /// </summary>
        public List<string> DlOnlySites { get; set; } = new List<string>();

        /// <summary>
        /// FXP backend section each allowed site should receive, resolved from THAT
        /// site's own mappings and trigger regexes (site key -> section). Only sites
        /// whose section differs from <see cref="FxpBackendSection"/> are listed.
        ///
        /// Before this existed the section was decided once from the announcing site
        /// and sent to every target. A site that routes VR releases to its own
        /// "-XXX-PAYSITE-VR" section got them dumped into "XXX-PAYSITE" and nuked,
        /// while the release tester (which evaluates the site's own triggers) said
        /// the routing was fine. Never null.
        /// </summary>
        public Dictionary<string, string> SiteSections { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// For allowed sites: which IRC section was used, how many rules were checked
        /// and what the rule engine saw (year, resolution, ...). Lets Test release answer
        /// "why did this pass?" without debug logging. Never null.
        /// </summary>
        public Dictionary<string, string> SiteNotes { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Status of the filter operation.
        /// </summary>
        public FilterStatus Status { get; set; }

        /// <summary>
        /// Human-readable message describing the result.
        /// </summary>
        public string Message { get; set; }

        /// <summary>
        /// The FXP backend section that was evaluated.
        /// </summary>
        public string FxpBackendSection { get; set; }

        /// <summary>
        /// The release name that was evaluated.
        /// </summary>
        public string ReleaseName { get; set; }

        /// <summary>
        /// Per-site rejections collected while filtering.
        ///
        /// Without this the caller only ever learned "all sites were filtered out" — a
        /// release dropped by twelve different site rules produced one useless line. The
        /// Skips page and Test Release both read this.
        /// </summary>
        public List<SkipRecord> Skips { get; } = new List<SkipRecord>();

        /// <summary>
        /// Creates a successful result.
        /// </summary>
        public static FilterResult Success(string releaseName, string fxpBackendSection, List<string> allowedSites, List<string> dlOnlySites = null)
        {
            return new FilterResult
            {
                Status = FilterStatus.Success,
                AllowedSites = allowedSites,
                DlOnlySites = dlOnlySites ?? new List<string>(),
                ReleaseName = releaseName,
                FxpBackendSection = fxpBackendSection,
                Message = $"Found [{allowedSites.Count}] allowed site(s)"
            };
        }

        /// <summary>
        /// Creates a duplicate result.
        /// </summary>
        public static FilterResult Duplicate(string releaseName)
        {
            return new FilterResult
            {
                Status = FilterStatus.Duplicate,
                AllowedSites = null,
                ReleaseName = releaseName,
                Message = "Already being processed"
            };
        }

        /// <summary>
        /// Creates a no-sites result.
        /// </summary>
        public static FilterResult NoSites(string releaseName, string fxpBackendSection, string reason)
        {
            return new FilterResult
            {
                Status = FilterStatus.NoSites,
                AllowedSites = new List<string>(),
                ReleaseName = releaseName,
                FxpBackendSection = fxpBackendSection,
                Message = $"No allowed sites in section [{fxpBackendSection}]: [{reason}]"
            };
        }

        /// <summary>
        /// Creates an insufficient sites result.
        /// </summary>
        public static FilterResult InsufficientSites(string releaseName, string fxpBackendSection, int siteCount, List<string> allowedSites = null)
        {
            string message;

            if (allowedSites != null && allowedSites.Any())
            {
                message = $"Insufficient sites: found [{siteCount}] ([{string.Join(", ", allowedSites)}]), need at least [2]";
            }
            else
            {
                message = $"Insufficient sites: found [{siteCount}], need at least [2]";
            }

            return new FilterResult
            {
                Status = FilterStatus.InsufficientSites,
                AllowedSites = allowedSites ?? new List<string>(),
                ReleaseName = releaseName,
                FxpBackendSection = fxpBackendSection,
                Message = message
            };
        }

        /// <summary>
        /// Creates an error result.
        /// </summary>
        public static FilterResult Error(string releaseName, string errorMessage)
        {
            return new FilterResult
            {
                Status = FilterStatus.Error,
                AllowedSites = null,
                ReleaseName = releaseName,
                Message = $"Error filtering sites: [{errorMessage}]"
            };
        }

        /// <summary>
        /// Creates a globally blacklisted result.
        /// </summary>
        public static FilterResult GloballyBlacklisted(string releaseName, string pattern)
        {
            return new FilterResult
            {
                Status = FilterStatus.GloballyBlacklisted,
                AllowedSites = null,
                ReleaseName = releaseName,
                Message = $"Matched global blacklist pattern: [{pattern}]"
            };
        }
    }

    /// <summary>
    /// Status codes for site filtering operations.
    /// </summary>
    public enum FilterStatus
    {
        /// <summary>
        /// Sites successfully filtered, ready to transfer.
        /// </summary>
        Success,

        /// <summary>
        /// Release is already being processed (duplicate).
        /// </summary>
        Duplicate,

        /// <summary>
        /// No sites matched the filtering criteria.
        /// </summary>
        NoSites,

        /// <summary>
        /// Some sites matched but not enough (need at least 2).
        /// </summary>
        InsufficientSites,

        /// <summary>
        /// An error occurred during filtering.
        /// </summary>
        Error,

        /// <summary>
        /// Release matched global blacklist pattern.
        /// </summary>
        GloballyBlacklisted
    }
}