using System.Text.RegularExpressions;

namespace OmegaBotWrapper
{
    /// <summary>
    /// Omega's own record of the duel (/get-duel-log), read for what both players saw happen. It is the player's copy, so it names the
    /// player's drawn cards: draw lines are dropped before anything else looks at them.
    /// </summary>
    public static class OmegaDuelLog
    {
        public enum Kind { Activated, Targeted, Attack, Summon, Moved, Step, Other }

        /// <param name="Bot">The entry is under the bot's name: it activated or summoned, or its card was targeted.</param>
        /// <param name="Card">The activating, summoned, attacking or targeted card (0: face-down, "Unknown").</param>
        /// <param name="Other">For Targeted: the card doing the targeting. For Attack: the card attacked (0: direct or face-down).</param>
        /// <param name="Text">The line without its markup, cards as {id}.</param>
        public sealed record Entry(bool Bot, Kind Kind, int Card, int Other = 0, int ChainLink = 0, string Text = "");

        /// <summary>One link of the chain now open, with the cards its player's log shows it targeting.</summary>
        public sealed record Link(bool Bot, int Card, IReadOnlyList<(bool Bot, int Card)> Targets);

        private static readonly Regex Actor = new(@"<color=#[0-9A-Fa-f]{6}>(?<name>[^<]*)</color>: ", RegexOptions.Compiled);
        private static readonly Regex Card = new(@"<link=""(?<id>\d+)""><color=#[0-9A-Fa-f]{6}><u>.*?</u></color></link>", RegexOptions.Compiled | RegexOptions.Singleline);
        private static readonly Regex Tags = new("<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex ChainNumber = new(@"Activated as Chain Link (\d+)\.\s*$", RegexOptions.Compiled);

        public static List<Entry> Parse(string log)
        {
            var heads = Actor.Matches(log);
            var texts = new List<(string Name, string Text)>(heads.Count);
            for (int i = 0; i < heads.Count; i++)
            {
                int from = heads[i].Index + heads[i].Length;
                int to = i + 1 < heads.Count ? heads[i + 1].Index : log.Length;
                texts.Add((heads[i].Groups["name"].Value, log[from..to].Trim()));
            }
            // The bot's draws reach the player's log as a count only.
            var bots = texts.Where(t => t.Text.Contains("card(s) were drawn", StringComparison.Ordinal)).Select(t => t.Name).ToHashSet();
            var entries = new List<Entry>(texts.Count);
            foreach (var (name, raw) in texts)
            {
                string flat = Tags.Replace(Card.Replace(raw, m => $"{{{m.Groups["id"].Value}}}"), "").Trim();
                if (flat.StartsWith("Draws ", StringComparison.Ordinal) || flat.Contains("were drawn", StringComparison.Ordinal))
                    continue;
                bool bot = bots.Contains(name);
                var ids = Regex.Matches(flat, @"\{(\d+)\}").Select(m => int.Parse(m.Groups[1].Value)).ToList();
                int first = ids.Count > 0 ? ids[0] : 0;
                if (ChainNumber.Match(flat) is { Success: true } link)
                    entries.Add(new Entry(bot, Kind.Activated, first, ChainLink: int.Parse(link.Groups[1].Value)));
                else if (flat.Contains(" got targeted by ", StringComparison.Ordinal))
                    entries.Add(flat.StartsWith('{')
                        ? new Entry(bot, Kind.Targeted, first, ids.Count > 1 ? ids[1] : 0)
                        : new Entry(bot, Kind.Targeted, 0, first));
                else if (flat.Contains("for an attack", StringComparison.Ordinal) || flat.Contains("declared a direct attack", StringComparison.Ordinal))
                    entries.Add(new Entry(bot, Kind.Attack, first, ids.Count > 1 ? ids[1] : 0));
                else if (flat.Contains("Summoned ", StringComparison.Ordinal) && flat.IndexOf("Summoned ", StringComparison.Ordinal) < 20)
                    entries.Add(new Entry(bot, Kind.Summon, first));
                else if (flat.Contains("was Destroyed", StringComparison.Ordinal))
                    entries.Add(new Entry(bot, Kind.Moved, first));
                else if (flat is "Set a card" || flat.EndsWith(" Phase", StringComparison.Ordinal) || flat.Contains("Phase I", StringComparison.Ordinal) ||
                         flat.StartsWith("Turn ", StringComparison.Ordinal))
                    entries.Add(new Entry(bot, Kind.Step, 0));
                else
                    entries.Add(new Entry(bot, Kind.Other, first, Text: flat));
            }
            return entries;
        }

        /// <summary>
        /// The chain now open: the last link 1 and the links after it, unless something that only happens once it has resolved follows
        /// (a summon, an attack, a phase, a set, a destruction). Ask only where Omega says a chain is open.
        /// </summary>
        public static IReadOnlyList<Link> OpenChain(IReadOnlyList<Entry> entries)
        {
            int start = -1;
            for (int i = entries.Count - 1; i >= 0 && start < 0; i--)
                if (entries[i] is { Kind: Kind.Activated, ChainLink: 1 })
                    start = i;
            if (start < 0)
                return Array.Empty<Link>();
            var links = new List<(bool Bot, int Card, List<(bool, int)> Targets)>();
            for (int i = start; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.Kind == Kind.Activated && e.ChainLink == links.Count + 1)
                    links.Add((e.Bot, e.Card, new List<(bool, int)>()));
                else if (e.Kind == Kind.Targeted && links.Count > 0 && SameCard(e.Other, links[^1].Card))
                    links[^1].Targets.Add((e.Bot, e.Card));
                else if (e.Kind is Kind.Summon or Kind.Attack or Kind.Step or Kind.Moved or Kind.Activated)
                    return Array.Empty<Link>();
            }
            return links.Select(l => new Link(l.Bot, l.Card, l.Targets)).ToList();
        }

        /// <summary>The log mixes official ids and Omega's own (official + 20) for one card.</summary>
        private static bool SameCard(int a, int b) => a == b || Math.Abs(a - b) == 20;
    }
}
