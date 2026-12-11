using System.Diagnostics;
using System.Text.Json;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;

namespace OmegaBotWrapper
{
    /// <summary>
    /// Omega answers one request per two frames, and most of a prompt's card reads are graveyard and banished cards. Each one read is kept,
    /// and answers the next read of it at our Main / Battle Phase menus while its pile (read afresh each prompt) is unchanged; chain
    /// windows and every other prompt read afresh. (Checked first, 2026-12-10: 476 reusable reads and 2544 re-checks, none differed.)
    /// While no prompt is waiting those cards are read ahead and re-checked, one request at a time; any difference is logged.
    /// </summary>
    public partial class DuelBotWrapper
    {
        private sealed record KeptCard(int[] Pile, Dictionary<string, string> Facts, DynamicCard Card);

        private readonly Dictionary<(bool Theirs, int Controller, int Location, int Sequence), KeptCard> _keptPileCards = new();
        private readonly object _keptLock = new();
        private int _keptSerial = -1;
        private int _reused, _differed, _deadChecks, _deadDiffered;
        // Graveyard / banished cards read afresh from the bot's view: at our Main / Battle Phase menus (where a kept copy could have
        // answered) and at every other prompt. Last night's live games reused none and the log couldn't say why (2026-12-11).
        private int _menuReads, _otherReads;

        private static readonly System.Reflection.FieldInfo[] CardFields = typeof(DynamicCard).GetFields();
        private static readonly JsonSerializerOptions FactJson = new() { IncludeFields = true };

        /// <summary>The chain now open, as Omega's duel log lists it (live only; empty when it can't be read).</summary>
        public async Task<IReadOnlyList<OmegaDuelLog.Link>> OpenChainFromLogAsync()
        {
            if (!LiveApi)
                return Array.Empty<OmegaDuelLog.Link>();
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                return await _api.GetDuelLog(limit.Token) is { } log ? OmegaDuelLog.OpenChain(OmegaDuelLog.Parse(log)) : Array.Empty<OmegaDuelLog.Link>();
            }
            catch { return Array.Empty<OmegaDuelLog.Link>(); } // best effort: the board reads stand
        }

        private int _duelLogRead;

        /// <summary>The duel log's lines since the last call that nothing reads yet (cards moving, among others; draws are already gone).
        /// Kept in our log to learn how Omega words them. Live only.</summary>
        public async Task<IReadOnlyList<(bool Bot, string Text)>> NewDuelLogLinesAsync()
        {
            if (!LiveApi)
                return Array.Empty<(bool, string)>();
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                if (await _api.GetDuelLog(limit.Token) is not { } log)
                    return Array.Empty<(bool, string)>();
                var entries = OmegaDuelLog.Parse(log);
                // A shorter log is a new duel's.
                int from = entries.Count < _duelLogRead ? 0 : _duelLogRead;
                _duelLogRead = entries.Count;
                return entries.Skip(from).Where(e => e.Text.Length > 0).Select(e => (e.Bot, e.Text)).ToList();
            }
            catch { return Array.Empty<(bool, string)>(); }
        }

        private bool LiveApi => _api.GetType() == typeof(OmegaApiClient);

        private static bool IsPile(int location) => location is (int)CardLocation.Grave or (int)CardLocation.Removed;

        private static int[]? PileOf(Struct.FieldInfo field, int controller, int location)
        {
            var side = controller == 0 ? field.OwnSide : field.EnemySide;
            return location == (int)CardLocation.Grave ? side.Grave : side.Banish;
        }

        /// <summary>The kept copy of a graveyard or banished card, when this prompt may use it: our Main or Battle Phase menu, the pile as it
        /// was when the card was read, and no chain was targeting from or onto it then. Null: read it.</summary>
        private async Task<DynamicCard?> KeptPileCardAsync(int controller, int location, int sequence)
        {
            if (!LiveApi || !IsPile(location) ||
                (BotState)CurrentStateHeader.CurrentStateCode is not (BotState.SelectIdleCmd or BotState.SelectBattleCmd))
                return null;
            var pile = PileOf(await GetBotFieldInfo(), controller, location);
            lock (_keptLock)
            {
                if (pile == null || _keptSerial != DuelSerial || !_keptPileCards.TryGetValue((false, controller, location, sequence), out var kept) ||
                    !kept.Pile.AsSpan().SequenceEqual(pile) || kept.Card.ID != pile[sequence] ||
                    kept.Card.CurrentChainTargets is { Length: > 0 } || kept.Card.ChainOnlyOwnTargets is { Length: > 0 })
                    return null;
                _reused++;
                return kept.Card;
            }
        }

        /// <summary>A graveyard or banished card was just read for this prompt: compared with the kept copy, then kept.</summary>
        private void CheckPileRead(bool theirs, int controller, int location, int sequence, in DynamicCard card)
        {
            bool ownHand = !theirs && controller == 0 && location == (int)CardLocation.Hand;
            if (!LiveApi || !(IsPile(location) || ownHand) || _fieldCache is not { } cached || cached.Generation != FieldGeneration ||
                !cached.Info.IsCompletedSuccessfully)
                return;
            if (ownHand)
            {
                CheckHandRead(cached.Info.Result.OwnSide.Hand, sequence, card);
                return;
            }
            if (!theirs)
            {
                bool menu = (BotState)CurrentStateHeader.CurrentStateCode is BotState.SelectIdleCmd or BotState.SelectBattleCmd;
                Interlocked.Increment(ref menu ? ref _menuReads : ref _otherReads);
            }
            // (Their view numbers the players the other way round; the pile list is the bot's, so keys are the bot's numbering.)
            Keep((theirs, controller, location, sequence), PileOf(cached.Info.Result, controller, location), card, deadTime: false);
        }

        private static Dictionary<string, string> FactsOf(in DynamicCard card)
        {
            var facts = new Dictionary<string, string>(CardFields.Length);
            object boxed = card;
            foreach (var field in CardFields)
                facts[field.Name] = JsonSerializer.Serialize(field.GetValue(boxed), field.FieldType, FactJson);
            return facts;
        }

        // Our hand is read again at every prompt, the largest request cost left. Before any read is ever reused, live evidence:
        // each read made anyway is compared with the last one of that slot while the hand's list is the same. No request is added
        // and nothing is answered from these copies (2026-12-11).
        private readonly Dictionary<int, (int[] Hand, Dictionary<string, string> Facts)> _handSeen = new();
        private int _handSerial = -1, _handSame, _handDiffered, _handNotes;

        private void CheckHandRead(int[]? hand, int sequence, in DynamicCard card)
        {
            if (hand == null || sequence < 0 || sequence >= hand.Length || card.ID != hand[sequence])
                return;
            var facts = FactsOf(card);
            string? note = null;
            lock (_keptLock)
            {
                if (_handSerial != DuelSerial)
                {
                    _handSeen.Clear();
                    _handSerial = DuelSerial;
                    _handNotes = 0;
                }
                if (_handSeen.TryGetValue(sequence, out var last) && last.Hand.AsSpan().SequenceEqual(hand))
                {
                    var changed = facts.Where(f => last.Facts.GetValueOrDefault(f.Key) != f.Value)
                        .Select(f => $"{f.Key} {last.Facts.GetValueOrDefault(f.Key)} -> {f.Value}").ToList();
                    if (changed.Count == 0)
                        _handSame++;
                    else
                    {
                        _handDiffered++;
                        if (_handNotes++ < 20)
                            note = $"hand reuse check: DIFFERENT {Logging.CardNames.Get(card.ID)} (hand #{sequence}, " +
                                   $"{(BotState)CurrentStateHeader.CurrentStateCode}): {string.Join("; ", changed)}";
                    }
                }
                _handSeen[sequence] = ((int[])hand.Clone(), facts);
            }
            if (note != null)
                LogNote(note);
        }

        private void Keep((bool Theirs, int Controller, int Location, int Sequence) key, int[]? pile, in DynamicCard card, bool deadTime)
        {
            if (pile == null || key.Sequence < 0 || key.Sequence >= pile.Length)
                return;
            var facts = FactsOf(card);
            string? note = null;
            lock (_keptLock)
            {
                if (_keptSerial != DuelSerial)
                {
                    _keptPileCards.Clear();
                    _keptSerial = DuelSerial;
                }
                if (_keptPileCards.TryGetValue(key, out var kept) && kept.Pile.AsSpan().SequenceEqual(pile))
                {
                    var changed = facts.Where(f => kept.Facts.GetValueOrDefault(f.Key) != f.Value)
                        .Select(f => $"{f.Key} {kept.Facts.GetValueOrDefault(f.Key)} -> {f.Value}").ToList();
                    if (deadTime) _deadChecks++;
                    if (changed.Count > 0)
                    {
                        if (deadTime) _deadDiffered++; else _differed++;
                        note = $"pile reuse check: DIFFERENT {Logging.CardNames.Get(pile[key.Sequence])} ({(key.Controller == 0 ? "bot" : "opponent")} " +
                               $"{(CardLocation)key.Location} #{key.Sequence}, {(key.Theirs ? "player's" : "bot's")} view, " +
                               $"{(deadTime ? "waiting" : $"{(BotState)CurrentStateHeader.CurrentStateCode}")}): {string.Join("; ", changed)}";
                    }
                }
                _keptPileCards[key] = new KeptCard((int[])pile.Clone(), facts, card);
            }
            if (note != null)
                LogNote(note);
        }

        /// <summary>After an answer: this prompt's reads answered from kept copies, and the re-checks since the last report.</summary>
        private void ReportPileCheck()
        {
            string? note = null, hand = null;
            lock (_keptLock)
            {
                if (_reused + _differed + _deadChecks + _menuReads + _otherReads > 0)
                {
                    note = $"pile reuse: {_reused} read(s) answered from kept copies; {_differed} fresh read(s) differed from theirs; " +
                           $"{_deadChecks} re-check(s) while waiting, {_deadDiffered} differed; read afresh: {_menuReads} at a Main/Battle Phase " +
                           $"menu, {_otherReads} at other prompts";
                    _reused = _differed = _deadChecks = _deadDiffered = _menuReads = _otherReads = 0;
                }
                if (_handSame + _handDiffered > 0)
                {
                    hand = $"hand reuse check: {_handSame} read(s) as before, {_handDiffered} differed";
                    _handSame = _handDiffered = 0;
                }
            }
            if (note != null)
                LogNote(note);
            if (hand != null)
                LogNote(hand);
        }

        private Task _deadRead = Task.CompletedTask;
        private long _deadReadAt;
        private Struct.FieldInfo? _deadField;
        private int _deadNext;

        /// <summary>
        /// No prompt is waiting: one read at a time, a few a second, so a prompt that arrives waits behind one request at most. The pile
        /// lists first, then their cards in turn (new ones are read ahead, kept ones re-checked).
        /// </summary>
        private void PileDeadTimeStep(CancellationToken ct)
        {
            if (!LiveApi || !_deadRead.IsCompleted || Stopwatch.GetElapsedTime(_deadReadAt).TotalMilliseconds < 250)
                return;
            _deadReadAt = Stopwatch.GetTimestamp();
            _deadRead = Step();

            async Task Step()
            {
                try
                {
                    if (_deadField is not { } field)
                    {
                        _deadField = await _api.GetBotFieldInfo(BotID);
                        _deadNext = 0;
                        return;
                    }
                    var places = new List<(int Controller, int Location, int Sequence, int[] Pile)>();
                    for (int controller = 0; controller < 2; controller++)
                        foreach (int location in new[] { (int)CardLocation.Grave, (int)CardLocation.Removed })
                            if (PileOf(field, controller, location) is { } pile)
                                for (int i = 0; i < pile.Length; i++)
                                    if (pile[i] > 0)
                                        places.Add((controller, location, i, pile));
                    if (_deadNext >= places.Count)
                    {
                        _deadField = null; // all read: look at the lists again
                        return;
                    }
                    var at = places[_deadNext++];
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(TimeSpan.FromSeconds(1.5));
                    var card = await _api.GetBotFieldCardInfo(BotID, at.Controller, at.Location, at.Sequence);
                    if (card.ID == at.Pile[at.Sequence]) // (the pile moved on since it was listed: leave it)
                        Keep((false, at.Controller, at.Location, at.Sequence), at.Pile, card, deadTime: true);
                    else
                        _deadField = null;
                }
                catch { _deadField = null; } // best effort: nothing depends on it
            }
        }
    }
}
