namespace BotTest.Web;

/// <summary>
/// Ties the bot's life to the AI Room page: the launcher starts the bot without a console window, and closing the page
/// (the last one, when several are open) stops the bot.
/// <para>Each page polls /api/terminal every second with its own id, and says /api/page-closed when it goes away.
/// After a close, the bot waits <see cref="CloseGraceMs"/> for another page (a reload comes back with a new id within
/// a second) and stops if none polls. A page that vanished without saying so (browser crash) stops the bot once no page
/// has polled for <see cref="SilentMs"/>: a background tab's timers are throttled to about once a minute, so it must be
/// well above that. During a duel silence never stops it (2026-12-10: a quiet tab shut the bot down mid-duel; a browser
/// can put a background tab to sleep altogether): the 3 minutes count from the duel's end. Closing the page still does.</para>
/// <para>Nothing happens until a page has polled once, so a bot started without a page (from a terminal, or a page
/// slow to open) stays up.</para>
/// </summary>
internal static class PageWatch
{
    private const long CloseGraceMs = 5000;
    private const long SilentMs = 180_000;

    private static readonly object Sync = new();
    private static readonly Dictionary<string, long> Pages = new();
    private static long _closedAt;   // when the last page said it closed; 0 = none pending
    private static bool _seenPage;
    private static long _duelAt;     // when a duel was last seen running
    private static Func<bool> _duelRunning = () => false;

    /// <summary>Whether the bot is stopping because no page is left.</summary>
    public static bool ShutDown { get; private set; }

    public static void Polled(string? page)
    {
        lock (Sync)
        {
            _seenPage = true;
            Pages[string.IsNullOrEmpty(page) ? "" : page] = Environment.TickCount64;
        }
    }

    public static void Closed(string? page)
    {
        lock (Sync)
        {
            Pages.Remove(string.IsNullOrEmpty(page) ? "" : page);
            if (Pages.Count == 0)
                _closedAt = Environment.TickCount64;
        }
    }

    /// <summary>Whether a page that hasn't said it closed polled within <paramref name="withinMs"/> (the launcher asks
    /// this before opening a tab or reusing the bot; a page just closed doesn't count).</summary>
    public static bool IsOpen(long withinMs)
    {
        long now = Environment.TickCount64;
        lock (Sync)
            return Pages.Values.Any(last => now - last < withinMs);
    }

    public static void Start(IHostApplicationLifetime lifetime, Func<bool> duelRunning)
    {
        _duelRunning = duelRunning;
        _ = Task.Run(async () =>
        {
            while (!lifetime.ApplicationStopping.IsCancellationRequested)
            {
                await Task.Delay(1000);
                string? reason = Check(Environment.TickCount64);
                if (reason is null)
                    continue;
                ShutDown = true;
                Console.WriteLine($"info: Duel Bot stopping: {reason}");
                lifetime.StopApplication();
                return;
            }
        });
    }

    private static string? Check(long now)
    {
        // Asked outside the lock: it takes the duel's own.
        bool duel = _duelRunning();
        lock (Sync)
        {
            if (!_seenPage)
                return null;
            if (duel)
                _duelAt = now;
            // A page that went quiet without saying so (crash, killed browser): forgotten after SilentMs.
            foreach (var stale in Pages.Where(p => now - Math.Max(p.Value, _duelAt) > SilentMs).Select(p => p.Key).ToList())
                Pages.Remove(stale);
            if (Pages.Count > 0)
            {
                _closedAt = 0;
                return null;
            }
            if (_closedAt == 0)
                return "no AI Room page has polled for 3 minutes.";
            return now - _closedAt >= CloseGraceMs ? "the AI Room page was closed." : null;
        }
    }
}
