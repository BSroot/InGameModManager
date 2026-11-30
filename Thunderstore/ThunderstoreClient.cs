using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Networking;

namespace InGameModBrowser.Thunderstore
{
    public enum LoadState { NotLoaded, Downloading, Parsing, Ready, Failed }

    /// <summary>Downloads, caches and parses the Valheim package list from Thunderstore.</summary>
    public class ThunderstoreClient
    {
        public const string PackageListUrl = "https://thunderstore.io/c/valheim/api/v1/package/";
        public const string UserAgent = "InGameModManager/" + Plugin.Version;

        private readonly MonoBehaviour _host;
        private readonly string _cacheFile;
        private Dictionary<string, PackageInfo> _byFullName = new Dictionary<string, PackageInfo>(StringComparer.OrdinalIgnoreCase);

        public LoadState State { get; private set; } = LoadState.NotLoaded;
        public string Error { get; private set; }
        public ulong DownloadedBytes { get; private set; }
        public DateTime ListTimestampUtc { get; private set; }
        public IReadOnlyList<PackageInfo> Packages { get; private set; } = Array.Empty<PackageInfo>();

        /// <summary>Incremented each time a new list is loaded, so views know to rebuild.</summary>
        public int Revision { get; private set; }

        public ThunderstoreClient(MonoBehaviour host, string cacheDir)
        {
            _host = host;
            _cacheFile = Path.Combine(cacheDir, "packages.json");
        }

        public bool IsBusy => State == LoadState.Downloading || State == LoadState.Parsing;

        public PackageInfo Find(string fullName) =>
            _byFullName.TryGetValue(fullName, out var p) ? p : null;

        public void EnsureLoaded(bool forceRefresh = false)
        {
            if (IsBusy) return;
            if (State == LoadState.Ready && !forceRefresh) return;
            _host.StartCoroutine(LoadRoutine(forceRefresh));
        }

        private IEnumerator LoadRoutine(bool forceRefresh)
        {
            Error = null;
            var cacheAge = File.Exists(_cacheFile)
                ? DateTime.UtcNow - File.GetLastWriteTimeUtc(_cacheFile)
                : TimeSpan.MaxValue;
            var cacheFresh = cacheAge.TotalHours < Plugin.Instance.CacheHours.Value;

            if (forceRefresh || !cacheFresh)
            {
                State = LoadState.Downloading;
                DownloadedBytes = 0;
                var tmp = _cacheFile + ".download";

                using (var req = UnityWebRequest.Get(PackageListUrl))
                {
                    req.downloadHandler = new DownloadHandlerFile(tmp) { removeFileOnAbort = true };
                    req.SetRequestHeader("User-Agent", UserAgent);
                    var op = req.SendWebRequest();
                    while (!op.isDone)
                    {
                        DownloadedBytes = req.downloadedBytes;
                        yield return null;
                    }

                    if (req.result != UnityWebRequest.Result.Success)
                    {
                        Plugin.Log.LogWarning($"Package list download failed: {req.error}");
                        TryDelete(tmp);
                        if (!File.Exists(_cacheFile))
                        {
                            Fail($"Could not download the package list: {req.error}");
                            yield break;
                        }
                        Plugin.Log.LogWarning("Using the older cached package list instead.");
                    }
                    else
                    {
                        DownloadedBytes = req.downloadedBytes;
                        TryDelete(_cacheFile);
                        File.Move(tmp, _cacheFile);
                    }
                }
            }

            State = LoadState.Parsing;
            List<PackageInfo> result = null;
            Exception error = null;
            var done = 0;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { result = Parse(_cacheFile); }
                catch (Exception e) { error = e; }
                finally { Interlocked.Exchange(ref done, 1); }
            });
            while (Volatile.Read(ref done) == 0)
                yield return null;

            if (error != null)
            {
                Plugin.Log.LogError($"Failed to parse package list: {error}");
                TryDelete(_cacheFile); // likely corrupt; force a fresh download next time
                Fail("The package list could not be read. Press Refresh to try again.");
                yield break;
            }

            var index = new Dictionary<string, PackageInfo>(result.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var p in result) index[p.FullName] = p;

            _byFullName = index;
            Packages = result;
            ListTimestampUtc = File.GetLastWriteTimeUtc(_cacheFile);
            Revision++;
            State = LoadState.Ready;
            Plugin.Log.LogInfo($"Loaded {result.Count} Thunderstore packages.");
        }

        /// <summary>Streams the (large) JSON array one package at a time, keeping only the latest version of each.</summary>
        private static List<PackageInfo> Parse(string path)
        {
            var list = new List<PackageInfo>(16384);
            var serializer = new JsonSerializer();
            using (var sr = new StreamReader(path))
            using (var reader = new JsonTextReader(sr))
            {
                if (!reader.Read() || reader.TokenType != JsonToken.StartArray)
                    throw new InvalidDataException("Expected a JSON array of packages.");

                while (reader.Read() && reader.TokenType == JsonToken.StartObject)
                {
                    var info = PackageInfo.From(serializer.Deserialize<RawPackage>(reader));
                    if (info != null) list.Add(info);
                }
            }
            return list;
        }

        // ---------------------------------------------------------------- READMEs

        private readonly Dictionary<string, string> _readmes = new Dictionary<string, string>();
        private readonly HashSet<string> _readmeLoading = new HashSet<string>();

        /// <summary>README as IMGUI rich text, or null while it downloads.</summary>
        public string GetReadme(PackageInfo p)
        {
            var key = $"{p.FullName}-{p.Version}";
            if (_readmes.TryGetValue(key, out var text)) return text;
            if (_readmeLoading.Add(key)) _host.StartCoroutine(LoadReadme(p, key));
            return null;
        }

        private IEnumerator LoadReadme(PackageInfo p, string key)
        {
            var url = $"https://thunderstore.io/api/experimental/package/{p.Owner}/{p.Name}/{p.Version}/readme/";
            string result = null;
            using (var req = UnityWebRequest.Get(url))
            {
                req.SetRequestHeader("User-Agent", UserAgent);
                yield return req.SendWebRequest();
                if (req.result == UnityWebRequest.Result.Success)
                {
                    try
                    {
                        var markdown = (string)Newtonsoft.Json.Linq.JObject.Parse(req.downloadHandler.text)["markdown"];
                        result = UI.MarkdownText.ToRichText(markdown, out var truncated);
                        if (truncated) result += "\n\n<i>README shortened. Use Web page for the rest.</i>";
                        if (result.Length == 0) result = "<i>This mod has no README.</i>";
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogWarning($"Bad README response for {p.FullName}: {e.Message}");
                    }
                }
                else
                {
                    Plugin.Log.LogWarning($"README download failed for {p.FullName}: {req.error}");
                }
            }
            _readmes[key] = result ?? "<i>The README couldn't be loaded. Use Web page to read it on Thunderstore.</i>";
            _readmeLoading.Remove(key);
        }

        private void Fail(string message)
        {
            Error = message;
            State = LoadState.Failed;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
        }
    }
}
