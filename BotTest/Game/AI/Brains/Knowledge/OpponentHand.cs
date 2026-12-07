using BotTest.Game.Field;
using BotTest.Utils;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Their hand as far as we know it, and their set cards we could pin down.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        // Pinned set cards already reported in the log.
        private readonly HashSet<(bool Monster, int Zone, int Id)> _pinnedLogged = new();

        /// <summary> Cards known from reveals, hunches, or a Grand Mole-type monster seen returning to hand.
        /// These cards are dealt in every rollout.
        /// </summary>
        private List<int> KnownEnemyHand()
        {
            List<int> known;
            lock (OpponentDeck)
                known = OpponentDeck.KnownHand();
            if (_bouncerInTheirHand && _bouncerInHandId > 0 && !known.Contains(OpponentDeckPredictor.Normalize(_bouncerInHandId)))
                known.Add(_bouncerInHandId);
            return known;
        }
    }
}
