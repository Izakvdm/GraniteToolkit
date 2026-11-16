using GraniteInstallWizard.Models;
using Microsoft.Data.SqlClient;

namespace GraniteInstallWizard.Core;

/// <summary>
/// The database stage: app login, GraniteDatabase_Create.sql, the login's
/// database user, the Hotfix scripts, then the Custodian token and
/// Report Server address.
/// </summary>
public sealed class DatabaseInstaller
{
    private readonly Action<LogEntry> _log;

    public DatabaseInstaller(Action<LogEntry> log) => _log = log;

    private void Log(LogLevel level, string message) => _log(new LogEntry(level, message));

    public async Task RunAsync(InstallContext c, CancellationToken token)
    {
        if (c.LeaveDatabaseAlone)
        {
            // Step 3: "Leave the database exactly as it is". Pre-flight has
            // already checked, read-only, that the apps' sign-in works.
            Log(LogLevel.Info, $"Database {c.DatabaseName} is left exactly as it is: no login, user, role membership, script, Custodian token or setting is created or changed.");
            if (c.IsEnabled(GraniteComponent.Custodian))
                Log(LogLevel.Info, "Custodian uses whatever token and Report Server address the database already holds.");
            return;
        }

        var variables = new Dictionary<string, string>
        {
            ["DatabaseName"] = c.DatabaseName,
            ["DefaultFilePrefix"] = c.DatabaseName
        };

        // Parse first: a script this wizard can't run should stop the
        // install before anything has been created, not halfway through.
        bool createNew = c.DatabaseMode == DatabaseMode.CreateNew;
        ParsedSqlScript? create = null;
        if (createNew)
        {
            string createText = await File.ReadAllTextAsync(c.CreateScriptPath, token);
            create = GraniteSqlScriptParser.Parse(createText, variables);
            if (create.UnresolvedVariables.Count > 0)
                throw new InvalidOperationException($"GraniteDatabase_Create.sql uses SQLCMD variables with no value: {string.Join(", ", create.UnresolvedVariables)}.");
        }

        var hotfixScripts = new List<(string Label, ParsedSqlScript Script)>();
        if (c.ApplyDatabaseHotfix)
        {
            var sources = HotfixScripts.Find(c);
            if (sources.Count == 0)
                Log(LogLevel.Info, "This release has no Hotfix database scripts; nothing to run.");
            foreach (var source in sources)
            {
                string text = await File.ReadAllTextAsync(source.Path, token);
                if (source.IsMarkdown)
                {
                    var blocks = GraniteSqlScriptParser.ExtractMarkdownSqlBlocks(text);
                    for (int i = 0; i < blocks.Count; i++)
                        hotfixScripts.Add(($"{source.Label} (SQL block {i + 1})", GraniteSqlScriptParser.Parse(blocks[i], variables)));
                }
                else
                {
                    hotfixScripts.Add((source.Label, GraniteSqlScriptParser.Parse(GraniteSqlScriptParser.ToCreateOrAlter(text), variables)));
                }
            }
        }

        // The Custodian token is read and checked here too, before anything
        // is created. See CustodianToken for why it isn't left to the hotfix.
        bool setToken = c.IsEnabled(GraniteComponent.Custodian);
        // A file picked on Step 3 is a deliberate replacement (a token GitHub
        // now refuses), so it overwrites; the release's copy only fills a gap.
        bool overwriteToken = createNew || !string.IsNullOrWhiteSpace(c.CustodianTokenFile);
        CustodianTokenValues? tokenValues = null;
        string tokenSource = "";
        if (setToken)
        {
            if (c.CustodianTokenSource is { } source)
            {
                tokenSource = source.Label;
                tokenValues = CustodianToken.Parse(File.ReadAllText(source.Path), tokenSource);
            }
            else
            {
                Log(LogLevel.Warning, CustodianToken.NoSourceText);
            }
        }

        // Custodian's Report Server address, found on this server (read-only).
        string? reportServerUrl = null;
        if (setToken)
        {
            string netsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "netsh.exe");
            var acl = await ProcessRunner.RunAsync(netsh, new[] { "http", "show", "urlacl" }, TimeSpan.FromSeconds(30), token);
            reportServerUrl = acl.ExitCode == 0 ? ReportServerSetting.FromUrlAcl(acl.Output, Environment.MachineName) : null;
            if (reportServerUrl is null) Log(LogLevel.Info, ReportServerSetting.NotFoundText);
        }

        if (c.DryRun)
        {
            if (reportServerUrl is not null)
                Log(LogLevel.DryRun, $"Would set Custodian's {ReportServerSetting.Key} to {reportServerUrl} if it's empty.");
            if (c.AppsUseWindowsAuth)
                Log(LogLevel.DryRun, $"Would create the Windows login {c.AppDbPrincipal} in SQL Server if it doesn't exist (no password: the apps sign in as the app pool account).");
            else
                Log(LogLevel.DryRun, c.ResetExistingAppLoginPassword
                    ? $"Would create SQL login {c.AppLogin} if it doesn't exist, or change its password to the one entered if it exists with a different one."
                    : $"Would create SQL login {c.AppLogin} if it doesn't exist.");
            if (create is not null)
                Log(LogLevel.DryRun, $"Would run GraniteDatabase_Create.sql as {c.DatabaseName} ({create.Batches.Count} batches).");
            else
                Log(LogLevel.DryRun, $"Would use the existing database {c.DatabaseName} as it is (create script not run, data kept).");
            Log(LogLevel.DryRun, $"Would map login {c.AppDbPrincipal} into {c.DatabaseName} as db_owner.");
            foreach (var (label, script) in hotfixScripts)
                Log(LogLevel.DryRun, $"Would run {label} ({script.Batches.Count} batch{(script.Batches.Count == 1 ? "" : "es")}).");
            if (tokenValues is not null)
                Log(LogLevel.DryRun, overwriteToken
                    ? $"Would set the Custodian token from {tokenSource} (version {tokenValues.Version})."
                    : $"Would add the Custodian token from {tokenSource} if {c.DatabaseName} has none (an existing token is kept).");
            return;
        }

        // The server principal the apps sign in as. With Windows
        // authentication (v0.11.0) that is the app pool account, in the
        // DOMAIN\user form CREATE LOGIN ... FROM WINDOWS needs.
        string appLogin = c.AppsUseWindowsAuth ? WindowsLogon.DownLevelName(c.AppDbPrincipal) : c.AppLogin;

        await using (SqlConnection master = await SqlConnectionFactory.OpenAsync(SqlConnectionFactory.Admin(c), token))
        {
            // 1. App login first, so a failure here comes before the long script.
            if (c.AppsUseWindowsAuth)
            {
                // Looked up by SID: SUSER_SID resolves a Windows account even
                // before it has a login, and the name's spelling can differ.
                bool windowsLoginExists = Convert.ToInt32(await SqlConnectionFactory.ScalarAsync(master,
                    "SELECT COUNT(*) FROM sys.server_principals WHERE sid = SUSER_SID(@l);", token, ("@l", appLogin)) ?? 0) > 0;
                if (windowsLoginExists)
                {
                    Log(LogLevel.Info, $"Windows login {appLogin} already exists in SQL Server; reusing it.");
                }
                else
                {
                    Log(LogLevel.Info, $"Creating Windows login {appLogin} in SQL Server...");
                    await SqlConnectionFactory.ExecuteAsync(master,
                        "DECLARE @s nvarchar(max) = N'CREATE LOGIN ' + QUOTENAME(@l) + N' FROM WINDOWS WITH DEFAULT_DATABASE = [master]'; EXEC (@s);",
                        token, ("@l", appLogin));
                    Log(LogLevel.Success, $"Windows login {appLogin} created.");
                }
            }
            else if (!await SqlLoginExistsAsync(master, c.AppLogin, token))
            {
                Log(LogLevel.Info, $"Creating SQL login {c.AppLogin}...");
                // Built with QUOTENAME inside T-SQL so neither the name nor the
                // password is ever concatenated into SQL on this side.
                await SqlConnectionFactory.ExecuteAsync(master,
                    "DECLARE @s nvarchar(max) = N'CREATE LOGIN ' + QUOTENAME(@l) + N' WITH PASSWORD = ' + QUOTENAME(@p, '''') + N', CHECK_POLICY = OFF, DEFAULT_DATABASE = [master]'; EXEC (@s);",
                    token, ("@l", c.AppLogin), ("@p", c.AppPassword));
                Log(LogLevel.Success, $"Login {c.AppLogin} created.");
            }
            else if (c.ResetExistingAppLoginPassword && !(await SqlServerInspector.CheckExistingAppLoginAsync(c, token)).Ok)
            {
                // Only reached when the box on Step 3 is ticked AND the
                // entered password really doesn't work; a matching password
                // is left alone.
                Log(LogLevel.Warning, $"Changing the password of existing login {c.AppLogin} (\"change its password\" was ticked on Step 3)...");
                await SqlConnectionFactory.ExecuteAsync(master,
                    "DECLARE @s nvarchar(max) = N'ALTER LOGIN ' + QUOTENAME(@l) + N' WITH PASSWORD = ' + QUOTENAME(@p, '''') + N', CHECK_POLICY = OFF'; EXEC (@s);",
                    token, ("@l", c.AppLogin), ("@p", c.AppPassword));
                Log(LogLevel.Success, $"Password of login {c.AppLogin} changed. Anything else using this login needs the new password.");
            }
            else
            {
                Log(LogLevel.Info, $"Login {c.AppLogin} already exists and the password matches; reusing it.");
            }

            // 2. The create script. It starts in master and switches itself
            //    to the new database with USE, which carries over to every
            //    later batch on this connection.
            if (create is not null)
            {
                await RunScriptAsync(master, "GraniteDatabase_Create.sql", create, token);
            }
            else
            {
                Log(LogLevel.Info, $"Using the existing database {c.DatabaseName}: the create script is not run and its data is kept.");
            }
        }

        // 3. The login's user in the new database. The create script adds a
        //    user called GRANITE mapped to BUILTIN\Users, and SQL Server
        //    user names are case-insensitive, so a login called "Granite"
        //    can't get a user of the same name. Look the user up by the
        //    login's SID instead, and pick another name if needed.
        await using (SqlConnection db = await SqlConnectionFactory.OpenAsync(SqlConnectionFactory.Admin(c, c.DatabaseName), token))
        {
            string? user = (string?)await SqlConnectionFactory.ScalarAsync(db,
                "SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(@l);", token, ("@l", appLogin));
            if (user is null)
            {
                user = appLogin;
                bool taken = Convert.ToInt32(await SqlConnectionFactory.ScalarAsync(db,
                    "SELECT COUNT(*) FROM sys.database_principals WHERE name = @n;", token, ("@n", user)) ?? 0) > 0;
                if (taken) user = appLogin + "_App";
                Log(LogLevel.Info, $"Creating database user {user} for login {appLogin}...");
                await SqlConnectionFactory.ExecuteAsync(db,
                    "DECLARE @s nvarchar(max) = N'CREATE USER ' + QUOTENAME(@u) + N' FOR LOGIN ' + QUOTENAME(@l) + N' WITH DEFAULT_SCHEMA = [dbo]'; EXEC (@s);",
                    token, ("@u", user), ("@l", appLogin));
            }
            if (string.Equals(user, "dbo", StringComparison.OrdinalIgnoreCase))
            {
                // The login owns the database (it created it, as the account
                // running this wizard), so it already has every right, and
                // SQL Server refuses to add dbo to a role.
                Log(LogLevel.Success, $"Login {appLogin} owns {c.DatabaseName} (dbo), so it already has full rights there.");
            }
            else
            {
                await SqlConnectionFactory.ExecuteAsync(db,
                    "DECLARE @s nvarchar(max) = N'ALTER ROLE [db_owner] ADD MEMBER ' + QUOTENAME(@u); EXEC (@s);",
                    token, ("@u", user));
                Log(LogLevel.Success, $"Login {appLogin} is db_owner of {c.DatabaseName} (database user {user}).");
            }

            // 4. Hotfix scripts (if chosen), each starting in the Granite database.
            foreach (var (label, script) in hotfixScripts)
            {
                if (!string.Equals(db.Database, c.DatabaseName, StringComparison.OrdinalIgnoreCase))
                    db.ChangeDatabase(c.DatabaseName);
                await RunScriptAsync(db, label, script, token);
            }

            // 5. The Custodian token, last, so it wins over anything the
            //    create script or a hotfix seeded.
            if (tokenValues is not null)
            {
                if (!string.Equals(db.Database, c.DatabaseName, StringComparison.OrdinalIgnoreCase))
                    db.ChangeDatabase(c.DatabaseName);
                Log(LogLevel.Info, $"Setting the Custodian token from {tokenSource}...");
                await using var cmd = db.CreateCommand();
                cmd.CommandText = CustodianToken.UpsertSql;
                cmd.CommandTimeout = 120;
                cmd.Parameters.Add("@token", System.Data.SqlDbType.NVarChar, -1).Value = tokenValues.Token;
                cmd.Parameters.Add("@key", System.Data.SqlDbType.NVarChar, -1).Value = tokenValues.EncryptionKey;
                cmd.Parameters.Add("@version", System.Data.SqlDbType.Int).Value = tokenValues.Version;
                cmd.Parameters.Add("@user", System.Data.SqlDbType.NVarChar, 50).Value = CustodianToken.AuditUser;
                cmd.Parameters.Add("@overwrite", System.Data.SqlDbType.Bit).Value = overwriteToken;
                await using var reader = await cmd.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token))
                    throw new InvalidOperationException("Setting the Custodian token returned no result.");
                string message = CustodianToken.DescribeResult(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), overwriteToken);
                Log(LogLevel.Success, message);
            }

            // 6. Custodian's Report Server address, only where it's empty.
            if (reportServerUrl is not null)
            {
                if (!string.Equals(db.Database, c.DatabaseName, StringComparison.OrdinalIgnoreCase))
                    db.ChangeDatabase(c.DatabaseName);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = ReportServerSetting.UpsertSql;
                cmd.CommandTimeout = 60;
                cmd.Parameters.Add("@url", System.Data.SqlDbType.NVarChar, 400).Value = reportServerUrl;
                cmd.Parameters.Add("@user", System.Data.SqlDbType.NVarChar, 50).Value = CustodianToken.AuditUser;
                await using var reader = await cmd.ExecuteReaderAsync(token);
                if (await reader.ReadAsync(token))
                    Log(LogLevel.Success, ReportServerSetting.DescribeResult(reportServerUrl, reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)));
            }
        }
    }

    private static async Task<bool> SqlLoginExistsAsync(SqlConnection master, string login, CancellationToken token) =>
        Convert.ToInt32(await SqlConnectionFactory.ScalarAsync(master,
            "SELECT COUNT(*) FROM sys.server_principals WHERE name = @l;", token, ("@l", login)) ?? 0) > 0;

    /// <summary>
    /// Runs batches in order and stops at the first failure (what the
    /// script's own ":on error exit" asks for). PRINT output goes to the log
    /// as Detail lines; a progress line every 25% keeps the long create
    /// script from looking stuck.
    /// </summary>
    private async Task RunScriptAsync(SqlConnection conn, string label, ParsedSqlScript script, CancellationToken token)
    {
        int total = script.Batches.Count;
        Log(LogLevel.Info, $"Running {label} ({total} batch{(total == 1 ? "" : "es")})...");

        void OnInfo(object? sender, SqlInfoMessageEventArgs e)
        {
            foreach (SqlError err in e.Errors)
            {
                string text = err.Message.Trim();
                if (text.Length > 0) Log(LogLevel.Detail, "   " + text);
            }
        }

        conn.InfoMessage += OnInfo;
        try
        {
            int nextReport = 25;
            for (int i = 0; i < total; i++)
            {
                token.ThrowIfCancellationRequested();
                SqlBatch batch = script.Batches[i];
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = batch.Text;
                cmd.CommandTimeout = 0;
                try
                {
                    await cmd.ExecuteNonQueryAsync(token);
                }
                catch (SqlException ex)
                {
                    string firstLines = string.Join(Environment.NewLine, batch.Text.Split('\n').Take(4)).Trim();
                    throw new InvalidOperationException(
                        $"{label}: batch {i + 1} of {total} (line {batch.StartLine}) failed: {ex.Message}{Environment.NewLine}Batch starts with:{Environment.NewLine}{firstLines}", ex);
                }

                int pct = (int)(100.0 * (i + 1) / total);
                if (total >= 20 && pct >= nextReport && pct < 100)
                {
                    Log(LogLevel.Info, $"{label}: {pct}% ({i + 1}/{total} batches)");
                    nextReport += 25;
                }
            }
        }
        finally
        {
            conn.InfoMessage -= OnInfo;
        }
        Log(LogLevel.Success, $"{label} completed.");
    }
}
