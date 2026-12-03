namespace BotTest.Game.AI.Brains
{
    /// <summary>Costs (and bonuses) the play search charges a line for what it does: one rule per file.</summary>
    internal static partial class LineRules
    {
        /// <summary>
        /// RULE line.removal-before-big-play
        /// An effect of ours that clears a spell/trap of theirs (MST, Heavy Storm, Raigeki Break, Lyla, Breaker, Ryko's flip...) before
        /// our first summon of the turn, and a big play made after it: this bonus, once a turn. The only summon allowed before it is
        /// the one whose effect it is (Lyla, Breaker, Ryko). A big play is a synchro or any other threat of ours arriving face-up
        /// (LineTally.IsBigPlay). User, 2026-12-03: "the only summon that should be allowed is a summon that leads to the effect".
        /// </summary>
        [Tunable("Bonus (card units, once a turn) for an effect of ours clearing a spell/trap of theirs before our first summon of the turn (that effect's own monster aside) when a synchro or other threat of ours is summoned after it.")]
        public static readonly Tuned<double> RemovalBeforeBigPlayBonus = new(0.6);
    }
}
