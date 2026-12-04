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
    /// RULE deck.stardust-negates: our face-up Stardust Dragon negates their destruction effect. The engine only offers it when
    /// a card or effect that would destroy cards on the field is activated; it comes back in the End Phase, so it costs nothing
    /// lasting. User, 2026-12-04: lines followed a "don't chain" default (no rule for our own Stardust) though negating scored
    /// far better (+5.96 against -0.44 after their Mirror Force).
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        /// <summary>The chain index of our Stardust Dragon when their chain link is the one to negate; null otherwise.</summary>
        private int? OurStardustNegates(DecisionContext<SelectChainData> context, int brainIndex)
        {
            var cards = context.StateData.SelectableCards ?? Array.Empty<DynamicCard>();
            int stardust = Array.FindIndex(cards, card => card.CurrentCoordinates.Controller == 0 && card.IsCode(StardustDragon) &&
                                                          card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone);
            if (stardust < 0 || brainIndex == stardust || context.Header.LastChainPlayer != 1 || !Rule(DeckRules.StardustNegates))
                return null;
            context.Bot.LogNote($"deck brain: chain {CardNames.Get(cards[stardust].ID)}: negate their destruction effect (it comes back in the End Phase)");
            return stardust;
        }
    }
}
