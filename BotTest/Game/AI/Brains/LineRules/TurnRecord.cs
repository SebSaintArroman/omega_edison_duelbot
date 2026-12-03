using DuelSim.Engine;
using BotTest.Game.AI.Search;
namespace BotTest.Game.AI.Brains
{
    /// <summary> What our real turn has done so far that the search's line penalties depend on. Every line starts
    /// its tally from here. Wiped, together with the reused tree, when the opponent activates a card or effect, we
    /// draw mid-turn, or we chain something outside the plan ("memory wipe conditions": the bot commits while it
    /// acts uninterrupted, and re-plans from scratch when something new happens).
    /// </summary>
    internal sealed record TurnRecord
    {
        public static readonly TurnRecord Empty = new();

        /// <summary>Cards we set in Main Phase 1 before entering the Battle Phase.</summary>
        public int SetsBeforeBattle { get; init; }

        /// <summary>We entered the Battle Phase this turn.</summary>
        public bool BattleEntered { get; init; }

        /// <summary>Monsters we summoned face-up this turn that are still on the field and haven't attacked or used an effect
        /// (card codes).</summary>
        public IReadOnlyList<int> IdleSummons { get; init; } = Array.Empty<int>();

        /// <summary>Lyla's effect used in Main Phase 1, before the Battle Phase.</summary>
        public bool LylaBeforeBattle { get; init; }

        /// <summary>Union equips (Machina Gearframe / Peacekeeper) made in Main Phase 1, before the Battle Phase.</summary>
        public int EquipsBeforeBattle { get; init; }

        /// <summary>Miracle Fusion activated this turn with no Battle Phase entered after it yet.</summary>
        public bool FusionWithoutBattle { get; init; }

        /// <summary>Our effect cleared a spell/trap of theirs before any summon of ours but that effect's monster (LineRules.RemovalBeforeBigPlayBonus).</summary>
        public bool RemovalFirst { get; init; }

        /// <summary>Our summons this turn whose effect didn't clear a spell/trap of theirs (card codes).</summary>
        public IReadOnlyList<int> SummonsBefore { get; init; } = Array.Empty<int>();

        /// <summary>Our cards whose effect cleared a spell/trap of theirs this turn.</summary>
        public IReadOnlyList<int> ClearedBy { get; init; } = Array.Empty<int>();

        /// <summary>A big play was made this turn after that removal: the bonus is earned.</summary>
        public bool BigPlayAfterRemoval { get; init; }

        /// <summary>What the brain's holds charged for moves we really made this turn against them (card units).</summary>
        public double HoldCosts { get; init; }
    }
}
