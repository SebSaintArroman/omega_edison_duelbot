using Newtonsoft.Json;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;

namespace BotTest.Game.AI.Brains
{
    /// What a bot needs to take over its own duel after it stopped (the AI Room's Rejoin): this turn's facts the board doesn't show, written
    /// after every answer. Not kept: what it had worked out about the opponent's hand and deck (read again from the board).
    public abstract partial class DeckBotBrain
    {
        /// <summary>Where the facts are written. Null (DuelSim): never.</summary>
        public static string? RejoinMemoryPath { get; set; }

        private sealed record RejoinMemory(DateTime Saved, string Deck, int BotId, int Turn, int Parity, int NormalSummonTurn, int[] Cards, string[] Effects);

        // The bot whose takeover has been handled, and the turn it happened in.
        private DuelBotWrapper? _rejoinedBot;
        private int _rejoinedTurn = -1;

        private void SaveRejoinMemory(BotState state, object? data, byte[] response)
        {
            if (IsSearchTwin || RejoinMemoryPath is not { } path || _trackedBot is not { } bot)
                return;
            try
            {
                int summonTurn = _normalSummonMadeTurn;
                var memory = new RejoinMemory(DateTime.Now, bot.DeckHash, bot.BotID, _currentHeader.CurrentTurn, _ownTurnParity, summonTurn,
                    _activations.Cards.ToArray(), _activations.Effects.ToArray());
                File.WriteAllText(path + ".tmp", JsonConvert.SerializeObject(memory));
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch { /* never costs the bot its answer */ }
        }

        private void RestoreRejoinMemory(DuelBotWrapper bot, BotStateHeader header)
        {
            _rejoinedBot = bot;
            _rejoinedTurn = header.CurrentTurn;
            _trackedTurn = header.CurrentTurn; // the turn is underway: its first prompt doesn't clear what is put back
            _ownTurnParity = header.CurrentPlayer == 0 ? header.CurrentTurn % 2 : 1 - header.CurrentTurn % 2;
            RejoinMemory? saved = null;
            try
            {
                if (RejoinMemoryPath is { } path && File.Exists(path))
                    saved = JsonConvert.DeserializeObject<RejoinMemory>(File.ReadAllText(path));
            }
            catch { /* unreadable: start without it */ }
            // Only this duel's, this turn's.
            bool fits = saved != null && saved.Deck == bot.DeckHash && saved.BotId == bot.BotID && saved.Turn == header.CurrentTurn &&
                        saved.Parity == _ownTurnParity && DateTime.Now - saved.Saved < TimeSpan.FromHours(3);
            if (fits)
            {
                _normalSummonMadeTurn = saved!.NormalSummonTurn;
                _activations.Restore(saved.Cards, saved.Effects);
            }
            bot.LogNote($"deck brain: took over the duel underway at turn {header.CurrentTurn}; " +
                        (fits ? $"this turn's facts put back ({saved!.Cards.Length} card(s) activated)" : "no saved facts for this turn"));
        }

        /// <summary>The turn taken over: no Normal Summon and no set on offer reads as already made.</summary>
        private void InferNormalSummonAfterRejoin(DuelBotWrapper bot, BotStateHeader header, IdleCmdData idle)
        {
            if (IsSearchTwin || _rejoinedBot != bot || _rejoinedTurn != header.CurrentTurn || NormalSummonUsed(header) ||
                idle.SummonableCards is { Length: > 0 } || idle.MonsterSetableCards is { Length: > 0 })
                return;
            _normalSummonMadeTurn = header.CurrentTurn;
            bot.LogNote("deck brain: no Normal Summon or monster set on offer this turn: taken as already made before the takeover");
        }
    }
}
