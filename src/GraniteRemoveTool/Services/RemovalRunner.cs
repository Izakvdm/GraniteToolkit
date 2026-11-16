namespace GraniteRemoveTool.Services;

/// <summary>
/// Carries out a RemovalPlan: sites and app pools, HTTPS port bindings,
/// firewall rules, services, then the folders. With dryRun it only says
/// what it would do.
/// </summary>
/// <remarks>
/// Safe to run again after a failure: the plan is always rebuilt from what
/// is on the server now, so whatever an earlier run already removed simply
/// isn't in the next plan.
/// </remarks>
internal sealed class RemovalRunner
{
    private readonly Action<LogEntry> _log;

    public RemovalRunner(Action<LogEntry> log) => _log = log;

    private void Log(LogLevel level, string message) => _log(new LogEntry(level, message));

    private static string System32(string exe) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), exe);
    private static string Netsh => System32("netsh.exe");
    private static string Sc => System32("sc.exe");

    private async Task<ProcessResult> RunAsync(string exe, string[] args, CancellationToken token, bool mustSucceed = false)
    {
        Log(LogLevel.Detail, ProcessRunner.Describe(exe, args));
        var r = await ProcessRunner.RunAsync(exe, args, TimeSpan.FromMinutes(2), token);
        if (mustSucceed && r.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(exe)} {args.FirstOrDefault()} failed (exit code {r.ExitCode}): {r.Output.Trim()}");
        return r;
    }

    /// <summary>Returns true when everything in the plan was removed (or, for a dry run, checked).</summary>
    /// <param name="database">The install's database, when the operator ticked "also drop its database". Null leaves it alone.</param>
    public async Task<bool> RunAsync(RemovalPlan plan, bool deleteFolders, bool dryRun, DatabaseTarget? database, CancellationToken token)
    {
        if (!plan.CanRun) throw new InvalidOperationException(plan.Problems[0]);
        bool complete = true;
        string appcmd = IisCommands.AppCmdPath;
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");

        Log(LogLevel.Stage, $"{(dryRun ? "DRY RUN (nothing will be changed): removing" : "REMOVING")} the GraniteWMS install in {plan.RootFolder}");

        // ---- 0. The database, if asked for: checked and backed up before anything is removed ----
        // Once the sites are gone the install can't be picked in this tool again,
        // so everything that could stop the drop has to be found out now.
        var remover = new DatabaseRemover(_log);
        DatabaseCheck? dbCheck = null;
        if (database is not null)
        {
            dbCheck = await remover.CheckAsync(database, token);
            if (dbCheck.Problems.Count > 0)
                throw new InvalidOperationException($"{dbCheck.Problems[0]} Nothing has been changed. Untick \"Also drop its database\" to remove the install without it.");
            if (!dbCheck.Exists)
            {
                Log(LogLevel.Info, $"Database {database.Where} isn't there (already removed).");
            }
            else if (dryRun)
            {
                Log(LogLevel.DryRun, $"Would back up {database.Where} to SQL Server's backup folder ({DatabaseTargets.BackupFileName(database.Database, stamp)}), connected as {dbCheck.ConnectedAs}.");
                Log(LogLevel.DryRun, $"Would then drop the database {database.Database}, after the sites and services are gone.");
                foreach (string session in dbCheck.Sessions)
                    Log(LogLevel.DryRun, $"Connected to it right now: {session}. Anything still connected after the sites are removed stops the drop.");
                Log(LogLevel.DryRun, dbCheck.LoginKeptReason ?? $"Would drop the SQL login {database.SqlLogin}: nothing else uses it.");
            }
            else
            {
                string where = await remover.BackupAsync(database, stamp, token);
                Log(LogLevel.Success, $"Backup written: {where}");
            }
        }

        // Read before anything is removed: the folder is about to move.
        int? barTenderPort = plan.Services.Count > 0 ? ServerState.BarTenderPort(plan.RootFolder) : null;

        // ---- 1. IIS sites and their app pools -------------------------------------
        foreach (var site in plan.Sites)
        {
            token.ThrowIfCancellationRequested();
            if (dryRun)
            {
                Log(LogLevel.DryRun, $"Would stop and delete the IIS site \"{site.SiteName}\"{(site.AppPools.Count > 0 ? $" and the app pool{(site.AppPools.Count == 1 ? "" : "s")} \"{string.Join("\", \"", site.AppPools)}\"" : "")}.");
                continue;
            }
            Log(LogLevel.Info, $"Removing the IIS site \"{site.SiteName}\"...");
            await RunAsync(appcmd, IisCommands.StopSite(site.SiteName), token);
            foreach (string pool in site.AppPools) await RunAsync(appcmd, IisCommands.StopAppPool(pool), token);
            await RunAsync(appcmd, IisCommands.DeleteSite(site.SiteName), token, mustSucceed: true);
            foreach (string pool in site.AppPools)
            {
                var deleted = await RunAsync(appcmd, IisCommands.DeleteAppPool(pool), token);
                if (deleted.ExitCode != 0)
                {
                    Log(LogLevel.Warning, $"Could not delete the app pool \"{pool}\": {deleted.Output.Trim()}");
                    complete = false;
                }
            }
            Log(LogLevel.Success, $"Removed \"{site.SiteName}\".");
        }

        // ---- 2. HTTPS port bindings (http.sys) -------------------------------------
        var sslKeys = plan.Sites.SelectMany(s => s.Bindings)
            .Where(b => b.Protocol.Equals("https", StringComparison.OrdinalIgnoreCase) && plan.Ports.Contains(b.Port))
            .Select(b => IisCommands.IpPort(b.Address, b.Port))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (string ipPort in sslKeys)
        {
            token.ThrowIfCancellationRequested();
            var show = await ProcessRunner.RunAsync(Netsh, IisCommands.ShowSslCert(ipPort), TimeSpan.FromMinutes(1), token);
            if (show.ExitCode != 0 || !show.Output.Contains("Certificate Hash", StringComparison.OrdinalIgnoreCase)) continue;
            if (dryRun) { Log(LogLevel.DryRun, $"Would remove the HTTPS certificate binding on {ipPort} (the certificate itself stays)."); continue; }
            var del = await RunAsync(Netsh, IisCommands.DeleteSslCert(ipPort), token);
            if (del.ExitCode == 0) Log(LogLevel.Success, $"Removed the HTTPS certificate binding on {ipPort}.");
            else { Log(LogLevel.Warning, $"Could not remove the HTTPS certificate binding on {ipPort}: {del.Output.Trim()}"); complete = false; }
        }

        // ---- 3. Firewall rules the Install Wizard made for these ports ---------------
        var ports = plan.Ports.ToList();
        if (barTenderPort is int btPort && !ports.Contains(btPort)) ports.Add(btPort);
        foreach (string rule in RemovalPlan.CandidateFirewallRules(ports))
        {
            token.ThrowIfCancellationRequested();
            var show = await ProcessRunner.RunAsync(Netsh, IisCommands.ShowFirewallRule(rule), TimeSpan.FromMinutes(1), token);
            if (show.ExitCode != 0) continue; // no such rule
            if (dryRun) { Log(LogLevel.DryRun, $"Would delete the firewall rule \"{rule}\"."); continue; }
            var del = await RunAsync(Netsh, IisCommands.DeleteFirewallRule(rule), token);
            if (del.ExitCode == 0) Log(LogLevel.Success, $"Deleted the firewall rule \"{rule}\".");
            else { Log(LogLevel.Warning, $"Could not delete the firewall rule \"{rule}\": {del.Output.Trim()}"); complete = false; }
        }

        // ---- 4. Windows services that run from the folder ---------------------------
        foreach (string service in plan.Services)
        {
            token.ThrowIfCancellationRequested();
            if (dryRun) { Log(LogLevel.DryRun, $"Would stop and delete the Windows service \"{service}\"."); continue; }
            Log(LogLevel.Info, $"Stopping the service \"{service}\"...");
            await RunAsync(Sc, new[] { "stop", service }, token);
            if (!await WaitUntilStoppedAsync(service, TimeSpan.FromSeconds(90), token))
                throw new InvalidOperationException($"The service \"{service}\" didn't stop within 90 seconds. Stop it in services.msc, then run this again; what was removed so far is listed above.");
            await RunAsync(Sc, new[] { "delete", service }, token, mustSucceed: true);
            Log(LogLevel.Success, $"Deleted the service \"{service}\".");
        }

        // ---- 4b. The database (already backed up in step 0) ------------------------------
        if (database is not null && dbCheck is { Exists: true } && !dryRun)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token); // the apps' last connections close with their worker processes
                await remover.DropAsync(database, dropLogin: dbCheck.LoginKeptReason is null, token);
                if (dbCheck.LoginKeptReason is not null) Log(LogLevel.Info, dbCheck.LoginKeptReason);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The install's sites are already gone, so this can't be retried from here: say exactly how to finish.
                Log(LogLevel.Error, $"The database was not dropped: {ex.Message}");
                Log(LogLevel.Warning, $"To finish by hand in SSMS: {DatabaseRemover.ManualDrop(database)}");
                complete = false;
            }
        }

        // ---- 5. Folders ----------------------------------------------------------------
        if (!dryRun && (plan.Sites.Count > 0 || plan.Services.Count > 0))
            await Task.Delay(TimeSpan.FromSeconds(3), token); // worker processes and services let go of their files

        foreach (string folder in plan.Folders)
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(folder)) { Log(LogLevel.Info, $"{folder} isn't there (already removed)."); continue; }
            string backup = $"{folder}.bak-{stamp}";
            if (dryRun)
            {
                Log(LogLevel.DryRun, deleteFolders ? $"Would DELETE {folder} and everything in it." : $"Would rename {folder} to {backup}.");
                continue;
            }
            if (await MoveOrDeleteAsync(folder, backup, deleteFolders, token))
                Log(LogLevel.Success, deleteFolders ? $"Deleted {folder}." : $"Renamed {folder} to {backup}. Delete it when you're sure nothing in it is needed.");
            else
                complete = false;
        }

        if (dryRun) Log(LogLevel.Success, "Dry run finished. Nothing was changed.");
        else if (complete) Log(LogLevel.Success, database is null
            ? "The install has been removed. The database, its login, the certificate and the app pool account were left alone."
            : "The install and its database have been removed. The certificate and the app pool account were left alone.");
        else Log(LogLevel.Warning, "Finished, with the warnings above. Run it again after fixing them; it only acts on what is still there.");
        return complete;
    }

    private async Task<bool> WaitUntilStoppedAsync(string service, TimeSpan limit, CancellationToken token)
    {
        var until = DateTime.UtcNow + limit;
        while (true)
        {
            var r = await ProcessRunner.RunAsync(Sc, new[] { "query", service }, TimeSpan.FromSeconds(20), token);
            // 1060: the service doesn't exist, which is as stopped as it gets.
            if (r.ExitCode == 1060) return true;
            if (string.Equals(NiFiServiceInfo.ParseScState(r.Output), "STOPPED", StringComparison.OrdinalIgnoreCase)) return true;
            if (DateTime.UtcNow >= until) return false;
            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
    }

    /// <summary>
    /// A file still held open (a worker process slow to exit, an Explorer
    /// window, a virus scanner) makes the first try fail, so it is tried a
    /// few times before giving up with a warning.
    /// </summary>
    private async Task<bool> MoveOrDeleteAsync(string folder, string backup, bool delete, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (delete) Directory.Delete(folder, recursive: true);
                else Directory.Move(folder, backup);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 5)
                {
                    Log(LogLevel.Warning, $"Could not {(delete ? "delete" : "rename")} {folder}: {ex.Message} Something still has a file in it open. Close it (or restart the server) and {(delete ? "delete" : "rename or delete")} the folder by hand; everything else has been removed.");
                    return false;
                }
                Log(LogLevel.Detail, $"{folder} is still in use; trying again in 3 seconds ({attempt}/4)...");
                await Task.Delay(TimeSpan.FromSeconds(3), token);
            }
        }
    }
}
