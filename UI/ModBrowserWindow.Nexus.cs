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
            var hide = Plugin.Instance.HideNexusSettings;
            var busy = NexusLogin.State == NexusLoginState.WaitingForBrowser || NexusLogin.State == NexusLoginState.Finishing;
            if (!hide.Value || busy)
            {
                DrawNexusTestingKey();
                DrawNexusAccount();
                DrawNxmSetting();
                GUILayout.Space(4);
            }
            else
            {
                // Hidden, but problems still show.
                if (NexusLogin.Error != null) GUILayout.Label(NexusLogin.Error, _error);
                if (NxmHandler.Supported && Plugin.Instance.NxmLinks.Error != null) GUILayout.Label(Plugin.Instance.NxmLinks.Error, _error);
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label("Search", GUILayout.Width(55));
            var typed = MenuTextField("nxSearch", _nxSearch, GUILayout.MinWidth(200), GUILayout.ExpandWidth(true));
            if (typed != _nxSearch) { _nxSearch = typed; _nxPage = 0; _nxEditedAt = Time.realtimeSinceStartup; }
            GUILayout.Space(10);
            var sort = (NexusSort)GUILayout.Toolbar((int)_nxSort, NexusSortLabels, GUILayout.Width(420));
            if (sort != _nxSort) { _nxSort = sort; _nxPage = 0; }
            GUILayout.Space(10);
            if (GUILayout.Button(hide.Value ? "Settings ▼" : "Hide settings ▲", GUILayout.Width(130)))
                hide.Value = !hide.Value; // saved in the mod's config, so it stays that way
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
                if (NexusLogin.Error != null) GUILayout.Label(NexusLogin.Error, _error);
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
                    GUILayout.Label($"Logged in to Nexus Mods as {NexusLogin.UserName}" + (NexusLogin.IsPremium ? "  ·  Premium" : "") +
                                    (NexusAuth.UsesDevApiKey ? "  ·  personal API key (testing)" : ""), _tag);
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
                    if (GUILayout.Button(NexusAuth.UsesDevApiKey ? "Remove key" : "Log out", GUILayout.Width(150), GUILayout.Height(30)))
                        NexusLogin.Logout();
                    break;
                default:
                    if (GUILayout.Button("Log in with Nexus Mods", GUILayout.Width(190), GUILayout.Height(30))) NexusLogin.Login();
                    break;
            }
            GUILayout.EndHorizontal();
        }

#if NEXUS_TESTING
        private string _nxDevKey = "";
        private string _nxDevKeyNote;
#endif

        /// <summary>A Nexus install paused because the same or a newer version is already installed: confirm first.</summary>
        private void DrawReinstallPrompt(Install.ModInstaller.NexusReinstallPrompt prompt)
        {
            GUILayout.BeginVertical(_row);
            GUILayout.Label(prompt.SameVersion
                ? $"{prompt.ModName} v{prompt.InstalledVersion} is already installed. Reinstall it?"
                : $"{prompt.ModName} v{prompt.InstalledVersion} is installed. Replace it with the older v{prompt.NewVersion}?", _tag);
            if (!prompt.InstalledEnabled)
                GUILayout.Label("The installed copy is disabled.", _meta);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(prompt.SameVersion ? "Reinstall" : $"Install v{prompt.NewVersion}", GUILayout.Width(160), GUILayout.Height(28)))
                Installer.AnswerReinstallPrompt(true);
            if (GUILayout.Button($"Keep v{prompt.InstalledVersion}", GUILayout.Width(160), GUILayout.Height(28)))
                Installer.AnswerReinstallPrompt(false);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        /// <summary>A Nexus install paused because the mod needs others that aren't installed: ask what to do.</summary>
        private void DrawDependencyPrompt(Install.ModInstaller.NexusDependencyPrompt prompt)
        {
            GUILayout.BeginVertical(_row);
            GUILayout.Label($"{prompt.ModName} needs these mods, which aren't installed:", _tag);
            foreach (var (dep, found) in prompt.Missing)
                GUILayout.Label("  • " + dep + (found ? "  <color=#9aa4ad>(from Thunderstore)</color>" : "  <color=#e07a7a>(not on Thunderstore)</color>"), _meta);
            if (!prompt.AnyFound)
                GUILayout.Label("None of them are on Thunderstore, so you'll need to install them yourself or the mod may not load.", _meta);
            else if (prompt.Missing.Any(m => !m.Found))
                GUILayout.Label("The ones not on Thunderstore need installing yourself.", _meta);

            GUILayout.BeginHorizontal();
            if (prompt.AnyFound && GUILayout.Button("Install with dependencies", GUILayout.Width(200), GUILayout.Height(28)))
                Installer.AnswerDependencyPrompt(true);
            if (GUILayout.Button(prompt.AnyFound ? "Install without" : "Install anyway", GUILayout.Width(140), GUILayout.Height(28)))
                Installer.AnswerDependencyPrompt(false);
            if (GUILayout.Button("Cancel", GUILayout.Width(100), GUILayout.Height(28)))
                Installer.CancelDependencyPrompt();
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        /// <summary>Testing builds only: paste a personal Nexus Mods API key instead of logging in.</summary>
        private void DrawNexusTestingKey()
        {
#if NEXUS_TESTING
            if (NexusAuth.UsesDevApiKey) return;
            GUILayout.BeginHorizontal(_row);
            GUILayout.Label("Testing build · personal API key:", GUILayout.Width(210));
            _nxDevKey = MenuPasswordField("nxDevKey", _nxDevKey, GUILayout.MinWidth(200), GUILayout.ExpandWidth(true));
            // The game's text boxes have no right-click menu, and Steam Deck has no Ctrl+V without a keyboard.
            if (GUILayout.Button("Paste", GUILayout.Width(70)))
            {
                var clip = (GUIUtility.systemCopyBuffer ?? "").Trim();
                _nxDevKeyNote = clip.Length > 0 ? null : "The clipboard is empty. Copy your API key first, then press Paste.";
                if (clip.Length > 0) _nxDevKey = clip;
            }
            GUI.enabled = _nxDevKey.Trim().Length > 0;
            if (GUILayout.Button("Use key", GUILayout.Width(100)))
            {
                NexusLogin.SetDevApiKey(_nxDevKey);
                _nxDevKey = "";
                _nxDevKeyNote = null;
            }
            GUI.enabled = true;
            GUILayout.EndHorizontal();
            if (_nxDevKeyNote != null) GUILayout.Label(_nxDevKeyNote, _error);
#endif
        }

        /// <summary>Opt-in: make the website's "Mod Manager Download" button install into this game.</summary>
        private void DrawNxmSetting()
        {
            if (!NxmHandler.Supported) return;
            var nxm = Plugin.Instance.NxmLinks;

            GUILayout.BeginHorizontal(_row);
            GUILayout.BeginVertical();
            var on = nxm.IsRegistered;
            var wanted = GUILayout.Toggle(on, " Install from the “Mod Manager Download” button on nexusmods.com");
            if (wanted != on)
            {
                if (wanted) nxm.Register();
                else nxm.Unregister();
                on = nxm.IsRegistered;
            }

            string note;
            if (on)
            {
                var previous = nxm.PreviousHandler;
                note = "Clicking the button sends the mod here; it's installed while Valheim is running (or the next time it starts). " +
                       (previous != null
                           ? "Turning this off gives the links back to the app that had them before."
                           : "Turning this off removes the link handler again.");
                if (!NexusAuth.Available || !NexusLogin.LoggedIn)
                    note += NexusAuth.Available ? " You also need to log in above." : " It also needs a Nexus Mods login, which isn't available in this version yet.";
            }
            else
            {
                var current = nxm.CurrentHandler;
                note = current != null
                    ? "Nexus Mods links currently open another app (" + Truncate(current, 90) + "). Turning this on sends them here instead; turning it off again gives them back."
                    : "Turning this on lets nexusmods.com send mods straight to this game.";
            }
            GUILayout.Label(note, _meta);
            if (nxm.Error != null) GUILayout.Label(nxm.Error, _error);
            GUILayout.EndVertical();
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
            var installed = Installer.FindInstalledCopy(mod);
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
                if (Install.ModInstaller.NexusModId(installed) == null)
                    GUILayout.Label(Client.Find(installed.FullName) != null ? "installed from Thunderstore" : "installed separately", _meta);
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
