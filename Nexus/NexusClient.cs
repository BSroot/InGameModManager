using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace InGameModBrowser.Nexus
{
    public enum NexusSort { Downloads, Endorsements, Updated, Name }

    /// <summary>
    /// Talks to Nexus Mods. Searching and file lists use the public GraphQL v2 API (no login needed); download
    /// links use the REST v1 API with the player's OAuth access token from <see cref="NexusAuth"/>.
    /// Every request is started by something the player did.
    /// </summary>
    public class NexusClient
    {
        public const string GameDomain = "valheim";
        public const int GameId = 3667;
        public const string ApplicationName = "InGameModManager";
        private const string GraphQlUrl = "https://api.nexusmods.com/v2/graphql";
        private const string RestBase = "https://api.nexusmods.com/v1";

        private const string ModFields =
            "modId name summary version author uploader { name } endorsements downloads updatedAt adultContent thumbnailUrl pictureUrl";

        private readonly MonoBehaviour _host;

        public NexusClient(MonoBehaviour host) { _host = host; }

        public static string ModPageUrl(int modId) => $"https://www.nexusmods.com/{GameDomain}/mods/{modId}";
        public static string FilesPageUrl(int modId) => ModPageUrl(modId) + "?tab=files";
        public static string FilePageUrl(int modId, int fileId) => ModPageUrl(modId) + $"?tab=files&file_id={fileId}";

        // ---------------------------------------------------------------- search

        /// <summary>One page of Valheim mods matching <paramref name="term"/> (all mods when empty).</summary>
        public void Search(string term, NexusSort sort, int offset, int count, bool includeAdult, Action<NexusPage, string> done) =>
            _host.StartCoroutine(SearchRoutine(term, sort, offset, count, includeAdult, done));

        private IEnumerator SearchRoutine(string term, NexusSort sort, int offset, int count, bool includeAdult, Action<NexusPage, string> done)
        {
            var filter = new JObject { ["gameDomainName"] = Values(GameDomain, "EQUALS") };
            if (!string.IsNullOrWhiteSpace(term)) filter["nameStemmed"] = Values(term.Trim(), "MATCHES");
            if (!includeAdult) filter["adultContent"] = new JArray(new JObject { ["value"] = false, ["op"] = "EQUALS" });

            var sortField = sort == NexusSort.Endorsements ? "endorsements"
                          : sort == NexusSort.Updated ? "updatedAt"
                          : sort == NexusSort.Name ? "name"
                          : "downloads";
            var direction = sort == NexusSort.Name ? "ASC" : "DESC";

            var body = new JObject
            {
                ["query"] = "query($f: ModsFilter, $s: [ModsSort!], $o: Int, $c: Int) { mods(filter: $f, sort: $s, offset: $o, count: $c) { totalCount nodes { " + ModFields + " } } }",
                ["variables"] = new JObject
                {
                    ["f"] = filter,
                    ["s"] = new JArray(new JObject { [sortField] = new JObject { ["direction"] = direction } }),
                    ["o"] = offset,
                    ["c"] = count,
                },
            };

            JToken data = null;
            string error = null;
            yield return GraphQl(body, d => data = d, e => error = e);
            if (error != null) { done(null, error); yield break; }

            NexusPage page = null;
            try
            {
                var mods = data["mods"];
                page = new NexusPage
                {
                    TotalCount = (int?)mods?["totalCount"] ?? 0,
                    Mods = mods?["nodes"]?.ToObject<List<NexusMod>>() ?? new List<NexusMod>(),
                };
            }
            catch (Exception e)
            {
                error = "Nexus Mods sent an unexpected reply.";
                Plugin.Log.LogWarning($"Bad Nexus search response: {e.Message}");
            }
            done(page, error);
        }

        private static JArray Values(string value, string op) =>
            new JArray(new JObject { ["value"] = value, ["op"] = op });

        // ---------------------------------------------------------------- one mod / its files

        private readonly Dictionary<int, List<NexusFile>> _files = new Dictionary<int, List<NexusFile>>();
        private readonly Dictionary<int, string> _filesError = new Dictionary<int, string>();
        private readonly HashSet<int> _filesLoading = new HashSet<int>();

        /// <summary>A mod's files (current ones first, newest first), or null while loading. Errors via <see cref="FilesError"/>.</summary>
        public List<NexusFile> GetFiles(int modId)
        {
            if (_files.TryGetValue(modId, out var files)) return files;
            if (!_filesError.ContainsKey(modId) && _filesLoading.Add(modId))
                _host.StartCoroutine(LoadFiles(modId));
            return null;
        }

        public string FilesError(int modId) => _filesError.TryGetValue(modId, out var e) ? e : null;

        /// <summary>Waits until <see cref="GetFiles"/> has the mod's files or an error.</summary>
        public IEnumerator WaitForFiles(int modId)
        {
            while (GetFiles(modId) == null && FilesError(modId) == null) yield return null;
        }

        /// <summary>One mod's details (for links that only carry the mod's number).</summary>
        public IEnumerator GetMod(int modId, Action<NexusMod> onMod, Action<string> onError)
        {
            var body = new JObject
            {
                ["query"] = "query($m: ID!, $g: ID!) { mod(modId: $m, gameId: $g) { " + ModFields + " } }",
                ["variables"] = new JObject { ["m"] = modId.ToString(), ["g"] = GameId.ToString() },
            };
            JToken data = null;
            string error = null;
            yield return GraphQl(body, d => data = d, e => error = e);
            if (error != null) { onError(error); yield break; }

            NexusMod mod = null;
            try { mod = data?["mod"]?.ToObject<NexusMod>(); }
            catch (Exception e) { Plugin.Log.LogWarning($"Bad Nexus mod {modId}: {e.Message}"); }
            if (mod == null) onError($"Nexus Mods has no Valheim mod number {modId}.");
            else onMod(mod);
        }

        public void RetryFiles(int modId)
        {
            _filesError.Remove(modId);
            _files.Remove(modId);
        }

        private IEnumerator LoadFiles(int modId)
        {
            var body = new JObject
            {
                ["query"] = "query($m: ID!, $g: ID!) { modFiles(modId: $m, gameId: $g) { fileId name version category sizeInBytes date uri description } }",
                ["variables"] = new JObject { ["m"] = modId.ToString(), ["g"] = GameId.ToString() },
            };
            JToken data = null;
            string error = null;
            yield return GraphQl(body, d => data = d, e => error = e);
            _filesLoading.Remove(modId);

            if (error == null)
            {
                try
                {
                    _files[modId] = (data["modFiles"]?.ToObject<List<NexusFile>>() ?? new List<NexusFile>())
                        .OrderByDescending(f => f.IsCurrent)
                        .ThenBy(f => f.Category == "MAIN" ? 0 : 1)
                        .ThenByDescending(f => f.Date)
                        .ToList();
                    yield break;
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning($"Bad Nexus file list for mod {modId}: {e.Message}");
                    error = "Nexus Mods sent an unexpected reply.";
                }
            }
            _filesError[modId] = error;
        }

        /// <summary>
        /// The newest main file of a mod (for updating an installed mod), plus the mod's current version.
        /// </summary>
        public NexusFile LatestMainFile(int modId) =>
            GetFiles(modId)?.Where(f => f.Category == "MAIN").OrderByDescending(f => f.Date).FirstOrDefault();

        private readonly Dictionary<int, string> _latestVersion = new Dictionary<int, string>();
        private readonly HashSet<int> _versionLoading = new HashSet<int>();
        private float _versionsCheckedAt = -1f;

        /// <summary>The mod's current version on Nexus Mods (null while unknown). Rechecked at most every 30 minutes.</summary>
        public string LatestVersion(int modId)
        {
            if (_versionsCheckedAt >= 0 && Time.realtimeSinceStartup - _versionsCheckedAt > 1800f)
            {
                _latestVersion.Clear();
                _versionsCheckedAt = -1f;
            }
            if (_latestVersion.TryGetValue(modId, out var v)) return v;
            if (_versionLoading.Add(modId)) _host.StartCoroutine(LoadVersion(modId));
            return null;
        }

        private IEnumerator LoadVersion(int modId)
        {
            var body = new JObject
            {
                ["query"] = "query($m: ID!, $g: ID!) { mod(modId: $m, gameId: $g) { version } }",
                ["variables"] = new JObject { ["m"] = modId.ToString(), ["g"] = GameId.ToString() },
            };
            JToken data = null;
            string error = null;
            yield return GraphQl(body, d => data = d, e => error = e);
            _versionLoading.Remove(modId);
            if (_versionsCheckedAt < 0) _versionsCheckedAt = Time.realtimeSinceStartup;
            _latestVersion[modId] = error == null ? (string)data?["mod"]?["version"] ?? "" : ""; // "" = unknown, don't retry
        }

        // ---------------------------------------------------------------- downloads (logged in)

        /// <summary>
        /// Asks Nexus Mods for a download link. Nexus only hands these out through the API to Premium members;
        /// everyone else downloads from the website.
        /// </summary>
        /// With <paramref name="link"/> (from the website's "Mod Manager Download" button) any logged-in account works.
        public IEnumerator GetDownloadUrl(int modId, int fileId, string accessToken, Action<string> onUrl, Action<string> onError,
            NxmLink link = null)
        {
            var url = $"{RestBase}/games/{GameDomain}/mods/{modId}/files/{fileId}/download_link.json";
            if (link != null && !string.IsNullOrEmpty(link.Key))
                url += $"?key={Uri.EscapeDataString(link.Key)}&expires={link.Expires}";
            using (var req = UnityWebRequest.Get(url))
            {
                SetHeaders(req);
                NexusAuth.Authorize(req, accessToken);
                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    onError(req.responseCode == 403
                        ? link != null
                            ? "Nexus Mods refused that download link (it may have expired, or belong to another account). " +
                              "Click \"Mod Manager Download\" on the website again."
                            : "Nexus Mods only allows direct downloads for Premium members. Use \"Download on Nexus\" instead."
                        : req.responseCode == 401
                            ? "Your Nexus Mods login has expired. Log in again."
                            : $"Nexus Mods refused the download ({req.responseCode} {req.error}).");
                    yield break;
                }

                try
                {
                    var links = JArray.Parse(req.downloadHandler.text);
                    var uri = (string)links.FirstOrDefault()?["URI"];
                    if (string.IsNullOrEmpty(uri)) onError("Nexus Mods didn't return a download link.");
                    else onUrl(uri);
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning($"Bad download link response: {e.Message}");
                    onError("Nexus Mods sent an unexpected reply.");
                }
            }
        }

        // ---------------------------------------------------------------- plumbing

        public static void SetHeaders(UnityWebRequest req)
        {
            req.SetRequestHeader("Application-Name", ApplicationName);
            req.SetRequestHeader("Application-Version", Plugin.Version);
            req.SetRequestHeader("User-Agent", $"{ApplicationName}/{Plugin.Version}");
        }

        private static IEnumerator GraphQl(JObject body, Action<JToken> onData, Action<string> onError)
        {
            using (var req = new UnityWebRequest(GraphQlUrl, "POST"))
            {
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body.ToString(Newtonsoft.Json.Formatting.None)));
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                SetHeaders(req);
                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success && req.responseCode != 400)
                {
                    Plugin.Log.LogWarning($"Nexus Mods request failed: {req.responseCode} {req.error}");
                    onError(req.responseCode == 429
                        ? "Nexus Mods is limiting requests right now. Try again in a minute."
                        : $"Couldn't reach Nexus Mods: {req.error}");
                    yield break;
                }

                JObject json;
                try { json = JObject.Parse(req.downloadHandler.text); }
                catch (Exception)
                {
                    onError("Nexus Mods sent an unexpected reply.");
                    yield break;
                }

                var errors = json["errors"] as JArray;
                if (errors != null && errors.Count > 0)
                {
                    var message = (string)errors[0]["message"] ?? "unknown error";
                    Plugin.Log.LogWarning($"Nexus Mods GraphQL error: {message}");
                    onError($"Nexus Mods: {message}");
                    yield break;
                }
                onData(json["data"]);
            }
        }
    }
}
