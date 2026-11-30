using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace InGameModBrowser.UI
{
    /// <summary>
    /// Converts README markdown into IMGUI rich text. Deliberately simple: headings, bold, bullets and
    /// links are kept; images, HTML and code fences are dropped. Tags are only emitted in balanced pairs
    /// within a line, because unbalanced rich-text tags make IMGUI print them literally.
    /// </summary>
    public static class MarkdownText
    {
        public const int MaxLength = 8000;

        private static readonly Regex Html = new Regex(@"<[^>\n]+>");
        private static readonly Regex Image = new Regex(@"!\[[^\]]*\]\([^)]*\)");
        private static readonly Regex Link = new Regex(@"\[([^\]]+)\]\([^)]*\)");
        private static readonly Regex Heading = new Regex(@"^(#{1,6})\s*(.+?)\s*#*\s*$");
        private static readonly Regex Bullet = new Regex(@"^(\s*)[\*\-\+]\s+");
        private static readonly Regex Numbered = new Regex(@"^(\s*)(\d+)[\.\)]\s+");
        private static readonly Regex Bold = new Regex(@"(\*\*|__)(?=\S)(.+?)(?<=\S)\1");
        private static readonly Regex Code = new Regex(@"`([^`]+)`");
        private static readonly Regex Rule = new Regex(@"^\s*([-*_]\s*){3,}$");
        private static readonly Regex TableDivider = new Regex(@"^\s*\|?\s*:?-{2,}");

        public static string ToRichText(string markdown, out bool truncated)
        {
            truncated = false;
            var sb = new StringBuilder();
            var inFence = false;
            var blankRun = 0;

            foreach (var raw in (markdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                if (raw.TrimStart().StartsWith("```")) { inFence = !inFence; continue; }

                string line;
                if (inFence)
                {
                    line = "    " + Escape(raw);
                }
                else
                {
                    if (Rule.IsMatch(raw) || TableDivider.IsMatch(raw)) continue;

                    var quote = raw.TrimStart().StartsWith(">");
                    var text = quote ? raw.TrimStart().TrimStart('>').TrimStart() : raw;
                    text = Html.Replace(text, "");
                    text = Image.Replace(text, "");
                    text = Escape(text);
                    text = Link.Replace(text, "<color=#8fd3ff>$1</color>");
                    text = Code.Replace(text, "<color=#d7e9a8>$1</color>");
                    text = Bold.Replace(text, "<b>$2</b>");

                    var h = Heading.Match(text);
                    if (h.Success)
                    {
                        var size = h.Groups[1].Length <= 1 ? 19 : h.Groups[1].Length == 2 ? 17 : 15;
                        line = $"<size={size}><b>{h.Groups[2].Value}</b></size>";
                    }
                    else
                    {
                        text = Bullet.Replace(text, m => m.Groups[1].Value + "  •  ");
                        text = Numbered.Replace(text, m => $"{m.Groups[1].Value}  {m.Groups[2].Value}.  ");
                        if (text.TrimStart().StartsWith("|"))
                            text = string.Join("   ", text.Split('|').Select(c => c.Trim()).Where(c => c.Length > 0));
                        line = text.TrimEnd();
                        if (quote && line.Length > 0) line = $"<i>{line}</i>";
                    }
                }

                if (line.Trim().Length == 0)
                {
                    if (++blankRun > 1 || sb.Length == 0) continue;
                }
                else
                {
                    blankRun = 0;
                }

                if (sb.Length + line.Length > MaxLength)
                {
                    truncated = true;
                    break;
                }
                sb.Append(line).Append('\n');
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>Neutralises characters IMGUI would read as rich-text tags.</summary>
        private static string Escape(string s) =>
            s.Replace("<", "‹").Replace(">", "›").Replace("&lt;", "‹").Replace("&gt;", "›").Replace("&amp;", "&");
    }
}
