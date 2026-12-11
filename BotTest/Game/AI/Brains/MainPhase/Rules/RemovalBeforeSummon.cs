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
        // Monsters whose own summon is how their spell/trap removal gets used.
        private static readonly int[] RemovalSummons = { LylaLightswornSorceress, LylaLightswornSorceressPreErrata };

        /// <summary>
        /// RULE deck.removal-before-summon
        /// They have a spell/trap and our removal is ready (MST, Dust Tornado, Heavy Storm, Lyla on the field or still to be
        /// summoned): every other monster summon is held, so a search line that summons first pays for it. User, 2026-12-11:
        /// "spell and trap removal should always come before monster summons".
        /// </summary>
        private async Task HoldSummonsBeforeRemovalAsync(DecisionContext<IdleCmdData> context)
        {
            var idle = context.StateData;
            var summons = idle.SummonableCards ?? Array.Empty<DynamicCard>();
            var specials = idle.SpecialSummonableCards ?? Array.Empty<DynamicCard>();
            if (summons.Length + specials.Length == 0)
                return;
            int theirs = (await GetEnemySpellCardsAsync()).Count;
            if (theirs == 0)
                return;
            int ours = (await CurrentField.GetCardsInSpellZone()).Count(card => card.ID > 0);
            bool ready = summons.Any(card => card.IsCode(RemovalSummons)) ||
                (idle.ActivableCards ?? Array.Empty<DynamicCard>()).Any(card => card.CurrentCoordinates.Controller == 0 &&
                    (card.IsCode(MysticalSpaceTyphoon, DustTornado) ||
                     // Heavy Storm takes ours too: only when they lose more.
                     card.IsCode(HeavyStorm) && theirs > ours ||
                     card.IsCode(RemovalSummons) && card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone));
            if (!ready || !Rule(DeckRules.RemovalBeforeSummon))
                return;
            foreach (var card in summons.Where(card => !card.IsCode(RemovalSummons)))
                Hold(card.ID, MainAction.Summon, DeckRules.RemovalBeforeSummon);
            foreach (var card in specials.Where(card => !card.IsCode(RemovalSummons)))
                Hold(card.ID, MainAction.SpSummon, DeckRules.RemovalBeforeSummon);
        }
    }
}
