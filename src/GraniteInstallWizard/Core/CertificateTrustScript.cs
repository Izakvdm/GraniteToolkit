namespace GraniteInstallWizard.Core;

/// <summary>
/// The one-click script written next to the exported certificate (v0.12.0):
/// copied to a client PC with the .cer file and run as administrator, it
/// adds the certificate to that PC's trusted certificates, so browsers stop
/// warning about the Granite sites. Pure, so the harness checks the text.
/// </summary>
/// <remarks>
/// It trusts whatever .cer file sits beside it, so the two files should be
/// carried together from the server, not picked up from a shared folder
/// anyone can write to. Scanners (Android) still need the .cer installed
/// through their own settings or device management.
/// </remarks>
public static class CertificateTrustScript
{
    public const string FileName = "Install certificate on this PC.cmd";

    /// <param name="cerFileName">The certificate's file name only; it is looked for beside the script.</param>
    public static string Build(string cerFileName)
    {
        if (cerFileName != Path.GetFileName(cerFileName) || cerFileName.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
            throw new ArgumentException("The certificate must be given as a bare file name.", nameof(cerFileName));
        // A % in a batch file starts a variable; doubling it keeps it literal.
        string name = cerFileName.Replace("%", "%%");
        return string.Join("\r\n", new[]
        {
            "@echo off",
            "rem Written by the GraniteWMS Install Wizard.",
            "rem Adds the GraniteWMS certificate beside this file to this PC's trusted",
            "rem certificates, so browsers trust the Granite sites. Run as administrator.",
            "setlocal",
            "net session >nul 2>&1",
            "if errorlevel 1 (",
            "  echo Right-click this file and choose \"Run as administrator\".",
            "  pause",
            "  exit /b 1",
            ")",
            $"if not exist \"%~dp0{name}\" (",
            $"  echo {name} must be in the same folder as this file.",
            "  pause",
            "  exit /b 1",
            ")",
            $"certutil -addstore -f Root \"%~dp0{name}\"",
            "if errorlevel 1 (",
            "  echo.",
            "  echo The certificate could not be installed.",
            "  pause",
            "  exit /b 1",
            ")",
            "echo.",
            "echo Done. Close and reopen your browser, then open GraniteWMS.",
            "pause",
            ""
        });
    }
}
