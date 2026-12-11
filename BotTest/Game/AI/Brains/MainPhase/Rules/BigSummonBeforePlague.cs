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
        /// RULE deck.big-summon-before-plague
        /// They have a set spell/trap and one of our big monsters can come out now: Plaguespreader waits, so a summon-response
        /// trap hits the big monster while the weak one is still where it was. User, 2026-12-11: "if i used bottomless, then it
        /// would be stuck with a plague in atk. so it's safer to go for fortress first then plague".
        /// </summary>
        private async Task HoldPlagueBeforeBigSummonAsync(DecisionContext<IdleCmdData> context)
        {
            const int BottomlessSize = 1500;
            var idle = context.StateData;
            var summons = idle.SummonableCards ?? Array.Empty<DynamicCard>();
            bool Big(DynamicCard card) => !card.IsCode(PlaguespreaderZombie) && card.Attack >= BottomlessSize;
            // (Not from the Extra Deck: a Synchro may need Plaguespreader first.)
            bool bigSpecial = (idle.SpecialSummonableCards ?? Array.Empty<DynamicCard>())
                .Any(card => card.CurrentCoordinates.Location != (byte)CardLocation.Extra && Big(card));
            bool bigNormal = summons.Any(Big);
            if (!bigSpecial && !bigNormal || !(await GetEnemySpellCardsAsync()).Any(card => !card.IsFaceup()) ||
                !Rule(DeckRules.BigSummonBeforePlague))
                return;
            // Its Normal Summon only waits for a Special Summon (a big Normal Summon would use the same one).
            if (bigSpecial && summons.Any(card => card.IsCode(PlaguespreaderZombie)))
                Hold(PlaguespreaderZombie, MainAction.Summon, DeckRules.BigSummonBeforePlague);
            if ((idle.ActivableCards ?? Array.Empty<DynamicCard>()).Any(card => card.IsCode(PlaguespreaderZombie) &&
                    card.CurrentCoordinates.Location == (byte)CardLocation.Grave))
                Hold(PlaguespreaderZombie, MainAction.Activate, DeckRules.BigSummonBeforePlague);
        }
    }
}
