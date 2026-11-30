using OmegaBotWrapper.Heuristics;

namespace BotTest.Game.AI.Brains;

internal static class DefaultActionWeights
{
    private static readonly Tuned<double>[] Weights = Enum.GetValues<DefaultActionScorer.Weight>()
        .Select(weight => Tuning.RegisterNumber($"DefaultActionScorer.{weight}", DefaultActionScorer.DefaultWeight(weight)))
        .ToArray();
    private static readonly Tuned<double>[] BoardWeights = Enum.GetValues<DefaultBoardEvaluator.Weight>()
        .Select(weight => Tuning.RegisterNumber($"DefaultBoardEvaluator.{weight}", DefaultBoardEvaluator.DefaultWeight(weight)))
        .ToArray();

    static DefaultActionWeights() { }

    internal static void Initialize() => _ = Weights.Length;

    internal static int Get(DefaultActionScorer.Weight weight) => (int)Math.Round(Weights[(int)weight].Value);
    internal static int GetBoardWeight(DefaultBoardEvaluator.Weight weight) => (int)Math.Round(BoardWeights[(int)weight].Value);
}
