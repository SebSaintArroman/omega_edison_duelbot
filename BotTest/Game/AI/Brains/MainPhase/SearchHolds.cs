using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using OmegaBotWrapper.Heuristics;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    public abstract partial class DeckBotBrain
    {
        /// <summary>Torrential chance (the brain's backrow read) from which the test-for-Torrential rule applies.</summary>
        [Tunable("Whatever the brain chose, sets wait for Main Phase 2 when a battle worth entering is ahead (deck.sets-after-battle): recorded for every deck after its decision, so a line that sets now pays even where the brain's flow picked its play before it ever considered sets (seen 2026-11-11: Icarus Attack set before Goyo's synchro, Raigeki Break before Indomitable, both unpenalised). Not when the brain s...", Group = TableGroups.RuleParams)]
        public double TorrentialTestChance { get; set; } = 0.1;

        /// <summary>
        /// Test for Torrential (DeckRules.TestForTorrential): with Torrential suspected and more than one monster we could summon now,
        /// the least important one that can attack this turn (into their weakest monster, or directly) goes first; the more important
        /// ones are held, so a line that opens with one of them pays. Importance: the card's worth on the field (EffectEvaluator).
        /// </summary>
        private async Task HoldForTorrentialTestAsync(DecisionContext<IdleCmdData> context)
        {
            // Pressing (the risk tolerance above its base) relaxes it: the threshold rises up to 3x.
            await RiskToleranceAsync();
            if (TorrentialChance < TorrentialTestChance * (1 + 2 * RiskPressNow) || !Rule(DeckRules.TestForTorrential))
                return;
            var data = context.StateData;
            var candidates = new List<(DynamicCard Card, MainAction Action)>();
            foreach (var card in data.SummonableCards ?? Array.Empty<DynamicCard>())
                candidates.Add((card, MainAction.Summon));
            foreach (var card in data.SpecialSummonableCards ?? Array.Empty<DynamicCard>())
                candidates.Add((card, MainAction.SpSummon));
            candidates = candidates.Where(c => c.Card.ID > 0).GroupBy(c => c.Card.ID).Select(g => g.First()).ToList();
            if (candidates.Count < 2)
                return;
            // Can it attack this turn: a Battle Phase still ahead, and their field empty or a monster of theirs it beats.
            bool battleAhead = (DuelPhase)context.Header.CurrentPhase == DuelPhase.Main1 && data.CanBattlePhase;
            var theirs = (await GetEnemyMonsterCardsAsync()).Where(c => c.ID > 0 || c.CurrentCoordinates.Location != 0).ToList();
            int weakest = theirs.Count == 0 ? -1
                : theirs.Select(c => !c.IsFaceup() ? int.MaxValue : c.IsAttack() ? c.Attack : c.Defense).Min();
            bool Pressures(DynamicCard card) => battleAhead && card.Attack > 0 && (weakest < 0 || card.Attack > weakest);
            var grave = (await CurrentField.GetBotField()).OwnSide.Grave ?? Array.Empty<int>();
            var worth = new Dictionary<int, double>();
            foreach (var (card, _) in candidates)
                worth[card.ID] = (await EffectEvaluator.ScoreOnFieldAsync(card.ID, grave)).Item1;
            var tester = candidates.Where(c => Pressures(c.Card)).OrderBy(c => worth[c.Card.ID]).FirstOrDefault();
            if (tester.Card.ID <= 0)
                return;
            foreach (var (card, action) in candidates)
                if (worth[card.ID] > worth[tester.Card.ID] + TorrentialTestMargin)
                    Hold(card.ID, action, DeckRules.TestForTorrential);
        }

        /// <summary>A deck's own holds at a main-phase decision (before the search reads them). Default: none.</summary>
        protected virtual Task DeckHoldsAsync(DecisionContext<IdleCmdData> context) => Task.CompletedTask;

        /// <summary> Trap Dustshoot is set whenever they hold 3 or more cards. Ending the turn with it still in
        /// hand is held, so a line that doesn't set it pays for it (in the lines their hand is blank cards, so
        /// Dustshoot itself never shows its worth there).
        /// </summary>
        private async Task HoldTrapDustshootUnsetAsync(DecisionContext<IdleCmdData> context)
        {
            if (!(context.StateData.SpellSetableCards ?? Array.Empty<DynamicCard>()).Any(card => card.IsCode(TrapDustshoot)) || !context.StateData.CanEndPhase)
                return;
            int theirHand = ((await CurrentField.GetBotField()).EnemySide.Hand ?? Array.Empty<int>()).Length;
            if (theirHand >= DustshootSetAtHand && Rule(DeckRules.SetTrapDustshoot))
                HoldPhaseMove("end", DeckRules.SetTrapDustshoot);
        }

        [Tunable("Trap Dustshoot is set (ending the turn without it is held) when their hand has this many cards or more.", Group = TableGroups.RuleParams)]
        public static readonly Tuned<int> DustshootSetAtHand = new(3);

        /// <summary> Monsters whose effect works from the hand (Battle Fader, Honest, Kalut) aren't set: set, they
        /// lose it.
        /// </summary>
        private void HoldHandTrapSets(DecisionContext<IdleCmdData> context)
        {
            foreach (var card in context.StateData.MonsterSetableCards ?? Array.Empty<DynamicCard>())
                if ((card.IsCode(BattleFader) || card.IsCode(Honest) || card.IsCode(BlackwingKalutTheMoonShadow)) && Rule(DeckRules.NoHandTrapSet))
                    Hold(card.ID, MainAction.SetMonster, DeckRules.NoHandTrapSet);
        }


        /// <summary>Setting Burial from a Different Dimension with none of our monsters banished: held (see DeckRules.NoEmptyBurialSet).</summary>
        private async Task HoldEmptyBurialSetAsync(DecisionContext<IdleCmdData> context)
        {
            if (!(context.StateData.SpellSetableCards ?? Array.Empty<DynamicCard>()).Any(card => card.IsCode(BurialFromADifferentDimension)))
                return;
            foreach (int id in (await CurrentField.GetBotField()).OwnSide.Banish ?? Array.Empty<int>())
                if (id > 0 && await CardDatabase.GetAsync(id) is DBCardInfo info && (info.Type & 0x1) != 0)
                    return; // a banished monster of ours: Burial can be bait or a play
            Hold(BurialFromADifferentDimension, MainAction.SetSpell, DeckRules.NoEmptyBurialSet);
        }

        /// <summary> Whatever the brain chose, sets wait for Main Phase 2 when a battle worth entering is ahead
        /// (deck.sets-after-battle): recorded for every deck after its decision, so a line that sets now pays even
        /// where the brain's flow picked its play before it ever considered sets. Not when the brain set something
        /// itself, or its flow already recorded the hold.
        /// </summary>
        private async Task HoldSetsBeforeBattleAsync(DecisionContext<IdleCmdData> context, IdleCmdResponse brainChoice)
        {
            try
            {
                if (brainChoice.Action is MainAction.SetSpell or MainAction.SetMonster)
                    return;
                var data = context.StateData;
                var spells = data.SpellSetableCards ?? Array.Empty<DynamicCard>();
                var monsters = data.MonsterSetableCards ?? Array.Empty<DynamicCard>();
                if (spells.Length + monsters.Length == 0 || Holds.Any(h => h.Rule is DeckRules.HoldSetsForBattle or DeckRules.HoldMonsterSetsForBattle))
                    return;
                if (!await SetsWaitForMainPhase2Async(context))
                    return;
                foreach (var card in spells)
                    Hold(card.ID, MainAction.SetSpell, DeckRules.HoldSetsForBattle);
                foreach (var card in monsters)
                    Hold(card.ID, MainAction.SetMonster, DeckRules.HoldMonsterSetsForBattle);
            }
            catch
            {
                // A hold is only a penalty for the search; it must never cost the bot its answer.
            }
        }
    }
}
