using GraniteInstallWizard.Models;

namespace GraniteInstallWizard.Core;

public enum PrereqId { IisFeatures, UrlRewrite, DotNet8Hosting, DotNet6Hosting }

/// <summary>One row of Step 2's prerequisite list.</summary>
public sealed record PrereqStatus(PrereqId Id, string Name, bool Installed, bool Required, string Detail, IReadOnlyList<string> MissingFeatures);

/// <summary>
/// Detects and installs what the core stack needs on the server: IIS
/// features, URL Rewrite, and the ASP.NET Core Hosting Bundle, from the
/// release's own GraniteScaffold\Prerequisites folder (so no internet
/// access is needed on the server). When a release leaves the Hosting
/// Bundle out, Step 2 can fetch it from Microsoft into the wizard's
/// administrators-only cache; see <see cref="HostingBundleDownloader"/>.
/// </summary>
public sealed class PrerequisiteService
{
    private readonly Action<LogEntry> _log;

    public PrerequisiteService(Action<LogEntry> log) => _log = log;

    private void Log(LogLevel level, string message) => _log(new LogEntry(level, message));

    private static string DismPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "dism.exe");

    // Detection is shared with the launcher (Granite.Toolkit.Core.Discovery.ServerPrerequisites).
    private static bool AncmInstalled => ServerPrerequisites.AncmInstalled;

    private static bool UrlRewriteInstalled => ServerPrerequisites.UrlRewriteInstalled;

    private static string? AspNetCoreRuntime(int major) => ServerPrerequisites.AspNetCoreRuntime(major);

    public async Task<IReadOnlyList<PrereqStatus>> CheckAsync(CancellationToken token)
    {
        var result = await ProcessRunner.RunAsync(DismPath, WindowsFeatureList.GetFeaturesArgs(), TimeSpan.FromMinutes(5), token);
        IReadOnlyList<string> missing;
        string featureDetail;
        if (result.ExitCode == 0)
        {
            missing = WindowsFeatureList.Missing(WindowsFeatureList.ParseFeatureTable(result.Output));
            featureDetail = missing.Count == 0 ? "All present" : $"{missing.Count} missing: {string.Join(", ", missing)}";
        }
        else
        {
            missing = WindowsFeatureList.Required;
            featureDetail = $"Could not query Windows features (dism exit code {result.ExitCode}); assuming all are needed.";
        }

        string? rt8 = AspNetCoreRuntime(8);
        string? rt6 = AspNetCoreRuntime(6);
        bool ancm = AncmInstalled;

        string net8Detail = (rt8, ancm) switch
        {
            (not null, true) => $"ASP.NET Core {rt8} and the IIS module",
            (not null, false) => $"Runtime {rt8} found, but the IIS module is missing (the Hosting Bundle adds it)",
            (null, true) => "IIS module found, but no ASP.NET Core 8 runtime",
            _ => "Not installed"
        };

        return new[]
        {
            new PrereqStatus(PrereqId.IisFeatures, "IIS features", missing.Count == 0, true, featureDetail, missing),
            new PrereqStatus(PrereqId.UrlRewrite, "IIS URL Rewrite module", UrlRewriteInstalled, true,
                UrlRewriteInstalled ? "Installed" : "Not installed (Web Desktop's web.config uses it)", Array.Empty<string>()),
            new PrereqStatus(PrereqId.DotNet8Hosting, "ASP.NET Core 8 Hosting Bundle", rt8 is not null && ancm, true, net8Detail, Array.Empty<string>()),
            new PrereqStatus(PrereqId.DotNet6Hosting, "ASP.NET Core 6 Hosting Bundle", rt6 is not null, false,
                rt6 is not null ? $"ASP.NET Core {rt6}" : "Not installed (the core stack doesn't need it)", Array.Empty<string>())
        };
    }

    /// <summary>
    /// Where installers the release didn't ship are kept:
    /// C:\ProgramData\Granite Install Wizard\Prerequisites\&lt;IIS or .NET&gt;.
    /// Administrators only, like the rest of the wizard's data folder.
    /// </summary>
    public static string CacheRoot => Path.Combine(WizardDataFolder.Root, "Prerequisites");

    /// <summary>The subfolder and file pattern for each installer, shared by the release and the cache.</summary>
    public static (string Sub, string Pattern) InstallerLocation(PrereqId id) => id switch
    {
        PrereqId.UrlRewrite => ("IIS", "rewrite_amd64*.msi"),
        PrereqId.DotNet8Hosting => (".NET", DotNetReleaseMetadata.InstallerPattern(8)),
        PrereqId.DotNet6Hosting => (".NET", DotNetReleaseMetadata.InstallerPattern(6)),
        _ => (string.Empty, string.Empty)
    };

    /// <summary>The .NET major version a Hosting Bundle prerequisite is for, or null.</summary>
    public static int? HostingMajor(PrereqId id) => id switch
    {
        PrereqId.DotNet8Hosting => 8,
        PrereqId.DotNet6Hosting => 6,
        _ => null
    };

    /// <summary>
    /// Finds an installer: the release's own GraniteScaffold\Prerequisites
    /// folder first, then the wizard's cache (where Step 2's "Download from
    /// Microsoft" puts the Hosting Bundle). Newest version wins within a
    /// folder. The cache is only used while it's administrators-only.
    /// </summary>
    public static string? FindInstaller(InstallContext c, PrereqId id)
    {
        (string sub, string pattern) = InstallerLocation(id);
        if (pattern.Length == 0) return null;
        string ext = Path.GetExtension(pattern);
        foreach (string root in new[] { c.PrerequisitesRoot, CacheRoot })
        {
            string dir = Path.Combine(root, sub);
            if (!Directory.Exists(dir)) continue;
            if (root == CacheRoot && !CacheIsTrusted()) continue;
            string? found = Directory.GetFiles(dir, pattern)
                .Where(f => Path.GetExtension(f).Equals(ext, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => VersionIn(Path.GetFileName(f)))
                .ThenByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (found is not null) return found;
        }
        return null;
    }

    private static bool CacheIsTrusted()
    {
        try { return SecureFolders.UntrustedWriters(CacheRoot).Count == 0; }
        catch { return false; }
    }

    /// <summary>"dotnet-hosting-8.0.33-win.exe" sorts above "dotnet-hosting-8.0.4-win.exe".</summary>
    private static Version VersionIn(string fileName)
    {
        var m = System.Text.RegularExpressions.Regex.Match(fileName, @"\d+(\.\d+){1,3}");
        return m.Success && Version.TryParse(m.Value, out var v) ? v : new Version(0, 0);
    }

    /// <summary>The cache folder for one installer kind, created and locked to administrators.</summary>
    public static string PrepareCacheFolder(PrereqId id)
    {
        SecureFolders.EnsureAdminOnly(WizardDataFolder.Root);
        SecureFolders.EnsureAdminOnly(CacheRoot);
        string dir = Path.Combine(CacheRoot, InstallerLocation(id).Sub);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// Cheap checks for pre-flight (no DISM): each prerequisite that's
    /// missing and ticked for install but has no installer, release or
    /// cache. Caught here, before anything changes, instead of halfway
    /// through stage 2.
    /// </summary>
    public static IReadOnlyList<string> MissingInstallers(InstallContext c)
    {
        var problems = new List<string>();
        void Need(PrereqId id, string name, bool installed, bool wanted)
        {
            if (installed || !wanted || FindInstaller(c, id) is not null) return;
            (string sub, string pattern) = InstallerLocation(id);
            string where = Path.Combine(CacheRoot, sub);
            problems.Add(HostingMajor(id) is not null
                ? $"{name}: the installer isn't in this release (GraniteScaffold\\Prerequisites\\{sub}). On Step 2, click \"Download from Microsoft\", or copy {pattern} into {where}."
                : $"{name}: the installer isn't in this release (GraniteScaffold\\Prerequisites\\{sub}). Copy {pattern} from Microsoft into {where}.");
        }
        Need(PrereqId.UrlRewrite, "IIS URL Rewrite module", UrlRewriteInstalled, c.InstallUrlRewrite);
        Need(PrereqId.DotNet8Hosting, "ASP.NET Core 8 Hosting Bundle", AspNetCoreRuntime(8) is not null && AncmInstalled, c.InstallDotNet8Hosting);
        Need(PrereqId.DotNet6Hosting, "ASP.NET Core 6 Hosting Bundle", AspNetCoreRuntime(6) is not null, c.InstallDotNet6Hosting);
        return problems;
    }

    /// <summary>Installs whatever is missing. Returns true if Windows asked for a restart.</summary>
    public async Task<bool> InstallMissingAsync(InstallContext c, CancellationToken token)
    {
        var status = await CheckAsync(token);
        foreach (var s in status) Log(LogLevel.Detail, $"{s.Name}: {s.Detail}");
        bool restartNeeded = false;
        bool iisChanged = false;

        // Order matters: IIS first, then URL Rewrite (an IIS module), then
        // the Hosting Bundle last -- it only registers the ASP.NET Core
        // Module into IIS if IIS is already there when it runs.
        var iis = status.First(s => s.Id == PrereqId.IisFeatures);
        if (!iis.Installed)
        {
            if (!c.InstallIisFeatures)
                throw new InvalidOperationException($"IIS features are missing and \"Install missing IIS features\" is off: {string.Join(", ", iis.MissingFeatures)}");
            string[] args = WindowsFeatureList.EnableFeaturesArgs(iis.MissingFeatures);
            if (c.DryRun)
            {
                Log(LogLevel.DryRun, $"Would enable {iis.MissingFeatures.Count} Windows feature(s): {string.Join(", ", iis.MissingFeatures)}");
            }
            else
            {
                Log(LogLevel.Info, $"Enabling {iis.MissingFeatures.Count} Windows feature(s) (this can take several minutes)...");
                Log(LogLevel.Detail, ProcessRunner.Describe(DismPath, args));
                var r = await ProcessRunner.RunAsync(DismPath, args, TimeSpan.FromMinutes(30), token);
                if (!r.Succeeded(0, 3010))
                    throw new InvalidOperationException($"DISM could not enable the IIS features (exit code {r.ExitCode}).{Environment.NewLine}{r.Output.Trim()}");
                if (r.ExitCode == 3010) restartNeeded = true;
                Log(LogLevel.Success, "IIS features enabled.");
            }
            iisChanged = true;
        }
        else Log(LogLevel.Success, "IIS features already present.");

        restartNeeded |= await InstallIfMissingAsync(c, status, PrereqId.UrlRewrite, c.InstallUrlRewrite, required: true, token);
        restartNeeded |= await InstallIfMissingAsync(c, status, PrereqId.DotNet8Hosting, c.InstallDotNet8Hosting, required: true, token);
        restartNeeded |= await InstallIfMissingAsync(c, status, PrereqId.DotNet6Hosting, c.InstallDotNet6Hosting, required: false, token);
        iisChanged |= status.Any(s => !s.Installed && s.Id != PrereqId.IisFeatures &&
                                       (s.Id != PrereqId.DotNet6Hosting || c.InstallDotNet6Hosting));

        if (iisChanged)
        {
            // The Hosting Bundle adds C:\Program Files\dotnet to the machine
            // PATH, and Process App's web.config starts the app with
            // processPath="dotnet". IIS worker processes only see a PATH
            // change after WAS restarts; without this Process App fails with
            // a 500.x on first request until someone reboots.
            if (c.DryRun)
            {
                Log(LogLevel.DryRun, "Would restart IIS (WAS and W3SVC) to pick up the new modules and PATH.");
            }
            else
            {
                Log(LogLevel.Info, "Restarting IIS (WAS and W3SVC) to pick up the new modules and PATH...");
                await ProcessRunner.RunAsync("net.exe", new[] { "stop", "was", "/y" }, TimeSpan.FromMinutes(3), token);
                var start = await ProcessRunner.RunAsync("net.exe", new[] { "start", "w3svc" }, TimeSpan.FromMinutes(3), token);
                if (start.ExitCode != 0 && !start.Output.Contains("already been started", StringComparison.OrdinalIgnoreCase))
                    Log(LogLevel.Warning, $"W3SVC did not start cleanly (exit code {start.ExitCode}): {start.Output.Trim()}");
                else
                    Log(LogLevel.Success, "IIS restarted.");
            }
        }
        return restartNeeded;
    }

    private async Task<bool> InstallIfMissingAsync(InstallContext c, IReadOnlyList<PrereqStatus> status, PrereqId id, bool wanted, bool required, CancellationToken token)
    {
        var s = status.First(x => x.Id == id);
        if (s.Installed) { Log(LogLevel.Success, $"{s.Name} already installed."); return false; }
        if (!wanted)
        {
            if (required) throw new InvalidOperationException($"{s.Name} is missing and its install option on Step 2 is off. The core stack needs it.");
            return false;
        }

        string? installer = FindInstaller(c, id);
        if (installer is null)
            throw new FileNotFoundException($"{s.Name} installer not found under {c.PrerequisitesRoot} or {CacheRoot}.");

        // Every prerequisite installer is Microsoft's, so it runs only with a
        // valid Microsoft signature, wherever it came from (v0.9.0).
        var signature = HostingBundleDownloader.VerifyMicrosoftSignature(installer);
        if (!signature.Ok)
            throw new InvalidOperationException($"{s.Name}: {Path.GetFileName(installer)} was not run because {signature.Detail}");
        Log(LogLevel.Detail, $"{Path.GetFileName(installer)}: {signature.Detail}.");

        bool isMsi = installer.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);
        string file = isMsi ? "msiexec.exe" : installer;
        string[] args = isMsi
            ? new[] { "/i", installer, "/qn", "/norestart" }
            : new[] { "/install", "/quiet", "/norestart" };

        if (c.DryRun)
        {
            Log(LogLevel.DryRun, $"Would install {s.Name} from {Path.GetFileName(installer)}.");
            return false;
        }

        Log(LogLevel.Info, $"Installing {s.Name} from {Path.GetFileName(installer)}...");
        FileDeployer.Unblock(installer);
        Log(LogLevel.Detail, ProcessRunner.Describe(file, args));
        var r = await ProcessRunner.RunAsync(file, args, TimeSpan.FromMinutes(20), token);
        // 1641 / 3010: installed, restart initiated / required.
        if (!r.Succeeded(0, 1641, 3010))
            throw new InvalidOperationException($"{s.Name} installer failed with exit code {r.ExitCode}.{Environment.NewLine}{r.Output.Trim()}");
        Log(LogLevel.Success, $"{s.Name} installed.");
        return r.ExitCode != 0;
    }
}
