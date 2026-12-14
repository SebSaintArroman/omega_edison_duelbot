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
    /// A Vayu and a compatible non-Tuner Blackwing in the graveyard count as one live summon for search.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        internal Func<DuelSim.Engine.SideSummary, int>? SearchGraveSetup =>
            VayuPartnerIds.Length > 0 ? CountVayuPairs : null;

        /// <summary>Count live pairs with a compatible Synchro still in the Extra Deck.</summary>
        // Run for each graveyard Vayu at every line's scoring: no lists or sorting (they were 2% of a Vayu line).
        private static int CountVayuPairs(DuelSim.Engine.SideSummary own)
        {
            if (!Search.SearchHost.Available)
                return default;
            var grave = own.GraveCodes;
            var extra = own.ExtraCodes;
            int vayus = 0;
            foreach (int code in grave)
                if (Search.SearchHost.Is(code, BlackwingVayuTheEmblemOfHonor))
                    vayus++;
            if (vayus == 0)
                return default;
            Span<int> partnerLevels = stackalloc int[64];
            int partners = 0;
            foreach (int code in grave)
                if (partners < partnerLevels.Length && !Search.SearchHost.Is(code, BlackwingVayuTheEmblemOfHonor) &&
                    Search.SearchHost.Cards.Get(code) is { } p && p.Name?.StartsWith("Blackwing ", StringComparison.Ordinal) == true &&
                    (p.Type & 0x1) != 0 && (p.Type & 0x1000) == 0)
                    partnerLevels[partners++] = p.Level;
            Span<(int Level, int Attack)> synchros = stackalloc (int, int)[32];
            int count = 0;
            foreach (int code in extra)
                if (count < synchros.Length && Search.SearchHost.Cards.Get(code) is { } s &&
                    s.Name?.StartsWith("Blackwing ", StringComparison.Ordinal) == true && (s.Type & 0x2000) != 0)
                    synchros[count++] = (s.Level, s.Attack);
            int pairs = 0;
            while (pairs < vayus)
            {
                // The best synchro any remaining partner makes with this Vayu (Level 1 + the partner's Level). A used one is level -1.
                int partner = -1, synchro = -1;
                for (int i = 0; i < partners; i++)
                    for (int j = 0; j < count; j++)
                        if (partnerLevels[i] >= 0 && synchros[j].Level == 1 + partnerLevels[i] &&
                            (synchro < 0 || synchros[j].Attack > synchros[synchro].Attack))
                            (partner, synchro) = (i, j);
                if (synchro < 0)
                    break;
                partnerLevels[partner] = -1;
                synchros[synchro].Level = -1;
                pairs++;
            }
            return pairs;
        }

        /// <summary>The non-Tuners a Vayu in our graveyard pairs with for its synchro (the deck's Blackwings). Default: none.</summary>
        protected virtual int[] VayuPartnerIds => Array.Empty<int>();
    }
}
