using BotTest.Game.AI.Brains;
using BotTest.Game.AI.Bots.MasterDuel.Blackwing;
using System.Collections.Concurrent;
using System.Diagnostics;
using DuelSim.Engine;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Search
{
    internal sealed record SearchSettings(
        int BudgetMs = 1500,
        int Threads = 1,
        int MaxIterations = int.MaxValue,
        /// <summary>UCB exploration in card units, equivalent to 0.5 at the old curve's midpoint.</summary>
        double Exploration = 20.0 / 3,
        /// <summary>Bonus for our brain's own pick at each of our decisions in the tree, fading with visits (progressive bias).</summary>
        double PriorBonus = 4.0 / 3,
        /// <summary>Turns played per line: 2 = the rest of ours and their whole reply; 3 = also our next
        /// turn.</summary>
        int Horizon = 2,
        /// <summary>Progressive widening for card picks with many answers: at most 1 + Widening x sqrt(visits) children.</summary>
        double Widening = 2,
        /// <summary> Progressive widening at our own main / battle decisions: at most 1 + MainWidening x
        /// sqrt(visits) answers open, the brain's own first, then the moves it didn't hold back, the held ones
        /// last. The tree deepens along lines like the brain's before it branches into rule-breaking ones.
        /// </summary>
        double MainWidening = 3,
        /// <summary>Debugging: record the play-by-play of up to TraceLines lines whose first choice is this root key.</summary>
        string? TraceRoot = null,
        int TraceLines = 0,
        /// <summary>Root moves to send lines to until each has FocusLines, the one with the fewest first.</summary>
        IReadOnlyList<string>? FocusRoots = null,
        int FocusLines = 0,
        /// <summary>A chain window or yes/no where the rules leave one answer: stop the run once this many lines have shown the root has only that
        /// answer (the stopping loop's "only pass allowed by the rules" check, which would otherwise wait for the whole budget). 0 = off.</summary>
        int ForcedRootLines = 0,
        /// <summary>With ForcedRootLines: also end the run when the root still has no answer the real decision offers after that many lines (no line
        /// reaches the decision: the stopping loop gives up on a run like that anyway, and the brain answers).</summary>
        bool StopWhenNoRoot = false,
        /// <summary>With ForcedRootLines: end the run when the rules leave one answer (only "pass" in a chain window, one answer to a yes/no).</summary>
        bool ForcedAnswers = false,
        /// <summary>With ForcedAnswers: the lines after which a lone answer ends the run (0 = ForcedRootLines).</summary>
        int ForcedAnswerLines = 0,
        /// <summary>The rule gate's check: end the run once GateLines lines have been through the root (the tree's earlier ones count, with a
        /// few new ones among them) and every one had this answer on offer after the rules (null = off). A line without it keeps the run
        /// going to its budget, as before.</summary>
        string? GateKey = null,
        int GateLines = 0);

    /// <param name="Mean">The move's score in card units (MctsNode.LineValue).</param>
    /// <param name="Average">The plain average of every line through it, for the log.</param>
    /// <param name="ScenarioLines">With scenarios for their set cards (Mcts.Scenarios): the fewest lines the move has in any one of
    /// them; int.MaxValue without scenarios.</param>
    internal sealed record RootStat(string Key, string Label, int Visits, double Mean, double Average = double.NaN, double StdErr = BoardEvaluator.TerminalScore,
        double Unexplored = double.NaN, int ScenarioLines = int.MaxValue);

    /// <summary> One guess at their unknown set spells/traps for a share of the lines (user, 2026-12-04): the card dealt into each set
    /// zone (by zone; a zone left out stays the harmless stand-in) and how likely the guess is. The weights add up to 1.</summary>
    /// <summary>One decision's lines per root move and scenario of their set cards, kept with the tree (MctsTree.ScenarioCountsFor).</summary>
    internal sealed class ScenarioCounts(string signature, int count)
    {
        public string Signature { get; } = signature;
        public int[] Dealt { get; } = new int[count];
        public System.Collections.Concurrent.ConcurrentDictionary<(string Key, int Scenario), int> Lines { get; } = new();
        public System.Collections.Concurrent.ConcurrentDictionary<(string Key, int Scenario), (double Sum, double SumSq)> Scores { get; } = new();
        public System.Collections.Concurrent.ConcurrentDictionary<int, (int Lines, int Fired)> Fired { get; } = new();
    }

    internal sealed record SetScenario(IReadOnlyDictionary<int, int> Cards, double Weight, string Label);

    /// <summary>
    /// What this search's lines through one root choice ended in, averaged (for the log): how often they
    /// won or lost outright, LP and board value (card units) on each side, and the cost paid for going against the
    /// brain's rules.
    /// </summary>
    internal sealed record RootDetail(int Lines, double WinRate, double LossRate, double OurLp, double TheirLp, double OurBoard, double TheirBoard, double Penalty)
    {
        public string Describe() =>
            $"won {WinRate:P0}, lost {LossRate:P0} of {Lines} lines; at the end LP {OurLp:0} vs {TheirLp:0}, board {OurBoard:0.0} vs {TheirBoard:0.0} card units" +
            (Penalty > 0.05 ? $", rules broken cost {Penalty:0.0}" : "");
    }

    internal sealed record PlanStep(BotState State, string Key, string Label);

    /// <summary>One step of a move's best line: whose answer it is, the lines behind it, its score in card units and
    /// standard error. Deeper steps have fewer lines, so their uncertainty grows.</summary>
    /// <param name="TheirTurn">The step comes after our turn ended (on their turn).</param>
    /// <param name="Rollout">Past the tree's end: the brain's own play in the line that made the last tree step (no score of its own).</param>
    internal sealed record LineStepStat(string Label, bool Ours, bool TheirTurn, int Visits, double Value, double StdErr, bool Rollout = false);

    internal sealed record ScoredContinuation(double Value, double StdErr, int ScoredLines, double LossRate,
        IReadOnlyDictionary<string, double> Parts, List<LineStepStat> Steps, string? Divergence, bool SharedPosition);

    internal sealed record SearchOutcome(List<RootStat> Root, int Iterations, int Failures, TimeSpan Elapsed, string? FirstFailure,
        /// <summary>The best line's next own pick after the root choice (e.g. the attack target), or null.</summary>
        string? FollowUpKey,
        /// <summary>A difference between the rebuilt board and the bot's view (monsters / spells-traps per side), or null when they match.</summary>
        string? PositionMismatch = null,
        /// <summary>
        /// Per root choice, our follow-up steps (chains, discards, targets, yes/no) up to our next main or
        /// battle decision: followed when the MCTS's move replaces the brain's (see DeckBotBrain.FollowPlan).
        /// </summary>
        IReadOnlyDictionary<string, List<PlanStep>>? Plans = null,
        /// <summary>Recorded lines (SearchSettings.TraceRoot), each a play-by-play ending with its score.</summary>
        IReadOnlyList<string>? Traces = null,
        /// <summary>Lines behind the root (this search and every earlier one that reached it: dead time, earlier decisions).</summary>
        int TreeVisits = 0,
        /// <summary>The deepest line in the tree below the root, in decisions.</summary>
        int Depth = 0,
        /// <summary>The most-visited line from the root through our turn (main, battle and picks), for the log.</summary>
        IReadOnlyList<PlanStep>? BestLine = null,
        /// <summary>The brain's holds at the root: option key -> (what a line paid for the move, the rule).</summary>
        IReadOnlyDictionary<string, (double Cost, string Rule)>? RootHolds = null,
        /// <summary>Our brain's own answer at the root (the real brain's pick live, the twin's in the bench), or null.</summary>
        string? RootPrior = null,
        /// <summary>For the top root choices: the most-visited line through our turn that starts with that choice (for the log).</summary>
        IReadOnlyDictionary<string, List<PlanStep>>? RootLines = null,
        /// <summary>Per root choice followed by our own card pick (an attack target): each pick tried, with visits and mean.</summary>
        IReadOnlyDictionary<string, List<RootStat>>? FollowUps = null,
        /// <summary>Per root choice: what this search's lines through it ended in (see RootDetail).</summary>
        IReadOnlyDictionary<string, RootDetail>? Details = null,
        /// <summary>Pairs of root moves whose best lines reach the same position within our turn (transpositions: another order of the same play).</summary>
        IReadOnlyList<(string A, string B)>? Transposed = null,
        /// <summary>Per root choice: the branch used for its score, then other statistically close continuations.</summary>
        IReadOnlyDictionary<string, List<ScoredContinuation>>? Continuations = null)
    {
        public TimeSpan ReportElapsed { get; init; }

        /// <summary>Real options no line found at the root (a replayed game that differs from the real one): never
        /// searched, so the other options' scores can't decide. Set by the replaying searches (MidChain,
        /// TurnLog).</summary>
        public IReadOnlyList<string> NeverOffered { get; init; } = Array.Empty<string>();

        /// <summary>The lines that reached the root, and per move how many of them left it out of their own move list, by why (MctsNode.Missing).</summary>
        public int RootArrivals { get; init; }
        public IReadOnlyDictionary<string, (int Brain, int Rule, int Engine)>? RootMissing { get; init; }

        /// <summary> Every prompt type: the lines that reached the root, and per answer how many of them had it in
        /// their rule-filtered move list (MctsNode.RuleAllowed). The rule gate (DeckBotBrain.RuleGate) reads it: an
        /// answer the rules leave out at the real prompt is never sent.
        /// </summary>
        public int RootRuleArrivals { get; init; }
        public IReadOnlyDictionary<string, int>? RootRuleAllowed { get; init; }
        /// <summary>Per answer, the lines whose engine offered it at the root before the rules (MctsNode.EngineOffered).</summary>
        public IReadOnlyDictionary<string, int>? RootEngineOffered { get; init; }

        /// <summary>
        /// Whether the rules allow this answer at the root: on offer after the rule filter in more than
        /// half as many lines as the most-offered answer (not all lines: a card pick's answers are sampled per
        /// line, so none is on offer in most of them).
        /// </summary>
        public bool RuleAllows(string key) =>
            RootRuleArrivals > 0 && RootRuleAllowed is { Count: > 0 } allowed && allowed.TryGetValue(key, out int n) && 2 * n > allowed.Values.Max();

        /// <summary>
        /// For the log: how often this move was in the lines' own move lists at the root, and why it was left out ("" when never left out
        /// or nothing was recorded).
        /// </summary>
        public string OfferNote(string key)
        {
            if (RootArrivals <= 0 || RootMissing == null || !RootMissing.TryGetValue(key, out var why))
                return "";
            int left = why.Brain + why.Rule + why.Engine;
            if (left == 0)
                return "";
            var reasons = new List<string>();
            if (why.Brain > 0) reasons.Add($"the brain blocked it {why.Brain}");
            if (why.Rule > 0) reasons.Add($"a search rule filtered it {why.Rule}");
            if (why.Engine > 0) reasons.Add($"the line's game didn't offer it {why.Engine}");
            return $" [on offer in {RootArrivals - left} of {RootArrivals} lines; left out: {string.Join(", ", reasons)}]";
        }

        public RootStat? Stat(string key) => Root.FirstOrDefault(r => r.Key == key) ??
            (SearchActions.SameMoveIn(key, Root.Select(r => r.Key)) is { } same ? Root.FirstOrDefault(r => r.Key == same) : null);
    }

    /// <summary>One decision in the MCTS tree: its statistics, and the answers tried from it.</summary>
    internal sealed class MctsNode
    {
        private static long _nextLockOrder;
        public readonly object Lock = new();
        // A transposition can lock two peers. Their order must be independent of the path that reached them.
        public readonly long LockOrder = Interlocked.Increment(ref _nextLockOrder);
        public readonly Dictionary<string, MctsNode> Children = new();
        public string Label = "";
        /// <summary>Each child's move as named at this node (its own Label can belong to another parent after a
        /// transposition merge).</summary>
        public Dictionary<string, string>? ChildLabels;

        /// <summary>At a search's root: every option key a line found offered there (call under this node's lock). A real option missing
        /// from it was never searched at all (SearchAtDecisions.NeverOffered).</summary>
        public HashSet<string>? Offered;

        /// <summary> At a search's root (our main phase and chain decisions): the lines that reached it, and per
        /// move the lines whose own move list left it out, by why (call under this node's lock): the brain twin
        /// blocked it, a search rule filtered it, or the line's engine didn't offer it at all. A move short of
        /// lines that most lines leave out can't get its lines by focus.
        /// </summary>
        public int RootArrivals;
        public Dictionary<string, (int Brain, int Rule, int Engine)>? Missing;

        /// <summary>At a search's root, every prompt type: the lines that reached it and, per answer, how many had it in their rule-filtered
        /// move list (call under this node's lock). See SearchOutcome.RootRuleAllowed.</summary>
        public int RuleArrivals;
        public Dictionary<string, int>? RuleAllowed;
        /// <summary>Per answer, the lines whose engine offered it at the root (before the rules): tells a rule's removal from a key the line never had.</summary>
        public Dictionary<string, int>? EngineOffered;

        /// <summary>The name of the move to this child here (call under this node's lock).</summary>
        public string LabelOf(string key, MctsNode child) => ChildLabels != null && ChildLabels.TryGetValue(key, out var label) ? label : child.Label;

        public int Visits;
        /// <summary>The sum of its lines' scores, each times its line weight (Mcts.Scenarios; 1 without), plus the virtual losses in flight.</summary>
        public double Total;
        /// <summary>The sum of its lines' weights (1 each without scenarios, and 1 for each line in flight): what Total is the sum over.
        /// Visits stays the plain line count, for "has it had its lines".</summary>
        public double Weight;
        internal int ScoredLines, LostLines;
        internal Dictionary<string, double>? ScoreParts;
        internal bool SharedPosition;

        // A leaf usually has a single sample. Share the completed rollout's immutable parts until a second
        // sample arrives, then accumulate in a dictionary owned by this node.
        internal void AddScoreParts(Dictionary<string, double>? parts, int scored, int lost)
        {
            LostLines += lost;
            if (parts == null || scored == 0)
                return;
            if (ScoredLines == 0)
                ScoreParts = scored == 1 ? parts : new(parts);
            else
            {
                if (ScoredLines == 1)
                    ScoreParts = new(ScoreParts!);
                foreach (var (name, value) in parts)
                    ScoreParts![name] = ScoreParts.GetValueOrDefault(name) + value;
            }
            ScoredLines += scored;
        }
        /// <summary>Times this node was a legal answer when its parent was visited (ISMCTS availability).</summary>
        public int Available;
        /// <summary>The kind of decision this node's children answer.</summary>
        public BotState ChildState;
        /// <summary>Whose decision this node's children are (0 = us).</summary>
        public int ChildPlayer = -1;
        /// <summary>Our brain's own answer at this decision (the first time it was asked), for the progressive bias.</summary>
        public string? PriorKey;
        public bool PriorAsked;
        /// <summary>The answers our brain held back here (option key -> what a line pays for it, and the rule), once asked.</summary>
        public Dictionary<string, (double Cost, string Rule)>? Holds;
        /// <summary>At their card pick: how many genuinely different picks they had (copies of the same card, wherever they are,
        /// count once), or -1 when not one of their picks. More than one: we couldn't know what they'd choose.</summary>
        public int DistinctPicks = -1;
        /// <summary>The decision key this node was registered under (our decisions), or null.</summary>
        public string? Key;
        /// <summary>Lines through this node met an open outcome before our next decision that isn't a branch of the tree: a pick of
        /// theirs among more than one different card answered outside it (over 80 to pick from), or chance (a coin, a die, a
        /// random selection). Above 1: the decision after it can't have been planned.</summary>
        public int OpenBelow;
        /// <summary>Steps into the line (tree nodes above it) when this node was filed as a position, or -1: a transposition only merges
        /// nodes at the same depth.</summary>
        public int Depth = -1;
        /// <summary>The search start (root decision) whose lines first reached this node: transpositions only merge
        /// nodes of one start, so a continued tree never mixes in lines from before the real game moved
        /// on.</summary>
        public MctsNode? Origin;
        /// <summary>Its parent's visits when it was created: Available over the parent's visits since then is how often its answer was on offer.</summary>
        public int ParentVisitsAtCreation;
        public double Mean => Weight <= 0 ? 0 : Total / Weight;
        /// <summary>Lines that answered this node's own kind of prompt (not the ones that went on in a "@" sub-node), and per child the lines that
        /// entered it from here (a transposition's Visits also count its other parents'). Under this node's lock.</summary>
        public int OwnArrivals;
        public Dictionary<string, int>? EdgeLines;
        /// <summary>EdgeLines with each line counted at its weight (Mcts.Scenarios): how the averages here mix the children.</summary>
        public Dictionary<string, double>? EdgeWeights;
        /// <summary>The parent's OwnArrivals when this node was created (Available over the arrivals since = how often its answer is on offer).</summary>
        public int ParentArrivalsAtCreation;
        /// <summary>This node's score (Backed), refreshed as each line backs up.</summary>
        public double Value;
        public bool HasValue;
        public double Score => HasValue ? Value : Mean;

        internal void NoteEdge(string key)
        {
            EdgeLines ??= new();
            EdgeLines[key] = EdgeLines.GetValueOrDefault(key) + 1;
            EdgeWeights ??= new();
            EdgeWeights[key] = EdgeWeights.GetValueOrDefault(key) + 1;
        }

        /// <summary>Our answers here with lines enough to judge, best first by the score less its luck (one standard error; a thin answer's
        /// spread is filled in from all the lines here), each with how often it's on offer. Under this node's lock.</summary>
        internal List<(string Key, MctsNode Node, double Score, double Sure, double Share)> RankedAnswers()
        {
            // These variance priors are expressed in squared card units.
            double spread = Visits < 2 || Weight <= 0 ? 100.0 / 9 : Math.Max(16.0 / 225, SumSq / Weight - Mean * Mean);
            var list = new List<(string, MctsNode, double, double, double)>();
            foreach (var (key, c) in Children)
            {
                if (key.StartsWith('@') || c.Visits < Mcts.ThinLines)
                    continue;
                double own = c.Weight <= 0 ? 0 : Math.Max(0, c.SumSq / c.Weight - c.Mean * c.Mean);
                double err = Math.Sqrt((own * c.Visits + spread * Mcts.ThinLines) / (c.Visits + Mcts.ThinLines) / c.Visits);
                double share = Math.Min(1, c.Available / (double)Math.Max(1, OwnArrivals - c.ParentArrivalsAtCreation));
                list.Add((key, c, c.Score, c.Score - Mcts.UnexploredErrors * err, share));
            }
            list.Sort((a, b) => b.Item4.CompareTo(a.Item4));
            return list;
        }

        /// <summary>What a line through here reaches, each of our decisions played at its best (the same answer whatever the hidden cards are,
        /// as far as it's on offer: an answer a draw brings counts for as often as it's there), everything unknown averaged
        /// (their answers and whether they have one at all, by how the lines met them). Under this node's lock.</summary>
        internal double Backed()
        {
            if (Children.Count == 0 || Visits == 0)
                return Mean;
            double kindLines = 0, kindSum = 0, sum = 0, lines = 0; // (line weights)
            foreach (var (key, c) in Children)
            {
                double n = EdgeWeights?.GetValueOrDefault(key) ?? 0;
                if (n <= 0)
                    continue;
                if (key.StartsWith('@')) { kindLines += n; kindSum += n * c.Score; }
                else { lines += n; sum += n * c.Score; }
            }
            double value = lines > 0 ? sum / lines : Mean;
            if (ChildPlayer == 0 && lines > 0)
            {
                double left = 1, best = 0, floor = sum / lines;
                foreach (var a in RankedAnswers())
                {
                    if (left < 0.02)
                        break;
                    double v = a.Score;
                    if (v <= floor)
                        continue;
                    best += left * a.Share * v;
                    left *= 1 - a.Share;
                }
                value = best + left * floor;
            }
            if (kindLines > 0)
                value = (value * lines + kindSum) / (lines + kindLines);
            return double.IsNaN(value) ? Mean : value;
        }

        /// <summary> Forgets the line counts and scores of this node and everything below it, keeping the moves,
        /// the brain's priors and holds. A kept node's lines were played from an earlier decision: their values
        /// carry that line's costs from above this node (rule breaks, order penalties) and that search's turn
        /// record, so they don't compare with this decision's own lines. Used when a decision searches.
        /// </summary>
        public void ClearLines()
        {
            var seen = new HashSet<MctsNode>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<MctsNode>();
            stack.Push(this);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (!seen.Add(node))
                    continue;
                lock (node.Lock)
                {
                    (node.Visits, node.Total, node.SumSq, node.Available, node.ParentVisitsAtCreation) = (0, 0, 0, 0, 0);
                    (node.Weight, node.EdgeWeights) = (0, null);
                    (node.CachedScore, node.ScoreCachedAt) = (0, -1);
                    (node.OwnArrivals, node.EdgeLines, node.ParentArrivalsAtCreation, node.Value, node.HasValue) = (0, null, 0, 0, false);
                    (node.ScoredLines, node.LostLines, node.ScoreParts, node.SharedPosition) = (0, 0, null, false);
                    foreach (var child in node.Children.Values)
                        stack.Push(child);
                }
            }
        }
        /// <summary>A root move's score (LineValue), kept for choosing which root move the next line tries, and its Visits when worked out
        /// (-1: never). Refreshed as its lines grow (Mcts.RootScores).</summary>
        public double CachedScore;
        public int ScoreCachedAt = -1;
        /// <summary>The sum of its lines' squared scores (for how settled its score is).</summary>
        public double SumSq;
        /// <summary>The standard error of its lines' average score in card units.</summary>
        public double StdErr => Visits < 2 || Weight <= 0 ? BoardEvaluator.TerminalScore : Math.Sqrt(Math.Max(0, SumSq / Weight - Mean * Mean) / Visits);

        /// <summary>
        /// What a line through this node reaches: each of our decisions at its best answer, everything unknown averaged (Backed).
        /// </summary>
        public double LineValue() => LineValue(null);

        /// <summary>
        /// While none of our follow-up choices here has its LineValueVisits yet (so the score is still the plain average over all of them,
        /// bad branches included): the best follow-up's mean among those with a few lines (UnexploredMinVisits). NaN once one has its
        /// lines, or with no choice of ours to make.
        /// </summary>
        public double UnexploredBest(int lineValueVisits)
        {
            lock (Lock)
            {
                if (ChildPlayer != 0 || Children.Count < 2 || Children.Values.Any(c => c.Visits >= lineValueVisits))
                    return double.NaN;
                var tried = Children.Values.Where(c => c.Visits >= Mcts.UnexploredMinVisits).ToList();
                return tried.Count == 0 ? double.NaN : tried.Max(c => c.Mean);
            }
        }

        internal double LineValue(Dictionary<MctsNode, KeyValuePair<string, MctsNode>>? source)
        {
            if (source != null && !source.ContainsKey(this))
            {
                MctsNode? next = null;
                lock (Lock)
                    if (ChildPlayer == 0 && RankedAnswers().FirstOrDefault(a => a.Share >= 0.5) is { Node: not null } top)
                    {
                        source[this] = new(top.Key, top.Node);
                        next = top.Node;
                    }
                next?.LineValue(source);
            }
            lock (Lock)
                return Score;
        }
    }

    /// <summary>
    /// One MCTS tree, kept across searches: dead time builds it from our next turn's start, each decision continues it, and
    /// a decision finds its node again by the board and the answers on offer (DecisionKey), so the work carries over.
    /// </summary>
    internal sealed class MctsTree
    {
        public MctsNode Root { get; } = new();
        private readonly ConcurrentDictionary<string, MctsNode> _decisions = new();
        private const int MaxDecisions = 200_000;
        public long Iterations;

        public string Label { get; init; } = "";
        /// <summary>Some line here had their War Chariot negate an effect of ours (for the log when they don't).</summary>
        public volatile bool ExpectedChariot;

        // Per decision node: its scenario counts, kept across the searches that continue it (Mcts.Counts).
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<MctsNode, ScenarioCounts> _scenarioCounts = new();

        /// <summary>The scenario counts for this decision node; fresh when the scenarios changed (a card revealed since).</summary>
        internal ScenarioCounts ScenarioCountsFor(MctsNode start, IReadOnlyList<SetScenario> scenarios)
        {
            string signature = string.Join("|", scenarios.Select(s => $"{s.Label}:{s.Weight:R}"));
            lock (_scenarioCounts)
            {
                if (_scenarioCounts.TryGetValue(start, out var counts) && counts.Signature == signature)
                    return counts;
                counts = new ScenarioCounts(signature, scenarios.Count);
                _scenarioCounts.AddOrUpdate(start, counts);
                return counts;
            }
        }

        /// <summary>
        /// The first search's root provides a common scoring baseline for all lines in the reused tree.
        /// CaptureLineStart sets it once.
        /// </summary>
        internal Mcts.TreeBaseline? Baseline;

        public void Register(string key, MctsNode node)
        {
            node.Key ??= key;
            // (Counted here: the dictionary's own Count locks all of it, and every thread files every decision.)
            if (Volatile.Read(ref _decisionCount) < MaxDecisions && _decisions.TryAdd(key, node))
            {
                Interlocked.Increment(ref _decisionCount);
                _byBoard.GetOrAdd(BoardOf(key), _ => new ConcurrentBag<(string, MctsNode)>()).Add((key, node));
            }
        }

        private int _decisionCount, _positionCount;

        // Decisions by board (the key without its options): the fallback lookup below.
        private readonly ConcurrentDictionary<string, ConcurrentBag<(string Key, MctsNode Node)>> _byBoard = new();

        private static string BoardOf(string key) => key.LastIndexOf('#') is int hash and >= 0 ? key[..hash] : key;
        private static HashSet<string> OptionsOf(string key) =>
            key.LastIndexOf('#') is int hash and >= 0 ? key[(hash + 1)..].Split(';').ToHashSet(StringComparer.Ordinal) : new HashSet<string>();

        /// <summary>
        /// The decision with this key; else one on the same board whose lines were offered every answer
        /// the real game offers and more (the engine and Omega disagree on an option now and then). The extra
        /// answers are never played: only the real game's options are legal. The best-explored such node.
        /// </summary>
        /// <summary>
        /// For a DESYNC report: the filed decision closest to this key (the most key parts equal, the same kind of prompt), and which
        /// parts differ (part: ours vs the tree's). Null when the tree has none of that kind.
        /// </summary>
        public (string Key, string Differences)? Closest(string key)
        {
            static string[] Parts(string k) => k.Split('|', '#');
            string kind = key.Split('|')[0];
            var mine = Parts(key);
            string[] names = { "prompt", "our LP", "their LP", "our hand", "our monsters", "our spells/traps", "our GY",
                               "their monsters (face-up + face-down count)", "their spells/traps (face-up + set count)", "their GY", "options" };
            (string Key, int Same)? best = null;
            foreach (var filed in _decisions.Keys)
            {
                if (!filed.StartsWith(kind + "|"))
                    continue;
                var theirs = Parts(filed);
                int same = mine.Zip(theirs).Count(p => p.First == p.Second);
                if (best == null || same > best.Value.Same)
                    best = (filed, same);
            }
            if (best == null)
                return null;
            var other = Parts(best.Value.Key);
            var diffs = new List<string>();
            for (int i = 0; i < Math.Max(mine.Length, other.Length); i++)
            {
                string a = i < mine.Length ? mine[i] : "-", b = i < other.Length ? other[i] : "-";
                if (a != b)
                    diffs.Add($"{(i < names.Length ? names[i] : $"part {i}")}: [{a}] vs the tree's [{b}]");
            }
            return (best.Value.Key, string.Join("; ", diffs));
        }

        public MctsNode? Find(string key)
        {
            if (_decisions.TryGetValue(key, out var node))
                return node;
            if (!_byBoard.TryGetValue(BoardOf(key), out var sameBoard))
                return null;
            var real = OptionsOf(key);
            return sameBoard.Where(c => OptionsOf(c.Key).IsSupersetOf(real)).Select(c => c.Node).OrderByDescending(n => n.Visits).FirstOrDefault();
        }

        // Positions for transpositions, by a stricter key than decisions (DecisionKey.Strict): only an exact match is merged.
        private readonly ConcurrentDictionary<string, MctsNode> _positions = new();

        public void RegisterPosition(string strictKey, MctsNode node)
        {
            if (Volatile.Read(ref _positionCount) < MaxDecisions && _positions.TryAdd(strictKey, node))
                Interlocked.Increment(ref _positionCount);
        }

        public MctsNode? FindPosition(string strictKey) => _positions.TryGetValue(strictKey, out var node) ? node : null;

        /// <summary>
        /// The way from an earlier decision of ours (<paramref name="from"/>) down to the decision with
        /// this key: whether the tree reaches it, and on the way the first pick of theirs among more than one
        /// genuinely different card (its count), or 0 when every pick of theirs on the way had a single distinct
        /// answer (the plan accounted for it).
        /// </summary>
        public (bool Reached, int OpenChoice) TheirChoicesOnTheWay(MctsNode from, string key)
        {
            var parent = new Dictionary<MctsNode, MctsNode>(ReferenceEqualityComparer.Instance) { [from] = from };
            var queue = new Queue<MctsNode>();
            queue.Enqueue(from);
            while (queue.Count > 0 && parent.Count < MaxDecisions)
            {
                var node = queue.Dequeue();
                if (!ReferenceEquals(node, from) && node.Key == key)
                {
                    for (var at = parent[node]; ; at = parent[at])
                    {
                        if (at.ChildPlayer == 1 && at.DistinctPicks > 1)
                            return (true, at.DistinctPicks);
                        if (at.OpenBelow > 1)
                            return (true, at.OpenBelow);
                        if (ReferenceEquals(at, from))
                            break;
                    }
                    return (true, 0);
                }
                List<MctsNode> children;
                lock (node.Lock)
                    children = node.Children.Values.ToList();
                foreach (var child in children)
                    if (parent.TryAdd(child, node))
                        queue.Enqueue(child);
            }
            return (false, 0);
        }
        public int Decisions => _decisions.Count;
    }

    /// <summary> Conventional Monte Carlo tree search over our turn and their whole reply. Each iteration deals a
    /// fresh guess at the hidden cards (our deck order and draws, their hand, sets and deck from the deck read:
    /// information-set MCTS), rebuilds the position in the engine, then:
    ///  1. selects down the tree by UCB, at every decision of the horizon (ours maximise the score, theirs minimise it),
    ///     our brain's own pick getting a fading bonus (progressive bias), card picks with many answers widening slowly;
    ///  2. expands one new node;
    ///  3. rolls out to the horizon: our side played by our own brain twin, theirs by the quick policy (MctsPolicy);
    ///  4. scores the end position with BoardEvaluator (the deck brain's card values), minus the strong suggestions the
    ///     line's own choices went against;
    ///  5. backs the score up the path.
    /// The threads share one tree (virtual loss keeps them apart).
    /// </summary>
    internal sealed class Mcts
    {
        /// <summary>
        /// The engine turn that is our turn in the lines: turn 1 (the rebuilt position is our decision's), or for a search from the turn's start
        /// (FromTurnStart) our rebuilt turn, or our next turn after their rebuilt one.
        /// </summary>
        private int SearchTurn => FromTurnStart is not { } r ? 1 : r.Ours ? r.RebuiltTurn : r.RebuiltTurn + 1;

        /// <summary>The engine turn the root's decision is in: our turn, or theirs for a root in their turn.</summary>
        private int RootTurn => FromTurnStart?.RebuiltTurn ?? SearchTurn;

        /// <summary>Lines stop when this turn begins: after their reply to our turn (Horizon), or, for a root in
        /// their turn, after our next turn.</summary>
        private int StopTurn => FromTurnStart is { Ours: false } ? SearchTurn + 1 : SearchTurn + _settings.Horizon;

        /// <summary>
        /// The search from the start of the real turn (plan "the search makes every decision", step 3): each line rebuilds the turn's snapshot and
        /// replays the turn as it really went (TurnReplay.Cursor) to the decision, the last checkpoint, which is the root (its key: RootKey).
        /// </summary>
        public TurnReplay? FromTurnStart { get; init; }

        /// <summary>A board-build probe checks the replay and its options, then stops at the decision.</summary>
        public bool ProbeRootOnly { get; init; }
        private int _probeArrivals;
        public int ProbeArrivals => Volatile.Read(ref _probeArrivals);

        /// <summary>The real turn before the line's start isn't played in the line: a search from the decision (no replay), or one whose board
        /// is built at a decision (TurnReplay.BuiltAtDecision: only the checkpoints after it are replayed). What the real turn did so far
        /// (Normal Summon, activations, Lyla) then comes from the view.</summary>
        private bool TurnNotReplayed => FromTurnStart is not { } replay || replay.BuiltAtDecision;

        /// <summary>The root decision's key (DecisionKey with its options) for a search from the turn's start.</summary>
        public string? RootKey { get; init; }

        /// <summary> The real decision's option keys, for a search that replays to it (Replay, FromTurnStart). The
        /// replayed game can put a card in another zone than the real one, and a field card's key holds its zone:
        /// at the root such an option is filed under the real key (SearchActions.ToLiveKeys), or it gets no lines
        /// and loses by default.
        /// </summary>
        public IReadOnlyCollection<string>? LiveRootKeys { get; init; }

        private static void MarkOpen(MctsNode node, int choices)
        {
            if (choices <= 1)
                return;
            lock (node.Lock)
                node.OpenBelow = Math.Max(node.OpenBelow, choices);
        }

        /// <summary>A card pick's genuinely different answers (copies of one card count once; all of them required: one), or null
        /// when the prompt isn't a card pick.</summary>
        private static int? TheirPickCards(Prompt prompt)
        {
            var (cards, min) = prompt.Data switch
            {
                SelectCardData d => (d.SelectableCards, d.Minimum),
                SelectTributeData d => (d.SelectableCards, d.Minimum),
                SelectUnselectCardData d => (d.SelectableCards, d.Minimum),
                _ => (null, 0),
            };
            if (cards == null || cards.Length == 0)
                return null;
            int distinct = cards.Select(c => SearchHost.CanonicalId(c.ID) is > 0 and var id ? id : c.ID).Distinct().Count();
            return min >= cards.Length ? 1 : distinct;
        }

        /// <summary> How many genuinely different answers a card pick has: each pick by its card(s) alone, without
        /// where they are, so two copies of the same card count once. A "cancel" isn't a card.
        /// </summary>
        private static int DistinctTargets(IEnumerable<string> keys) =>
            keys.Where(k => k.StartsWith("card:") || k.StartsWith("cards:"))
                .Select(k => string.Join('+', k[(k.IndexOf(':') + 1)..].Split('+').Select(c => c.Split('@')[0]).OrderBy(c => c, StringComparer.Ordinal)))
                .Distinct().Count();

        /// <summary>Most prompts one line may take before it's abandoned as a loop.</summary>
        private const int MaxPromptsPerLine = 3000;

        /// <summary>Steps of our lines that went against one of the brain's holds and paid for it (for the bench).</summary>
        public static long HoldsCharged;
        /// <summary>Held moves that matched an answer on offer at a tree node (for the bench).</summary>
        public static long HoldsMatched;


        /// <summary>Lines that met a position another order of moves had reached (transpositions), for the bench and the log.</summary>
        public static long Transpositions;

        // One writer per worker. The watchdog only needs a snapshot when a worker has stalled.
        private sealed class LineProgress
        {
            private int _turn, _phase, _promptCount;
            private volatile Prompt? _prompt;

            public void Record(int turn, int phase, Prompt prompt, int count)
            {
                _turn = turn;
                _phase = phase;
                _promptCount = count;
                _prompt = prompt;
            }

            public void Reset() => _prompt = null;

            public string Describe() => _prompt is { } prompt
                ? $"turn {_turn}, phase 0x{_phase:x}, {prompt.State} for player {prompt.Player}, prompt {_promptCount} of the line"
                : "starting or returning an engine";
        }

        [Tunable("A search thread still busy this long past its budget (ms) is reported as stuck and left behind.", Section = "Search")]
        public static readonly Tuned<int> WatchdogGraceMs = new(20000);

        private sealed record Option(string Key, string Label, byte[] Packet, string? MandatoryReason = null);

        private readonly SearchView _view;

        /// <summary> Guesses at their unknown set spells/traps, each played in its own lines (user, 2026-12-04): null or one = every line
        /// the same. With more than one, each line deals the scenario with the fewest lines so far, and counts at its scenario's weight
        /// (SetScenario.Weight) over its share of the lines, so every average in the tree is at the scenarios' weights however the lines
        /// fell; a root move counts as having its lines only with ScenarioLines in each (RootStat.ScenarioLines).</summary>
        public IReadOnlyList<SetScenario>? Scenarios { get; init; }

        /// <summary>The lines a root move needs in each scenario before it can be set aside as settled (RootSettled).</summary>
        public int ScenarioMinLines { get; init; }

        // The scenario counts live with the kept tree (MctsTree.ScenarioCountsFor), not with this search: a decision runs several
        // searches on the same tree, and its moves' lines carry over, so their counts per scenario must too.
        private ScenarioCounts? _counts;
        private ScenarioCounts Counts => _counts ??= _tree.ScenarioCountsFor(_start, Scenarios!);
        private System.Collections.Concurrent.ConcurrentDictionary<(string Key, int Scenario), int> _scenarioLines => Counts.Lines;
        // Per root move and scenario: the sum of its lines' scores and of their squares (for its error within each scenario).
        private System.Collections.Concurrent.ConcurrentDictionary<(string Key, int Scenario), (double Sum, double SumSq)> _scenarioScores => Counts.Scores;

        /// <summary> A root move's margin of error with scenarios: from the spread within each scenario only (each scenario at its weight). The
        /// spread between scenarios isn't luck: every scenario is dealt by design, at a weight that's known. Null without scenarios or while a
        /// scenario has fewer than 2 lines.</summary>
        private double? ScenarioStdErr(string key)
        {
            if (Scenarios is not { Count: > 1 } scenarios)
                return null;
            double variance = 0;
            for (int s = 0; s < scenarios.Count; s++)
            {
                int n = _scenarioLines.GetValueOrDefault((key, s));
                if (n < 2)
                    return null;
                var (sum, sumSq) = _scenarioScores.GetValueOrDefault((key, s));
                double mean = sum / n;
                double w = scenarios[s].Weight;
                variance += w * w * Math.Max(0, sumSq / n - mean * mean) / n;
            }
            return Math.Sqrt(variance);
        }
        private System.Collections.Concurrent.ConcurrentDictionary<int, (int Lines, int Fired)> _scenarioFired => Counts.Fired;

        /// <summary>For the log: per scenario, the lines that played it and how many of them saw their dealt card activated. Null without scenarios.</summary>
        public string? ScenarioReport() => Scenarios is not { Count: > 1 } scenarios ? null
            : string.Join("; ", scenarios.Select((s, i) => (s, n: _scenarioFired.GetValueOrDefault(i)))
                .Select(x => x.s.Cards.Values.All(c => c == SearchView.HarmlessSetCard) ? $"{x.s.Label}: {x.n.Lines} lines"
                    : $"{x.s.Label}: went off in {x.n.Fired} of {x.n.Lines} lines"));

        private int NextScenario(int count)
        {
            var dealt = Counts.Dealt;
            lock (dealt)
            {
                int pick = 0;
                for (int i = 1; i < count; i++)
                    if (dealt[i] < dealt[pick])
                        pick = i;
                dealt[pick]++;
                return pick;
            }
        }

        /// <summary>The fewest lines this root move has in any scenario (int.MaxValue without scenarios).</summary>
        private int ScenarioLinesOf(string key) =>
            Scenarios is not { Count: > 1 } scenarios ? int.MaxValue
            : Enumerable.Range(0, scenarios.Count).Min(s => _scenarioLines.GetValueOrDefault((key, s)));
        private readonly MctsTree _tree;
        private readonly MctsNode _start;
        private readonly BotState _rootState;
        private readonly string? _priorKey;
        private readonly IReadOnlyCollection<int> _usedThisTurn;
        private readonly SearchSettings _settings;
        private readonly BoardEvaluator _evaluator;
        private readonly Func<SearchBrain>? _brainFactory;

        /// <summary>Moves no line of ours may contain (card code, action): the deck's very rare bans. Default: all allowed.</summary>
        public Func<int, MainAction, bool>? MayChoose { get; init; }
        internal int GladiatorSetForRoutine { get; init; }

        /// <summary>The state at the root, or an explicit state for a routine being checked.</summary>
        private TagRules.BotStrategicState? _stateOverride;
        public TagRules.BotStrategicState State
        {
            get => _stateOverride ?? _view.StrategicState;
            init => _stateOverride = value;
        }

        private ThreatenedState.Assessment AssessThreats(DuelHost host, SideSummary own, SideSummary enemy) =>
            MoveRules.AssessThreats(host, own, enemy);

        /// <summary>The deck's strong suggestions: a cost (card units) when the step at this index goes against one.</summary>
        public Func<IReadOnlyList<PlanStep>, int, IReadOnlyList<string>, SideSummary, double>? Suggestions { get; init; }

        /// <summary> A routine the brain's move starts: lines through <c>RootKey</c> follow its remaining main /
        /// battle steps while they're on offer (then the brain), so that move's score is the routine's outcome and
        /// it's weighed against every other move as usual.
        /// </summary>
        public (string RootKey, IReadOnlyList<PlanStep> Steps, Func<PlanStep, IReadOnlyCollection<string>, string?> Match)? Routine { get; init; }

        /// <summary> Whether a root move is settled (its lines, score, lines average and error in card units): it gets no
        /// more lines while another move isn't. Null: no move is set aside (the bench).
        /// </summary>
        public Func<int, double, double, double, bool>? RootSettled { get; init; }

        /// <summary>The real turn is in the set window at this decision (it has set a card this Main Phase): lines start there.</summary>
        public bool StartInSetWindow { get; init; }

        /// <summary>The real turn has played out its set plan this Main Phase: lines set no more spells/traps.</summary>
        public bool StartSetPlanDone { get; init; }

        /// <summary>Most set plans offered under the set window (every combination of the settable spells/traps fits well below it).</summary>
        private const int MaxSetPlans = 128;

        /// <summary> The set plans under the set window: every combination of the spell/trap sets on offer (copies
        /// of a card counted), at least one card, no more than the free zones, with every always-set card in it.
        /// Each plan is one move; its risk (Heavy Storm on the turn's sets, single removal, Icarus Attack) is
        /// scored by the lines.
        /// </summary>
        private static List<Option> SetPlans(IdleCmdData idle, List<Option> spellSets, int room)
        {
            var byKey = spellSets.ToDictionary(o => o.Key);
            var copies = new Dictionary<string, int>();
            foreach (var card in idle.SpellSetableCards ?? Array.Empty<DynamicCard>())
            {
                string key = $"{(int)MainAction.SetSpell}:{SearchActions.CardKey(card)}";
                if (byKey.ContainsKey(key) && card.ActionIndex != null && card.ActionIndex.Length > (int)MainAction.SetSpell)
                    copies[key] = SearchHost.Is(card.ID, CardId.IcarusAttack) ? 1 : copies.GetValueOrDefault(key) + 1;
            }
            foreach (var option in spellSets)
                copies.TryAdd(option.Key, 1);
            var keys = copies.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
            var mandatory = spellSets.Where(o => o.MandatoryReason != null).Select(o => o.Key).ToHashSet();
            // Every copy of an always-set card is in the plan; with more copies than free zones, the plan fills the
            // zones with always-set cards only.
            int mandatoryCopies = mandatory.Sum(m => copies.GetValueOrDefault(m));
            var plans = new List<Option>();
            var chosen = new List<string>();
            bool MandatoryMet() => mandatoryCopies <= room
                ? mandatory.All(m => chosen.Count(k => k == m) == copies.GetValueOrDefault(m))
                : chosen.Count == room && chosen.All(mandatory.Contains);
            void Build(int i)
            {
                if (plans.Count >= MaxSetPlans)
                    return;
                if (i == keys.Count)
                {
                    if (chosen.Count == 0 || chosen.Count > room || !MandatoryMet())
                        return;
                    string label = "set " + string.Join(", ", chosen.Select(k => byKey[k].Label.StartsWith("set ") ? byKey[k].Label[4..] : byKey[k].Label));
                    plans.Add(new Option(SearchActions.SetPlanKey(chosen), label, byKey[chosen[0]].Packet));
                    return;
                }
                for (int n = 0; n <= copies[keys[i]] && chosen.Count + n <= room; n++)
                {
                    for (int c = 0; c < n; c++)
                        chosen.Add(keys[i]);
                    Build(i + 1);
                    chosen.RemoveRange(chosen.Count - n, n);
                }
            }
            Build(0);
            return plans;
        }

        /// <summary>
        /// Mid-chain search (DeckBotBrain.MidChain): the position is the last searched decision of our turn, and each line first
        /// plays the real game's answers since then (and their revealed cards) to reach the chain window that is the root.
        /// </summary>
        public ReplayScript? Replay { get; init; }

        /// <summary> Our field effects already used this turn, as "official id:effect description" (the rebuilt
        /// cards forgot their once-per-turn counts): not offered again at our main decisions and chain windows. By
        /// effect, not by card. Null: the older per-card list (usedThisTurn).
        /// </summary>
        public IReadOnlyCollection<string>? UsedEffects { get; init; }

        // (Not one the real decision offers.)
        private bool EffectUsed(int cardId, long description) =>
            !(LiveRootKeys?.Any(key => key.EndsWith($":{description}", StringComparison.Ordinal) && SearchHost.Is(cardId, SearchActions.KeyCardId(key))) == true) &&
            UsedEffects != null && UsedEffects.Contains($"{(SearchHost.CanonicalId(cardId) is > 0 and var official ? official : cardId)}:{description}");

        /// <summary>Lines whose replay didn't reach the chain window (for the log: each one is a bug to find), and the first reason.</summary>
        public int ReplayMisses => _replayMisses;
        private int _replayMisses;
        public string? FirstReplayMiss { get; private set; }

        private string ReplayMiss(string why)
        {
            if (Interlocked.Increment(ref _replayMisses) == 1)
                FirstReplayMiss = why;
            if (CollectReplayMisses)
                AllReplayMisses.Add(why);
            return "replay: " + why;
        }

        /// <summary>Keep every replay miss's reason (DuelSim replay-check), not only the first.</summary>
        public bool CollectReplayMisses { get; init; }
        public ConcurrentBag<string> AllReplayMisses { get; } = new();
        /// <summary>The play-by-play of the first missed lines (SearchSettings.TraceLines on; DuelSim replay-check --trace).</summary>
        public ConcurrentBag<string> MissTraces { get; } = new();

        /// <param name="start">The node whose decision is the root prompt (the tree's root, or a decision found again).</param>
        /// <param name="priorKey">The real brain's pick at the root (its answer gets the progressive bias there).</param>
        /// <param name="rootHolds">The real brain's holds at the root: option key -> (cost, rule) a line pays for the move.</param>
        public Mcts(SearchView view, MctsTree tree, MctsNode start, BotState rootState, string? priorKey, IReadOnlyCollection<int> usedThisTurn,
            SearchSettings settings, BoardEvaluator evaluator, Func<SearchBrain>? brainFactory,
            IReadOnlyDictionary<string, (double Cost, string Rule)>? rootHolds = null)
        {
            _view = view;
            if (rootHolds != null)
                lock (start.Lock)
                    start.Holds ??= new Dictionary<string, (double, string)>(rootHolds);
            _tree = tree;
            _start = start;
            _rootState = rootState;
            _priorKey = priorKey;
            _usedThisTurn = usedThisTurn;
            _settings = settings;
            _evaluator = evaluator;
            _brainFactory = brainFactory;
            if (priorKey != null)
                lock (start.Lock)
                    if (!start.PriorAsked)
                        (start.PriorKey, start.PriorAsked) = (priorKey, true);
        }

        // ---------------------------------------------------------------- engine pool and warm-up

        /// <summary>Engine duels between searches: each keeps its loaded card scripts, so a new search starts warm.</summary>
        private static readonly ConcurrentBag<PuzzleEngine> EnginePool = new();

        private sealed class PoolReturn : IDisposable
        {
            private readonly PuzzleEngine _engine;
            public PoolReturn(PuzzleEngine engine) => _engine = engine;
            public void Dispose() => EnginePool.Add(_engine);
        }

        private static readonly object WarmLock = new();

        /// <summary>
        /// Gets the search ready for a duel's cards: scores every card (EffectEvaluator values, kept across searches) and
        /// makes sure the engine pool holds one duel per search thread that has already loaded these cards' scripts. Engines
        /// past half their life are rebuilt here, in idle time. Returns at once when everything is already warm.
        /// </summary>
        /// <returns>How long it took (ms).</returns>
        public static long WarmUp(IReadOnlyCollection<int> cardIds, int threads)
        {
            if (!SearchHost.Available || cardIds.Count == 0)
                return 0;
            var clock = Stopwatch.StartNew();
            lock (WarmLock)
            {
                var ids = cardIds.Where(id => id > 0).Distinct().OrderBy(id => id).ToList();
                int key = ids.Aggregate(17, (h, id) => unchecked(h * 31 + id));
                SearchHost.Register(ids);
                var values = new CardValues(Array.Empty<int>(), Array.Empty<int>());
                foreach (int id in ids)
                    values.Get(id, 0);

                var engines = new List<PuzzleEngine>();
                while (EnginePool.TryTake(out var engine))
                    engines.Add(engine);
                var rng = new Random();
                while (engines.Count < threads)
                    engines.Add(new PuzzleEngine(SearchHost.Cards, SearchHost.Scripts, rng.Next()));
                string? lua = null;
                foreach (var engine in engines)
                {
                    if (engine.Uses > PuzzleEngine.RebuildEvery / 2)
                        engine.Discard(); // rebuild now, while idle
                    if (engine.WarmedFor != key)
                    {
                        // A position holding every card (all in the decks) makes the engine load every script once.
                        if (lua == null)
                        {
                            var position = new SearchPosition();
                            int n = 0;
                            foreach (int id in ids.Where(SearchHost.Knows))
                                position.Add(id, n++ % 2, SearchPosition.LocDeck, 0, SearchPosition.PosFaceDown);
                            lua = position.ToLua(DuelHost.PuzzleFlags);
                        }
                        engine.Load(lua, out _)?.Dispose();
                        engine.WarmedFor = key;
                    }
                    EnginePool.Add(engine);
                }
            }
            return clock.ElapsedMilliseconds;
        }

        private static int _warming;

        /// <summary>WarmUp on a low-priority background thread (the opponent's turn, or as we end ours).</summary>
        public static void WarmUpInBackground(IReadOnlyCollection<int> cardIds, int threads)
        {
            if (!SearchHost.Available || cardIds.Count == 0 || Interlocked.Exchange(ref _warming, 1) == 1)
                return;
            var thread = new Thread(() =>
            {
                try { WarmUp(cardIds, threads); }
                catch { /* only an optimisation */ }
                finally { Interlocked.Exchange(ref _warming, 0); }
            }) { IsBackground = true, Name = "mcts warm-up", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }

        // ---------------------------------------------------------------- fears and reserves, per strategic state (StateTuning)

        [Tunable("How much a line's exposure to Torrential Tribute counts (1 = in full). Per strategic state: Desperate 0 (user, 2026-11-24: \"remove the fear of heavy storm and traps\").", StateDefaults = "Desperate=0")]
        public static readonly Tuned<double> TorrentialFear = new(1);
        [Tunable("How much a line's exposure to Mirror Force counts (1 = in full). Per strategic state: Desperate 0.", StateDefaults = "Desperate=0")]
        public static readonly Tuned<double> MirrorForceFear = new(1);
        [Tunable("How much a line's exposure to Heavy Storm counts (1 = in full). Per strategic state: Desperate 0.", StateDefaults = "Desperate=0")]
        public static readonly Tuned<double> HeavyStormFear = new(1);
        [Tunable("How much a line's exposure to single removal on its best monster counts (1 = in full). Per strategic state: Desperate 0.", StateDefaults = "Desperate=0")]
        public static readonly Tuned<double> SingleRemovalFear = new(1);
        [Tunable("How much a line's exposure to Icarus Attack counts (1 = in full). Per strategic state: Desperate 0.", StateDefaults = "Desperate=0")]
        public static readonly Tuned<double> IcarusFear = new(1);
        [Tunable("While pressuring (PressuringState: an open opponent, our attackers on their clock), monsters in hand and graveyard reserves count this much extra in the card score, so lines keep them back. Per strategic state: Desperate 0.", StateDefaults = "Desperate=0")]
        public static readonly Tuned<double> PressuringReserveWeight = new(1);

        // ---------------------------------------------------------------- the search

        [Tunable("How much a big threat's attack gains are discounted by the chance their set cards stop it (1 = in full: a 40% chance counts 60% of them). Per strategic state: Desperate 0 (user, 2026-12-03: \"it should expect big threats to be removed by backrow\").", StateDefaults = "Desperate=0")]
        public static readonly Tuned<double> ThreatGainFear = new(1);

        private int _maxDepth;
        /// <summary>A test of a finished search: lines on fresh deals that follow its plan from this root answer (our best answer at every decision
        /// the tree knows) and change nothing in the tree. Their answers: the tree's own mix of them, or the quick policy's.</summary>
        internal string? FrozenRoot;
        internal bool FrozenQuickReplies;
        internal readonly List<double> FrozenScores = new();

        private (MctsNode Child, string Key, bool IsNew, double Loss)? Choose(MctsNode node, List<Option> options, Random rng, Prompt prompt, MctsPolicy.LineState line, DuelHost host)
        {
            if (FrozenRoot == null)
                return Select(node, options, rng, prompt.Player, prompt.State);
            lock (node.Lock)
            {
                bool On(string k) => options.Any(o => o.Key == k) && node.Children.ContainsKey(k);
                string? key = null;
                if (node == _start)
                    key = On(FrozenRoot) ? FrozenRoot : null;
                else if (prompt.Player == 0)
                {
                    key = node.RankedAnswers().Where(a => On(a.Key)).Select(a => a.Key).FirstOrDefault();
                }
                else if (FrozenQuickReplies)
                    key = MatchKey(options, MctsPolicy.Answer(prompt, rng, line, host), prompt.State) is { } q && On(q) ? q : null;
                else
                {
                    var known = node.Children.Where(kv => On(kv.Key)).Select(kv => (kv.Key, N: node.EdgeLines?.GetValueOrDefault(kv.Key) ?? 0)).ToList();
                    int total = known.Sum(k => k.N);
                    int r = total > 0 ? rng.Next(total) : -1;
                    foreach (var k in known)
                        if (r >= 0 && (r -= k.N) < 0)
                        {
                            key = k.Key;
                            break;
                        }
                }
                return key == null ? null : (node.Children[key], key, false, 0);
            }
        }

        /// <summary>Replays one root answer on fresh deals and reports its average and standard error in card units.</summary>
        internal (double Mean, double Err, int Lines) Verify(string rootKey, int lines, int seed, bool quickReplies)
        {
            (FrozenRoot, FrozenQuickReplies) = (rootKey, quickReplies);
            FrozenScores.Clear();
            using var stateScope = StateTuning.Use(State);
            var rng = new Random(seed);
            var engine = EnginePool.TryTake(out var pooled) ? pooled : new PuzzleEngine(SearchHost.Cards, SearchHost.Scripts, rng.Next());
            using var giveBack = new PoolReturn(engine);
            var brain = _brainFactory?.Invoke();
            var progress = new LineProgress();
            for (int i = 0; i < lines; i++)
                Iterate(rng, engine, brain, progress, CancellationToken.None);
            FrozenRoot = null;
            int n = FrozenScores.Count;
            if (n == 0)
                return (double.NaN, 0, 0);
            double mean = FrozenScores.Average();
            return (mean, Math.Sqrt(FrozenScores.Sum(v => (v - mean) * (v - mean)) / Math.Max(1, n - 1) / n), n);
        }

        /// <summary>Priority of the threads of a search somebody is waiting on: a notch above the game client's own (live, Omega's window runs beside the bot
        /// and takes cores from the search). DUELBOT_SEARCH_PRIORITY=normal for the old behaviour.</summary>
        internal static readonly ThreadPriority DecisionPriority =
            string.Equals(Environment.GetEnvironmentVariable("DUELBOT_SEARCH_PRIORITY"), "normal", StringComparison.OrdinalIgnoreCase) ? ThreadPriority.Normal : ThreadPriority.AboveNormal;

        /// <summary>Searches until the budget (or MaxIterations, or cancellation), then reports the root's answers.</summary>
        public SearchOutcome Run(int seed, CancellationToken ct = default, ThreadPriority? priority = null)
        {
            priority ??= DecisionPriority;
            // Every line of this search reads the static numbers of the root's strategic state (StateTuning), its threads included.
            using var stateScope = StateTuning.Use(State);
            SearchHost.Register(_view.AllKnownIds().Concat(Scenarios?.SelectMany(s => s.Cards.Values) ?? Array.Empty<int>()));
            var clock = Stopwatch.StartNew();
            // An existing plan can be read before we decide whether to search again.
            if (_settings.MaxIterations <= 0)
            {
                var snapshot = Outcome(TimeSpan.Zero, 0, 0, null);
                return snapshot with { ReportElapsed = clock.Elapsed };
            }
            int threads = Math.Max(1, _settings.Threads);
            var iterations = new int[threads];
            var failures = new int[threads];
            var progress = new LineProgress?[threads];
            string? firstFailure = null;
            var deadline = _settings.BudgetMs <= 0 ? TimeSpan.MaxValue : TimeSpan.FromMilliseconds(_settings.BudgetMs);
            long maxIterations = _settings.MaxIterations;
            long done = 0;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var lineCancellation = stop.Token;

            void Work(int t)
            {
                var lineProgress = new LineProgress();
                Volatile.Write(ref progress[t], lineProgress);
                var rng = new Random(seed * 7919 + t);
                // A pooled engine duel keeps the card scripts it has loaded from one decision to the next (see WarmUp).
                var engine = EnginePool.TryTake(out var pooled) ? pooled : new PuzzleEngine(SearchHost.Cards, SearchHost.Scripts, rng.Next());
                using var giveBack = new PoolReturn(engine);
                var brain = ProbeRootOnly ? null : _brainFactory?.Invoke();
                while (clock.Elapsed < deadline && Interlocked.Read(ref done) < maxIterations && !lineCancellation.IsCancellationRequested)
                {
                    string? failure = Iterate(rng, engine, brain, lineProgress, lineCancellation);
                    iterations[t]++;
                    long finished = Interlocked.Increment(ref done);
                    // The rules leave the root one answer: the stopping loop decides on that as soon as the lines have shown it.
                    if (_settings.ForcedRootLines > 0 && finished >= ForcedCheckFrom && (iterations[t] & 7) == 0 && RootForced(finished))
                    {
                        stop.Cancel();
                        break;
                    }
                    if (_settings.GateKey != null && finished >= Math.Min(GateNewLines, _settings.GateLines) && (iterations[t] & 7) == 0 &&
                        AlwaysAllowed(_settings.GateKey))
                    {
                        stop.Cancel();
                        break;
                    }
                    if (failure != null)
                    {
                        failures[t]++;
                        Interlocked.CompareExchange(ref firstFailure, failure, null);
                        // A position the engine can't build won't build next time either.
                        if (failure.StartsWith("position"))
                            break;
                    }
                }
            }

            // Dedicated threads, not the thread pool: live, the pool is busy with the bot's own blocking server
            // calls and hands out workers slowly.
            var workers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
            {
                try { Work(t); }
                catch (OperationCanceledException) when (lineCancellation.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    failures[t]++;
                    Interlocked.CompareExchange(ref firstFailure, $"search thread failed: {ex.Message}", null);
                }
            }) { IsBackground = true, Name = $"mcts {t}", Priority = priority.Value }).ToList();
            foreach (var worker in workers)
                worker.Start();
            // Watchdog: a thread still busy WatchdogGraceMs past the budget is stuck in one line; it's reported
            // (where its line was) and left behind, and the search returns what it has.
            var grace = TimeSpan.FromMilliseconds(WatchdogGraceMs);
            var hardStop = _settings.BudgetMs > 0 ? deadline + grace : TimeSpan.MaxValue;
            var cancellationStop = TimeSpan.MaxValue;
            for (int t = 0; t < workers.Count; t++)
            {
                var worker = workers[t];
                while (!worker.Join(0))
                {
                    var now = clock.Elapsed;
                    if (ct.IsCancellationRequested && cancellationStop == TimeSpan.MaxValue)
                        cancellationStop = now + grace;
                    var cutoff = cancellationStop < hardStop ? cancellationStop : hardStop;
                    if (now < cutoff)
                    {
                        worker.Join((int)Math.Clamp(Math.Ceiling((cutoff - now).TotalMilliseconds), 1, 100));
                        continue;
                    }
                    stop.Cancel();
                    string where = Volatile.Read(ref progress[t])?.Describe() ?? "starting or returning an engine";
                    string report = $"search WATCHDOG: thread '{worker.Name}' did not return within {WatchdogGraceMs / 1000} s of the search stopping " +
                                    $"(last seen: {where}); using the lines that finished";
                    Console.WriteLine(report);
                    Interlocked.CompareExchange(ref firstFailure, report, null);
                    break;
                }
            }
            Interlocked.Add(ref _tree.Iterations, iterations.Sum());
            var workerElapsed = clock.Elapsed;
            var outcome = Outcome(workerElapsed, iterations.Sum(), failures.Sum(), firstFailure);
            return outcome with { ReportElapsed = clock.Elapsed - workerElapsed };
        }

        /// <summary>Whether the lines so far left the root one answer: only "pass" in a chain window, one answer to a yes/no. The same test as
        /// the stopping loop's (SearchAtDecisions.ThinkUntilSureAsync), which only runs when a search run ends.</summary>
        private int ForcedCheckFrom => _settings is { ForcedAnswers: true, ForcedAnswerLines: > 0 }
            ? Math.Min(_settings.ForcedAnswerLines, _settings.ForcedRootLines) : _settings.ForcedRootLines;

        // A check on a node the tree already knows still plays this many lines, so a rule that turned against the answer shows.
        private const int GateNewLines = 24;

        private bool AlwaysAllowed(string key)
        {
            lock (_start.Lock)
                return _start.RuleArrivals >= _settings.GateLines && _start.RuleAllowed?.GetValueOrDefault(key) == _start.RuleArrivals;
        }

        private bool RootForced(long finished)
        {
            lock (_start.Lock)
            {
                string? only = null;
                // No answer the real decision offers at the root (no line reaches it, or they meet another prompt first).
                if (_settings.StopWhenNoRoot && finished >= _settings.ForcedRootLines &&
                    !_start.Children.Keys.Any(key => IsMove(key) && (LiveRootKeys == null || LiveRootKeys.Contains(key))))
                    return true;
                if (!_settings.ForcedAnswers)
                    return false;
                foreach (var key in _start.Children.Keys)
                {
                    if (!IsMove(key))
                        continue;
                    if (only != null && only != key)
                        return false;
                    only = key;
                }
                return _rootState == BotState.SelectChain ? only == "pass" : only != null;
            }
        }

        /// <summary>Lines a follow-up answer needs before a move's value is read through it (MctsNode.LineValue). Tune from logs.</summary>
        [Tunable("Lines a follow-up answer needs before a move's value is read through it (MctsNode.LineValue). Tune from logs.", Section = "Search")]
        public static readonly Tuned<int> LineValueVisits = new(30);
        [Tunable("Exploration at their decisions, as a share of the search's Exploration: lower, and a move of theirs that looks bad for us keeps getting lines even when most of their moves are harmless, so the value we read through their turn leans to their best play. With 1 their moves share lines almost evenly (Exploration is 6.7 card units: Gyzarus' fusion in about 1 line in 8, Gladiator Control 2026-12-14). User: the bot should be more pessimistic about unlikely but really bad plays of theirs.", Section = "Search")]
        public static readonly Tuned<double> OpponentExplorationShare = new(0.3);

        [Tunable("Lines a follow-up needs before UnexploredBest counts its mean: a move still scored on the average of its follow-ups, one of which already looks as good as the best move, keeps getting lines.")]
        public static readonly Tuned<int> UnexploredMinVisits = new(10);
        [Tunable("While no follow-up of ours has LineValueVisits, a move is read through its best follow-up with UnexploredMinVisits, this many standard errors down (its luck), never below its plain average. User, 2026-11-19: decisions not penalised for the lines' bad play deep down. Since 2026-11-24 also taken off explored follow-ups before their best is taken (the best of many thin ones is the luckiest).")]
        public static readonly Tuned<double> UnexploredErrors = new(1);

        /// <summary>Brain holds that only exist for the Battle Phase: a line that never enters it doesn't pay them.</summary>

        [Tunable("Lines one of our answers needs before the search reads a decision through it (MctsNode.RankedAnswers); also how many lines of the decision's own spread a thin answer's error is filled in with.")]
        public static readonly Tuned<int> ThinLines = new(4);

        /// <summary>This search's line totals per root key, averaged.</summary>
        private Dictionary<string, RootDetail> Details()
        {
            lock (_details)
                return _details.Where(kv => kv.Value.Lines > 0).ToDictionary(kv => kv.Key, kv =>
                {
                    var d = kv.Value;
                    double n = d.Lines;
                    return new RootDetail(d.Lines, d.Wins / n, d.Losses / n, d.OurLp / n, d.TheirLp / n, d.OurBoard / n, d.TheirBoard / n, d.Penalty / n);
                });
        }

        // Per root key, this search's line totals (see RootDetail).
        private readonly Dictionary<string, (int Lines, int Wins, int Losses, double OurLp, double TheirLp, double OurBoard, double TheirBoard, double Penalty)> _details = new();
        private sealed record LineStart(SideSummary Ours, SideSummary Theirs, CardPiles OurPiles, CardPiles TheirPiles,
            BoardEvaluator.AdvantageCounts Advantage, int OpponentNormalDraws, bool Pressuring,
            IReadOnlyDictionary<string, double> Parts, double Center, double NextTurn = 0);

        private LineStart? _lineStart;
        private readonly object _lineStartLock = new();

        /// <summary>The position a tree's lines are measured from (MctsTree.Baseline): the first search's root.</summary>
        internal sealed record TreeBaseline(SideSummary Ours, SideSummary Theirs, CardPiles OurPiles, CardPiles TheirPiles, bool Pressuring);

        // The line's starting point: the tree's baseline position (its first search's root; this search's root when it is the first),
        // valued by this search's evaluator, so every line in the tree is measured from the same position.
        private void CaptureLineStart(DuelHost host)
        {
            if (Volatile.Read(ref _lineStart) != null)
                return;
            lock (_lineStartLock)
            {
                if (_lineStart != null)
                    return;
                var baseline = Volatile.Read(ref _tree.Baseline);
                if (baseline == null)
                {
                    var here = host.Summary(0);
                    var hereTheirs = host.Summary(1);
                    var fresh = new TreeBaseline(here, hereTheirs, ReadCardPiles(host, 0), ReadCardPiles(host, 1),
                        PressuringState.Applies(here, hereTheirs));
                    baseline = Interlocked.CompareExchange(ref _tree.Baseline, fresh, null) ?? fresh;
                }
                var (ours, theirs, pressuring) = (baseline.Ours, baseline.Theirs, baseline.Pressuring);
                var parts = _evaluator.PositionParts(ours, theirs);
                double center = parts.Where(p => !p.Key.Contains(BoardEvaluator.SubPart)).Sum(p => p.Value);
                // Their normal draws are counted in this search's own simulated duel (no draw of theirs falls between two decisions of one tree).
                Volatile.Write(ref _lineStart, new(ours, theirs, baseline.OurPiles, baseline.TheirPiles,
                    _evaluator.CountAdvantage(ours, theirs, pressuring), host.OpponentNormalDraws.Count, pressuring, parts, center,
                    _evaluator.NextTurnThreats(ours, theirs)));
            }
        }

        internal readonly record struct CardPiles(int[] Banished, int[] ExtraDeck);
        private static CardPiles ReadCardPiles(DuelHost host, int side) => new(host.BanishedCodes(side), host.ExtraDeckCodes(side));

        private static void RecordCardChanges(Dictionary<string, double> parts, string board, string advantage,
            SideSummary start, SideSummary end, CardPiles startPiles, CardPiles endPiles)
        {
            void Compare<T>(string zone, IEnumerable<T> before, IEnumerable<T> after, Func<T, string> name, bool onField)
                where T : notnull
            {
                var changes = new Dictionary<T, int>();
                foreach (var card in before)
                    changes[card] = changes.GetValueOrDefault(card) - 1;
                foreach (var card in after)
                    changes[card] = changes.GetValueOrDefault(card) + 1;
                foreach (var (card, change) in changes)
                {
                    if (change == 0)
                        continue;
                    string direction = change > 0 ? "Added" : "Removed";
                    string row = OmegaBotWrapper.Logging.ScoreBreakdown.CardChanges + $"{zone}: {direction} {name(card)}";
                    if (onField)
                        parts[board + row] = parts.GetValueOrDefault(board + row) + Math.Abs(change);
                    parts[advantage + row] = parts.GetValueOrDefault(advantage + row) + Math.Abs(change);
                }
            }

            static string Card(int code) => code <= 0 || SearchView.IsStandIn(code) ? "unknown card" : OmegaBotWrapper.Logging.CardNames.GetWithId(code);
            Compare("Monsters", start.Monsters, end.Monsters,
                m => $"{Card(m.Code)} ({(m.FaceUp ? "face-up" : "set")}, {(m.AttackPosition ? "attack" : "defence")}, {m.Attack} ATK/{m.Defense} DEF, level {m.Level}{(m.Negated ? ", negated" : "")})", true);
            Compare("Spells/traps", start.SpellCodes, end.SpellCodes,
                c => $"{Card(c.Code)} ({(c.FaceUp ? "face-up" : "set")})", true);
            Compare("Hand", start.HandCodes, end.HandCodes, Card, false);
            Compare("Graveyard", start.GraveCodes, end.GraveCodes, Card, false);
            Compare("Deck", start.DeckCodes, end.DeckCodes, Card, false);
            Compare("Banished", startPiles.Banished, endPiles.Banished, Card, false);
            Compare("Extra Deck", startPiles.ExtraDeck, endPiles.ExtraDeck, Card, false);
        }

        /// <summary>Each card move after the decision as a row "@moves :: step :: what" (BoardEvaluator.SubPart): step = how many shown
        /// steps had been answered, one past them all for the line's own play past the tree.</summary>
        private static void RecordMoves(Dictionary<string, double> parts,
            List<(int Code, int Player, string From, string To, int ByPlayer, int By)> moves, List<int> stepMoves, int pastTree)
        {
            if (stepMoves.Count == 0)
                return;
            static string Name(int player, int code) => (player == 0 ? "our " : "their ") +
                (code <= 0 || SearchView.IsStandIn(code) ? "unknown card" : OmegaBotWrapper.Logging.CardNames.Get(code));
            int step = 0;
            for (int i = stepMoves[0]; i < moves.Count; i++)
            {
                while (step < stepMoves.Count && stepMoves[step] <= i)
                    step++;
                var move = moves[i];
                string by = move.By == 0 ? "" : $" (by {Name(move.ByPlayer, move.By)})";
                string row = OmegaBotWrapper.Logging.ScoreBreakdown.Moves + $"{(pastTree >= 0 && i >= pastTree ? stepMoves.Count + 1 : step)}" +
                             BoardEvaluator.SubPart + $"{Name(move.Player, move.Code)}: {move.From} -> {move.To}{by}";
                parts[row] = parts.GetValueOrDefault(row) + 1;
            }
        }

        /// <summary>The root's answers, most visited first, with the line below each.</summary>
        private SearchOutcome Outcome(TimeSpan elapsed, int iterations, int failures, string? firstFailure)
        {
            List<(string Key, string Label, MctsNode Node)> MoveSnapshot(MctsNode parent) =>
                parent.Children.Where(kv => IsMove(kv.Key)).Select(kv => (kv.Key, parent.LabelOf(kv.Key, kv.Value), kv.Value)).ToList();
            List<RootStat> ScoreMoves(List<(string Key, string Label, MctsNode Node)> moves) =>
                moves.Select(m => new RootStat(m.Key, m.Label, m.Node.Visits, m.Node.LineValue(),
                    m.Node.Mean, ScenarioStdErr(m.Key) ?? m.Node.StdErr, m.Node.UnexploredBest(LineValueVisits), ScenarioLinesOf(m.Key)))
                    .OrderByDescending(s => s.Visits).ThenByDescending(s => s.Mean).ToList();
            List<(string Key, string Label, MctsNode Node)> rootMoves;
            Dictionary<string, (double Cost, string Rule)>? rootHolds;
            int rootVisits, rootArrivals, ruleArrivals;
            Dictionary<string, (int Brain, int Rule, int Engine)>? rootMissing;
            Dictionary<string, int>? ruleAllowed, engineOffered;
            lock (_start.Lock)
            {
                engineOffered = _start.EngineOffered == null ? null : new Dictionary<string, int>(_start.EngineOffered);
                ruleArrivals = _start.RuleArrivals;
                ruleAllowed = _start.RuleAllowed == null ? null : new Dictionary<string, int>(_start.RuleAllowed);
                rootMoves = MoveSnapshot(_start);
                rootVisits = _start.Visits;
                rootHolds = _start.Holds == null ? null : new Dictionary<string, (double, string)>(_start.Holds);
                rootArrivals = _start.RootArrivals;
                rootMissing = _start.Missing == null ? null : new Dictionary<string, (int, int, int)>(_start.Missing);
            }
            // Scoring walks the graph and locks each node it visits. Never hold a parent lock across that walk.
            var stats = ScoreMoves(rootMoves);
            var rootNodes = rootMoves.ToDictionary(m => m.Key, m => m.Node);
            string? followUp = null;
            // Per root choice whose next decision is our own card pick (an attack target): every pick tried there, with its stats.
            var followUps = new Dictionary<string, List<RootStat>>();
            foreach (var s in stats.Take(8))
            {
                var child = rootNodes[s.Key];
                List<(string Key, string Label, MctsNode Node)>? picks;
                lock (child.Lock)
                    picks = child.ChildState is BotState.SelectCard && child.ChildPlayer == 0 ? MoveSnapshot(child) : null;
                if (picks == null)
                    continue;
                if (s == stats[0])
                    followUp = picks.OrderByDescending(p => p.Node.Visits).Select(p => p.Key).FirstOrDefault();
                followUps[s.Key] = ScoreMoves(picks);
            }
            return new SearchOutcome(stats, iterations, failures, elapsed, firstFailure, followUp, _mismatch, Plans(stats), _traces.ToList(),
                rootVisits, _maxDepth, BestLine(), rootHolds, _start.PriorKey,
                stats.Take(5).ToDictionary(s => s.Key, s => BestLine(s.Key)), followUps, Details(), Transposed(stats),
                stats.ToDictionary(s => s.Key, s => ScoredContinuations(s, rootNodes[s.Key])))
            {
                RootArrivals = rootArrivals,
                RootMissing = rootMissing,
                RootRuleArrivals = ruleArrivals,
                RootRuleAllowed = ruleAllowed,
                RootEngineOffered = engineOffered,
            };
        }

        /// <summary>
        /// A line at the root (our main phase or chain decision): which of the decision's moves its own move list (<paramref name="offered"/>)
        /// left out, and why (MctsNode.Missing). The moves: the engine's in this line, and the real decision's (LiveRootKeys).
        /// </summary>
        private void NoteRootMissing(Prompt prompt, List<Option> offered, SearchBrain? brain)
        {
            List<string> engineKeys;
            var blocked = new HashSet<string>();
            switch (prompt.Data)
            {
                case IdleCmdData idle:
                {
                    var all = SearchActions.Idle(idle);
                    engineKeys = all.Select(c => c.Key).ToList();
                    if (brain != null)
                    {
                        var moves = brain.BlockedIdleMoves(prompt, idle); // the same prompt's: computed once (OptionsFor asked already)
                        blocked.UnionWith(all.Where(c => moves.Contains((c.Response.Action, c.Response.Index))).Select(c => c.Key));
                    }
                    break;
                }
                case SelectChainData chain:
                    engineKeys = SearchActions.ChainOptionKeys(chain);
                    break;
                default:
                    return;
            }
            // Under the real decision's keys where only a zone differs (as the root's options: AsLiveKeys).
            var map = LiveRootKeys == null ? new Dictionary<string, string>() : SearchActions.ToLiveKeys(engineKeys, LiveRootKeys);
            string Live(string key) => map.TryGetValue(key, out var real) ? real : key;
            var have = offered.Select(o => o.Key).ToHashSet();
            var engineLive = engineKeys.Select(Live).ToHashSet();
            var blockedLive = blocked.Select(Live).ToHashSet();
            var decisionKeys = engineLive.Union(LiveRootKeys ?? Array.Empty<string>()).ToList();
            lock (_start.Lock)
            {
                _start.RootArrivals++;
                var missing = _start.Missing ??= new Dictionary<string, (int, int, int)>();
                foreach (string key in decisionKeys)
                {
                    var (b, r, e) = missing.TryGetValue(key, out var had) ? had : (0, 0, 0);
                    if (!engineLive.Contains(key)) e++;
                    else if (have.Contains(key)) { missing[key] = (b, r, e); continue; }
                    else if (blockedLive.Contains(key)) b++;
                    else r++;
                    missing[key] = (b, r, e);
                }
            }
        }

        private List<ScoredContinuation> ScoredContinuations(RootStat move, MctsNode root)
        {
            var sources = new Dictionary<MctsNode, KeyValuePair<string, MctsNode>>();
            double Value(MctsNode node) => node.LineValue(sources);
            Value(root);
            var branches = new List<(MctsNode Parent, KeyValuePair<string, MctsNode> Child, double Value, string Label)>();

            ScoredContinuation? Build(double score, MctsNode? split = null, KeyValuePair<string, MctsNode> alternative = default,
                string? divergence = null, ScoredContinuation? primary = null)
            {
                var steps = new List<LineStepStat> { new($"[{State}] {move.Label}", true, false, root.Visits, score, root.StdErr) };
                var visited = new HashSet<MctsNode> { root };
                var node = root;
                while (true)
                {
                    var choice = node == split ? alternative : sources.GetValueOrDefault(node);
                    if (split == null)
                    {
                        List<(string Key, MctsNode Node, double Score, double Sure, double Share)> ranked;
                        lock (node.Lock)
                            ranked = node.ChildPlayer == 0 ? node.RankedAnswers() : new();
                        foreach (var child in ranked)
                            if (child.Key != choice.Key)
                                branches.Add((node, new(child.Key, child.Node), child.Score, node.LabelOf(child.Key, child.Node)));
                    }
                    if (choice.Value == null || !visited.Add(choice.Value))
                        break;
                    double nextValue = Value(choice.Value);
                    if (IsMove(choice.Key))
                        steps.Add(new($"[{State}] {node.LabelOf(choice.Key, choice.Value)}", true, false,
                            choice.Value.Visits, nextValue, choice.Value.StdErr));
                    node = choice.Value;
                }
                lock (node.Lock)
                {
                    double error = node.StdErr;
                    if (primary != null && !(primary.Value - score <= 1.96 * Math.Sqrt(primary.StdErr * primary.StdErr + error * error)))
                        return null; // This branch is outside the report's uncertainty margin.
                    var parts = node.ScoreParts?.ToDictionary(part => part.Key, part => part.Value / node.ScoredLines) ?? new();
                    return new(score, error, node.ScoredLines, (double)node.LostLines / Math.Max(1, node.ScoredLines + node.LostLines),
                        parts, steps, divergence, node.SharedPosition);
                }
            }

            var primary = Build(move.Mean)!;
            var result = new List<ScoredContinuation> { primary };
            foreach (var branch in branches.OrderByDescending(b => b.Value))
                if (Build(branch.Value, branch.Parent, branch.Child, branch.Label, primary) is { } alternative)
                    result.Add(alternative);
            return result;
        }

        private void AttachBrain(SearchBrain? brain, DuelHost host)
        {
            bool startsAtDecision = TurnNotReplayed;
            if (brain != null)
                brain.ClearedByAtStart = startsAtDecision ? _view.Record.ClearedBy.ToList() : Array.Empty<int>();
            brain?.Attach(host, Math.Max(0, _view.RealTurn - (1 + _view.SkipTurns)), RootTurn,
                startsAtDecision && _view.NormalSummonUsed, startsAtDecision ? _view.ActivatedThisTurn : Array.Empty<int>(), _evaluator);
            // A line rebuilt at the decision (not replayed from the turn's start): the real turn's Normal Summons so far.
            if (startsAtDecision && _view.NormalSummonUsed)
                host.MarkNormalSummonUsed(0);
            if (startsAtDecision && _view.EnemyNormalSummonUsed)
                host.MarkNormalSummonUsed(1);
        }

        /// <summary>Each line starts from the decision's saved duel (PuzzleEngine.Load) instead of making every card again: our modified engine.</summary>
        internal static bool SavedBoards = OcgDuel.SupportsMidTurn;
        private uint[]? _poolCards;
        private readonly object _poolLock = new();

        /// <summary>The cards this decision's lines deal, as many copies as any of some sample deals has (a card not among them is made in the line).</summary>
        private uint[] Pool()
        {
            lock (_poolLock)
            {
                if (_poolCards != null)
                    return _poolCards;
                var most = new SortedDictionary<int, int>();
                var rng = new Random(1);
                for (int i = 0; i < 24; i++)
                    foreach (var g in _view.Determinize(rng).Cards.GroupBy(c => c.Code))
                        most[g.Key] = Math.Max(most.GetValueOrDefault(g.Key), g.Count());
                // Include even rare hand hunches, along with each set scenario's cards.
                if (_view.EnemyHandHunches.Count > 0)
                    foreach (var g in _view.Determinize(rng, includeAllHandHunches: true).Cards.GroupBy(c => c.Code))
                        most[g.Key] = Math.Max(most.GetValueOrDefault(g.Key), g.Count());
                foreach (var scenario in Scenarios ?? Array.Empty<SetScenario>())
                    foreach (var g in _view.Determinize(rng, scenario.Cards, includeAllHandHunches: true).Cards.GroupBy(c => c.Code))
                        most[g.Key] = Math.Max(most.GetValueOrDefault(g.Key), g.Count());
                return _poolCards = most.Where(kv => kv.Key > 0).SelectMany(kv => Enumerable.Repeat((uint)kv.Key, kv.Value)).ToArray();
            }
        }

        /// <summary>One iteration. Returns a failure note, or null when it scored a line.</summary>
        private string? Iterate(Random rng, PuzzleEngine engine, SearchBrain? brain, LineProgress progress, CancellationToken ct)
        {
            long start = Stopwatch.GetTimestamp();
            // Their set cards: the scenario with the fewest lines so far, its line counted at its weight over how often it's dealt
            // (every scenario is dealt about as often, so each line counts for its scenario's share).
            int scenario = -1;
            double lineWeight = 1;
            if (Scenarios is { Count: > 1 } scenarios)
            {
                scenario = NextScenario(scenarios.Count);
                lineWeight = scenarios[scenario].Weight * scenarios.Count;
            }
            var position = _view.Determinize(rng, Scenarios is { Count: > 0 } scenarioList ? scenarioList[Math.Max(0, scenario)].Cards : null);
            // The pre-action anchor can already carry the live normal-summon marker.
            if (Replay?.Ours.FirstOrDefault() is { State: BotState.SelectIdleCmd, Key: var firstMove } &&
                (firstMove.StartsWith($"{(int)MainAction.Summon}:", StringComparison.Ordinal) ||
                 firstMove.StartsWith($"{(int)MainAction.SetMonster}:", StringComparison.Ordinal)))
                position.NormalSummonUsed = false;
            SearchTimings.Add(ref SearchTimings.Cards, position.Cards.Count);
            long dealt = Stopwatch.GetTimestamp();
            var lua = engine.PositionLua(position, _view.FirstTurnOfDuel ? DuelHost.PuzzleFlags & ~0x02UL : DuelHost.PuzzleFlags,
                FromTurnStart?.DeckBeforeGraveForReturn == true); // 0x02: attacks on the first turn
            SearchTimings.Add(ref SearchTimings.Deal, dealt - start);
            SearchTimings.Add(ref SearchTimings.GeneratePuzzle, Stopwatch.GetTimestamp() - dealt);
            var host = engine.Load(lua, out var error, SavedBoards ? Pool() : null, DuelHost.PuzzleFlags);
            if (host == null)
                return $"position: {error}";
            // Built at the decision: the duel starts inside the turn (the modified engine), not at turn 1.
            host.MidTurn = position.BuildMidTurnStart();
            try
            {
                AttachBrain(brain, host);
                var failure = Play(rng, host, position, brain, progress, ct, scenario, lineWeight);
                if (CollectReplayMisses && host.MidTurn is { } built)
                {
                    foreach (string problem in built.Problems)
                        BuildProblems.AddOrUpdate(problem, 1, (_, n) => n + 1);
                    if (engine.EngineError is { } scriptError)
                        BuildProblems.AddOrUpdate("script error: " + scriptError, 1, (_, n) => n + 1);
                }
                if (failure != null)
                    engine.LineFailed(); // a line that went wrong: start the next one on a fresh duel
                return failure;
            }
            finally
            {
                long disposing = Stopwatch.GetTimestamp();
                host.Dispose();
                progress.Reset();
                SearchTimings.Add(ref SearchTimings.Dispose, Stopwatch.GetTimestamp() - disposing);
                SearchTimings.Add(ref SearchTimings.Lines, 1);
            }
        }

        /// <summary>What a board built at the decision couldn't set up (a ghost with no card or effect, a script error), by line count: replay-check.</summary>
        public ConcurrentDictionary<string, int> BuildProblems { get; } = new();

        /// <summary>The chain (player and card per link) each replayed line had at the decision, by line count: replay-check.</summary>
        public ConcurrentDictionary<string, int> RootChains { get; } = new();

        private void NoteRootChain(DuelHost host)
        {
            if (CollectReplayMisses)
                RootChains.AddOrUpdate(string.Join(";", host.OpenChain.Select(l => $"{l.Player}:{OmegaBotWrapper.Logging.CardNames.GetWithId(l.Code)}")), 1, (_, n) => n + 1);
        }

        private readonly ConcurrentQueue<string> _traces = new();

        // A step of the path: the node entered, and the virtual loss put on it while the line is played.
        /// <param name="Key">The answer that entered this node from the step before (null: unknown).</param>
        private readonly record struct PathStep(MctsNode Node, double VirtualLoss, string? Key = null);

        private string? Play(Random rng, DuelHost host, SearchPosition position, SearchBrain? brain, LineProgress progress, CancellationToken ct,
            int scenario = -1, double lineWeight = 1)
        {
            var trace = _settings.TraceLines > 0 ? new List<string>() : null;
            string? rootKey = null;
            TagRules.BotStrategicState? lastTracedStrategicState = null;
            if (trace != null)
                host.Event += line => trace.Add(line);
            long phaseStart = Stopwatch.GetTimestamp();
            int prompts = 0;
            host.SetLifePoints(position.LifePoints[0], position.LifePoints[1]);

            var path = new List<PathStep>();
            // The engine's card moves when each step of the tree was answered, and when the line's own play past the tree began (-1: not
            // yet): a breakdown tells what happens in the steps it shows from what happens later.
            var stepMoves = new List<int>();
            int pastTreeMoves = -1, commandMoves = -1, commandSteps = 0;
            var node = _start;
            bool inTree = true, rootReached = false, autoBattle = _view.InBattlePhase, setWindowChosen = false;
            // The line's set plan (SearchActions.SetWindowKey): chosen once in the set window, its sets still to play (in a random order).
            bool setPlanChosen = false;
            var pendingSets = new List<string>();
            bool PlanDone() => setPlanChosen && pendingSets.Count == 0 && host.Turn == SearchTurn;
            int positionWindowPhase = -1; // the turn and Main Phase (turn * 0x10000 + phase) in which the line opened the position window (SearchMoveRules), or -1
            bool anchorReached = false;
            int replayNext = 0, extraPrompts = 0;
            long revealsUsed = 0;
            int pendingTargets = -1;
            var line = new MctsPolicy.LineState();
            var steps = new List<PlanStep>();
            double penalty = 0;
            int previousBattles = host.SurvivingAttackers.Count;
            // The score breakdown of this line (card units, by name): Cost records a named part of penalty (a cost
            // positive, a bonus negative); what penalty holds beyond them shows as one "other" part.
            var lineParts = new Dictionary<string, double>();
            double namedPenalty = 0;
            void Cost(string name, double cost)
            {
                if (cost == 0)
                    return;
                namedPenalty += cost;
                lineParts[name] = (lineParts.TryGetValue(name, out var had) ? had : 0) - cost;
            }
            int lastTurn = 0, depth = 0;
            string? lastKey = null; // the answer that led into the current node (for transpositions)
            bool attacked = false;
            (SideSummary Ours, SideSummary Theirs, bool Attacked)? turnEnd = null;
            SideSummary? ownedAtTurnEnd = null; // our side as our turn ended without the monsters we took (Goyo, Brain Control): the sitting duck
            bool followRoutine = false;
            int randomSeen = host.RandomEvents;
            int routineNext = 0;
            // The sequence penalties of our turn (LineTally), starting from what the real turn has already done (TurnRecord).
            var tally = new LineTally(_view.Record, _view.InBattlePhase || _view.BattlePhaseDone, _view.FirstTurnOfDuel)
            {
                // Their board can remove a monster of ours in our battle: a face-down monster, or a face-up one with a "destroyed by battle" effect.
                BattleRemovalRisk = () => host.Summary(1).Monsters.Count(m => !m.FaceUp ||
                    SearchHost.Available && SearchHost.Cards.Get(m.Code)?.Text is { } text &&
                    System.Text.RegularExpressions.Regex.IsMatch(text, @"destroyed by battle", System.Text.RegularExpressions.RegexOptions.IgnoreCase)),
                // No trap can be activated: a face-up, unnegated Jinzo on either side, or a face-up Royal Decree.
                TrapsNegated = () => host.Summary(0).Monsters.Concat(host.Summary(1).Monsters)
                                         .Any(m => m.FaceUp && !m.Negated && LineTally.Is(m.Code, new[] { CardId.Jinzo })) ||
                                     host.Summary(0).SpellCodes.Concat(host.Summary(1).SpellCodes)
                                         .Any(s => s.FaceUp && LineTally.Is(s.Code, new[] { CardId.RoyalDecree })),
                // Our face-up Jinzos next to our face-up Cyber Dragon, and our graveyard's Jinzos (the doomed-Jinzo fuse).
                OurJinzos = () =>
                {
                    var ours = host.Summary(0);
                    bool cyber = ours.Monsters.Any(m => m.FaceUp && LineTally.Is(m.Code, new[] { CardId.CyberDragon }));
                    return (cyber ? ours.Monsters.Count(m => m.FaceUp && LineTally.Is(m.Code, new[] { CardId.Jinzo })) : 0,
                            ours.GraveCodes.Count(c => LineTally.Is(c, new[] { CardId.Jinzo })));
                },
                // Our banished Bestiaris and their Bottomless Trap Holes in the graveyard (line.bestiari-bottomlessed).
                BestiariBottomless = () => (host.BanishedCodes(0).Count(c => LineTally.Is(c, new[] { CardId.GladiatorBeastBestiari })),
                                            host.Summary(1).GraveCodes.Count(c => LineTally.Is(c, new[] { CardId.BottomlessTrapHole }))),
                // Our Mist Wurms in the Extra Deck, and the line's win (line.mist-wurm-without-win).
                MistWurmsInExtra = () => host.ExtraDeckCodes(0).Count(c => LineTally.Is(c, new[] { CardId.MistWurm })),
                LineWon = () => host.Result is { Winner: 0 },
                // A DARK monster in our hand (Allure of Darkness banishes one instead of the whole hand).
                DarkInHand = () => host.Summary(0).HandCodes.Any(c => (SearchHost.Type(c) & 0x1) != 0 && (SearchHost.Attribute(c) & 0x20) != 0),
                // Our other face-up attack-position monsters, while the Battle Phase is still to come or under way (#135).
                OtherAttackers = code =>
                {
                    if (host.Turn != SearchTurn || _view.FirstTurnOfDuel ||
                        host.Phase is not ((int)OmegaBotWrapper.Enum.DuelPhase.Main1 or (int)OmegaBotWrapper.Enum.DuelPhase.BattleStart or
                            (int)OmegaBotWrapper.Enum.DuelPhase.BattleStep or (int)OmegaBotWrapper.Enum.DuelPhase.Battle))
                        return 0;
                    var attackers = host.Summary(0).Monsters.Where(m => m.FaceUp && m.AttackPosition).ToList();
                    int self = attackers.FindIndex(m => m.Code == code);
                    return Math.Max(0, attackers.Count - (self >= 0 ? 1 : 0));
                },
            };
            penalty += tally.Start;
            Cost("Brain rules our turn already broke", tally.Start);
            penalty -= tally.StartBonus;
            Cost("Backrow removal before the big play", -tally.StartBonus);
            tally.Charged = Cost;
            tally.GorzIsEarly = () => host.TurnPlayer == 1 && host.BattlingCards(0).Opponent is { } attacker && SearchMoveRules.GorzWaits(host, attacker);
            Action<string>? note = trace != null ? trace.Add : null;
            // Our big threats' attacks: what each won, and the chances their set cards stop it. The sum of what the wipe traps would have
            // stopped, and the most one single-card stopper would have.
            (SideSummary Ours, SideSummary Theirs, int Sets, bool TrapsOff)? threatAttack = null;
            double readAtAttack = 1; // the Mirror Force read as the last attack was declared
            double wipeStopped = 0, wipeChance = 0, singleStopped = 0;
            bool summonedIntoTraps = false; // we summoned while their traps still worked (WinChance)
            void SettleThreatAttack()
            {
                if (threatAttack is not { } before)
                    return;
                threatAttack = null;
                // The attacker was destroyed by this attack: they got it without the card, which they'd keep.
                if (host.DestroyedAttacker != 0)
                    return;
                double gain =_evaluator.AttackGain(before.Ours, before.Theirs, host.Summary(0), host.Summary(1));
                if (gain <= 0)
                    return;
                var stops = _evaluator.AttackStopChances(before.Theirs, before.Sets, before.TrapsOff, summonedIntoTraps, readAtAttack,
                    MirrorForceFear, TorrentialFear, SingleRemovalFear);
                wipeStopped += stops.Wipe * gain;
                wipeChance = Math.Max(wipeChance, stops.Wipe);
                singleStopped = Math.Max(singleStopped, stops.Single * gain);
            }
            void NoteThreatAttack(Prompt p, byte[] packet)
            {
                if (!rootReached || p.Player != 0 || host.Turn != SearchTurn || host.TurnPlayer != 0 || packet.Length < 4 ||
                    p.Data is not BattleCmdData battle || BitConverter.ToUInt16(packet, 0) != (ushort)BattleAction.Attack)
                    return;
                var attacker = SearchActions.AttackerFor(battle, BitConverter.ToUInt16(packet, 2));
                var (o, t) = (host.Summary(0), host.Summary(1));
                int power = o.Monsters.Where(m => m.FaceUp && LineTally.Is(attacker.ID, new[] { m.Code })).Select(m => m.Attack).DefaultIfEmpty(attacker.Attack).Max();
                // A big threat's attack: their unknown sets could stop it. Any attack: a card we know that stops it will (user,
                // 2026-12-08: the lines never fire it, so what the attack won is taken back).
                bool big = LineTally.IsBigPlay(attacker.ID, power, _evaluator.StrongMonsterAttack);
                if (attacker.ActionIndex != null && (big || _evaluator.KnownAttackStopper(t)))
                    threatAttack = (o, t, big ? Math.Max(tally.FearedSets, BoardEvaluator.UnknownSetsIn(t)) : 0, BoardEvaluator.TrapsNegatedIn(o, t));
            }
            void NoteOurMainMove(Prompt p, byte[] packet, List<Option>? knownOptions = null)
            {
                NoteThreatAttack(p, packet);
                if (trace != null && p.Player == 0 && p.Data is IdleCmdData or SelectChainData or SelectEffectYnData or SelectPositionData &&
                    OptionsFor(p, host.TurnPlayer == 0, rng, host, setWindowChosen, positionWindowPhase == host.Turn * 0x10000 + host.Phase, brain: brain, setPlanDone: PlanDone()) is { Count: > 0 } traceOptions &&
                    MatchOption(traceOptions, packet, p.State) is { MandatoryReason: { } reason } required)
                    trace.Add($"  mandatory action: {required.Label} ({reason})");
                if (rootReached && p.Player == 0 && host.Turn == SearchTurn)
                {
                    if (p.Data is IdleCmdData && !host.SearchNormalSummonOrSetUsed &&
                        !(TurnNotReplayed && SearchTurn == RootTurn && _view.NormalSummonUsed) &&
                        knownOptions?.Any(option => option.Packet.Length >= 2 &&
                            BitConverter.ToUInt16(option.Packet, 0) is (ushort)MainAction.Summon or (ushort)MainAction.SetMonster) == true &&
                        host.CountIn(1, SearchPosition.LocMZone) == 0)
                        tally.NoteNormalSummonOrSetOpportunity();
                    penalty += tally.OnOurAnswer(p, packet, note);
                }
                else if (rootReached && p.Player == 0 && host.TurnPlayer != 0 && p.Data is SelectChainData theirTurnChain)
                    penalty += tally.OnTheirTurnChain(theirTurnChain, packet, host.EventlessWindow, host.Attacking,
                        (loc, seq) => host.Doomed(0, loc, seq) || loc == (byte)CardLocation.SpellZone &&
                            _evaluator.BackrowDoomRule?.Invoke(false, (DuelPhase)host.Phase, host.Summary(0)) == true, host.Phase,
                        () => host.CountIn(0, SearchPosition.LocMZone) + host.CountIn(0, SearchPosition.LocSZone),
                        () => host.Summary(0).HandCodes, note);
                else if (rootReached && p.Player == 0 && host.TurnPlayer != 0 && p.Data is SelectEffectYnData asked && packet is [1, ..])
                    penalty += tally.OnGorz(asked.EffectCard.ID, note);
                if (rootReached && p.Player == 0 && p.Data is SelectCardData destroyPick)
                    penalty += tally.OnOurPick(destroyPick, packet, note);
            }

            // Overexposure along the line: Torrential at each of our summons, Mirror Force at each of our attacks
            // (the worst point of each: they spring it then, with what baiting it was worth there), Heavy Storm on our
            // sets as the turn ends. A cost is negative when we threaten lethal and the trap they must spend costs
            // them more than it takes (BoardEvaluator.Floor); a line that never met one counts 0.
            Exposure torrentialAt = default, mirrorAt = default, spotAt = default, icarusAt = default;
            double heavyExposure = 0;
            // The same peaks without monsters of theirs we control (C1): used when those all went back (or died) by
            // the end of our turn, i.e. borrowed ones (Brain Control). One still ours as the turn ends (Goyo's)
            // counts.
            Exposure ownTorrential = default, ownMirror = default, ownSpot = default, ownIcarus = default;
            bool sawForeign = false;
            SideSummary Own(SideSummary o)
            {
                if (o.Foreign == 0)
                    return o;
                sawForeign = true;
                return host.Summary(0, excludeForeign: true);
            }
            // Single-card removal and Icarus Attack: at our summons, our attacks and as our turn ends (they can use them any time).
            // Every point of our turn the exposures were read at, to read them again without the monsters our End Phase
            // destroys (Returner's Jinzo): a trap taking one of those costs us nothing.
            var exposed = new List<(char Kind, SideSummary Ours, SideSummary Owned, SideSummary Theirs, double Read)>();
            (int[] Monsters, int[] Hand)? beforeEndPhase = null;
            // At our last Main / Battle Phase choice: End Phase effects may resolve before any End Phase prompt.
            void NoteBeforeEndPhase(Prompt p)
            {
                if (host.Turn == SearchTurn && p.Player == 0 && p.Data is (IdleCmdData or BattleCmdData))
                {
                    var o = host.Summary(0);
                    beforeEndPhase = (o.Monsters.Select(m => m.Code).ToArray(), o.HandCodes.ToArray());
                }
            }
            // Our monsters our own End Phase took, not back in our hand (codes, one per copy).
            List<int> EndPhaseLosses(SideSummary after)
            {
                var gone = new List<int>();
                if (beforeEndPhase is not { } before)
                    return gone;
                gone.AddRange(before.Monsters);
                foreach (var m in after.Monsters)
                    gone.Remove(m.Code);
                var hand = after.HandCodes.ToList();
                foreach (int code in before.Hand)
                    hand.Remove(code);
                foreach (int code in hand)
                    gone.Remove(code);
                return gone;
            }
            static SideSummary Without(SideSummary side, List<int> codes)
            {
                var left = codes.ToList();
                var monsters = side.Monsters.Where(m => !left.Remove(m.Code)).ToList();
                return monsters.Count == side.Monsters.Count ? side : side with { Monsters = monsters };
            }
            // Their side with the unknown sets our play was made into: clearing one only after our summons doesn't make the play safer
            // (user, 2026-12-03: "there's no reason to ever sequence it like that").
            SideSummary Feared(SideSummary t)
            {
                int missing = tally.FearedSets - BoardEvaluator.UnknownSetsIn(t);
                return missing <= 0 ? t : t with { SpellCodes = t.SpellCodes.Concat(Enumerable.Repeat((SearchView.InertCard, false), missing)).ToList() };
            }
            void NoteLesser(SideSummary o, SideSummary t, bool attacking = false, SideSummary? owned = null)
            {
                t = Feared(t);
                var own = owned ?? Own(o);
                exposed.Add((attacking ? 'A' : 'L', o, own, t, 1));
                spotAt.Note(_evaluator.SpotExposure(o, t, out var bait, attacking: attacking), bait, attacking);
                icarusAt.Note(_evaluator.IcarusExposure(o, t, out bait), bait, attacking);
                ownSpot.Note(_evaluator.SpotExposure(own, t, out bait, attacking: attacking), bait, attacking);
                ownIcarus.Note(_evaluator.IcarusExposure(own, t, out bait), bait, attacking);
            }
            int ourMonsters = -1, ourSpells = -1, drawsAtRoot = 0;
            int OurCards() => host.Summary(0).HandCodes.Count(code => code != SearchView.InertCard) +
                host.CountIn(0, SearchPosition.LocMZone) + host.CountIn(0, SearchPosition.LocSZone);
            int ourCardsAtRoot = -1; // a won line's cards spent
            bool? openingSetAvailable = null;
            var main2Codes = new List<int>(_view.Main2Summoned); // our Main Phase 2 summons (the real turn's, then the line's)
            IReadOnlyCollection<int> activatedInTurn = Array.Empty<int>(); // as our turn ended: the cards we activated in it
            bool lylaEffectUsed = false; // as our turn ended: Lyla's Main Phase destroy used in it (the line's, or the real turn's before a direct rebuild)
            bool LylaEffectUsedInOurTurn() =>
                host.ActivatedInMainPhase(0, SearchTurn).Any(code => SearchHost.Is(code, LylaLightswornSorceress) || SearchHost.Is(code, LylaLightswornSorceressPreErrata)) ||
                TurnNotReplayed && _view.LylaEffectUsed;
            List<int>? lastOwnCodes = null;
            bool galeGone = false; // Blackwing - Gale the Whirlwind left our field in Main Phase 2 (a Synchro Summon's material)
            // Our activations in our turn: the line's (the engine's record), and before a direct rebuild the real turn's (the view's).
            IReadOnlyCollection<int> ActivatedInOurTurn() =>
                host.ActivatedInTurn(0, SearchTurn).Concat(TurnNotReplayed ? _view.ActivatedThisTurn : Enumerable.Empty<int>()).ToHashSet();
            double mirrorRead = 1; // the line's own Mirror Force read (BoardEvaluator.MirrorReadResidual)
            // The last attack's board as declared; its trap exposures are noted once the attack is over.
            (SideSummary Ours, SideSummary Owned, SideSummary Theirs, double Read, int Declarations)? attackExposure = null;
            void SettleAttackExposure()
            {
                if (attackExposure is not { } at)
                    return;
                attackExposure = null;
                var (o, owned) = (at.Ours, at.Owned);
                // An attacker the attack itself destroyed (a set Ryko, a stronger monster) isn't also lost to their traps:
                // they wouldn't spend one on it.
                if (host.AttackDeclarations > at.Declarations && host.DestroyedAttacker is var lost and not 0)
                    (o, owned) = (Without(o, new() { lost }), Without(owned, new() { lost }));
                exposed.Add(('M', o, owned, at.Theirs, at.Read));
                mirrorAt.Note(_evaluator.MirrorExposure(o, at.Theirs, at.Read, out var bait), bait, true);
                ownMirror.Note(_evaluator.MirrorExposure(owned, at.Theirs, at.Read, out bait), bait, true);
                NoteLesser(o, at.Theirs, attacking: true, owned);
            }
            void NoteMirror()
            {
                if (!rootReached || host.Turn != SearchTurn)
                    return;
                var (o, t) = (host.Summary(0), Feared(host.Summary(1)));
                SettleAttackExposure();
                readAtAttack = mirrorRead;
                attackExposure = (o, Own(o), t, mirrorRead, host.AttackDeclarations);
                // Their unknown sets stay down in the line (they're inert): an attack worth a Mirror Force for them lowers the chance for the
                // line's later attacks, as the brain's read does between real attacks (StapleEvidence).
                var attackers = o.Monsters.Where(m => m.FaceUp && m.AttackPosition).ToList();
                if (attackers.Count >= 2 || attackers.Any(m => m.Attack >= _evaluator.StrongMonsterAttack))
                    mirrorRead *= _evaluator.MirrorReadResidual;
            }
            void NoteSummons()
            {
                // Our monsters that turned up in our Main Phase 2: out of our clock (SearchView.Main2Summoned).
                if (host.Turn == SearchTurn)
                {
                    if (rootReached && host.TurnPlayer == 0)
                        penalty += tally.OnPlayEvents(host.SummonsAndBackrowClears, host.Turn, BoardEvaluator.UnknownSetsIn(host.Summary(1)), () => host.Summary(0), _evaluator.StrongMonsterAttack, note);
                    var codesNow = host.MonsterCodes(0); // not the whole side summary (its hand, graveyard and deck reads): line-time audit
                    // Track post-battle additions using the real phase, including rebuilt Main Phase 2 positions.
                    // The duel's first turn counts too because it has no Battle Phase.
                    if ((MoveRules.RealPhase(host) == (int)DuelPhase.Main2 || _view.FirstTurnOfDuel && host.Phase == (int)DuelPhase.Main1) && lastOwnCodes != null)
                    {
                        var before = lastOwnCodes.ToList();
                        var arrived = codesNow.Where(c => !before.Remove(c)).ToList(); // before now holds what left the field
                        // A Synchro Summoned with Blackwing - Gale the Whirlwind as material keeps our monsters safe from their turn: no Main Phase 2
                        // penalty (user, 2026-12-09, comments 65 and 69).
                        // The materials leave the field in an earlier step than the Synchro arrives: the flag lives across steps.
                        galeGone |= before.Any(c => SearchHost.Is(c, BlackwingGaleTheWhirlwind));
                        bool IsSynchro(int c) => SearchHost.Cards.Get(c) is { } r && (r.Type & 0x2000) != 0;
                        var galeSynchros = galeGone ? arrived.Where(IsSynchro).ToList() : new List<int>();
                        foreach (int c in galeSynchros)
                            tally.NoteGaleSynchro(c);
                        if (galeSynchros.Count > 0)
                            galeGone = false;
                        main2Codes.AddRange(arrived.Where(c => !galeSynchros.Remove(c)));
                    }
                    lastOwnCodes = codesNow;
                }
                int now = host.CountIn(0, SearchPosition.LocMZone);
                if (ourMonsters >= 0 && now > ourMonsters)
                {
                    var (o, t) = (host.Summary(0), Feared(host.Summary(1)));
                    exposed.Add(('T', o, Own(o), t, 1));
                    if (host.Turn == SearchTurn && !BoardEvaluator.TrapsNegatedIn(o, t))
                        summonedIntoTraps = true;
                    torrentialAt.Note(_evaluator.TorrentialExposure(o, t, out var bait), bait, true);
                    ownTorrential.Note(_evaluator.TorrentialExposure(Own(o), t, out bait), bait, true);
                    NoteLesser(o, t);
                }
                ourMonsters = now;
                // A card set or placed in our spell/trap zone: single removal and Icarus Attack see the board as it is now.
                int spellsNow = host.CountIn(0, SearchPosition.LocSZone);
                if (ourSpells >= 0 && spellsNow > ourSpells)
                    NoteLesser(host.Summary(0), host.Summary(1));
                ourSpells = spellsNow;
            }

            void Undo()
            {
                foreach (var step in path)
                    lock (step.Node.Lock)
                    {
                        step.Node.Visits--;
                        step.Node.Weight--;
                        step.Node.Total -= step.VirtualLoss;
                        step.Node.SumSq -= step.VirtualLoss * step.VirtualLoss;
                    }
            }

            var cursor = FromTurnStart is { } fromStart ? new TurnReplay.Cursor(fromStart)
            {
                IsRoot = (p, h) => IsRootPrompt(p, h, RootKey, rng),
                RootMismatch = (p, h) => p.State != _rootState ? $"state {p.State}, the root's {_rootState}"
                    : $"the line's key {DecisionKey.Of(_rootState, h.Summary(0), h.Summary(1), ReplayOptionKeys(p, h, rng))} vs the root's {RootKey}",
            } : null;
            (int Attack, int Links, HashSet<string> Options)? attackResponse = null;
            Prompt? prompt;
            // Omega's chain window after a chain resolved in our turn (the engine goes straight to the Main Phase prompt): the root's
            // "pass" answers nothing in the engine; the same Main Phase prompt is then played again, past the window.
            Prompt? heldPrompt = null;
            bool chainWindowPassed = false;
            bool icarusCouldFire = false;
            try
            {
                while ((prompt = heldPrompt ?? host.NextPrompt(StopTurn, ct)) != null)
                {
                    heldPrompt = null;
                    prompts++;
                    if (commandMoves >= 0 && pastTreeMoves < 0 && stepMoves.Count > 0 && stepMoves.Count == commandSteps)
                        pastTreeMoves = commandMoves; // the last Main / Battle command was answered outside the tree
                    (commandMoves, commandSteps) = prompt.State is BotState.SelectIdleCmd or BotState.SelectBattleCmd
                        ? (host.CardMoves.Count, stepMoves.Count) : (-1, 0);
                    host.TheirSetCardsStayDown = rootReached && _evaluator.PricesTheirSetCards;
                    if (trace != null && prompt.Player == 0)
                    {
                        var strategicState = State == TagRules.BotStrategicState.Desperate
                            ? State : AssessThreats(host, host.Summary(0), host.Summary(1)).State;
                        trace.Add($"  strategic state: {TagRules.DescribeStrategicState(strategicState, lastTracedStrategicState)} at {prompt.State}");
                        lastTracedStrategicState = strategicState;
                    }
                    progress.Record(host.Turn, host.Phase, prompt, prompts);
                    if (rootReached)
                    {
                        NoteBeforeEndPhase(prompt);
                        if (!icarusCouldFire && IcarusActivationIndex(prompt, host) >= 0)
                            icarusCouldFire = true;
                    }
                    if (prompt.Player == 0 && prompt.Data is IdleCmdData or BattleCmdData || host.Turn != SearchTurn)
                    {
                        SettleThreatAttack();
                        SettleAttackExposure();
                    }
                    if (_view.FirstTurnOfDuel && host.Turn == SearchTurn && host.TurnPlayer == 0 &&
                        prompt.Player == 0 && prompt.Data is IdleCmdData opening && !host.SearchNormalSummonOrSetUsed)
                    {
                        var candidates = (opening.MonsterSetableCards ?? Array.Empty<DynamicCard>())
                            .Where(card => card.ActionIndex is { Length: > (int)MainAction.SetMonster } &&
                                !CardRuleRegistry.NeverSets(card) && _evaluator.BenefitsFromBeingSet(card.ID) &&
                                (MayChoose?.Invoke(card.ID, MainAction.SetMonster) ?? true)).ToList();
                        openingSetAvailable = false;
                        if (candidates.Count > 0)
                        {
                            var rules = MoveRules.ForMain(prompt, opening, true, host, setWindowChosen);
                            var blocked = brain?.BlockedIdleMoves(prompt, opening);
                            openingSetAvailable = candidates.Any(card => rules.Allowed(card.ID, MainAction.SetMonster) &&
                                blocked?.Contains((MainAction.SetMonster, card.ActionIndex[(int)MainAction.SetMonster])) != true);
                        }
                    }
                    // Chance (a coin, a die, a random selection) during our turn, while the line is still in the tree: what came
                    // up couldn't be known, so the decision after it is re-planned (marked on the node it happened under).
                    if (host.RandomEvents != randomSeen)
                    {
                        randomSeen = host.RandomEvents;
                        if (rootReached && inTree && host.Turn == SearchTurn)
                            MarkOpen(node, 2);
                    }
                    // A line that never ends (an engine prompt loop) mustn't hang the search: abandoned as failed.
                    if (prompts > MaxPromptsPerLine)
                    {
                        Undo();
                        return "line stopped: over 3000 prompts (a loop)";
                    }
                    if (host.Turn != lastTurn && lastTurn == SearchTurn && rootReached && turnEnd == null)
                    {
                        turnEnd = (host.Summary(0), host.Summary(1), attacked); // our turn just ended: the board their backrow would have hit
                        ownedAtTurnEnd = host.Summary(0, excludeForeign: true);
                        activatedInTurn = ActivatedInOurTurn();
                        lylaEffectUsed = LylaEffectUsedInOurTurn();
                        heavyExposure = _evaluator.HeavyExposure(turnEnd.Value.Ours, turnEnd.Value.Theirs);
                        NoteLesser(turnEnd.Value.Ours, turnEnd.Value.Theirs);
                        penalty += tally.OnOurTurnEnd(turnEnd.Value.Ours, turnEnd.Value.Theirs, host.OurAttackDeclaredOnTurn == SearchTurn, note);
                    }
                    if (host.Turn != lastTurn)
                    {
                        lastTurn = host.Turn;
                        line.IdleActions[0] = line.IdleActions[1] = 0;
                    }
                    if (prompt.Attempts > 0)
                    {
                        // The engine rejected our answer: fall back to its safe answers in turn.
                        int fallback = prompt.Attempts - 1;
                        if (fallback >= prompt.Fallbacks.Count)
                        {
                            Undo();
                            return rootReached ? $"no valid answer to {prompt.State}" : $"position: no valid answer to {prompt.State} before our decision";
                        }
                        host.Respond(prompt, prompt.Fallbacks[fallback]);
                        continue;
                    }

                    // From the turn's start: the real turn replayed (both sides) until the decision; a line that leaves the real game is dropped.
                    if (cursor != null && !rootReached)
                    {
                        var (replayed, reachedRoot, miss) = cursor.Step(prompt, host, rng);
                        if (miss != null)
                        {
                            Undo();
                            // DuelSim replay-check --trace: the missed line's play-by-play.
                            if (trace != null && CollectReplayMisses && MissTraces.Count < 2)
                                MissTraces.Add(string.Join(Environment.NewLine, trace));
                            return ReplayMiss(FromTurnStart!.BuiltAtDecision
                                ? $"built at checkpoint {FromTurnStart.StartedAt + 1}, at checkpoint {FromTurnStart.StartedAt + cursor.Next + 1}: {miss}"
                                : $"from the turn's start, checkpoint {cursor.Next + 1}: {miss}");
                        }
                        if (!reachedRoot)
                        {
                            Answer(host, prompt, replayed!);
                            continue;
                        }
                        if (ProbeRootOnly)
                        {
                            // The cursor already checked the board and moves,
                            // including the root's extra and missing options used by ProbeAndAdjust.
                            Interlocked.Increment(ref _probeArrivals);
                            return null;
                        }
                        if (prompt.Data is BattleCmdData recordedBattle)
                            prompt.Data = RecordedBattleOptions(recordedBattle);
                        rootReached = true;
                        NoteRootChain(host);
                        if (prompt.Data is SelectChainData attackChain && host.Attacking && !host.InDamageStep &&
                            FromTurnStart is { } replayAtAttack && replayAtAttack.Checkpoints[^1].View.AttackInProgress != null)
                            attackResponse = (host.AttackDeclarations, host.ChainLinksStarted,
                                SearchActions.ChainOptionKeys(attackChain).ToHashSet());
                        ourMonsters = host.CountIn(0, SearchPosition.LocMZone);
                        ourSpells = host.CountIn(0, SearchPosition.LocSZone);
                        drawsAtRoot = host.OurCardsDrawn;
                        host.HideUnseenDeckReveals();
                        ourCardsAtRoot = OurCards();
                        tally.AtRoot(host.Summary(0), host.SummonsAndBackrowClears.Count, BoardEvaluator.UnknownSetsIn(host.Summary(1)), host.TheirCostReturns.Count);
                        (setWindowChosen, setPlanChosen) = (StartInSetWindow, StartSetPlanDone);
                        CaptureLineStart(host);
                        long at = Stopwatch.GetTimestamp();
                        SearchTimings.Add(ref SearchTimings.ToRoot, at - phaseStart);
                        phaseStart = at;
                    }

                    // A repeated offer in the same chain window keeps the root's pass.
                    if (rootKey == "pass" && attackResponse is { } passed &&
                        host.Attacking && !host.InDamageStep && host.AttackDeclarations == passed.Attack &&
                        host.ChainLinksStarted == passed.Links && prompt.Player == 0 &&
                        prompt.Data is SelectChainData { Forced: false } repeated &&
                        passed.Options.IsSupersetOf(SearchActions.ChainOptionKeys(repeated)))
                    {
                        Answer(host, prompt, BitConverter.GetBytes(-1));
                        continue;
                    }

                    bool ours = prompt.Player == 0 && (host.Turn == SearchTurn || host.Turn == RootTurn);
                    if (ours && rootReached)
                        NoteSummons();
                    if (ours && !rootReached)
                    {
                        if (autoBattle && prompt.State == BotState.SelectIdleCmd)
                        {
                            // The real decision is in the Battle Phase: the rebuilt turn goes straight there.
                            autoBattle = false;
                            if (((IdleCmdData)prompt.Data).CanBattlePhase)
                            {
                                Answer(host, prompt, SearchActions.Packet((int)MainAction.ToBattlePhase, 0));
                                continue;
                            }
                        }
                        if (Replay is { } replay)
                        {
                            // Mid-chain: from the last searched decision, the real game's answers in order, then the chain window.
                            if (!anchorReached && prompt.State == replay.AnchorState)
                            {
                                anchorReached = true;
                                CheckPosition(host);
                            }
                            if (anchorReached)
                            {
                                if (replayNext < replay.Ours.Count)
                                {
                                    var step = replay.Ours[replayNext];
                                    if (SameKind(prompt.State, step.State) && ReplayKeys.Packet(prompt.Data, step) is { } replayed)
                                    {
                                        // This anchor is rebuilt with Omega's live zones. Replay the attack it
                                        // executed, even if the recorded packet named another attacker.
                                        if (prompt.Data is BattleCmdData battle && step.Key.StartsWith("attack:", StringComparison.Ordinal) &&
                                            SearchActions.FirstAttacker(battle) is { ID: > 0 } attacker)
                                            replayed = SearchActions.Packet((int)BattleAction.Attack, attacker.ActionIndex![(int)BattleAction.Attack]);
                                        replayNext++;
                                        Answer(host, prompt, replayed);
                                        continue;
                                    }
                                    // A pick Omega asked one card at a time (select / unselect) and the engine all
                                    // at once (a sum: Machina Fortress's discard): the run of one-card answers as
                                    // the sum's cards.
                                    if (prompt.Data is SelectSumData sum && step.State == BotState.SelectUnselectCard &&
                                        ReplayKeys.SumPacket(sum, replay.Ours.Skip(replayNext).ToList(), out int sumSteps) is { } summed)
                                    {
                                        replayNext += sumSteps;
                                        Answer(host, prompt, summed);
                                        continue;
                                    }
                                    // A prompt the real game never showed us (an optional one): declined, and the replay goes on.
                                    if (!SameKind(prompt.State, step.State) && Passive(prompt) is { } declined && extraPrompts++ < 8)
                                    {
                                        Answer(host, prompt, declined);
                                        continue;
                                    }
                                    Undo();
                                    return ReplayMiss($"step {replayNext + 1} ({step.Label}, {step.State}) not on offer at {prompt.State}");
                                }
                                if (!IsRootPrompt(prompt, host, replay.TargetKey, rng))
                                {
                                    if (Passive(prompt) is { } skip && extraPrompts++ < 8)
                                    {
                                        Answer(host, prompt, skip);
                                        continue;
                                    }
                                    Undo();
                                    if (trace != null && CollectReplayMisses && MissTraces.Count < 2)
                                        MissTraces.Add(string.Join(Environment.NewLine, trace));
                                    return ReplayMiss($"reached {prompt.State} [{DecisionKey.Of(prompt.State, host.Summary(0), host.Summary(1), ReplayOptionKeys(prompt, host, rng))}], " +
                                                      $"not the window [{replay.TargetKey}]");
                                }
                                rootReached = true;
                                ourMonsters = host.CountIn(0, SearchPosition.LocMZone);
                                ourSpells = host.CountIn(0, SearchPosition.LocSZone);
                                drawsAtRoot = host.OurCardsDrawn;
                                host.HideUnseenDeckReveals();
                                ourCardsAtRoot = OurCards();
                                tally.AtRoot(host.Summary(0), host.SummonsAndBackrowClears.Count, BoardEvaluator.UnknownSetsIn(host.Summary(1)), host.TheirCostReturns.Count);
                                (setWindowChosen, setPlanChosen) = (StartInSetWindow, StartSetPlanDone);
                                CaptureLineStart(host);
                                long reachedAt = Stopwatch.GetTimestamp();
                                SearchTimings.Add(ref SearchTimings.ToRoot, reachedAt - phaseStart);
                                phaseStart = reachedAt;
                            }
                        }
                        else if (SameRootState(prompt.State))
                        {
                            rootReached = true;
                            ourMonsters = host.CountIn(0, SearchPosition.LocMZone);
                            ourSpells = host.CountIn(0, SearchPosition.LocSZone);
                            drawsAtRoot = host.OurCardsDrawn;
                            host.HideUnseenDeckReveals();
                            ourCardsAtRoot = OurCards();
                            tally.AtRoot(host.Summary(0), host.SummonsAndBackrowClears.Count, BoardEvaluator.UnknownSetsIn(host.Summary(1)), host.TheirCostReturns.Count);
                            (setWindowChosen, setPlanChosen) = (StartInSetWindow, StartSetPlanDone);
                            CaptureLineStart(host);
                            CheckPosition(host);
                            long now = Stopwatch.GetTimestamp();
                            SearchTimings.Add(ref SearchTimings.ToRoot, now - phaseStart);
                            phaseStart = now;
                        }
                    }
                    // ...and their pick for it takes what it really targeted.
                    if (!rootReached && Replay is { } targetReplay && prompt.Player == 1 && pendingTargets >= 0 &&
                        ReplayKeys.TheirTargets(prompt.Data, targetReplay.Theirs[pendingTargets]) is { } targeted)
                    {
                        pendingTargets = -1;
                        Answer(host, prompt, targeted);
                        continue;
                    }
                    // A reveal can leave its target or cost out of the older record.
                    // The recorded destination identifies a revival or a discard when one card fits.
                    if (!rootReached && Replay is { } pickReplay && prompt.Player == 1 &&
                        prompt.Data is SelectCardData { Minimum: 1, Maximum: 1, SelectableCards: { Length: > 0 } pickedCards })
                    {
                        var enemy = host.Summary(1);
                        bool revive = pickedCards.All(card => card.CurrentCoordinates is { Controller: 0, Location: (byte)CardLocation.Grave });
                        bool discard = pickedCards.All(card => card.CurrentCoordinates is { Controller: 0, Location: (byte)CardLocation.Hand });
                        if (revive || discard)
                        {
                            var expected = revive ? DecisionKey.EnemyFaceUpCodes(pickReplay.TargetKey) : DecisionKey.EnemyGraveCodes(pickReplay.TargetKey);
                            var alreadyThere = revive ? enemy.Monsters.Where(c => c.FaceUp).Select(c => c.Code) : enemy.GraveCodes;
                            var present = alreadyThere.Select(DecisionKey.Canon).ToList();
                            var missing = expected.Where(code => !present.Remove(code)).ToHashSet();
                            var targets = pickedCards.Select((card, index) => (Code: DecisionKey.Canon(card.ID), Index: index))
                                .Where(card => missing.Contains(card.Code)).ToList();
                            if (targets.Count > 0 && targets.All(card => card.Code == targets[0].Code))
                            {
                                Answer(host, prompt, new[] { (byte)1, (byte)targets[0].Index });
                                continue;
                            }
                        }
                    }
                    // ...and their other picks among our cards take what really left (a discard from our hand, a card of ours removed).
                    if (!rootReached && Replay is { } outcomeReplay && prompt.Player == 1 && ReplayKeys.TheirPickFromOutcome(prompt.Data, outcomeReplay) is { } outcomePick)
                    {
                        Answer(host, prompt, outcomePick);
                        continue;
                    }
                    // Mid-chain replay: their cards we saw come into play are played where the real game played them.
                    if (!rootReached && Replay is { } theirReplay && prompt.Player == 1 && prompt.Data is SelectChainData theirChain)
                    {
                        byte[]? revealed = null;
                        for (int r = 0; r < theirReplay.Theirs.Count && revealed == null; r++)
                            if ((revealsUsed & (1L << r)) == 0 &&
                                theirReplay.Theirs[r].AfterOurAnswers is var after &&
                                (after <= replayNext || after <= theirReplay.Ours.Count &&
                                 theirReplay.Ours.Skip(replayNext).Take(after - replayNext).All(step => step is { State: BotState.SelectChain, Key: "pass" })) &&
                                ReplayKeys.Reveal(theirChain, theirReplay.Theirs[r]) is { } play)
                            {
                                // Some optional priority passes have no equivalent window before the engine's activation.
                                replayNext = Math.Max(replayNext, after);
                                revealsUsed |= 1L << r;
                                revealed = play;
                                pendingTargets = r;
                            }
                        if (revealed != null)
                        {
                            Answer(host, prompt, revealed);
                            continue;
                        }
                    }
                    // The line's set plan: its next set, without branching (the order is random, so it never matters).
                    if (pendingSets.Count > 0 && ours && rootReached && prompt.Data is IdleCmdData && host.Turn == SearchTurn)
                    {
                        var setsOffered = OptionsFor(prompt, true, rng, host, setWindowChosen, positionWindowPhase == host.Turn * 0x10000 + host.Phase, brain: brain);
                        Option? nextSet = null;
                        while (nextSet == null && pendingSets.Count > 0)
                        {
                            string setKey = pendingSets[0];
                            pendingSets.RemoveAt(0);
                            nextSet = setsOffered?.FirstOrDefault(o => o.Key == setKey); // a card no longer settable is skipped
                        }
                        if (nextSet != null)
                        {
                            trace?.Add($"  set plan: {nextSet.Label}");
                            NoteOurMainMove(prompt, nextSet.Packet, setsOffered);
                            Answer(host, prompt, nextSet.Packet);
                            continue;
                        }
                    }
                    // The routine the brain's move started: its next main / battle step while it's on offer (out of the tree: the
                    // routine is the line), else the routine is over and the brain plays on.
                    if (followRoutine && ours && Routine is { } routine && routineNext < routine.Steps.Count &&
                        prompt.State is BotState.SelectIdleCmd or BotState.SelectBattleCmd && routine.Steps[routineNext].State == prompt.State)
                    {
                        var offeredNow = OptionsFor(prompt, true, rng, host, setWindowChosen, positionWindowPhase == host.Turn * 0x10000 + host.Phase, brain: brain, setPlanDone: PlanDone());
                        if (offeredNow != null && routine.Match(routine.Steps[routineNext], offeredNow.Select(o => o.Key).ToList()) is string routineKey)
                        {
                            routineNext++;
                            inTree = false;
                            var packet = offeredNow.First(o => o.Key == routineKey).Packet;
                            if (routineKey.StartsWith("attack:") && prompt.Data is BattleCmdData battle)
                            {
                                attacked = true;
                                NoteMirror();
                                MctsPolicy.NoteAttacker(line, battle, SearchActions.AttackerFor(battle, BitConverter.ToUInt16(packet, 2)));
                            }
                            trace?.Add($"  routine step: {routineKey}");
                            NoteOurMainMove(prompt, packet, offeredNow);
                            Answer(host, prompt, packet);
                            continue;
                        }
                        routineNext = routine.Steps.Count; // a step not on offer: the routine breaks off here
                    }
                    if (rootReached && IcarusReply(prompt, host, rng) is { } icarus)
                    {
                        trace?.Add($"  opponent Icarus Attack: {icarus.Label}");
                        Answer(host, prompt, icarus.Packet);
                        continue;
                    }
                    if (rootReached && MctsPolicy.OpponentTactic(prompt, host, line, _evaluator) is { } tactic)
                    {
                        trace?.Add($"  opponent tactic: {tactic.Reason}");
                        if (tactic.Reason == MctsPolicy.ChariotReason)
                            _tree.ExpectedChariot = true;
                        Answer(host, prompt, tactic.Packet);
                        continue;
                    }
                    if (rootReached && inTree && OptionsFor(prompt, ours, rng, host, setWindowChosen, positionWindowPhase == host.Turn * 0x10000 + host.Phase, brain: brain, setPlanDone: PlanDone())
                            is { Count: > 0 } rawOptions &&
                        (node == _start && _rootState == BotState.SelectChain && prompt.Data is IdleCmdData && !chainWindowPassed
                            ? ChainWindowFromIdle(rawOptions, LiveRootKeys ?? RootOptionKeys())
                            : node == _start && LiveRootKeys != null ? OnlyLive(AsLiveKeys(rawOptions, LiveRootKeys), LiveRootKeys, prompt.State) : rawOptions) is var options &&
                        (node != _start || NoteOffered(node, prompt, LiveRootKeys)) &&
                        (node != _start || !ours || NoteRuleAllowed(options, prompt, host, rng)) &&
                        // The decision itself (nothing answered at the root yet) is recorded even with one answer left.
                        (options.Count > 1 || node == _start && ours && options.Count == 1 || ours && (prompt.Data is IdleCmdData ||
                         prompt.Data is SelectChainData && (node == _start || FromTurnStart != null) ||
                         // A yes/no a rule answers (one answer in the lines) is still the root when it's the live decision: its lines count.
                         node == _start && (prompt.Data is BattleCmdData || YesNoLegalKeys(prompt) != null))))
                    {
                        // One kind of prompt per node: a line meeting another kind of prompt (or the other
                        // player's) at a node that already has answers goes on in a sub-node for that kind ("@"
                        // key, never a move).
                        MctsNode? kindNode = null;
                        string? kindKey = null;
                        lock (node.Lock)
                            if (node != _start && node.Children.Count > 0 && (node.ChildState != prompt.State || node.ChildPlayer != prompt.Player))
                            {
                                kindKey = $"@{prompt.State}/{prompt.Player}";
                                if (!node.Children.TryGetValue(kindKey, out kindNode))
                                {
                                    kindNode = new MctsNode { Label = $"({prompt.State})", Available = 1 };
                                    if (FrozenRoot == null)
                                        node.Children[kindKey] = kindNode;
                                }
                                if (FrozenRoot == null)
                                    node.NoteEdge(kindKey);
                            }
                        if (kindNode != null)
                        {
                            if (FrozenRoot == null)
                                lock (kindNode.Lock)
                                {
                                    kindNode.Visits++;
                                    kindNode.Weight++;
                                }
                            path.Add(new PathStep(kindNode, 0, kindKey));
                            node = kindNode;
                        }
                        if (node == _start && ours)
                            NoteRootMissing(prompt, options, brain);
                        // (Not the chain window the engine shows as the Main Phase prompt: filed under it, the real Main Phase decision that follows
                        // found the window's node, with only chain answers.)
                        bool windowAsIdle = node == _start && _rootState == BotState.SelectChain && prompt.Data is IdleCmdData && !chainWindowPassed;
                        // Our main / battle decisions are filed by board and answers, so a later decision finds them again.
                        if (!windowAsIdle && ours && prompt.State is BotState.SelectIdleCmd or BotState.SelectBattleCmd)
                        {
                            // Match the live idle prompt's legal actions even when search policy leaves
                            // only one move, for example ending the turn after the last set.
                            var legalKeys = prompt.Data is IdleCmdData idle
                                ? SearchActions.IdleOptionKeys(idle)
                                // (The battle command's too, not the rule-filtered moves: without "end" or an attack the rules hold back, the
                                // real decision never matched.)
                                : prompt.Data is BattleCmdData battleCommand ? SearchActions.Battle(battleCommand).Select(o => o.Key)
                                : options.Select(o => o.Key);
                            string decision = DecisionKey.Of(prompt.State, host.Summary(0), host.Summary(1), legalKeys);
                            // A transposition: this board and these answers were reached by another order of moves
                            // this turn. The line carries on in that node, so both orders share what follows (one
                            // position, one score below the meeting point). Each line's own costs (order penalties,
                            // broken holds) stay with the moves it made above it.

                            // The same legal prompt can have different search choices after entering the set window.
                            string strictPosition = decision + "#" + host.Fingerprint() + "#" + (setWindowChosen ? "set" : "") + (PlanDone() ? "plan" : "") + (positionWindowPhase == host.Turn * 0x10000 + host.Phase ? "pos" : "") +
                                // Backrow cleared before or after the first summon: the bonus for "before" comes later in the line.
                                tally.RemovalState;
                            // Only a node at the same depth (the same number of steps into the line): the same board can't be reached
                            // with a different number of moves, and a merge with one further down would make a loop in the tree.
                            if (FrozenRoot != null)
                            {
                            }
                            else if (_tree.FindPosition(strictPosition) is { } same && same != node && same != _start && node != _start && path.Count > 0 &&
                                path[^1].Node == node && lastKey != null && same.Depth == path.Count && same.Origin == _start && !path.Any(s => s.Node == same))
                            {
                                var parent = path.Count >= 2 ? path[^2].Node : _start;
                                bool linked = false;
                                lock (parent.Lock)
                                    if (parent.Children.TryGetValue(lastKey, out var current) && current == node)
                                    {
                                        parent.Children[lastKey] = same;
                                        linked = true;
                                    }
                                if (linked)
                                {
                                    var first = node.LockOrder < same.LockOrder ? node : same;
                                    var second = first == node ? same : node;
                                    lock (first.Lock)
                                        lock (second.Lock)
                                        {
                                            same.Visits += node.Visits;
                                            same.Total += node.Total;
                                            same.Weight += node.Weight;
                                            same.SumSq += node.SumSq;
                                            foreach (var (edge, edgeWeight) in node.EdgeWeights ?? new())
                                                (same.EdgeWeights ??= new())[edge] = same.EdgeWeights.GetValueOrDefault(edge) + edgeWeight;
                                            same.OwnArrivals += node.OwnArrivals;
                                            foreach (var (edge, edgeLines) in node.EdgeLines ?? new())
                                                (same.EdgeLines ??= new())[edge] = same.EdgeLines.GetValueOrDefault(edge) + edgeLines;
                                            same.AddScoreParts(node.ScoreParts, node.ScoredLines, node.LostLines);
                                            same.SharedPosition = true;
                                            (node.ScoredLines, node.LostLines, node.ScoreParts) = (0, 0, null);
                                            // Moved, not copied: a node with more than one parent (merged into
                                            // before) was merged again from the next parent, and its lines counted
                                            // twice each time.
                                            node.Visits = 0;
                                            node.Total = 0;
                                            node.Weight = 0;
                                            node.SumSq = 0;
                                            foreach (var kv in node.Children)
                                                same.Children.TryAdd(kv.Key, kv.Value);
                                        }
                                    path[^1] = new PathStep(same, path[^1].VirtualLoss, path[^1].Key);
                                    node = same;
                                    Interlocked.Increment(ref Transpositions);
                                }
                            }
                            else
                            {
                                if (node.Depth < 0)
                                    node.Depth = path.Count;
                                node.Origin ??= _start;
                                _tree.Register(decision, node);
                                _tree.RegisterPosition(strictPosition, node);
                            }
                        }
                        // From the turn's start, our other decisions (chain windows, picks, yes/no, positions) are
                        // filed too: the next real prompt of the turn continues the search from its node.
                        else if (!windowAsIdle && ours && FromTurnStart != null && FrozenRoot == null)
                        {
                            node.Origin ??= _start;
                            var legalKeys = prompt.Data is SelectChainData chain
                                ? SearchActions.ChainOptionKeys(chain)
                                : YesNoLegalKeys(prompt) ?? options.Select(o => o.Key);
                            _tree.Register(DecisionKey.Of(prompt.State, host.Summary(0), host.Summary(1), legalKeys), node);
                        }
                        // The spell/trap sets on offer are one move here, the set window (SearchActions.SetWindowKey); its set plans below.
                        var spellSets = ours && prompt.Data is IdleCmdData && host.Turn == SearchTurn
                            ? options.Where(o => o.Key.StartsWith(SearchActions.SetSpellPrefix, StringComparison.Ordinal)).ToList()
                            : new List<Option>();
                        var treeOptions = options;
                        if (spellSets.Count > 0)
                        {
                            string? always = spellSets.Select(o => o.MandatoryReason).FirstOrDefault(r => r != null);
                            treeOptions = options.Where(o => !o.Key.StartsWith(SearchActions.SetSpellPrefix, StringComparison.Ordinal))
                                .Append(new Option(SearchActions.SetWindowKey, "go to the set window", spellSets[0].Packet, always)).ToList();
                        }
                        // Our brain's own answer here, once per node: the progressive bias toward the brain's play.
                        if (prompt.Player == 0 && brain != null && !node.PriorAsked)
                        {
                            var packet = brain.Decide(prompt);
                            string? prior = packet == null ? null : MatchKey(options, packet, prompt.State);
                            if (packet is { Length: >= 2 } && spellSets.Count > 0 && BitConverter.ToUInt16(packet, 0) == (ushort)MainAction.SetSpell)
                                prior = SearchActions.SetWindowKey; // the brain's set, whichever card: go to the set window
                            // ...and the moves it held back here: the brain's rules as penalties on the lines that break them.
                            var holds = brain.HoldsFor(options.Concat(treeOptions).Select(o => o.Key).Distinct());
                            Interlocked.Add(ref HoldsMatched, holds.Count);
                            lock (node.Lock)
                                if (!node.PriorAsked)
                                {
                                    (node.PriorKey, node.PriorAsked) = (prior, true);
                                    node.Holds ??= holds;
                                }
                        }
                        var idleNode = node;
                        if (Choose(node, treeOptions, rng, prompt, line, host) is not { } chosenAnswer)
                        {
                            inTree = false; // a frozen line past what the tree knows: the rollout plays on
                            heldPrompt = prompt;
                            continue;
                        }
                        var (child, key, isNew, loss) = chosenAnswer;
                        lastKey = key;
                        path.Add(new PathStep(child, loss, key));
                        stepMoves.Add(host.CardMoves.Count);
                        depth++;
                        if (node == _start)
                        {
                            rootKey = key;
                            followRoutine = Routine is { } r && r.RootKey == key;
                        }
                        if (ours)
                        {
                            (double Cost, string Rule)? held = null;
                            lock (node.Lock)
                                if (node.Holds != null && node.Holds.TryGetValue(key, out var h))
                                    held = h;
                            if (held is { } broken)
                            {
                                penalty += broken.Cost;
                                tally.OnHoldBroken(broken.Rule, broken.Cost);
                                Cost($"Brain rule {broken.Rule}", broken.Cost);
                                Interlocked.Increment(ref HoldsCharged);
                                trace?.Add($"  (against the brain's hold {broken.Rule}: -{broken.Cost:0.#})");
                            }
                        }
                        if (ours && key == SearchActions.SetWindowKey && spellSets.Count > 0 && prompt.Data is IdleCmdData setIdle)
                        {
                            // The set window: one set plan (every spell/trap it sets) picked below it, then played in a random order.
                            setWindowChosen = true;
                            setPlanChosen = true;
                            trace?.Add("  tree move: go to the set window");
                            steps.Add(new PlanStep(prompt.State, key, child.Label));
                            var plans = SetPlans(setIdle, spellSets, Math.Max(1, 5 - host.CountIn(0, SearchPosition.LocSZone)));
                            if (plans.Count == 0) // more always-set cards than free zones: one card at a time
                                plans = spellSets.Select(o => new Option(SearchActions.SetPlanKey(new[] { o.Key }), o.Label, o.Packet)).ToList();
                            Dictionary<string, (double Cost, string Rule)>? idleHolds;
                            lock (idleNode.Lock)
                                idleHolds = idleNode.Holds;
                            // A plan holding a card the brain held back pays for each such card; the others are tried first (Select).
                            var planHolds = new Dictionary<string, (double Cost, string Rule)>();
                            foreach (var plan in plans)
                            {
                                var heldCards = SearchActions.SetPlanCards(plan.Key).Where(k => idleHolds?.ContainsKey(k) == true).Select(k => idleHolds![k]).ToList();
                                if (heldCards.Count > 0)
                                    planHolds[plan.Key] = (heldCards.Sum(h => h.Cost), string.Join(", ", heldCards.Select(h => h.Rule).Distinct()));
                            }
                            lock (child.Lock)
                                child.Holds ??= planHolds;
                            var (planChild, planKey, planNew, planLoss) = Choose(child, plans, rng, prompt, line, host) ?? (new MctsNode(), plans[0].Key, true, 0);
                            lastKey = planKey;
                            path.Add(new PathStep(planChild, planLoss, planKey));
                            stepMoves.Add(host.CardMoves.Count);
                            depth++;
                            var planCards = SearchActions.SetPlanCards(planKey);
                            foreach (var cardKey in planCards)
                                if (idleHolds != null && idleHolds.TryGetValue(cardKey, out var cardHold))
                                {
                                    penalty += cardHold.Cost;
                                    Cost($"Brain rule {cardHold.Rule}", cardHold.Cost);
                                    Interlocked.Increment(ref HoldsCharged);
                                    trace?.Add($"  (against the brain's hold {cardHold.Rule}: -{cardHold.Cost:0.#})");
                                }
                            steps.Add(new PlanStep(prompt.State, planKey, planChild.Label));
                            trace?.Add($"  tree move: {planChild.Label}");
                            pendingSets.Clear();
                            pendingSets.AddRange(planCards.OrderBy(_ => rng.Next()));
                            var firstSet = spellSets.First(o => o.Key == pendingSets[0]);
                            pendingSets.RemoveAt(0);
                            trace?.Add($"  set plan: {firstSet.Label}");
                            node = planChild;
                            inTree = !isNew && !planNew;
                            NoteOurMainMove(prompt, firstSet.Packet, options);
                            Answer(host, prompt, firstSet.Packet);
                            continue;
                        }
                        if (ours && key.StartsWith("attack:"))
                            { attacked = true; NoteMirror(); }
                        var selectedOption = treeOptions.First(o => o.Key == key);
                        if (trace != null && prompt.Player == 0 && prompt.Data is IdleCmdData)
                            trace.Add($"  tree move: {selectedOption.Label}");
                        if (ours && selectedOption.Key.StartsWith("3:", StringComparison.Ordinal))
                            setWindowChosen = true;
                        if (ours && selectedOption.Key.StartsWith("4:", StringComparison.Ordinal))
                            setWindowChosen = true;
                        if (ours && OpensPositionWindow(prompt, selectedOption.Packet, host))
                            positionWindowPhase = host.Turn * 0x10000 + host.Phase;
                        if (key.StartsWith("attack:") && prompt.Data is BattleCmdData attacking)
                        {
                            MctsPolicy.NoteAttacker(line, attacking, SearchActions.AttackerFor(attacking,
                                BitConverter.ToUInt16(selectedOption.Packet, 2)));
                        }
                        // The deck's strong suggestions, for our own choices in our turn.
                        if (ours && Suggestions != null)
                        {
                            steps.Add(new PlanStep(prompt.State, key, child.Label));
                            try
                            {
                                double suggested = Suggestions(steps, steps.Count - 1, options.Select(o => o.Key).ToList(), host.Summary(1));
                                penalty += suggested;
                                Cost("Deck's suggestions", suggested);
                            }
                            catch { /* a suggestion that fails costs nothing */ }
                        }
                        node = child;
                        inTree = !isNew;
                        if (selectedOption.Packet.Length == 0)
                        {
                            // Omega's chain window passed (ChainWindowFromIdle): nothing to answer; the same Main Phase prompt goes on.
                            chainWindowPassed = true;
                            heldPrompt = prompt;
                            continue;
                        }
                        NoteOurMainMove(prompt, selectedOption.Packet, options);
                        Answer(host, prompt, selectedOption.Packet);
                        continue;
                    }
                    // The decision itself had no answer for the tree: the line plays on outside it, so a later prompt's answers are never filed
                    // as this decision's.
                    if (rootReached && node == _start)
                        inTree = false;
                    // Before our decision the rebuilt turn only replays phases the real turn has already had (Draw,
                    // Standby): nobody uses anything optional there, or the position would change before we decide.
                    if (!rootReached && Passive(prompt) is { } pass)
                    {
                        Answer(host, prompt, pass);
                        continue;
                    }
                    if (MoveRules.ForcedSearchPick(prompt, host) is byte gardna)
                    {
                        trace?.Add("  Reinforcement of the Army searches Necro Gardna for Dark Grepher");
                        Answer(host, prompt, new byte[] { 1, gardna });
                        continue;
                    }
                    // Rollout: our side by our own brain (as the bot really would play), theirs by the quick policy.
                    if (prompt.Player == 0 && brain != null && brain.Decide(prompt) is { } brainPacket)
                    {
                        List<Option>? legal = null;
                        // A rollout brain is a proposal, not permission to bypass a hard search rule or phase window.
                        // Let the brain enter the set window when it has declined the other plays.
                        if (prompt.State is BotState.SelectIdleCmd or BotState.SelectBattleCmd or BotState.SelectChain or BotState.SelectPosition &&
                            OptionsFor(prompt, true, rng, host, setWindowChosen, positionWindowPhase == host.Turn * 0x10000 + host.Phase, brain: brain, setPlanDone: PlanDone())
                                is { Count: > 0 } offered)
                        {
                            legal = offered;
                            (var proposed, brainPacket, var refused) = AskAgainIfRefused(brain, prompt, legal, brainPacket);
                            var choice = proposed ?? RolloutFallback(legal);
                            if (trace != null && prompt.Data is IdleCmdData or BattleCmdData)
                                trace.Add($"  {(proposed == null ? "rollout fallback" : "rollout brain")}: {choice.Label}" +
                                          (refused.Count > 0 ? $" (refused first: {string.Join(", ", refused)})" : "") +
                                          (proposed == null ? $" (the brain's answer {Convert.ToHexString(brainPacket ?? Array.Empty<byte>())} isn't among the search's moves: " +
                                                              $"{string.Join(", ", legal.Select(o => $"{o.Label} {Convert.ToHexString(o.Packet)}"))})" : ""));
                            brainPacket = choice.Packet;
                        }
                        if (prompt.Data is IdleCmdData && brainPacket.Length >= 2 &&
                            (BitConverter.ToUInt16(brainPacket, 0) is (ushort)MainAction.SetMonster or (ushort)MainAction.SetSpell))
                            setWindowChosen = true;
                        if (OpensPositionWindow(prompt, brainPacket, host))
                            positionWindowPhase = host.Turn * 0x10000 + host.Phase;
                        if (prompt.Data is BattleCmdData && brainPacket.Length >= 1 && brainPacket[0] == (byte)BattleAction.Attack && host.Turn == SearchTurn)
                            { attacked = true; NoteMirror(); }
                        if (prompt.Data is BattleCmdData battling && brainPacket.Length >= 4 && BitConverter.ToUInt16(brainPacket, 0) == (ushort)BattleAction.Attack)
                            MctsPolicy.NoteAttacker(line, battling, SearchActions.AttackerFor(battling, BitConverter.ToUInt16(brainPacket, 2)));
                        NoteOurMainMove(prompt, brainPacket, legal);
                        Answer(host, prompt, ProtectDestructionPick(host, prompt, brainPacket));
                        continue;
                    }
                    // A pick of theirs in our turn the tree didn't branch on (over 80 cards to pick from): open if it had more than
                    // one genuinely different answer.
                    if (prompt.Player == 1 && rootReached && inTree && host.Turn == SearchTurn && TheirPickCards(prompt) is { } pickFrom)
                        MarkOpen(node, pickFrom);
                    var policyPacket = MctsPolicy.Answer(prompt, rng, line, host, prompt.Player == 0 && _evaluator.MstOwnFutureFusion);
                    List<Option>? policyLegalOptions = null;
                    if (prompt.Player == 0 && prompt.State is BotState.SelectIdleCmd or BotState.SelectBattleCmd or BotState.SelectChain or BotState.SelectPosition &&
                        OptionsFor(prompt, true, rng, host, setWindowChosen, positionWindowPhase == host.Turn * 0x10000 + host.Phase, brain: brain, setPlanDone: PlanDone()) is { Count: > 0 } policyLegal)
                    {
                        policyLegalOptions = policyLegal;
                        var proposed = MatchOption(policyLegal, policyPacket, prompt.State);
                        var choice = proposed ?? RolloutFallback(policyLegal);
                        if (trace != null && prompt.Data is IdleCmdData)
                            trace.Add($"  {(proposed == null ? "quick-policy fallback" : "quick policy")}: {choice.Label}");
                        policyPacket = choice.Packet;
                    }
                    if (prompt.Player == 0 && prompt.Data is IdleCmdData && policyPacket.Length >= 2 &&
                        BitConverter.ToUInt16(policyPacket, 0) is (ushort)MainAction.SetMonster or (ushort)MainAction.SetSpell)
                        setWindowChosen = true;
                    if (OpensPositionWindow(prompt, policyPacket, host))
                        positionWindowPhase = host.Turn * 0x10000 + host.Phase;
                    if (prompt.Player == 0 && host.Turn == SearchTurn && prompt.Data is BattleCmdData && policyPacket.Length >= 1 && policyPacket[0] == (byte)BattleAction.Attack)
                        { attacked = true; NoteMirror(); }
                    NoteOurMainMove(prompt, policyPacket, policyLegalOptions);
                    Answer(host, prompt, ProtectDestructionPick(host, prompt, policyPacket));
                }
                ct.ThrowIfCancellationRequested();
            }
            catch
            {
                Undo();
                throw;
            }
            finally
            {
                SearchTimings.Add(ref SearchTimings.Prompts, prompts);
                SearchTimings.Add(ref (rootReached ? ref SearchTimings.Playout : ref SearchTimings.ToRoot), Stopwatch.GetTimestamp() - phaseStart);
            }
            if (!rootReached)
            {
                Undo();
                if (Replay != null || FromTurnStart != null)
                {
                    if (trace != null && CollectReplayMisses && MissTraces.Count < 2)
                        MissTraces.Add(string.Join(Environment.NewLine, trace));
                    return ReplayMiss(host.Result?.Error is { } ? $"duel stopped before our decision ({host.Result.Reason})" : "our decision never came up");
                }
                return host.Result?.Error is { } ? $"position: duel stopped before our decision ({host.Result.Reason})" : "position: our decision never came up";
            }
            if (host.Result?.Error is { } err)
            {
                Undo();
                return $"line stopped: {host.Result.Reason}";
            }
            long scoring = Stopwatch.GetTimestamp();
            int drawn = (host.Turn >= StopTurn ? host.OurCardsDrawnAtTurnStart : host.OurCardsDrawn) - drawsAtRoot;
            double drawBonus = drawn * BoardEvaluator.DrawBonus;
            if (drawn > 0)
                trace?.Add($"  drew {drawn} card(s), draw bonus {drawBonus:+0.##;-0.##;0} card units");
            if (trace != null)
            {
                var ours = host.Summary(0);
                int blankHand = ours.HandCodes.Count(code => code == SearchView.InertCard);
                int blankGrave = ours.GraveCodes.Count(code => code == SearchView.InertCard);
                if (blankHand + blankGrave > 0)
                    trace.Add($"  unscored placeholders: {blankHand} in hand, {blankGrave} in grave");
            }
            SettleAttackExposure(); // a line that ended mid-attack
            // A line that ended within our turn (a win, or a horizon of 1): its board now is the one their backrow would hit.
            if (turnEnd == null && host.Turn == SearchTurn)
            {
                turnEnd = (host.Summary(0), host.Summary(1), attacked);
                ownedAtTurnEnd = host.Summary(0, excludeForeign: true);
                activatedInTurn = ActivatedInOurTurn();
                lylaEffectUsed = LylaEffectUsedInOurTurn();
                heavyExposure = _evaluator.HeavyExposure(turnEnd.Value.Ours, turnEnd.Value.Theirs);
                NoteLesser(turnEnd.Value.Ours, turnEnd.Value.Theirs);
            }
            // Monsters of theirs we controlled during the turn, all gone back (or gone) as it ended: borrowed, not ours to lose (C1).
            if (sawForeign && turnEnd is { } ended && ended.Ours.Foreign == 0)
                (torrentialAt, mirrorAt, spotAt, icarusAt) = (ownTorrential, ownMirror, ownSpot, ownIcarus);
            // Monsters our End Phase destroyed: the same peaks, without them.
            if (turnEnd is { } over && EndPhaseLosses(over.Ours) is { Count: > 0 } doomed)
            {
                trace?.Add($"  (destroyed in our End Phase, not counted in the trap exposures: {string.Join(", ", doomed.Select(OmegaBotWrapper.Logging.CardNames.GetWithId))})");
                bool owned = sawForeign && over.Ours.Foreign == 0;
                torrentialAt = mirrorAt = spotAt = icarusAt = default;
                foreach (var e in exposed)
                {
                    // Traps are off by the board as it was (a doomed Jinzo still negates them).
                    var real = owned ? e.Owned : e.Ours;
                    var side = Without(real, doomed);
                    bool off = BoardEvaluator.TrapsNegatedIn(e.Ours, e.Theirs);
                    BoardEvaluator.TrapBait bait = default;
                    if (e.Kind == 'T')
                        torrentialAt.Note(off ? 0 : _evaluator.TorrentialExposure(side, e.Theirs, out bait), bait, true);
                    else if (e.Kind == 'M')
                        mirrorAt.Note(off ? 0 : _evaluator.MirrorExposure(side, e.Theirs, e.Read, out bait), bait, true);
                    else
                    {
                        spotAt.Note(_evaluator.SpotExposure(side, e.Theirs, out bait, off, e.Kind == 'A'), bait, e.Kind == 'A');
                        bait = default;
                        icarusAt.Note(off ? 0 : _evaluator.IcarusExposure(side, e.Theirs, out bait), bait, e.Kind == 'A');
                    }
                }
            }
            // How much each exposure is feared in this strategic state (StateTuning; Desperate: none). The sitting
            // duck (their next attacker) stays.
            var (peakTorrential, peakMirror, peakSpot, peakIcarus) = (torrentialAt.Cost * TorrentialFear, mirrorAt.Cost * MirrorForceFear,
                spotAt.Cost * SingleRemovalFear, icarusAt.Cost * IcarusFear);
            heavyExposure *= HeavyStormFear;
            // What baiting those traps was worth, feared as much as they are; never more than one safe monster's whole credit.
            (BoardEvaluator.TrapBait Bait, double Fear)[] baits =
                { (torrentialAt.Bait, TorrentialFear), (mirrorAt.Bait, MirrorForceFear), (spotAt.Bait, SingleRemovalFear), (icarusAt.Bait, IcarusFear) };
            double baited = Math.Min(baits.Sum(b => b.Bait.Priced * b.Fear), baits.Max(b => b.Bait.Whole * b.Fear));
            // A monster we took from them (Goyo Guardian, Brain Control) cost us nothing: no sitting duck for it,
            // as exposures are net of what they cost us.
            double sittingDuck = turnEnd is { } atEnd ? _evaluator.SittingDuckExposure(ownedAtTurnEnd ?? atEnd.Ours, atEnd.Theirs, lylaEffectUsed) : 0;
            SettleThreatAttack();
            // Attack gains their set cards would stop: a card that stops every attack all of them, a single stopper one.
            double threatGainsStopped = ThreatGainFear * (wipeStopped + (1 - wipeChance) * singleStopped);
            if (threatGainsStopped > 0.05)
                trace?.Add($"  (attack gains their set cards would stop: {threatGainsStopped:0.00})");
            double gladiatorLiability = turnEnd is { } glEnd ? _evaluator.GladiatorLiability(ownedAtTurnEnd ?? glEnd.Ours, trace) : 0;
            double exposure = peakTorrential + peakMirror + heavyExposure + peakSpot + peakIcarus + sittingDuck + gladiatorLiability - baited;
            if (Math.Abs(exposure) > 0.05 || baited > 0.05)
                trace?.Add($"  (overexposure: Torrential {peakTorrential:0.00}, Mirror Force {peakMirror:0.00}, Heavy Storm {heavyExposure:0.00}, " +
                           $"single removal {peakSpot:0.00}, Icarus Attack {peakIcarus:0.00}, sitting duck {sittingDuck:0.00}, Gladiator liability {gladiatorLiability:0.00}; traps baited -{baited:0.00})");
            var start = Volatile.Read(ref _lineStart)!;
            var endOurs = host.Summary(0);
            var endTheirs = host.Summary(1);
            // A two-turn plan in one number: our threats left past their answers, as this line leaves them against the start (NextTurnThreats).
            double nextTurn = BoardEvaluator.NextTurnThreatWeight * (_evaluator.NextTurnThreats(endOurs, endTheirs) - start.NextTurn);
            if (host.Turn > SearchTurn)
                penalty += tally.OnSkippedNormalSummon(turnEnd?.Theirs ?? endTheirs, note);
            penalty += tally.OnTheirTagOuts(host.TheirCostReturns, note);
            // Compare both positions at the decision's reserve prices so changing state doesn't revalue untouched cards.
            var endCounts = _evaluator.CountAdvantage(endOurs, endTheirs, start.Pressuring);
            var startCounts = start.Advantage;
            double weight = BoardEvaluator.PlusOneBonus;
            int ourHand = endCounts.OurHand - startCounts.OurHand;
            int ourMonstersDelta = endCounts.OurMonsters - startCounts.OurMonsters;
            int ourSpellsDelta = endCounts.OurSpells - startCounts.OurSpells;
            double gravePairValue = BoardEvaluator.LiveVayuPairBonus * (endCounts.GravePairs - startCounts.GravePairs);
            var normalDraws = host.OpponentNormalDraws;
            int theirHand = startCounts.TheirHand - endCounts.TheirHand + normalDraws.Count - start.OpponentNormalDraws;
            int theirMonstersDelta = startCounts.TheirMonsters - endCounts.TheirMonsters;
            int theirSpellsDelta = startCounts.TheirSpells - endCounts.TheirSpells;
            double ourHandAdjustment = endCounts.OurHandAdjustment - startCounts.OurHandAdjustment;
            double theirHandAdjustment = startCounts.TheirHandAdjustment - endCounts.TheirHandAdjustment;
            for (int i = start.OpponentNormalDraws; i < normalDraws.Count; i++)
                theirHandAdjustment += _evaluator.HandCardValue(normalDraws[i], 1) - 1;
            double ourSetTrapAdjustment = endCounts.OurSetTrapAdjustment - startCounts.OurSetTrapAdjustment;
            double theirSetTrapAdjustment = startCounts.TheirSetTrapAdjustment - endCounts.TheirSetTrapAdjustment;
            double ourGrave = endCounts.OurGraveValue - startCounts.OurGraveValue;
            double theirGrave = startCounts.TheirGraveValue - endCounts.TheirGraveValue;
            double pressuringHand = (endCounts.PressuringHandValue - startCounts.PressuringHandValue) * PressuringReserveWeight;
            double pressuringGrave = (endCounts.PressuringGraveValue - startCounts.PressuringGraveValue) * PressuringReserveWeight;
            double ourAdvantage = (ourHand + ourHandAdjustment + BoardEvaluator.MonsterCardValue * ourMonstersDelta + ourSpellsDelta + ourSetTrapAdjustment +
                gravePairValue + ourGrave + pressuringHand + pressuringGrave) * weight;
            double theirAdvantage = (theirHand + theirHandAdjustment + BoardEvaluator.MonsterCardValue * theirMonstersDelta + theirSpellsDelta + theirSetTrapAdjustment +
                theirGrave) * weight;
            double advantage = ourAdvantage + theirAdvantage;
            // Their removal traps used up in the line: worth our best monster each could have hit and didn't (user, 2026-12-04).
            double trapDrain = _evaluator.TrapDrainValue(start.Theirs, endTheirs, endOurs, icarusCouldFire, trace);
            // A trap the line really removed is credited there, not as baited too.
            if (trapDrain > 0)
                (exposure, baited) = (exposure + baited, 0);
            // Relative value (user, 2026-12-04): our own cards' gains and losses in this line count (scale - 1) more, the scale set by
            // how much we had at the decision. Damage, clocks, their side and the rules' costs are left as they are.
            double ourTotal = _evaluator.OurTotalValue(start.Ours, start.Theirs);
            double valueScale = _evaluator.OurValueScale(ourTotal);
            double relativeValue = 0;
            if (valueScale != 1)
            {
                double ourBoardChange = _evaluator.OurBoardValue(endOurs, endTheirs) - _evaluator.OurBoardValue(start.Ours, start.Theirs);
                relativeValue = (valueScale - 1) * (ourAdvantage + ourBoardChange + drawBonus + trapDrain - exposure * _evaluator.RiskDiscount);
                trace?.Add($"  (relative value: our total {ourTotal:0.00} at the decision, our cards x{valueScale:0.00}: {relativeValue:+0.00;-0.00})");
            }
            trace?.Add($"  ({BoardEvaluator.OurAdvantageDelta}: {ourAdvantage:+0.##;-0.##;0}; {BoardEvaluator.TheirAdvantageDelta}: {theirAdvantage:+0.##;-0.##;0})");
            if (trace != null)
            {
                trace.Add($"  (hand value adjustments: ours {ourHandAdjustment * weight:+0.###;-0.###;0}; opponent {theirHandAdjustment * weight:+0.###;-0.###;0})");
                trace.Add($"  (graveyard value changes: ours {ourGrave * weight:+0.###;-0.###;0}; opponent {theirGrave * weight:+0.###;-0.###;0}; live Vayu pairs {gravePairValue * weight:+0.###;-0.###;0})");
            }
            if (start.Pressuring && trace != null)
                trace.Add($"  (pressuring reserves: hand {pressuringHand * weight:+0.###;-0.###;0}; graveyard {pressuringGrave * weight:+0.###;-0.###;0})");
            // The line rules counted at the end of the line (LineTally.AtLineEnd).
            penalty += tally.AtLineEnd(host.Summary(0), host.SurvivingAttackers.Skip(previousBattles), _evaluator.RewardGladiatorBattles, trace);

            // The breakdown's line parts beside the rules: what's left of penalty unnamed, card advantage, overexposure by kind, draws.
            Dictionary<string, double>? parts = null;
            if (rootKey != null)
            {
                parts = lineParts;
                if (Math.Abs(penalty - namedPenalty) > 1e-9)
                    Cost("Other rule costs", penalty - namedPenalty);
                double risk = _evaluator.RiskDiscount;
                void Add(string name, double v)
                {
                    if (v != 0)
                        parts[name] = (parts.TryGetValue(name, out var had) ? had : 0) + v;
                }
                parts[BoardEvaluator.OurAdvantageDelta] = ourAdvantage;
                parts[BoardEvaluator.TheirAdvantageDelta] = theirAdvantage;
                void CardAdvantage(string parent, SideSummary before, SideSummary after, int player, double sign)
                {
                    string prefix = parent + BoardEvaluator.SubPart + "By card" + BoardEvaluator.SubPart;
                    _evaluator.AdvantageByCard(before, player, start.Pressuring, (label, value) => Add(prefix + label, -sign * value * weight));
                    _evaluator.AdvantageByCard(after, player, start.Pressuring, (label, value) => Add(prefix + label, sign * value * weight));
                }
                CardAdvantage(BoardEvaluator.OurAdvantageDelta, start.Ours, endOurs, 0, 1);
                CardAdvantage(BoardEvaluator.TheirAdvantageDelta, start.Theirs, endTheirs, 1, -1);
                for (int i = start.OpponentNormalDraws; i < normalDraws.Count; i++)
                    Add(BoardEvaluator.TheirAdvantageDelta + BoardEvaluator.SubPart + "By card" + BoardEvaluator.SubPart +
                        "Normal draws excluded" + BoardEvaluator.SubPart + OmegaBotWrapper.Logging.CardNames.GetWithId(normalDraws[i]),
                        _evaluator.HandCardValue(normalDraws[i], 1) * weight);
                if (host.Result?.Winner != 1)
                {
                    RecordCardChanges(parts, BoardEvaluator.OurBoardDelta, BoardEvaluator.OurAdvantageDelta, start.Ours, endOurs, start.OurPiles, ReadCardPiles(host, 0));
                    RecordCardChanges(parts, BoardEvaluator.TheirBoardDelta, BoardEvaluator.TheirAdvantageDelta, start.Theirs, endTheirs, start.TheirPiles, ReadCardPiles(host, 1));
                }
                RecordMoves(parts, host.CardMoves, stepMoves, pastTreeMoves);
                Add("Exposure to Torrential Tribute", -peakTorrential * risk);
                Add("Exposure to Mirror Force", -peakMirror * risk);
                Add("Exposure to Heavy Storm", -heavyExposure * risk);
                Add("Exposure to single removal", -peakSpot * risk);
                Add("Exposure to Icarus Attack", -peakIcarus * risk);
                Add("Attack gains their set cards would stop", -threatGainsStopped * risk);
                Add("Sitting duck (attackable monsters)", -sittingDuck * risk);
                Add("Next turn: our threats past their answers", nextTurn);
                Add("Cards drawn", drawBonus);
                Add("Their traps used up: our best monster each could have hit", trapDrain);
                Add("Their traps baited: our best monster safe from them", baited * risk);
                Add("Relative value: our cards' gains and losses rescaled", relativeValue);
            }
            // A direct rebuild made after the Normal Summon may lack its earlier prompt. A useful monster
            // still in hand is the remaining evidence that the opening set was available.
            bool applyMain2BodyDiscount = !_view.FirstTurnOfDuel || (openingSetAvailable ??
                _view.OwnHand.Any(id => _evaluator.BenefitsFromBeingSet(id) && SearchHost.Cards.Get(id) is { Level: <= 4 } &&
                    !CardRuleRegistry.NeverSets(id) && !CardRuleRegistry.HasUnconditionalTag(id, TagRules.Tag.DoNotSet) &&
                    (MayChoose?.Invoke(id, MainAction.SetMonster) ?? true)));
            if (trace != null && _view.FirstTurnOfDuel)
                trace.Add($"  (opening monster set available: {(applyMain2BodyDiscount ? "yes" : "no")}; " +
                    $"Main Phase 2 summon discount {(applyMain2BodyDiscount ? "applied normally" : "waived")})");
            double value = _evaluator.Evaluate(host, penalty - advantage + (exposure + threatGainsStopped) * _evaluator.RiskDiscount - drawBonus - nextTurn - trapDrain - relativeValue, turnEnd,
                winRisk: Math.Max(0, exposure), cardsSpent: ourCardsAtRoot >= 0 ? Math.Max(0, ourCardsAtRoot - OurCards()) : 0, length: prompts,
                center: start.Center, noClock: main2Codes, activatedThisTurn: activatedInTurn,
                parts: parts, centerParts: start.Parts, applyMain2BodyDiscount: applyMain2BodyDiscount, summonedIntoTraps: summonedIntoTraps);
            if (trace != null && parts != null)
                foreach (var (name, v) in parts.Where(p => Math.Abs(p.Value) >= 0.005).OrderBy(p => p.Key))
                    trace.Add($"  [part] {name}: {v:+0.00;-0.00}");
            bool lostRollout = host.Result is { Winner: 1 };
            if (rootKey != null)
            {
                double ourBoard = _evaluator.BoardScore(endOurs, 0, endTheirs);
                double theirBoard = _evaluator.BoardScore(endTheirs, 1, endOurs);
                int winner = host.Result?.Winner ?? -1;
                lock (_details)
                {
                    _details.TryGetValue(rootKey, out var d);
                    _details[rootKey] = (d.Lines + 1, d.Wins + (winner == 0 ? 1 : 0), d.Losses + (winner == 1 ? 1 : 0),
                        d.OurLp + Math.Max(0, host.LifePoints(0)), d.TheirLp + Math.Max(0, host.LifePoints(1)), d.OurBoard + ourBoard, d.TheirBoard + theirBoard,
                        d.Penalty + penalty);
                }
            }
            if (FrozenRoot != null)
            {
                FrozenScores.Add(value);
                return null;
            }
            if (trace != null && rootKey == _settings.TraceRoot && _traces.Count < _settings.TraceLines)
                _traces.Enqueue(string.Join("\n", trace) + $"\n  => position score {BoardEvaluator.RawScore(value)} card units" + (penalty > 0 ? $" (suggestions cost {penalty:0.0})" : ""));
            SearchTimings.Add(ref SearchTimings.Evaluate, Stopwatch.GetTimestamp() - scoring);
            lock (_start.Lock)
            {
                _start.Visits++;
                _start.Total += lineWeight * value;
                _start.Weight += lineWeight;
                _start.SumSq += lineWeight * value * value;
            }
            if (rootKey != null && scenario >= 0)
            {
                _scenarioLines.AddOrUpdate((rootKey, scenario), 1, (_, n) => n + 1);
                _scenarioScores.AddOrUpdate((rootKey, scenario), (value, value * value), (_, s) => (s.Sum + value, s.SumSq + value * value));
                // Did their dealt card go off in this line (for the log: the scenarios really play out)?
                var dealtCards = Scenarios![scenario].Cards.Values.Where(c => c != SearchView.HarmlessSetCard).ToList();
                bool fired = Enumerable.Range(RootTurn, Math.Max(0, host.Turn - RootTurn + 1))
                    .Any(t => host.ActivatedInTurn(1, t).Any(code => dealtCards.Any(c => SearchHost.Is(code, c))));
                _scenarioFired.AddOrUpdate(scenario, fired ? (1, 1) : (1, 0), (_, n) => (n.Lines + 1, n.Fired + (fired ? 1 : 0)));
            }
            for (int i = 0; i < path.Count; i++)
            {
                var step = path[i];
                // The edge into it counted 1 on the way down: now at the line's weight.
                if (lineWeight != 1 && step.Key != null)
                {
                    var parent = i == 0 ? _start : path[i - 1].Node;
                    lock (parent.Lock)
                        if (parent.EdgeWeights != null && parent.EdgeWeights.ContainsKey(step.Key))
                            parent.EdgeWeights[step.Key] += lineWeight - 1;
                }
                lock (step.Node.Lock)
                {
                    step.Node.Total += lineWeight * value - step.VirtualLoss; // its visit was counted on the way down, at weight 1
                    step.Node.Weight += lineWeight - 1;
                    step.Node.SumSq += lineWeight * value * value - step.VirtualLoss * step.VirtualLoss;
                    step.Node.AddScoreParts(lostRollout ? null : parts, lostRollout || parts == null ? 0 : 1, lostRollout ? 1 : 0);
                }
            }
            for (int i = path.Count - 1; i >= 0; i--)
                lock (path[i].Node.Lock)
                    (path[i].Node.Value, path[i].Node.HasValue) = (path[i].Node.Backed(), true);
            if (depth > _maxDepth)
                _maxDepth = depth;
            return null;
        }

        /// <summary>
        /// UCB pick at a decision of <paramref name="player"/> (we maximise the score, they minimise it). An answer not tried
        /// yet comes first (our brain's own first, then kept until it has LineValueVisits lines); card picks with many answers open new ones only as visits grow
        /// (progressive widening). The child entered carries a virtual loss until the line is scored.
        /// </summary>
        private (MctsNode Child, string Key, bool IsNew, double Loss) Select(MctsNode node, List<Option> options, Random rng, int player, BotState state)
        {
            // A visit that would look bad to whoever picks here, so the other threads spread out meanwhile.
            double loss = player == 0 ? -BoardEvaluator.TerminalScore : BoardEvaluator.TerminalScore;
            // At the root our moves are chosen by their score, not their lines average, and settled ones are set aside (RootScores).
            var (rootScores, settledRoots) = node == _start && player == 0 && state is BotState.SelectIdleCmd or BotState.SelectBattleCmd
                ? RootScores(options) : (null, null);
            MctsNode chosen;
            string chosenKey;
            lock (node.Lock)
            {
                node.ChildState = state;
                node.ChildPlayer = player;
                if (player != 0 && node.DistinctPicks < 0 && state is BotState.SelectCard or BotState.SelectTribute or BotState.SelectUnselectCard)
                    node.DistinctPicks = DistinctTargets(options.Select(o => o.Key));
                foreach (var option in options)
                    if (node.Children.TryGetValue(option.Key, out var existing))
                        existing.Available++;
                node.OwnArrivals++;

                bool picks = state is BotState.SelectCard or BotState.SelectTribute or BotState.SelectUnselectCard;
                bool ourMain = player == 0 && state is BotState.SelectIdleCmd or BotState.SelectBattleCmd;
                int open = options.Count(o => node.Children.ContainsKey(o.Key));
                int allowed = picks ? 1 + (int)(_settings.Widening * Math.Sqrt(node.Visits))
                    : ourMain ? 1 + (int)(_settings.MainWidening * Math.Sqrt(node.Visits))
                    : int.MaxValue;
                var unexpanded = options.Where(o => !node.Children.ContainsKey(o.Key)).ToList();
                if (unexpanded.Count > 0 && (open < allowed || open == 0))
                {
                    // Our brain's own answer first; then the moves it didn't hold back; the held ones (rule-breaking) last.
                    Option pick;
                    if (player == 0 && node.PriorKey != null && unexpanded.FirstOrDefault(o => o.Key == node.PriorKey) is { } prior)
                        pick = prior;
                    else
                    {
                        var free = node.Holds == null ? unexpanded : unexpanded.Where(o => !node.Holds.ContainsKey(o.Key)).ToList();
                        var pool = free.Count > 0 ? free : unexpanded;
                        pick = pool[rng.Next(pool.Count)];
                    }
                    var fresh = new MctsNode { Label = pick.Label, Available = 1, Visits = 1, Weight = 1, Total = loss,
                        SumSq = loss * loss, ParentVisitsAtCreation = node.Visits, ParentArrivalsAtCreation = node.OwnArrivals - 1 };
                    (node.ChildLabels ??= new Dictionary<string, string>())[pick.Key] = pick.Label;
                    node.Children[pick.Key] = fresh;
                    node.NoteEdge(pick.Key);
                    return (fresh, pick.Key, true, loss);
                }

                Option? best = null;
                double bestScore = double.NegativeInfinity;
                if (node == _start && _settings.FocusRoots is { Count: > 0 } focusKeys)
                {
                    MctsNode? focused = null;
                    Option? focusOption = null;
                    foreach (string key in focusKeys)
                        if (node.Children.TryGetValue(key, out var child) && child.Visits < _settings.FocusLines &&
                            (focused == null || child.Visits < focused.Visits) && options.FirstOrDefault(o => o.Key == key) is { } option)
                            (focused, focusOption) = (child, option);
                    best = focusOption;
                }
                // Below the root, each of our main / battle moves first gets the ThinLines it needs to count (RankedAnswers), the
                // brain's own before the others: a decision few lines reach was otherwise judged on the brain's pick alone.
                if (best == null && ourMain && node != _start &&
                    !(node.PriorKey != null && node.Children.TryGetValue(node.PriorKey, out var own) && own.Visits < ThinLines))
                {
                    int fewest = ThinLines;
                    foreach (var option in options)
                        if (node.Children.TryGetValue(option.Key, out var child) && child.Visits < fewest)
                            (best, fewest) = (option, child.Visits);
                }
                // Our brain's own answer gets its LineValueVisits next, so a move with many follow-up choices
                // (Armageddon Knight's send) is read through a good follow-up instead of the average of every pick
                // tried.
                if (best == null && player == 0 && node.PriorKey != null &&
                    node.Children.TryGetValue(node.PriorKey, out var priorChild) && priorChild.Visits < LineValueVisits &&
                    options.FirstOrDefault(o => o.Key == node.PriorKey) is { } priorOption)
                    best = priorOption;
                // Lines shared by rank, not by how far ahead the leader is: a thin answer is scored on play not worked out yet, so its early score
                // says little (Dupe Frog: 227 of 4,000 lines, yet the better move once both had 4,000).
                if (best == null && player == 0 && node == _start)
                {
                    int rank = 0;
                    double least = double.PositiveInfinity;
                    foreach (var option in options.Where(o => node.Children.ContainsKey(o.Key) && settledRoots?.Contains(o.Key) != true)
                                 .OrderByDescending(o => rootScores != null && rootScores.TryGetValue(o.Key, out double ranked) ? ranked : node.Children[o.Key].Score).ToList())
                        if ((node.EdgeLines?.GetValueOrDefault(option.Key) ?? 0) * (double)++rank is var due && due < least)
                            (best, least) = (option, due);
                }
                if (best == null)
                {
                    foreach (var option in options)
                    {
                        if (!node.Children.TryGetValue(option.Key, out var child) || settledRoots?.Contains(option.Key) == true)
                            continue;
                        double mean = player == 0 ? rootScores != null && rootScores.TryGetValue(option.Key, out double score0) ? score0 : child.Score : -child.Score;
                        double score = mean + _settings.Exploration * (player == 0 ? 1 : OpponentExplorationShare.Value) * Math.Sqrt(Math.Log(Math.Max(1, child.Available)) / Math.Max(1, child.Visits));
                        if (player == 0 && option.Key == node.PriorKey)
                            score += _settings.PriorBonus / Math.Sqrt(1 + child.Visits);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = option;
                        }
                    }
                }
                chosenKey = best!.Key;
                chosen = node.Children[chosenKey];
                node.NoteEdge(chosenKey);
            }
            lock (chosen.Lock)
            {
                chosen.Visits++;
                chosen.Weight++;
                chosen.Total += loss;
                chosen.SumSq += loss * loss;
            }
            return (chosen, chosenKey, false, loss);
        }

        /// <summary> The root moves' scores (LineValue, as the verdict reads them), for choosing which root move
        /// the next line tries: by its lines average a move with many follow-ups looks as bad as its unexplored
        /// ones and gets starved. Each is worked out again once its lines have grown by a tenth (at least
        /// ScoreRefreshLines), outside every lock (the walk locks each node it visits). And the settled moves
        /// (RootSettled), set aside while any other move on offer isn't settled; null when none is set aside.
        /// </summary>
        private (Dictionary<string, double>? Scores, HashSet<string>? Settled) RootScores(List<Option> options)
        {
            var children = new List<(string Key, MctsNode Node)>();
            lock (_start.Lock)
                foreach (var option in options)
                    if (_start.Children.TryGetValue(option.Key, out var child))
                        children.Add((option.Key, child));
            var scores = new Dictionary<string, double>();
            HashSet<string>? settled = null;
            int unsettled = 0;
            foreach (var (key, child) in children)
            {
                int visits, cachedAt;
                lock (child.Lock)
                    (visits, cachedAt) = (child.Visits, child.ScoreCachedAt);
                if (cachedAt < 0 || visits >= cachedAt + Math.Max(ScoreRefreshLines, cachedAt / 10))
                {
                    double value = child.LineValue();
                    lock (child.Lock)
                        (child.CachedScore, child.ScoreCachedAt) = (value, visits);
                }
                double score, mean, err;
                lock (child.Lock)
                    (score, mean, err, visits) = (child.CachedScore, child.Mean, child.StdErr, child.Visits);
                err = ScenarioStdErr(key) ?? err; // with scenarios: the error within them
                scores[key] = score;
                if (RootSettled?.Invoke(visits, score, mean, err) == true && ScenarioLinesOf(key) >= ScenarioMinLines)
                    (settled ??= new HashSet<string>()).Add(key);
                else
                    unsettled++;
            }
            return (scores, unsettled > 0 ? settled : null);
        }

        /// <summary>Lines a root move's score waits for before it's worked out again (or a tenth of its lines, whichever is more).</summary>
        private const int ScoreRefreshLines = 8;

        // If the proposed move was blocked, a legal phase exit avoids spending cards on a move the brain never chose.
        /// <summary>How many refused answers the rollout takes out and asks our brain again about before it falls back.</summary>
        private const int MaxBrainRetries = 8;

        /// <summary> Our brain's answer among the search's moves. A refused answer is taken out of the brain's
        /// options and it's asked again; seen: the brain's "Substitoad to defence", refused by the position-change
        /// timing rule, fell back to "end the turn" and Caius never attacked. Returns the matched move (null: the
        /// caller falls back), the brain's last answer and the refused ones (hex, for the trace).
        /// </summary>
        private static (Option? Proposed, byte[] Packet, List<string> Refused) AskAgainIfRefused(SearchBrain brain, Prompt prompt, List<Option> legal, byte[] packet)
        {
            var proposed = MatchOption(legal, packet, prompt.State);
            var refused = new List<string>();
            object? narrowed = prompt.Data;
            while (proposed == null && refused.Count < MaxBrainRetries && SearchActions.WithoutAnswer(narrowed, packet) is { } fewer)
            {
                refused.Add(Convert.ToHexString(packet));
                narrowed = fewer;
                if (brain.Decide(prompt, narrowed) is not { } again)
                    break;
                packet = again;
                proposed = MatchOption(legal, packet, prompt.State);
            }
            return (proposed, packet, refused);
        }

        /// <summary>A face-up monster's position change in a Main Phase: it opens the position window
        /// (SearchMoveRules.Allowed). So does Sirocco's boost in Main Phase 1: the last step before the
        /// battle.</summary>
        private static bool OpensPositionWindow(Prompt prompt, byte[] packet, DuelHost host)
        {
            if (prompt.Player != 0 || prompt.Data is not IdleCmdData idle || host.Phase is not ((int)DuelPhase.Main1 or (int)DuelPhase.Main2) || packet.Length < 4)
                return false;
            if (BitConverter.ToUInt16(packet, 0) == (ushort)MainAction.Activate && host.Phase == (int)DuelPhase.Main1)
            {
                int activation = BitConverter.ToUInt16(packet, 2);
                return (idle.ActivableCards ?? Array.Empty<DynamicCard>()).Any(card => SearchHost.Is(card.ID, BlackwingSiroccoTheDawn) &&
                    (card.ActionActivateIndex ?? Array.Empty<ActivationCardIndex>()).Any(a => a.ActionIndex == activation));
            }
            if (BitConverter.ToUInt16(packet, 0) != (ushort)MainAction.Repos)
                return false;
            int index = BitConverter.ToUInt16(packet, 2);
            return (idle.ReposableCards ?? Array.Empty<DynamicCard>()).Any(card => card.ActionIndex != null &&
                card.ActionIndex.Length > (int)MainAction.Repos && card.ActionIndex[(int)MainAction.Repos] == index && (card.Position & 0x5) != 0);
        }

        private static Option RolloutFallback(List<Option> options) =>
            options.Find(option => option.Key == "end") ??
            options.Find(option => option.Key == "battle") ??
            options.Find(option => option.Key == "pass") ??
            options[0];

        /// <summary>The option key our brain's answer (a bot packet) means, or null.</summary>
        private static Option? MatchOption(List<Option> options, byte[] packet, BotState state)
        {
            if (state is BotState.SelectCard or BotState.SelectTribute && packet.Length >= 1)
            {
                foreach (var option in options)
                    if (SamePickPacket(option.Packet, packet))
                        return option;
                return null;
            }
            foreach (var option in options)
                if (option.Packet.AsSpan().SequenceEqual(packet))
                    return option;
            return null;
        }

        // A multi-card selection is the same answer whichever order its card indexes were written in. Picks are tiny
        // (normally one to three cards), so counting in place is cheaper than allocating and sorting two arrays per option.
        private static bool SamePickPacket(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        {
            if (left.Length != right.Length)
                return false;
            for (int i = 1; i < left.Length; i++)
            {
                byte value = left[i];
                if (left[1..i].Contains(value))
                    continue;
                int leftCount = 0, rightCount = 0;
                for (int j = 1; j < left.Length; j++)
                {
                    if (left[j] == value) leftCount++;
                    if (right[j] == value) rightCount++;
                }
                if (leftCount != rightCount)
                    return false;
            }
            return true;
        }

        private static string? MatchKey(List<Option> options, byte[] packet, BotState state) =>
            MatchOption(options, packet, state)?.Key;

        /// <summary>
        /// At a card pick: records the cards a line found selectable at the root (MctsNode.Offered), as "card:" keys under the real
        /// decision's keys where only a zone differs. The cards, not the options: the search's own rules leave some options out on purpose
        /// (DiscardPicks, EffectPicks, no cancel on our cost picks). Always true (used inside a condition).
        /// </summary>
        /// <summary>A line at the root, any prompt type: the answers its rule filter left on offer (MctsNode.RuleAllowed). Always true.</summary>
        private bool NoteRuleAllowed(List<Option> options, Prompt prompt, DuelHost host, Random rng)
        {
            // The engine's own answers here, before the rules, under the real decision's keys.
            var engine = ReplayOptionKeys(prompt, host, rng).Distinct().ToList();
            if (LiveRootKeys != null)
            {
                var map = SearchActions.ToLiveKeys(engine, LiveRootKeys);
                engine = engine.Select(k => map.TryGetValue(k, out var real) ? real : k).ToList();
            }
            lock (_start.Lock)
            {
                _start.RuleArrivals++;
                var allowed = _start.RuleAllowed ??= new Dictionary<string, int>();
                foreach (string key in options.Select(o => o.Key).Distinct())
                    allowed[key] = allowed.GetValueOrDefault(key) + 1;
                var offered = _start.EngineOffered ??= new Dictionary<string, int>();
                foreach (string key in engine.Concat(options.Select(o => o.Key)).Distinct())
                    offered[key] = offered.GetValueOrDefault(key) + 1;
            }
            return true;
        }

        private static bool NoteOffered(MctsNode root, Prompt prompt, IReadOnlyCollection<string>? live)
        {
            var cards = prompt.Data switch
            {
                SelectCardData d => d.SelectableCards,
                SelectTributeData d => d.SelectableCards,
                SelectUnselectCardData d => d.SelectableCards,
                SelectSumData d => d.SelectableCards,
                _ => null,
            };
            if (cards == null || cards.Length == 0)
                return true;
            var keys = cards.Select(c => $"card:{SearchActions.CardKey(c)}").Distinct().ToList();
            if (live != null)
            {
                var map = SearchActions.ToLiveKeys(keys, SearchActions.PickCardKeys(live).ToList());
                keys = keys.Select(k => map.TryGetValue(k, out var real) ? real : k).ToList();
            }
            lock (root.Lock)
                (root.Offered ??= new HashSet<string>()).UnionWith(keys);
            return true;
        }

        /// <summary>The root's options under the real decision's keys where only a zone differs (LiveRootKeys).</summary>
        private static List<Option> AsLiveKeys(List<Option> options, IReadOnlyCollection<string> live)
        {
            var map = SearchActions.ToLiveKeys(options.Select(o => o.Key).ToList(), live);
            return map.Count == 0 ? options : options.Select(o => map.TryGetValue(o.Key, out var real) ? o with { Key = real } : o).ToList();
        }

        // ---------------------------------------------------------------- reporting

        /// <summary> Fewest lines behind a step of a line (a pick, or a later move in the logged line): the same
        /// bar as the move the search plays (DeckBotBrain.MinPlayLines). Fewer: the line stops there.
        /// </summary>
        [Tunable("Fewest lines behind a step of a line (a pick, or a later move in the logged line): the same bar as the move the search plays (DeckBotBrain.MinPlayLines). Fewer: the line stops there (user, 2026-11-13: \"so that we never go through lower-confidence sections\"; a 3-line \"end the turn\" after Lyla's summon skipped her effect).", Section = "Search")]
        private static readonly Tuned<int> MinPlanVisits = new(20);

        // Our step at a node: the best-scoring answer among those with MinPlanVisits+ lines (like the move the search plays),
        // or null. Their answers (walked past, never planned): the most-visited.
        /// <summary>
        /// This prompt is the searched decision: its kind, board and answers are the real ones (<paramref name="key"/>). A sum the engine asks
        /// at once counts as Omega's one-card-at-a-time pick of it (SelectUnselectCard), with the same cards on offer ("cancel" aside).
        /// </summary>
        /// <summary>The root's answers (after the root key's last '#').</summary>
        /// <summary>Moves the rebuilt decision offered and the real one doesn't.</summary>
        public ConcurrentDictionary<string, byte> RootExtras { get; } = new();
        /// <summary>Moves the real decision offers and the rebuilt one didn't.</summary>
        public ConcurrentDictionary<string, byte> RootLacks { get; } = new();

        /// <summary>The root's moves without those the real decision doesn't have (all of them kept when none would be left).</summary>
        private static List<Option> OnlyLive(List<Option> options, IReadOnlyCollection<string> live, BotState state)
        {
            if (state is not (BotState.SelectIdleCmd or BotState.SelectBattleCmd or BotState.SelectChain))
                return options;
            var real = live.Select(SearchActions.DecisionOptionKey).ToHashSet();
            var kept = options.Where(o => real.Contains(SearchActions.DecisionOptionKey(o.Key))).ToList();
            return kept.Count == 0 ? options : kept;
        }

        private IReadOnlyCollection<string> RootOptionKeys() =>
            RootKey is { } key && key.LastIndexOf('#') is var hash and >= 0 ? key[(hash + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();

        /// <summary>
        /// The root is Omega's chain window after a chain resolved in our turn, where the engine gives the Main Phase prompt (2026-12-01:
        /// Jar of Greed chainable after Allure of Darkness resolved): the window's answers on that prompt. "pass" answers nothing
        /// (an empty packet: the same prompt is played on past the window); a card's chain answer is its activation there.
        /// </summary>
        private static List<Option> ChainWindowFromIdle(List<Option> idleOptions, IReadOnlyCollection<string> rootKeys)
        {
            var list = new List<Option>();
            foreach (string key in rootKeys)
            {
                if (key == "pass")
                {
                    list.Add(new Option("pass", "don't chain", Array.Empty<byte>()));
                    continue;
                }
                if (!key.StartsWith("chain:", StringComparison.Ordinal))
                    continue;
                int card = SearchActions.KeyCardId(key);
                if (idleOptions.FirstOrDefault(o => o.Key.StartsWith($"{(int)MainAction.Activate}:", StringComparison.Ordinal) &&
                        SearchHost.Is(SearchActions.KeyCardId(o.Key), card)) is { } activate)
                    list.Add(new Option(key, activate.Label, activate.Packet));
            }
            return list;
        }

        private static bool ActivatesAll(IdleCmdData idle, IReadOnlyCollection<string> windowKeys)
        {
            var activations = SearchActions.IdleOptionKeys(idle)
                .Where(k => k.StartsWith($"{(int)MainAction.Activate}:", StringComparison.Ordinal)).Select(SearchActions.KeyCardId).ToList();
            return windowKeys.Where(k => k.StartsWith("chain:", StringComparison.Ordinal))
                .All(k => activations.Any(card => SearchHost.Is(card, SearchActions.KeyCardId(k))));
        }

        /// <summary>The prompt's state is the root's, or the other kind of card pick (Omega's plain pick the engine asks as select / unselect).</summary>
        private bool SameRootState(BotState state) => state == _rootState ||
            state is BotState.SelectCard or BotState.SelectUnselectCard && _rootState is BotState.SelectCard or BotState.SelectUnselectCard;

        private bool IsRootPrompt(Prompt p, DuelHost h, string? key, Random rng)
        {
            if (h.Attacking && !h.InDamageStep &&
                FromTurnStart?.Checkpoints[^1] is { State: BotState.SelectChain, View.PastAttackDeclaration: true })
                return false;
            // Omega's chain window after a chain resolved in our turn, the engine's Main Phase prompt in its place: the same board.
            // (Only when that prompt can activate every card the window offers: a trigger, Blizzard's or Black Whirlwind's, never is there.)
            if (key != null && p.State == BotState.SelectIdleCmd && _rootState == BotState.SelectChain && h.TurnPlayer == 0 && !h.Attacking &&
                p.Data is IdleCmdData window && ActivatesAll(window, LiveRootKeys ?? RootOptionKeys()) &&
                (FromTurnStart is not { } windowReplay || windowReplay.Checkpoints[^1] is { ChainCard: <= 0 } w && w.View.AttackInProgress == null))
            {
                static string Board(string k) => k.LastIndexOf('#') is var at and >= 0 ? k[..at] : k;
                string board = DecisionKey.Of(BotState.SelectChain, h.Summary(0), h.Summary(1), Array.Empty<string>());
                return Board(board) == Board(key) || FromTurnStart is { } replayed &&
                       replayed.SameCheckpointBoard(board, Board(key) + "#", replayed.Checkpoints[^1].Phase);
            }

            bool sumForPick = p.State == BotState.SelectSum && _rootState == BotState.SelectUnselectCard;
            // A cost pick Omega shows as a plain card pick (Icarus Attack's "release 1 Winged Beast") where the engine asks it as a select /
            // unselect pick: the same decision.
            bool pickKinds = p.State is BotState.SelectCard or BotState.SelectUnselectCard && _rootState is BotState.SelectCard or BotState.SelectUnselectCard;
            if (key == null || p.State != _rootState && !sumForPick && !pickKinds)
                return false;
            string mine = DecisionKey.Of(_rootState, h.Summary(0), h.Summary(1), ReplayOptionKeys(p, h, rng));
            if (FromTurnStart is { } replay && replay.SameCheckpointBoard(mine, key, replay.Checkpoints[^1].Phase))
                return true;
            // (A card pick Omega makes cancelable where the engine asked a yes / no first (Ryko's optional destroy): the same pick without
            // its cancel; 2026-11-30.)
            bool pick = p.State is BotState.SelectUnselectCard or BotState.SelectCard;
            // Our main or battle decision on the real board, with moves on offer the real game doesn't have: still the decision. They're taken out
            // (never a root answer, AsLiveKeys; and off the board for the turn, TurnReplay.Forbid).
            // Moves it lacks are noted too, for the board to allow them (Adjust). A chain window only once no start reaches it exactly (Tolerant):
            // two windows on one board differ in nothing else.
            if (mine != key && (p.State is BotState.SelectIdleCmd or BotState.SelectBattleCmd || p.State == BotState.SelectChain && FromTurnStart is { Tolerant: true }) &&
                LiveRootKeys != null && mine.LastIndexOf('#') is var cut and >= 0 &&
                key.LastIndexOf('#') == cut && string.CompareOrdinal(mine, 0, key, 0, cut) == 0)
            {
                var lineOptions = ReplayOptionKeys(p, h, rng).ToList();
                var real = LiveRootKeys.Select(SearchActions.DecisionOptionKey).ToHashSet();
                var has = lineOptions.Select(SearchActions.DecisionOptionKey).ToHashSet();
                foreach (string extra in lineOptions.Where(o => !real.Contains(SearchActions.DecisionOptionKey(o))))
                    RootExtras.TryAdd(extra, 0);
                foreach (string lacks in LiveRootKeys.Where(o => !has.Contains(SearchActions.DecisionOptionKey(o))))
                    RootLacks.TryAdd(lacks, 0);
                return true;
            }
            return sumForPick ? WithoutCancel(mine) == WithoutCancel(key)
                : mine == key || WithoutGraveOrder(mine) == WithoutGraveOrder(key) || pick && WithoutCancel(mine) == WithoutCancel(key);
        }

        /// <summary> A decision key with its answers' graveyard places dropped ("card:7391468@1.16.10" to
        /// "card:7391468@1.16") and the answers sorted: a line's graveyard fills in its own order.
        /// </summary>
        private static string WithoutGraveOrder(string key)
        {
            int hash = key.LastIndexOf('#');
            if (hash < 0)
                return key;
            var answers = key[(hash + 1)..].Split(';')
                .Select(o => GravePlace.Replace(o, "@$1.16"))
                .Select(o => o.StartsWith("cards:") ? "cards:" + string.Join("+", o[6..].Split('+').OrderBy(c => c, StringComparer.Ordinal)) : o)
                .OrderBy(o => o, StringComparer.Ordinal);
            return key[..(hash + 1)] + string.Join(";", answers);
        }

        private static readonly System.Text.RegularExpressions.Regex GravePlace = new(@"@(\d)\.16\.\d+", System.Text.RegularExpressions.RegexOptions.Compiled);

        private IEnumerable<string> ReplayOptionKeys(Prompt prompt, DuelHost host, Random rng) =>
            prompt.Data is SelectChainData chain ? SearchActions.ChainOptionKeys(chain)
                // Main phase and battle: every legal move, as the live root key lists them (the rule gate keys them
                // so), not the lines' rule-filtered ones.
                : prompt.Data is IdleCmdData idle ? SearchActions.IdleOptionKeys(idle)
                : prompt.Data is BattleCmdData battle ? SearchActions.Battle(RecordedBattleOptions(battle)).Select(c => c.Key)
                : prompt.Data is SelectPositionData position ? (position.Positions ?? Array.Empty<byte>()).Select(value => $"pos:{value}")
                : YesNoLegalKeys(prompt) ?? RawPickKeys(prompt) ?? OptionsFor(prompt, true, rng, host)?.Select(option => option.Key) ?? Enumerable.Empty<string>();

        private BattleCmdData RecordedBattleOptions(BattleCmdData battle)
        {
            if (FromTurnStart?.Checkpoints.LastOrDefault() is not { State: BotState.SelectBattleCmd } checkpoint)
                return battle;
            var field = checkpoint.View.OwnMonsters;
            battle.AttackableCards = (battle.AttackableCards ?? Array.Empty<DynamicCard>()).Where(card =>
            {
                var copies = field.Where(monster => SearchHost.Is(monster.Code, card.ID)).ToList();
                // (An attack the real decision offers stands whatever the mark says: a monster with several attacks, Chimeratech Overdragon.)
                return copies.Count == 0 || !copies.All(monster => monster.Attacked) ||
                       LiveRootKeys?.Any(key => key.StartsWith("attack:", StringComparison.Ordinal) && SearchHost.Is(card.ID, SearchActions.KeyCardId(key))) == true;
            }).ToArray();
            return battle;
        }

        /// <summary> A card pick's every legal answer, as the live root key lists them
        /// (DeckBotBrain.TurnStartPickAsync), not the lines' rule-filtered ones.
        /// </summary>
        private static IEnumerable<string>? RawPickKeys(Prompt prompt) => prompt.Data switch
        {
            SelectCardData select when (select.SelectableCards?.Length ?? 0) > 0 =>
                SearchActions.CardPicks(select.SelectableCards!, select.SelectionHint == (int)DHint.ATTACKTARGET ? Math.Max(1, select.Minimum) : select.Minimum,
                    select.Maximum, false).Select(p => p.Key).Distinct(),
            SelectTributeData tribute when (tribute.SelectableCards?.Length ?? 0) > 0 =>
                SearchActions.CardPicks(tribute.SelectableCards!, tribute.Minimum, tribute.Maximum, false).Select(p => p.Key).Distinct(),
            SelectUnselectCardData unselect when (unselect.SelectableCards?.Length ?? 0) > 0 =>
                SearchActions.CardPicks(unselect.SelectableCards!, Math.Min(unselect.Minimum, 1), 1, unselect.Minimum == 0 || unselect.Cancelable)
                    .Select(p => p.Key).Distinct(),
            _ => null,
        };

        /// <summary> A yes/no's legal answers for its decision key: both, even when a rule leaves the lines one
        /// (EffectAnswer). The live decision is keyed on both. Null for other prompts and "attack directly?" (one
        /// answer, never searched live).
        /// </summary>
        internal static IEnumerable<string>? YesNoLegalKeys(Prompt prompt) =>
            prompt.Data is SelectEffectYnData || prompt.Data is SelectYesNoData { Description: not 31 } ? YesNoKeys : null;

        private static readonly string[] YesNoKeys = { "yes", "no" };

        // A decision key without its "cancel" answer (the last '#' part lists the answers, ';'-separated).
        private static string WithoutCancel(string key) =>
            key.LastIndexOf('#') is int hash and >= 0
                ? key[..(hash + 1)] + string.Join(";", key[(hash + 1)..].Split(';').Where(o => o != "cancel"))
                : key;


        /// <summary>A real answer, not a sub-node for another kind of prompt ("@" key).</summary>
        private static bool IsMove(string key) => !key.StartsWith('@');

        private static KeyValuePair<string, MctsNode>? StepAt(MctsNode node, bool ours)
        {
            var tried = node.Children.Where(kv => IsMove(kv.Key) && kv.Value.Visits >= MinPlanVisits).ToList();
            if (tried.Count == 0)
                return null;
            if (ours)
                foreach (var answer in node.RankedAnswers())
                    if (tried.Any(kv => kv.Key == answer.Key))
                        return new KeyValuePair<string, MctsNode>(answer.Key, answer.Node);
            return ours ? tried.OrderByDescending(kv => kv.Value.Score).First() : tried.OrderByDescending(kv => kv.Value.Visits).First();
        }

        // Our steps below each root answer, up to our next main / battle decision.
        private Dictionary<string, List<PlanStep>> Plans(List<RootStat> stats)
        {
            var plans = new Dictionary<string, List<PlanStep>>();
            foreach (var stat in stats)
            {
                MctsNode? node;
                lock (_start.Lock)
                    node = _start.Children.GetValueOrDefault(stat.Key);
                var steps = new List<PlanStep>();
                // The set window: its set plan (the best one by StepAt, else the most tried) is the whole of it.
                if (stat.Key == SearchActions.SetWindowKey)
                {
                    if (node != null)
                        lock (node.Lock)
                            if ((StepAt(node, ours: true) ?? node.Children.Where(kv => IsMove(kv.Key)).OrderByDescending(kv => kv.Value.Visits)
                                    .Select(kv => (KeyValuePair<string, MctsNode>?)kv).FirstOrDefault()) is { } planStep)
                                steps.Add(new PlanStep(BotState.SelectIdleCmd, planStep.Key, node.LabelOf(planStep.Key, planStep.Value)));
                    plans[stat.Key] = steps;
                    continue;
                }
                var seen = new HashSet<MctsNode>(ReferenceEqualityComparer.Instance);
                while (node != null && seen.Add(node))
                {
                    KeyValuePair<string, MctsNode> next;
                    string planLabel = "";
                    BotState state;
                    lock (node.Lock)
                    {
                        if (node.Children.Count == 0 || node.ChildPlayer != 0 || node.ChildState is BotState.SelectIdleCmd or BotState.SelectBattleCmd)
                            break;
                        if (StepAt(node, ours: true) is not { } step)
                            break;
                        next = step;
                        state = node.ChildState;
                        planLabel = node.LabelOf(next.Key, next.Value);
                    }
                    steps.Add(new PlanStep(state, next.Key, planLabel));
                    node = next.Value;
                }
                plans[stat.Key] = steps;
            }
            return plans;
        }

        /// <summary>The line from the root through our turn (our decisions by StepAt; theirs are walked past), for the log.</summary>
        /// <param name="firstKey">The root choice the line starts with (null: the most-visited one).</param>
        private List<PlanStep> BestLine(string? firstKey = null) => LineFrom(_start, firstKey);

        /// <summary>The line from <paramref name="start"/> through our turn, as BestLine (the plan's line from a node of an earlier tree).</summary>
        internal static List<PlanStep> LineFrom(MctsNode start, string? firstKey = null)
        {
            var steps = new List<PlanStep>();
            var node = start;
            for (int guard = 0; guard < 64; guard++)
            {
                KeyValuePair<string, MctsNode> next;
                string lineLabel = "";
                BotState state;
                int player;
                lock (node.Lock)
                {
                    if (node.Children.Count == 0)
                        break;
                    if (guard == 0 && firstKey != null)
                    {
                        if (!node.Children.TryGetValue(firstKey, out var first))
                            break;
                        next = new KeyValuePair<string, MctsNode>(firstKey, first);
                    }
                    else if (StepAt(node, ours: node.ChildPlayer == 0) is { } step)
                        next = step;
                    else
                        break;
                    state = node.ChildState;
                    player = node.ChildPlayer;
                    lineLabel = node.LabelOf(next.Key, next.Value);
                }
                // Our chains are in the line too (not passes): a real chain the chosen line didn't have is logged as unplanned.
                if (player == 0 && (state != BotState.SelectChain || next.Key != "pass"))
                    steps.Add(new PlanStep(state, next.Key, lineLabel));
                // Our turn ends where we pass to the End Phase.
                if (player == 0 && next.Key == "end")
                    break;
                node = next.Value;
            }
            return steps;
        }

        // The nodes along the most-visited line from this root move through our turn (stops at "end").
        private HashSet<MctsNode> LineNodes(string firstKey)
        {
            var seen = new HashSet<MctsNode>(ReferenceEqualityComparer.Instance);
            MctsNode? node;
            lock (_start.Lock)
                node = _start.Children.GetValueOrDefault(firstKey);
            for (int guard = 0; node != null && guard < 64; guard++)
            {
                if (!seen.Add(node))
                    break;
                KeyValuePair<string, MctsNode>? next;
                lock (node.Lock)
                    next = node.Children.Count(kv => IsMove(kv.Key)) == 0 ? null : node.Children.Where(kv => IsMove(kv.Key)).OrderByDescending(kv => kv.Value.Visits).First();
                if (next is not { } step || step.Key == "end")
                    break;
                node = step.Value;
            }
            return seen;
        }

        // Among the top root moves: pairs whose best lines meet in the same node (another order of the same play).
        private List<(string A, string B)> Transposed(List<RootStat> stats)
        {
            var top = stats.Take(4).Select(s => (s.Key, Nodes: LineNodes(s.Key))).ToList();
            var pairs = new List<(string, string)>();
            for (int i = 0; i < top.Count; i++)
                for (int j = i + 1; j < top.Count; j++)
                    if (top[i].Nodes.Overlaps(top[j].Nodes))
                        pairs.Add((top[i].Key, top[j].Key));
            return pairs;
        }

        private int _checked;
        private string? _mismatch;

        /// <summary>
        /// Once per search: does the rebuilt board match the bot's view (monsters and spells/traps on each side)? A rebuild
        /// that puts a card on the wrong side or loses it would make every line wrong.
        /// </summary>
        private void CheckPosition(DuelHost host)
        {
            if (Interlocked.Exchange(ref _checked, 1) != 0)
                return;
            var ours = host.Summary(0);
            var theirs = host.Summary(1);
            string seen = $"ours {ours.Monsters.Count} monsters / {ours.SpellCodes.Count} S/T, theirs {theirs.Monsters.Count} / {theirs.SpellCodes.Count}";
            string view = $"ours {_view.OwnMonsters.Count} / {_view.OwnSpells.Count}, theirs {_view.EnemyMonsters.Count} / {_view.EnemySpells.Count}";
            if (ours.Monsters.Count != _view.OwnMonsters.Count || ours.SpellCodes.Count != _view.OwnSpells.Count ||
                theirs.Monsters.Count != _view.EnemyMonsters.Count || theirs.SpellCodes.Count != _view.EnemySpells.Count)
                _mismatch = $"rebuilt board: {seen}; real board: {view}";
        }

        /// <summary>The "do nothing" answer to an optional prompt (no chain, don't use the effect), or null when it must be answered.</summary>
        /// <summary> The same kind of prompt for a replay: a card pick is one whichever pick prompt asks it.
        /// </summary>
        internal static bool SameKind(BotState a, BotState b) =>
            a == b || IsPick(a) && IsPick(b);

        internal static bool IsPick(BotState state) =>
            state is BotState.SelectCard or BotState.SelectUnselectCard or BotState.SelectTribute or BotState.SelectSum;

        internal static byte[]? Passive(Prompt prompt) => prompt.Data switch
        {
            SelectChainData { Forced: false } => BitConverter.GetBytes(-1),
            SelectEffectYnData or SelectYesNoData => new byte[] { 0 },
            _ => null,
        };

        internal static void Answer(DuelHost host, Prompt prompt, byte[] packet)
        {
            var response = DuelHost.TranslatePacket(prompt, packet) ?? prompt.Fallbacks.FirstOrDefault() ?? packet;
            host.Respond(prompt, response);
        }

        private HashSet<int>? DestructionPicks(DuelHost? host, Prompt prompt, DynamicCard[]? cards, int hint, int minimum) =>
            DestructionTargets.Allowed(cards, hint, minimum, host?.LastChosenCardCode(prompt.Player) ?? 0,
                prompt.Player == 0 && _evaluator.MstOwnFutureFusion && host?.Phase == (int)DuelPhase.Draw);

        // The engine only offers Icarus when a Winged Beast can be tributed. Require two of our
        // cards as potential targets before treating a set Icarus as a threat worth clearing.
        internal static int IcarusActivationIndex(Prompt prompt, DuelHost host)
        {
            if (prompt.Player != 1 || prompt.Data is not SelectChainData { Forced: false, SelectableCards: { } chains })
                return -1;
            int index = Array.FindIndex(chains, c => SearchHost.Is(c.ID, IcarusAttack));
            return index >= 0 && DestructionTargets.CanActivate(host, 1, IcarusAttack, false) ? index : -1;
        }

        private (byte[] Packet, string Label)? IcarusReply(Prompt prompt, DuelHost host, Random rng)
        {
            if (prompt.Player != 1)
                return null;
            if (host.TurnPlayer == 0 && host.Phase == (int)DuelPhase.End && IcarusActivationIndex(prompt, host) is var index && index >= 0)
                return (BitConverter.GetBytes(index), "activate in our End Phase");
            if (prompt.Data is not SelectCardData { Minimum: 2, Maximum: 2, SelectableCards: { } cards } pick ||
                pick.SelectionHint is not ((int)DHint.DESTROY or (int)DHint.TARGET) ||
                !SearchHost.Is(host.LastChosenCardCode(1), IcarusAttack))
                return null;

            var candidates = cards.Select((card, index) => (Card: card, Index: index))
                .Where(c => c.Card.CurrentCoordinates.Controller == 1).ToList();
            // The prompt shows the legal targets from the opponent's side. Cards hidden to them share a
            // value by zone, so the identity of a set card cannot decide which of those targets they pick.
            var targets = candidates.OrderByDescending(c => _evaluator.IcarusTargetLoss(c.Card))
                .ThenBy(c => candidates.Count > 2 && (c.Card.Position & 0x5) == 0 ? rng.Next() : 0).Take(2).ToList();
            return targets.Count == 2
                ? (new byte[] { 2, (byte)targets[0].Index, (byte)targets[1].Index },
                    string.Join(" and ", targets.Select(t =>
                    {
                        var at = t.Card.CurrentCoordinates;
                        return $"{(at.Location == (byte)CardLocation.MonsterZone ? "M" : "S")}{at.Sequence + 1}";
                    })))
                : null;
        }

        private byte[] ProtectDestructionPick(DuelHost host, Prompt prompt, byte[] packet)
        {
            var allowed = prompt.Data switch
            {
                SelectCardData pick => DestructionPicks(host, prompt, pick.SelectableCards, pick.SelectionHint, pick.Minimum),
                SelectUnselectCardData pick => DestructionPicks(host, prompt, pick.SelectableCards, pick.SelectionHint, Math.Min(1, pick.Minimum)),
                _ => null
            };
            if (allowed == null || packet.Length < 2 || packet.Skip(1).All(i => allowed.Contains(i)))
                return packet;
            var targets = packet.Skip(1).Where(i => allowed.Contains(i)).Concat(allowed.Select(i => (byte)i))
                .Distinct().Take(packet[0]).ToList();
            targets.Insert(0, (byte)targets.Count);
            return targets.ToArray();
        }

        /// <summary>What playing a plan out in the engine showed: lines tried, lines where every step was on offer, lines that
        /// ended with their LP at 0 within our turn, and the first step that wasn't on offer (with its line count).</summary>
        internal sealed record LineCheck(int Lines, int Completed, int Lethal, string? Broke, int BrokeLines);

        /// <summary> Plays a plan out on the engine before it's adopted: from this decision, our main / battle
        /// steps in order (the first one included), the picks between them by our brain, the rest of our turn by
        /// our brain; they pass every chance to respond (whether they can stop it is the push roll's question, not
        /// this one). Checks that each step is actually on offer when its turn comes (the rules engine knows what
        /// the brain's arithmetic doesn't: Lyla in defence after her effect can't attack) and, for a lethal plan,
        /// that their LP really reach 0. <paramref name="match"/> finds a step's live option among the offered
        /// keys.
        /// </summary>
        public LineCheck CheckLine(IReadOnlyList<PlanStep> steps, Func<PlanStep, IReadOnlyCollection<string>, string?> match, int lines, int seed)
        {
            using var stateScope = StateTuning.Use(State);
            SearchHost.Register(_view.AllKnownIds());
            var engine = EnginePool.TryTake(out var pooled) ? pooled : new PuzzleEngine(SearchHost.Cards, SearchHost.Scripts, seed);
            using var giveBack = new PoolReturn(engine);
            var brain = _brainFactory?.Invoke();
            int completed = 0, lethal = 0, tried = 0;
            var broke = new Dictionary<string, int>();
            for (int i = 0; i < lines; i++)
            {
                var rng = new Random(seed * 31 + i);
                var position = _view.Determinize(rng);
                var host = engine.Load(engine.PositionLua(position, _view.FirstTurnOfDuel ? DuelHost.PuzzleFlags & ~0x02UL : DuelHost.PuzzleFlags), out _);
                if (host == null)
                    continue;
                host.MidTurn = position.BuildMidTurnStart();
                tried++;
                try
                {
                    AttachBrain(brain, host);
                    host.SetLifePoints(position.LifePoints[0], position.LifePoints[1]);
                    var line = new MctsPolicy.LineState();
                    bool rootReached = false, autoBattle = _view.InBattlePhase, setWindowChosen = false;
                    int positionWindowPhase = -1; // the turn and Main Phase (turn * 0x10000 + phase) in which the line opened the position window (SearchMoveRules), or -1
                    int next = 0;
                    string? stop = null;
                    int checkPrompts = 0;
                    Prompt? prompt;
                    // NextPrompt(n) stops when turn n *begins*: SearchTurn + 1 plays our whole turn and stops at theirs.
                    while ((prompt = host.NextPrompt(SearchTurn + 1)) != null && stop == null)
                    {
                        if (++checkPrompts > MaxPromptsPerLine) { stop = "over 3000 prompts (a loop)"; break; }
                        if (prompt.Attempts > 0)
                        {
                            int fallback = prompt.Attempts - 1;
                            if (fallback >= prompt.Fallbacks.Count) { stop = $"no valid answer to {prompt.State}"; break; }
                            host.Respond(prompt, prompt.Fallbacks[fallback]);
                            continue;
                        }
                        bool ours = prompt.Player == 0;
                        if (ours && !rootReached)
                        {
                            if (autoBattle && prompt.State == BotState.SelectIdleCmd && ((IdleCmdData)prompt.Data).CanBattlePhase)
                            {
                                autoBattle = false;
                                Answer(host, prompt, SearchActions.Packet((int)MainAction.ToBattlePhase, 0));
                                continue;
                            }
                            rootReached = SameRootState(prompt.State);
                            if (rootReached)
                                host.HideUnseenDeckReveals();
                        }
                        if (!rootReached && Passive(prompt) is { } pass)
                        {
                            Answer(host, prompt, pass);
                            continue;
                        }
                        // Their side passes: no responses (see above), except the one set card the search's lines fire too: a War Chariot we
                        // know negates our first monster effect worth negating (user, 2026-12-08), so a routine that rests on that effect
                        // isn't adopted on a check that never sees it negated.
                        host.TheirSetCardsStayDown = rootReached && _evaluator.PricesTheirSetCards;
                        if (!ours && rootReached && MctsPolicy.OpponentTactic(prompt, host, line, _evaluator) is { Reason: MctsPolicy.ChariotReason } chariot)
                        {
                            Answer(host, prompt, chariot.Packet);
                            continue;
                        }
                        if (!ours)
                        {
                            Answer(host, prompt, Passive(prompt) ?? MctsPolicy.Answer(prompt, rng, line, host));
                            continue;
                        }
                        // Our main / battle decisions: the plan's steps while there are any, then our brain.
                        if (rootReached && next < steps.Count && prompt.State is BotState.SelectIdleCmd or BotState.SelectBattleCmd)
                        {
                            var step = steps[next];
                            var options = OptionsFor(prompt, true, rng, host, setWindowChosen, positionWindowPhase == host.Turn * 0x10000 + host.Phase, brain: brain) ?? new List<Option>();
                            var key = step.State == prompt.State ? match(step, options.Select(o => o.Key).ToList()) : null;
                            if (key != null && !MoveRules.PlanStepAllowed(key, host))
                                key = null;
                            if (key == null)
                            {
                                stop = $"step {next + 1} ({step.Label}) not on offer";
                                break;
                            }
                            next++;
                            if (key.StartsWith("3:", StringComparison.Ordinal) || key.StartsWith("4:", StringComparison.Ordinal))
                                setWindowChosen = true;
                            var stepPacket = options.First(o => o.Key == key).Packet;
                            if (OpensPositionWindow(prompt, stepPacket, host))
                                positionWindowPhase = host.Turn * 0x10000 + host.Phase;
                            Answer(host, prompt, stepPacket);
                            continue;
                        }
                        var answer = MoveRules.ForcedSearchPick(prompt, host) is byte gardna
                            ? new byte[] { 1, gardna }
                            : brain?.Decide(prompt) ?? MctsPolicy.Answer(prompt, rng, line, host);
                        if (prompt.State is BotState.SelectIdleCmd or BotState.SelectBattleCmd or BotState.SelectPosition &&
                            OptionsFor(prompt, true, rng, host, setWindowChosen, positionWindowPhase == host.Turn * 0x10000 + host.Phase, brain: brain)
                                is { Count: > 0 } legal)
                        {
                            var matched = brain != null ? AskAgainIfRefused(brain, prompt, legal, answer).Proposed : MatchOption(legal, answer, prompt.State);
                            answer = (matched ?? RolloutFallback(legal)).Packet;
                        }
                        if (prompt.Data is IdleCmdData && answer.Length >= 2 &&
                            (BitConverter.ToUInt16(answer, 0) is (ushort)MainAction.SetMonster or (ushort)MainAction.SetSpell))
                            setWindowChosen = true;
                        if (OpensPositionWindow(prompt, answer, host))
                            positionWindowPhase = host.Turn * 0x10000 + host.Phase;
                        Answer(host, prompt, answer);
                    }
                    if (stop == null && next < steps.Count)
                        stop = !rootReached ? "the position never reached our decision" : $"the turn ended before step {next + 1} ({steps[next].Label})";
                    if (stop != null)
                        broke[stop] = broke.GetValueOrDefault(stop) + 1;
                    else
                        completed++;
                    if (host.LifePoints(1) <= 0 || host.Result is { Winner: 0 })
                        lethal++;
                }
                catch (Exception ex)
                {
                    broke[$"failed: {ex.Message}"] = broke.GetValueOrDefault($"failed: {ex.Message}") + 1;
                }
                finally
                {
                    host.Dispose();
                }
            }
            var worst = broke.OrderByDescending(kv => kv.Value).FirstOrDefault();
            return new LineCheck(tried, completed, lethal, worst.Key, worst.Value);
        }

        // ---------------------------------------------------------------- tree answers


        /// <summary>Most answers to one multi-card selection listed at once (the rest are sampled afresh per line).</summary>
        [Tunable("Most answers to one multi-card selection listed at once (the rest are sampled afresh per line).", Section = "Search")]
        private static readonly Tuned<int> MaxPickOptions = new(64);

        /// <summary>Most cards a pick may offer and still be a decision of the tree. Several-card picks are sampled
        /// (MaxPickOptions).</summary>
        [Tunable("Most cards a pick may offer and still be a decision of the tree (was 12; user, 2026-11-15: \"this should be unlimited, or like 80 or fewer if a limit is truly needed\"). Several-card picks are sampled (MaxPickOptions).", Section = "Search")]
        private static readonly Tuned<int> MaxTreePickCards = new(80);

        private static List<Option> Picks(List<SearchActions.Pick> picks) => picks.Select(p => new Option(p.Key, p.Label, p.Packet)).ToList();

        private SearchMoveRules? _moveRules;

        /// <summary>The card rules for this search's moves (Brains/SearchRules/SearchMoveRules): the search itself knows no card.</summary>
        private SearchMoveRules MoveRules => _moveRules ??= new SearchMoveRules(_view, State, GladiatorSetForRoutine,
            TurnNotReplayed, EffectUsed, RootTurn, _evaluator.BackrowDoomRule, _evaluator.MstOwnFutureFusion)
        {
            Evaluator = _evaluator, ClearingHandForAllure = ClearingHandForAllure,
        };

        /// <summary>Checking the brain's desperate Allure of Darkness routine: its sets may come before its other plays (SearchMoveRules).</summary>
        public bool ClearingHandForAllure { get; init; }

        private static Option ToOption(MoveOption o) => new(o.Key, o.Label, o.Packet, o.MandatoryReason);
        private static MoveOption ToMove(Option o) => new(o.Key, o.Label, o.Packet, o.MandatoryReason);

        /// <summary>
        /// The answers the search may give at a prompt: every answer on offer, then the card rules (SearchMoveRules) take away what
        /// they forbid and mark what they force. Generic: no card is named here.
        /// </summary>
        /// <param name="ourTurn">Our own decision in our turn: drop field effects we already used this turn, and moves the deck bans.</param>
        // The worst point of a line for one of their traps: its cost there (BoardEvaluator's exposures), and what baiting it was
        // worth. Only a moment that could draw the trap out (a summon for Torrential, an attack for the rest) can bait, and not
        // when something worth more to them was in front of it at another point of the line.
        private struct Exposure
        {
            private bool _met, _drawn;
            private double _drawnCost;
            private BoardEvaluator.TrapBait _bait;
            public double Cost;
            public readonly BoardEvaluator.TrapBait Bait => _drawn && _drawnCost >= Cost - 0.01 ? _bait : default;

            public void Note(double cost, BoardEvaluator.TrapBait bait, bool draws)
            {
                if (!_met || cost > Cost)
                    (_met, Cost) = (true, cost);
                if (draws && (!_drawn || cost > _drawnCost || cost == _drawnCost && bait.Priced < _bait.Priced))
                    (_drawn, _drawnCost, _bait) = (true, cost, bait);
            }
        }

        private List<Option>? OptionsFor(Prompt prompt, bool ourTurn, Random rng, DuelHost? host = null, bool setWindowChosen = false, bool positionWindowChosen = false,
            SearchBrain? brain = null, bool setPlanDone = false)
        {
            switch (prompt.Data)
            {
                case IdleCmdData idle:
                {
                    var rules = MoveRules.ForMain(prompt, idle, ourTurn, host, setWindowChosen, positionWindowChosen, setPlanDone);
                    var blockedRemoval = MctsPolicy.BlockedRemovalActivations(host, prompt.Player, idle.ActivableCards,
                        prompt.Player == 0 && _evaluator.MstOwnFutureFusion);
                    var choices = SearchActions.Idle(idle, ourTurn && UsedEffects == null ? _usedThisTurn : null, rules.Allowed)
                        .Where(c => c.Response.Action != MainAction.Activate || !blockedRemoval.Contains(c.Response.Index))
                        .Where(c => !ourTurn || UsedEffects == null || c.Response.Action != MainAction.Activate || !(c.Key.Contains("@0.4.") || c.Key.Contains("@0.8.")) ||
                                    !long.TryParse(c.Key[(c.Key.LastIndexOf(':') + 1)..], out long desc) || !EffectUsed(SearchActions.KeyCardId(c.Key), desc))
                        .Where(c => c.Response.Action != MainAction.ShuffleHand)
                        .Where(c => !ourTurn || MayChoose == null || c.Response.Action is MainAction.ToBattlePhase or MainAction.ToEndPhase ||
                                    MayChoose(SearchActions.KeyCardId(c.Key), c.Response.Action))
                        .ToList();
                    if (ourTurn && prompt.Player == 0 && brain != null)
                    {
                        var blocked = brain.BlockedIdleMoves(prompt, idle);
                        choices.RemoveAll(choice => blocked.Contains((choice.Response.Action, choice.Response.Index)));
                    }
                    return rules.Finish(choices)
                        .Select(x => new Option(x.Choice.Key, x.Choice.Label, SearchActions.Packet(x.Choice.Response), x.Reason)).ToList();
                }
                case BattleCmdData battle:
                {
                    var blockedRemoval = MctsPolicy.BlockedRemovalActivations(host, prompt.Player, battle.ActivableCards,
                        prompt.Player == 0 && _evaluator.MstOwnFutureFusion);
                    return SearchActions.Battle(battle)
                        .Where(c => c.Response.Action != BattleAction.Activate || !blockedRemoval.Contains(c.Response.Index))
                        .Where(c => SearchMoveRules.BattleAllowed(prompt, battle, c) && MoveRules.BattleActivationAllowed(prompt, battle, c, host) &&
                                    !MoveRules.WabokuStopsAttacks(prompt, c, host))
                        .Select(c => new Option(c.Key, c.Label, SearchActions.Packet(c.Response))).ToList();
                }
                // Card picks, single or several (Brionac's discards and targets). No "cancel" for an attack target:
                // whether to attack is decided at the battle prompt.
                case SelectCardData select when (select.SelectableCards?.Length ?? 0) is var n && n > 0 && n <= MaxTreePickCards:
                {
                    if (host != null && MoveRules.ForcedSearchPick(prompt, host) is byte forced)
                        return Picks(SearchActions.CardPicks(select.SelectableCards!, 1, 1, false)
                            .Where(pick => pick.Indexes[0] == forced).ToList());
                    bool attackTarget = select.SelectionHint == (int)DHint.ATTACKTARGET;
                    var picks = Picks(SearchActions.CardPicks(select.SelectableCards!, attackTarget ? Math.Max(1, select.Minimum) : select.Minimum, select.Maximum,
                        select.Cancelable && !attackTarget && prompt.Player != 0, rng, MaxPickOptions,
                        DestructionPicks(host, prompt, select.SelectableCards, select.SelectionHint, select.Minimum))).Select(ToMove).ToList();
                    picks = SearchMoveRules.DiscardPicks(prompt, select.SelectionHint, select.SelectableCards!, picks, host);
                    picks = SearchMoveRules.FutureFusionPicks(prompt, select.SelectionHint, select.SelectableCards!, picks);
                    picks = MoveRules.EffectPicks(prompt, select, picks, host, ourTurn);
                    if (prompt.Player != 0 && host != null && select.Minimum == 1 && select.Maximum == 1 &&
                        select.SelectionHint is (int)DHint.DESTROY or (int)DHint.RTOHAND)
                    {
                        var useful = picks.Where(pick => pick.Packet is [1, var index] && index < select.SelectableCards!.Length &&
                            MctsPolicy.IsUsefulRemovalTarget(host, prompt.Player, select.SelectionHint, select.SelectableCards[index])).ToList();
                        if (useful.Count > 0)
                            picks = useful;
                    }
                    return picks.Select(ToOption).ToList();
                }
                case SelectTributeData tribute when (tribute.SelectableCards?.Length ?? 0) is var n && n > 0 && n <= MaxTreePickCards:
                    return Picks(SearchActions.CardPicks(tribute.SelectableCards!, tribute.Minimum, tribute.Maximum, false, rng, MaxPickOptions));
                case SelectUnselectCardData unselect when (unselect.SelectableCards?.Length ?? 0) is var n && n > 0 && n <= MaxTreePickCards:
                    // Our own cost pick can't be cancelled in a line: "cancel" only where it finishes a selection.
                {
                    var picks = Picks(SearchActions.CardPicks(unselect.SelectableCards!, Math.Min(unselect.Minimum, 1), 1,
                        unselect.Minimum == 0 || unselect.Cancelable && prompt.Player != 0,
                        allowed: DestructionPicks(host, prompt, unselect.SelectableCards, unselect.SelectionHint, Math.Min(1, unselect.Minimum)))).Select(ToMove).ToList();
                    picks = SearchMoveRules.FutureFusionPicks(prompt, unselect.SelectionHint, unselect.SelectableCards!, picks);
                    return SearchMoveRules.DiscardPicks(prompt, unselect.SelectionHint, unselect.SelectableCards!, picks, host)
                        .Select(ToOption).ToList();
                }
                // Our sum (Machina Fortress's discard, fusion materials): one option per card, keyed as Omega's
                // one-card-at-a-time prompt keys it (the live decision is a SelectUnselectCard), answered with a
                // valid sum that includes that card.
                case SelectSumData sum when prompt.Player == 0 && (sum.SelectableCards?.Length ?? 0) > 0:
                {
                    var cards = sum.SelectableCards!;
                    static int Param(DynamicCard c) => c.OpParam1 | (c.OpParam2 << 16);
                    var must = (sum.MandatoryCards ?? Array.Empty<DynamicCard>()).Select(Param).ToList();
                    var all = cards.Select(Param).ToList();
                    var list = new List<Option>();
                    // The root is a later card of Omega's one-card-at-a-time pick (TurnReplay.RootSumPrePicks): the cards our earlier
                    // answers took are in every sum, and each option is one more card.
                    if (FromTurnStart?.RootSumPrePicks is { Count: > 0 } prePicks)
                    {
                        static string Loose(DynamicCard c) => SearchActions.LooseKey($"card:{SearchActions.CardKey(c)}")[5..];
                        var fixedAt = new List<int>();
                        foreach (string pre in prePicks)
                        {
                            int at = Enumerable.Range(0, cards.Length).FirstOrDefault(i => !fixedAt.Contains(i) && Loose(cards[i]) == pre, -1);
                            if (at < 0)
                                break;
                            fixedAt.Add(at);
                        }
                        if (fixedAt.Count == prePicks.Count)
                        {
                            var rest = Enumerable.Range(0, cards.Length).Where(i => !fixedAt.Contains(i)).ToList();
                            var mustWith = must.Concat(fixedAt.Select(i => all[i])).ToList();
                            var restParams = rest.Select(i => all[i]).ToList();
                            for (int j = 0; j < rest.Count; j++)
                                if (DuelSim.Engine.SumSolver.FindWith(mustWith, restParams, j, sum.Sum, Math.Max(0, sum.Minimum - fixedAt.Count),
                                        Math.Max(1, sum.Maximum - fixedAt.Count), sum.MustBeExactValue) is { } more)
                                {
                                    var picked = fixedAt.Concat(more.Select(x => rest[x])).ToList();
                                    var one = SearchActions.CardPicks(new[] { cards[rest[j]] }, 1, 1, false)[0];
                                    list.Add(new Option(one.Key, one.Label, new[] { (byte)picked.Count }.Concat(picked.Select(x => (byte)x)).ToArray()));
                                }
                            return list.GroupBy(o => o.Key).Select(g => g.First()).ToList();
                        }
                    }
                    for (int i = 0; i < cards.Length; i++)
                        if (DuelSim.Engine.SumSolver.FindWith(must, all, i, sum.Sum, sum.Minimum, sum.Maximum, sum.MustBeExactValue) is { } picked)
                        {
                            var one = SearchActions.CardPicks(new[] { cards[i] }, 1, 1, false)[0];
                            list.Add(new Option(one.Key, one.Label, new[] { (byte)picked.Count }.Concat(picked.Select(x => (byte)x)).ToArray()));
                        }
                    return list.GroupBy(o => o.Key).Select(g => g.First()).ToList();
                }
                case SelectChainData chain:
                {
                    var cards = chain.SelectableCards ?? Array.Empty<DynamicCard>();
                    var descs = chain.Descriptions ?? Array.Empty<int>();
                    var list = new List<MoveOption>();
                    if (!chain.Forced)
                        list.Add(new MoveOption("pass", "don't chain", BitConverter.GetBytes(-1)));
                    foreach (int i in MctsPolicy.ChainChoices(host, prompt.Player, cards, chain.Forced,
                        prompt.Player == 0 && _evaluator.MstOwnFutureFusion, descs))
                    {
                        // A once-per-turn effect of ours already used this turn (the rebuilt card forgot): as at main decisions.
                        if (ourTurn && prompt.Player == 0 && !chain.Forced &&
                            (UsedEffects != null ? EffectUsed(cards[i].ID, i < descs.Length ? descs[i] : 0) : _usedThisTurn.Contains(cards[i].ID)) &&
                            cards[i].CurrentCoordinates.Location is (byte)CardLocation.MonsterZone or (byte)CardLocation.SpellZone)
                            continue;
                        list.Add(new MoveOption($"chain:{SearchActions.CardKey(cards[i])}:{(i < descs.Length ? descs[i] : 0)}",
                            $"chain {OmegaBotWrapper.Logging.CardNames.Get(cards[i].ID)}", BitConverter.GetBytes(i),
                            chain.Forced ? "the game requires a chain response" : null));
                    }
                    list = list.GroupBy(o => o.Key).Select(g => g.First()).ToList();
                    // A chain can belong to the bot while the opponent is the turn player.
                    bool ownTurn = host == null ? ourTurn : host.TurnPlayer == 0;
                    return MoveRules.ChainOptions(prompt, chain, list, host, ownTurn).Select(ToOption).ToList();
                }
                // "Attack directly?": Omega always attacks directly (and the simulator answers yes whatever is sent): one answer.
                case SelectYesNoData { Description: 31 }:
                    return new List<Option> { new("yes", "yes", new byte[] { 1 }) };
                case SelectEffectYnData effect:
                    if (host != null && !DestructionTargets.CanActivate(host, prompt.Player, effect.EffectCard.ID, false, effect.Description))
                        return new List<Option> { new("no", "decline the effect", new byte[] { 0 }, "no opposing destruction target") };
                    if (MoveRules.EffectAnswer(prompt, effect, host) is { } forcedAnswer)
                        return new List<Option> { ToOption(forcedAnswer) };
                    return new List<Option> { new("yes", "yes", new byte[] { 1 }), new("no", "no", new byte[] { 0 }) };
                case SelectYesNoData:
                    return new List<Option> { new("yes", "yes", new byte[] { 1 }), new("no", "no", new byte[] { 0 }) };
                // A monster's position (plan step 5): a decision of the tree like any other. (Zones aren't: Omega places main monster zones
                // itself whatever the bot answers, and spell/trap zones change nothing.)
                case SelectPositionData { Positions: { Length: > 1 } positions } position:
                    if (prompt.Player == 0 &&
                        ((host == null ? null : CardRuleRegistry.RequiredBoardSummonPosition(position.CardID, positions, host.LifePoints(0),
                            host.Summary(1).Monsters.Where(monster => monster.FaceUp && (host.TurnPlayer == 0 || monster.AttackPosition))
                                .Select(monster => monster.Attack).DefaultIfEmpty(0).Max())) ??
                         CardRuleRegistry.RequiredSummonPosition(position.CardID, positions)) is CardPosition required)
                        return new List<Option> { new($"pos:{(byte)required}", required == CardPosition.FaceUpAttack
                            ? "attack position" : "defence position", new[] { (byte)required }, "summon position rule") };
                    return positions.Select(p => new Option($"pos:{p}", (CardPosition)p switch
                    {
                        CardPosition.FaceUpAttack => "attack position", CardPosition.FaceUpDefence => "defence position",
                        CardPosition.FaceDownDefence => "set (face-down defence)", _ => "face-down attack position",
                    }, new[] { p })).ToList();
                case SelectOptionData option:
                    if (SearchMoveRules.OptionIndex(prompt, option, host) is int index)
                        return new List<Option> { new($"option:{option.Options![index]}", $"option {index + 1}", BitConverter.GetBytes(index)) };
                    return Enumerable.Range(0, option.Options?.Length ?? 0)
                        .Select(i => new Option($"option:{option.Options![i]}", $"option {i + 1}", BitConverter.GetBytes(i))).ToList();
                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// A main / battle decision of ours as a key: the board (our side in full, theirs as far as it's public), and the answers
    /// on offer, which carry what the board doesn't (Normal Summon used, once-per-turn effects spent, the Battle Phase still to
    /// come). Zones and card-id variants are left out (SearchActions.LooseKey), so the real game and a line of the search
    /// reaching the same decision give the same key, however the cards were placed.
    /// </summary>
    internal static class DecisionKey
    {
        internal static int Canon(int code) => SearchHost.CanonicalId(code) is > 0 and var official ? official : code;
        // Built in one go (this runs at every decision of every line); the text is what string.Join over the sorted parts gave.
        private static void AppendIds(System.Text.StringBuilder sb, IEnumerable<int> ids)
        {
            // (Sized for a graveyard when the source has no count: growing from empty showed in profiles.)
            var list = new List<int>(ids.TryGetNonEnumeratedCount(out int count) ? count : 32);
            list.AddRange(ids);
            for (int i = 0; i < list.Count; i++)
                list[i] = Canon(list[i]);
            list.Sort();
            for (int i = 0; i < list.Count; i++)
                (i > 0 ? sb.Append(',') : sb).Append(list[i]);
        }

        private static void AppendSorted(System.Text.StringBuilder sb, IEnumerable<string> parts, char separator)
        {
            var list = new List<string>(parts.TryGetNonEnumeratedCount(out int count) ? count : 16);
            list.AddRange(parts);
            list.Sort(StringComparer.Ordinal);
            for (int i = 0; i < list.Count; i++)
                (i > 0 ? sb.Append(separator) : sb).Append(list[i]);
        }

        internal static IEnumerable<int> EnemyFaceUpCodes(string key)
        {
            int start = key.IndexOf('#') + 1;
            int end = key.IndexOf('+', start);
            if (start == 0 || end < start)
                yield break;
            foreach (string monster in key[start..end].Split(','))
                if (monster.IndexOf(':') is > 0 and var colon && int.TryParse(monster.AsSpan(0, colon), out int code))
                    yield return code;
        }

        internal static IEnumerable<int> EnemyGraveCodes(string key)
        {
            if (key.Split('#') is not [_, var enemy, _] || enemy.Split('|') is not [_, _, var grave])
                yield break;
            foreach (string id in grave.Split(','))
                if (int.TryParse(id, out int code))
                    yield return code;
        }

        private static string Make(BotState state, int[] lp, IEnumerable<int> hand, IEnumerable<string> monsters, IEnumerable<string> spells,
            IEnumerable<int> grave, IEnumerable<string> theirMonsters, int theirSetMonsters, IEnumerable<int> theirSpells, int theirSetSpells,
            IEnumerable<int> theirGrave, IEnumerable<string> options)
        {
            var sb = new System.Text.StringBuilder(512);
            sb.Append(state.ToString()).Append('|').Append(lp[0]).Append('|').Append(lp[1]).Append('|');
            AppendIds(sb, hand);
            sb.Append('|');
            AppendSorted(sb, monsters, ',');
            sb.Append('|');
            AppendSorted(sb, spells, ',');
            sb.Append('|');
            AppendIds(sb, grave);
            sb.Append('#');
            AppendSorted(sb, theirMonsters, ',');
            sb.Append('+').Append(theirSetMonsters).Append('|');
            AppendIds(sb, theirSpells);
            sb.Append('+').Append(theirSetSpells).Append('|');
            AppendIds(sb, theirGrave);
            sb.Append('#');
            AppendSorted(sb, options.Select(SearchActions.DecisionOptionKey), ';');
            return sb.ToString();
        }

        private static string Monster(int code, bool faceUp, bool attack) => faceUp ? $"{Canon(code)}:{(attack ? "a" : "d")}" : "set";

        /// <summary>A decision reached in a line of the search.</summary>
        public static string Of(BotState state, SideSummary ours, SideSummary theirs, IEnumerable<string> options) =>
            Make(state, new[] { ours.LifePoints, theirs.LifePoints }, ours.HandCodes,
                ours.Monsters.Select(m => m.FaceUp ? Monster(m.Code, true, m.AttackPosition) : $"{Canon(m.Code)}:s"),
                ours.SpellCodes.Select(s => $"{Canon(s.Code)}:{(s.FaceUp ? "u" : "s")}"),
                ours.GraveCodes,
                theirs.Monsters.Where(m => m.FaceUp).Select(m => Monster(m.Code, true, m.AttackPosition)), theirs.Monsters.Count(m => !m.FaceUp),
                theirs.SpellCodes.Where(s => s.FaceUp).Select(s => s.Code), theirs.SpellCodes.Count(s => !s.FaceUp),
                theirs.GraveCodes, options);

        /// <summary> A decision of a line as a position for transpositions: the decision key plus what it leaves
        /// out (every monster's current ATK/DEF, both sides' hand and deck sizes), so only truly identical
        /// positions are merged.
        /// </summary>
        public static string Strict(BotState state, SideSummary ours, SideSummary theirs, IEnumerable<string> options)
        {
            static string Stats(SideSummary s) => string.Join(",", s.Monsters.Select(m => $"{Canon(m.Code)}:{m.Attack}/{m.Defense}:{(m.FaceUp ? 1 : 0)}{(m.AttackPosition ? "a" : "d")}")
                .OrderBy(x => x, StringComparer.Ordinal));
            return Of(state, ours, theirs, options) + $"#{Stats(ours)}#{Stats(theirs)}#{ours.Hand}/{ours.Deck}/{theirs.Hand}/{theirs.Deck}";
        }

        /// <summary>The real decision, from what the bot sees.</summary>
        public static string Of(BotState state, SearchView view, IEnumerable<string> options)
        {
            static bool FaceUp(uint position) => (position & 0x5) != 0;
            static bool Attack(uint position) => (position & 0x3) != 0;
            return Make(state, view.LifePoints, view.OwnHand,
                view.OwnMonsters.Select(m => FaceUp(m.Position) ? Monster(m.Code, true, Attack(m.Position)) : $"{Canon(m.Code)}:s"),
                view.OwnSpells.Select(s => $"{Canon(s.Code)}:{(FaceUp(s.Position) ? "u" : "s")}"),
                view.OwnGrave,
                view.EnemyMonsters.Where(m => m.Code > 0 && FaceUp(m.Position)).Select(m => Monster(m.Code, true, Attack(m.Position))),
                view.EnemyMonsters.Count(m => m.Code <= 0 || !FaceUp(m.Position)),
                view.EnemySpells.Where(s => s.Code > 0 && FaceUp(s.Position)).Select(s => s.Code),
                view.EnemySpells.Count(s => s.Code <= 0 || !FaceUp(s.Position)),
                view.EnemyGrave, options);
        }
    }
}
