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
    /// RULE deck.ryko-for-big-play: flip our face-down Ryko to clear their backrow before a big play, the way MST, Raigeki
    /// Break and a big-play Heavy Storm do (user, 2026-11-30: Machina Control summoned into a set Torrential with a face-down
    /// Ryko on the field, and lost Ryko with the rest).
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        /// <summary>
        /// A face-down FLIP monster of ours whose flip hits a card (Ryko), their set spells/traps, and a big play pending:
        /// flip it first (committing to the play). The last choice for this, after MST, Raigeki Break and a big-play Heavy Storm
        /// (user, 2026-11-30). Not into a negator.
        /// </summary>
        protected async Task<IdleCmdResponse?> TryRykoForBigPlayAsync(DecisionContext<IdleCmdData> context, IdleCmdData state)
        {
            if ((DuelPhase)context.Header.CurrentPhase != DuelPhase.Main1 ||
                !(await GetEnemySpellCardsAsync()).Any(card => !card.IsFaceup()))
                return null;
            var flip = (state.ReposableCards ?? Array.Empty<DynamicCard>())
                .FirstOrDefault(card => !card.IsFaceup() && HasFlipEffect(card) && FlipHitsACard(card.ID));
            if (flip.ID <= 0 || await DestructionNegatedAsync(context, flip.ID) != null ||
                await BigPlayPendingAsync(context) is not string bigPlay || !Rule(DeckRules.RykoForBigPlay))
                return null;
            CommitToBigPlay(context.Header.CurrentTurn);
            StapleNote(context, $"flip {CardNames.Get(flip.ID)} to clear their backrow for a big play: {bigPlay} (committing to it this turn)");
            return flip.Reposition();
        }
    }
}
