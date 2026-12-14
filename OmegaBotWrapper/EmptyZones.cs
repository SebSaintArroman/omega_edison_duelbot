using System.Net;
using System.Text;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;

namespace OmegaBotWrapper
{
    // Omega lists an empty zone of theirs like a face-down card (id 0), and only the card query (404) tells them apart: up to 15
    // requests on every prompt, one per two frames (2026-12-11 live: record_requests = 18 - their field cards on 112 placement prompts).
    // Two kinds are answered here without a request, with the same 404 the query would give:
    //  - zones this format doesn't have (Extra Monster Zones, Pendulum Zones);
    //  - a zone already seen empty, while no card can have arrived there face down: their hand, deck, Extra Deck, graveyard, banished
    //    cards and field list as they did, every card of ours on the field is still where it was, and the turn is the same.
    // One answered zone is asked for anyway during each searched decision (the search takes longer than the request), so live games
    // check this continually: a card there is logged as "empty-zone check: WRONG" and nothing is skipped for the rest of the run.
    public partial class DuelBotWrapper
    {
        private readonly HashSet<(int Location, int Sequence)> _theirEmpty = new();
        private string? _emptySignature;
        private int[] _ownFieldSeen = Array.Empty<int>();
        private int _emptyGeneration = -1;
        private readonly List<(int Location, int Sequence)> _emptySkipped = new();
        private int _emptySkips, _emptyChecked, _emptyCheckAt;
        private static volatile bool _emptySkipWrong;

        // DUELBOT_ZONE_CHECK=1: every skip is also asked for and compared (DuelSim test runs).
        private static readonly bool CheckEverySkip = Environment.GetEnvironmentVariable("DUELBOT_ZONE_CHECK") == "1";

        private static bool NoSuchZone(int location, int sequence) =>
            location == (int)CardLocation.MonsterZone ? sequence >= 5 : sequence >= 6;

        // Call with _fieldCacheLock held. Their field zone the current prompt's field list shows without a card id.
        private bool UnnamedTheirZone(int controller, int location, int sequence, out Struct.FieldInfo field)
        {
            field = default;
            if (controller != 1 || location is not ((int)CardLocation.MonsterZone or (int)CardLocation.SpellZone) || !HasHeldPrompt ||
                !LiveApi || _fieldCache is not { } cached || cached.Generation != _fieldGeneration || !cached.Info.IsCompletedSuccessfully)
                return false;
            field = cached.Info.Result;
            var zones = location == (int)CardLocation.MonsterZone ? field.EnemySide.MonsterZones : field.EnemySide.SpellZones;
            return zones != null && (uint)sequence < (uint)zones.Length &&
                   !Array.Exists(zones[sequence].Cards ?? Array.Empty<int>(), static id => id > 0);
        }

        // Call with _fieldCacheLock held. Forgets what was seen empty once a card could have arrived face down.
        private void CheckEmptiesStand(in Struct.FieldInfo field)
        {
            if (_emptyGeneration == _fieldGeneration)
                return;
            _emptyGeneration = _fieldGeneration;
            _emptySkipped.Clear();
            var text = new StringBuilder(256);
            text.Append(DuelSerial).Append('/').Append(CurrentStateHeader.CurrentTurn);
            var theirs = field.EnemySide;
            Add(theirs.Hand); Add(theirs.Main); Add(theirs.Extra); Add(theirs.Grave); Add(theirs.Banish);
            foreach (var zone in theirs.MonsterZones ?? Array.Empty<CardArray>()) Add(zone.Cards);
            foreach (var zone in theirs.SpellZones ?? Array.Empty<CardArray>()) Add(zone.Cards);
            string signature = text.ToString();
            var own = (field.OwnSide.MonsterZones ?? Array.Empty<CardArray>()).Concat(field.OwnSide.SpellZones ?? Array.Empty<CardArray>())
                .Select(zone => zone.Cards is { Length: > 0 } ids ? ids[0] : 0).ToArray();
            bool ownStays = own.Length == _ownFieldSeen.Length;
            for (int i = 0; ownStays && i < own.Length; i++)
                ownStays = _ownFieldSeen[i] <= 0 || own[i] == _ownFieldSeen[i];
            if (signature != _emptySignature || !ownStays)
                _theirEmpty.Clear();
            _emptySignature = signature;
            _ownFieldSeen = own;

            void Add(int[]? ids)
            {
                text.Append('|');
                if (ids != null)
                    foreach (int id in ids)
                        text.Append(id).Append(',');
            }
        }

        /// <summary>
        /// Omega's field list shows an empty zone of theirs as [0], the same as a face-down card, and the brains read that list (their
        /// set cards, their monster count). Each of their zones listed that way is settled here before the list is handed on: a zone
        /// known empty, or whose card query answers 404, is made [] in the list; one that holds a card stays [0] (face-down).
        /// </summary>
        private async Task<Struct.FieldInfo> ResolveTheirEmptyZonesAsync(Task<Struct.FieldInfo> read, int generation)
        {
            var info = await read;
            if (!LiveApi || !HasHeldPrompt)
                return info;
            var unnamed = new List<(int Location, int Sequence)>();
            var empty = new List<(int Location, int Sequence)>();
            lock (_fieldCacheLock)
            {
                if (generation != _fieldGeneration)
                    return info; // a newer decision's: nobody reads this one
                CheckEmptiesStand(info);
                foreach (int location in new[] { (int)CardLocation.MonsterZone, (int)CardLocation.SpellZone })
                {
                    var zones = location == (int)CardLocation.MonsterZone ? info.EnemySide.MonsterZones : info.EnemySide.SpellZones;
                    for (int i = 0; zones != null && i < zones.Length; i++)
                    {
                        if (zones[i].Cards is not { Length: > 0 } ids || Array.Exists(ids, static id => id > 0))
                            continue;
                        if (!_emptySkipWrong && (NoSuchZone(location, i) || _theirEmpty.Contains((location, i))))
                        {
                            _emptySkips++;
                            _emptySkipped.Add((location, i));
                            if (CheckEverySkip)
                                _ = CheckSkippedZoneAsync(location, i, generation);
                            empty.Add((location, i));
                        }
                        else
                            unnamed.Add((location, i));
                    }
                }
            }
            for (int from = 0; from < unnamed.Count; from += 4)
            {
                var batch = unnamed.Skip(from).Take(4).ToList();
                var answers = await Task.WhenAll(batch.Select(async zone =>
                {
                    try
                    {
                        await _api.GetBotFieldCardInfo(BotID, 1, zone.Location, zone.Sequence).WaitAsync(TimeSpan.FromSeconds(1.5));
                        return false;
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return true; }
                    catch { return false; } // unsure: left as listed
                }));
                lock (_fieldCacheLock)
                    for (int i = 0; i < batch.Count; i++)
                        if (answers[i])
                        {
                            empty.Add(batch[i]);
                            if (generation == _fieldGeneration)
                                _theirEmpty.Add(batch[i]);
                        }
            }
            foreach (var (location, sequence) in empty)
            {
                var zones = location == (int)CardLocation.MonsterZone ? info.EnemySide.MonsterZones : info.EnemySide.SpellZones;
                zones![sequence] = new CardArray { Cards = Array.Empty<int>() };
            }
            return info;
        }

        /// <summary>The 404 the card query would give, when it can be known without asking; null: ask. Call with _fieldCacheLock held.</summary>
        private Task<DynamicCard>? KnownEmptyZone(int controller, int location, int sequence)
        {
            if (_emptySkipWrong || !UnnamedTheirZone(controller, location, sequence, out var field))
                return null;
            CheckEmptiesStand(field);
            if (!NoSuchZone(location, sequence) && !_theirEmpty.Contains((location, sequence)))
                return null;
            _emptySkips++;
            _emptySkipped.Add((location, sequence));
            if (CheckEverySkip)
                _ = CheckSkippedZoneAsync(location, sequence, _fieldGeneration);
            return Task.FromException<DynamicCard>(new HttpRequestException(
                "Response status code does not indicate success: 404 (Not Found).", null, HttpStatusCode.NotFound));
        }

        /// <summary>A card query of their field zone found no card there.</summary>
        private void SawEmptyZone(int controller, int location, int sequence, int generation)
        {
            lock (_fieldCacheLock)
            {
                if (generation != _fieldGeneration || !UnnamedTheirZone(controller, location, sequence, out var field))
                    return;
                CheckEmptiesStand(field);
                _theirEmpty.Add((location, sequence));
            }
        }

        private async Task CheckSkippedZoneAsync(int location, int sequence, int generation)
        {
            try
            {
                var card = await _api.GetBotFieldCardInfo(BotID, 1, location, sequence);
                if (generation != FieldGeneration || card.ID == 0 && card.Position == 0)
                    return; // asked too late to say, or no card
                _emptySkipWrong = true;
                LogNote($"empty-zone check: WRONG, a card is in their {(CardLocation)location} #{sequence} that was taken as empty " +
                        $"(turn {CurrentStateHeader.CurrentTurn}, {(BotState)CurrentStateHeader.CurrentStateCode}); no zone is skipped from now on");
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { Interlocked.Increment(ref _emptyChecked); }
            catch { /* a check only */ }
        }

        /// <summary>The board is read and the decision's search starts: one skipped zone is asked for while it thinks.</summary>
        private void CheckOneSkippedZone(BotState state)
        {
            if (state is not (BotState.SelectIdleCmd or BotState.SelectBattleCmd or BotState.SelectChain))
                return;
            (int Location, int Sequence) at;
            int generation;
            lock (_fieldCacheLock)
            {
                if (_emptyGeneration != _fieldGeneration || _emptySkipped.Count == 0)
                    return;
                at = _emptySkipped[_emptyCheckAt++ % _emptySkipped.Count];
                generation = _fieldGeneration;
            }
            _ = CheckSkippedZoneAsync(at.Location, at.Sequence, generation);
        }

        /// <summary>After an answer: zone queries not sent, and the checks that found the zone empty as expected.</summary>
        private void ReportEmptyZones()
        {
            int skips, checks;
            lock (_fieldCacheLock)
            {
                skips = _emptySkips;
                _emptySkips = 0;
                checks = Interlocked.Exchange(ref _emptyChecked, 0);
            }
            if (skips + checks > 0)
                LogNote($"empty zones: {skips} read(s) not needed; {checks} checked, empty");
        }
    }
}
