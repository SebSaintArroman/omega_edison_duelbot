using System.Diagnostics;
using System.Text.Json;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;

namespace OmegaBotWrapper
{
    /// <summary>
    /// CHECK ONLY: nothing is reused yet. Omega answers one request per two frames, and most of a prompt's card reads are graveyard and
    /// banished cards (2026-12-10). This remembers each one and, when it is read again with its pile unchanged, logs whether the kept copy
    /// would have matched. While no prompt is waiting it also reads those cards ahead and re-checks them, one request at a time.
    /// </summary>
    public partial class DuelBotWrapper
    {
        private sealed record KeptCard(int[] Pile, Dictionary<string, string> Facts);

        private readonly Dictionary<(bool Theirs, int Controller, int Location, int Sequence), KeptCard> _keptPileCards = new();
        private readonly object _keptLock = new();
        private int _keptSerial = -1;
        private int _reusable, _differed, _deadChecks, _deadDiffered;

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

        private bool LiveApi => _api.GetType() == typeof(OmegaApiClient);

        private static bool IsPile(int location) => location is (int)CardLocation.Grave or (int)CardLocation.Removed;

        private static int[]? PileOf(Struct.FieldInfo field, int controller, int location)
        {
            var side = controller == 0 ? field.OwnSide : field.EnemySide;
            return location == (int)CardLocation.Grave ? side.Grave : side.Banish;
        }

        /// <summary>A graveyard or banished card was just read for this prompt: compared with the kept copy, then kept.</summary>
        private void CheckPileRead(bool theirs, int controller, int location, int sequence, in DynamicCard card)
        {
            if (!LiveApi || !IsPile(location) || _fieldCache is not { } cached || cached.Generation != FieldGeneration ||
                !cached.Info.IsCompletedSuccessfully)
                return;
            // (Their view numbers the players the other way round; the pile list is the bot's, so keys are the bot's numbering.)
            Keep((theirs, controller, location, sequence), PileOf(cached.Info.Result, controller, location), card, deadTime: false);
        }

        private void Keep((bool Theirs, int Controller, int Location, int Sequence) key, int[]? pile, in DynamicCard card, bool deadTime)
        {
            if (pile == null || key.Sequence < 0 || key.Sequence >= pile.Length)
                return;
            var facts = new Dictionary<string, string>(CardFields.Length);
            object boxed = card;
            foreach (var field in CardFields)
                facts[field.Name] = JsonSerializer.Serialize(field.GetValue(boxed), field.FieldType, FactJson);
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
                    if (deadTime) _deadChecks++; else _reusable++;
                    if (changed.Count > 0)
                    {
                        if (deadTime) _deadDiffered++; else _differed++;
                        note = $"pile reuse check: DIFFERENT {Logging.CardNames.Get(pile[key.Sequence])} ({(key.Controller == 0 ? "bot" : "opponent")} " +
                               $"{(CardLocation)key.Location} #{key.Sequence}, {(key.Theirs ? "player's" : "bot's")} view, " +
                               $"{(deadTime ? "waiting" : $"{(BotState)CurrentStateHeader.CurrentStateCode}")}): {string.Join("; ", changed)}";
                    }
                }
                _keptPileCards[key] = new KeptCard((int[])pile.Clone(), facts);
            }
            if (note != null)
                LogNote(note);
        }

        /// <summary>After an answer: how many of this prompt's reads a kept copy could have replaced.</summary>
        private void ReportPileCheck()
        {
            string note;
            lock (_keptLock)
            {
                if (_reusable + _deadChecks == 0)
                    return;
                note = $"pile reuse check: {_reusable} read(s) could have been reused, {_differed} would have differed; " +
                       $"{_deadChecks} re-check(s) while waiting, {_deadDiffered} differed";
                _reusable = _differed = _deadChecks = _deadDiffered = 0;
            }
            LogNote(note);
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
