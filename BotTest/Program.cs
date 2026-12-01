using BotTest.Web;

// The AI Room shows the full terminal output (each decision with its reasoning): copy the console from the start.
TerminalCapture.Install();

var builder = WebApplication.CreateBuilder(args);
// Only warnings and errors from ASP.NET itself: its per-request "info" lines (every /api/state poll) flooded the terminal.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);

builder.Services.AddSingleton<BotControlService>();

var app = builder.Build();

app.UseDefaultFiles();
// The AI Room's files change often while the bots are worked on: the browser must check for a new copy every time
// (without this it kept an old styles.css for days and the page showed unstyled).
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache"
});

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

app.MapPost("/api/duel/rematch", (BotControlService controlService) =>
{
    var result = controlService.RequestRematch();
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
long lastPagePoll = 0;
string reloadToken = "";
app.MapGet("/api/terminal", (long? after) =>
{
    Interlocked.Exchange(ref lastPagePoll, Environment.TickCount64);
    var chunk = TerminalCapture.After(after ?? 0);
    return Results.Ok(new { lines = chunk.Lines, last = chunk.Last, reload = Volatile.Read(ref reloadToken) });
});
// A new token: every open page that has seen a different one reloads on its next terminal poll.
app.MapPost("/api/page-reload", () =>
{
    Volatile.Write(ref reloadToken, Guid.NewGuid().ToString("N"));
    return Results.Ok(new { ok = true });
});
// withinMs: how recent a poll counts (a background tab's timers are throttled, up to a minute between polls).
app.MapGet("/api/page-open", (long? withinMs) =>
{
    long last = Interlocked.Read(ref lastPagePoll);
    return Results.Ok(new { open = last != 0 && Environment.TickCount64 - last < (withinMs ?? 5000) });
});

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

// The installed build, shown small in the page's corner: tag.txt (release, build-<n>) and version.txt (commit) sit in the
// package root, one folder above the bot. A build run from the repo has neither and shows as a dev build.
app.MapGet("/api/version", () =>
{
    var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
    string? ReadFirstLine(string name)
    {
        var path = Path.Combine(root, name);
        return File.Exists(path) ? File.ReadLines(path).FirstOrDefault()?.Trim() : null;
    }
    // release.txt: the version name (v1.9.2); older packages only have the build tag.
    var tag = ReadFirstLine("release.txt") ?? ReadFirstLine("tag.txt");
    var details = ReadFirstLine("version.txt");
    var commit = details is null ? null : System.Text.RegularExpressions.Regex.Match(details, @"commit (\S+)").Groups[1].Value;
    var label = string.IsNullOrEmpty(tag) ? "dev build" : tag;
    if (!string.IsNullOrEmpty(commit)) label += $" · {commit}";
    return Results.Ok(new { label, details });
});

app.MapFallbackToFile("index.html");

app.Run();
