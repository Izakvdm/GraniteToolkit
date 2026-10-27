using GraniteInstallWizard.Models;

namespace GraniteInstallWizard.Core;

/// <summary>
/// Pre-flight's rules for the add-ons (v0.8.0): is each chosen add-on in
/// the release, are its ports free, and does a service with its name
/// already exist. Pure, like SiteConflictCheck, so the LogicHarness can
/// check every case.
/// </summary>
public static class AddOnConflictCheck
{
    public sealed record Result(List<string> Errors, List<string> Warnings);

    /// <param name="existingServices">Names of the add-on services that already exist on this server.</param>
    public static Result Evaluate(ISet<string> existingServices, ISet<int> listeningPorts, InstallContext c, IReadOnlyList<PortRange>? excludedRanges = null)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var sitePorts = c.EnabledComponents.Select(x => c.Sites[x.Key].Port).ToHashSet();

        foreach (var comp in GraniteComponent.AddOnSites.Where(a => c.IsEnabled(a.Key)))
            if (!ReleaseLayout.DirectoryExists(c.ReleaseFolder, comp.ReleaseFolder))
                errors.Add($"{comp.Title} is ticked on the Add-ons step, but the release has no {comp.ReleaseFolder} folder.");

        if (c.InstallBarTender)
        {
            string version = c.EffectiveBarTenderVersion;
            if (version.Length == 0 || !File.Exists(Path.Combine(c.BarTenderReleasePath, AddOnServices.BarTenderExe)))
                errors.Add($"BarTender label printing is chosen, but the release has no {AddOnServices.BarTenderReleaseFolder}\\{(version.Length == 0 ? "<version>" : version)}\\{AddOnServices.BarTenderExe}.");

            bool replacing = Services(existingServices, c, "BarTender label printing", new[] { AddOnServices.BarTenderServiceName },
                "Only one can run on a server. Choose ZPL or no label printing on the Add-ons step.", errors, warnings);
            CheckPort(c.BarTenderPort, "BarTender label printing", sitePorts, listeningPorts, excludedRanges, replacing, errors);
        }

        if (c.InstallTelemetry)
        {
            string root = c.TelemetryReleasePath;
            var needed = new[]
            {
                Path.Combine("Elasticsearch", "bin", "elasticsearch-service.bat"),
                Path.Combine("Jaeger", "jaeger-collector.exe"),
                Path.Combine("Jaeger", "jaeger-query.exe"),
                Path.Combine("Jaeger", "jaeger-es-rollover.exe"),
                "jaeger-ilm-policy.json",
                "nssm.exe"
            };
            var missing = needed.Where(n => !File.Exists(Path.Combine(root, n))).ToList();
            if (!Directory.Exists(root))
                errors.Add($"Telemetry is ticked on the Add-ons step, but the release has no {AddOnServices.TelemetryReleaseFolder} folder.");
            else if (missing.Count > 0)
                errors.Add($"The release's {AddOnServices.TelemetryReleaseFolder} folder is missing: {string.Join(", ", missing)}.");

            if (!AddOnServices.IsValidHeap(c.ElasticsearchMemory))
                errors.Add($"Elasticsearch memory \"{c.ElasticsearchMemory}\" isn't valid. Use a size like 1g or 512m (256m to 31g).");

            bool replacing = Services(existingServices, c, "Telemetry", AddOnServices.TelemetryServices,
                "The Granite apps report to the collector on localhost, so the one already here serves both installs. Untick Telemetry on the Add-ons step.", errors, warnings);

            var ports = new (int Port, string What)[]
            {
                (c.ElasticsearchPort, "Elasticsearch"),
                (AddOnServices.ElasticsearchTransportPort, "Elasticsearch transport"),
                (c.CollectorPort, "Jaeger collector (OTLP)"),
                (AddOnServices.CollectorOtlpHttpPort, "Jaeger collector (OTLP HTTP)"),
                (AddOnServices.CollectorGrpcPort, "Jaeger collector (gRPC)"),
                (AddOnServices.CollectorHttpPort, "Jaeger collector (HTTP)"),
                (AddOnServices.CollectorAdminPort, "Jaeger collector (admin)"),
                (c.JaegerUiPort, "Jaeger UI"),
                (AddOnServices.QueryGrpcPort, "Jaeger UI (gRPC)"),
                (AddOnServices.QueryAdminPort, "Jaeger UI (admin)")
            };
            var dupes = ports.GroupBy(p => p.Port).Where(g => g.Count() > 1).ToList();
            foreach (var g in dupes)
                errors.Add($"Port {g.Key} is set for both {string.Join(" and ", g.Select(p => p.What))}.");
            var taken = new HashSet<int>(sitePorts);
            if (c.InstallBarTender) taken.Add(c.BarTenderPort);
            foreach (var (port, what) in ports)
                CheckPort(port, what, taken, listeningPorts, excludedRanges, replacing, errors);
        }

        return new Result(errors, warnings);
    }

    /// <summary>The existing-service rules; true when the existing services will be replaced (so their ports count as free).</summary>
    private static bool Services(ISet<string> existing, InstallContext c, string what, IEnumerable<string> names, string alongsideAdvice, List<string> errors, List<string> warnings)
    {
        var found = names.Where(existing.Contains).ToList();
        if (found.Count == 0) return false;
        string list = string.Join(", ", found.Select(n => $"\"{n}\""));
        if (c.InstallAlongside)
        {
            errors.Add($"This server already has the {what} service{(found.Count == 1 ? "" : "s")} {list}. {alongsideAdvice}");
            return false;
        }
        if (c.ReplaceExistingSites)
        {
            warnings.Add($"The existing {what} service{(found.Count == 1 ? "" : "s")} {list} will be stopped, removed and recreated. {(what == "Telemetry" ? "Elasticsearch's data folder moves to the .bak copy with the old files." : "")}".TrimEnd());
            return true;
        }
        errors.Add($"This server already has the {what} service{(found.Count == 1 ? "" : "s")} {list}. Tick \"Replace existing IIS sites\" on the Websites step to reinstall over {(found.Count == 1 ? "it" : "them")}, or untick {what} on the Add-ons step.");
        return false;
    }

    private static void CheckPort(int port, string what, ISet<int> sitePorts, ISet<int> listening, IReadOnlyList<PortRange>? excluded, bool replacing, List<string> errors)
    {
        if (port < PortPlanner.SafeMin || port > PortPlanner.SafeMax)
            errors.Add($"Port {port} ({what}) is outside {PortPlanner.SafeMin}-{PortPlanner.SafeMax}.");
        else if (sitePorts.Contains(port))
            errors.Add($"Port {port} ({what}) is also set for another component.");
        else if (excluded?.FirstOrDefault(r => r.Contains(port)) is { Start: > 0 } reserved)
            errors.Add($"Port {port} ({what}) is reserved by Windows (excluded range {reserved}, usually Hyper-V, WSL or Docker).");
        else if (!replacing && listening.Contains(port))
            errors.Add($"Port {port} ({what}) is already in use by another program on this server.");
    }
}
