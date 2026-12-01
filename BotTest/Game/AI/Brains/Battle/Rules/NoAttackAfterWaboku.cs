using BotTest.Game.Field;
using BotTest.Utils;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;

namespace BotTest.Game.AI.Brains
{
    public abstract partial class DeckBotBrain
    {
        /// <summary>
        /// RULE deck.no-attack-after-waboku (a hard rule, user 2026-12-01)
        /// Once the opponent activated Waboku this turn, no more attacks: their monsters can't be destroyed by battle and
        /// they take no damage, and a battle only gives their Gladiator Beast its tag-out. Leave the Battle Phase. The search
        /// filters the attacks out (SearchMoveRules.WabokuStopsAttacks), so there's no weight: only the switch
        /// DeckBotBrain.deck.no-attack-after-waboku.HardRule (scoring-table: GladiatorControl 0, off).
        /// </summary>
        private BattleCmdResponse? NoAttackAfterWaboku(DecisionContext<BattleCmdData> context, IEnumerable<DynamicCard> offered)
        {
            if (!TheirWabokuThisTurn || !Rule(DeckRules.NoAttackAfterWaboku))
                return null;
            context.Bot.LogNote("deck brain: no more attacks: their Waboku was activated this turn (no destruction, no damage)");
            ClearAim();
            return LeaveBattle(context);
        }
    }
}
