using GraniteInstallWizard.Models;

namespace GraniteInstallWizard.Core;

/// <summary>
/// After the install: can the app login read the database, and does each
/// site answer over HTTPS?
/// </summary>
public sealed class VerificationService
{
    private readonly Action<LogEntry> _log;

    public VerificationService(Action<LogEntry> log) => _log = log;

    private void Log(LogLevel level, string message) => _log(new LogEntry(level, message));

    /// <summary>Returns one line per check for the summary, and whether any failed.</summary>
    public async Task<(List<string> Lines, bool AnyFailed)> VerifyAsync(InstallContext c, CancellationToken token)
    {
        var lines = new List<string>();
        bool failed = false;

        try
        {
            // A SQL login is tried for real. With Windows authentication the
            // wizard can't sign in as the app pool account itself, so it
            // checks from its own connection that the account's login has
            // full rights in the database; the sites answering below is the
            // rest of the proof.
            await using var conn = await SqlConnectionFactory.OpenAsync(
                c.AppsUseWindowsAuth ? SqlConnectionFactory.Admin(c, c.DatabaseName) : SqlConnectionFactory.AppLogin(c, c.DatabaseName), token);
            if (c.AppsUseWindowsAuth)
            {
                string login = WindowsLogon.DownLevelName(c.AppDbPrincipal);
                object? rights = await SqlConnectionFactory.ScalarAsync(conn,
                    "SELECT COUNT(*) FROM sys.database_principals p WHERE p.sid = SUSER_SID(@l) AND (p.name = N'dbo' OR EXISTS (" +
                    "SELECT 1 FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id = m.role_principal_id " +
                    "WHERE m.member_principal_id = p.principal_id AND r.name = N'db_owner'));", token, ("@l", login));
                if (Convert.ToInt32(rights ?? 0) == 0 && c.LeaveDatabaseAlone)
                    Log(LogLevel.Warning, $"Database: could not confirm {login}'s rights in {c.DatabaseName} from here (see pre-flight). The sites answering below is the check that counts.");
                else if (Convert.ToInt32(rights ?? 0) == 0)
                    throw new InvalidOperationException($"Windows login {login} has no db_owner user in {c.DatabaseName}.");
                else Log(LogLevel.Success, $"Database: Windows login {login} has full rights in {c.DatabaseName} (the apps sign in as it; no password is stored).");
            }
            else
            {
                object? n = await SqlConnectionFactory.ScalarAsync(conn, "SELECT COUNT(*) FROM dbo.SystemSettings;", token);
                Log(LogLevel.Success, $"Database: login {c.AppLogin} can read {c.DatabaseName} ({n} system settings).");
            }
            lines.Add("Database login: OK");

            if (c.IsEnabled(GraniteComponent.Custodian))
            {
                object? t = await SqlConnectionFactory.ScalarAsync(conn,
                    "SELECT COUNT(*) FROM dbo.SystemSettings WHERE [Key] = N'Token' AND [Application] IN (N'GRANITECUSTODIAN', N'Granite.Custodian') AND ISNULL(CAST([Value] AS nvarchar(max)), N'') <> N'';",
                    token);
                if (Convert.ToInt32(t ?? 0) > 0)
                {
                    Log(LogLevel.Success, "Custodian token: set.");
                    lines.Add("Custodian token: OK");
                }
                else
                {
                    // Not an install failure (the sites work), but said loudly: the
                    // process catalogue stays empty until a token is set.
                    Log(LogLevel.Warning, "Custodian token: none in the database. Custodian runs but can't open the process repository until a current Custodian.md from Granite is run.");
                    lines.Add("Custodian token: MISSING");
                }
            }
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, $"Database check failed for login {c.AppDbPrincipal}: {ex.Message}");
            lines.Add("Database login: FAILED");
            failed = true;
        }

        // The certificate may not be trusted by this process yet (and an
        // existing one may not list localhost), so certificate validation is
        // skipped for this local smoke test only.
        using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        // The first request makes IIS start the app, which can take a while.
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };

        foreach (var comp in c.EnabledComponents)
        {
            string url = c.UrlFor(comp.Key, "localhost") + comp.VerifyPath;
            var (code, error) = await ProbeAsync(http, comp.Title, url, token);
            string where = $"Check the Granite*.log files in {c.InstallPathFor(comp)} and the Windows Application event log (source: IIS AspNetCore Module V2).";
            if (code is null)
            {
                Log(LogLevel.Error, $"{comp.Title}: {url} did not respond ({error}). {where}");
                lines.Add($"{comp.Title}: no response");
                failed = true;
            }
            else if (code >= 500)
            {
                Log(LogLevel.Error, $"{comp.Title}: {url} still returned HTTP {code} after waiting for it to start. {where}");
                lines.Add($"{comp.Title}: HTTP {code}");
                failed = true;
            }
            else
            {
                Log(LogLevel.Success, $"{comp.Title}: {url} responded HTTP {code}.");
                lines.Add($"{comp.Title}: HTTP {code}");
            }
        }

        // Add-ons that aren't IIS sites (v0.8.0). Any HTTP answer below 500
        // means the service is up and listening.
        var services = new List<(string Title, string Url)>();
        if (c.InstallBarTender) services.Add(("Label Printing (BarTender)", $"http://localhost:{c.BarTenderPort}/"));
        if (c.InstallTelemetry)
        {
            services.Add(("Elasticsearch", AddOnConfig.ElasticsearchUrl(c.ElasticsearchPort) + "/"));
            services.Add(("Jaeger UI", $"http://127.0.0.1:{c.JaegerUiPort}/"));
        }
        foreach (var (title, url) in services)
        {
            var (code, error) = await ProbeAsync(http, title, url, token);
            if (code is null || code >= 500)
            {
                Log(LogLevel.Error, $"{title}: {url} {(code is null ? $"did not respond ({error})" : $"returned HTTP {code}")}. Check the service in services.msc and its logs.");
                lines.Add($"{title}: {(code is null ? "no response" : $"HTTP {code}")}");
                failed = true;
            }
            else
            {
                Log(LogLevel.Success, $"{title}: {url} responded HTTP {code}.");
                lines.Add($"{title}: HTTP {code}");
            }
        }

        // Custodian's own view of its process repository (GitHub). Every
        // request returns 200 even when GitHub refuses the token, so this is
        // the only place a dead token shows.
        if (c.IsEnabled(GraniteComponent.Custodian))
        {
            var repo = await CustodianRepository.CheckAsync(http, c.UrlFor(GraniteComponent.Custodian, "localhost"), token);
            switch (repo.Health)
            {
                case RepositoryHealth.Connected:
                    Log(LogLevel.Success, $"Custodian process repository: {repo.Message}");
                    lines.Add("Custodian repository: connected");
                    break;
                case RepositoryHealth.TokenRejected:
                    Log(LogLevel.Warning, $"Custodian process repository: {repo.Message}");
                    Log(LogLevel.Warning, CustodianRepository.TokenAdvice);
                    lines.Add("Custodian repository: TOKEN REJECTED");
                    break;
                case RepositoryHealth.Failed:
                    Log(LogLevel.Warning, $"Custodian process repository: {repo.Message}");
                    lines.Add("Custodian repository: NOT CONNECTED");
                    break;
                default:
                    Log(LogLevel.Info, $"Custodian process repository not checked: {repo.Message}");
                    lines.Add("Custodian repository: not checked");
                    break;
            }
        }

        return (lines, failed);
    }

    /// <summary>
    /// A freshly started ASP.NET Core app answers 502/503 (or not at all)
    /// for a few seconds while IIS brings it up, so a 5xx or no answer is
    /// retried every 10 seconds for about a minute before it counts. The
    /// first real run (v0.2.0) reported two healthy sites as failed because
    /// it asked exactly once, 4 seconds after they started.
    /// </summary>
    private async Task<(int? Code, string Error)> ProbeAsync(HttpClient http, string title, string url, CancellationToken token)
    {
        const int attempts = 7;
        int? code = null;
        string error = string.Empty;
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                using var response = await http.GetAsync(url, token);
                code = (int)response.StatusCode;
                error = string.Empty;
                if (code < 500) return (code, error);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (token.IsCancellationRequested) throw;
                code = null;
                error = ex.Message;
            }
            if (attempt < attempts)
            {
                Log(LogLevel.Detail, $"{title}: {(code is null ? "no response yet" : $"HTTP {code}")}, still starting; retrying in 10 seconds ({attempt}/{attempts - 1}).");
                await Task.Delay(TimeSpan.FromSeconds(10), token);
            }
        }
        return (code, error);
    }
}
