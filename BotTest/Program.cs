using BotTest.Web;
using BotTest.Game.AI.Brains;
using BotTest.Game.AI.Search;

// The console window's very first line: which build is running. Before the capture starts, so the AI Room's log
// doesn't show it.
Console.WriteLine($"info: Duel Bot {BuildVersion.Label}");

// The AI Room shows the full terminal output (each decision with its reasoning): copy the console from the start.
TerminalCapture.Install();

// Crash and exit trail (duel-logs/crash.log): a duel log that stops with no exception was a kill, a hang or an unobserved task failure;
// this says which (and when the process ended). Never allowed to throw.
static void CrashNote(string what)
{
    try
    {
        Directory.CreateDirectory(OmegaBotWrapper.Logging.DuelLogOptions.Directory);
        File.AppendAllText(Path.Combine(OmegaBotWrapper.Logging.DuelLogOptions.Directory, "crash.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {what}{Environment.NewLine}");
    }
    catch { }
}
AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashNote($"UNHANDLED{(e.IsTerminating ? " (terminating)" : "")}: {e.ExceptionObject}");
TaskScheduler.UnobservedTaskException += (_, e) => CrashNote($"UNOBSERVED TASK: {e.Exception}");
AppDomain.CurrentDomain.ProcessExit += (_, _) => CrashNote("process exit");

var builder = WebApplication.CreateBuilder(args);
// Only warnings and errors from ASP.NET itself: its per-request "info" lines (every /api/state poll) flooded the terminal.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);

builder.Services.AddSingleton<BotControlService>();

var app = builder.Build();

app.UseDefaultFiles();
// The AI Room's files change often while the bots are worked on: the browser must check for a new copy every time
// (without this it kept an old styles.css for days and the page showed unstyled).
// The page itself (/) is served by the fallback below, not by UseStaticFiles (routing picks the fallback first, and the
// static files step then leaves the request alone): it needs the same options, or the browser keeps an old page and
// pairs it with a new app.js (the script then fails on an element the old page lacks).
var noCacheFiles = new StaticFileOptions
{
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache"
};
app.UseStaticFiles(noCacheFiles);

app.MapGet("/api/options", (BotControlService controlService) =>
{
    return Results.Ok(controlService.GetOptions());
});

app.MapGet("/api/state", (BotControlService controlService) =>
{
    return Results.Ok(controlService.GetState());
});

app.MapPost("/api/selection", (SelectionRequest request, BotControlService controlService) =>
{
    var result = controlService.UpdateSelection(request.Format, request.DeckId);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPost("/api/duel/start", (BotControlService controlService) =>
{
    var result = controlService.StartDuel();
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPost("/api/duel/auto", (bool enabled, BotControlService controlService) => Results.Ok(controlService.SetAuto(enabled)));

app.MapPost("/api/think-time", (int seconds, BotControlService controlService) => Results.Ok(controlService.SetThinkSeconds(seconds)));

app.MapPost("/api/duel/rematch", (BotControlService controlService) =>
{
    var result = controlService.RequestRematch();
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPost("/api/duel/rejoin", async (BotControlService controlService) =>
{
    var result = await controlService.RejoinDuel();
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPost("/api/duel/reset", (BotControlService controlService) =>
{
    var result = controlService.ResetSelection();
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPost("/api/logs/clear", (BotControlService controlService) =>
{
    var result = controlService.ClearRecentEvents();
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

// The AI Room page polls the terminal every second (nothing else does): the launcher asks whether a page is open
// (/api/page-open) before opening another one, and asks an open page to reload itself (/api/page-reload) instead.
string reloadToken = "";
app.MapGet("/api/terminal", (long? after, string? page) =>
{
    PageWatch.Polled(page);
    var chunk = TerminalCapture.After(after ?? 0);
    return Results.Ok(new { lines = chunk.Lines, last = chunk.Last, reload = Volatile.Read(ref reloadToken) });
});
// A new token: every open page that has seen a different one reloads on its next terminal poll.
app.MapPost("/api/page-reload", () =>
{
    Volatile.Write(ref reloadToken, Guid.NewGuid().ToString("N"));
    return Results.Ok(new { ok = true });
});
// withinMs: how recent a poll counts (a background tab's timers are throttled, up to a minute between polls). A page
// that said it closed doesn't count, however recently it polled.
app.MapGet("/api/page-open", (long? withinMs) => Results.Ok(new { open = PageWatch.IsOpen(withinMs ?? 5000) }));
// A page being closed (or reloaded) says so: once no page is left, the bot shuts down (see PageWatch).
app.MapPost("/api/page-closed", (string? page) =>
{
    PageWatch.Closed(page);
    return Results.Ok(new { ok = true });
});
PageWatch.Start(app.Lifetime, app.Services.GetRequiredService<BotControlService>().IsBusyNow);

app.MapGet("/api/comments", (BotControlService controlService) => Results.Ok(controlService.GetComments()));

app.MapPost("/api/comments", (CommentRequest request, BotControlService controlService) =>
{
    var result = controlService.AddComment(request.Text);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPut("/api/comments/{timestamp}", (DateTimeOffset timestamp, CommentRequest request, BotControlService controlService) =>
{
    if (string.IsNullOrWhiteSpace(request.Text))
        return Results.BadRequest(CommandResult.Fail("Write a comment first."));
    return controlService.ChangeComment(timestamp, request.Text.Trim())
        ? Results.Ok(CommandResult.Ok("Comment updated."))
        : Results.NotFound(CommandResult.Fail("Comment no longer exists."));
});

app.MapDelete("/api/comments/{timestamp}", (DateTimeOffset timestamp, BotControlService controlService) =>
    controlService.ChangeComment(timestamp, null)
        ? Results.Ok(CommandResult.Ok("Comment deleted."))
        : Results.NotFound(CommandResult.Fail("Comment no longer exists.")));

// The installed build, shown in the page's corner (BuildVersion reads it).
app.MapGet("/api/version", () => Results.Ok(new { label = BuildVersion.Label, details = BuildVersion.Details }));

app.MapFallbackToFile("index.html", noCacheFiles);

// Open the local search data while the room is idle so the first prompt doesn't have to load it.
if (DeckBotBrain.DefaultSearchBudgetMs > 0)
    app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => SearchHost.Available));

app.Run();
// A shutdown because the last page closed: a duel still running mustn't keep the process alive.
if (PageWatch.ShutDown)
    Environment.Exit(0);
