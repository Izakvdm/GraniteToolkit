using Microsoft.Data.SqlClient;

namespace GraniteRemoveTool.Services;

/// <summary>What a read-only look at the database found, before anything is removed.</summary>
internal sealed record DatabaseCheck(
    bool Exists,
    string ConnectedAs,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> Sessions,
    string? LoginKeptReason);

/// <summary>
/// The optional last part of removing an install (0.2.0): back the
/// database up, drop it, and drop the apps' SQL login if nothing else uses
/// it. Connects as the person running the tool (Windows authentication),
/// never with the apps' own login.
/// </summary>
/// <remarks>
/// Names only ever travel as parameters and are quoted by QUOTENAME inside
/// SQL Server, as in the Install Wizard; nothing is concatenated here.
/// </remarks>
internal sealed class DatabaseRemover
{
    private static readonly string[] SignatureTables = { "SystemSettings", "Process", "MasterItem" };
    private readonly Action<LogEntry> _log;

    public DatabaseRemover(Action<LogEntry> log) => _log = log;

    private void Log(LogLevel level, string message) => _log(new LogEntry(level, message));

    private static async Task<SqlConnection> OpenAsync(DatabaseTarget target, CancellationToken token)
    {
        var b = new SqlConnectionStringBuilder
        {
            DataSource = target.Server,
            InitialCatalog = "master",
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            Encrypt = true,
            ConnectTimeout = 15,
            ApplicationName = "GraniteWMS Toolkit (Remove an install)",
            Pooling = false
        };
        var conn = new SqlConnection(b.ConnectionString);
        try { await conn.OpenAsync(token); return conn; }
        catch { await conn.DisposeAsync(); throw; }
    }

    private static async Task<object?> ScalarAsync(SqlConnection conn, string sql, CancellationToken token, params (string Name, object Value)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 120;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        object? result = await cmd.ExecuteScalarAsync(token);
        return result is DBNull ? null : result;
    }

    private static async Task ExecuteAsync(SqlConnection conn, string sql, CancellationToken token, params (string Name, object Value)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0; // a backup takes as long as it takes
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static int Int(object? value) => Convert.ToInt32(value ?? 0);

    /// <summary>Read-only. Everything that would stop the drop is found here, before anything else is removed.</summary>
    public async Task<DatabaseCheck> CheckAsync(DatabaseTarget target, CancellationToken token)
    {
        var problems = new List<string>();
        await using SqlConnection conn = await OpenAsync(target, token);
        string me = (string?)await ScalarAsync(conn, "SELECT SUSER_SNAME();", token) ?? "(unknown)";

        if (DatabaseTargets.IsSystemDatabase(target.Database))
            return new DatabaseCheck(true, me, new[] { $"{target.Database} is a SQL Server system database." }, Array.Empty<string>(), null);

        if (await ScalarAsync(conn, "SELECT DB_ID(@db);", token, ("@db", target.Database)) is null)
            return new DatabaseCheck(false, me, Array.Empty<string>(), Array.Empty<string>(), null);

        foreach (string table in SignatureTables)
        {
            object? id = await ScalarAsync(conn, "SELECT OBJECT_ID(QUOTENAME(@db) + N'.dbo.' + QUOTENAME(@t), N'U');", token, ("@db", target.Database), ("@t", table));
            if (id is null)
            {
                problems.Add($"{target.Where} doesn't look like a Granite database (no dbo.{table}, or {me} can't see into it), so the tool won't drop it.");
                break;
            }
        }

        if (Int(await ScalarAsync(conn, "SELECT HAS_PERMS_BY_NAME(QUOTENAME(@db), N'DATABASE', N'CONTROL');", token, ("@db", target.Database))) != 1)
            problems.Add($"{me} doesn't have the rights to back up and drop {target.Database} (it needs to own it, or be sysadmin).");

        var sessions = await SessionsAsync(conn, target.Database, token);

        string? loginKept;
        string? login = target.SqlLogin;
        if (login is null)
        {
            loginKept = DatabaseTargets.LoginKeptReason(null, false, false, false, Array.Empty<string>());
        }
        else
        {
            string? type = (string?)await ScalarAsync(conn, "SELECT type_desc FROM sys.server_principals WHERE name = @l;", token, ("@l", login));
            bool hasRole = type is not null && Int(await ScalarAsync(conn,
                "SELECT COUNT(*) FROM sys.server_role_members m JOIN sys.server_principals p ON p.principal_id = m.member_principal_id WHERE p.name = @l;", token, ("@l", login))) > 0;
            var elsewhere = type is null ? new List<string>() : await DatabasesUsingLoginAsync(conn, login, target.Database, token);
            loginKept = DatabaseTargets.LoginKeptReason(login, type is not null, type == "SQL_LOGIN", hasRole, elsewhere);
            if (loginKept is null && Int(await ScalarAsync(conn, "SELECT HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER ANY LOGIN');", token)) != 1)
                loginKept = $"{me} doesn't have the right to drop logins, so login {login} stays.";
        }

        return new DatabaseCheck(true, me, problems, sessions, loginKept);
    }

    /// <summary>Who is connected to the database right now, other than this tool.</summary>
    private static async Task<List<string>> SessionsAsync(SqlConnection conn, string database, CancellationToken token)
    {
        var list = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ISNULL(login_name, N''), ISNULL(host_name, N''), ISNULL(program_name, N'') FROM sys.dm_exec_sessions " +
                          "WHERE database_id = DB_ID(@db) AND session_id <> @@SPID AND is_user_process = 1;";
        cmd.Parameters.AddWithValue("@db", database);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            list.Add($"{reader.GetString(0)} from {reader.GetString(1)} ({reader.GetString(2).Trim()})");
        return list.Distinct().ToList();
    }

    /// <summary>Other databases on the server where the login has a user: it isn't only this install's then.</summary>
    private static async Task<List<string>> DatabasesUsingLoginAsync(SqlConnection conn, string login, string except, CancellationToken token)
    {
        var names = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1 AND name <> @db ORDER BY name;";
            cmd.Parameters.AddWithValue("@db", except);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) names.Add(reader.GetString(0));
        }
        var used = new List<string>();
        foreach (string name in names)
        {
            try
            {
                object? n = await ScalarAsync(conn,
                    "DECLARE @sql nvarchar(max) = N'SELECT @n = COUNT(*) FROM ' + QUOTENAME(@d) + N'.sys.database_principals WHERE sid = SUSER_SID(@l)'; " +
                    "DECLARE @n int; EXEC sp_executesql @sql, N'@l sysname, @n int OUTPUT', @l = @l, @n = @n OUTPUT; SELECT @n;",
                    token, ("@d", name), ("@l", login));
                if (Int(n) > 0) used.Add(name);
            }
            catch (SqlException)
            {
                // Can't look into that database, so can't rule it out: the login stays.
                used.Add(name + " (not readable)");
            }
        }
        return used;
    }

    /// <summary>A copy-only full backup into SQL Server's own backup folder. Returns where it went.</summary>
    public async Task<string> BackupAsync(DatabaseTarget target, string stamp, CancellationToken token)
    {
        string file = DatabaseTargets.BackupFileName(target.Database, stamp);
        await using SqlConnection conn = await OpenAsync(target, token);
        Log(LogLevel.Info, $"Backing up {target.Where} before it is dropped...");
        // A bare file name goes to the instance's default backup folder, which its service account can always write to.
        await ExecuteAsync(conn,
            "DECLARE @s nvarchar(max) = N'BACKUP DATABASE ' + QUOTENAME(@db) + N' TO DISK = ' + QUOTENAME(@f, '''') + N' WITH COPY_ONLY, CHECKSUM, INIT'; EXEC (@s);",
            token, ("@db", target.Database), ("@f", file));
        try
        {
            string? path = (string?)await ScalarAsync(conn,
                "SELECT TOP 1 mf.physical_device_name FROM msdb.dbo.backupset bs JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id " +
                "WHERE bs.database_name = @db ORDER BY bs.backup_finish_date DESC;", token, ("@db", target.Database));
            if (!string.IsNullOrWhiteSpace(path)) return path;
        }
        catch (SqlException) { /* no rights on msdb: the file name is still right */ }
        return file + " (in SQL Server's default backup folder)";
    }

    /// <summary>The statement to finish by hand if the drop can't be done here.</summary>
    public static string ManualDrop(DatabaseTarget target) =>
        $"ALTER DATABASE [{target.Database.Replace("]", "]]")}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{target.Database.Replace("]", "]]")}];";

    /// <summary>
    /// Drops the database, then the login when <paramref name="dropLogin"/>.
    /// Refuses while anything else is still connected: with the install's
    /// sites and services gone, whatever is left isn't Granite.
    /// </summary>
    public async Task DropAsync(DatabaseTarget target, bool dropLogin, CancellationToken token)
    {
        await using SqlConnection conn = await OpenAsync(target, token);
        var sessions = await SessionsAsync(conn, target.Database, token);
        if (sessions.Count > 0)
            throw new InvalidOperationException(
                $"{target.Database} is still in use by: {string.Join("; ", sessions)}. It has been backed up but NOT dropped. Close those connections and drop it in SSMS: {ManualDrop(target)}");

        Log(LogLevel.Info, $"Dropping {target.Where}...");
        await ExecuteAsync(conn,
            "DECLARE @s nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@db) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@db) + N';'; EXEC (@s);",
            token, ("@db", target.Database));
        Log(LogLevel.Success, $"Dropped the database {target.Database}.");

        if (dropLogin && target.SqlLogin is string login)
        {
            await ExecuteAsync(conn, "DECLARE @s nvarchar(max) = N'DROP LOGIN ' + QUOTENAME(@l); EXEC (@s);", token, ("@l", login));
            Log(LogLevel.Success, $"Dropped the SQL login {login}.");
        }
    }
}
