using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using OmegaBotWrapper.Enum;

namespace BotTest.Game.AI.Search
{
    /// <summary>
    /// An effect that resolved earlier in the duel and may still be running, to run again on a rebuilt board: its card's own script
    /// supplies what it does. Material: the card (in the graveyard / banished now) was material for the monster at HostZone.
    /// Otherwise a resolved activation (a ghost). Turn / TurnPlayer: when, so its resets count down. Chance: how sure we are.
    /// </summary>
    internal sealed record PastEffect(int Turn, int TurnPlayer, int Player, int Code, bool Material, int HostCode, int HostZone,
        long Description, IReadOnlyList<int> Targets, double Chance, string Label)
    {
        /// <summary>Its card stood on its controller's monster zone (-1: not a field monster): its own effects end when it leaves.</summary>
        public int SourceZone { get; init; } = -1;
        /// <summary>Entries with the same group are the alternatives for one activation: at most one per line.</summary>
        public string? Group { get; init; }
    }

    /// <summary>
    /// The whole duel's lasting effects, both players': ours from our answers, theirs worked out from how the cards moved between
    /// two looks at the board. No card is named here: what an effect does comes from its script.
    /// </summary>
    internal sealed class EffectHistory
    {
        private readonly List<PastEffect> _entries = new();
        private readonly List<(PastEffect Entry, int Zone)> _open = new(); // their activation still on the chain
        private SearchView? _last;

        public IReadOnlyList<PastEffect> Entries => _entries;
        /// <summary>What couldn't be worked out or was added / ended, for the log. Read and cleared by the brain.</summary>
        public List<string> Notes { get; } = new();

        public void Clear()
        {
            _entries.Clear();
            _open.Clear();
            _last = null;
            _marks.Clear();
            Notes.Clear();
        }

        private static int Canon(int code) => SearchHost.CanonicalId(code) is > 0 and var id ? id : code;
        private static string Name(int code) => OmegaBotWrapper.Logging.CardNames.Get(code);
        private static bool FaceUp(uint position) => (position & 0x5) != 0;

        // ---------------------------------------------------------------- what the card's script can leave behind

        internal readonly record struct Traits(bool Lasting, bool OnPlayers, bool Material, bool Targets, bool Timed);
        private static readonly ConcurrentDictionary<int, Traits> TraitsByCode = new();
        private static readonly Regex Function = new(@"^function\s+[\w.:]+\s*\(", RegexOptions.Multiline | RegexOptions.Compiled);

        /// <summary>Read once from the card's script: an effect of it registers something while resolving (Lasting), on the players or the
        /// whole field (OnPlayers); it reacts to being used as material (Material); it targets (Targets).</summary>
        internal static Traits Of(int code) => TraitsByCode.GetOrAdd(Canon(code), id =>
        {
            if (!SearchHost.Available || SearchHost.Scripts.Read($"c{id}.lua") is not { } bytes)
                return default;
            string text = Encoding.UTF8.GetString(bytes);
            // Its script (the Omega id's own) restores itself in a rebuild (s.rebuild, Future Fusion): run again, it would count twice.
            foreach (int own in new[] { id, id + 20 })
                if (SearchHost.Scripts.Read($"c{own}.lua") is { } ownScript && Encoding.UTF8.GetString(ownScript).Contains("s.rebuild"))
                    return default;
            var starts = Function.Matches(text).Select(m => m.Index).Append(text.Length).ToList();
            var outside = new StringBuilder();
            for (int i = 0; i + 1 < starts.Count; i++)
            {
                string body = text[starts[i]..starts[i + 1]];
                if (!body[..Math.Min(60, body.Length)].Contains("initial_effect"))
                    outside.Append(body);
            }
            string rest = outside.ToString();
            return new(rest.Contains("RegisterEffect(") || rest.Contains("RegisterFlagEffect("),
                rest.Contains("Duel.RegisterEffect(") || rest.Contains("Duel.RegisterFlagEffect("),
                text.Contains("EVENT_BE_MATERIAL"), text.Contains("EFFECT_FLAG_CARD_TARGET"), rest.Contains("PHASE_END") || rest.Contains("RESETS_STANDARD_PHASE_END"));
        });

        /// <summary>One activated effect in a card's script: its description number, whether it leaves something behind, whether it targets.</summary>
        internal readonly record struct Activated(int Index, bool Lasting, bool Targets)
        {
            public bool Hand { get; init; }
            public bool Grave { get; init; }
            /// <summary>Triggers as its card gets to the graveyard (Grave alone: used from there).</summary>
            public bool OnLeaving { get; init; }
            public bool Field { get; init; }
            /// <summary>What it does that shows on the board (Signals).</summary>
            public Signals Shows { get; init; }
        }

        [Flags]
        internal enum Signals { None = 0, ToGrave = 1, ToBanished = 2, ToHand = 4, Position = 8, Arrival = 16, LpDown = 32, LpUp = 64 }

        private static readonly Regex Parts = new(@":Set(?:Cost|Target|Operation)\(s\.(\w+)\)", RegexOptions.Compiled);

        private static Signals ShownBy(string body)
        {
            var s = Signals.None;
            if (Regex.IsMatch(body, @"Duel\.(Destroy|SendtoGrave|DiscardHand|DiscardDeck|Release)\(")) s |= Signals.ToGrave;
            if (body.Contains("Duel.Remove(")) s |= Signals.ToBanished;
            if (Regex.IsMatch(body, @"Duel\.(SendtoHand|Draw)\(")) s |= Signals.ToHand;
            if (body.Contains("Duel.ChangePosition(")) s |= Signals.Position;
            if (Regex.IsMatch(body, @"Duel\.SpecialSummon(Step)?\(")) s |= Signals.Arrival;
            if (Regex.IsMatch(body, @"Duel\.(Damage|PayLPCost)\(")) s |= Signals.LpDown;
            if (body.Contains("Duel.Recover(")) s |= Signals.LpUp;
            return s;
        }
        private static readonly ConcurrentDictionary<int, IReadOnlyList<Activated>> ActivatedByCode = new();
        private static readonly Regex OperationName = new(@":SetOperation\(s\.(\w+)\)", RegexOptions.Compiled);
        private static readonly Regex DescriptionIndex = new(@":SetDescription\(aux\.Stringid\(id,(\d+)\)\)", RegexOptions.Compiled);

        /// <summary>A monster's effects that go on a chain, read from its script's initial_effect.</summary>
        internal static IReadOnlyList<Activated> Effects(int code) => ActivatedByCode.GetOrAdd(Canon(code), id =>
        {
            var found = new List<Activated>();
            if (!SearchHost.Available || SearchHost.Scripts.Read($"c{id}.lua") is not { } bytes)
                return found;
            string text = Encoding.UTF8.GetString(bytes);
            int start = text.IndexOf("initial_effect", StringComparison.Ordinal);
            int end = start < 0 ? -1 : text.IndexOf("\nend", start, StringComparison.Ordinal);
            if (end < 0)
                return found;
            foreach (string part in text[start..end].Split("Effect.CreateEffect(").Skip(1))
            {
                if (!part.Contains("TRIGGER_") && !part.Contains("TYPE_IGNITION") && !part.Contains("TYPE_QUICK") && !part.Contains("TYPE_FLIP"))
                    continue;
                if (OperationName.Match(part) is not { Success: true } op)
                    continue;
                Match Body(string name) => Regex.Match(text, $@"^function s\.{name}\(.*?^end", RegexOptions.Multiline | RegexOptions.Singleline);
                var body = Body(op.Groups[1].Value);
                string range = Regex.Match(part, @":SetRange\(([^)]*)\)").Groups[1].Value;
                bool leaves = Regex.IsMatch(part, "EVENT_(TO_GRAVE|BATTLE_DESTROYED|DESTROYED|DISCARD|REMOVE|LEAVE_FIELD)");
                bool hand = range.Contains("LOCATION_HAND"), grave = range.Contains("LOCATION_GRAVE") || range.Contains("LOCATION_REMOVED") || range == "" && leaves;
                var shows = Parts.Matches(part).Select(m => ShownBy(Body(m.Groups[1].Value).Value)).Aggregate(Signals.None, (x, y) => x | y);
                found.Add(new(DescriptionIndex.Match(part) is { Success: true } d ? int.Parse(d.Groups[1].Value) : -1,
                    body.Success && (body.Value.Contains("RegisterEffect(") || body.Value.Contains("RegisterFlagEffect(")), part.Contains("EFFECT_FLAG_CARD_TARGET"))
                    { Hand = hand, Grave = grave, OnLeaving = leaves, Field = range.Contains("LOCATION_MZONE") || range == "" && !leaves, Shows = shows });
            }
            return found;
        });

        // ---------------------------------------------------------------- recording

        /// <summary>Their monster's effect is on the chain. Which of its effects isn't told: each that fits is an alternative.</summary>
        public void TheirMonsterEffect(int code, int zone, IReadOnlyList<int> targets, int turn, int turnPlayer, int candidates = 1)
        {
            if (!SearchHost.Available)
                return;
            // (Several monsters fit: they share one group, one per line.)
            string group = candidates > 1 ? $"{turn}:window" : $"{turn}:{zone}:{Canon(code)}";
            bool Same(PastEffect e) => e.Group == group && e.Code == code;
            if (_entries.Any(Same) || _open.Any(o => Same(o.Entry)))
                return;
            var fits = Effects(code).Where(e => e.Field && e.Targets == targets.Count > 0).ToList();
            var lasting = fits.Where(e => e.Lasting).ToList();
            if (lasting.Count == 0)
            {
                if (fits.Count == 0 && Effects(code).Any(e => e.Lasting))
                    Notes.Add($"their {Name(code)}'s effect isn't known (none of its effects fits what was seen): not recreated");
                return;
            }
            foreach (var effect in lasting)
                if (effect.Index < 0 && fits.Count > 1)
                    Notes.Add($"their {Name(code)}: one of its effects has no number: not recreated");
                else
                    _open.Add((new PastEffect(turn, turnPlayer, 1, code, false, 0, -1, effect.Index < 0 ? 0 : Canon(code) * 16L + effect.Index, targets,
                        1.0 / fits.Count / candidates, $"their {Name(code)}'s effect {effect.Index} (turn {turn})")
                        { SourceZone = Of(code).OnPlayers || targets.Count > 0 ? -1 : zone, Group = group }, MonsterPending));
        }

        private const int MonsterPending = 100;

        /// <summary>Our links of a finished turn (the answers we sent): kept for the turns after it.</summary>
        public void AddOurTurn(int turn, int turnPlayer, IEnumerable<GhostLink> links, SearchView now)
        {
            foreach (var link in links)
            {
                var traits = Of(link.Code);
                if (!traits.Lasting)
                    continue;
                var source = now.OwnMonsters.FirstOrDefault(m => m.Code > 0 && Canon(m.Code) == Canon(link.Code) && FaceUp(m.Position));
                bool monster = (SearchHost.Type(Canon(link.Code)) & 0x1) != 0;
                // A monster's own effect that only touches itself is over once it has left the field.
                if (monster && source == null && !traits.OnPlayers && link.Targets.Count == 0)
                    continue;
                Add(new PastEffect(turn, turnPlayer, 0, link.Code, false, 0, -1, link.Description, link.Targets, 1, link.Label)
                    { SourceZone = monster && source != null && !traits.OnPlayers ? source.Sequence : -1 });
            }
        }

        /// <summary>A look at the board: what is over is dropped, what their cards' moves since the last look show is added.</summary>
        /// <param name="ourAnswerCodes">The cards we activated since the last look (none: what left their field left by their own doing or a rule).</param>
        public void Observe(SearchView now, int turn, int turnPlayer, BotState? state, IReadOnlyCollection<int> ourAnswerCodes, int phase = 0)
        {
            if (!SearchHost.Available)
                return;
            Drop(now, turn);
            if (_last is { } last)
            {
                Materials(last, now, turn, turnPlayer, 0);
                Materials(last, now, turn, turnPlayer, 1);
                TheirSpells(last, now, turn, turnPlayer, state, ourAnswerCodes);
                if (ourAnswerCodes.Count == 0)
                    Unseen(last, now, turn, turnPlayer, phase);
            }
            Marks(now, turn, turnPlayer, ourAnswerCodes);
            _last = now.Clone();
            _lastPhase = phase;
        }

        private void Add(PastEffect entry)
        {
            if (_entries.Contains(entry))
                return;
            _entries.Add(entry);
            Notes.Add($"lasting effect noted: {entry.Label}{(entry.Chance < 1 ? $" (chance {entry.Chance:P0})" : "")}");
        }

        // A timed effect is long over by then, whatever its count (its resets end it exactly on the board before that).
        private const int LongestTimedTurns = 6;

        private void Drop(SearchView now, int turn)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var e = _entries[i];
                var side = e.Player == 0 ? now.OwnMonsters : now.EnemyMonsters;
                bool At(int code, int zone) => side.Any(m => m.Sequence == zone && m.Code > 0 && Canon(m.Code) == Canon(code) && FaceUp(m.Position));
                string? over = null;
                if (e.Material && !At(e.HostCode, e.HostZone))
                    over = $"{Name(e.HostCode)} left";
                else if (!e.Material && e.SourceZone >= 0 && !At(e.Code, e.SourceZone))
                    over = "its card left the field";
                else if (!e.Material && e.Targets.Count > 0 && !Of(e.Code).OnPlayers &&
                         !e.Targets.Any(t => now.OwnMonsters.Concat(now.EnemyMonsters).Concat(now.OwnSpells).Concat(now.EnemySpells).Any(c => c.Code > 0 && Canon(c.Code) == Canon(t))))
                    over = "its targets left the field";
                else if (!e.Material && e.SourceZone < 0 && Of(e.Code).Timed && turn - e.Turn > LongestTimedTurns)
                    over = "its time is up";
                if (over == null)
                    continue;
                _entries.RemoveAt(i);
                Notes.Add($"lasting effect over ({over}): {e.Label}");
            }
        }

        private static Dictionary<int, int> Count(IEnumerable<int> codes) =>
            codes.Where(c => c > 0).GroupBy(Canon).ToDictionary(g => g.Key, g => g.Count());

        private static IEnumerable<int> Gained(IEnumerable<int> before, IEnumerable<int> after)
        {
            var had = Count(before);
            foreach (int code in after.Where(c => c > 0).Select(Canon))
                if (had.GetValueOrDefault(code) > 0)
                    had[code]--;
                else
                    yield return code;
        }

        private const int Ritual = 0x80, Fusion = 0x40, Synchro = 0x2000;

        private readonly HashSet<EffectMark> _marks = new();

        // What Omega shows on a face-up card: the card that gave it an effect. Settles the guesses, and names targets nothing else showed.
        private void Marks(SearchView now, int turn, int turnPlayer, IReadOnlyCollection<int> ours)
        {
            foreach (var mark in now.EffectMarks)
            {
                int source = Canon(mark.Source);
                if (source == Canon(mark.Code))
                    continue; // its own effect
                bool fresh = !_marks.Contains(mark);
                bool OnIt(PastEffect e) => Canon(e.Code) == source &&
                    (e.Material ? mark.Monster && e.Player == mark.Side && e.HostZone == mark.Zone && Canon(e.HostCode) == Canon(mark.Code)
                                : e.Targets.Any(t => Canon(t) == Canon(mark.Code)));
                // A guess it agrees with: what the same activation could have been instead is out.
                foreach (var e in _entries.Where(e => e.Chance < 1 && OnIt(e)).ToList())
                {
                    _entries.RemoveAll(o => o != e && (e.Group != null && o.Group == e.Group && !OnIt(o)));
                    var same = e.Group == null ? new List<PastEffect> { e } : _entries.Where(o => o.Group == e.Group).ToList();
                    double total = same.Sum(o => o.Chance);
                    // (Several of them still fit, the card's own effects: together certain.)
                    foreach (var o in same)
                        if (_entries.IndexOf(o) is >= 0 and var at)
                            _entries[at] = o with { Chance = same.Count == 1 ? 1 : o.Chance / total, Group = same.Count == 1 ? null : o.Group };
                    Notes.Add($"lasting effect confirmed (shown on {Name(mark.Code)}): {e.Label}");
                }
                if (!fresh || _entries.Any(OnIt) || _open.Any(o => OnIt(o.Entry)) || ours.Any(c => Canon(c) == source) || !Of(source).Lasting)
                    continue;
                bool In(IEnumerable<int> codes) => codes.Any(c => c > 0 && Canon(c) == source);
                bool theirs = In(now.EnemyGrave) || In(now.EnemyBanished) || In(now.EnemyMonsters.Select(c => c.Code)) || In(now.EnemySpells.Select(c => c.Code));
                bool mine = In(now.OwnGrave) || In(now.OwnBanished) || In(now.OwnMonsters.Select(c => c.Code)) || In(now.OwnSpells.Select(c => c.Code));
                int type = SearchHost.Type(Canon(mark.Code));
                var lasting = Effects(source).Where(e => e.Lasting).ToList();
                if (mark.Monster && Of(source).Material && lasting.Count == 0 && (type & MaterialFor(source)) != 0 && (mark.Side == 1 ? theirs : mine))
                    Add(new PastEffect(turn, turnPlayer, mark.Side, source, true, mark.Code, mark.Zone, 0, Array.Empty<int>(), 1,
                        $"{Name(source)} as material for {(mark.Side == 0 ? "our" : "their")} {Name(mark.Code)} (shown on it, turn {turn})"));
                // Only theirs that targets one card, with one effect it can be (ours: the answers we sent).
                else if (theirs && !mine && Of(source).Targets && ((SearchHost.Type(source) & 0x6) != 0 || lasting is [{ Targets: true, Index: >= 0 }]))
                    Add(new PastEffect(turn, turnPlayer, 1, source, false, 0, -1, lasting.Count == 1 ? source * 16L + lasting[0].Index : 0,
                        new[] { mark.Code }, 1, $"their {Name(source)} on {Name(mark.Code)} (shown on it, turn {turn})"));
                else
                    Notes.Add($"{Name(mark.Code)} shows an effect of {Name(source)} (text {mark.Text}) that isn't recreated");
            }
            _marks.Clear();
            _marks.UnionWith(now.EffectMarks);
        }

        private static readonly ConcurrentDictionary<int, int> MaterialKinds = new();

        /// <summary>The summons the card's "used as material" effect reacts to, from the reasons its script names there (none named: any).</summary>
        private static int MaterialFor(int code) => MaterialKinds.GetOrAdd(Canon(code), id =>
        {
            const int any = Ritual | Fusion | Synchro;
            if (SearchHost.Scripts.Read($"c{id}.lua") is not { } bytes)
                return any;
            string text = Encoding.UTF8.GetString(bytes);
            int kinds = 0;
            foreach (string part in text.Split("Effect.CreateEffect(").Skip(1).Where(p => p.Contains("EVENT_BE_MATERIAL")))
            {
                var name = Regex.Match(part, @":SetCondition\(s\.(\w+)\)");
                string condition = name.Success
                    ? Regex.Match(text, $@"^function s\.{name.Groups[1].Value}\(.*?^end", RegexOptions.Multiline | RegexOptions.Singleline).Value
                    : Regex.Match(part, @":SetCondition\(function.*").Value;
                int named = (condition.Contains("REASON_RITUAL") ? Ritual : 0) | (condition.Contains("REASON_FUSION") ? Fusion : 0) |
                            (condition.Contains("REASON_SYNCHRO") ? Synchro : 0);
                kinds |= named == 0 ? any : named;
            }
            return kinds == 0 ? any : kinds;
        });

        // A Ritual / Fusion / Synchro Monster that just arrived, and the cards that reached that side's graveyard / banished pile with it.
        private void Materials(SearchView last, SearchView now, int turn, int turnPlayer, int player)
        {
            var (before, after) = player == 0 ? (last.OwnMonsters, now.OwnMonsters) : (last.EnemyMonsters, now.EnemyMonsters);
            var arrived = after.Where(m => m.Code > 0 && FaceUp(m.Position) && (SearchHost.Type(Canon(m.Code)) & (Ritual | Fusion | Synchro)) != 0 &&
                !before.Any(b => b.Sequence == m.Sequence && b.Code > 0 && Canon(b.Code) == Canon(m.Code))).ToList();
            if (arrived.Count == 0)
                return;
            var moved = (player == 0 ? Gained(last.OwnGrave, now.OwnGrave).Concat(Gained(last.OwnBanished, now.OwnBanished))
                                     : Gained(last.EnemyGrave, now.EnemyGrave).Concat(Gained(last.EnemyBanished, now.EnemyBanished)))
                .Where(code => Of(code).Material).ToList();
            foreach (int code in moved)
            {
                // Only the summons its script reacts to (Djinn: a Ritual Summon).
                int kinds = MaterialFor(code);
                var hosts = arrived.Where(m => (SearchHost.Type(Canon(m.Code)) & kinds) != 0).ToList();
                foreach (var host in hosts)
                    Add(new PastEffect(turn, turnPlayer, player, code, true, host.Code, host.Sequence, 0, Array.Empty<int>(), 1.0 / hosts.Count,
                        $"{Name(code)} as material for {(player == 0 ? "our" : "their")} {Name(host.Code)} (turn {turn})")
                        // (Several fit: alternatives, exactly one of them per line.)
                        { Group = hosts.Count > 1 ? $"{turn}:material:{player}:{Canon(code)}" : null });
            }
        }

        // Their spells / traps: seen face-up = activated. Straight to the graveyard from a set zone or the hand, with nothing of ours that could
        // have sent it: probably activated.
        private void TheirSpells(SearchView last, SearchView now, int turn, int turnPlayer, BotState? state, IReadOnlyCollection<int> ours)
        {
            bool OnField(int code, int zone) => now.EnemySpells.Any(s => s.Sequence == zone && s.Code > 0 && Canon(s.Code) == code && FaceUp(s.Position));
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                var (entry, zone) = _open[i];
                // Our negation of it, or it is still being answered.
                if (ours.Any(code => SearchHost.Cards.Get(Canon(code))?.Text is { } text && text.Contains("negate the activation", StringComparison.OrdinalIgnoreCase)))
                {
                    _open.RemoveAt(i);
                    Notes.Add($"their effect was negated: {entry.Label}");
                }
                else if (zone != MonsterPending && !OnField(Canon(entry.Code), zone) || state != BotState.SelectChain || entry.Turn != turn)
                {
                    _open.RemoveAt(i);
                    Add(entry);
                }
            }
            var named = new HashSet<int>();
            foreach (var s in now.EnemySpells.Where(s => s.Code > 0 && FaceUp(s.Position)))
            {
                int code = Canon(s.Code);
                if (last.EnemySpells.Any(b => b.Sequence == s.Sequence && b.Code > 0 && Canon(b.Code) == code && FaceUp(b.Position)) ||
                    (SearchHost.Type(code) & 0x6) == 0) // (a monster equipped to one of theirs isn't an activation)
                    continue;
                named.Add(code);
                if (Entry(code, turn, turnPlayer, 1) is { } entry && _open.All(o => o.Entry != entry))
                    _open.Add((entry, s.Sequence));
            }
            foreach (int code in Gained(last.EnemyGrave, now.EnemyGrave))
            {
                if ((SearchHost.Type(code) & 0x6) == 0 || named.Contains(code) ||
                    last.EnemySpells.Any(b => b.Code > 0 && Canon(b.Code) == code && FaceUp(b.Position)))
                    continue;
                bool setGone = last.EnemySpells.Any(b => !FaceUp(b.Position) && now.EnemySpells.All(n => n.Sequence != b.Sequence));
                bool trap = (SearchHost.Type(code) & 0x4) != 0;
                if (trap && !setGone || ours.Count > 0 && setGone)
                {
                    // Discarded, or destroyed by us.
                    continue;
                }
                if (Entry(code, turn, turnPlayer, setGone ? 1 : 0.7) is { } entry)
                    Add(entry);
            }
        }

        private int _lastPhase;

        // Their monster effects no window of ours showed: from the hand or the graveyard (the card itself moved), or on the field in a Main
        // Phase (everything the effect shows is seen at once between two looks). Never certain: "none of them" is one of the alternatives.
        private void Unseen(SearchView last, SearchView now, int turn, int turnPlayer, int phase)
        {
            var found = new List<(int Code, int Zone, Activated Effect)>();
            var graveGain = Gained(last.EnemyGrave, now.EnemyGrave).ToList();
            var banishedGain = Gained(last.EnemyBanished, now.EnemyBanished).ToList();
            bool WasUp(int code) => last.EnemyMonsters.Any(m => m.Code > 0 && Canon(m.Code) == code);
            // (A card whose hand effect puts itself on the field was never used if it went from the hand to the graveyard unseen:
            // 2026-12-10, Battle Fader discarded for Raigeki Break, and half the lines then had their Battle Phase ended by it.)
            static bool SummonsItselfFromHand(int code) => SearchHost.Cards.Get(Canon(code))?.Text is { } text &&
                (text.Contains("Special Summon this card from your hand", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("Special Summon this card (from your hand)", StringComparison.OrdinalIgnoreCase));
            foreach (int code in graveGain.Distinct())
                found.AddRange(Effects(code).Where(e => e.Lasting && !e.Targets && (e.OnLeaving ||
                        e.Hand && !WasUp(code) && now.EnemyHandCount < last.EnemyHandCount && !SummonsItselfFromHand(code)))
                    .Select(e => (code, -1, e)));
            // Out of the graveyard: banished for its effect, or back on the field / in the hand.
            foreach (int code in Gained(now.EnemyGrave, last.EnemyGrave).Distinct())
                found.AddRange(Effects(code).Where(e => e.Lasting && !e.Targets && e.Grave).Select(e => (code, -1, e)));
            static bool Main(int p) => p is (int)DuelPhase.Main1 or (int)DuelPhase.Main2;
            if (turnPlayer == 1 && Main(phase) && Main(_lastPhase))
            {
                var seen = Signals.None;
                if (graveGain.Count > 0 || Gained(last.OwnGrave, now.OwnGrave).Any()) seen |= Signals.ToGrave;
                if (banishedGain.Count > 0 || Gained(last.OwnBanished, now.OwnBanished).Any()) seen |= Signals.ToBanished;
                if (now.EnemyHandCount > last.EnemyHandCount || now.OwnHand.Count > last.OwnHand.Count) seen |= Signals.ToHand;
                bool Turned(List<ViewCard> a, List<ViewCard> b) => b.Any(m => m.Code > 0 && a.Any(o => o.Sequence == m.Sequence && o.Code == m.Code && o.Position != m.Position));
                if (Turned(last.EnemyMonsters, now.EnemyMonsters) || Turned(last.OwnMonsters, now.OwnMonsters)) seen |= Signals.Position;
                if (now.EnemyMonsters.Any(m => last.EnemyMonsters.All(o => o.Sequence != m.Sequence))) seen |= Signals.Arrival;
                if (now.LifePoints[0] < last.LifePoints[0] || now.LifePoints[1] < last.LifePoints[1]) seen |= Signals.LpDown;
                if (now.LifePoints[0] > last.LifePoints[0] || now.LifePoints[1] > last.LifePoints[1]) seen |= Signals.LpUp;
                foreach (var m in last.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position) &&
                             now.EnemyMonsters.Any(n => n.Sequence == m.Sequence && n.Code == m.Code)))
                    found.AddRange(Effects(m.Code).Where(e => e.Lasting && e.Field && e.Shows != Signals.None && (e.Shows & ~seen) == 0 &&
                            // (A target that has left the field doesn't matter any more; one still there isn't known.)
                            (!e.Targets || (e.Shows & (Signals.ToGrave | Signals.ToBanished | Signals.ToHand)) != 0))
                        .Select(e => (Canon(m.Code), m.Sequence, e)));
            }
            // (Already known from a window, or noted for this turn.)
            found.RemoveAll(f => _entries.Select(e => e).Concat(_open.Select(o => o.Entry)).Any(e => e.Player == 1 && e.Turn == turn && Canon(e.Code) == f.Code));
            foreach (var f in found.DistinctBy(f => (f.Code, f.Effect.Index)).ToList())
                if (f.Effect.Index >= 0 || Effects(f.Code).Count == 1)
                    Add(new PastEffect(turn, turnPlayer, 1, f.Code, false, 0, -1, f.Effect.Index < 0 ? 0 : f.Code * 16L + f.Effect.Index, Array.Empty<int>(),
                        1.0 / (found.Count + 1), $"their {Name(f.Code)}'s effect {f.Effect.Index}, not shown (turn {turn})")
                        { SourceZone = Of(f.Code).OnPlayers ? -1 : f.Zone, Group = $"{turn}:unseen:{string.Join(",", found.Select(x => x.Code).Distinct())}" });
        }

        private PastEffect? Entry(int code, int turn, int turnPlayer, double chance)
        {
            var traits = Of(code);
            if (!traits.Lasting)
                return null;
            if (traits.Targets)
            {
                Notes.Add($"their {Name(code)} can leave a lasting effect, but its target isn't known: not recreated");
                return null;
            }
            return new PastEffect(turn, turnPlayer, 1, code, false, 0, -1, 0, Array.Empty<int>(), chance, $"their {Name(code)} (turn {turn})");
        }
    }
}
