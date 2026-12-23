using System.Collections.Immutable;
using System.Globalization;
using TianWen.Lib.Imaging.Grading;
using SkyTrendProbe;

const int MaxParallel = 4;

if (args.Contains("--self-check"))
{
    return SelfCheck.Run();
}

List<string> folders = [];
string? outDir = null;
string? referencesPath = null;
var parallel = 3;
var syntheticMoon = false;
var replay = false;
double moonSep = 60, darkNl = 100;
(double, double)? site = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out": outDir = args[++i]; break;
        case "--references": referencesPath = args[++i]; break;
        case "--parallel": parallel = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--synthetic-moon": syntheticMoon = true; break;
        case "--replay": replay = true; break;
        case "--moon-sep": moonSep = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--dark-nl": darkNl = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--site":
            var parts = args[++i].Split(',');
            site = (double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture));
            break;
        default:
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"unknown option {args[i]}");
                return 2;
            }
            folders.Add(args[i]);
            break;
    }
}
if (outDir is null || folders.Count == 0)
{
    Console.Error.WriteLine("usage: SkyTrendProbe <light folder>... --out <folder> [--parallel N (max 4)] [--references clear-sky.json] [--site lat,lon]");
    Console.Error.WriteLine("                     [--synthetic-moon [--moon-sep deg] [--dark-nl nL]] | --self-check");
    Console.Error.WriteLine("       SkyTrendProbe --replay <frames.csv>... --out <folder> [--references clear-sky.json] [--synthetic-moon [--moon-sep deg] [--dark-nl nL]]");
    return 2;
}
parallel = Math.Clamp(parallel, 1, MaxParallel);
Directory.CreateDirectory(outDir);

var references = default(ImmutableArray<LightGradeReference>);
if (referencesPath is not null)
{
    await using var stream = File.OpenRead(referencesPath);
    var file = await System.Text.Json.JsonSerializer.DeserializeAsync(stream, LightGradeReferenceJsonContext.Default.LightGradeReferenceFile);
    references = file is null ? default : [.. file.References];
    Console.WriteLine($"references: {references.Length} clear-night references from {referencesPath}");
}
else
{
    Console.WriteLine("references: none (the run's own baselines decide; SkyRising counts only with no reference night)");
}

if (replay)
{
    List<string> compared = [];
    foreach (var csv in folders)
    {
        var frames = Replay.Read(csv);
        var name = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(csv))) ?? "";
        Judge(name, frames);
        foreach (var scenario in syntheticMoon ? MoonScenario.All : [])
        {
            Judge($"{name}-synthetic-{scenario.Name}", scenario.Light(frames, moonSep, darkNl));
        }
    }

    // By the rule as it is now, once with what the frames say of the Moon and once without it.
    void Judge(string name, IReadOnlyList<Graded> frames)
    {
        IReadOnlyList<FrameRow> now = Grader.Evaluate(frames, references), before = Grader.Evaluate([.. frames.Select(Replay.WithoutTheMoon)], references);
        Report.Write(outDir, $"{name}-", now);
        Report.Write(outDir, $"{name}-without-moon-", before);
        compared.Add(Replay.Compare(name, before, now));
    }
    Console.WriteLine(Replay.CompareHeader);
    compared.ForEach(Console.WriteLine);
    return 0;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

List<(string Folder, IReadOnlyList<Graded> Frames)> graded = [];
foreach (var folder in folders)
{
    var files = Grader.Enumerate(folder);
    Console.WriteLine($"{folder}: {files.Count} files");
    var results = new Graded?[files.Count];
    var done = 0;
    await Parallel.ForEachAsync(Enumerable.Range(0, files.Count), new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = cts.Token }, async (idx, ct) =>
    {
        try
        {
            results[idx] = await Grader.GradeFileAsync(folder, files[idx], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"skip {files[idx]}: {ex.Message}");
        }
        var d = Interlocked.Increment(ref done);
        if (d % 50 == 0)
        {
            Console.WriteLine($"  {d}/{files.Count}");
        }
    });
    graded.Add((folder, [.. results.OfType<Graded>()]));
}

var all = Grader.WithAstro([.. graded.SelectMany(g => g.Frames)], site);
var byFolder = all.GroupBy(g => g.Folder).ToDictionary(g => g.Key, g => (IReadOnlyList<Graded>)[.. g]);

var rows = byFolder.Values.SelectMany(f => Grader.Evaluate(f, references)).ToList();
Report.Write(outDir, "", rows);

if (syntheticMoon)
{
    foreach (var scenario in MoonScenario.All)
    {
        List<FrameRow> synthetic = [];
        foreach (var (folder, frames) in byFolder)
        {
            synthetic.AddRange(Grader.Evaluate(scenario.Light(frames, moonSep, darkNl), references));
        }
        Report.Write(outDir, $"synthetic-{scenario.Name}-", synthetic);
        Console.WriteLine($"synthetic {scenario.Name}: {synthetic.Count} frames");
    }
}
return 0;
