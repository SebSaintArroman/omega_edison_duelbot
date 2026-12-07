using BotTest.Game.AI.Search;
using DuelSim.Engine;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    internal static class DestructionTargets
    {
        // Also used for engines that report a plain TARGET hint for these effects.
        private static int MinimumTargets(int source, bool monsters) => source switch
        {
            DarkArmedDragon or RaigekiBreak or RykoLightswornHunter or RykoLightswornHunterPreErrata or
                GladiatorBeastGyzarus => 1,
            IcarusAttack => 2,
            GladiatorBeastMurmillo => monsters ? 1 : 0,
            MysticalSpaceTyphoon or DustTornado or GladiatorBeastBestiari => monsters ? 0 : 1,
            _ => 0
        };

        private static int Canonical(int source) => SearchHost.CanonicalId(source) is > 0 and var id ? id : source;

        internal static bool HasTargets(int source, int monsters, int spells)
        {
            source = Canonical(source);
            return source switch
            {
                GladiatorBeastMurmillo => monsters > 0,
                MysticalSpaceTyphoon or DustTornado or GladiatorBeastBestiari => spells > 0,
                _ => monsters + spells >= MinimumTargets(source, monsters: true)
            };
        }

        internal static bool IsKnownEffect(int source) =>
            MinimumTargets(Canonical(source), monsters: true) > 0 ||
            MinimumTargets(Canonical(source), monsters: false) > 0;

        internal static bool CanActivate(DuelHost host, int player, int source, bool futureFusion)
        {
            if (!IsKnownEffect(source))
                return true;
            var opposing = host.Summary(1 - player);
            return HasTargets(source, opposing.Monsters.Count, opposing.SpellCodes.Count) ||
                futureFusion && Canonical(source) == MysticalSpaceTyphoon && host.Phase == (int)DuelPhase.Draw &&
                host.Summary(player).SpellCodes.Any(s => s.FaceUp && Canonical(s.Code) == FutureFusion);
        }

        // Keep original prompt indices. If the engine requires an own target (e.g. a mandatory effect),
        // leave that prompt to the normal legal fallback instead of stranding the duel.
        internal static HashSet<int>? Allowed(DynamicCard[]? cards, int hint, int minimum, int source, bool futureFusion)
        {
            if (cards == null || cards.Length == 0 ||
                (hint != (int)DHint.DESTROY && (hint != (int)DHint.TARGET || !IsKnownEffect(source))))
                return null;
            bool mstException = futureFusion && Canonical(source) == MysticalSpaceTyphoon;
            var allowed = Enumerable.Range(0, cards.Length).Where(i =>
                cards[i].CurrentCoordinates.Controller != 0 ||
                mstException && cards[i].IsCode(FutureFusion) && (cards[i].Position & 0x5) != 0).ToHashSet();
            return allowed.Count >= Math.Max(minimum, 1) && allowed.Count < cards.Length ? allowed : null;
        }
    }
}
