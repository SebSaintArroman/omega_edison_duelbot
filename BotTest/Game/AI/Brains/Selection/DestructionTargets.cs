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

        /// <summary>
        /// A Gladiator Beast with a destroy effect (its effect 0) asked about its tag-out (effect 1) instead: nothing to
        /// destroy is no reason to turn that down (Bestiari kept refusing it; user, 2026-12-11).
        /// </summary>
        // The yes/no form of the question names no effect (description 0): the destroy effect is only ever asked right after
        // the card's own summon, so any other time it's the tag-out.
        private static bool IsTagOut(DuelHost host, int player, int source, int description) =>
            Canonical(source) is GladiatorBeastBestiari or GladiatorBeastMurmillo or GladiatorBeastGyzarus &&
            (description > 0 ? (description & 0xF) == 1 : !host.IsSummonWindow(player, source));

        /// <summary>
        /// The offered effect is a Gladiator Beast's tag-out: effect index 1 in the card's descriptions (Bestiari, Murmillo, Gyzarus: the
        /// destroy is index 0). It's a trigger at the end of our Battle Phase (the card battled): cost, return itself to the deck; then
        /// Special Summon another Gladiator Beast from the deck. It targets nothing of theirs, so their empty field is no reason to refuse it.
        /// A yes/no prompt that names no effect (description 0) is the tag-out too for Bestiari and Murmillo: their destroy is a mandatory
        /// trigger, which Omega never asks about. Gyzarus' destroy is optional, so its unnamed prompt can be either.
        /// </summary>
        internal static bool IsTagOutDescription(int source, int description, bool yesNo = false) =>
            Canonical(source) is GladiatorBeastBestiari or GladiatorBeastMurmillo or GladiatorBeastGyzarus &&
            (description > 0 ? (description & 0xF) == 1 : yesNo && Canonical(source) is GladiatorBeastBestiari or GladiatorBeastMurmillo);

        internal static bool CanActivate(DuelHost host, int player, int source, bool futureFusion, int description = 0)
        {
            if (!IsKnownEffect(source) || IsTagOut(host, player, source, description))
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
