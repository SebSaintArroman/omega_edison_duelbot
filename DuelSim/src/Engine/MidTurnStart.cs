using DuelSim.Native;

namespace DuelSim.Engine;

/// <summary>
/// How a search duel starts when its board is built at the decision itself (2026-12-01, engine-patches/PLAN.md) instead
/// of at a turn's start: the effects that resolved earlier this turn ghost-resolved onto the board, then what a board can't
/// show (each card's this-turn state, the battles so far), then the duel begins inside the turn (OcgDuel.StartAt). Needs
/// the modified engine (OcgDuel.SupportsMidTurn).
/// </summary>
internal sealed class MidTurnStart
{
    public int TurnPlayer { get; init; }
    public int Turn { get; init; }
    /// <summary>Engine phase (Ocg.Phase*).</summary>
    public uint Phase { get; init; }
    public OcgDuel.PhaseEntry Entry { get; init; } = OcgDuel.PhaseEntry.Open;
    public int NormalSummonsUsed { get; init; }
    public int BattlePhasesDone { get; init; }
    public uint PhaseAfterBattle { get; init; } = Ocg.PhaseMain2;

    /// <summary>A card's arrival turn and attack declarations (OcgDuel.SetCardTurnState).</summary>
    public readonly record struct CardState(int Controller, uint Location, uint Sequence, int ArrivalTurn, int AttacksDeclared);
    /// <summary>A battle this turn (OcgDuel.AddCardBattle); OtherLocation 0 = a direct attack (or the other card unknown).</summary>
    public readonly record struct Battle(int Controller, uint Location, uint Sequence, int OtherController, uint OtherLocation, uint OtherSequence,
        OcgDuel.BattleKind Kind);
    /// <summary>An effect that resolved earlier this turn, to ghost-resolve (OcgDuel.GhostResolve). Label: for reports.</summary>
    /// Descriptions: tried in order until one names an effect of the card (the answer's own; the same index under the card's other ids;
    /// 0 = its only effect with an operation).
    public sealed record Ghost(int Controller, uint Location, uint Sequence, IReadOnlyList<long> Descriptions, int Player,
        IReadOnlyList<(int Controller, uint Location, uint Sequence)> Targets, string Label)
    {
        /// <summary>Location 0: the card is off the board; a copy of this card, banished for the moment, resolves it.</summary>
        public int StandInCode { get; init; }
    }

    public List<CardState> CardStates { get; } = new();
    public List<Battle> Battles { get; } = new();
    public List<Ghost> Ghosts { get; } = new();

    /// <summary>Lua run after the ghost resolutions, before the turn begins: what the board shows that nothing rebuilt it
    /// (current ATK / DEF against the rebuilt card's, SearchPosition.AfterGhostsLua).</summary>
    public string? AfterGhostsLua { get; init; }

    /// <summary>What didn't apply (a ghost resolution that couldn't run, a card state with no card), for reports. Filled by Apply.</summary>
    public List<string> Problems { get; } = new();

    /// <summary>Ghost resolutions that ran (filled by Apply).</summary>
    public int GhostsResolved { get; private set; }

    private readonly List<(int Controller, uint Sequence)> _standIns = new();

    /// <summary>Queues the ghost resolutions on a duel whose board is placed (puzzle loaded) and not yet started; the caller then
    /// processes them to the end, answering what they ask (DuelHost.NextPrompt). The number queued.</summary>
    public int QueueGhosts(OcgDuel duel)
    {
        int queued = 0;
        foreach (var listed in Ghosts)
        {
            var ghost = listed;
            if (ghost.Location == 0)
            {
                duel.AddCard(ghost.Controller, ghost.StandInCode, Ocg.LocRemoved, 0, Ocg.PosFaceUpAttack);
                ghost = ghost with { Location = Ocg.LocRemoved, Sequence = duel.QueryCount(ghost.Controller, Ocg.LocRemoved) - 1 };
                _standIns.Add((ghost.Controller, ghost.Sequence));
            }
            if (ghost.Descriptions.Any(d => duel.GhostResolve(ghost.Controller, ghost.Location, ghost.Sequence, d, ghost.Player, ghost.Targets)))
                queued++;
            else
                Problems.Add($"ghost {ghost.Label}: no such card / effect / target");
        }
        GhostsResolved = queued;
        return queued;
    }

    /// <summary>After the ghosts: the after-ghosts fix-up, each card's turn state and battles, then into the turn. Null: started.</summary>
    public string? Begin(OcgDuel duel)
    {
        for (int i = _standIns.Count - 1; i >= 0; i--)
            duel.RemoveSilently(_standIns[i].Controller, Ocg.LocRemoved, _standIns[i].Sequence);
        if (AfterGhostsLua is { Length: > 0 } lua && !duel.LoadScriptText("after-ghosts.lua", lua))
            Problems.Add("the after-ghosts script failed");
        foreach (var s in CardStates)
            if (!duel.SetCardTurnState(s.Controller, s.Location, s.Sequence, s.ArrivalTurn, s.AttacksDeclared))
                Problems.Add($"no card at {s.Controller}/0x{s.Location:x}/{s.Sequence} for its turn state");
        foreach (var b in Battles)
            if (!duel.AddCardBattle(b.Controller, b.Location, b.Sequence, b.OtherController, b.OtherLocation, b.OtherSequence, b.Kind))
                Problems.Add($"no card at {b.Controller}/0x{b.Location:x}/{b.Sequence} for its battle");
        if (!duel.StartAt(TurnPlayer, Turn, Phase, Entry, NormalSummonsUsed, BattlePhasesDone, PhaseAfterBattle))
            return $"the engine can't start at turn {Turn}, phase 0x{Phase:x}, entry {Entry}";
        return null;
    }

    public string Describe() =>
        $"turn {Turn} (player {TurnPlayer}), phase 0x{Phase:x} {Entry}, normal summons {NormalSummonsUsed}, battle phases {BattlePhasesDone}, " +
        $"{CardStates.Count} card state(s), {Battles.Count} battle(s), {Ghosts.Count} ghost(s)";
}
