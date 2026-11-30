using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace InGameModBrowser.Thunderstore
{
    /// <summary>Shape of one entry in /c/valheim/api/v1/package/ (only the fields we use).</summary>
    internal class RawPackage
    {
        [JsonProperty("name")] public string Name;
        [JsonProperty("full_name")] public string FullName;
        [JsonProperty("owner")] public string Owner;
        [JsonProperty("package_url")] public string PackageUrl;
        [JsonProperty("date_updated")] public DateTime DateUpdated;
        [JsonProperty("rating_score")] public int RatingScore;
        [JsonProperty("is_pinned")] public bool IsPinned;
        [JsonProperty("is_deprecated")] public bool IsDeprecated;
        [JsonProperty("has_nsfw_content")] public bool HasNsfwContent;
        [JsonProperty("categories")] public List<string> Categories;
        [JsonProperty("versions")] public List<RawVersion> Versions;
    }

    internal class RawVersion
    {
        [JsonProperty("version_number")] public string VersionNumber;
        [JsonProperty("description")] public string Description;
        [JsonProperty("icon")] public string Icon;
        [JsonProperty("dependencies")] public List<string> Dependencies;
        [JsonProperty("download_url")] public string DownloadUrl;
        [JsonProperty("downloads")] public long Downloads;
        [JsonProperty("file_size")] public long FileSize;
    }

    /// <summary>Compact, latest-version-only view of a package kept in memory.</summary>
    public class PackageInfo
    {
        public string FullName;      // Owner-Name
        public string Name;
        public string Owner;
        public string PackageUrl;
        public DateTime Updated;
        public int Rating;
        public bool Pinned;
        public bool Deprecated;
        public bool Nsfw;
        public string[] Categories;

        public string Version;
        public string Description;
        public string IconUrl;
        public string DownloadUrl;
        public long FileSize;
        public string[] Dependencies;  // Owner-Name-1.2.3
        public long TotalDownloads;

        public string SearchText;      // lowercase haystack for filtering

        internal static PackageInfo From(RawPackage raw)
        {
            if (raw?.FullName == null || raw.Versions == null || raw.Versions.Count == 0)
                return null;

            var latest = raw.Versions[0]; // API lists newest first
            var info = new PackageInfo
            {
                FullName = raw.FullName,
                Name = raw.Name,
                Owner = raw.Owner,
                PackageUrl = raw.PackageUrl,
                Updated = raw.DateUpdated,
                Rating = raw.RatingScore,
                Pinned = raw.IsPinned,
                Deprecated = raw.IsDeprecated,
                Nsfw = raw.HasNsfwContent,
                Categories = raw.Categories?.ToArray() ?? Array.Empty<string>(),
                Version = latest.VersionNumber,
                Description = latest.Description ?? "",
                IconUrl = latest.Icon,
                DownloadUrl = latest.DownloadUrl,
                FileSize = latest.FileSize,
                Dependencies = latest.Dependencies?.ToArray() ?? Array.Empty<string>(),
                TotalDownloads = raw.Versions.Sum(v => v.Downloads),
            };
            info.SearchText = $"{info.Name} {info.Owner} {info.Description} {string.Join(" ", info.Categories)}"
                .Replace('_', ' ').ToLowerInvariant();
            return info;
        }

        /// <summary>"Owner-Name-1.2.3" → "Owner-Name".</summary>
        public static string FullNameFromDependency(string dependency)
        {
            var i = dependency.LastIndexOf('-');
            return i > 0 ? dependency.Substring(0, i) : dependency;
        }
    }
}
