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
        /// The brain's own order of play: when we attack this turn it attacks first and sets in Main Phase 2. Removes the sets
        /// from the brain's own options only; the search still has them and weighs setting now itself (no block, no cost).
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
