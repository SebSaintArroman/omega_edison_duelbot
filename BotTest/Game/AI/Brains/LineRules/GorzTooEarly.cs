namespace BotTest.Game.AI.Brains
{
    /// <summary>Costs (and bonuses) the play search charges a line for what it does: one rule per file.</summary>
    internal static partial class LineRules
    {
        /// <summary> RULE line.gorz-too-early Gorz summoned on an attack while a bigger attacker of theirs is still to
        /// come and taking every remaining attack doesn't lose (its token copies the damage): this cost.
        /// </summary>
        [Tunable("Gorz used while a bigger attacker of theirs is still to come and taking all the remaining attacks doesn't lose (its token copies the damage). Was a ban; user, 2026-12-02: a heavy cost instead.")]
        public static readonly Tuned<double> GorzTooEarlyCost = new(3);
    }
}
