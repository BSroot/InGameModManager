using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using InGameModBrowser.Diagnostics;
using UnityEngine;

namespace InGameModBrowser.UI
{
    /// <summary>Debug tab: warnings and errors from the log, grouped and attributed to the mod responsible.</summary>
    public partial class ModBrowserWindow
    {
        private const string AllMods = "All";

        private string _debugMod = AllMods;
        private bool _debugShowWarnings;
        private string _debugFilter = "";
        private Vector2 _debugModScroll, _debugScroll;
        private readonly HashSet<string> _debugExpanded = new HashSet<string>();

        private int _debugRevision = -1;
        private bool _debugWarningsShown;
        private List<LogGroup> _debugVisible = new List<LogGroup>();
        private List<KeyValuePair<string, int>> _debugMods = new List<KeyValuePair<string, int>>();

        private LogCollector Logs => Plugin.Instance.Logs;

        /// <summary>Tab label, e.g. "Debug (3)" with the number of distinct errors.</summary>
        private string DebugTabLabel()
        {
            var errors = Logs?.Groups.Count(g => g.IsError) ?? 0;
            return errors > 0 ? $"Debug ({errors})" : "Debug";
        }

        private void RebuildDebugViewIfNeeded()
        {
            if (_debugRevision == Logs.Revision && _debugWarningsShown == _debugShowWarnings) return;
            _debugRevision = Logs.Revision;
            _debugWarningsShown = _debugShowWarnings;

            var relevant = Logs.Groups.Where(g => _debugShowWarnings || g.IsError).ToList();
            _debugMods = relevant
                .GroupBy(g => g.Mod)
                .Select(x => new KeyValuePair<string, int>(x.Key, x.Sum(g => g.Count)))
                .OrderBy(x => x.Key == LogCollector.GameName ? 1 : 0)
                .ThenByDescending(x => x.Value)
                .ToList();
            _debugVisible = relevant
                .OrderByDescending(g => g.IsError)
                .ThenByDescending(g => g.FromEarlier ? DateTime.MinValue : g.Last)
                .ThenByDescending(g => g.Count)
                .ToList();
            if (_debugMod != AllMods && _debugMods.All(m => m.Key != _debugMod)) _debugMod = AllMods;
        }

        private void DrawDebug()
        {
            if (Logs == null)
            {
                GUILayout.Label("Log capture isn't running.", _error);
                return;
            }
            RebuildDebugViewIfNeeded();

            GUILayout.BeginHorizontal();
            DrawDebugModList();
            GUILayout.Space(10);
            GUILayout.BeginVertical();
            DrawDebugGroups();
            GUILayout.EndVertical();
            GUILayout.EndHorizontal();
        }

        private void DrawDebugModList()
        {
            GUILayout.BeginVertical(_row, GUILayout.Width(270));
            GUILayout.Label("Problems by mod", _sectionHeader);
            _debugModScroll = GUILayout.BeginScrollView(_debugModScroll);

            var total = _debugMods.Sum(m => m.Value);
            DebugModItem(AllMods, total);
            foreach (var m in _debugMods) DebugModItem(m.Key, m.Value);
            if (_debugMods.Count == 0)
            {
                GUILayout.Space(8);
                GUILayout.Label(_debugShowWarnings ? "No warnings or errors so far." : "No errors so far.", _meta);
            }
            GUILayout.EndScrollView();
            GUILayout.EndVertical();
        }

        private void DebugModItem(string mod, int count)
        {
            var selected = _debugMod == mod;
            GUILayout.BeginHorizontal(selected ? _listItemSelected : _listItem, GUILayout.Height(30));
            GUILayout.Label(mod, _listTitle);
            GUILayout.FlexibleSpace();
            GUILayout.Label(count > 0 ? $"<color=#ff8a80>{FormatCount(count)}</color>" : "0", _countLabel);
            GUILayout.EndHorizontal();

            if (Event.current.type == EventType.MouseDown && GUILayoutUtility.GetLastRect().Contains(Event.current.mousePosition))
            {
                _debugMod = mod;
                _debugScroll = Vector2.zero;
                Event.current.Use();
            }
        }

        private void DrawDebugGroups()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Search", GUILayout.Width(55));
            _debugFilter = MenuTextField("debugFilter", _debugFilter, GUILayout.ExpandWidth(true));
            _debugShowWarnings = GUILayout.Toggle(_debugShowWarnings, " Show warnings", GUILayout.Width(130));
            if (GUILayout.Button("Copy report", GUILayout.Width(100))) GUIUtility.systemCopyBuffer = BuildReport();
            if (GUILayout.Button("Open log", GUILayout.Width(80)))
                Application.OpenURL(new System.Uri(Path.Combine(Paths.BepInExRootPath, "LogOutput.log")).AbsoluteUri);
            if (GUILayout.Button("Clear", GUILayout.Width(60)))
            {
                Logs.Clear();
                _debugExpanded.Clear();
            }
            GUILayout.EndHorizontal();

            var shown = FilteredDebugGroups().ToList();
            var summary = $"{Logs.ErrorCount:N0} error{(Logs.ErrorCount == 1 ? "" : "s")} and {Logs.WarningCount:N0} warning{(Logs.WarningCount == 1 ? "" : "s")} this session";
            if (Logs.Dropped > 0) summary += $"  ·  {Logs.Dropped:N0} skipped (too many at once)";
            GUILayout.Label(summary, _meta);
            GUILayout.Space(4);

            _debugScroll = GUILayout.BeginScrollView(_debugScroll);
            foreach (var g in shown.Take(200)) DrawDebugGroup(g);
            if (shown.Count > 200) GUILayout.Label($"…and {shown.Count - 200} more. Narrow it down with the search box.", _meta);
            if (shown.Count == 0) GUILayout.Label("Nothing to show.", _meta);
            GUILayout.EndScrollView();
        }

        private IEnumerable<LogGroup> FilteredDebugGroups()
        {
            var terms = _debugFilter.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return _debugVisible.Where(g =>
                (_debugMod == AllMods || g.Mod == _debugMod) &&
                terms.All(t => g.Title.ToLowerInvariant().Contains(t) || g.Mod.ToLowerInvariant().Contains(t) ||
                               g.Source.ToLowerInvariant().Contains(t)));
        }

        private void DrawDebugGroup(LogGroup g)
        {
            var expanded = _debugExpanded.Contains(g.Key);
            GUILayout.BeginHorizontal(_row);

            GUILayout.BeginVertical();
            var level = g.IsError ? "<color=#ff8a80>ERROR</color>" : "<color=#ffd166>WARNING</color>";
            var who = g.Certain ? $"<b>{Esc(g.Mod)}</b>" : $"<b>{Esc(g.Mod)}</b> <color=#9aa4ad>(likely)</color>";
            GUILayout.Label($"{level}  {who}", _entryName);
            GUILayout.Label(Esc(g.Title), _debugTitle);
            var when = g.FromEarlier ? "earlier this session" : $"last at {g.Last:HH:mm:ss}";
            GUILayout.Label($"{g.Count:N0}× · {when} · source: {Esc(g.Source)} · {Esc(g.Reason)}", _meta);
            if (expanded) GUILayout.Label(Esc(g.Text), _debugText);
            GUILayout.EndVertical();

            GUILayout.FlexibleSpace();

            GUILayout.BeginVertical(GUILayout.Width(100));
            if (GUILayout.Button(expanded ? "Less ▴" : "Details ▾", GUILayout.Height(26)))
            {
                if (expanded) _debugExpanded.Remove(g.Key);
                else _debugExpanded.Add(g.Key);
            }
            if (GUILayout.Button("Copy", GUILayout.Height(24))) GUIUtility.systemCopyBuffer = FormatGroup(g);
            GUILayout.EndVertical();

            GUILayout.EndHorizontal();
        }

        private string BuildReport()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Mod problems report · {DateTime.Now:yyyy-MM-dd HH:mm} · {(_debugMod == AllMods ? "all mods" : _debugMod)}");
            sb.AppendLine();
            foreach (var g in FilteredDebugGroups()) sb.AppendLine(FormatGroup(g)).AppendLine();
            return sb.ToString();
        }

        private static string FormatGroup(LogGroup g) =>
            $"[{(g.IsError ? "ERROR" : "WARNING")}] {g.Mod}{(g.Certain ? "" : " (likely)")} — {g.Count}× — source: {g.Source}\n" +
            $"Why: {g.Reason}\n{g.Text}";

        /// <summary>Log text can contain '<' (generics, HTML); stop IMGUI reading it as rich-text tags.</summary>
        private static string Esc(string s) => (s ?? "").Replace("<", "‹").Replace(">", "›");
    }
}
