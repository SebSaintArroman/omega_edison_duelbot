using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    public abstract partial class DeckBotBrain
    {
        /// <summary>
        /// RULE deck.gottoms-keeps-itself
        /// XX-Saber Gottoms' effect tributes an X-Saber for one random card from their hand. With no other X-Saber it
        /// would give up its own 3100 body: held, unless Gottoms is about to be removed anyway. User, 2026-12-11: "using
        /// gottoms effect was crazy there".
        /// </summary>
        private async Task HoldGottomsTributingItselfAsync(DecisionContext<IdleCmdData> context)
        {
            var gottoms = (context.StateData.ActivableCards ?? Array.Empty<DynamicCard>()).FirstOrDefault(card =>
                card.IsCode(XXSaberGottoms) && card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone);
            if (gottoms.ID <= 0)
                return;
            bool otherXSaber = (await GetBotMonsterCardsAsync()).Any(card => card.IsFaceup() && !SameZone(card, gottoms) &&
                OmegaBotWrapper.Logging.CardNames.Get(card.ID).Contains("X-Saber", StringComparison.Ordinal));
            if (otherXSaber || await DoomedAsync(gottoms, context.Header) || !Rule(DeckRules.GottomsKeepsItself))
                return;
            Hold(XXSaberGottoms, MainAction.Activate, DeckRules.GottomsKeepsItself);
        }
    }
}
