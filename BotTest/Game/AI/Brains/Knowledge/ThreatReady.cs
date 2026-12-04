using BotTest.Game.AI.Search;
using DuelSim.Engine;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Whether a card of ours can come down (hand) or back (graveyard) next turn, for the next-turn threats (BoardEvaluator.NextTurnThreats;
    /// user, 2026-12-04). Machina Fortress: whole with Machina Force or Gearframe in hand or on the field, or 8 Levels of other monsters
    /// in hand to discard; partial otherwise. A Vayu in the graveyard: whole with a live pair, partial without. Other graveyard monsters
    /// that can bring themselves back: partial; the rest: none. Null: the generic hand rule (Levels and tributes).
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        private static readonly System.Text.RegularExpressions.Regex RevivesItself = new(
            @"special summon this card from (your|the) (hand or )?(GY|Graveyard)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        internal static double? ThreatReady(int code, CardPlace place, SideSummary ours)
        {
            double partial = BoardEvaluator.PartialThreatCredit;
            if (SearchHost.Is(code, MachinaFortress))
            {
                bool Have(int id) => ours.HandCodes.Any(c => SearchHost.Is(c, id)) || ours.Monsters.Any(m => m.FaceUp && SearchHost.Is(m.Code, id));
                int discardLevels = ours.HandCodes.Where(c => !SearchHost.Is(c, MachinaFortress) || place == CardPlace.Grave)
                    .Select(c => SearchHost.Cards.Get(c)).Where(c => c != null && (c.Type & 0x1) != 0).Sum(c => c!.Level);
                return Have(MachinaForce) || Have(MachinaGearframe) || discardLevels >= 8 ? 1 : partial;
            }
            if (place != CardPlace.Grave)
                return null;
            if (SearchHost.Is(code, BlackwingVayuTheEmblemOfHonor))
                return CountVayuPairs(ours, null) > 0 ? 1 : partial;
            return SearchHost.Cards.Get(code) is { } card && (card.Type & 0x1) != 0 && RevivesItself.IsMatch(card.Text ?? "") ? partial : 0;
        }
    }
}
