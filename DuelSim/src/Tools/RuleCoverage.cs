using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using DuelSim.Data;
using DuelSim.Match;
using BotTest.Decks;

namespace DuelSim.Tools;

/// <summary>
/// DuelSim rule-coverage [deck ...] [--logs DIR]: every card with an effect in each deck list (main and Extra Deck) and the
/// brain source files that mention it (its CardId constant or its id). "NO RULE": nothing mentions it, so the brain only
/// plays it by its defaults. With --logs, from the duel logs' compact .jsonl files under DIR: how often our side was
/// offered the card's activation (main phase or chain) and how often it used it; "NEVER USED": offered at least once, used
/// never (Stardust Dragon's negate, 2026-12-04: mentioned everywhere, but only as THEIR card). User, 2026-12-04: every
/// card needs logic for its use.
/// </summary>
internal static class RuleCoverage
{
    // The review files next to the duel logs (not duel logs themselves).
    private static readonly HashSet<string> ReviewFiles = new(StringComparer.OrdinalIgnoreCase)
        { "comments.jsonl", "replay-issues.jsonl", "close-calls.jsonl", "stale-boards.jsonl", "missing-cards.jsonl" };

    public static int Run(string[] args, SimPaths paths, TextWriter console)
    {
        var cards = CardStore.Load(paths.CardDbs);
        var scripts = new ScriptStore(paths.Scripts, paths.CustomScripts);
        string ai = Path.GetFullPath(Path.Combine(paths.Root, "..", "BotTest", "Game", "AI"));
        if (!Directory.Exists(ai))
        {
            console.WriteLine($"brain source not found at {ai}");
            return 1;
        }
        var sources = Directory.GetFiles(ai, "*.cs", SearchOption.AllDirectories)
            .Where(f => !string.Equals(Path.GetFileName(f), "CardId.cs", StringComparison.OrdinalIgnoreCase))
            .Select(f => (File: Path.GetRelativePath(ai, f).Replace('\\', '/'), Text: File.ReadAllText(f))).ToList();
        // The CardId constants, by value (official and Omega's pre-errata ids alike).
        var constants = typeof(BotTest.Game.AI.CardId).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(int))
            .GroupBy(f => (int)f.GetRawConstantValue()!)
            .ToDictionary(g => g.Key, g => g.Select(f => f.Name).ToList());

        int at = Array.IndexOf(args, "--logs");
        string? logs = at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        var decks = args.Skip(1).Where((a, i) => !a.StartsWith("--") && !(at >= 0 && i + 1 == at + 1)).ToList();
        if (decks.Count == 0)
            decks = DeckCatalog.Definitions.Where(d => d.FormatId == "MasterDuel").Select(d => d.DeckId).ToList();

        var files = logs == null ? new List<string>() : Directory.GetFiles(logs, "*.jsonl", SearchOption.AllDirectories)
            .Where(f => !ReviewFiles.Contains(Path.GetFileName(f))).ToList();
        if (logs != null)
            console.WriteLine($"duel logs: {files.Count} side file(s) under {logs}");

        foreach (string deck in decks)
        {
            var definition = MatchRunner.FindDeck("MasterDuel", deck);
            if (definition == null)
            {
                console.WriteLine($"=== {deck}: no such deck ===");
                continue;
            }
            var list = DeckCode.Decode(deck, definition.Factory().DeckHash, cards, scripts);
            var rows = new List<(string Flag, string Line)>();
            var usage = logs == null ? null : ReadUsage(files, list.Main.Concat(list.Extra).Distinct().Select(id => cards.Get(id)?.Name).OfType<string>().ToList());
            foreach (int id in list.Main.Concat(list.Extra).Distinct())
            {
                if (cards.Get(id) is not { } card)
                    continue;
                bool monster = (card.Type & 0x1) != 0;
                bool effect = !monster || (card.Type & 0x20) != 0;
                if (!effect || (card.Type & 0x4000) != 0)
                    continue;
                var names = new List<string>();
                foreach (int code in new[] { id, card.Alias }.Where(c => c > 0))
                    if (constants.TryGetValue(code, out var n))
                        names.AddRange(n);
                var mentions = sources.Where(s => names.Any(n => Regex.IsMatch(s.Text, $@"\b{n}\b")) || s.Text.Contains(id.ToString()))
                    .Select(s => s.File).ToList();
                string used = "";
                string flag = mentions.Count == 0 ? "NO RULE" : "";
                if (usage != null && usage.TryGetValue(card.Name, out var u))
                {
                    used = $"offered {u.Offered}, used {u.Used}";
                    if (u.Offered >= 1 && u.Used == 0 && flag == "")
                        flag = "NEVER USED";
                }
                string where = mentions.Count == 0 ? "-" : $"{mentions.Count} file(s): {string.Join(", ", mentions.Take(4))}{(mentions.Count > 4 ? ", ..." : "")}";
                rows.Add((flag, $"{flag,-10} {card.Name,-42} {used,-24} {where}"));
            }
            console.WriteLine($"=== {deck} ({rows.Count} cards with effects) ===");
            foreach (var row in rows.OrderBy(r => r.Flag == "NO RULE" ? 0 : r.Flag == "NEVER USED" ? 1 : 2))
                console.WriteLine(row.Line);
        }
        return 0;
    }

    /// <summary>
    /// For each card name: the decisions where our side was offered its activation (the idle "Activate:" list or a chain
    /// window) and those where it took it.
    /// </summary>
    private static Dictionary<string, (int Offered, int Used)> ReadUsage(List<string> files, List<string> names)
    {
        var result = names.Distinct().ToDictionary(n => n, _ => (Offered: 0, Used: 0));
        foreach (string file in files)
            foreach (string line in File.ReadLines(file))
            {
                if (!line.Contains("\"t\":\"D\""))
                    continue;
                string options, chosen;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    options = doc.RootElement.TryGetProperty("o", out var o) ? o.GetString() ?? "" : "";
                    chosen = doc.RootElement.TryGetProperty("c", out var c) ? c.GetString() ?? "" : "";
                }
                catch (JsonException) { continue; }
                // The activation part of the options: the idle "Activate: ..." list, or a chain window's options.
                string offered = Segment(options, "Activate: ") + Segment(options, "Chain options: ");
                if (offered.Length == 0)
                    continue;
                bool activated = chosen.StartsWith("ACTIVATE ") || chosen.StartsWith("CHAIN ");
                foreach (string name in names)
                {
                    if (!offered.Contains(name + " (bot") && !offered.Contains(name + " ["))
                        continue;
                    var (o2, u2) = result[name];
                    result[name] = (o2 + 1, u2 + (activated && chosen.Contains(name) ? 1 : 0));
                }
            }
        return result;
    }

    private static string Segment(string options, string label)
    {
        int start = options.IndexOf(label, StringComparison.Ordinal);
        if (start < 0)
            return "";
        start += label.Length;
        int end = options.IndexOf(" | ", start, StringComparison.Ordinal);
        return end < 0 ? options[start..] : options[start..end];
    }
}
