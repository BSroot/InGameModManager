using System;
using System.Text.RegularExpressions;

namespace InGameModBrowser.Nexus
{
    /// <summary>
    /// A link from the "Mod Manager Download" button on nexusmods.com, for example
    /// <c>nxm://valheim/mods/1234/files/5678?key=abc&amp;expires=1700000000&amp;user_id=42</c>.
    /// The key and expiry let a non-Premium account get a download link for that one file.
    /// </summary>
    public class NxmLink
    {
        private static readonly Regex Pattern = new Regex(
            @"^nxm://(?<game>[^/]+)/mods/(?<mod>\d+)/files/(?<file>\d+)/?(?:\?(?<query>.*))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public string Game;
        public int ModId, FileId;
        public string Key;
        public long Expires;   // unix seconds, 0 when absent
        public string UserId;

        public bool IsForValheim => string.Equals(Game, NexusClient.GameDomain, StringComparison.OrdinalIgnoreCase);
        public bool Expired => Expires > 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() > Expires;

        /// <summary>Parses a link. Accepts the surrounding quotes and spaces the Windows handler writes.</summary>
        public static NxmLink Parse(string text)
        {
            if (text == null) return null;
            var m = Pattern.Match(text.Trim().Trim('"').Trim());
            if (!m.Success) return null;
            if (!int.TryParse(m.Groups["mod"].Value, out var mod) || !int.TryParse(m.Groups["file"].Value, out var file)) return null;

            var link = new NxmLink { Game = m.Groups["game"].Value, ModId = mod, FileId = file };
            foreach (var part in m.Groups["query"].Value.Split('&'))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) continue;
                var name = part.Substring(0, eq);
                var value = Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
                switch (name.ToLowerInvariant())
                {
                    case "key": link.Key = value; break;
                    case "expires": long.TryParse(value, out link.Expires); break;
                    case "user_id": link.UserId = value; break;
                }
            }
            return link;
        }

        public override string ToString() => $"nxm://{Game}/mods/{ModId}/files/{FileId}";
    }
}
