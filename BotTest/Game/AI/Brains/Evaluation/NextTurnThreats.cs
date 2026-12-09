using BotTest.Game.AI.Search;
using DuelSim.Engine;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// A two-turn plan without searching two turns (user, 2026-12-04): what a line leaves for next turn, as our threats against their
    /// answers left. Our threats are ranked by value (monsters on the field, monsters in hand we can bring down, graveyard monsters we can
    /// bring back); their answers (set cards that stop us, answers likely in their hand) take the biggest first. A threat counts for the
    /// share their answers can't reach, so a spare card that draws out a trap makes the boss we kept back worth more next turn, and
    /// walking the boss into the trap loses that.
    /// </summary>
    internal sealed partial class BoardEvaluator
    {
        [Tunable("Next turn: what our threats left past their answers count for (card units per card unit of threat). User, 2026-12-04: bait their answers with spare cards before the best ones come down.")]
        public static readonly Tuned<double> NextTurnThreatWeight = new(0.3);

        [Tunable("Next turn: a threat we can't bring down or back yet (a Level 7 in hand without tributes, a graveyard monster with no way back, a Vayu without a pair) counts this share.")]
        public static readonly Tuned<double> PartialThreatCredit = new(0.4);

        [Tunable("Next turn: the ATK a Vayu with a live pair in our graveyard counts at (the synchro it makes).")]
        public static readonly Tuned<int> VayuPairThreatAttack = new(2500);

        /// <summary>Each of their unknown set spells/traps' chance to stop us (0 when the lines deal them as scenarios).</summary>
        public double SetStopPerCard { get; init; }

        /// <summary>Each of their unknown hand cards' chance to answer a monster (ExpectedAnswers over their unknown cards).</summary>
        public double HandAnswerPerCard { get; init; }

        /// <summary>The deck's own say on whether a card of ours can come down (hand) or back (graveyard) next turn: 1 yes, else partial;
        /// null: the generic rule (DeckBotBrain.ThreatReady).</summary>
        public Func<int, CardPlace, SideSummary, double?>? ThreatReady { get; init; }

        /// <summary>Our threats' worth next turn past their answers (card units, before NextTurnThreatWeight).</summary>
        public double NextTurnThreats(SideSummary ours, SideSummary theirs)
        {
            var threats = new List<(double Value, double Ready)>();
            foreach (var m in ours.Monsters)
                if ((m.Type & 0x4000) == 0)
                    threats.Add((MonsterLoss(m, 0), 1));
            int fieldMonsters = ours.Monsters.Count;
            foreach (int code in ours.HandCodes.Where(c => !SearchView.IsStandIn(c)))
                if (SearchHost.Cards.Get(code) is { } card && (card.Type & 0x1) != 0)
                {
                    double ready = ThreatReady?.Invoke(code, CardPlace.Hand, ours) ??
                                   (card.Level <= 4 || card.Level <= 6 && fieldMonsters >= 1 || fieldMonsters >= 2 ? 1 : PartialThreatCredit);
                    threats.Add((PrintedWorth(code, card.Attack), ready));
                }
            foreach (int code in ours.GraveCodes.Where(c => !SearchView.IsStandIn(c)).Distinct())
                if (ThreatReady?.Invoke(code, CardPlace.Grave, ours) is double ready && ready > 0 && SearchHost.Cards.Get(code) is { } card)
                    threats.Add((PrintedWorth(code, SearchHost.Is(code, CardId.BlackwingVayuTheEmblemOfHonor) ? VayuPairThreatAttack : card.Attack), ready));
            if (threats.Count == 0)
                return 0;
            // Their answers left: set cards that stop us (a scenario's real card counts whole), and their hand's.
            double answers = 0;
            foreach (var (code, faceUp) in theirs.SpellCodes.Where(c => !c.FaceUp))
                answers += code == SearchView.InertCard ? SetStopPerCard
                    : code == SearchView.HarmlessSetCard ? 0
                    : !OpponentDeckPredictor.IsStopper(OpponentDeckPredictor.Normalize(code)) ? 0
                    : OpponentDeckPredictor.IsDisruption(code) ? DisruptionWeight : 1;
            foreach (int code in theirs.HandCodes)
                answers += code == SearchView.InertCard ? HandAnswerPerCard : AnswersMonsters(code) ? 1 : 0;
            // The biggest threat takes the first answer: the k-th (from 0) is reached for the share of answers past k.
            double worth = 0;
            int k = 0;
            foreach (var (value, ready) in threats.OrderByDescending(t => t.Value * t.Ready))
                worth += value * ready * (1 - Math.Clamp(answers - k++, 0, 1));
            return worth;
        }

        // A monster as it would stand on the field: its body and effects, and the card itself.
        private double PrintedWorth(int code, int attack) =>
            MonsterBase + AtkValue(attack) + MonsterFieldEffect(code, _values.Get(code, 0).Field) + PlusOneBonus * MonsterCardValue;
    }
}
