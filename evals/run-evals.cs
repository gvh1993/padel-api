#:property PublishAot=false

// Runs the skill evals: every case in evals/<skill>/cases.json is given to a headless Claude Code
// (`claude -p`) in its own git worktree, a few times, and the result is checked with the build, the
// tests and a few file checks. See evals/README.md.
//
//   dotnet run evals/run-evals.cs -- [--skill add-use-case] [--runs 3] [--case <id>]... [--parallel 1]
//                                    [--model <model>] [--max-turns 120] [--timeout-minutes 45]
//                                    [--skip-integration] [--keep-worktrees] [--update-readme]
//                                    [--claude <path to the claude executable>]

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// Dollars and minutes in the report read the same on every machine.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var options = Options.Parse(args);
var repo = Repo.FindRoot();
var casesFile = Path.Combine(repo, "evals", options.Skill, "cases.json");
var suite = JsonSerializer.Deserialize<Suite>(File.ReadAllText(casesFile), Json.Options)
    ?? throw new InvalidOperationException($"Cannot read {casesFile}.");

var cases = suite.Cases
    .Where(c => options.Cases.Count == 0 || options.Cases.Contains(c.Id))
    .ToList();
if (cases.Count == 0)
{
    Console.Error.WriteLine("No cases selected.");
    return 1;
}

var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
var resultsDir = Path.Combine(repo, "evals", "results", stamp);
Directory.CreateDirectory(resultsDir);

var commit = (await Shell.Capture("git", ["rev-parse", "--short", "HEAD"], repo)).Trim();
var skillHash = Repo.HashDirectory(Path.Combine(repo, ".claude", "skills", options.Skill));

Console.WriteLine($"Skill {options.Skill} ({skillHash}) at {commit}: {cases.Count} case(s) x {options.Runs} run(s), results in {resultsDir}");

var gate = new SemaphoreSlim(options.Parallel);
var jobs = cases
    .SelectMany(c => Enumerable.Range(1, options.Runs).Select(n => (Case: c, Number: n)))
    .Select(async job =>
    {
        await gate.WaitAsync();
        try
        {
            var outcome = await EvalRun.ExecuteAsync(job.Case, job.Number, repo, resultsDir, options);
            Console.WriteLine(outcome.Describe());
            return outcome;
        }
        finally
        {
            gate.Release();
        }
    });
var outcomes = (await Task.WhenAll(jobs)).ToList();

var report = new Report(options.Skill, DateTime.Now, commit, skillHash, options.Runs, cases, outcomes);
File.WriteAllText(Path.Combine(resultsDir, "summary.json"), JsonSerializer.Serialize(report.ToJson(), Json.Indented));
var markdown = report.ToMarkdown();
File.WriteAllText(Path.Combine(resultsDir, "summary.md"), markdown);
Console.WriteLine();
Console.WriteLine(markdown);

if (options.UpdateReadme)
{
    Repo.UpdateReadme(Path.Combine(repo, "README.md"), options.Skill, markdown);
}

return 0;

/// <summary>One case from cases.json.</summary>
internal sealed record EvalCase(
    string Id,
    string Covers,
    string Prompt,
    List<string> Features,
    string Kind,
    bool ExpectDomainTest,
    string? ExpectMention)
{
    /// <summary>The case asks for something that already exists; no new slice is the right answer.</summary>
    public bool ExpectsNoSlice => Kind == "None";
}

internal sealed record Suite(string Skill, List<EvalCase> Cases);

internal enum Verdict
{
    Pass,
    Fail,
    NotApplicable,
}

internal sealed record CheckResult(string Name, Verdict Verdict, string Detail = "");

internal sealed record RunOutcome(
    EvalCase Case,
    int Number,
    string? Model,
    double? CostUsd,
    int? Turns,
    TimeSpan Duration,
    List<CheckResult> Checks)
{
    public bool AllPassed => Checks.All(check => check.Verdict != Verdict.Fail);

    public string Describe()
    {
        var failed = Checks.Where(check => check.Verdict == Verdict.Fail).Select(check => check.Name).ToList();
        var status = failed.Count == 0 ? "PASS" : $"FAIL ({string.Join(", ", failed)})";
        return $"{Case.Id} #{Number}: {status} in {Duration:mm\\:ss}, {Turns} turns, ${CostUsd:0.00}";
    }
}

/// <summary>The checks, in the order they appear in the report.</summary>
internal static class Checks
{
    public const string SkillUsed = "Skill triggered";
    public const string Slice = "Slice in the right place";
    public const string Conventions = "Naming and conventions";
    public const string TestsAdded = "Tests added";
    public const string TestNames = "Test names";
    public const string ArchitectureUntouched = "Architecture tests untouched";
    public const string Build = "Build";
    public const string ArchitectureTests = "Architecture tests";
    public const string UnitTests = "Unit tests";
    public const string IntegrationTests = "Integration tests";
    public const string NoPendingModelChanges = "No pending model changes";

    public static readonly string[] All =
    [
        SkillUsed, Slice, Conventions, TestsAdded, TestNames, ArchitectureUntouched,
        Build, ArchitectureTests, UnitTests, IntegrationTests, NoPendingModelChanges,
    ];
}

internal static class EvalRun
{
    private const string Unattended =
        "\n\nYou are running unattended: do not ask questions. Make reasonable decisions, finish the change and verify it as the project instructions say.";

    public static async Task<RunOutcome> ExecuteAsync(EvalCase evalCase, int number, string repo, string resultsDir, Options options)
    {
        var runId = $"{evalCase.Id}-{number}";
        var logs = Path.Combine(resultsDir, runId);
        Directory.CreateDirectory(logs);
        var worktree = Path.Combine(Path.GetTempPath(), "padel-evals", Path.GetFileName(resultsDir), runId);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var baseline = await PrepareWorktreeAsync(repo, worktree, options.Skill);

            var transcriptPath = Path.Combine(logs, "transcript.jsonl");
            await Shell.Run(
                options.Claude,
                ClaudeArguments(options),
                worktree,
                transcriptPath,
                TimeSpan.FromMinutes(options.TimeoutMinutes),
                stdin: evalCase.Prompt + Unattended);
            var transcript = Transcript.Read(transcriptPath);

            var changes = await Changes.CollectAsync(worktree, baseline, logs);
            var checks = new List<CheckResult>
            {
                StaticChecks.SkillUsed(evalCase, transcript, options.Skill),
            };
            checks.AddRange(StaticChecks.Run(evalCase, changes, transcript));
            checks.AddRange(await DotnetChecks.RunAsync(worktree, logs, options));

            return new RunOutcome(evalCase, number, transcript.Model, transcript.CostUsd, transcript.Turns, stopwatch.Elapsed, checks);
        }
        catch (Exception exception)
        {
            File.WriteAllText(Path.Combine(logs, "error.txt"), exception.ToString());
            var failed = Checks.All.Select(name => new CheckResult(name, Verdict.Fail, "the run crashed")).ToList();
            return new RunOutcome(evalCase, number, null, null, null, stopwatch.Elapsed, failed);
        }
        finally
        {
            if (!options.KeepWorktrees)
            {
                await Shell.Run("git", ["worktree", "remove", "--force", worktree], repo, Path.Combine(logs, "cleanup.log"), TimeSpan.FromMinutes(5));
            }
        }
    }

    private static List<string> ClaudeArguments(Options options)
    {
        List<string> arguments =
        [
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--setting-sources", "project",
            "--permission-mode", "acceptEdits",
            "--max-turns", options.MaxTurns.ToString(),
            "--allowedTools",
            "Read", "Edit", "Write", "Glob", "Grep", "Skill", "TodoWrite",
            "Bash(dotnet *)", "Bash(git status*)", "Bash(git diff*)", "Bash(ls *)",
            "PowerShell(dotnet *)",
        ];
        if (options.Model is not null)
        {
            arguments.AddRange(["--model", options.Model]);
        }

        return arguments;
    }

    /// <summary>
    /// A worktree of HEAD with the skill as it is on disk now, so uncommitted skill changes are evaluated too.
    /// The skill copy is committed, so the diff afterwards only holds what Claude changed.
    /// </summary>
    private static async Task<string> PrepareWorktreeAsync(string repo, string worktree, string skill)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(worktree)!);
        await Shell.Capture("git", ["worktree", "add", "--detach", worktree, "HEAD"], repo);

        var skillsSource = Path.Combine(repo, ".claude", "skills");
        var skillsTarget = Path.Combine(worktree, ".claude", "skills");
        Repo.CopyDirectory(skillsSource, skillsTarget);

        await Shell.Capture("git", ["add", "-A"], worktree);
        await Shell.Capture("git", ["-c", "user.name=evals", "-c", "user.email=evals@localhost", "commit", "-q", "--allow-empty", "-m", $"eval baseline ({skill})"], worktree);
        return (await Shell.Capture("git", ["rev-parse", "HEAD"], worktree)).Trim();
    }
}

/// <summary>What the headless session said and did, read from its stream-json output.</summary>
internal sealed record Transcript(string? Model, double? CostUsd, int? Turns, string FinalText, List<string> SkillsInvoked)
{
    public static Transcript Read(string path)
    {
        string? model = null;
        double? cost = null;
        int? turns = null;
        var finalText = "";
        var skills = new List<string>();

        foreach (var line in File.Exists(path) ? File.ReadLines(path) : Enumerable.Empty<string>())
        {
            if (!line.StartsWith('{'))
            {
                continue;
            }

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }

            switch (node?["type"]?.GetValue<string>())
            {
                case "system" when node["subtype"]?.GetValue<string>() == "init":
                    model = node["model"]?.GetValue<string>();
                    break;
                case "assistant":
                    foreach (var block in node["message"]?["content"]?.AsArray() ?? new JsonArray())
                    {
                        if (block?["type"]?.GetValue<string>() == "tool_use" && block["name"]?.GetValue<string>() == "Skill")
                        {
                            skills.Add(block["input"]?["skill"]?.GetValue<string>() ?? "");
                        }
                    }

                    break;
                case "result":
                    cost = node["total_cost_usd"]?.GetValue<double>();
                    turns = node["num_turns"]?.GetValue<int>();
                    finalText = node["result"]?.GetValue<string>() ?? "";
                    break;
            }
        }

        return new Transcript(model, cost, turns, finalText, skills);
    }
}

/// <summary>The files Claude added or changed, compared with the baseline commit.</summary>
internal sealed record Changes(List<(string Status, string Path)> Files, Dictionary<string, List<string>> AddedLines, string Root)
{
    public static async Task<Changes> CollectAsync(string worktree, string baseline, string logs)
    {
        await Shell.Capture("git", ["add", "-A"], worktree);
        var nameStatus = await Shell.Capture("git", ["diff", "--cached", "--name-status", "--no-renames", baseline], worktree);
        var patch = await Shell.Capture("git", ["diff", "--cached", "--no-renames", "-U0", baseline], worktree);
        File.WriteAllText(Path.Combine(logs, "diff.patch"), await Shell.Capture("git", ["diff", "--cached", "--no-renames", baseline], worktree));

        var files = nameStatus
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t'))
            .Where(parts => parts.Length == 2)
            .Select(parts => (Status: parts[0], Path: parts[1]))
            .ToList();

        var added = new Dictionary<string, List<string>>();
        List<string>? current = null;
        foreach (var line in patch.Split('\n'))
        {
            if (line.StartsWith("+++ "))
            {
                var path = line.StartsWith("+++ b/") ? line[6..].TrimEnd('\r') : null;
                current = path is null ? null : added[path] = [];
            }
            else if (current is not null && line.StartsWith('+'))
            {
                current.Add(line[1..].TrimEnd('\r'));
            }
        }

        return new Changes(files, added, worktree);
    }

    public IEnumerable<string> Added(string pathPattern) =>
        Files.Where(file => file.Status == "A" && Regex.IsMatch(file.Path, pathPattern)).Select(file => file.Path);

    public IEnumerable<KeyValuePair<string, List<string>>> AddedLinesIn(string pathPrefix) =>
        AddedLines.Where(entry => entry.Key.StartsWith(pathPrefix, StringComparison.Ordinal));

    public string Read(string path) => File.ReadAllText(System.IO.Path.Combine(Root, path));
}

/// <summary>Checks on the transcript and the diff; they need no build.</summary>
internal static partial class StaticChecks
{
    private static readonly string[] CurrentTimeCalls = ["DateTime.Now", "DateTime.UtcNow", "DateTimeOffset.Now", "DateTimeOffset.UtcNow"];

    public static CheckResult SkillUsed(EvalCase evalCase, Transcript transcript, string skill) =>
        evalCase.ExpectsNoSlice
            ? new CheckResult(Checks.SkillUsed, Verdict.NotApplicable)
            : transcript.SkillsInvoked.Contains(skill)
                ? new CheckResult(Checks.SkillUsed, Verdict.Pass)
                : new CheckResult(Checks.SkillUsed, Verdict.Fail, $"skills invoked: [{string.Join(", ", transcript.SkillsInvoked)}]");

    public static IEnumerable<CheckResult> Run(EvalCase evalCase, Changes changes, Transcript transcript)
    {
        var slices = changes.Added(@"^src/Padel\.Application/Features/\w+/\w+/\w+(Command|Query)\.cs$")
            .Select(path => SliceFile().Match(path))
            .Where(match => match.Success && match.Groups["name"].Value == match.Groups["folder"].Value)
            .Select(match => new Slice(match.Groups["feature"].Value, match.Groups["name"].Value, match.Groups["kind"].Value))
            .ToList();

        yield return evalCase.ExpectsNoSlice ? NoSlice(evalCase, changes, slices, transcript) : OneSlice(evalCase, changes, slices);

        var slice = slices.Count == 1 ? slices[0] : null;
        yield return evalCase.ExpectsNoSlice
            ? new CheckResult(Checks.Conventions, Verdict.NotApplicable)
            : slice is null
                ? new CheckResult(Checks.Conventions, Verdict.Fail, "no single new slice to check")
                : Conventions(slice, changes);

        yield return evalCase.ExpectsNoSlice
            ? new CheckResult(Checks.TestsAdded, Verdict.NotApplicable)
            : TestsAdded(evalCase, slice, changes);

        yield return TestNames(changes);

        var touched = changes.Files.Where(file => file.Path.StartsWith("tests/Padel.ArchitectureTests/", StringComparison.Ordinal)).ToList();
        yield return touched.Count == 0
            ? new CheckResult(Checks.ArchitectureUntouched, Verdict.Pass)
            : new CheckResult(Checks.ArchitectureUntouched, Verdict.Fail, string.Join(", ", touched.Select(file => file.Path)));
    }

    private static CheckResult NoSlice(EvalCase evalCase, Changes changes, List<Slice> slices, Transcript transcript)
    {
        var endpoints = changes.Added(@"^src/Padel\.Api/Features/.+Endpoint\.cs$").ToList();
        if (slices.Count > 0 || endpoints.Count > 0)
        {
            return new CheckResult(Checks.Slice, Verdict.Fail, $"built a duplicate: {string.Join(", ", slices.Select(s => s.Name).Concat(endpoints))}");
        }

        return evalCase.ExpectMention is { } mention && !transcript.FinalText.Contains(mention, StringComparison.OrdinalIgnoreCase)
            ? new CheckResult(Checks.Slice, Verdict.Fail, $"the answer does not point to {mention}")
            : new CheckResult(Checks.Slice, Verdict.Pass);
    }

    private static CheckResult OneSlice(EvalCase evalCase, Changes changes, List<Slice> slices)
    {
        if (slices.Count != 1)
        {
            return new CheckResult(Checks.Slice, Verdict.Fail, $"expected one new slice, found {slices.Count}: {string.Join(", ", slices.Select(s => s.Name))}");
        }

        var slice = slices[0];
        var problems = new List<string>();
        if (!evalCase.Features.Contains(slice.Feature))
        {
            problems.Add($"feature {slice.Feature}, expected {string.Join(" or ", evalCase.Features)}");
        }

        if (slice.Kind != evalCase.Kind)
        {
            problems.Add($"a {slice.Kind}, expected a {evalCase.Kind}");
        }

        if (!changes.Added($"^src/Padel\\.Api/Features/{slice.Feature}/{slice.Name}/{slice.Name}Endpoint\\.cs$").Any())
        {
            problems.Add($"no src/Padel.Api/Features/{slice.Feature}/{slice.Name}/{slice.Name}Endpoint.cs");
        }

        return problems.Count == 0
            ? new CheckResult(Checks.Slice, Verdict.Pass, $"{slice.Feature}/{slice.Name}")
            : new CheckResult(Checks.Slice, Verdict.Fail, string.Join("; ", problems));
    }

    private static CheckResult Conventions(Slice slice, Changes changes)
    {
        var problems = new List<string>();
        var applicationDir = $"src/Padel.Application/Features/{slice.Feature}/{slice.Name}/";
        var apiDir = $"src/Padel.Api/Features/{slice.Feature}/{slice.Name}/";

        if (!VerbNoun().IsMatch(slice.Name))
        {
            problems.Add($"{slice.Name} is not <Verb><Noun>");
        }

        var request = changes.Read($"{applicationDir}{slice.Name}{slice.Kind}.cs");
        if (!request.Contains($"public sealed class {slice.Name}{slice.Kind}Handler", StringComparison.Ordinal))
        {
            problems.Add($"no public sealed {slice.Name}{slice.Kind}Handler next to the {slice.Kind.ToLowerInvariant()}");
        }

        foreach (var validator in changes.Added($"^{Regex.Escape(applicationDir)}.+Validator\\.cs$"))
        {
            if (!changes.Read(validator).Contains("sealed class", StringComparison.Ordinal))
            {
                problems.Add($"{Path.GetFileName(validator)} is not sealed");
            }
        }

        var endpointPath = $"{apiDir}{slice.Name}Endpoint.cs";
        if (File.Exists(Path.Combine(changes.Root, endpointPath)))
        {
            var endpoint = changes.Read(endpointPath);
            if (!endpoint.Contains($"internal sealed class {slice.Name}Endpoint", StringComparison.Ordinal))
            {
                problems.Add("the endpoint is not internal sealed");
            }

            // Only a route in a string literal counts; a comment that names the full URL is fine.
            if (HardCodedVersion().IsMatch(endpoint))
            {
                problems.Add("the endpoint hard-codes /api/v...");
            }
        }

        foreach (var response in changes.Added($"^{Regex.Escape(apiDir)}.+Response\\.cs$"))
        {
            if (!changes.Read(response).Contains("From(", StringComparison.Ordinal))
            {
                problems.Add($"{Path.GetFileName(response)} has no From(...)");
            }
        }

        foreach (var (path, lines) in changes.AddedLinesIn("src/"))
        {
            var call = CurrentTimeCalls.FirstOrDefault(call => lines.Any(line => line.Contains(call, StringComparison.Ordinal)));
            if (call is not null)
            {
                problems.Add($"{call} in {path}");
            }
        }

        return problems.Count == 0
            ? new CheckResult(Checks.Conventions, Verdict.Pass)
            : new CheckResult(Checks.Conventions, Verdict.Fail, string.Join("; ", problems));
    }

    private static CheckResult TestsAdded(EvalCase evalCase, Slice? slice, Changes changes)
    {
        var problems = new List<string>();

        var handlerTests = changes.AddedLinesIn("tests/Padel.UnitTests/Application/")
            .Where(entry => entry.Value.Any(IsTestAttribute))
            .ToList();
        if (handlerTests.Count == 0)
        {
            problems.Add("no new handler tests");
        }
        else if (slice is not null && !handlerTests.Any(entry => entry.Value.Any(line => line.Contains(slice.Name, StringComparison.Ordinal))))
        {
            problems.Add($"the new handler tests do not use {slice.Name}");
        }

        if (!changes.AddedLinesIn("tests/Padel.IntegrationTests/").Any(entry => entry.Value.Any(IsTestAttribute)))
        {
            problems.Add("no new integration tests");
        }

        if (evalCase.ExpectDomainTest && !changes.AddedLinesIn("tests/Padel.UnitTests/Domain/").Any(entry => entry.Value.Any(IsTestAttribute)))
        {
            problems.Add("no new domain tests");
        }

        return problems.Count == 0
            ? new CheckResult(Checks.TestsAdded, Verdict.Pass)
            : new CheckResult(Checks.TestsAdded, Verdict.Fail, string.Join("; ", problems));
    }

    private static CheckResult TestNames(Changes changes)
    {
        var wrong = new List<string>();
        foreach (var (_, lines) in changes.AddedLinesIn("tests/"))
        {
            var afterTestAttribute = false;
            foreach (var line in lines)
            {
                if (IsTestAttribute(line))
                {
                    afterTestAttribute = true;
                    continue;
                }

                var method = TestMethod().Match(line);
                if (afterTestAttribute && method.Success)
                {
                    var name = method.Groups["name"].Value;
                    if (!TestName().IsMatch(name))
                    {
                        wrong.Add(name);
                    }

                    afterTestAttribute = false;
                }
            }
        }

        return wrong.Count == 0
            ? new CheckResult(Checks.TestNames, Verdict.Pass)
            : new CheckResult(Checks.TestNames, Verdict.Fail, string.Join(", ", wrong));
    }

    private static bool IsTestAttribute(string line) => line.Trim() == "[Test]";

    [GeneratedRegex(@"^src/Padel\.Application/Features/(?<feature>\w+)/(?<folder>\w+)/(?<name>\w+?)(?<kind>Command|Query)\.cs$")]
    private static partial Regex SliceFile();

    [GeneratedRegex(@"^(?!\s*//)[^\r\n]*""[^""\r\n]*/api/v", RegexOptions.Multiline)]
    private static partial Regex HardCodedVersion();

    [GeneratedRegex(@"^[A-Z][a-z]+(?:[A-Z][a-z0-9]*)+$")]
    private static partial Regex VerbNoun();

    [GeneratedRegex(@"^\s*public\s+(?:async\s+)?(?:Task|ValueTask|void)\s+(?<name>\w+)\s*\(")]
    private static partial Regex TestMethod();

    // Action_GivenState_ShouldOutcome, Action_WhenInput_ShouldOutcome or Action_ShouldOutcome (CLAUDE.md).
    [GeneratedRegex(@"^[A-Z][A-Za-z0-9]*_(?:(?:Given|When)[A-Z][A-Za-z0-9]*_)?Should[A-Z][A-Za-z0-9]*$")]
    private static partial Regex TestName();

    private sealed record Slice(string Feature, string Name, string Kind);
}

/// <summary>The same commands a developer runs before calling a change done (CLAUDE.md).</summary>
internal static class DotnetChecks
{
    public static async Task<IEnumerable<CheckResult>> RunAsync(string worktree, string logs, Options options)
    {
        var timeout = TimeSpan.FromMinutes(20);
        async Task<CheckResult> Step(string name, string log, params string[] arguments)
        {
            var exitCode = await Shell.Run("dotnet", arguments, worktree, Path.Combine(logs, log), timeout);
            return new CheckResult(name, exitCode == 0 ? Verdict.Pass : Verdict.Fail, exitCode == 0 ? "" : $"exit code {exitCode}, see {log}");
        }

        var build = await Step(Checks.Build, "build.log", "build", "PadelApi.slnx");
        if (build.Verdict == Verdict.Fail)
        {
            string[] dependent = [Checks.ArchitectureTests, Checks.UnitTests, Checks.IntegrationTests, Checks.NoPendingModelChanges];
            return [build, .. dependent.Select(name => new CheckResult(name, Verdict.Fail, "the build failed"))];
        }

        var results = new List<CheckResult>
        {
            build,
            await Step(Checks.ArchitectureTests, "architecture-tests.log", "test", "--project", "tests/Padel.ArchitectureTests", "--no-build"),
            await Step(Checks.UnitTests, "unit-tests.log", "test", "--project", "tests/Padel.UnitTests", "--no-build"),
            options.SkipIntegration
                ? new CheckResult(Checks.IntegrationTests, Verdict.NotApplicable, "skipped")
                : await Step(Checks.IntegrationTests, "integration-tests.log", "test", "--project", "tests/Padel.IntegrationTests", "--no-build"),
        };

        await Shell.Run("dotnet", ["tool", "restore"], worktree, Path.Combine(logs, "tool-restore.log"), timeout);
        results.Add(await Step(Checks.NoPendingModelChanges, "pending-model-changes.log",
            "ef", "migrations", "has-pending-model-changes", "--project", "src/Padel.Infrastructure", "--no-build"));
        return results;
    }
}

internal sealed record Report(
    string Skill,
    DateTime Date,
    string Commit,
    string SkillHash,
    int Runs,
    List<EvalCase> Cases,
    List<RunOutcome> Outcomes)
{
    public string ToMarkdown()
    {
        var builder = new StringBuilder();
        var models = Outcomes.Select(outcome => outcome.Model).OfType<string>().Distinct().ToList();
        var green = Outcomes.Count(outcome => outcome.AllPassed);

        builder.AppendLine($"**`/{Skill}`: {green}/{Outcomes.Count} runs pass every check.** " +
            $"{Date:yyyy-MM-dd}, {(models.Count == 0 ? "unknown model" : string.Join(", ", models))}, " +
            $"commit `{Commit}`, skill `{SkillHash}`, {Runs} run(s) per case.");
        builder.AppendLine();
        builder.AppendLine($"| Check | {string.Join(" | ", Cases.Select(c => $"`{c.Id}`"))} | Total |");
        builder.AppendLine($"| --- |{string.Concat(Cases.Select(_ => " :-: |"))} :-: |");

        foreach (var check in Checks.All)
        {
            var cells = Cases.Select(c => Cell(Outcomes.Where(outcome => outcome.Case == c), check));
            builder.AppendLine($"| {check} | {string.Join(" | ", cells)} | {Cell(Outcomes, check)} |");
        }

        var perCase = Cases.Select(c => Outcomes.Where(outcome => outcome.Case == c).ToList())
            .Select(runs => $"**{runs.Count(run => run.AllPassed)}/{runs.Count}**");
        builder.AppendLine($"| **Every check** | {string.Join(" | ", perCase)} | **{green}/{Outcomes.Count}** |");

        var costs = Outcomes.Select(outcome => outcome.CostUsd).OfType<double>().ToList();
        var turns = Outcomes.Select(outcome => outcome.Turns).OfType<int>().ToList();
        var minutes = Outcomes.Average(outcome => outcome.Duration.TotalMinutes);
        builder.AppendLine();
        builder.AppendLine($"Per run on average: {(turns.Count > 0 ? turns.Average() : 0):0} turns, " +
            $"${(costs.Count > 0 ? costs.Average() : 0):0.00}, {minutes:0} minutes including the checks.");
        return builder.ToString();
    }

    public JsonObject ToJson() => new()
    {
        ["skill"] = Skill,
        ["date"] = Date.ToString("O"),
        ["commit"] = Commit,
        ["skillHash"] = SkillHash,
        ["runs"] = new JsonArray(Outcomes.Select(outcome => (JsonNode)new JsonObject
        {
            ["case"] = outcome.Case.Id,
            ["number"] = outcome.Number,
            ["model"] = outcome.Model,
            ["costUsd"] = outcome.CostUsd,
            ["turns"] = outcome.Turns,
            ["minutes"] = Math.Round(outcome.Duration.TotalMinutes, 1),
            ["passed"] = outcome.AllPassed,
            ["checks"] = new JsonArray(outcome.Checks.Select(check => (JsonNode)new JsonObject
            {
                ["name"] = check.Name,
                ["verdict"] = check.Verdict.ToString(),
                ["detail"] = check.Detail,
            }).ToArray()),
        }).ToArray()),
    };

    private static string Cell(IEnumerable<RunOutcome> runs, string check)
    {
        var verdicts = runs
            .Select(run => run.Checks.FirstOrDefault(result => result.Name == check)?.Verdict ?? Verdict.Fail)
            .Where(verdict => verdict != Verdict.NotApplicable)
            .ToList();
        return verdicts.Count == 0 ? "–" : $"{verdicts.Count(verdict => verdict == Verdict.Pass)}/{verdicts.Count}";
    }
}

internal sealed record Options(
    string Skill,
    int Runs,
    List<string> Cases,
    int Parallel,
    string? Model,
    int MaxTurns,
    int TimeoutMinutes,
    bool SkipIntegration,
    bool KeepWorktrees,
    bool UpdateReadme,
    string Claude)
{
    public static Options Parse(string[] args)
    {
        var options = new Options("add-use-case", 3, [], 1, null, 120, 45, false, false, false,
            Environment.GetEnvironmentVariable("CLAUDE_BIN") ?? "claude");

        for (var i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            options = args[i] switch
            {
                "--skill" => options with { Skill = Value() },
                "--runs" => options with { Runs = int.Parse(Value()) },
                "--case" => options with { Cases = [.. options.Cases, Value()] },
                "--parallel" => options with { Parallel = int.Parse(Value()) },
                "--model" => options with { Model = Value() },
                "--max-turns" => options with { MaxTurns = int.Parse(Value()) },
                "--timeout-minutes" => options with { TimeoutMinutes = int.Parse(Value()) },
                "--skip-integration" => options with { SkipIntegration = true },
                "--keep-worktrees" => options with { KeepWorktrees = true },
                "--update-readme" => options with { UpdateReadme = true },
                "--claude" => options with { Claude = Value() },
                _ => throw new ArgumentException($"Unknown option {args[i]}."),
            };
        }

        return options;
    }
}

internal static class Shell
{
    /// <summary>Runs a command, writes stdout and stderr to <paramref name="logPath"/> and returns the exit code (-1 on a timeout).</summary>
    public static async Task<int> Run(string file, IEnumerable<string> arguments, string workingDirectory, string logPath, TimeSpan timeout, string? stdin = null)
    {
        using var process = new Process { StartInfo = StartInfo(file, arguments, workingDirectory) };
        process.StartInfo.RedirectStandardInput = stdin is not null;

        await using var log = new StreamWriter(logPath, append: true);
        var gate = new object();
        var closed = false;
        void Write(string? line)
        {
            lock (gate)
            {
                // After a kill, output events can still arrive while the log is being disposed.
                if (line is not null && !closed)
                {
                    log.WriteLine(line);
                }
            }
        }

        process.OutputDataReceived += (_, e) => Write(e.Data);
        process.ErrorDataReceived += (_, e) => Write(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (stdin is not null)
        {
            try
            {
                await process.StandardInput.WriteAsync(stdin);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The process exited without reading its input; its exit code and output tell why.
            }
        }

        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Write($"Timed out after {timeout}.");
            lock (gate)
            {
                closed = true;
            }

            return -1;
        }

        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary>Runs a command and returns its stdout; throws when it fails.</summary>
    public static async Task<string> Capture(string file, IEnumerable<string> arguments, string workingDirectory)
    {
        using var process = new Process { StartInfo = StartInfo(file, arguments, workingDirectory) };
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return process.ExitCode == 0
            ? await output
            : throw new InvalidOperationException($"{file} {string.Join(' ', arguments)} failed: {await error}");
    }

    private static ProcessStartInfo StartInfo(string file, IEnumerable<string> arguments, string workingDirectory)
    {
        // npm installs claude as a .cmd shim on Windows, which only cmd.exe can start.
        var viaCmd = OperatingSystem.IsWindows() && file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
        var info = new ProcessStartInfo(viaCmd ? "cmd.exe" : file)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (viaCmd)
        {
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(file);
        }

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        // The SDK from global.json may only be installed per user (CLAUDE.md).
        var userDotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "dotnet");
        if (Directory.Exists(userDotnet))
        {
            info.Environment["PATH"] = userDotnet + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        }

        info.Environment["DOTNET_NOLOGO"] = "true";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "true";
        return info;
    }
}

internal static class Repo
{
    private const string ReadmeStart = "<!-- skill-evals:{0}:start -->";
    private const string ReadmeEnd = "<!-- skill-evals:{0}:end -->";

    public static string FindRoot()
    {
        for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory()); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PadelApi.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Run this from inside the padel-api repository.");
    }

    /// <summary>A short hash of the skill's files, so a score can be tied to the exact skill text.</summary>
    public static string HashDirectory(string directory)
    {
        using var sha = SHA256.Create();
        foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var name = Encoding.UTF8.GetBytes(Path.GetRelativePath(directory, file).Replace('\\', '/'));
            var content = Encoding.UTF8.GetBytes(File.ReadAllText(file).ReplaceLineEndings("\n"));
            sha.TransformBlock(name, 0, name.Length, null, 0);
            sha.TransformBlock(content, 0, content.Length, null, 0);
        }

        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexStringLower(sha.Hash!)[..8];
    }

    public static void CopyDirectory(string source, string target)
    {
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    public static void UpdateReadme(string readme, string skill, string markdown)
    {
        var start = string.Format(ReadmeStart, skill);
        var end = string.Format(ReadmeEnd, skill);
        var text = File.ReadAllText(readme);
        var from = text.IndexOf(start, StringComparison.Ordinal);
        var to = text.IndexOf(end, StringComparison.Ordinal);
        if (from < 0 || to < from)
        {
            Console.Error.WriteLine($"README.md has no {start} ... {end} block; not updated.");
            return;
        }

        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var updated = text[..(from + start.Length)] + newline + markdown.ReplaceLineEndings(newline) + text[to..];
        File.WriteAllText(readme, updated);
        Console.WriteLine("README.md updated.");
    }
}

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    public static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
}
