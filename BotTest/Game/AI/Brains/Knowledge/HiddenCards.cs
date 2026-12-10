using OmegaBotWrapper.Struct;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Tracks hidden cards and rolls once per card to decide whether its identity is given to the bot.
    /// The result follows the card between hand and field. Unrevealed identities are used only to score the reads.
    /// </summary>
    internal sealed class HiddenCards
    {
        private sealed record Card(int RealId, bool Revealed);

        private readonly Dictionary<(bool Monster, int Zone), Card> _sets = new();
        private readonly List<Card> _hand = new();
        private string _signature = "";

        public void Clear()
        {
            _sets.Clear();
            _hand.Clear();
            _signature = "";
        }

        /// <summary>Whether the board changed since the last read (so their view has to be asked again).</summary>
        public bool Stale(string signature) => signature != _signature;

        /// <summary>
        /// Takes in their side as they see it. False (nothing taken in) when it isn't the same board as the bot's own view of them:
        /// other life points, hand size or occupied zones.
        /// </summary>
        public bool Read(CardInfo real, CardInfo seen, string signature, Random rng, double setStrength, double handStrength)
        {
            var realHand = (real.Hand ?? Array.Empty<int>()).Where(id => id > 0).Select(OpponentDeckPredictor.Normalize).ToList();
            if (real.LifePoints != seen.LifePoints || realHand.Count != (seen.Hand?.Length ?? 0))
                return false;
            var sets = new Dictionary<(bool Monster, int Zone), int>();
            foreach (bool monster in new[] { true, false })
            {
                var realZones = (monster ? real.MonsterZones : real.SpellZones) ?? Array.Empty<CardArray>();
                var seenZones = (monster ? seen.MonsterZones : seen.SpellZones) ?? Array.Empty<CardArray>();
                for (int z = 0; z < realZones.Length; z++)
                {
                    int id = (realZones[z].Cards ?? Array.Empty<int>()).FirstOrDefault();
                    int shown = z < seenZones.Length ? (seenZones[z].Cards ?? Array.Empty<int>()).FirstOrDefault() : 0;
                    if (shown > 0 && OpponentDeckPredictor.Normalize(id) != OpponentDeckPredictor.Normalize(shown))
                        return false;
                    if (id > 0 && shown <= 0)
                        sets[(monster, z)] = OpponentDeckPredictor.Normalize(id);
                }
            }

            // The cards that left their place: their hunches go with them if they turn up hidden elsewhere.
            var moved = new List<Card>();
            foreach (var (zone, card) in _sets.ToList())
                if (!sets.TryGetValue(zone, out int id) || id != card.RealId)
                {
                    moved.Add(card);
                    _sets.Remove(zone);
                }
            var arrived = new List<int>(realHand);
            foreach (var card in _hand.ToList())
                if (!arrived.Remove(card.RealId))
                {
                    moved.Add(card);
                    _hand.Remove(card);
                }
            Card Follow(int id, bool? monster)
            {
                int at = moved.FindIndex(c => c.RealId == id);
                if (at >= 0)
                {
                    var card = moved[at];
                    moved.RemoveAt(at);
                    return card;
                }
                double strength = monster == null ? handStrength : setStrength;
                return new Card(id, strength > 0 && rng.NextDouble() < strength);
            }
            foreach (var (zone, id) in sets)
                if (!_sets.ContainsKey(zone))
                    _sets[zone] = Follow(id, zone.Monster);
            foreach (int id in arrived)
                _hand.Add(Follow(id, null));
            _signature = signature;
            return true;
        }

        /// <summary>The hunch for each of their set cards, by zone. <paramref name="all"/>: every card, whether hunched or not.</summary>
        public Dictionary<(bool Monster, int Zone), int> SetHunches(bool all = false) =>
            _sets.Where(kv => all || kv.Value.Revealed).ToDictionary(kv => kv.Key, kv => kv.Value.RealId);

        /// <summary>The hunches for their hand cards we don't know (<paramref name="known"/>: the ones revealed to us, one entry per copy).</summary>
        public List<int> HandHunches(IEnumerable<int> known, bool all = false)
        {
            var unknown = new List<Card>(_hand);
            foreach (int id in known)
                if (unknown.FindIndex(c => c.RealId == OpponentDeckPredictor.Normalize(id) && (all || c.Revealed)) is >= 0 and var at)
                    unknown.RemoveAt(at);
            return unknown.Where(c => all || c.Revealed).Select(c => c.RealId).ToList();
        }

        /// <summary>Scores chances already worked out against the real cards (a line per chance), into the score file only.</summary>
        public void Score(string file, string prefix, Func<int, bool> isStopper, IEnumerable<(string What, int Zone, int Id, double Plain, double Used)> chances)
        {
            var lines = new List<string>();
            foreach (var (what, zone, id, plain, used) in chances)
            {
                bool? real = what switch
                {
                    "set" => _sets.TryGetValue((false, zone), out var s) ? s.RealId == id : null,
                    "stop" => _sets.TryGetValue((false, zone), out var s) ? isStopper(s.RealId) : null,
                    "monster" => _sets.TryGetValue((true, zone), out var m) ? m.RealId == id : null,
                    "hand" => _hand.Any(c => c.RealId == id),
                    _ => null,
                };
                if (real is bool truth)
                    lines.Add(FormattableString.Invariant($"{prefix},{what},{zone},{id},{plain:0.####},{used:0.####},{(truth ? 1 : 0)}"));
            }
            try
            {
                if (lines.Count > 0)
                    File.AppendAllLines(file, lines);
            }
            catch { /* the score file must never cost the duel */ }
        }
    }
}
