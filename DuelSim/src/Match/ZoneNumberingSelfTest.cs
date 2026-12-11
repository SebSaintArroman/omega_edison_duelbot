using System.Reflection;
using BotTest.Game.AI.Brains;
using BotTest.Game.AI.Search;
using BotTest.Game.Field;
using DuelSim.Data;
using DuelSim.Engine;
using DuelSim.Native;
using OmegaBotWrapper;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Heuristics;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace DuelSim.Match;

/// <summary>
/// engine-selftest: whose card a rule thinks a target is (2026-12-11). Their cards are read from the opponent's view, which counts players
/// from their side; every card handed to the brain must count 0 as us. Each board has a card in the same zone on both sides.
/// </summary>
internal static class ZoneNumberingSelfTest
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal sealed record Seat(DeckBotBrain Brain, DuelBotWrapper Bot, DuelHost Host, Prompt Prompt)
    {
        public DecisionContext<SelectChainData> Context => new()
        {
            Bot = Bot, Header = Host.Header(0), State = Prompt.State, StateData = (SelectChainData)Prompt.Data
        };

        public DynamicCard[] Options => ((SelectChainData)Prompt.Data).SelectableCards ?? Array.Empty<DynamicCard>();
    }

    internal static object? Call(object target, string name, params object?[] args)
    {
        MethodInfo? method = null;
        for (var type = target.GetType(); type != null && method == null; type = type.BaseType)
            method = type.GetMethod(name, Any | BindingFlags.DeclaredOnly);
        return (method ?? throw new MissingMethodException(name)).Invoke(target, args);
    }

    private static T Await<T>(object? task) => ((Task<T>)task!).GetAwaiter().GetResult();

    /// <summary>
    /// Plays the board until our chain prompt with <paramref name="ready"/> true: at a Main / Battle menu the given activation or attack is
    /// made, a card is picked, a chain passed (<paramref name="answer"/>).
    /// </summary>
    internal static void Play(PuzzleEngine engine, SearchPosition position, string what, Action<string, bool, string> check,
        Func<Prompt, DuelHost, byte[]?> answer, Func<Prompt, bool> ready, Action<Seat> test, bool gladiators = false)
    {
        var previous = OmegaApiClient.Override.Value;
        try
        {
            using var host = engine.Load(position.ToLua(DuelHost.PuzzleFlags), out var error);
            if (host == null)
            {
                check(what, false, error ?? "board did not load");
                return;
            }
            host.MidTurn = position.BuildMidTurnStart();
            var seen = new List<string>();
            for (int i = 0; i < 30 && host.NextPrompt(position.StartTurn + 2) is { } prompt; i++)
            {
                seen.Add($"{prompt.Player}:{prompt.State}");
                if (prompt.Player == 0 && ready(prompt))
                {
                    var api = new SearchBrainApi { Host = host };
                    OmegaApiClient.Override.Value = api;
                    var type = gladiators ? typeof(BotTest.Game.AI.Bots.MasterDuel.GladiatorBeasts.GladiatorBeastsBotBrain)
                        : typeof(BotTest.Game.AI.Bots.MasterDuel.Machina.MachinaBotBrain);
                    var brain = (DeckBotBrain)Activator.CreateInstance(type, new DefaultCardEvaluator(),
                        new DefaultBoardEvaluator(DefaultActionWeights.GetBoardWeight), null)!;
                    brain.SearchBudgetMs = 0;
                    var bot = new DuelBotWrapper("test", "test", api);
                    Call(brain, "AttachToBot", bot);
                    typeof(DeckBotBrain).GetField("_currentHeader", Any)!.SetValue(brain, host.Header(0));
                    test(new Seat(brain, bot, host, prompt));
                    return;
                }
                if (answer(prompt, host) is { } packet)
                    Mcts.Answer(host, prompt, packet);
                else
                    host.Respond(prompt, prompt.Fallbacks[0]);
            }
            check(what, false, $"never reached the prompt: {string.Join(" ", seen)}");
        }
        catch (Exception ex)
        {
            check(what, false, (ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message);
        }
        finally
        {
            OmegaApiClient.Override.Value = previous;
        }
    }

    private static byte[] Pass() => BitConverter.GetBytes(-1);

    private static byte[]? Activate(Prompt prompt, int card)
    {
        if (prompt.Data is IdleCmdData idle)
            return SearchActions.Idle(idle).FirstOrDefault(c => c.Response.Action == MainAction.Activate &&
                SearchHost.Is(idle.ActivableCards![c.Response.Index].ID, card)) is { } found ? SearchActions.Packet(found.Response) : null;
        return null;
    }

    private static byte[]? Chain(Prompt prompt, int card)
    {
        if (prompt.Data is not SelectChainData { SelectableCards: { } cards })
            return null;
        int index = Array.FindIndex(cards, c => SearchHost.Is(c.ID, card));
        return index < 0 ? null : BitConverter.GetBytes(index);
    }

    private static byte[]? Pick(Prompt prompt, int controller, uint location, int sequence)
    {
        if (prompt.Data is not SelectCardData { SelectableCards: { } cards })
            return null;
        return SearchActions.CardPicks(cards, 1, 1, false).FirstOrDefault(p => cards[p.Indexes[0]].CurrentCoordinates is var at &&
            at.Controller == controller && at.Location == location && at.Sequence == sequence)?.Packet;
    }

    public static void Run(CardStore cards, ScriptStore scripts, Action<string, bool, string> check)
    {
        const int Laquari = 78868776, RushRecklessly = 70046172;
        using var engine = new PuzzleEngine(cards, scripts, 1);

        // 1. Their MST, on their turn, at our set Jar in S2 or at their own set card in S2.
        foreach (bool atOurs in new[] { true, false })
        {
            var p = new SearchPosition { StartTurn = 4, MidTurnPlayer = 1, MidTurnPhase = Ocg.PhaseMain1 };
            p.Add(JarOfGreed, 0, Ocg.LocSZone, 1, Ocg.PosFaceDown);
            p.Add(Waboku, 1, Ocg.LocSZone, 1, Ocg.PosFaceDown);
            p.Add(MysticalSpaceTyphoon, 1, Ocg.LocHand, 0, Ocg.PosFaceDown);
            p.Add(Laquari, 0, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            p.Add(Laquari, 1, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            string side = atOurs ? "our set card" : "their own set card";
            Play(engine, p, $"MST at {side}: reached", check,
                (prompt, _) => prompt.Player == 1
                    ? Activate(prompt, MysticalSpaceTyphoon) ?? Pick(prompt, atOurs ? 1 : 0, Ocg.LocSZone, 1) ??
                      (prompt.Data is SelectChainData ? Pass() : null)
                    : null,
                prompt => prompt.Data is SelectChainData,
                seat =>
                {
                    var theirs = Await<List<DynamicCard>>(Call(seat.Brain, "GetEnemySpellCardsAsync", false));
                    var mst = theirs.FirstOrDefault(c => SearchHost.Is(c.ID, MysticalSpaceTyphoon));
                    var set = theirs.FirstOrDefault(c => !c.IsFaceup());
                    check($"MST at {side}: their cards read as theirs",
                        mst.CurrentCoordinates.Controller == 1 && set.CurrentCoordinates.Controller == 1 && set.Owner == 1,
                        $"MST controller {mst.CurrentCoordinates.Controller}, their set card {set.CurrentCoordinates.Controller}");
                    var target = (mst.CurrentChainTargets ?? Array.Empty<CardCoordinate>()).FirstOrDefault();
                    check($"MST at {side}: its target reads as {(atOurs ? "ours" : "theirs")}",
                        target.Location == Ocg.LocSZone && target.Controller == (atOurs ? 0 : 1),
                        $"{target.Controller}/{target.Location}/{target.Sequence}");
                    var jar = seat.Options.First(c => SearchHost.Is(c.ID, JarOfGreed));
                    bool targeted = Await<bool>(Call(seat.Brain, "OurSetCardTargetedAsync", jar));
                    check($"MST at {side}: our set card {(atOurs ? "is" : "is not")} targeted", targeted == atOurs, $"{targeted}");
                    int? bait = Await<int?>(Call(seat.Brain, "TryChainBaitAsync", seat.Context));
                    check($"MST at {side}: bait {(atOurs ? "goes" : "stays down")}", (bait >= 0) == atOurs, $"answer {bait?.ToString() ?? "none"}");
                });
        }

        // 2. Their Book of Moon at our monster or at their own, both in M2.
        foreach (bool atOurs in new[] { true, false })
        {
            var p = new SearchPosition { StartTurn = 4, MidTurnPlayer = 1, MidTurnPhase = Ocg.PhaseMain1 };
            p.Add(Laquari, 0, Ocg.LocMZone, 1, Ocg.PosFaceUpAttack);
            p.Add(Laquari, 1, Ocg.LocMZone, 1, Ocg.PosFaceUpAttack);
            p.Add(JarOfGreed, 0, Ocg.LocSZone, 0, Ocg.PosFaceDown);
            p.Add(BookOfMoon, 1, Ocg.LocHand, 0, Ocg.PosFaceDown);
            p.Add(Laquari, 0, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            p.Add(Laquari, 1, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            string side = atOurs ? "our monster" : "their own monster";
            Play(engine, p, $"Book of Moon at {side}: reached", check,
                (prompt, _) => prompt.Player == 1
                    ? Activate(prompt, BookOfMoon) ?? Pick(prompt, atOurs ? 1 : 0, Ocg.LocMZone, 1) ?? (prompt.Data is SelectChainData ? Pass() : null)
                    : null,
                prompt => prompt.Data is SelectChainData,
                seat =>
                {
                    var book = Await<List<DynamicCard>>(Call(seat.Brain, "GetEnemySpellCardsAsync", false)).First(c => SearchHost.Is(c.ID, BookOfMoon));
                    var hits = Await<List<DynamicCard>>(Call(seat.Brain, "RemovalHitsAsync", book));
                    check($"Book of Moon at {side}: removal hits {(atOurs ? "our monster" : "nothing of ours")}", hits.Count == (atOurs ? 1 : 0), $"{hits.Count} hit");
                    var doomed = Await<List<(DynamicCard Card, double Chance, string How)>>(Call(seat.Brain, "DoomedMonstersAsync", seat.Host.Header(0)));
                    check($"Book of Moon at {side}: doomed monsters", doomed.Any(d => d.How.Contains("targets it")) == atOurs,
                        string.Join(", ", doomed.Select(d => d.How)));
                    var view = new SearchView();
                    view.OwnMonsters.Add(new(Laquari, 1, Ocg.PosFaceUpAttack, 0, false, null, new(), new()));
                    view.EnemyMonsters.Add(new(Laquari, 1, Ocg.PosFaceUpAttack, 1, false, null, new(), new()));
                    var link = Await<(int Card, IReadOnlyList<int>? Targets, IReadOnlyList<ChainFieldTarget>? FieldTargets)>(
                        Call(seat.Brain, "TheirChainLinkAsync", view, seat.Bot));
                    var field = link.FieldTargets?.FirstOrDefault();
                    check($"Book of Moon at {side}: recorded on that side", field is { } at && at.Controller == (atOurs ? 0 : 1),
                        field is { } got ? $"controller {got.Controller}" : "no target recorded");
                });
        }

        // 3. Their Call of the Haunted at their own graveyard, while ours has a card in the same place: D.D. Crow answers it.
        {
            var p = new SearchPosition { StartTurn = 4, MidTurnPlayer = 1, MidTurnPhase = Ocg.PhaseMain1 };
            p.Add(Laquari, 0, Ocg.LocGrave, 0, Ocg.PosFaceUp);
            p.Add(Laquari, 0, Ocg.LocGrave, 1, Ocg.PosFaceUp);
            p.Add(Laquari, 1, Ocg.LocGrave, 0, Ocg.PosFaceUp);
            p.Add(CallOfTheHaunted, 1, Ocg.LocSZone, 0, Ocg.PosFaceDown);
            p.Add(DDCrow, 0, Ocg.LocHand, 0, Ocg.PosFaceDown);
            p.Add(Laquari, 0, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            p.Add(Laquari, 1, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            Play(engine, p, "D.D. Crow against their revive: reached", check,
                (prompt, _) => prompt.Player == 1
                    ? Activate(prompt, CallOfTheHaunted) ?? Pick(prompt, 0, Ocg.LocGrave, 0) ?? (prompt.Data is SelectChainData ? Pass() : null)
                    : null,
                prompt => prompt.Data is SelectChainData chain && chain.SelectableCards!.Any(c => SearchHost.Is(c.ID, DDCrow)),
                seat =>
                {
                    int? crow = Await<int?>(Call(seat.Brain, "TryChainCrowAsync", seat.Context, seat.Options));
                    check("D.D. Crow against their revive, our graveyard filled in the same place", crow >= 0, $"answer {crow?.ToString() ?? "none"}");
                });
        }

        // 4. Our own spell zone, not theirs: the deck count and the boosts already on the chain.
        {
            var p = new SearchPosition { StartTurn = 4, MidTurnPlayer = 1, MidTurnPhase = Ocg.PhaseMain1 };
            p.Add(JarOfGreed, 0, Ocg.LocSZone, 0, Ocg.PosFaceDown);
            p.Add(MysticalSpaceTyphoon, 1, Ocg.LocSZone, 2, Ocg.PosFaceDown);
            p.Add(Laquari, 0, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            p.Add(Laquari, 1, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            Play(engine, p, "spell zones: reached", check,
                (prompt, _) => prompt.Player == 1 ? Activate(prompt, MysticalSpaceTyphoon) ?? Pick(prompt, 1, Ocg.LocSZone, 0) : null,
                prompt => prompt.Data is SelectChainData,
                seat =>
                {
                    var theirs = Await<List<DynamicCard>>(Call(seat.Brain, "GetEnemySpellCardsAsync", false));
                    var ours = new GameField(seat.Bot).GetCardsInSpellZone().GetAwaiter().GetResult();
                    check("spell zones: ours and theirs apart",
                        ours.All(c => c.CurrentCoordinates.Controller == 0) && theirs.All(c => c.CurrentCoordinates.Controller == 1) && theirs.Count == 1,
                        $"ours {ours.Count()}, theirs {theirs.Count}");
                });
        }

        // 5. Our attack, our own cards on the chain: Book of Moon on their battler leaves no battle to boost; a Rush already aimed at our
        // attacker counts before a second one.
        foreach (int first in new[] { BookOfMoon, RushRecklessly })
        {
            const int CyberDragon = 70095154;
            var p = new SearchPosition { StartTurn = 4, MidTurnPhase = Ocg.PhaseMain1 };
            p.Add(Laquari, 0, Ocg.LocMZone, 1, Ocg.PosFaceUpAttack);
            p.Add(CyberDragon, 1, Ocg.LocMZone, 3, Ocg.PosFaceUpAttack);
            p.Add(first, 0, Ocg.LocSZone, 0, Ocg.PosFaceDown);
            p.Add(RushRecklessly, 0, Ocg.LocSZone, 1, Ocg.PosFaceDown);
            p.Add(Laquari, 0, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            p.Add(Laquari, 1, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            string what = first == BookOfMoon ? "our Book of Moon on their battler" : "our Rush Recklessly already on the chain";
            bool attacked = false, chained = false;
            Play(engine, p, $"{what}: reached", check,
                (prompt, _) =>
                {
                    if (prompt.Player != 0)
                        return prompt.Data is SelectChainData ? Pass() : null;
                    if (prompt.Data is IdleCmdData)
                        return SearchActions.Packet((int)MainAction.ToBattlePhase, 0);
                    if (prompt.Data is BattleCmdData battle && SearchActions.Battle(battle).FirstOrDefault(c => c.Response.Action == BattleAction.Attack) is { } attack)
                    {
                        attacked = true;
                        return SearchActions.Packet(attack.Response);
                    }
                    if (prompt.Data is SelectChainData { SelectableCards: { } offered })
                    {
                        int index = Array.FindIndex(offered, c => c.CurrentCoordinates.Location == Ocg.LocSZone && c.CurrentCoordinates.Sequence == 0);
                        if (!attacked || chained || index < 0)
                            return Pass();
                        chained = true;
                        return BitConverter.GetBytes(index);
                    }
                    return Pick(prompt, first == BookOfMoon && chained ? 1 : 0, Ocg.LocMZone, first == BookOfMoon && chained ? 3 : 1)
                        ?? Pick(prompt, 1, Ocg.LocMZone, 3);
                },
                prompt => chained && prompt.Data is SelectChainData chain && chain.SelectableCards!.Any(c => SearchHost.Is(c.ID, RushRecklessly)),
                seat =>
                {
                    int rush = Array.FindIndex(seat.Options, c => SearchHost.Is(c.ID, RushRecklessly));
                    if (first == BookOfMoon)
                    {
                        int? boost = Await<int?>(Call(seat.Brain, "BoostToWinBattleAsync", seat.Context, seat.Options));
                        check($"{what}: no boost", boost is null or < 0, $"answer {boost?.ToString() ?? "none"}");
                    }
                    else
                    {
                        int? answer = Await<int?>(Call(seat.Brain, "ApplySharedChainRulesAsync", seat.Context, rush));
                        check($"{what}: no second boost", answer != rush, $"answer {answer?.ToString() ?? "none"}");
                    }
                }, gladiators: true);
        }
    }
}
