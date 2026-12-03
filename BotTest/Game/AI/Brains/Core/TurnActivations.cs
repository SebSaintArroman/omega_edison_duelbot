using BotTest.Game.AI.Search;
using OmegaBotWrapper.Struct;

namespace BotTest.Game.AI.Brains;

internal sealed class TurnActivations
{
    private readonly HashSet<int> _cards = new();
    private readonly HashSet<string> _effects = new();

    internal IReadOnlySet<int> Cards => _cards;
    internal IReadOnlySet<string> Effects => _effects;

    internal void Reset()
    {
        _cards.Clear();
        _effects.Clear();
    }

    /// <summary>Puts back what a bot that stopped mid-turn had recorded (RejoinMemory).</summary>
    internal void Restore(IEnumerable<int> cards, IEnumerable<string> effects)
    {
        _cards.UnionWith(cards);
        _effects.UnionWith(effects);
    }

    internal void ClearCards() => _cards.Clear();

    internal void MarkCardActivated(int cardId)
    {
        if (cardId <= 0)
            return;
        _cards.Add(cardId);
        // Omega can send a variant ID. Keep it and the official ID used by the rules.
        if (SearchHost.Available && SearchHost.CanonicalId(cardId) is > 0 and var official)
            _cards.Add(official);
    }

    internal void MarkEffectUsed(int cardId, long description)
    {
        if (cardId > 0)
            _effects.Add($"{OfficialOrOriginal(cardId)}:{description}");
    }

    /// <summary>One bit per effect description index, used when rebuilding a position.</summary>
    internal int EffectMask(DynamicCard card)
    {
        if (card.ID <= 0)
            return 0;
        string prefix = OfficialOrOriginal(card.ID) + ":";
        int mask = 0;
        foreach (string effect in _effects)
            if (effect.StartsWith(prefix, StringComparison.Ordinal) && long.TryParse(effect[prefix.Length..], out long description) && description >= 16)
                mask |= 1 << (int)(description & 15);
        return mask;
    }

    private static int OfficialOrOriginal(int cardId) =>
        SearchHost.CanonicalId(cardId) is > 0 and var official ? official : cardId;
}
