namespace BotTest.Game.AI.Brains
{
    /// <summary>Costs (and bonuses) the play search charges a line for what it does: one rule per file.</summary>
    internal static partial class LineRules
    {
        /// <summary> RULE line.bestiari-bottomlessed Our Gladiator Beast Bestiari banished by their Bottomless Trap Hole in the line
        /// (Gyzarus material gone): this cost. Lines meet Bottomless as often as the read of their set cards says, so its chance
        /// is weighed in like everything else; no tag-in is ranked or held for it.
        /// </summary>
        [Tunable("A line where our Gladiator Beast Bestiari got banished by their Bottomless Trap Hole pays this (Gyzarus material gone). User, 2026-12-04: \"it should just pay the cost for lines where it summoned bestiari and then bestiari got bottomlessed ... reduce it to 2cu\".")]
        public static readonly Tuned<double> BestiariBottomlessedCost = new(2);
    }
}
