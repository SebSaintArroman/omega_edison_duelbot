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
    /// Mist Wurm, shared by every deck that runs it (user, 2026-12-04): "If this card is Synchro Summoned: target up to 3 cards
    /// your opponent controls; return them to the hand". Like Brionac: their best cards first (an Extra Deck monster or token
    /// goes back for good), or their monsters and backrow when that pushes for game. Summoning it at all is meant for going for
    /// game: lines that summon it and don't win pay LineRules.MistWurmWithoutWinCost.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        /// <summary>Mist Wurm's targets (its trigger asks for up to 3 of their cards to return). Null when this isn't that prompt.</summary>
        protected async Task<IList<byte>?> MistWurmPickAsync(DecisionContext<SelectCardData> context)
        {
            var state = context.StateData;
            if ((DHint)state.SelectionHint != DHint.RTOHAND || state.SelectableCards is not { Length: > 0 } cards ||
                cards.Any(card => card.CurrentCoordinates.Controller == 0))
                return null;
            var ours = await GetBotMonsterCardsAsync();
            if (!ours.Any(card => card.IsFaceup() && card.IsCode(MistWurm)) || !Rule(DeckRules.MistWurmTargets))
                return null;
            int max = Math.Max(1, state.Maximum), min = Math.Max(1, state.Minimum);
            var indexed = cards.Select((card, i) => (Card: card, Index: i)).ToList();
            var monsters = indexed.Where(x => x.Card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone).ToList();
            var backrow = indexed.Where(x => x.Card.CurrentCoordinates.Location == (byte)CardLocation.SpellZone)
                .OrderBy(x => x.Card.IsFaceup() ? 1 : 0).ToList();
            int oppLp = await CurrentField.GetBotLifePoints(isOwnSide: false);
            bool battleAhead = (DuelPhase)context.Header.CurrentPhase == DuelPhase.Main1 && context.Header.CurrentTurn > 1;
            int ourAttack = ours.Where(card => card.IsFaceup() && card.IsAttack() && !card.Attacked).Sum(EffectiveAttack);
            List<(DynamicCard Card, int Index)> picks;
            string why;
            if (battleAhead && monsters.Count <= max && ourAttack >= oppLp)
            {
                // For game: every monster of theirs out of the way, then the backrow that could stop the attacks.
                picks = monsters.Concat(backrow).Take(max).ToList();
                why = $"for game: our {ourAttack} attack against {oppLp} LP once their {(monsters.Count == 0 ? "backrow" : "monsters")} {(monsters.Count == 1 ? "is" : "are")} gone";
            }
            else
            {
                picks = monsters.OrderByDescending(x => BounceRemoves(x.Card)).ThenByDescending(x => TargetThreat(x.Card))
                    .Concat(backrow).Take(max).ToList();
                why = "their best cards";
            }
            if (picks.Count < min)
                return null;
            StapleNote(context, $"Mist Wurm returns {string.Join(", ", picks.Select(x => x.Card.ID > 0 ? CardNames.Get(x.Card.ID) : "a face-down card"))}: {why}");
            return picks.Select(x => (byte)x.Index).ToList();
        }
    }
}
