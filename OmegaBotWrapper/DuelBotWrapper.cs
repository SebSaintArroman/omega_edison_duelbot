using OmegaBotWrapper.Struct;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.Logging;
using System.Diagnostics;
using System.Net;
using System.Runtime.ExceptionServices;

namespace OmegaBotWrapper
{
    /// <summary>
    /// Global wrapper to access the duel bot functionality
    /// </summary>
    public partial class DuelBotWrapper
    {
        private readonly OmegaApiClient _api;
        private readonly BotStateDispatcher _dispatcher;
        /// <summary>A "decision-timing" note in the duel log per answered prompt: on unless DUELBOT_DECISION_TIMINGS=0.</summary>
        internal static readonly bool MeasureDecisionTime = Environment.GetEnvironmentVariable("DUELBOT_DECISION_TIMINGS") != "0";
        private long _promptReadTicks;
        private Task<(string? Json, ExceptionDispatchInfo? Error)>? _promptJson;

        /// <summary>
        /// Which bot this instance is connected to
        /// </summary>
        public int BotID { get; private set; }
        /// <summary>
        /// Name of the deck the bot is currently assigned to
        /// </summary>
        public string DeckName { get; private set; }
        /// <summary>
        /// Deck code (hash) of the deck the bot is currently assigned to
        /// </summary>
        public string DeckHash { get; private set; }
        /// <summary>
        /// Per-duel decision log (created when Start is called). Null when logging is disabled or the bot is not running.
        /// </summary>
        public DuelLogger? DuelLog { get; private set; }
        /// <summary>
        /// Adds a reasoning note to the next decision written to the duel log. Safe to call at any time.
        /// </summary>
        public void LogNote(string note) => DuelLog?.AddNote(note);
        /// <summary>
        /// Called on the first poll that shows a new turn (CurrentTurn changed), before that poll's prompt is answered: the brain's turn-start
        /// snapshot (the search replays the turn from it). Null: nobody listening.
        /// </summary>
        public Func<BotStateHeader, Task>? TurnStarted { get; set; }
        /// <summary>Called at every prompt, before it is answered (whatever then answers it). Null: nobody listening.</summary>
        public Func<BotStateHeader, BotState, Task>? PromptArrived { get; set; }
        /// <summary>Called once an answer has been posted and logged.</summary>
        public Action? AnswerWritten { get; set; }
        private int _lastTurnSeen;
        /// <summary> Counts the duels this bot has seen: goes up when the turn counter goes backwards (a rematch on
        /// the same bot). Per-duel memory keyed by turn number compares this too.
        /// </summary>
        public int DuelSerial { get; private set; }

        /// <summary>The cards the brain knows are in the opponent's hand (its deck read), for the log's "their hand" line. Null: none told.</summary>
        public Func<IReadOnlyList<int>>? KnownOpponentHand { get; set; }
        /// <summary>
        /// Creates a new bot wrapper with given deck
        /// </summary>
        public DuelBotWrapper(string deckName, string deckHash, OmegaApiClient? api = null)
        {
            DeckName = deckName;
            DeckHash = deckHash;
            BotID = -1;
            _api = api ?? OmegaApiClient.Default;
            _dispatcher = new BotStateDispatcher(this);
        }
        /// <summary>
        /// Creates a new bot wrapper backed by a heuristic brain while preserving the existing action pipeline.
        /// </summary>
        public DuelBotWrapper(string deckName, string deckHash, IBotBrain botBrain, OmegaApiClient? api = null)
            : this(new BotBrainActionsAdapter(botBrain, deckName, deckHash), api)
        {
        }
        /// <summary>
        /// Creates a new bot wrapper with given set of actions
        /// </summary>
        public DuelBotWrapper(IBotActions botActions, OmegaApiClient? api = null)
        {
            botActions.BotWrapper = this;
            DeckName = botActions.DeckName ?? string.Empty;
            DeckHash = botActions.DeckHash ?? string.Empty;
            BotID = -1;
            _api = api ?? OmegaApiClient.Default;
            _dispatcher = new BotStateDispatcher(this);
            botActions.RegisterActions(this);
        }
        /// <summary>
        /// Connects the bot to the given client bot slot
        /// </summary>
        /// <param name="slot">Slot of the bot that this instance will control or -1 for first available</param>
        /// <returns>True if the bot was found and connection was realized or False in case there was no slot available or the given slot was already taken or non-existant</returns>
        public async Task<bool> Connect(int slot = -1, CancellationToken ct = default)
        {
            var botList = await _api.GetBotList(ct);
            if (botList.BotCount <= 0)
                return false;
            if (slot >= 0)
            {
                if (botList.BotCount <= slot || botList.Bots[slot].DeckIndex != 0)
                    return false;
                BotID = botList.Bots[slot].BotID;
            }
            else
            {
                foreach (var bot in botList.Bots)
                {
                    if (bot.DeckIndex != 0)
                        continue;
                    var botState = await _api.GetBotState(bot.BotID, ct);
                    if (botState.CurrentStateHeader.CurrentStateCode != (byte)BotState.WaitingForDeck || botState.CurrentStateData.IsReady)
                        continue;
                    BotID = bot.BotID;
                    break;
                }
            }
            if (BotID < 0)
                return false;
            // A slot was found: a failure from here on is Omega refusing this deck, not "no slot yet".
            bool accepted = await _api.SetBotData(BotID, DeckName, DeckHash.ToSafeB64(), ct);
            LastConnectProblem = accepted ? null : $"Omega refused the deck \"{DeckName}\" (bot slot {BotID} was free)";
            if (!accepted)
                BotLogger.Log(BotID, "System", LastConnectProblem!);
            return accepted;
        }

        /// <summary>Whether this bot took over a seat whose duel was already underway (Rejoin).</summary>
        public bool Rejoined { get; private set; }

        /// <summary>A seat of ours in the middle of a duel that waits for an answer, or null.</summary>
        public static async Task<(int BotID, string DeckHash, int Turn, BotState State)?> FindUnansweredSeat(OmegaApiClient? api = null, CancellationToken ct = default)
        {
            api ??= OmegaApiClient.Default;
            var list = await api.GetBotList(ct);
            foreach (var bot in list.Bots ?? Array.Empty<BotInfo>())
            {
                var header = await api.GetBotStateHeader(bot.BotID, ct);
                var state = (BotState)header.CurrentStateCode;
                if (header.CurrentTurn > 0 && state is not (BotState.None or BotState.WaitingForDeck or BotState.RockPaperScissors))
                    return (bot.BotID, bot.DeckHash ?? string.Empty, header.CurrentTurn, state);
            }
            return null;
        }

        /// <summary>Takes over a seat whose duel is underway: Omega already has the deck, so nothing is sent.</summary>
        public void Rejoin(int botId)
        {
            BotID = botId;
            Rejoined = true;
        }

        /// <summary>Why the last Connect failed after finding a free slot (the deck was refused), or null.</summary>
        public string? LastConnectProblem { get; private set; }
        /// <summary>
        /// Starts all the bot procedures
        /// </summary>
        /// <returns>Will only return once the bot has finished executing</returns>
        /// <summary>
        /// Milliseconds between polls of the server for a new decision. Omega: Const.HEARTBEAT_DELAY (50). A local simulator
        /// (DuelSim) holds each poll until there's a decision (long-poll), so it sets this to 0: the 50 ms sleeps were most of
        /// each simulated duel's time.
        /// </summary>
        public static int HeartbeatDelayMs { get; set; } = Const.HEARTBEAT_DELAY;

        /// <summary>Called as a bot's run begins, inside that run's flow: what it sets in async-local state reaches everything the bot then
        /// runs (the brain's per-state parameters keep each bot's strategic state there). Null: nobody listening.</summary>
        public static Action<DuelBotWrapper>? FlowStarting { get; set; }

        // Evidence only, for deciding whether polling sooner after an answer is safe (2026-12-14): after each answer, what each poll's
        // header shows (the prompt just answered, or another) and how long after the answer it was read. Nothing depends on it.
        private long _ackSentAt;
        private string? _ackHeader, _ackAnswered;
        private readonly List<string> _ackPolls = new();
        private int _ackNotes;

        private static string HeaderKey(BotStateHeader h) => $"{h.CurrentStateCode}/{h.CurrentTurn}/{h.CurrentPhase}/{Newtonsoft.Json.JsonConvert.SerializeObject(h)}";

        private void StartAnswerAcknowledgement(BotState answered)
        {
            if (!LiveApi)
                return;
            _ackSentAt = Stopwatch.GetTimestamp();
            _ackHeader = HeaderKey(CurrentStateHeader);
            _ackAnswered = answered.ToString();
            _ackPolls.Clear();
        }

        private void NoteAnswerAcknowledgement()
        {
            if (_ackSentAt == 0 || !LiveApi)
                return;
            int ms = (int)Stopwatch.GetElapsedTime(_ackSentAt).TotalMilliseconds;
            bool same = HeaderKey(CurrentStateHeader) == _ackHeader;
            _ackPolls.Add($"+{ms} ms {(same ? "the same header" : $"{(BotState)CurrentStateHeader.CurrentStateCode} turn {CurrentStateHeader.CurrentTurn}")}");
            if (same && _ackPolls.Count < 12 && ms < 4000)
                return; // still the prompt we answered: keep watching
            if (_ackNotes++ < 400)
                LogNote($"answer acknowledgement: after {_ackAnswered}, polls " + string.Join("; ", _ackPolls));
            _ackSentAt = 0;
        }

        public async Task Start(CancellationToken ct = default)
        {
            try { FlowStarting?.Invoke(this); }
            catch { /* never stops the bot */ }
            DuelLog = DuelLogOptions.Enabled ? new DuelLogger(this) : null;
            try
            {
                while (!ct.IsCancellationRequested && await Heartbeat(ct))
                {
                    if (HeartbeatDelayMs > 0)
                        await Task.Delay(HeartbeatDelayMs, ct);
                    else
                        await Task.Yield();
                }
            }
            catch (OperationCanceledException)
            {
                BotLogger.Log(BotID, "System", "Bot stopped by cancellation.");
            }
            // The server drops a bot when its duel is over: the next poll fails with an HTTP error. One line, not a
            // stack trace.
            catch (System.Net.Http.HttpRequestException ex)
            {
                BotLogger.Log(BotID, "System", $"Server stopped answering ({(ex.StatusCode is { } code ? $"HTTP {(int)code} {code}" : ex.Message)}): the duel is over or the bot was removed.");
            }
            catch (Exception ex) when (ex is not TimeoutException)
            {
                BotLogger.Error(BotID, "Heartbeat failed", ex);
            }
            finally
            {
                DuelLog?.Dispose();
                BotLogger.Log(BotID, "System", "Bot has finished execution");
            }
        }
        /// <summary>An answer was sent: the prompt's state, its data (null when the handler logs none) and the bytes sent.</summary>
        public event Action<BotState, object?, byte[]>? ResponseSent;
        /// <summary>
        /// Action to be taken at battle phase, should return the action and its index (or 0 if not applicable)
        /// </summary>
        public Func<BattleCmdData, Task<BattleCmdResponse>>? OnBattleCmdAction { get; set; }
        /// <summary>
        /// Action to be taken at main phase, should return the action and its index (or 0 if not applicable)
        /// </summary>
        public Func<IdleCmdData, Task<IdleCmdResponse>>? OnIdleCmdAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting something to chain, should return the index of the selected chain to activate or, if allowed, -1 for none
        /// </summary>
        public Func<SelectChainData, Task<int>>? OnSelectChainAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting card(s), should return the indexes that was selected from the selectable options
        /// </summary>
        public Func<SelectCardData, Task<IList<byte>?>>? OnSelectCardAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting tribute(s), should return the indexes that was selected from the selectable options
        /// </summary>
        public Func<SelectTributeData, Task<IList<byte>?>>? OnSelectTributeAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting a sum (eg. synchro/ritual), should return the indexes that was selected from the selectable options
        /// </summary>
        public Func<SelectSumData, Task<IList<byte>?>>? OnSelectSumAction { get; set; }
        /// <summary>
        /// Action to be taken when announcing attribute(s), should return the attribute(s) selected
        /// </summary>
        public Func<AnnounceAttributeData, Task<IList<CardAttribute>>>? OnAnnounceAttributeAction { get; set; }
        /// <summary>
        /// Action to be taken when announcing race(s), should return the race(s) selected
        /// </summary>
        public Func<AnnounceRaceData, Task<IList<CardRace>>>? OnAnnounceRaceAction { get; set; }
        /// <summary>
        /// Action to be taken when announcing a number, should return the index of the number selected from the selectable options
        /// </summary>
        public Func<AnnounceNumberData, Task<int>>? OnAnnounceNumberAction { get; set; }
        /// <summary>
        /// Action to be taken when announcing a card, should return the card id that was selected
        /// </summary>
        public Func<AnnounceCardData, Task<int>>? OnAnnounceCardAction { get; set; }
        /// <summary>
        /// Action to be taken when announcing a card with filter, should return the card id that was selected
        /// </summary>
        public Func<AnnounceCardFilterData, Task<int>>? OnAnnounceCardFilterAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting/unselecting card(s), should return the indexes that was selected from the selectable options
        /// </summary>
        public Func<SelectUnselectCardData, Task<IList<byte>?>>? OnSelectUnselectCardAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting counter(s), should return the amount of counters picked from each of the indexes that was present on the selectable options
        /// </summary>
        public Func<SelectCounterData, Task<IList<short>>>? OnSelectCounterAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting field zone for disabling, should return the integer representing the zone selected (use the 'Zones' class helper for values)
        /// </summary>
        public Func<SelectDisfieldData, Task<int>>? OnSelectDisfieldAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting field zone, should return the integer representing the zone selected (use the 'Zones' class helper for values)
        /// </summary>
        public Func<SelectPlaceData, Task<int>>? OnSelectPlaceAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting yes or no for an effect, should return true or false
        /// </summary>
        public Func<SelectEffectYnData, Task<bool>>? OnSelectEffectYnAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting yes or no, should return true or false
        /// </summary>
        public Func<SelectYesNoData, Task<bool>>? OnSelectYesNoAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting an option, should return the index of the selected option
        /// </summary>
        public Func<SelectOptionData, Task<int>>? OnSelectOptionAction { get; set; }
        /// <summary>
        /// Action to be taken when selecting a rock paper scissors option, should return 1 = scissors, 2 = rock, 3 = paper 
        /// </summary>
        public Func<Task<byte>>? OnSelectRockPaperScissors { get; set; }
        /// <summary>
        /// Action to be taken when selecting position, should return the position selected
        /// </summary>
        public Func<SelectPositionData, Task<CardPosition>>? OnSelectPositionAction { get; set; }
        /// <summary>
        /// Action to be taken when sorting cards, should return the indexes of the selectable cards in the desired order
        /// </summary>
        public Func<SortCardData, Task<IList<byte>>>? OnSortCardAction { get; set; }
        public BotStateHeader CurrentStateHeader;
        /// <summary>
        /// Starts a decision without the server heartbeat (the play search drives a brain through an imagined line): field
        /// data cached for the last decision is dropped, and the header is the given one.
        /// </summary>
        public void BeginOfflineDecision(BotStateHeader header)
        {
            lock (_fieldCacheLock)
                _fieldGeneration++;
            CurrentStateHeader = header;
        }
        /// <summary>
        /// The next offline decision on a board known to be unchanged (the play search's board version): the field data cached for the
        /// last decision stays, only the header is the given one.
        /// </summary>
        public void ContinueOfflineDecision(BotStateHeader header) => CurrentStateHeader = header;
        /// <summary>
        /// Main loop of actions from the bot
        /// </summary>
        /// <returns>Will return True everytime the bot finishes one loop without error, or False otherwise</returns>
        private async Task<bool> Heartbeat(CancellationToken ct = default)
        {
            int requestsBefore = _api.RequestCount;
            _api.TakeRequestKinds(); // this heartbeat's own from here
            long start = MeasureDecisionTime ? Stopwatch.GetTimestamp() : 0;
            // New heartbeat, new decision: field data cached during the last one is stale now.
            lock (_fieldCacheLock)
                _fieldGeneration++;
            CurrentStateHeader = await _api.GetBotStateHeader(BotID, ct);
            NoteAnswerAcknowledgement();
            long headerRead = MeasureDecisionTime ? Stopwatch.GetTimestamp() : 0;
            var state = (BotState)CurrentStateHeader.CurrentStateCode;
            if (Rejoined && state == BotState.WaitingForDeck)
                return false; // the duel we took over is over: the seat waits for a new bot
            bool recordPrompt = PromptArrived != null && state is not (BotState.None or BotState.WaitingForDeck or BotState.RockPaperScissors);
            // Fetch the prompt while the brain records this board. Neither read answers Omega.
            if (recordPrompt && _api.GetType() == typeof(OmegaApiClient))
                _promptJson = PrefetchPromptAsync(ct);
            // A new turn seen (the header is read every poll, prompt or not): the brain takes its turn-start snapshot before anything else.
            if (CurrentStateHeader.CurrentTurn > 0 && CurrentStateHeader.CurrentTurn != _lastTurnSeen)
            {
                if (CurrentStateHeader.CurrentTurn < _lastTurnSeen)
                {
                    DuelSerial++;
                    _ownExtraCards.Clear();
                }
                _lastTurnSeen = CurrentStateHeader.CurrentTurn;
                if (TurnStarted != null)
                {
                    try { await TurnStarted(CurrentStateHeader); }
                    catch (Exception ex) { BotLogger.Error(BotID, "turn-start snapshot failed", ex); }
                }
            }
            await UseAnsweredBoardAsync(state);
            long turnRecorded = MeasureDecisionTime ? Stopwatch.GetTimestamp() : 0;
            // Every prompt, before anything answers it (the brain's turn record: its checkpoints, whichever path then answers).
            if (recordPrompt)
            {
                try { await PromptArrived!(CurrentStateHeader, state); }
                catch (Exception ex) { BotLogger.Error(BotID, "prompt record failed", ex); }
            }
            CheckOneSkippedZone(state);
            long promptRecorded = MeasureDecisionTime ? Stopwatch.GetTimestamp() : 0;
            int requestsRecorded = _api.RequestCount;
            string recordKinds = _api.TakeRequestKinds();
            _promptReadTicks = 0;
            byte[]? payload;
            try { payload = await _dispatcher.DispatchAsync(state, ct); }
            finally { _promptJson = null; }
            long dispatched = MeasureDecisionTime ? Stopwatch.GetTimestamp() : 0;
            if (payload != null)
            {
                // Every answer we send, with the prompt it answered (the play search replays our turn from its last decision).
                try { ResponseSent?.Invoke(state, _dispatcher.LastData, payload); }
                catch { /* a listener must never cost the bot its answer */ }
            }
            if (payload == null)
            {
                if (DuelLog != null && state is BotState.None or BotState.WaitingForDeck)
                    await DuelLog.OnIdleAsync();
                return true;
            }
            long answerRecorded = MeasureDecisionTime ? Stopwatch.GetTimestamp() : 0;
            bool accepted;
            long sent = 0;
            try
            {
                accepted = await SendResponse(payload, ct);
                sent = MeasureDecisionTime ? Stopwatch.GetTimestamp() : 0;
            }
            finally
            {
                DuelLog?.WritePending();
                AnswerWritten?.Invoke();
                StartAnswerAcknowledgement(state);
            }
            long written = MeasureDecisionTime ? Stopwatch.GetTimestamp() : 0;
            KeepAnsweredBoard(state, _dispatcher.LastData, payload, accepted);
            if (LiveApi && _api.TakeLatencyByInFlight() is { Length: > 0 } latency)
                LogNote("request time by requests in flight: " + latency);
            ReportEmptyZones();
            if (MeasureDecisionTime)
            {
                static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
                long logTicks = _dispatcher.DecisionLogTicks;
                // Into the duel's log (kept with it; the console keeps only the last two sessions).
                LogNote(FormattableString.Invariant(
                    $"decision-timing|prompt={state}|header_ms={Ms(headerRead - start):0.0}|turn_ms={Ms(turnRecorded - headerRead):0.0}|record_ms={Ms(promptRecorded - turnRecorded):0.0}|prompt_read_ms={Ms(_promptReadTicks):0.0}|decide_ms={Ms(dispatched - promptRecorded - _promptReadTicks - logTicks):0.0}|log_ms={Ms(logTicks):0.0}|answer_record_ms={Ms(answerRecorded - dispatched):0.0}|send_ms={Ms(sent - answerRecorded):0.0}|write_ms={Ms(written - sent):0.0}|total_ms={Ms(sent - start):0.0}|requests={_api.RequestCount - requestsBefore}|record_requests={requestsRecorded - requestsBefore}|record_kinds={recordKinds}|later_kinds={_api.TakeRequestKinds()}|accepted={accepted}"));
            }
            return accepted;
        }
        /// <summary>
        /// Queries information about the bot side of the field
        /// </summary>
        /// <returns>Structure containing the data</returns>
        // Per-decision cache of the bot's field. Nothing on the field changes while the bot is deciding (one heartbeat:
        // read the state, decide, log, respond), but the brains and the duel log ask for the field and individual cards
        // dozens of times per decision, and each ask is an HTTP call to Omega. A new heartbeat starts a new generation,
        // so every decision still sees a fresh field.
        private int _fieldGeneration;
        private readonly object _fieldCacheLock = new();

        /// <summary>The current decision's number: changes whenever the field may have changed (a new heartbeat or offline decision).</summary>
        public int FieldGeneration
        {
            get => Volatile.Read(ref _fieldGeneration);
        }
        private sealed record CachedField(int Generation, Task<FieldInfo> Info);
        private volatile CachedField? _fieldCache;
        private readonly Dictionary<(int Controller, int Location, int Sequence), Task<DynamicCard>> _cardCache = new();
        private int _cardCacheGeneration = -1;
        private (int Generation, OmegaApiClient Api, Task<FieldInfo> Info)? _playerFieldCache;
        private readonly Dictionary<(int Controller, int Location, int Sequence), Task<DynamicCard>> _playerCardCache = new();
        private int _playerCardCacheGeneration = -1;
        private bool HasHeldPrompt => (BotState)CurrentStateHeader.CurrentStateCode is not
            (BotState.None or BotState.WaitingForDeck or BotState.RockPaperScissors);

        /// <summary>The live HTTP API has a held prompt, so independent card reads can overlap.</summary>
        public bool CanOverlapCardReads => HasHeldPrompt && _api.GetType() == typeof(OmegaApiClient);

        public Task<FieldInfo> GetBotFieldInfo()
        {
            // Read without the lock (asked for many times per decision).
            if (_fieldCache is { } read && read.Generation == FieldGeneration && !read.Info.IsFaulted && !read.Info.IsCanceled)
                return read.Info;
            lock (_fieldCacheLock)
            {
                if (_fieldCache is { } cached && cached.Generation == _fieldGeneration && !cached.Info.IsFaulted && !cached.Info.IsCanceled)
                    return cached.Info;
                var fetch = _api.GetType() == typeof(OmegaApiClient)
                    ? ResolveTheirEmptyZonesAsync(NameOwnHandAsync(_api.GetBotFieldInfo(BotID)), _fieldGeneration)
                    : _api.GetBotFieldInfo(BotID);
                _fieldCache = new(_fieldGeneration, fetch);
                return fetch;
            }
        }

        /// <summary>
        /// Our hand as Omega gives it to us can hold a card it doesn't name (id 0: seen for a card just drawn). The player's view of
        /// our hand is asked for it, taken only when it lists as many cards and agrees with every card we can name.
        /// </summary>
        private async Task<FieldInfo> NameOwnHandAsync(Task<FieldInfo> read)
        {
            var info = await read;
            if (info.OwnSide.Hand is not { } hand || Array.IndexOf(hand, 0) < 0)
                return info;
            string result;
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                // (Shared with the hunches, which read the same view for this prompt: one request.)
                var first = HasHeldPrompt && OmegaApiClient.Current == _api ? GetPlayerFieldForDecision() : _api.GetPlayerFieldInfo(limit.Token);
                var seen = (await first.WaitAsync(limit.Token)).EnemySide.Hand ?? Array.Empty<int>();
                // The view can lag behind a draw (2026-12-08: 5 cards against our 6): read it again.
                // It can also list the new card without its name yet (2026-12-09 #33: "doesn't name it either"): read again for that too.
                bool Named(int[] view) => view.All(id => id > 0);
                // A view that names none of our cards is a hidden hand, not a late one: waiting doesn't change it (2026-12-10: 72 such
                // reads in the live logs, each waiting 0.5 s; none ever named the card).
                bool Hidden(int[] view) => view.Length > 1 && view.All(id => id <= 0);
                for (int again = 0; again < 3 && !Hidden(seen) && (seen.Length != hand.Length || (!Named(seen) && again < 2)); again++)
                {
                    await Task.Delay(250, limit.Token);
                    lock (_fieldCacheLock)
                        _playerFieldCache = null; // that view lagged: nobody else is to use it
                    seen = (await _api.GetPlayerFieldInfo(limit.Token)).EnemySide.Hand ?? Array.Empty<int>();
                }
                // The view may order the hand differently (2026-12-09: same count, positions disagreed), so compare contents:
                // every card we can name must be in the view; what is left over names the unnamed ones.
                var left = seen.Where(id => id > 0).ToList();
                bool agrees = seen.Length == hand.Length && hand.Where(id => id > 0).All(id => left.Remove(id));
                if (agrees)
                {
                    var rest = new Queue<int>(left);
                    var named = hand.Select(id => id > 0 ? id : (rest.Count > 0 ? rest.Dequeue() : 0)).ToArray();
                    info.OwnSide.Hand = named;
                    var found = named.Where((id, i) => hand[i] == 0).ToArray();
                    result = found.All(id => id > 0)
                        ? $"the player's view names it: {string.Join(", ", found.Select(Logging.CardNames.Get))}"
                        : "the player's view doesn't name it either";
                }
                else
                    result = $"the player's view lists another hand (view: {string.Join(", ", seen.Select(Logging.CardNames.Get))}; ours: {string.Join(", ", hand.Select(Logging.CardNames.Get))})";
            }
            catch (Exception ex) { result = $"the player's view couldn't be read ({ex.Message})"; }
            LogNote($"unnamed card in our hand: {result}");
            return info;
        }

        public static Task<FieldInfo> GetPlayerFieldInfo() =>
            OmegaApiClient.Current.GetPlayerFieldInfo();

        public static Task<DynamicCard> GetPlayerFieldCardInfo(int controller, int location, int sequence) =>
            OmegaApiClient.Current.GetPlayerFieldCardInfo(controller, location, sequence);

        public Task<FieldInfo> GetPlayerFieldForDecision()
        {
            var api = OmegaApiClient.Current;
            if (api.GetType() != typeof(OmegaApiClient) || !HasHeldPrompt)
                return api.GetPlayerFieldInfo();
            lock (_fieldCacheLock)
            {
                if (_playerFieldCache is { } cached && cached.Generation == _fieldGeneration &&
                    cached.Api == api && !cached.Info.IsFaulted && !cached.Info.IsCanceled)
                    return cached.Info;
                var fetch = api.GetPlayerFieldInfo();
                _playerFieldCache = (_fieldGeneration, api, fetch);
                return fetch;
            }
        }

        /// <summary>The raw player view. Field callers mask hidden cards before giving them to the brain.</summary>
        public Task<DynamicCard> GetPlayerCardForDecision(int controller, int location, int sequence)
        {
            var api = OmegaApiClient.Current;
            if (api != _api || api.GetType() != typeof(OmegaApiClient) || !HasHeldPrompt)
                return api.GetPlayerFieldCardInfo(controller, location, sequence);
            lock (_fieldCacheLock)
            {
                ResetPlayerCardsIfNeeded();
                var key = (controller, location, sequence);
                if (_playerCardCache.TryGetValue(key, out var cached) && CanReuseCardRead(cached))
                    return cached;
                var fetch = api.GetPlayerFieldCardInfo(controller, location, sequence);
                _playerCardCache[key] = fetch;
                return fetch;
            }
        }

        // Call with _fieldCacheLock held.
        private void ResetPlayerCardsIfNeeded()
        {
            if (_playerCardCacheGeneration == _fieldGeneration)
                return;
            _playerCardCache.Clear();
            _playerCardCacheGeneration = _fieldGeneration;
        }

        public Task<DynamicCard> GetBotFieldCardInfo(int controller, int location, int sequence)
        {
            lock (_fieldCacheLock)
            {
                if (_cardCacheGeneration != _fieldGeneration)
                {
                    _cardCache.Clear();
                    _cardCacheGeneration = _fieldGeneration;
                }
                var key = (controller, location, sequence);
                if (_cardCache.TryGetValue(key, out var cached) && CanReuseCardRead(cached))
                    return cached;
                var fetch = OwnExtraId(controller, location, sequence) is > 0 and var id && _ownExtraCards.TryGetValue(id, out var kept)
                    ? Task.FromResult(At(kept, sequence))
                    : KnownEmptyZone(controller, location, sequence) ?? FetchCardAsync();
                _cardCache[key] = fetch;
                return fetch;
            }

            static DynamicCard At(DynamicCard card, int sequence)
            {
                card.CurrentCoordinates.Sequence = (byte)sequence;
                return card;
            }

            async Task<DynamicCard> FetchCardAsync()
            {
                bool liveField = location is 4 or 8 && _api.GetType() == typeof(OmegaApiClient);
                bool canUseTheirView = liveField && controller == 1 &&
                    (BotState)CurrentStateHeader.CurrentStateCode is BotState.SelectIdleCmd or BotState.SelectBattleCmd;
                int? publicId = null;
                if (liveField && controller == 1)
                {
                    if (canUseTheirView)
                        publicId = PublicId((await GetBotFieldInfo()).EnemySide, location, sequence);
                    else if (_fieldCache is { } field && field.Generation == FieldGeneration && field.Info.IsCompletedSuccessfully)
                        publicId = PublicId(field.Info.Result.EnemySide, location, sequence);
                }
                // Their face-up field cards: their own view (in the graveyard its facts are left over from the field), which holds more (one request). With an activation possibly on the chain
                // both are read, below: the bot's view has the chain's targets.
                if (canUseTheirView && publicId is > 0 &&
                    await PublicViewAsync(1, location, sequence) is { } seen && seen.ID == publicId && seen.IsFaceup())
                {
                    CardDatabase.RegisterAlias(seen.ID, seen.Alias);
                    return FromTheirView(seen);
                }
                int generation = FieldGeneration;
                DynamicCard card;
                try { card = await _api.GetBotFieldCardInfo(BotID, controller, location, sequence); }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    SawEmptyZone(controller, location, sequence, generation);
                    throw;
                }
                // Omega counts the targets on their card from their side (0 = them, 1 = us). Everything here, DuelSim included,
                // counts from ours.
                bool theirCard = controller == 1 && LiveApi;
                if (theirCard)
                    card.CurrentChainTargets = Flip(card.CurrentChainTargets);
                // The opponent's view of the same card (live only: offline boards have no such view), once ours shows it face up:
                // asking for both at once saved nothing (Omega answers one request per two frames) and read our set cards for nothing.
                if (liveField && card.ID > 0 && card.IsFaceup() &&
                    await PublicViewAsync(controller, location, sequence) is { } theirs)
                {
                    AddPublicFacts(ref card, theirs);
                    // Their own view often holds the chain targets ours leaves out (seen live 2026-12-10).
                    if (theirCard && theirs.ID == card.ID && card.CurrentChainTargets is not { Length: > 0 })
                        card.CurrentChainTargets = Flip(theirs.CurrentChainTargets);
                }
                // Visible cards carry their official id as Alias: lets the card database resolve server-only ids.
                if (card.ID > 0)
                    CardDatabase.RegisterAlias(card.ID, card.Alias);
                if (OwnExtraId(controller, location, sequence) == card.ID && card.ID > 0)
                    _ownExtraCards[card.ID] = card;
                return card;
            }
        }

        // Our Extra Deck cards, by id, kept between prompts: nothing about a card changes while it waits there, and reading them one by
        // one was 15 requests on every prompt. Hand, graveyard and field cards are read afresh.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, DynamicCard> _ownExtraCards = new();

        /// <summary>The card this decision's field lists at that place in our Extra Deck (live only); 0 for anywhere else.</summary>
        private int OwnExtraId(int controller, int location, int sequence) =>
            controller == 0 && location == (int)CardLocation.Extra && _api.GetType() == typeof(OmegaApiClient) &&
            _fieldCache is { } field && field.Generation == FieldGeneration && field.Info.IsCompletedSuccessfully &&
            field.Info.Result.OwnSide.Extra is { } extra && sequence >= 0 && sequence < extra.Length ? extra[sequence] : 0;

        private bool CanReuseCardRead(Task<DynamicCard> read)
        {
            if (!read.IsFaulted)
                return !read.IsCanceled;
            // Omega uses 404 for an empty slot. The search, rules and logger may all ask for that slot
            // while Omega is waiting for this answer. Keep retrying other failures and read again next poll.
            return HasHeldPrompt &&
                read.Exception?.InnerException is HttpRequestException { StatusCode: HttpStatusCode.NotFound };
        }

        private readonly Dictionary<(int, int, int), Task<bool?>> _properCache = new();
        private int _properCacheGeneration = -1;

        /// <summary>
        /// Whether the card there (field, graveyard, banished) was properly summoned, as the opponent's view remembers it. Null: not known
        /// (offline board, no answer, another card, or nothing filled in).
        /// </summary>
        public Task<bool?> ProperlySummonedAsync(int controller, int location, int sequence, int id)
        {
            if (_api.GetType() != typeof(OmegaApiClient))
                return Task.FromResult<bool?>(null);
            lock (_fieldCacheLock)
            {
                if (_properCacheGeneration != _fieldGeneration)
                {
                    _properCache.Clear();
                    _properCacheGeneration = _fieldGeneration;
                }
                var key = (controller, location, sequence);
                return _properCache.TryGetValue(key, out var cached) ? cached : _properCache[key] = Read();
            }

            async Task<bool?> Read()
            {
                var key = (controller, location, sequence);
                // A card in a graveyard or banished stays as properly summoned (or not) as it arrived: the answer is kept while
                // both players' graveyards, banished cards and Extra Decks list as they did, instead of one request every prompt.
                string? piles = IsPile(location) && HasHeldPrompt ? await PileListsAsync() : null;
                if (piles != null)
                    lock (_properKept)
                        if (_properKeptPiles == piles && _properKept.TryGetValue(key, out var known) && known.Id == id)
                            return known.Proper;
                bool? proper = await PublicViewAsync(controller, location, sequence) is { } seen && seen.ID == id && seen.IsFaceup() &&
                               (seen.Reason != 0 || seen.Status != 0)
                    ? (seen.Status & (int)Status.ProcComplete) != 0 : null;
                if (piles != null && proper is { } answer)
                    lock (_properKept)
                    {
                        if (_properKeptPiles != piles)
                        {
                            _properKept.Clear();
                            _properKeptPiles = piles;
                        }
                        _properKept[key] = (id, answer);
                    }
                return proper;
            }
        }

        private readonly Dictionary<(int, int, int), (int Id, bool Proper)> _properKept = new();
        private string? _properKeptPiles;

        private async Task<string> PileListsAsync()
        {
            var field = await GetBotFieldInfo();
            static string Ids(int[]? ids) => ids == null ? "" : string.Join(',', ids);
            var (own, theirs) = (field.OwnSide, field.EnemySide);
            return $"{DuelSerial}|{Ids(own.Grave)}|{Ids(own.Banish)}|{Ids(own.Extra)}|{Ids(theirs.Grave)}|{Ids(theirs.Banish)}|{Ids(theirs.Extra)}";
        }

        // Their card there as the bot's own board list names it (0: empty or hidden): their view is only used for that card.
        private static int PublicId(CardInfo side, int location, int sequence)
        {
            var zones = location == 4 ? side.MonsterZones : side.SpellZones;
            return zones != null && (uint)sequence < (uint)zones.Length && zones[sequence].Cards is { Length: > 0 } cards ? cards[0] : 0;
        }

        // Their view counts the players the other way round.
        private static CardCoordinate FlipOne(CardCoordinate c) =>
            c.Location == 0 ? c : new CardCoordinate { Controller = (byte)(1 - Math.Min((int)c.Controller, 1)), Location = c.Location, Sequence = c.Sequence };
        private static CardCoordinate[] Flip(CardCoordinate[]? list) => (list ?? Array.Empty<CardCoordinate>()).Where(c => c.Location != 0).Select(FlipOne).ToArray();

        /// <summary>
        /// A card read from the opponent's view, with every player number turned to ours (0 = the bot): its place and owner, and the
        /// places of everything it targets, equips, negates or is targeted by. That view counts from their side.
        /// </summary>
        public static DynamicCard InOurNumbering(DynamicCard card)
        {
            card.CurrentCoordinates = FlipOne(card.CurrentCoordinates);
            card.Owner = (byte)(1 - Math.Min((int)card.Owner, 1));
            (card.ReasonCard, card.EquipTarget, card.Negator, card.Negating) =
                (FlipOne(card.ReasonCard), FlipOne(card.EquipTarget), FlipOne(card.Negator), FlipOne(card.Negating));
            (card.EquipCards, card.TargetCards) = (Flip(card.EquipCards), Flip(card.TargetCards));
            (card.OwnTargets, card.ChainOnlyOwnTargets, card.CurrentChainTargets) =
                (Flip(card.OwnTargets), Flip(card.ChainOnlyOwnTargets), Flip(card.CurrentChainTargets));
            return card;
        }

        /// <summary>
        /// A card of theirs from their own view, as the bot's would show it: players the other way round, none of their moves, Status kept
        /// apart (PublicStatus), and no chain targets (no chain is open where this view stands alone).
        /// </summary>
        internal static DynamicCard FromTheirView(DynamicCard card)
        {
            card.CurrentCoordinates = FlipOne(card.CurrentCoordinates);
            card.Owner = (byte)(1 - Math.Min((int)card.Owner, 1));
            (card.ReasonCard, card.EquipTarget, card.Negator, card.Negating) =
                (FlipOne(card.ReasonCard), FlipOne(card.EquipTarget), FlipOne(card.Negator), FlipOne(card.Negating));
            (card.EquipCards, card.TargetCards) = (Flip(card.EquipCards), Flip(card.TargetCards));
            card.OwnTargets = card.ChainOnlyOwnTargets = card.CurrentChainTargets = Array.Empty<CardCoordinate>();
            card.ActionIndex = new int[16];
            card.ActionActivateIndex = Array.Empty<ActivationCardIndex>();
            (card.SelectSeq, card.OpParam1, card.OpParam2) = (0, 0, 0);
            (card.PublicStatus, card.PublicKnown, card.Status) = (card.Status, card.Reason != 0 || card.Status != 0, 0);
            return card;
        }

        private async Task<DynamicCard?> PublicViewAsync(int controller, int location, int sequence)
        {
            var key = (1 - controller, location, sequence);
            bool cache = HasHeldPrompt;
            int generation = FieldGeneration;
            if (cache)
            {
                lock (_fieldCacheLock)
                {
                    ResetPlayerCardsIfNeeded();
                    generation = _fieldGeneration;
                    if (_playerCardCache.TryGetValue(key, out var cached) && cached.IsCompletedSuccessfully)
                        return cached.Result;
                }
            }
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                var fetch = _api.GetPlayerFieldCardInfo(key.Item1, location, sequence, limit.Token);
                var card = await fetch;
                if (cache)
                {
                    lock (_fieldCacheLock)
                    {
                        if (generation == _fieldGeneration &&
                            (!_playerCardCache.TryGetValue(key, out var current) || current.IsFaulted || current.IsCanceled))
                            _playerCardCache[key] = fetch;
                    }
                }
                return card;
            }
            catch { return null; } // best effort: the bot's own view stands
        }

        /// <summary>
        /// Omega leaves facts both players can see (why a card is there, what it targets, effects other cards gave it, its status) empty in a
        /// bot's view and fills them in for the player. Taken over only for a face-up card both views agree on; nothing hidden is read.
        /// </summary>
        internal static void AddPublicFacts(ref DynamicCard card, in DynamicCard theirs)
        {
            if (theirs.ID != card.ID || theirs.Position != card.Position || !theirs.IsFaceup())
                return;
            if (card.Reason == 0)
                card.Reason = theirs.Reason;
            (card.PublicStatus, card.PublicKnown) = (theirs.Status, theirs.Reason != 0 || theirs.Status != 0);
            if (card.ReasonCard.Location == 0)
                card.ReasonCard = FlipOne(theirs.ReasonCard);
            if ((card.AdditionalDescs?.Length ?? 0) == 0)
                card.AdditionalDescs = theirs.AdditionalDescs ?? Array.Empty<int>();
            if ((card.AdditionalTexts?.Length ?? 0) == 0)
                card.AdditionalTexts = theirs.AdditionalTexts ?? Array.Empty<string>();
            if ((card.TargetCards?.Length ?? 0) == 0)
                card.TargetCards = Flip(theirs.TargetCards);
        }

        public static async Task<DeckData> GetPlayerDeck() =>
            await OmegaApiClient.Current.GetPlayerDeck();

        internal Task<T> GetBotStateAs<T>(CancellationToken ct = default)
        {
            if (!MeasureDecisionTime)
                return _promptJson is { } read ? DecodePromptAsync(read, ct) : _api.GetBotStateAs<T>(BotID, ct);
            return MeasuredReadAsync();

            static async Task<T> DecodePromptAsync(Task<(string? Json, ExceptionDispatchInfo? Error)> read, CancellationToken ct)
            {
                var (json, error) = await read;
                ct.ThrowIfCancellationRequested();
                error?.Throw();
                return OmegaApiClient.Decode<T>(json!);
            }

            async Task<T> MeasuredReadAsync()
            {
                long start = Stopwatch.GetTimestamp();
                try
                {
                    return _promptJson is { } pending
                        ? await DecodePromptAsync(pending, ct) : await _api.GetBotStateAs<T>(BotID, ct);
                }
                finally { _promptReadTicks += Stopwatch.GetTimestamp() - start; }
            }
        }

        private async Task<(string? Json, ExceptionDispatchInfo? Error)> PrefetchPromptAsync(CancellationToken ct)
        {
            // The handler observes the same failures and retry budget as a direct read.
            try { return (await _api.ReadPromptJsonAsync(BotID, ct), null); }
            catch (Exception ex) { return (null, ExceptionDispatchInfo.Capture(ex)); }
        }

        internal async Task<bool> SendResponse(byte[] data, CancellationToken ct = default)
        {
            string encoded = data.Base64Encode().ToSafeB64();
            return await _api.SendBotResponse(BotID, encoded, ct);
        }

        public async Task<bool> SendResponse(BinaryWriter pkt)
        {
            byte[] data = ((MemoryStream)pkt.BaseStream).ToArray();
            return await SendResponse(data);
        }

        public static async Task<DBCardList> GetMatchingCards(params int[] filters) =>
            await OmegaApiClient.Current.GetMatchingCards(filters);
        /// <summary>
        /// While on end screen on rematchable duel it will send the rematch request as if you tapped rematch
        /// </summary>
        /// <returns>Rematch Duel</returns>
        public static async Task<string> RematchDuel() =>
            await OmegaApiClient.Current.RematchDuel();

        internal void LogBattleCmdState(BattleCmdData data)
        {
            BotLogger.Log(BotID, "BattleCmd", $"Attackable={data.AttackableCards?.Length ?? 0} Activable={data.ActivableCards?.Length ?? 0} CanM2={data.CanMainPhaseTwo} CanEnd={data.CanEndPhase}");
            if (data.AttackableCards != null)
            {
                for (int i = 0; i < data.AttackableCards.Length; i++)
                {
                    var c = data.AttackableCards[i];
                    int attackIdx = (c.ActionIndex != null && c.ActionIndex.Length > (int)Enum.BattleAction.Attack)
                        ? c.ActionIndex[(int)Enum.BattleAction.Attack]
                        : -1;
                    BotLogger.Log(BotID, "BattleCmd", $"  [{i}] ID={c.ID} ATK={c.Attack} Zone={c.CurrentCoordinates.Sequence} ActionIndex[Attack]={attackIdx} Attacked={c.Attacked} DirectOK={c.CanDirectAttack}");
                }
            }
        }
    }
}
