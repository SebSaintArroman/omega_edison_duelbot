using OmegaBotWrapper;
using OmegaBotWrapper.Logging;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>
    /// Hunches about their hidden cards (user, 2026-12-04: not omnipotent, better informed): the odds of each set card and hand card are
    /// blended with one hunch that names the real card only part of the time. The real cards stay in HiddenCards.
    /// </summary>
    public abstract partial class DeckBotBrain
    {
        [Tunable("How often the hunch about a set card of theirs names the real card (otherwise a believable wrong guess), and how much its odds lean on the hunch. 0: no hunches; 1: the bot sees set cards.", Group = TableGroups.OpponentModeling, Min = 0, Max = 1, Step = 0.05)]
        public double SetCardHunch { get; set; } = 0.25; // user, 2026-12-04

        [Tunable("The same for the cards in their hand. A card set from the hand keeps the hunch it had there.", Group = TableGroups.OpponentModeling, Min = 0, Max = 1, Step = 0.05)]
        public double HandCardHunch { get; set; } = 0.25; // user, 2026-12-04

        /// <summary>DuelSim's comparison runs: this hunch strength for set and hand cards, instead of the scoring table's.</summary>
        internal double? HunchOverride { get; set; }

        private readonly HiddenCards _hiddenCards = new();
        private Random _hunchRandom = new();
        private int _hunchScoredTurn = -1;
        private string _lastHunchNote = "";
        private bool _hunchReadFailed;

        private static string HiddenSignature(int turn, CardInfo side)
        {
            static string Zones(CardArray[]? zones) =>
                string.Join(".", (zones ?? Array.Empty<CardArray>()).Select(z => (z.Cards ?? Array.Empty<int>()) is { Length: > 0 } ids ? ids[0].ToString() : "-"));
            return $"{turn}|{side.LifePoints}|{side.Hand?.Length}|{Zones(side.MonsterZones)}|{Zones(side.SpellZones)}|{side.Grave?.Length}|{side.Banish?.Length}|{side.Main?.Length}";
        }

        /// <summary>Their hidden cards read from their own view when the board changed, and the hunches handed to the deck read.</summary>
        private async Task RefreshHunchesAsync(DuelBotWrapper bot, int turn, CardInfo seen)
        {
            if (!OpponentDeckPredictor.HasListData)
                return;
            string signature = HiddenSignature(turn, seen);
            if (!_hiddenCards.Stale(signature))
                return;
            bool read = false;
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                var theirs = await OmegaApiClient.Current.GetPlayerFieldInfo(limit.Token);
                lock (OpponentDeck)
                    read = _hiddenCards.Read(theirs.OwnSide, seen, signature, OpponentDeck, _hunchRandom, HunchOverride ?? SetCardHunch, HunchOverride ?? HandCardHunch);
            }
            catch { /* best effort: the plain odds stand */ }
            if (!read)
            {
                // No hunch may stay on a card that has moved: none until the next good read.
                lock (OpponentDeck)
                    OpponentDeck.SetHunchReads(new(), new());
                if (!_hunchReadFailed)
                    bot.LogNote("hunches: their view couldn't be read (or shows another board): the plain odds are used");
                _hunchReadFailed = true;
                return;
            }
            _hunchReadFailed = false;
            lock (OpponentDeck)
                OpponentDeck.SetHunchReads(_hiddenCards.SetHunches(), _hiddenCards.HandHunches(OpponentDeck.KnownHand()));
            string note = OpponentDeck.DescribeHunches();
            if (note != _lastHunchNote && bot.DuelLog != null)
                bot.LogNote($"hunches (may be wrong): {(note == "" ? "none" : note)}");
            _lastHunchNote = note;
        }

        // The staples a turn's odds are scored on.
        private static readonly int[] ScoredSetIds = { MirrorForce, TorrentialTribute, DimensionalPrison, BottomlessTrapHole };
        private static readonly int[] ScoredHandIds = { HeavyStorm, GorzTheEmissaryOfDarkness, Honest, BattleFader };

        /// <summary>Once per turn of ours: today's odds and the odds used, against their real cards (HiddenReads.csv beside the duel logs).</summary>
        private void ScoreHiddenReads(int turn, CardInfo seen)
        {
            if (_hunchScoredTurn == turn || IsSearchTwin || _hunchReadFailed || !OpponentDeckPredictor.HasListData || !DuelLogOptions.Enabled)
                return;
            _hunchScoredTurn = turn;
            var chances = new List<(string, int, int, double, double)>();
            lock (OpponentDeck)
            {
                void Add(string what, int zone, int id, Func<double?> chance)
                {
                    if (OpponentDeck.Plain(chance) is double plain && chance() is double used)
                        chances.Add((what, zone, id, plain, used));
                }
                for (int z = 0; z < 5; z++)
                {
                    int zone = z;
                    foreach (int id in ScoredSetIds)
                        Add("set", zone, id, () => OpponentDeck.SetZoneChance(zone, id));
                    Add("stop", zone, 0, () => OpponentDeck.StopChance(zone));
                    foreach (int id in new[] { RykoLightswornHunter })
                        Add("monster", zone, id, () => OpponentDeck.MonsterZoneChance(zone, id));
                }
                foreach (int id in ScoredHandIds)
                    Add("hand", -1, id, () => OpponentDeck.HandChance(id, seen.Hand?.Length ?? 0));
            }
            _hiddenCards.Score(Path.Combine(DuelLogOptions.Directory, "HiddenReads.csv"), $"{GetType().Name},{turn}",
                OpponentDeckPredictor.IsStopper, chances);
        }
    }
}
