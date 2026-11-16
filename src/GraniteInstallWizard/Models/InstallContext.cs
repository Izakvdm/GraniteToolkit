using GraniteInstallWizard.Core;
namespace GraniteInstallWizard.Models;

public enum SqlAuthMode
{
    /// <summary>The Windows account this (elevated) wizard is running as.</summary>
    Windows,

    /// <summary>A SQL login, typically sa.</summary>
    SqlLogin
}

/// <summary>What Step 3 does with the Granite database.</summary>
public enum DatabaseMode
{
    /// <summary>Run GraniteDatabase_Create.sql to make a clean database.</summary>
    CreateNew,

    /// <summary>
    /// Point the apps at a Granite database that already exists (a restored
    /// backup, a copy of live, a database moved from another server). The
    /// create script is never run against it and no data is changed.
    /// </summary>
    UseExisting
}

public enum CertificateMode
{
    CreateSelfSigned,
    UseExisting
}

/// <summary>IIS settings for one component, from Step 4.</summary>
public sealed class SiteSettings
{
    public bool Enabled { get; set; } = true;
    public string SiteName { get; set; } = string.Empty;
    public int Port { get; set; }
}

/// <summary>
/// What Step 3's Test Connection found out about the SQL Server, kept so
/// Step 3's validation can insist the test actually passed for the
/// settings currently entered, not an earlier set.
/// </summary>
public sealed record SqlServerInfo(
    string Version,
    int MajorVersion,
    string ConnectedAs,
    bool IsSysadmin,
    bool IntegratedSecurityOnly,
    bool DatabaseExists,
    bool AppLoginExists,
    bool DatabaseLooksLikeGranite);

/// <summary>
/// Everything gathered from the six wizard panels, carried forward so later
/// steps (and the install run) can act on it. One instance lives for the
/// lifetime of the wizard and is passed to each step control -- the same
/// pattern as the BI Deployment Wizard's DeploymentContext.
/// </summary>
public sealed class InstallContext
{
    // ----- Step 1: release and install folder ------------------------------
    /// <summary>What Step 1 points at: a release folder or a release .zip (v0.4.0).</summary>
    public string ReleaseSourcePath { get; set; } = string.Empty;

    /// <summary>The release folder actually read from: ReleaseSourcePath itself, or where its zip was extracted.</summary>
    public string ReleaseFolder { get; set; } = string.Empty;

    /// <summary>Default C:\Program Files\GraniteWMS (Izak, 2026-09-29). Created on Step 1 if it doesn't exist.</summary>
    public string InstallRoot { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) is { Length: > 0 } pf ? pf : @"C:\Program Files", "GraniteWMS");
    public string CompanyName { get; set; } = "Granite WMS";

    /// <summary>
    /// Web Desktop's (moment.js) spelling, e.g. DD/MM/YYYY. The Business
    /// API's .NET spelling is derived from it -- see DateFormatConverter.
    /// </summary>
    public string DateFormat { get; set; } = "DD/MM/YYYY";

    // ----- Step 2: prerequisites --------------------------------------------
    public bool InstallIisFeatures { get; set; } = true;
    public bool InstallUrlRewrite { get; set; } = true;
    public bool InstallDotNet8Hosting { get; set; } = true;
    public bool InstallDotNet6Hosting { get; set; }

    // ----- Step 3: SQL Server -------------------------------------------------
    public string SqlServer { get; set; } = string.Empty;
    public SqlAuthMode SqlAuth { get; set; } = SqlAuthMode.Windows;
    public string SqlAdminUser { get; set; } = "sa";
    public string SqlAdminPassword { get; set; } = string.Empty;
    public DatabaseMode DatabaseMode { get; set; } = DatabaseMode.CreateNew;
    public string DatabaseName { get; set; } = "GraniteDatabase";
    public string AppLogin { get; set; } = "Granite";
    public string AppPassword { get; set; } = string.Empty;

    /// <summary>
    /// Opt-in (v0.11.0): the apps sign in to SQL Server with Windows
    /// authentication, as the app pool account from the Websites step,
    /// instead of the SQL login above. For servers that only allow Windows
    /// authentication. No password goes into any appsettings.json.
    /// </summary>
    public bool AppsUseWindowsAuth { get; set; }

    /// <summary>The server principal the apps sign in as: the app pool account, or the SQL login.</summary>
    public string AppDbPrincipal => AppsUseWindowsAuth ? AppPoolAccountName ?? string.Empty : AppLogin;

    /// <summary>For the review and the summary.</summary>
    public string AppDbAccessText => AppsUseWindowsAuth
        ? $"{(AppPoolAccountName ?? "(app pool account not set)")} (Windows authentication)"
        : $"{AppLogin} (SQL login)";
    public bool DropExistingDatabase { get; set; }
    /// <summary>Hotfix binaries (Hotfix\BusinessAPI, Hotfix\ProcessApp) over the copied apps.</summary>
    public bool ApplyHotfix { get; set; } = true;

    /// <summary>
    /// Whether to run Hotfix\Database\*.sql and the SQL in Hotfix\*.md.
    /// Separate from <see cref="ApplyHotfix"/> because against an existing
    /// database they change live objects (a view, the SQLCLR assembly, the
    /// Custodian token). Defaults by mode -- on for a new database, off for
    /// an existing one -- unless the user has ticked or unticked the box,
    /// which <see cref="DatabaseHotfixChoice"/> records. (v0.3.0 stored a
    /// plain bool, and re-entering Step 3 in "existing" mode put the
    /// new-database default back; see the v0.3.1 README entry.)
    /// </summary>
    public bool ApplyDatabaseHotfix => !LeaveDatabaseAlone && (DatabaseHotfixChoice ?? DatabaseMode == DatabaseMode.CreateNew);

    /// <summary>
    /// Opt-in (v0.11.0), only with an existing database: the install makes
    /// no change in SQL Server at all. No login or user is created, no role
    /// membership, no script, no Custodian token or Report Server setting.
    /// The wizard only checks, read-only, that the apps' sign-in already
    /// works. For sites where a DBA prepares the database and the installer
    /// has no server rights.
    /// </summary>
    public bool DatabaseReadOnly { get; set; }

    /// <summary>The option above, in effect (it means nothing when a new database is being created).</summary>
    public bool LeaveDatabaseAlone => DatabaseReadOnly && DatabaseMode == DatabaseMode.UseExisting;

    /// <summary>The user's explicit choice for the hotfix database scripts, or null for the mode's default.</summary>
    public bool? DatabaseHotfixChoice { get; set; }

    /// <summary>
    /// Opt-in: if the app login already exists and the Step 3 password
    /// doesn't work for it, change the login's password rather than
    /// stopping. Off by default and never saved in a profile, like
    /// <see cref="DropExistingDatabase"/>: whatever else uses the login
    /// (an older install, an integration) stops working until it gets
    /// the new password too.
    /// </summary>
    public bool ResetExistingAppLoginPassword { get; set; }

    /// <summary>Result of the last Test Connection, and the settings it ran against.</summary>
    public SqlServerInfo? LastSqlCheck { get; set; }
    public string? LastSqlCheckKey { get; set; }

    /// <summary>Identifies the Step 3 settings a SqlServerInfo belongs to.</summary>
    public string SqlCheckKey =>
        string.Join("|", SqlServer, SqlAuth, SqlAdminUser, SqlAdminPassword, DatabaseMode, DatabaseName, AppLogin, AppsUseWindowsAuth, DatabaseReadOnly);

    // ----- Step 4: add-ons (v0.8.0) ---------------------------------------------
    // Everything on by default (Izak, 2026-10-27). The Scheduler and the ZPL
    // label printing app are IIS sites, so their names and ports live in
    // Sites with the core stack; whether they're installed is decided here.

    /// <summary>Install the Granite Scheduler as an IIS site (Sites[Scheduler]).</summary>
    public bool InstallScheduler
    {
        get => Sites[GraniteComponent.Scheduler].Enabled;
        set => Sites[GraniteComponent.Scheduler].Enabled = value;
    }

    public LabelPrintingProvider LabelPrinting { get; set; } = LabelPrintingProvider.Zpl;

    /// <summary>Folder under GraniteLabelPrintingBartender, e.g. BT2022R8. Empty: the newest in the release.</summary>
    public string BarTenderVersion { get; set; } = string.Empty;

    /// <summary>The BarTender service's own HTTP listener (it isn't an IIS site, so it has no certificate).</summary>
    public int BarTenderPort { get; set; } = AddOnServices.BarTenderDefaultPort;

    public bool InstallTelemetry { get; set; } = true;
    public string ElasticsearchMemory { get; set; } = AddOnServices.ElasticsearchDefaultMemory;
    public int ElasticsearchPort { get; set; } = AddOnServices.ElasticsearchDefaultPort;
    public int CollectorPort { get; set; } = AddOnServices.CollectorDefaultPort;
    public int JaegerUiPort { get; set; } = AddOnServices.JaegerUiDefaultPort;

    // ----- Step 5: websites ---------------------------------------------------
    public string PublicHost { get; set; } = string.Empty;
    public Dictionary<string, SiteSettings> Sites { get; } = GraniteComponent.AllSites.ToDictionary(
        c => c.Key,
        c => new SiteSettings { Enabled = true, SiteName = c.DefaultSiteName, Port = c.DefaultPort });
    public bool OpenFirewall { get; set; } = true;

    /// <summary>
    /// Opt-in (v0.3.2): IIS sites that already have the Step 4 names are
    /// removed (with their app pools, http.sys certificate bindings and
    /// firewall rules) and recreated, so the wizard can reinstall over its
    /// own earlier install. Off by default and never saved in a profile.
    /// </summary>
    public bool ReplaceExistingSites { get; set; }

    /// <summary>
    /// Step 4's "install alongside an existing Granite install": site names
    /// get a suffix and taken ports are swapped for free ones (PortPlanner).
    /// Never set together with <see cref="ReplaceExistingSites"/>.
    /// </summary>
    public bool InstallAlongside { get; set; }

    /// <summary>
    /// Opt-in (v0.10.0): every app pool runs as one Windows account
    /// (<see cref="AppPoolUser"/>) instead of its own ApplicationPoolIdentity,
    /// for sites whose policy or network access calls for a named service
    /// account. Off by default: ApplicationPoolIdentity has the fewest
    /// rights and no password to look after.
    /// </summary>
    public bool UseAppPoolAccount { get; set; }

    /// <summary>DOMAIN\user, .\user or user@domain, as typed. Saved in a profile.</summary>
    public string AppPoolUser { get; set; } = string.Empty;

    /// <summary>
    /// Handed to IIS (which encrypts it in applicationHost.config) and kept
    /// nowhere else: never saved in a profile, masked in the log. Empty for
    /// a group managed service account.
    /// </summary>
    public string AppPoolPassword { get; set; } = string.Empty;

    /// <summary>The account the pools run as, in the form IIS gets it, or null for ApplicationPoolIdentity.</summary>
    public string? AppPoolAccountName =>
        UseAppPoolAccount && !string.IsNullOrWhiteSpace(AppPoolUser) ? AppPoolAccount.Normalize(AppPoolUser, Environment.MachineName) : null;

    /// <summary>For the review, the log and the summary.</summary>
    public string AppPoolIdentityText => AppPoolAccountName ?? "ApplicationPoolIdentity (each pool its own)";

    // ----- Step 6: certificate --------------------------------------------------
    public CertificateMode CertMode { get; set; } = CertificateMode.CreateSelfSigned;
    public string CertFriendlyName { get; set; } = "Granite WMS";
    public List<string> CertDnsNames { get; set; } = new();
    public List<string> CertIpAddresses { get; set; } = new();
    public bool TrustCertificate { get; set; } = true;
    public string? ExistingCertThumbprint { get; set; }

    /// <summary>Names on the existing certificate picked on Step 5, used for CORS origins.</summary>
    public List<string> ExistingCertNames { get; set; } = new();

    // ----- Step 7 ----------------------------------------------------------------
    public bool DryRun { get; set; }

    // ----- Derived -----------------------------------------------------------------
    /// <summary>Every IIS site this install creates, core stack first.</summary>
    public IEnumerable<GraniteComponent> EnabledComponents =>
        GraniteComponent.AllSites.Where(c => IsEnabled(c.Key));

    /// <summary>
    /// Whether the component's IIS site is installed. The Label Printing
    /// site only when the ZPL build is chosen: the BarTender build is a
    /// Windows service, not a site.
    /// </summary>
    public bool IsEnabled(string key) =>
        Sites.TryGetValue(key, out var s) && s.Enabled
        && (key != GraniteComponent.LabelPrinting || LabelPrinting == LabelPrintingProvider.Zpl);

    public bool InstallBarTender => LabelPrinting == LabelPrintingProvider.BarTender;

    /// <summary>The BarTender build to install: the one chosen, or the newest in the release.</summary>
    public string EffectiveBarTenderVersion =>
        BarTenderVersion.Length > 0 ? BarTenderVersion : AddOnServices.BarTenderVersions(ReleaseFolder).LastOrDefault() ?? string.Empty;

    public string BarTenderReleasePath =>
        ReleaseLayout.Resolve(ReleaseFolder, AddOnServices.BarTenderReleaseFolder, EffectiveBarTenderVersion);

    public string BarTenderInstallPath => Path.Combine(InstallRoot, AddOnServices.BarTenderReleaseFolder);

    public string TelemetryReleasePath => ReleaseLayout.Resolve(ReleaseFolder, AddOnServices.TelemetryReleaseFolder);

    public string TelemetryInstallPath => Path.Combine(InstallRoot, AddOnServices.TelemetryReleaseFolder);

    public string LabelFolder => AddOnServices.LabelFolder(InstallRoot);

    /// <summary>
    /// What Web Desktop's URL_LabelPrint and Process App's
    /// LabelPrintingEndPoint point at: the ZPL site over HTTPS, the
    /// BarTender service over HTTP, or empty when there's no label printing.
    /// </summary>
    public string LabelPrintUrl => LabelPrinting switch
    {
        LabelPrintingProvider.Zpl when IsEnabled(GraniteComponent.LabelPrinting) => UrlFor(GraniteComponent.LabelPrinting),
        LabelPrintingProvider.BarTender => $"http://{PublicHost}:{BarTenderPort}/",
        _ => string.Empty
    };

    /// <summary>Telemetry.CollectorEndpoint for every app. Loopback only: the collector never listens on the network.</summary>
    public string CollectorEndpoint => $"http://localhost:{CollectorPort}";

    public string InstallPathFor(GraniteComponent c) => Path.Combine(InstallRoot, c.ReleaseFolder);

    /// <summary>The component's folder in the release, however that release spells it (GraniteBusinessAPI or GraniteBusinessApi).</summary>
    public string ReleasePathFor(GraniteComponent c) => ReleaseLayout.Resolve(ReleaseFolder, c.ReleaseFolder);

    /// <summary>
    /// The component's Hotfix folder, or null when the release has none.
    /// V6.0 calls it Hotfix\BusinessAPI, V7.0 Hotfix\Business Api.
    /// </summary>
    public string? HotfixPathFor(GraniteComponent c) =>
        c.HotfixFolder.Length == 0 || !Directory.Exists(HotfixRoot) ? null : ReleaseLayout.FindDirectory(HotfixRoot, c.HotfixFolder);

    /// <summary>https://host:port/ for a component; defaults to the Step 4 address.</summary>
    public string UrlFor(string key, string? host = null) =>
        $"https://{host ?? PublicHost}:{Sites[key].Port}/";

    /// <summary>
    /// Every host name a browser could use to reach this server: the Step 4
    /// address, every name and IP on the certificate, and localhost.
    /// </summary>
    public IReadOnlyList<string> AllHostNames()
    {
        var names = new List<string>();
        void Add(string? h)
        {
            if (!string.IsNullOrWhiteSpace(h) && !names.Contains(h, StringComparer.OrdinalIgnoreCase))
                names.Add(h.Trim());
        }
        Add(PublicHost);
        var certNames = CertMode == CertificateMode.UseExisting ? ExistingCertNames : CertDnsNames.Concat(CertIpAddresses).ToList();
        foreach (var n in certNames) Add(n);
        Add("localhost");
        return names;
    }

    /// <summary>
    /// CORS origins for the given components, one per host name (see
    /// <see cref="AllHostNames"/>). A browser sends whichever origin the
    /// user actually typed -- IP on a scanner, hostname on a PC -- and the
    /// API only answers origins it lists, so listing just one breaks the
    /// others with an opaque CORS error.
    /// </summary>
    public string[] OriginsFor(params string[] keys)
    {
        var origins = new List<string>();
        foreach (string key in keys)
        {
            if (!IsEnabled(key)) continue;
            // Lower case: browsers send the origin's host in lower case and the
            // Granite APIs compare AllowedOrigins letter for letter, so
            // "https://ULTRA:40099" would never match (2026-10-07).
            foreach (string host in AllHostNames())
            {
                string origin = $"https://{host.ToLowerInvariant()}:{Sites[key].Port}";
                if (!origins.Contains(origin)) origins.Add(origin);
            }
        }
        return origins.ToArray();
    }

    public string CreateScriptPath =>
        ReleaseLayout.Resolve(ReleaseFolder, "GraniteDatabase", "GraniteDatabase", "GraniteDatabase_Create.sql");

    public string HotfixRoot => ReleaseLayout.Resolve(ReleaseFolder, "Hotfix");

    /// <summary>
    /// A Custodian.md picked on Step 3 (empty: none). Wins over the
    /// release's Hotfix\Custodian.md. Never saved to a profile: it holds a
    /// credential, so it's chosen again for each install.
    /// </summary>
    public string CustodianTokenFile { get; set; } = string.Empty;

    /// <summary>Where the Custodian token comes from for this install, or null for none.</summary>
    public (string Label, string Path)? CustodianTokenSource => CustodianToken.ChooseSource(
        CustodianTokenFile, Directory.Exists(HotfixRoot) ? Path.Combine(HotfixRoot, "Custodian.md") : null);

    public string PrerequisitesRoot => ReleaseLayout.Resolve(ReleaseFolder, "GraniteScaffold", "Prerequisites");
}
