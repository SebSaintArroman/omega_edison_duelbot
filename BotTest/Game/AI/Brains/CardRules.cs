using BotTest.Game.AI.Bots.MasterDuel.GladiatorBeasts;
using BotTest.Game.AI.Bots.MasterDuel.HeroFrog;
using BotTest.Game.AI.Bots.MasterDuel.Machina;
using OmegaBotWrapper.Enum;
using OmegaBotWrapper.Struct;
using static BotTest.Game.AI.CardId;

namespace BotTest.Game.AI.Brains
{
    /// <summary>Per-card rules. Shared keyword behavior is defined in TagRules.cs.</summary>
    internal static partial class CardRules
    {

        // Mystical Space Typhoon and Dust Tornado's shared activation timing (see their rules above).
        private static TagRules.Tag RemovalSpellTags(CardRuleRegistry.Context context)
        {
            var disabled = context.OpponentRemovableSpellTraps != 0 || context.OwnFutureFusionInDrawPhase
                ? TagRules.Tag.DoNotActivate : TagRules.Tag.None;
            bool theirFreshSet = !context.IsOurTurn && context.Phase == (int)DuelPhase.End &&
                context.OpponentSetSpellTraps == 1 && context.OpponentSetThisTurn == 1;
            bool ourThreat = context.OwnHand.Concat(context.OwnMonsterIds ?? Array.Empty<int>()).Any(id =>
                id > 0 && (CardRuleRegistry.AnyCardWithTag(new[] { id }, TagRules.Tag.Threat) ||
                    Search.SearchHost.Available && Search.SearchHost.Cards.Get(id) is { } card && (card.Type & 0x1) != 0 &&
                    ((card.Type & (0x40 | 0x2000 | 0x800000 | 0x4000000)) != 0 || card.Attack >= 2000)));
            return disabled | (theirFreshSet && ourThreat ? TagRules.Tag.None : TagRules.Tag.ActivateAtFirstOpportunity);
        }

        [Tunable("Hand effect-score correction for Gorz.")]
        private static readonly Tuned<double> GorzHandBonus = new(3);
        [Tunable("General effect-score correction for Grand Mole.")]
        private static readonly Tuned<double> GrandMoleBonus = new(4);
        [Tunable("Hand effect-score correction for Tytannial when it cannot be Tribute Summoned.")]
        private static readonly Tuned<double> TytannialHandPenalty = new(-8);
        [Tunable("General effect-score correction for Archlord Kristya.")]
        private static readonly Tuned<double> KristyaBonus = new(1.5); // user, 2026-12-03: 5 less the 3.5 of SpecialSummonLockValue
        [Tunable("General effect-score correction for Red Dragon Archfiend. User, 2026-12-04: its destruction is weak and its End Phase destroys our own monsters that didn't attack: -3.")]
        private static readonly Tuned<double> RedDragonArchfiendPenalty = new(-3);
        [Tunable("General effect-score correction for Colossal Fighter. User, 2026-12-11: its comeback is brilliant, bump it up.")]
        private static readonly Tuned<double> ColossalFighterBonus = new(2);

        /// <summary>
        /// Cards in our deck lists whose effects ask the brain nothing (mandatory or passive; the search plays them out in the
        /// engine), so they need no rule of their own (user, 2026-12-04, from DuelSim rule-coverage): Red Dragon Archfiend (its
        /// triggers; its card correction is below), Flamvell Uruquizas (piercing, +300 ATK), Magical Android (LP per Psychic: none
        /// in our decks), X-Saber Urbellum (spins a random hand card on battle damage) and Junk Warrior (ATK from our Level 2 or
        /// lower monsters when Synchro Summoned with Junk Synchron).
        /// </summary>
        internal static readonly int[] NoDecisionCards = { RedDragonArchfiend, FlamvellUruquizas, MagicalAndroid, XSaberUrbellum, JunkWarrior };

        /// <summary>
        /// A set Raigeki Break destroys their likely-Ryko set monster in their Draw / Standby Phase, before it can flip, so our set Ryko
        /// survives (it would otherwise be destroyed by their Ryko flipping first). Only with a good discard to pay for it: a card other
        /// than Ryko that is a GoodDiscard or Shield Warrior (the discard Raigeki Break is kept for).
        /// </summary>
        internal static bool RaigekiShouldProtectRyko(bool theirTurn, int phase, bool ownSetRyko, bool theirLikelyRykoSet, IEnumerable<int> hand) =>
            theirTurn && phase is (int)DuelPhase.Draw or (int)DuelPhase.Standby && ownSetRyko && theirLikelyRykoSet && HasRaigekiDiscard(hand);

        /// <summary>A card in hand that pays for Raigeki Break well: not Ryko, and Shield Warrior or a GoodDiscard.</summary>
        internal static bool HasRaigekiDiscard(IEnumerable<int> hand) =>
            hand.Any(id => !Search.SearchHost.Is(id, RykoLightswornHunter) &&
                           (Search.SearchHost.Is(id, ShieldWarrior) || CardRuleRegistry.AnyCardWithTag(new[] { id }, TagRules.Tag.GoodDiscard)));

        internal static bool ReactiveTrapMayActivate(int cardId, bool ourTurn, DuelPhase phase, bool doomed, bool opponentAttacking) =>
            ourTurn || doomed || opponentAttacking ||
            Search.SearchHost.Is(cardId, CallOfTheHaunted) && phase == DuelPhase.End;

        internal static readonly CardRuleRegistry.Rule[] Definitions =
        {
            // Shura's summon from the deck always takes Vayu when offered.
            new(new[] { BlackwingShuraTheBlueFlame }, TagRules.Tag.DoNotSet,
                ForcedSearchPick: (_, offered) => offered.Any(id => Search.SearchHost.Is(id, BlackwingVayuTheEmblemOfHonor))
                    ? BlackwingVayuTheEmblemOfHonor : null),

            // Ryko, Lightsworn Hunter
            new(new[] { CardId.RykoLightswornHunter, RykoLightswornHunterPreErrata }, TagRules.Tag.SetOnly),

            // Super-Nimble Mega Hamster
            // Card-specific exception: while there are no Rykos in the deck, disable the SetOnly tag.
            new(new[] { CardId.SuperNimbleMegaHamster }, TagRules.Tag.SetOnly,
                TagsToDisableWhen: context =>
                    !context.OwnDeck.Any(id => Search.SearchHost.Is(id, CardId.RykoLightswornHunter))
                        ? TagRules.Tag.SetOnly : TagRules.Tag.None),

            // Card Trooper: activate its summon effect only while at least five cards remain in our deck,
            // and choose three when its effect asks how many cards to send.
            new(new[] { CardTrooper }, TagRules.Tag.ActivateOnSummon,
                TagsToDisableWhen: context => context.OwnDeck.Count < 5
                    ? TagRules.Tag.ActivateOnSummon
                    : TagRules.Tag.None,
                SelectOptionIndex: (_, optionCount) => optionCount > 0 ? optionCount - 1 : null),

            // Armageddon Knight
            new(new[] { ArmageddonKnight }, TagRules.Tag.ActivateOnSummon | TagRules.Tag.DoNotSet,
                SendGoodDiscardFromDeck: true),

            // Reinforcement of the Army
            // Its search takes Necro Gardna when Dark Grepher needs a discard and the hand has none (ReinforcementNeedsGardna).
            new(new[] { ReinforcementOfTheArmy }, TagRules.Tag.DoNotActivate,
                TagsToDisableWhen: context => !context.NormalSummonUsed || context.ReinforcementHasSingleTarget ||
                    ReinforcementNeedsGardna(context) ? TagRules.Tag.DoNotActivate : TagRules.Tag.None,
                ForcedSearchPick: (context, offered) =>
                    offered.Any(id => Search.SearchHost.Is(id, NecroGardna)) && ReinforcementNeedsGardna(context) ? NecroGardna : null),

            // Dark Grepher: activate only when a DARK GoodDiscard card is available in our hand.
            // While it's on our field, its discard takes a GoodDiscard card when one is offered (only DARKs are offered).
            new(new[] { DarkGrepher }, TagRules.Tag.ActivateOnSummon | TagRules.Tag.DoNotSet,
                TagsToDisableWhen: context => context.OwnHand.Any(IsGoodDarkDiscard)
                    ? TagRules.Tag.None
                    : TagRules.Tag.ActivateOnSummon,
                DiscardPickTag: TagRules.Tag.GoodDiscard,
                SendGoodDiscardFromDeck: true),

            // Machina Gearframe
            new(new[] { CardId.MachinaGearframe }, TagRules.Tag.ActivateOnSummon | TagRules.Tag.NeverSet),

            // Elemental HERO Stratos
            new(new[] { CardId.ElementalHEROStratos }, TagRules.Tag.ActivateOnSummon),

            // Blackwing - Blizzard the Far North
            new(new[] { BlackwingBlizzardTheFarNorth }, TagRules.Tag.ActivateOnSummon | TagRules.Tag.DoNotSet),
            new(new[] { BlackwingBoraTheSpear }, TagRules.Tag.DoNotSet),

            // Lyla's optional effect is declined only in her summon window.
            new(new[] { CardId.LylaLightswornSorceress, CardId.LylaLightswornSorceressPreErrata }, TagRules.Tag.DeclineEffectOnSummon),
    
            // Skill Successor AlwaysSet while a Gladiator Beast of ours is face-up in attack position. GoodDiscard:
            // it works from the GY. AlwaysSet off while it's Raigeki Break's only discard.
            new(new[] { CardId.SkillSuccessor }, TagRules.Tag.StatChangeEffect | TagRules.Tag.DoNotActivate | TagRules.Tag.AlwaysSet | TagRules.Tag.GoodDiscard,
                TagsToDisableWhen: context =>
                    (context.IsDoomed || context.InDamageStep ? TagRules.Tag.DoNotActivate : TagRules.Tag.None) |
                    (context.OwnFaceUpAttackers?.Any(monster => IsGladiatorBeast(monster.Id)) == true && !KeptForRaigeki(context, CardId.SkillSuccessor)
                        ? TagRules.Tag.None : TagRules.Tag.AlwaysSet)),

            // Gladiator Beast War Chariot AlwaysSet while a Gladiator Beast of ours is face-up, either position
            // (its negate needs one).
            new(new[] { CardId.GladiatorBeastWarChariot }, TagRules.Tag.AlwaysSet,
                TagsToDisableWhen: context =>
                    context.OwnFaceUpMonsterIds?.Any(IsGladiatorBeast) == true && !KeptForRaigeki(context, CardId.GladiatorBeastWarChariot)
                        ? TagRules.Tag.None : TagRules.Tag.AlwaysSet),
        
            // Honest
            new(new[] { CardId.Honest }, TagRules.Tag.StatChangeEffect), 

            // Blackwing - Kalut the Moon Shadow
            new(new[] { BlackwingKalutTheMoonShadow }, TagRules.Tag.StatChangeEffect | TagRules.Tag.DoNotSet),

            // Shrink
            new(new[] { CardId.Shrink }, TagRules.Tag.StatChangeEffect), 

            // A Normal Set preserves Dupe Frog's 2000 DEF. Its Special Summon position is handled separately.
            new(new[] { DupeFrog }, TagRules.Tag.SetOnly),

            // Swap Frog: activate its summon effect while any listed Frog target remains in our deck.
            new(new[] { CardId.SwapFrog }, TagRules.Tag.ActivateOnSummon,
                TagsToDisableWhen: context => context.OwnDeck.Any(id =>
                    SwapFrogDeckTargets.Any(targetId => Search.SearchHost.Is(id, targetId)))
                    ? TagRules.Tag.None
                    : TagRules.Tag.ActivateOnSummon,
                TargetPriority: (_, hint, card) => hint == DHint.TOGRAVE &&
                    card.CurrentCoordinates is { Controller: 0, Location: (byte)CardLocation.Deck }
                    ? Search.SearchHost.Is(card.ID, CardId.TreebornFrog) ? 2 : Search.SearchHost.Is(card.ID, CardId.Substitoad) ? 1 : 0
                    : 0),

            // Battle Fader
            new(new[] { CardId.BattleFader }, TagRules.Tag.DoNotSummon),

            // D.D. Crow: DoNotActivate is lifted only while one of its reasons holds (CrowMayActivate). TagsToDisableWhen returns the
            // tags to remove for the current context.
            new(new[] { CardId.DDCrow }, TagRules.Tag.DoNotSummon | TagRules.Tag.DoNotActivate,
                TagsToDisableWhen: context => CrowMayActivate(context)
                    ? TagRules.Tag.DoNotActivate
                    : TagRules.Tag.None,
                AllowedTargets: CrowTargets),

            // Gorz the Emissary of Darkness Card-specific exceptions disable the complete DoNotSummon rule below
            // 1500 of our LP, or when no other available summon answers an opponent's threat. Correction: in hand
            // it answers a direct attack with Gorz plus a token, far more than its text scores.
            new(new[] { GorzTheEmissaryOfDarkness }, TagRules.Tag.DoNotSummon,
                TagsToDisableWhen: context => context.OwnLifePoints < 1500 || context.NoOtherAnswer
                    ? TagRules.Tag.DoNotSummon
                    : TagRules.Tag.None,
                Correction: new(Hand: GorzHandBonus)),

            // Neo-Spacian Grand Mole Correction: returns what battles it (and itself), stalling attacks and
            // bouncing synchros; replaces the old removal-only bouncer bonus.
            new(new[] { NeoSpacianGrandMole }, TagRules.Tag.None, Correction: new(General: GrandMoleBonus)),

            // Tytannial, Princess of Camellias Correction: in hand only, a large negative one: a Level 8 that needs
            // two tributes is a weak card to hold, so Trap Dustshoot doesn't return it. Its revealed-hand score was
            // 10.1 against 7.7 for the next card (Debris Dragon). Not while its holder can Tribute Summon it
            // (normal summon available, two monsters to tribute): then it keeps its full value.
            new(new[] { TytannialPrincessOfCamellias }, TagRules.Tag.None, Correction: new(Hand: TytannialHandPenalty, HandUnlessTributable: true)),

            // Archlord Kristya Correction: stops every Special Summon (ours included) on top of a 2800 body.
            // Threat: always a threat, whatever its ATK against ours.
            new(new[] { ArchlordKristya }, TagRules.Tag.Threat, Correction: new(General: KristyaBonus)),

            // Armory Arm: as a monster, equipped onto an attacker only when the +1000 wins a battle or the game (user, 2026-12-04;
            // CardRuleHelpers/ArmoryArmHelper.cs).
            new(new[] { ArmoryArm }, TagRules.Tag.DoNotActivate, TagsToDisableWhen: ArmoryArmTagsToDisable),

            // Red Dragon Archfiend Correction (user, 2026-12-04): its "destroy all Defense Position monsters" is unusual and weak (scored
            // 5.3 as a destroy-all), and its End Phase destroys our other monsters that didn't attack (the lines see that happen).
            new(new[] { RedDragonArchfiend }, TagRules.Tag.None, Correction: new(General: RedDragonArchfiendPenalty)),
            new(new[] { ColossalFighter }, TagRules.Tag.None, Correction: new(General: ColossalFighterBonus)),

            // Jar of Greed and Legacy of Yata-Garasu About to be removed anyway: DoNotActivate lifts, and the
            // doomed-card logic uses it. AlwaysSet: every copy in hand is set in the set window.
            new(new[] { JarOfGreed, LegacyOfYataGarasu }, TagRules.Tag.Bait | TagRules.Tag.DoNotActivate | TagRules.Tag.AlwaysSet,
                TagsToDisableWhen: context => context.IsDoomed || context.DrawTrapException
                    ? TagRules.Tag.DoNotActivate
                    : TagRules.Tag.None),

            // Mystical Space Typhoon and Dust Tornado Not activated with no spell/trap of theirs worth removing: it
            // could only destroy our own card. It never targets our own cards, even when it's about to be removed
            // anyway; the one exception is our own Future Fusion in the Draw Phase (Machina Jinzo). Also lifted
            // when the caller can't count their spells/traps (-1). Fired in their End Phase
            // (ActivateAtFirstOpportunity) when they have exactly one set spell/trap, set that turn, and we have a
            // threat in hand or on the field: the Threat tag, an Extra Deck monster, or 2000+ ATK.
            new(new[] { MysticalSpaceTyphoon }, TagRules.Tag.Bait | TagRules.Tag.DoNotActivate | TagRules.Tag.ActivateAtFirstOpportunity,
                TagsToDisableWhen: RemovalSpellTags),

            // Dust Tornado: the same timings as Mystical Space Typhoon (user, 2026-12-09, comment 7), and set whenever they have a
            // spell/trap on the field (comment 5), except while Gorz is in our hand (he wants an empty back row).
            new(new[] { CardId.DustTornado }, TagRules.Tag.Bait | TagRules.Tag.DoNotActivate | TagRules.Tag.ActivateAtFirstOpportunity | TagRules.Tag.AlwaysSet,
                TagsToDisableWhen: context => RemovalSpellTags(context) |
                    (context.OpponentRemovableSpellTraps != 0 && !context.OwnHand.Any(id => Search.SearchHost.Is(id, GorzTheEmissaryOfDarkness))
                        ? TagRules.Tag.None : TagRules.Tag.AlwaysSet)),

            new(new[] { RaigekiBreak }, TagRules.Tag.DoNotActivate,
                TagsToDisableWhen: context => context.RaigekiProtectsRyko || ReactiveTrapMayActivate(RaigekiBreak, context.IsOurTurn, (DuelPhase)context.Phase,
                    context.IsDoomed, context.OpponentIsAttacking) ? TagRules.Tag.DoNotActivate : TagRules.Tag.None),
            new(new[] { CallOfTheHaunted }, TagRules.Tag.DoNotActivate,
                TagsToDisableWhen: context => ReactiveTrapMayActivate(CallOfTheHaunted, context.IsOurTurn, (DuelPhase)context.Phase,
                    context.IsDoomed, context.OpponentIsAttacking) ? TagRules.Tag.DoNotActivate : TagRules.Tag.None),

            // Return from the Different Dimension Never in Main Phase 2, a hard rule.
            new(new[] { ReturnFromTheDifferentDimension }, TagRules.Tag.DoNotActivate,
                TagsToDisableWhen: context => context.Phase == (int)DuelPhase.Main2 ? TagRules.Tag.None : TagRules.Tag.DoNotActivate),

            new(new[] { BurialFromADifferentDimension }, TagRules.Tag.DoNotActivate,
                TagsToDisableWhen: context => (context.IsOurTurn || context.IsDoomed) &&
                    context.OwnBanished?.Count(id => CardRuleRegistry.HasUnconditionalTag(id, TagRules.Tag.GoodDiscard)) >= 2
                        ? TagRules.Tag.DoNotActivate : TagRules.Tag.None),

            new(new[] { IndomitableGladiatorBeast }, TagRules.Tag.GoodDiscard),

            // Waboku
            new(new[] { CardId.Waboku }, TagRules.Tag.ProtectsMonsters | TagRules.Tag.DoNotActivate,
                TagsToDisableWhen: context => context.IsDoomed || context.InAttackDeclaration && (context.GladiatorWouldBeDestroyed || context.BattleWouldKillUs)
                    ? TagRules.Tag.DoNotActivate
                    : TagRules.Tag.None),

            // Shield Warrior: a hard card rule (user 2026-12-09, comments 10 and 23; 2026-12-10): always to keep a Gladiator Beast of ours that
            // would be destroyed alive in the battle, one per battle. Any other monster only when we would certainly die this turn without
            // it. Never with no battle (banished at Battle Start for nothing, 170633 #18). (TagsToDisableWhen lifts tags: it was written
            // backwards until 2026-12-10.)
            new(new[] { CardId.ShieldWarrior }, TagRules.Tag.DoNotActivate | TagRules.Tag.ActivateAtFirstOpportunity,
                TagsToDisableWhen: context => context.ShieldWarriorNeeded ? TagRules.Tag.DoNotActivate : TagRules.Tag.ActivateAtFirstOpportunity),

            // Blackwing - Sirocco the Dawn Never without another Blackwing of ours on the field. Never onto their
            // empty field, unless the boost makes one lethal attack; a one-attack lethal
            // (CardRuleHelpers/SiroccoHelper.cs: no set cards, no Necro Gardna / Honest / Kalut, through or
            // piercing a monster) always, right before the Battle Phase. Its target: our Bora when the boost is
            // that lethal.
            new(new[] { BlackwingSiroccoTheDawn }, TagRules.Tag.DoNotSet | TagRules.Tag.GoodDiscard | TagRules.Tag.DoNotActivate | TagRules.Tag.ActivateBeforeBattle,
                TagsToDisableWhen: SiroccoTagsToDisable, AllowedTargets: SiroccoTargets),

            // Blackwing - Vayu the Emblem of Honor
            new(new[] { BlackwingVayuTheEmblemOfHonor }, TagRules.Tag.GoodDiscard),

            // Blackwing - Elphin the Raven
            new(new[] { BlackwingElphinTheRaven }, TagRules.Tag.GoodDiscard),

            // Machina Fortress Threat: always a threat on their side, whatever its ATK against ours.
            new(new[] { CardId.MachinaFortress }, TagRules.Tag.GoodDiscard | TagRules.Tag.AnswersAnyThreat | TagRules.Tag.NeverSummonInDefence | TagRules.Tag.Threat,
                TagsToDisableWhen: context => !context.ThreatAttackPosition
                    ? TagRules.Tag.AnswersAnyThreat
                    : TagRules.Tag.None),

            // Necro Gardna
            new(new[] { NecroGardna }, TagRules.Tag.GoodDiscard | TagRules.Tag.DoNotActivate,
                TagsToDisableWhen: context => context.OpponentIsAttacking || context.IsDoomed
                    ? TagRules.Tag.DoNotActivate
                    : TagRules.Tag.None),

            // The engine only offers Returner's graveyard trigger and legal Jinzo targets. GoodDiscard: in the GY
            // it revives a Jinzo.
            new(new[] { CardId.JinzoReturner }, TagRules.Tag.ActivateAtFirstOpportunity | TagRules.Tag.GoodDiscard),

            // Jinzo GoodDiscard: in the GY it's Jinzo - Returner's revive target.
            new(new[] { CardId.Jinzo }, TagRules.Tag.GoodDiscard),

            // Plaguespreader Zombie: revive for a Synchro that answers a threat or goes for game,
            // or when the board can already leave the opponent below 400 LP.
            new(new[] { PlaguespreaderZombie }, TagRules.Tag.GoodDiscard | TagRules.Tag.DoNotActivate,
                TagsToDisableWhen: context => context.PlaguespreaderMayRevive
                    ? TagRules.Tag.DoNotActivate
                    : TagRules.Tag.None),

            // Dark Armed Dragon Its effect never while Stardust Dragon is on their field (it negates the destroy):
            // no on-summon activation either. Still summoned, it can attack Stardust.
            // The activation is a free choice, not forced, with nothing of theirs to destroy (only our own cards would be) or into a
            // War Chariot we know can negate it.
            new(new[] { DarkArmedDragon }, TagRules.Tag.AnswersAnyThreat | TagRules.Tag.ActivateOnSummon | TagRules.Tag.NeverSummonInDefence | TagRules.Tag.DoNotActivate,
                TagsToDisableWhen: context => context.StardustUp ? TagRules.Tag.ActivateOnSummon
                    : context.NothingOfTheirsOnField || context.WarChariotReady ? TagRules.Tag.DoNotActivate | TagRules.Tag.ActivateOnSummon
                    : TagRules.Tag.DoNotActivate,
                TargetPriority: (summonWindow, hint, card) => summonWindow && hint == DHint.DESTROY &&
                    (card.CurrentCoordinates.Location == (byte)CardLocation.MonsterZone ||
                     card.CurrentCoordinates.Location == (byte)CardLocation.SpellZone &&
                     (card.Position & ((byte)CardPosition.FaceUpAttack | (byte)CardPosition.FaceUpDefence)) != 0) ? 1 : 0),

            // Spiritual Water Art - Aoi
            new(new[] { CardId.SpiritualWaterArtAoi }, TagRules.Tag.DoNotSet | TagRules.Tag.ActivateAtFirstOpportunity,
                TagsToDisableWhen: context => context.OwnMonsterIds?.Any(id =>
                    (Search.SearchHost.Attribute(id) & 0x2) != 0) == true
                    ? TagRules.Tag.DoNotSet
                    : TagRules.Tag.None),

            // Chaos Sorcerer
            new(new[] { ChaosSorcerer }, TagRules.Tag.AnswersAnyThreat),

            // Icarus Attack Never while Stardust Dragon is on their field: it negates the destroy, and the tribute
            // is lost with it.
            new(new[] { IcarusAttack }, TagRules.Tag.DoNotActivate,
                TagsToDisableWhen: context => context.StardustUp ? TagRules.Tag.None : TagRules.Tag.DoNotActivate),

            // Dimensional Prison This tag does not apply to Thought Ruler Archfiend. SaveForBiggerAttacker: with
            // fewer answers than attackers and their attacks together not lethal, a direct hit doesn't force it
            // out: it's weighed against the attackers still to come.
            new(new[] { DimensionalPrison }, TagRules.Tag.AnswersAnyThreat | TagRules.Tag.ProtectsMonsters | TagRules.Tag.SaveForBiggerAttacker,
                TagsToDisableWhen: context =>
                    (Search.SearchHost.Is(context.ThreatCardId, CardId.ThoughtRulerArchfiend) ? TagRules.Tag.AnswersAnyThreat : TagRules.Tag.None) |
                    (context.AttackAnswersScarce && context.NonLethalDirectAttack ? TagRules.Tag.None : TagRules.Tag.SaveForBiggerAttacker)),

            // Bottomless Trap Hole
            // It cannot answer a threat that was already on the field when Bottomless was set, or while Stardust is present.
            new(new[] { BottomlessTrapHole }, TagRules.Tag.AnswersAnyThreat | TagRules.Tag.ProtectsMonsters,
                TagsToDisableWhen: context => context.ThreatWasAlreadyOnFieldWhenTrapWasSet || context.OpponentHasStardustDragon
                    ? TagRules.Tag.AnswersAnyThreat
                    : TagRules.Tag.None),

            // Mirror Force
            // It does not answer threats while Stardust Dragon is present.
            new(new[] { MirrorForce }, TagRules.Tag.AnswersAnyThreat | TagRules.Tag.ProtectsMonsters,
                TagsToDisableWhen: context => context.OpponentHasStardustDragon
                    ? TagRules.Tag.AnswersAnyThreat
                    : TagRules.Tag.None),

            // Torrential Tribute
            // It does not answer threats while Stardust Dragon is present.
            new(new[] { TorrentialTribute }, TagRules.Tag.AnswersAnyThreat,
                TagsToDisableWhen: context => context.OpponentHasStardustDragon
                    ? TagRules.Tag.AnswersAnyThreat
                    : TagRules.Tag.None),

            // Compulsory Evacuation Device It does not answer a monster whose effect triggers on Normal Summon.
            // SaveForBiggerAttacker: as Dimensional Prison.
            new(new[] { CardId.CompulsoryEvacuationDevice }, TagRules.Tag.AnswersAnyThreat | TagRules.Tag.ProtectsMonsters | TagRules.Tag.SaveForBiggerAttacker,
                TagsToDisableWhen: context =>
                    (context.ThreatTriggersWhenNormalSummoned ? TagRules.Tag.AnswersAnyThreat : TagRules.Tag.None) |
                    (context.AttackAnswersScarce && context.NonLethalDirectAttack ? TagRules.Tag.None : TagRules.Tag.SaveForBiggerAttacker)),

            // Trap Dustshoot
            // Its hand-count condition disables the opposite set rule at each threshold.
            new(new[] { TrapDustshoot }, TagRules.Tag.DoNotSet | TagRules.Tag.AlwaysSet | TagRules.Tag.ActivateAtFirstOpportunity,
                TagsToDisableWhen: context => context.OpponentHandCount >= 3
                    ? TagRules.Tag.DoNotSet
                    : TagRules.Tag.AlwaysSet),

            // Allure of Darkness
            // Card-specific exception: with no DARK monster in hand, turn off that tag.
            new(new[] { AllureOfDarkness }, TagRules.Tag.ActivateAtFirstOpportunity,
                TagsToDisableWhen: context => context.OwnHand.Any(id =>
                    (Search.SearchHost.Type(id) & 0x1) != 0 && (Search.SearchHost.Attribute(id) & 0x20) != 0) ||
                    DeckBotBrain.AllureAsLastCard &&
                    context.OwnHand.Count == 1 && context.OwnHand.Any(id => Search.SearchHost.Is(id, AllureOfDarkness))
                    ? TagRules.Tag.None
                    : TagRules.Tag.ActivateAtFirstOpportunity),

            // Pot of Greed: activated at the first chance, always (a fixed rule).
            new(new[] { PotOfGreed }, TagRules.Tag.ActivateAtFirstOpportunity),

            // Upstart Goblin: leave it available when the existing board clock says lethal is possible this turn.
            new(new[] { UpstartGoblin }, TagRules.Tag.ActivateAtFirstOpportunity,
                TagsToDisableWhen: context => context.CanWinThisTurn
                    ? TagRules.Tag.ActivateAtFirstOpportunity
                    : TagRules.Tag.None),
        };

        // Rules shared by categories of cards. Keep these after the individual card definitions.
        internal static readonly CardRuleRegistry.CategoryRule[] Categories =
        {
            // Non-Quick-Play Spells cannot be set.
            new(id => (Search.SearchHost.Type(id) & 0x2) != 0 && (Search.SearchHost.Type(id) & 0x10000) == 0,
                TagRules.Tag.NonQuickPlaySpell),

            // Level 5+ monsters do not use Tribute Sets.
            new(id => Search.SearchHost.Available && Search.SearchHost.Cards.Get(id) is { Level: >= 5 } card &&
                (card.Type & (int)CardType.Monster) != 0, TagRules.Tag.NeverSet),

            // Gladiator Beasts aren't set (they want to battle and tag out), except the one a routine sets, or with Waboku in
            // hand to keep a set one alive.
            new(IsGladiatorBeast, TagRules.Tag.GoodDiscard,
                TagsToDisableWhen: (_, context) => context.OwnHand.Count(IsGladiatorBeast) <= 2
                    ? TagRules.Tag.GoodDiscard : TagRules.Tag.None),
            new(IsGladiatorBeast, TagRules.Tag.DoNotSet,
                TagsToDisableWhen: (id, context) =>
                    context.PlannedSetCardId > 0 && Search.SearchHost.Is(id, context.PlannedSetCardId) ||
                    context.OwnHand.Any(code => Search.SearchHost.Is(code, CardId.Waboku))
                        ? TagRules.Tag.DoNotSet : TagRules.Tag.None),
        };

    }
}
