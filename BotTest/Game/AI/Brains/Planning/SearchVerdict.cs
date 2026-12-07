using BotTest.Game.AI.Search;
using OmegaBotWrapper;

namespace BotTest.Game.AI.Brains
{
    public abstract partial class DeckBotBrain
    {
        private RootStat? BestByScore(SearchOutcome outcome, string brainKey, IReadOnlySet<string> legal) =>
            outcome.Root.Where(s => legal.Contains(s.Key) && HasItsLines(s))
                .OrderByDescending(s => s.Mean).FirstOrDefault();

        private RootStat? SearchVerdictCandidate(SearchOutcome outcome, string brainKey, IReadOnlySet<string> legal) =>
            BestByScore(outcome, brainKey, legal) ?? outcome.Root.FirstOrDefault(s => legal.Contains(s.Key));

        // The brain's move is a move like any other (user, 2026-12-04): without its lines it doesn't stand against a move that has them.
        private bool SearchOverrides(RootStat best, RootStat mine, string brainKey, bool protectedChoice) =>
            best.Key != brainKey && !protectedChoice && (best.Mean > mine.Mean || HasItsLines(best) && !HasItsLines(mine));

        /// <summary>
        /// Chooses and reports the search override after the thinking budget and confidence checks have run.
        /// Only answers the real prompt offers count.
        /// </summary>
        private RootStat? Better(DuelBotWrapper bot, SearchOutcome outcome, string brainKey, IReadOnlySet<string> legal,
            string phase, int turn, string? firstDefensiveSet = null)
        {
            var mine = outcome.Stat(brainKey);
            var best = SearchVerdictCandidate(outcome, brainKey, legal);
            var holds = HoldsFor(legal);
            // What a move's lines ended in this search.
            string Detail(RootStat s) => outcome.Details?.TryGetValue(s.Key, out var d) == true ? d.Describe() : "no lines this search";
            string summary = $"{outcome.Iterations} lines in {outcome.Elapsed.TotalMilliseconds:0} ms, {outcome.TreeVisits} in the tree" +
                             (outcome.Failures > 0 ? $", {outcome.Failures} failed ({outcome.FirstFailure})" : "");
            if (outcome.PositionMismatch is string mismatch)
                bot.LogNote($"search WARNING: the rebuilt position differs from the real one ({mismatch})");
            // The brain's move has no node though the tree had its fair look: the rules (DoNotActivate, a card
            // rule, MST's own-card ban) never let the lines make it. A move the rules forbid is never played on the
            // brain's say-so: the search's best is.
            if (mine == null && best != null && legal.Contains(brainKey) && outcome.TreeVisits >= ScreenLines && !SearchMustKeep(_decisionRules))
            {
                bot.LogNote($"search: RULES: the brain's move ({brainKey}) is one the rules never let the lines make ({outcome.TreeVisits} lines in the tree, " +
                            $"none through it): playing the search's {best.Label} (score {BoardEvaluator.RawScoreWithError(best.Mean, best.StdErr)} over {best.Visits} lines)");
                LogBreakdowns(bot, outcome, best.Key, legal);
                return best;
            }
            if (best == null || mine == null)
            {
                string reason = mine == null
                    ? "the search has no score for the brain's move"
                    : "there were no eligible scored alternatives";
                bot.LogNote($"search: kept the brain's move because {reason} ({summary})");
                LogBreakdowns(bot, outcome, mine?.Key ?? brainKey, legal);
                return null;
            }
            foreach (var (a, b) in outcome.Transposed ?? Array.Empty<(string, string)>())
                if (legal.Contains(a) && legal.Contains(b))
                    bot.LogNote($"search: {outcome.Stat(a)?.Label ?? a} and {outcome.Stat(b)?.Label ?? b} reach the same position (another order of the same play)");
            bool protectedChoice = SearchMustKeep(_decisionRules);
            bool defensiveSetTie = KeepFirstDefensiveSetInTie(outcome, best, mine, firstDefensiveSet);
            // Any better score wins (no bar): the extra thinking above already ran until one side was significantly ahead or time ran out.
            bool overrides = SearchOverrides(best, mine, brainKey, protectedChoice || defensiveSetTie);
            var rules = _decisionRules.Distinct().ToList();

            // What the user reads: the verdict, the best move the brain didn't play with its line, and why it
            // wasn't played. Scores use the same raw scale as the search verdict.
            // The score is the move's line value (its best well-explored
            // follow-ups); the plain average of its lines is shown when it differs.
            string Score(RootStat s) => BoardEvaluator.RawScoreWithError(s.Mean, s.StdErr);
            string Avg(RootStat s) => !double.IsNaN(s.Average) && Math.Abs(s.Average - s.Mean) >= 0.005 ? $", lines average {BoardEvaluator.RawScoreWithError(s.Average, s.StdErr)}" : "";
            string Line(RootStat s) => outcome.RootLines?.TryGetValue(s.Key, out var steps) == true && steps.Count > 1
                ? string.Join(" -> ", steps.Select(step => step.Label))
                : s.Label;
            string Held(RootStat s) => holds.TryGetValue(s.Key, out var h) ? $", against the brain's rule {h.Rule}, which cost it {h.Cost:0.#} card(s) in the scoring" : "";
            string effort = $"{outcome.Elapsed.TotalSeconds:0.0} s, {outcome.Iterations} lines played out";
            if (overrides)
            {
                bot.LogNote($"search: REPLACED the brain's {mine.Label} (score {Score(mine)} over {mine.Visits} lines{Avg(mine)}) with {best.Label} (score {Score(best)} over {best.Visits} lines{Avg(best)}, " +
                            $"{BoardEvaluator.ScoreGap(best.Mean, mine.Mean)} better{Held(best)}); {effort}");
                bot.LogNote($"search: its line: {Line(best)}");
                bot.LogNote($"search: its lines: {Detail(best)}");
                bot.LogNote($"search: the brain's {mine.Label}: {Detail(mine)}; its line: {Line(mine)}");
                // Within the scores' uncertainty (two standard errors of the difference): played anyway, and
                // flagged for the user's review.
                double margin = 2 * Math.Sqrt(best.StdErr * best.StdErr + mine.StdErr * mine.StdErr);
                if (best.Mean - mine.Mean <= margin)
                    FlagForReview(bot, "close-calls.jsonl",
                        $"search: CLOSE CALL: {best.Label} ({Score(best)} over {best.Visits} lines) replaced the brain's {mine.Label} ({Score(mine)} over {mine.Visits} lines): " +
                        $"gap {BoardEvaluator.ScoreGap(best.Mean, mine.Mean, margin)}, inside the uncertainty. Its lines: {Detail(best)} | the brain's: {Detail(mine)}; " +
                        $"its line: {Line(best)} | the brain's: {Line(mine)}");
                if (rules.Count > 0)
                    bot.LogNote($"search: the brain's rules it went past: {string.Join(", ", rules)}");
            }
            else
            {
                // The best move other than the brain's: the search's own favourite, or (when that is the brain's) the runner-up.
                var other = best.Key != brainKey ? best
                    : outcome.Root.Where(s => s.Key != brainKey && legal.Contains(s.Key)).OrderByDescending(s => s.Mean).FirstOrDefault();
                bot.LogNote($"search: kept the brain's {mine.Label} (score {Score(mine)} over {mine.Visits} lines{Avg(mine)}); {effort}");
                if (other != null)
                {
                    string why = defensiveSetTie ? "the score difference is within the uncertainty, so the first defensive trap is set"
                        : other.Mean <= mine.Mean ? $"it scored {BoardEvaluator.ScoreGap(mine.Mean, other.Mean)} lower"
                        : protectedChoice ? $"it scored {BoardEvaluator.ScoreGap(other.Mean, mine.Mean)} higher, but the brain's move is a protected engine play ({string.Join(", ", rules)})"
                        : $"it scored {BoardEvaluator.ScoreGap(other.Mean, mine.Mean)} higher, but on too few lines to count ({other.Visits}; {MinPlayLines} needed)";
                    bot.LogNote($"search: best move not played: {other.Label} (score {Score(other)} over {other.Visits} lines{Avg(other)}{Held(other)}): {why}");
                    bot.LogNote($"search: its line would have been: {Line(other)}");
                    bot.LogNote($"search: its lines: {Detail(other)}");
                    bot.LogNote($"search: the brain's {mine.Label}: {Detail(mine)}; its line: {Line(mine)}");
                }
            }
            LogBreakdowns(bot, outcome, (overrides ? best : mine).Key, legal, brainKey);
            // kind|turn|phase|rules (comma-separated, the last usually decided)|brain label|brain mean|brain lines|
            // search label|search mean|search lines|total lines
            static string Clean(string s) => s.Replace('|', '/').Replace('\t', ' ');
            var alternative = best.Key == brainKey ? outcome.Root.FirstOrDefault(s => s.Key != brainKey && legal.Contains(s.Key)) ?? best : best;
            string evt = string.Join('|', overrides ? "override" : "keep", turn, phase,
                rules.Count == 0 ? "(none)" : string.Join(',', rules),
                Clean(mine.Label), BoardEvaluator.RawScore(mine.Mean), mine.Visits,
                Clean(alternative.Label), BoardEvaluator.RawScore(alternative.Mean), alternative.Visits,
                outcome.Iterations);
            SearchEventSink.Report(bot, evt);
            return overrides ? best : null;
        }

        internal static bool KeepFirstDefensiveSetInTie(SearchOutcome outcome, RootStat best, RootStat mine, string? firstDefensiveSet)
        {
            if (firstDefensiveSet == null || best.Key != "end" || mine.Key != SearchActions.SetWindowKey ||
                best.Mean - mine.Mean > 2 * Math.Sqrt(best.StdErr * best.StdErr + mine.StdErr * mine.StdErr))
                return false;
            var plan = outcome.Plans?.GetValueOrDefault(SearchActions.SetWindowKey)?.FirstOrDefault();
            return plan == null || SearchActions.MatchKey(firstDefensiveSet, SearchActions.SetPlanCards(plan.Key)) != null;
        }
    }
}
