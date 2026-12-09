using BotTest.Game.AI.Search;
using OmegaBotWrapper.Logging;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Their unknown set spells/traps as scenarios for the search (user, 2026-12-04): instead of blank cards with risk points
    /// subtracted, each line meets one guess at what they really are (Mirror Force, Bottomless, or a harmless card) and plays it out.
    /// Every move is played against every scenario, and each scenario counts at its chance (Mcts.Scenarios), so a move that walks into
    /// a Mirror Force is judged on what that does, as often as it's likely.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        [Tunable("Scenarios: 1 deals guesses at their set cards into the lines as real cards that get used. 0 (user, 2026-12-08): their set cards never activate in the lines; each stopper's chance is priced into the score, 100% for a card seen or hunched.", Group = TableGroups.Search)]
        public int UseSetScenarios { get; set; } = 0;

        [Tunable("Scenarios: a stopping card gets its own scenario for a set card of theirs from this chance; rarer stoppers are dealt as the likeliest of them.", Group = TableGroups.Search)]
        public double ScenarioCardChance { get; set; } = 0.05;

        [Tunable("Scenarios: at most this many (the likeliest combinations of their set cards; the rest are left out and the kept ones scaled up).", Group = TableGroups.Search)]
        public int MaxScenarios { get; set; } = 8;

        [Tunable("Scenarios: a move counts as having its lines only with this many in each scenario (user, 2026-12-04: 20 to start).", Group = TableGroups.Search)]
        public int ScenarioMinLines { get; set; } = 20;

        /// <summary>
        /// The scenarios for their unknown set spells/traps in this view (zones by sequence), likeliest first; null when there's nothing
        /// to deal (no unknown set card, no deck read, or only the harmless scenario).
        /// </summary>
        internal List<SetScenario>? BuildSetScenarios(SearchView view)
        {
            if (UseSetScenarios == 0 || !OpponentDeckPredictor.HasListData)
                return null;
            var zones = view.EnemySpells.Where(c => c.Code <= 0).Select(c => c.Sequence).Distinct().ToList();
            if (zones.Count == 0)
                return null;
            double fear = Math.Clamp(SetCardFear, 0, 1); // Desperate: their set cards aren't feared at all
            var perZone = new List<(int Zone, List<(int Id, double Chance)> Cards)>();
            lock (OpponentDeck)
                foreach (int zone in zones)
                {
                    _clearedSetZones.TryGetValue(zone, out var e);
                    double Evidence(int id) =>
                        id == MirrorForce && e?.NotMirror == true || id == TorrentialTribute && e?.NotTorrential == true ||
                        id == DimensionalPrison && e?.NotDPrison == true ? EvidenceResidual :
                        id == BottomlessTrapHole && e?.NotBottomless == true ? NotBottomlessResidual : 1;
                    var odds = OpponentDeckPredictor.Stoppers.Select(id => (Id: id, Chance: (OpponentDeck.SetZoneChance(zone, id) ?? 0) * Evidence(id) * fear))
                        .Where(x => x.Chance > 0 && SearchHost.Knows(x.Id)).OrderByDescending(x => x.Chance).ToList();
                    var own = odds.Where(x => x.Chance >= ScenarioCardChance).ToList();
                    double rest = odds.Where(x => x.Chance < ScenarioCardChance).Sum(x => x.Chance);
                    if (rest >= 0.01 && odds.FirstOrDefault(x => x.Chance < ScenarioCardChance) is { Id: > 0 } likeliest)
                        own.Add((likeliest.Id, rest));
                    double harmless = Math.Max(0, 1 - own.Sum(x => x.Chance));
                    if (harmless > 0)
                        own.Add((SearchView.HarmlessSetCard, harmless));
                    double total = own.Sum(x => x.Chance);
                    perZone.Add((zone, own.Select(x => (x.Id, x.Chance / total)).ToList()));
                }
            // Every combination over the zones, keeping the likeliest MaxScenarios after each zone.
            var combos = new List<(Dictionary<int, int> Cards, double Weight)> { (new(), 1) };
            foreach (var (zone, cards) in perZone)
                combos = combos.SelectMany(c => cards.Select(card => (Cards: new Dictionary<int, int>(c.Cards) { [zone] = card.Id }, Weight: c.Weight * card.Chance)))
                    .OrderByDescending(c => c.Weight).Take(Math.Max(1, MaxScenarios)).ToList();
            double kept = combos.Sum(c => c.Weight);
            if (combos.Count < 2 || kept <= 0)
                return combos.Count == 1 && combos[0].Cards.Values.Any(id => id != SearchView.HarmlessSetCard)
                    ? new List<SetScenario> { Scenario(combos[0].Cards, 1) } // one sure guess: every line plays it (full sight)
                    : null;
            return combos.Select(c => Scenario(c.Cards, c.Weight / kept)).ToList();

            static SetScenario Scenario(Dictionary<int, int> cards, double weight) => new(cards, weight,
                string.Join(", ", cards.OrderBy(kv => kv.Key).Select(kv => $"S{kv.Key + 1} {(kv.Value == SearchView.HarmlessSetCard ? "harmless" : CardNames.Get(kv.Value))}")));
        }
    }
}
