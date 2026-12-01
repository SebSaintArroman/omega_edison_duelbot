using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Cold Wave's lock (no Spell/Trap played or Set by either player until the end of the next turn), tracked from the
    /// graveyards: the rebuilt position re-applies it on the turn after the one it resolved in (SearchView.ColdWaveActive).
    /// 2026-11-30 replays: their turn-5 Cold Wave still locked our turn 6, and the search's rebuilt turn offered sets and Brain Control.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        // Cold Waves in both graveyards at the last prompt (-1: none seen yet), and the real turn the latest one resolved in.
        private int _coldWavesSeen = -1;
        private int _coldWaveTurn = -1;

        private void TrackColdWave(FieldInfo field, int turn)
        {
            int count = (field.OwnSide.Grave ?? Array.Empty<int>()).Concat(field.EnemySide.Grave ?? Array.Empty<int>())
                .Count(id => Search.SearchHost.Is(id, ColdWave));
            if (_coldWavesSeen >= 0 && count > _coldWavesSeen)
                _coldWaveTurn = turn;
            _coldWavesSeen = count;
        }

        /// <summary>Whether a Cold Wave from the previous turn still locks Spells/Traps this turn (it ends at this turn's end).</summary>
        protected bool ColdWaveLocksThisTurn(int turn) => _coldWaveTurn >= 0 && turn == _coldWaveTurn + 1;
    }
}
