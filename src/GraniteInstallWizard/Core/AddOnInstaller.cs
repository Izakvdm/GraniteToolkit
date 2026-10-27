using System.Net.Http.Headers;
using GraniteInstallWizard.Models;

namespace GraniteInstallWizard.Core;

/// <summary>
/// Installs the add-ons that run as Windows services (v0.8.0): the
/// BarTender label printing service, and Telemetry (Elasticsearch, the
/// Jaeger collector and the Jaeger UI). The ZPL label printing app and the
/// Scheduler are IIS sites and go through IisService like the core stack.
/// </summary>
/// <remarks>
/// Telemetry follows the release's own Telemetry\install.ps1 step for
/// step, done here rather than by running the script: install.ps1
/// re-launches itself elevated in a new window (so its output and exit
/// code are lost), overwrites line 61 of elasticsearch.yml by number,
/// waits on "pause" when Elasticsearch is slow, and leaves every listener
/// on all addresses. Here every listener is on 127.0.0.1 (Izak,
/// 2026-10-27: the Jaeger UI has no sign-in), the services depend on
/// Elasticsearch, restart on failure and rotate their logs.
/// </remarks>
public sealed class AddOnInstaller
{
    private readonly Action<LogEntry> _log;

    public AddOnInstaller(Action<LogEntry> log) => _log = log;

    private void Log(LogLevel level, string message) => _log(new LogEntry(level, message));

    private static string ScExe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "sc.exe");

    /// <summary>The add-on services (any of ours) that already exist on this server.</summary>
    public static HashSet<string> ExistingServices()
    {
        var names = AddOnServices.TelemetryServices.Append(AddOnServices.BarTenderServiceName);
        return names.Where(n => OperatingSystem.IsWindows() && NiFiServiceDiscovery.ServiceExists(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Every service this install would (re)create, for the chosen add-ons.</summary>
    private static IEnumerable<string> ServicesFor(InstallContext c)
    {
        if (c.InstallBarTender) yield return AddOnServices.BarTenderServiceName;
        if (c.InstallTelemetry)
        {
            // Dependents first: the Jaeger services depend on Elasticsearch.
            yield return AddOnServices.JaegerUiService;
            yield return AddOnServices.JaegerCollectorService;
            yield return AddOnServices.ElasticsearchService;
        }
    }

    /// <summary>
    /// "Replace existing": stops and deletes the chosen add-ons' existing
    /// services before the copy stage, which would otherwise fail to move
    /// folders the services hold open. A firewall rule for the same port is
    /// kept and reused by the firewall stage.
    /// </summary>
    public async Task RemoveServicesBeingReplacedAsync(InstallContext c, CancellationToken token)
    {
        var existing = ExistingServices();
        foreach (string name in ServicesFor(c).Where(existing.Contains))
        {
            token.ThrowIfCancellationRequested();
            if (c.DryRun) { Log(LogLevel.DryRun, $"Would stop and delete the existing service \"{name}\"."); continue; }
            Log(LogLevel.Warning, $"Removing the existing service \"{name}\" (being replaced)...");
            await RunAsync(ScExe, AddOnConfig.ScStop(name), token, mustSucceed: false);
            await WaitForStateAsync(name, "STOPPED", TimeSpan.FromSeconds(60), token);
            await RunAsync(ScExe, AddOnConfig.ScDelete(name), token);
            Log(LogLevel.Success, $"Removed \"{name}\".");
        }
        // Processes take a moment to exit and release their files.
        if (!c.DryRun && ServicesFor(c).Any(existing.Contains)) await Task.Delay(TimeSpan.FromSeconds(3), token);
    }

    public const string BarTenderTitle = "Label Printing (BarTender)";

    // ---------------------------------------------------------------------
    // BarTender
    // ---------------------------------------------------------------------

    /// <summary>Creates and starts the BarTender service. The config was written by the configure stage.</summary>
    public async Task<bool> InstallBarTenderAsync(InstallContext c, CancellationToken token)
    {
        string exe = Path.Combine(c.BarTenderInstallPath, AddOnServices.BarTenderExe);
        string name = AddOnServices.BarTenderServiceName;
        if (c.DryRun)
        {
            Log(LogLevel.DryRun, $"Would create the service \"{name}\" ({exe}, delayed start, restart on failure) listening on {AddOnConfig.BarTenderListenPrefix(c.BarTenderPort)}, and start it.");
            return true;
        }

        await RunAsync(ScExe, AddOnConfig.ScCreate(name, exe, name), token);
        await RunAsync(ScExe, AddOnConfig.ScDescription(name, $"Granite label printing through BarTender {c.EffectiveBarTenderVersion} (installed by the Granite Install Wizard)."), token, mustSucceed: false);
        await RunAsync(ScExe, AddOnConfig.ScFailureRestart(name), token, mustSucceed: false);
        await RunAsync(ScExe, AddOnConfig.ScStart(name), token, mustSucceed: false);
        if (await WaitForStateAsync(name, "RUNNING", TimeSpan.FromSeconds(60), token))
        {
            Log(LogLevel.Success, $"BarTender label printing service running on {LabelUrlForLog(c)}.");
            return true;
        }
        // Not fatal: the files and service are in place, and the usual cause
        // (BarTender missing, or a version that doesn't match the build) is
        // fixed outside the wizard.
        Log(LogLevel.Warning, $"The service \"{name}\" was created but didn't start. Check that BarTender {c.EffectiveBarTenderVersion} is installed and licensed on this server, and see {Path.Combine(c.BarTenderInstallPath, "logs")} and the Windows Application event log.");
        return false;
    }

    private static string LabelUrlForLog(InstallContext c) => $"http://{c.PublicHost}:{c.BarTenderPort}/";

    // ---------------------------------------------------------------------
    // Telemetry
    // ---------------------------------------------------------------------

    public async Task InstallTelemetryAsync(InstallContext c, CancellationToken token)
    {
        string home = c.TelemetryInstallPath;
        string es = Path.Combine(home, "Elasticsearch");
        string jaeger = Path.Combine(home, "Jaeger");
        string nssm = Path.Combine(home, "nssm.exe");
        string esUrl = AddOnConfig.ElasticsearchUrl(c.ElasticsearchPort);

        if (c.DryRun)
        {
            Log(LogLevel.DryRun, $"Would set Elasticsearch to {c.ElasticsearchMemory} of memory on {esUrl} (loopback only) and install it as the service \"{AddOnServices.ElasticsearchService}\".");
            Log(LogLevel.DryRun, "Would create the jaeger-ilm-policy lifecycle policy and the Jaeger indices.");
            Log(LogLevel.DryRun, $"Would install \"{AddOnServices.JaegerCollectorService}\" (OTLP on 127.0.0.1:{c.CollectorPort}) and \"{AddOnServices.JaegerUiService}\" (UI on http://127.0.0.1:{c.JaegerUiPort}/) with nssm.");
            return;
        }

        // 1. Memory and port, before the service is installed: the Windows
        //    service reads the heap from jvm.options when it's registered.
        string jvmDir = Path.Combine(es, "config", "jvm.options.d");
        Directory.CreateDirectory(jvmDir);
        await File.WriteAllTextAsync(Path.Combine(jvmDir, "memory.options"), AddOnConfig.MemoryOptions(c.ElasticsearchMemory), token);
        string yml = Path.Combine(es, "config", "elasticsearch.yml");
        await File.WriteAllTextAsync(yml, AddOnConfig.ApplyElasticsearchYml(await File.ReadAllTextAsync(yml, token), c.ElasticsearchPort), token);
        Log(LogLevel.Info, $"Elasticsearch: {c.ElasticsearchMemory} heap, {esUrl} (loopback only).");

        // 2. Elasticsearch service. ES_JAVA_HOME pins the JDK bundled with
        //    it, so a JAVA_HOME left by other software can't be picked up.
        var esEnv = new Dictionary<string, string> { ["ES_JAVA_HOME"] = Path.Combine(es, "jdk") };
        await RunAsync(Path.Combine(es, "bin", "elasticsearch-service.bat"), new[] { "install", AddOnServices.ElasticsearchService }, token,
            workingDirectory: Path.Combine(es, "bin"), environment: esEnv, timeout: TimeSpan.FromMinutes(3));
        await RunAsync(ScExe, AddOnConfig.ScDelayedAuto(AddOnServices.ElasticsearchService), token);
        await RunAsync(ScExe, AddOnConfig.ScFailureRestart(AddOnServices.ElasticsearchService), token, mustSucceed: false);
        await RunAsync(ScExe, AddOnConfig.ScStart(AddOnServices.ElasticsearchService), token, mustSucceed: false);
        if (!await WaitForStateAsync(AddOnServices.ElasticsearchService, "RUNNING", TimeSpan.FromSeconds(90), token))
            throw new InvalidOperationException($"The Elasticsearch service didn't start. See the logs in {Path.Combine(es, "logs")}. To retry, tick \"Replace existing IIS sites\" on the Websites step and run the install again.");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        if (!await WaitForHttpAsync(http, esUrl + "/", TimeSpan.FromMinutes(3), "Elasticsearch", token))
            throw new InvalidOperationException($"Elasticsearch is running but didn't answer on {esUrl} within 3 minutes. See the logs in {Path.Combine(es, "logs")}.");
        Log(LogLevel.Success, "Elasticsearch is up.");

        // 3. Index lifecycle policy and Jaeger's indices.
        await PutIlmPolicyAsync(http, esUrl, Path.Combine(home, "jaeger-ilm-policy.json"), token);
        var rollover = await RunAsync(Path.Combine(jaeger, "jaeger-es-rollover.exe"), new[] { "init", esUrl }, token, mustSucceed: false,
            environment: new Dictionary<string, string> { ["ES_USE_ILM"] = "true" });
        if (rollover.ExitCode == 0) Log(LogLevel.Success, "Jaeger indices created.");
        else if (AddOnConfig.RolloverAlreadyDone(rollover.Output)) Log(LogLevel.Info, "Jaeger indices already exist; kept.");
        else throw new InvalidOperationException($"jaeger-es-rollover init failed (exit code {rollover.ExitCode}): {rollover.Output.Trim()}");

        // 4. The two Jaeger services.
        await NssmServiceAsync(nssm, AddOnServices.JaegerCollectorService, "Jaeger Collector (granite-jaeger-collector)",
            $"Jaeger Collector service (127.0.0.1:{c.CollectorPort})", Path.Combine(jaeger, "jaeger-collector.exe"), AddOnConfig.CollectorArguments(c), jaeger, "jaeger-collector", token);
        await NssmServiceAsync(nssm, AddOnServices.JaegerUiService, "Jaeger UI (granite-jaeger-ui)",
            $"Jaeger Query service (127.0.0.1:{c.JaegerUiPort})", Path.Combine(jaeger, "jaeger-query.exe"), AddOnConfig.QueryArguments(c), jaeger, "jaeger-ui", token);
        Log(LogLevel.Success, $"Telemetry installed. Jaeger UI: http://localhost:{c.JaegerUiPort}/ (on this server only).");
    }

    private async Task NssmServiceAsync(string nssm, string service, string display, string description, string exe, string[] args, string logFolder, string logStem, CancellationToken token)
    {
        foreach (string[] call in AddOnConfig.NssmInstall(service, display, description, exe, args, logFolder, logStem))
            await RunAsync(nssm, call, token);
        await RunAsync(nssm, new[] { "start", service }, token, mustSucceed: false);
        if (await WaitForStateAsync(service, "RUNNING", TimeSpan.FromSeconds(30), token))
            Log(LogLevel.Success, $"{display} running.");
        else
            Log(LogLevel.Warning, $"{display} was installed but isn't running. See {Path.Combine(logFolder, logStem + ".err.log")}.");
    }

    private async Task PutIlmPolicyAsync(HttpClient http, string esUrl, string policyFile, CancellationToken token)
    {
        string body = await File.ReadAllTextAsync(policyFile, token);
        string url = esUrl + "/_ilm/policy/jaeger-ilm-policy";
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var content = new StringContent(body);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var response = await http.PutAsync(url, content, token);
                if (response.IsSuccessStatusCode) { Log(LogLevel.Success, "Jaeger lifecycle policy created."); return; }
                string text = await response.Content.ReadAsStringAsync(token);
                if (attempt >= 5) throw new InvalidOperationException($"Elasticsearch refused the Jaeger lifecycle policy (HTTP {(int)response.StatusCode}): {text}");
            }
            catch (HttpRequestException) when (attempt < 5) { }
            catch (TaskCanceledException) when (!token.IsCancellationRequested && attempt < 5) { }
            Log(LogLevel.Detail, $"Lifecycle policy not accepted yet; retrying in 10 seconds ({attempt}/4)...");
            await Task.Delay(TimeSpan.FromSeconds(10), token);
        }
    }

    private async Task<bool> WaitForHttpAsync(HttpClient http, string url, TimeSpan limit, string what, CancellationToken token)
    {
        var until = DateTime.UtcNow + limit;
        while (true)
        {
            try
            {
                using var response = await http.GetAsync(url, token);
                if (response.IsSuccessStatusCode) return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested) { }
            if (DateTime.UtcNow >= until) return false;
            Log(LogLevel.Detail, $"{what} not answering yet; checking again in 5 seconds...");
            await Task.Delay(TimeSpan.FromSeconds(5), token);
        }
    }

    private async Task<bool> WaitForStateAsync(string service, string state, TimeSpan limit, CancellationToken token)
    {
        var until = DateTime.UtcNow + limit;
        while (true)
        {
            var r = await ProcessRunner.RunAsync(ScExe, AddOnConfig.ScQuery(service), TimeSpan.FromSeconds(20), token);
            // 1060: the service doesn't exist, which is as stopped as it gets.
            if (state == "STOPPED" && r.ExitCode == 1060) return true;
            if (string.Equals(NiFiServiceInfo.ParseScState(r.Output), state, StringComparison.OrdinalIgnoreCase)) return true;
            if (DateTime.UtcNow >= until) return false;
            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
    }

    private async Task<ProcessResult> RunAsync(string exe, string[] args, CancellationToken token, bool mustSucceed = true,
        string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null, TimeSpan? timeout = null)
    {
        Log(LogLevel.Detail, ProcessRunner.Describe(exe, args));
        var r = await ProcessRunner.RunAsync(exe, args, timeout ?? TimeSpan.FromMinutes(2), token, workingDirectory, environment);
        if (mustSucceed && r.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(exe)} {args.FirstOrDefault()} failed (exit code {r.ExitCode}): {r.Output.Trim()}");
        return r;
    }
}
