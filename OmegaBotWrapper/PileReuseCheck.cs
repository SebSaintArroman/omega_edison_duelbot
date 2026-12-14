using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;

namespace OmegaBotWrapper
{
    /// <summary>
    /// Duel-log readers. Graveyard / banished, hand and view read reuse were tried and removed 2026-12-14: none answered a live read,
    /// and a card's facts (attack boosts, positions) can change between reads.
    /// </summary>
    public partial class DuelBotWrapper
    {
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
    }
}
