using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using GraniteInstallWizard.Models;

namespace GraniteInstallWizard.Core;

/// <summary>
/// Pure rewrites and command lines for the add-ons that aren't IIS sites
/// (v0.8.0): the BarTender label printing service and Telemetry. Kept free
/// of Windows calls so the LogicHarness runs them against the real release
/// files, like AppSettingsWriter.
/// </summary>
public static class AddOnConfig
{
    // ---------------------------------------------------------------------
    // BarTender: Granite.LabelPrinting.exe.config
    // ---------------------------------------------------------------------

    /// <summary>
    /// The service's listen prefix. "+" takes requests on every address of
    /// the server, which scanners and client PCs need (the shipped
    /// http://localhost:40092/ only answers on the server itself).
    /// </summary>
    public static string BarTenderListenPrefix(int port) => $"http://+:{port}/";

    /// <summary>
    /// Rewrites the BarTender build's .exe.config: the connection string,
    /// the listen endpoint and the label folder. Everything else (label
    /// file names, views, printer, binding redirects) stays as shipped.
    /// </summary>
    public static AppSettingsResult ApplyBarTenderConfig(string shippedXml, InstallContext c)
    {
        var doc = XDocument.Parse(shippedXml, LoadOptions.PreserveWhitespace);
        var config = doc.Root ?? throw new InvalidDataException($"{AddOnServices.BarTenderExe}.config is empty.");
        var changes = new List<string>();

        var cs = config.Element("connectionStrings") ?? AddFirst(config, "connectionStrings");
        var conn = cs.Elements("add").FirstOrDefault(e => (string?)e.Attribute("name") == "CONNECTION");
        if (conn is null)
        {
            conn = new XElement("add", new XAttribute("name", "CONNECTION"), new XAttribute("providerName", "System.Data.SqlClient"));
            cs.Add(conn);
        }
        // The classic keywords ConnectionStringFormatter writes are the ones
        // .NET Framework's System.Data.SqlClient understands.
        conn.SetAttributeValue("connectionString", ConnectionStringFormatter.ForApp(c.SqlServer, c.DatabaseName, c.AppLogin, c.AppPassword));
        changes.Add("connectionStrings.CONNECTION");

        var settings = config.Element("appSettings") ?? AddFirst(config, "appSettings");
        SetAppSetting(settings, "EndPoint", BarTenderListenPrefix(c.BarTenderPort));
        SetAppSetting(settings, "Provider", "Bartender");
        SetAppSetting(settings, "DefaultLabelPath", c.LabelFolder);
        changes.Add($"EndPoint = {BarTenderListenPrefix(c.BarTenderPort)}");
        changes.Add($"DefaultLabelPath = {c.LabelFolder}");

        var sb = new StringBuilder();
        using (var writer = new StringWriter(sb)) doc.Save(writer, SaveOptions.DisableFormatting);
        // StringWriter is UTF-16, so XDocument writes encoding="utf-16". The
        // file is saved as UTF-8; say so, or .NET refuses to read it.
        string xml = Regex.Replace(sb.ToString(), "^<\\?xml[^>]*\\?>", "<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        return new AppSettingsResult(xml, changes);
    }

    private static XElement AddFirst(XElement parent, string name)
    {
        var e = new XElement(name);
        parent.AddFirst(e);
        return e;
    }

    private static void SetAppSetting(XElement appSettings, string key, string value)
    {
        var add = appSettings.Elements("add").FirstOrDefault(e => (string?)e.Attribute("key") == key);
        if (add is null) appSettings.Add(new XElement("add", new XAttribute("key", key), new XAttribute("value", value)));
        else add.SetAttributeValue("value", value);
    }

    /// <summary>
    /// sc.exe create. sc wants "option= value" as two tokens, so each option
    /// is "option=" followed by its value. The path is quoted inside the
    /// value so the service control manager doesn't split it at the space
    /// in "Program Files". LocalSystem (sc's default) is also the BarTender
    /// service's own installer default; the summary says to change it if
    /// BarTender needs a user account to print.
    /// </summary>
    public static string[] ScCreate(string name, string exePath, string displayName) => new[]
    {
        "create", name, "binPath=", $"\"{exePath}\"", "start=", "delayed-auto", "DisplayName=", displayName
    };

    public static string[] ScDescription(string name, string description) => new[] { "description", name, description };

    /// <summary>Restart after 1 minute on the first two failures, so a crash or a reboot race doesn't leave printing down.</summary>
    public static string[] ScFailureRestart(string name) => new[] { "failure", name, "reset=", "86400", "actions=", "restart/60000/restart/60000//" };

    public static string[] ScDelayedAuto(string name) => new[] { "config", name, "start=", "delayed-auto" };

    public static string[] ScQuery(string name) => new[] { "query", name };
    public static string[] ScStart(string name) => new[] { "start", name };
    public static string[] ScStop(string name) => new[] { "stop", name };
    public static string[] ScDelete(string name) => new[] { "delete", name };

    // ---------------------------------------------------------------------
    // Telemetry: Elasticsearch config and the Jaeger services
    // ---------------------------------------------------------------------

    /// <summary>
    /// Sets http.port and binds Elasticsearch to loopback. The release's
    /// install.ps1 overwrites line 61 by number with the port; this matches
    /// the setting by name instead, so a reworded file can't put the port
    /// on the wrong line. network.host 127.0.0.1 keeps HTTP (9200) and the
    /// transport port (9300) off the network: the release ships with
    /// security off, and only the local Jaeger services need it.
    /// </summary>
    public static string ApplyElasticsearchYml(string shipped, int port)
    {
        string newline = shipped.Contains("\r\n") ? "\r\n" : "\n";
        var lines = shipped.Replace("\r\n", "\n").Split('\n').ToList();
        SetYaml(lines, "http.port", port.ToString());
        SetYaml(lines, "network.host", "127.0.0.1");
        return string.Join(newline, lines);
    }

    private static void SetYaml(List<string> lines, string key, string value)
    {
        string setting = $"{key}: {value}";
        var live = new Regex($"^\\s*{Regex.Escape(key)}\\s*:");
        var commented = new Regex($"^\\s*#\\s*{Regex.Escape(key)}\\s*:");
        int i = lines.FindIndex(l => live.IsMatch(l));
        if (i >= 0) { lines[i] = setting; return; }
        i = lines.FindIndex(l => commented.IsMatch(l));
        if (i >= 0) { lines.Insert(i + 1, setting); return; }
        if (lines.Count > 0 && lines[^1].Length == 0) lines.Insert(lines.Count - 1, setting);
        else lines.Add(setting);
    }

    /// <summary>Elasticsearch\config\jvm.options.d\memory.options, as install.ps1 writes it.</summary>
    public static string MemoryOptions(string heap) => $"-Xms{heap}\r\n-Xmx{heap}\r\n";

    public static string ElasticsearchUrl(int port) => $"http://127.0.0.1:{port}";

    /// <summary>
    /// Jaeger collector arguments: every listener on loopback. Jaeger's own
    /// defaults are ":port", every address, for OTLP (4317/4318), its
    /// legacy gRPC/HTTP span ports (14250/14268) and the admin port (14269),
    /// none of which ask for a password. Only the Granite apps on this
    /// server send to it.
    /// </summary>
    public static string[] CollectorArguments(InstallContext c) => new[]
    {
        $"--es.server-urls={ElasticsearchUrl(c.ElasticsearchPort)}",
        "--es.use-aliases=true",
        "--es.use-ilm=true",
        $"--collector.otlp.grpc.host-port=127.0.0.1:{c.CollectorPort}",
        $"--collector.otlp.http.host-port=127.0.0.1:{AddOnServices.CollectorOtlpHttpPort}",
        $"--collector.grpc-server.host-port=127.0.0.1:{AddOnServices.CollectorGrpcPort}",
        $"--collector.http-server.host-port=127.0.0.1:{AddOnServices.CollectorHttpPort}",
        $"--admin.http.host-port=127.0.0.1:{AddOnServices.CollectorAdminPort}"
    };

    /// <summary>Jaeger UI (jaeger-query) arguments. The UI has no sign-in, so it stays on loopback (Izak, 2026-10-27).</summary>
    public static string[] QueryArguments(InstallContext c) => new[]
    {
        $"--es.server-urls={ElasticsearchUrl(c.ElasticsearchPort)}",
        "--es.use-aliases=true",
        "--es.use-ilm=true",
        $"--query.http-server.host-port=127.0.0.1:{c.JaegerUiPort}",
        $"--query.grpc-server.host-port=127.0.0.1:{AddOnServices.QueryGrpcPort}",
        $"--admin.http.host-port=127.0.0.1:{AddOnServices.QueryAdminPort}"
    };

    /// <summary>
    /// The nssm calls that register one Jaeger service, mirroring
    /// install.ps1, plus a dependency on Elasticsearch, delayed start, a
    /// restart throttle and log rotation (install.ps1's logs grow forever).
    /// </summary>
    public static List<string[]> NssmInstall(string service, string displayName, string description, string exePath, string[] arguments, string logFolder, string logStem)
    {
        var calls = new List<string[]>
        {
            new[] { "install", service, exePath }.Concat(arguments).ToArray(),
            new[] { "set", service, "DisplayName", displayName },
            new[] { "set", service, "Description", description },
            new[] { "set", service, "AppDirectory", Path.GetDirectoryName(exePath) ?? logFolder },
            new[] { "set", service, "AppEnvironmentExtra", "SPAN_STORAGE_TYPE=elasticsearch" },
            new[] { "set", service, "AppStdout", Path.Combine(logFolder, logStem + ".out.log") },
            new[] { "set", service, "AppStderr", Path.Combine(logFolder, logStem + ".err.log") },
            new[] { "set", service, "AppRotateFiles", "1" },
            new[] { "set", service, "AppRotateOnline", "1" },
            new[] { "set", service, "AppRotateBytes", "10485760" },
            new[] { "set", service, "DependOnService", AddOnServices.ElasticsearchService },
            new[] { "set", service, "Start", "SERVICE_DELAYED_AUTO_START" },
            new[] { "set", service, "AppThrottle", "10000" }
        };
        return calls;
    }

    /// <summary>
    /// True when jaeger-es-rollover init failed only because its indices
    /// already exist, i.e. Elasticsearch kept its data from an earlier
    /// install. Anything else is a real failure.
    /// </summary>
    public static bool RolloverAlreadyDone(string output) =>
        output.Contains("resource_already_exists_exception", StringComparison.OrdinalIgnoreCase)
        || output.Contains("already exists", StringComparison.OrdinalIgnoreCase);
}
