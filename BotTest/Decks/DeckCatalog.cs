using BotTest.Game.AI.Bots.MasterDuel.Blackwing;
using BotTest.Game.AI.Brains;
using BotTest.Game.AI.Bots.MasterDuel.GladiatorBeasts;
using BotTest.Game.AI.Bots.MasterDuel.HeroFrog;
using BotTest.Game.AI.Bots.MasterDuel.Machina;
using BotTest.Game.AI.Bots.MasterDuel.Vayu;
using OmegaBotWrapper;
using OmegaBotWrapper.Heuristics;

namespace BotTest.Decks;

public static class DeckCatalog
{
    public static readonly IReadOnlyList<DeckDefinition> Definitions =
    [
        CreateBrain("MasterDuel", "Master Duel", MasterDuelDeck.Vayu.ToString(), DeckManager.GetDeckName(MasterDuelDeck.Vayu), DeckManager.GetDeckHash(MasterDuelDeck.Vayu), () => new VayuBotBrain(new DefaultCardEvaluator(), new DefaultBoardEvaluator(DefaultActionWeights.GetBoardWeight)) { Variant = VayuVariant.Standard }),
        CreateBrain("MasterDuel", "Master Duel", MasterDuelDeck.MachinaControl.ToString(), DeckManager.GetDeckName(MasterDuelDeck.MachinaControl), DeckManager.GetDeckHash(MasterDuelDeck.MachinaControl), () => new MachinaBotBrain(new DefaultCardEvaluator(), new DefaultBoardEvaluator(DefaultActionWeights.GetBoardWeight)) { Variant = MachinaVariant.Control }),
        CreateBrain("MasterDuel", "Master Duel", MasterDuelDeck.HeroFrog.ToString(), DeckManager.GetDeckName(MasterDuelDeck.HeroFrog), DeckManager.GetDeckHash(MasterDuelDeck.HeroFrog), () => new HeroFrogBotBrain(new DefaultCardEvaluator(), new DefaultBoardEvaluator(DefaultActionWeights.GetBoardWeight)) { Variant = HeroFrogVariant.Standard }),
        CreateBrain("MasterDuel", "Master Duel", MasterDuelDeck.Blackwing.ToString(), DeckManager.GetDeckName(MasterDuelDeck.Blackwing), DeckManager.GetDeckHash(MasterDuelDeck.Blackwing), () => new BlackwingBotBrain(new DefaultCardEvaluator(), new DefaultBoardEvaluator(DefaultActionWeights.GetBoardWeight)) { Variant = BlackwingVariant.Standard }),
        // BlackwingHybrid: Blackwings leaning into the Vayu engine (Armageddon Knight, Dark Grepher, 3 Vayu, Burial, Return
        // from the Different Dimension). The Blackwing brain holds the Vayu brain's rules too; the variant flag tilts it.
        CreateBrain("MasterDuel", "Master Duel", MasterDuelDeck.BlackwingHybrid.ToString(), DeckManager.GetDeckName(MasterDuelDeck.BlackwingHybrid), DeckManager.GetDeckHash(MasterDuelDeck.BlackwingHybrid), () => new BlackwingBotBrain(new DefaultCardEvaluator(), new DefaultBoardEvaluator(DefaultActionWeights.GetBoardWeight)) { Variant = BlackwingVariant.Hybrid }),
        CreateBrain("MasterDuel", "Master Duel", MasterDuelDeck.GladiatorControl.ToString(), DeckManager.GetDeckName(MasterDuelDeck.GladiatorControl), DeckManager.GetDeckHash(MasterDuelDeck.GladiatorControl), () => new GladiatorBeastsBotBrain(new DefaultCardEvaluator(), new DefaultBoardEvaluator(DefaultActionWeights.GetBoardWeight)) { Variant = GladVariant.Standard }),
        // A Machina variant (Jinzo, Armageddon Knight, Dark Armed Dragon): the same brain, its rules follow the list.
        CreateBrain("MasterDuel", "Master Duel", MasterDuelDeck.MachinaJinzo.ToString(), DeckManager.GetDeckName(MasterDuelDeck.MachinaJinzo), DeckManager.GetDeckHash(MasterDuelDeck.MachinaJinzo), () => new MachinaBotBrain(new DefaultCardEvaluator(), new DefaultBoardEvaluator(DefaultActionWeights.GetBoardWeight)) { Variant = MachinaVariant.Jinzo }),
    ];

    public static DuelBotWrapper CreateBot(string formatId, string deckId)
    {
        var definition = Definitions.FirstOrDefault(item =>
            item.FormatId.Equals(formatId, StringComparison.OrdinalIgnoreCase) &&
            item.DeckId.Equals(deckId, StringComparison.OrdinalIgnoreCase));

        if (definition is null)
            throw new InvalidOperationException($"No bot implementation found for format '{formatId}' and deck '{deckId}'.");

        return definition.Factory();
    }

    /// <summary>Throws when the scoring table doesn't fit this build (a row the deck's brain needs is missing).</summary>
    public static void CheckScoring(string formatId, string deckId) =>
        Definitions.FirstOrDefault(item =>
            item.FormatId.Equals(formatId, StringComparison.OrdinalIgnoreCase) &&
            item.DeckId.Equals(deckId, StringComparison.OrdinalIgnoreCase))?.CheckScoring();

    private static DeckDefinition CreateBrain(
        string formatId,
        string formatName,
        string deckId,
        string deckName,
        string deckHash,
        Func<IBotBrain> brainFactory) =>
        new(formatId, formatName, deckId, deckName, deckId,
            () => ScoringTable.Attach(new DuelBotWrapper(deckName, deckHash, brainFactory()), deckId),
            () => ScoringTable.Check(deckId, brainFactory()), deckHash);
}

public sealed record DeckDefinition(
    string FormatId,
    string FormatName,
    string DeckId,
    string DeckName,
    string AssetDeckId,
    Func<DuelBotWrapper> Factory,
    Action CheckScoring,
    string DeckHash);
