namespace Granite.Toolkit.Core.Removal;

/// <summary>The database an install's apps connect to, read from their own connection strings.</summary>
/// <param name="SqlLogin">The SQL login the apps use, or null when they use Windows authentication.</param>
public sealed record DatabaseTarget(string Server, string Database, string? SqlLogin)
{
    public bool WindowsAuth => SqlLogin is null;
    public string Where => $"{Database} on {Server}";
}

/// <summary>
/// The rules for Remove an install's optional "also drop the database"
/// (Remove Install 0.2.0): which database an install uses, whether another
/// install shares it, and whether its login may go too. Pure, so the
/// harness checks them; the SQL is in the tool's DatabaseRemover.
/// </summary>
public static class DatabaseTargets
{
    private static readonly string[] ServerKeys = { "data source", "server", "address", "addr", "network address" };
    private static readonly string[] DatabaseKeys = { "initial catalog", "database" };
    private static readonly string[] UserKeys = { "user id", "uid", "user" };
    private static readonly string[] IntegratedKeys = { "integrated security", "trusted_connection" };

    /// <summary>
    /// Splits a connection string into keyword and value, honouring quoted
    /// values (a password may hold a semicolon). Keywords are lower-cased.
    /// </summary>
    public static IReadOnlyList<(string Key, string Value)> Split(string? connectionString)
    {
        var parts = new List<(string, string)>();
        string s = connectionString ?? string.Empty;
        int i = 0;
        while (i < s.Length)
        {
            int eq = s.IndexOf('=', i);
            if (eq < 0) break;
            string key = s[i..eq].Trim().TrimStart(';').Trim().ToLowerInvariant();
            int j = eq + 1;
            while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
            string value;
            if (j < s.Length && (s[j] == '"' || s[j] == '\''))
            {
                char quote = s[j];
                var sb = new System.Text.StringBuilder();
                j++;
                while (j < s.Length)
                {
                    if (s[j] == quote)
                    {
                        if (j + 1 < s.Length && s[j + 1] == quote) { sb.Append(quote); j += 2; continue; }
                        j++;
                        break;
                    }
                    sb.Append(s[j++]);
                }
                value = sb.ToString();
                int semi = s.IndexOf(';', j);
                i = semi < 0 ? s.Length : semi + 1;
            }
            else
            {
                int semi = s.IndexOf(';', j);
                value = (semi < 0 ? s[j..] : s[j..semi]).Trim();
                i = semi < 0 ? s.Length : semi + 1;
            }
            if (key.Length > 0) parts.Add((key, value));
        }
        return parts;
    }

    /// <summary>The server, database and sign-in a connection string names, or null when it names no server or no database.</summary>
    public static DatabaseTarget? Parse(string? connectionString)
    {
        var parts = Split(connectionString);
        string Get(string[] keys) => parts.LastOrDefault(p => keys.Contains(p.Key)).Value ?? string.Empty;
        string server = Get(ServerKeys), database = Get(DatabaseKeys), user = Get(UserKeys), integrated = Get(IntegratedKeys);
        if (server.Length == 0 || database.Length == 0) return null;
        bool windows = integrated.Equals("true", StringComparison.OrdinalIgnoreCase) || integrated.Equals("yes", StringComparison.OrdinalIgnoreCase)
                       || integrated.Equals("sspi", StringComparison.OrdinalIgnoreCase);
        return new DatabaseTarget(server, database, windows || user.Length == 0 ? null : user);
    }

    /// <summary>
    /// A server name in one spelling, so ".\SQL2022", "(local)\SQL2022" and
    /// "ULTRA\sql2022" compare equal on the machine ULTRA.
    /// </summary>
    public static string NormalizeServer(string server, string machineName)
    {
        string s = (server ?? string.Empty).Trim();
        if (s.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) s = s[4..];
        int cut = s.IndexOfAny(new[] { '\\', ',' });
        string host = (cut < 0 ? s : s[..cut]).Trim();
        string rest = cut < 0 ? string.Empty : s[cut..].Replace(" ", string.Empty);
        bool local = host.Length == 0 || host == "." || host.Equals("(local)", StringComparison.OrdinalIgnoreCase)
                     || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1"
                     || host.Equals(machineName, StringComparison.OrdinalIgnoreCase)
                     || host.StartsWith(machineName + ".", StringComparison.OrdinalIgnoreCase);
        return ((local ? machineName : host) + rest).ToLowerInvariant();
    }

    public static bool Same(DatabaseTarget a, DatabaseTarget b, string machineName) =>
        a.Database.Equals(b.Database, StringComparison.OrdinalIgnoreCase)
        && NormalizeServer(a.Server, machineName) == NormalizeServer(b.Server, machineName);

    /// <summary>
    /// The one database an install's apps all point at. A problem, and no
    /// target, when none of them names one or they disagree: the tool then
    /// can't know which database is the install's, and won't guess.
    /// </summary>
    public static (DatabaseTarget? Target, string? Problem) Resolve(IEnumerable<string?> connectionStrings, string machineName)
    {
        var targets = connectionStrings.Select(Parse).OfType<DatabaseTarget>().ToList();
        if (targets.Count == 0) return (null, "None of this install's apps has a readable database connection, so the tool can't tell which database is its own.");
        var first = targets[0];
        var different = targets.FirstOrDefault(t => !Same(t, first, machineName));
        if (different is not null)
            return (null, $"This install's apps point at different databases ({first.Where} and {different.Where}), so the tool won't choose one to drop.");
        if (IsSystemDatabase(first.Database)) return (null, $"{first.Database} is a SQL Server system database.");
        // Prefer an entry that names the SQL login, if any app uses one.
        return (targets.FirstOrDefault(t => t.SqlLogin is not null) ?? first, null);
    }

    public static bool IsSystemDatabase(string database) =>
        new[] { "master", "model", "msdb", "tempdb" }.Contains((database ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The folder of another install that uses the same database, or null. A shared database is never dropped.</summary>
    public static string? SharedWith(DatabaseTarget target, IEnumerable<(string InstallFolder, DatabaseTarget? Target)> otherInstalls, string machineName) =>
        otherInstalls.Where(o => o.Target is not null && Same(o.Target, target, machineName)).Select(o => o.InstallFolder).FirstOrDefault();

    /// <summary>
    /// Why the apps' login stays when the database is dropped, or null when
    /// it may be dropped too. Only an ordinary SQL login that nothing else
    /// uses is ever dropped.
    /// </summary>
    public static string? LoginKeptReason(string? login, bool exists, bool isSqlLogin, bool hasServerRole, IReadOnlyList<string> otherDatabases)
    {
        if (string.IsNullOrWhiteSpace(login)) return "The apps signed in with Windows authentication; the Windows account's login stays.";
        if (!exists) return $"Login {login} isn't on this server any more.";
        if (login.Equals("sa", StringComparison.OrdinalIgnoreCase)) return "The apps used the sa login, which is never dropped.";
        if (!isSqlLogin) return $"{login} is a Windows login, which stays.";
        if (hasServerRole) return $"Login {login} holds a server role (such as sysadmin), so it is more than this install's login and stays.";
        if (otherDatabases.Count > 0) return $"Login {login} is also used in {string.Join(", ", otherDatabases)}, so it stays.";
        return null;
    }

    /// <summary>
    /// The backup's file name, in SQL Server's own backup folder. Kept under
    /// 100 characters: the name passes through QUOTENAME, which returns
    /// NULL for anything over 128.
    /// </summary>
    public static string BackupFileName(string database, string stamp)
    {
        string safe = string.Concat((database ?? string.Empty).Select(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_'));
        if (safe.Length > 60) safe = safe[..60];
        return $"{safe}-before-removal-{stamp}.bak";
    }
}
