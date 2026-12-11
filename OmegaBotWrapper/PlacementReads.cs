using System.Diagnostics;
using Newtonsoft.Json;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;

namespace OmegaBotWrapper
{
    // Some prompts follow our answer before any card has moved: a zone or position choice after our summon, set or spell, the target of
    // an attack we declared, the next card of a one-by-one pick. Omega answers one request per two frames, so reading the board again
    // took most of a second for decisions of a few ms. The card reads are kept for those prompts when one request shows the field is as
    // it was (2026-12-10, saved live positions: summon/set/spell -> zone 83 of 83 unchanged, zone -> position 22 of 22, attack ->
    // target 16 of 16, pick -> pick 12 of 12, pick -> sum 5 of 5).
    public partial class DuelBotWrapper
    {
        private sealed record AnsweredBoard(BotState[] Next, int Turn, int Phase, int Duel, string Field,
            KeyValuePair<(int Controller, int Location, int Sequence), Task<DynamicCard>>[] Cards,
            KeyValuePair<(int Controller, int Location, int Sequence), Task<DynamicCard>>[] PlayerCards,
            KeyValuePair<(int, int, int), Task<bool?>>[] Proper,
            (int Generation, OmegaApiClient Api, Task<Struct.FieldInfo> Info)? PlayerField);

        private AnsweredBoard? _answeredBoard;

        private static readonly BotState[] Placement = { BotState.SelectPlace, BotState.SelectPosition };

        /// <summary>The prompts that, straight after this answer, are on the same board; null: none.</summary>
        private static BotState[]? SameBoardNext(BotState state, object? data, byte[] payload)
        {
            switch (state)
            {
                case BotState.SelectPlace or BotState.SelectPosition:
                    return Placement;
                case BotState.SelectUnselectCard:
                    return new[] { BotState.SelectUnselectCard };
                case BotState.SelectCard:
                    return new[] { BotState.SelectSum };
                case BotState.SelectBattleCmd:
                    return payload.Length >= 2 && (BattleAction)BitConverter.ToUInt16(payload, 0) == BattleAction.Attack
                        ? new[] { BotState.SelectCard } : null;
                case BotState.SelectIdleCmd when data is IdleCmdData idle && payload.Length >= 4:
                    var action = (MainAction)BitConverter.ToUInt16(payload, 0);
                    if (action is MainAction.Summon or MainAction.SpSummon or MainAction.SetMonster or MainAction.SetSpell)
                        return Placement;
                    // A spell activated from the hand goes to its zone before any cost; a monster's effect may resolve (with answers of
                    // theirs in between) before it places anything.
                    int index = BitConverter.ToUInt16(payload, 2);
                    return action == MainAction.Activate && idle.ActivableCards is { } cards && index < cards.Length &&
                           cards[index].CurrentCoordinates.Location == (byte)CardLocation.Hand && (cards[index].Type & (int)CardType.Spell) != 0
                        ? Placement : null;
                default:
                    return null;
            }
        }

        /// <summary>After an answer: keeps this prompt's reads when the next prompt may be on this board.</summary>
        private void KeepAnsweredBoard(BotState state, object? data, byte[] payload, bool accepted)
        {
            _answeredBoard = null;
            if (!accepted || !LiveApi || SameBoardNext(state, data, payload) is not { } next)
                return;
            lock (_fieldCacheLock)
            {
                if (_fieldCache is not { } field || field.Generation != _fieldGeneration || !field.Info.IsCompletedSuccessfully)
                    return;
                _answeredBoard = new(next, CurrentStateHeader.CurrentTurn, CurrentStateHeader.CurrentPhase, DuelSerial,
                    JsonConvert.SerializeObject(field.Info.Result),
                    _cardCacheGeneration == _fieldGeneration ? Read(_cardCache) : Array.Empty<KeyValuePair<(int, int, int), Task<DynamicCard>>>(),
                    _playerCardCacheGeneration == _fieldGeneration ? Read(_playerCardCache) : Array.Empty<KeyValuePair<(int, int, int), Task<DynamicCard>>>(),
                    _properCacheGeneration == _fieldGeneration ? _properCache.Where(r => r.Value.IsCompletedSuccessfully).ToArray() : Array.Empty<KeyValuePair<(int, int, int), Task<bool?>>>(),
                    _playerFieldCache is { } player && player.Generation == _fieldGeneration && player.Info.IsCompletedSuccessfully ? player : null);
            }

            static KeyValuePair<(int, int, int), Task<DynamicCard>>[] Read(Dictionary<(int, int, int), Task<DynamicCard>> cache) =>
                cache.Where(r => r.Value.IsCompletedSuccessfully).ToArray();
        }

        /// <summary>A prompt arrived, before anything reads the board for it.</summary>
        private async Task UseAnsweredBoardAsync(BotState state)
        {
            if (state == BotState.None || _answeredBoard is not { } kept)
                return;
            _answeredBoard = null;
            if (!kept.Next.Contains(state) || kept.Turn != CurrentStateHeader.CurrentTurn ||
                kept.Phase != CurrentStateHeader.CurrentPhase || kept.Duel != DuelSerial)
                return;
            try
            {
                if (JsonConvert.SerializeObject(await GetBotFieldInfo()) != kept.Field)
                    return;
            }
            catch { return; } // the prompt's own reads report it
            lock (_fieldCacheLock)
            {
                _cardCache.Clear();
                _playerCardCache.Clear();
                _properCache.Clear();
                foreach (var read in kept.Cards)
                    _cardCache[read.Key] = read.Value;
                foreach (var read in kept.PlayerCards)
                    _playerCardCache[read.Key] = read.Value;
                foreach (var read in kept.Proper)
                    _properCache[read.Key] = read.Value;
                _cardCacheGeneration = _playerCardCacheGeneration = _properCacheGeneration = _fieldGeneration;
                if (kept.PlayerField is { } player)
                    _playerFieldCache = (_fieldGeneration, player.Api, player.Info);
            }
            LogNote($"board unchanged since the last answer: its {kept.Cards.Length + kept.PlayerCards.Length} card read(s) kept");
        }
    }
}
