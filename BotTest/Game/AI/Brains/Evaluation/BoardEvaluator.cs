using BotTest.Game.AI.Search;
using DuelSim.Engine;
using OmegaBotWrapper.Logging;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>Where a card of ours stands, for the deck brain's own card values (DeckBotBrain.SearchCardBonus).</summary>
    internal enum CardPlace { Hand, Field, Set, Grave }

    /// <summary>
    /// Scores each MCTS line in card units relative to the starting position, with fixed scores for
    /// sure wins and losses. Cards count by their effects and current ATK together
    /// (EffectEvaluator, never printed ATK), plus what our deck brain says its own cards are worth where they stand
    /// (a Treeborn Frog in the graveyard, Kalut in hand). Life points mostly at the low end. Runs on search
    /// threads: reads only card data and the line's end position.
    /// </summary>
    internal sealed partial class BoardEvaluator
    {
        internal bool RewardGladiatorBattles { get; init; }
        internal Func<bool, OmegaBotWrapper.Enum.DuelPhase, SideSummary, bool>? BackrowDoomRule { get; init; }
        /// <summary>Our deck is Machina Jinzo: MST may target our own Future Fusion in the Draw Phase (DeckBotBrain.SearchMstOwnFutureFusion).</summary>
        internal bool MstOwnFutureFusion { get; init; }
        /// <summary>The deck brain's pick among the good DARK discards a deck send may take (DeckBotBrain.SearchDeckSendPick); null: any.</summary>
        internal Func<int[], IReadOnlyCollection<int>, int[]>? DeckSendPick { get; init; }
        /// <summary>Weight of a card's effect points (EffectEvaluator: a searcher or negate ~4) next to its body.</summary>
        [Tunable("Weight of a card's remaining effect points on the field, including unused effects on set monsters.")]
        private static readonly Tuned<double> FieldEffectWeight = new(0.5), HeldEffectWeight = new(0.1);

        [Tunable("Additional card units for a face-up Stardust Dragon with active effects.")]
        public static readonly Tuned<double> StardustFieldBonus = new(2.0);

        [Tunable("Additional card units for a face-up monster with an active battle recruitment effect.")]
        public static readonly Tuned<double> BattleRecruitmentFieldBonus = new(0.5);

        [Tunable("Card units added for our face-up Red Dragon Archfiend (effects not negated) unless they have 2 or more Defense Position monsters for it to destroy. User, 2026-12-11: its effect is so bad that it counts as almost nothing net of it.")]
        public static readonly Tuned<double> RedDragonDrawbackPenalty = new(-4.2);

        [Tunable("A face-up monster whose effect costs a Tribute (Substitoad) keeps this share of its field-effect worth once nothing cheap of ours is left to pay it: the effect is spent by the end of the turn, so tributing it for the last frog costs little. With a cheap monster on our side (worth at most ExpendableTributeCost) it keeps all of it, so the cheap ones go first. User, 2026-12-14.")]
        public static readonly Tuned<double> NoFodderEffectShare = new(0.1);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> TributeCostCards = new();

        /// <summary>Its text has an effect that Tributes a monster to Special Summon ("You can Tribute 1 monster to Special Summon ..."), not any Tribute cost.</summary>
        private static bool EffectCostsTribute(int code) =>
            TributeCostCards.GetOrAdd(code, c => OmegaBotWrapper.CardDatabase.TryGetCached(c, out var data) && data.CardText is { } text &&
                                                 TargetEffects.Effects(text).Any(e => e.TributeFilter != null && e.Kind == TargetEffects.Kind.Summon));

        internal static double MonsterFieldEffect(int code, double points) =>
            FieldEffectWeight * Taper(points) + (SearchHost.Is(code, StardustDragon) ? StardustFieldBonus : 0) +
            (EffectEvaluator.IsBattleRecruiter(code) ? BattleRecruitmentFieldBonus : 0);

        // Another monster on this side, worth no more than an expendable tribute (a Treeborn, a Dupe Frog): something to pay a Tribute cost with.
        private bool HasCheapFodder(SideSummary s, int self, int side)
        {
            for (int j = 0; j < s.Monsters.Count; j++)
            {
                if (j == self)
                    continue;
                var other = s.Monsters[j];
                // User, 2026-12-14: a Dupe Frog stays for the lock, never fodder; a Swap Frog always is (it bounces back to the hand).
                // Two Substitoads are the lone-Substitoad case: neither is fodder that keeps the other's value, both stay cheap.
                if (SearchHost.Is(other.Code, DupeFrog) || EffectCostsTribute(other.Code))
                    continue;
                if (SearchHost.Is(other.Code, SwapFrog))
                    return true;
                double worth = MonsterBase + AtkValue(Power(other)) + (other.FaceUp && !other.Negated ? MonsterFieldEffect(other.Code, _values.Get(other.Code, side).Field) : 0);
                if (worth <= DeckBotBrain.ExpendableTributeCost)
                    return true;
            }
            return false;
        }

        /// <summary>A monster in the graveyard without a graveyard effect: this share of its field worth.</summary>
        [Tunable("A monster in the graveyard without a graveyard effect (or an override): this share of its field worth (face-up, printed ATK, field effects). Spells/traps without one: 0. User, 2026-11-18.")]
        public static readonly Tuned<double> GraveMonsterShare = new(0.025); // user, 2026-11-18: 2.5% (5% "feels a little high")

        /// <summary>Effect points are linear up to this, then taper (see Taper).</summary>
        [Tunable("Effect points are linear up to this, then taper (see Taper).")]
        public static readonly Tuned<double> TaperStart = new(3);
        /// <summary>How slowly the taper bends: 1 puts Absolute Zero (5.25 points with the "all" factor) at 3.45, Stardust (9) at 4.1, Shura (10) at 4.2.</summary>
        [Tunable("How slowly the taper bends: 1 puts Absolute Zero (5.25 points with the \"all\" factor) at 3.45, Stardust (9) at 4.1, Shura (10) at 4.2.")]
        public static readonly Tuned<double> TaperScale = new(1);

        /// <summary> Effect points after tapering: x up to TaperStart, then TaperStart + TaperScale * ln(1 + (x -
        /// TaperStart) / TaperScale).
        /// </summary>
        public static double Taper(double points) =>
            points <= TaperStart ? Math.Max(0, points) : TaperStart + TaperScale * Math.Log(1 + (points - TaperStart) / TaperScale);

        /// <summary>Baseline logistic scale used for comparison in the Texel fitter.</summary>
        [Tunable("Baseline logistic scale used for comparison in the Texel fitter.")]
        public static readonly Tuned<double> Scale = new(3);

        internal const double TerminalScore = 20;

        private readonly CardValues _values;
        private readonly Func<int, CardPlace, double>? _cardBonus;
        private readonly int _unknownCards;
        private readonly double _explosiveness;

        /// <param name="cardBonus">The deck brain's own value of one of its cards where it stands (DeckBotBrain.SearchCardBonus).</param>
        /// <param name="unknownCards">Their hand cards we know nothing about: not played in
        /// the lines (no guessing), counted by the threat term instead.</param>
        /// <param name="explosiveness">How likely their deck is to have a big turn (0-1, the deck read; 0.5 when unknown).</param>
        public BoardEvaluator(CardValues values, Func<int, CardPlace, double>? cardBonus,
            int unknownCards = 0, double explosiveness = 0.5)
        {
            _values = values;
            _cardBonus = cardBonus;
            _unknownCards = unknownCards;
            _explosiveness = explosiveness;
        }

        internal BoardEvaluator(CardValues values, Func<int, CardPlace, double>? cardBonus, SearchView view,
            Func<SideSummary, int>? graveSetup, int unknownCards = 0, double explosiveness = 0.5)
            : this(values, cardBonus, unknownCards, explosiveness)
        {
            OwnDeck = view.OwnDeck;
            OwnHand = view.OwnHand;
            OwnGrave = view.OwnGrave;
            OwnBanished = view.OwnBanished;
            OwnMonsters = view.OwnMonsters.Select(c => c.Code).Where(c => c > 0).ToList();
            GraveSetup = graveSetup;
            FacingGladiators = view.TheirDeckIsGladiator();
        }

        /// <summary>Each unknown card's share of the risk to our board (the explosiveness scales it). Tune from logs.</summary>
        [Tunable("Each unknown card's share of the risk to our board (the explosiveness scales it). Tune from logs.")]
        public static readonly Tuned<double> UnknownCardRisk = new(0.08);

        [Tunable("Their unknown cards' risk scales with this plus their deck's explosiveness (0.5 + explosiveness).")]
        public static readonly Tuned<double> ExplosivenessBase = new(0.5);

        /// <summary>How much we have to press: the risk tolerance above its base, 0-1 (DeckBotBrain.RiskPressNow, CSV S13). Fear of their
        /// cards drops by up to 60% (RiskDiscount) and damage to them counts up to double.</summary>
        public double RiskPress { get; init; }

        /// <summary>Their life points as the search began: gains above this count for nothing. 0: not
        /// set.</summary>
        public int TheirStartLp { get; init; }
        /// <summary>The deck brain's next-turn value of our side at the end of a line, given the cards we activated in our turn
        /// (DeckBotBrain.SearchNextTurnValue).</summary>
        public Func<SideSummary, IReadOnlyCollection<int>, double>? NextTurnValue { get; init; }
        /// <summary>The deck brain's cards on our field lost later regardless as our turn ends (Future Fusion's Overdragon), given the cards
        /// we activated in our turn: which codes are lost, or null for none (DeckBotBrain.SearchFieldLostAfterTurn).</summary>
        public Func<SideSummary, IReadOnlyCollection<int>, Func<int, bool>?>? FieldLostAfterTurn { get; init; }
        /// <summary>Our life points at the decision: the life points we lose by the end of a line count against it (OwnDamageShare).</summary>
        public int OurStartLp { get; init; }

        [Tunable("Our life points lost by the end of a line count against it at this share of DamageBonusPer1000 (continuous: 0.5 x 0.1 per 1000 = 0.05 per 1000 lost). User, 2026-11-18: \"make it count 50% of the opponent's one\".")]
        public static readonly Tuned<double> OwnDamageShare = new(0.8333); // taking damage doubled to 0.10 per 1000 (0.8333 x 0.12); was 0.5 x 0.1

        /// <summary>Bonus in card units for each card we draw after the searched decision.</summary>
        [Tunable("Bonus in card units for each card we draw after the searched decision.")]
        public static readonly Tuned<double> DrawBonus = new(0.5);

        /// <summary>Scale for the change in counted field cards, hand value, and Graveyard value.</summary>
        [Tunable("Scale for CardAdvantageDelta. At 1, known hand cards and set traps use their hand value, and other field cards count as one.")]
        public static readonly Tuned<double> PlusOneBonus = new(1.0);

        [Tunable("The base value of a known hand card in CardAdvantageDelta, before effects and printed ATK.")]
        public static readonly Tuned<double> HandCardBase = new(0.8);

        [Tunable("Printed monster ATK is divided by this before adding it to held effect points.")]
        public static readonly Tuned<double> HandAtkScale = new(2000);

        /// <summary>Additional card units for each Vayu pair that can summon a Synchro from the Extra Deck.</summary>
        public const double LiveVayuPairBonus = 0.6;
        internal const string LiveVayuPairPart = "Live Vayu pairs";

        /// <summary>Our cards minus theirs, with standalone Graveyard values and live Vayu pairs scored separately.</summary>
        internal readonly record struct AdvantageCounts(int OurHand, int TheirHand, int OurMonsters, int TheirMonsters,
            int OurSpells, int TheirSpells, int GravePairs, double OurHandAdjustment, double TheirHandAdjustment,
            double OurSetTrapAdjustment, double TheirSetTrapAdjustment,
            double OurGraveValue, double TheirGraveValue, double PressuringHandValue, double PressuringGraveValue)
        {
            public double Net => OurHand - TheirHand + MonsterCardValue * (OurMonsters - TheirMonsters) + OurSpells - TheirSpells +
                LiveVayuPairBonus * GravePairs + OurGraveValue - TheirGraveValue;
        }

        public double CardAdvantage(SideSummary ours, SideSummary theirs) => CountAdvantage(ours, theirs).Net;

        /// <summary>
        /// Each side's whole card advantage score, as CardAdvantageDelta counts it (Mcts.Score): hand
        /// count and hand values, non-token monsters at MonsterCardValue, spells/traps on the field and set trap
        /// values, graveyard values and live Vayu pairs, scaled by PlusOneBonus. For the strategic state
        /// (StandingState).
        /// </summary>
        public (double Ours, double Theirs) CardAdvantageScores(SideSummary ours, SideSummary theirs)
        {
            var c = CountAdvantage(ours, theirs);
            double our = c.OurHand + c.OurHandAdjustment + MonsterCardValue * c.OurMonsters + c.OurSpells + c.OurSetTrapAdjustment +
                         LiveVayuPairBonus * c.GravePairs + c.OurGraveValue;
            double their = c.TheirHand + c.TheirHandAdjustment + MonsterCardValue * c.TheirMonsters + c.TheirSpells + c.TheirSetTrapAdjustment +
                           c.TheirGraveValue;
            return (our * PlusOneBonus, their * PlusOneBonus);
        }

        internal AdvantageCounts CountAdvantage(SideSummary ours, SideSummary theirs, bool pressuring = false)
        {
            ours = ScoringSide(ours);
            static int Monsters(SideSummary s)
            {
                int count = 0;
                for (int i = 0; i < s.Monsters.Count; i++)
                    if ((s.Monsters[i].Type & 0x4000) == 0 && s.DariusRevives?.Contains(i) != true)
                        count++;
                return count;
            }
            double ourGraveValue = ours.GraveCodes.Where(code => code > 0).Sum(code => GraveValue(code, 0));
            double theirGraveValue = theirs.GraveCodes.Where(code => code > 0).Sum(code => GraveValue(code, 1));
            // A live pair adds the option to summon; each card keeps its standalone graveyard value.
            int gravePairs = GraveSetup != null && ours.ExtraCodes.Count > 0
                ? GraveSetup(ours)
                : 0;
            return new(ours.Hand, theirs.Hand, Monsters(ours), Monsters(theirs), ours.SpellCodes.Count - ours.DeadCalls, theirs.SpellCodes.Count - theirs.DeadCalls,
                gravePairs, HandAdjustment(ours, 0), HandAdjustment(theirs, 1),
                SetTrapAdjustment(ours, 0), SetTrapAdjustment(theirs, 1),
                ourGraveValue, theirGraveValue,
                pressuring ? ours.HandCodes.Where(IsMonster).Sum(code => HandCardValue(code, 0)) : 0,
                pressuring ? ourGraveValue + LiveVayuPairBonus * gravePairs : 0);
        }

        internal void AdvantageByCard(SideSummary summary, int player, bool pressuring, Action<string, double> add)
        {
            var side = player == 0 ? ScoringSide(summary) : summary;
            void Card(string zone, int code, double value)
            {
                if (value != 0)
                    add(zone + SubPart + (code <= 0 || SearchView.IsStandIn(code) ? "Unknown card" : CardNames.GetWithId(code)), value);
            }
            foreach (int code in side.HandCodes)
            {
                double value = HandCardValue(code, player, side.Monsters.Count, side.NormalSummonAvailable);
                if (player == 0 && pressuring && IsMonster(code))
                    value += HandCardValue(code, 0) * Mcts.PressuringReserveWeight;
                Card("Hand", code, value);
            }
            Card("Hand", 0, side.Hand - side.HandCodes.Count);
            for (int i = 0; i < side.Monsters.Count; i++)
            {
                var monster = side.Monsters[i];
                if ((monster.Type & 0x4000) == 0 && side.DariusRevives?.Contains(i) != true)
                    Card("Monsters", monster.Code, MonsterCardValue);
            }
            int dead = side.DeadCalls;
            foreach (var spell in side.SpellCodes)
                if (!(spell.FaceUp && dead > 0 && SearchHost.Is(spell.Code, CallOfTheHaunted) && dead-- > 0))
                    Card("Spells/traps", spell.Code, !spell.FaceUp && IsKnownTrap(spell.Code) ? HandCardValue(spell.Code, player) : 1);
            double graveWeight = player == 0 && pressuring ? 1 + Mcts.PressuringReserveWeight : 1;
            foreach (int code in side.GraveCodes.Where(code => code > 0))
                Card("Graveyard", code, GraveValue(code, player) * graveWeight);
            if (player == 0 && GraveSetup != null && side.ExtraCodes.Count > 0)
                add("Graveyard" + SubPart + LiveVayuPairPart, LiveVayuPairBonus * GraveSetup(side) * graveWeight);
        }

        /// <param name="holderMonsters">Monsters on the holder's field, for a hand correction that lifts when it can be Tribute Summoned
        /// (CardRuleRegistry.TributableHandCorrection); null: unknown, the correction applies.</param>
        internal double HandCardValue(int code, int side, int? holderMonsters = null, bool normalSummonAvailable = true)
        {
            // Unknown opponent cards already count as one each. Keep their value at one until we know the card.
            if (code <= 0 || SearchView.IsStandIn(code) || SearchHost.Cards.Get(code) is not { } printed)
                return 1;
            int atk = (printed.Type & 0x1) != 0 ? printed.Attack : 0;
            var value = _values.Get(code, side);
            // Our cards with searches / Special Summons / sends from a zone: valued by what they can fetch now
            // (TargetEffects), not keyword points. A spell or trap of this kind has no base value: it is worth what
            // it turns into. (Their cards: we don't know their deck, so keyword points as before. Re-entered while
            // valuing its own targets: the same.)
            if (side == 0 && value.HasTargetEffects && OwnDeck != null && (_valuing ??= new()).Add(code))
            {
                try
                {
                    bool spellOrTrap = (printed.Type & 0x1) == 0;
                    return (spellOrTrap ? 0 : HandCardBase) + HeldEffectWeight * Taper(value.HeldUntargeted + atk / HandAtkScale) +
                        TargetEffectWeight * TargetEffectValue(code, spellOrTrap) + Bonus(code, CardPlace.Hand, side);
                }
                finally
                {
                    _valuing.Remove(code);
                }
            }
            double conditional = CardRuleRegistry.TributableHandCorrection(code, holderMonsters ?? 0, normalSummonAvailable: holderMonsters != null && normalSummonAvailable);
            return HandCardBase + HeldEffectWeight * Taper(Math.Max(0, value.Held + conditional) + atk / HandAtkScale) + Bonus(code, CardPlace.Hand, side);
        }

        /// <summary>Our zones at the decision (the search's view): what a held search / Special Summon / send can fetch "at that moment".</summary>
        public IReadOnlyCollection<int>? OwnDeck { get; init; }
        public IReadOnlyCollection<int>? OwnHand { get; init; }
        public IReadOnlyCollection<int>? OwnGrave { get; init; }
        public IReadOnlyCollection<int>? OwnBanished { get; init; }
        /// <summary>Our monsters at the decision (codes): what can pay a Tribute cost.</summary>
        public IReadOnlyCollection<int>? OwnMonsters { get; init; }

        [Tunable("Scale on the value of a held card's searches / Special Summons / sends from a zone (TargetEffects), in card units. User, 2026-11-24: a monster is worth its best target, a spell or trap its average target (no base value); a discard cost only has to be payable.")]
        public static readonly Tuned<double> TargetEffectWeight = new(1.0);

        // Cards whose hand value is being worked out on this thread: valuing its own targets or costs comes back to them (Dark Grepher's
        // discard cost is another Dark Grepher), and those count by their keyword points instead.
        [ThreadStatic] private static HashSet<int>? _valuing;
        // Worked out once per card per search (one evaluator per search, its zones fixed at the decision).
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, double> _targetValue = new();

        /// <summary> What a held card's searches / Special Summons from a zone / sends from the deck are worth now
        /// (card units): per effect, the best target for a monster or the average target for a spell or trap, when
        /// its discard cost can be paid. A searched card counts at its hand value, a summoned monster at its worth
        /// on the field (a card on the field plus its body and field effects) less what it was worth where it came
        /// from, a sent card at its GY value. Return from the Different Dimension: its five best banished monsters
        /// together.
        /// </summary>
        internal double TargetEffectValue(int code, bool spellOrTrap) =>
            _targetValue.GetOrAdd(code, c => ComputeTargetValue(c, spellOrTrap));

        private double ComputeTargetValue(int code, bool spellOrTrap)
        {
            if (SearchHost.Cards.Get(code)?.Text is not { } text)
                return 0;
            bool Fits(string filter, int id) => SearchHost.Cards.Get(id) is { } c && TargetEffects.Fits(filter, c);
            double total = 0;
            foreach (var effect in TargetEffects.Effects(text))
            {
                // A discard cost only has to be payable: the card paid leaves the hand when the effect is used, and
                // the score loses it then. Taking it off here too charged it twice and made Dark Grepher cheap to
                // discard.
                if (effect.CostFilter is { } costFilter && !Without(OwnHand, code).Any(id => Fits(costFilter, id)))
                    continue;
                // A Tribute cost is taken off: the cheapest monster that pays it, what it's lost on the field less
                // what it's worth in the GY (Treeborn: almost free). Our monsters at the decision, and the card
                // itself once it's out unless the text excludes it.
                double tributeCost = 0;
                if (effect.TributeFilter is { } tributeFilter)
                {
                    var payers = (OwnMonsters ?? Array.Empty<int>()).Where(id => Fits(tributeFilter, id)).ToList();
                    if (!System.Text.RegularExpressions.Regex.IsMatch(tributeFilter, @"\bother\b|except this card", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
                        Fits(tributeFilter, code))
                        payers.Add(code);
                    if (payers.Count == 0)
                        continue;
                    tributeCost = payers.Min(id => Math.Max(0, FieldWorth(id) - GraveValue(id, 0)));
                }
                var values = new List<double>();
                void From(IEnumerable<int>? zone, Func<int, double> worth)
                {
                    if (zone == null)
                        return;
                    foreach (int id in zone.Distinct())
                        if (Fits(effect.Filter, id))
                            values.Add(worth(id));
                }
                switch (effect.Kind)
                {
                    case TargetEffects.Kind.Search:
                        From(OwnDeck, id => HandCardValue(id, 0));
                        break;
                    case TargetEffects.Kind.Send:
                        From(OwnDeck, id => GraveValue(id, 0));
                        break;
                    case TargetEffects.Kind.ReturnBanished:
                        From(OwnBanished?.Where(id => SearchHost.Cards.Get(id) is { } c && (c.Type & 0x1) != 0), FieldWorth);
                        break;
                    default:
                        if ((effect.From & TargetEffects.Zone.Deck) != 0)
                            From(OwnDeck, FieldWorth);
                        if ((effect.From & TargetEffects.Zone.Hand) != 0)
                            From(Without(OwnHand, code), id => FieldWorth(id) - HandCardValue(id, 0));
                        if ((effect.From & TargetEffects.Zone.Grave) != 0)
                            From(OwnGrave, id => FieldWorth(id) - GraveValue(id, 0));
                        break;
                }
                if (values.Count == 0)
                    continue;
                double target = effect.Kind == TargetEffects.Kind.ReturnBanished ? values.OrderByDescending(v => v).Take(5).Sum()
                    : spellOrTrap ? values.Average() : values.Max();
                total += Math.Max(0, target - tributeCost);
            }
            return total;
        }

        // A monster brought out: a card on the field (CardAdvantageDelta) plus its body and field effects (BoardScore).
        private double FieldWorth(int id)
        {
            if (SearchHost.Cards.Get(id) is not { } card || (card.Type & 0x1) == 0)
                return 0;
            return PlusOneBonus * MonsterCardValue + MonsterBase + AtkValue(card.Attack) + MonsterFieldEffect(id, _values.Get(id, 0).Field) + Bonus(id, CardPlace.Field, 0);
        }

        [Tunable("A known War Chariot of theirs negates our monster effect in a line when that monster is worth at least this share of a plain 2000-ATK monster on the field. User, 2026-12-08.")]
        public static readonly Tuned<double> NegationTargetShare = new(0.5);

        /// <summary>Whether this monster of ours is worth their negating its effect.</summary>
        public bool WorthTheirNegation(int code) =>
            FieldWorth(code) >= NegationTargetShare * (PlusOneBonus * MonsterCardValue + MonsterBase + AtkValue(2000));

        [Tunable("Their trap used up or removed in a line (fired on a lesser monster, destroyed): the line earns this share of the worth of our best monster it could have hit and didn't (on the field, in hand, or able to come back from the GY). Their traps only: ours are scored as before. User, 2026-12-04.")]
        public static readonly Tuned<double> TrapDrainCredit = new(0.75);

        [Tunable("Relative value: our total card value (card advantage score plus board score, card units) at which our cards count at face value. Below it they count more (careful), above it less (riskier). User, 2026-12-04.")]
        public static readonly Tuned<double> RelativeValueReference = new(5.5);
        [Tunable("Relative value: how strongly our cards' worth follows (reference / our total). 0 turns relative value off; 1 is fully proportional.")]
        public static readonly Tuned<double> RelativeValuePower = new(0.5);
        [Tunable("Relative value: the lowest our cards' worth is scaled to (plenty spare).")]
        public static readonly Tuned<double> RelativeValueMin = new(0.7);
        [Tunable("Relative value: the highest our cards' worth is scaled to (little left).")]
        public static readonly Tuned<double> RelativeValueMax = new(1.5);

        /// <summary>Our side's whole worth at a position: its card advantage score (CardAdvantageScores) plus its board score.</summary>
        internal double OurTotalValue(SideSummary ours, SideSummary theirs) =>
            CardAdvantageScores(ours, theirs).Ours + OurBoardValue(ours, theirs);

        /// <summary>Our board score as Evaluate counts it.</summary>
        internal double OurBoardValue(SideSummary ours, SideSummary theirs) => BoardScore(ScoringSide(ours), 0, theirs);

        /// <summary>
        /// Relative value (user, 2026-12-04): the factor on our own cards' worth at a decision, from how much we have:
        /// (reference / total)^power, clamped. Fixed for the decision, so a line can't change its own scaling.
        /// </summary>
        internal double OurValueScale(double total) =>
            RelativeValuePower <= 0 ? 1
                : Math.Clamp(Math.Pow(RelativeValueReference / Math.Max(0.5, total), RelativeValuePower), RelativeValueMin, RelativeValueMax);

        /// <summary>What a removal trap of theirs could hit: the lowest ATK it reaches, and whether our monsters already on the
        /// field count (user, 2026-12-04: Bottomless and Torrential hit summons, so removing them protects only what's still
        /// to come, in hand or GY; Mirror Force, D-Prison and the rest hit monsters already out too). Null when it isn't one.</summary>
        private static (int MinAtk, bool Field)? TrapReach(int code) =>
            SearchHost.Is(code, MirrorForce) || SearchHost.Is(code, SakuretsuArmor) || SearchHost.Is(code, RaigekiBreak) ||
            SearchHost.Is(code, IcarusAttack) || SearchHost.Is(code, DimensionalPrison) || SearchHost.Is(code, CompulsoryEvacuationDevice) ? (0, true)
            : SearchHost.Is(code, BottomlessTrapHole) ? (1500, false)
            : SearchHost.Is(code, TorrentialTribute) ? (0, false)
            : null;

        /// <summary>
        /// The credit for their removal traps gone from their field during the line (fired, or destroyed, whatever stopped
        /// them, Stardust Dragon included: it's gone for next turn; not bounced to their hand or deck): each earns the worth
        /// (FieldWorth) of our best monster it could have hit that is still ours at the end (on the field where the trap reaches
        /// it, in hand, or in the GY able to come back); each monster credited once.
        /// An Icarus that was never offered against our board in the line earns no credit.
        /// </summary>
        internal double TrapDrainValue(SideSummary theirStart, SideSummary theirEnd, SideSummary oursEnd, bool icarusCouldFire, List<string>? why)
        {
            if (TrapDrainCredit <= 0)
                return 0;
            var left = theirEnd.SpellCodes.Where(s => !s.FaceUp).Select(s => s.Code).ToList();
            // Bounced back to their hand or deck (Brionac, Compulsory on a set card): not gone, they can set it again.
            var back = theirEnd.HandCodes.Concat(theirEnd.DeckCodes).ToList();
            foreach (int code in theirStart.HandCodes.Concat(theirStart.DeckCodes))
                back.Remove(code);
            var drained = new List<int>();
            foreach (var (code, faceUp) in theirStart.SpellCodes)
                if (!faceUp && TrapReach(code) != null && !left.Remove(code) && !back.Remove(code) &&
                    (icarusCouldFire || !SearchHost.Is(code, IcarusAttack)))
                    drained.Add(code);
            if (drained.Count == 0)
                return 0;
            var candidates = new List<(int Code, int Atk, double Worth, string Where)>();
            foreach (var m in oursEnd.Monsters)
                if ((m.Type & 0x4000) == 0)
                    candidates.Add((m.Code, m.Attack, FieldWorth(m.Code), "field"));
            foreach (int code in oursEnd.HandCodes.Where(IsMonster))
                candidates.Add((code, SearchHost.Cards.Get(code)!.Attack, FieldWorth(code), "hand"));
            foreach (int code in oursEnd.GraveCodes.Where(ComesBack))
                candidates.Add((code, SearchHost.Cards.Get(code)!.Attack, FieldWorth(code), "GY"));
            double total = 0;
            foreach (int trap in drained)
            {
                var (minAtk, field) = TrapReach(trap)!.Value;
                var best = candidates.Where(c => c.Atk >= minAtk && (field || c.Where != "field")).OrderByDescending(c => c.Worth).FirstOrDefault();
                if (best.Code == 0 || best.Worth <= 0)
                    continue;
                candidates.Remove(best);
                total += best.Worth;
                why?.Add($"  (their {CardNames.Get(trap)} used up: credit {best.Worth * TrapDrainCredit:0.00} for {CardNames.Get(best.Code)} ({best.Where}), safe from it)");
            }
            return total * TrapDrainCredit;
        }

        // A zone without one copy of this card (it can't fetch or pay with itself).
        private static List<int> Without(IReadOnlyCollection<int>? zone, int code)
        {
            var left = zone?.ToList() ?? new List<int>();
            left.Remove(code);
            return left;
        }


        // Their hand is scored with their field: a card whose hand correction lifts when its holder can Tribute Summon it (Tytannial) sees
        // their monster count and whether their Normal Summon is still available (SideSummary.NormalSummonAvailable).
        private double HandAdjustment(SideSummary side, int player) =>
            side.HandCodes.Sum(code => HandCardValue(code, player, side.Monsters.Count, side.NormalSummonAvailable) - 1);

        private double SetTrapAdjustment(SideSummary side, int player) =>
            side.SpellCodes.Where(card => !card.FaceUp && IsKnownTrap(card.Code))
                .Sum(card => HandCardValue(card.Code, player) - 1);

        private static bool IsMonster(int code) =>
            code > 0 && !SearchView.IsStandIn(code) && SearchHost.Cards.Get(code) is { } card && (card.Type & 0x1) != 0;

        private static bool IsKnownTrap(int code) =>
            code > 0 && !SearchView.IsStandIn(code) && SearchHost.Cards.Get(code) is { } card && (card.Type & 0x4) != 0;

        private static SideSummary ScoringSide(SideSummary side)
        {
            if (!side.HandCodes.Contains(SearchView.InertCard) && !side.GraveCodes.Contains(SearchView.InertCard))
                return side;
            var hand = side.HandCodes.Where(code => !SearchView.IsStandIn(code)).ToList();
            var grave = side.GraveCodes.Where(code => !SearchView.IsStandIn(code)).ToList();
            return side with { Hand = hand.Count, HandCodes = hand, Grave = grave.Count, GraveCodes = grave };
        }

        public double RiskDiscount => 1 - RiskDiscountMax * Math.Clamp(RiskPress, 0, 1);

        /// <summary>The chances their unknown set cards hold these (the brain's backrow read; 0 under Jinzo / Royal Decree).</summary>
        public double MirrorForceChance { get; init; }
        /// <summary>Their unknown set spells/traps: each a card of theirs (their risk to our board is Backrow's, not Threat's).</summary>
        public int UnknownSets { get; init; }
        public double TorrentialChance { get; init; }
        /// <summary>The chance one of them is any other stopper (Bottomless, D-Prison, Sakuretsu...), beyond the two above.</summary>
        public double OtherStopChance { get; init; }

        [Tunable("A line that attacked gets this much extra (card units) per 1000 damage dealt in our turn, in proportion (no cap). Small: damage is mostly the clock's business.")]
        public static readonly Tuned<double> DamageBonusPer1000 = new(0.12); // user, 2026-11-19: +20%

        [Tunable("A line that wins: this many card units on top of its position, times the chance the win really works (WinChance). Large.")]
        public static readonly Tuned<double> WinBonus = new(10);
        [Tunable("A won line: each card of ours it used up costs this much (card units) in the win's part of its score; the board it leaves doesn't count there (user, 2026-11-18).")]
        public static readonly Tuned<double> WinCardCost = new(1.0);

        /// <summary>
        /// The chance a win found in a line really happens: none of their unknown set cards is a stopper that would have fired (the lines never
        /// fire them): Mirror Force (if we attacked), Torrential Tribute, and any other stopper (Bottomless, D-Prison...), each at the deck
        /// read's chance. Their hand traps (Honest, Gorz) aren't counted here yet.
        /// </summary>
        public double WinChance(bool attacked, SideSummary? theirsAtEnd = null, SideSummary? oursAtEnd = null, bool? firstDirectHitLethal = null,
            bool usedMonsterEffect = false, bool summonedIntoTraps = false)
        {
            static double Not(double p) => 1 - Math.Clamp(p, 0, 1);
            // Every set card they had as the decision began counts, even one the line destroyed: they can chain it
            // on the way. While a face-up Jinzo / Royal Decree negates traps, only the stoppers that aren't traps
            // (Book of Moon...) can.
            bool trapsOff = theirsAtEnd is { } th && oursAtEnd is { } ou && TrapsNegatedIn(ou, th);
            // A set card we know (seen or hunched) is certain. One that needs our attack or summon is gone if the line destroyed
            // it; the others could be chained to their own destruction, so having had it counts.
            bool Seen(Func<int, bool> test) => PricesTheirSetCards && SeenSets.Any(test);
            bool StillDown(Func<int, bool> test) => theirsAtEnd is { } end ? KnownDown(end, test) : Seen(test);
            double mirror = trapsOff ? 0 : StillDown(IsMirrorForce) ? 1 : MirrorForceChance;
            // A summon made while traps still worked could meet Torrential, even with Jinzo out by the end.
            double torrential = trapsOff && !summonedIntoTraps ? 0 : StillDown(IsTorrential) ? 1 : TorrentialChance;
            double other = trapsOff ? Seen(IsQuickStopper) ? 1 : QuickPlayStopChance
                : StillDown(IsTriggerStopper) || Seen(c => IsOtherStopper(c) && !IsTriggerStopper(c)) ? 1 : OtherStopChance;
            double chance = (attacked ? Not(mirror) : 1) * Not(torrential) * Not(other);
            // Herald of Orange Light: a monster effect of ours on the way to the win could be negated.
            if (usedMonsterEffect)
                chance *= Not(OrangeLightChance);
            // Monsters that work from their hand: Honest and Kalut only with an attack-position LIGHT / Blackwing
            // monster of theirs out (set in HonestChance / KalutChance), Battle Fader against any attack, Gorz when
            // the win's direct hit came into a field with no cards of theirs.
            if (attacked)
            {
                chance *= Not(HonestChance) * Not(KalutChance) * Not(BattleFaderChance);
                // Gorz comes out only after a direct hit they survive: not when the turn's first direct hit
                // (whichever monster made it in the attack order, after any attacks into their monsters) was
                // lethal.
                if (theirsAtEnd is { } t && t.Monsters.Count == 0 && t.SpellCodes.Count == 0 && firstDirectHitLethal != true)
                    chance *= Not(GorzChance);
            }
            return chance;
        }

        /// <summary>No trap can be activated: a face-up, unnegated Jinzo on either side, or a face-up Royal Decree.</summary>
        public static bool TrapsNegatedIn(SideSummary ours, SideSummary theirs) =>
            ours.Monsters.Concat(theirs.Monsters).Any(m => m.FaceUp && !m.Negated && SearchHost.Is(m.Code, Jinzo)) ||
            ours.SpellCodes.Concat(theirs.SpellCodes).Any(s => s.FaceUp && SearchHost.Is(s.Code, RoyalDecree));

        /// <summary>The chance one of their unknown sets is a stopper that isn't a trap (Book of Moon...): what's left under Jinzo / Royal Decree.</summary>
        public double QuickPlayStopChance { get; init; }

        /// <summary>Their face-down cards the bot has seen or has a hunch on are in the lines as themselves and never activate there
        /// (user, 2026-12-08): while one is down, the chance they have it is 100%. False with set scenarios (UseSetScenarios).</summary>
        public bool PricesTheirSetCards { get; init; }
        /// <summary>Their face-down spells/traps the bot knew (seen or hunched) as the decision began.</summary>
        public IReadOnlyCollection<int> SeenSets { get; init; } = Array.Empty<int>();

        private bool KnownDown(SideSummary theirs, Func<int, bool> test) =>
            PricesTheirSetCards && theirs.SpellCodes.Any(s => !s.FaceUp && !SearchView.IsStandIn(s.Code) && test(s.Code));

        // The chance one of their set cards is this: certain with a known one down, else the unknown ones' read.
        private double SetChance(SideSummary theirs, Func<int, bool> test, double unknownChance, int setsNow) =>
            KnownDown(theirs, test) ? 1 : ChanceWith(unknownChance, setsNow);

        private static bool IsMirrorForce(int code) => SearchHost.Is(code, MirrorForce);
        private static bool IsTorrential(int code) => SearchHost.Is(code, TorrentialTribute);
        private static bool IsIcarus(int code) => SearchHost.Is(code, IcarusAttack);
        private static bool IsOtherStopper(int code) => !IsMirrorForce(code) && !IsTorrential(code) && !IsIcarus(code) &&
            OpponentDeckPredictor.IsStopper(OpponentDeckPredictor.Normalize(code));
        private static bool IsQuickStopper(int code) => IsOtherStopper(code) && (SearchHost.Type(code) & 0x4) == 0;
        // Other stoppers that only answer our attack or summon.
        private static bool IsTriggerStopper(int code) =>
            SearchHost.Is(code, DimensionalPrison) || SearchHost.Is(code, SakuretsuArmor) || SearchHost.Is(code, BottomlessTrapHole);

        // Our best monster a trap can't take now: the ones it leaves on the field, in hand, or in the GY with a way back.
        private double BestSafe(SideSummary ours, IEnumerable<(int Code, int Attack, int Defense, bool FaceUp, bool AttackPosition, int Level, int Type, bool Negated)> fieldLeft) =>
            fieldLeft.Where(m => (m.Type & 0x4000) == 0).Select(m => m.Code)
                .Concat(ours.HandCodes.Where(IsMonster))
                .Concat(ours.GraveCodes.Where(ComesBack))
                .Select(FieldWorth).DefaultIfEmpty(0).Max();

        private static bool ComesBack(int code) => IsMonster(code) &&
            OmegaBotWrapper.CardDatabase.TryGetCached(code, out var data) && data.CardText is { } text && EffectEvaluator.HasGraveyardPlay(text);

        /// <summary>What baiting a trap is worth: Priced at the chance they have it, Whole as if certain (one safe monster is credited
        /// once, however many traps could be baited: a line's total is capped at its largest Whole).</summary>
        public readonly record struct TrapBait(double Priced, double Whole);

        // Trap baiting without firing anything (user, 2026-12-08): when what's in front of a trap is worth their using it, and another
        // monster is safe from it, using it up is a gain: the same share as a trap really used up (TrapDrainCredit), at the same
        // chance as the cost. Never when it isn't worth their trap: we don't count on them wasting one.
        private TrapBait Bait(double chance, double cost, double weight, Func<double> bestSafe)
        {
            if (chance <= 0 || cost <= 0 || TrapDrainCredit <= 0)
                return default;
            double whole = weight * TrapDrainCredit * bestSafe();
            return new(chance * whole, whole);
        }

        /// <summary>Their hand monsters that stop a lethal battle, each the deck read's chance it's in their hand (0 when it can't act here:
        /// Honest needs an attack-position LIGHT monster of theirs, Kalut a Blackwing).</summary>
        public double HonestChance { get; init; }
        public double KalutChance { get; init; }
        public double GorzChance { get; init; }
        public double BattleFaderChance { get; init; }
        /// <summary>Herald of Orange Light in their hand (with another Fairy): negates a monster effect of ours on the way to the win.</summary>
        public double OrangeLightChance { get; init; }

        /// <param name="penalty">Strong suggestions the line went against (card units, see DeckBotBrain.PlanSuggestions).</param>
        /// <param name="ourTurnEnd">Our side and theirs as our turn ended (null if the line didn't get there), and whether we attacked.</param>
        /// <param name="winRisk">For a won line: the risk it ran (its exposure, card units), ranked first.</param>
        /// <param name="cardsSpent">For a won line: our cards it used up, ranked second.</param>
        /// <param name="length">For a won line: its length (prompts), ranked last.</param>
        public double Evaluate(DuelHost host, double penalty = 0, (SideSummary Ours, SideSummary Theirs, bool Attacked)? ourTurnEnd = null,
            double winRisk = 0, int cardsSpent = 0, int length = 0, double center = 0, IReadOnlyList<int>? noClock = null, IReadOnlyCollection<int>? activatedThisTurn = null,
            IDictionary<string, double>? parts = null, IReadOnlyDictionary<string, double>? centerParts = null,
            bool applyMain2BodyDiscount = true, bool summonedIntoTraps = false)
        {
            // The score breakdown (parts, card units): each term of the line's board difference by name, the position terms against the
            // decision's own (centerParts), so the parts add up to the line's difference from the position now (penalty aside: the caller
            // records its own parts of it). Lethal exposure is also tracked separately as a probability.
            void Part(string name, double value)
            {
                if (parts != null && value != 0)
                    parts[name] = (parts.TryGetValue(name, out var had) ? had : 0) + value;
            }
            // A definite loss is -20. A risky win gets a bonus scaled down by the
            // chance it really works: the lines never fire their unknown cards, so a "win" through their set cards
            // is only as sure as those cards being blanks.
            bool won = host.Result is { Winner: 0 };
            if (host.Result is { Winner: >= 0 } && !won)
                return -TerminalScore;
            var ours = ScoringSide(host.Summary(0));
            var theirs = host.Summary(1);
            // With a breakdown: each side's categories as sub-rows of its part (their side negated, as it counts against us).
            double ourSide = parts == null ? BoardScore(ours, 0, theirs) : BoardScore(ours, 0, theirs, (c, v) => Part(OurBoardDelta + SubPart + c, v));
            double theirSide = parts == null ? BoardScore(theirs, 1, ours) : BoardScore(theirs, 1, ours, (c, v) => Part(TheirBoardDelta + SubPart + c, -v));
            double dominance = Dominance(ours, theirs, 0) - Dominance(theirs, ours, 1), threat = Threat(ours);
            double backrow = ourTurnEnd is { } end ? Backrow(end.Ours, end.Theirs, end.Attacked) : 0;
            double diff = ourSide - theirSide + dominance - threat - penalty - backrow;
            if (parts != null)
            {
                double Root(string name) => centerParts != null && centerParts.TryGetValue(name, out var v) ? v : 0;
                // The sub-rows against the decision's own (a category there and gone at the line's end shows as its loss).
                if (centerParts != null)
                    foreach (var (name, v) in centerParts)
                        if (name.Contains(SubPart))
                            Part(name, -v);
                parts[OurBoardDelta] = ourSide - Root(OurBoardDelta);
                parts[TheirBoardDelta] = -theirSide - Root(TheirBoardDelta);
                Part(DominancePart, dominance - Root(DominancePart));
                Part(ThreatPart, -threat - Root(ThreatPart));
                // The clocks as the decision stands: a line adds its own below (a won line none).
                Part(OurClockPart, -Root(OurClockPart));
                Part(TheirClockPart, -Root(TheirClockPart));
                Part("Their backrow on our board", -backrow);
            }
            double before = diff;
            if (ourTurnEnd is { Attacked: true } attackedEnd)
            {
                // Damage dealt in our turn: a little extra, more for more. It replaces the old 1500+ "big hit"
                // bonus (Bora's pierce). Damage is mostly the clock's business (BoardAssessment.ClockValue).
                if (TheirStartLp > 0 && attackedEnd.Theirs.LifePoints < TheirStartLp)
                    diff += DamageBonusPer1000 * (TheirStartLp - attackedEnd.Theirs.LifePoints) / 1000.0;
            }
            Part("Damage dealt", diff - before);
            before = diff;
            // Our own life points lost by the end of the line, at half the damage bonus.
            if (!won && OurStartLp > 0 && ours.LifePoints < OurStartLp)
                diff -= OwnDamageShare * DamageBonusPer1000 * (OurStartLp - ours.LifePoints) / 1000.0;
            Part("Our life points lost", diff - before);
            // Each side's clock on the other at the end of the line, as part of the board: ours on them counts for us, theirs on us against.
            if (!won)
            {
                double ourClock = BoardAssessment.ClockValue(WithoutMonsters(ours, noClock), theirs), theirClock = BoardAssessment.TheirClockShare * BoardAssessment.ClockValue(theirs, ours, TheirNextAttack(theirs));
                diff += ourClock - theirClock;
                Part(OurClockPart, ourClock);
                Part(TheirClockPart, -theirClock);
            }
            // Our face-up monsters summoned in Main Phase 2 (or on the duel's first turn, no battle possible) count
            // only Main2BoardShare of their board value: they can't attack this turn and stay exposed.
            double main2 = applyMain2BodyDiscount ? Main2BodyDiscount(ours, noClock) : 0;
            diff -= main2;
            Part("Monsters summoned in Main Phase 2", -main2);
            before = diff;
            // The deck's next-turn setups that depend on what we activated this turn (Black Whirlwind triggered: a good Normal Summon kept for
            // next turn).
            if (!won && NextTurnValue != null)
            {
                try { diff += NextTurnValue(ours, activatedThisTurn ?? Array.Empty<int>()); }
                catch { /* a deck goal that fails counts nothing */ }
            }
            Part("Deck's next-turn setup", diff - before);
            before = diff;
            // The deck's cards lost later anyway, read from our side as our turn ended (Future Fusion: Overdragon wipes our field), each at
            // what the board scorer says losing it costs (MonsterLoss / SpellLoss, as the wipe exposures count it).
            if (!won && FieldLostAfterTurn != null)
            {
                try
                {
                    var atEnd = ourTurnEnd?.Ours ?? ours;
                    if (FieldLostAfterTurn(atEnd, activatedThisTurn ?? Array.Empty<int>()) is { } lost)
                        diff -= atEnd.Monsters.Where(m => lost(m.Code)).Sum(m => MonsterLoss(m, 0)) +
                                atEnd.SpellCodes.Where(s => !SearchView.IsStandIn(s.Code) && lost(s.Code)).Sum(SpellLoss);
                }
                catch { /* a deck cost that fails counts nothing */ }
            }
            Part("Deck's cards lost after our turn", diff - before);
            // Gorz in our hand with our field empty: it can come out when they hit us directly.
            if (!won && ours.Monsters.Count == 0 && ours.SpellCodes.Count == 0 && ours.HandCodes.Any(c => SearchHost.Is(c, GorzTheEmissaryOfDarkness)))
            {
                diff += LineRules.GorzReadyBonus;
                Part("Gorz ready (empty field)", LineRules.GorzReadyBonus);
            }
            before = diff;
            // A won line: what it spent, not the board it leaves. As an expected value, so a risky win compares
            // like for like with lines that don't win: if the win works (its chance), the decision's own position
            // plus the win bonus, less WinCardCost per card of ours the line used up; if it doesn't, the board the
            // line actually ends with.
            if (won)
            {
                bool usedMonsterEffect = host.TurnPlayer == 0 &&
                    host.ActivatedInTurn(0, host.Turn).Any(code => (SearchHost.Type(code) & 0x1) != 0);
                double chance = WinChance(ourTurnEnd?.Attacked ?? true, theirs, ours, host.FirstDirectHitLethal, usedMonsterEffect, summonedIntoTraps);
                // Only certain wins get the fixed terminal score. Risky wins keep the card-unit formula below.
                if (chance >= 1)
                {
                    Part("Sure win", center + TerminalScore - before);
                    return TerminalScore;
                }
                // The bonus by the win's chance: the expected value below already weighs it by the chance, so the
                // bonus itself is the full WinBonus. Cards still costed.
                double bonus = WinBonus;
                diff = chance * (center + bonus - WinCardCost * Math.Max(0, cardsSpent) - penalty) + (1 - chance) * diff; // the rules it broke cost in both
                // Never below the line without its win: a won line far ahead scored under the boards of lines that
                // don't win, so Dark Armed Dragon went to defence to win less.
                diff = Math.Max(diff, before);
                Part("Win (by its chance, in place of the board)", diff - before);
            }
            double score = diff - center;
            // The lines' unknown cards (their hand, their next draw) are inert, so a position that dies to any
            // monster they draw (300 LP, a 400-ATK Plaguespreader stuck in attack position) scored as safe. Weigh
            // the line by the chance they kill us from what we left as our turn ended.
            if (ourTurnEnd is { } turnEnd && !won)
            {
                double lethal = LethalExposure(turnEnd.Ours, turnEnd.Theirs);
                double adjustment = lethal * (-TerminalScore - score);
                score += adjustment;
                Part("Lethal risk from their next attacker", adjustment);
                if (parts != null && lethal > 0)
                    parts[LethalPart] = lethal;
            }
            return score;
        }

        // The breakdown's position parts (named alike at the decision and at a line's end).
        internal const string OurBoardDelta = "BoardScoreDelta (ours)";
        internal const string TheirBoardDelta = "BoardScoreDelta (opponent)";
        internal const string OurAdvantageDelta = "CardAdvantageDelta (ours)";
        internal const string TheirAdvantageDelta = "CardAdvantageDelta (opponent)";
        internal const string DominancePart = "Board dominance";
        internal const string ThreatPart = "Their threat to our board";
        internal const string OurClockPart = "Our clock on them";
        internal const string TheirClockPart = "Their clock on us";
        /// <summary>Not a card-unit part: the chance they kill us from the board we left, which scales the line's score down.</summary>
        internal const string LethalPart = "~lethal";

        /// <summary>The root position by scoring term. Sub-rows break down each player's field value.</summary>
        public Dictionary<string, double> PositionParts(SideSummary ours, SideSummary theirs)
        {
            ours = ScoringSide(ours);
            // Each side's categories too, as sub-rows (theirs negated): used only in the breakdown.
            var subRows = new Dictionary<string, double>();
            void Sub(string name, double v) => subRows[name] = (subRows.TryGetValue(name, out var had) ? had : 0) + v;
            double ourSide = BoardScore(ours, 0, theirs, (c, v) => Sub(OurBoardDelta + SubPart + c, v));
            double theirSide = BoardScore(theirs, 1, ours, (c, v) => Sub(TheirBoardDelta + SubPart + c, -v));
            var result = new Dictionary<string, double>
            {
                [OurBoardDelta] = ourSide,
                [TheirBoardDelta] = -theirSide,
                [DominancePart] = Dominance(ours, theirs, 0) - Dominance(theirs, ours, 1),
                [ThreatPart] = -Threat(ours),
                [OurClockPart] = BoardAssessment.ClockValue(ours, theirs),
                [TheirClockPart] = -BoardAssessment.TheirClockShare * BoardAssessment.ClockValue(theirs, ours, TheirNextAttack(theirs)),
            };
            foreach (var (name, v) in subRows)
                result[name] = v;
            return result;
        }

        /// <summary>ATK steps of <see cref="AttackerOdds"/>: index i is "an attacker of at least i × 100 ATK".</summary>
        [Tunable("ATK steps of AttackerOdds: index i is \"an attacker of at least i × 100 ATK\".")]
        public static readonly Tuned<int> AttackerOddsStep = new(100);
        // Follows AttackerOddsStep as the tuning file sets it (a readonly field was built before the file loaded),
        // but one array per step: the deck read caches its attacker odds by this array's identity.
        public static int[] AttackerThresholds
        {
            get
            {
                var cached = _thresholds;
                if (cached.Step == AttackerOddsStep && cached.Values != null)
                    return cached.Values;
                var built = (AttackerOddsStep, Enumerable.Range(0, 41).Select(i => i * AttackerOddsStep).ToArray());
                _thresholds = built;
                return built.Item2;
            }
        }
        private static (int Step, int[]? Values) _thresholds;

        /// <summary>
        /// The chance their unknown cards (hand plus the next draw) hold a monster they can attack with of at least each
        /// threshold's ATK (<see cref="AttackerThresholds"/>): from their likely deck lists (OpponentDeckPredictor), else
        /// <see cref="GenericAttackerOdds"/>. Null: no lethal-exposure check.
        /// </summary>
        public double[]? AttackerOdds { get; init; }
        public Func<SideSummary, int>? GraveSetup { get; init; }

        // ------------------------------------------------------------------ monster size and dominance

        /// <summary> A monster's battle size in card units, by 50-ATK steps. One entry per 50 ATK, 0 to 5000; above
        /// 5000 scores as 5000. Linear for now (0.04 a step: 0.8 per 1000): edit the entries to reshape it.
        /// </summary>
        [Tunable("A monster's battle size in card units by ATK, one entry per 50 ATK from 0 to 5000 (above 5000 counts as 5000). Not linear: reshape it here.")]
        private static readonly TunedSeries AtkTable = new(new double[] {
            0.00, // 0 ATK
            0.01, // 50 ATK
            0.011, // 100 ATK
            0.012, // 150 ATK
            0.013, // 200 ATK
            0.014, // 250 ATK
            0.015, // 300 ATK
            0.02, // 350 ATK
            0.021, // 400 ATK
            0.022, // 450 ATK
            0.03, // 500 ATK
            0.031, // 550 ATK
            0.04, // 600 ATK
            0.041, // 650 ATK
            0.3, // 700 ATK
            0.31, // 750 ATK
            0.4, // 800 ATK
            0.41, // 850 ATK
            0.5, // 900 ATK
            0.51, // 950 ATK
            1, // 1000 ATK
            1.01, // 1050 ATK
            1.1, // 1100 ATK
            1.11, // 1150 ATK
            1.2, // 1200 ATK
            1.21, // 1250 ATK
            1.25, // 1300 ATK
            1.26, // 1350 ATK
            1.4, // 1400 ATK
            1.45, // 1450 ATK
            1.5, // 1500 ATK
            1.55, // 1550 ATK
            1.6, // 1600 ATK
            1.65, // 1650 ATK
            1.7, // 1700 ATK
            1.75, // 1750 ATK
            1.8, // 1800 ATK
            1.85, // 1850 ATK
            1.9, // 1900 ATK
            1.95, // 1950 ATK
            2, // 2000 ATK
            2.01, // 2050 ATK
            2.1, // 2100 ATK
            2.11, // 2150 ATK
            2.2, // 2200 ATK
            2.21, // 2250 ATK
            2.25, // 2300 ATK
            2.26, // 2350 ATK
            2.4, // 2400 ATK
            2.49, // 2450 ATK
            2.5, // 2500 ATK
            2.55, // 2550 ATK
            2.6, // 2600 ATK
            2.61, // 2650 ATK
            2.62, // 2700 ATK
            2.63, // 2750 ATK
            2.7, // 2800 ATK
            2.701, // 2850 ATK
            2.702, // 2900 ATK
            2.703, // 2950 ATK
            2.8, // 3000 ATK
            2.801, // 3050 ATK
            2.802, // 3100 ATK
            2.803, // 3150 ATK
            2.804, // 3200 ATK
            2.805, // 3250 ATK
            2.806, // 3300 ATK
            2.807, // 3350 ATK
            2.808, // 3400 ATK
            2.809, // 3450 ATK
            2.810, // 3500 ATK
            2.811, // 3550 ATK
            2.812, // 3600 ATK
            2.813, // 3650 ATK
            2.814, // 3700 ATK
            2.815, // 3750 ATK
            2.816, // 3800 ATK
            2.817, // 3850 ATK
            2.818, // 3900 ATK
            2.819, // 3950 ATK
            2.820, // 4000 ATK
            2.821, // 4050 ATK
            2.822, // 4100 ATK
            2.823, // 4150 ATK
            2.824, // 4200 ATK
            2.825, // 4250 ATK
            2.826, // 4300 ATK
            2.827, // 4350 ATK
            2.828, // 4400 ATK
            2.829, // 4450 ATK
            2.83, // 4500 ATK
            2.831, // 4550 ATK
            2.832, // 4600 ATK
            2.833, // 4650 ATK
            2.834, // 4700 ATK
            2.835, // 4750 ATK
            2.836, // 4800 ATK
            2.837, // 4850 ATK
            2.838, // 4900 ATK
            2.839, // 4950 ATK
            2.84, // 5000 ATK
        });

        /// <summary>The table value for this ATK (rounded down to its 50 step; beyond 5000, the last).</summary>
        public static double AtkValue(double power) => AtkScale * AtkTable[Math.Clamp((int)(Math.Max(0, power) / 50), 0, AtkTable.Length - 1)];

        [Tunable("Every ATK table value is multiplied by this. User, 2026-11-19: MonsterBase down to 0.3 (a 200-ATK Ryko was worth 0.61), stats scaled up to compensate: 1.15 keeps 1800-2000 attackers where they were.")]
        public static readonly Tuned<double> AtkScale = new(1.15);

        /// <summary>A monster's battle size: only the stat of the position it's in, ATK in attack, DEF
        /// (DefenceShare of it) in defence.</summary>
        private static double Power((int Code, int Attack, int Defense, bool FaceUp, bool AttackPosition, int Level, int Type, bool Negated) m) =>
            m.AttackPosition ? m.Attack : m.Defense * DefenceShare;

        /// <summary>Bonus for the single largest face-up monster on the whole field, to its side.</summary>
        [Tunable("Bonus for the single largest face-up monster on the whole field, to its side (user, 2026-11-13: \"move the dominance score down to just 0.1 for now, and only apply it if its the largest on both sides of the field ... nominal - a lever we can pull later\"; the ATK table does most of the work).")]
        public static readonly Tuned<double> DominanceBonus = new(0.1);
        /// <summary>Extra when that monster is the one that dominated when the search started. 0 for now: a lever for later.</summary>
        [Tunable("Extra when that monster is the one that dominated when the search started. 0 for now: a lever for later.")]
        public static readonly Tuned<double> KeptDominanceBonus = new(0);

        /// <summary>Card code of each side's dominant monster at the search's start (0: none), for KeptDominanceBonus.</summary>
        public (int Ours, int Theirs) DominantAtStart { get; init; }

        public double Dominance(SideSummary side, SideSummary other, int sideIndex)
        {
            var top = side.Monsters.Where(m => m.FaceUp).OrderByDescending(m => m.Attack).FirstOrDefault();
            if (top.Code == 0 || top.Attack <= 0)
                return 0;
            // The largest on both sides: above every other face-up monster, theirs and ours.
            double best = other.Monsters.Where(m => m.FaceUp).Select(m => m.Attack).Concat(side.Monsters.Where(m => m.FaceUp && !m.Equals(top)).Select(m => m.Attack))
                .DefaultIfEmpty(0).Max();
            if (top.Attack <= best)
                return 0;
            int kept = sideIndex == 0 ? DominantAtStart.Ours : DominantAtStart.Theirs;
            return DominanceBonus + (kept != 0 && kept == top.Code ? KeptDominanceBonus : 0);
        }


        /// <summary> Without a deck read: the chance one unknown card is a Level 4 or lower monster of at least
        /// this ATK, by a typical deck. Then over all their unknown cards.
        /// </summary>
        public static double[] GenericAttackerOdds(int unknownCards) =>
            AttackerThresholds.Select(atk =>
            {
                int band = 0;
                while (band < GenericAttackerAtk.Length && atk > GenericAttackerAtk[band])
                    band++;
                double perCard = band < GenericAttackerAtk.Length && band < GenericAttackerChance.Length ? GenericAttackerChance[band] : 0;
                return 1 - Math.Pow(1 - perCard, Math.Max(0, unknownCards));
            }).ToArray();

        [Tunable("Without a deck read: the ATK bands of a typical deck's Level 4-or-lower attackers (paired with GenericAttackerChance; above the last band: 0).")]
        private static readonly TunedSeries GenericAttackerAtk = new(new int[] { 1400, 1600, 1800, 1900, 2100, 2400 });

        [Tunable("Without a deck read: the chance one unknown card is an attacker of at least that band's ATK (one per GenericAttackerAtk band).")]
        private static readonly TunedSeries GenericAttackerChance = new(new double[] { 0.35, 0.28, 0.2, 0.14, 0.05, 0.02 });

        /// <summary>
        /// The chance their unknown cards (hand plus the next draw) kill us as our turn ended: an attacker through our weakest
        /// attack-position monster, or directly into an empty field, for at least our life points (it needs our life points
        /// more ATK than that monster, or our life points direct). 0 when nothing they're likely to draw is enough.
        /// </summary>
        /// <summary>
        /// Sitting duck (C2): the lines' unknown cards of theirs are inert, so a monster of ours their
        /// next attacker would run over looked safe. Their next attacker as the user's rule assumes it: they summon
        /// and attack with the biggest Level 4-or-lower monster left in their deck, or, with a monster of theirs on
        /// the field to tribute, the biggest Level 5-6 one (TheirNormalAttack, TheirTributeAttack); their face-up
        /// attack-position monsters attack too; known hand cards that boost an attacker are used (TheirKnownBoost:
        /// Kalut), and a known Honest wins any battle. As our turn ends: the most valuable monster of ours
        /// that attacker would destroy (ATK in attack position, DEF in defence or set), at SittingDuckWeight.
        /// </summary>
        /// <summary>Their deck is Gladiator Beasts (seen: any of their cards at the decision, in a zone, the graveyard or banished). Set by the
        /// decision's view (SearchView.TheirDeckIsGladiator).</summary>
        public bool FacingGladiators { get; set; }

        [Tunable("Against a Gladiator Beast deck, each of our monsters in defence position (set or face-up; a set Ryko excepted) and each face-up Ryko costs this many cards at the turn's end, an attack-position monster under 1200 ATK the same, under 1500 0.75 of it, under 1800 0.5 of it: any attack on it feeds their tag-out. User, 2026-12-09 (comments 2, 3).")]
        public static readonly Tuned<double> GladiatorDefenseLiability = new(1.0);

        /// <summary>What our monsters a Gladiator Beast can attack cost as the turn ends, against a Gladiator Beast deck (user, 2026-12-09): their
        /// attack on a monster of ours pays them with a tag-out whatever the battle. Defence position monsters (set Ryko excepted) and face-up
        /// Ryko. Zero when their deck isn't Gladiator Beasts.</summary>
        public double GladiatorLiability(SideSummary ours, List<string>? why = null)
        {
            if (!FacingGladiators || GladiatorDefenseLiability <= 0)
                return 0;
            double total = 0;
            foreach (var m in ours.Monsters)
            {
                bool ryko = SearchHost.Is(m.Code, RykoLightswornHunter);
                if (ryko && !m.FaceUp)
                    continue;
                // Defence position and face-up Ryko: the whole cost. Attack position: by current ATK (user, 2026-12-09), under 1200 the whole
                // cost, under 1500 three quarters, under 1800 half; from 1800 up nothing.
                double share = ryko || !(m.FaceUp && m.AttackPosition) ? 1
                    : m.Attack < 1200 ? 1 : m.Attack < 1500 ? 0.75 : m.Attack < 1800 ? 0.5 : 0;
                if (share > 0)
                {
                    total += share;
                    why?.Add($"  (against Gladiator Beasts {CardNames.Get(m.Code)} is a liability: {GladiatorDefenseLiability * share:0.00})");
                }
            }
            return GladiatorDefenseLiability * total;
        }

        public double SittingDuckExposure(SideSummary ours, SideSummary theirs, bool lylaEffectUsed = false)
        {
            bool tribute = theirs.Monsters.Count > 0;
            int visible = theirs.Monsters.Where(m => m.FaceUp && m.AttackPosition).Select(m => m.Attack).DefaultIfEmpty(0).Max();
            int known = tribute ? KnownTributeAttack : KnownAttack;
            var odds = (tribute ? TributeAttackerOdds : null) ?? AttackerOdds;
            // Without odds: the biggest attacker left in their deck, taken as certain.
            int assumed = odds != null ? 0 : tribute ? Math.Max(TheirNormalAttack, TheirTributeAttack) : TheirNormalAttack;
            // The chance an attacker of at least this ATK comes: on the field it's there, known in hand or likely in their unknown cards it
            // counts UnseenAttackerShare.
            double Comes(int needed)
            {
                needed = Math.Max(1, needed - TheirKnownBoost);
                if (visible >= needed || assumed >= needed)
                    return 1;
                if (known >= needed)
                    return UnseenAttackerShare;
                int index = (needed + AttackerOddsStep - 1) / AttackerOddsStep;
                return odds == null || index >= odds.Length ? 0 : UnseenAttackerShare * odds[index];
            }
            bool skillSuccessor = !TrapsNegatedIn(ours, theirs) && ours.SpellCodes.Any(card => !card.FaceUp && SearchHost.Is(card.Code, SkillSuccessor));
            double worst = 0;
            for (int i = 0; i < ours.Monsters.Count; i++)
            {
                var m = ours.Monsters[i];
                if (ours.DariusRevives?.Contains(i) == true || ExpendableUntilOurNextTurn(m, lylaEffectUsed) ||
                    CardRuleRegistry.HasUnconditionalTag(m.Code, TagRules.Tag.GoodDiscard) ||
                    (m.Type & (int)OmegaBotWrapper.Enum.CardType.Flip) != 0 ||
                    EffectEvaluator.HasBattleLossPayoff(m.Code))
                    continue;

                bool attackingPosition = m.FaceUp && m.AttackPosition;
                int power = attackingPosition ? m.Attack : m.Defense;
                if (skillSuccessor && attackingPosition)
                    power += 400;
                double comes = TheirHonestKnown ? 1 : Comes(attackingPosition ? power : power + 1);
                if (comes > 0)
                {
                    // Losing a set or defending monster also loses the attacker it could be next turn.
                    var potentialAttacker = m with { FaceUp = true, AttackPosition = true };
                    worst = Math.Max(worst, comes * Math.Max(MonsterLoss(m, 0), MonsterLoss(potentialAttacker, 0)));
                }
            }
            return SittingDuckWeight * worst;
        }

        /// <summary>
        /// Small tokens and a defending Lyla that already used her Main Phase destruction are expendable at turn end.
        /// Lyla's End Phase mill does not make her expendable.
        /// </summary>
        private bool ExpendableUntilOurNextTurn((int Code, int Attack, int Defense, bool FaceUp, bool AttackPosition, int Level, int Type, bool Negated) m,
            bool lylaEffectUsed) =>
            (m.Type & (int)OmegaBotWrapper.Enum.CardType.Token) != 0 && m.Attack < StrongMonsterAttack ||
            lylaEffectUsed && m.FaceUp && !m.AttackPosition && IsLyla(m.Code);

        private static bool IsLyla(int code) =>
            SearchHost.Is(code, LylaLightswornSorceress) || SearchHost.Is(code, LylaLightswornSorceressPreErrata);

        [Tunable("Our face-up monsters summoned in Main Phase 2 (or on the duel's first turn) count this share of their board value; monster sets count in full. User, 2026-11-18.")]
        public static readonly Tuned<double> Main2BoardShare = new(0.25); // user, 2026-11-19: "strengthen the penalty for summoning something in mp2"

        internal bool BenefitsFromBeingSet(int code) => code > 0 && _values.Get(code, 0).LikesSet;

        /// <summary>What our face-up Main Phase 2 summons (by card) lose of their board value: (1 - Main2BoardShare) of each one's worth.</summary>
        private double Main2BodyDiscount(SideSummary ours, IReadOnlyList<int>? codes)
        {
            if (codes == null || codes.Count == 0 || Main2BoardShare >= 1)
                return 0;
            var left = codes.ToList();
            double discount = 0;
            foreach (var m in ours.Monsters.Where(m => m.FaceUp))
                if (left.Remove(m.Code))
                {
                    var card = _values.Get(m.Code, 0);
                    // On its better stat, whatever the position: the discount is the same either way, so the
                    // position's own stat difference counts in full.
                    discount += (1 - Main2BoardShare) * (MonsterBase + AtkValue(Math.Max(m.Attack, m.Defense * DefenceShare)) + (m.Negated ? 0 : MonsterFieldEffect(m.Code, card.Field)));
                }
            return discount;
        }

        /// <summary>This side without one monster per listed card (our Main Phase 2 summons, left out of our clock).</summary>
        private static SideSummary WithoutMonsters(SideSummary side, IReadOnlyList<int>? codes)
        {
            if (codes == null || codes.Count == 0)
                return side;
            var left = codes.ToList();
            var kept = side.Monsters.Where(m => !left.Remove(m.Code)).ToList();
            return side with { Monsters = kept };
        }

        /// <summary> The attacker they're assumed to summon next (as for the sitting duck): the biggest Level
        /// 4-or-lower left in their deck, or with a monster of theirs to tribute the biggest Level 5-6, plus a
        /// known hand boost (Kalut). Part of their clock on us: a 100-ATK D.D. Crow left in attack position makes
        /// their clock faster.
        /// </summary>
        public int TheirNextAttack(SideSummary theirs)
        {
            int attack = Math.Max(TheirNormalAttack, theirs.Monsters.Count > 0 ? TheirTributeAttack : 0);
            return attack > 0 ? attack + TheirKnownBoost : 0;
        }

        /// <summary>Their next summon's ATK (biggest Level 4-or-lower left in their deck) and, with a monster to tribute, the biggest Level 5-6.</summary>
        public int TheirNormalAttack { get; init; }
        public int TheirTributeAttack { get; init; }
        /// <summary>AttackerOdds when they have a monster to tribute (Level 6 or lower). Null without a deck read.</summary>
        public double[]? TributeAttackerOdds { get; init; }
        /// <summary>The biggest monsters known in their hand: Level 4 or lower, and Level 6 or lower.</summary>
        public int KnownAttack { get; init; }
        public int KnownTributeAttack { get; init; }

        [Tunable("Sitting duck: an attacker not on the field yet counts this share of one that is (times its odds). Self-play 2026-12-04: beyond the 0.33 lost anyway, a bigger monster in hand cost ours 0.33 of the time, one on the field 0.49.")]
        public static readonly Tuned<double> UnseenAttackerShare = new(0.65);
        /// <summary>ATK a known hand card of theirs adds to their attacker (Kalut: 1400), and whether they're known to hold Honest.</summary>
        public int TheirKnownBoost { get; init; }
        public bool TheirHonestKnown { get; init; }

        [Tunable("Sitting duck without deck-list data: their assumed Level 4-or-lower attacker's ATK.")]
        public static readonly Tuned<int> NoListNormalAttack = new(1800);

        [Tunable("Sitting duck without deck-list data: their assumed tribute attacker's ATK (user, 2026-11-18: 2400).")]
        public static readonly Tuned<int> NoListTributeAttack = new(2400);

        [Tunable("The sitting-duck loss counts this share (the assumed attacker is taken as certain: 1 = the whole monster).")]
        public static readonly Tuned<double> SittingDuckWeight = new(0.5); // 2026-11-18: assumed attacker taken as certain; half weight so monsters still get used

        // ------------------------------------------------------------------ what each card is worth where it is (card units)

        [Tunable("A face-up monster's base worth, before its ATK (the ATK table) and its effects. User, 2026-11-24: 0 (was 0.3): a monster already counts as a card (MonsterCardValue) and gets its stats.")]
        public static readonly Tuned<double> MonsterBase = new(0); // user, 2026-11-24: "lets get rid of this base 0.3 all monsters get"
        [Tunable("A non-token monster on the field counts as this many cards in CardAdvantageDelta (other cards count 1). User, 2026-11-24: \"because monsters also get their stats, lower their base value for just being a card down to 0.7 on the field\".")]
        public static readonly Tuned<double> MonsterCardValue = new(0.7);

        // A trap they spring is a card spent: the card itself plus how dangerous it would still be later (a wipe
        // left set threatens next turn's attackers too). The exposures below count our loss net of it.
        [Tunable("What a wipe trap (Mirror Force, Torrential Tribute) still threatens if it isn't used now, on top of the card itself (card units), in the exposures' trap cost. User, 2026-11-24: 1.0 to start.")]
        public static readonly Tuned<double> WipeTrapFutureValue = new(1.0);
        [Tunable("What single removal (D-Prison, Bottomless, Icarus Attack...) still threatens if it isn't used now, on top of the card itself (card units). User, 2026-11-24: 0.5 to start.")]
        public static readonly Tuned<double> SingleTrapFutureValue = new(0.5);
        private static double WipeTrapCost => PlusOneBonus * 1 + WipeTrapFutureValue;
        private static double SingleTrapCost => PlusOneBonus * 1 + SingleTrapFutureValue;
        [Tunable("A monster in defence position counts this share of its DEF as its battle size (its ATK doesn't count there). User, 2026-11-18: 100%.")]
        public static readonly Tuned<double> DefenceShare = new(1.0);
        [Tunable("A face-down monster that gains from being set (a flip, a floater, a graveyard effect): its base worth.")]
        public static readonly Tuned<double> SetFlipBase = new(0.9);
        [Tunable("Any other face-down monster: just a wall (walls are worth little).")]
        public static readonly Tuned<double> WallValue = new(0.3);
        [Tunable("A face-up spell/trap's base worth, before its lasting effect.")]
        public static readonly Tuned<double> FaceUpSpellBase = new(0.3);
        [Tunable("A set normal / continuous / field / equip spell's base worth, before what it will do: 0.5 below a hand card, so setting one costs that.")]
        public static readonly Tuned<double> SetSpellBase = new(0.8); // back to 0.8, with LineRules.SetNormalSpellCost 0.5 for setting a normal spell
        [Tunable("A set quick-play spell's base worth, before what it will do.")]
        public static readonly Tuned<double> SetQuickPlayBase = new(0.9);
        [Tunable("Nominal BoardScore bonus for setting a trap. Its intrinsic hand value is kept in CardAdvantageDelta.")]
        public static readonly Tuned<double> SetTrapBase = new(0.01);
        // ------------------------------------------------------------------ their unknown cards, risk, wins

        [Tunable("Each of their unknown cards (hand, set) counts as this much of a card of theirs.")]
        public static readonly Tuned<double> UnknownCardWorth = new(0.5);
        [Tunable("The most of our board their unknown cards are assumed to answer (a chance, 0-1).")]
        public static readonly Tuned<double> ThreatRiskMax = new(0.9);
        [Tunable("Their unknown cards' threat: the share of our most valuable monster at risk, including face-down monsters.")]
        public static readonly Tuned<double> ThreatFirstShare = new(0.6);
        [Tunable("Their unknown cards' threat: the share of each other monster at risk, including face-down monsters.")]
        public static readonly Tuned<double> ThreatRestShare = new(0.2);
        [Tunable("How much the fear of their cards drops at full pressure (risk tolerance at its top): 0.6 = to 40%.")]
        public static readonly Tuned<double> RiskDiscountMax = new(0.6);

        /// <summary>The chance they bring out their biggest Extra Deck attacker next turn, in the attacker odds
        /// behind LethalExposure.</summary>
        [Tunable("The chance they bring out their biggest Extra Deck attacker next turn, in the attacker odds behind the lethal exposure (user, 2026-11-25).")]
        public static readonly Tuned<double> ExtraDeckAttackerChance = new(0.3);

        public double LethalExposure(SideSummary ours, SideSummary theirs)
        {
            int lp = ours.LifePoints;
            if (lp <= 0 || AttackerOdds is not { Length: > 1 } odds || theirs.Monsters.Count >= 5)
                return 0;
            var attackers = theirs.Monsters.Where(m => m.FaceUp && m.Attack > 0).Select(m => m.Attack).ToList();
            int boardAttack = attackers.Sum();
            int step = AttackerOddsStep;
            int first = Math.Max(1, (lp - boardAttack + step - 1) / step);
            if (first >= odds.Length)
                return 0;
            // This term is for the additional attacker. The engine already plays out their existing attackers.
            if (ours.Monsters.Count == 0)
                return boardAttack >= lp ? 0 : Smoothed(odds, first);

            var defenders = ours.Monsters.Select(m => new BoardAssessment.Defender(
                m.FaceUp && m.AttackPosition ? m.Attack : m.Defense, m.FaceUp && m.AttackPosition,
                !m.FaceUp, m.Negated ? 0 : m.Code)).ToList();
            if (attackers.Count == 0 && (defenders.Count != 1 || !defenders[0].AttackPosition || defenders[0].BouncesAttacker))
                return 0;
            if (boardAttack >= lp && MctsPolicy.CanDealLethal(attackers, defenders, lp))
                return 0;
            // With the same choices available, increasing the new attacker's ATK cannot remove a lethal line.
            // Find the first lethal ATK bucket, allowing a weaker attacker to clear a blocker for a stronger one.
            int last = odds.Length - 1;
            attackers.Add(last * step);
            if (!MctsPolicy.CanDealLethal(attackers, defenders, lp))
                return 0;
            while (first < last)
            {
                int middle = (first + last) / 2;
                attackers[^1] = middle * step;
                if (MctsPolicy.CanDealLethal(attackers, defenders, lp))
                    last = middle;
                else
                    first = middle + 1;
            }
            return Smoothed(odds, first);
        }

        /// <summary>
        /// How big a hole in our defence they need is only roughly known (their pumps, tag-ins, burn, the cards they hold), so the odds
        /// of getting through are the average over this many steps of AttackerOddsStep either side of the exact figure. A 300-ATK body
        /// that moves the attacker they need from 1500 to 1800 ATK then barely matters; one that stops a 2400 attacker still does.
        /// (2026-12-14: Infernal Prodigy at 300 ATK took the lethal read from 90% to 23% on that step alone, and was summoned for it.)
        /// </summary>
        private const int LethalSlackSteps = 6;

        private static double Smoothed(double[] odds, int first)
        {
            double sum = 0;
            for (int i = first - LethalSlackSteps; i <= first + LethalSlackSteps; i++)
                sum += odds[Math.Clamp(i, 0, odds.Length - 1)];
            return sum / (2 * LethalSlackSteps + 1);
        }

        public static string RawScore(double score) => score.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

        public static string RawScoreWithError(double score, double error) => $"{RawScore(score)} +/-{RawScore(error)}";

        internal static string ScoreGap(double better, double worse, double? margin = null) =>
            $"{RawScore(better - worse)} card units" +
            (margin is double error ? $" (uncertainty +/-{RawScore(error)})" : "");

        // A monster's worth as a body (current ATK, or DEF in defence), as SideScore counts it.
        private static double Body((int Code, int Attack, int Defense, bool FaceUp, bool AttackPosition, int Level, int Type, bool Negated) m) =>
            MonsterBase + AtkValue(Power(m));

        /// <summary>
        /// What their unknown set cards would have cost the line as our turn ended, since in the lines
        /// they never fire (no guessing). Mirror Force: our attack-position monsters, if we attacked. Torrential
        /// Tribute: our monsters against theirs (they'd spring it only when it hurts us more). Any other stopper:
        /// our best monster. Each by its chance.
        /// </summary>
        public double Backrow(SideSummary ours, SideSummary theirs, bool attacked)
        {
            // Mirror Force, Torrential, single-card removal and Icarus Attack are all charged along the line now (the exposure).
            return 0;
        }

        // ------------------------------------------------------------------ overexposure

        /// <summary>The chance they have Heavy Storm (or another spell/trap wipe) for our set cards on their turn (the brain's read).</summary>
        public double HeavyStormChance { get; init; }

        /// <summary> "Any of their unknown set cards is X" scaled to the set cards they still have face-down at
        /// this point of the line: a set card of theirs destroyed first (Lyla, MST) lowers it.
        /// </summary>
        public double ChanceWith(double anyChance, int setsNow)
        {
            if (anyChance <= 0 || setsNow <= 0 || UnknownSets <= 0)
                return 0;
            if (setsNow >= UnknownSets)
                return anyChance;
            double perCard = 1 - Math.Pow(1 - Math.Min(anyChance, 0.999), 1.0 / UnknownSets);
            return 1 - Math.Pow(1 - perCard, setsNow);
        }

        /// <summary>Their face-down spells/traps we know nothing about at this point of a line (the inert stand-ins).</summary>
        public static int UnknownSetsIn(SideSummary theirs) => theirs.SpellCodes.Count(c => !c.FaceUp && c.Code == SearchView.InertCard); // (not HarmlessSetCard: a scenario's, known not to stop us)

        /// <summary>
        /// What losing this monster to a wipe costs, in card units: its worth on the field minus what it's still worth in the
        /// graveyard (a floater, a graveyard effect, a Treeborn: little; a token: everything, though tokens are usually worth little).
        /// </summary>
        public double MonsterLoss((int Code, int Attack, int Defense, bool FaceUp, bool AttackPosition, int Level, int Type, bool Negated) m, int side)
        {
            var card = _values.Get(m.Code, side);
            double field = m.FaceUp
                ? MonsterBase + AtkValue(Power(m)) + (m.Negated ? 0 : MonsterFieldEffect(m.Code, card.Field))
                : card.LikesSet ? SetFlipBase + FieldEffectWeight * Taper(card.Held) : WallValue;
            field += Bonus(m.Code, m.FaceUp ? CardPlace.Field : CardPlace.Set, side);
            bool token = (m.Type & 0x4000) != 0;
            // The card itself too (CardAdvantageDelta's non-token monsters), so an exposure is the change the board and card counts would show.
            if (!token)
                field += PlusOneBonus * MonsterCardValue;
            double grave = token ? 0 : GraveValue(m.Code, side);
            return Math.Max(0, field - grave);
        }

        private double GraveValue(int code, int side)
        {
            var card = _values.Get(code, side);
            double value = card.Grave;
            if (value <= 0 && SearchHost.Cards.Get(code) is { } printed && (printed.Type & 0x1) != 0)
                value = GraveMonsterShare * (MonsterBase + AtkValue(printed.Attack) + FieldEffectWeight * Taper(card.Field));
            return value + Bonus(code, CardPlace.Grave, side);
        }

        /// <summary> A trap exposure's net value (our loss less the trap they spend): never below 0, since we don't
        /// play on them wasting a trap - unless our board threatens lethal: then they must spend it, and the trap's
        /// cost counts ("if the attack threatens lethal then we should be allowed to count on them wasting a trap
        /// on it").
        /// </summary>
        private static double Floor(double net, SideSummary ours, SideSummary theirs) => ThreatensLethal(ours, theirs) ? net : Math.Max(0, net);

        /// <summary>Our board threatens lethal: their monster zone is empty and our face-up attack-position monsters' ATK covers their LP.</summary>
        private static bool ThreatensLethal(SideSummary ours, SideSummary theirs) =>
            theirs.Monsters.Count == 0 && theirs.LifePoints > 0 &&
            ours.Monsters.Where(m => m.FaceUp && m.AttackPosition).Sum(m => m.Attack) >= theirs.LifePoints;

        /// <summary>Torrential Tribute springing now (on our summon): what we'd lose, net of what they'd lose (their monsters and the trap
        /// itself), by its chance now (Floor: never below 0 unless we threaten lethal).</summary>
        public double TorrentialExposure(SideSummary ours, SideSummary theirs, out TrapBait bait)
        {
            bait = default;
            if (TrapsNegatedIn(ours, theirs))
                return 0;
            double chance = SetChance(theirs, IsTorrential, TorrentialChance, UnknownSetsIn(theirs));
            if (chance <= 0)
                return 0;
            double cost = Floor(ours.Monsters.Sum(m => MonsterLoss(m, 0)) - theirs.Monsters.Sum(m => MonsterLoss(m, 1)) - WipeTrapCost, ours, theirs);
            bait = Bait(chance, cost, 1, () => BestSafe(ours, ours.Monsters.Take(0)));
            return chance * cost;
        }

        /// <summary>Mirror Force springing now (on our attack): our attack-position monsters net of the trap they spend, by its chance now.
        /// Floor: never below 0 (a cheap attacker just risks little) unless we threaten lethal.</summary>
        /// <param name="read">The line's own read so far (MirrorReadResidual per attack worth a Mirror Force their sets stayed down through).</param>
        public double MirrorExposure(SideSummary ours, SideSummary theirs, double read, out TrapBait bait)
        {
            bait = default;
            if (TrapsNegatedIn(ours, theirs))
                return 0;
            double chance = SetChance(theirs, IsMirrorForce, MirrorForceChance * read, UnknownSetsIn(theirs));
            if (chance <= 0)
                return 0;
            double cost = Floor(ours.Monsters.Where(m => m.FaceUp && m.AttackPosition).Sum(m => MonsterLoss(m, 0)) - WipeTrapCost, ours, theirs);
            bait = Bait(chance, cost, 1, () => BestSafe(ours, ours.Monsters.Where(m => !(m.FaceUp && m.AttackPosition))));
            return chance * cost;
        }

        /// <summary>Single-card removal and Icarus Attack count at this share of what Mirror Force / Torrential
        /// count.</summary>
        [Tunable("Single-card removal and Icarus Attack count at this share of what Mirror Force / Torrential count (user, 2026-12-03: 40%, was 25%).")]
        public static readonly Tuned<double> LesserExposureWeight = new(0.4);

        [Tunable("A trap that only disrupts (Waboku, Book of Moon, Threatening Roar, Shrink...) counts at this share of single removal in the exposure price and next turn's answers (user, 2026-12-08: far less than destructive ones).")]
        public static readonly Tuned<double> DisruptionWeight = new(0.25);

        /// <summary>The part of OtherStopChance that only disrupts.</summary>
        public double DisruptionStopChance { get; init; }

        private static bool IsRemovalStopper(int code) => IsOtherStopper(code) && !OpponentDeckPredictor.IsDisruption(code);
        private static bool IsDisruptionStopper(int code) => IsOtherStopper(code) && OpponentDeckPredictor.IsDisruption(code);

        // Their known cards that cancel every attack this turn, or one attack: what the line's attacks won past them didn't happen.
        private static bool StopsEveryAttack(int code) =>
            IsMirrorForce(code) || SearchHost.Is(code, Waboku) || SearchHost.Is(code, ThreateningRoar);
        private static bool StopsOneAttack(int code) =>
            SearchHost.Is(code, DimensionalPrison) || SearchHost.Is(code, SakuretsuArmor) || SearchHost.Is(code, MagicCylinder) ||
            SearchHost.Is(code, BookOfMoon) || SearchHost.Is(code, EnemyController) || SearchHost.Is(code, Shrink) ||
            SearchHost.Is(code, FiendishChain) || SearchHost.Is(code, CompulsoryEvacuationDevice) || SearchHost.Is(code, RaigekiBreak) ||
            SearchHost.Is(code, IcarusAttack) || SearchHost.Is(code, PhoenixWingWindBlast) || SearchHost.Is(code, KarmaCut) ||
            SearchHost.Is(code, OfferingsToTheDoomed);

        /// <summary>Whether a set card of theirs the bot knows would cancel an attack (AttackStopChances).</summary>
        public bool KnownAttackStopper(SideSummary theirs) =>
            KnownDown(theirs, c => StopsEveryAttack(c) || StopsOneAttack(c) || IsTorrential(c) || SearchHost.Is(c, BottomlessTrapHole));

        /// <summary>The chance one of their unknown set cards is Icarus Attack (Blackwing lists).</summary>
        public double IcarusChance { get; init; }

        /// <summary>Held monsters count at this share of their field worth: safe from the removal, but they
        /// accomplish nothing this turn.</summary>
        [Tunable("Held monsters count at this share of their field worth: safe from the removal, but they accomplish nothing this turn (user, 2026-11-15: Fortress and Gearframe both out must beat Fortress alone with Gearframe held).")]
        public static readonly Tuned<double> ReserveWeight = new(0.5);

        /// <summary>The monsters in our hand, by what they'd be worth on the field: what we still have if their removal hits the field.</summary>
        private double ReserveWorth(SideSummary ours) => ReserveWeight *
            ours.HandCodes.Where(c => !SearchView.IsStandIn(c)).Sum(code =>
                SearchHost.Cards.Get(code) is { } r && (r.Type & 0x1) != 0 && !r.IsExtraDeckMonster
                    ? MonsterBase + AtkValue(r.Attack) + MonsterFieldEffect(code, _values.Get(code, 0).Field) : 0);

        private double SetCardWorth(int code) => IsKnownTrap(code)
            ? SetTrapBase + PlusOneBonus * HandCardValue(code, 0)
            : SetBase(code) + HeldEffectWeight * Taper(_values.Get(code, 0).Held);

        // What one of our spells/traps is worth where it stands (lost to a wipe or Icarus).
        private double SpellLoss((int Code, bool FaceUp) s) =>
            s.FaceUp ? FaceUpSpellBase + FieldEffectWeight * Taper(_values.Get(s.Code, 0).Field) + Bonus(s.Code, CardPlace.Field, 0)
                     : SetCardWorth(s.Code) + (IsKnownTrap(s.Code) ? 0 : Bonus(s.Code, CardPlace.Set, 0));

        internal double IcarusTargetLoss(OmegaBotWrapper.Struct.DynamicCard card)
        {
            bool faceUp = (card.Position & 0x5) != 0;
            if (!faceUp)
                return card.CurrentCoordinates.Location == SearchPosition.LocMZone
                    ? WallValue + PlusOneBonus * MonsterCardValue
                    : UnknownSetWorth;
            return card.CurrentCoordinates.Location == SearchPosition.LocMZone
                ? MonsterLoss((card.ID, card.Attack, card.Defense, faceUp, (card.Position & 0x1) != 0, card.Level, card.Type, false), 0)
                : SpellLoss((card.ID, faceUp));
        }

        /// <summary> Single-card removal now (D-Prison, Bottomless, Raigeki Break, Compulsory...: OtherStopChance):
        /// our best monster, at LesserExposureWeight of a mass wipe's weight. Still worth tracking when Mirror Force and
        /// Torrential are gone, so lines don't tie.
        /// </summary>
        public double SpotExposure(SideSummary ours, SideSummary theirs, out TrapBait bait, bool trapsOff = false, bool attacking = false)
        {
            bait = default;
            // Not "how much can their removal take" but "how much do we still accomplish if they have it": what our
            // best monster is worth, times its share of our whole board's worth. One monster: all of it; two
            // equally good: half (the other one still does its job), so more good cards make this better, not
            // worse.
            // Traps negated (Jinzo, Royal Decree): only the stoppers that aren't traps (Book of Moon...).
            bool off = trapsOff || TrapsNegatedIn(ours, theirs);
            double stop = off ? Math.Min(OtherStopChance, QuickPlayStopChance) : OtherStopChance;
            // Removal in full; what only disrupts at DisruptionWeight of it.
            double disrupt = Math.Min(DisruptionStopChance, Math.Min(1, stop));
            int sets = UnknownSetsIn(theirs);
            // A known Dimensional Prison or Sakuretsu Armor can't touch a monster that doesn't attack.
            bool Removes(int c) => IsRemovalStopper(c) && (!off || IsQuickStopper(c)) &&
                (attacking || !SearchHost.Is(c, DimensionalPrison) && !SearchHost.Is(c, SakuretsuArmor));
            double removing = SetChance(theirs, Removes, Math.Min(1, stop) - disrupt, sets);
            double disrupting = SetChance(theirs, off ? c => IsQuickStopper(c) && IsDisruptionStopper(c) : IsDisruptionStopper, disrupt, sets);
            double chance = removing + (1 - removing) * DisruptionWeight * disrupting;
            if (chance <= 0 || ours.Monsters.Count == 0)
                return 0;
            // The monsters we hold back in hand count too: their removal can't touch them, so baiting it with the
            // worse card (Gearframe attacking, Fortress kept) beats committing both.
            var worth = ours.Monsters.Select(m => MonsterLoss(m, 0)).ToList();
            double total = worth.Sum() + ReserveWorth(ours), best = worth.Max();
            // Net of the trap they spend.
            if (total <= 0)
                return 0;
            double cost = Floor(best * (best / total) - SingleTrapCost, ours, theirs);
            // The share of a wipe's weight is for guesses: a removal card we know is there counts in full (user, 2026-12-08).
            double weight = KnownDown(theirs, Removes) ? 1 : LesserExposureWeight;
            bait = Bait(chance, cost, weight, () => BestSafe(ours, ours.Monsters.OrderByDescending(m => MonsterLoss(m, 0)).Skip(1)));
            return weight * chance * cost;
        }

        /// <summary>The chances now that a wipe trap (Mirror Force, Torrential) or a single-card stopper among their set cards stops an attack
        /// of ours. <paramref name="read"/>: the line's Mirror Force read. The fears: per strategic state.</summary>
        /// <param name="setsNow">Their unknown sets to count (0: only the cards we know).</param>
        /// <param name="summoned">We summoned this turn: a known Torrential or Bottomless could have taken the attacker first.</param>
        public (double Wipe, double Single) AttackStopChances(SideSummary theirs, int setsNow, bool trapsOff, bool summoned, double read,
            double mirrorFear, double torrentialFear, double singleFear)
        {
            double mirror = trapsOff ? 0 : SetChance(theirs, StopsEveryAttack, MirrorForceChance * read, setsNow) * mirrorFear;
            double torrential = trapsOff ? 0 : (summoned && KnownDown(theirs, IsTorrential) ? 1 : ChanceWith(TorrentialChance, setsNow)) * torrentialFear;
            double stop = trapsOff ? Math.Min(OtherStopChance, QuickPlayStopChance) : OtherStopChance;
            bool Known(int c) => (StopsOneAttack(c) || summoned && SearchHost.Is(c, BottomlessTrapHole)) && (!trapsOff || (SearchHost.Type(c) & 0x4) == 0);
            double single = SetChance(theirs, Known, Math.Min(1, stop), setsNow);
            return (1 - (1 - Math.Min(1, mirror)) * (1 - Math.Min(1, torrential)), Math.Min(1, single * singleFear));
        }

        /// <summary>What an attack won us, from the boards before and after it (card units): their monsters gone, the monsters it brought us
        /// (Goyo Guardian's), the damage.</summary>
        public double AttackGain(SideSummary oursBefore, SideSummary theirsBefore, SideSummary oursAfter, SideSummary theirsAfter)
        {
            var theirsLeft = theirsAfter.Monsters.Select(m => m.Code).ToList();
            var oursHad = oursBefore.Monsters.Select(m => m.Code).ToList();
            return theirsBefore.Monsters.Where(m => !theirsLeft.Remove(m.Code)).Sum(m => MonsterLoss(m, 1)) +
                   oursAfter.Monsters.Where(m => !oursHad.Remove(m.Code)).Sum(m => MonsterLoss(m, 0)) +
                   DamageBonusPer1000 * Math.Max(0, theirsBefore.LifePoints - theirsAfter.LifePoints) / 1000.0;
        }

        /// <summary> Icarus Attack now (against Blackwings): it destroys two cards, so with one card of ours on the
        /// field it costs them more than it takes (0); from a second card on, our two most valuable cards. Only
        /// while they have a Winged Beast (a face-down monster may be one) to tribute and a set card it could be.
        /// At LesserExposureWeight of a mass wipe's weight.
        /// </summary>
        public double IcarusExposure(SideSummary ours, SideSummary theirs, out TrapBait bait)
        {
            bait = default;
            double chance = SetChance(theirs, IsIcarus, IcarusChance, UnknownSetsIn(theirs));
            if (chance <= 0 || TrapsNegatedIn(ours, theirs))
                return 0;
            bool tribute = theirs.Monsters.Any(m => !m.FaceUp || SearchHost.Cards.Get(m.Code) is { } r && ((long)r.Race & 0x200) != 0);
            if (!tribute)
                return 0;
            var losses = ours.Monsters.Select(m => MonsterLoss(m, 0))
                .Concat(ours.SpellCodes.Where(s => !SearchView.IsStandIn(s.Code)).Select(SpellLoss))
                .OrderByDescending(v => v).ToList();
            if (losses.Count < 2)
                return 0;
            // As for single removal: what we still accomplish if they have it - our two best cards' worth times
            // their share of our whole board, so more good cards beyond those two soften it.
            double two = losses[0] + losses[1], total = losses.Sum() + ReserveWorth(ours);
            // Net of the trap they spend.
            if (total <= 0)
                return 0;
            double cost = Floor(two * (two / total) - SingleTrapCost, ours, theirs);
            // Safe from it: the monsters beyond its two targets (our most valuable cards).
            double second = losses[1];
            double weight = KnownDown(theirs, IsIcarus) ? 1 : LesserExposureWeight;
            bait = Bait(chance, cost, weight, () => BestSafe(ours, ours.Monsters.Where(m => MonsterLoss(m, 0) < second)));
            return weight * chance * cost;
        }

        /// <summary>Heavy Storm on their turn: our set spells/traps (each by what it would do), by its chance.</summary>
        public double HeavyExposure(SideSummary ours, SideSummary theirs)
        {
            if (HeavyStormChance <= 0)
                return 0;
            // Bait (a set card worth chaining in response: Jar of Greed, Dust Tornado, MST...) isn't lost to it.
            var set = ours.SpellCodes.Where(c => !c.FaceUp && !SearchView.IsStandIn(c.Code) && !BaitCodes.Contains(c.Code))
                .Select(SpellLoss).ToList();
            // Each extra set card makes the wipe worse than one more card's worth.
            return HeavyStormChance * set.Sum() * Math.Max(1, set.Count * OversetCurve) + OverHalfTrapsExposure(ours, theirs);
        }

        /// <summary> Setting more than half our trap power (set + in hand) with no good reason: exposure isn't a
        /// fixed number of sets - losing two set traps hurts more when they're our only two than when five more
        /// wait in hand. By trap power, not count: a trap's power is its card value (HandCardValue). Our known
        /// traps (not bait, not storm-proof) count; set power beyond half the total costs OverHalfTrapWeight x the
        /// excess. Ignored with only one trap. Good reasons: their big face-up monsters at least matching our set
        /// traps, the risk tolerance past OversetPressFrom (one more trap: our strongest set one's power allowed on
        /// top), their Heavy Storm gone, or a hand of 7+ (it'd be discarded anyway).
        /// </summary>
        private double OverHalfTrapsExposure(SideSummary ours, SideSummary theirs)
        {
            if (HeavyStormChance < StormGoneChance || ours.HandCodes.Count > 6)
                return 0;
            bool Counted(int code) => IsKnownTrap(code) && !BaitCodes.Contains(code) && !StormProofCodes.Contains(code);
            double Power(int code) => Math.Max(0, HandCardValue(code, 0));
            var setPowers = ours.SpellCodes.Where(c => !c.FaceUp && Counted(c.Code)).Select(c => Power(c.Code)).ToList();
            var handPowers = ours.HandCodes.Where(Counted).Select(Power).ToList();
            if (setPowers.Count == 0 || setPowers.Count + handPowers.Count <= 1)
                return 0;
            int bigThreats = theirs.Monsters.Count(m => m.FaceUp && m.Attack >= StrongMonsterAttack);
            if (bigThreats >= setPowers.Count)
                return 0;
            double setPower = setPowers.Sum();
            double allowed = (setPower + handPowers.Sum()) / 2 + (RiskPress >= OversetPressFrom ? setPowers.Max() : 0);
            return OverHalfTrapWeight * Math.Max(0, setPower - allowed);
        }

        /// <summary>Set trap power beyond half our trap power costs this times the excess
        /// (OverHalfTrapsExposure).</summary>
        [Tunable("Set trap power (card value) beyond half our trap power (set + in hand) costs this times the excess, unless there's a good reason (their big threats, high risk tolerance, their Heavy Storm gone, a 7+ hand); ignored with only one trap. User, 2026-11-24.")]
        public static readonly Tuned<double> OverHalfTrapWeight = new(0.5);

        /// <summary>Storm-proof set cards (Jar of Greed, Legacy of Yata-Garasu, Trap Dustshoot...: DeckBotBrain.StormProofSets): not counted as traps to keep back.</summary>
        public IReadOnlyCollection<int> StormProofCodes { get; init; } = Array.Empty<int>();
        /// <summary>Below this Heavy Storm chance their Storm counts as gone (DeckBotBrain.StormGoneChance).</summary>
        public double StormGoneChance { get; init; }
        /// <summary>Risk tolerance from which one more set trap is fine (DeckBotBrain.OversetPressFrom).</summary>
        public double OversetPressFrom { get; init; } = 1;
        /// <summary>A face-up monster of theirs at least this big is a threat worth a trap (DeckBotBrain.StrongMonsterAttack).</summary>
        public int StrongMonsterAttack { get; init; } = 2000;

        /// <summary>
        /// Within a line, each attack of ours worth a Mirror Force for them (a strong attacker, or two or
        /// more attack-position monsters) that their set cards stay down through scales the Mirror Force chance for
        /// the line's later attacks by this (the brain's EvidenceResidual).
        /// </summary>
        public double MirrorReadResidual { get; init; } = 1;

        /// <summary>The Heavy Storm charge grows with the number of our set cards: x max(1, n x this).</summary>
        [Tunable("The Heavy Storm charge grows with the number of our set cards: x max(1, n x this) (CSV S2).")]
        public static readonly Tuned<double> OversetCurve = new(0.5);

        /// <summary>Our set cards that are bait (worth chaining when they're removed): not lost to a wipe (DeckBotBrain.BaitCardIds).</summary>
        public IReadOnlyCollection<int> BaitCodes { get; init; } = Array.Empty<int>();

        /// <summary> What a monster of ours needs protecting, in card units: for each face-up monster, how good it
        /// is (its effects in full, its body at ProtectBodyShare) times how likely it is to be lost (a bigger
        /// attacker of theirs on the field: certain; in their unknown cards: AttackerOdds); the most of these. And
        /// how low our life points are, 0-1 (LowLpFullAt, LowLpScale).
        /// </summary>
        private (double Monster, double Lp) ProtectionNeed(SideSummary ours, SideSummary theirs)
        {
            int theirBest = theirs.Monsters.Where(m => m.FaceUp && m.AttackPosition).Select(m => m.Attack).DefaultIfEmpty(0).Max();
            double monster = 0;
            foreach (var m in ours.Monsters.Where(m => m.FaceUp))
            {
                var card = _values.Get(m.Code, 0);
                double effect = m.Negated ? 0 : MonsterFieldEffect(m.Code, card.Field) + Bonus(m.Code, CardPlace.Field, 0);
                double good = effect + ProtectBodyShare * (MonsterBase + AtkValue(Power(m)));
                int power = m.AttackPosition ? m.Attack : m.Defense;
                double lost = theirBest > power ? 1
                    : AttackerOdds is { } odds && (power + AttackerOddsStep) / AttackerOddsStep is var i && i < odds.Length ? odds[i] : 0;
                monster = Math.Max(monster, good * lost);
            }
            // Never quite 0, rising faster the lower our LP get.
            double lp = ours.LifePoints <= LowLpFullAt ? 1 : Math.Exp(-(ours.LifePoints - LowLpFullAt) / Math.Max(1, LowLpScale));
            return (monster, lp);
        }

        /// <summary>A set card's situational worth beyond its own effect value (card units): see SideScore.</summary>
        private double SetCardSituational(int code, CardValue card, double protectNeed, double lpNeed, List<int> ourSets, SideSummary ours, SideSummary? other, Action<string, double>? into)
        {
            double extra = 0;
            void Add(string rule, double value)
            {
                extra += value;
                if (value != 0)
                    into?.Invoke(rule, value);
            }
            // Only a card that can act on their turn earns these: a trap or a quick-play spell. A set normal spell
            // (Brain Control) can't protect or remove anything until our next turn, so it only pays for being set
            // (SetSpellBase is 0.5 below a hand card).
            if (SearchHost.Cards.Get(code) is not { } setCard || !((setCard.Type & 0x4) != 0 || (setCard.Type & 0x2) != 0 && (setCard.Type & 0x10000) != 0))
                return 0;
            // Protects a monster worth protecting; with our LP low, any card that stops or removes an attacker.
            Add("Set cards protecting monsters", ProtectionWeight * card.Protects * Math.Min(protectNeed, ProtectNeedCap));
            Add("Set cards protecting low LP", LowLpRemovalWeight * lpNeed * Math.Max(card.Protects, (card.Removes & Removes.Monster) != 0 ? 1 : 0));
            // A trap that answers a monster (on its summon or attack, or at any time) waits for their next one.
            // Their unknown hand is inert in the lines, so the lines alone rate such a trap a dead card. Estimate the chance that their unknown hand or draw contains a threat the trap can answer.
            if ((setCard.Type & 0x4) != 0 && (card.Protects > 0 || (card.Removes & Removes.Monster) != 0) && ThreatOdds is { } odds)
            {
                int minAttack = TrapMinAttack.GetOrAdd(code, _ =>
                    System.Text.RegularExpressions.Regex.Match(setCard.Text ?? "", @"(\d+) or more ATK", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                        is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0);
                // 1. ATK over the bar: our biggest Normal Summon in our deck, or our biggest face-up monster as the line ends if higher.
                int bar = OwnLargestNormalAttack ?? StrongMonsterAttack - 1;
                foreach (var mon in ours.Monsters.Where(mon => mon.FaceUp))
                    bar = Math.Max(bar, mon.Attack);
                int threat = bar + 1;
                // 2. Or it beats a monster of ours that isn't expendable (here: not a token; the brain's full expendability isn't in the lines).
                foreach (var mon in ours.Monsters.Where(mon => mon.FaceUp && (mon.Type & 0x4000) == 0))
                    threat = Math.Min(threat, mon.AttackPosition ? mon.Attack : mon.Defense);
                // (3. Bouncers and strong effects count at any ATK: in ThreatOdds.) The trap's own floor ("1500 or more ATK") still applies.
                threat = Math.Max(threat, minAttack);
                int index = Math.Min(odds.Length - 1, (threat + AttackerOddsStep - 1) / AttackerOddsStep);
                // 4. Or an Extra Deck monster: by how explosive their deck is.
                double extraThreat = Math.Clamp(ExtraThreatPerExplosiveness * _explosiveness, 0, 1);
                double chance = 1 - (1 - odds[index]) * (1 - extraThreat);
                Add("Set traps: their next threat to answer", TrapCatchWeight * chance);
            }
            // Removes a card of theirs already on the field: by the best one it can hit.
            if (card.Removes != Removes.None && other is { } theirs)
            {
                double best = 0;
                if ((card.Removes & Removes.Monster) != 0)
                    foreach (var m in theirs.Monsters)
                        best = Math.Max(best, MonsterLoss(m, 1));
                if ((card.Removes & Removes.SpellTrap) != 0)
                    foreach (var (c, up) in theirs.SpellCodes)
                        best = Math.Max(best, SearchView.IsStandIn(c) || !up ? UnknownSetWorth : FaceUpSpellBase + FieldEffectWeight * Taper(_values.Get(c, 1).Field));
                Add("Set cards with a removal target", RemoveThreatWeight * best);
            }
            // Bait (Jar of Greed, Dust Tornado...): their MST, Lyla or Ryko picking among our sets may take it instead of a better one.
            if ((setCard.Type & 0x4) == 0 && BaitCodes.Contains(code) && ourSets.Count > 1)
            {
                double others = ourSets.Where(c => !BaitCodes.Contains(c)).Sum(SetCardWorth);
                Add("Set cards baiting backrow removal", BaitWeight * others / ourSets.Count);
            }
            return extra;
        }

        /// <summary>A set card that protects (CardValue.Protects) gains this times what our most-at-risk monster needs (ProtectionNeed).
        /// Card units; adjust slowly.</summary>
        [Tunable("A set card that protects (CardValue.Protects) gains this times what our most-at-risk monster needs (ProtectionNeed). Card units; adjust slowly.")]
        public static readonly Tuned<double> ProtectionWeight = new(0.5);
        /// <summary>The most a monster's protection need counts for (card units).</summary>
        [Tunable("The most a monster's protection need counts for (card units).")]
        public static readonly Tuned<double> ProtectNeedCap = new(2);
        /// <summary>How much of a monster's body counts toward "how good it is" for protection (its effects count in full).</summary>
        [Tunable("How much of a monster's body counts toward \"how good it is\" for protection (its effects count in full).")]
        public static readonly Tuned<double> ProtectBodyShare = new(0.5);
        /// <summary>With our LP at LowLpFullAt or below, a set card that stops or removes an attacker gains this much (card units).</summary>
        [Tunable("With our LP at LowLpFullAt or below, a set card that stops or removes an attacker gains this much (card units); less as LP rise (LowLpScale).")]
        // set traps protect our life points too, more the lower they are; raised from 0.6 / 1500 (it was ~0.05 a
        // card at 4000 LP), the low end higher still: per card about 0.11 at 8000, 0.41 at 4000, 0.80 at 2000, 1.11
        // at 1000.
        public static readonly Tuned<double> LowLpRemovalWeight = new(1.5);
        [Tunable("Our LP at or below which a stopping/removing set card gets the full LowLpRemovalWeight.")]
        public static readonly Tuned<int> LowLpFullAt = new(100);
        [Tunable("How fast that value falls as our LP rise above LowLpFullAt: exp(-(LP - LowLpFullAt) / this). 3000: about 74% at 1000 LP, 53% at 2000, 27% at 4000, 7% at 8000.")]
        public static readonly Tuned<double> LowLpScale = new(3000);
        /// <summary>Our set trap that answers a monster gains this times the chance their unknown cards (hand + draw) hold one it can hit
        /// (threats as the brain counts them: ThreatOdds, ExtraThreatPerExplosiveness). Card units.</summary>
        [Tunable("Our set trap that answers a monster (on its summon / attack, or any time) gains this times the chance their unknown cards (hand + draw) hold a threat it can hit, as the brain counts threats (over our biggest Normal Summon / face-up monster, beats our non-token monster, bouncer / strong effect, Extra Deck), the trap's \"N or more ATK\" still applying; from every list they're likely on. Card units. User, 2026-11-24: for all traps.")]
        public static readonly Tuned<double> TrapCatchWeight = new(0.18);
        [Tunable("The chance their next turn brings an Extra Deck monster (a threat) is this times their deck's explosiveness (the deck read's, 0-1). For set traps' TrapCatchWeight. User, 2026-11-24.")]
        public static readonly Tuned<double> ExtraThreatPerExplosiveness = new(0.5);

        /// <summary>The chance their unknown cards (hand + draw) hold a threat, by ATK threshold as AttackerOdds; bouncers and strong
        /// effects count at every threshold (OpponentDeckPredictor.ThreatChances; without a deck read, AttackerOdds). Null: no trap term.</summary>
        public double[]? ThreatOdds { get; init; }
        /// <summary>Our biggest Normal Summon in our deck list (DeckBotBrain.OwnLargestNormalAttack): the threat bar. Null: StrongMonsterAttack.</summary>
        public int? OwnLargestNormalAttack { get; init; }

        // A trap's ATK floor from its text ("1500 or more ATK": Bottomless), 0 for any monster; per card code.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> TrapMinAttack = new();
        /// <summary>A set card that can remove a card of theirs already on the field gains this times that card's worth (card units).</summary>
        [Tunable("A set card that can remove a card of theirs already on the field gains this times that card's worth (card units).")]
        public static readonly Tuned<double> RemoveThreatWeight = new(0.3);
        /// <summary>The worth of an unknown set card of theirs, as a removal target.</summary>
        [Tunable("The worth of an unknown set card of theirs, as a removal target.")]
        public static readonly Tuned<double> UnknownSetWorth = new(0.5);
        /// <summary>A set bait card gains this times our other sets' worth over the number of our sets (the share of a random pick).</summary>
        [Tunable("A set bait card gains this times our other sets' worth over the number of our sets (the share of a random pick).")]
        public static readonly Tuned<double> BaitWeight = new(0.5);

        /// <summary>A set card's base worth by its kind: trap, quick-play spell, other spell (and an unknown card).</summary>
        internal static double SetBase(int code) =>
            // (An unknown set card, the stand-in: UnknownSetWorth, as before the split; not the set-spell base.)
            SearchView.IsStandIn(code) || SearchHost.Cards.Get(code) is not { } r ? UnknownSetWorth : (r.Type & 0x4) != 0 ? SetTrapBase : (r.Type & 0x2) != 0 && (r.Type & 0x10000) != 0 ? SetQuickPlayBase : SetSpellBase;


        /// <summary> What their unknown cards might do, since the lines don't guess at them: each is a card of
        /// theirs (0.5), and together they put our board at risk. The more unknown cards and the more explosive
        /// their deck, the likelier they answer our best monster (and some of the rest), so a line that commits
        /// everything to the field pays more.
        /// </summary>
        public double Threat(SideSummary ours)
        {
            if (_unknownCards <= 0 && UnknownSets <= 0)
                return 0;
            // With the deck read: by the answers to our monsters their unknown cards are expected to hold (hunches included), not by how many
            // cards there are. An average unknown card counts as before (UnknownCardRisk).
            double cards = ExpectedAnswers is double answers
                ? AnswerBaseShare * _unknownCards + (1 - AnswerBaseShare) * answers / Math.Max(0.01, TypicalAnswerShare)
                : _unknownCards;
            double risk = Math.Min(ThreatRiskMax, UnknownCardRisk * cards * (ExplosivenessBase + _explosiveness));
            var bodies = ours.Monsters
                .Select(Body)
                .OrderByDescending(v => v).ToList();
            double exposed = bodies.Count == 0 ? 0 : ThreatFirstShare * bodies[0] + ThreatRestShare * bodies.Skip(1).Sum();
            return UnknownCardWorth * (_unknownCards + UnknownSets) + risk * exposed * RiskDiscount;
        }

        /// <summary>How many of their unknown hand cards are expected to answer a monster of ours (AnswersMonsters). Null without a deck read.</summary>
        public double? ExpectedAnswers { get; init; }

        [Tunable("Their threat to our board: this share still goes by how many unknown cards they hold; the rest by the answers those cards are expected to be. Self-play 2026-12-04: our best monster was lost 0.26 of the time against a hand with no answer, 0.37 with one or more.")]
        public static readonly Tuned<double> AnswerBaseShare = new(0.5);

        [Tunable("The share of cards that answer a monster in an average Edison list (0.28): at this share an unknown card's risk is UnknownCardRisk.")]
        public static readonly Tuned<double> TypicalAnswerShare = new(0.28);

        private static readonly System.Text.RegularExpressions.Regex AnswerText = new(
            @"(destroy|banish|return|take control of|remove)[^.]{0,60}(monster|card)|monster[^.]{0,60}(destroy|banish)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> Answers = new();

        /// <summary>Whether a main-deck card played from the hand can get rid of a monster, by its text (traps aren't played from the hand).</summary>
        internal static bool AnswersMonsters(int code) => Answers.GetOrAdd(code, id =>
            SearchHost.Available && SearchHost.Cards.Get(id) is { } card && (card.Type & 0x4) == 0 && AnswerText.IsMatch(card.Text ?? ""));

        /// <summary>Their face-up monsters that stop our Special Summons as the decision is made (official ids).</summary>
        public IReadOnlySet<int> LockHosts { get; init; } = new HashSet<int>();
        [Tunable("A monster of theirs that stops our Special Summons, by its own effect (Archlord Kristya) or one tied to it (Relinquished through Djinn Releaser of Rituals): this much more on the field. User, 2026-12-03: 3.5.")]
        public static readonly Tuned<double> SpecialSummonLockValue = new(3.5);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> TextLocks = new();
        /// <summary>Its own text stops its controller's opponent (or both players) Special Summoning.</summary>
        internal static bool TextStopsSpecialSummons(int code) => TextLocks.GetOrAdd(code, id => SearchHost.Available &&
            (SearchHost.Cards.Get(id) ?? SearchHost.Cards.Get(SearchHost.CanonicalId(id)))?.Text is { } text &&
            (text.Contains("neither player can special summon", StringComparison.OrdinalIgnoreCase) || text.Contains("your opponent cannot special summon", StringComparison.OrdinalIgnoreCase)));

        private double Bonus(int code, CardPlace place, int side)
        {
            if (side == 1 && place == CardPlace.Field && (TextStopsSpecialSummons(code) || LockHosts.Contains(SearchHost.CanonicalId(code) is > 0 and var id ? id : code)))
                return SpecialSummonLockValue;
            if (side != 0 || _cardBonus == null)
                return 0;
            try { return _cardBonus(code, place); }
            catch { return 0; }
        }



        /// <summary>One player?s field value in card units, optionally broken down by rule.</summary>
        public double BoardScore(SideSummary s, int side, SideSummary? other = null, Action<string, double>? into = null)
        {
            double Effect(double points, double weight) => weight * Taper(points);
            double value = 0;
            void Add(string category, double v)
            {
                value += v;
                if (into != null && v != 0)
                    into(category, v);
            }
            void AddPair(string firstRule, double first, string secondRule, double second)
            {
                value += first + second;
                if (first != 0)
                    into?.Invoke(firstRule, first);
                if (second != 0)
                    into?.Invoke(secondRule, second);
            }

            // Monsters: body (current ATK, or DEF in defence) plus what their effects can still do on the field (nothing when
            // negated: a Synchro summoned by Vayu is only its body).
            for (int i = 0; i < s.Monsters.Count; i++)
            {
                if (s.DariusRevives?.Contains(i) == true)
                    continue;
                var m = s.Monsters[i];
                double before = value;
                var card = _values.Get(m.Code, side);
                // Lyla's effect destroys a spell/trap: with none on the other side it's worth nothing.
                bool idle = SearchHost.Is(m.Code, LylaLightswornSorceress) && other != null && other.SpellCodes.Count == 0;
                if (m.FaceUp)
                {
                    AddPair("Face-up monsters: base value", MonsterBase, "Face-up monsters: ATK/DEF value", AtkValue(Power(m)));
                    double fieldEffect = m.Negated || idle ? 0 : MonsterFieldEffect(m.Code, card.Field);
                    if (fieldEffect > 0 && EffectCostsTribute(m.Code) && !HasCheapFodder(s, i, side))
                        fieldEffect *= NoFodderEffectShare;
                    Add(SideMonsterEffects, fieldEffect);
                    if (side == 0 && !m.Negated && SearchHost.Is(m.Code, RedDragonArchfiend) && (other == null || other.Monsters.Count(x => !x.AttackPosition) < 2))
                        Add(SideMonsterEffects, RedDragonDrawbackPenalty);
                }
                else if (card.LikesSet)
                    AddPair("Set monsters with effects: base value", SetFlipBase,
                        "Set monsters: unused effects", Effect(card.Held, FieldEffectWeight));
                else
                    Add("Set monsters: walls", WallValue);
                Add(SideOverrides, Bonus(m.Code, m.FaceUp ? CardPlace.Field : CardPlace.Set, side));
                if (into != null && value != before)
                    into("By card" + SubPart + CardNames.GetWithId(m.Code), value - before);
            }
            // Set traps retain their hand value in CardAdvantageDelta. BoardScore measures the benefit of deploying them.
            // Face-up spells/traps are valued for their lasting effects.
            var (protectNeed, lpNeed) = side == 0 && other != null ? ProtectionNeed(s, other) : (0, 0);
            var ourSets = side == 0 ? s.SpellCodes.Where(c => !c.FaceUp && !SearchView.IsStandIn(c.Code)).Select(c => c.Code).ToList() : new List<int>();
            int deadCalls = s.DeadCalls;
            foreach (var (code, faceUp) in s.SpellCodes.Where(c => !SearchView.IsStandIn(c.Code))) // stand-ins count in Threat
            {
                if (faceUp && deadCalls > 0 && SearchHost.Is(code, CallOfTheHaunted) && deadCalls-- > 0)
                    continue;
                double before = value;
                var card = _values.Get(code, side);
                bool setTrap = !faceUp && IsKnownTrap(code);
                // Our Black Whirlwind with no Blackwing to summon does nothing face-up: worth what it was in hand (it counts 1 on the field in
                // CardAdvantageDelta, so only the difference here), not more (2026-12-10: activated to bank its field value).
                if (faceUp && side == 0 && SearchHost.Is(code, BlackWhirlwind) && !s.HandCodes.Any(IsBlackwingMonster))
                {
                    Add("Face-up spells/traps: idle, as in hand", PlusOneBonus * (HandCardValue(code, 0) - 1));
                    if (into != null && value != before)
                        into("By card" + SubPart + CardNames.GetWithId(code), value - before);
                    continue;
                }
                if (faceUp)
                    AddPair("Face-up spells/traps: base value", FaceUpSpellBase, "Face-up spells/traps: effects", Effect(card.Field, FieldEffectWeight));
                else if (setTrap)
                    Add("Set traps: nominal bonus", SetTrapBase);
                else
                    AddPair("Set spells: base value", SetBase(code), "Set spells: effects", Effect(card.Held, HeldEffectWeight));
                if (!faceUp && side == 0)
                    value += SetCardSituational(code, card, protectNeed, lpNeed, ourSets, s, other, into);
                if (!setTrap)
                    Add(SideOverrides, Bonus(code, faceUp ? CardPlace.Field : CardPlace.Set, side));
                if (into != null && value != before)
                    into("By card" + SubPart + CardNames.GetWithId(code), value - before);
            }
            return value;
        }

        private static bool IsBlackwingMonster(int code) =>
            (SearchHost.Type(code) & 0x1) != 0 && SearchHost.Cards.Get(code)?.SetCodes().Any(set => (set & 0x0fff) == 0x33) == true;

        internal const string SideMonsterEffects = "Face-up monsters: effects";
        internal const string SideOverrides = "Card value overrides";
        /// <summary>Separates a score name from its rule label in the breakdown.</summary>
        internal const string SubPart = " :: ";
    }
}
