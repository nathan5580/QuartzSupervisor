using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

var check = args.Contains("--check");
var options = args.Where(value => value != "--check").ToArray();
var mode = options.FirstOrDefault() ?? "demo";
var language = options.ElementAtOrDefault(1) ?? "auto";
if (options.Length > 2 || mode is not ("demo" or "multi") || language is not ("auto" or "en" or "fr" or "de" or "lb"))
{
    Console.Error.WriteLine("dotnet QuartzSupervisor.Demo.dll [demo|multi] [auto|en|fr|de|lb] [--check]");
    return mode is "--help" or "-h" ? 0 : 2;
}

var children = new List<Process>();
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var signal = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM,
    context => { context.Cancel = true; stop.Cancel(); });
try
{
    var address = mode == "demo"
        ? await StartAsync("Embedded", "Embedded.dll",
            ["--environment", "Development", "--urls", "http://127.0.0.1:0", "--Dashboard:Branding:Language", language])
        : await MultipleAsync();
    var url = address + "/quartz-supervisor/";
    Console.WriteLine($"Quartz Supervisor · {url}");
    if (check)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        var page = await http.GetStringAsync(url, stop.Token);
        if (!page.Contains("dashboard-shell.js", StringComparison.Ordinal))
            throw new InvalidOperationException("The viewer did not return the dashboard.");
        Console.WriteLine("The dashboard responded. Stopping the demo.");
        return 0;
    }

    Console.WriteLine("Ctrl+C stops all demo services and clears their in-memory jobs.");
    if (!OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("QS_OPEN") != "0")
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { Console.WriteLine("Open the address above in your browser."); }
    }
    await Task.WhenAny(children.Select(p => p.WaitForExitAsync(stop.Token)));
    if (!stop.IsCancellationRequested)
    {
        Console.Error.WriteLine("A demo service has stopped. Restart the launcher to try again.");
        return 1;
    }
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
catch (Exception error) when (error is IOException or TimeoutException or HttpRequestException or InvalidOperationException or System.ComponentModel.Win32Exception)
{
    Console.Error.WriteLine($"Could not start the demo. Check the extracted files and ASP.NET Core 11 runtime. {error.Message}");
    return 1;
}
finally
{
    foreach (var child in children.AsEnumerable().Reverse())
    {
        try
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
        catch (InvalidOperationException) { }
        finally { child.Dispose(); }
    }
}

async Task<string> MultipleAsync()
{
    Console.WriteLine("Starting Quartz 3 and Quartz 4 on local ports…");
    var stockToken = RandomNumberGenerator.GetHexString(48);
    var ordersToken = RandomNumberGenerator.GetHexString(48);
    var stock = await StartAsync("Quartz3Api", "Quartz3Api.dll", ["--Port", "0", "--AllowControl", "true"],
        new() { ["DemoToken"] = stockToken });
    var orders = await StartAsync("Quartz4Api", "Quartz4Api.dll", ["--Port", "0"],
        new() { ["DemoToken"] = ordersToken });
    return await StartAsync("Standalone", "QuartzSupervisor.Standalone.dll",
        ["--port", "0", "--language", language, "--allow-control",
         "--api", $"stock={stock}/quartz-api", "--Apis:stock:Environment", "Staging",
         "--api", $"orders={orders}/quartz-api", "--Apis:orders:Environment", "Production", "--Apis:orders:ReadOnly", "true"],
        new() { ["QS_Apis__stock__Token"] = stockToken, ["QS_Apis__orders__Token"] = ordersToken });
}

async Task<string> StartAsync(string directory, string dll, string[] arguments, Dictionary<string, string>? settings = null)
{
    stop.Token.ThrowIfCancellationRequested();
    var folder = Path.Combine(AppContext.BaseDirectory, directory);
    if (!File.Exists(Path.Combine(folder, dll))) throw new FileNotFoundException($"Missing {directory}/{dll}.");
    var info = new ProcessStartInfo(Environment.ProcessPath ?? "dotnet")
    {
        WorkingDirectory = folder,
        UseShellExecute = false,
        RedirectStandardOutput = true
    };
    info.ArgumentList.Add(dll);
    foreach (var argument in arguments) info.ArgumentList.Add(argument);

    // Keep host configuration, API credentials, listeners and proxies out of the samples.
    info.Environment.Clear();
    foreach (var name in new[] { "PATH", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "SystemRoot", "TEMP", "TMP", "TMPDIR", "DOTNET_ROOT", "LANG", "TZ" })
        if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
    info.Environment["Logging__LogLevel__Default"] = "Warning";
    info.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";
    if (settings is not null) foreach (var pair in settings) info.Environment[pair.Key] = pair.Value;

    var listening = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var child = new Process { StartInfo = info, EnableRaisingEvents = true };
    child.OutputDataReceived += (_, e) =>
    {
        const string prefix = "Now listening on: http://127.0.0.1:";
        var line = e.Data?.Trim();
        if (line?.StartsWith(prefix, StringComparison.Ordinal) == true &&
            ushort.TryParse(line.AsSpan(prefix.Length), out var port) && port > 0)
            listening.TrySetResult($"http://127.0.0.1:{port}");
    };
    child.Exited += (_, _) => listening.TrySetException(new InvalidOperationException($"{directory} stopped during startup."));
    if (!child.Start()) throw new InvalidOperationException($"Could not start {directory}.");
    children.Add(child);
    child.BeginOutputReadLine();
    return await listening.Task.WaitAsync(TimeSpan.FromSeconds(30), stop.Token);
}
