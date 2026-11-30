using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx.Logging;

namespace InGameModBrowser.Diagnostics
{
    /// <summary>One distinct problem: identical messages from the same place are counted, not repeated.</summary>
    public class LogGroup
    {
        public string Key;
        public LogLevel Level;
        public string Source;
        public string Title;       // first line of the message
        public string Text;        // full message incl. stack trace, from the first occurrence
        public string Mod;         // who we think is responsible
        public string Reason;      // why we think so
        public bool Certain;       // false when it's only a hint (e.g. a patched Valheim method)
        public int Count;
        public DateTime First, Last;
        public bool FromEarlier;   // read from LogOutput.log at startup, so no exact time

        public bool IsError => (Level & (LogLevel.Error | LogLevel.Fatal)) != 0;
    }

    /// <summary>
    /// Collects warnings and errors from every BepInEx log source (including Unity's log, which carries
    /// exceptions and their stack traces), groups duplicates, and works out which mod each one came from.
    /// Events can arrive from any thread; they're queued and processed on the main thread by <see cref="Pump"/>.
    /// </summary>
    public class LogCollector : ILogListener
    {
        public const string GameName = "Valheim / Unity";

        private const int MaxGroups = 500;
        private const int MaxQueued = 5000;
        private const int MaxTextLength = 6000;

        private struct Raw
        {
            public DateTime Time;
            public LogLevel Level;
            public string Source;
            public string Message;
            public bool Earlier;
        }

        private static readonly Regex Header = new Regex(@"^\[(Fatal|Error|Warning|Message|Info|Debug)\s*:\s*([^\]]*?)\s*\]\s?(.*)$");

        private readonly ConcurrentQueue<Raw> _queue = new ConcurrentQueue<Raw>();
        private readonly Dictionary<string, LogGroup> _groups = new Dictionary<string, LogGroup>();
        private readonly ModResolver _resolver = new ModResolver();
        private int _dropped;

        public int Revision { get; private set; }
        public int Dropped => _dropped;
        public IEnumerable<LogGroup> Groups => _groups.Values;
        public int ErrorCount { get; private set; }
        public int WarningCount { get; private set; }

        public void LogEvent(object sender, LogEventArgs e)
        {
            if ((e.Level & (LogLevel.Fatal | LogLevel.Error | LogLevel.Warning)) == 0) return;
            if (_queue.Count >= MaxQueued) { Interlocked.Increment(ref _dropped); return; }
            _queue.Enqueue(new Raw
            {
                Time = DateTime.Now,
                Level = e.Level,
                Source = e.Source?.SourceName ?? "?",
                Message = e.Data?.ToString() ?? "",
            });
        }

        public void Dispose() { }

        // ---------------------------------------------------------------- before we started listening

        /// <summary>Logged right after the listener is attached; everything above it in LogOutput.log predates us.</summary>
        public const string CaptureMarker = "Log capture started";

        private const int MaxEarlierAttempts = 15;
        private static readonly TimeSpan EarlierRetry = TimeSpan.FromSeconds(2);

        private string _earlierPath;
        private int _earlierAttempts;
        private DateTime _nextEarlierAttempt;
        private readonly HashSet<string> _loaderErrors = new HashSet<string>();

        /// <summary>
        /// BepInEx's own record of plugins it refused to load (missing dependencies, incompatibilities).
        /// These happen before we load, and this list doesn't depend on the disk log being flushed.
        /// </summary>
        public void AddLoaderErrors(IEnumerable<string> errors)
        {
            foreach (var e in errors)
            {
                if (string.IsNullOrEmpty(e) || !_loaderErrors.Add(e.Trim())) continue;
                _queue.Enqueue(new Raw { Level = LogLevel.Error, Source = "BepInEx", Message = e.Trim(), Earlier = true });
            }
        }

        /// <summary>
        /// Picks up warnings/errors written to LogOutput.log this session before we started listening.
        /// BepInEx buffers the file, so lines logged just before us may not be on disk yet: retry until our
        /// marker line appears, then take everything above it.
        /// </summary>
        public void LoadEarlier(string logPath)
        {
            _earlierPath = logPath;
            _earlierAttempts = 0;
            _nextEarlierAttempt = DateTime.UtcNow;
        }

        private void TryLoadEarlier()
        {
            if (_earlierPath == null || DateTime.UtcNow < _nextEarlierAttempt) return;
            _nextEarlierAttempt = DateTime.UtcNow + EarlierRetry;

            if (++_earlierAttempts > MaxEarlierAttempts || !File.Exists(_earlierPath))
            {
                _earlierPath = null;
                return;
            }

            string[] lines;
            try
            {
                using (var fs = new FileStream(_earlierPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs))
                    lines = sr.ReadToEnd().Replace("\r\n", "\n").Split('\n');
            }
            catch (IOException) { return; }

            var marker = Array.FindIndex(lines, l => l.EndsWith(CaptureMarker, StringComparison.Ordinal));
            if (marker < 0) return; // not flushed yet; try again shortly

            _earlierPath = null;
            foreach (var entry in ParseLog(lines.Take(marker)))
            {
                // Already added from BepInEx's in-memory list.
                if (entry.Source == "BepInEx" && _loaderErrors.Contains(entry.Message.Trim())) continue;
                _queue.Enqueue(entry);
            }
        }

        private static IEnumerable<Raw> ParseLog(IEnumerable<string> lines)
        {
            Raw? current = null;
            var body = new StringBuilder();
            foreach (var line in lines)
            {
                var m = Header.Match(line);
                if (m.Success)
                {
                    if (current.HasValue) yield return Finish(current.Value, body);
                    body.Clear().Append(m.Groups[3].Value);
                    current = new Raw
                    {
                        Level = (LogLevel)Enum.Parse(typeof(LogLevel), m.Groups[1].Value),
                        Source = m.Groups[2].Value,
                        Earlier = true,
                    };
                }
                else if (current.HasValue)
                {
                    body.Append('\n').Append(line);
                }
            }
            if (current.HasValue) yield return Finish(current.Value, body);
        }

        private static Raw Finish(Raw r, StringBuilder body)
        {
            r.Message = body.ToString().TrimEnd();
            return r;
        }

        /// <summary>Processes queued events; call once per frame.</summary>
        public void Pump(int budget = 300)
        {
            TryLoadEarlier();
            while (budget-- > 0 && _queue.TryDequeue(out var raw))
            {
                if ((raw.Level & (LogLevel.Fatal | LogLevel.Error | LogLevel.Warning)) == 0) continue;
                Add(raw);
            }
        }

        public void Clear()
        {
            _groups.Clear();
            ErrorCount = WarningCount = 0;
            Interlocked.Exchange(ref _dropped, 0);
            Revision++;
        }

        private void Add(Raw raw)
        {
            var message = raw.Message ?? "";
            var title = FirstLine(message);
            var key = $"{raw.Source}|{Regex.Replace(title, @"\d+", "#")}|{TopFrames(message, 3)}";

            if (raw.Level.HasFlag(LogLevel.Warning) && (raw.Level & (LogLevel.Error | LogLevel.Fatal)) == 0) WarningCount++;
            else ErrorCount++;

            if (_groups.TryGetValue(key, out var g))
            {
                g.Count++;
                if (!raw.Earlier) g.Last = raw.Time;
                Revision++;
                return;
            }

            if (_groups.Count >= MaxGroups)
            {
                var oldest = _groups.Values.OrderBy(x => x.Last).First();
                _groups.Remove(oldest.Key);
            }

            var who = _resolver.Resolve(raw.Source, message);
            _groups[key] = new LogGroup
            {
                Key = key,
                Level = raw.Level,
                Source = raw.Source,
                Title = title.Length > 300 ? title.Substring(0, 299) + "…" : title,
                Text = message.Length > MaxTextLength ? message.Substring(0, MaxTextLength) + "\n…" : message,
                Mod = who.Mod,
                Reason = who.Reason,
                Certain = who.Certain,
                Count = 1,
                First = raw.Time,
                Last = raw.Time,
                FromEarlier = raw.Earlier,
            };
            Revision++;
        }

        private static string FirstLine(string s)
        {
            foreach (var line in s.Split('\n'))
                if (line.Trim().Length > 0) return line.Trim();
            return "(empty message)";
        }

        private static string TopFrames(string s, int n) =>
            string.Join("|", s.Split('\n').Select(l => l.Trim()).Where(ModResolver.IsFrame).Take(n));
    }
}
