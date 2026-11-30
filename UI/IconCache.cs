using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using InGameModBrowser.Thunderstore;
using UnityEngine;
using UnityEngine.Networking;

namespace InGameModBrowser.UI
{
    /// <summary>
    /// Loads mod icons on demand: from a local icon.png when the mod is installed, otherwise from a disk
    /// cache, otherwise from Thunderstore's CDN. Keeps a bounded number of textures in memory (LRU) and
    /// only fetches icons that are still on screen.
    /// </summary>
    public class IconCache
    {
        private const int MaxConcurrent = 6;
        private const int MaxTextures = 150;           // 256×256 RGBA ≈ 256 KB each → ~38 MB worst case
        private const float StaleRequestSeconds = 1.5f; // queued but scrolled off screen: skip it

        private class Request
        {
            public string Key, Url, LocalFile, CacheFile;
            public float LastWanted;
        }

        private readonly MonoBehaviour _host;
        private readonly string _cacheDir;
        private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, Texture2D>>> _textures =
            new Dictionary<string, LinkedListNode<KeyValuePair<string, Texture2D>>>();
        private readonly LinkedList<KeyValuePair<string, Texture2D>> _lru = new LinkedList<KeyValuePair<string, Texture2D>>();
        private readonly Dictionary<string, Request> _queued = new Dictionary<string, Request>();
        private readonly HashSet<string> _loading = new HashSet<string>();
        private readonly HashSet<string> _failed = new HashSet<string>();

        public IconCache(MonoBehaviour host, string cacheDir)
        {
            _host = host;
            _cacheDir = Path.Combine(cacheDir, "icons");
            Directory.CreateDirectory(_cacheDir);
        }

        /// <summary>Icon for a catalog package (null while loading).</summary>
        public Texture2D Get(PackageInfo p, string localIcon = null) =>
            Get($"{p.FullName}-{p.Version}", p.IconUrl, localIcon);

        /// <summary>Returns the texture if loaded; otherwise queues a load and returns null.</summary>
        public Texture2D Get(string key, string url, string localFile)
        {
            if (_textures.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Value;
            }
            if (_failed.Contains(key) || _loading.Contains(key)) return null;

            if (_queued.TryGetValue(key, out var queued))
            {
                queued.LastWanted = Time.realtimeSinceStartup;
                return null;
            }

            var hasLocal = localFile != null && File.Exists(localFile);
            if (!hasLocal && string.IsNullOrEmpty(url))
            {
                _failed.Add(key);
                return null;
            }

            _queued[key] = new Request
            {
                Key = key,
                Url = url,
                LocalFile = hasLocal ? localFile : null,
                CacheFile = Path.Combine(_cacheDir, SafeFileName(key) + ".png"),
                LastWanted = Time.realtimeSinceStartup,
            };
            return null;
        }

        /// <summary>Starts queued loads; call once per frame.</summary>
        public void Pump()
        {
            if (_queued.Count == 0 || _loading.Count >= MaxConcurrent) return;

            var now = Time.realtimeSinceStartup;
            var stale = new List<string>();
            foreach (var r in _queued.Values)
            {
                if (_loading.Count >= MaxConcurrent) break;
                if (now - r.LastWanted > StaleRequestSeconds) { stale.Add(r.Key); continue; }

                _loading.Add(r.Key);
                stale.Add(r.Key); // dequeue
                _host.StartCoroutine(Load(r));
            }
            foreach (var k in stale) _queued.Remove(k);
        }

        private IEnumerator Load(Request r)
        {
            byte[] bytes = null;
            var source = r.LocalFile ?? (File.Exists(r.CacheFile) ? r.CacheFile : null);

            if (source != null)
            {
                try { bytes = File.ReadAllBytes(source); }
                catch (IOException) { }
            }

            if (bytes == null && !string.IsNullOrEmpty(r.Url))
            {
                using (var req = UnityWebRequest.Get(r.Url))
                {
                    req.SetRequestHeader("User-Agent", ThunderstoreClient.UserAgent);
                    yield return req.SendWebRequest();
                    if (req.result == UnityWebRequest.Result.Success)
                    {
                        bytes = req.downloadHandler.data;
                        try { File.WriteAllBytes(r.CacheFile, bytes); }
                        catch (IOException) { }
                    }
                }
            }

            _loading.Remove(r.Key);

            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
            };
            if (bytes == null || !tex.LoadImage(bytes, markNonReadable: true))
            {
                UnityEngine.Object.Destroy(tex);
                _failed.Add(r.Key);
                yield break;
            }

            _textures[r.Key] = _lru.AddFirst(new KeyValuePair<string, Texture2D>(r.Key, tex));
            while (_lru.Count > MaxTextures)
            {
                var last = _lru.Last;
                _lru.RemoveLast();
                _textures.Remove(last.Value.Key);
                UnityEngine.Object.Destroy(last.Value.Value);
            }
        }

        private static string SafeFileName(string key) => Regex.Replace(key, @"[^A-Za-z0-9_.\-]", "_");
    }
}
