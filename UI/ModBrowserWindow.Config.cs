using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using UnityEngine;

namespace InGameModBrowser.UI
{
    /// <summary>
    /// Config tab: edits the live ConfigFile of every loaded plugin, like ConfigurationManager.
    /// Setting BoxedValue fires the mod's SettingChanged handlers and saves the .cfg file.
    /// </summary>
    public partial class ModBrowserWindow
    {
        private class ConfigPlugin
        {
            public PluginInfo Info;
            public string Name;
            public string PackageFolder; // Owner-Name when installed from Thunderstore, for the icon
            public List<SettingRow> Entries;
        }

        private class SettingRow
        {
            public ConfigEntryBase Entry;
            public string Section;
            public string DisplayName;
            public bool Advanced;
            public int Order;

            /// <summary>
            /// ReadOnly is re-read every frame: ServerSync, Jotunn and ConditionalConfigSync flip it on
            /// their ConfigurationManager-style tag when a server locks the setting for non-admins.
            /// </summary>
            public readonly List<Func<object>> ReadOnlyGetters = new List<Func<object>>();
            public Func<bool> IsServerSynced; // null when no sync library manages this entry
            public string SyncLabel;

            public bool ReadOnly => ReadOnlyGetters.Any(g => SafeGet(g) is bool b && b);
            public bool Synced => IsServerSynced != null && SafeGetBool(IsServerSynced);

            private static object SafeGet(Func<object> g) { try { return g(); } catch (Exception) { return null; } }
            private static bool SafeGetBool(Func<bool> g) { try { return g(); } catch (Exception) { return false; } }
        }

        private List<ConfigPlugin> _configPlugins = new List<ConfigPlugin>();
        private ConfigPlugin _selectedConfig;
        private string _configPluginFilter = "";
        private string _settingFilter = "";
        private bool _showAdvanced;
        private Vector2 _configListScroll, _configScroll;
        private readonly Dictionary<ConfigEntryBase, string> _editBuffers = new Dictionary<ConfigEntryBase, string>();
        private readonly Dictionary<ConfigEntryBase, string> _editErrors = new Dictionary<ConfigEntryBase, string>();

        private void RefreshConfigPlugins()
        {
            _configPlugins = Chainloader.PluginInfos.Values
                .Where(i => i.Instance != null && i.Instance.Config != null && i.Instance.Config.Count > 0)
                .Select(i => new ConfigPlugin
                {
                    Info = i,
                    Name = i.Metadata.Name,
                    PackageFolder = PackageFolderOf(i.Location),
                    Entries = i.Instance.Config.Select(kv => Describe(kv.Value)).Where(e => e != null).ToList(),
                })
                .Where(p => p.Entries.Count > 0)
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _selectedConfig = _configPlugins.FirstOrDefault(p => p.Info == _selectedConfig?.Info) ?? _configPlugins.FirstOrDefault();
            _editBuffers.Clear();
            _editErrors.Clear();
        }

        /// <summary>Reads ConfigurationManager-style attributes from the entry's tags; null when hidden.</summary>
        private static SettingRow Describe(ConfigEntryBase e)
        {
            var result = new SettingRow { Entry = e, Section = e.Definition.Section, DisplayName = e.Definition.Key };
            foreach (var tag in e.Description?.Tags ?? Array.Empty<object>())
            {
                if (tag == null) continue;
                if (tag is string s && s.Equals("Advanced", StringComparison.OrdinalIgnoreCase)) { result.Advanced = true; continue; }

                var t = tag.GetType();
                if (Read(tag, t, "Browsable") is bool browsable && !browsable) return null;
                var readOnly = Getter(tag, t, "ReadOnly");
                if (readOnly != null) result.ReadOnlyGetters.Add(readOnly);
                if (Read(tag, t, "IsAdvanced") is bool adv) result.Advanced = adv;

                // ServerSync / ConditionalConfigSync wrap the entry in an OwnConfigEntryBase subclass.
                if (DerivesFrom(t, "OwnConfigEntryBase") && ReferenceEquals(Read(tag, t, "BaseConfig"), e))
                {
                    // ConditionalConfigSync exposes the effective state; plain ServerSync only the static flag.
                    var synced = Getter(tag, t, "IsServerControlled") ?? Getter(tag, t, "SynchronizedConfig");
                    result.IsServerSynced = () => synced == null || synced() is bool b && b;
                    result.SyncLabel = "server-synced";
                }
                // Jotunn marks admin-only settings on its ConfigurationManagerAttributes.
                else if (Read(tag, t, "IsAdminOnly") is bool adminOnly && adminOnly)
                {
                    result.IsServerSynced = () => true;
                    result.SyncLabel = "admin-only on servers";
                }
                if (Read(tag, t, "Order") is int order) result.Order = order;
                if (Read(tag, t, "DispName") is string name && name.Length > 0) result.DisplayName = name;
                if (Read(tag, t, "Category") is string cat && cat.Length > 0) result.Section = cat;
            }
            return result;
        }

        /// <summary>A live accessor for a field/property on a tag object, or null if it has none.</summary>
        private static Func<object> Getter(object tag, Type t, string member)
        {
            var f = t.GetField(member);
            if (f != null) return () => f.GetValue(tag);
            var p = t.GetProperty(member);
            if (p != null && p.CanRead && p.GetIndexParameters().Length == 0) return () => p.GetValue(tag, null);
            return null;
        }

        private static bool DerivesFrom(Type t, string typeName)
        {
            for (var b = t; b != null; b = b.BaseType)
                if (b.Name == typeName) return true;
            return false;
        }

        private static object Read(object tag, Type t, string member)
        {
            try
            {
                var f = t.GetField(member);
                if (f != null) return f.GetValue(tag);
                var p = t.GetProperty(member);
                return p != null && p.GetIndexParameters().Length == 0 ? p.GetValue(tag, null) : null;
            }
            catch (Exception) { return null; }
        }

        private static string PackageFolderOf(string location)
        {
            if (string.IsNullOrEmpty(location)) return null;
            var plugins = Path.GetFullPath(Paths.PluginPath).TrimEnd('\\', '/');
            var dir = Path.GetDirectoryName(Path.GetFullPath(location));
            while (dir != null)
            {
                var parent = Path.GetDirectoryName(dir);
                if (parent != null && string.Equals(parent.TrimEnd('\\', '/'), plugins, StringComparison.OrdinalIgnoreCase))
                    return Path.GetFileName(dir);
                dir = parent;
            }
            return null;
        }

        // ---------------------------------------------------------------- layout

        private void DrawConfig()
        {
            if (_configPlugins.Count == 0)
            {
                GUILayout.Space(20);
                GUILayout.Label("None of the loaded mods have settings.");
                return;
            }

            GUILayout.BeginHorizontal();
            DrawConfigPluginList();
            GUILayout.Space(10);
            GUILayout.BeginVertical();
            if (_selectedConfig != null) DrawConfigEntries(_selectedConfig);
            GUILayout.EndVertical();
            GUILayout.EndHorizontal();
        }

        private void DrawConfigPluginList()
        {
            GUILayout.BeginVertical(_row, GUILayout.Width(270));
            _configPluginFilter = MenuTextField("cfgPluginFilter", _configPluginFilter);
            if (_configPluginFilter.Length == 0)
                GUI.Label(GUILayoutUtility.GetLastRect(), "  Filter mods…", _meta);
            GUILayout.Space(4);

            _configListScroll = GUILayout.BeginScrollView(_configListScroll);
            foreach (var p in _configPlugins.Where(p => p.Name.IndexOf(_configPluginFilter, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                var selected = p == _selectedConfig;
                GUILayout.BeginHorizontal(selected ? _listItemSelected : _listItem, GUILayout.Height(36));
                var iconRect = GUILayoutUtility.GetRect(28, 28, GUILayout.Width(28), GUILayout.Height(28));
                var icon = p.PackageFolder != null
                    ? Plugin.Instance.Icons.Get($"{p.PackageFolder}-cfg", Client.Find(p.PackageFolder)?.IconUrl, LocalIcon(p.PackageFolder))
                    : null;
                GUI.DrawTexture(iconRect, icon != null ? icon : _iconPlaceholderTex, ScaleMode.ScaleToFit);
                GUILayout.Space(8);
                GUILayout.BeginVertical();
                GUILayout.Label(p.Name, _listTitle);
                GUILayout.Label($"{p.Entries.Count} setting{(p.Entries.Count == 1 ? "" : "s")}", _meta);
                GUILayout.EndVertical();
                GUILayout.EndHorizontal();

                if (Event.current.type == EventType.MouseDown && GUILayoutUtility.GetLastRect().Contains(Event.current.mousePosition))
                {
                    _selectedConfig = p;
                    _configScroll = Vector2.zero;
                    _settingFilter = "";
                    Event.current.Use();
                }
            }
            GUILayout.EndScrollView();
            GUILayout.EndVertical();
        }

        private void DrawConfigEntries(ConfigPlugin p)
        {
            var file = p.Info.Instance.Config;

            GUILayout.BeginHorizontal();
            GUILayout.BeginVertical();
            GUILayout.Label($"{p.Name}  <color=#9aa4ad>v{p.Info.Metadata.Version}</color>", _title);
            GUILayout.Label(Path.GetFileName(file.ConfigFilePath) + "  ·  changes save immediately; some mods only apply them after a restart", _meta);
            GUILayout.EndVertical();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Reload file", GUILayout.Width(100), GUILayout.Height(26)))
            {
                try { file.Reload(); } catch (Exception e) { Plugin.Log.LogWarning($"Reload of {file.ConfigFilePath} failed: {e.Message}"); }
                _editBuffers.Clear();
                _editErrors.Clear();
            }
            if (GUILayout.Button("Open file", GUILayout.Width(90), GUILayout.Height(26)))
                Application.OpenURL(new System.Uri(file.ConfigFilePath).AbsoluteUri); // file:///C:/… on Windows, file:///home/… on Linux
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Search", GUILayout.Width(55));
            _settingFilter = MenuTextField("cfgSettingFilter", _settingFilter, GUILayout.ExpandWidth(true));
            var advancedCount = p.Entries.Count(e => e.Advanced);
            if (advancedCount > 0)
                _showAdvanced = GUILayout.Toggle(_showAdvanced, $" Show advanced ({advancedCount})", GUILayout.Width(170));
            GUILayout.EndHorizontal();
            GUILayout.Space(4);

            var terms = _settingFilter.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var visible = p.Entries
                .Where(e => _showAdvanced || !e.Advanced)
                .Where(e => terms.All(t =>
                    e.DisplayName.ToLowerInvariant().Contains(t) ||
                    e.Section.ToLowerInvariant().Contains(t) ||
                    (e.Entry.Description?.Description ?? "").ToLowerInvariant().Contains(t)))
                .OrderBy(e => e.Section, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(e => e.Order)
                .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _configScroll = GUILayout.BeginScrollView(_configScroll);
            string section = null;
            foreach (var e in visible)
            {
                if (e.Section != section)
                {
                    section = e.Section;
                    GUILayout.Space(section == visible[0].Section ? 0 : 8);
                    GUILayout.Label(section, _sectionHeader);
                }
                DrawConfigEntry(e);
            }
            if (visible.Count == 0) GUILayout.Label("No settings match.", _meta);
            GUILayout.EndScrollView();
        }

        private void DrawConfigEntry(SettingRow ce)
        {
            var e = ce.Entry;
            var locked = ce.ReadOnly;   // read once so layout and repaint agree within a frame
            var synced = ce.Synced;

            GUILayout.BeginHorizontal(_row);

            GUILayout.BeginVertical(GUILayout.Width(Mathf.Max(220, _rect.width * 0.28f)));
            var badge = locked && synced ? "  <color=#ffb36b>[locked by server]</color>"
                      : locked ? "  <color=#9aa4ad>(read-only)</color>"
                      : synced ? $"  <color=#7fc8ff>[{ce.SyncLabel}]</color>"
                      : "";
            GUILayout.Label(ce.DisplayName + badge, _entryName);
            var description = e.Description?.Description;
            if (!string.IsNullOrEmpty(description)) GUILayout.Label(description, _meta);
            GUILayout.EndVertical();

            GUILayout.Space(12);

            GUILayout.BeginVertical();
            GUI.enabled = !locked;
            try { DrawEditor(e); }
            catch (Exception ex) { GUILayout.Label($"Can't edit this value here: {ex.Message}", _error); }
            GUI.enabled = true;
            if (_editErrors.TryGetValue(e, out var err)) GUILayout.Label(err, _error);
            GUILayout.Label("Default: " + Serialize(e, e.DefaultValue), _meta);
            GUILayout.EndVertical();

            GUI.enabled = !locked && !Equals(e.BoxedValue, e.DefaultValue);
            if (GUILayout.Button("Reset", GUILayout.Width(64), GUILayout.Height(26)))
            {
                _editBuffers.Remove(e);
                SetValue(e, e.DefaultValue);
            }
            GUI.enabled = true;

            GUILayout.EndHorizontal();
        }

        // ---------------------------------------------------------------- editors

        private void DrawEditor(ConfigEntryBase e)
        {
            var type = e.SettingType;
            var acceptable = e.Description?.AcceptableValues;
            var acceptableDef = acceptable != null && acceptable.GetType().IsGenericType
                ? acceptable.GetType().GetGenericTypeDefinition()
                : null;

            if (type == typeof(bool))
            {
                var value = (bool)e.BoxedValue;
                var next = GUILayout.Toggle(value, value ? " On" : " Off", GUILayout.Height(24));
                if (next != value) SetValue(e, next);
                return;
            }

            if (acceptableDef == typeof(AcceptableValueList<>))
            {
                var values = ((Array)acceptable.GetType().GetProperty("AcceptableValues").GetValue(acceptable, null)).Cast<object>().ToArray();
                DrawChoice(e, values);
                return;
            }

            // Small enums cycle; huge ones like KeyCode are typed (e.g. "F5").
            if (type.IsEnum && !type.IsDefined(typeof(FlagsAttribute), false) && Enum.GetValues(type).Length <= 12)
            {
                DrawChoice(e, Enum.GetValues(type).Cast<object>().Distinct().ToArray());
                return;
            }

            if (type == typeof(Color))
            {
                GUILayout.BeginHorizontal();
                var swatch = GUILayoutUtility.GetRect(24, 24, GUILayout.Width(24), GUILayout.Height(24));
                var previous = GUI.color;
                GUI.color = (Color)e.BoxedValue;
                GUI.DrawTexture(swatch, Texture2D.whiteTexture);
                GUI.color = previous;
                GUILayout.Space(6);
                DrawTextEditor(e, null);
                GUILayout.EndHorizontal();
                return;
            }

            if (acceptableDef == typeof(AcceptableValueRange<>) && IsNumeric(type))
            {
                var t = acceptable.GetType();
                var min = Convert.ToDouble(t.GetProperty("MinValue").GetValue(acceptable, null));
                var max = Convert.ToDouble(t.GetProperty("MaxValue").GetValue(acceptable, null));
                DrawRange(e, min, max);
                return;
            }

            DrawTextEditor(e, null);
        }

        private void DrawChoice(ConfigEntryBase e, object[] values)
        {
            var index = Array.FindIndex(values, v => Equals(v, e.BoxedValue));
            var labels = values.Select(v => Serialize(e, v)).ToArray();

            if (values.Length <= 4 && labels.Sum(l => l.Length) <= 36)
            {
                var next = GUILayout.Toolbar(index, labels, GUILayout.Height(24));
                if (next != index && next >= 0) SetValue(e, values[next]);
                return;
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("◀", GUILayout.Width(30), GUILayout.Height(24)))
                SetValue(e, values[(index - 1 + values.Length) % values.Length]);
            GUILayout.Label(index >= 0 ? labels[index] : Serialize(e, e.BoxedValue), _choiceLabel, GUILayout.Height(24), GUILayout.MinWidth(120));
            if (GUILayout.Button("▶", GUILayout.Width(30), GUILayout.Height(24)))
                SetValue(e, values[(index + 1) % values.Length]);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        private void DrawRange(ConfigEntryBase e, double min, double max)
        {
            var current = Convert.ToDouble(e.BoxedValue);
            GUILayout.BeginHorizontal();
            var slid = (double)GUILayout.HorizontalSlider((float)current, (float)min, (float)max, GUILayout.MinWidth(140), GUILayout.ExpandWidth(true));
            GUILayout.Space(8);
            DrawTextEditor(e, 90);
            GUILayout.EndHorizontal();

            if (Math.Abs(slid - current) < 1e-9) return;
            var range = max - min;
            var decimals = range >= 100 ? 0 : range >= 10 ? 1 : range >= 1 ? 2 : 3;
            var rounded = IsIntegral(e.SettingType) ? Math.Round(slid) : Math.Round(slid, decimals);
            _editBuffers.Remove(e);
            SetValue(e, Convert.ChangeType(rounded, e.SettingType));
        }

        /// <summary>Text box using BepInEx's own (de)serialisation; applies on Enter or the Apply button.</summary>
        private void DrawTextEditor(ConfigEntryBase e, float? width)
        {
            var current = Serialize(e, e.BoxedValue);
            var text = _editBuffers.TryGetValue(e, out var buffered) ? buffered : current;
            var controlName = "cfg_" + e.GetHashCode();

            GUILayout.BeginHorizontal();
            GUI.SetNextControlName(controlName);
            var edited = width.HasValue
                ? MenuTextField(controlName, text, GUILayout.Width(width.Value), GUILayout.Height(24))
                : MenuTextField(controlName, text, GUILayout.MinWidth(160), GUILayout.ExpandWidth(true), GUILayout.Height(24));
            if (edited != text)
            {
                if (edited == current) _editBuffers.Remove(e);
                else _editBuffers[e] = edited;
            }

            var dirty = _editBuffers.ContainsKey(e);
            if (dirty && !width.HasValue)
            {
                if (GUILayout.Button("Apply", GUILayout.Width(60), GUILayout.Height(24))) ApplyText(e);
                if (GUILayout.Button("✕", GUILayout.Width(28), GUILayout.Height(24)))
                {
                    _editBuffers.Remove(e);
                    _editErrors.Remove(e);
                    GUI.FocusControl(null);
                }
            }
            GUILayout.EndHorizontal();

            var ev = Event.current;
            if (dirty && ev.type == EventType.KeyDown &&
                (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter) &&
                GUI.GetNameOfFocusedControl() == controlName)
            {
                ApplyText(e);
                ev.Use();
            }
        }

        private void ApplyText(ConfigEntryBase e)
        {
            if (!_editBuffers.TryGetValue(e, out var text)) return;
            object value;
            try
            {
                value = TomlTypeConverter.ConvertToValue(text, e.SettingType);
            }
            catch (Exception)
            {
                _editErrors[e] = $"\"{text}\" isn't a valid {FriendlyType(e.SettingType)}.";
                return;
            }

            var acceptable = e.Description?.AcceptableValues;
            if (acceptable != null && !acceptable.IsValid(value))
            {
                _editErrors[e] = "Not allowed. " + acceptable.ToDescriptionString().Replace("# ", "").Trim();
                return;
            }

            _editBuffers.Remove(e);
            SetValue(e, value);
            GUI.FocusControl(null);
        }

        private void SetValue(ConfigEntryBase e, object value)
        {
            _editErrors.Remove(e);
            try
            {
                e.BoxedValue = value; // runs the mod's SettingChanged handlers
                if (!e.ConfigFile.SaveOnConfigSet) e.ConfigFile.Save();
            }
            catch (Exception ex)
            {
                _editErrors[e] = $"The mod rejected this value: {ex.Message}";
                Plugin.Log.LogWarning($"Setting {e.Definition} failed: {ex}");
            }
        }

        private static string Serialize(ConfigEntryBase e, object value)
        {
            try { return TomlTypeConverter.ConvertToString(value, e.SettingType); }
            catch (Exception) { return value?.ToString() ?? ""; }
        }

        private static bool IsIntegral(Type t) =>
            t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) ||
            t == typeof(uint) || t == typeof(ulong) || t == typeof(ushort) || t == typeof(sbyte);

        private static bool IsNumeric(Type t) =>
            IsIntegral(t) || t == typeof(float) || t == typeof(double) || t == typeof(decimal);

        private static string FriendlyType(Type t) =>
            t == typeof(int) || t == typeof(long) ? "whole number"
            : t == typeof(float) || t == typeof(double) ? "number"
            : t.IsEnum && Enum.GetNames(t).Length <= 12 ? $"option ({string.Join(", ", Enum.GetNames(t))})"
            : t.IsEnum ? $"{t.Name} name"
            : t.Name;
    }
}
