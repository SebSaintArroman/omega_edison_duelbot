using OmegaBotWrapper;
using OmegaBotWrapper.Struct;

namespace BotTest.Game.AI.Brains;

internal enum AttackTargetMatch { CardAndZone, FaceDownZone, Fallback }

internal static class AttackTargetPolicy
{
    internal static (int Index, AttackTargetMatch Match)? Choose(
        DynamicCard[] offered, DynamicCard? planned, int attack,
        Func<DynamicCard, int> power, Func<DynamicCard, int> threat)
    {
        if (planned is DynamicCard defender)
        {
            int zone = defender.CurrentCoordinates.Sequence;
            if (offered.TryGetByIDWithZone(defender.ID, zone, out _, out int index))
                return (index, AttackTargetMatch.CardAndZone);

            int faceDown = Array.FindIndex(offered, card =>
                card.CurrentCoordinates.Controller != 0 && card.CurrentCoordinates.Sequence == zone &&
                (card.ID <= 0 || !card.IsFaceup()));
            if (faceDown >= 0)
                return (faceDown, AttackTargetMatch.FaceDownZone);
        }

        if (offered.Length == 0)
            return null;

        var indexed = offered.Select((card, index) => (Card: card, Index: index));
        int? defeated = indexed.Where(candidate => attack > power(candidate.Card))
            .OrderByDescending(candidate => threat(candidate.Card))
            .Select(candidate => (int?)candidate.Index).FirstOrDefault();
        int pick = defeated ?? indexed
            .OrderBy(candidate => Math.Max(0, power(candidate.Card) - attack) *
                (candidate.Card.IsFaceup() && candidate.Card.IsAttack() ? 1 : 0))
            .ThenBy(candidate => power(candidate.Card)).First().Index;
        return (pick, AttackTargetMatch.Fallback);
    }
}
