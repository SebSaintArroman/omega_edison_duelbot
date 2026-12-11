using BotTest.Game.AI.Brains;
using BotTest.Game.AI.Search;
using DuelSim.Data;
using DuelSim.Engine;
using DuelSim.Native;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.States;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace DuelSim.Match;

/// <summary>
/// DuelSim engine-selftest: checks the engine additions for building a board mid-turn (2026-12-01,
/// DuelSim/engine-patches/duelsim-mid-turn.patch): OCG_StartDuelAt, OCG_DuelMoveCardSilent, OCG_DuelRemoveCardSilent.
/// Each check prints PASS or FAIL; the exit code is the number of failures.
/// </summary>
internal static class MidTurnSelfTest
{
    private const int Gearframe = 42940404, Fortress = 5556499, Peacekeeper = 78349103, Mst = 5318639,
        Laquari = 78868776, Bestiari = 41470137, RushRecklessly = 70046172, BookOfMoon = 14087893;
    private const uint PhaseMain1 = Ocg.PhaseMain1, PhaseMain2 = Ocg.PhaseMain2;

    /// <summary>OmegaDuelLog on a made-up log in Omega's format: the open chain with its targets, no draws, nothing once resolved.</summary>
    private static void CheckOmegaDuelLog(Action<string, bool, string> check)
    {
        static string Name(int id) => $"<link=\"{id}\"><color=#EC8A1C><u>Card {id}</u></color></link>";
        static string You(string text) => $"<color=#FF5733>Player</color>: {text}\r\n";
        static string Bot(string text) => $"<color=#3341FF>Bot</color>: {text}\r\n";
        const string Activated = " <color=#F55D4B>Activated</color> as Chain Link <color=#FFBD00>";
        string open = You("Draws 1x " + Name(111)) + Bot("<color=#FFBD00>5</color> card(s) were drawn") + You("Main Phase I") +
            // One card under two ids, and an effect text over several lines.
            You(Name(21502796) + " <color=#F55D4B>Apply these effects.\n\u25cf Destroy 1 card.</color>" + Activated + "1</color>.") +
            Bot(Name(222) + " got targeted by " + Name(21502816)) +
            Bot(Name(333) + Activated + "2</color>.") +
            You("Unknown got targeted by " + Name(333));
        var entries = OmegaBotWrapper.OmegaDuelLog.Parse(open);
        var chain = OmegaBotWrapper.OmegaDuelLog.OpenChain(entries);
        string got = string.Join("; ", chain.Select(l => $"{(l.Bot ? "bot" : "player")} {l.Card} -> {string.Join(",", l.Targets.Select(t => $"{(t.Bot ? "bot" : "player")} {t.Card}"))}"));
        check("duel log: open chain with each link's targets", got == "player 21502796 -> bot 222; bot 333 -> player 0", got);
        check("duel log: draws are dropped", entries.All(e => e.Card != 111 && e.Other != 111), "");
        var after = OmegaBotWrapper.OmegaDuelLog.Parse(open + Bot(Name(222) + " was Destroyed by a card effect"));
        check("duel log: a resolved chain is not open", OmegaBotWrapper.OmegaDuelLog.OpenChain(after).Count == 0, "");
    }

    /// <summary>
    /// A card's activation rule gives the same verdict on the Main Phase menu and the Battle Phase menu (2026-12-10: a Waboku
    /// went off from the Battle Phase menu, which only checked two cards): held with nothing to save, allowed when doomed.
    /// </summary>
    private static void CheckActivationRulesEveryMenu(CardStore cards, ScriptStore scripts, Action<string, bool, string> check)
    {
        using var engine = new PuzzleEngine(cards, scripts, 1);
        foreach (bool doomed in new[] { false, true })
            foreach (uint phase in new uint[] { PhaseMain1, Ocg.PhaseBattleStep })
            {
                string what = $"Waboku on the {(phase == PhaseMain1 ? "Main" : "Battle")} Phase menu, {(doomed ? "doomed: allowed" : "nothing to save: held")}";
                var position = new SearchPosition { StartTurn = 2, MidTurnPlayer = 0, MidTurnPhase = phase };
                position.Add(Laquari, 0, Ocg.LocMZone, 2, Ocg.PosFaceUpAttack);
                position.Add(Waboku, 0, Ocg.LocSZone, 0, Ocg.PosFaceDown);
                using var host = engine.Load(position.ToLua(DuelHost.PuzzleFlags), out var error);
                if (host == null)
                {
                    check(what, false, error ?? "");
                    continue;
                }
                host.MidTurn = position.BuildMidTurnStart();
                var rules = new SearchMoveRules(new SearchView(), TagRules.BotStrategicState.Base, 0, false, (_, _) => false, host.Turn,
                    (_, _, _) => doomed);
                var prompt = host.NextPrompt(6);
                bool? allowed = null;
                if (prompt?.Data is IdleCmdData idle && idle.ActivableCards?.Any(card => SearchHost.Is(card.ID, Waboku)) == true)
                    allowed = rules.ForMain(prompt, idle, true, host, false, false, false).Allowed(Waboku, MainAction.Activate);
                else if (prompt?.Data is BattleCmdData battle)
                    foreach (var choice in SearchActions.Battle(battle).Where(c => c.Response.Action == BattleAction.Activate))
                        allowed = rules.BattleActivationAllowed(prompt, battle, choice, host);
                check(what, allowed == doomed, allowed is { } a ? $"allowed {a}" : $"not offered at {prompt?.Data?.GetType().Name}");
            }
    }

    public static int Run(SimPaths paths, Action<string> write)
    {
        var cards = CardStore.Load(paths.CardDbs);
        var scripts = new ScriptStore(paths.Scripts, paths.CustomScripts);
        int failures = 0;
        void Check(string what, bool ok, string detail = "")
        {
            write($"{(ok ? "PASS" : "FAIL")}  {what}{(detail.Length > 0 ? "  (" + detail + ")" : "")}");
            if (!ok)
                failures++;
        }

        OcgDuel NewBoard()
        {
            var duel = OcgDuel.Create(cards, scripts, new ulong[] { 1, 2, 3, 4 }, Ocg.DuelModeEdison, startingHand: 0);
            foreach (int code in new[] { Gearframe, Fortress, Peacekeeper, Mst })
                duel.AddCard(0, code, Ocg.LocHand);
            for (int i = 0; i < 10; i++)
            {
                duel.AddCard(0, Peacekeeper, Ocg.LocDeck);
                duel.AddCard(1, Peacekeeper, Ocg.LocDeck);
            }
            duel.AddCard(1, Gearframe, Ocg.LocMZone, 2, Ocg.PosFaceUpAttack);
            return duel;
        }

        // 1. Main Phase 1 of turn 3: player 0 is asked for a Main Phase action, with Normal Summons on offer.
        using (var duel = NewBoard())
        {
            bool started = duel.StartAt(0, 3, PhaseMain1);
            var (type, player, summonable) = FirstPrompt(duel);
            Check("start at turn 3, Main Phase 1", started && type == Msg.SelectIdleCmd && player == 0,
                $"prompt {type}, player {player}");
            Check("Normal Summons offered when none used", summonable >= 2, $"{summonable} summonable");
        }

        // 2. The same with the Normal Summon already used: none offered.
        using (var duel = NewBoard())
        {
            duel.StartAt(0, 3, PhaseMain1, normalSummonsUsed: 1);
            var (type, _, summonable) = FirstPrompt(duel);
            Check("no Normal Summon offered once it is used", type == Msg.SelectIdleCmd && summonable == 0, $"{summonable} summonable");
        }

        // 3. Main Phase 2 of turn 4, player 1's turn.
        using (var duel = NewBoard())
        {
            bool started = duel.StartAt(1, 4, PhaseMain2);
            var (type, player, _) = FirstPrompt(duel);
            Check("start at turn 4, Main Phase 2, player 1", started && type == Msg.SelectIdleCmd && player == 1, $"prompt {type}, player {player}");
        }

        // 4. Every phase, at its start and open: the first prompt, the phases the engine announces, the hand counts.
        const OcgDuel.PhaseEntry Open = OcgDuel.PhaseEntry.Open, Start = OcgDuel.PhaseEntry.Start, End = OcgDuel.PhaseEntry.End;
        var cases = new (string Name, int Player, uint Phase, OcgDuel.PhaseEntry Entry, int BattleDone, uint After, byte Prompt, int PromptPlayer, int HandDelta, string Phases)[]
        {
            ("Draw Phase start (the draw still comes)", 0, Ocg.PhaseDraw, Start, 0, 0, Msg.SelectIdleCmd, 0, 1, "1,2,4"),
            ("Draw Phase open (drawn already)", 0, Ocg.PhaseDraw, Open, 0, 0, Msg.SelectIdleCmd, 0, 0, "1,2,4"),
            ("Draw Phase end", 0, Ocg.PhaseDraw, End, 0, 0, Msg.SelectIdleCmd, 0, 0, "1,2,4"),
            ("Standby Phase start", 0, Ocg.PhaseStandby, Start, 0, 0, Msg.SelectIdleCmd, 0, 0, "2,4"),
            ("Standby Phase open", 0, Ocg.PhaseStandby, Open, 0, 0, Msg.SelectIdleCmd, 0, 0, "2,4"),
            ("Main Phase 1 start", 0, Ocg.PhaseMain1, Start, 0, 0, Msg.SelectIdleCmd, 0, 0, "4"),
            ("Battle Phase start", 0, Ocg.PhaseBattleStart, Start, 0, 0, Msg.SelectBattleCmd, 0, 0, "8"),
            ("Battle start step's end", 0, Ocg.PhaseBattleStart, End, 0, 0, Msg.SelectBattleCmd, 0, 0, ""),
            ("Battle Step open", 0, Ocg.PhaseBattleStep, Open, 0, 0, Msg.SelectBattleCmd, 0, 0, "16"),
            ("Battle Phase end, on to Main Phase 2", 0, Ocg.PhaseBattle, End, 1, Ocg.PhaseMain2, Msg.SelectIdleCmd, 0, 0, "256"),
            ("Battle Phase end, on to the End Phase (Main Phase 2 announced and skipped, as in the engine)", 0, Ocg.PhaseBattle, End, 1, Ocg.PhaseEnd, Msg.SelectIdleCmd, 1, 0, "256,512,1,2,4"),
            ("Main Phase 2 start (after a Battle Phase)", 0, Ocg.PhaseMain2, Start, 1, 0, Msg.SelectIdleCmd, 0, 0, "256"),
            ("End Phase start (the turn passes)", 0, Ocg.PhaseEnd, Start, 1, 0, Msg.SelectIdleCmd, 1, 0, "512,1,2,4"),
            ("End Phase open (the turn passes)", 0, Ocg.PhaseEnd, Open, 1, 0, Msg.SelectIdleCmd, 1, 0, "512,1,2,4"),
        };
        foreach (var c in cases)
        {
            using var duel = NewBoard();
            uint hand = duel.QueryCount(0, Ocg.LocHand);
            bool started = duel.StartAt(c.Player, 3, c.Phase, c.Entry, battlePhasesDone: c.BattleDone,
                phaseAfterBattle: c.After == 0 ? Ocg.PhaseMain2 : c.After);
            var (type, player, _, phases) = FirstPromptWithPhases(duel);
            int delta = (int)duel.QueryCount(0, Ocg.LocHand) - (int)hand;
            string seen = string.Join(",", phases);
            Check(c.Name, started && type == c.Prompt && player == c.PromptPlayer && delta == c.HandDelta && seen == c.Phases,
                $"prompt {type} for player {player}, hand {(delta >= 0 ? "+" : "")}{delta}, phases {seen}");
        }

        // 5. Silent moves: hand -> graveyard, graveyard -> hand, removal; no message, counts follow.
        using (var duel = NewBoard())
        {
            duel.StartAt(0, 3, PhaseMain1);
            FirstPrompt(duel);
            uint hand = duel.QueryCount(0, Ocg.LocHand), grave = duel.QueryCount(0, Ocg.LocGrave);
            bool moved = duel.MoveSilently(0, Ocg.LocHand, 1, 0, Ocg.LocGrave, 0, Ocg.PosFaceUp);
            Check("silent move hand -> graveyard", moved && duel.QueryCount(0, Ocg.LocHand) == hand - 1 && duel.QueryCount(0, Ocg.LocGrave) == grave + 1,
                $"hand {hand}->{duel.QueryCount(0, Ocg.LocHand)}, grave {grave}->{duel.QueryCount(0, Ocg.LocGrave)}");
            var inGrave = duel.QueryLocationCodes(0, Ocg.LocGrave);
            Check("the moved card is the one asked for", inGrave.Count == 1 && inGrave[0] == Fortress,
                string.Join(",", inGrave));
            bool back = duel.MoveSilently(0, Ocg.LocGrave, 0, 0, Ocg.LocHand, 0, Ocg.PosFaceDown);
            Check("silent move graveyard -> hand", back && duel.QueryCount(0, Ocg.LocHand) == hand && duel.QueryCount(0, Ocg.LocGrave) == grave);
            uint deck = duel.QueryCount(1, Ocg.LocDeck);
            bool removed = duel.RemoveSilently(1, Ocg.LocDeck, 0);
            Check("silent removal from the deck", removed && duel.QueryCount(1, Ocg.LocDeck) == deck - 1);
            bool toField = duel.MoveSilently(0, Ocg.LocHand, 0, 0, Ocg.LocMZone, 0, Ocg.PosFaceUpAttack);
            var field = duel.QueryLocationCodes(0, Ocg.LocMZone);
            Check("silent move hand -> monster zone", toField && field.Count > 0 && field[0] != null, string.Join(",", field));
            bool occupied = duel.MoveSilently(0, Ocg.LocHand, 0, 0, Ocg.LocMZone, 0, Ocg.PosFaceUpAttack);
            Check("an occupied zone is refused", !occupied);
            // The duel still runs after the edits: the engine answers a pass to the End Phase without errors.
            duel.SetResponse(BitConverter.GetBytes(7)); // IdleCmd: to the End Phase
            var (type, _, _) = FirstPrompt(duel);
            Check("the duel goes on after silent edits", type != 0, $"next prompt {type}");
        }

        // 6. A card's state from earlier in the turn: Gladiator Beast Laquari battled a monster (now in the graveyard), so at
        // the end of the Battle Phase its tag-out is offered; without that battle it isn't. Its "summoned by a Gladiator
        // Beast" flag (set from Lua) makes its ATK 2100. Its arrival turn reads back through Lua.
        OcgDuel GladiatorBoard(bool battled)
        {
            var duel = OcgDuel.Create(cards, scripts, new ulong[] { 1, 2, 3, 4 }, Ocg.DuelModeEdison, startingHand: 0);
            duel.AddCard(0, Laquari, Ocg.LocMZone, 0, Ocg.PosFaceUpAttack);
            for (int i = 0; i < 5; i++)
            {
                duel.AddCard(0, Bestiari, Ocg.LocDeck);
                duel.AddCard(1, Peacekeeper, Ocg.LocDeck);
            }
            duel.AddCard(1, Peacekeeper, Ocg.LocGrave, 0, Ocg.PosFaceUp);
            duel.SetCardTurnState(0, Ocg.LocMZone, 0, arrivalTurn: 3, attacksDeclared: battled ? 1 : 0);
            if (battled)
                duel.AddCardBattle(0, Ocg.LocMZone, 0, 1, Ocg.LocGrave, 0, OcgDuel.BattleKind.All);
            return duel;
        }
        using (var duel = GladiatorBoard(battled: true))
        {
            bool turnId = duel.LoadScriptText("check-turnid.lua", "assert(Duel.GetFieldCard(0,LOCATION_MZONE,0):GetTurnID()==3)");
            Check("arrival turn reads back through Lua (GetTurnID)", turnId);
            bool battledGroup = duel.LoadScriptText("check-battled.lua", "assert(Duel.GetFieldCard(0,LOCATION_MZONE,0):GetBattledGroupCount()==1)");
            Check("battle record reads back through Lua (GetBattledGroupCount)", battledGroup);
            bool atk = duel.LoadScriptText("check-flag.lua",
                "local c=Duel.GetFieldCard(0,LOCATION_MZONE,0) c:RegisterFlagEffect(78868776,RESET_EVENT+RESETS_STANDARD,0,1) assert(c:GetAttack()==2100)");
            Check("flag from Lua applies Laquari's 2100 ATK", atk);
            duel.StartAt(0, 3, Ocg.PhaseBattle, OcgDuel.PhaseEntry.End, battlePhasesDone: 1);
            var (type, player) = FirstAnyPrompt(duel);
            Check("battled Laquari: its end-of-Battle-Phase tag-out is offered", (type == Msg.SelectEffectYn || type == Msg.SelectChain) && player == 0,
                $"prompt {type} for player {player}");
        }
        using (var duel = GladiatorBoard(battled: false))
        {
            duel.StartAt(0, 3, Ocg.PhaseBattle, OcgDuel.PhaseEntry.End, battlePhasesDone: 1);
            var (type, player) = FirstAnyPrompt(duel);
            Check("Laquari that didn't battle: no tag-out, straight to Main Phase 2", type == Msg.SelectIdleCmd && player == 0,
                $"prompt {type} for player {player}");
        }

        // 7. Ghost resolution. Rush Recklessly (in the graveyard: resolved earlier this turn) on Laquari: +700 ATK lands and
        // lasts the turn, then ends with the End Phase. Mystical Space Typhoon on their set card: the destruction is
        // suppressed (the board is already in its after-state), the set card stays.
        using (var duel = OcgDuel.Create(cards, scripts, new ulong[] { 1, 2, 3, 4 }, Ocg.DuelModeEdison, startingHand: 0))
        {
            duel.AddCard(0, Laquari, Ocg.LocMZone, 0, Ocg.PosFaceUpAttack);
            duel.AddCard(0, RushRecklessly, Ocg.LocGrave, 0, Ocg.PosFaceUp);
            duel.AddCard(0, Mst, Ocg.LocGrave, 0, Ocg.PosFaceUp);
            duel.AddCard(1, BookOfMoon, Ocg.LocSZone, 0, Ocg.PosFaceDown);
            for (int i = 0; i < 5; i++)
            {
                duel.AddCard(0, Peacekeeper, Ocg.LocDeck);
                duel.AddCard(1, Peacekeeper, Ocg.LocDeck);
            }
            duel.LoadScriptText("base-atk.lua", "duelsim_base=Duel.GetFieldCard(0,LOCATION_MZONE,0):GetAttack()");
            bool rush = duel.GhostResolve(0, Ocg.LocGrave, 0, 0, 0, new[] { (0, Ocg.LocMZone, 0u) });
            bool mst = duel.GhostResolve(0, Ocg.LocGrave, 1, 0, 0, new[] { (1, Ocg.LocSZone, 0u) });
            Check("ghost resolutions queued (effect and targets found)", rush && mst);
            duel.StartAt(0, 3, Ocg.PhaseMain1);
            // (The ghosts run their target functions too: their target prompts are answered with the first card.)
            var (type, player) = FirstAnyPrompt(duel);
            for (int round = 0; round < 10 && type == Msg.SelectCard; round++)
            {
                duel.SetResponse(Responses.Cards(new[] { 0 }));
                (type, player) = FirstAnyPrompt(duel);
            }
            Check("the duel runs on after ghost resolutions", type == Msg.SelectIdleCmd && player == 0, $"prompt {type} for player {player}");
            bool plus700 = duel.LoadScriptText("check-rush.lua", "assert(Duel.GetFieldCard(0,LOCATION_MZONE,0):GetAttack()==duelsim_base+700)");
            Check("Rush Recklessly's +700 ATK landed on Laquari", plus700);
            Check("MST's destruction was suppressed: their set card stays", duel.QueryCount(1, Ocg.LocSZone) == 1 && duel.QueryCount(1, Ocg.LocGrave) == 0,
                $"their spell/trap zone {duel.QueryCount(1, Ocg.LocSZone)}, graveyard {duel.QueryCount(1, Ocg.LocGrave)}");
            Check("the ghost cards stayed where they were", duel.QueryCount(0, Ocg.LocGrave) == 2, $"our graveyard {duel.QueryCount(0, Ocg.LocGrave)}");
            duel.SetResponse(BitConverter.GetBytes(7)); // to the End Phase: the turn passes
            FirstPrompt(duel);
            bool reset = duel.LoadScriptText("check-reset.lua", "assert(Duel.GetFieldCard(0,LOCATION_MZONE,0):GetAttack()==duelsim_base)");
            Check("the +700 ended with the End Phase (its reset was registered too)", reset);
        }

        // 8. Ghost resolution runs the activation too (cost and target, 2026-12-02): Gearframe's union equip registers its once-per-turn
        // flag in its target function. Ghosted onto Machina Fortress, the flag is there and Gearframe stays where it is (the equip is
        // suppressed); its target prompt is answered.
        using (var duel = OcgDuel.Create(cards, scripts, new ulong[] { 1, 2, 3, 4 }, Ocg.DuelModeEdison, startingHand: 0))
        {
            duel.AddCard(0, Gearframe, Ocg.LocMZone, 0, Ocg.PosFaceUpAttack);
            duel.AddCard(0, Fortress, Ocg.LocMZone, 1, Ocg.PosFaceUpAttack);
            for (int i = 0; i < 5; i++)
            {
                duel.AddCard(0, Peacekeeper, Ocg.LocDeck);
                duel.AddCard(1, Peacekeeper, Ocg.LocDeck);
            }
            bool queued = duel.GhostResolve(0, Ocg.LocMZone, 0, 1068, 0, new[] { (0, Ocg.LocMZone, 1u) });
            duel.StartAt(0, 3, Ocg.PhaseMain1);
            int answered = 0;
            byte type = 0;
            for (int round = 0; round < 10; round++)
            {
                (type, _) = FirstAnyPrompt(duel);
                if (type != Msg.SelectCard)
                    break;
                duel.SetResponse(Responses.Cards(new[] { 0 }));
                answered++;
            }
            Check("ghost of Gearframe's union equip queued, its target prompt answered", queued && answered >= 1 && type == Msg.SelectIdleCmd,
                $"queued {queued}, {answered} target prompt(s), then prompt {type}");
            bool flag = duel.LoadScriptText("check-union.lua", $"assert(Duel.GetFieldCard(0,LOCATION_MZONE,0):GetFlagEffect({Gearframe})==1)");
            Check("its target function's once-per-turn flag registered", flag);
            Check("the equip itself suppressed: Gearframe still in its monster zone", duel.QueryCount(0, Ocg.LocMZone) == 2,
                $"our monster zones {duel.QueryCount(0, Ocg.LocMZone)}");
        }

        CheckSummonStatusAndIcarus(cards, scripts, Check);
        CheckTargetedChainReplay(cards, scripts, Check);
        CheckDefensiveSetTie(Check);
        CheckSetsWaitForBattle(cards, scripts, Check);
        CheckAttackDeclarationCounts(cards, scripts, Check);
        CheckGraveyardSetupScores(Check);
        CheckReturnerBattleReply(cards, scripts, Check);
        CheckHunchReveals(Check);
        CheckInferredExtraDeck(cards, scripts, Check);
        write(failures == 0 ? "all engine checks passed" : $"{failures} engine check(s) failed");
        EffectHistoryChecks(Check);
        CheckOmegaDuelLog(Check);
        CheckActivationRulesEveryMenu(cards, scripts, Check);
        CheckGhostPicksRecordedTarget(cards, scripts, Check);
        CheckUnnamedDrawStandIns(Check);
        CheckSameCardCopies(Check);
        CheckShieldWarriorRule(Check);
        CheckDrawTrapsForGorz(Check);
        CheckDarkArmedForcedOnlyWithATarget(Check);
        ZoneNumberingSelfTest.Run(cards, scripts, Check);
        RuleHoldsSelfTest.Run(cards, scripts, Check);
        return failures;
    }

    // A ghost's own pick matters when its target function acts on it: Sirocco's attack lock keeps the picked monster's field id
    // (2026-12-10: the lock landed on Sirocco, the first offered, and no line could attack with Bora).
    private static void CheckGhostPicksRecordedTarget(CardStore cards, ScriptStore scripts, Action<string, bool, string> check)
    {
        const int Sirocco = 75498415, Bora = 49003716;
        using var engine = new PuzzleEngine(cards, scripts, 1);
        var p = new SearchPosition { StartTurn = 4, MidTurnPhase = Ocg.PhaseMain1 };
        p.Add(Sirocco, 0, Ocg.LocMZone, 2, Ocg.PosFaceUpAttack);
        p.Add(Bora, 0, Ocg.LocMZone, 3, Ocg.PosFaceUpAttack);
        p.Add(Laquari, 1, Ocg.LocMZone, 1, Ocg.PosFaceUpAttack);
        p.Add(Laquari, 1, Ocg.LocDeck, 0, Ocg.PosFaceDown);
        p.Ghosts.Add(new(Sirocco, 1207974641, new[] { Bora }, 0, "Sirocco the Dawn on Bora"));
        using var host = engine.Load(p.ToLua(DuelHost.PuzzleFlags), out var error);
        if (host == null)
        {
            check("Sirocco ghost board loads", false, error ?? "");
            return;
        }
        host.MidTurn = p.BuildMidTurnStart();
        for (int i = 0; i < 8 && host.NextPrompt(5) is { } prompt; i++)
        {
            if (prompt.Data is IdleCmdData idle && idle.CanBattlePhase)
                host.Respond(prompt, prompt.Translate(SearchActions.Packet((int)MainAction.ToBattlePhase, 0))!);
            else if (prompt.Data is BattleCmdData battle)
            {
                var attackers = (battle.AttackableCards ?? Array.Empty<DynamicCard>()).Select(c => c.ID).ToList();
                check("a ghosted Sirocco leaves its recorded target (Bora) able to attack", attackers.SequenceEqual(new[] { Bora }),
                    $"attackers [{string.Join(", ", attackers)}]");
                return;
            }
            else
                host.Respond(prompt, prompt.Fallbacks[0]);
        }
        check("a ghosted Sirocco leaves its recorded target (Bora) able to attack", false, "no battle prompt");
    }

    // Two Jinzos in our graveyard (2026-12-10): 10 s spent choosing between them.
    private static void CheckSameCardCopies(Action<string, bool, string> check)
    {
        const int Jinzo = 77585513, Returner = 9418534, Stardust = 44508094;
        bool Same(string a, string b) => DeckBotBrain.SameButTheCopy(a, b);
        check("two copies of a card in a graveyard are one choice", Same($"card:{Jinzo}@0.16.0", $"card:{Jinzo}@0.16.1"), "");
        check("copies in different places are not", !Same($"card:{Jinzo}@0.16.0", $"card:{Jinzo}@0.32.0") &&
            !Same($"card:{Jinzo}@0.16.0", $"card:{Jinzo}@1.16.0") && !Same($"card:{Jinzo}@0.4.0", $"card:{Jinzo}@0.4.1"), "");
        check("different cards are not", !Same($"card:{Jinzo}@0.16.0", $"card:{Returner}@0.16.1"), "");
        check("a copy the chain already targets is not the other one (a second Returner takes the other Jinzo)",
            !DeckBotBrain.SameButTheCopy($"card:{Jinzo}@0.16.0", $"card:{Jinzo}@0.16.1", new HashSet<string> { $"{Jinzo}@0.16.0" }), "");
        check("two Synchro monsters are not (one may not be properly summoned)", !Same($"card:{Stardust}@0.16.0", $"card:{Stardust}@0.16.1"), "");
    }

    // A drawn card Omega hasn't named yet (2026-12-10, Allure of Darkness' second draw): the line's own draw stands in for it, but
    // not as a choice of a card pick the real list didn't offer.
    private static void CheckUnnamedDrawStandIns(Action<string, bool, string> check)
    {
        const int Bora = 49003716, Sirocco = 75498415, HeavyStorm = 19613556;
        var start = new SearchView { RealTurn = 2 };
        start.OwnHand.Add(Bora);
        var at = new SearchView { RealTurn = 2, OwnHandUnnamed = 1 };
        at.OwnHand.Add(Bora);
        var replay = TurnReplay.Prepare(start, true, 2, new[] { new ReplayCheckpoint(BotState.SelectCard, (int)Ocg.PhaseMain1, at, null) });
        string Key(string hand, string options) => $"SelectCard|8000|8000|{hand}|||#|+0|+0|#{options}";
        string real = Key($"{Bora}", $"card:{Bora}@hand");
        bool Same(string line) => replay.SameCheckpointBoard(line, real, (int)Ocg.PhaseMain1);
        check("an unnamed draw: the line's stand-in card is allowed", Same(Key($"{HeavyStorm},{Bora}", $"card:{Bora}@hand")), "");
        check("an unnamed draw: not a stand-in the real pick would have offered",
            !Same(Key($"{Bora},{Sirocco}", $"card:{Bora}@hand;card:{Sirocco}@hand")), "");
        check("an unnamed draw: not two stand-ins for one", !Same(Key($"{HeavyStorm},{Bora},{Sirocco}", $"card:{Bora}@hand")), "");
    }

    // Dark Armed Dragon (2026-12-10): its on-summon activation was forced with nothing of theirs on the field, or into a known
    // War Chariot.
    private static void CheckDarkArmedForcedOnlyWithATarget(Action<string, bool, string> check)
    {
        TagRules.Tag Tags(bool nothing, bool chariot) => CardRuleRegistry.TagsFor(DarkArmedDragon,
            new CardRuleRegistry.Context(Array.Empty<int>(), Array.Empty<int>(), 0, 0, 0, false,
                NothingOfTheirsOnField: nothing, WarChariotReady: chariot)) & (TagRules.Tag.ActivateOnSummon | TagRules.Tag.DoNotActivate);
        check("Dark Armed Dragon: activates on summon with a target", Tags(false, false) == TagRules.Tag.ActivateOnSummon, Tags(false, false).ToString());
        check("Dark Armed Dragon: not forced with nothing of theirs", Tags(true, false) == 0, Tags(true, false).ToString());
        check("Dark Armed Dragon: not forced into a known War Chariot", Tags(false, true) == 0, Tags(false, true).ToString());
    }

    // Jar of Greed / Legacy of Yata-Garasu with Gorz in hand (2026-12-10: only a single one counted, so two locked each other out).
    private static void CheckDrawTrapsForGorz(Action<string, bool, string> check)
    {
        static bool Clear(int monsters, int[] spells, int[] hand) => SearchMoveRules.OnlyDrawTrapsKeepGorzOut(monsters, spells, hand);
        var gorz = new[] { GorzTheEmissaryOfDarkness };
        check("draw traps for Gorz: one", Clear(0, new[] { JarOfGreed }, gorz), "");
        check("draw traps for Gorz: several", Clear(0, new[] { JarOfGreed, LegacyOfYataGarasu, JarOfGreed }, gorz), "");
        check("draw traps for Gorz: not beside another card", !Clear(0, new[] { JarOfGreed, DimensionalPrison }, gorz) &&
            !Clear(1, new[] { JarOfGreed }, gorz), "");
        check("draw traps for Gorz: not without Gorz", !Clear(0, new[] { JarOfGreed }, Array.Empty<int>()), "");
    }

    // Shield Warrior (2026-12-10: the rule was backwards, lifting the ban for every monster but a Gladiator Beast).
    private static void CheckShieldWarriorRule(Action<string, bool, string> check)
    {
        TagRules.Tag Tags(bool needed) => CardRuleRegistry.TagsFor(ShieldWarrior,
            new CardRuleRegistry.Context(Array.Empty<int>(), Array.Empty<int>(), 0, 0, 0, false, ShieldWarriorNeeded: needed));
        check("Shield Warrior: used when our Gladiator Beast would be destroyed",
            (Tags(true) & (TagRules.Tag.DoNotActivate | TagRules.Tag.ActivateAtFirstOpportunity)) == TagRules.Tag.ActivateAtFirstOpportunity, Tags(true).ToString());
        check("Shield Warrior: never otherwise",
            (Tags(false) & (TagRules.Tag.DoNotActivate | TagRules.Tag.ActivateAtFirstOpportunity)) == TagRules.Tag.DoNotActivate, Tags(false).ToString());
        static DynamicCard InAttack(int attack) => new() { ID = 1, Attack = attack, Position = (byte)CardPosition.FaceUpAttack };
        var none = Array.Empty<(int, int, bool)>();
        // 2000 LP; our 1900 attacked by 2100 (200 damage), one more 1800 attacker to come: exactly lethal without our monster.
        check("Shield Warrior: certain death without our monster",
            CardRules.KeepingBattlerSurvivesTheTurn(2000, InAttack(1900), InAttack(2100), new[] { 1800 }, none), "");
        check("Shield Warrior: not when we'd live anyway",
            !CardRules.KeepingBattlerSurvivesTheTurn(2100, InAttack(1900), InAttack(2100), new[] { 1800 }, none), "");
        check("Shield Warrior: not when keeping it wouldn't save us",
            !CardRules.KeepingBattlerSurvivesTheTurn(2000, InAttack(1900), InAttack(2100), new[] { 2500, 2500 }, none), "");
    }

    private static void CheckAttackDeclarationCounts(CardStore cards, ScriptStore scripts, Action<string, bool, string> check)
    {
        using var engine = new PuzzleEngine(cards, scripts, 1);
        foreach (bool declare in new[] { false, true })
        {
            var p = new SearchPosition { StartTurn = 4, MidTurnPhase = Ocg.PhaseMain1 };
            p.Add(Gearframe, 0, Ocg.LocMZone, 0, Ocg.PosFaceUpAttack);
            p.Add(NecroGardna, 1, Ocg.LocGrave, 0, Ocg.PosFaceUp);
            p.Add(Laquari, 1, Ocg.LocDeck, 0, Ocg.PosFaceDown);
            using var host = engine.Load(p.ToLua(DuelHost.PuzzleFlags), out var error);
            if (host == null)
            {
                check("attack declaration board loads", false, error ?? "");
                continue;
            }
            host.MidTurn = p.BuildMidTurnStart();
            var tally = new LineTally(new TurnRecord(), false, false);
            var notes = new List<string>();
            for (int i = 0; i < 15 && host.NextPrompt(5) is { } prompt; i++)
            {
                byte[] packet;
                if (prompt.Data is IdleCmdData idle)
                    packet = SearchActions.Packet((int)(idle.CanBattlePhase ? MainAction.ToBattlePhase : MainAction.ToEndPhase), 0);
                else if (prompt.Data is BattleCmdData battle)
                {
                    var action = declare && host.OurAttackDeclaredOnTurn != 4 ? BattleAction.Attack : BattleAction.ToMainPhaseTwo;
                    packet = SearchActions.Packet(SearchActions.Battle(battle).First(move => move.Response.Action == action).Response);
                }
                else if (prompt is { Player: 1, Data: SelectChainData chain })
                    packet = BitConverter.GetBytes(host.OurAttackDeclaredOnTurn == 4
                        ? Array.FindIndex(chain.SelectableCards ?? Array.Empty<DynamicCard>(), card => card.ID == NecroGardna) : -1);
                else if (prompt is { Player: 1, Data: SelectEffectYnData effect } && effect.EffectCard.ID == NecroGardna)
                    packet = [1];
                else
                {
                    if (prompt.Fallbacks.Count == 0) break;
                    host.Respond(prompt, prompt.Fallbacks[0]);
                    continue;
                }
                if (prompt.Player == 0)
                    tally.OnOurAnswer(prompt, packet, notes.Add);
                Mcts.Answer(host, prompt, packet);
            }
            bool declared = host.OurAttackDeclaredOnTurn == 4;
            tally.OnOurTurnEnd(host.Summary(0), host.Summary(1), declared, notes.Add);
            bool emptyBattle = notes.Any(note => note.Contains("Battle Phase with no attack", StringComparison.Ordinal));
            bool negated = host.BanishedCodes(1).Contains(NecroGardna) && host.LifePoints(1) == 8000;
            check(declare ? "a negated engine attack declaration avoids the empty-battle penalty" : "entering battle without a declaration still costs points",
                declare ? declared && negated && !emptyBattle : !declared && emptyBattle,
                $"declared={declared}, negated={negated}, penalty={emptyBattle}");
        }
    }

    private static void CheckGraveyardSetupScores(Action<string, bool, string> check)
    {
        DeckBotBrain Brain(string deck) => (DeckBotBrain)DuelSim.Tuning.BrainParams.FindBrain(MatchRunner.FindDeck("MasterDuel", deck).Factory())!;
        SideSummary Side(int[] hand, int[] grave) => new(8000, [], 0, 0, hand.Length, 0, [], grave.Length, 0, [], hand.ToList(), grave.ToList());
        var machina = Brain("MachinaControl");
        double ForceValue(int[] hand, int[] grave) => machina.SearchNextTurnValue(Side(hand, grave), []);
        check("Force adds next-turn value when it enables a Fortress summon", ForceValue([MachinaForce], [Fortress]) > 0 &&
            ForceValue([MachinaForce, Fortress], []) > 0, "");
        check("Force earns no setup bonus without a reachable Fortress or with enough other fodder", ForceValue([MachinaForce], []) == 0 &&
            ForceValue([MachinaForce, Fortress, Peacekeeper], []) == 0, "");

        var blackwing = Brain("Blackwing");
        var grave = new[] { BlackwingVayuTheEmblemOfHonor, BlackwingSiroccoTheDawn };
        var evaluator = new BoardEvaluator(new CardValues(grave, []), null) { GraveSetup = blackwing.SearchGraveSetup };
        var own = Side([], grave);
        var enemy = Side([], []);
        var paired = own with { ExtraCodes = [BlackwingArmedWing] };
        var withPair = evaluator.CountAdvantage(paired, enemy);
        var withoutPair = evaluator.CountAdvantage(own, enemy);
        var parts = new Dictionary<string, double>();
        evaluator.AdvantageByCard(paired, 0, false, (name, value) => parts[name] = value);
        check("Vayu's usable pair adds 0.60 and retains both graveyard card values", withPair.GravePairs == 1 && withoutPair.GravePairs == 0 &&
            withPair.OurGraveValue == withoutPair.OurGraveValue && Math.Abs(withPair.Net - withoutPair.Net - 0.6) < 0.00001 &&
            parts.GetValueOrDefault("Graveyard" + BoardEvaluator.SubPart + BoardEvaluator.LiveVayuPairPart) == 0.6, "");
    }

    private static void CheckTargetedChainReplay(CardStore cards, ScriptStore scripts, Action<string, bool, string> check)
    {
        using var engine = new PuzzleEngine(cards, scripts, 1);
        var position = new SearchPosition { StartTurn = 2, MidTurnPlayer = 1, MidTurnPhase = Ocg.PhaseMain1 };
        position.Add(CompulsoryEvacuationDevice, 0, Ocg.LocSZone, 0, Ocg.PosFaceDown);
        position.Add(BottomlessTrapHole, 0, Ocg.LocSZone, 1, Ocg.PosFaceDown);
        position.Add(Mst, 1, Ocg.LocHand, 0, Ocg.PosFaceUp);
        position.Add(Laquari, 1, Ocg.LocMZone, 0, Ocg.PosFaceUpAttack);
        using var host = engine.Load(position.ToLua(DuelHost.PuzzleFlags), out var error);
        if (host == null)
        {
            check("targeted chain replay board loads", false, error ?? "");
            return;
        }
        host.MidTurn = position.BuildMidTurnStart();
        var view = new SearchView();
        var target = new ChainFieldTarget(0, (int)Ocg.LocSZone, 0);
        var checkpoint = new ReplayCheckpoint(BotState.SelectChain, (int)Ocg.PhaseMain1, view, null,
            ChainCard: Mst, ChainFieldTargets: [target]);
        check("targeted replay rejects a window without the pending effect", !TurnReplay.SameChainLink(checkpoint, host), "");
        bool offered = false, matched = false, wrongTargetRejected = false, reoffered = false;
        var rng = new Random(1);
        var line = new MctsPolicy.LineState();
        for (int i = 0; i < 20 && host.NextPrompt(3) is { } prompt; i++)
        {
            byte[]? packet;
            if (prompt is { Data: IdleCmdData idle, Player: 1 })
            {
                if (offered) break;
                var activate = SearchActions.Idle(idle).First(c => c.Response.Action == MainAction.Activate && SearchActions.KeyCardId(c.Key) == Mst);
                packet = SearchActions.Packet(activate.Response);
            }
            else if (prompt is { Data: SelectCardData pick, Player: 1 })
                packet = TurnReplay.SelectChainFieldTargets(pick, [target]);
            else if (prompt is { Data: SelectChainData chain, Player: 0 })
            {
                bool hasCompulsory = chain.SelectableCards?.Any(card => card.ID == CompulsoryEvacuationDevice) == true;
                if (offered) reoffered |= hasCompulsory;
                if (hasCompulsory && !offered)
                {
                    offered = true;
                    matched = TurnReplay.SameChainLink(checkpoint, host);
                    wrongTargetRejected = !TurnReplay.SameChainLink(checkpoint with { ChainFieldTargets = [target with { Sequence = 1 }] }, host);
                }
                packet = BitConverter.GetBytes(-1);
            }
            else packet = MctsPolicy.Answer(prompt, rng, line, host);
            if (packet == null) break;
            Mcts.Answer(host, prompt, packet);
        }
        check("targeted replay matches the observed set slot and rejects a different one", offered && matched && wrongTargetRejected, "");
        check("passing loses the targeted trap before another chain can use it", offered && !reoffered &&
            host.Summary(0).GraveCodes.Contains(CompulsoryEvacuationDevice) && host.Summary(0).SpellCodes.Any(card => card.Code == BottomlessTrapHole), "");
    }

    private static void CheckDefensiveSetTie(Action<string, bool, string> check)
    {
        var set = new RootStat(SearchActions.SetWindowKey, "set", 200, 0.5, 0.5, 0.04);
        var end = new RootStat("end", "end", 200, 0.54, 0.54, 0.03);
        var outcome = new SearchOutcome([set, end], 400, 0, TimeSpan.Zero, null, null);
        string trap = $"{SearchActions.SetSpellPrefix}{DimensionalPrison}@hand";
        check("a close score keeps the first defensive set", DeckBotBrain.KeepFirstDefensiveSetInTie(outcome, end, set, trap), "");
        check("a clearly better pass still wins", !DeckBotBrain.KeepFirstDefensiveSetInTie(outcome, end with { Mean = 0.8 }, set, trap), "");
        check("the tie preference requires a defensive set", !DeckBotBrain.KeepFirstDefensiveSetInTie(outcome, end, set, null), "");
    }

    private static void CheckSetsWaitForBattle(CardStore cards, ScriptStore scripts, Action<string, bool, string> check)
    {
        var definition = MatchRunner.FindDeck("MasterDuel", "MachinaControl");
        var executor = definition.Factory();
        var brain = new SearchBrain((DeckBotBrain)DuelSim.Tuning.BrainParams.FindBrain(executor)!, definition.DeckName, executor.DeckHash);
        using var engine = new PuzzleEngine(cards, scripts, 1);
        foreach (var phase in new[] { Ocg.PhaseMain1, Ocg.PhaseMain2 })
        {
            var p = new SearchPosition { StartTurn = 4, MidTurnPhase = phase };
            p.Add(Fortress, 0, Ocg.LocMZone, 0, Ocg.PosFaceUpAttack);
            p.Add(Laquari, 1, Ocg.LocMZone, 0, Ocg.PosFaceUpAttack);
            p.Add(DimensionalPrison, 0, Ocg.LocHand, 0, Ocg.PosFaceUp);
            using var host = engine.Load(p.ToLua(DuelHost.PuzzleFlags), out var error);
            if (host == null)
            {
                check("set timing board loads", false, error ?? "");
                continue;
            }
            host.MidTurn = p.BuildMidTurnStart();
            if (host.NextPrompt(5) is not { Data: IdleCmdData idle } prompt)
            {
                check("set timing reaches the main phase", false, "");
                continue;
            }
            brain.Attach(host, 0, 4, false, Array.Empty<int>());
            try
            {
                var options = SearchActions.Idle(idle);
                var blocked = brain.BlockedIdleMoves(prompt, idle);
                bool blockedSet = options.Any(move => move.Response.Action == MainAction.SetSpell &&
                    blocked.Contains((move.Response.Action, move.Response.Index)));
                // deck.sets-after-battle only trims the brain's own options now; the search keeps the sets and prices setting now itself.
                check(phase == Ocg.PhaseMain1 ? "search keeps sets before a worthwhile battle (it weighs them itself)" : "search allows sets in Main Phase 2",
                    !blockedSet, $"set blocked={blockedSet}, battle offered={idle.CanBattlePhase}");
            }
            finally
            {
                OmegaBotWrapper.OmegaApiClient.Override.Value = null;
                BotTest.Utils.ConsoleUtils.Muted = false;
            }
        }
    }

    private static void CheckInferredExtraDeck(CardStore cards, ScriptStore scripts, Action<string, bool, string> check)
    {
        var read = new OpponentDeckPredictor();
        var grave = new[] { BlackwingVayuTheEmblemOfHonor, BlackwingSiroccoTheDawn, JarOfGreed, DimensionalPrison };
        read.ObserveField(new CardInfo
        {
            MonsterZones = new[] { new CardArray { Cards = new[] { CardTrooper } } },
            Grave = grave,
            Banish = new[] { NecroGardna },
        });
        read.SetHunchReads(new(), new() { DarkGrepher });
        var inferred = read.RemainingExtraDeck(grave);
        int wings = inferred.Count(id => id == BlackwingArmedWing);
        check("the public Vayu cards imply Armed Wing in the opponent's Extra Deck", wings > 0, $"{wings} copies inferred");
        check("a spent Extra Deck copy is removed from the estimate", wings > 0 &&
            read.RemainingExtraDeck(grave.Append(BlackwingArmedWing)).Count(id => id == BlackwingArmedWing) == wings - 1, "");

        // With only their Extra Deck monster able to reach the mark, the chance is its own ExtraDeckAttackerChance.
        var big = read.AttackerChances(new[] { 2300 }, 1, id => id == BlackwingArmedWing ? (2300, 6) : (0, 4));
        check("their Extra Deck attacker counts in the attacker odds", big is { Length: 1 } && big[0] > 0 && big[0] <= BoardEvaluator.ExtraDeckAttackerChance + 1e-9,
            big is { Length: 1 } ? $"{big[0]:P0}" : "no list data");

        var view = new SearchView { MidTurnPhase = PhaseMain1, MidTurnPlayer = 1, SkipTurns = 3, RealTurn = 4 };
        view.EnemyGrave.AddRange(grave);
        view.EnemyInferredExtra.AddRange(inferred);
        List<int> Extra(SearchView position) => position.Determinize(new Random(1)).Cards
            .Where(card => card.Controller == 1 && card.Location == Ocg.LocExtra).Select(card => card.Code).ToList();
        check("an empty opponent Extra Deck stays empty", Extra(view).Count == 0, "");
        view.EnemyExtraCount = 15;
        var replay = view.Clone();
        replay.EnemyKnownExtra.Add(BlackwingArmedWing);
        var extra = Extra(replay);
        check("replay evidence replaces an inferred copy rather than adding a duplicate",
            extra.Count <= replay.EnemyExtraCount && extra.Count > 1 && extra[0] == BlackwingArmedWing &&
            extra.Count(id => id == BlackwingArmedWing) == wings, "");

        using var engine = new PuzzleEngine(cards, scripts, 1);
        var position = view.Determinize(new Random(1));
        using var host = engine.Load(position.ToLua(DuelHost.PuzzleFlags), out var error);
        if (host == null)
        {
            check("the rebuilt opponent can actually summon Armed Wing with Vayu", false, error ?? "");
            return;
        }
        host.MidTurn = position.BuildMidTurnStart();
        var main = host.NextPrompt(5);
        if (main is { Player: 1, Data: IdleCmdData idle } &&
            SearchActions.Idle(idle).FirstOrDefault(choice => choice.Response.Action == MainAction.Activate &&
                SearchActions.KeyCardId(choice.Key) == BlackwingVayuTheEmblemOfHonor) is { } vayu)
        {
            Mcts.Answer(host, main, SearchActions.Packet(vayu.Response));
            for (int i = 0; i < 12 && host.NextPrompt(5) is { } reply && reply.State != BotState.SelectIdleCmd; i++)
            {
                if (reply.Fallbacks.Count == 0)
                    break;
                host.Respond(reply, reply.Fallbacks[0]);
            }
        }
        check("the rebuilt opponent can actually summon Armed Wing with Vayu",
            host.Summary(1).Monsters.Any(card => card.Code == BlackwingArmedWing), "");
    }

    private static void CheckHunchReveals(Action<string, bool, string> check)
    {
        const int DebrisDragon = 14943837;
        var hidden = new HiddenCards();
        var real = new CardInfo { Hand = new[] { MirrorForce }, MonsterZones = new[] { new CardArray { Cards = new[] { BlackwingVayuTheEmblemOfHonor } } } };
        var seen = new CardInfo { Hand = new[] { 0 }, MonsterZones = new[] { new CardArray { Cards = new[] { 0 } } } };
        bool Read(Random rng, string signature, double chance) => hidden.Read(real, seen, signature, rng, chance, chance);
        bool NothingRevealed() => hidden.SetHunches().Count == 0 && hidden.HandHunches(Array.Empty<int>()).Count == 0;
        bool BothRevealed() => hidden.SetHunches().GetValueOrDefault((true, 0)) == BlackwingVayuTheEmblemOfHonor &&
            hidden.HandHunches(Array.Empty<int>()).SequenceEqual(new[] { MirrorForce });

        check("hunch 0 reveals neither hand nor set", Read(new Random(1), "first", 0) && NothingRevealed(), "");
        hidden.Clear();
        check("missed hunches reveal nothing and stay missed",
            Read(new Random(0), "first", 0.5) && NothingRevealed() && Read(new Random(1), "later", 0.5) && NothingRevealed(), "");

        var read = new OpponentDeckPredictor();
        double prior = read.MonsterZoneChance(0, DebrisDragon) ?? 0;
        read.SetHunchReads(hidden.SetHunches(), hidden.HandHunches(Array.Empty<int>()));
        check("a missed hunch leaves the original deck odds in place",
            prior > 0 && read.MonsterZoneChance(0, DebrisDragon) == prior, $"Debris prior {prior:P3}");

        hidden.Clear();
        check("successful hunch 0.5 reveals both true identities", Read(new Random(1), "first", 0.5) && BothRevealed(), "");
        read.SetHunchReads(hidden.SetHunches(), hidden.HandHunches(Array.Empty<int>()));
        check("a successful hunch goes into known hand and set knowledge",
            read.KnownHand().SequenceEqual(new[] { MirrorForce }) && read.HandChance(MirrorForce, 1) == 1 &&
            read.MonsterZoneChance(0, BlackwingVayuTheEmblemOfHonor) == 1 && read.MonsterZoneChance(0, DebrisDragon) == 0 &&
            read.Plain(() => read.MonsterZoneChance(0, DebrisDragon)) == prior, "");

        hidden.Clear();
        check("hunch 1 reveals both identities", Read(new Random(0), "first", 1) && BothRevealed(), "");
        read.SetHunchReads(new() { [(false, 2)] = MirrorForce }, new());
        read.TrapsNegated = true;
        check("a negated trap stays known without counting as a live threat",
            read.SetIdentity(false, 2) == MirrorForce && read.SetZoneChance(2, MirrorForce) == 0 && read.SetZoneChance(2, Mst) == 0, "");

        var view = new SearchView();
        view.EnemyMonsters.Add(new ViewCard(0, 2, SearchPosition.PosFaceDownDefense, 1, false, null, new(), new()));
        view.EnemySetMonsterOdds[2] = new() { (RykoLightswornHunter, 0.3) };
        int SetInLine(int seed) => view.Determinize(new Random(seed)).Cards.FirstOrDefault(c => c.Location == Ocg.LocMZone)?.Code ?? 0;
        check("rollouts preserve the remaining probability for an unknown set",
            SetInLine(0) == SearchView.UnknownSetMonster && SetInLine(1) == RykoLightswornHunter, "");
    }

    private static void CheckReturnerBattleReply(CardStore cards, ScriptStore scripts, Action<string, bool, string> check)
    {
        using var engine = new PuzzleEngine(cards, scripts, 1);
        var position = new SearchPosition { StartTurn = 2, MidTurnPlayer = 1, MidTurnPhase = Ocg.PhaseBattleStep };
        position.Add(JinzoReturner, 0, Ocg.LocMZone, 2, Ocg.PosFaceDownDefense);
        position.Add(Jinzo, 0, Ocg.LocGrave, 0, Ocg.PosFaceUp);
        position.Add(Fortress, 1, Ocg.LocMZone, 2, Ocg.PosFaceUpAttack);
        position.Add(LylaLightswornSorceress, 1, Ocg.LocMZone, 1, Ocg.PosFaceUpAttack);
        using var host = engine.Load(position.ToLua(DuelHost.PuzzleFlags), out var error);
        if (host == null)
        {
            check("Lyla attacks the set Returner and Fortress defeats the revived Jinzo", false, error ?? "");
            return;
        }
        host.MidTurn = position.BuildMidTurnStart();
        var rng = new Random(1);
        var line = new MctsPolicy.LineState();
        int firstAttack = 0;
        while (host.NextPrompt(3) is { } prompt && host.Phase < (int)DuelPhase.Main2)
        {
            byte[] packet = prompt.Data is SelectEffectYnData effect && SearchHost.Is(effect.EffectCard.ID, JinzoReturner)
                ? new byte[] { 1 }
                : MctsPolicy.Answer(prompt, rng, line, host);
            if (firstAttack == 0 && prompt.State == BotState.SelectBattleCmd)
                firstAttack = line.AttackerAtk;
            Mcts.Answer(host, prompt, packet);
        }
        var ours = host.Summary(0);
        check("Lyla attacks the set Returner and Fortress defeats the revived Jinzo",
            firstAttack == 1700 && ours.Monsters.Count == 0 && ours.LifePoints == 7900,
            $"first attacker {firstAttack} ATK, defender LP {ours.LifePoints}");
    }

    private static void CheckSummonStatusAndIcarus(CardStore cards, ScriptStore scripts, Action<string, bool, string> check)
    {
        using var engine = new PuzzleEngine(cards, scripts, 1);
        foreach (bool wingedBeast in new[] { false, true })
        {
            var position = new SearchPosition { MidTurnPhase = PhaseMain1 };
            position.Add(GoyoGuardian, 0, Ocg.LocMZone, 0, Ocg.PosFaceUpAttack);
            position.Add(Gearframe, 0, Ocg.LocMZone, 1, Ocg.PosFaceUpAttack);
            position.Add(StardustDragon, 1, Ocg.LocMZone, 0, Ocg.PosFaceUpAttack).Negated = true;
            position.Add(StardustDragon, 1, Ocg.LocGrave, 0, Ocg.PosFaceUp).Proper = false;
            position.Add(IcarusAttack, 1, Ocg.LocSZone, 0, Ocg.PosFaceDown);
            if (wingedBeast)
                position.Add(BlackwingGaleTheWhirlwind, 1, Ocg.LocMZone, 1, Ocg.PosFaceUpAttack);
            using var host = engine.Load(position.ToLua(DuelHost.PuzzleFlags), out var error);
            if (host == null)
            {
                check("Stardust and Icarus test board loads", false, error ?? "");
                continue;
            }
            host.MidTurn = position.BuildMidTurnStart();
            var main = host.NextPrompt(2);
            if (!wingedBeast)
            {
                var summoned = host.CardAt(0, 1, (int)Ocg.LocMZone, 0);
                var improper = host.CardAt(0, 1, (int)Ocg.LocGrave, 0);
                check("public status preserves the proper summon bit and masks Disabled",
                    summoned is { Status: (int)Status.ProcComplete } && improper is { Status: 0 }, "");
            }
            var ours = host.Summary(0);
            var theirs = host.Summary(1);
            bool offered = false;
            if (main is { State: BotState.SelectIdleCmd })
            {
                Mcts.Answer(host, main, SearchActions.Packet((int)MainAction.ToEndPhase, 0));
                while (host.NextPrompt(2) is { } reply)
                {
                    offered |= Mcts.IcarusActivationIndex(reply, host) >= 0;
                    if (reply.Fallbacks.Count == 0)
                        break;
                    host.Respond(reply, reply.Fallbacks[0]);
                }
            }
            var evaluator = new BoardEvaluator(new CardValues(ours.GraveCodes, theirs.GraveCodes), null);
            double credit = evaluator.TrapDrainValue(theirs, theirs with { SpellCodes = new() }, ours, offered, null);
            check(wingedBeast ? "live Icarus earns removal credit" : "Icarus without a Winged Beast earns no removal credit",
                main is { State: BotState.SelectIdleCmd } && offered == wingedBeast && (credit > 0) == wingedBeast,
                $"offered {offered}, credit {credit:0.##}");
        }
    }

    /// <summary>Processes until the engine asks anything at all (chain windows included): (message type, player).</summary>
    private static (byte Type, int Player) FirstAnyPrompt(OcgDuel duel)
    {
        for (int round = 0; round < 50; round++)
        {
            int status = duel.Process();
            var buffer = duel.GetMessages();
            int at = 0;
            while (at + 4 <= buffer.Length)
            {
                int length = BitConverter.ToInt32(buffer, at);
                if (length <= 0 || at + 4 + length > buffer.Length)
                    break;
                byte type = buffer[at + 4];
                if (type is Msg.SelectIdleCmd or Msg.SelectBattleCmd or Msg.SelectChain or Msg.SelectCard or Msg.SelectEffectYn
                    or Msg.SelectYesNo or Msg.SelectPlace or Msg.SelectPosition or Msg.SelectOption)
                    return (type, buffer[at + 5]);
                at += 4 + length;
            }
            if (status == OcgApi.StatusEnd)
                break;
        }
        return (0, -1);
    }

    private static (byte Type, int Player, int Summonable) FirstPrompt(OcgDuel duel)
    {
        var (type, player, summonable, _) = FirstPromptWithPhases(duel);
        return (type, player, summonable);
    }

    /// <summary>Processes until the engine asks something other than a chain window (chain windows are passed): (message
    /// type, player, summonable count for an idle command, the phases announced on the way).</summary>
    private static (byte Type, int Player, int Summonable, List<int> Phases) FirstPromptWithPhases(OcgDuel duel)
    {
        var phases = new List<int>();
        for (int round = 0; round < 50; round++)
        {
            int status = duel.Process();
            var buffer = duel.GetMessages();
            int at = 0;
            while (at + 4 <= buffer.Length)
            {
                int length = BitConverter.ToInt32(buffer, at);
                if (length <= 0 || at + 4 + length > buffer.Length)
                    break;
                byte type = buffer[at + 4];
                if (type == Msg.NewPhase)
                    phases.Add(BitConverter.ToUInt16(buffer, at + 5));
                if (type == Msg.SelectChain)
                {
                    duel.SetResponse(BitConverter.GetBytes(-1)); // don't chain
                    break;
                }
                if (type is Msg.SelectIdleCmd or Msg.SelectBattleCmd or Msg.SelectChain or Msg.SelectCard or Msg.SelectEffectYn
                    or Msg.SelectYesNo or Msg.SelectPlace or Msg.SelectPosition or Msg.SelectOption)
                {
                    int player = buffer[at + 5];
                    int summonable = type == Msg.SelectIdleCmd ? BitConverter.ToInt32(buffer, at + 6) : 0;
                    return (type, player, summonable, phases);
                }
                at += 4 + length;
            }
            if (status == OcgApi.StatusEnd)
                break;
        }
        return (0, -1, 0, phases);
    }

    // The duel's lasting effects on a rebuilt board (EffectHistory).
    private static void EffectHistoryChecks(Action<string, bool, string> check)
    {
        const int Relinquished = 64631466, DjinnReleaser = 8903700, ColdWave = 60682203, Sirocco = 75498415, BlackIllusion = 41426869;
        if (!BotTest.Game.AI.Search.SearchHost.Available)
        {
            check("effect history: the search is available", false, BotTest.Game.AI.Search.SearchHost.Problem ?? "");
            return;
        }
        BotTest.Game.AI.Search.ViewCard Card(int code, int zone, uint pos) => new(code, zone, pos, 1, false, null, new(), new());
        BotTest.Game.AI.Search.SearchView Board(bool host)
        {
            var v = new BotTest.Game.AI.Search.SearchView { RealTurn = 7 };
            v.LifePoints[0] = v.LifePoints[1] = 8000;
            for (int i = 0; i < 5; i++)
                v.OwnDeck.Add(Peacekeeper);
            v.EnemyMonsters.Add(Card(Sirocco, 4, 0x1));
            if (host)
                v.EnemyMonsters.Add(Card(Relinquished, 1, 0x1));
            return v;
        }
        // Seen: Relinquished arrives while Djinn goes from the graveyard to banished.
        var history = new BotTest.Game.AI.Search.EffectHistory();
        var before = Board(false);
        before.EnemyGrave.Add(DjinnReleaser);
        var after = Board(true);
        after.EnemyBanished.Add(DjinnReleaser);
        after.EnemyGrave.Add(BlackIllusion);
        history.Observe(before, 7, 1, null, Array.Empty<int>());
        history.Observe(after, 7, 1, OmegaBotWrapper.Enum.BotState.SelectChain, Array.Empty<int>());
        check("effect history: Djinn noted as Relinquished's material", history.Entries.Count == 1 && history.Entries[0] is { Material: true, Code: DjinnReleaser, HostZone: 1 },
            string.Join("; ", history.Entries.Select(e => e.Label).Concat(history.Notes)));
        // Goyo arrives in the same look: Djinn only reacts to a Ritual Summon, so it is certain (and no note for Goyo).
        const int Goyo = 7391448, SecondRitual = 5405694; // Black Luster Soldier
        BotTest.Game.AI.Search.EffectHistory WithOther(int other)
        {
            var h = new BotTest.Game.AI.Search.EffectHistory();
            var both = after.Clone();
            both.EnemyMonsters.Add(Card(other, 2, 0x1));
            h.Observe(before, 7, 1, null, Array.Empty<int>());
            h.Observe(both, 7, 1, OmegaBotWrapper.Enum.BotState.SelectChain, Array.Empty<int>());
            return h;
        }
        var withGoyo = WithOther(Goyo);
        check("effect history: Djinn is certainly Relinquished's, not Goyo's", withGoyo.Entries.Count == 1 && withGoyo.Entries[0] is { HostZone: 1, Chance: >= 1 },
            string.Join("; ", withGoyo.Entries.Select(e => $"{e.Label} {e.Chance:0.00}")));
        var twoRituals = WithOther(SecondRitual);
        var dealtRituals = after.Clone();
        dealtRituals.History.AddRange(twoRituals.Entries);
        check("effect history: two Ritual Monsters are alternatives, exactly one per line", twoRituals.Entries.Count == 2 &&
            Enumerable.Range(0, 200).All(i => dealtRituals.Determinize(new Random(i)).History.Count == 1), string.Join("; ", twoRituals.Entries.Select(e => $"{e.Label} {e.Chance:0.00} [{e.Group}]")));
        // What Omega shows on a card: settles two that fit, and gives what no move showed.
        var shown = after.Clone();
        shown.EnemyMonsters.Add(Card(SecondRitual, 2, 0x1));
        shown.EffectMarks.Add(new(1, true, 1, Relinquished, DjinnReleaser, 0));
        var confirmed = new BotTest.Game.AI.Search.EffectHistory();
        confirmed.Observe(before, 7, 1, null, Array.Empty<int>());
        confirmed.Observe(shown, 7, 1, OmegaBotWrapper.Enum.BotState.SelectChain, Array.Empty<int>());
        check("effect history: the text shown on Relinquished settles which of two", confirmed.Entries.Count == 1 && confirmed.Entries[0] is { HostZone: 1, Chance: >= 1 },
            string.Join("; ", confirmed.Entries.Select(e => $"{e.Label} {e.Chance:0.00}").Concat(confirmed.Notes)));
        var onlyShown = after.Clone();
        onlyShown.EffectMarks.Add(new(1, true, 1, Relinquished, DjinnReleaser, 0));
        var late = new BotTest.Game.AI.Search.EffectHistory();
        late.Observe(onlyShown, 8, 0, null, Array.Empty<int>());
        check("effect history: noted from the text alone", late.Entries.Count == 1 && late.Entries[0] is { Material: true, HostZone: 1, Chance: >= 1 },
            string.Join("; ", late.Entries.Select(e => e.Label).Concat(late.Notes)));
        // Not properly summoned: kept for the banished cards too, in a rebuilt board.
        var banishedOne = Board(false);
        banishedOne.EnemyBanished.Add(Relinquished);
        banishedOne.EnemyBanishedImproper[Relinquished] = 1;
        check("a banished monster that wasn't properly summoned stays so in the rebuilt board",
            banishedOne.Clone().Determinize(new Random(1)).Cards.Any(c => c.Code == Relinquished && c.Location == 0x20 && !c.Proper), "");
        bool CanSummon(BotTest.Game.AI.Search.SearchView v)
        {
            using var engine = new PuzzleEngine(BotTest.Game.AI.Search.SearchHost.Cards, BotTest.Game.AI.Search.SearchHost.Scripts, 1);
            using var host = engine.Load(v.Determinize(new Random(1)).ToLua(DuelHost.PuzzleFlags), out var error);
            check("effect history: the board loads", host != null, error ?? "");
            return host != null && host.LuaCheck("assert(Duel.IsPlayerCanSpecialSummon(0))");
        }
        check("effect history: without it, the rebuilt board allows our Special Summons", CanSummon(after), "");
        after.History.AddRange(history.Entries);
        check("effect history: Djinn's script locks our Special Summons", !CanSummon(after), "");
        // In a line: our Main Phase, Relinquished destroyed by a real effect (our set Dark Hole activated), then the lock is gone.
        const int DarkHole = 53129443;
        var line = after.Clone();
        line.RealTurn = 8;
        line.SkipTurns = 7;
        line.MidTurnPhase = Ocg.PhaseMain1;
        line.MidTurnPlayer = 0;
        line.OwnHand.Add(DarkHole);
        var linePosition = line.Determinize(new Random(1));
        using (var engine = new PuzzleEngine(BotTest.Game.AI.Search.SearchHost.Cards, BotTest.Game.AI.Search.SearchHost.Scripts, 1))
        using (var host = engine.Load(linePosition.ToLua(DuelHost.PuzzleFlags), out var error))
        {
            bool before0 = false, after0 = false;
            if (host != null)
            {
                host.MidTurn = linePosition.BuildMidTurnStart();
                var prompt = host.NextPrompt(10);
                before0 = !host.LuaCheck("assert(Duel.IsPlayerCanSpecialSummon(0))");
                // Dark Hole: the first activation on offer.
                if (prompt?.State == OmegaBotWrapper.Enum.BotState.SelectIdleCmd)
                {
                    host.Respond(prompt, BitConverter.GetBytes(5));
                    for (int i = 0; i < 10 && host.CountIn(1, Ocg.LocMZone) > 0 && (prompt = host.NextPrompt(10)) != null; i++)
                        host.Respond(prompt, prompt.Auto ?? prompt.Fallbacks[0]);
                    after0 = host.CountIn(1, Ocg.LocMZone) == 0 && host.LuaCheck("assert(Duel.IsPlayerCanSpecialSummon(0))");
                }
            }
            check("effect history: in a line, locked while Relinquished is up", before0, error ?? "");
            check("effect history: in a line, free once Relinquished is destroyed", after0, "");
        }
        history.Observe(Board(false), 9, 1, null, Array.Empty<int>());
        check("effect history: the note is dropped once Relinquished is gone", history.Entries.Count == 0, "");
        // Sirocco's script: one targeting effect that leaves a boost; noted once it has resolved, with its target.
        var effects = BotTest.Game.AI.Search.EffectHistory.Effects(Sirocco);
        check("effect history: Sirocco's activated effect read from its script", effects.Count == 1 && effects[0] is { Lasting: true, Targets: true, Index: 1 }, string.Join(", ", effects));
        var monsters = new BotTest.Game.AI.Search.EffectHistory();
        monsters.Observe(Board(true), 7, 1, null, Array.Empty<int>());
        monsters.TheirMonsterEffect(Sirocco, 4, new[] { Relinquished }, 7, 1);
        monsters.TheirMonsterEffect(Sirocco, 4, new[] { Relinquished }, 7, 1);
        monsters.Observe(Board(true), 7, 1, OmegaBotWrapper.Enum.BotState.SelectChain, Array.Empty<int>());
        check("effect history: not noted while still on the chain", monsters.Entries.Count == 0, "");
        monsters.Observe(Board(true), 7, 1, OmegaBotWrapper.Enum.BotState.SelectIdleCmd, Array.Empty<int>());
        check("effect history: noted once it resolved", monsters.Entries.Count == 1, string.Join("; ", monsters.Entries.Select(e => e.Label)));
        // No window shown: Lyla's destroy (she turned to defence, a set card of ours is gone), in a Main Phase.
        const int Lyla = 22624373;
        var noWindow = new BotTest.Game.AI.Search.EffectHistory();
        var lyla0 = Board(false);
        lyla0.EnemyMonsters.Add(Card(Lyla, 2, 0x1));
        var lyla1 = Board(false);
        lyla1.EnemyMonsters.Add(Card(Lyla, 2, 0x4));
        lyla1.OwnGrave.Add(Mst);
        noWindow.Observe(lyla0, 7, 1, null, Array.Empty<int>(), 4);
        noWindow.Observe(lyla1, 7, 1, null, Array.Empty<int>(), 4);
        write0(string.Join(" | ", BotTest.Game.AI.Search.EffectHistory.Effects(Lyla)), noWindow.Entries.Select(e => e.Label));
        void write0(string effects0, IEnumerable<string> got) => check("effect history: what Lyla's script shows was read", BotTest.Game.AI.Search.EffectHistory.Effects(Lyla).Count > 0, effects0 + " -> " + string.Join("; ", got));
        // From the hand: Kalut sent from it. From the graveyard: Plaguespreader back on the field. Two monsters that fit the same moment.
        const int Kalut = 85215458, Plague = 33420078, Gale = 2009101;
        string All(BotTest.Game.AI.Search.EffectHistory h) => string.Join("; ", h.Entries.Select(e => $"{e.Label} {e.Chance:0.00} [{e.Group}]").Concat(h.Notes));
        var handUse = new BotTest.Game.AI.Search.EffectHistory();
        var kalut0 = Board(false);
        kalut0.EnemyHandCount = 3;
        var kalut1 = Board(false);
        kalut1.EnemyHandCount = 2;
        kalut1.EnemyGrave.Add(Kalut);
        handUse.Observe(kalut0, 7, 1, null, Array.Empty<int>(), 8);
        handUse.Observe(kalut1, 7, 1, null, Array.Empty<int>(), 8);
        check("effect history: an effect from their hand noted (Kalut)", handUse.Entries.Any(e => e.Code == Kalut), All(handUse) + " | " + string.Join(", ", BotTest.Game.AI.Search.EffectHistory.Effects(Kalut)));
        var graveUse = new BotTest.Game.AI.Search.EffectHistory();
        var plague0 = Board(false);
        plague0.EnemyGrave.Add(Plague);
        var plague1 = Board(false);
        plague1.EnemyMonsters.Add(Card(Plague, 0, 0x1));
        graveUse.Observe(plague0, 7, 1, null, Array.Empty<int>(), 4);
        graveUse.Observe(plague1, 7, 1, null, Array.Empty<int>(), 4);
        check("effect history: an effect from their graveyard noted (Plaguespreader)", graveUse.Entries.Any(e => e.Code == Plague), All(graveUse) + " | " + string.Join(", ", BotTest.Game.AI.Search.EffectHistory.Effects(Plague)));
        var onlySent = new BotTest.Game.AI.Search.EffectHistory();
        onlySent.Observe(plague1, 7, 1, null, Array.Empty<int>(), 4);
        onlySent.Observe(plague0, 7, 1, null, Array.Empty<int>(), 4);
        check("effect history: Plaguespreader only sent to the graveyard isn't a use", onlySent.Entries.Count == 0, All(onlySent));
        var several = new BotTest.Game.AI.Search.EffectHistory();
        var two = Board(false);
        two.EnemyMonsters.Add(Card(Gale, 2, 0x1));
        several.Observe(two, 7, 1, null, Array.Empty<int>());
        several.TheirMonsterEffect(Sirocco, 4, new[] { Gale }, 7, 1, 2);
        several.TheirMonsterEffect(Gale, 2, new[] { Sirocco }, 7, 1, 2);
        several.Observe(two, 7, 1, OmegaBotWrapper.Enum.BotState.SelectIdleCmd, Array.Empty<int>());
        check("effect history: two that fit are alternatives of one group", several.Entries.Count == 2 && several.Entries.All(e => e.Chance == 0.5) &&
            several.Entries.Select(e => e.Group).Distinct().Count() == 1, All(several));
        var dealt = Board(false);
        dealt.MidTurnPhase = Ocg.PhaseMain1;
        dealt.Ghosts.AddRange(several.Entries.Select(e => new BotTest.Game.AI.Search.GhostLink(e.Code, e.Description, e.Targets, e.Player, e.Label) { Chance = e.Chance, Group = e.Group }));
        check("effect history: exactly one of the two in every line", Enumerable.Range(0, 200).All(i => dealt.Determinize(new Random(i)).Ghosts.Count == 1), "");
        // Recreated: Sirocco's boost on Gale, noted on their turn 7, gone in our turn 8; a lasting one (Gale's halving is permanent).
        // Relinquished with Cyber Dragon equipped: still equipped, with its ATK, once the duel runs.
        const int CyberDragon = 70095154;
        var absorbed = after.Clone();
        absorbed.RealTurn = 8;
        absorbed.SkipTurns = 7;
        absorbed.MidTurnPhase = Ocg.PhaseMain1;
        absorbed.MidTurnPlayer = 0;
        absorbed.EnemySpells.Add(new(CyberDragon, 0, 0x5, 0, false, (1, 4, 1), new(), new()));
        var absorbedPosition = absorbed.Determinize(new Random(1));
        using (var engine = new PuzzleEngine(BotTest.Game.AI.Search.SearchHost.Cards, BotTest.Game.AI.Search.SearchHost.Scripts, 1))
        using (var host = engine.Load(absorbedPosition.ToLua(DuelHost.PuzzleFlags), out var error))
        {
            if (host != null)
            {
                host.MidTurn = absorbedPosition.BuildMidTurnStart();
                host.NextPrompt(10);
            }
            check("effect history: Relinquished keeps Cyber Dragon and its 2100 ATK", host != null && host.CountIn(1, Ocg.LocSZone) == 1 &&
                host.LuaCheck("assert(Duel.GetFieldCard(1,LOCATION_MZONE,1):GetAttack()==2100)"), error ?? "");
            check("effect history: and the lock with it", host != null && !host.LuaCheck("assert(Duel.IsPlayerCanSpecialSummon(0))"), "");
        }
        // Cold Wave on their turn 6: still on in our turn 7, over in turn 8.
        foreach (int now in new[] { 7, 8 })
        {
            var v = Board(false);
            v.RealTurn = now;
            v.SkipTurns = now - 1;
            v.EnemyGrave.Add(ColdWave);
            v.MidTurnPhase = Ocg.PhaseMain1;
            v.MidTurnPlayer = now == 7 ? 0 : 1;
            v.Ghosts.Add(new(ColdWave, 0, Array.Empty<int>(), 1, "their Cold Wave") { Turn = 6, TurnPlayer = 1 });
            var position = v.Determinize(new Random(1));
            using var engine = new PuzzleEngine(BotTest.Game.AI.Search.SearchHost.Cards, BotTest.Game.AI.Search.SearchHost.Scripts, 1);
            using var host = engine.Load(position.ToLua(DuelHost.PuzzleFlags), out var error);
            string detail = error ?? "";
            bool locked = false;
            if (host != null)
            {
                host.MidTurn = position.BuildMidTurnStart();
                var prompt = host.NextPrompt(now + 2);
                locked = host.LuaCheck("assert(Duel.GetPlayerEffect(0,EFFECT_CANNOT_SSET))");
                detail += $" prompt {prompt?.State}, {string.Join("; ", host.MidTurn!.Problems)}";
                check($"effect history: turn count after the hooks is {now}", host.LuaCheck($"assert(Duel.GetTurnCount()=={now} and _st_h==nil)"), "");
            }
            check($"effect history: Cold Wave of turn 6 {(now == 7 ? "still locks turn 7" : "is over in turn 8")}", host != null && locked == (now == 7), detail);
        }
    }
}
