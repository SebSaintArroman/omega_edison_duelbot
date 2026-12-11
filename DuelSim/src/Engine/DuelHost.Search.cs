using OmegaBotWrapper.States;
using DuelSim.Data;
using DuelSim.Native;
using BotTest.Game.AI.Brains;
using OmegaBotWrapper.Enum;
using static BotTest.Game.AI.CardId;

namespace DuelSim.Engine;

/// <summary>
/// Search mode: a duel built from a position (a generated puzzle script) and driven one prompt at a time by the caller
/// instead of by bots over the emulated API. Used by the bots' play search (BotTest/Game/AI/Search) as their own
/// mini simulator: Omega only shows a bot the board, so the bot rebuilds it here and plays candidate lines forward.
/// </summary>
internal sealed partial class DuelHost
{
    /// <summary> Puzzle duel flags: Omega's (Edison) rules, and the first (rebuilt) turn may attack. Without
    /// DUEL_1ST_TURN_DRAW: the rebuilt position starts on engine turn 1, and with that flag the engine drew a card
    /// there, so every line played with one card more than the real hand and no tree node was ever found again. A
    /// projected next turn deals its own draw (SearchView.DrawsAtStart).
    /// </summary>
    public const ulong PuzzleFlags = (Ocg.DuelModeEdison & ~Ocg.Duel1stTurnDraw) | 0x02 /* DUEL_ATTACK_FIRST_TURN */;

    private bool _searchStarted;
    private static readonly StreamWriter? MessageLog = Environment.GetEnvironmentVariable("DUELSIM_MSGLOG") is { } log ? new StreamWriter(log) { AutoFlush = true } : null;
    /// <summary>For a saved-board check: every engine message of every line, hashed (one thread).</summary>
    public static readonly bool HashMessages = Environment.GetEnvironmentVariable("DUELSIM_RESEED") == "1";
    public static long MessageHash = unchecked((long)14695981039346656037UL);
    private bool _ownsDuel = true;

    /// <summary>Set before the first NextPrompt: the duel starts inside the turn, at the decision (MidTurnStart), instead of at turn 1.</summary>
    internal MidTurnStart? MidTurn { get; set; }

    /// <summary>Why the mid-turn start failed (the line can't be played), or null.</summary>
    internal string? MidTurnFailure { get; private set; }

    private DuelHost(CardStore cards, OcgDuel duel, int seed)
    {
        _cards = cards;
        _rng = new Random(seed);
        _duel = duel;
        _ownsDuel = false;
        Decks = new[] { new DeckList("searcher", Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>()),
                        new DeckList("opponent", Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>()) };
    }

    /// <summary>A search duel on an engine duel the caller owns (PuzzleEngine).</summary>
    internal static DuelHost OnEngine(CardStore cards, OcgDuel duel, int seed) => new(cards, duel, seed);
}

/// <summary>
/// One engine duel reused for line after line of a search (one per search thread). Building an engine duel costs far
/// more than playing two turns in it (the base scripts, then every card script); a puzzle's Debug.ReloadFieldBegin
/// wipes the field, cards and effects but keeps the loaded scripts, so the next position loads on the same duel.
/// Once-per-duel script setup (aux.GlobalCheck) is re-armed before each position, and the duel is rebuilt from scratch
/// every <see cref="RebuildEvery"/> lines to cap anything a wipe leaves behind.
/// </summary>
internal sealed class PuzzleEngine : IDisposable
{
    /// <remarks>Idle warm-up proactively rebuilds engines that are more than halfway to this limit.</remarks>
    public const int RebuildEvery = 2000;

    // Re-arms the card scripts' once-per-duel setup (s.global_check, see aux.GlobalCheck in utility.lua): each line
    // is a new epoch, and the helper runs a script's setup once per epoch. The old re-arm walked every global table
    // each line.
    private static readonly string RearmSetup =
        "_st_epoch=1\n" +
        "function Auxiliary.GlobalCheck(s,func) if s.global_check~=_st_epoch then s.global_check=_st_epoch func() end end\n" +
        BotTest.Game.AI.Search.SearchPosition.BlindRevealSetup +
        BotTest.Game.AI.Search.SearchPosition.RebuildHooksSetup;
    private const string Rearm = "_st_epoch=(_st_epoch or 0)+1\n";

    private readonly CardStore _cards;
    private readonly ScriptStore _scripts;
    private readonly Random _rng;
    private readonly System.Text.StringBuilder _positionLua = new(8192);
    private OcgDuel? _duel;
    private int _uses;
    private string? _engineError;
    private uint[]? _pool; // the pool the saved duel was made with
    private ulong _poolFlags;
    private static readonly bool FreshEveryLine = Environment.GetEnvironmentVariable("DUELSIM_FRESH") == "1";
    private bool _failed; // a line failed since the duel was made: only a restore makes it usable again
    public static long SavedBytes;
    /// <summary>For a saved-board check: lines without a saved duel also get their own engine seed.</summary>
    public static readonly bool ReseedLines = Environment.GetEnvironmentVariable("DUELSIM_RESEED") == "1";

    /// <summary>After a line that went wrong: a saved duel is put back anyway, else the next Load builds a fresh one.</summary>
    public void LineFailed()
    {
        if (_pool == null)
            Discard();
        else
            _failed = true;
    }

    /// <summary>The first script error since the position was loaded, or null.</summary>
    public string? EngineError => _engineError;

    public PuzzleEngine(CardStore cards, ScriptStore scripts, int seed)
    {
        _cards = cards;
        _scripts = scripts;
        _rng = new Random(seed);
    }

    internal string PositionLua(BotTest.Game.AI.Search.SearchPosition position, ulong flags, bool ownDeckFirst = false) =>
        position.ToLua(flags, ownDeckFirst, _positionLua);

    /// <summary>
    /// A duel laid out by a puzzle script (Debug.ReloadFieldBegin ... Debug.ReloadFieldEnd), starting at turn 1 of
    /// player 0 with no opening draw. Null (with the reason) when the engine rejects the script. The previous line's
    /// DuelHost must be done with: this reuses its engine duel.
    /// </summary>
    public DuelHost? Load(string puzzle, out string? error, uint[]? pool = null, ulong poolFlags = 0)
    {
        error = null;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        bool fresh = false;
        if (_duel == null || _uses >= RebuildEvery || FreshEveryLine || _failed && pool == null)
        {
            _duel?.Dispose();
            var seeds = new ulong[4];
            for (int i = 0; i < 4; i++)
                seeds[i] = ReseedLines ? (ulong)i + 1 : (ulong)_rng.NextInt64();
            _duel = OcgDuel.Create(_cards, _scripts, seeds, DuelHost.PuzzleFlags, startingHand: 0);
            _duel.EngineLog += text => { if (text.StartsWith("[error]")) _engineError ??= text; };
            _uses = 0;
            WarmedFor = 0; // a fresh duel has no scripts loaded yet
            _pool = null;
            _failed = false;
            fresh = true;
        }
        _uses++;
        long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        SearchTimings.Add(ref SearchTimings.Create, t1 - t0);
        _engineError = null;
        string rearm = fresh ? RearmSetup : Rearm;
        if (pool != null && (_pool != pool || poolFlags != _poolFlags))
        {
            // Extra search runs on the same position deal from the same pool. Keep the saved Lua
            // state and its prebuilt cards when the flags and all the card counts match.
            if (_pool != null && poolFlags == _poolFlags && pool.AsSpan().SequenceEqual(_pool))
                _pool = pool;
            else
            {
                // From the last decision's saved duel, not from where its last line stopped.
                if (_pool != null)
                    _duel.Restore(new ulong[] { 1, 2, 3, 4 });
                _duel.LoadScriptText("search-rearm.lua", rearm);
                long saved = _duel.PoolAndSave(pool, poolFlags);
                SavedBytes = saved;
                _pool = saved > 0 ? pool : null;
                _poolFlags = poolFlags;
            }
        }
        if (pool != null || ReseedLines)
        {
            var seeds = new ulong[4];
            for (int i = 0; i < 4; i++)
                seeds[i] = (ulong)_rng.NextInt64();
            if (_duel.Restore(seeds) > 0)
                _uses = 1; // nothing builds up in a duel that is put back every line
            if (pool != null && _pool == pool)
                rearm = "";
        }
        SearchTimings.Add(ref SearchTimings.Restore, System.Diagnostics.Stopwatch.GetTimestamp() - t1);
        if (!_duel.LoadScriptText("search-position.lua", rearm + puzzle))
        {
            error = _engineError ?? "the engine rejected the position script";
            // Don't reuse a duel in an unknown state.
            _duel.Dispose();
            _duel = null;
            return null;
        }
        SearchTimings.Add(ref SearchTimings.Puzzle, System.Diagnostics.Stopwatch.GetTimestamp() - t1);
        if (SearchTimings.MeasurePuzzleParse)
        {
            // Lua compiles the whole chunk but skips its body at runtime. Run after the real load so
            // this probe does not warm Lua's string table for the position it measures.
            string probe = "if false then\n" + puzzle + "\nend\n";
            long parseStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_duel.LoadScriptText("search-position-parse-probe.lua", probe))
                SearchTimings.Add(ref SearchTimings.PuzzleParse, System.Diagnostics.Stopwatch.GetTimestamp() - parseStart);
            else
                Interlocked.Increment(ref SearchTimings.PuzzleParseFailures);
        }
        return DuelHost.OnEngine(_cards, _duel, _rng.Next());
    }

    /// <summary>Lines played on the current engine duel since it was built.</summary>
    public int Uses => _uses;

    /// <summary>Which card set this duel's scripts were warmed for (TurnSearch.WarmUp), 0 = none.</summary>
    public int WarmedFor { get; set; }

    /// <summary>Drops the engine duel (after a line that went wrong): the next Load builds a fresh one.</summary>
    public void Discard()
    {
        _duel?.Dispose();
        _duel = null;
        _pool = null;
        WarmedFor = 0;
    }

    public void Dispose() => Discard();
}

internal sealed partial class DuelHost
{
    /// <summary>In the searching bot's lines its opponent never activates a face-down trap or quick-play: the score prices
    /// them instead (BoardEvaluator.PricesTheirSetCards).</summary>
    internal bool TheirSetCardsStayDown { get; set; }

    /// <summary>
    /// Runs the duel to the next decision that needs an answer (answering the automatic ones itself). Null when the duel
    /// is over (Result), the engine is stuck, or turn <paramref name="stopAtTurn"/> has begun. A prompt the engine rejected
    /// comes back again with Attempts &gt; 0: answer it from its Fallbacks.
    /// </summary>
    public Prompt? NextPrompt(int stopAtTurn, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_searchStarted)
        {
            _searchStarted = true;
            if (MidTurn is { } midTurn)
            {
                // The engine's MSG_NEW_TURN counts the turn on from here; a phase entered open isn't announced.
                Turn = midTurn.Turn - 1;
                Phase = (int)midTurn.Phase;
                // Built at the decision: ghosts, card state, then into the turn (MidTurnStart). A start that failed leaves the duel unusable.
                string? failed = null;
                // One at a time: a prompt is then known to be that ghost's.
                foreach (var ghost in midTurn.Ghosts)
                    if (failed == null && midTurn.QueueGhost(_duel, ghost))
                        failed = RunGhosts(ghost, ct);
                failed ??= midTurn.Begin(_duel);
                if (failed != null)
                {
                    MidTurnFailure = failed;
                    Finish(-1, "mid-turn start failed: " + failed, error: "mid-turn start");
                    return null;
                }
            }
            else
                _duel.Start();
        }
        while (Result == null)
        {
            ct.ThrowIfCancellationRequested();
            // The search views (board queries) are dropped when a batch carries a board message (HandleMessages -> BoardChanged), so a
            // batch with only the next prompt keeps them, and the brain keeps its board reads (SearchBrain, BoardVersion).
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int status = _duel.Process();
            var messages = _duel.GetSearchMessages();
            if (MessageLog != null)
                MessageLog.WriteLine(Convert.ToHexString(messages.Array!, messages.Offset, messages.Count));
            if (HashMessages)
                foreach (byte b in messages)
                    MessageHash = unchecked((MessageHash ^ b) * 1099511628211L);
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            var prompt = HandleMessages(messages.Array!, messages.Count);
            _searchEngineTicks += t1 - t0;
            _searchMessageTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t1;
            if (Result != null || Turn >= stopAtTurn)
                return null;
            if (prompt != null && ++_decisionsThisTurn > MaxDecisionsPerTurn)
            {
                Finish(-1, "stalled", error: "loop");
                return null;
            }
            if (prompt != null)
            {
                if (prompt.Auto != null && prompt.Attempts == 0)
                {
                    Respond(prompt, prompt.Auto);
                    continue;
                }
                CheckBoardVersion(prompt);
                return prompt;
            }
            if (status != OcgApi.StatusContinue)
            {
                Finish(-1, status == OcgApi.StatusEnd ? "engine ended the duel" : "engine waits for an unhandled prompt", error: "stuck");
                return null;
            }
        }
        return null;
    }

    /// <summary>Probe (before the duel starts): runs a Lua check on the placed board; false when it errs or an assert fails.</summary>
    internal bool LuaCheck(string lua) => _duel.LoadScriptText("probe.lua", lua);

    /// <summary>Probe: a card added on top of a player's deck (the engine's own add, mid-duel too).</summary>
    internal void AddDeckCard(int team, int code) => _duel.AddCard(team, code, Ocg.LocDeck);

    /// <summary>Probe: the top card of a player's deck taken out of the duel with no game action (the modified engine).</summary>
    internal bool RemoveDeckTop(int team)
    {
        uint count = _duel.QueryCount(team, Ocg.LocDeck);
        return count > 0 && _duel.RemoveSilently(team, Ocg.LocDeck, count - 1);
    }

    /// <summary>Answers a ghost resolution's prompt (engine response), or null for the engine's first safe answer. A ghost's choices
    /// only feed game actions it suppresses, mostly; set by the search to answer from the real game's record where it can.</summary>
    internal Func<Prompt, byte[]?>? GhostAnswer { get; set; }

    /// <summary>Prompts the ghost resolutions asked (each answered), for reports.</summary>
    internal int GhostPrompts { get; private set; }

    /// <summary>A ghost's card selection that offers its recorded targets: those. A target function can act on its own pick (Sirocco's
    /// attack lock keeps the picked monster's field id), before the engine puts the recorded targets back.</summary>
    private static byte[]? RecordedTargets(Prompt prompt, MidTurnStart.Ghost ghost)
    {
        if (ghost.Targets.Count == 0 || prompt.Data is not SelectCardData { SelectableCards: { } offered } select)
            return null;
        var picks = new List<int>();
        foreach (var (controller, location, sequence) in ghost.Targets)
        {
            int at = Array.FindIndex(offered, c => c.CurrentCoordinates is var o && o.Controller == controller &&
                (uint)o.Location == location && (uint)o.Sequence == sequence);
            if (at >= 0 && !picks.Contains(at))
                picks.Add(at);
        }
        return picks.Count >= Math.Max(1, (int)select.Minimum) ? Responses.Cards(picks.Take((int)select.Maximum).ToList()) : null;
    }

    /// <summary>Runs the queued ghost resolution to the end (nothing else is queued before the turn begins), answering what it asks.
    /// Null, or why it couldn't.</summary>
    private string? RunGhosts(MidTurnStart.Ghost ghost, CancellationToken ct)
    {
        for (int round = 0; round < 200; round++)
        {
            ct.ThrowIfCancellationRequested();
            int status = _duel.Process();
            var messages = _duel.GetSearchMessages();
            var prompt = HandleMessages(messages.Array!, messages.Count);
            if (prompt != null)
            {
                // (Rejected: the next safe answer.)
                var answer = prompt.Attempts > 0 ? prompt.Fallbacks.ElementAtOrDefault(prompt.Attempts)
                    : prompt.Auto ?? GhostAnswer?.Invoke(prompt) ?? RecordedTargets(prompt, ghost) ?? prompt.Fallbacks.FirstOrDefault();
                if (answer == null)
                    return $"a ghost resolution asked {prompt.State} with no answer ({ghost.Label})";
                GhostPrompts++;
                Respond(prompt, answer);
                continue;
            }
            if (status != OcgApi.StatusContinue)
                return null;
        }
        return "the ghost resolutions didn't end (200 rounds)";
    }

    private int _searchNormalSummonOrSetTurn = -1;
    internal bool SearchNormalSummonOrSetUsed => _searchNormalSummonOrSetTurn == Turn;
    // Per player (0 us, 1 them): the turn of their last Normal Summon or Set.
    private readonly int[] _normalSummonTurn = { -1, -1 };

    /// <summary>Whether this player has used their Normal Summon / Set this turn.</summary>
    internal bool NormalSummonUsed(int player) => _normalSummonTurn[player] == Turn;

    /// <summary>The real game's record when the line starts mid-turn (a direct rebuild after their Normal Summon).</summary>
    internal void MarkNormalSummonUsed(int player)
    {
        // (Before a mid-turn start begins: the turn it will start in.)
        _normalSummonTurn[player] = !_searchStarted && MidTurn != null ? MidTurn.Turn : Turn;
        BoardChanged();
    }

    /// <summary>Answers a prompt with an engine response.</summary>
    public void Respond(Prompt prompt, byte[] engineResponse)
    {
        // A zone answer lets a move or summon go on, and the engine can change the card before any message about it (a union
        // monster unequipped on its way to the Monster Zone: 2026-11-30 stale boards, Machina Peacekeeper): a new board version.
        if (prompt.State is BotState.SelectPlace or BotState.SelectDisfield)
            BoardChanged();
        if (prompt.State == BotState.SelectIdleCmd && engineResponse.Length >= 4 &&
            (BitConverter.ToInt32(engineResponse) & 0xffff) is (int)MainAction.Summon or (int)MainAction.SetMonster)
        {
            BoardChanged(); // the side summaries' Normal Summon flag
            if (prompt.Player == 0)
                _searchNormalSummonOrSetTurn = Turn;
            if (prompt.Player is 0 or 1)
                _normalSummonTurn[prompt.Player] = Turn;
        }
        prompt.Attempts++;
        _lastPrompt = prompt;
        _duel.SetResponse(engineResponse);
    }

    /// <summary>The engine response for a bot packet (the bot's answer format), or null when it can't be used.</summary>
    public static byte[]? TranslatePacket(Prompt prompt, byte[] packet)
    {
        try { return prompt.Translate(packet); }
        catch { return null; }
    }

    /// <summary>An attack is being declared or fought (a good moment for traps).</summary>
    public bool AttackPending => _attack != null;

    public int LifePoints(int player) => _lp[player];

    internal void HideUnseenDeckReveals()
    {
        if (!_duel.LoadScriptText("search-reveal-policy.lua", "_st_hide_new=true"))
            throw new InvalidOperationException("Could not enable the search's hidden-card policy.");
    }

    /// <summary>
    /// The whole position as text, for the search's transpositions (merged only on an exact match): both fields card by card with
    /// everything the engine reports (stats and base stats, level, type, race, attribute, status flags such as summoned or attacked
    /// this turn, equip target and targets by the card they point at, counters, overlays, owner), both hands, graveyards and banished
    /// piles, deck and Extra Deck sizes, life points. Zones are left out on purpose: two orders of summons put the same cards in
    /// different zones (no card in these decks cares about columns).
    /// </summary>
    /// <param name="statusMask">The status bits to keep (all by default; the stale-board check keeps only what the reads report).</param>
    public string Fingerprint(uint statusMask = uint.MaxValue)
    {
        const uint flags = Ocg.QueryCode | Ocg.QueryPosition | Ocg.QueryType | Ocg.QueryLevel | Ocg.QueryRank | Ocg.QueryAttribute | Ocg.QueryRace |
                           Ocg.QueryAttack | Ocg.QueryDefense | Ocg.QueryBaseAttack | Ocg.QueryBaseDefense | Ocg.QueryEquipCard | Ocg.QueryTargetCard |
                           Ocg.QueryOverlayCard | Ocg.QueryCounters | Ocg.QueryOwner | Ocg.QueryStatus;
        // Plain loops; the text is the same as before. field[p * 2 + 0] = monster zones, [p * 2 + 1] = spell/trap
        // zones.
        var field = new List<CardQuery?>[4];
        for (int p = 0; p < 2; p++)
        {
            field[p * 2] = QueryList(p, Ocg.LocMZone, flags);
            field[p * 2 + 1] = QueryList(p, Ocg.LocSZone, flags);
        }
        string Pointed(LocInfo at)
        {
            var list = at.Controller < 2 ? at.Location == Ocg.LocMZone ? field[at.Controller * 2] : at.Location == Ocg.LocSZone ? field[at.Controller * 2 + 1] : null : null;
            return list != null && at.Sequence < list.Count && list[(int)at.Sequence] is { } c ? $"{at.Controller}:{c.Code}" : $"{at.Controller}:{at.Location}?";
        }
        var cardText = new System.Text.StringBuilder(128);
        var parts = new List<string>(8);
        string Joined(List<string> items, char separator)
        {
            items.Sort(StringComparer.Ordinal);
            return string.Join(separator, items);
        }
        string Card(CardQuery c)
        {
            cardText.Clear();
            cardText.Append(c.Code).Append('/').Append(c.Position).Append('/').Append(c.Type).Append('/').Append(c.Level).Append('/').Append(c.Rank)
                .Append('/').Append(c.Attribute).Append('/').Append(c.Race).Append('/').Append(c.Attack).Append('/').Append(c.Defense)
                .Append('/').Append(c.BaseAttack).Append('/').Append(c.BaseDefense).Append('/').Append(c.Owner).Append('/').Append(c.Status & statusMask);
            cardText.Append("/e");
            if (c.EquipTarget is { } e)
                cardText.Append(Pointed(e));
            cardText.Append("/t");
            if (c.Targets.Length > 0)
            {
                var targets = new List<string>(c.Targets.Length);
                foreach (var t in c.Targets)
                    targets.Add(Pointed(t));
                cardText.Append(Joined(targets, '+'));
            }
            cardText.Append("/o");
            if (c.Overlays.Length > 0)
            {
                var overlays = (int[])c.Overlays.Clone();
                Array.Sort(overlays);
                cardText.Append(string.Join('+', overlays));
            }
            cardText.Append("/n");
            if (c.Counters.Length > 0)
            {
                var counters = new List<string>(c.Counters.Length);
                foreach (var k in c.Counters)
                    counters.Add($"{k.Type}x{k.Count}");
                cardText.Append(Joined(counters, '+'));
            }
            return cardText.ToString();
        }
        var sb = new System.Text.StringBuilder(512);
        for (int p = 0; p < 2; p++)
        {
            sb.Append('P').Append(p).Append(':').Append(_lp[p]);
            for (int zone = 0; zone < 2; zone++)
            {
                parts.Clear();
                foreach (var c in field[p * 2 + zone])
                    if (c != null)
                        parts.Add(Card(c));
                sb.Append('|').Append(Joined(parts, ','));
            }
            foreach (uint loc in PileLocations)
            {
                parts.Clear();
                foreach (var c in QueryList(p, loc, Ocg.QueryCode | Ocg.QueryPosition))
                    if (c != null)
                        parts.Add($"{c.Code}/{c.Position}");
                sb.Append('|').Append(Joined(parts, ','));
            }
            sb.Append('|').Append(CountIn(p, Ocg.LocDeck)).Append('/').Append(CountIn(p, Ocg.LocExtra)).Append('#');
        }
        return sb.ToString();
    }

    private static readonly uint[] PileLocations = { Ocg.LocHand, Ocg.LocGrave, Ocg.LocRemoved };

    /// <summary>How many cards this player has in a location (cheap: no card queries), e.g. their monsters, to spot a summon.</summary>
    public int CountIn(int player, uint location)
    {
        lock (_core)
            return (int)_duel.QueryCount(player, location);
    }

    internal int[] ExtraDeckCodes(int player) =>
        _searchExtraCodes[player] ??= (int[])QueryCodes(player, Ocg.LocExtra).Clone();

    internal int[] BanishedCodes(int player) => (int[])QueryCodes(player, Ocg.LocRemoved).Clone();

    /// <summary>Every card in a location with whether it's face-up, read fresh from the engine (no cache): the real duel's truth, for the
    /// position dataset's card counts.</summary>
    internal List<(int Code, bool FaceUp)> CardsIn(int player, uint location) =>
        QueryList(player, location, Ocg.QueryCode | Ocg.QueryPosition).Where(card => card != null && card.Code > 0)
            .Select(card => (card!.Code, (card.Position & Ocg.PosFaceUp) != 0)).ToList();

    /// <summary>A player's face-down spells/traps set this turn (STATUS_SET_TURN).</summary>
    internal int SetThisTurnSpellTraps(int player) =>
        QueryList(player, Ocg.LocSZone, Ocg.QueryCode | Ocg.QueryPosition | Ocg.QueryStatus)
            .Count(card => card != null && (card.Position & Ocg.PosFaceUp) == 0 && (card.Status & Ocg.StatusSetTurn) != 0);

    /// <summary>A player's life points now.</summary>
    internal int LifePointsOf(int player) => _lp[player];

    internal StrategicCard[] StrategicCards(int player, bool spellZone) =>
        (spellZone
            ? QueryList(player, Ocg.LocSZone, Ocg.QueryCode | Ocg.QueryPosition | Ocg.QueryAttack | Ocg.QueryDefense | Ocg.QueryStatus)
            : SearchMonsters(player))
            .Select((card, zone) => (card, zone)).Where(entry => entry.card != null)
            .Select(entry =>
            {
                var card = entry.card!;
                return new StrategicCard(card.Code, entry.zone, card.Attack, card.Defense, (card.Position & Ocg.PosFaceUp) != 0,
                    (card.Position & Ocg.PosFaceUpAttack) != 0, (card.Status & Ocg.StatusDisabled) != 0);
            }).ToArray();

    /// <summary>The position's life points (the puzzle sets them in the engine without a message the host would see).</summary>
    public void SetLifePoints(int first, int second)
    {
        BoardChanged();
        _lp[0] = first;
        _lp[1] = second;
    }

    private readonly SideSummary?[] _searchSummaries = new SideSummary?[4];
    private readonly List<CardQuery?>?[] _searchMonsters = new List<CardQuery?>?[2];
    private readonly int[]?[] _searchExtraCodes = new int[]?[2];
    private Dictionary<(int Controller, uint Location, uint Sequence, uint Overlay), CardQuery?>? _searchCardQueries;
    private Dictionary<(int Controller, uint Location), int[]>? _searchCodeQueries;
    private Dictionary<(int Controller, uint Location), List<CardQuery?>>? _searchBoardLists;
    private long _searchEngineTicks, _searchMessageTicks;

    private static long s_boardVersions;

    /// <summary>
    /// The board's version: a new number (unique across all search duels) whenever the board may have changed, i.e. an engine batch
    /// carried anything but hints and the next prompt (HandleMessages), or the host changed what it reports (life points, a Normal
    /// Summon). Reads of the board (the search views here, the brain twin's field reads: SearchBrain) stay valid while it's the same.
    /// </summary>
    public long BoardVersion { get; private set; } = Interlocked.Increment(ref s_boardVersions);

    private void BoardChanged()
    {
        BoardVersion = Interlocked.Increment(ref s_boardVersions);
        InvalidateSearchViews();
    }

    // The stale-board check: a sample of the board versions records the board as it was read; a later prompt on the
    // same version must still see that board. A difference means the engine changed the board without a message the
    // host counts, so cached reads were stale (SearchTimings.StaleBoards).
    // ~1% of a line at 1 in 8 (two engine reads of the whole board per check). replay-check --stale-every 1 checks every version.
    internal static int StaleCheckEvery = 32;
    private long _checkedVersion = -1;
    private string? _checkedBoard;
    private BotState _checkedState;

    private void CheckBoardVersion(Prompt prompt)
    {
        if (BoardVersion != _checkedVersion)
        {
            _checkedVersion = BoardVersion;
            // Sampled by the version's number, not the duel's random numbers (the lines must play as without the check).
            _checkedBoard = BoardVersion % StaleCheckEvery == 0 ? BoardCheckKey() : null;
            _checkedState = prompt.State;
            return;
        }
        if (_checkedBoard == null)
            return;
        string now = BoardCheckKey();
        if (now == _checkedBoard)
            return;
        Interlocked.Increment(ref SearchTimings.StaleBoards);
        if (SearchTimings.FirstStaleBoard == null)
        {
            int at = 0;
            while (at < now.Length && at < _checkedBoard.Length && now[at] == _checkedBoard[at])
                at++;
            string Around(string s) => s.Substring(Math.Max(0, at - 60), Math.Min(s.Length - Math.Max(0, at - 60), 160));
            Interlocked.CompareExchange(ref SearchTimings.FirstStaleBoard,
                $"turn {Turn}, phase 0x{Phase:x}: the board changed between {_checkedState} and {prompt.State} with no board message; " +
                $"was ...{Around(_checkedBoard)}... now ...{Around(now)}...", null);
        }
        _checkedBoard = now; // one report per change
    }

    /// <summary>What the search's board reads report (the brain's views and the side summaries), read fresh from the engine.</summary>
    private string BoardCheckKey() =>
        Fingerprint(statusMask: Ocg.StatusDisabled) +
        // (Not the phase: no read reports it; the brain's header is read afresh at every decision.)
        $"|T{Turn}/{TurnPlayer}|a{(_attack is { } a ? $"{a.Attacker.Key}>{a.Target?.Key}" : "")}|at{string.Join(",", _attackedThisTurn.OrderBy(k => k))}" +
        $"|ct{_chainTargets.Count}|ns{_normalSummonTurn[0]},{_normalSummonTurn[1]}";

    private void InvalidateSearchViews()
    {
        Array.Clear(_searchSummaries);
        Array.Clear(_searchMonsters);
        Array.Clear(_searchExtraCodes);
        _searchCardQueries?.Clear();
        _searchCodeQueries?.Clear();
        _searchBoardLists?.Clear();
    }

    /// <summary>The codes of this player's monsters in zone order (as Summary(player).Monsters lists them), without reading the rest of the side.</summary>
    internal List<int> MonsterCodes(int player)
    {
        var codes = new List<int>(5);
        foreach (var card in SearchMonsters(player))
            if (card != null)
                codes.Add(card.Code);
        return codes;
    }

    private List<CardQuery?> SearchMonsters(int player) =>
        _searchMonsters[player] ??= QueryList(player, Ocg.LocMZone, ZoneFlags);

    /// <summary>What a position evaluation needs to know about one side, shared until the search duel advances.</summary>
    /// <param name="excludeForeign">Leave out monsters this player controls but the other player owns (taken: Brain Control, Goyo...).</param>
    public SideSummary Summary(int player, bool excludeForeign = false)
    {
        var summary = _searchSummaries[player] ??= ReadSummary(player);
        if (!excludeForeign || summary.Foreign == 0)
            return summary;
        if (_searchSummaries[player + 2] is { } owned)
            return owned;
        var monsters = ReadSearchMonsters(player, excludeForeign: true, out _, out var dariusRevives);
        return _searchSummaries[player + 2] = summary with { Monsters = monsters, DariusRevives = dariusRevives };
    }

    private List<(int Code, int Attack, int Defense, bool FaceUp, bool AttackPosition, int Level, int Type, bool Negated)>
        ReadSearchMonsters(int player, bool excludeForeign, out int foreign, out HashSet<int>? dariusRevives)
    {
        var cards = SearchMonsters(player);
        HashSet<uint>? revivedZones = null;
        for (int zone = 0; zone < cards.Count; zone++)
            if (cards[zone] is { } card && (card.Position & Ocg.PosFaceUp) != 0 &&
                BotTest.Game.AI.Search.SearchHost.Is(card.Code, GladiatorBeastDarius) &&
                QueryCard(player, Ocg.LocMZone, (uint)zone) is { } darius)
                foreach (var target in darius.Targets)
                    if (target.Controller == player && target.Location == Ocg.LocMZone)
                        (revivedZones ??= new()).Add(target.Sequence);
        dariusRevives = null;
        var monsters = new List<(int Code, int Attack, int Defense, bool FaceUp, bool AttackPosition, int Level, int Type, bool Negated)>();
        foreign = 0;
        for (int zone = 0; zone < cards.Count; zone++)
        {
            var card = cards[zone];
            if (card == null)
                continue;
            if (card.Owner != player)
            {
                foreign++;
                if (excludeForeign)
                    continue;
            }
            if (revivedZones?.Contains((uint)zone) == true)
                (dariusRevives ??= new()).Add(monsters.Count);
            monsters.Add((card.Code, card.Attack, card.Defense, (card.Position & Ocg.PosFaceUp) != 0,
                (card.Position & (Ocg.PosFaceUpAttack | Ocg.PosFaceDownAttack)) != 0, Math.Max(card.Level, card.Rank), card.Type,
                (card.Status & Ocg.StatusDisabled) != 0));
        }
        return monsters;
    }

    private SideSummary ReadSummary(int player)
    {
        var monsters = ReadSearchMonsters(player, excludeForeign: false, out int foreign, out var dariusRevives);
        int setSpells = 0, faceUpSpells = 0, deadCalls = 0, zone = -1;
        var spells = new List<(int Code, bool FaceUp)>();
        foreach (var card in BoardList(player, Ocg.LocSZone))
        {
            zone++;
            if (card == null)
                continue;
            // A face-up Call of the Haunted whose monster left some other way stays on the field doing nothing.
            if ((card.Position & Ocg.PosFaceDown) == 0 && BotTest.Game.AI.Search.SearchHost.Is(card.Code, BotTest.Game.AI.CardId.CallOfTheHaunted) &&
                QueryCard(player, Ocg.LocSZone, (uint)zone) is { } call && !call.Targets.Any(t => t.Location == Ocg.LocMZone))
                deadCalls++;
            bool faceUp = (card.Position & Ocg.PosFaceDown) == 0;
            if (faceUp) faceUpSpells++; else setSpells++;
            spells.Add((card.Code, faceUp));
        }
        var hand = QueryCodes(player, Ocg.LocHand);
        var grave = QueryCodes(player, Ocg.LocGrave);
        var deck = QueryCodes(player, Ocg.LocDeck);
        int Count(uint location)
        {
            lock (_core)
                return (int)_duel.QueryCount(player, location);
        }
        return new SideSummary(_lp[player], monsters, setSpells, faceUpSpells, hand.Length, deck.Length, deck,
            grave.Length, Count(Ocg.LocExtra), spells, hand, grave, foreign)
        {
            DeadCalls = deadCalls,
            DariusRevives = dariusRevives,
            ExtraCodes = player == 0 && grave.Contains(BlackwingVayuTheEmblemOfHonor) ? ExtraDeckCodes(player) : Array.Empty<int>(),
            // Their Normal Summon is spent only in their own turn after they used it; on the other turn, their next one comes first.
            NormalSummonAvailable = !(TurnPlayer == player && NormalSummonUsed(player)),
        };
    }
}

/// <summary>One side of a search duel, for evaluating where a line ends.</summary>
internal sealed record SideSummary(
    int LifePoints,
    /// <summary>Negated = its effects are negated (STATUS_DISABLED: e.g. a Synchro summoned by Vayu).</summary>
    List<(int Code, int Attack, int Defense, bool FaceUp, bool AttackPosition, int Level, int Type, bool Negated)> Monsters,
    int SetSpells,
    int FaceUpSpells,
    int Hand,
    int Deck,
    IReadOnlyList<int> DeckCodes,
    int Grave,
    int Extra,
    List<(int Code, bool FaceUp)> SpellCodes,
    IReadOnlyList<int> HandCodes,
    IReadOnlyList<int> GraveCodes,
    /// <summary>Monsters on this side the other player owns (taken), counted in Monsters unless left out.</summary>
    int Foreign = 0)
{
    /// <summary>Face-up Call of the Haunted with no monster left: in SpellCodes (it can still be targeted), but worth nothing.</summary>
    public int DeadCalls { get; init; }
    // Indices in Monsters of cards still linked to the Darius that revived them.
    public IReadOnlySet<int>? DariusRevives { get; init; }
    public IReadOnlyList<int> ExtraCodes { get; init; } = Array.Empty<int>();
    /// <summary>This side can still Normal Summon (or Set) before the other side's next turn: not its own turn with it used (DuelHost.NormalSummonUsed).</summary>
    public bool NormalSummonAvailable { get; init; } = true;
}

internal readonly record struct ChainFieldTarget(int Controller, int Location, int Sequence);
internal sealed record SearchChainLink(int Player, int CardId, int[] TargetCardIds, ChainFieldTarget[] FieldTargets);

/// <summary>Where search time goes (Stopwatch ticks, summed over all threads). For the search-bench command.</summary>
internal static class SearchTimings
{
    public static long Restore, Create, Puzzle, Deal, GeneratePuzzle, ToRoot, Playout, Evaluate, Dispose, Lines, Prompts, Engine, Messages, Cards;
    /// <summary>Stale-board checks that failed (DuelHost.CheckBoardVersion), and the first one's description. Read and cleared by the brain.</summary>
    public static long StaleBoards;
    public static string? FirstStaleBoard;
    public static bool MeasurePuzzleParse { get; set; }
    public static long PuzzleParse, PuzzleParseFailures;

    public static void Add(ref long counter, long value) => Interlocked.Add(ref counter, value);

    public static void Reset()
    {
        Restore = Create = Puzzle = Deal = GeneratePuzzle = ToRoot = Playout = Evaluate = Dispose =
            Lines = Prompts = Engine = Messages = Cards = PuzzleParse = PuzzleParseFailures = StaleBoards = 0;
        FirstStaleBoard = null;
        s_allocated = GC.GetTotalAllocatedBytes();
        s_paused = GC.GetTotalPauseDuration();
    }

    private static long s_allocated;
    private static TimeSpan s_paused;

    public static string Report()
    {
        double Ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / Math.Max(1, Lines);
        return $"per line: deal {Ms(Deal):0.00} ms, generate position Lua {Ms(GeneratePuzzle):0.00} ms, create duel {Ms(Create):0.00} ms, load position {Ms(Puzzle):0.00} ms, " +
               $"play to our decision {Ms(ToRoot):0.00} ms, play out {Ms(Playout):0.00} ms, score {Ms(Evaluate):0.00} ms, " +
               $"dispose {Ms(Dispose):0.00} ms; {(double)Prompts / Math.Max(1, Lines):0.0} prompts per line ({Lines} lines)\n" +
               $"  of which: engine resolving {Ms(Engine):0.00} ms, reading its messages into prompts {Ms(Messages):0.00} ms, " +
               $"our code (policy, tree) {Ms(ToRoot + Playout - Engine - Messages):0.00} ms; {(double)Cards / Math.Max(1, Lines):0} cards laid out per line" +
               $"\n  restore the saved duel {Ms(Restore):0.00} ms (part of load), {PuzzleEngine.SavedBytes / 1048576.0:0.0} MB saved; message hash {DuelHost.MessageHash:x16}" +
               $"\n  memory allocated {(GC.GetTotalAllocatedBytes() - s_allocated) / 1048576.0 / Math.Max(1, Lines):0.00} MB, garbage collection pauses {(GC.GetTotalPauseDuration() - s_paused).TotalMilliseconds / Math.Max(1, Lines):0.00} ms" +
               $"\n  stale-board checks failed: {StaleBoards}" + (FirstStaleBoard is { } stale ? $" (first: {stale})" : "") +
               (MeasurePuzzleParse ? $"\n  parse-only probe (encoding and compilation, body skipped): {Ms(PuzzleParse):0.00} ms per line, " +
                   $"{PuzzleParseFailures} probe failures; probe time is included in lines/s" : "");
    }
}
