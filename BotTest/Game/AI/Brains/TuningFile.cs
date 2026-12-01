using System.Text;

namespace BotTest.Game.AI.Brains
{
    internal static class TuningFile
    {
        internal static bool TryReadAssignment(string line, out string key, out string value)
        {
            int comment = line.IndexOf('#');
            if (comment >= 0)
                line = line[..comment];

            int separator = line.IndexOf('=');
            if (separator <= 0)
            {
                key = value = "";
                return false;
            }

            key = line[..separator].Trim();
            value = line[(separator + 1)..].Trim();
            return true;
        }

        internal static void Tidy(string? path, IReadOnlySet<string> legacy)
        {
            if (path == null || !File.Exists(path))
                return;
            // Every file's lines, regrouped: each section into its own file (a deck's into bot-tuning-<deck>.txt), the Search section
            // last in the shared file. (Lines under old keys, "HoldCost.<rule>", "<Brain>.HoldCost.<rule>", "<Brain>.Rule.<rule>" and
            // "<Brain>.<Kind>.<rule>" (renamed <Brain>.<rule>.<Kind>, 2026-12-01) or a number since moved to a section, are dropped.)
            static string KeyOf(string line) => line[..line.IndexOf('=')].Trim();
            static bool OldRuleKey(string key) => key.StartsWith("HoldCost.") ||
                System.Text.RegularExpressions.Regex.IsMatch(key, @"^\w+\.(HoldCost|Rule|FireChance|HardRule|BreakCost|FollowBonus)\.");
            var files = AllFiles(path).ToList();
            var entries = files.SelectMany(ReadShared)
                .Where(l => !l.TrimStart().StartsWith('#') && l.Contains('=') && !OldRuleKey(KeyOf(l)) &&
                            !l.TrimStart().StartsWith("HoldCosts.")) // the tier settings, gone since every rule has its own number
                .Select(l => l.Trim()).Where(l => !legacy.Contains(KeyOf(l)))
                .GroupBy(KeyOf).Select(g => g.Last())
                // A rule's weight as a tier word (older files) becomes that tier's number: every rule has its own score now.
                .Select(l => RuleKeys.IsWeight(KeyOf(l)) ? System.Text.RegularExpressions.Regex.Replace(l, @"=\s*(Light|Standard|Strong|Critical)\b",
                    m => "= " + HoldCosts.Number(HoldCosts.Resolve(m.Groups[1].Value)!.Value)) : l)
                .ToList();
            static bool IsRule(string line) => RuleKeys.Find(KeyOf(line)) != null;
            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in entries.GroupBy(l => PathFor(path, l[..l.IndexOf('.')].Trim())))
            {
                var text = new StringBuilder().Append(Header(file.Key == path));
                foreach (var group in file.GroupBy(l => l[..l.IndexOf('.')].Trim()).OrderBy(g => g.Key == "Search" ? 1 : 0).ThenBy(g => g.Key, StringComparer.Ordinal))
                {
                    text.AppendLine().AppendLine(group.Key == "Search" ? "# --- Search (how the bot thinks: line counts, timings, tree limits; not rules of play)" : $"# --- {group.Key}");
                    foreach (string line in group.OrderBy(l => IsRule(l) ? 1 : 0).ThenBy(l => l, StringComparer.Ordinal))
                        text.AppendLine(line);
                }
                File.WriteAllText(file.Key, text.ToString());
                written.Add(file.Key);
            }
            foreach (string stale in files.Where(f => !written.Contains(f) && f != path))
                File.Delete(stale);
        }

        private static string Header(bool shared) => shared
            ? "# Bot tuning: every weight, bonus, penalty and threshold the bot uses, one per line (Section.Name = value).\n" +
              "# Edit a value and restart the bot (or a DuelSim run). Card units: 1 = about one card's worth.\n" +
              "# This file: rules of play every deck shares (DeckBotBrain), the search's scoring, and how the search thinks (Search, at the end).\n" +
              "# Each deck's own numbers and rules are in bot-tuning-<deck>.txt next to this file.\n" +
              "# <Brain>.<rule>.FireChance: the chance a rule fires (1 always, 0 off). <Brain>.<rule>.HardRule: a hard rule's switch (1 on, 0 off).\n" +
              "# <Brain>.<rule>.BrainPick: the chance a rule that only picks the brain's own move fires (the search charges nothing for ignoring it).\n" +
              "# <Brain>.<rule>.BreakCost: what a search line pays for making a move the rule forbids. <Brain>.<rule>.FollowBonus: what a\n" +
              "# line pays for not making the move the rule wants (a bonus for following it). Card units; 0 = the rule counts nothing.\n" +
              "# A line deleted here comes back with its built-in value the next time the bot starts.\n"
            : "# One deck's own tuning: its numbers and its rules' chances and weights (card units; each rule its own number).\n" +
              "# The shared numbers are in bot-tuning.txt. Edit a value and restart the bot (or a DuelSim run).\n";

        // The deck brains (DeckBotBrain's subclasses): each one's section goes to its own file,
        // bot-tuning-<deck>.txt next to the shared one.
        private static readonly Lazy<HashSet<string>> DeckBrains = new(() =>
            typeof(Tuning).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(DeckBotBrain))).Select(t => t.Name).ToHashSet(StringComparer.Ordinal));

        /// <summary>The file a section's lines belong in: a deck brain's own file, else the shared one.</summary>
        private static string PathFor(string path, string section)
        {
            if (!DeckBrains.Value.Contains(section))
                return path;
            string deck = section.EndsWith("BotBrain") ? section[..^"BotBrain".Length] : section;
            return Path.Combine(Path.GetDirectoryName(path)!, $"bot-tuning-{deck}.txt");
        }

        /// <summary>The shared file and every deck file found next to it.</summary>
        private static IEnumerable<string> AllFiles(string? path)
        {
            if (path == null)
                yield break;
            if (File.Exists(path))
                yield return path;
            string? dir = Path.GetDirectoryName(path);
            if (dir != null && Directory.Exists(dir))
                foreach (string deckFile in Directory.GetFiles(dir, "bot-tuning-*.txt").OrderBy(p => p, StringComparer.Ordinal))
                    yield return deckFile;
        }

        internal static Dictionary<string, string> Read(string? path)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string file in AllFiles(path))
            foreach (string raw in ReadShared(file))
            {
                if (TuningFile.TryReadAssignment(raw, out string key, out string value))
                    values[key] = value;
            }
            return values;
        }

        private static IEnumerable<string> ReadShared(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
                lines.Add(line);
            return lines;
        }

        /// <summary>Load legacy tuning only when the caller explicitly selects it.</summary>
        internal static string? Find() =>
            Environment.GetEnvironmentVariable("DUELBOT_TUNING") is { Length: > 0 } path ? Path.GetFullPath(path) : null;

        // Adds the numbers the file doesn't list yet (all of them the first time), under a dated header. Two processes (DuelSim runs
        // side by side) may append at once: a named mutex keeps their lines apart.
        internal static void Append(string? path, List<string> missing)
        {
            if (missing.Count == 0 || path == null)
                return;
            try
            {
                using var mutex = new Mutex(false, "DuelBotTuningFile");
                bool held = mutex.WaitOne(TimeSpan.FromSeconds(5));
                try
                {
                    foreach (var file in missing.GroupBy(l => PathFor(path, l[..l.IndexOf('.')])))
                    {
                        var text = new StringBuilder();
                        if (!File.Exists(file.Key))
                            text.Append(Header(file.Key == path)).AppendLine();
                        else
                            text.AppendLine().AppendLine($"# added {DateTime.Now:yyyy-MM-dd HH:mm} (new in the code since the file was written)");
                        foreach (var group in file.GroupBy(l => l[..l.IndexOf('.')]).OrderBy(g => g.Key, StringComparer.Ordinal))
                        {
                            text.AppendLine($"# --- {group.Key}");
                            foreach (string line in group.OrderBy(l => l, StringComparer.Ordinal))
                                text.AppendLine(line);
                        }
                        File.AppendAllText(file.Key, text.ToString());
                    }
                }
                finally
                {
                    if (held)
                        mutex.ReleaseMutex();
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
