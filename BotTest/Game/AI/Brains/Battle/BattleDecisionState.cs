using OmegaBotWrapper.Struct;

namespace BotTest.Game.AI.Brains;

internal sealed class BattleDecisionState
{
    // The battle command and any search refinement establish these for the following target prompt.
    internal DynamicCard DeclaredAttacker { get; set; }
    internal DynamicCard? PlannedDefender { get; set; }

    // Cleared when the brain observes a new turn.
    internal HashSet<(int Turn, int Zone, int Id)> BattledThisTurn { get; } = new();
}
