using BotTest.Game.AI.Brains;
using BotTest.Game.AI.Search;
using DuelSim.Engine;

namespace DuelSim.Match;

/// <summary>
/// DuelSim replay-check FILE|DIR [--lines N] [--ms MS] [--seed N]: re-runs a live turn's replay saved by
/// the bot when its lines missed (BotTest/duel-logs/replays/*.json, ReplayDump). A searched decision runs the same
/// search as live (from the turn's start to that decision, with the deck's brain) and reports how many lines
/// reached it and every reason the others didn't; an end-of-turn audit replays the turn N times. A directory checks
/// every dump in it, one line each.
/// </summary>
internal static class ReplayCheck
{
    private static bool s_trace;
    private static bool s_linesGiven;
    private static MctsTree? s_turnTree; // --with-turn: one tree through the turn's saved decisions, as live
    private static bool s_behind;
    private static int s_traceCount = 3;
    private static string? s_traceRoot; // --trace-root KEY: the play-by-play of lines whose first choice is this root key
    // Built at the decision (the modified engine; --turn-start: the old replay from the turn's start), how many starts to try, and the
    // lines each start is probed with.
    private static bool s_midTurn;
    private static bool s_fullProbe;
    private static int s_focus; // --focus N: every root answer gets N lines before the search shares out the rest
    private static bool s_timings; // --timings: where a line's time goes
    private static int s_verify; // --verify N: lines on fresh deals per root answer
    private static int s_maxBack = 8, s_probeLines = 8;

    public static int Run(string[] args, Action<string> write)
    {
        if (args.Length < 2)
        {
            write("Usage: DuelSim replay-check FILE.json|DIR [--lines N] [--ms MS] [--seed N] [--verbose] [--stale-every N] [--turn-start] [--max-back N] [--probe N] [--full-probe]");
            return 1;
        }
        if (!SearchHost.Available)
        {
            write($"search unavailable: {SearchHost.Problem}");
            return 1;
        }
        string target = args[1];
        s_trace = args.Contains("--trace");
        s_behind = args.Contains("--lines-behind");
        s_traceCount = int.Parse(Option(args, "--trace-count", "3"));
        s_traceRoot = Option(args, "--trace-root", "") is { Length: > 0 } rootArg ? rootArg : null;
        s_midTurn = !args.Contains("--turn-start") && OcgDuel.SupportsMidTurn;
        s_fullProbe = args.Contains("--full-probe");
        s_maxBack = int.Parse(Option(args, "--max-back", "8"));
        s_focus = int.Parse(Option(args, "--focus", "0"));
        if (args.Contains("--no-saved"))
            Mcts.SavedBoards = false; // every line makes its cards again (with DUELSIM_RESEED=1: compare the message hash)
        s_timings = args.Contains("--timings");
        SearchTimings.MeasurePuzzleParse = args.Contains("--profile-puzzle-parse");
        s_verify = int.Parse(Option(args, "--verify", "0"));
        s_probeLines = int.Parse(Option(args, "--probe", "8"));
        write(s_midTurn ? "boards built at the decision (modified engine)" : "boards built at the turn's start" +
              (OcgDuel.SupportsMidTurn ? " (--turn-start)" : " (the loaded ocgcore.dll has no mid-turn start)"));
        int lines = int.Parse(Option(args, "--lines", "200"));
        s_linesGiven = args.Contains("--lines"); // else a saved decision gets the lines it got live
        bool withTurn = args.Contains("--with-turn");
        int ms = int.Parse(Option(args, "--ms", "0"));
        int seed = int.Parse(Option(args, "--seed", "1"));
        bool verbose = args.Contains("--verbose") || !Directory.Exists(target);
        // How often the search's board reads are checked against the engine (1: every board version; the search samples 1 in 32).
        DuelHost.StaleCheckEvery = Math.Max(1, int.Parse(Option(args, "--stale-every", "32")));
        var files = Directory.Exists(target)
            ? Directory.GetFiles(target, "*.json").OrderBy(f => f, StringComparer.Ordinal).ToList()
            : new List<string> { target };
        if (withTurn && !Directory.Exists(target))
        {
            var last = ReplayDump.Load(target);
            s_turnTree = new MctsTree { Label = "replay-check" };
            foreach (var (file, earlier) in Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(target))!, "*.json")
                         .Select(f => (f, ReplayDump.Load(f)))
                         .Where(e => e.Item2.Log == last.Log && e.Item2.Turn == last.Turn && e.Item2.Decision < last.Decision && e.Item2.Capture != null)
                         .OrderBy(e => e.Item2.Decision))
                CheckOne(file, lines, ms, seed, false, _ => { });
        }
        int clean = 0;
        foreach (string file in files)
        {
            try
            {
                bool ok = CheckOne(file, lines, ms, seed, verbose, write);
                if (ok)
                    clean++;
            }
            catch (Exception ex)
            {
                write($"{Path.GetFileName(file)}: FAILED to check ({ex.Message})");
            }
        }
        if (files.Count > 1)
            write($"{clean}/{files.Count} dump(s) replay with no miss");
        return clean == files.Count ? 0 : 2;
    }

    private static bool CheckOne(string file, int lines, int ms, int seed, bool verbose, Action<string> write)
    {
        var dump = ReplayDump.Load(file);
        // A mid-chain replan: the anchor decision's board, our answers since and their reveals, to the chain window.
        // (A mid-chain replan dump with the turn's checkpoints, built at the decision like any other: its own replay is the old anchor one.)
        bool midChainAtDecision = dump.MidChain != null && dump.RootState != null && dump.Checkpoints.Count > 0 && dump.Checkpoints[^1].AnswerKey == null &&
                                  s_midTurn;
        var midChain = dump.MidChain is { } m && !midChainAtDecision ? ReplayDump.MidChainReplay(m) : ((SearchView View, ReplayScript Script)?)null;
        var replay = midChain == null ? ReplayDump.Replay(dump) : null;
        if (replay != null)
            SearchHost.Register(replay.Start.AllKnownIds().Concat(replay.Checkpoints.SelectMany(c => c.View.AllKnownIds())));
        else
            SearchHost.Register(midChain!.Value.View.AllKnownIds());
        string head = $"{Path.GetFileName(file)}: {dump.Deck}, turn {dump.Turn} ({(dump.Ours ? "ours" : "theirs")}), " +
                      (replay != null ? $"{replay.Checkpoints.Count} checkpoint(s)" : $"mid-chain, {dump.MidChain!.Ours.Count} answer(s) since the anchor");
        if (verbose)
        {
            write(head);
            write($"  live: {dump.Note}");
            if (replay != null)
                write($"  {replay.DescribeStart()}");
        }

        // An end-of-turn audit: the turn replayed whole, as the bot's audit does.
        if (dump.RootState is not { } rootState)
        {
            if (replay == null)
                throw new InvalidDataException("a mid-chain dump without its decision");
            var runs = new List<ReplayRun>();
            using (var engine = new PuzzleEngine(SearchHost.Cards, SearchHost.Scripts, seed * 7919))
            {
                var rng = new Random(seed);
                for (int i = 0; i < lines; i++)
                    runs.Add(replay.Play(engine, rng));
            }
            int all = runs.Count(r => r.Miss == null);
            if (s_trace && all < runs.Count)
            {
                var events = new List<string>();
                replay.Trace = events.Add;
                using var traced = new PuzzleEngine(SearchHost.Cards, SearchHost.Scripts, seed * 7919);
                var again = new Random(seed);
                for (int i = 0; i < lines; i++)
                {
                    events.Clear();
                    if (replay.Play(traced, again).Miss != null)
                        break;
                }
                replay.Trace = null;
                write("    trace of a missed line:" + Environment.NewLine + string.Join(Environment.NewLine, events));
            }
            write($"{(verbose ? "  " : head + ": ")}audit: {all}/{runs.Count} line(s) reached all {replay.Checkpoints.Count} checkpoints");
            foreach (var g in runs.Where(r => r.Miss != null).GroupBy(r => (r.MissAt, r.Miss)).OrderByDescending(g => g.Count()))
                write($"    {g.Count()}x at checkpoint {g.Key.MissAt + 1}: {g.Key.Miss}");
            return all == runs.Count;
        }

        // A searched decision: the live search from the turn's start, with the deck's brain in the lines.
        // A DuelSim bot's deck name is "BOTvBOT_<deck>-P<seat>_vs_<opponent>": the deck is the part before "-P".
        var deckName = System.Text.RegularExpressions.Regex.Match(dump.Deck, @"^BOTvBOT_(.+?)-P\d_vs_") is { Success: true } sim ? sim.Groups[1].Value : dump.Deck;
        var deckDef = MatchRunner.FindDeck("MasterDuel", deckName);
        var deckBrain = Tuning.BrainParams.FindBrain(deckDef.Factory()) as DeckBotBrain;
        using var scoring = ScoringTable.Use(deckDef.DeckId);
        if (deckBrain != null)
            deckBrain.LockHosts = dump.Checkpoints.SelectMany(c => c.View.History).Where(h => h is { Material: true, Player: 1 }).Select(h => h.HostCode).ToHashSet();
        Func<SearchBrain>? brains = deckBrain == null ? null
            : () => new SearchBrain(deckBrain, deckDef.DeckName, deckDef.Factory().DeckHash, true);
        // Built at the decision (the modified engine): the latest checkpoint whose board reaches the root, probed with a few lines each
        // (TurnReplay.StartCandidates: the root itself first, then back past the event or chain that opened its window).
        string build = replay?.DescribeStart() ?? "mid-chain replan";
        if (replay != null && s_midTurn)
        {
            long probeStart = System.Diagnostics.Stopwatch.GetTimestamp();
            int ProbeArrivals(Mcts probe, SearchOutcome outcome) => s_fullProbe
                ? Math.Max(0, outcome.Iterations - probe.ReplayMisses) : probe.ProbeArrivals;
            var turn = ReplayDump.Checkpoints(dump);
            var (chosen, tried, candidateCount) = TurnReplay.FindStart(turn, dump.Start.ToView(), dump.Ours, dump.Turn, dump.Options, dump.BlankNextDraw, s_maxBack, atDecision =>
            {
                var (probe, probeOutcome) = Search(atDecision, null, s_probeLines, probing: true);
                string why = probe.AllReplayMisses.GroupBy(m => m).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault()
                             ?? probeOutcome.FirstFailure ?? "no line";
                int arrivals = ProbeArrivals(probe, probeOutcome);
                return new TurnReplay.ProbeResult(arrivals, $"{arrivals}/{probeOutcome.Iterations}: {why}",
                    probe.RootExtras.Keys.ToList(), probe.RootLacks.Keys.ToList());
            });
            bool fellBack = false;
            if (chosen == null)
            {
                // The last resort: the old replay from the turn's start (the event or chain that opened the root's window came before
                // any checkpoint of ours this turn).
                var (old, oldOutcome) = Search(replay, null, s_probeLines, probing: true);
                if (s_trace && ProbeArrivals(old, oldOutcome) == 0)
                    write($"  from the turn's start: {oldOutcome.FirstFailure ?? "no line"}");
                if (ProbeArrivals(old, oldOutcome) > 0)
                {
                    chosen = replay;
                    fellBack = true;
                }
            }
            if (s_timings)
                write($"  start probes: {System.Diagnostics.Stopwatch.GetElapsedTime(probeStart).TotalMilliseconds:0.0} ms");
            if (chosen == null)
            {
                write($"{(verbose ? "  " : head + ": ")}search at {rootState}: NO START reached the decision ({candidateCount} start(s) tried" +
                      $"{(candidateCount < turn.Count ? $"; {turn.Count - candidateCount} checkpoint(s) not tried or not a start (chain open / no engine phase)" : "")})");
                foreach (var t in tried.Take(verbose ? 8 : 3))
                    write($"    {t}");
                return false;
            }
            replay = chosen;
            build = fellBack ? $"FELL BACK to the turn's start (no checkpoint start reached the decision: {string.Join(" | ", tried.Take(2))})"
                : chosen.DescribeBuild();
        }
        if (verbose || s_midTurn)
            write($"{(verbose ? "  " : head + ": ")}{build}");
        var (search, outcome) = Search(replay, midChain, dump.Capture is { } sized && !s_linesGiven ? Math.Max(sized.Lines, sized.Live.Sum(a => a.Lines)) : lines);
        if (dump.Capture is { } live && verbose)
        {
            write($"    live ({live.Origin}, {live.Lines} lines in its last run):");
            foreach (var answer in live.Live.OrderByDescending(a => a.Score))
                write($"      {answer.Label,-50} {answer.Score:0.00} +/-{answer.StdErr:0.00} ({answer.Lines} lines)");
            write("    searched again:");
        }
        if (s_timings)
            write(SearchTimings.Report());
        long stale = SearchTimings.StaleBoards;
        int reached = Math.Max(0, outcome.Iterations - search.ReplayMisses);
        write($"{(verbose ? "  " : head + ": ")}search at {rootState}: {reached}/{outcome.Iterations} line(s) reached the decision, {search.ReplayMisses} missed" +
              $"{(outcome.Failures > 0 ? $", {outcome.Failures} failed ({outcome.FirstFailure})" : "")}");
        foreach (var g in search.AllReplayMisses.GroupBy(m => m).OrderByDescending(g => g.Count()).Take(verbose ? 12 : 3))
            write($"    {g.Count()}x {g.Key}");
        foreach (var missTrace in search.MissTraces.Take(1))
            write("    trace of a missed line:" + Environment.NewLine + missTrace);
        if (verbose)
            foreach (var stat in outcome.Root.Take(8))
                write($"    {stat.Label,-50} {BoardEvaluator.RawScoreWithError(stat.Mean, stat.StdErr)} ({stat.Visits} lines)");
        foreach (var (problem, count) in search.BuildProblems.OrderByDescending(kv => kv.Value))
            write($"    BUILD PROBLEM in {count} line(s): {problem}");
        // --verify N: the finished search's plan for each root answer, replayed on N fresh deals (no line of the search is reused), with their
        // replies as the tree mixed them and by the quick policy: what the plan is really worth, against what the search scored it.
        if (s_verify > 0)
            foreach (var stat in outcome.Root.Where(r => r.Visits >= 10).OrderByDescending(r => r.Mean).Take(4))
            {
                var tree = search.Verify(stat.Key, s_verify, seed + 1000, false);
                var quick = search.Verify(stat.Key, s_verify, seed + 1000, true);
                write($"    VERIFY|{Path.GetFileName(file)}|{rootState}|{stat.Key}|{stat.Visits}|{stat.Mean:0.0000}|{stat.Average:0.0000}|{tree.Mean:0.0000}|{tree.Err:0.0000}|{quick.Mean:0.0000}|{quick.Err:0.0000}|{tree.Lines}|{outcome.Elapsed.TotalSeconds:0.0}");
            }
        // The chain at the decision, for a check against the duel's transcript (tools/chain-check.py).
        foreach (var (chain, count) in search.RootChains)
            write($"    CHAIN|{Path.GetFileName(file)}|{rootState}|{count}|{chain}");
        // ...and against the real one, when the dump has it (DuelSim duels from 2026-12-02): the engine's player 0 is us in a rebuilt board.
        if (dump.RealChain is { } real)
        {
            int seat = System.Text.RegularExpressions.Regex.Match(dump.Deck, @"-P(\d)_vs_") is { Success: true } seatMatch ? int.Parse(seatMatch.Groups[1].Value) : 0;
            string expected = string.Join(";", real.Select(link => link.Split(':')).Select(link =>
                $"{(link[0] == seat.ToString() ? 0 : 1)}:{OmegaBotWrapper.Logging.CardNames.GetWithId(int.Parse(link[1]))}"));
            int right = search.RootChains.GetValueOrDefault(expected), total = search.RootChains.Values.Sum();
            write($"    REAL CHAIN|{Path.GetFileName(file)}|{rootState}|{(right == total ? "right" : right > 0 ? "partly" : "WRONG")}|{right}/{total}|{expected}");
        }
        // --lines-behind: the line each choice's score is read through, and its averaged score parts.
        if (s_behind && outcome.Continuations != null)
            foreach (var (key, continuations) in outcome.Continuations)
            {
                write($"    behind {key}:");
                foreach (var step in continuations[0].Steps)
                    write("      " + step);
                foreach (var (part, value) in continuations[0].Parts.Where(part => !part.Key.Contains(BoardEvaluator.SubPart)).OrderByDescending(part => Math.Abs(part.Value)))
                    write($"        {part}: {value:+0.00;-0.00}");
            }
        if (s_traceRoot != null)
            foreach (var line in outcome.Traces ?? Array.Empty<string>())
                write("    trace: " + line);
        if (verbose)
            foreach (var (key, detail) in outcome.Details)
                write($"    {key}: {detail.Describe()}");
        // A stale board fails the check too: the lines' board reads must be the engine's board.
        if (stale > 0)
            write($"    STALE BOARD in {stale} check(s) (first: {SearchTimings.FirstStaleBoard})");
        return search.ReplayMisses == 0 && stale == 0;

        (Mcts Search, SearchOutcome Outcome) Search(TurnReplay? rp, (SearchView View, ReplayScript Script)? mc, int iterations, bool probing = false)
        {
            var view = rp?.Start ?? mc!.Value.View;
            var saved = dump.Capture;
            if (saved != null)
                view.Record = saved.TurnRecordOrEmpty();
            var evaluator = saved != null && deckBrain != null ? deckBrain.CapturedEvaluator(view, saved) : new BoardEvaluator(new CardValues(view.OwnGrave, view.EnemyGrave), deckBrain == null ? null : deckBrain.SearchCardBonus,
                Math.Max(0, view.EnemyHandCount - view.EnemyKnownHand.Count) + view.EnemySpells.Count(c => c.Code <= 0), 0.5)
            {
                OwnDeck = view.OwnDeck, OwnHand = view.OwnHand, OwnGrave = view.OwnGrave, OwnBanished = view.OwnBanished,
                OwnMonsters = view.OwnMonsters.Select(c => c.Code).Where(c => c > 0).ToList(),
                TheirStartLp = view.LifePoints[1], OurStartLp = view.LifePoints[0],
                LockHosts = view.History.Where(h => h is { Material: true, Player: 1 }).Select(h => h.HostCode).ToHashSet(),
                PricesTheirSetCards = true, // as live
                SeenSets = view.EnemySpells.Where(c => c.Code > 0 && (c.Position & 0xA) != 0).Select(c => c.Code).ToList(),
            };
            var settings = new SearchSettings(BudgetMs: ms > 0 && !probing ? ms : 0, Threads: 1, MaxIterations: ms > 0 && !probing ? int.MaxValue : iterations,
                Horizon: saved != null ? DeckBotBrain.DefaultSearchHorizon : 1, TraceLines: s_traceRoot != null && !probing ? s_traceCount : s_trace && !probing ? 1 : 0, TraceRoot: s_traceRoot,
                FocusRoots: s_focus > 0 && !probing ? dump.Options : null, FocusLines: s_focus);
            var tree = !probing && s_turnTree != null ? s_turnTree : new MctsTree { Label = "replay-check" };
            // The brain's own answer isn't in a dump (only a mid-chain replan's plan is): none, so the lines split by score alone. (The
            // first option stood in for it: as the prior it took the first LineValueVisits lines, 29 of 30, so "don't chain" looked favoured.)
            string? brainKey = saved?.BrainKey ?? (dump.MidChain?.BrainKey is { Length: > 0 } planned ? planned : null);
            var holds = saved?.Holds.ToDictionary(h => h.Key, h => (h.Cost, h.Rule));
            // --with-turn: the turn's earlier saved decisions have grown the tree this one continues.
            var root = tree.Find(dump.RootKey ?? "") ?? tree.Root;
            var search = rp != null
                ? new Mcts(view, tree, root, rootState, brainKey, Array.Empty<int>(), settings, evaluator, brains, holds)
                {
                    MayChoose = deckBrain == null ? null : deckBrain.PlanMayChoose,
                    Suggestions = deckBrain == null ? null : deckBrain.PlanSuggestions,
                    FromTurnStart = rp,
                    // Older dumps can contain IDs that have since gained an Omega alias. Rebuild the key from the recorded board.
                    RootKey = dump.RootKey != null && rp.Checkpoints.LastOrDefault() is { } checkpoint && checkpoint.State == rootState
                        ? DecisionKey.Of(rootState, checkpoint.View, dump.Options) : dump.RootKey,
                    LiveRootKeys = dump.Options,
                    ProbeRootOnly = probing && !s_fullProbe,
                    CollectReplayMisses = true,
                }
                : new Mcts(view, tree, tree.Root, rootState, brainKey, dump.MidChain!.Activated.ToArray(), settings, evaluator, brains)
                {
                    MayChoose = deckBrain == null ? null : deckBrain.PlanMayChoose,
                    Suggestions = deckBrain == null ? null : deckBrain.PlanSuggestions,
                    Replay = mc!.Value.Script, UsedEffects = dump.MidChain.UsedEffects, LiveRootKeys = dump.Options,
                    CollectReplayMisses = true,
                };
            SearchTimings.Reset();
            return (search, search.Run(seed));
        }
    }

    private static string Option(string[] args, string name, string fallback)
    {
        int at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : fallback;
    }
}
