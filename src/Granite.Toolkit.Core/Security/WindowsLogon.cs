using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Granite.Toolkit.Core.Security;

/// <summary>
/// Checks a Windows account before the Install Wizard hands it to IIS as an
/// app pool identity: that Windows knows the name, and that the password is
/// right. Finding out here costs nothing; finding out from IIS means app
/// pools that stop on their first request (event 5021) after everything
/// else is installed.
/// </summary>
/// <remarks>
/// The password is checked with one LogonUser call (a network logon, which
/// needs no extra right on the account) and the token is closed at once.
/// Nothing is stored or logged. A wrong password counts as one failed
/// logon towards the domain's lockout policy, the same as typing it wrong
/// at a sign-in screen.
/// </remarks>
public static class WindowsLogon
{
    private const int Logon32LogonNetwork = 3;
    private const int Logon32ProviderDefault = 0;
    private const int ErrorLogonFailure = 1326;
    private const int ErrorLogonTypeNotGranted = 1385;

    [DllImport("advapi32.dll", EntryPoint = "LogonUserW", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUser(string lpszUsername, string? lpszDomain, string lpszPassword, int dwLogonType, int dwLogonProvider, out IntPtr phToken);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>Whether Windows can resolve the account (DOMAIN\user, MACHINE\user or user@domain) to a SID.</summary>
    public static bool AccountExists(string account, out string error)
    {
        try
        {
            _ = new NTAccount(account).Translate(typeof(SecurityIdentifier));
            error = string.Empty;
            return true;
        }
        catch (IdentityNotMappedException)
        {
            error = $"Windows can't find the account {account}. Check the spelling and the domain.";
            return false;
        }
        catch (Exception ex)
        {
            error = $"Couldn't look up the account {account}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// The account as DOMAIN\user (or MACHINE\user), the only form SQL
    /// Server's CREATE LOGIN ... FROM WINDOWS accepts; user@domain is
    /// turned into it through the account's SID. Returned unchanged if
    /// Windows can't resolve it.
    /// </summary>
    public static string DownLevelName(string account)
    {
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
            return ((NTAccount)sid.Translate(typeof(NTAccount))).Value;
        }
        catch (SystemException)
        {
            return account;
        }
    }

    /// <summary>Whether the account is the Windows account this process runs as.</summary>
    public static bool IsCurrentUser(string account)
    {
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
            using var me = WindowsIdentity.GetCurrent();
            return me.User is not null && me.User.Equals(sid);
        }
        catch (SystemException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the password is right for the account. "Network logon not
    /// granted" still means Windows accepted the password, so it counts as
    /// right; IIS starts the pool with a batch logon instead.
    /// </summary>
    public static (bool Ok, string Message) CheckPassword(string account, string password)
    {
        string user = account.Trim();
        string? domain = null;
        int slash = user.IndexOf('\\');
        if (slash > 0)
        {
            domain = user[..slash];
            user = user[(slash + 1)..];
        }

        if (LogonUser(user, domain, password, Logon32LogonNetwork, Logon32ProviderDefault, out IntPtr token))
        {
            CloseHandle(token);
            return (true, $"Windows accepted the password for {account}.");
        }

        int code = Marshal.GetLastWin32Error();
        return code switch
        {
            ErrorLogonTypeNotGranted => (true, $"Windows accepted the password for {account} (the account is denied network logons, which IIS doesn't use)."),
            ErrorLogonFailure => (false, $"The password for {account} is wrong, or the account name is."),
            _ => (false, $"Windows refused a logon for {account}: {new Win32Exception(code).Message}")
        };
    }
}
