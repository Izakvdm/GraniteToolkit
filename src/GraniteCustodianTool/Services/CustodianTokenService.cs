using System.Data;
using Microsoft.Data.SqlClient;

namespace GraniteCustodianTool.Services;

/// <summary>One Token row as the database holds it. The token itself is never read back.</summary>
public sealed record TokenRow(string Application, int? Version, string? AuditUser, DateTime? AuditDate, bool HasValue);

/// <summary>
/// The Custodian an install runs and the database it uses, read from
/// Custodian's own appsettings.json. <see cref="ConnectionString"/> holds
/// a password: it stays in memory, and only <see cref="Server"/> and
/// <see cref="Database"/> are ever shown or logged.
/// </summary>
public sealed class CustodianTarget
{
    public required GraniteInstall Install { get; init; }
    public required GraniteApp Custodian { get; init; }
    public string? ConnectionString { get; init; }
    public string Server { get; init; } = "";
    public string Database { get; init; } = "";
    public bool UsesSqlLogin { get; init; }
    public string? Problem { get; init; }

    public string Where => $"{Database} on {Server}";

    public static CustodianTarget? For(GraniteInstall install)
    {
        var custodian = install.Get(GraniteAppKind.Custodian);
        if (custodian is null) return null;

        string? conn;
        try
        {
            conn = AppSettingsReader.ConnectionString(File.ReadAllBytes(custodian.AppSettingsPath), custodian.ConnectionName ?? "CONNECTION");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CustodianTarget { Install = install, Custodian = custodian, Problem = $"Couldn't read {custodian.AppSettingsPath} ({ex.Message})." };
        }
        if (conn is null)
            return new CustodianTarget { Install = install, Custodian = custodian, Problem = $"{custodian.AppSettingsPath} has no ConnectionStrings:{custodian.ConnectionName}." };

        try
        {
            var b = new SqlConnectionStringBuilder(conn);
            if (string.IsNullOrWhiteSpace(b.InitialCatalog))
                return new CustodianTarget { Install = install, Custodian = custodian, Problem = "Custodian's connection string names no database." };
            return new CustodianTarget
            {
                Install = install,
                Custodian = custodian,
                ConnectionString = conn,
                Server = b.DataSource,
                Database = b.InitialCatalog,
                UsesSqlLogin = !b.IntegratedSecurity
            };
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            return new CustodianTarget { Install = install, Custodian = custodian, Problem = "Custodian's connection string couldn't be read." };
        }
    }

    /// <summary>
    /// Custodian's own connection, or the same server and database as the
    /// person running the tool (Windows authentication), for when the app
    /// login can't change SystemSettings.
    /// </summary>
    public string ConnectionFor(bool windowsAuth)
    {
        if (ConnectionString is null) throw new InvalidOperationException(Problem ?? "No connection string.");
        var b = new SqlConnectionStringBuilder(ConnectionString) { ApplicationName = "GraniteWMS Toolkit (Custodian token)" };
        // A Granite app's string often doesn't say whether to encrypt, and
        // the app's older SqlClient then doesn't. This SqlClient (5.x) would
        // encrypt and insist on a CA certificate, and fail where Custodian
        // works. So, as the other modules do: encrypt, accepting SQL
        // Server's own certificate. A string that does set either keeps it.
        var keys = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = ConnectionString };
        if (!keys.ContainsKey("Encrypt"))
        {
            b.Encrypt = SqlConnectionEncryptOption.Mandatory;
            if (!keys.ContainsKey("TrustServerCertificate") && !keys.ContainsKey("Trust Server Certificate"))
                b.TrustServerCertificate = true;
        }
        if (windowsAuth)
        {
            b.IntegratedSecurity = true;
            b.Remove("User ID");
            b.Remove("Password");
        }
        return b.ConnectionString;
    }
}

/// <summary>
/// Puts a Custodian.md's token into the database and makes Custodian use
/// it: the step people forget is recycling the app pool, because Custodian
/// only reads the token when it starts.
/// </summary>
/// <remarks>
/// Nothing from the file is executed. The token, key and version are read
/// out of it and checked (<see cref="CustodianToken.Parse"/>), then written
/// with <see cref="CustodianToken.UpsertSql"/> and parameters, which also
/// inserts the row when the database has none (the file's own UPDATE
/// silently does nothing then).
/// </remarks>
public sealed class CustodianTokenService
{
    private readonly Action<LogEntry> _log;

    public CustodianTokenService(Action<LogEntry> log) => _log = log;

    private void Log(LogLevel level, string message) => _log(new LogEntry(level, message));

    /// <summary>Reads and checks a Custodian.md. Throws InvalidDataException with a readable reason.</summary>
    public static (CustodianTokenValues Values, IReadOnlyList<string> OtherKeys) ReadFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException($"{path} doesn't exist.");
        if (info.Length > CustodianToken.MaxFileBytes)
            throw new InvalidDataException($"{info.Name} is {info.Length / 1024} KB; a Custodian.md is about 1 KB. Not read.");
        string text = File.ReadAllText(path);
        return (CustodianToken.Parse(text, info.Name), CustodianToken.OtherSettingKeys(text));
    }

    public static async Task<IReadOnlyList<TokenRow>> ReadTokenAsync(string connectionString, CancellationToken token)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = CustodianToken.ReadSql;
        cmd.CommandTimeout = 60;
        var rows = new List<TokenRow>();
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            rows.Add(new TokenRow(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : Convert.ToInt32(reader.GetValue(1)),
                reader.IsDBNull(2) ? null : reader.GetValue(2).ToString(),
                reader.IsDBNull(3) ? null : Convert.ToDateTime(reader.GetValue(3)),
                !reader.IsDBNull(4) && reader.GetBoolean(4)));
        }
        return rows;
    }

    public static string Describe(IReadOnlyList<TokenRow> rows)
    {
        if (rows.Count == 0) return "No Token setting in this database yet. Custodian can't open the process repository until one is applied.";
        return string.Join(Environment.NewLine, rows.Select(r =>
            !r.HasValue ? $"{r.Application}: the Token setting is there but empty."
            : $"{r.Application}: version {r.Version?.ToString() ?? "?"}" +
              (r.AuditUser is null ? "" : $", set by {r.AuditUser}") +
              (r.AuditDate is null ? "" : $" on {r.AuditDate:yyyy-MM-dd HH:mm}")));
    }

    /// <summary>Writes the token, recycles Custodian and checks it can reach the repository. True when the token was written.</summary>
    public async Task<bool> ApplyAsync(CustodianTarget target, CustodianTokenValues values, IReadOnlyList<string> otherKeys, bool windowsAuth, CancellationToken token)
    {
        Log(LogLevel.Stage, $"Applying Custodian token version {values.Version} to {target.Where}");
        if (otherKeys.Count > 0)
            Log(LogLevel.Warning, $"The file also changes {string.Join(", ", otherKeys)}. Only the token is applied; check with Granite whether the others are needed.");

        string conn = target.ConnectionFor(windowsAuth);
        Log(LogLevel.Info, windowsAuth ? "Connecting with your Windows account..." : "Connecting with Custodian's own SQL login...");
        await using (var sql = new SqlConnection(conn))
        {
            await sql.OpenAsync(token);
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = CustodianToken.UpsertSql;
            cmd.CommandTimeout = 120;
            cmd.Parameters.Add("@token", SqlDbType.NVarChar, -1).Value = values.Token;
            cmd.Parameters.Add("@key", SqlDbType.NVarChar, -1).Value = values.EncryptionKey;
            cmd.Parameters.Add("@version", SqlDbType.Int).Value = values.Version;
            cmd.Parameters.Add("@user", SqlDbType.NVarChar, 50).Value = CustodianToken.ToolAuditUser;
            // A file chosen here is a deliberate replacement.
            cmd.Parameters.Add("@overwrite", SqlDbType.Bit).Value = true;
            await using var reader = await cmd.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                throw new InvalidOperationException("Setting the Custodian token returned no result.");
            Log(LogLevel.Success, CustodianToken.DescribeResult(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), overwrite: true));
        }

        var rows = await ReadTokenAsync(conn, token);
        if (rows.Count == 0 || rows.Any(r => !r.HasValue || r.Version != values.Version))
            throw new InvalidOperationException("The token was written, but reading it back doesn't show version " + values.Version + ": " + Describe(rows));
        Log(LogLevel.Success, $"Read back: {Describe(rows)}");

        await RecycleAndCheckAsync(target.Custodian, token);
        return true;
    }

    /// <summary>Recycles Custodian's app pool (starting it if it was stopped), then waits for it to report on the repository.</summary>
    public async Task<RepositoryCheck?> RecycleAndCheckAsync(GraniteApp custodian, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(custodian.AppPool))
        {
            Log(LogLevel.Warning, $"Couldn't tell which app pool \"{custodian.SiteName}\" runs in. Recycle it in IIS Manager.");
            return null;
        }
        Log(LogLevel.Info, $"Recycling app pool \"{custodian.AppPool}\" so Custodian reads the token again...");
        var r = await ProcessRunner.RunAsync(IisCommands.AppCmdPath, IisCommands.RecycleAppPool(custodian.AppPool), TimeSpan.FromMinutes(1), token);
        if (r.ExitCode != 0)
            r = await ProcessRunner.RunAsync(IisCommands.AppCmdPath, IisCommands.StartAppPool(custodian.AppPool), TimeSpan.FromMinutes(1), token);
        if (r.ExitCode != 0)
        {
            Log(LogLevel.Error, $"App pool \"{custodian.AppPool}\" couldn't be recycled or started: {r.Output.Trim()}");
            return null;
        }
        Log(LogLevel.Success, $"App pool \"{custodian.AppPool}\" recycled.");
        return await WaitForRepositoryAsync(custodian, token);
    }

    /// <summary>
    /// Asks Custodian whether it reaches the repository, giving it up to a
    /// minute to start after a recycle.
    /// </summary>
    public async Task<RepositoryCheck?> WaitForRepositoryAsync(GraniteApp custodian, CancellationToken token)
    {
        if (custodian.LocalUrl is not string url)
        {
            Log(LogLevel.Warning, "Custodian has no http or https binding to check. Open the process catalogue in Web Desktop (Ctrl+Shift+X) to confirm.");
            return null;
        }
        Log(LogLevel.Info, $"Checking Custodian at {url}...");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        RepositoryCheck check = new(RepositoryHealth.Unknown, "not checked");
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(10), token);
            check = await CustodianRepository.CheckAsync(http, url, token);
            if (check.Health != RepositoryHealth.Unknown) break;
        }
        switch (check.Health)
        {
            case RepositoryHealth.Connected:
                Log(LogLevel.Success, "Custodian is connected to the process repository. Ctrl+Shift+X in Web Desktop should now open it.");
                break;
            case RepositoryHealth.TokenRejected:
                Log(LogLevel.Error, $"GitHub refused this token ({check.Message}). The Custodian.md is out of date or revoked: ask Granite for a current one.");
                break;
            case RepositoryHealth.Failed:
                Log(LogLevel.Error, $"Custodian can't reach the repository: {check.Message}. If the token was just replaced, check this server can reach github.com over HTTPS.");
                break;
            default:
                Log(LogLevel.Warning, $"Couldn't confirm the connection ({check.Message}). Open the process catalogue in Web Desktop (Ctrl+Shift+X) to check.");
                break;
        }
        return check;
    }
}
