namespace BotTest.Game.AI.Brains
{
    /// <summary>Costs (and bonuses) the play search charges a line for what it does: one rule per file.</summary>
    internal static partial class LineRules
    {
        /// <summary>
        /// RULE line.their-tag-out
        /// A Gladiator Beast of theirs battled and lived to tag out: this cost each, on top of whatever the tag-in then does
        /// (the lines always tag out, MctsPolicy.OpponentTactic). User, 2026-12-11: "tag outs can do more than destroy bot
        /// cards... it's always going to be a good effect for me", so "a small tweakable penalty for even letting me do that".
        /// </summary>
        [Tunable("Cost (card units) for each Gladiator Beast of theirs that a line lets tag out.")]
        public static readonly Tuned<double> TheirTagOutCost = new(0.75);
    }
}
