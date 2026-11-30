using BotTest.Game.AI.Search;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;

namespace BotTest.Game.AI.Brains
{
    public abstract partial class DeckBotBrain
    {
        /// <summary>
        /// A move the brain considered at this decision and held back by a rule: what a search line pays (card units) for
        /// making it anyway. Prefix: the option-key prefix it applies to ("{action}:" for one main action, "attack:" for the
        /// attack, null for any main action with the card).
        /// </summary>
        internal readonly record struct HeldMove(int CardId, string? Prefix, string Rule, double Cost);

        private readonly DecisionHolds _holds = new();

        /// <summary>The moves held back at the current decision (see Hold), for the search.</summary>
        internal IReadOnlyList<HeldMove> Holds => _holds.Moves;

        /// <summary> What a search line pays for going against a hold of this rule. The brain's rules are strong
        /// suggestions, not bans: a line that breaks one must gain more than this to win. Per rule: the tier
        /// declared on its constant ([HoldCost(HoldCosts.Strong)]), else Standard (1.5), or a value tuning set on
        /// this brain (Rules.SetCost).
        /// </summary>
        protected virtual double HoldCost(string rule) =>
            // Sets held for Main Phase 2 (spell/trap and monster) cost their own tier: the only charge for a Main
            // Phase 1 set. In our strategic state (StateTuning: a resource hold's own Conservative cost).
            Rules.Cost(rule, StrategicState);

        // Rules whose summon holds the search now checks on the actual line (LineTally): a monster summoned that
        // never attacks, uses an effect or leaves the field; Lyla's effect, a union equip, or a set in Main Phase 1
        // before the Battle Phase; Miracle Fusion with no Battle Phase after it. Their holds cost nothing in the
        // search, so nothing is charged twice; the brain's own play still follows them.
        private static readonly HashSet<string> CheckedOnTheLine = new()
        {
            DeckRules.LylaAfterBattle, Bots.MasterDuel.Machina.MachinaRules.UnionEquipAfterBattle,
            Bots.MasterDuel.HeroFrog.HeroFrogRules.FusionWaitsForBattle, Bots.MasterDuel.Blackwing.BlackwingRules.BodyNeedsPurpose,
        };
        // Rules that hold both summons and sets back: only their summons are checked on the line.
        private static readonly HashSet<string> SummonsCheckedOnTheLine = new()
        {
            DeckRules.NoBlockers, Bots.MasterDuel.Blackwing.BlackwingRules.NoPointlessSummon,
        };

        private double HoldCost(string rule, MainAction? action) =>
            CheckedOnTheLine.Contains(rule) || action is MainAction.Summon or MainAction.SpSummon && SummonsCheckedOnTheLine.Contains(rule)
                ? 0 : HoldCost(rule);

        /// <summary>
        /// Records that the brain considered this move and held it back by this rule. Called where a rule rejects a move, so
        /// the search charges lines that make it anyway (at this decision in the real game, and at every decision in its lines,
        /// where the brain twin records the same holds).
        /// </summary>
        protected void Hold(int cardId, MainAction? action, string rule)
        {
            if (cardId <= 0)
                return;
            // A hold that came from a former roll pays its cost in proportion to that chance.
            double scale = _rollChance is double c ? Math.Clamp(c, 0, 1) : 1;
            _rollChance = null;
            _holds.Add(new HeldMove(cardId, action is { } a ? $"{(int)a}:" : null, rule, HoldCost(rule, action) * scale));
            Interlocked.Increment(ref HoldsRecorded);
            HoldsByRule.AddOrUpdate(rule, 1, (_, n) => n + 1);
        }

        /// <summary>A card the brain wouldn't pick at this card pick (a search, a target), held back by this rule: lines that pick it pay the rule's cost.</summary>
        protected void HoldPick(int cardId, string rule)
        {
            if (cardId <= 0)
                return;
            _holds.Add(new HeldMove(cardId, "card:", rule, HoldCost(rule)));
            Interlocked.Increment(ref HoldsRecorded);
            HoldsByRule.AddOrUpdate(rule, 1, (_, n) => n + 1);
        }

        /// <summary>
        /// Record a search hold whose cost is scaled by the estimated chance, clamped to the range 0–1.
        /// </summary>
        protected void HoldScaled(int cardId, MainAction? action, string rule, double chance)
        {
            if (cardId <= 0 || chance <= 0)
                return;
            _holds.Add(new HeldMove(cardId, action is { } a ? $"{(int)a}:" : null, rule, HoldCost(rule, action) * Math.Clamp(chance, 0, 1)));
            Interlocked.Increment(ref HoldsRecorded);
            HoldsByRule.AddOrUpdate(rule, 1, (_, n) => n + 1);
        }

        /// <summary>
        /// The cutoff used by strict chance comparisons so the configured threshold itself qualifies.
        /// </summary>
        protected static double RollAt => HoldChanceForBrain - 1e-9;

        // The next recorded hold consumes this chance to scale its search cost.
        private double? _rollChance;

        /// <summary>Minimum estimated chance for the brain to hold a move.</summary>
        [Tunable("A former dice roll: the brain holds the move itself when the chance is at least this (the search pays the cost in proportion either way).")]
        public static readonly Tuned<double> HoldChanceForBrain = new(0.5);

        /// <summary>A hold on answers whose key starts with this prefix ("chain:" for a chain window's answers).</summary>
        protected void HoldKey(int cardId, string prefix, string rule)
        {
            if (cardId <= 0)
                return;
            _holds.Add(new HeldMove(cardId, prefix, rule, HoldCost(rule)));
            Interlocked.Increment(ref HoldsRecorded);
            HoldsByRule.AddOrUpdate(rule, 1, (_, n) => n + 1);
        }

        /// <summary>Holds recorded by any brain (the real one and the search twins), for the bench.</summary>
        public static long HoldsRecorded;
        /// <summary>Holds recorded, by rule (for the bench).</summary>
        public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> HoldsByRule = new();

        /// <summary>Records that the brain held back attacking with this monster.</summary>
        protected void HoldAttack(int cardId, string rule)
        {
            if (cardId > 0)
                _holds.Add(new HeldMove(cardId, "attack:", rule, HoldCost(rule)));
        }

        /// <summary>Records that the brain holds back leaving the Battle Phase (Main Phase 2 / end the turn): it has an attack to make.</summary>
        protected void HoldBattleExit(string rule)
        {
            HoldPhaseMove("main2", rule);
            HoldPhaseMove("end", rule);
        }

        /// <summary>Records that the brain holds back a card-less move ("battle", "main2", "end") by this rule.</summary>
        protected void HoldPhaseMove(string key, string rule)
        {
            if (!_holds.Moves.Any(h => h.CardId == 0 && h.Prefix == "=" + key))
                _holds.Add(new HeldMove(0, "=" + key, rule, HoldCost(rule)));
        }

        internal Dictionary<string, (double Cost, string Rule)> HoldsFor(IEnumerable<string> keys) =>
            _holds.ForOptions(keys);

        private sealed class DecisionHolds
        {
            private readonly List<HeldMove> _holds = new();

            internal IReadOnlyList<HeldMove> Moves => _holds;
            internal void Clear() => _holds.Clear();
            internal void ClearChain() => _holds.RemoveAll(hold => hold.Prefix == "chain:");
            internal void Add(HeldMove move) => _holds.Add(move);

            /// <summary>The held moves among these option keys: key -> (cost, rule). Empty when none.</summary>
            internal Dictionary<string, (double Cost, string Rule)> ForOptions(IEnumerable<string> keys)
            {
                var result = new Dictionary<string, (double, string)>();
                if (_holds.Count == 0)
                    return result;
                static int Canon(int id) => SearchHost.CanonicalId(id) is > 0 and var official ? official : id;
                foreach (string key in keys)
                {
                    // Card-less holds (leaving the Battle Phase) match their key exactly.
                    var exact = _holds.FirstOrDefault(h => h.CardId == 0 && h.Prefix == "=" + key);
                    if (exact.Rule != null)
                    {
                        result[key] = (exact.Cost, exact.Rule);
                        continue;
                    }
                    int id = SearchActions.KeyCardId(key);
                    if (id <= 0)
                        continue;
                    int canon = Canon(id);
                    foreach (var hold in _holds)
                    {
                        bool prefixOk = hold.Prefix == null ? !key.StartsWith("attack:") && !key.StartsWith("bact:") : key.StartsWith(hold.Prefix);
                        if (prefixOk && Canon(hold.CardId) == canon)
                        {
                            result[key] = (hold.Cost, hold.Rule);
                            break;
                        }
                    }
                }
                return result;
            }
        }
    }
}
