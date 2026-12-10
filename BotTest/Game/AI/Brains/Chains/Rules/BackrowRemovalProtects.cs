using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary> RULE deck.backrow-removal-protects: our spell/trap removal (MST, Dust Tornado, Heavy Storm) clears
    /// the way for our monsters, in our Main Phase 1 before a summon or an attack; anywhere else it's held. Not
    /// held: a doomed card (it's used anyway), a face-up card of theirs that matters (deck.mst-into-continuous),
    /// and Machina Jinzo's own Future Fusion in the Draw Phase.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        private static readonly int[] BackrowRemoval = { MysticalSpaceTyphoon, DustTornado, HeavyStorm };

        /// <summary>A face-up spell/trap of theirs worth removing any time (FaceUpSpellMattersAsync), or Jinzo's own Future Fusion case.</summary>
        private async Task<bool> BackrowRemovalHasStandingUseAsync(DuelPhase phase)
        {
            if (SearchMstOwnFutureFusion && phase == DuelPhase.Draw)
                return true;
            foreach (var card in await GetEnemySpellCardsAsync())
                if (await FaceUpSpellMattersAsync(card) != null)
                    return true;
            return false;
        }

        /// <summary>
        /// Our removal offered where it clears no way is held (unless doomed or it has a standing use). The caller skips this where
        /// it does clear the way: our Main Phase 1, and at the Main Phase menu only with a summon or the Battle Phase still to come
        /// (whatever the brain chose: its flow can pick a play before it reaches its removal rules).
        /// </summary>
        private async Task HoldBackrowRemovalAsync(IReadOnlyList<DynamicCard> offered, DuelPhase phase)
        {
            bool? standing = null;
            foreach (var card in offered)
            {
                if (card.CurrentCoordinates.Controller != 0 || !card.IsCode(BackrowRemoval) || await DoomedAsync(card))
                    continue;
                standing ??= await BackrowRemovalHasStandingUseAsync(phase);
                if (standing == true)
                    return;
                HoldActivation(card.ID, DeckRules.BackrowRemovalProtects);
            }
        }
    }
}
