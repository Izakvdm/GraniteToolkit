using System.Text.RegularExpressions;
using GraniteInstallWizard.Core;

namespace GraniteInstallWizard.Models;

/// <summary>Which label printing build the Add-ons step installs (v0.8.0).</summary>
public enum LabelPrintingProvider
{
    /// <summary>GraniteLabelPrintingZPL: a .NET 8 app in IIS, HTTPS like the core stack. No extra software needed.</summary>
    Zpl,

    /// <summary>GraniteLabelPrintingBartender\&lt;version&gt;: a Windows service on plain HTTP that drives a licensed BarTender install.</summary>
    BarTender,

    None
}

/// <summary>
/// Fixed facts about the add-ons that aren't IIS sites: the BarTender
/// label printing service and Telemetry (Elasticsearch plus the Jaeger
/// collector and UI). Service names match what the release's own
/// installers create (Telemetry\install.ps1, and the name compiled into
/// Granite.LabelPrinting.exe's ServiceInstaller), so a server set up by
/// hand and one set up by this wizard look the same.
/// </summary>
public static class AddOnServices
{
    public const string BarTenderReleaseFolder = "GraniteLabelPrintingBartender";
    public const string BarTenderExe = "Granite.LabelPrinting.exe";
    public const string BarTenderServiceName = "Granite Label Printing Service";
    public const int BarTenderDefaultPort = 40092;

    public const string TelemetryReleaseFolder = "GraniteTelemetry";
    public const string ElasticsearchService = "granite-elasticsearch-x64";
    public const string JaegerCollectorService = "granite-jaeger-collector";
    public const string JaegerUiService = "granite-jaeger-ui";
    public const int ElasticsearchDefaultPort = 9200;
    /// <summary>OTLP gRPC: what every Granite app's Telemetry.CollectorEndpoint ships pointing at.</summary>
    public const int CollectorDefaultPort = 4317;
    public const int JaegerUiDefaultPort = 16686;
    public const string ElasticsearchDefaultMemory = "1g";

    // Jaeger and Elasticsearch listeners the wizard doesn't ask about. All
    // bound to 127.0.0.1 (AddOnConfig), but they still have to be free.
    public const int ElasticsearchTransportPort = 9300;
    public const int CollectorOtlpHttpPort = 4318;
    public const int CollectorGrpcPort = 14250;
    public const int CollectorHttpPort = 14268;
    public const int CollectorAdminPort = 14269;
    public const int QueryGrpcPort = 16685;
    public const int QueryAdminPort = 16687;

    public static IReadOnlyList<string> TelemetryServices { get; } = new[] { ElasticsearchService, JaegerCollectorService, JaegerUiService };

    /// <summary>Label files (.zpl or .btw) live here for both builds, instead of the release's two different Program Files paths.</summary>
    public static string LabelFolder(string installRoot) => Path.Combine(installRoot, "Labels") + Path.DirectorySeparatorChar;

    /// <summary>
    /// The BarTender builds in the release, oldest first: BT2010R1 ...
    /// BT2022R8. Each is the same Granite service compiled against that
    /// BarTender version's SDK, so the one matching the server's BarTender
    /// must be picked.
    /// </summary>
    public static IReadOnlyList<string> BarTenderVersions(string releaseFolder)
    {
        string? root = string.IsNullOrWhiteSpace(releaseFolder) || !Directory.Exists(releaseFolder)
            ? null
            : ReleaseLayout.FindDirectory(releaseFolder, BarTenderReleaseFolder);
        if (root is null) return Array.Empty<string>();
        try
        {
            return Directory.GetDirectories(root)
                .Where(d => File.Exists(Path.Combine(d, BarTenderExe)))
                .Select(d => Path.GetFileName(d))
                .OrderBy(VersionSortKey, StringComparer.Ordinal)
                .ToList();
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>"BT2019R10" sorts after "BT2019R6": year, then release number, numerically.</summary>
    public static string VersionSortKey(string folder)
    {
        var m = Regex.Match(folder, @"(?<y>\d{4})(?:R(?<r>\d+))?", RegexOptions.IgnoreCase);
        return m.Success
            ? $"{m.Groups["y"].Value}-{(m.Groups["r"].Success ? int.Parse(m.Groups["r"].Value) : 0):D3}"
            : folder;
    }

    /// <summary>Elasticsearch heap as the JVM takes it: digits then m or g, between 256m and 31g.</summary>
    public static bool IsValidHeap(string value)
    {
        var m = Regex.Match(value ?? string.Empty, @"^(?<n>\d{1,6})(?<u>[mMgG])$");
        if (!m.Success) return false;
        long mb = long.Parse(m.Groups["n"].Value) * (char.ToLowerInvariant(m.Groups["u"].Value[0]) == 'g' ? 1024 : 1);
        return mb >= 256 && mb <= 31 * 1024;
    }
}
