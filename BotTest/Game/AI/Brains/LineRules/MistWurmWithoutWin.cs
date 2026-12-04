namespace BotTest.Game.AI.Brains
{
    /// <summary>Costs (and bonuses) the play search charges a line for what it does: one rule per file.</summary>
    internal static partial class LineRules
    {
        /// <summary> RULE line.mist-wurm-without-win A line that Synchro Summons Mist Wurm (it leaves our Extra Deck) and doesn't win
        /// pays this: Mist Wurm is for going for game (Staples/MistWurm.cs).
        /// </summary>
        [Tunable("A line that Synchro Summons Mist Wurm and doesn't win pays this. User, 2026-12-04: \"it's not a card that should get used often unless using it while going for game\".")]
        public static readonly Tuned<double> MistWurmWithoutWinCost = new(HoldCosts.Standard);
    }
}
