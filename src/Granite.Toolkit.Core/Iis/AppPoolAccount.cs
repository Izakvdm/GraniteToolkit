namespace Granite.Toolkit.Core.Iis;

/// <summary>
/// The rules for the Windows account an app pool can run as instead of
/// ApplicationPoolIdentity (Install Wizard v0.10.0). Pure, so the harnesses
/// check it without Windows; the look-up and password check that need
/// Windows are in Security/WindowsLogon.
/// </summary>
public static class AppPoolAccount
{
    private static readonly char[] InvalidNameChars = { '"', '/', '[', ']', ':', ';', '|', '=', ',', '+', '*', '?', '<', '>' };

    /// <summary>
    /// The account as IIS and icacls get it: DOMAIN\user and user@domain
    /// are kept, .\user becomes MACHINE\user. A bare name is returned as it
    /// is; <see cref="Problems"/> refuses it rather than guess between a
    /// local and a domain account.
    /// </summary>
    public static string Normalize(string? name, string machineName)
    {
        string n = (name ?? string.Empty).Trim();
        if (n.StartsWith(".\\", StringComparison.Ordinal) && n.Length > 2) return $"{machineName}\\{n[2..]}";
        return n;
    }

    /// <summary>The user part: "svc" from DOMAIN\svc, the whole name for user@domain.</summary>
    public static string UserPart(string account)
    {
        string n = account.Trim();
        int slash = n.IndexOf('\\');
        return slash < 0 ? n : n[(slash + 1)..];
    }

    /// <summary>The domain (or machine) part of DOMAIN\user; null for user@domain, which Windows resolves itself.</summary>
    public static string? DomainPart(string account)
    {
        string n = account.Trim();
        int slash = n.IndexOf('\\');
        return slash <= 0 ? null : n[..slash];
    }

    /// <summary>
    /// A group managed service account (DOMAIN\name$): Windows holds its
    /// password, so none is typed, stored or checked.
    /// </summary>
    public static bool IsManagedServiceAccount(string account) =>
        account.Trim().EndsWith('$') && account.Contains('\\');

    /// <summary>What's wrong with the account as entered, in the operator's words. Empty when it can be used (or isn't asked for).</summary>
    public static IReadOnlyList<string> Problems(bool useAccount, string? account, string? password)
    {
        var problems = new List<string>();
        if (!useAccount) return problems;

        string n = (account ?? string.Empty).Trim();
        if (n.Length == 0)
        {
            problems.Add("Enter the Windows account the app pools run as, or untick that option on the Websites step.");
            return problems;
        }

        int slash = n.IndexOf('\\');
        bool upn = slash < 0 && n.Contains('@');
        if (slash < 0 && !upn)
            problems.Add($"Enter the app pool account as DOMAIN\\{n}, or .\\{n} for a local account on this server.");
        else if (slash == 0 || slash == n.Length - 1 || n.IndexOf('\\', slash + 1) >= 0 || (upn && (n.StartsWith('@') || n.EndsWith('@'))))
            problems.Add("The app pool account must look like DOMAIN\\user, .\\user or user@domain.");
        else if (UserPart(n).IndexOfAny(InvalidNameChars) >= 0 || (!upn && UserPart(n).Contains('@')))
            problems.Add("The app pool account name has a character Windows doesn't allow in account names.");

        if (problems.Count == 0 && string.IsNullOrEmpty(password) && !IsManagedServiceAccount(n))
            problems.Add("Enter the app pool account's password. (Only a group managed service account, DOMAIN\\name$, has none.)");
        return problems;
    }
}
