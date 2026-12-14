using System.Globalization;
using System.Text;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Search
{
    /// <summary>One card of a rebuilt position. Player 0 is always the searching bot.</summary>
    internal sealed class PlacedCard
    {
        public int Code;
        public int Owner;
        public int Controller;
        /// <summary>Engine location (LOCATION_*: 1 deck, 2 hand, 4 monster zone, 8 spell/trap zone, 0x10 GY, 0x20 banished, 0x40 extra).</summary>
        public uint Location;
        public int Sequence;
        /// <summary>Engine position (POS_*: 1 face-up attack, 2 face-down attack, 4 face-up defence, 8 face-down defence).</summary>
        public uint Position;
        public bool KnownDeckTop;
        /// <summary>Already attacked this turn (it can't attack again in the rebuilt turn).</summary>
        public bool Attacked;
        /// <summary>Index (in SearchPosition.Cards) of the monster this card is equipped to, or -1.</summary>
        public int EquippedTo = -1;
        /// <summary>Indexes of the cards this card targets (continuous traps like Call of the Haunted).</summary>
        public List<int> Targets { get; } = new();
        public List<(int Type, int Count)> Counters { get; } = new();
        /// <summary>False for an Extra Deck monster that wasn't properly summoned (it can't be revived or taken by Goyo).</summary>
        public bool Proper = true;
        /// <summary>Ours, arrived or changed this turn (ViewCard.ThisTurn): no position change; a set trap / quick-play can't be activated.</summary>
        public bool ThisTurn;
        /// <summary>Ours: can't attack in the rebuilt turn (its own effect used this turn said so).</summary>
        public bool NoAttack;
        /// <summary>Base ATK / DEF as the real board shows them (-1: unknown), see ViewCard.BaseAttack.</summary>
        public int BaseAttack = -1, BaseDefense = -1;
        /// <summary>Current ATK / DEF as the real board shows them (-1: unknown), see ViewCard.Attack.</summary>
        public int Attack = -1, Defense = -1;
        /// <summary>Theirs by ownership, ours until the End Phase (Brain Control): placed with its real owner and a control effect that
        /// ends with the turn (without one the engine sends it straight home).</summary>
        public bool BorrowedUntilEnd;
        /// <summary>Controlled by a player who doesn't own it (Goyo Guardian's prize, Brain Control): held by a control effect, for
        /// good unless BorrowedUntilEnd.</summary>
        public bool TakenControl;
        /// <summary>Theirs: battled one of ours this turn (ViewCard.Battled).</summary>
        public bool Battled;
        /// <summary>Ours: destroyed in our next End Phase (Jinzo revived by Jinzo - Returner), as the real card's effect does.</summary>
        public bool DestroyAtOwnersEnd;
        /// <summary>Its effects negated while face-up (ViewCard.Negated: Vayu's synchro).</summary>
        public bool Negated;
        /// <summary>Banished when it leaves the field (ViewCard.BanishOnLeave: Plaguespreader Zombie's own revive).</summary>
        public bool BanishOnLeave;
        /// <summary>Special Summoned by a Gladiator Beast effect (ViewCard.GladiatorSummoned): the summon type its own effects check.</summary>
        public bool GladiatorSummoned;
        /// <summary>End Phases (counting this turn's) until its battle position may change again (0: free): Lyla's lock (ViewCard.PositionLockEnds).</summary>
        public int PositionLockEndPhases;
        /// <summary>Ours: the effects (bit = description index, id*16+index) already used this turn (ViewCard.UsedEffectMask): their count limits start spent.</summary>
        public int UsedEffectMask;
        /// <summary>Theirs: its once-per-turn ignition effect starts spent (ViewCard.IgnitionUsed).</summary>
        public bool IgnitionUsed;
        /// <summary>A face-up Future Fusion's turn counter and picked Fusion Monster (ViewCard.FutureFusionCounter), for its rebuild hook.</summary>
        public int FutureFusionCounter = -1, FutureFusionCode;
    }

    /// <summary>
    /// A complete position (the bot's view plus sampled hidden cards) as a puzzle script for the rules engine. The engine
    /// starts it at turn 1 of player 0 (us), Main Phase 1. What a puzzle can't carry is approximated: an already used
    /// Normal Summon, monsters that already attacked and a Battle Phase already behind us are blocked by effects that
    /// last until the End Phase.
    /// </summary>
    internal sealed class SearchPosition
    {
        public const uint LocDeck = 0x01, LocHand = 0x02, LocMZone = 0x04, LocSZone = 0x08, LocGrave = 0x10,
            LocRemoved = 0x20, LocExtra = 0x40;
        public const uint PosFaceUpAttack = 0x1, PosFaceDownAttack = 0x2, PosFaceUpDefense = 0x4, PosFaceDownDefense = 0x8,
            PosFaceUp = 0x5, PosFaceDown = 0xa;


        internal static readonly string BlindRevealSetup = $$"""

            local blank={{SearchView.InertCard}}
            local restrictions={EFFECT_CANNOT_SUMMON,EFFECT_CANNOT_FLIP_SUMMON,EFFECT_CANNOT_SPECIAL_SUMMON,
                                EFFECT_CANNOT_MSET,EFFECT_CANNOT_SSET}
            local get_top=Duel.GetDecktopGroup
            function _st_blank_card(c)
                if _st_known_deck[c] or _st_blanks[c] then return end
                c:Recreate(blank,nil,nil,0,nil,nil,nil,nil,nil,nil,nil,nil,true)
                _st_blanks[c]=true
                for _,code in ipairs(restrictions) do
                    local e=Effect.CreateEffect(c)
                    e:SetType(EFFECT_TYPE_SINGLE)
                    e:SetProperty(EFFECT_FLAG_CANNOT_DISABLE|EFFECT_FLAG_UNCOPYABLE)
                    e:SetCode(code)
                    e:SetValue(1)
                    c:RegisterEffect(e,true)
                end
            end
            function _st_blank_top(p,n)
                if _st_hide_new and p==0 and n>0 then
                    for c in aux.Next(get_top(p,n)) do _st_blank_card(c) end
                end
            end
            local discard_deck=Duel.DiscardDeck
            Duel.DiscardDeck=function(p,n,r)
                if _st_hide_new and p==0 and Duel.IsPlayerCanDiscardDeck(p,0) then _st_blank_top(p,n) end
                return discard_deck(p,n,r)
            end
            Duel.GetDecktopGroup=function(p,n)
                local g=get_top(p,n)
                if _st_hide_new and p==0 then _st_blind_groups[g]=true end
                return g
            end
            for _,name in ipairs({"SendtoGrave","Remove","SendtoHand"}) do
                local move=Duel[name]
                Duel[name]=function(g,...)
                    if _st_hide_new and _st_blind_groups[g] then
                        for c in aux.Next(g) do
                            if c:IsLocation(LOCATION_DECK) and c:IsControler(0) then _st_blank_card(c) end
                        end
                        _st_blind_groups[g]=nil
                    end
                    return move(g,...)
                end
            end
            local shuffle_deck=Duel.ShuffleDeck
            Duel.ShuffleDeck=function(p,...)
                if p==0 then _st_known_deck={} end
                return shuffle_deck(p,...)
            end

            """;

        /// <summary>
        /// The rebuilt turn's engine hooks (GetTurnID, RandomSelect, Draw, GetBattledGroupCount), loaded
        /// once per engine duel with the search's setup (PuzzleEngine) instead of in every position. Each position
        /// sets the tables they read (_st_turn, _st_cards, _st_draws, _st_random, _st_battled): see ToLua.
        /// </summary>
        internal const string RebuildHooksSetup =
            // GetTurnID: cards that got where they are this turn read as the rebuilt turn's (_st_cards).
            "if not _st_orig then _st_orig=Card.GetTurnID Card.GetTurnID=function(c) if _st_cards and _st_cards[c] and Duel.GetTurnCount()==_st_turn then return _st_turn end return _st_orig(c) end end\n" +
            // RandomSelect: a replay's real random picks first (_st_random).
            "if not _st_rs then _st_rs=Group.RandomSelect Group.RandomSelect=function(g,p,n,...) " +
            "if _st_random and #_st_random>0 and Duel.GetTurnCount()==_st_turn then local out=Group.CreateGroup() " +
            "for i=1,#_st_random do if out:GetCount()<n then local tc=g:Filter(function(c) return c:IsCode(_st_random[i]) and not out:IsContains(c) end,nil):GetFirst() " +
            "if tc then out:AddCard(tc) _st_random[i]=0 end end end " +
            "if out:GetCount()==n then return out end end return _st_rs(g,p,n,...) end end\n" +
            // Draw: a replay's draws go on top first (_st_draws); cards no longer in the deck (a search took them first) are dropped, so they
            // don't hold up the cards behind them; then our unseen draws are blanked (_st_blank_top, BlindRevealSetup).
            "if not _st_draw then _st_draw=Duel.Draw Duel.Draw=function(p,n,r) " +
            "local draws=p==0 and _st_draws or p==1 and _st_their_draws " +
            "if draws and #draws>0 and Duel.GetTurnCount()==_st_turn then " +
            "for i=#draws,1,-1 do if not Duel.IsExistingMatchingCard(Card.IsCode,p,LOCATION_DECK,0,1,nil,draws[i]) then table.remove(draws,i) end end " +
            // Two copies of one card drawn together (Pot of Greed drawing 2 Bottomless): each draw takes a copy not yet moved on top.
            "local k=math.min(n,#draws) local moved=Group.CreateGroup() for i=k,1,-1 do " +
            "local tc=Duel.GetMatchingGroup(function(c) return c:IsCode(draws[i]) and not moved:IsContains(c) end,p,LOCATION_DECK,0,nil):GetFirst() " +
            "if tc then Duel.MoveSequence(tc,0) moved:AddCard(tc) end end for i=1,k do table.remove(draws,1) end end " +
            "if _st_hide_new and p==0 and Duel.IsPlayerCanDraw(p,n) then _st_blank_top(p,n) end " +
            "return _st_draw(p,n,r) end end\n" +
            // DiscardDeck: a replay's mills go on top first (_st_mills, theirs _st_their_mills), as the draws do. (Theirs too: a search
            // of their deck before the mill shuffles it, 2026-12-10: Super-Nimble Mega Hamster into Ryko.)
            "if not _st_dd then _st_dd=Duel.DiscardDeck Duel.DiscardDeck=function(p,n,r) " +
            "local mills=p==0 and _st_mills or p==1 and _st_their_mills " +
            "if mills and #mills>0 and Duel.GetTurnCount()==_st_turn then " +
            "for i=#mills,1,-1 do if not Duel.IsExistingMatchingCard(Card.IsCode,p,LOCATION_DECK,0,1,nil,mills[i]) then table.remove(mills,i) end end " +
            "local k=math.min(n,#mills) local moved=Group.CreateGroup() for i=k,1,-1 do " +
            "local tc=Duel.GetMatchingGroup(function(c) return c:IsCode(mills[i]) and not moved:IsContains(c) end,p,LOCATION_DECK,0,nil):GetFirst() " +
            "if tc then Duel.MoveSequence(tc,0) moved:AddCard(tc) end end for i=1,k do table.remove(mills,1) end end " +
            "return _st_dd(p,n,r) end end\n" +
            // GetBattledGroupCount: our monsters that attacked this turn battled (_st_battled).
            "if not _st_bgc then _st_bgc=Card.GetBattledGroupCount Card.GetBattledGroupCount=function(c) local n=_st_bgc(c) " +
            "if n==0 and _st_battled and _st_battled[c] and Duel.GetTurnCount()==_st_turn then return 1 end return n end end\n";

        public int[] LifePoints { get; } = { 8000, 8000 };
        public List<PlacedCard> Cards { get; } = new(100); // two decks and extra decks
        public bool NormalSummonUsed { get; set; }
        /// <summary>The Battle Phase is behind us (deciding in Main Phase 2): no Battle Phase in the rebuilt turn.</summary>
        public bool BattlePhaseDone { get; set; }

        /// <summary>Cards a replay must draw, in order (DeckBotBrain.MidChain): each draw effect of ours in the rebuilt turn first moves the
        /// next of these to the top of the deck, so a shuffle before the draw (Pot of Avarice) still draws what the real game drew.</summary>
        public List<int> ForcedDraws { get; } = new();

        /// <summary>Cards a replay must mill, in order: moved to the top before each of our mills in the rebuilt turn (a search before
        /// it shuffles the deck, so the order dealt at the start doesn't last).</summary>
        public List<int> ForcedMills { get; } = new();
        /// <summary>The same for their mills.</summary>
        public List<int> EnemyForcedMills { get; } = new();

        /// <summary>The same for their draw effects, where their whole hand is known (a return to the deck shuffles it between: Trap
        /// Dustshoot, then their Pot of Greed).</summary>
        public List<int> EnemyForcedDraws { get; } = new();

        /// <summary>Cards a random pick takes first when they're among its choices (a replay's real random outcomes: Thestalos's discard).</summary>
        public List<int> RandomPicks { get; } = new();

        /// <summary>
        /// Turns the engine skips before play starts (EFFECT_SKIP_TURN: a skipped turn only runs its resets), for a replay from the start
        /// of a real turn (TurnReplay): 1 = their turn 2 is the rebuilt turn (with its draw), 2 = our turn 3 is (with its draw; turn 1
        /// never draws). 0 = the rebuilt turn is turn 1, ours, as for every search from our own main / battle decisions.
        /// </summary>
        public bool ColdWaveActive { get; set; }
        public int SkipTurns { get; set; }

        /// <summary>Our monster zone whose monster alone may attack in the rebuilt turn (-1: none): Sirocco's restriction (SearchView.OnlyAttackerZone).</summary>
        public int OnlyAttackerZone { get; set; } = -1;

        /// <summary>The engine turn the line's real turn is played on.</summary>
        public int RebuiltTurn => StartTurn > 0 ? StartTurn : 1 + SkipTurns;

        /// <summary>Built at the decision (SearchView.MidTurnPhase): the engine phase the duel starts in (open), 0 = the old start.</summary>
        public uint MidTurnPhase { get; set; }
        public int MidTurnPlayer { get; set; }
        /// <summary>A mid-turn start's engine turn (no turns skipped to reach it).</summary>
        public int StartTurn { get; set; }
        /// <summary>A mid-turn start: the turn player's Normal Summon is used (passed to the engine's StartAt).</summary>
        public bool TurnPlayerNormalSummonUsed { get; set; }
        public List<GhostLink> Ghosts { get; } = new();
        /// <summary>SearchView.History / RealTurn.</summary>
        public List<PastEffect> History { get; } = new();
        public int RealTurn { get; set; } = 1;
        /// <summary>SearchView.Forbidden.</summary>
        public List<string> Forbidden { get; } = new();
        /// <summary>SearchView.Allowed.</summary>
        public List<string> Allowed { get; } = new();
        private bool MidTurn => MidTurnPhase != 0;

        // Future Fusion's old text (materials sent on activation) is scripted under Omega's own id. The card is named by its official
        // id wherever it is only known (their peeked hand, a deck list), and played the errata text from there.
        private const int FutureFusion = 77565204, FutureFusionPreErrata = FutureFusion + 20;

        public PlacedCard Add(int code, int controller, uint location, int sequence, uint position, int? owner = null)
        {
            if (code == FutureFusion)
            {
                SearchHost.Register(new[] { FutureFusionPreErrata });
                if (SearchHost.Knows(FutureFusionPreErrata))
                    code = FutureFusionPreErrata;
            }
            var card = new PlacedCard
            {
                Code = code, Owner = owner ?? controller, Controller = controller, Location = location,
                Sequence = sequence, Position = position,
            };
            Cards.Add(card);
            return card;
        }

        public string ToLua(ulong flags, bool ownDeckFirst = false, StringBuilder? buffer = null)
        {
            var lua = buffer ?? new StringBuilder(8192);
            lua.Clear();
            string N(ulong v) => v.ToString(CultureInfo.InvariantCulture);
            lua.Append("Debug.ReloadFieldBegin(").Append(N(flags)).Append(")\n");
            for (int p = 0; p < 2; p++)
                lua.Append("Debug.SetPlayerInfo(").Append(p).Append(',').Append(Math.Max(1, LifePoints[p])).Append(",0,1)\n");
            lua.Append("local c={}\n");
            // All the cards in one text (Debug.AddCards): the engine compiled a script line per card, 40% of loading a position.
            bool quick = DuelSim.Engine.OcgDuel.SupportsQuickReads;
            if (quick)
                lua.Append("Debug.AddCards(c,'");
            bool IsOwnDeck(int i) => Cards[i] is { Controller: 0, Location: LocDeck };
            if (ownDeckFirst)
                for (int i = 0; i < Cards.Count; i++)
                    if (IsOwnDeck(i))
                        AddCard(i);
            for (int i = 0; i < Cards.Count; i++)
                if (!ownDeckFirst || !IsOwnDeck(i))
                    AddCard(i);
            if (quick)
                lua.Append("')\n");

            void AddCard(int i)
            {
                var card = Cards[i];
                bool proc = card.Proper && card.Location is LocMZone or LocGrave or LocRemoved or LocSZone;
                if (quick)
                {
                    lua.Append(i + 1).Append(' ').Append(card.Code).Append(' ').Append(card.Owner).Append(' ').Append(card.Controller).Append(' ')
                        .Append(card.Location).Append(' ').Append(card.Sequence).Append(' ').Append(card.Position).Append(proc ? " 1 " : " 0 ");
                    return;
                }
                lua.Append("c[").Append(i + 1).Append("]=Debug.AddCard(").Append(card.Code).Append(',').Append(card.Owner).Append(',')
                    .Append(card.Controller).Append(',').Append(card.Location).Append(',').Append(card.Sequence).Append(',')
                    .Append(card.Position).Append(',').Append(proc ? "true" : "false").Append(")\n");
            }
            for (int i = 0; i < Cards.Count; i++)
            {
                var card = Cards[i];
                if (card.EquippedTo >= 0)
                    lua.Append("if c[").Append(i + 1).Append("] and c[").Append(card.EquippedTo + 1).Append("] then Debug.PreEquip(c[")
                        .Append(i + 1).Append("],c[").Append(card.EquippedTo + 1).Append("]) ")
                        // A monster equipped is an Equip Spell, as the engine's own equip makes it (operations.cpp
                        // equip: EFFECT_CHANGE_TYPE); PreEquip doesn't, so a rebuilt union stayed a monster card
                        // and Heavy Storm passed it by.
                        .Append("if c[").Append(i + 1).Append("]:IsOriginalType(TYPE_MONSTER) then local te=Effect.CreateEffect(c[").Append(i + 1)
                        .Append("]) te:SetType(EFFECT_TYPE_SINGLE) te:SetCode(EFFECT_CHANGE_TYPE) te:SetProperty(EFFECT_FLAG_CANNOT_DISABLE) ")
                        .Append("te:SetValue(TYPE_EQUIP+TYPE_SPELL+(c[").Append(i + 1).Append("]:IsOriginalType(TYPE_UNION) and TYPE_UNION or 0)) ")
                        .Append("te:SetReset(RESET_EVENT+RESETS_STANDARD) c[").Append(i + 1).Append("]:RegisterEffect(te) end ")
                        // A union equipped by its own effect also gets its union state (equip limit + union
                        // status); a bare PreEquip leaves an equip the engine destroys at once as illegal. With the
                        // state, unequipping it is on offer too.
                        .Append("if c[").Append(i + 1).Append("]:IsHasEffect(EFFECT_UNION_LIMIT) then aux.SetUnionState(c[")
                        .Append(i + 1).Append("]) end end\n");
                // A monster its holder's effect took as an equip (Relinquished): the holder's own script (aux.AddEREquipLimit, 89785779) sets
                // what its equip sets: the equip limit (else the engine destroys it at once), its flag (the holder's ATK reads it), the rest.
                if (card.EquippedTo >= 0)
                    lua.Append($"do local ec,h=c[{i + 1}],c[{card.EquippedTo + 1}] if ec and h and ec:IsOriginalType(TYPE_MONSTER) and not ec:IsHasEffect(EFFECT_UNION_LIMIT) then ")
                        .Append("local te=h:GetCardEffect(89785779) if te and te:GetOperation() then local eq=Duel.Equip Duel.Equip=function() return true end ")
                        .Append($"pcall(function() te:GetOperation()(h,te:GetLabelObject(),{Cards[card.EquippedTo].Controller},ec) end) Duel.Equip=eq end end end\n");
                if (card.EquippedTo >= 0 && SearchHost.Is(card.Code, DarkNecrofear))
                    lua.Append($"if c[{i + 1}] and c[{card.EquippedTo + 1}] then local t=c[{card.EquippedTo + 1}] ")
                        .Append($"local e=Effect.CreateEffect(c[{i + 1}]) e:SetType(EFFECT_TYPE_SINGLE) e:SetCode(EFFECT_EQUIP_LIMIT) ")
                        .Append("e:SetProperty(EFFECT_FLAG_CANNOT_DISABLE) e:SetValue(function(_,tc) return tc==t end) ")
                        .Append($"e:SetReset(RESET_EVENT+RESETS_STANDARD) c[{i + 1}]:RegisterEffect(e) end\n");
                foreach (int target in card.Targets)
                    lua.Append("if c[").Append(i + 1).Append("] and c[").Append(target + 1).Append("] then Debug.PreSetTarget(c[")
                        .Append(i + 1).Append("],c[").Append(target + 1).Append("]) end\n");
                foreach (var (type, count) in card.Counters)
                    lua.Append("if c[").Append(i + 1).Append("] then Debug.PreAddCounter(c[").Append(i + 1).Append("],")
                        .Append(type).Append(',').Append(count).Append(") end\n");
            }
            lua.Append("Debug.ReloadFieldEnd()\n");
            // A face-up Future Fusion waiting to summon: its script's rebuild hook restores the turn counter and the picked Fusion Monster
            // its activation set up (DuelSim/scripts/pre-errata/c77565224.lua: s.rebuild).
            for (int i = 0; i < Cards.Count; i++)
                if (Cards[i].FutureFusionCounter >= 0 && Cards[i].FutureFusionCode > 0 && Cards[i].Location == LocSZone)
                    lua.Append($"if c[{i + 1}] then local fs=_G[\"c\"..c[{i + 1}]:GetOriginalCode()] if fs and fs.rebuild then ")
                        .Append($"fs.rebuild(c[{i + 1}],{Cards[i].FutureFusionCounter},{Cards[i].FutureFusionCode}) end end\n");
            lua.Append("_st_hide_new=false _st_known_deck={} _st_blanks={} _st_blind_groups=setmetatable({},{__mode='k'})\n");
            for (int i = 0; i < Cards.Count; i++)
                if (Cards[i].KnownDeckTop)
                    lua.Append("if c[").Append(i + 1).Append("] then _st_known_deck[c[").Append(i + 1).Append("]]=true end\n");
                else if (Cards[i] is { Controller: 0, Location: LocHand, Code: SearchView.InertCard })
                    lua.Append("if c[").Append(i + 1).Append("] then _st_blank_card(c[").Append(i + 1).Append("]) end\n");
            // The engine's normal turn draw does not call the Lua Duel.Draw wrapper.
            lua.Append("do local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD|EFFECT_TYPE_CONTINUOUS) e:SetCode(EVENT_DRAW) ")
                .Append("e:SetOperation(function(e,tp,eg,ep) if _st_hide_new and ep==0 and eg then for c in aux.Next(eg) do _st_blank_card(c) end end end) ")
                .Append("Duel.RegisterEffect(e,0) end\n");
            // Monsters controlled by the player who doesn't own them: a control effect keeps them where they are
            // (without one the engine sends a card home to its owner). Borrowed ones (C1) go back at the End Phase,
            // as the card's own effect does it; taken ones (Goyo Guardian) stay.
            for (int i = 0; i < Cards.Count; i++)
                if (Cards[i].TakenControl || Cards[i].BorrowedUntilEnd)
                    lua.Append($"if c[{i + 1}] then local e=Effect.CreateEffect(c[{i + 1}]) e:SetType(EFFECT_TYPE_SINGLE) e:SetCode(EFFECT_SET_CONTROL) ")
                        .Append($"e:SetValue({Cards[i].Controller}) e:SetReset(RESET_EVENT+RESETS_STANDARD{(Cards[i].BorrowedUntilEnd ? "+RESET_PHASE+PHASE_END" : "")}) ")
                        .Append($"c[{i + 1}]:RegisterEffect(e) end\n");
            // Temporary monsters keep their fate: a Jinzo revived by Jinzo - Returner is destroyed in its
            // controller's End Phase (Returner's own delayed effect, which a rebuilt card lacks), and our Darius
            // shuffles the monster it revived (its card target) back into the deck when it leaves the field
            // (Darius' own leave-field handler, registered when it revived and lost in a rebuild).
            for (int i = 0; i < Cards.Count; i++)
            {
                string c = $"c[{i + 1}]";
                // A position lock that outlives the rebuild (Lyla's "cannot change its battle position until the end of your next turn"): counted in
                // End Phases, the skipped turns' ones included (their resets fire too).
                if (Cards[i].PositionLockEndPhases > 0 && Cards[i].Location == LocMZone)
                    // A field effect on its field id: the card's own single effect didn't hold in the rebuild.
                    lua.Append($"if {c} then local fid={c}:GetFieldID() local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD) e:SetCode(EFFECT_CANNOT_CHANGE_POSITION) ")
                        .Append("e:SetTargetRange(LOCATION_MZONE,LOCATION_MZONE) e:SetTarget(function(e,tc) return tc:GetFieldID()==fid end) ")
                        .Append($"e:SetReset(RESET_PHASE+PHASE_END,{Cards[i].PositionLockEndPhases + SkipTurns}) Duel.RegisterEffect(e,0) end\n");
                // Once-per-turn effects already used in the real turn: a rebuilt card's count limits start fresh,
                // so the lines offered Card Trooper's mill a second time. The used effects only, by description
                // index (not the whole card: Gearframe's summon trigger used leaves its equip free), each with a
                // count limit left, for the rebuilt turn only. Spent at the start of the rebuilt turn's Draw Phase:
                // the engine recharges every count limit as a turn begins, so spending them while the position
                // loads did nothing.
                if (Cards[i].IgnitionUsed && MidTurn && Cards[i].Location is LocMZone or LocSZone)
                    lua.Append($"if {c} then for _,e in ipairs({{{c}:GetOwnEffects()}}) do if e:IsHasType(EFFECT_TYPE_IGNITION) and e:GetCountLimit()>0 then ")
                        .Append($"e:UseCountLimit({Cards[i].Controller}) end end end\n");
                // Built at the decision: no turn begins (StartAt enters inside it), so nothing recharges them: spent at once.
                if (Cards[i].UsedEffectMask != 0 && Cards[i].Location is LocMZone or LocSZone && MidTurn)
                    lua.Append($"if {c} then for _,e in ipairs({{{c}:GetOwnEffects()}}) do local d=e:GetDescription() ")
                        .Append($"if d>=16 and (({Cards[i].UsedEffectMask}>>(d&15))&1)==1 and e:GetCountLimit()>0 then e:UseCountLimit({Cards[i].Controller}) end end end\n");
                else if (Cards[i].UsedEffectMask != 0 && Cards[i].Location is LocMZone or LocSZone)
                    lua.Append($"if {c} then local tc={c} local g=Effect.GlobalEffect() g:SetType(EFFECT_TYPE_FIELD|EFFECT_TYPE_CONTINUOUS) g:SetCode(EVENT_PHASE_START+PHASE_DRAW) ")
                        .Append("g:SetOperation(function() if Duel.GetTurnCount()~=_st_turn then return end ")
                        .Append("for _,e in ipairs({tc:GetOwnEffects()}) do local d=e:GetDescription() ")
                        .Append($"if d>=16 and (({Cards[i].UsedEffectMask}>>(d&15))&1)==1 and e:GetCountLimit()>0 then e:UseCountLimit({Cards[i].Controller}) end end end) ")
                        .Append("Duel.RegisterEffect(g,0) end\n");
                // A negated card keeps its effects negated in the rebuild (Vayu's synchro, a Junk Synchron's revive, a negated face-up spell/trap).
                if (Cards[i].Negated && Cards[i].Location is LocMZone or LocSZone)
                    lua.Append($"if {c} then {c}:NegateEffects({c}) end\n");
                // A Gladiator Beast a Gladiator Beast effect summoned: that summon type (aux.gbspcon: SUMMON_TYPE_SPECIAL+100..149; a tag-out
                // summons with 106), which its tag-out / Secutor's two / Laquari's ATK need. A rebuilt card has none.
                if (Cards[i].GladiatorSummoned && Cards[i].Location == LocMZone)
                    lua.Append($"if {c} then Debug.PreSummon({c},SUMMON_TYPE_SPECIAL+106,LOCATION_DECK) end\n");
                // A Plaguespreader its own effect revived is banished when it leaves the field (its revive's redirect, lost in a rebuild).
                if (Cards[i].BanishOnLeave && Cards[i].Location == LocMZone)
                    lua.Append($"if {c} then local e=Effect.CreateEffect({c}) e:SetType(EFFECT_TYPE_SINGLE) e:SetCode(EFFECT_LEAVE_FIELD_REDIRECT) ")
                        .Append($"e:SetProperty(EFFECT_FLAG_CANNOT_DISABLE+EFFECT_FLAG_CLIENT_HINT) e:SetReset(RESET_EVENT|RESETS_REDIRECT) ")
                        .Append($"e:SetValue(LOCATION_REMOVED) {c}:RegisterEffect(e) end\n");
                if (Cards[i].DestroyAtOwnersEnd && Cards[i].Location == LocMZone)
                    lua.Append($"if {c} then local e=Effect.CreateEffect({c}) e:SetType(EFFECT_TYPE_FIELD+EFFECT_TYPE_CONTINUOUS) e:SetRange(LOCATION_MZONE) ")
                        .Append($"e:SetCode(EVENT_PHASE+PHASE_END) e:SetCountLimit(1) e:SetCondition(function(e) return Duel.IsTurnPlayer(e:GetHandler():GetControler()) end) ")
                        .Append($"e:SetOperation(function(e) Duel.Destroy(e:GetHandler(),REASON_EFFECT) end) e:SetReset(RESET_EVENT+RESETS_STANDARD) {c}:RegisterEffect(e) end\n");
                if (Cards[i].Location == LocMZone && Cards[i].Targets.Count > 0 && (Cards[i].Code == GladiatorBeastDarius || SearchHost.CanonicalId(Cards[i].Code) == GladiatorBeastDarius))
                    lua.Append($"if {c} and c{GladiatorBeastDarius} and c{GladiatorBeastDarius}.regop then local e=Effect.CreateEffect({c}) e:SetType(EFFECT_TYPE_SINGLE+EFFECT_TYPE_CONTINUOUS) ")
                        .Append($"e:SetCode(EVENT_LEAVE_FIELD_P) e:SetOperation(c{GladiatorBeastDarius}.regop) e:SetReset(RESET_EVENT+RESETS_STANDARD) {c}:RegisterEffect(e) end\n");
            }
            if (ColdWaveActive)
                lua.Append("do local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD) e:SetProperty(EFFECT_FLAG_PLAYER_TARGET) ")
                    .Append("e:SetTargetRange(1,1) e:SetCode(EFFECT_CANNOT_ACTIVATE) e:SetValue(function(e,re) return re:IsSpellTrapEffect() end) ")
                    .Append($"e:SetReset(RESET_PHASE|PHASE_END,{SkipTurns + 1}) Duel.RegisterEffect(e,0) ")
                    .Append("local s=e:Clone() s:SetCode(EFFECT_CANNOT_SSET) s:SetValue(aux.TRUE) Duel.RegisterEffect(s,0) end\n");
            // Sirocco the Dawn's restriction this turn: our other monsters, those summoned later too, can't attack (its own field effect, by the
            // target's field id, reset at the End Phase; the skipped turns' End Phases count).
            int onlyAttacker = OnlyAttackerZone < 0 ? -1 : Cards.FindIndex(x => x.Controller == 0 && x.Location == LocMZone && x.Sequence == OnlyAttackerZone);
            if (onlyAttacker >= 0)
                lua.Append($"do local tc=c[{onlyAttacker + 1}] if tc then local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD) e:SetCode(EFFECT_CANNOT_ATTACK) ")
                    .Append("e:SetProperty(EFFECT_FLAG_OATH) e:SetTargetRange(LOCATION_MZONE,0) local fid=tc:GetFieldID() e:SetTarget(function(e,c) return c:GetFieldID()~=fid end) ")
                    .Append($"e:SetReset(RESET_PHASE+PHASE_END,{1 + SkipTurns}) Duel.RegisterEffect(e,0) end end\n");
            // The stand-in for unknown cards (SearchView.InertCard, Bubble Blaster) must never do anything: no copy can be activated (a safety
            // net: one Zombie TeleDAD list plays Bubbleman; the old stand-in, Jar Robber, answered the Pot of Greed every deck plays now).
            lua.Append("do local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD) e:SetProperty(EFFECT_FLAG_PLAYER_TARGET) e:SetCode(EFFECT_CANNOT_ACTIVATE) ")
                .Append("e:SetTargetRange(1,1) e:SetValue(function(e,re,tp) return re:GetHandler():IsCode(").Append(SearchView.InertCard).Append(",").Append(SearchView.HarmlessSetCard).Append(") end) Duel.RegisterEffect(e,0) end\n");
            // The rebuilt turn (1, or later after skipped turns: SkipTurns): the hacks below hold only while the line is in it.
            lua.Append("_st_turn=").Append(RebuiltTurn).Append('\n');
            // Skipped turns: player 0's turn 1, and with 2 also player 1's turn 2 (reset at each skipped turn's End: count 2 outlives turn 1).
            for (int p = 0; p < Math.Min(2, SkipTurns); p++)
                lua.Append("do local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD) e:SetProperty(EFFECT_FLAG_PLAYER_TARGET) e:SetCode(EFFECT_SKIP_TURN) ")
                    .Append("e:SetTargetRange(1,0) e:SetReset(RESET_PHASE+PHASE_END,").Append(p + 1).Append(") Duel.RegisterEffect(e,").Append(p).Append(") end\n");
            // Cards that got where they are this turn (summoned, set, sent to the graveyard, banished): a rebuilt
            // card has no turn id, so "except the turn it was sent to the GY" (aux.exccon: Skill Successor) and
            // "the turn it was summoned" checks read it as an old card. GetTurnID answers the rebuilt turn for them
            // while the line is in that turn; the engine's own id once it moves on. (The hooks that read these
            // tables are loaded once per engine: RebuildHooksSetup.)
            lua.Append("_st_cards={}\n");
            // A replay's draws: before each of our draw effects in the rebuilt turn, the card the real game drew
            // goes to the top of the deck (a shuffle first, as Pot of Avarice does, would otherwise draw at
            // random). Only these cards, once each. By official id.
            static int Official(int code) => SearchHost.CanonicalId(code) is > 0 and var official ? official : code;
            lua.Append("_st_draws={").Append(string.Join(",", ForcedDraws.Select(Official))).Append("}\n");
            lua.Append("_st_mills={").Append(string.Join(",", ForcedMills.Select(Official))).Append("}\n");
            lua.Append("_st_their_mills={").Append(string.Join(",", EnemyForcedMills.Select(Official))).Append("}\n");
            lua.Append("_st_their_draws={").Append(string.Join(",", EnemyForcedDraws.Select(Official))).Append("}\n");
            // A replay's random picks: the cards that really went, first.
            lua.Append("_st_random={").Append(string.Join(",", RandomPicks.Select(Official))).Append("}\n");
            // Our monsters that attacked this turn battled: a Gladiator Beast's tag-out checks
            // GetBattledGroupCount() > 0, which a rebuilt card reads as 0.
            lua.Append("_st_battled={}\n");
            // A Gladiator Beast summoned by a Gladiator's effect carries its own flag (Laquari: 2100 ATK); the
            // rebuilt one doesn't, so its base stats come out wrong. Restored when the real base ATK / DEF differ
            // from the rebuilt card's.
            for (int i = 0; i < Cards.Count; i++)
            {
                var card = Cards[i];
                if (card.Location != LocMZone || card.BaseAttack < 0 && card.BaseDefense < 0)
                    continue;
                string c = $"c[{i + 1}]";
                string differs = (card.BaseAttack >= 0 ? $"{c}:GetBaseAttack()~={card.BaseAttack}" : "false") + " or " +
                                 (card.BaseDefense >= 0 ? $"{c}:GetBaseDefense()~={card.BaseDefense}" : "false");
                lua.Append($"if {c} and {c}:IsFaceup() and {c}:IsSetCard(SET_GLADIATOR) and ({differs}) then ")
                    .Append($"{c}:RegisterFlagEffect({c}:GetOriginalCode(),RESET_EVENT+RESETS_STANDARD,0,1) end\n");
                // A token's stats come from the effect that made it (Gorz's Emissary of Darkness Token: the damage
                // taken); the rebuilt one is 0/0. Set them as they are.
                foreach (var (value, code) in new[] { (card.BaseAttack, "EFFECT_SET_BASE_ATTACK"), (card.BaseDefense, "EFFECT_SET_BASE_DEFENSE") })
                    if (value >= 0)
                        lua.Append($"if {c} and {c}:IsType(TYPE_TOKEN) then local e=Effect.CreateEffect({c}) e:SetType(EFFECT_TYPE_SINGLE) ")
                            .Append($"e:SetCode({code}) e:SetValue({value}) e:SetReset(RESET_EVENT+RESETS_STANDARD) {c}:RegisterEffect(e) end\n");
            }
            for (int i = 0; i < Cards.Count; i++)
                if ((Cards[i].Attacked || Cards[i].Battled) && Cards[i].Location == LocMZone)
                    lua.Append("if c[").Append(i + 1).Append("] then _st_battled[c[").Append(i + 1).Append("]]=true end\n");
            for (int i = 0; i < Cards.Count; i++)
                if (Cards[i].ThisTurn)
                    lua.Append("if c[").Append(i + 1).Append("] then _st_cards[c[").Append(i + 1).Append("]]=true end\n");

            // What the puzzle can't carry over from the real turn.
            const string untilEnd = "RESET_PHASE+PHASE_END";
            // The reset count: the skipped turns' End Phases come first, as the Lyla lock and Sirocco's restriction
            // count them.
            string untilCount = $",{1 + SkipTurns}";
            void PlayerBlock(string code) =>
                lua.Append("do local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD) e:SetProperty(EFFECT_FLAG_PLAYER_TARGET) ")
                    .Append("e:SetCode(").Append(code).Append(") e:SetTargetRange(1,0) e:SetReset(").Append(untilEnd).Append(untilCount)
                    .Append(") Duel.RegisterEffect(e,0) end\n");
            // Spend the ordinary Normal Summon without blocking effects that grant another one, such as Swap Frog.
            // (Built at the decision: the engine's StartAt takes the Normal Summons used instead.)
            if (NormalSummonUsed && !MidTurn)
                lua.Append("do local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD|EFFECT_TYPE_CONTINUOUS) ")
                    .Append("e:SetCode(EVENT_PHASE_START+PHASE_DRAW) e:SetOperation(function(e) ")
                    .Append("if Duel.GetTurnCount()==_st_turn then Duel.IncreaseSummonedCount() e:Reset() end end) Duel.RegisterEffect(e,0) end\n");
            if (BattlePhaseDone)
                PlayerBlock("EFFECT_CANNOT_BP");
            foreach (string key in Forbidden)
                Forbid(key);
            // A move the real game doesn't offer (the rebuilt board did), out for the rest of the turn.
            void Forbid(string key)
            {
                if (key == "battle" || key == "main2")
                {
                    PlayerBlock(key == "battle" ? "EFFECT_CANNOT_BP" : "EFFECT_CANNOT_M2");
                    return;
                }
                int id = SearchActions.KeyCardId(key);
                if (id <= 0)
                    return;
                id = SearchHost.CanonicalId(id) is > 0 and var official ? official : id;
                void PlayerBan(string code, string target) =>
                    lua.Append("do local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD) e:SetProperty(EFFECT_FLAG_PLAYER_TARGET) e:SetCode(").Append(code)
                        .Append(") e:SetTargetRange(1,0) ").Append(target).Append(" e:SetReset(").Append(untilEnd).Append(untilCount).Append(") Duel.RegisterEffect(e,0) end\n");
                void FieldBan(string code) =>
                    lua.Append("do local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD) e:SetCode(").Append(code)
                        .Append($") e:SetTargetRange(LOCATION_MZONE,0) e:SetTarget(function(e,c) return c:IsCode({id}) end) e:SetReset(").Append(untilEnd).Append(untilCount)
                        .Append(") Duel.RegisterEffect(e,0) end\n");
                string card = $"e:SetTarget(function(e,c) return c:IsCode({id}) end)";
                if (key.StartsWith("attack:", StringComparison.Ordinal))
                    FieldBan("EFFECT_CANNOT_ATTACK");
                else if (key.StartsWith("0:", StringComparison.Ordinal))
                    PlayerBan("EFFECT_CANNOT_SUMMON", card);
                else if (key.StartsWith("1:", StringComparison.Ordinal))
                    PlayerBan("EFFECT_CANNOT_SPECIAL_SUMMON", $"e:SetTarget(function(e,c,sump,sumtype,sumpos,tp,se) return c:IsCode({id}) and se and se:GetCode()==EFFECT_SPSUMMON_PROC end)");
                else if (key.StartsWith("2:", StringComparison.Ordinal))
                    FieldBan("EFFECT_CANNOT_CHANGE_POSITION");
                else if (key.StartsWith("3:", StringComparison.Ordinal))
                    PlayerBan("EFFECT_CANNOT_MSET", card);
                else if (key.StartsWith("4:", StringComparison.Ordinal))
                    PlayerBan("EFFECT_CANNOT_SSET", card);
                else if (key.StartsWith("5:", StringComparison.Ordinal))
                {
                    string where = key.Contains("@hand") ? "LOCATION_HAND" : key.Contains(".16.") ? "LOCATION_GRAVE" : key.Contains(".4.") ? "LOCATION_MZONE"
                        : key.Contains(".8.") ? "LOCATION_SZONE" : "LOCATION_ALL";
                    string last = key[(key.LastIndexOf(':') + 1)..];
                    string which = long.TryParse(last, out long desc) && desc >= 16 ? $" and (re:GetDescription()&0xf)=={desc & 15}" : "";
                    PlayerBan("EFFECT_CANNOT_ACTIVATE", $"e:SetValue(function(e,re,tp) return re:GetHandler():IsCode({id}) and re:GetHandler():IsLocation({where}){which} end)");
                }
            }
            // Ours, this turn: a monster summoned, flipped, repositioned or that attacked can't change position
            // again; a trap or quick-play spell set this turn can't be activated until next turn. Effects, not card
            // statuses: the engine clears statuses at the rebuilt turn's Draw Phase.
            for (int i = 0; i < Cards.Count; i++)
            {
                var card = Cards[i];
                if (!(card.ThisTurn || card.Attacked) || card.Controller != 0)
                    continue;
                string c = $"c[{i + 1}]";
                // A field effect on the card's field id, as Sirocco's restriction.
                if (card.Location == LocMZone)
                    lua.Append("if ").Append(c).Append(" then local fid=").Append(c).Append(":GetFieldID() local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD) ")
                        .Append("e:SetCode(EFFECT_CANNOT_CHANGE_POSITION) e:SetTargetRange(LOCATION_MZONE,0) e:SetTarget(function(e,tc) return tc:GetFieldID()==fid end) ")
                        .Append("e:SetReset(").Append(untilEnd).Append(untilCount).Append(") Duel.RegisterEffect(e,0) end\n");
                else if (card.Location == LocSZone && card.ThisTurn)
                    lua.Append("if ").Append(c).Append(" and ").Append(c).Append(":IsFacedown() and (").Append(c).Append(":IsType(TYPE_TRAP) or ")
                        .Append(c).Append(":IsType(TYPE_QUICKPLAY)) then local fid=").Append(c).Append(":GetFieldID() local e=Effect.GlobalEffect() ")
                        // A player-wide "cannot activate" on this card's field id, as the stand-in cards' block.
                        .Append("e:SetType(EFFECT_TYPE_FIELD) e:SetProperty(EFFECT_FLAG_PLAYER_TARGET) e:SetCode(EFFECT_CANNOT_ACTIVATE) e:SetTargetRange(1,0) ")
                        .Append("e:SetValue(function(e,re,tp) return re:GetHandler():GetFieldID()==fid end) e:SetReset(").Append(untilEnd).Append(untilCount)
                        .Append(") Duel.RegisterEffect(e,0) end\n");
            }
            for (int i = 0; i < Cards.Count; i++)
            {
                if (!Cards[i].Attacked && !Cards[i].NoAttack)
                    continue;
                // A field effect on its field id: the card's own single effect didn't hold in the rebuild.
                lua.Append("if c[").Append(i + 1).Append("] then local fid=c[").Append(i + 1).Append("]:GetFieldID() local e=Effect.GlobalEffect() ")
                    .Append("e:SetType(EFFECT_TYPE_FIELD) e:SetCode(EFFECT_CANNOT_ATTACK) e:SetTargetRange(LOCATION_MZONE,0) ")
                    .Append("e:SetTarget(function(e,tc) return tc:GetFieldID()==fid end) e:SetReset(").Append(untilEnd).Append(untilCount)
                    .Append(") Duel.RegisterEffect(e,0) end\n");
            }
            // Current ATK / DEF changed by effects that resolved before the rebuild. The difference to what the
            // rebuilt card shows now (its equips and continuous effects are already in that) is added back: a boost
            // ends with the turn, a drop stays. (Built at the decision: after the ghost resolutions, AfterGhostsLua.)
            if (!MidTurn)
                AppendStatFixes(lua, untilEnd + untilCount, i => $"c[{i + 1}]");
            AppendHistory(lua);
            return lua.ToString();
        }

        // Earlier effects run again now, as if in their own turn: what they register is aged by the turns that passed since (dropped when
        // over), and they read that turn's number and player. _st_hist: per card (official id) the turns of its ghosts, in the order they run.
        private const string HistoryHooks = @"
_st_h={cre=Card.RegisterEffect,dre=Duel.RegisterEffect,cfe=Card.RegisterFlagEffect,dfe=Duel.RegisterFlagEffect,gtc=Duel.GetTurnCount,gtp=Duel.GetTurnPlayer,itp=Duel.IsTurnPlayer,ids={}}
local h=_st_h
local function past()
    if _st_mat then return _st_mat end
    if Duel.GetCurrentChain()==0 then return nil end
    local id,te=Duel.GetChainInfo(0,CHAININFO_CHAIN_ID,CHAININFO_TRIGGERING_EFFECT)
    if not te then return nil end
    if h.ids[id]==nil then
        local q=_st_hist[te:GetHandler():GetOriginalCode()]
        h.ids[id]=q and table.remove(q,1) or false
    end
    return h.ids[id] or nil
end
local function aged(p,f,n,pid)
    if f&RESET_PHASE==0 then return n end
    if f&(RESET_SELF_TURN|RESET_OPPO_TURN)==0 then f=f|RESET_SELF_TURN|RESET_OPPO_TURN end
    if f&0x3ff==0 then return n end
    if n==nil or n==0 then n=1 end
    for t=p.turn,_st_now.turn do
        local tp=(_st_now.turn-t)%2==0 and _st_now.player or 1-_st_now.player
        local passed=t<_st_now.turn or (f&0x3ff)<_st_now.phase
        if passed and ((f&RESET_SELF_TURN~=0 and pid==tp) or (f&RESET_OPPO_TURN~=0 and pid~=tp)) then n=n-1 end
        if n<=0 then return nil end
    end
    return n
end
local function age_effect(p,e,pid)
    local f,n=e:GetReset()
    n=aged(p,f,n,pid)
    if not n then return false end
    if f~=0 then e:SetReset(f,n) end
    return true
end
Card.RegisterEffect=function(c,e,...) local p=past() if p and not age_effect(p,e,c:GetControler()) then return 0 end return h.cre(c,e,...) end
Duel.RegisterEffect=function(e,tp,...) local p=past() if p and not age_effect(p,e,tp) then return end return h.dre(e,tp,...) end
Card.RegisterFlagEffect=function(c,code,r,prop,n,...) local p=past() if p then n=aged(p,r,n,c:GetControler()) if not n then return nil end end return h.cfe(c,code,r,prop,n,...) end
Duel.RegisterFlagEffect=function(tp,code,r,prop,n,...) local p=past() if p then n=aged(p,r,n,tp) if not n then return nil end end return h.dfe(tp,code,r,prop,n,...) end
Duel.GetTurnCount=function(...) local p=past() if p and select('#',...)==0 then return p.turn end return h.gtc(...) end
Duel.GetTurnPlayer=function() local p=past() if p then return p.player end return h.gtp() end
Duel.IsTurnPlayer=function(tp) local p=past() if p then return p.player==tp end return h.itp(tp) end
";
        private const string HistoryHooksEnd = "if _st_h then Card.RegisterEffect=_st_h.cre Duel.RegisterEffect=_st_h.dre Card.RegisterFlagEffect=_st_h.cfe Duel.RegisterFlagEffect=_st_h.dfe " +
            "Duel.GetTurnCount=_st_h.gtc Duel.GetTurnPlayer=_st_h.gtp Duel.IsTurnPlayer=_st_h.itp _st_h=nil end\n";

        private static int OfficialId(int code) => SearchHost.CanonicalId(code) is > 0 and var id ? id : code;
        private int EngineTurn(int realTurn) => RebuiltTurn - (RealTurn - realTurn);

        private void AppendHistory(StringBuilder lua)
        {
            var materials = History.Where(x => x.Material).ToList();
            var ghosts = MidTurn ? Ghosts.Where(g => g.Turn > 0).ToList() : new List<GhostLink>();
            if (materials.Count == 0 && ghosts.Count == 0)
                return;
            int phase = MidTurn ? (int)MidTurnPhase : 0x04, player = MidTurn ? MidTurnPlayer : 0;
            lua.Append($"_st_now={{turn={RebuiltTurn},player={player},phase={phase}}} _st_hist={{}}\n");
            foreach (var byCard in ghosts.SelectMany(g => new[] { g.Code, OfficialId(g.Code) }.Distinct().Select(code => (code, g))).GroupBy(x => x.code))
                lua.Append($"_st_hist[{byCard.Key}]={{{string.Join(",", byCard.Select(x => $"{{turn={EngineTurn(x.g.Turn)},player={x.g.TurnPlayer}}}"))}}}\n");
            lua.Append("do ").Append(HistoryHooks).Append("end\n");
            var used = new HashSet<int>();
            foreach (var m in materials)
            {
                int host = Cards.FindIndex(x => x.Controller == m.Player && x.Location == LocMZone && x.Sequence == m.HostZone && OfficialId(x.Code) == OfficialId(m.HostCode));
                int at = Cards.FindIndex(x => x.Owner == m.Player && x.Location is LocGrave or LocRemoved && OfficialId(x.Code) == OfficialId(m.Code));
                for (int i = 0; i < Cards.Count; i++)
                    if (!used.Contains(i) && Cards[i].Location is LocGrave or LocRemoved && Cards[i].Controller == m.Player && OfficialId(Cards[i].Code) == OfficialId(m.Code))
                        at = i;
                if (host < 0 || at < 0)
                    continue;
                used.Add(at);
                // Every reason its summon could have: each material's own condition reads the one it is for.
                int type = SearchHost.Type(OfficialId(m.HostCode));
                string reason = (type & 0x80) != 0 ? "REASON_RITUAL" : (type & 0x2000) != 0 ? "REASON_SYNCHRO" : "REASON_FUSION";
                lua.Append($"do local mc,tc=c[{at + 1}],c[{host + 1}] if mc and tc then _st_mat={{turn={EngineTurn(m.Turn)},player={m.TurnPlayer}}} ")
                    .Append("pcall(function() mc:SetReasonCard(tc) end) for _,e in ipairs({mc:GetOwnEffects()}) do ")
                    .Append("if e:GetCode()==EVENT_BE_MATERIAL and e:IsHasType(EFFECT_TYPE_CONTINUOUS) and e:GetOperation() then pcall(function() ")
                    .Append($"local g=Group.FromCards(tc) local con=e:GetCondition() if not con or con(e,{m.Player},g,{m.Player},0,nil,{reason},{m.Player}) then ")
                    .Append($"e:GetOperation()(e,{m.Player},g,{m.Player},0,nil,{reason},{m.Player}) end end) end end _st_mat=nil end end\n");
            }
            // (With ghosts still to run, the hooks end after them: AfterGhostsLua.)
            if (ghosts.Count == 0)
                lua.Append(HistoryHooksEnd);
        }

        /// <summary>
        /// Built at the decision: the Lua run after the ghost resolutions (MidTurnStart.AfterGhostsLua). What the board shows that the
        /// rebuilt cards and the ghosts didn't bring back (the fallback of point 4): the current ATK / DEF difference, a boost until the
        /// End Phase, a drop for good. Cards are found by their zone (each monster is placed at its own).
        /// </summary>
        public string AfterGhostsLua()
        {
            var lua = new StringBuilder(512);
            var past = Ghosts.Where(g => g.Turn > 0).ToList();
            if (past.Count > 0)
            {
                lua.Append(HistoryHooksEnd);
                // Running an earlier turn's effect again spent this turn's use: given back, unless this turn used it too.
                foreach (int code in past.Select(g => OfficialId(g.Code)).Distinct())
                    if (!Ghosts.Any(g => g.Turn == 0 && OfficialId(g.Code) == code) &&
                        !Cards.Any(x => OfficialId(x.Code) == code && (x.UsedEffectMask != 0 || x.IgnitionUsed)))
                        lua.Append($"for tc in aux.Next(Duel.GetMatchingGroup(function(c) return c:IsCode({code}) end,0,0x7f,0x7f,nil)) do for _,e in ipairs({{tc:GetOwnEffects()}}) do ")
                            .Append("if e:IsHasType(EFFECT_TYPE_ACTIONS) then local l,m=e:GetCountLimit() if m>0 and l==0 then e:SetCountLimit(m) end ")
                            .Append("if m>0 and not e:CheckCountLimit(tc:GetControler()) then e:RestoreCountLimit(tc:GetControler()) end end end end\n");
            }
            AppendStatFixes(lua, "RESET_PHASE+PHASE_END,1", i => $"Duel.GetFieldCard({Cards[i].Controller},LOCATION_MZONE,{Cards[i].Sequence})");
            foreach (string key in Allowed)
                Allow(lua, key);
            return lua.ToString();
        }

        // An effect of ours the real decision offers and the rebuilt board didn't: its uses this turn given back (a ghost spends them too), and
        // its condition taken as met in this phase (it's met in the real game, by something the board doesn't show).
        private static void Allow(StringBuilder lua, string key)
        {
            int id = SearchActions.KeyCardId(key);
            if (id <= 0)
                return;
            id = SearchHost.CanonicalId(id) is > 0 and var official ? official : id;
            string where = key.Contains("@hand") ? "LOCATION_HAND" : key.Contains(".16.") ? "LOCATION_GRAVE" : key.Contains(".32.") ? "LOCATION_REMOVED"
                : key.Contains(".4.") ? "LOCATION_MZONE" : key.Contains(".8.") ? "LOCATION_SZONE" : "LOCATION_DECK|LOCATION_EXTRA";
            string last = key[(key.LastIndexOf(':') + 1)..];
            string which = long.TryParse(last, out long desc) && desc >= 16 ? $"e:GetDescription()>0 and (e:GetDescription()&0xf)=={desc & 15}" : "e:IsHasType(EFFECT_TYPE_ACTIVATE)";
            lua.Append($"for tc in aux.Next(Duel.GetMatchingGroup(function(c) return c:IsCode({id}) end,0,{where},0,nil)) do for _,e in ipairs({{tc:GetOwnEffects()}}) do ")
                .Append($"if {which} and e:IsHasType(EFFECT_TYPE_ACTIONS) then local l,m=e:GetCountLimit() ")
                .Append("if m>0 and l==0 then e:SetCountLimit(m) elseif m>0 and not e:CheckCountLimit(0) then e:RestoreCountLimit(0) end ")
                .Append("local old,ph=e:GetCondition(),nil e:SetCondition(function(...) local now=Duel.GetTurnCount()*0x10000+Duel.GetCurrentPhase() ph=ph or now ")
                .Append("return ph==now or old==nil or old(...) end) end end end\n");
        }

        private void AppendStatFixes(StringBuilder lua, string boostReset, Func<int, string> cardAt)
        {
            for (int i = 0; i < Cards.Count; i++)
            {
                var card = Cards[i];
                if (card.Location != LocMZone || card.Attack < 0 && card.Defense < 0)
                    continue;
                string c = cardAt(i);
                if (!c.StartsWith("c[", StringComparison.Ordinal))
                {
                    lua.Append("do local tc=").Append(c).Append('\n');
                    c = "tc";
                }
                foreach (var (value, get, code) in new[] { (card.Attack, "GetAttack", "EFFECT_UPDATE_ATTACK"), (card.Defense, "GetDefense", "EFFECT_UPDATE_DEFENSE") })
                    if (value >= 0)
                        // A field effect on its field id (it ends when the card leaves the zone): the card's own
                        // single effect didn't hold in the rebuild.
                        lua.Append($"if {c} and {c}:IsFaceup() and {c}:IsType(TYPE_MONSTER) then local d={value}-{c}:{get}() if d~=0 then ")
                            .Append($"local fid={c}:GetFieldID() local e=Effect.GlobalEffect() e:SetType(EFFECT_TYPE_FIELD) e:SetCode({code}) e:SetValue(d) ")
                            .Append("e:SetTargetRange(LOCATION_MZONE,LOCATION_MZONE) e:SetTarget(function(e,tc) return tc:GetFieldID()==fid end) ")
                            .Append($"if d>0 then e:SetReset({boostReset}) end ")
                            .Append("Duel.RegisterEffect(e,0) end end\n");
                if (c == "tc")
                    lua.Append("end\n");
            }
        }

        /// <summary>
        /// Built at the decision: how the duel starts (MidTurnStart) once this position's puzzle is loaded. Each card's this-turn state
        /// (arrived this turn: its turn id; attacked: its declaration and the attack), the ghost resolutions (each effect found where its
        /// card is now, its targets likewise), the turn's Normal Summon and Battle Phase so far. Null for the old start.
        /// </summary>
        public DuelSim.Engine.MidTurnStart? BuildMidTurnStart()
        {
            if (!MidTurn)
                return null;
            int turn = RebuiltTurn;
            var start = new DuelSim.Engine.MidTurnStart
            {
                TurnPlayer = MidTurnPlayer, Turn = turn, Phase = MidTurnPhase,
                NormalSummonsUsed = TurnPlayerNormalSummonUsed ? 1 : 0,
                BattlePhasesDone = BattlePhaseDone || MidTurnPhase >= 0x08 ? 1 : 0,
                AfterGhostsLua = AfterGhostsLua(),
            };
            // Where each placed card is in the engine: field cards at their zone; piles in the order they were added (each goes on
            // the end of its list). The deck isn't needed (no turn state there).
            var coordinates = new (int Controller, uint Location, uint Sequence)[Cards.Count];
            var pileCounts = new Dictionary<(int, uint), uint>();
            for (int i = 0; i < Cards.Count; i++)
            {
                var card = Cards[i];
                if (card.Location is LocMZone or LocSZone)
                    coordinates[i] = (card.Controller, card.Location, (uint)card.Sequence);
                else
                {
                    var key = (card.Controller, card.Location);
                    uint seq = pileCounts.GetValueOrDefault(key);
                    pileCounts[key] = seq + 1;
                    coordinates[i] = (card.Controller, card.Location, seq);
                }
            }
            for (int i = 0; i < Cards.Count; i++)
            {
                var card = Cards[i];
                if (card.Location == LocDeck || card.Location == LocHand)
                    continue;
                var (con, loc, seq) = coordinates[i];
                if (card.ThisTurn || card.Attacked)
                    start.CardStates.Add(new(con, loc, seq, card.ThisTurn ? turn : 0, card.Attacked ? 1 : 0));
                if (card.Attacked && loc == LocMZone)
                    // The attack it made (its target isn't recorded: as a direct one).
                    start.Battles.Add(new(con, loc, seq, 0, 0, 0, DuelSim.Engine.OcgDuel.BattleKind.Declared | DuelSim.Engine.OcgDuel.BattleKind.Attacked));
            }
            // Ghost resolutions: the card where it is now (the field first, then the graveyard's latest copy, then banished), each copy
            // used once; its targets on the field by card.
            var used = new HashSet<int>();
            static int Official(int code) => SearchHost.CanonicalId(code) is > 0 and var id ? id : code;
            int Find(int code, int player, bool fieldOnly)
            {
                foreach (uint loc in fieldOnly ? new[] { LocMZone, LocSZone } : new[] { LocMZone, LocSZone, LocGrave, LocRemoved, LocHand })
                    for (int i = Cards.Count - 1; i >= 0; i--)
                        if (!used.Contains(i) && Cards[i].Location == loc && (player < 0 || Cards[i].Controller == player) &&
                            Official(Cards[i].Code) == Official(code))
                            return i;
                return -1;
            }
            foreach (var ghost in Ghosts)
            {
                int at = Find(ghost.Code, ghost.Player, false);
                if (at >= 0)
                    used.Add(at);
                var targets = new List<(int, uint, uint)>();
                foreach (int target in ghost.Targets)
                {
                    int t = Find(target, -1, true);
                    if (t >= 0)
                        targets.Add(coordinates[t]);
                }
                // Every target it took has left the field since (Gale's halved monster, destroyed by the attack): its effect has nothing
                // left to act on, and resolving it with no target is a script error.
                if (ghost.Targets.Count > 0 && targets.Count == 0)
                    continue;
                // Not on the board any more (back in the hand or the deck): a stand-in copy resolves it and is taken out again (Location 0).
                var (con, loc, seq) = at >= 0 ? coordinates[at] : (ghost.Player, 0u, 0u);
                int shown = at >= 0 ? Cards[at].Code : Official(ghost.Code);
                // The answer's description, then the same effect index under the card's ids (an Omega id plays the official script, or
                // its own), then its only effect with an operation.
                // The engine's numbers are id * 2^20 + index (aux.Stringid); the answers' are Omega's id * 16 + index.
                long index = ghost.Description & 15;
                var descriptions = new List<long> { ghost.Description };
                if (ghost.Description >= 16)
                    foreach (int id in new[] { shown, ghost.Code, Official(shown) })
                    {
                        descriptions.Add(((long)id << 20) + index);
                        descriptions.Add(id * 16L + index);
                    }
                descriptions.Add(0);
                start.Ghosts.Add(new(con, loc, seq, descriptions.Distinct().ToList(), ghost.Player, targets, ghost.Label) { StandInCode = shown });
            }
            return start;
        }
    }
}
