using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace InGameModBrowser.Nexus
{
    /// <summary>A Valheim mod on Nexus Mods (GraphQL v2 "Mod").</summary>
    public class NexusMod
    {
        [JsonProperty("modId")] public int ModId;
        [JsonProperty("name")] public string Name;
        [JsonProperty("summary")] public string Summary;
        [JsonProperty("version")] public string Version;
        [JsonProperty("author")] public string Author;
        [JsonProperty("uploader")] public NexusUser Uploader;
        [JsonProperty("endorsements")] public long Endorsements;
        [JsonProperty("downloads")] public long Downloads;
        [JsonProperty("updatedAt")] public DateTime UpdatedAt;
        [JsonProperty("adultContent")] public bool AdultContent;
        [JsonProperty("thumbnailUrl")] public string ThumbnailUrl;
        [JsonProperty("pictureUrl")] public string PictureUrl;

        public string PageUrl => NexusClient.ModPageUrl(ModId);
        public string AuthorName => !string.IsNullOrEmpty(Author) ? Author : Uploader?.Name ?? "unknown";
    }

    public class NexusUser
    {
        [JsonProperty("name")] public string Name;
    }

    /// <summary>A downloadable file of a mod (GraphQL v2 "ModFile").</summary>
    public class NexusFile
    {
        [JsonProperty("fileId")] public int FileId;
        [JsonProperty("name")] public string Name;
        [JsonProperty("version")] public string Version;
        [JsonProperty("category")] public string Category;        // MAIN, OPTIONAL, UPDATE, MISCELLANEOUS, OLD_VERSION, ARCHIVED, REMOVED
        [JsonProperty("sizeInBytes")] public string SizeInBytes;  // a string in the API
        [JsonProperty("date")] public long Date;                  // unix seconds
        [JsonProperty("uri")] public string Uri;                  // older files: "Mod-1042-1-2-0-1618903412.zip"; newer: a storage path without an extension
        [JsonProperty("description")] public string Description;

        public string Extension
        {
            get
            {
                var name = Uri ?? "";
                var dot = name.LastIndexOf('.');
                return dot > name.LastIndexOf('/') && dot >= 0 ? name.Substring(dot).ToLowerInvariant() : "";
            }
        }

        /// <summary>Known to be another archive type (.7z, .rar), which can't be installed here. Newer files don't say,
        /// so those are checked after downloading.</summary>
        public bool IsKnownNotZip => Extension.Length > 0 && Extension != ".zip";
        public long Bytes => long.TryParse(SizeInBytes, out var b) ? b : 0;
        public DateTime Uploaded => DateTimeOffset.FromUnixTimeSeconds(Date).UtcDateTime;

        /// <summary>Files players normally want; old, archived and removed versions are hidden.</summary>
        public bool IsCurrent =>
            Category == "MAIN" || Category == "OPTIONAL" || Category == "UPDATE" || Category == "MISCELLANEOUS";
    }

    /// <summary>One page of search results.</summary>
    public class NexusPage
    {
        public int TotalCount;
        public List<NexusMod> Mods = new List<NexusMod>();
    }
}
