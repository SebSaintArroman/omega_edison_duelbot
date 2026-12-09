namespace BotTest.Game.AI.Brains
{
    /// <summary>Costs (and bonuses) the play search charges a line for what it does: one rule per file.</summary>
    internal static partial class LineRules
    {
        /// <summary> RULE line.empty-battle A line that enters the Battle Phase and makes no attack: this cost.
        /// </summary>
        /// <summary>A line that enters the Battle Phase and makes no attack.</summary>
        [Tunable("A line that enters the Battle Phase and makes no attack: this small cost (card units).")]
        public static readonly Tuned<double> EmptyBattleCost = new(4); // user, 2026-12-09: Hero Frog entered pointless Battle Phases at the old 2 (comments 49, 53, 54); was 2; user, 2026-11-18: "make that bigger"; 2026-11-17: "it should outweigh the doing stuff in mp2 bonuses"
    }
}
