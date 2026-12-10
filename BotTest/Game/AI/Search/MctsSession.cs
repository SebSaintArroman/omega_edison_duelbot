using BotTest.Game.AI.Brains;
using DuelSim.Engine;
using OmegaBotWrapper.Enum;

namespace BotTest.Game.AI.Search
{
    /// <summary> The MCTS in dead time. A background thread that keeps growing one tree whenever the bot isn't
    /// deciding: between our prompts, the lines behind the move we just sent; with DeadTimePlanning, during their
    /// turn, our next turn. Each decision on the clock finds its node in that tree again (MctsTree.Find). Held
    /// while the bot handles a prompt (it reads the brain's state and has the cores), paused while it searches on
    /// the clock.
    /// </summary>
    internal sealed class MctsSession : IDisposable
    {
        /// <summary>What to search: a search set up as the decision's own was, and where in which tree its lines go.</summary>
        public sealed class Target
        {
            public required string Key;
            public required string Label;
            public required MctsTree Tree;
            public required MctsNode Start;
            public required SearchSettings Settings;
            public required Func<SearchSettings, Mcts> Build;
            /// <summary>Lines played for this target so far.</summary>
            public int Done;
        }

        /// <summary>A wait longer than this adds little to the next decision and only grows the tree in memory.</summary>
        public const int LineCap = 4000;

        private readonly object _lock = new();
        private Target? _target;
        private CancellationTokenSource _round = new();
        private readonly AutoResetEvent _wake = new(false);
        private readonly ManualResetEventSlim _idle = new(true);
        private int _paused;
        private volatile bool _held, _disposed;
        private int _lines;
        private int _seed = Environment.TickCount;

        public MctsSession()
        {
            new Thread(Loop) { IsBackground = true, Name = "mcts dead time", Priority = ThreadPriority.BelowNormal }.Start();
        }

        /// <summary>The tree being grown now (to find a decision's node in), or null.</summary>
        public MctsTree? Tree
        {
            get { lock (_lock) return _target?.Tree; }
        }

        /// <summary>Search this from now on (the same key and node again changes nothing). Null stops.</summary>
        public void SetTarget(Target? target)
        {
            lock (_lock)
            {
                if (target?.Key == _target?.Key && target?.Start == _target?.Start)
                    return;
                _target = target;
                _round.Cancel();
            }
            _wake.Set();
        }

        /// <summary>A decision is being searched on the clock: stop (what the round found stays in the tree).</summary>
        public void Pause()
        {
            Interlocked.Increment(ref _paused);
            Stop();
        }

        public void Resume()
        {
            if (Interlocked.Decrement(ref _paused) <= 0)
            {
                Interlocked.Exchange(ref _paused, 0);
                _wake.Set();
            }
        }

        /// <summary>A prompt arrived: stop until Release. Returns the lines played since the last call.</summary>
        public int Hold()
        {
            _held = true;
            Stop();
            return Interlocked.Exchange(ref _lines, 0);
        }

        /// <summary>The prompt is answered: carry on with the target.</summary>
        public void Release()
        {
            _held = false;
            _wake.Set();
        }

        private void Stop()
        {
            lock (_lock)
                _round.Cancel();
            _idle.Wait(TimeSpan.FromMilliseconds(300));
        }

        public void Dispose()
        {
            _disposed = true;
            lock (_lock)
                _round.Cancel();
            _wake.Set();
        }

        private void Loop()
        {
            while (!_disposed)
            {
                Target? target;
                CancellationToken ct;
                lock (_lock)
                {
                    target = Volatile.Read(ref _paused) == 0 && !_held && _target is { Done: < LineCap } open ? open : null;
                    if (_round.IsCancellationRequested)
                        _round = new CancellationTokenSource();
                    ct = _round.Token;
                    if (target != null)
                        _idle.Reset();
                }
                if (target == null)
                {
                    _wake.WaitOne(TimeSpan.FromSeconds(1));
                    continue;
                }
                try
                {
                    var search = target.Build(target.Settings with { BudgetMs = 0, MaxIterations = LineCap - target.Done });
                    var outcome = search.Run(Interlocked.Increment(ref _seed), ct, ThreadPriority.BelowNormal);
                    target.Done += outcome.Iterations;
                    Interlocked.Add(ref _lines, outcome.Iterations);
                    // A board whose position can't be built, or a round that played nothing: don't spin on it.
                    if (!ct.IsCancellationRequested && (outcome.Iterations == 0 ||
                        outcome.Failures == outcome.Iterations && outcome.FirstFailure?.StartsWith("position") == true))
                        lock (_lock)
                            if (_target == target)
                                _target = null;
                }
                catch
                {
                    // A failed round loses only itself; wait a moment before the next.
                    _wake.WaitOne(TimeSpan.FromMilliseconds(500));
                }
                finally
                {
                    _idle.Set();
                }
            }
        }
    }
}
