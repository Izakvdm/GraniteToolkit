namespace GraniteInstallWizard.Models;

/// <summary>
/// One Granite application this wizard can install into IIS, and where it
/// lives in the V6.0 release folder.
/// </summary>
/// <param name="Key">Stable identifier used in the context and saved profiles.</param>
/// <param name="ReleaseFolder">Folder name inside the release, and inside the install folder.</param>
/// <param name="Title">Human name shown in the UI and log.</param>
/// <param name="DefaultSiteName">Default IIS site and app pool name.</param>
/// <param name="DefaultPort">Default HTTPS port.</param>
/// <param name="HotfixFolder">Folder under the release's Hotfix\ folder with replacement binaries, if any.</param>
/// <param name="VerifyPath">
/// Relative URL the post-install check requests. Web Desktop checks
/// appsettings.json specifically because the Vue app fetches it from its
/// own origin at startup (confirmed in js/app.*.js) -- if IIS can't serve
/// that file, Web Desktop loads as a blank page with no obvious error.
/// </param>
public sealed record GraniteComponent(
    string Key,
    string ReleaseFolder,
    string Title,
    string DefaultSiteName,
    int DefaultPort,
    string HotfixFolder,
    string VerifyPath)
{
    public const string WebDesktop = "WebDesktop";
    public const string BusinessApi = "BusinessAPI";
    public const string Custodian = "Custodian";
    public const string ProcessApp = "ProcessApp";

    // Add-ons hosted in IIS like the core stack (v0.8.0).
    public const string Scheduler = "Scheduler";
    public const string LabelPrinting = "LabelPrinting";

    /// <summary>
    /// The core stack, in install order. Ports: 40099 for Web Desktop and
    /// 40086 for Process App are the standard across Granite installs
    /// (Izak, 2026-09-28 and 2026-10-27; the release's own sample files
    /// don't agree on any set, though the Business API's shipped
    /// AllowedOrigins does name 40086), and 40081/40082 are this wizard's
    /// defaults. Every port can be changed on the Websites step. Names
    /// follow the release folders, so the app in GraniteProcessApp stays
    /// "Process App".
    /// </summary>
    public static IReadOnlyList<GraniteComponent> CoreStack { get; } = new[]
    {
        new GraniteComponent(WebDesktop,  "GraniteWebdesktop",  "Web Desktop",   "Granite WebDesktop",   40099, "WebDesktop",  "appsettings.json"),
        new GraniteComponent(BusinessApi, "GraniteBusinessAPI", "Business API",  "Granite Business API", 40081, "BusinessAPI", ""),
        new GraniteComponent(Custodian,   "GraniteCustodian",   "Custodian API", "Granite Custodian",    40082, "Custodian",   ""),
        new GraniteComponent(ProcessApp,  "GraniteProcessApp",  "Process App",   "Granite Process App",  40086, "ProcessApp",  "")
    };

    /// <summary>
    /// Optional .NET 8 apps that run as IIS sites, chosen on the Add-ons
    /// step (v0.8.0). Label Printing here is the ZPL build; the BarTender
    /// build is a Windows service instead (see AddOnServices). 40092 is
    /// the endpoint the release's own BarTender config uses, so Web
    /// Desktop's URL_LabelPrint keeps the same port whichever build is
    /// installed, and the Scheduler sits next to it on 40093.
    /// </summary>
    public static IReadOnlyList<GraniteComponent> AddOnSites { get; } = new[]
    {
        new GraniteComponent(Scheduler,     "GraniteScheduler",        "Scheduler",      "Granite Scheduler",      40093, "", ""),
        new GraniteComponent(LabelPrinting, "GraniteLabelPrintingZPL", "Label Printing", "Granite Label Printing", 40092, "", "")
    };

    /// <summary>Every component that gets an IIS site, core stack first.</summary>
    public static IReadOnlyList<GraniteComponent> AllSites { get; } = CoreStack.Concat(AddOnSites).ToArray();

    public bool IsAddOn => AddOnSites.Any(a => a.Key == Key);

    public static GraniteComponent Get(string key) => AllSites.First(c => c.Key == key);
}
