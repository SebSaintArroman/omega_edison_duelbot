using BotTest.Decks;
using BotTest.Game.AI.Brains;
using BotTest.Utils;
using OmegaBotWrapper;
using OmegaBotWrapper.Logging;

namespace BotTest.Web;

public sealed class BotControlService
{
    private const int MaxLogEntries = 16;

    private readonly object _sync = new();
    private readonly IReadOnlyList<FormatOption> _formatOptions;

    private string _selectedFormat;
    private string _selectedDeckId;
    private string _selectedDeckName;
    private bool _isBusy;
    private string _status = "Ready";
    private string _statusDetail = "Choose a format and a deck to start the duel.";
    private DateTimeOffset _lastUpdated = DateTimeOffset.Now;
    private readonly List<LogEntry> _logs = new();
    private CancellationTokenSource? _cts;

    /// <summary>The deck option that picks one of the real decks at random when the duel starts.</summary>
    public const string RandomDeckId = "random";
    private const string RandomDeckName = "Random deck";

    // The duel running now (for comments: its log and decision number), and the last duel's log once it's over.
    private DuelBotWrapper? _currentBot;
    private string? _lastLogPath;
    private int _lastDecision;
    private DeckSelection? _lastPlayed;
    private readonly Random _random = new();

    private readonly DuelComments _comments = new();

    public BotControlService()
    {
        RegisterCardNamesForLogs();
        Directory.CreateDirectory(DuelLogOptions.Directory);
        DeckBotBrain.RejoinMemoryPath = Path.Combine(DuelLogOptions.Directory, "rejoin-memory.json");
        // Master Duel only, with "Random deck" first.
        _formatOptions = DeckCatalog.Definitions
            .GroupBy(deck => new { deck.FormatId, deck.FormatName })
            .Select(group => new FormatOption(group.Key.FormatId, group.Key.FormatName,
                group.Select(deck => new DeckOptionDto(deck.DeckId, deck.DeckName, deck.AssetDeckId)).ToArray()))
            .Where(format => format.Id == "MasterDuel")
            .Select(format => format with { Decks = format.Decks.Prepend(new DeckOptionDto(RandomDeckId, RandomDeckName)).ToArray() })
            .ToArray();

        var defaultFormat = _formatOptions.First();
        var defaultDeck = defaultFormat.Decks.First();

        _selectedFormat = defaultFormat.Id;
        _selectedDeckId = defaultDeck.Id;
        _selectedDeckName = defaultDeck.Name;

        AddLog("Panel initialized. Auto-start is on: the bot fills the next Omega bot slot that waits for a deck.", "system");
        _ = Task.Run(AutoLoopAsync);
    }

    // ---------------------------------------------------------------- auto-start

    /// <summary>Whether the bot fills Omega's waiting bot slots by itself (on by default; the page's button pauses it).</summary>
    private volatile bool _autoEnabled = true;

    /// <summary>How often the auto-start looks for a waiting bot slot (ms).</summary>
    private const int AutoPollMs = 3000;

    public CommandResult SetAuto(bool enabled)
    {
        _autoEnabled = enabled;
        AddLog(enabled ? "Auto-start resumed." : "Auto-start paused: the bot won't take new bot slots (a duel underway plays on).", "system");
        lock (_sync)
            if (!_isBusy)
            {
                _status = enabled ? "Waiting" : "Paused";
                _statusDetail = enabled ? string.Empty : "Auto-start is paused. Press Resume to let the bot take the next bot slot.";
                _lastUpdated = DateTimeOffset.Now;
            }
        return CommandResult.Ok(enabled ? "Auto-start on." : "Auto-start paused.");
    }

    // ---------------------------------------------------------------- max thinking time

    private static int MaxThinkSeconds => Math.Max(1, DeckBotBrain.MaxThinkMs.Base / 1000);
    private static int ThinkSeconds => DeckBotBrain.ThinkLimitOverrideMs is int ms ? Math.Min(ms / 1000, MaxThinkSeconds) : MaxThinkSeconds;

    /// <summary>The most the bot thinks on a decision; from its next decision on, mid-duel too. The full time removes the limit.</summary>
    public CommandResult SetThinkSeconds(int seconds)
    {
        seconds = Math.Clamp(seconds, 1, MaxThinkSeconds);
        DeckBotBrain.ThinkLimitOverrideMs = seconds < MaxThinkSeconds ? seconds * 1000 : null;
        AddLog($"Max thinking time: {seconds} s.", "system");
        return CommandResult.Ok($"Max thinking time: {seconds} s.");
    }

    /// <summary>
    /// Every few seconds: when nothing runs and auto-start is on, try to fill a waiting bot slot with the selected deck
    /// (Random draws a deck each duel). A duel over, the loop picks up the next slot by itself.
    /// </summary>
    private async Task AutoLoopAsync()
    {
        while (true)
        {
            try
            {
                await Task.Delay(AutoPollMs);
                if (!_autoEnabled)
                    continue;
                if (!IsBusyNow() && await TryRejoinAsync(auto: true) is { } rejoined)
                {
                    await rejoined;
                    continue;
                }
                Task run;
                lock (_sync)
                {
                    if (_isBusy)
                        continue;
                    var selection = Resolve(new DeckSelection(_selectedFormat, _selectedDeckId, _selectedDeckName));
                    run = StartDuelLocked(selection, requestRematch: false, auto: true);
                }
                await run;
            }
            catch
            {
                // The loop must never stop: a failed attempt waits for the next poll.
            }
        }
    }

    // ---------------------------------------------------------------- rejoin

    // The auto-start's takeovers of one and the same prompt: it gives up after a few (the button still works).
    private (int Turn, OmegaBotWrapper.Enum.BotState State) _rejoinedAt;
    private int _rejoinsThere;
    private const int MaxAutoRejoins = 3;

    /// <summary>A duel is being played (or waited for) now.</summary>
    internal bool IsBusyNow()
    {
        lock (_sync)
            return _isBusy;
    }

    /// <summary>The run of a duel underway whose seat waits for an answer nobody gives, taken over with its own deck; null: there's none.</summary>
    private async Task<Task?> TryRejoinAsync(bool auto)
    {
        (int BotID, string DeckHash, int Turn, OmegaBotWrapper.Enum.BotState State)? found;
        try { found = await DuelBotWrapper.FindUnansweredSeat(); }
        catch { return null; }
        if (found is not { } seat || string.IsNullOrEmpty(seat.DeckHash))
            return null;
        var deck = DeckCatalog.Definitions.FirstOrDefault(d => d.DeckHash.ToSafeB64() == seat.DeckHash.ToSafeB64());
        if (deck is null)
            return null;
        lock (_sync)
        {
            if (_isBusy)
                return null;
            if (auto)
            {
                _rejoinsThere = _rejoinedAt == (seat.Turn, seat.State) ? _rejoinsThere + 1 : 1;
                _rejoinedAt = (seat.Turn, seat.State);
                if (_rejoinsThere > MaxAutoRejoins)
                {
                    if (_rejoinsThere == MaxAutoRejoins + 1)
                        AddLog($"Stopped rejoining by itself: {MaxAutoRejoins} tries at the same decision failed. Press Rejoin duel to try again.", "error");
                    return null;
                }
            }
            string note = $"Rejoining the duel underway (turn {seat.Turn}, {seat.State}) with {deck.DeckName}.";
            AddLog(note, "system");
            Console.WriteLine($"[Rejoin] {note}");
            return StartDuelLocked(new DeckSelection(deck.FormatId, deck.DeckId, deck.DeckName), requestRematch: false, rejoinBotId: seat.BotID);
        }
    }

    public async Task<CommandResult> RejoinDuel()
    {
        if (IsBusyNow())
            return CommandResult.Fail("The bot is already dueling or connecting. Try again in a moment.");
        return await TryRejoinAsync(auto: false) is null
            ? CommandResult.Fail("No duel to rejoin: no bot seat is mid-duel and waiting for a move with one of these decks.")
            : CommandResult.Ok("Rejoining the duel.");
    }

    public OptionsResponse GetOptions() => new(_formatOptions, _selectedFormat, _selectedDeckId);

    public BotStateResponse GetState()
    {
        lock (_sync)
        {
            return new BotStateResponse(
                _selectedFormat,
                _selectedDeckId,
                _selectedDeckName,
                _isBusy,
                _status,
                _statusDetail,
                _lastUpdated,
                _logs.ToArray(),
                _autoEnabled,
                ThinkSeconds,
                MaxThinkSeconds);
        }
    }

    public CommandResult UpdateSelection(string format, string deckId)
    {
        lock (_sync)
        {
            if (_isBusy)
            {
                return CommandResult.Fail("Wait for the current match to finish before changing your selection.");
            }

            var formatOption = _formatOptions.FirstOrDefault(option => option.Id.Equals(format, StringComparison.OrdinalIgnoreCase));
            if (formatOption is null)
            {
                return CommandResult.Fail("Invalid format.");
            }

            var deckOption = formatOption.Decks.FirstOrDefault(option => option.Id.Equals(deckId, StringComparison.OrdinalIgnoreCase));
            if (deckOption is null)
            {
                return CommandResult.Fail("Invalid deck for the selected format.");
            }

            _selectedFormat = formatOption.Id;
            _selectedDeckId = deckOption.Id;
            _selectedDeckName = deckOption.Name;
            _status = "Ready";
            _statusDetail = $"Selection ready: {deckOption.Name} in {formatOption.Name}.";
            _lastUpdated = DateTimeOffset.Now;

            AddLog($"Selected deck: {deckOption.Name} ({formatOption.Name}).", "system");

            return CommandResult.Ok("Updated selection.");
        }
    }

    public CommandResult StartDuel()
    {
        DeckSelection selection;

        lock (_sync)
        {
            if (_isBusy)
            {
                return CommandResult.Fail("A duel is already underway.");
            }

            selection = Resolve(new DeckSelection(_selectedFormat, _selectedDeckId, _selectedDeckName));
            _status = "Connecting";
            _statusDetail = $"Connecting the bot to the deck {selection.DeckName}...";
            _lastUpdated = DateTimeOffset.Now;
            AddLog($"Starting the duel with {selection.DeckName}.", "system");
            _ = StartDuelLocked(selection, requestRematch: false);
        }

        return CommandResult.Ok("Duel started.");
    }

    public CommandResult RequestRematch()
    {
        DeckSelection selection;

        lock (_sync)
        {
            if (_isBusy)
            {
                return CommandResult.Fail("Wait for the current flow to finish before requesting a rematch.");
            }

            // A rematch keeps the deck just played, unless "Random deck" is the selection: then each rematch draws
            // again too.
            selection = _selectedDeckId == RandomDeckId
                ? Resolve(new DeckSelection(_selectedFormat, _selectedDeckId, _selectedDeckName))
                : _lastPlayed ?? Resolve(new DeckSelection(_selectedFormat, _selectedDeckId, _selectedDeckName));
            _status = "Rematch";
            _statusDetail = "Requesting rematch and preparing a new connection...";
            _lastUpdated = DateTimeOffset.Now;
            AddLog("Requesting rematch.", "system");
            _ = StartDuelLocked(selection, requestRematch: true);
        }

        return CommandResult.Ok("Rematch requested.");
    }

    private Task StartDuelLocked(DeckSelection selection, bool requestRematch, bool auto = false, int? rejoinBotId = null)
    {
        _isBusy = true;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        return Task.Run(() => ExecuteDuelAsync(selection, requestRematch, token, auto, rejoinBotId));
    }

    public CommandResult ResetSelection()
    {
        lock (_sync)
        {
            if (_isBusy)
            {
                return CommandResult.Fail("Cannot reset while a duel is in progress.");
            }

            _status = "Ready";
            _statusDetail = "Selection kept. You can switch decks or start a new duel.";
            _lastUpdated = DateTimeOffset.Now;
            AddLog("Panel ready for a new duel.", "system");

            return CommandResult.Ok("Panel reset.");
        }
    }

    public CommandResult ClearRecentEvents()
    {
        lock (_sync)
        {
            _logs.Clear();
            TerminalCapture.Clear();
            _lastUpdated = DateTimeOffset.Now;
            return CommandResult.Ok("Recent events cleared.");
        }
    }

    // "Random deck" becomes one of the real decks (chosen when the duel starts).
    private DeckSelection Resolve(DeckSelection selection)
    {
        if (selection.DeckId != RandomDeckId)
            return selection;
        var decks = _formatOptions.First(f => f.Id == selection.FormatId).Decks.Where(d => d.Id != RandomDeckId).ToList();
        var deck = decks[_random.Next(decks.Count)];
        Console.WriteLine($"[Random deck] drew {deck.Name}"); // engine chatter on the page
        return new DeckSelection(selection.FormatId, deck.Id, deck.Name);
    }

    /// <summary>
    /// Saves a bug report / comment with where it points: the current duel's log (or the last one), the decision number
    /// written last ("#NNN" in the .log) and the .log line count, so it can be found later.
    /// </summary>
    public CommandResult AddComment(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return CommandResult.Fail("Write a comment first.");
        string? basePath;
        int decision;
        string deck;
        lock (_sync)
        {
            basePath = _currentBot?.DuelLog?.CurrentLogPath ?? _lastLogPath;
            decision = _currentBot?.DuelLog?.DecisionCount ?? _lastDecision;
            deck = _lastPlayed?.DeckName ?? _selectedDeckName;
        }
        var entry = _comments.Save(text.Trim(), deck, basePath, decision);
        AddLog($"Comment saved{(entry.Decision is int d ? $" at decision #{d:000}" : "")}{(entry.LogFile != null ? $" in {entry.LogFile}" : "")}.", "system");
        return CommandResult.Ok("Comment saved.");
    }

    public bool ChangeComment(DateTimeOffset timestamp, string? text) => _comments.Change(timestamp, text);

    /// <summary>The saved comments, newest first.</summary>
    public IReadOnlyList<CommentEntry> GetComments(int max = 50) => _comments.Read(max);

    /// <summary>
    /// Gives the duel logger readable card names: deck *CardId constants first, then the card-list enums.
    /// </summary>
    private static void RegisterCardNamesForLogs()
    {
        var assembly = typeof(BotControlService).Assembly;
        CardNames.RegisterConstantsFromAssembly(assembly, "CardId");
        foreach (var enumType in assembly.GetTypes().Where(t => t.IsEnum && t.Namespace == "BotTest.Game.AI.Enums"))
            CardNames.RegisterEnum(enumType);
    }

    private string? _shownScoringProblem;

    /// <summary>Why the scoring table can't be used with this build, or null when it fits.</summary>
    private static string? ScoringProblem(DeckSelection selection)
    {
        try
        {
            DeckCatalog.CheckScoring(selection.FormatId, selection.DeckId);
            return null;
        }
        catch (Exception ex)
        {
            return $"Scoring table doesn't match this build: rebuild and restart the bot. Not playing. ({ex.Message})";
        }
    }

    /// <param name="auto">Started by the auto-start loop: no free bot slot is the normal wait, not an error (nothing logged).</param>
    private async Task ExecuteDuelAsync(DeckSelection selection, bool requestRematch, CancellationToken ct = default, bool auto = false,
        int? rejoinBotId = null)
    {
        DuelBotWrapper? bot = null;

        void OnMessageLogged(string message)
        {
            AddLog(message, "engine");
            bot?.LogNote(message);
        }

        // Each decision with its reasons, printed to the terminal (and the panel log).
        void OnDecisionNarrated(string summary)
        {
            var original = Console.ForegroundColor;
            Console.ForegroundColor = ConsoleColor.White;
            Console.WriteLine(summary);
            Console.ForegroundColor = original;
            AddLog(summary, "decision");
        }

        ConsoleUtils.MessageLogged += OnMessageLogged;
        DuelLogger.DecisionNarrated += OnDecisionNarrated;

        try
        {
            // Before anything goes to Omega: a table that doesn't fit this build means no duel.
            if (ScoringProblem(selection) is { } problem)
            {
                UpdateStatus("Error", problem);
                // Auto-start comes back every few seconds: say it once.
                if (!auto || problem != _shownScoringProblem)
                {
                    AddLog(problem, "error");
                    Console.WriteLine($"[Scoring table] {problem}");
                }
                _shownScoringProblem = problem;
                return;
            }

            if (requestRematch)
            {
                UpdateStatus("Rematch", "Sending the rematch request to Omega...");
                await DuelBotWrapper.RematchDuel();
                AddLog("Rematch request sent.", "system");
                await Task.Delay(500, ct);
            }

            bot = DeckCatalog.CreateBot(selection.FormatId, selection.DeckId);
            lock (_sync)
            {
                _currentBot = bot;
                _lastPlayed = selection;
            }

            if (!auto)
                UpdateStatus("Connecting", $"Trying to connect the bot using {selection.DeckName}...");
            bool connected = true;
            if (rejoinBotId is int seat)
                bot.Rejoin(seat);
            else
                connected = await bot.Connect(ct: ct);

            if (!connected && bot.LastConnectProblem is string refused)
            {
                // Not "no slot yet": Omega refused this deck. Shown every time, so a deck that never plays is visible.
                AddLog($"{refused}. Check its deck code in DeckManager.", "error");
                Console.WriteLine($"[Connect] {refused}");
                if (auto)
                    return; // the next poll draws again
            }
            if (!connected && auto)
            {
                    UpdateStatus("Waiting", string.Empty);
                return;
            }
            if (auto)
                AddLog($"Bot slot found: starting the duel with {selection.DeckName}.", "system");
            if (!connected)
            {
                UpdateStatus("Connection failed", "No bot slot is available or Omega did not respond as expected.");
                AddLog("Failed to connect to the bot.", "error");
                return;
            }

            UpdateStatus("Dueling", $"Bot is dueling with {selection.DeckName}. Follow the match in Omega.");
            AddLog("Bot connected successfully.", "system");
            AddLog($"Duel logs folder: {DuelLogOptions.Directory}", "system");

            await bot.Start(ct);

            UpdateStatus("Finished", _autoEnabled ? "The duel is over. Auto-start takes the next bot slot by itself." : "The duel is over. Auto-start is paused.");
            AddLog("Duel finished.", "system");
            if (bot.DuelLog?.CurrentLogPath is string logPath)
                AddLog($"Duel log saved: {logPath}.log", "system");
        }
        catch (Exception ex)
        {
            UpdateStatus("Error", $"An error occurred during execution: {ex.Message}");
            AddLog($"Error: {ex.Message}", "error");
        }
        finally
        {
            ConsoleUtils.MessageLogged -= OnMessageLogged;
            DuelLogger.DecisionNarrated -= OnDecisionNarrated;

            lock (_sync)
            {
                if (bot?.DuelLog is { } duelLog)
                {
                    _lastLogPath = duelLog.CurrentLogPath ?? _lastLogPath;
                    _lastDecision = duelLog.DecisionCount;
                }
                _currentBot = null;
                _isBusy = false;
                _cts?.Dispose();
                _cts = null;
                _lastUpdated = DateTimeOffset.Now;
            }
        }
    }

    public CommandResult StopDuel()
    {
        lock (_sync)
        {
            if (!_isBusy || _cts == null)
                return CommandResult.Fail("No duel is currently running.");
            _cts.Cancel();
            AddLog("Stop requested.", "system");
            return CommandResult.Ok("Stop signal sent to the bot.");
        }
    }

    private void UpdateStatus(string status, string detail)
    {
        lock (_sync)
        {
            _status = status;
            _statusDetail = detail;
            _lastUpdated = DateTimeOffset.Now;
        }
    }

    private void AddLog(string message, string kind = "info")
    {
        lock (_sync)
        {
            _logs.Insert(0, new LogEntry(DateTimeOffset.Now, message, kind));
            if (_logs.Count > MaxLogEntries)
            {
                _logs.RemoveRange(MaxLogEntries, _logs.Count - MaxLogEntries);
            }
        }
    }
}

public sealed record SelectionRequest(string Format, string DeckId);

public sealed record CommentRequest(string Text);

/// <summary>A saved comment: what was written, when, and where in which duel log it points (decision "#NNN", .log line).</summary>
public sealed record CommentEntry(DateTimeOffset Timestamp, string Text, string Deck, string? LogFile, int? Decision, int? Line);

public sealed record CommandResult(bool Success, string Message)
{
    public static CommandResult Ok(string message) => new(true, message);

    public static CommandResult Fail(string message) => new(false, message);
}

public sealed record OptionsResponse(
    IReadOnlyList<FormatOption> Formats,
    string SelectedFormat,
    string SelectedDeckId);

public sealed record BotStateResponse(
    string SelectedFormat,
    string SelectedDeckId,
    string SelectedDeckName,
    bool IsBusy,
    string Status,
    string StatusDetail,
    DateTimeOffset LastUpdated,
    IReadOnlyList<LogEntry> Logs,
    bool AutoEnabled = true,
    int ThinkSeconds = 30,
    int MaxThinkSeconds = 30);

public sealed record FormatOption(string Id, string Name, IReadOnlyList<DeckOptionDto> Decks);

public sealed record DeckOptionDto(string Id, string Name, string? AssetDeckId = null);

public sealed record LogEntry(DateTimeOffset Timestamp, string Message, string Kind);

internal sealed record DeckSelection(string FormatId, string DeckId, string DeckName);
