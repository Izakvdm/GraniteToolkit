using System.Net.Http;
using GraniteDbSwitcher.Models;
using Microsoft.Data.SqlClient;

namespace GraniteDbSwitcher.Core;

public sealed class SwitchOptions
{
    public bool FixLoginAccess { get; init; } = true;
    public bool RecyclePools { get; init; } = true;
    public bool WarmUp { get; init; } = true;
}

/// <summary>
/// Points every database-connected app in one install at another database,
/// on the SQL Server the apps already use or on another one: check the
/// database is there, fix login access, check the apps' login can open it,
/// rewrite the connection strings, recycle the pools, and wait for the apps
/// to answer.
/// </summary>
public sealed class SwitchRunner
{
    public const string BackupSuffix = ".before-dbswitcher";

    private readonly Action<LogEntry> _log;

    public SwitchRunner(Action<LogEntry> log) => _log = log;

    private void Log(LogLevel level, string message) => _log(new LogEntry(level, message));

    /// <param name="admin">How the switcher signs in. Its server is the target server: the one the database list came from.</param>
    public async Task<bool> RunAsync(GraniteInstall install, SqlAdminIdentity admin, string targetDb, SwitchOptions options, CancellationToken token)
    {
        string targetServer = admin.Server.Trim();
        if (targetServer.Length == 0)
            throw new InvalidOperationException("No SQL Server was given for the target database.");

        Log(LogLevel.Stage, $"Switching {install.RootFolder} to {targetDb} on {targetServer}");

        var states = install.DatabaseApps.Select(AppConnectionReader.Read).ToList();
        foreach (var bad in states.Where(s => s.Problem is not null))
            throw new InvalidOperationException($"{bad.App.Title}: {bad.Problem}");
        if (states.Count == 0)
            throw new InvalidOperationException("No Business API, Custodian or Process App was found in this install.");

        var movedFrom = states.Where(s => !SameServer(s.Server, targetServer))
                              .Select(s => string.IsNullOrWhiteSpace(s.Server) ? "(no server)" : s.Server!.Trim())
                              .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (movedFrom.Count > 0)
            Log(LogLevel.Warning, $"This also moves the apps to another SQL Server: {string.Join(", ", movedFrom)} -> {targetServer}.");

        // Everything below is checked on the target server, as the switcher's
        // own sign-in, before any file is touched.
        SqlConnection c;
        try
        {
            c = await SqlAccess.OpenAsync(SqlAccess.Admin(admin), token);
        }
        catch (SqlException ex)
        {
            throw new InvalidOperationException($"Couldn't connect to {targetServer} ({ex.Message}). Nothing was changed.", ex);
        }

        await using (c)
        {
            object? dbId = await SqlAccess.ScalarAsync(c, "SELECT DB_ID(@db);", token, ("@db", targetDb));
            if (dbId is null)
                throw new InvalidOperationException($"There is no database called {targetDb} on {targetServer}. Nothing was changed.");

            // The apps normally share one login; fix access for each distinct one.
            if (options.FixLoginAccess)
            {
                foreach (string login in states.Where(s => !s.IntegratedSecurity && !string.IsNullOrWhiteSpace(s.User))
                                               .Select(s => s.User!).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        await LoginAccess.EnsureAsync(c, targetDb, login, _log, token);
                    }
                    catch (SqlException ex)
                    {
                        throw new InvalidOperationException(
                            $"Couldn't give login \"{login}\" access to {targetDb} on {targetServer} ({ex.Message}). Nothing was changed in the apps' files.", ex);
                    }
                }

                string? clr = await LoginAccess.ClrWarningAsync(c, targetDb, token);
                if (clr is not null) Log(LogLevel.Warning, clr);
            }

            // Apps on Windows authentication connect as their app pool identity.
            // The switcher runs as the person using it and can't sign in as that
            // identity, so a check under its own account would prove nothing
            // about the apps. Check the database is readable, and say so.
            var integrated = states.Where(s => s.IntegratedSecurity).ToList();
            if (integrated.Count > 0)
            {
                string titles = string.Join(", ", integrated.Select(s => s.App.Title));
                try
                {
                    await SqlAccess.ScalarInAsync(c, targetDb, "SELECT COUNT(*) FROM dbo.SystemSettings;", token);
                }
                catch (SqlException ex)
                {
                    throw new InvalidOperationException(
                        $"{targetDb} on {targetServer} couldn't be read ({ex.Message}). Nothing was changed.", ex);
                }
                Log(LogLevel.Warning,
                    $"{titles}: connect{(integrated.Count == 1 ? "s" : "")} with Windows authentication, as the app pool identity. " +
                    $"The switcher can't check or change that identity's access, so make sure it can use {targetDb} on {targetServer}.");
            }
        }

        // Prove each SQL login the apps use can open the target, signing in
        // exactly as the app will, before touching any file.
        foreach (var group in states.Where(s => !s.IntegratedSecurity).GroupBy(s => ConnectionStringFor(s, targetServer, targetDb)))
        {
            string titles = string.Join(", ", group.Select(s => s.App.Title));
            string login = group.First().User ?? "(no login)";
            try
            {
                await using var check = await SqlAccess.OpenAsync(SqlAccess.ForCheck(group.Key), token);
                await SqlAccess.ScalarAsync(check, "SELECT COUNT(*) FROM dbo.SystemSettings;", token);
                Log(LogLevel.Success, $"{titles}: login \"{login}\" can read {targetDb} on {targetServer}.");
            }
            catch (SqlException ex)
            {
                string hint = movedFrom.Count > 0
                    ? $" The login must exist on {targetServer} with the same password the apps use now."
                    : string.Empty;
                throw new InvalidOperationException(
                    $"{titles} wouldn't be able to use {targetDb} on {targetServer} with login \"{login}\" ({ex.Message}).{hint} Nothing was changed in the apps' files.", ex);
            }
        }

        // Rewrite the files, all or nothing.
        var originals = new List<(string Path, byte[] Bytes)>();
        try
        {
            foreach (var s in states)
            {
                string path = s.App.AppSettingsPath;
                byte[] before = await File.ReadAllBytesAsync(path, token);
                var target = AppSettingsConnectionEditor.Pick(AppSettingsConnectionEditor.Find(before), s.App.ConnectionName!)!;
                string newValue = ConnectionStringFor(s, targetServer, targetDb);
                if (newValue == target.Value)
                {
                    Log(LogLevel.Info, $"{s.App.Title}: already on {targetDb} on {targetServer}.");
                    continue;
                }

                string backup = path + BackupSuffix;
                if (!File.Exists(backup)) await File.WriteAllBytesAsync(backup, before, token);

                byte[] after = AppSettingsConnectionEditor.Replace(before, target, newValue);
                originals.Add((path, before));
                await File.WriteAllBytesAsync(path, after, token);
                Log(LogLevel.Success, SameServer(s.Server, targetServer)
                    ? $"{s.App.Title}: {s.Database ?? "(no database)"} -> {targetDb}"
                    : $"{s.App.Title}: {s.Database ?? "(no database)"} on {s.Server ?? "(no server)"} -> {targetDb} on {targetServer}");
            }
        }
        catch
        {
            foreach (var (path, bytes) in originals)
            {
                try { File.WriteAllBytes(path, bytes); } catch { /* reported below */ }
            }
            Log(LogLevel.Error, "Writing appsettings.json failed; the files already changed were put back.");
            throw;
        }

        if (options.RecyclePools)
        {
            var poolStates = await IisService.PoolStatesAsync(token);
            foreach (string pool in states.Select(s => s.App.AppPool).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                poolStates.TryGetValue(pool, out string? state);
                await IisService.RecycleOrStartAsync(pool, state, _log, token);
            }
            Log(LogLevel.Success, "App pools recycled.");
        }
        else
        {
            Log(LogLevel.Warning, "App pools weren't recycled: the apps keep using the old database until they restart.");
        }

        bool allUp = true;
        if (options.RecyclePools && options.WarmUp)
        {
            foreach (var s in states)
                allUp &= await WarmUpAsync(s.App, token);
        }

        Log(allUp ? LogLevel.Success : LogLevel.Warning,
            allUp ? $"Done. {install.RootFolder} is on {targetDb} ({targetServer}). Sign in to Web Desktop again; the old session belongs to the previous database."
                  : $"Switched to {targetDb}, but not every app answered yet. Check the app's stdout log or Event Viewer if it stays down.");
        return allUp;
    }

    public static bool SameServer(string? a, string? b) =>
        AppConnectionReader.NormaliseServer(a) == AppConnectionReader.NormaliseServer(b);

    /// <summary>The app's current connection string pointed at the target database and server.</summary>
    public static string ConnectionStringFor(AppConnectionState s, string targetServer, string targetDb) =>
        ConnectionStringFor(s.ConnectionString!, targetServer, targetDb);

    /// <summary>
    /// The connection string with the database changed. The server is only
    /// rewritten when the target really is another server, so ".\X" isn't
    /// replaced by "MACHINE\X" for no reason.
    /// </summary>
    public static string ConnectionStringFor(string connectionString, string targetServer, string targetDb)
    {
        string? current = ConnectionStringEditor.Parse(connectionString).Server;
        return ConnectionStringEditor.WithTarget(connectionString, SameServer(current, targetServer) ? null : targetServer.Trim(), targetDb);
    }

    /// <summary>Requests the site root until it answers with anything but a 5xx, for up to a minute.</summary>
    private async Task<bool> WarmUpAsync(GraniteApp app, CancellationToken token)
    {
        string? url = app.LocalUrl;
        if (url is null) return true;

        using var handler = new HttpClientHandler
        {
            // Local check only; the sites use the machine's self-signed certificate.
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };

        var deadline = DateTime.UtcNow.AddSeconds(60);
        string last = "no answer";
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var response = await http.GetAsync(url, token);
                int code = (int)response.StatusCode;
                if (code < 500)
                {
                    Log(LogLevel.Success, $"{app.Title} is up ({url}, HTTP {code}).");
                    return true;
                }
                last = $"HTTP {code}";
            }
            catch (HttpRequestException ex) { last = ex.Message; }
            catch (TaskCanceledException) when (!token.IsCancellationRequested) { last = "timed out"; }
            await Task.Delay(2000, token);
        }
        Log(LogLevel.Warning, $"{app.Title} didn't answer at {url} within a minute ({last}).");
        return false;
    }
}
