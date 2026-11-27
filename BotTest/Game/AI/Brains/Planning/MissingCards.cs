using BotTest.Game.AI.Search;
using OmegaBotWrapper;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Cards the search's database doesn't have (not in cards.cdb or cards-extra.cdb, not even as an Omega id over an official one): the
    /// search can't play them, so each one is flagged once in missing-cards.jsonl to be added by hand, as Mutiny in the Sky was (user,
    /// 2026-11-27: "lets just flag cards that aren't in the database. this wont happen often").
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        private static readonly HashSet<int> FlaggedMissingCards = new();

        private void FlagMissingCards(DuelBotWrapper bot, SearchView view)
        {
            if (IsSearchTwin || !SearchHost.Available)
                return;
            var ids = view.AllKnownIds().Where(id => id > 0).Distinct().ToList();
            SearchHost.Register(ids);
            foreach (int id in ids.Where(id => !SearchHost.Knows(id)))
            {
                lock (FlaggedMissingCards)
                    if (!FlaggedMissingCards.Add(id))
                        continue;
                FlagForReview(bot, "missing-cards.jsonl",
                    $"MISSING CARD: {OmegaBotWrapper.Logging.CardNames.Get(id)} ({id}) isn't in the search's card database; the search can't play it " +
                    "(add it to DuelSim/cards-extra.cdb with its script in DuelSim/scripts/added)");
            }
        }
    }
}
