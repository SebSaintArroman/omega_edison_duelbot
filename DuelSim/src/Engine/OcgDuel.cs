using System.Runtime.InteropServices;
using DuelSim.Data;
using DuelSim.Native;

namespace DuelSim.Engine;

/// <summary>
/// One duel inside the native engine. Not thread-safe: callers serialise access (DuelHost holds a lock around
/// every call). Script and card-data callbacks re-enter this object from inside native calls, on the same thread.
/// </summary>
internal sealed class OcgDuel : IDisposable
{
    // Delegates must outlive every native call that might invoke them: keep them in static fields.
    private static readonly OcgDataReader CardReaderDelegate = ReadCard;
    private static readonly OcgDataReaderDone CardReaderDoneDelegate = ReadCardDone;
    private static readonly OcgScriptReader ScriptReaderDelegate = ReadScript;
    private static readonly OcgLogHandler LogHandlerDelegate = HandleLog;

    private readonly CardStore _cards;
    private readonly ScriptStore _scripts;
    private GCHandle _self;
    private IntPtr _handle;
    private byte[] _searchMessages = Array.Empty<byte>();
    private byte[] _queryBuffer = Array.Empty<byte>();
    private byte[] _scriptBuffer = Array.Empty<byte>();

    public event Action<string>? EngineLog;

    public IntPtr Handle => _handle;

    private OcgDuel(CardStore cards, ScriptStore scripts)
    {
        _cards = cards;
        _scripts = scripts;
    }

    public static (int Major, int Minor) Version()
    {
        OcgApi.OCG_GetVersion(out int major, out int minor);
        return (major, minor);
    }

    public static OcgDuel Create(CardStore cards, ScriptStore scripts, ulong[] seed, ulong flags,
        int startingLp = 8000, int startingHand = 5, int drawPerTurn = 1)
    {

        var duel = new OcgDuel(cards, scripts);
        duel._self = GCHandle.Alloc(duel);
        var payload = GCHandle.ToIntPtr(duel._self);
        var options = new DuelOptions
        {
            Seed0 = seed[0], Seed1 = seed[1], Seed2 = seed[2], Seed3 = seed[3],
            Flags = flags,
            Team1StartingLp = (uint)startingLp, Team1StartingDraw = (uint)startingHand, Team1DrawPerTurn = (uint)drawPerTurn,
            Team2StartingLp = (uint)startingLp, Team2StartingDraw = (uint)startingHand, Team2DrawPerTurn = (uint)drawPerTurn,
            CardReader = Marshal.GetFunctionPointerForDelegate(CardReaderDelegate), Payload1 = payload,
            ScriptReader = Marshal.GetFunctionPointerForDelegate(ScriptReaderDelegate), Payload2 = payload,
            LogHandler = Marshal.GetFunctionPointerForDelegate(LogHandlerDelegate), Payload3 = payload,
            CardReaderDone = Marshal.GetFunctionPointerForDelegate(CardReaderDoneDelegate), Payload4 = payload,
            EnableUnsafeLibraries = 0,
        };
        int status = OcgApi.OCG_CreateDuel(out duel._handle, ref options);
        if (status != 0 || duel._handle == IntPtr.Zero)
        {
            duel.Dispose();
            throw new InvalidOperationException($"OCG_CreateDuel failed with status {status}.");
        }

        // The engine only asks for card scripts by itself; the shared helpers are loaded by the host.
        foreach (var baseScript in new[] { "constant.lua", "utility.lua" })
        {
            if (!duel.LoadScript(baseScript))
                throw new InvalidOperationException($"Could not load {baseScript} from {scripts.Root}.");
        }
        return duel;
    }

    public bool LoadScript(string name)
    {
        var bytes = _scripts.Read(name);
        if (bytes == null)
            return false;
        return OcgApi.OCG_LoadScript(_handle, bytes, (uint)bytes.Length, name) != 0;
    }

    /// <summary>Runs a generated script (e.g. a puzzle that lays out a position). False when the engine rejects it.</summary>
    public bool LoadScriptText(string name, string text)
    {
        var encoding = System.Text.Encoding.UTF8;
        // Most callers send generated ASCII Lua. Only count bytes when encoding needs more room.
        if (!encoding.TryGetBytes(text, _scriptBuffer, out int length))
        {
            Array.Resize(ref _scriptBuffer, Math.Max(_scriptBuffer.Length * 2, encoding.GetByteCount(text)));
            length = encoding.GetBytes(text, _scriptBuffer);
        }
        return OcgApi.OCG_LoadScript(_handle, _scriptBuffer, (uint)length, name) != 0;
    }

    public void AddCard(int team, int code, uint location, uint sequence = 0, uint position = Ocg.PosFaceDownDefense)
    {
        var info = new NewCardInfo
        {
            Team = (byte)team,
            Duelist = 0,
            Code = (uint)code,
            Controller = (byte)team,
            Location = location,
            Sequence = sequence,
            Position = position,
        };
        OcgApi.OCG_DuelNewCard(_handle, ref info);
    }

    public void Start() => OcgApi.OCG_StartDuel(_handle);

    private static readonly Lazy<bool> MidTurnExports = new(() =>
    {
        try
        {
            Version(); // loads ocgcore
            if (!NativeLibrary.TryLoad("ocgcore", typeof(OcgDuel).Assembly, null, out var lib))
                return false;
            return new[] { "OCG_StartDuelAt", "OCG_DuelMoveCardSilent", "OCG_DuelRemoveCardSilent", "OCG_DuelSetCardTurnState",
                           "OCG_DuelAddCardBattle", "OCG_DuelGhostResolve" }.All(name => NativeLibrary.TryGetExport(lib, name, out _));
        }
        catch
        {
            return false;
        }
    });

    /// <summary>The loaded ocgcore.dll is our modified engine (engine-patches/duelsim-mid-turn.patch): StartAt, the silent edits,
    /// the turn state and ghost resolution are there. The shipped, unmodified DLL: false (calling them would throw).</summary>
    public static bool SupportsMidTurn => MidTurnExports.Value;

    /// <summary>Where in its phase a duel started with StartAt begins.</summary>
    public enum PhaseEntry : byte
    {
        /// <summary>The phase is open: its start events already happened.</summary>
        Open = 0,
        /// <summary>At the phase's start: its start events (and the Draw Phase's draw) still to come.</summary>
        Start = 1,
        /// <summary>At the phase's end: its end-of-phase triggers and chain windows first (Gladiator Beasts at the end of the
        /// Battle Phase).</summary>
        End = 2,
    }

    /// <summary>Instead of Start: the duel begins inside turn <paramref name="turn"/> of <paramref name="turnPlayer"/>, in
    /// <paramref name="phase"/> (Ocg.Phase*: any phase but the Damage Step) at <paramref name="entry"/>, with the board as
    /// placed. <paramref name="phaseAfterBattle"/>: where an ending Battle Phase goes (Main Phase 2 or the End Phase). False
    /// when unsupported.</summary>
    public bool StartAt(int turnPlayer, int turn, uint phase, PhaseEntry entry = PhaseEntry.Open, int normalSummonsUsed = 0,
        int battlePhasesDone = 0, uint phaseAfterBattle = Ocg.PhaseMain2) =>
        OcgApi.OCG_StartDuelAt(_handle, (byte)turnPlayer, (uint)turn, phase, (byte)entry,
            (uint)normalSummonsUsed, (uint)battlePhasesDone, phaseAfterBattle) != 0;

    /// <summary>Moves a card with no game action (no event, trigger, message or shuffle). False when there is no such card
    /// or the target zone is unusable.</summary>
    public bool MoveSilently(int controller, uint location, uint sequence, int toController, uint toLocation, uint toSequence, uint toPosition) =>
        OcgApi.OCG_DuelMoveCardSilent(_handle, (byte)controller, location, sequence, (byte)toController, toLocation, toSequence, toPosition) != 0;

    /// <summary>A card's state from earlier in this turn: the turn it arrived where it is (Card.GetTurnID; 0 = unknown) and
    /// its attack declarations. Statuses and flags are set from Lua (Card.SetStatus, Card.RegisterFlagEffect).</summary>
    public bool SetCardTurnState(int controller, uint location, uint sequence, int arrivalTurn, int attacksDeclared = 0) =>
        OcgApi.OCG_DuelSetCardTurnState(_handle, (byte)controller, location, sequence, (uint)arrivalTurn, (uint)attacksDeclared) != 0;

    /// <summary>What a card's battles this turn were. Kind bits: 1 attack declared, 2 attacked, 4 battled (both sides).</summary>
    [Flags]
    public enum BattleKind : uint { Declared = 1, Attacked = 2, Battled = 4, All = 7 }

    /// <summary>Records a battle of this turn: the card at (controller, location, sequence) against another card
    /// (<paramref name="otherLocation"/> 0 = a direct attack).</summary>
    public bool AddCardBattle(int controller, uint location, uint sequence, int otherController, uint otherLocation, uint otherSequence, BattleKind kind) =>
        OcgApi.OCG_DuelAddCardBattle(_handle, (byte)controller, location, sequence, (byte)otherController, otherLocation, otherSequence, (uint)kind) != 0;

    /// <summary>
    /// Ghost resolution: the effect (by description, aux.Stringid code; 0 = the card's only effect with an operation) of the
    /// card at (controller, location, sequence) resolves again for <paramref name="player"/> with every game action
    /// suppressed (the board is already in its after-state), so what it registers (lingering effects, flags) lands on the
    /// board. Targets are where they are now. Queued: runs at the next Process, before a following StartAt's turn.
    /// </summary>
    public bool GhostResolve(int controller, uint location, uint sequence, long description, int player,
        IReadOnlyList<(int Controller, uint Location, uint Sequence)> targets, int targetParam = 0)
    {
        var flat = new uint[targets.Count * 3];
        for (int i = 0; i < targets.Count; i++)
        {
            flat[i * 3] = (uint)targets[i].Controller;
            flat[i * 3 + 1] = targets[i].Location;
            flat[i * 3 + 2] = targets[i].Sequence;
        }
        return OcgApi.OCG_DuelGhostResolve(_handle, (byte)controller, location, sequence, (ulong)description, (byte)player,
            flat, (uint)targets.Count, targetParam) != 0;
    }

    /// <summary>Takes a card out of the duel with no game action.</summary>
    public bool RemoveSilently(int controller, uint location, uint sequence) =>
        OcgApi.OCG_DuelRemoveCardSilent(_handle, (byte)controller, location, sequence) != 0;

    /// <summary>An empty field with these cards made ahead (dealt by the next puzzle's Debug.AddCard), and the whole duel saved: Restore goes
    /// back to it. Bytes saved, 0 = the engine can't.</summary>
    public long PoolAndSave(uint[] codes, ulong flags)
    {
        OcgApi.OCG_DuelsimPool(_handle, codes, (uint)codes.Length, flags);
        return (long)OcgApi.OCG_DuelsimSave(_handle);
    }

    /// <summary>Back to the saved duel, with a new random seed (nothing saved: only the seed).</summary>
    public long Restore(ulong[] seed) => (long)OcgApi.OCG_DuelsimRestore(_handle, seed);

    public int Process() => OcgApi.OCG_DuelProcess(_handle);

    public byte[] GetMessages()
    {
        var ptr = OcgApi.OCG_DuelGetMessage(_handle, out uint length);
        return OcgApi.Copy(ptr, length);
    }

    /// <summary>Reads messages into duel-owned storage. Consume them before reading the next batch.</summary>
    public ArraySegment<byte> GetSearchMessages()
    {
        var ptr = OcgApi.OCG_DuelGetMessage(_handle, out uint length);
        int count = CopyToBuffer(ptr, length, ref _searchMessages);
        return new ArraySegment<byte>(_searchMessages, 0, count);
    }

    public void SetResponse(byte[] response) => OcgApi.OCG_DuelSetResponse(_handle, response, (uint)response.Length);

    public uint QueryCount(int team, uint location) => OcgApi.OCG_DuelQueryCount(_handle, (byte)team, location);

    public CardQuery? Query(int controller, uint location, uint sequence, uint flags, uint overlaySequence = 0)
    {
        if (SupportsQuickReads && (location & Ocg.LocOverlay) == 0 && sequence != EverySlot)
        {
            if (OcgApi.OCG_DuelsimCards(_handle, (byte)controller, location, sequence, flags, _blocks, (uint)_blocks.Length) == 0)
                return null;
            if (FromBlock(_blocks[0], out var quick))
                return quick;
        }
        var info = new QueryInfo { Flags = flags, Controller = (byte)controller, Location = location, Sequence = sequence, OverlaySequence = overlaySequence };
        var ptr = OcgApi.OCG_DuelQuery(_handle, out uint length, ref info);
        int count = CopyToBuffer(ptr, length, ref _queryBuffer);
        return count == 0 ? null : CardQuery.Read(new MessageReader(_queryBuffer, 0, count));
    }

    public List<CardQuery?> QueryLocation(int controller, uint location, uint flags)
    {
        if (SupportsQuickReads)
        {
            int slots = (int)OcgApi.OCG_DuelsimCards(_handle, (byte)controller, location, EverySlot, flags, _blocks, (uint)_blocks.Length);
            if (slots > _blocks.Length)
            {
                _blocks = new CardBlock[slots];
                slots = (int)OcgApi.OCG_DuelsimCards(_handle, (byte)controller, location, EverySlot, flags, _blocks, (uint)_blocks.Length);
            }
            var cards = new List<CardQuery?>(slots);
            while (cards.Count < slots && FromBlock(_blocks[cards.Count], out var quick))
                cards.Add(quick);
            if (cards.Count == slots)
                return cards;
        }
        int count = ReadLocationToBuffer(controller, location, flags);
        return CardQuery.ReadLocation(_queryBuffer, count);
    }

    /// <summary>The engine's quick reads (the modified engine from 2026-12-02): a pile's codes (OCG_DuelsimCodes) and Debug.AddCards.</summary>
    public static bool SupportsQuickReads => QuickReads.Value;

    private static readonly Lazy<bool> QuickReads = new(() =>
        SupportsMidTurn && NativeLibrary.TryLoad("ocgcore", typeof(OcgDuel).Assembly, null, out var lib) &&
        NativeLibrary.TryGetExport(lib, "OCG_DuelsimCodes", out _) && NativeLibrary.TryGetExport(lib, "OCG_DuelsimCards", out _));

    private CardBlock[] _blocks = new CardBlock[16];
    private const uint EverySlot = 0xffffffff;

    /// <summary>The card of a block as a query gives it. False: it has lists (targets, overlays, counters), which only a query gives.</summary>
    private static bool FromBlock(in CardBlock b, out CardQuery? card)
    {
        card = null;
        if (b.Present == 0)
            return true;
        if (b.Lists != 0)
            return false;
        card = new CardQuery
        {
            Code = b.Code, Position = b.Position, Alias = b.Alias, Type = b.Type, Level = b.Level, Rank = b.Rank, Attribute = b.Attribute,
            Race = b.Race, Attack = b.Attack, Defense = b.Defense, BaseAttack = b.BaseAttack, BaseDefense = b.BaseDefense, Reason = b.Reason,
            Owner = b.Owner, Status = b.Status, IsPublic = b.IsPublic != 0, LScale = b.LScale, RScale = b.RScale, LinkRating = b.Link,
            LinkMarker = b.LinkMarker,
            ReasonCard = b.ReasonLocation == 0 ? null : new LocInfo((byte)b.ReasonController, (byte)b.ReasonLocation, b.ReasonSequence, b.ReasonPosition),
            EquipTarget = b.EquipLocation == 0 ? null : new LocInfo((byte)b.EquipController, (byte)b.EquipLocation, b.EquipSequence, b.EquipPosition),
        };
        return true;
    }

    private int[] _codes = new int[128];

    /// <summary>The codes of a pile (hand, graveyard, banished, Extra Deck, deck), in the engine's order.</summary>
    public int[] PileCodes(int controller, uint location)
    {
        if (!SupportsQuickReads)
            return QueryLocationCodes(controller, location).Where(code => code.HasValue).Select(code => code.GetValueOrDefault()).ToArray();
        int count = (int)OcgApi.OCG_DuelsimCodes(_handle, (byte)controller, location, _codes, (uint)_codes.Length);
        if (count > _codes.Length)
        {
            _codes = new int[count];
            OcgApi.OCG_DuelsimCodes(_handle, (byte)controller, location, _codes, (uint)count);
        }
        return _codes.AsSpan(0, count).ToArray();
    }

    public List<int?> QueryLocationCodes(int controller, uint location)
    {
        int count = ReadLocationToBuffer(controller, location, Ocg.QueryCode);
        return CardQuery.ReadLocationCodes(_queryBuffer, count);
    }

    private int ReadLocationToBuffer(int controller, uint location, uint flags)
    {
        var info = new QueryInfo { Flags = flags, Controller = (byte)controller, Location = location };
        var ptr = OcgApi.OCG_DuelQueryLocation(_handle, out uint length, ref info);
        return CopyToBuffer(ptr, length, ref _queryBuffer);
    }

    private static int CopyToBuffer(IntPtr ptr, uint length, ref byte[] buffer)
    {
        if (ptr == IntPtr.Zero || length == 0)
            return 0;
        int count = checked((int)length);
        if (count > buffer.Length)
            buffer = new byte[Math.Max(count, buffer.Length * 2)];
        Marshal.Copy(ptr, buffer, 0, count);
        return count;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            OcgApi.OCG_DestroyDuel(_handle);
            _handle = IntPtr.Zero;
        }
        if (_self.IsAllocated)
            _self.Free();
    }

    private static OcgDuel From(IntPtr payload) => (OcgDuel)GCHandle.FromIntPtr(payload).Target!;

    private static void ReadCard(IntPtr payload, uint code, IntPtr data)
    {
        var duel = From(payload);
        var card = duel._cards.Get((int)code);
        Marshal.WriteInt32(data, CardDataLayout.Code, (int)code);
        if (card == null)
        {
            duel.EngineLog?.Invoke($"card data missing for {code}");
            for (int offset = 4; offset < 52; offset += 4)
                Marshal.WriteInt32(data, offset, 0);
            Marshal.WriteIntPtr(data, CardDataLayout.SetCodes, AllocSetCodes(Array.Empty<ushort>()));
            return;
        }
        Marshal.WriteInt32(data, CardDataLayout.Alias, card.Alias);
        Marshal.WriteIntPtr(data, CardDataLayout.SetCodes, AllocSetCodes(card.SetCodes().ToArray()));
        Marshal.WriteInt32(data, CardDataLayout.Type, card.Type);
        Marshal.WriteInt32(data, CardDataLayout.Level, card.Level);
        Marshal.WriteInt32(data, CardDataLayout.Attribute, card.Attribute);
        Marshal.WriteInt64(data, CardDataLayout.Race, card.Race);
        Marshal.WriteInt32(data, CardDataLayout.Attack, card.Attack);
        Marshal.WriteInt32(data, CardDataLayout.Defense, card.RealDefense);
        Marshal.WriteInt32(data, CardDataLayout.LScale, card.LScale);
        Marshal.WriteInt32(data, CardDataLayout.RScale, card.RScale);
        Marshal.WriteInt32(data, CardDataLayout.LinkMarker, card.LinkMarker);
    }

    private static IntPtr AllocSetCodes(ushort[] codes)
    {
        // Zero-terminated uint16 array; freed in ReadCardDone once the engine has copied it.
        var ptr = Marshal.AllocHGlobal((codes.Length + 1) * sizeof(ushort));
        for (int i = 0; i < codes.Length; i++)
            Marshal.WriteInt16(ptr, i * 2, (short)codes[i]);
        Marshal.WriteInt16(ptr, codes.Length * 2, 0);
        return ptr;
    }

    private static void ReadCardDone(IntPtr payload, IntPtr data)
    {
        var setCodes = Marshal.ReadIntPtr(data, CardDataLayout.SetCodes);
        if (setCodes != IntPtr.Zero)
            Marshal.FreeHGlobal(setCodes);
    }

    private static int ReadScript(IntPtr payload, IntPtr duelHandle, IntPtr namePtr)
    {
        var duel = From(payload);
        var name = Marshal.PtrToStringAnsi(namePtr) ?? string.Empty;
        var bytes = duel._scripts.Read(name);
        if (bytes == null)
            return 0;
        return OcgApi.OCG_LoadScript(duelHandle, bytes, (uint)bytes.Length, name);
    }

    private static void HandleLog(IntPtr payload, IntPtr text, int type)
    {
        var duel = From(payload);
        var message = Marshal.PtrToStringAnsi(text) ?? string.Empty;
        string kind = type switch { 0 => "error", 1 => "script", 2 => "debug", _ => "log" };
        duel.EngineLog?.Invoke($"[{kind}] {message}");
    }
}
