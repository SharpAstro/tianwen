// The training board (#2853; docs/plans/model-training-roadmap.md, "The training board"): one page on the training
// machine over its runs, tiles and scored arms. It reads the roots and writes only the reviewers' verdicts (below).
//
//   training-board [--port 5180] [--lan]
//   then open http://127.0.0.1:5180
//
// The roots are machine-paths.json's (MachinePaths: a TIANWEN_<KEY> variable first, then the file, never a guessed
// default). It binds 127.0.0.1 unless started with --lan, which a local-only process (TIANWEN_LOCAL_ONLY) refuses. It
// writes nothing under any root: every file it reads is opened with every share (SharedRead), so a trainer appending to
// a log or preparing a cache is never refused, and every file it serves resolves inside a root. The one thing it writes
// is a review's verdicts on an export's truths (TileReviews), into the TianWen data tree, and only for a page of this
// board on this machine (BoardWriteGuard): under --lan the other machines read, never write. It answers 421 to a
// Host header that is not localhost or a loopback address (under --lan also an IP literal or this machine's name), so a
// page in the owner's browser cannot read it by DNS rebinding (BoardHostGuard).

using System.Net;
using Microsoft.AspNetCore.Http.Json;
using Node.Lib;
using TianWen.Lib;
using TianWen.Lib.Imaging.Dataset.Training;
using TrainingBoard;

const int DefaultPort = 5180;

var port = DefaultPort;
var lan = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p) && p is > 0 and < 65536:
            port = p;
            i++;
            break;
        case "--lan":
            lan = true;
            break;
        case "--help" or "-h" or "-?":
            Console.WriteLine($"training-board [--port {DefaultPort}] [--lan]: the training board on http://127.0.0.1:{DefaultPort} (or every address with --lan)");
            return 0;
        default:
            Console.Error.WriteLine($"training-board: unknown argument '{args[i]}'; the arguments are --port <number> and --lan");
            return 2;
    }
}

var localOnly = LocalOnlyMode.OfThisProcess();
if (lan && !localOnly.MayBindTheNetwork)
{
    Console.Error.WriteLine("training-board: --lan refused: this process is local-only (TIANWEN_LOCAL_ONLY), so it binds loopback and nothing else");
    return 2;
}

var paths = await MachinePaths.OfThisProcessAsync();
var roots = BoardRoots.From(paths);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    // Its own folder, so the page is served from beside the executable whatever folder it is started from.
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = "wwwroot",
});
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(lan ? IPAddress.Any : IPAddress.Loopback, port));
// Its own lines (the roots, each walk) and anything that went wrong; not a line per request.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.Configure<JsonOptions>(o => o.SerializerOptions.WriteIndented = false);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(services => new BoardIndex(roots, services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<BoardIndex>>()));
builder.Services.AddSingleton(services => new OpenedSources(roots, services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<OpenedSources>>()));
builder.Services.AddHostedService<IndexRefresher>();
builder.Services.AddSingleton<Reviews>();
builder.Services.AddSingleton<SessionPhotos>();
builder.Services.AddSingleton<ExportCellCounts>();
builder.Services.AddSingleton<SourcePlates>();

var app = builder.Build();
foreach (var root in roots)
{
    app.Logger.LogInformation("root {Key}: {Path}", root.Key, root.Path ?? root.WhyAbsent);
}
app.Logger.LogInformation("settings file {File}{Problem}", paths.SettingsFile, paths.FileProblem is { } problem ? " (" + problem + ")" : "");

var machineName = Dns.GetHostName();
app.Use(async (context, next) =>
{
    if (BoardHostGuard.Allows(context.Request.Headers.Host.ToString(), lan, machineName))
    {
        await next(context);
        return;
    }
    context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
    await context.Response.WriteAsync("training-board: the Host header does not name this board");
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // The page is three small files that change with the board; a reload must see the new ones.
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache",
});

var api = app.MapGroup("/api");
api.MapGet("/status", (BoardIndex index, TimeProvider time) => BoardApi.Status(index.Snapshot, time));
api.MapGet("/runs", (BoardIndex index, TimeProvider time) => BoardApi.Runs(index.Snapshot, time));
api.MapGet("/runs/{id}", (string id, int? after, int? heldAfter, BoardIndex index, TimeProvider time)
    => BoardApi.Run(index.Snapshot, id, after ?? 0, heldAfter ?? 0, time));
api.MapGet("/sources", (BoardIndex index, OpenedSources opened, SourcePlates plates) => BoardApi.Sources(index.Snapshot, opened, plates));
api.MapGet("/sources/{id}/cells", (string id, int? skip, int? take, BoardIndex index, OpenedSources opened)
    => BoardApi.Cells(index.Snapshot, opened, id, skip ?? 0, take ?? 120));
api.MapGet("/sources/{id}/cells/{cell:int}", (string id, int cell, BoardIndex index, OpenedSources opened, SessionPhotos photos)
    => BoardApi.Cell(index.Snapshot, opened, photos, id, cell));
api.MapGet("/tile/{source}/{cell:int}/{frame}", (string source, int cell, string frame, BoardIndex index, OpenedSources opened, SessionPhotos photos,
    CancellationToken ct) => frame == BoardApi.BakePhotoFrame
        ? BoardApi.PhotoAsync(index.Snapshot, opened, photos, source, cell, ct)
        : Task.FromResult(BoardApi.Tile(index.Snapshot, opened, source, cell, frame)));
api.MapGet("/thumb/{source}/{cell}", (string source, string cell, BoardIndex index, OpenedSources opened)
    => BoardApi.Thumb(index.Snapshot, opened, source, cell));
api.MapGet("/plate/{source}/{cell:int}", (string source, int cell, BoardIndex index, OpenedSources opened, SessionPhotos photos, CancellationToken ct)
    => BoardApi.PlateAsync(index.Snapshot, opened, photos, source, cell, ct));
api.MapGet("/review", (BoardIndex index, OpenedSources opened, Reviews reviews, CancellationToken ct) => reviews.QueueAsync(index.Snapshot, opened, ct));
api.MapGet("/review-tiles", (string? show, string? goal, string? folder, string? order, string? cursor, string? at, int? take, BoardIndex index,
    OpenedSources opened, ExportCellCounts counts, Reviews reviews, CancellationToken ct)
    => reviews.TilesAsync(index.Snapshot, opened, counts, show, goal, folder, order, cursor, at, take, ct));
api.MapGet("/review-rejected", (string? goal, string? fault, string? order, BoardIndex index, OpenedSources opened, ExportCellCounts counts, Reviews reviews,
    CancellationToken ct) => reviews.RejectedAsync(index.Snapshot, opened, counts, goal, fault, order, ct));
api.MapGet("/review-progress", (BoardIndex index, OpenedSources opened, Reviews reviews, CancellationToken ct) => reviews.ProgressAsync(index.Snapshot, opened, ct));
api.MapPost("/review/{id}/{cell:int}/reopen", (HttpContext http, string id, int cell, ReviewReopenRequest request, BoardIndex index, OpenedSources opened,
    Reviews reviews, CancellationToken ct) => reviews.ReopenAsync(http, index.Snapshot, opened, id, cell, request, ct));
api.MapGet("/review/{id}", (string id, string? order, string? show, BoardIndex index, OpenedSources opened, Reviews reviews, CancellationToken ct)
    => reviews.ListAsync(index.Snapshot, opened, id, order, show, ct));
api.MapGet("/review/{id}/clean.tsv", (string id, BoardIndex index, OpenedSources opened, Reviews reviews, TimeProvider time, CancellationToken ct)
    => reviews.CleanListAsync(index.Snapshot, opened, time, id, ct));
api.MapGet("/review/{id}/{cell:int}", (string id, int cell, BoardIndex index, OpenedSources opened, Reviews reviews, CancellationToken ct)
    => reviews.CellAsync(index.Snapshot, opened, id, cell, ct));
api.MapPost("/review/{id}/{cell:int}", (HttpContext http, string id, int cell, ReviewVerdictRequest request, BoardIndex index, OpenedSources opened,
    Reviews reviews, TimeProvider time, CancellationToken ct) => reviews.MarkAsync(http, index.Snapshot, opened, time, id, cell, request, ct));
api.MapGet("/arms", (BoardIndex index) => BoardApi.Arms(index.Snapshot));
api.MapGet("/arms/{id}", (string id, BoardIndex index) => BoardApi.Arm(index.Snapshot, id));
api.MapGet("/arms/{id}/reports/{report:int}", (string id, int report, BoardIndex index) => BoardApi.Report(index.Snapshot, id, report));

app.Logger.LogInformation("the training board is on http://{Host}:{Port}", lan ? machineName : "127.0.0.1", port);
await app.RunAsync();
return 0;
