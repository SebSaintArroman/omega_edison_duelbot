using System.Diagnostics;
using System.Text.Json;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;

namespace OmegaBotWrapper
{
    /// <summary>
    /// Live read-through checks and duel-log readers. Graveyard / banished reuse was removed 2026-12-14 (never answered a live read);
    /// what stays is evidence only: hand and view reads made anyway are compared with the last one, and nothing is answered from them.
    /// </summary>
    public partial class DuelBotWrapper
    {
        private readonly object _keptLock = new();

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

        /// <summary>A card was just read for this prompt: our hand cards are compared with the last read of the slot.</summary>
        private void CheckPileRead(bool theirs, int controller, int location, int sequence, in DynamicCard card)
        {
            if (!LiveApi || theirs || controller != 0 || location != (int)CardLocation.Hand || _fieldCache is not { } cached ||
                cached.Generation != FieldGeneration || !cached.Info.IsCompletedSuccessfully)
                return;
            CheckHandRead(cached.Info.Result.OwnSide.Hand, sequence, card);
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
        // Of those, away from the Main Phase menu: every live difference so far was at that menu (action indexes, positions).
        private int _handSameAway, _handDifferedAway;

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
                    bool away = (BotState)CurrentStateHeader.CurrentStateCode != BotState.SelectIdleCmd;
                    if (changed.Count == 0)
                    {
                        _handSame++;
                        if (away) _handSameAway++;
                    }
                    else
                    {
                        _handDiffered++;
                        if (away) _handDifferedAway++;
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

        // A face-up field card is read twice: our view, then the player's for the facts ours leaves out. Whether the second could be
        // skipped: compared here when the field list and our view of the card are as they were (nothing is reused or asked for).
        private readonly Dictionary<(int, int, int), (string Board, string Ours, string Theirs)> _viewSeen = new();
        private int _viewSame, _viewDiffered, _viewNotes;

        private void CheckViewRead(int controller, int location, int sequence, in DynamicCard ours, in DynamicCard theirs)
        {
            if (_fieldCache is not { } cached || cached.Generation != FieldGeneration || !cached.Info.IsCompletedSuccessfully)
                return;
            var info = cached.Info.Result;
            string board = Newtonsoft.Json.JsonConvert.SerializeObject(info) + "/" + DuelSerial + "/" + CurrentStateHeader.CurrentTurn;
            string mine = string.Join(";", FactsOf(ours).Where(f => f.Key is not ("ActionIndex" or "ActionActivateIndex")).Select(f => f.Value));
            var seen = FactsOf(theirs);
            string public_ = string.Join(";", new[] { "Reason", "ReasonCard", "Status", "AdditionalDescs", "AdditionalTexts", "TargetCards", "Position", "ID", "CurrentChainTargets" }
                .Select(name => seen.GetValueOrDefault(name)));
            string? note = null;
            lock (_keptLock)
            {
                if (_viewSeen.TryGetValue((controller, location, sequence), out var last) && last.Board == board && last.Ours == mine)
                {
                    if (last.Theirs == public_)
                        _viewSame++;
                    else
                    {
                        _viewDiffered++;
                        if (_viewNotes++ < 20)
                            note = $"view reuse check: DIFFERENT {Logging.CardNames.Get(ours.ID)} ({(controller == 0 ? "our" : "their")} " +
                                   $"{(CardLocation)location} #{sequence}, {(BotState)CurrentStateHeader.CurrentStateCode}): {last.Theirs} -> {public_}";
                    }
                }
                _viewSeen[(controller, location, sequence)] = (board, mine, public_);
            }
            if (note != null)
                LogNote(note);
        }

        /// <summary>After an answer: this prompt's reads answered from kept copies, and the re-checks since the last report.</summary>
        private void ReportPileCheck()
        {
            string? hand = null, view = null;
            lock (_keptLock)
            {
                if (_handSame + _handDiffered > 0)
                {
                    hand = $"hand reuse check: {_handSame} read(s) as before, {_handDiffered} differed " +
                           $"(away from the Main Phase menu: {_handSameAway} as before, {_handDifferedAway} differed)";
                    _handSame = _handDiffered = _handSameAway = _handDifferedAway = 0;
                }
            }
            lock (_keptLock)
            {
                if (_viewSame + _viewDiffered > 0)
                {
                    view = $"view reuse check: {_viewSame} read(s) as before, {_viewDiffered} differed";
                    _viewSame = _viewDiffered = 0;
                }
            }
            if (hand != null)
                LogNote(hand);
            if (view != null)
                LogNote(view);
        }
    }
}
