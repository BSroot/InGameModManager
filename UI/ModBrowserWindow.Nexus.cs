using System;
using System.Collections.Generic;
using System.Linq;
using InGameModBrowser.Nexus;
using InGameModBrowser.Shared;
using UnityEngine;

namespace InGameModBrowser.UI
{
    /// <summary>
    /// Nexus Mods tab: search Valheim mods on Nexus Mods (public API, no login), see their files, and either install
    /// directly (logged in with Nexus Premium) or open the file on the website to download it there.
    /// </summary>
    public partial class ModBrowserWindow
    {
        private static readonly string[] NexusSortLabels = { "Downloads", "Endorsements", "Updated", "Name" };
        private const float NexusSearchDelay = 0.6f;

        private NexusClient Nexus => Plugin.Instance.Nexus;
        private NexusAuth NexusLogin => Plugin.Instance.NexusLogin;

        private string _nxSearch = "";
        private NexusSort _nxSort = NexusSort.Downloads;
        private int _nxPage;
        private float _nxEditedAt;
        private string _nxRequested, _nxShown;
        private NexusPage _nxResult;
        private string _nxError;
        private bool _nxLoading;
        private Vector2 _nxScroll;
        private readonly HashSet<int> _nxExpanded = new HashSet<int>();

        private void DrawNexus()
        {
            DrawNexusAccount();
            GUILayout.Space(4);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Search", GUILayout.Width(55));
            var typed = GUILayout.TextField(_nxSearch, GUILayout.MinWidth(200), GUILayout.ExpandWidth(true));
            if (typed != _nxSearch) { _nxSearch = typed; _nxPage = 0; _nxEditedAt = Time.realtimeSinceStartup; }
            GUILayout.Space(10);
            var sort = (NexusSort)GUILayout.Toolbar((int)_nxSort, NexusSortLabels, GUILayout.Width(420));
            if (sort != _nxSort) { _nxSort = sort; _nxPage = 0; }
            GUILayout.EndHorizontal();

            RequestNexusPageIfNeeded();

            if (_nxError != null)
            {
                GUILayout.Label(_nxError, _error);
                if (GUILayout.Button("Retry", GUILayout.Width(120))) { _nxRequested = null; _nxError = null; }
            }

            if (_nxResult == null)
            {
                GUILayout.Label(_nxLoading ? "Searching Nexus Mods…" : "", _meta);
                return;
            }

            var pages = Mathf.Max(1, (_nxResult.TotalCount + PageSize - 1) / PageSize);
            GUILayout.Label($"{_nxResult.TotalCount:N0} mods on Nexus Mods" + (_nxLoading ? "  ·  searching…" : ""), _meta);

            _nxScroll = GUILayout.BeginScrollView(_nxScroll);
            if (_nxResult.Mods.Count == 0)
                GUILayout.Label("No mods match that search.", _meta);
            foreach (var mod in _nxResult.Mods)
                DrawNexusRow(mod);
            GUILayout.EndScrollView();

            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            GUI.enabled = _nxPage > 0 && !_nxLoading;
            if (GUILayout.Button("◀ Prev", GUILayout.Width(90))) _nxPage--;
            GUI.enabled = true;
            GUILayout.Label($"Page {_nxPage + 1} / {pages}", GUILayout.Width(110));
            GUI.enabled = _nxPage < pages - 1 && !_nxLoading;
            if (GUILayout.Button("Next ▶", GUILayout.Width(90))) _nxPage++;
            GUI.enabled = true;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        private void RequestNexusPageIfNeeded()
        {
            var adult = Plugin.Instance.ShowNsfw.Value;
            var key = $"{_nxSearch.Trim()}|{_nxSort}|{_nxPage}|{adult}";
            if (_nxLoading || key == _nxRequested || _nxError != null) return;
            if (Time.realtimeSinceStartup - _nxEditedAt < NexusSearchDelay) return; // wait until typing pauses

            _nxRequested = key;
            _nxLoading = true;
            Nexus.Search(_nxSearch, _nxSort, _nxPage * PageSize, PageSize, adult, (page, error) =>
            {
                _nxLoading = false;
                if (error != null) { _nxError = error; return; }
                _nxResult = page;
                if (_nxShown != key) _nxScroll = Vector2.zero;
                _nxShown = key;
            });
        }

        private void DrawNexusAccount()
        {
            GUILayout.BeginHorizontal(_row);
            GUILayout.BeginVertical();
            if (!NexusAuth.Available)
            {
                GUILayout.Label("Browse Nexus Mods here. To install a mod, use “Download on Nexus”, then Installed → Import local mod… " +
                                "(logging in with Nexus Mods isn't available in this version yet).", _meta);
                GUILayout.EndVertical();
                GUILayout.EndHorizontal();
                return;
            }

            switch (NexusLogin.State)
            {
                case NexusLoginState.WaitingForBrowser:
                    GUILayout.Label("Finish logging in in your browser, then come back here.", _banner);
                    break;
                case NexusLoginState.Finishing:
                    GUILayout.Label("Logging in…", _banner);
                    break;
                case NexusLoginState.LoggedIn:
                    GUILayout.Label($"Logged in to Nexus Mods as {NexusLogin.UserName}" + (NexusLogin.IsPremium ? "  ·  Premium" : ""), _tag);
                    GUILayout.Label(NexusLogin.IsPremium
                        ? "Mods can be installed straight from this tab."
                        : "Nexus Mods only allows direct downloads for Premium members. Use “Download on Nexus”, then Installed → Import local mod….", _meta);
                    break;
                default:
                    GUILayout.Label("Log in with Nexus Mods to install mods directly (Nexus Premium). Without Premium, use “Download on Nexus”, " +
                                    "then Installed → Import local mod….", _meta);
                    break;
            }
            if (NexusLogin.Error != null) GUILayout.Label(NexusLogin.Error, _error);
            GUILayout.EndVertical();
            GUILayout.FlexibleSpace();

            switch (NexusLogin.State)
            {
                case NexusLoginState.WaitingForBrowser:
                    if (GUILayout.Button("Cancel", GUILayout.Width(150), GUILayout.Height(30))) NexusLogin.CancelLogin();
                    break;
                case NexusLoginState.Finishing:
                    GUI.enabled = false;
                    GUILayout.Button("Logging in…", GUILayout.Width(150), GUILayout.Height(30));
                    GUI.enabled = true;
                    break;
                case NexusLoginState.LoggedIn:
                    if (GUILayout.Button("Log out", GUILayout.Width(150), GUILayout.Height(30))) NexusLogin.Logout();
                    break;
                default:
                    if (GUILayout.Button("Log in with Nexus Mods", GUILayout.Width(190), GUILayout.Height(30))) NexusLogin.Login();
                    break;
            }
            GUILayout.EndHorizontal();
        }

        private void DrawNexusRow(NexusMod mod)
        {
            GUILayout.BeginHorizontal(_row);
            DrawIcon(Plugin.Instance.Icons.Get($"nexus-{mod.ModId}", mod.ThumbnailUrl ?? mod.PictureUrl, null));

            GUILayout.BeginVertical();
            GUILayout.Label($"{mod.Name}  <color=#9aa4ad>v{mod.Version}</color>", _title);
            GUILayout.Label($"by {mod.AuthorName}  ·  {FormatCount(mod.Downloads)} downloads  ·  ♥ {FormatCount(mod.Endorsements)}  ·  updated {mod.UpdatedAt:yyyy-MM-dd}", _meta);
            var expanded = _nxExpanded.Contains(mod.ModId);
            GUILayout.Label(expanded ? mod.Summary : Truncate(mod.Summary, 220), _desc);
            if (expanded) DrawNexusFiles(mod);
            GUILayout.EndVertical();

            GUILayout.FlexibleSpace();

            GUILayout.BeginVertical(GUILayout.Width(150));
            var installed = Installer.FindNexusInstall(mod.ModId);
            if (Installer.IsWorkingOnNexus(mod.ModId) || (installed != null && Installer.IsWorking(installed.FullName)))
            {
                GUI.enabled = false;
                GUILayout.Button("Installing…", GUILayout.Height(34));
                GUI.enabled = true;
            }
            else if (installed != null)
            {
                if (GUILayout.Button($"Installed v{installed.Version} ▸ Manage", GUILayout.Height(34)))
                {
                    _tab = Tab.Installed;
                    Installer.Refresh();
                }
            }
            if (GUILayout.Button(expanded ? "Less ▴" : "Files ▾", GUILayout.Height(28)))
            {
                if (expanded) _nxExpanded.Remove(mod.ModId);
                else _nxExpanded.Add(mod.ModId);
            }
            if (GUILayout.Button("Nexus page", GUILayout.Height(24)))
                Application.OpenURL(mod.PageUrl);
            GUILayout.EndVertical();

            GUILayout.EndHorizontal();
        }

        private void DrawNexusFiles(NexusMod mod)
        {
            GUILayout.Space(6);
            var files = Nexus.GetFiles(mod.ModId);
            var error = Nexus.FilesError(mod.ModId);
            if (error != null)
            {
                GUILayout.Label(error, _error);
                if (GUILayout.Button("Retry", GUILayout.Width(100))) Nexus.RetryFiles(mod.ModId);
                return;
            }
            if (files == null)
            {
                GUILayout.Label("Loading files…", _meta);
                return;
            }

            var current = files.Where(f => f.IsCurrent).ToList();
            if (current.Count == 0)
            {
                GUILayout.Label("This mod has no current files to download.", _meta);
                return;
            }

            var canInstall = NexusLogin.LoggedIn && NexusLogin.IsPremium;
            var busy = Installer.IsWorkingOnNexus(mod.ModId);
            foreach (var f in current)
            {
                GUILayout.BeginHorizontal();
                GUILayout.BeginVertical();
                GUILayout.Label($"<b>{f.Name}</b>  v{f.Version}  ·  {CategoryLabel(f.Category)}  ·  {FormatSize(f.Bytes)}  ·  {f.Uploaded:yyyy-MM-dd}" +
                                (f.IsKnownNotZip ? $"  ·  <color=#e07a7a>{f.Extension} archive (install by hand)</color>" : ""), _tag);
                if (!string.IsNullOrEmpty(f.Description))
                    GUILayout.Label(Truncate(f.Description, 200), _meta);
                GUILayout.EndVertical();
                GUILayout.FlexibleSpace();
                if (canInstall && !f.IsKnownNotZip)
                {
                    GUI.enabled = !busy;
                    if (GUILayout.Button("Install", GUILayout.Width(150), GUILayout.Height(26)))
                        Installer.InstallFromNexus(mod, f, NexusLogin, Nexus);
                    GUI.enabled = true;
                }
                else if (GUILayout.Button("Download on Nexus", GUILayout.Width(150), GUILayout.Height(26)))
                {
                    Application.OpenURL(NexusClient.FilePageUrl(mod.ModId, f.FileId));
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(4);
            }

            if (!canInstall)
                GUILayout.Label("After downloading, install the .zip with Installed → Import local mod…", _meta);
            GUILayout.Label("Mods are third-party code that runs with full access to your PC. Only install mods you trust.", _meta);
        }

        private static string CategoryLabel(string category)
        {
            switch (category)
            {
                case "MAIN": return "main file";
                case "OPTIONAL": return "optional";
                case "UPDATE": return "update";
                case "MISCELLANEOUS": return "misc";
                default: return (category ?? "").ToLowerInvariant();
            }
        }

        // ---------------------------------------------------------------- Installed tab: mods from Nexus Mods

        /// <summary>The version on Nexus Mods when it's newer than the installed one; null otherwise or while checking.</summary>
        private string NexusUpdate(InstalledPackage p)
        {
            var id = Install.ModInstaller.NexusModId(p);
            if (id == null) return null;
            var latest = Nexus.LatestVersion(id.Value);
            if (string.IsNullOrEmpty(latest)) return null;
            return PackageFiles.CompareVersions(PackageFiles.NormalizeVersion(latest), p.Version ?? "0") > 0 ? latest : null;
        }

        /// <summary>Update button for a mod installed from Nexus Mods: installs directly with Premium, else opens its files page.</summary>
        private void DrawNexusUpdateButton(InstalledPackage p, string latest)
        {
            var id = Install.ModInstaller.NexusModId(p).Value;
            if (!(NexusLogin.LoggedIn && NexusLogin.IsPremium))
            {
                if (GUILayout.Button($"Get v{latest} on Nexus", GUILayout.Height(30)))
                    Application.OpenURL(NexusClient.FilesPageUrl(id));
                return;
            }

            var files = Nexus.GetFiles(id);
            var main = Nexus.LatestMainFile(id);
            if (files == null)
            {
                GUI.enabled = false;
                GUILayout.Button("Checking files…", GUILayout.Height(30));
                GUI.enabled = true;
            }
            else if (main == null || main.IsKnownNotZip)
            {
                if (GUILayout.Button($"Get v{latest} on Nexus", GUILayout.Height(30)))
                    Application.OpenURL(NexusClient.FilesPageUrl(id));
            }
            else if (GUILayout.Button($"Update to v{latest}", GUILayout.Height(30)))
            {
                var stub = new NexusMod
                {
                    ModId = id,
                    Name = p.Name,
                    Version = latest,
                    Summary = p.Description,
                    Uploader = new NexusUser { Name = p.Owner },
                };
                Installer.InstallFromNexus(stub, main, NexusLogin, Nexus);
            }
        }
    }
}
