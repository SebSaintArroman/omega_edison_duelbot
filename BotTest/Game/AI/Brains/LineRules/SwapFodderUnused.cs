namespace BotTest.Game.AI.Brains
{
    internal static partial class LineRules
    {
        /// <summary> RULE line.swap-fodder-unused Swap Frog special summoned from the hand with its own effect (discarding a WATER) is only worth it
        /// as tribute for a Monarch or for Substitoad's effect (the Dupe lock). A line that summons it that way and uses it for neither: this cost each.
        /// </summary>
        [Tunable("Swap Frog special summoned from the hand and tributed for neither a Monarch nor Substitoad: this cost each (card units). User, 2026-12-09 (comment 51: heavily).")]
        public static readonly Tuned<double> SwapFodderUnusedCost = new(3);
    }
}
