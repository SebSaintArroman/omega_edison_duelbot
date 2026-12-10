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
    /// <summary>
    /// RULE deck.compulsory-on-attack: on their turn, Compulsory Evacuation Device on their monsters prefers to wait for the attack.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        /// <summary>
        /// A small hold on Compulsory Evacuation Device on their turn before the attack comes, unless the brain chose it here
        /// (saving our own monster) or it's doomed (HeroFrog's Draw Phase clear marks its backrow doomed). There are plenty of reasons to use it
        /// early, so this is only a nudge; the big cost is on bouncing a monster that comes straight back from the hand (BounceSelfSummoner.cs).
        /// </summary>
        private async Task HoldCompulsoryBeforeAttackAsync(BotStateHeader header, IReadOnlyList<DynamicCard> offered, int answer)
        {
            if (IsOwnTurn(header) || await CurrentField.IsBotUnderAttack())
                return;
            for (int i = 0; i < offered.Count; i++)
                if (i != answer && offered[i].IsCode(CompulsoryEvacuationDevice) && offered[i].CurrentCoordinates.Controller == 0 &&
                    !await DoomedAsync(offered[i]))
                    HoldActivation(offered[i].ID, DeckRules.CompulsoryOnAttack);
        }
    }
}
