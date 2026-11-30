using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;

namespace InGameModBrowser.Diagnostics
{
    /// <summary>Works out which mod a log message belongs to.</summary>
    public class ModResolver
    {
        public struct Result
        {
            public string Mod;
            public string Reason;
            public bool Certain;
        }

        // A stack frame in any of the formats that reach the log:
        //   .NET:   "  at Ns.Type.Method (args) [0x0] in <...>:0"
        //   Unity:  "Ns.Type.Method (args) (at <...>:0)"     Debug.Log traces: "Ns.Type:Method(args)"
        //   Mono wrappers: "(wrapper dynamic-method) Player.DMD<Player::Update>(Player)"
        // The type is matched segment by segment so "..ctor", "Bar`1[T]" and "<Init>d__5" split correctly.
        private static readonly Regex Frame = new Regex(
            @"^\s*(?:at\s+)?(?:\(wrapper[^)]*\)\s*)?(?<type>(?:[\w\+`]|<[^>()]*>)+(?:\[[^\]]*\])?(?:\.(?:[\w\+`]|<[^>()]*>)+(?:\[[^\]]*\])?)*)[\.:](?<method>\.c?ctor|(?:[\w`\|]|<[^>()]*>)+)\s*(?:\[[^\]]*\])?\s*\(");
        private static readonly Regex Dmd = new Regex(@"DMD<(?:DMD<)?(?<type>[\w\.\+]+)::(?<method>[\w]+)>");
        private static readonly Regex LoaderPluginName = new Regex(@"\[(?<name>[^\]]+?) \d+(?:\.\d+)*\]");

        private Dictionary<string, string> _types = new Dictionary<string, string>();
        private Dictionary<string, string> _namespaces = new Dictionary<string, string>();          // null value = shared by several mods
        private Dictionary<string, string> _sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private int _indexedAssemblies = -1;
        private int _indexedPlugins = -1;

        public static bool IsFrame(string line) => Frame.IsMatch(line) || line.Contains("DMD<");

        public Result Resolve(string source, string message)
        {
            EnsureIndex();

            // 1. The mod logged it itself (its ManualLogSource is usually named after the plugin).
            if (source != null && _sources.TryGetValue(source, out var bySource))
                return new Result { Mod = bySource, Reason = "logged by the mod", Certain = true };

            // 2. BepInEx's loader names the plugin: "Could not load [Name 1.2.3] because ..."
            if (source != null && source.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase))
            {
                var m = LoaderPluginName.Match(message);
                if (m.Success)
                    return new Result { Mod = m.Groups["name"].Value, Reason = LoaderReason(message), Certain = true };
            }

            // 3. Mod code anywhere in the stack trace.
            foreach (var line in message.Split('\n'))
            {
                var f = Frame.Match(line);
                if (!f.Success) continue;
                var type = f.Groups["type"].Value;
                var mod = LookupType(type);
                if (mod != null)
                    return new Result { Mod = mod, Reason = $"its code is in the stack trace ({Shorten(type)}.{f.Groups["method"].Value})", Certain = true };
            }

            // 4. Crashed inside a Valheim method that mods patch: name the patchers.
            foreach (Match d in Dmd.Matches(message))
            {
                var owners = PatchOwners(d.Groups["type"].Value, d.Groups["method"].Value);
                if (owners.Count > 0)
                    return new Result
                    {
                        Mod = string.Join(", ", owners),
                        Reason = $"crashed inside Valheim's {d.Groups["type"].Value}.{d.Groups["method"].Value}, which these mods patch",
                        Certain = false,
                    };
            }

            return new Result
            {
                Mod = LogCollector.GameName,
                Reason = source == "Unity Log" ? "no mod code in the stack trace" : $"logged by \"{source}\"",
                Certain = false,
            };
        }

        private static readonly Regex Incompatible = new Regex(@"incompatible with:?\s*(?<list>.+)$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        private static readonly Regex Missing = new Regex(@"missing dependencies:?\s*(?<list>.+)$", RegexOptions.IgnoreCase | RegexOptions.Multiline);

        // "Could not load [X 1.0] (guid) because it is incompatible with: a.b, c.d" → readable reason with mod names.
        private string LoaderReason(string message)
        {
            var m = Incompatible.Match(message);
            if (m.Success)
                return $"BepInEx didn't load it: it is marked incompatible with {Names(m.Groups["list"].Value)}. Remove one of the two.";
            m = Missing.Match(message);
            if (m.Success)
                return $"BepInEx didn't load it: missing dependencies {Names(m.Groups["list"].Value)}. Install them or remove this mod.";
            if (message.IndexOf("Could not load", StringComparison.OrdinalIgnoreCase) >= 0)
                return "BepInEx didn't load it (see details)";
            return "named in BepInEx's loader message";
        }

        private string Names(string list) =>
            string.Join(", ", list.Split(',').Select(s => s.Trim().TrimEnd('.')).Where(s => s.Length > 0)
                .Select(g => _sources.TryGetValue(g, out var n) && n != g ? $"{n} ({g})" : g));

        private string LookupType(string typeName)
        {
            var name = typeName.Replace('/', '+');
            var tick = name.IndexOf('`');
            if (_types.TryGetValue(name, out var mod)) return mod;
            if (tick > 0 && _types.TryGetValue(name.Substring(0, tick), out mod)) return mod;

            // Fall back to the namespace (handles compiler-generated and wrapper names we can't match exactly).
            var ns = name;
            while (true)
            {
                var dot = ns.LastIndexOf('.');
                if (dot <= 0) return null;
                ns = ns.Substring(0, dot);
                if (_namespaces.TryGetValue(ns, out mod)) return mod; // may be null when ambiguous
            }
        }

        private List<string> PatchOwners(string typeName, string methodName)
        {
            try
            {
                var type = AccessTools.TypeByName(typeName);
                if (type == null) return new List<string>();
                var owners = new HashSet<string>();
                foreach (var method in AccessTools.GetDeclaredMethods(type).Where(m => m.Name == methodName))
                {
                    var info = Harmony.GetPatchInfo(method);
                    if (info == null) continue;
                    foreach (var owner in info.Owners)
                        owners.Add(_sources.TryGetValue(owner, out var name) ? name : owner);
                }
                owners.Remove(Plugin.Guid);
                owners.Remove(Plugin.DisplayName);
                return owners.OrderBy(o => o).ToList();
            }
            catch (Exception)
            {
                return new List<string>();
            }
        }

        // ---------------------------------------------------------------- index

        private void EnsureIndex()
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            var plugins = Chainloader.PluginInfos.Count;
            if (assemblies.Length == _indexedAssemblies && plugins == _indexedPlugins) return;
            _indexedAssemblies = assemblies.Length;
            _indexedPlugins = plugins;

            var byAssembly = new Dictionary<Assembly, string>();
            var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var info in Chainloader.PluginInfos.Values)
            {
                var name = info.Metadata.Name;
                sources[name] = name;
                sources[info.Metadata.GUID] = name;
                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                if (asm != null && !byAssembly.ContainsKey(asm)) byAssembly[asm] = name;
            }

            // Libraries in plugins/ or patchers/ that aren't plugins themselves (e.g. YamlDotNet, sync libraries).
            var roots = new[] { Paths.PluginPath, Paths.PatcherPluginPath }
                .Where(p => !string.IsNullOrEmpty(p)).Select(p => Path.GetFullPath(p).TrimEnd('\\', '/') + Path.DirectorySeparatorChar).ToArray();
            foreach (var asm in assemblies)
            {
                if (byAssembly.ContainsKey(asm) || asm.IsDynamic) continue;
                string location;
                try { location = asm.Location; } catch (Exception) { continue; }
                if (string.IsNullOrEmpty(location)) continue;
                var full = Path.GetFullPath(location);
                var root = roots.FirstOrDefault(r => full.StartsWith(r, StringComparison.OrdinalIgnoreCase));
                if (root == null) continue;
                var relative = full.Substring(root.Length);
                var folder = relative.Contains(Path.DirectorySeparatorChar) ? relative.Substring(0, relative.IndexOf(Path.DirectorySeparatorChar)) : null;
                byAssembly[asm] = PrettyPackage(folder) ?? Path.GetFileNameWithoutExtension(full);
            }

            var types = new Dictionary<string, string>();
            var namespaces = new Dictionary<string, string>();
            foreach (var pair in byAssembly)
            {
                foreach (var t in SafeTypes(pair.Key))
                {
                    if (t.FullName != null) types[t.FullName] = pair.Value;
                    var ns = t.Namespace;
                    if (string.IsNullOrEmpty(ns)) continue;
                    if (namespaces.TryGetValue(ns, out var existing) && existing != pair.Value) namespaces[ns] = null;
                    else namespaces[ns] = pair.Value;
                }
            }

            _types = types;
            _namespaces = namespaces;
            _sources = sources;
        }

        private static IEnumerable<Type> SafeTypes(Assembly asm)
        {
            try { return asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); }
            catch (Exception) { return Array.Empty<Type>(); }
        }

        private static string PrettyPackage(string folder)
        {
            if (folder == null) return null;
            var dash = folder.IndexOf('-');
            return dash > 0 ? folder.Substring(dash + 1).Replace('_', ' ') : folder;
        }

        private static string Shorten(string type)
        {
            var parts = type.Split('.');
            return parts.Length <= 2 ? type : string.Join(".", parts.Skip(parts.Length - 2));
        }
    }
}
