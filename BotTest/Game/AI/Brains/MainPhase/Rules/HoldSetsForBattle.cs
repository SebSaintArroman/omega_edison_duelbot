using BotTest.Game.Field;
using BotTest.Utils;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    public abstract partial class DeckBotBrain
    {
        /// <summary>
        /// RULE deck.sets-after-battle (see SetsWaitForMainPhase2Async in Battle/EnteringBattle.cs)
        /// When we attack this turn, attack first and set in Main Phase 2. The brain's own options lose the sets here; the search
        /// keeps them but a line that sets now pays for it (HoldSetsBeforeBattleAsync).
        /// </summary>
        private async Task<DecisionContext<IdleCmdData>> SetsWaitForBattleAsync(DecisionContext<IdleCmdData> context)
        {
            if (((context.StateData.MonsterSetableCards?.Length ?? 0) == 0 && (context.StateData.SpellSetableCards?.Length ?? 0) == 0) ||
                !await SetsWaitForMainPhase2Async(context))
                return context;
            var attackFirst = context.StateData;
            attackFirst.MonsterSetableCards = Array.Empty<DynamicCard>();
            attackFirst.SpellSetableCards = Array.Empty<DynamicCard>();
            return context with { StateData = attackFirst };
        }

        /// <summary>
        /// RULE deck.sets-after-battle (search side)
        /// Every set on offer while sets should wait is held, whatever the brain went on to pick, so a search line that sets
        /// now pays (user, 2026-12-11: "the whole point of this was a search line rule").
        /// </summary>
        private async Task HoldSetsBeforeBattleAsync(DecisionContext<IdleCmdData> context)
        {
            var monsters = context.StateData.MonsterSetableCards ?? Array.Empty<DynamicCard>();
            var spells = context.StateData.SpellSetableCards ?? Array.Empty<DynamicCard>();
            if (monsters.Length + spells.Length == 0 || !await SetsWaitForMainPhase2Async(context))
                return;
            foreach (var card in monsters)
                Hold(card.ID, MainAction.SetMonster, DeckRules.SetsAfterBattle);
            foreach (var card in spells)
                Hold(card.ID, MainAction.SetSpell, DeckRules.SetsAfterBattle);
        }

        /// <summary>
        /// RULE deck.sets-after-battle (summon side)
        /// The brain's own monster sets and blockers wait for Main Phase 2 when we attack this turn: the battle's outcome may
        /// change what's worth setting. True: decide nothing now.
        /// </summary>
        private async Task<bool> MonsterSetsWaitForBattleAsync(SummonSituation s)
        {
            if (!await SetsWaitForMainPhase2Async(s.Context))
                return false;
            if (s.Summonable.Count + s.Settable.Count > 0)
                StapleNote(s.Context, "hold monster sets until Main Phase 2");
            return true;
        }
    }
}
