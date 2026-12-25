using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

// Checks that are programs of their own, started here so that a full run includes them:
// - tools/MessageLink.WindowsChecks, the app code that needs Windows' own APIs (the protected notification records
//   behind a reply sent from a notification, the user-bound protection, the pasted-photo encoder, the photo re-encoder);
// - the tests of tools/hooks, which hold the guard that keeps an agent's commands off real data and private words out
//   of public text. A guard that throws lets everything through, so nothing else would show it broken.
// Each passing line of theirs is a check here. All invented data, in a folder of this run's.
internal static class SeparateProgramChecks
{
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(30);

    public static async Task RunAsync()
    {
        var work = Directory.CreateTempSubdirectory("messagelink-programs-").FullName;
        try
        {
            // The waveform checks stay by hand: they time decodes, which a busy run would fail (docs/testing.md).
            await RunAsync(WindowsChecks(), ["--without-recordings"], work, "PASS ", line => line);
            if (Node() is not { } node)
            {
                Console.WriteLine("SKIP The tests of the command guard and the session-start guide (no node on the PATH)");
                return;
            }
            var hooks = Path.Combine(RepositoryRoot(), "tools", "hooks");
            await RunAsync(node, [Path.Combine(hooks, "guard-command.test.js")], work, "guard: ", line => "PASS The command guard: " + line["guard: ".Length..]);
            await RunAsync(node, [Path.Combine(hooks, "local-guide.test.js")], work, "ok ", line => "PASS The session-start guide: " + line["ok ".Length..].Trim());
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Runs one to its end, giving each line that begins with `passed` as a check of this run as soon as it is written, so each
    // has its own time. A program that fails, passes nothing or never ends fails the suite with what it wrote.
    private static async Task RunAsync(string program, string[] arguments, string work, string passed, Func<string, string> named)
    {
        var name = Path.GetFileName(arguments is [var script, ..] && script.EndsWith(".js", StringComparison.Ordinal) ? script : program);
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var bound = new CancellationTokenSource(Longest);
        var errors = process.StandardError.ReadToEndAsync(bound.Token);
        var others = new List<string>();
        var passes = 0;
        try
        {
            while (await process.StandardOutput.ReadLineAsync(bound.Token) is { } line)
                if (line.StartsWith(passed, StringComparison.Ordinal)) { passes++; Console.WriteLine(named(line)); }
                else others.Add(line);
            await process.WaitForExitAsync(bound.Token);
            others.Add(await errors);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new Exception($"Assertion failed at SeparateProgramChecks.cs {name} did not end within {Longest.TotalSeconds:0} s: {string.Join(" | ", others)}");
        }
        Check(process.ExitCode == 0, $"{name} ended with {process.ExitCode}: {string.Join(" | ", others)}");
        Check(passes > 0, $"{name} passed nothing");
    }

    // The newest Debug build of the Windows checks, which MessageLink.slnx builds beside this harness. One older than a file it is
    // built from would answer for code that is not there any more.
    private static string WindowsChecks()
    {
        var project = Path.Combine(RepositoryRoot(), "tools", "MessageLink.WindowsChecks");
        var bin = Path.Combine(project, "bin");
        var built = Directory.Exists(bin)
            ? Directory.EnumerateFiles(bin, "MessageLink.WindowsChecks.dll", SearchOption.AllDirectories)
                .Where(path => path.Contains(Path.DirectorySeparatorChar + "Debug" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
        Check(built is not null, "the Windows checks are not built (dotnet build MessageLink.slnx -p:Platform=x64)");
        var output = Path.GetDirectoryName(built)!;
        var linked = Regex.Matches(File.ReadAllText(Path.Combine(project, "MessageLink.WindowsChecks.csproj")), "<Compile Include=\"([^\"]+)\"")
            .Select(match => Path.GetFullPath(Path.Combine(project, match.Groups[1].Value))).ToList();
        Check(linked.Count > 5, "the app code the Windows checks are built from was not found");
        Current(output, "MessageLink.WindowsChecks", [.. Directory.EnumerateFiles(project, "*.cs"), .. linked]);
        Current(output, "MessageLink.Core", Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "MessageLink.Core"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)));
        return Path.ChangeExtension(built!, ".exe");
    }

    private static void Current(string output, string assembly, IEnumerable<string> sources) =>
        Check(File.GetLastWriteTimeUtc(Path.Combine(output, assembly + ".dll")) >= sources.Max(File.GetLastWriteTimeUtc),
            $"{assembly} beside the Windows checks is older than its source: build MessageLink.slnx again");

    private static string? Node() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(folder => Path.Combine(folder.Trim('"'), OperatingSystem.IsWindows() ? "node.exe" : "node")).FirstOrDefault(File.Exists);

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SeparateProgramChecks.cs:{line} {what}");
    }
}
