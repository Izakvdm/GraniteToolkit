using System.Text.Json;
using Granite.Toolkit.Core.Iis;

namespace Granite.Toolkit.Core.Removal;

/// <summary>A Windows service and the command line it starts (the registry's ImagePath).</summary>
public sealed record ServiceOnServer(string Name, string ImagePath);

/// <summary>One IIS site that belongs to the install being removed.</summary>
/// <param name="AppPools">Pools to delete with it: used by this site and by nothing that stays.</param>
/// <param name="SharedPools">Pools it uses that something else also uses; they stay.</param>
public sealed record SiteToRemove(
    string SiteName,
    string Folder,
    IReadOnlyList<IisBinding> Bindings,
    IReadOnlyList<string> AppPools,
    IReadOnlyList<string> SharedPools);

/// <summary>
/// Everything that belongs to one GraniteWMS install folder, worked out
/// from what IIS and Windows report, and what removing it would touch.
/// Pure: the Remove install tool feeds it the server's state and the
/// LogicHarness feeds it a made-up one.
/// </summary>
/// <remarks>
/// <para>
/// An install is identified by its folder, the same way InstallDiscovery
/// groups sites. Whatever points into that folder is part of it: IIS sites
/// whose root is in it (the Scheduler and ZPL label printing included,
/// which InstallDiscovery doesn't name) and Windows services started from
/// it (BarTender label printing, Elasticsearch, the two Jaeger services).
/// </para>
/// <para>
/// Nothing outside the folder is ever chosen by guesswork. The database,
/// the SQL login, the HTTPS certificate and the app pool account are named
/// in <see cref="LeftAlone"/> and never removed.
/// </para>
/// </remarks>
public sealed class RemovalPlan
{
    public string RootFolder { get; init; } = string.Empty;

    /// <summary>The folder holds the Install Wizard's InstallProfile.json. Otherwise the install was set up by hand or by Scaffolding.</summary>
    public bool InstalledByWizard { get; init; }

    public IReadOnlyList<SiteToRemove> Sites { get; init; } = Array.Empty<SiteToRemove>();

    /// <summary>In the order to stop them: Elasticsearch last, since the Jaeger services depend on it.</summary>
    public IReadOnlyList<string> Services { get; init; } = Array.Empty<string>();

    /// <summary>Folders to rename (or delete): the whole install folder for a wizard install, otherwise each site's own folder.</summary>
    public IReadOnlyList<string> Folders { get; init; } = Array.Empty<string>();

    /// <summary>What stays, as sentences ready to show.</summary>
    public IReadOnlyList<string> LeftAlone { get; init; } = Array.Empty<string>();

    /// <summary>Reasons the removal can't go ahead. Empty means it can.</summary>
    public IReadOnlyList<string> Problems { get; init; } = Array.Empty<string>();

    public bool CanRun => Problems.Count == 0;

    /// <summary>Ports a removed site shares with a site that stays. Their HTTPS binding and firewall rule stay too.</summary>
    public IReadOnlyList<int> SharedPorts { get; init; } = Array.Empty<int>();

    /// <summary>Every port only removed sites listen on: their HTTPS bindings and firewall rules go.</summary>
    public IReadOnlyList<int> Ports => Sites.SelectMany(s => s.Bindings).Select(b => b.Port).Distinct().Except(SharedPorts).OrderBy(p => p).ToList();

    /// <summary>The "left alone" line about the database. The tool swaps it out when the operator ticks "also drop the database".</summary>
    public const string DatabaseLeftAloneLine = "The Granite database and its SQL login (unless \"Also drop its database\" is ticked below).";

    /// <summary>The titles the Install Wizard uses in its firewall rule names ("Granite WMS - Web Desktop (40099)").</summary>
    public static IReadOnlyList<string> FirewallRuleTitles { get; } = new[]
    {
        "Web Desktop", "Business API", "Custodian API", "Process App", "Scheduler", "Label Printing", "Label Printing (BarTender)"
    };

    /// <summary>Every firewall rule name the wizard could have created for these ports. Only the ones that exist are removed.</summary>
    public static IReadOnlyList<string> CandidateFirewallRules(IEnumerable<int> ports) =>
        ports.SelectMany(port => FirewallRuleTitles.Select(title => IisCommands.FirewallRuleName(title, port))).ToList();

    /// <summary>True when <paramref name="path"/> is the folder itself or inside it. Windows rules: case-insensitive, either slash.</summary>
    public static bool IsUnder(string path, string folder)
    {
        string p = Normalize(path);
        string f = Normalize(folder);
        if (p.Length == 0 || f.Length == 0) return false;
        return p.Equals(f, StringComparison.OrdinalIgnoreCase) || p.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase);
    }

    public static string Normalize(string path) =>
        (path ?? string.Empty).Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');

    /// <summary>
    /// Whether a service's command line starts a program inside the folder.
    /// The ImagePath may be quoted and carry arguments, so this looks for
    /// the folder followed by a backslash anywhere in it.
    /// </summary>
    public static bool StartsFrom(string imagePath, string folder)
    {
        string f = Normalize(folder);
        return f.Length > 0 && (imagePath ?? string.Empty).Replace('/', '\\').Contains(f + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Why a folder must never be treated as an install to remove: a drive,
    /// a folder straight under one that Windows owns, or one of the
    /// protected folders (Windows, Program Files, ProgramData, inetpub...).
    /// Null when it is fine.
    /// </summary>
    public static string? UnsafeRootReason(string root, IEnumerable<string> protectedFolders)
    {
        string r = Normalize(root);
        if (r.Length == 0) return "No install folder.";
        if (r.Length <= 2 || !r.Contains('\\')) return $"{root} is a whole drive, not an install folder.";
        if (r.StartsWith("\\\\", StringComparison.Ordinal)) return $"{root} is a network path. Remove the install on the server that holds it.";
        foreach (string p in protectedFolders)
        {
            string n = Normalize(p);
            if (n.Length == 0) continue;
            if (r.Equals(n, StringComparison.OrdinalIgnoreCase))
                return $"{root} is a Windows folder that other software shares, so it can't be removed as a Granite install.";
            // The install folder holding a protected folder (C:\ holding C:\Windows) is caught by the drive rule;
            // this catches e.g. an install root of C:\Program Files when sites sit two levels down.
            if (IsUnder(n, r))
                return $"{root} contains {p}, so it can't be removed as a Granite install.";
        }
        return null;
    }

    public static RemovalPlan Build(
        string rootFolder,
        IReadOnlyList<IisSite> sites,
        IReadOnlyList<IisApp> apps,
        IReadOnlyList<IisVdir> vdirs,
        IReadOnlyList<ServiceOnServer> services,
        bool hasInstallProfile,
        IEnumerable<string> protectedFolders,
        Func<string, string>? expandPath = null)
    {
        expandPath ??= p => p;
        string root = Normalize(rootFolder);
        var problems = new List<string>();
        var leftAlone = new List<string>();

        if (UnsafeRootReason(root, protectedFolders) is string unsafeReason)
            return new RemovalPlan { RootFolder = root, InstalledByWizard = hasInstallProfile, Problems = new[] { unsafeReason } };

        string FolderOf(IisVdir v) => Normalize(expandPath(v.PhysicalPath));

        // A site belongs to the install when its root folder is in the install folder.
        var mine = new List<(IisSite Site, string Folder)>();
        foreach (var site in sites)
        {
            var rootVdir = vdirs.FirstOrDefault(v => v.AppName.Equals(site.Name + "/", StringComparison.OrdinalIgnoreCase) && v.Path == "/");
            if (rootVdir is null) continue;
            string folder = FolderOf(rootVdir);
            if (IsUnder(folder, root)) mine.Add((site, folder));
        }
        var mineNames = new HashSet<string>(mine.Select(m => m.Site.Name), StringComparer.OrdinalIgnoreCase);

        // Another site reaching into the folder (an application or virtual
        // directory under it) would break if the folder went. Stop instead.
        foreach (var vdir in vdirs)
        {
            string owner = SiteOf(vdir.AppName);
            if (mineNames.Contains(owner) || !IsUnder(FolderOf(vdir), root)) continue;
            problems.Add($"The IIS site \"{owner}\" isn't part of this install but uses {FolderOf(vdir)} inside it. Remove or repoint that first.");
        }

        var toRemove = new List<SiteToRemove>();
        foreach (var (site, folder) in mine)
        {
            var pools = apps.Where(a => a.SiteName.Equals(site.Name, StringComparison.OrdinalIgnoreCase))
                .Select(a => a.AppPool).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var shared = pools.Where(pool =>
                    pool.Equals("DefaultAppPool", StringComparison.OrdinalIgnoreCase)
                    || apps.Any(a => a.AppPool.Equals(pool, StringComparison.OrdinalIgnoreCase) && !mineNames.Contains(a.SiteName)))
                .ToList();
            toRemove.Add(new SiteToRemove(site.Name, folder, site.Bindings, pools.Except(shared, StringComparer.OrdinalIgnoreCase).ToList(), shared));
            foreach (string pool in shared)
                leftAlone.Add($"App pool \"{pool}\": other sites use it too.");
        }

        var keptPorts = sites.Where(s => !mineNames.Contains(s.Name)).SelectMany(s => s.Bindings).Select(b => b.Port).ToHashSet();
        var sharedPorts = toRemove.SelectMany(s => s.Bindings).Select(b => b.Port).Distinct().Where(keptPorts.Contains).OrderBy(p => p).ToList();
        foreach (int port in sharedPorts)
            leftAlone.Add($"Port {port}'s HTTPS binding and firewall rule: another site that stays uses the same port.");

        var myServices = services.Where(s => StartsFrom(s.ImagePath, root))
            .Select(s => s.Name)
            .OrderBy(n => n.Contains("elasticsearch", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (toRemove.Count == 0 && myServices.Count == 0)
            problems.Add($"No IIS site or Windows service runs from {root}. There is nothing here for this tool to remove.");

        // A wizard install owns its whole folder (apps, Labels, Certificates,
        // Telemetry, its profile). A hand-built one may share its parent
        // folder with anything, so only the sites' own folders are touched.
        var folders = hasInstallProfile
            ? new List<string> { root }
            : toRemove.Select(s => s.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!hasInstallProfile)
        {
            leftAlone.Add($"Anything else in {root}: this install wasn't made by the Install Wizard, so only the sites' own folders are touched.");
            if (folders.Any(f => f.Equals(root, StringComparison.OrdinalIgnoreCase)))
                problems.Add($"A site's folder is {root} itself and the install wasn't made by the Install Wizard, so the tool can't tell what else in it belongs to Granite. Remove this one by hand.");
        }

        leftAlone.Add(DatabaseLeftAloneLine);
        leftAlone.Add("The HTTPS certificate: other sites may use it. Only the port bindings to it are removed.");
        leftAlone.Add("The Windows account the app pools ran as, and its membership of IIS_IUSRS.");

        return new RemovalPlan
        {
            RootFolder = root,
            InstalledByWizard = hasInstallProfile,
            Sites = toRemove,
            Services = myServices,
            SharedPorts = sharedPorts,
            Folders = folders,
            LeftAlone = leftAlone,
            Problems = problems
        };
    }

    /// <summary>"Granite WebDesktop" from appcmd's app name "Granite WebDesktop/" or "Granite WebDesktop/sub".</summary>
    public static string SiteOf(string appName)
    {
        int slash = (appName ?? string.Empty).IndexOf('/');
        return slash < 0 ? appName ?? string.Empty : appName![..slash];
    }

    /// <summary>
    /// What the wizard's InstallProfile.json says about the things this tool
    /// leaves alone, so the operator can see which database and account the
    /// install used. Empty for a file that can't be read.
    /// </summary>
    public static IReadOnlyList<string> DescribeProfile(string? profileJson)
    {
        var lines = new List<string>();
        if (string.IsNullOrWhiteSpace(profileJson)) return lines;
        try
        {
            using var doc = JsonDocument.Parse(profileJson);
            var o = doc.RootElement;
            string Text(string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            bool Flag(string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

            string database = Text("DatabaseName"), server = Text("SqlServer");
            if (database.Length > 0) lines.Add($"Database {database}{(server.Length > 0 ? $" on {server}" : "")} stays as it is.");
            if (Flag("UseAppPoolAccount") && Text("AppPoolUser").Length > 0) lines.Add($"The app pools ran as {Text("AppPoolUser")}; that account stays.");
            else if (!Flag("AppsUseWindowsAuth") && Text("AppLogin").Length > 0) lines.Add($"SQL login {Text("AppLogin")} stays.");
        }
        catch (JsonException) { /* not a profile we can read: say nothing */ }
        return lines;
    }

    /// <summary>The plan in words, for the screen and the log.</summary>
    public IReadOnlyList<string> Describe(bool deleteFolders, string backupSuffix)
    {
        var lines = new List<string>
        {
            $"Install folder: {RootFolder}  ({(InstalledByWizard ? "installed by the Install Wizard" : "NOT installed by the Install Wizard")})"
        };
        foreach (string p in Problems) lines.Add("CAN'T REMOVE: " + p);
        if (!CanRun) return lines;

        lines.Add("");
        lines.Add("WILL BE REMOVED");
        foreach (var s in Sites)
        {
            string ports = string.Join(", ", s.Bindings.Select(b => $"{b.Protocol} {b.Port}"));
            lines.Add($"  IIS site \"{s.SiteName}\" ({ports}){(s.AppPools.Count > 0 ? $", app pool{(s.AppPools.Count == 1 ? "" : "s")} \"{string.Join("\", \"", s.AppPools)}\"" : "")}");
        }
        if (Ports.Count > 0) lines.Add($"  The HTTPS port bindings and the wizard's firewall rules for port{(Ports.Count == 1 ? "" : "s")} {string.Join(", ", Ports)}");
        foreach (string service in Services) lines.Add($"  Windows service \"{service}\" (stopped, then deleted)");
        lines.Add("");
        lines.Add(deleteFolders ? "FOLDERS DELETED (permanently)" : $"FOLDERS RENAMED (kept as a backup, ending {backupSuffix})");
        foreach (string f in Folders) lines.Add("  " + f);
        lines.Add("");
        lines.Add("LEFT ALONE");
        foreach (string l in LeftAlone) lines.Add("  " + l);
        return lines;
    }
}
