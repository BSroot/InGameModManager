using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InGameModBrowser.Shared;
using UnityEngine;

namespace InGameModBrowser.UI
{
    /// <summary>
    /// Installed tab → "Import local mod": a small file picker drawn inside the window (works the same on
    /// Windows, Linux and Steam Deck), then a confirmation showing what the zip contains.
    /// </summary>
    public partial class ModBrowserWindow
    {
        private bool _importOpen;
        private string _importDir;
        private string _importDirInput = "";
        private Vector2 _importScroll;
        private List<string> _importDirs = new List<string>();
        private List<FileInfo> _importZips = new List<FileInfo>();
        private string _importListError;

        private string _importZip;
        private PackageFiles.ZipInfo _importInfo;
        private string _importOwner = "";
        private string _importName = "";
        private bool _importDeps = true;

        private GUIStyle _fileButton;

        private static string DownloadsFolder()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var downloads = Path.Combine(home, "Downloads");
            return Directory.Exists(downloads) ? downloads : home;
        }

        private void OpenImport()
        {
            _importOpen = true;
            _importZip = null;
            _importInfo = null;
            if (_importDir == null || !Directory.Exists(_importDir)) ShowImportDir(DownloadsFolder());
            else ShowImportDir(_importDir);
        }

        private void CloseImport()
        {
            _importOpen = false;
            _importZip = null;
            _importInfo = null;
        }

        private void ShowImportDir(string dir)
        {
            _importListError = null;
            _importScroll = Vector2.zero;
            try
            {
                var full = Path.GetFullPath(dir);
                var info = new DirectoryInfo(full);
                _importDirs = info.GetDirectories()
                    .Where(d => (d.Attributes & FileAttributes.Hidden) == 0 && !d.Name.StartsWith("."))
                    .Select(d => d.Name)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                _importZips = info.GetFiles("*.zip").OrderByDescending(f => f.LastWriteTime).Take(500).ToList();
                _importDir = full;
                _importDirInput = full;
            }
            catch (Exception e)
            {
                _importListError = $"Can't open that folder: {e.Message}";
                _importDirInput = dir;
            }
        }

        private void SelectImportZip(string path)
        {
            _importZip = path;
            _importInfo = PackageFiles.InspectZip(path);
            _importOwner = _importInfo.SuggestedOwner ?? "Local";
            _importName = _importInfo.Manifest?.Name ?? "";
            _importDeps = true;
        }

        private void DrawImport()
        {
            if (_fileButton == null)
                _fileButton = new GUIStyle(GUI.skin.button) { alignment = TextAnchor.MiddleLeft, fontSize = 13, padding = new RectOffset(10, 10, 5, 5) };

            GUILayout.BeginHorizontal();
            GUILayout.Label("Import local mod", _title);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Cancel", GUILayout.Width(90), GUILayout.Height(26))) { CloseImport(); return; }
            GUILayout.EndHorizontal();

            if (_importInfo != null) DrawImportConfirm();
            else DrawImportPicker();
        }

        private void DrawImportPicker()
        {
            GUILayout.Label("Pick a mod .zip: a Thunderstore package, or a BepInEx mod zip downloaded from Nexus Mods or elsewhere.", _meta);
            GUILayout.Space(4);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Downloads", GUILayout.Width(100))) ShowImportDir(DownloadsFolder());
            if (GUILayout.Button("Desktop", GUILayout.Width(80))) ShowImportDir(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            GUI.enabled = _importDir != null && Directory.GetParent(_importDir) != null;
            if (GUILayout.Button("Up", GUILayout.Width(50)) && _importDir != null) ShowImportDir(Directory.GetParent(_importDir).FullName);
            GUI.enabled = true;

            GUI.SetNextControlName("importPath");
            _importDirInput = MenuTextField("importDir", _importDirInput, GUILayout.ExpandWidth(true));
            var enter = Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Return &&
                        GUI.GetNameOfFocusedControl() == "importPath";
            if (GUILayout.Button("Go", GUILayout.Width(50)) || enter)
            {
                var typed = (_importDirInput ?? "").Trim().Trim('"');
                if (File.Exists(typed) && typed.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) SelectImportZip(typed);
                else ShowImportDir(typed);
                if (enter) Event.current.Use();
            }
            GUILayout.EndHorizontal();

            if (_importListError != null) GUILayout.Label(_importListError, _error);

            _importScroll = GUILayout.BeginScrollView(_importScroll);
            foreach (var d in _importDirs)
            {
                if (GUILayout.Button("▸  " + d, _fileButton))
                {
                    ShowImportDir(Path.Combine(_importDir, d));
                    break;
                }
            }
            foreach (var f in _importZips)
            {
                var label = $"{f.Name}    <color=#c9b3b3>{FormatSize(f.Length)} · {f.LastWriteTime:yyyy-MM-dd HH:mm}</color>";
                _fileButton.richText = true;
                if (GUILayout.Button(label, _fileButton))
                {
                    SelectImportZip(f.FullName);
                    break;
                }
            }
            if (_importDirs.Count == 0 && _importZips.Count == 0 && _importListError == null)
                GUILayout.Label("No folders or .zip files here.", _meta);
            GUILayout.EndScrollView();
        }

        private void DrawImportConfirm()
        {
            var info = _importInfo;
            GUILayout.BeginVertical(_row);
            GUILayout.Label(Path.GetFileName(_importZip), _meta);

            if (info.Error != null)
            {
                GUILayout.Label(info.Error, _error);
                GUILayout.EndVertical();
                if (GUILayout.Button("Back", GUILayout.Width(100), GUILayout.Height(28))) _importInfo = null;
                return;
            }

            var m = info.Manifest;
            if (info.IsLoose)
            {
                GUILayout.Label($"{Pretty(_importName)}  <color=#9aa4ad>v{m.Version ?? "?"}</color>", _title);
                GUILayout.Label("This zip has no manifest.json, so it's installed as a plain BepInEx mod. Check the name below; " +
                                "it's used for the mod's folder.", _meta);
            }
            else
            {
                GUILayout.Label($"{Pretty(m.Name)}  <color=#9aa4ad>v{m.Version ?? "?"}</color>", _title);
                if (!string.IsNullOrEmpty(m.Description)) GUILayout.Label(m.Description, _desc);
            }
            GUILayout.Space(6);

            if (info.IsLoose)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("Name", _tag, GUILayout.Width(60));
                _importName = MenuTextField("importName", _importName, 64, GUILayout.Width(220));
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label("Author", _tag, GUILayout.Width(60));
            _importOwner = MenuTextField("importOwner", _importOwner, 64, GUILayout.Width(220));
            GUILayout.Label(info.SuggestedOwner != null ? "from the file name" : "the mod's folder becomes Author-Name", _meta);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            var owner = (_importOwner ?? "").Trim();
            var modName = info.IsLoose ? (_importName ?? "").Trim() : m.Name;
            var ownerOk = owner.Length > 0 && PackageFiles.ValidNamePart.IsMatch(owner);
            var nameOk = modName.Length > 0 && PackageFiles.ValidNamePart.IsMatch(modName);
            var fullName = $"{owner}-{modName}";
            var other = ownerOk && nameOk ? Installer.SameModOtherAuthor(owner, modName) : null;
            var replacing = ownerOk && nameOk && Installer.IsInstalledPackage(fullName);
            var duplicate = ownerOk && nameOk ? Installer.FindByDlls(info.Dlls, except: fullName) : null;

            if (!ownerOk)
                GUILayout.Label("The author may only use letters, digits and _.", _error);
            else if (!nameOk)
                GUILayout.Label("The name may only use letters, digits and _.", _error);
            else if (duplicate != null)
                GUILayout.Label($"This looks like {duplicate.FullName}, which is already installed (same .dll). Uninstall it first, " +
                                $"or use the author \"{duplicate.Owner}\" and name \"{duplicate.Name}\" to replace it.", _error);
            else if (other != null)
                GUILayout.Label($"{other.FullName} is already installed. Uninstall it first, or use the author \"{other.Owner}\" to replace it.", _error);
            else if (replacing)
                GUILayout.Label($"Replaces the installed version (v{Installer.InstalledVersion(fullName) ?? "?"}). If it's loaded right now, the swap happens when Valheim restarts.", _banner);

            var missing = Installer.MissingDependencies(m);
            if (missing.Count > 0)
            {
                GUILayout.Space(4);
                GUILayout.Label("Needs these mods, which aren't installed:", _tag);
                foreach (var (dep, found) in missing)
                    GUILayout.Label("  • " + dep + (found ? "" : "  <color=#e07a7a>(not on Thunderstore)</color>"), _meta);
                if (missing.Any(d => d.Found))
                    _importDeps = GUILayout.Toggle(_importDeps, " Also install them from Thunderstore");
            }
            GUILayout.EndVertical();

            GUILayout.BeginHorizontal();
            GUI.enabled = ownerOk && nameOk && other == null && duplicate == null && !Installer.IsWorking(fullName);
            if (GUILayout.Button(replacing ? "Replace" : "Import", GUILayout.Width(120), GUILayout.Height(30)))
            {
                if (info.IsLoose) info.Manifest.Name = modName;
                Installer.ImportLocal(_importZip, info, owner, _importDeps && missing.Any(d => d.Found));
                CloseImport();
            }
            GUI.enabled = true;
            if (GUILayout.Button("Back", GUILayout.Width(100), GUILayout.Height(30))) _importInfo = null;
            GUILayout.EndHorizontal();
        }

        private static string FormatSize(long bytes) =>
            bytes >= 1024 * 1024 ? $"{bytes / (1024f * 1024f):0.0} MB" : $"{Math.Max(1, bytes / 1024)} KB";
    }
}
