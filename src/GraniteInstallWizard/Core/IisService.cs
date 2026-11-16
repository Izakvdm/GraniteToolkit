using GraniteInstallWizard.Models;

namespace GraniteInstallWizard.Core;

/// <summary>
/// Creates the app pools and HTTPS sites through appcmd.exe and binds the
/// certificate through netsh (see IisCommands for why not
/// Microsoft.Web.Administration).
/// </summary>
public sealed class IisService
{
    /// <summary>Identifies this wizard's http.sys SSL bindings in "netsh http show sslcert".</summary>
    private static readonly Guid AppId = new("5b9e0c3a-6a47-4a9e-9d3c-7e1f2a8b4c61");

    private readonly Action<LogEntry> _log;

    public IisService(Action<LogEntry> log) => _log = log;

    private void Log(LogLevel level, string message) => _log(new LogEntry(level, message));

    public static bool IisInstalled => File.Exists(IisCommands.AppCmdPath);

    public static async Task<IReadOnlyList<IisSite>> ListSitesAsync(CancellationToken token)
    {
        if (!IisInstalled) return Array.Empty<IisSite>();
        var r = await ProcessRunner.RunAsync(IisCommands.AppCmdPath, IisCommands.ListSites(), TimeSpan.FromMinutes(1), token);
        return r.ExitCode == 0 ? IisCommands.ParseSites(r.Output) : Array.Empty<IisSite>();
    }

    public static async Task<IReadOnlyList<string>> ListAppPoolsAsync(CancellationToken token)
    {
        if (!IisInstalled) return Array.Empty<string>();
        var r = await ProcessRunner.RunAsync(IisCommands.AppCmdPath, IisCommands.ListAppPools(), TimeSpan.FromMinutes(1), token);
        return r.ExitCode == 0 ? IisCommands.ParseAppPoolNames(r.Output) : Array.Empty<string>();
    }

    private async Task<ProcessResult> RunAsync(string exe, string[] args, CancellationToken token, bool mustSucceed = true)
    {
        // Redacted: the app pool account's password is an appcmd argument.
        Log(LogLevel.Detail, ProcessRunner.Describe(exe, IisCommands.Redact(args)));
        var r = await ProcessRunner.RunAsync(exe, args, TimeSpan.FromMinutes(2), token);
        if (mustSucceed && r.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(exe)} failed (exit code {r.ExitCode}): {r.Output.Trim()}");
        return r;
    }

    public async Task CreateSitesAsync(InstallContext c, string certThumbprint, CancellationToken token)
    {
        // null: each pool runs as its own ApplicationPoolIdentity.
        string? account = c.AppPoolAccountName;
        string? password = account is null ? null : c.AppPoolPassword;

        if (c.DryRun)
        {
            if (account is not null)
                Log(LogLevel.DryRun, $"Would add {account} to IIS_IUSRS, run every app pool as it, and give it Modify rights on each app folder.");
            foreach (var comp in c.EnabledComponents)
            {
                var s = c.Sites[comp.Key];
                Log(LogLevel.DryRun, $"Would create app pool \"{s.SiteName}\" (No Managed Code, AlwaysRunning, running as {account ?? "ApplicationPoolIdentity"}) and HTTPS site \"{s.SiteName}\" on port {s.Port} -> {c.InstallPathFor(comp)}");
            }
            return;
        }

        if (!IisInstalled)
            throw new InvalidOperationException($"appcmd.exe not found at {IisCommands.AppCmdPath}. IIS should have been installed by the prerequisites stage.");

        string appcmd = IisCommands.AppCmdPath;
        var pools = await ListAppPoolsAsync(token);
        var sites = await ListSitesAsync(token);
        int nextId = sites.Count == 0 ? 1 : sites.Max(s => s.Id) + 1;

        if (account is not null)
        {
            // IIS starts a custom account's worker process with a batch
            // logon. On a default server that right comes with IIS_IUSRS.
            Log(LogLevel.Info, $"App pools will run as {account}.");
            var member = await RunAsync(NetExe, IisCommands.AddToIisUsers(account), token, mustSucceed: false);
            if (member.ExitCode == 0) Log(LogLevel.Success, $"{account} added to the IIS_IUSRS group.");
            else if (member.Output.Contains("1378", StringComparison.Ordinal)) Log(LogLevel.Info, $"{account} is already in the IIS_IUSRS group.");
            else Log(LogLevel.Warning, $"Could not add {account} to IIS_IUSRS: {member.Output.Trim()} The app pools only start if the account has the \"Log on as a batch job\" right; add it to IIS_IUSRS by hand if they don't.");
        }

        foreach (var comp in c.EnabledComponents)
        {
            token.ThrowIfCancellationRequested();
            var s = c.Sites[comp.Key];
            string pool = s.SiteName;
            string path = c.InstallPathFor(comp);

            if (pools.Contains(pool, StringComparer.OrdinalIgnoreCase))
            {
                Log(LogLevel.Warning, $"App pool {pool} already exists; reconfiguring it.");
                await RunAsync(appcmd, IisCommands.ConfigureAppPool(pool, account, password), token);
            }
            else
            {
                await RunAsync(appcmd, IisCommands.AddAppPool(pool, account, password), token);
            }

            await RunAsync(appcmd, IisCommands.AddSite(s.SiteName, nextId++, path, s.Port), token);
            await RunAsync(appcmd, IisCommands.SetAppPoolForRootApp(s.SiteName, pool), token);
            await RunAsync(appcmd, IisCommands.EnablePreload(s.SiteName), token);

            // Replace any stale http.sys binding on this port (left by an
            // earlier, removed site) rather than failing on "already exists".
            var existing = await RunAsync("netsh.exe", IisCommands.ShowSslCert(s.Port), token, mustSucceed: false);
            if (existing.ExitCode == 0 && existing.Output.Contains("Certificate Hash", StringComparison.OrdinalIgnoreCase))
            {
                Log(LogLevel.Warning, $"Port {s.Port} already had an SSL certificate binding in http.sys; replacing it.");
                await RunAsync("netsh.exe", IisCommands.DeleteSslCert(s.Port), token);
            }
            await RunAsync("netsh.exe", IisCommands.AddSslCert(s.Port, certThumbprint, AppId), token);

            var acl = await RunAsync("icacls.exe", IisCommands.GrantFolderModify(path, pool, account), token, mustSucceed: false);
            if (acl.ExitCode != 0) Log(LogLevel.Warning, $"Could not grant {account ?? "the app pool"} write access to {path}: {acl.Output.Trim()}");
            Log(LogLevel.Info, $"{s.SiteName} configured.");
        }

        // Start everything only once every site is fully configured.
        // v0.2.0 started each site straight after configuring it; the first
        // real run showed the Business API's log going "Application started"
        // then "Application is shutting down" in the same millisecond while
        // later sites were still being written to applicationHost.config,
        // and the verify stage caught it mid-restart (HTTP 503). An
        // AlwaysRunning pool starts the moment it's created, so the pool is
        // recycled here once to give each app a clean start with its final
        // settings.
        foreach (var comp in c.EnabledComponents)
        {
            token.ThrowIfCancellationRequested();
            var s = c.Sites[comp.Key];
            await RunAsync(appcmd, IisCommands.StartAppPool(s.SiteName), token, mustSucceed: false);
            await RunAsync(appcmd, IisCommands.RecycleAppPool(s.SiteName), token, mustSucceed: false);
            await RunAsync(appcmd, IisCommands.StartSite(s.SiteName), token, mustSucceed: false);
            Log(LogLevel.Success, $"{s.SiteName}: {c.UrlFor(comp.Key)}");
        }

        if (account is not null) await WarnAboutStoppedPoolsAsync(c, account, token);
    }

    private static string NetExe => Path.Combine(Environment.SystemDirectory, "net.exe");

    /// <summary>
    /// A pool whose account can't log on is stopped by IIS as soon as it
    /// tries to start a worker process (event 5021 or 5057 in the System
    /// log), and the site then answers 503. Saying so here, with the usual
    /// cause, beats leaving it to the verify stage's bare "HTTP 503".
    /// </summary>
    private async Task WarnAboutStoppedPoolsAsync(InstallContext c, string account, CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromSeconds(3), token);
        var r = await ProcessRunner.RunAsync(IisCommands.AppCmdPath, IisCommands.ListAppPools(), TimeSpan.FromMinutes(1), token);
        if (r.ExitCode != 0) return;
        var wanted = c.EnabledComponents.Select(comp => c.Sites[comp.Key].SiteName).ToList();
        var stopped = IisCommands.ParseAppPools(r.Output)
            .Where(p => wanted.Contains(p.Name, StringComparer.OrdinalIgnoreCase) && p.State.Equals("Stopped", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name)
            .ToList();
        if (stopped.Count > 0)
            Log(LogLevel.Warning, $"Stopped app pool{(stopped.Count == 1 ? "" : "s")}: {string.Join(", ", stopped)}. IIS stops a pool when its account can't log on. Check that {account} has the \"Log on as a batch job\" right (a domain policy can take it away from IIS_IUSRS) and isn't locked or expired, then start the pool{(stopped.Count == 1 ? "" : "s")} in IIS Manager. The System event log (source WAS) has the reason.");
    }

    /// <summary>
    /// Removes the existing IIS sites that have Step 4's names ("Replace
    /// existing IIS sites"), with their same-named app pools, the http.sys
    /// certificate bindings on their https ports, and this wizard's
    /// firewall rules for their old ports. Runs before the copy stage.
    /// </summary>
    public async Task RemoveSitesBeingReplacedAsync(InstallContext c, CancellationToken token)
    {
        var sites = await ListSitesAsync(token);
        var pools = await ListAppPoolsAsync(token);
        bool removedAny = false;

        foreach (var comp in c.EnabledComponents)
        {
            token.ThrowIfCancellationRequested();
            string wanted = c.Sites[comp.Key].SiteName;
            foreach (var site in sites.Where(s => string.Equals(s.Name, wanted, StringComparison.OrdinalIgnoreCase)))
            {
                string name = site.Name;

                if (c.DryRun)
                {
                    Log(LogLevel.DryRun, $"Would stop and remove the existing IIS site \"{site.Name}\" and its app pool, SSL bindings and firewall rules (ports {string.Join(", ", site.Bindings.Select(b => b.Port))}).");
                    continue;
                }

                Log(LogLevel.Warning, $"Removing the existing IIS site \"{site.Name}\" (being replaced)...");
                string appcmd = IisCommands.AppCmdPath;
                await RunAsync(appcmd, IisCommands.StopSite(site.Name), token, mustSucceed: false);
                if (pools.Contains(name, StringComparer.OrdinalIgnoreCase))
                    await RunAsync(appcmd, IisCommands.StopAppPool(name), token, mustSucceed: false);
                await RunAsync(appcmd, IisCommands.DeleteSite(site.Name), token);
                if (pools.Contains(name, StringComparer.OrdinalIgnoreCase))
                    await RunAsync(appcmd, IisCommands.DeleteAppPool(name), token, mustSucceed: false);

                foreach (var binding in site.Bindings.Where(b => b.Protocol.Equals("https", StringComparison.OrdinalIgnoreCase)))
                {
                    var show = await RunAsync("netsh.exe", IisCommands.ShowSslCert(binding.Port), token, mustSucceed: false);
                    if (show.ExitCode == 0 && show.Output.Contains("Certificate Hash", StringComparison.OrdinalIgnoreCase))
                        await RunAsync("netsh.exe", IisCommands.DeleteSslCert(binding.Port), token, mustSucceed: false);
                }
                foreach (var binding in site.Bindings)
                {
                    string rule = IisCommands.FirewallRuleName(comp.Title, binding.Port);
                    var show = await ProcessRunner.RunAsync("netsh.exe", IisCommands.ShowFirewallRule(rule), TimeSpan.FromMinutes(1), token);
                    if (show.ExitCode == 0) await RunAsync("netsh.exe", IisCommands.DeleteFirewallRule(rule), token, mustSucceed: false);
                }
                Log(LogLevel.Success, $"Removed \"{site.Name}\".");
                removedAny = true;
            }
        }

        // The worker processes take a moment to exit and release their files.
        if (removedAny) await Task.Delay(TimeSpan.FromSeconds(3), token);
    }

    /// <summary>
    /// Inbound rules for every IIS site and, since v0.8.0, the BarTender
    /// service's port. Telemetry gets none: it listens on 127.0.0.1 only.
    /// </summary>
    public async Task OpenFirewallAsync(InstallContext c, CancellationToken token)
    {
        var openings = c.EnabledComponents.Select(comp => (comp.Title, c.Sites[comp.Key].Port)).ToList();
        if (c.InstallBarTender) openings.Add((AddOnInstaller.BarTenderTitle, c.BarTenderPort));

        foreach (var (title, port) in openings)
        {
            string rule = IisCommands.FirewallRuleName(title, port);
            if (c.DryRun) { Log(LogLevel.DryRun, $"Would open inbound TCP {port} ({rule})"); continue; }

            var show = await ProcessRunner.RunAsync("netsh.exe", IisCommands.ShowFirewallRule(rule), TimeSpan.FromMinutes(1), token);
            if (show.ExitCode == 0) { Log(LogLevel.Info, $"Firewall rule already exists: {rule}"); continue; }
            await RunAsync("netsh.exe", IisCommands.AddFirewallRule(rule, port), token);
            Log(LogLevel.Success, $"Opened inbound TCP {port} ({rule}).");
        }
    }
}
