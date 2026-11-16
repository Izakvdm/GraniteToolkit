using GraniteInstallWizard.Models;

namespace GraniteInstallWizard.Core;

/// <summary>
/// What the operator still has to do when an install finishes, worded in
/// one place (v0.13.0). Pure, so the harness checks it.
/// </summary>
public static class InstallNotices
{
    /// <summary>Starts a summary line that tells the operator to do something.</summary>
    public const string ActionMark = "!!";

    /// <summary>
    /// What the operator must do before Web Desktop works in a browser on
    /// this server, shown in a message box when the install finishes; null
    /// when there is nothing (an existing certificate, or a dry run).
    /// </summary>
    public static string? BrowserRestartNotice(InstallContext c) =>
        c.DryRun || c.CertMode != CertificateMode.CreateSelfSigned
            ? null
            : "Before you open Web Desktop on this server:\n\n" +
              "Close every browser window, then open the browser again.\n\n" +
              "The install created a new HTTPS certificate. A browser that was already open doesn't know it yet, " +
              "and Web Desktop will show \"Network Error: API Unreachable\" until the browser has been restarted.\n\n" +
              "Client PCs and scanners need the certificate installed too. The summary in the log says how.";
}
