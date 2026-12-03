using System.Runtime.InteropServices;

namespace DuelSim.Native;

/// <summary>
/// P/Invoke bindings for the EDOPro rules engine (ocgcore, API 11.0; see vendor/core-src/ocgapi.h).
/// Works as a 32-bit or 64-bit process with the matching DLL (layouts below follow the pointer size; 64-bit fields are
/// 8-aligned) and every call is cdecl.
/// </summary>
internal static class OcgApi
{
    private const string Dll = "ocgcore";

    public const int StatusEnd = 0, StatusAwaiting = 1, StatusContinue = 2;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void OCG_GetVersion(out int major, out int minor);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int OCG_CreateDuel(out IntPtr duel, ref DuelOptions options);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void OCG_DestroyDuel(IntPtr duel);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void OCG_DuelNewCard(IntPtr duel, ref NewCardInfo info);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void OCG_StartDuel(IntPtr duel);

    // DuelSim's engine additions (2026-12-01, DuelSim/engine-patches/duelsim-mid-turn.patch): a board built mid-turn,
    // corrected without game actions.
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int OCG_DuelMoveCardSilent(IntPtr duel, byte con, uint loc, uint seq, byte toCon, uint toLoc, uint toSeq, uint toPos);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int OCG_DuelRemoveCardSilent(IntPtr duel, byte con, uint loc, uint seq);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int OCG_StartDuelAt(IntPtr duel, byte turnPlayer, uint turnCount, uint phase, byte entry,
        uint normalSummonsUsed, uint battlePhasesDone, uint phaseAfterBattle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int OCG_DuelSetCardTurnState(IntPtr duel, byte con, uint loc, uint seq, uint arrivalTurn, uint attacksDeclared);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int OCG_DuelAddCardBattle(IntPtr duel, byte con, uint loc, uint seq, byte otherCon, uint otherLoc, uint otherSeq, uint kind);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int OCG_DuelGhostResolve(IntPtr duel, byte con, uint loc, uint seq, ulong description, byte player,
        uint[] targets, uint targetCount, int targetParam);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int OCG_DuelsimPool(IntPtr duel, uint[] codes, uint count, ulong flags);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint OCG_DuelsimCards(IntPtr duel, byte con, uint loc, uint seq, uint flags, [In, Out] CardBlock[] cards, uint capacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint OCG_DuelsimCodes(IntPtr duel, byte team, uint loc, int[] codes, uint capacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong OCG_DuelsimSave(IntPtr duel);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong OCG_DuelsimRestore(IntPtr duel, ulong[] seed);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int OCG_DuelProcess(IntPtr duel);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr OCG_DuelGetMessage(IntPtr duel, out uint length);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void OCG_DuelSetResponse(IntPtr duel, byte[] buffer, uint length);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int OCG_LoadScript(IntPtr duel, byte[] buffer, uint length, [MarshalAs(UnmanagedType.LPStr)] string name);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint OCG_DuelQueryCount(IntPtr duel, byte team, uint location);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr OCG_DuelQuery(IntPtr duel, out uint length, ref QueryInfo info);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr OCG_DuelQueryLocation(IntPtr duel, out uint length, ref QueryInfo info);

    public static byte[] Copy(IntPtr ptr, uint length)
    {
        if (ptr == IntPtr.Zero || length == 0)
            return Array.Empty<byte>();
        var bytes = new byte[length];
        Marshal.Copy(ptr, bytes, 0, (int)length);
        return bytes;
    }
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void OcgDataReader(IntPtr payload, uint code, IntPtr data);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void OcgDataReaderDone(IntPtr payload, IntPtr data);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int OcgScriptReader(IntPtr payload, IntPtr duel, IntPtr name);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void OcgLogHandler(IntPtr payload, IntPtr text, int type);

/// <summary>OCG_DuelOptions. Sequential, so the pointer fields take 4 bytes in a 32-bit process and 8 in a 64-bit one (the
/// fields before them are all 8-aligned either way: offset 64).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DuelOptions
{
    public ulong Seed0;
    public ulong Seed1;
    public ulong Seed2;
    public ulong Seed3;
    public ulong Flags;
    public uint Team1StartingLp;
    public uint Team1StartingDraw;
    public uint Team1DrawPerTurn;
    public uint Team2StartingLp;
    public uint Team2StartingDraw;
    public uint Team2DrawPerTurn;
    public IntPtr CardReader;
    public IntPtr Payload1;
    public IntPtr ScriptReader;
    public IntPtr Payload2;
    public IntPtr LogHandler;
    public IntPtr Payload3;
    public IntPtr CardReaderDone;
    public IntPtr Payload4;
    public byte EnableUnsafeLibraries;
}

/// <summary>OCG_NewCardInfo (no pointers: the same layout in 32 and 64 bits).</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct NewCardInfo
{
    [FieldOffset(0)] public byte Team;
    [FieldOffset(1)] public byte Duelist;
    [FieldOffset(4)] public uint Code;
    [FieldOffset(8)] public byte Controller;
    [FieldOffset(12)] public uint Location;
    [FieldOffset(16)] public uint Sequence;
    [FieldOffset(20)] public uint Position;
}

/// <summary>OCG_DuelsimCard: one card as the engine's fixed block.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CardBlock
{
    public uint Present, Lists;
    public int Code;
    public uint Position;
    public int Alias, Type, Level, Rank, Attribute, Attack, Defense, BaseAttack, BaseDefense;
    public uint Reason;
    public int Owner;
    public uint Status, IsPublic;
    public int LScale, RScale, Link, LinkMarker;
    public uint ReasonController, ReasonLocation, ReasonSequence, ReasonPosition;
    public uint EquipController, EquipLocation, EquipSequence, EquipPosition;
    public uint Pad;
    public long Race;
}

/// <summary>OCG_QueryInfo (no pointers: the same layout in 32 and 64 bits).</summary>
[StructLayout(LayoutKind.Explicit, Size = 20)]
internal struct QueryInfo
{
    [FieldOffset(0)] public uint Flags;
    [FieldOffset(4)] public byte Controller;
    [FieldOffset(8)] public uint Location;
    [FieldOffset(12)] public uint Sequence;
    [FieldOffset(16)] public uint OverlaySequence;
}

/// <summary>Offsets of OCG_CardData, which the engine hands to the card reader to fill in: the setcodes pointer is 4 bytes in a
/// 32-bit process and 8 in a 64-bit one, and the 64-bit race field is 8-aligned (offset 24 on x86, 32 on x64).</summary>
internal static class CardDataLayout
{
    private static readonly int P = IntPtr.Size;
    public const int Code = 0, Alias = 4, SetCodes = 8;
    public static readonly int Type = 8 + P, Level = 12 + P, Attribute = 16 + P, Race = (20 + P + 7) & ~7,
        Attack = Race + 8, Defense = Race + 12, LScale = Race + 16, RScale = Race + 20, LinkMarker = Race + 24;
}

/// <summary>Engine constants used by the simulator (vendor/core-src/common.h).</summary>
internal static class Ocg
{
    public const uint LocDeck = 0x01, LocHand = 0x02, LocMZone = 0x04, LocSZone = 0x08, LocGrave = 0x10,
        LocRemoved = 0x20, LocExtra = 0x40, LocOverlay = 0x80;

    public const uint PosFaceUpAttack = 0x1, PosFaceDownAttack = 0x2, PosFaceUpDefense = 0x4, PosFaceDownDefense = 0x8,
        PosFaceUp = 0x5, PosFaceDown = 0xa;

    public const uint TypeMonster = 0x1, TypeSpell = 0x2, TypeTrap = 0x4, TypeFusion = 0x40, TypeSynchro = 0x2000,
        TypeXyz = 0x800000, TypeToken = 0x4000, TypeLink = 0x4000000, TypePendulum = 0x1000000;

    public const uint PhaseDraw = 0x01, PhaseStandby = 0x02, PhaseMain1 = 0x04, PhaseBattleStart = 0x08, PhaseBattleStep = 0x10,
        PhaseDamage = 0x20, PhaseDamageCalc = 0x40, PhaseBattle = 0x80, PhaseMain2 = 0x100, PhaseEnd = 0x200;

    public const uint ReasonSpSummon = 0x800;
    public const uint StatusDisabled = 0x1;
    public const uint StatusSetTurn = 0x10;

    // Duel rule flags.
    public const ulong DuelPZone = 0x800, DuelSeparatePZone = 0x1000, DuelEmZone = 0x2000, DuelFsxMmZone = 0x4000,
        DuelTrapMonstersNotUseZone = 0x8000, DuelTriggerOnlyInLocation = 0x20000, DuelPseudoShuffle = 0x10;
    /// <summary>Master Rule 5 (current rules), as EDOPro defines DUEL_MODE_MR5.</summary>
    public const ulong DuelModeMr5 = DuelPZone | DuelEmZone | DuelFsxMmZone | DuelTrapMonstersNotUseZone | DuelTriggerOnlyInLocation;
    /// <summary> DUEL_OCG_OBSOLETE_IGNITION: the old OCG priority rule, as on Omega (Edison). After the turn
    /// player's summon, or a chain ending in the Main Phase, their face-up monsters' ignition effects can be
    /// activated in a chain window: Dark Armed Dragon, Dark Grepher, Lyla, a union's equip.
    /// </summary>
    public const ulong DuelPriority = 0x100;
    public const ulong Duel1stTurnDraw = 0x200, Duel1FaceupField = 0x400, DuelReturnToDeckTriggers = 0x10000,
        DuelSpsummonOnceOldNegate = 0x40000, DuelCannotSummonOathOld = 0x80000;
    /// <summary> The Edison-era rules Omega plays, as EDOPro defines DUEL_MODE_MR1 (vendor/core-src/common.h):
    /// priority, a draw on the first turn, one face-up Field Spell, no Extra Monster Zone or Pendulum Zones, and
    /// the old rulings for once-per-turn Special Summons, return-to-deck triggers and summon oaths.
    /// </summary>
    public const ulong DuelModeEdison = DuelPriority | Duel1stTurnDraw | Duel1FaceupField | DuelSpsummonOnceOldNegate |
        DuelReturnToDeckTriggers | DuelCannotSummonOathOld | DuelStoreAttackReplays;

    /// <summary>
    /// No replay prompt: when their field changes during our attack (a monster revived by Call of the
    /// Haunted against a direct attack), the attack just ends and counts as made. Live Omega does this (CSV M8);
    /// without the flag the core asked a yes/no the bot never gets live. (The core's own flag let the monster attack again or change position:
    /// our engine counts the attack, processor.cpp.)
    /// </summary>
    public const ulong DuelStoreAttackReplays = 0x20000000;

    public const uint QueryCode = 0x1, QueryPosition = 0x2, QueryAlias = 0x4, QueryType = 0x8, QueryLevel = 0x10,
        QueryRank = 0x20, QueryAttribute = 0x40, QueryRace = 0x80, QueryAttack = 0x100, QueryDefense = 0x200,
        QueryBaseAttack = 0x400, QueryBaseDefense = 0x800, QueryReason = 0x1000, QueryReasonCard = 0x2000,
        QueryEquipCard = 0x4000, QueryTargetCard = 0x8000, QueryOverlayCard = 0x10000, QueryCounters = 0x20000,
        QueryOwner = 0x40000, QueryStatus = 0x80000, QueryIsPublic = 0x100000, QueryLScale = 0x200000,
        QueryRScale = 0x400000, QueryLink = 0x800000, QueryIsHidden = 0x1000000, QueryCover = 0x2000000,
        QueryEnd = 0x80000000;

    public const uint QueryAll = QueryCode | QueryPosition | QueryAlias | QueryType | QueryLevel | QueryRank |
        QueryAttribute | QueryRace | QueryAttack | QueryDefense | QueryBaseAttack | QueryBaseDefense | QueryReason |
        QueryReasonCard | QueryEquipCard | QueryTargetCard | QueryOverlayCard | QueryCounters | QueryOwner |
        QueryStatus | QueryIsPublic | QueryLScale | QueryRScale | QueryLink;
}

/// <summary>Engine message ids (MSG_*).</summary>
internal static class Msg
{
    public const byte Retry = 1, Hint = 2, Waiting = 3, Start = 4, Win = 5, UpdateData = 6, UpdateCard = 7,
        SelectBattleCmd = 10, SelectIdleCmd = 11, SelectEffectYn = 12, SelectYesNo = 13, SelectOption = 14,
        SelectCard = 15, SelectChain = 16, SelectPlace = 18, SelectPosition = 19, SelectTribute = 20, SortChain = 21,
        SelectCounter = 22, SelectSum = 23, SelectDisfield = 24, SortCard = 25, SelectUnselectCard = 26,
        ConfirmDeckTop = 30, ConfirmCards = 31, ShuffleDeck = 32, ShuffleHand = 33, NewTurn = 40, NewPhase = 41,
        Move = 50, PosChange = 53, Set = 54, Swap = 55, Summoning = 60, Summoned = 61, SpSummoning = 62,
        SpSummoned = 63, FlipSummoning = 64, FlipSummoned = 65, Chaining = 70, Chained = 71, ChainSolving = 72,
        ChainSolved = 73, ChainEnd = 74, ChainNegated = 75, ChainDisabled = 76, CardSelected = 80,
        RandomSelected = 81, BecomeTarget = 83, Draw = 90, Damage = 91, Recover = 92, Equip = 93, LpUpdate = 94,
        CardTarget = 96, CancelTarget = 97, PayLpCost = 100, Attack = 110, Battle = 111, AttackDisabled = 112,
        DamageStepStart = 113, DamageStepEnd = 114, TossCoin = 130, TossDice = 131, RockPaperScissors = 132,
        HandRes = 133, AnnounceRace = 140, AnnounceAttrib = 141, AnnounceCard = 142, AnnounceNumber = 143,
        CardHint = 160, PlayerHint = 165;

    public const byte HintSelectMsg = 3;
}
