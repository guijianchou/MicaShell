using System.Diagnostics;
using System.Text.Json;
using TerminalSsh.App;

if (args.Length > 0)
{
    try { return await Worker(args); }
    catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
}

var run = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".runs", Guid.NewGuid().ToString("N"));
run = Path.GetFullPath(run);
Directory.CreateDirectory(run);
var children = new List<Process>();
var passed = new List<string>();
try
{
    var rootA = Path.Combine(run, "profile-a");
    var rootB = Path.Combine(run, "profile-b");
    var readyA = Path.Combine(run, "a.ready");
    var stopA = Path.Combine(run, "a.stop");
    var eventsA = Path.Combine(run, "a.events");
    var primaryA = Start("primary", rootA, readyA, stopA, eventsA);
    await Until(() => File.Exists(readyA), "first listener readiness");
    Check(await File.ReadAllTextAsync(readyA) == "primary", "first launch acquires ownership");
    var secondary = Start("activate", rootA.ToUpperInvariant() + Path.DirectorySeparatorChar);
    await Succeeded(secondary);
    await Until(() => Lines(eventsA) == 1, "secondary activation acknowledgement");
    Pass("Equivalent case/trailing-separator paths activate the existing process");

    var activations = Enumerable.Range(0, 6).Select(_ => Start("activate", rootA)).ToArray();
    await Task.WhenAll(activations.Select(Succeeded));
    await Until(() => Lines(eventsA) == 7, "concurrent secondary activations");
    Pass("Six concurrent secondary launches are acknowledged by one primary");

    var readyB = Path.Combine(run, "b.ready");
    var stopB = Path.Combine(run, "b.stop");
    var eventsB = Path.Combine(run, "b.events");
    var primaryB = Start("primary", rootB, readyB, stopB, eventsB);
    await Until(() => File.Exists(readyB), "second configuration readiness");
    Check(await File.ReadAllTextAsync(readyB) == "primary", "distinct profile acquires independent ownership");
    await Succeeded(Start("activate", rootB));
    await Until(() => Lines(eventsB) == 1, "independent profile activation");
    Check(Lines(eventsA) == 7, "profile activation isolation");
    Pass("Separate configuration roots own independent processes and activation pipes");

    await File.WriteAllTextAsync(stopA, "stop");
    await Succeeded(primaryA);
    var readyReplacement = Path.Combine(run, "replacement.ready");
    var stopReplacement = Path.Combine(run, "replacement.stop");
    var replacement = Start("primary", rootA, readyReplacement, stopReplacement, eventsA);
    await Until(() => File.Exists(readyReplacement), "graceful replacement readiness");
    Check(await File.ReadAllTextAsync(readyReplacement) == "primary", "graceful shutdown releases lock");
    Pass("Graceful disposal releases the profile lock for a new primary");

    replacement.Kill(entireProcessTree: true);
    await replacement.WaitForExitAsync();
    var readyRecovery = Path.Combine(run, "recovery.ready");
    var stopRecovery = Path.Combine(run, "recovery.stop");
    var recovered = Start("primary", rootA, readyRecovery, stopRecovery, eventsA);
    await Until(() => File.Exists(readyRecovery), "crash recovery readiness");
    Check(await File.ReadAllTextAsync(readyRecovery) == "primary", "abrupt termination releases OS lock");
    Pass("Abrupt process termination leaves no stale instance lock");
    await File.WriteAllTextAsync(stopRecovery, "stop");
    await Succeeded(recovered);

    var lockReady = Path.Combine(run, "lock.ready");
    var lockStop = Path.Combine(run, "lock.stop");
    var holder = Start("hold-lock", rootA, lockReady, lockStop);
    await Until(() => File.Exists(lockReady), "unresponsive lock fixture readiness");
    await Succeeded(Start("expect-unresponsive", rootA));
    Pass("An unresponsive locked profile reports failure instead of starting a second owner");
    await Succeeded(Start("expect-cancel", rootA));
    Pass("Cancellation interrupts activation while the profile lock remains held");
    await File.WriteAllTextAsync(lockStop, "stop");
    await Succeeded(holder);

    var rootC = Path.Combine(run, "profile-thread-disposal");
    var service = await SingleInstanceService.AcquireOrActivateAsync(rootC, () => { });
    Check(service is not null, "thread-disposal primary");
    await Task.Run(service!.Dispose).WaitAsync(TimeSpan.FromSeconds(3));
    await using var serviceAgain = await SingleInstanceService.AcquireOrActivateAsync(rootC, () => { });
    Check(serviceAgain is not null, "cross-thread disposal releases ownership");
    Pass("Disposal from another managed thread releases ownership without Mutex affinity");

    var rootRace = Path.Combine(run, "profile-start-race");
    var raceStop = Path.Combine(run, "race.stop");
    var racers = Enumerable.Range(0, 4).Select(index => new
    {
        Ready = Path.Combine(run, $"race-{index}.ready"),
        Events = Path.Combine(run, $"race-{index}.events")
    }).ToArray();
    var raceProcesses = racers.Select(racer => Start("primary", rootRace, racer.Ready, raceStop, racer.Events)).ToArray();
    await Until(() => racers.All(racer => File.Exists(racer.Ready)), "simultaneous-start readiness");
    Check(racers.Count(racer => File.ReadAllText(racer.Ready) == "primary") == 1, "exactly one primary in startup race");
    Check(racers.Sum(racer => Lines(racer.Events)) == 3, "all secondary startups activated primary");
    await File.WriteAllTextAsync(raceStop, "stop");
    await Task.WhenAll(raceProcesses.Select(Succeeded));
    Pass("Four simultaneous first launches elect exactly one ready listener");

    await File.WriteAllTextAsync(stopB, "stop");
    await Succeeded(primaryB);
    await File.WriteAllTextAsync(Path.Combine(run, "result.json"), JsonSerializer.Serialize(new { passed, utc = DateTimeOffset.UtcNow }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"PASS {passed.Count} single-instance process checks.");
    Console.WriteLine("Evidence: " + run);
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}
finally
{
    foreach (var child in children)
    {
        if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
        child.Dispose();
    }
}

void Pass(string name) { passed.Add(name); Console.WriteLine("PASS " + name); }
Process Start(params string[] arguments)
{
    var info = new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
    };
    info.Environment["DOTNET_DbgEnableMiniDump"] = "0";
    info.Environment["COMPlus_DbgEnableMiniDump"] = "0";
    if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        info.ArgumentList.Add(typeof(Program).Assembly.Location);
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    var process = Process.Start(info) ?? throw new IOException("Could not start instance fixture.");
    children.Add(process);
    return process;
}
static int Lines(string path)
{
    if (!File.Exists(path)) return 0;
    try { return File.ReadAllLines(path).Length; }
    catch (IOException) { return 0; }
}
static void Check(bool condition, string message) { if (!condition) throw new Exception("FAIL " + message); }
static async Task Succeeded(Process process)
{
    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
    if (process.ExitCode != 0) throw new Exception("Child failed: " + await process.StandardError.ReadToEndAsync());
}
static async Task Until(Func<bool> condition, string name)
{
    var watch = Stopwatch.StartNew();
    while (!condition())
    {
        if (watch.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(name);
        await Task.Delay(30);
    }
}
static async Task<int> Worker(string[] arguments)
{
    var mode = arguments[0];
    var root = arguments[1];
    if (mode == "primary")
    {
        await using var service = await SingleInstanceService.AcquireOrActivateAsync(root,
            () => File.AppendAllText(arguments[4], "activated\n"));
        await Publish(arguments[2], service is null ? "secondary" : "primary");
        if (service is null) return 0;
        while (!File.Exists(arguments[3])) await Task.Delay(30);
        return 0;
    }
    if (mode == "hold-lock")
    {
        var path = Directory.EnumerateFiles(root, ".micashell-instance-*.lock").Single();
        using var instanceLock = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await Publish(arguments[2], "ready");
        while (!File.Exists(arguments[3])) await Task.Delay(30);
        return 0;
    }
    if (mode == "activate")
    {
        await using var service = await SingleInstanceService.AcquireOrActivateAsync(root, () => { });
        Check(service is null, "secondary must signal, not acquire ownership");
        return 0;
    }
    if (mode == "expect-unresponsive")
    {
        var watch = Stopwatch.StartNew();
        try { await using var service = await SingleInstanceService.AcquireOrActivateAsync(root, () => { }); }
        catch (IOException ex)
        {
            Check(ex.Message.Contains("second instance was not started", StringComparison.OrdinalIgnoreCase), "precise locked-profile error");
            Check(watch.Elapsed < TimeSpan.FromSeconds(8), "bounded activation timeout");
            return 0;
        }
        throw new Exception("Unresponsive locked profile unexpectedly acquired/activated.");
    }
    if (mode == "expect-cancel")
    {
        using var cts = new CancellationTokenSource(150);
        var watch = Stopwatch.StartNew();
        try { await using var service = await SingleInstanceService.AcquireOrActivateAsync(root, () => { }, cts.Token); }
        catch (OperationCanceledException)
        {
            Check(watch.Elapsed < TimeSpan.FromSeconds(2), "prompt activation cancellation");
            return 0;
        }
        throw new Exception("Activation cancellation was ignored.");
    }
    throw new ArgumentException("Unknown worker mode.");
}
static async Task Publish(string path, string text)
{
    var temporary = path + ".tmp";
    await File.WriteAllTextAsync(temporary, text);
    File.Move(temporary, path);
}
