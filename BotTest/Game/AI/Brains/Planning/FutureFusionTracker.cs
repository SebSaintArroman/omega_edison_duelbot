using BotTest.Game.AI.Search;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Face-up Future Fusions waiting to summon, on either side: when each was activated and, for ours, the Fusion Monster we picked. The
    /// search's rebuild needs both (ViewCard.FutureFusionCounter / FutureFusionCode, the script's rebuild hook), or the summon a turn or more
    /// ahead never comes in its lines. Before this, the replay only pinned them on the summoning turn itself (TurnReplay.Prepare).
    /// Their pick isn't shown to us (Omega reports no confirmed cards): 0 until the monster turns up, as before.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        // Face-up Future Fusions by (controller, zone): the real turn it was activated in, and the Fusion Monster it picked (0: unknown).
        private readonly Dictionary<(int Controller, int Zone), (int Turn, int Pick)> _futureFusions = new();
        // We just activated Future Fusion (the turn; -1: not pending): our next pick of an Extra Deck card is its Fusion Monster.
        private int _futureFusionPickPending = -1;

        private static bool IsFutureFusion(int code) => code > 0 && SearchHost.Is(code, CardId.FutureFusion);

        /// <summary>At each prompt: every face-up Future Fusion on the field gets its activation turn (the owner's turn we first see it in:
        /// this one, or the one before when it's the other player's turn now; it's only activated in its owner's Main Phase), and
        /// zones no longer holding one are forgotten.</summary>
        private async Task TrackFutureFusionsAsync(BotStateHeader header)
        {
            var seen = new HashSet<(int, int)>();
            var cards = (await CurrentField.GetBotCardsInZone(CardLocation.SpellZone, true)).Concat(await CurrentField.GetBotCardsInZone(CardLocation.SpellZone, false));
            foreach (var card in cards.Where(c => c.IsFaceup() && c.IsCode(CardId.FutureFusion)))
            {
                var key = ((int)card.CurrentCoordinates.Controller, (int)card.CurrentCoordinates.Sequence);
                seen.Add(key);
                if (!_futureFusions.ContainsKey(key))
                    _futureFusions[key] = (OwnersTurnNow(key.Item1, header) ? header.CurrentTurn : header.CurrentTurn - 1, 0);
            }
            foreach (var gone in _futureFusions.Keys.Where(k => !seen.Contains(k)).ToList())
                _futureFusions.Remove(gone);
        }

        private bool OwnersTurnNow(int controller, BotStateHeader header) =>
            (controller == 0) == (_ownTurnParity >= 0 ? IsOwnTurn(header) : header.CurrentPlayer == 0);

        /// <summary>From the answers we send: our Future Fusion's activation, then its Fusion Monster (our first pick of an Extra Deck card).</summary>
        private void RecordFutureFusionPick(BotState state, object? data, byte[] response)
        {
            if (ReplayKeys.Of(state, data, response) is { } sent && IsFutureFusion(SearchActions.KeyCardId(sent.Key)) &&
                (sent.Key.StartsWith($"{(int)MainAction.Activate}:") || sent.Key.StartsWith("chain:")))
            {
                _futureFusionPickPending = _currentHeader.CurrentTurn;
                return;
            }
            if (_futureFusionPickPending != _currentHeader.CurrentTurn || data is not SelectCardData select || response.Length < 2 ||
                select.SelectableCards is not { } offered || response[1] >= offered.Length ||
                offered[response[1]] is not { CurrentCoordinates.Location: (byte)CardLocation.Extra, ID: > 0 } fusion)
                return;
            _futureFusionPickPending = -1;
            // (The pick prompt's own PromptArrived tracked the resolving Future Fusion already.)
            foreach (var key in _futureFusions.Keys.Where(k => k.Controller == 0 && _futureFusions[k].Turn == _currentHeader.CurrentTurn && _futureFusions[k].Pick <= 0).ToList())
                _futureFusions[key] = _futureFusions[key] with { Pick = fusion.ID };
        }

        /// <summary>
        /// A face-up Future Fusion in the view with its counter and pick: the owner's Standby Phases since its activation (the script's ctop
        /// counts them at each Standby Phase's start), this turn's once its Standby Phase has begun. Past 2 it has summoned already: left
        /// unknown (-1). Unknown cards are left as they are.
        /// </summary>
        private ViewCard WithFutureFusion(ViewCard card, int controller)
        {
            if (IsSearchTwin || !IsFutureFusion(card.Code) || (card.Position & 0x5) == 0 ||
                !_futureFusions.TryGetValue((controller, card.Sequence), out var ff))
                return card;
            int now = _currentHeader.CurrentTurn;
            var phase = (DuelPhase)_currentHeader.CurrentPhase;
            // This turn's Standby Phase has begun: any phase from Standby on, the End Phase only once this turn's snapshot is taken (the
            // first poll of a turn still shows the last turn's End Phase).
            bool standbyDone = phase is DuelPhase.Standby or DuelPhase.Main1 or DuelPhase.BattleStart or DuelPhase.BattleStep or
                                   DuelPhase.Damage or DuelPhase.DamageCal or DuelPhase.Battle or DuelPhase.Main2 ||
                               phase == DuelPhase.End && _turnStart?.Turn == now;
            // The owner's turns after the activation turn (T+2, T+4, ...) before this one, plus this one if it's theirs and past its Standby start.
            int passed = now <= ff.Turn ? 0 : (now - 1 - ff.Turn) / 2 + ((now - ff.Turn) % 2 == 0 && standbyDone ? 1 : 0);
            if (passed > 2)
                return card;
            return card with { FutureFusionCounter = passed, FutureFusionCode = ff.Pick };
        }
    }
}
