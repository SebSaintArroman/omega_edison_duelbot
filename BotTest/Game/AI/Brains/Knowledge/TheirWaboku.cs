using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Whether the opponent activated Waboku this turn (for RULE deck.no-attack-after-waboku). Omega doesn't say which
    /// card a chain link is, so it's read from their field at each decision (TrackEnemyArrivals):
    ///  1. a Waboku that just turned face-up in their spell/trap zones (activated: it resolves even if destroyed after);
    ///  2. a Waboku that arrived in their graveyard during our Battle Phase without being seen face-up (no prompt of ours
    ///     while it was on the chain), with a set card of theirs gone too: one milled from the deck (Ryko) leaves their
    ///     set cards as they were.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        private int _theirWabokuTurn = -1;
        private int _theirWabokuInGrave = -1;
        private int _theirSetSpells;

        /// <summary>The opponent activated Waboku this turn: our attacks can't destroy their monsters or deal damage.</summary>
        protected bool TheirWabokuThisTurn => _theirWabokuTurn == _currentHeader.CurrentTurn;

        private void TrackTheirWaboku(CardInfo enemySide, IEnumerable<(int Zone, int Id)> newFaceUpSpells)
        {
            int inGrave = (enemySide.Grave ?? Array.Empty<int>()).Count(id => Search.SearchHost.Is(id, Waboku));
            bool turnedFaceUp = newFaceUpSpells.Any(x => Search.SearchHost.Is(x.Id, Waboku));
            // (Face-down cards report id 0.)
            int setSpells = (enemySide.SpellZones ?? Array.Empty<CardArray>()).Take(5).Count(zone => zone.Cards is { Length: > 0 } ids && ids[0] == 0);
            bool setCardLeft = setSpells < _theirSetSpells;
            _theirSetSpells = setSpells;
            bool arrivedInBattle = _theirWabokuInGrave >= 0 && inGrave > _theirWabokuInGrave && setCardLeft &&
                IsOwnTurn(_currentHeader) && (OmegaBotWrapper.Enum.DuelPhase)_currentHeader.CurrentPhase is
                    OmegaBotWrapper.Enum.DuelPhase.BattleStart or OmegaBotWrapper.Enum.DuelPhase.BattleStep or
                    OmegaBotWrapper.Enum.DuelPhase.Damage or OmegaBotWrapper.Enum.DuelPhase.DamageCal or OmegaBotWrapper.Enum.DuelPhase.Battle;
            if ((turnedFaceUp || arrivedInBattle) && _theirWabokuTurn != _currentHeader.CurrentTurn)
            {
                _theirWabokuTurn = _currentHeader.CurrentTurn;
                _trackedBot?.LogNote($"deck brain: their Waboku was activated this turn ({(turnedFaceUp ? "it turned face-up" : "it reached their graveyard in our Battle Phase")})");
            }
            _theirWabokuInGrave = inGrave;
        }
    }
}
