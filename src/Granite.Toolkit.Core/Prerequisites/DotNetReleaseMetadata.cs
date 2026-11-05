using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Granite.Toolkit.Core.Prerequisites;

/// <summary>One ASP.NET Core Hosting Bundle release, as Microsoft's release metadata describes it.</summary>
/// <param name="Version">The release, e.g. 8.0.33.</param>
/// <param name="FileName">The installer's file name, e.g. dotnet-hosting-8.0.33-win.exe.</param>
/// <param name="Url">Where Microsoft publishes it (always https on a Microsoft download host).</param>
/// <param name="Sha512">The SHA-512 Microsoft publishes for it, lowercase hex.</param>
/// <param name="ReleaseDate">When it was released, if the metadata says.</param>
/// <param name="Security">True when Microsoft marks the release as a security release.</param>
/// <param name="EndOfLife">When Microsoft stops supporting this .NET major version, if the metadata says.</param>
public sealed record HostingBundleRelease(string Version, string FileName, Uri Url, string Sha512, DateOnly? ReleaseDate, bool Security, DateOnly? EndOfLife);

/// <summary>
/// Reads Microsoft's .NET release metadata (releases.json, the file the
/// dotnet.microsoft.com download pages are built from) to find the latest
/// ASP.NET Core Hosting Bundle for a major version, with its published
/// SHA-512. Pure, so the harness checks it against real metadata shapes.
/// </summary>
/// <remarks>
/// The download is trusted on three independent grounds, never on one:
/// it comes over HTTPS from a Microsoft host (<see cref="IsTrustedDownload"/>),
/// its SHA-512 matches the one in this metadata (also fetched over HTTPS
/// from Microsoft), and its Authenticode signature verifies and names
/// Microsoft Corporation (<see cref="IsMicrosoftSigner"/>). Anything that
/// fails a check is deleted, never run.
/// </remarks>
public static class DotNetReleaseMetadata
{
    /// <summary>Microsoft's official release metadata for one .NET major version.</summary>
    public static Uri MetadataUrl(int major) =>
        new($"https://builds.dotnet.microsoft.com/dotnet/release-metadata/{major}.0/releases.json");

    /// <summary>Hosts Microsoft serves .NET downloads from. Nothing else is ever fetched.</summary>
    public static readonly IReadOnlyList<string> TrustedHosts = new[]
    {
        "builds.dotnet.microsoft.com",
        "download.visualstudio.microsoft.com"
    };

    /// <summary>The metadata file is about 2 MB; anything far larger is refused.</summary>
    public const long MaxMetadataBytes = 32L * 1024 * 1024;

    /// <summary>The Hosting Bundle is about 100 MB; a download past this is stopped.</summary>
    public const long MaxInstallerBytes = 600L * 1024 * 1024;

    /// <summary>The file name pattern the Install Wizard looks for, e.g. dotnet-hosting-8.*-win.exe.</summary>
    public static string InstallerPattern(int major) => $"dotnet-hosting-{major}.*-win.exe";

    private static readonly Regex InstallerName = new(@"^dotnet-hosting-(?<v>\d+\.\d+\.\d+)-win\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Sha512Hex = new("^[0-9a-fA-F]{128}$", RegexOptions.CultureInvariant);

    public static bool IsTrustedDownload(Uri url) =>
        url.IsAbsoluteUri &&
        url.Scheme == Uri.UriSchemeHttps &&
        url.IsDefaultPort &&
        string.IsNullOrEmpty(url.UserInfo) &&
        TrustedHosts.Contains(url.Host, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The latest Hosting Bundle for <paramref name="major"/> in a
    /// releases.json. Throws <see cref="InvalidDataException"/> with a plain
    /// reason when the metadata isn't for that version, has no Hosting
    /// Bundle for its latest release, or points anywhere but a Microsoft
    /// HTTPS host.
    /// </summary>
    public static HostingBundleRelease LatestHostingBundle(string json, int major)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidDataException($"Microsoft's .NET {major} release information isn't valid JSON ({ex.Message})."); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Microsoft's .NET {major} release information has an unexpected shape.");

            string channel = String(root, "channel-version") ?? "";
            if (channel != $"{major}.0")
                throw new InvalidDataException($"Expected the .NET {major}.0 release information, got \"{channel}\".");

            string latest = String(root, "latest-release")
                ?? throw new InvalidDataException($"Microsoft's .NET {major} release information doesn't name a latest release.");
            DateOnly? eol = Date(String(root, "eol-date"));

            if (!root.TryGetProperty("releases", out var releases) || releases.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"Microsoft's .NET {major} release information lists no releases.");

            foreach (var release in releases.EnumerateArray())
            {
                if (String(release, "release-version") != latest) continue;
                if (!release.TryGetProperty("aspnetcore-runtime", out var aspnet) || aspnet.ValueKind != JsonValueKind.Object ||
                    !aspnet.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                    break;

                foreach (var file in files.EnumerateArray())
                {
                    if (!string.Equals(String(file, "name"), "dotnet-hosting-win.exe", StringComparison.OrdinalIgnoreCase)) continue;

                    string url = String(file, "url") ?? "";
                    string hash = String(file, "hash") ?? "";
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsTrustedDownload(uri))
                        throw new InvalidDataException($"The Hosting Bundle's download address isn't an HTTPS address on a Microsoft download host: {url}");
                    if (!Sha512Hex.IsMatch(hash))
                        throw new InvalidDataException("The Hosting Bundle's published checksum isn't a SHA-512.");

                    string fileName = Uri.UnescapeDataString(uri.Segments[^1]);
                    var m = InstallerName.Match(fileName);
                    if (!m.Success || !m.Groups["v"].Value.StartsWith(major + ".", StringComparison.Ordinal))
                        throw new InvalidDataException($"Unexpected Hosting Bundle file name \"{fileName}\".");

                    bool security = release.TryGetProperty("security", out var sec) && sec.ValueKind == JsonValueKind.True;
                    return new HostingBundleRelease(m.Groups["v"].Value, fileName, uri, hash.ToLowerInvariant(),
                        Date(String(release, "release-date")), security, eol);
                }
                break;
            }
            throw new InvalidDataException($"Microsoft's .NET {major} release information has no Hosting Bundle for its latest release ({latest}).");
        }
    }

    /// <summary>Compares a computed hash with the published hex, in constant time.</summary>
    public static bool HashMatches(byte[] computed, string publishedHex)
    {
        if (!Sha512Hex.IsMatch(publishedHex)) return false;
        return CryptographicOperations.FixedTimeEquals(computed, Convert.FromHexString(publishedHex));
    }

    /// <summary>
    /// True when a certificate subject names Microsoft Corporation as both
    /// the common name and the organisation, the way Microsoft's code
    /// signing certificates do ("CN=Microsoft Corporation, O=Microsoft
    /// Corporation, L=Redmond, S=Washington, C=US"). Only meaningful after
    /// Windows has verified the signature itself.
    /// </summary>
    public static bool IsMicrosoftSigner(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return false;
        var parts = subject.Split(',').Select(p => p.Trim().Trim('"')).ToList();
        return parts.Contains("CN=Microsoft Corporation", StringComparer.Ordinal) &&
               parts.Contains("O=Microsoft Corporation", StringComparer.Ordinal);
    }

    /// <summary>One line describing the release for Step 2 and the log.</summary>
    public static string Describe(HostingBundleRelease r, DateOnly today)
    {
        string text = $"ASP.NET Core {r.Version} Hosting Bundle" +
                      (r.ReleaseDate is { } d ? $", released {d:yyyy-MM-dd}" : "") +
                      (r.Security ? " (security release)" : "");
        if (r.EndOfLife is { } eol)
        {
            string major = r.Version.Split('.')[0];
            text += eol < today
                ? $". Note: Microsoft ended support for .NET {major} on {eol:yyyy-MM-dd}"
                : eol <= today.AddDays(90) ? $". Note: Microsoft's support for .NET {major} ends {eol:yyyy-MM-dd}" : "";
        }
        return text;
    }

    private static string? String(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateOnly? Date(string? text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}
