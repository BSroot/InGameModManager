using System;
using System.Collections.Generic;
using System.Linq;
using InGameModBrowser.Install;
using InGameModBrowser.Shared;
using InGameModBrowser.Thunderstore;
using UnityEngine;

namespace InGameModBrowser.UI
{
    /// <summary>
    /// The mod browser panel. Drawn with IMGUI so it works regardless of Valheim's UI prefabs;
    /// can be swapped for a styled uGUI panel later without touching the client or installer.
    /// </summary>
    public partial class ModBrowserWindow : MonoBehaviour
    {
        private enum Tab { Browse, Nexus, Installed, Config, Debug }
        private enum SortMode { Downloads, Rating, Updated, Name }

        private static readonly string[] SortLabels = { "Downloads", "Rating", "Updated", "Name" };

        /// <summary>Packages that aren't mods you install into a profile (the loader itself, mod managers).</summary>
        private static readonly HashSet<string> Hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "denikson-BepInExPack_Valheim",
            "ebkr-r2modman",
        };

        private const int WindowId = 0x4D4F4442;
        private const int PageSize = 20;
        private const float DesignHeight = 1080f;

        private bool _open;
        private Rect _rect;
        private Tab _tab = Tab.Browse;

        // Browse tab
        private Vector2 _browseScroll;
        private string _search = "";
        private SortMode _sort = SortMode.Downloads;
        private int _page;
        private List<PackageInfo> _view = new List<PackageInfo>();
        private string _viewSearch;
        private SortMode _viewSort;
        private int _viewRevision = -1;
        private bool _viewNsfw;
        private InstallPlan _pendingConfirm;

        // Installed tab
        private Vector2 _installedScroll;
        private string _confirmUninstall;

        private bool _stylesReady;
        private GUIStyle _window, _row, _title, _meta, _desc, _readme, _banner, _error, _tag;
        private GUIStyle _listItem, _listItemSelected, _listTitle, _sectionHeader, _entryName, _choiceLabel;
        private GUIStyle _countLabel, _debugTitle, _debugText;
        private Texture2D _dimTex, _windowTex, _rowTex, _bannerTex, _iconPlaceholderTex, _listItemTex, _listItemSelectedTex;

        private ThunderstoreClient Client => Plugin.Instance.Client;
        private ModInstaller Installer => Plugin.Instance.Installer;

        public bool IsOpen => _open;

        private bool _openedInGame;

        /// <summary>True while the window is open over gameplay; the game's input is suspended then.</summary>
        public bool BlocksGameInput => _open && _openedInGame;

        /// <summary>Opened as just the config editor (pause menu "Mod Config"): no tabs, no store.</summary>
        private bool _configOnly;

        /// <summary>Opens only the config editor, without the store, Installed or Debug tabs.</summary>
        public void OpenConfigOnly()
        {
            if (_open) Close();
            _configOnly = true;
            _open = true;
            _openedInGame = MainMenuIntegration.Current == null;
            _pendingConfirm = null;
            _confirmUninstall = null;
            if (_tab != Tab.Debug) _tab = Tab.Config; // reopen on Debug if that's where they left it
            RefreshConfigPlugins();
            if (!_openedInGame) MainMenuIntegration.SetMenuVisible(false);
        }

        public void Open()
        {
            if (_open) return;
            _configOnly = false;
            _open = true;
            _openedInGame = MainMenuIntegration.Current == null;
            _pendingConfirm = null;
            _confirmUninstall = null;
            Installer.Refresh();
            Client.EnsureLoaded();
            if (_openedInGame)
            {
                _tab = Tab.Config;
                RefreshConfigPlugins();
            }
            else
            {
                MainMenuIntegration.SetMenuVisible(false);
                if (_tab == Tab.Config) RefreshConfigPlugins();
            }
        }

        public void Close()
        {
            if (!_open) return;
            _open = false;
            _pendingConfirm = null;
            _confirmUninstall = null;
            MainMenuIntegration.SetMenuVisible(true);
        }

        private void Update()
        {
            // Moved between the main menu and a world while open (logout, world start): close cleanly.
            if (_open && _openedInGame != (MainMenuIntegration.Current == null))
                Close();

            if (_open)
                Plugin.Instance.Icons.Pump();
        }

        private const float IconSize = 72f;

        private void DrawIcon(Texture2D tex)
        {
            var r = GUILayoutUtility.GetRect(IconSize, IconSize, GUILayout.Width(IconSize), GUILayout.Height(IconSize));
            GUI.DrawTexture(r, tex != null ? tex : _iconPlaceholderTex, ScaleMode.ScaleToFit);
            GUILayout.Space(12);
        }

        /// <summary>icon.png inside an installed mod's folder (icon.png.old when disabled).</summary>
        private static string LocalIcon(string fullName)
        {
            var dir = System.IO.Path.Combine(BepInEx.Paths.PluginPath, fullName);
            var icon = System.IO.Path.Combine(dir, "icon.png");
            if (System.IO.File.Exists(icon)) return icon;
            var disabled = icon + PackageFiles.DisabledSuffix;
            return System.IO.File.Exists(disabled) ? disabled : null;
        }

        private void OnGUI()
        {
            if (!_open)
            {
                if (MainMenuIntegration.ShowCornerButton &&
                    GUI.Button(new Rect(20, Screen.height - 70, 160, 50), MainMenuIntegration.ButtonLabel))
                    Open();
                return;
            }

            EnsureStyles();

            if (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape)
            {
                Event.current.Use();
                if (_pendingConfirm != null) _pendingConfirm = null;
                else if (_confirmUninstall != null) _confirmUninstall = null;
                else { Close(); return; }
            }

            GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), _dimTex);

            var scale = Mathf.Max(1f, Screen.height / DesignHeight);
            var previous = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));

            var w = Screen.width / scale;
            var h = Screen.height / scale;
            if (_rect.width <= 0) _rect = new Rect(w * 0.12f, h * 0.06f, w * 0.76f, h * 0.88f);

            _rect = GUI.Window(WindowId, _rect, DrawWindow, _configOnly ? "Mod Config / Debug" : "In-Game Mod Manager", _window);
            GUI.matrix = previous;
        }

        private void DrawWindow(int id)
        {
            HandleTextMenuInput();
            DrawWindowContents();
            DrawTextMenu();
            GUI.DragWindow(new Rect(0, 0, 10000, 22));
        }

        private void DrawWindowContents()
        {
            if (_configOnly)
            {
                // Pause-menu panel: just Config and Debug (mods often only fail once a world loads).
                GUILayout.BeginHorizontal();
                var current = _tab == Tab.Debug ? 1 : 0;
                var picked = GUILayout.Toolbar(current, new[] { "Config", DebugTabLabel() }, GUILayout.Width(300), GUILayout.Height(28));
                if (picked != current)
                {
                    _tab = picked == 1 ? Tab.Debug : Tab.Config;
                    if (_tab == Tab.Config) RefreshConfigPlugins();
                }
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("Close", GUILayout.Width(80), GUILayout.Height(28))) Close();
                GUILayout.EndHorizontal();
                GUILayout.Space(6);
                if (_tab == Tab.Debug) DrawDebug();
                else DrawConfig();
                return;
            }

            DrawToolbar();
            GUILayout.Space(6);

            if (Installer.RestartRequired) DrawRestartBanner();
            if (Installer.CurrentTask != null) GUILayout.Label(Installer.CurrentTask, _banner);
            if (Installer.LastError != null) GUILayout.Label(Installer.LastError, _error);
            if (Installer.ReinstallPrompt != null) DrawReinstallPrompt(Installer.ReinstallPrompt);
            if (Installer.DependencyPrompt != null) DrawDependencyPrompt(Installer.DependencyPrompt);

            // An exception here would otherwise stop the whole window from drawing, every frame.
            try
            {
                DrawTab();
            }
            catch (Exception e) when (!(e is ExitGUIException))
            {
                var message = $"{_tab} tab failed to draw: {e.GetType().Name}: {e.Message}";
                if (message != _lastDrawError)
                {
                    _lastDrawError = message;
                    Plugin.Log.LogError(message + "\n" + e.StackTrace);
                }
                GUILayout.Label("Something went wrong showing this tab. Details are in the BepInEx log.", _error);
            }
        }

        private string _lastDrawError;

        private void DrawTab()
        {
            if (_tab == Tab.Installed)
            {
                DrawInstalled();
            }
            else if (_tab == Tab.Config)
            {
                DrawConfig();
            }
            else if (_tab == Tab.Debug)
            {
                DrawDebug();
            }
            else if (_tab == Tab.Nexus)
            {
                DrawNexus();
            }
            else
            {
                switch (Client.State)
                {
                    case LoadState.NotLoaded:
                    case LoadState.Downloading:
                        GUILayout.Label($"Downloading package list… {Client.DownloadedBytes / (1024f * 1024f):0.0} MB");
                        break;
                    case LoadState.Parsing:
                        GUILayout.Label("Reading package list…");
                        break;
                    case LoadState.Failed:
                        GUILayout.Label(Client.Error, _error);
                        if (GUILayout.Button("Retry", GUILayout.Width(120))) Client.EnsureLoaded(true);
                        break;
                    case LoadState.Ready:
                        if (_pendingConfirm != null) DrawConfirm();
                        else DrawBrowse();
                        break;
                }
            }
        }

        private void DrawToolbar()
        {
            GUILayout.BeginHorizontal();
            var updates = Client.State == LoadState.Ready ? Installer.Installed.Count(p => p.Enabled && Installer.AvailableUpdate(p) != null) : 0;
            var installedLabel = $"Installed ({Installer.Installed.Count()})" + (updates > 0 ? $" · {updates} update{(updates == 1 ? "" : "s")}" : "");
            var newTab = (Tab)GUILayout.Toolbar((int)_tab, new[] { "Thunderstore", "Nexus Mods", installedLabel, "Config", DebugTabLabel() }, GUILayout.Width(760), GUILayout.Height(28));
            if (newTab != _tab)
            {
                _tab = newTab;
                _pendingConfirm = null;
                _confirmUninstall = null;
                if (_tab == Tab.Installed) Installer.Refresh();
                if (_tab == Tab.Config) RefreshConfigPlugins();
            }

            GUILayout.FlexibleSpace();
            GUI.enabled = !Client.IsBusy;
            if (GUILayout.Button("Refresh list", GUILayout.Width(100), GUILayout.Height(28))) Client.EnsureLoaded(true);
            GUI.enabled = true;
            if (GUILayout.Button("Close", GUILayout.Width(80), GUILayout.Height(28))) Close();
            GUILayout.EndHorizontal();
        }

        private void DrawRestartBanner()
        {
            GUILayout.BeginHorizontal(_row);
            GUILayout.BeginVertical();
            var pending = Installer.PendingCount;
            GUILayout.Label(pending > 0
                ? $"{pending} change{(pending == 1 ? "" : "s")} will be applied when Valheim restarts."
                : "Mods were added or re-enabled. Restart Valheim to load them.", _banner);
            if (Installer.SyncsWithModManager)
                GUILayout.Label("Your r2modman profile is kept in sync. If r2modman is open, reselect the profile to refresh it.", _meta);
            if (!ModInstaller.CanRelaunch)
                GUILayout.Label("After quitting, start Valheim again from r2modman.", _meta);
            else if (ModInstaller.RelaunchIsExperimental)
                GUILayout.Label("In-game restart is untested here. If mods are missing afterwards, set Menu.RestartMode = QuitOnly.", _meta);
            GUILayout.EndVertical();
            GUILayout.FlexibleSpace();
            GUI.enabled = !Installer.IsBusy;
            var restartLabel = ModInstaller.CanRelaunch ? "Restart now" : "Quit game";
            if (GUILayout.Button(restartLabel, GUILayout.Width(120), GUILayout.Height(30))) ModInstaller.RestartGame();
            GUI.enabled = true;
            GUILayout.EndHorizontal();
        }

        // ---------------------------------------------------------------- Browse tab

        private void DrawBrowse()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Search", GUILayout.Width(55));
            _search = MenuTextField("search", _search, GUILayout.MinWidth(200), GUILayout.ExpandWidth(true));
            GUILayout.Space(10);
            _sort = (SortMode)GUILayout.Toolbar((int)_sort, SortLabels, GUILayout.Width(380));
            GUILayout.EndHorizontal();

            RebuildViewIfNeeded();

            var pages = Mathf.Max(1, (_view.Count + PageSize - 1) / PageSize);
            _page = Mathf.Clamp(_page, 0, pages - 1);

            GUILayout.Label($"{_view.Count:N0} mods  ·  list from {Client.ListTimestampUtc.ToLocalTime():g}", _meta);

            _browseScroll = GUILayout.BeginScrollView(_browseScroll);
            foreach (var p in _view.Skip(_page * PageSize).Take(PageSize))
                DrawBrowseRow(p);
            GUILayout.EndScrollView();

            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            GUI.enabled = _page > 0;
            if (GUILayout.Button("◀ Prev", GUILayout.Width(90))) { _page--; _browseScroll = Vector2.zero; }
            GUI.enabled = true;
            GUILayout.Label($"Page {_page + 1} / {pages}", GUILayout.Width(110));
            GUI.enabled = _page < pages - 1;
            if (GUILayout.Button("Next ▶", GUILayout.Width(90))) { _page++; _browseScroll = Vector2.zero; }
            GUI.enabled = true;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        private void DrawBrowseRow(PackageInfo p)
        {
            GUILayout.BeginHorizontal(_row);
            DrawIcon(Plugin.Instance.Icons.Get(p));

            GUILayout.BeginVertical();
            GUILayout.Label($"{Pretty(p.Name)}  <color=#9aa4ad>v{p.Version}</color>", _title);
            GUILayout.Label($"by {p.Owner}  ·  {FormatCount(p.TotalDownloads)} downloads  ·  ★ {p.Rating}  ·  updated {p.Updated:yyyy-MM-dd}", _meta);
            var expanded = _expanded.Contains(p.FullName);
            GUILayout.Label(expanded ? p.Description : Truncate(p.Description, 220), _desc);
            if (p.Categories.Length > 0)
                GUILayout.Label(string.Join("  ·  ", p.Categories), _meta);
            if (expanded)
                DrawDetails(p.Dependencies, $"v{p.Version}  ·  {p.FileSize / (1024f * 1024f):0.0} MB download", Client.GetReadme(p));
            GUILayout.EndVertical();

            GUILayout.FlexibleSpace();

            GUILayout.BeginVertical(GUILayout.Width(140));
            switch (Installer.GetStatus(p))
            {
                case InstallStatus.Installing:
                    GUI.enabled = false;
                    GUILayout.Button("Installing…", GUILayout.Height(34));
                    GUI.enabled = true;
                    break;
                case InstallStatus.Installed:
                    var queued = Installer.PendingFor(p.FullName)?.Action == ChangeAction.Uninstall;
                    if (GUILayout.Button(queued ? "Removed on restart ▸ Manage" : "Installed ▸ Manage", GUILayout.Height(34)))
                    {
                        _tab = Tab.Installed;
                        Installer.Refresh();
                    }
                    break;
                default:
                    if (GUILayout.Button("Install", GUILayout.Height(34)))
                        _pendingConfirm = Installer.Plan(p);
                    break;
            }
            DetailsToggle(p.FullName);
            if (GUILayout.Button("Web page", GUILayout.Height(24)) && !string.IsNullOrEmpty(p.PackageUrl))
                Application.OpenURL(p.PackageUrl);
            GUILayout.EndVertical();

            GUILayout.EndHorizontal();
        }

        private void DrawConfirm()
        {
            var plan = _pendingConfirm;
            GUILayout.BeginVertical(_row);
            GUILayout.Label($"Install {Pretty(plan.Target.Name)}?", _title);
            GUILayout.Space(4);

            if (plan.Packages.Count == 0)
            {
                GUILayout.Label("Everything is already installed.");
            }
            else
            {
                GUILayout.Label("The following packages will be downloaded from Thunderstore and installed:");
                foreach (var p in plan.Packages)
                    GUILayout.Label($"  •  {p.FullName}  v{p.Version}  ({p.FileSize / (1024f * 1024f):0.0} MB)", _desc);
            }

            if (plan.Unresolved.Count > 0)
                GUILayout.Label("Not found on Thunderstore (will be skipped): " + string.Join(", ", plan.Unresolved), _error);

            GUILayout.Space(4);
            GUILayout.Label("Mods are third-party code that runs with full access to your PC. Only install mods you trust.", _meta);
            GUILayout.Space(8);

            GUILayout.BeginHorizontal();
            GUI.enabled = plan.Packages.Count > 0;
            if (GUILayout.Button("Install", GUILayout.Width(140), GUILayout.Height(32)))
            {
                Installer.Install(plan);
                _pendingConfirm = null;
            }
            GUI.enabled = true;
            if (GUILayout.Button("Cancel", GUILayout.Width(140), GUILayout.Height(32)))
                _pendingConfirm = null;
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        private void RebuildViewIfNeeded()
        {
            var nsfw = Plugin.Instance.ShowNsfw.Value;
            if (_viewRevision == Client.Revision && _viewSearch == _search && _viewSort == _sort && _viewNsfw == nsfw)
                return;

            var terms = _search.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            IEnumerable<PackageInfo> q = Client.Packages.Where(p =>
                !p.Deprecated &&
                (nsfw || !p.Nsfw) &&
                !Hidden.Contains(p.FullName) &&
                terms.All(t => p.SearchText.Contains(t)));

            switch (_sort)
            {
                case SortMode.Downloads: q = q.OrderByDescending(p => p.TotalDownloads); break;
                case SortMode.Rating: q = q.OrderByDescending(p => p.Rating); break;
                case SortMode.Updated: q = q.OrderByDescending(p => p.Updated); break;
                case SortMode.Name: q = q.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase); break;
            }

            _view = q.ToList();
            _viewRevision = Client.Revision;
            _viewSearch = _search;
            _viewSort = _sort;
            _viewNsfw = nsfw;
            _page = 0;
            _browseScroll = Vector2.zero;
        }

        // ---------------------------------------------------------------- Installed tab

        private void DrawInstalled()
        {
            var installed = Installer.Installed.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var withUpdates = Client.State == LoadState.Ready
                ? installed.Where(p => p.Enabled && Installer.PendingFor(p.FullName) == null && !Installer.IsWorking(p.FullName))
                           .Select(Installer.AvailableUpdate).Where(u => u != null).ToList()
                : new List<PackageInfo>();

            if (_importOpen)
            {
                DrawImport();
                return;
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Import local mod…", GUILayout.Width(150), GUILayout.Height(26))) OpenImport();
            GUILayout.Space(10);
            GUILayout.Label(Client.State == LoadState.Ready
                ? $"{installed.Count} installed  ·  {withUpdates.Count} update{(withUpdates.Count == 1 ? "" : "s")} available"
                : $"{installed.Count} installed  ·  checking for updates…", _meta);
            GUILayout.FlexibleSpace();
            if (withUpdates.Count > 1 && GUILayout.Button($"Update all ({withUpdates.Count})", GUILayout.Width(140)))
                foreach (var u in withUpdates) Installer.Update(u);
            GUILayout.EndHorizontal();

            if (installed.Count == 0)
            {
                GUILayout.Space(20);
                GUILayout.Label("No mods installed yet. Find some in the Thunderstore or Nexus Mods tab.");
                return;
            }

            _installedScroll = GUILayout.BeginScrollView(_installedScroll);
            foreach (var p in installed)
                DrawInstalledRow(p);
            GUILayout.EndScrollView();
        }

        private static readonly List<(string Dependency, bool Found)> NoMissing = new List<(string Dependency, bool Found)>();

        /// <summary>"Owner-Name-1.2.3" → "Name".</summary>
        private static string DependencyName(string dependency)
        {
            var full = PackageFiles.FullNameFromDependency(dependency);
            return PackageFiles.TrySplitFullName(full, out _, out var name) ? name : full;
        }

        private void DrawInstalledRow(InstalledPackage p)
        {
            var pending = Installer.PendingFor(p.FullName);
            var update = Client.State == LoadState.Ready ? Installer.AvailableUpdate(p) : null;
            var fromNexus = ModInstaller.NexusModId(p) != null;
            var nexusUpdate = fromNexus && p.Enabled && pending == null ? NexusUpdate(p) : null;
            var dependents = Installer.Dependents(p.FullName);
            var missing = p.Enabled ? Installer.MissingFor(p) : NoMissing;
            var installable = missing.Count(m => m.Found);
            var fetchingMissing = missing.Count > 0 && Installer.AnyWorking(missing);

            GUILayout.BeginHorizontal(_row);
            var catalog = Client.Find(p.FullName);
            DrawIcon(Plugin.Instance.Icons.Get($"{p.FullName}-{p.Version}-local", catalog?.IconUrl, LocalIcon(p.FullName)));

            GUILayout.BeginVertical();
            var status = pending != null ? $"  <color=#ffd166>{PendingText(pending)}</color>"
                       : !p.Enabled ? "  <color=#e07a7a>Disabled</color>"
                       : "";
            GUILayout.Label($"{Pretty(p.Name)}  <color=#9aa4ad>v{p.Version ?? "?"}</color>{status}", _title);
            GUILayout.Label($"by {p.Owner}" +
                            (fromNexus ? "  ·  from Nexus Mods" : "") +
                            (update != null && pending == null ? $"  ·  <color=#7fd17f>v{update.Version} available</color>" : "") +
                            (nexusUpdate != null ? $"  ·  <color=#7fd17f>v{nexusUpdate} on Nexus Mods</color>" : "") +
                            (dependents.Count > 0 ? $"  ·  required by {string.Join(", ", dependents.Select(Pretty))}" : ""), _tag);
            if (missing.Count > 0)
                GUILayout.Label("<color=#e07a7a>Missing:</color> " + string.Join(", ", missing.Select(m =>
                    Pretty(DependencyName(m.Dependency)) +
                    (m.Found || Client.State != LoadState.Ready ? "" : " <color=#9aa4ad>(not on Thunderstore)</color>"))), _tag);
            var expanded = _expanded.Contains(p.FullName);
            if (!string.IsNullOrEmpty(p.Description))
                GUILayout.Label(expanded ? p.Description : Truncate(p.Description, 180), _desc);
            if (expanded)
                DrawDetails(p.Dependencies, $"v{p.Version ?? "?"} installed", LocalReadme(p.FullName) ?? (catalog != null ? Client.GetReadme(catalog) : NoReadme));
            GUILayout.EndVertical();

            GUILayout.FlexibleSpace();

            GUILayout.BeginVertical(GUILayout.Width(150));
            if (Installer.IsWorking(p.FullName))
            {
                GUI.enabled = false;
                GUILayout.Button("Downloading…", GUILayout.Height(30));
                GUI.enabled = true;
            }
            else if (pending != null)
            {
                if (GUILayout.Button("Undo", GUILayout.Height(30)))
                    Installer.CancelPending(p.FullName);
            }
            else if (_confirmUninstall == p.FullName)
            {
                GUILayout.Label(dependents.Count > 0 ? "<color=#e07a7a>Other mods need this.</color> Remove anyway?" : "Remove this mod?", _tag);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Uninstall", GUILayout.Height(28)))
                {
                    _confirmUninstall = null;
                    Installer.Uninstall(p.FullName);
                }
                if (GUILayout.Button("Cancel", GUILayout.Height(28)))
                    _confirmUninstall = null;
                GUILayout.EndHorizontal();
            }
            else
            {
                if (fetchingMissing)
                {
                    GUI.enabled = false;
                    GUILayout.Button("Installing missing…", GUILayout.Height(30));
                    GUI.enabled = true;
                }
                else if (installable > 0 && GUILayout.Button(installable == 1 ? "Install missing" : $"Install missing ({installable})", GUILayout.Height(30)))
                    Installer.InstallMissing(p);
                if (update != null && p.Enabled && GUILayout.Button($"Update to v{update.Version}", GUILayout.Height(30)))
                    Installer.Update(update);
                if (nexusUpdate != null)
                    DrawNexusUpdateButton(p, nexusUpdate);
                if (GUILayout.Button(p.Enabled ? "Disable" : "Enable", GUILayout.Height(26)))
                    Installer.SetEnabled(p.FullName, !p.Enabled);
                if (GUILayout.Button("Uninstall", GUILayout.Height(26)))
                    _confirmUninstall = p.FullName;
            }
            DetailsToggle(p.FullName);
            GUILayout.EndVertical();

            GUILayout.EndHorizontal();
        }

        // ---------------------------------------------------------------- details (expanded rows)

        private const string NoReadme = "<i>This mod has no README.</i>";
        private readonly HashSet<string> _expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _localReadmes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private void DetailsToggle(string fullName)
        {
            var expanded = _expanded.Contains(fullName);
            if (!GUILayout.Button(expanded ? "Less ▴" : "Details ▾", GUILayout.Height(24))) return;
            if (expanded) _expanded.Remove(fullName);
            else _expanded.Add(fullName);
        }

        private void DrawDetails(string[] dependencies, string facts, string readme)
        {
            GUILayout.Space(6);
            var deps = dependencies
                .Select(PackageFiles.FullNameFromDependency)
                .Where(d => !Hidden.Contains(d))
                .Select(d => Pretty(d.Substring(d.IndexOf('-') + 1)))
                .ToList();
            GUILayout.Label(facts + (deps.Count > 0 ? $"  ·  requires {string.Join(", ", deps)}" : "  ·  no other mods required"), _tag);
            GUILayout.Space(6);
            GUILayout.Label(readme ?? "<i>Loading README…</i>", _readme);
            GUILayout.Space(4);
        }

        /// <summary>README.md from an installed mod's folder, converted once and cached; null if there isn't one.</summary>
        private string LocalReadme(string fullName)
        {
            if (_localReadmes.TryGetValue(fullName, out var cached)) return cached;

            string result = null;
            var dir = System.IO.Path.Combine(BepInEx.Paths.PluginPath, fullName);
            foreach (var name in new[] { "README.md", "README.md" + PackageFiles.DisabledSuffix, "readme.md" })
            {
                var path = System.IO.Path.Combine(dir, name);
                if (!System.IO.File.Exists(path)) continue;
                try
                {
                    result = MarkdownText.ToRichText(System.IO.File.ReadAllText(path), out var truncated);
                    if (truncated) result += "\n\n<i>README shortened. Use the mod's web page for the rest.</i>";
                    if (result.Length == 0) result = NoReadme;
                }
                catch (System.IO.IOException) { }
                break;
            }
            _localReadmes[fullName] = result;
            return result;
        }

        private static string PendingText(PendingChange c)
        {
            switch (c.Action)
            {
                case ChangeAction.Uninstall: return "Uninstalls on restart";
                case ChangeAction.Disable: return "Disables on restart";
                case ChangeAction.Enable: return "Enables on restart";
                case ChangeAction.Update: return $"Updates to v{c.Version} on restart";
                default: return c.Action;
            }
        }

        // ---------------------------------------------------------------- styling

        private void EnsureStyles()
        {
            if (_stylesReady) return;
            _stylesReady = true;

            _dimTex = SolidTexture(new Color(0f, 0f, 0f, 0.65f));
            _windowTex = SolidTexture(new Color(0.20f, 0.03f, 0.04f, 1f));  // dark red (icon red #7F0007, darkened)
            _rowTex = SolidTexture(new Color(0.30f, 0.06f, 0.07f, 1f));     // lighter red for rows
            _bannerTex = SolidTexture(new Color(0.24f, 0.2f, 0.11f, 1f));
            _iconPlaceholderTex = SolidTexture(new Color(0.23f, 0.04f, 0.05f, 1f));

            _window = new GUIStyle(GUI.skin.window)
            {
                border = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(14, 14, 32, 12),
                fontSize = 16,
                fontStyle = FontStyle.Bold,
            };
            SetBackground(_window, _windowTex);
            // Title text: white in every state (focused/hover states otherwise fall back to the skin's dark text).
            _window.normal.textColor = _window.hover.textColor = _window.active.textColor = _window.focused.textColor = Color.white;
            _window.onNormal.textColor = _window.onHover.textColor = _window.onActive.textColor = _window.onFocused.textColor = Color.white;

            _row = new GUIStyle(GUI.skin.box)
            {
                border = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(12, 12, 8, 8),
                margin = new RectOffset(0, 0, 0, 6),
            };
            SetBackground(_row, _rowTex);

            _title = new GUIStyle(GUI.skin.label) { fontSize = 17, fontStyle = FontStyle.Bold, richText = true };
            _meta = new GUIStyle(GUI.skin.label) { fontSize = 12, wordWrap = true, richText = true };
            _meta.normal.textColor = new Color(0.88f, 0.74f, 0.74f);
            _tag = new GUIStyle(_meta) { fontSize = 13 };
            _desc = new GUIStyle(GUI.skin.label) { fontSize = 13, wordWrap = true };
            _desc.normal.textColor = new Color(0.88f, 0.89f, 0.9f);
            _readme = new GUIStyle(_desc) { richText = true };

            // Config tab
            _listItemTex = SolidTexture(new Color(0.26f, 0.05f, 0.06f, 1f));
            _listItemSelectedTex = SolidTexture(new Color(0.50f, 0.0f, 0.03f, 1f)); // icon red
            _listItem = new GUIStyle(GUI.skin.box) { border = new RectOffset(0, 0, 0, 0), padding = new RectOffset(6, 6, 4, 4), margin = new RectOffset(0, 0, 0, 3) };
            SetBackground(_listItem, _listItemTex);
            _listItemSelected = new GUIStyle(_listItem);
            SetBackground(_listItemSelected, _listItemSelectedTex);
            _listTitle = new GUIStyle(GUI.skin.label) { fontSize = 14, fontStyle = FontStyle.Bold, wordWrap = false, clipping = TextClipping.Clip };
            _listTitle.normal.textColor = Color.white;
            _sectionHeader = new GUIStyle(GUI.skin.label) { fontSize = 15, fontStyle = FontStyle.Bold, padding = new RectOffset(2, 2, 4, 2) };
            _sectionHeader.normal.textColor = new Color(1f, 0.72f, 0.66f);
            _entryName = new GUIStyle(GUI.skin.label) { fontSize = 14, fontStyle = FontStyle.Bold, wordWrap = true, richText = true };
            _entryName.normal.textColor = Color.white;
            _choiceLabel = new GUIStyle(GUI.skin.label) { fontSize = 14, alignment = TextAnchor.MiddleCenter };
            _choiceLabel.normal.textColor = Color.white;

            // Debug tab
            _countLabel = new GUIStyle(GUI.skin.label) { fontSize = 13, fontStyle = FontStyle.Bold, richText = true, alignment = TextAnchor.MiddleRight };
            _debugTitle = new GUIStyle(GUI.skin.label) { fontSize = 13, wordWrap = true };
            _debugTitle.normal.textColor = new Color(0.93f, 0.94f, 0.95f);
            _debugText = new GUIStyle(GUI.skin.label) { fontSize = 12, wordWrap = true };
            _debugText.normal.textColor = new Color(0.9f, 0.84f, 0.84f);
            _banner = new GUIStyle(GUI.skin.label) { fontSize = 14, fontStyle = FontStyle.Bold, wordWrap = true };
            _banner.normal.textColor = new Color(1f, 0.82f, 0.4f);
            _error = new GUIStyle(GUI.skin.label) { fontSize = 13, wordWrap = true };
            _error.normal.textColor = new Color(1f, 0.5f, 0.45f);
        }

        private static void SetBackground(GUIStyle s, Texture2D t)
        {
            s.normal.background = s.hover.background = s.active.background = s.focused.background = t;
            s.onNormal.background = s.onHover.background = s.onActive.background = s.onFocused.background = t;
        }

        private static Texture2D SolidTexture(Color c)
        {
            var t = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        private static string Pretty(string name) => (name ?? "").Replace('_', ' ');

        private static string FormatCount(long n) =>
            n >= 1_000_000 ? $"{n / 1_000_000f:0.#}M" : n >= 1_000 ? $"{n / 1_000f:0.#}k" : n.ToString();

        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max - 1) + "…";
    }
}
