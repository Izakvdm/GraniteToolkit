int passed = 0, failed = 0;
void Check(bool ok, string what)
{
    if (ok) passed++; else { failed++; Console.WriteLine("FAIL: " + what); }
}

// Sites: one record for all modules, bindings and state both parsed.
const string sitesXml = """
    <?xml version="1.0" encoding="UTF-8"?>
    <appcmd>
      <SITE SITE.NAME="Default Web Site" SITE.ID="1" bindings="http/*:80:" state="Started" />
      <SITE SITE.NAME="Granite WebDesktop" SITE.ID="3" bindings="https/*:40099:,http/*:8080:myhost" state="Stopped" />
    </appcmd>
    """;
var sites = IisCommands.ParseSites(sitesXml);
Check(sites.Count == 2, "two sites parsed");
Check(sites[1].Id == 3 && sites[1].State == "Stopped", "site id and state parsed (Install needs Id, DB Switcher needs State)");
Check(sites[1].Bindings.Count == 2 && sites[1].Bindings[0].Port == 40099 && sites[1].Bindings[1].HostName == "myhost", "bindings parsed");
Check(new IisSite("x", 1, Array.Empty<IisBinding>()).State == "", "State defaults to empty, so the Install harness's 3-argument IisSite still works");

// Leading noise and appcmd error text.
Check(IisCommands.ParseSites("warning line\r\n" + sitesXml.Trim()).Count == 2, "text before the XML is skipped");
Check(IisCommands.ParseSites("ERROR ( message:Cannot find SITE object )").Count == 0, "appcmd error text gives no rows");
Check(IisCommands.ParseSites("").Count == 0, "empty output gives no rows");
bool threw = false;
try { IisCommands.ParseSites("<appcmd><SITE "); } catch (System.Xml.XmlException) { threw = true; }
Check(threw, "malformed XML still throws (Install relies on it; Attach catches it itself)");

// App pools: rows (DB Switcher) and names (Install, Attach).
const string poolsXml = """<appcmd><APPPOOL APPPOOL.NAME="DefaultAppPool" state="Started" /><APPPOOL APPPOOL.NAME="Granite Attach" state="Stopped" /><APPPOOL APPPOOL.NAME="" /></appcmd>""";
Check(IisCommands.ParseAppPools(poolsXml).Count == 2, "pools with no name are dropped");
Check(IisCommands.ParseAppPools(poolsXml)[1].State == "Stopped", "pool state parsed");
Check(IisCommands.ParseAppPoolNames(poolsXml).SequenceEqual(new[] { "DefaultAppPool", "Granite Attach" }), "pool names");

// Apps and vdirs (DB Switcher discovery).
var apps = IisCommands.ParseApps("""<appcmd><APP APP.NAME="Granite WebDesktop/" SITE.NAME="Granite WebDesktop" APPPOOL.NAME="GWD" path="/" /></appcmd>""");
Check(apps.Single().AppPool == "GWD" && apps.Single().SiteName == "Granite WebDesktop", "app parsed");
var vdirs = IisCommands.ParseVdirs("""<appcmd><VDIR APP.NAME="Granite WebDesktop/" path="/" physicalPath="C:\Granite\Web" /></appcmd>""");
Check(vdirs.Single().PhysicalPath == @"C:\Granite\Web", "vdir parsed");

// AddSite: https by default (Install), http for Attach.
Check(IisCommands.AddSite("S", 5, @"C:\p", 40099).Last() == "/bindings:https/*:40099:", "AddSite defaults to https");
Check(IisCommands.AddSite("S", 5, @"C:\p", 5080, protocol: "http").Last() == "/bindings:http/*:5080:", "AddSite http for Attach");
Check(IisCommands.FirewallRuleName("Web Desktop", 40099) == "Granite WMS - Web Desktop (40099)", "core firewall rule name unchanged");

// Commands only one module had before.
Check(IisCommands.ListApps().SequenceEqual(new[] { "list", "app", "/xml" }), "ListApps (from DB Switcher)");
Check(IisCommands.AddSslCert(40099, "AB", Guid.Empty).Contains("certstorename=MY"), "AddSslCert (from Install)");

// Merged log levels.
Check(new LogEntry(LogLevel.DryRun, "x").Prefix == "[DRY RUN]", "DryRun prefix");
Check(new LogEntry(LogLevel.Detail, "x").Prefix.Trim() == "", "Detail prefix blank (as Attach had it)");
Check(Enum.GetNames<LogLevel>().SequenceEqual(new[] { "Info", "Success", "Warning", "Error", "Detail", "DryRun", "Stage" }), "LogLevel members");

// ---- JsonTextEditor: byte-preserving edits ------------------------------------
{
    var enc = new System.Text.UTF8Encoding(false);
    string wd = "﻿{\r\n  // Web Desktop settings\r\n  \"Business_API_Endpoint\": \"https://192.168.68.63:40081/\",\r\n  \"URL_Custodian\": \"https://192.168.68.63:40082/\", // custodian\r\n  \"CompanyName\": \"Granite WMS\",\r\n  \"DateTimeFormat\": \"DD/MM/YYYY\"\r\n}\r\n";
    byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(wd);
    Check(Granite.Toolkit.Core.Json.JsonTextEditor.GetString(bytes, "Business_API_Endpoint") == "https://192.168.68.63:40081/", "reads a string through BOM and comments");
    byte[] edited = Granite.Toolkit.Core.Json.JsonTextEditor.SetString(bytes, "Business_API_Endpoint", "https://ULTRA:40081/");
    string after = enc.GetString(edited);
    Check(after == wd.Replace("https://192.168.68.63:40081/", "https://ULTRA:40081/"), "only the one value's bytes change (BOM, comments, CRLF kept)");
    Check(Granite.Toolkit.Core.Json.JsonTextEditor.GetString(bytes, "Nope") is null, "missing property reads as null");
    bool threwMissing = false;
    try { Granite.Toolkit.Core.Json.JsonTextEditor.SetString(bytes, "Nope", "x"); } catch (InvalidDataException) { threwMissing = true; }
    Check(threwMissing, "setting a missing property throws instead of adding it");
    Check(enc.GetString(Granite.Toolkit.Core.Json.JsonTextEditor.SetString(bytes, "CompanyName", "A \"quoted\" \\ name")).Contains("\"CompanyName\": \"A \\\"quoted\\\" \\\\ name\""), "quotes and backslashes escaped");

    string api = "{\n  \"ConnectionStrings\": { \"CONNECTION\": \"Server=.;Password=x\" },\n  \"AllowedOrigins\": [ \"https://192.168.68.63:40099\", \"https://ULTRA:40099\" ],\n  // keep me\n  \"DateTimeFormat\": \"dd'/'MM'/'yyyy\"\n}\n";
    byte[] apiBytes = enc.GetBytes(api);
    var origins = Granite.Toolkit.Core.Json.JsonTextEditor.GetStringArray(apiBytes, "AllowedOrigins");
    Check(origins is { Count: 2 } && origins[1] == "https://ULTRA:40099", "reads a string array");
    string newApi = enc.GetString(Granite.Toolkit.Core.Json.JsonTextEditor.SetStringArray(apiBytes, "AllowedOrigins", new[] { "https://a:1", "https://b:2" }));
    Check(newApi.Contains("\"AllowedOrigins\": [\n    \"https://a:1\",\n    \"https://b:2\"\n  ],") && newApi.Contains("// keep me") && newApi.Contains("Password=x"), "array rewritten one per line, indented; the rest untouched");
    Check(System.Text.Json.JsonDocument.Parse(newApi, new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip }).RootElement.GetProperty("AllowedOrigins").GetArrayLength() == 2, "result is valid JSON");
    Check(Granite.Toolkit.Core.Json.JsonTextEditor.GetString(enc.GetBytes("{\"ConnectionStrings\":{\"AllowedOrigins\":\"nested\"}}"), "AllowedOrigins") is null, "only top-level properties match");
}

// ---- GraniteAddress --------------------------------------------------------------
{
    var machine = new MachineAddresses(new[] { "ULTRA.home.lan", "ULTRA" }, new[] { "10.0.0.5" }, new[] { "192.168.68.70" });
    Check(GraniteAddress.Check("192.168.68.63", machine) == AddressHealth.NotThisMachine, "old DHCP IP: not this machine");
    Check(GraniteAddress.Check("192.168.68.70", machine) == AddressHealth.DhcpAddress, "current DHCP IP flagged");
    Check(GraniteAddress.Check("10.0.0.5", machine) == AddressHealth.Ok, "fixed IP OK");
    Check(GraniteAddress.Check("ultra", machine) == AddressHealth.Ok && GraniteAddress.Check("ULTRA.home.lan", machine) == AddressHealth.Ok, "own names OK, any case");
    Check(GraniteAddress.Check("wms.client.com", machine) == AddressHealth.NameNotChecked, "other DNS name not checked");
    Check(GraniteAddress.Check("localhost", machine) == AddressHealth.Localhost && GraniteAddress.Check("127.0.0.1", machine) == AddressHealth.Localhost, "localhost flagged");
    Check(GraniteAddress.Check(null, machine) == AddressHealth.Missing, "missing");
    Check(GraniteAddress.HostOf("https://192.168.68.63:40081/") == "192.168.68.63" && GraniteAddress.HostOf("https::5001/") is null && GraniteAddress.HostOf("https://:40081/") is null, "HostOf, shipped placeholders aren't URLs");
    Check(GraniteAddress.WithHost("https://192.168.68.63:40081/", "ULTRA") == "https://ULTRA:40081/", "WithHost keeps port and slash");
    Check(GraniteAddress.WithHost("https://192.168.68.63:40099", "ULTRA") == "https://ULTRA:40099", "WithHost keeps no-slash origins");
    Check(GraniteAddress.WithHost("https://x:40081/api/v1", "y") == "https://y:40081/api/v1", "WithHost keeps a path");
    foreach (var (h, ok) in new[] { ("ULTRA", true), ("wms.client.co.za", true), ("10.1.2.3", true), ("localhost", false), ("127.0.0.1", false),
                                     ("", false), ("https://ULTRA", false), ("ULTRA:40081", false), ("ul tra", false), ("-bad", false), ("a\"b", false), ("999.1.1.1", false), ("10.1.2", false) })
        Check(GraniteAddress.IsValidNewHost(h, out _) == ok, $"IsValidNewHost(\"{h}\") == {ok}");
    Check(GraniteAddress.DefaultChoice(machine) == "10.0.0.5", "default: fixed IP when there is one");
    Check(GraniteAddress.DefaultChoice(machine with { FixedIPv4 = Array.Empty<string>() }) == "ULTRA", "default: computer name when the only IP is DHCP");
    Check(GraniteAddress.Suggestions(machine).SequenceEqual(new[] { "ULTRA.home.lan", "ULTRA", "10.0.0.5", "192.168.68.70" }), "suggestions: names, fixed, DHCP");
}

// ---- AddressChange --------------------------------------------------------------
{
    var enc = new System.Text.UTF8Encoding(false);
    var machine = new MachineAddresses(new[] { "ULTRA" }, Array.Empty<string>(), new[] { "192.168.68.70" });
    string wd = "{\r\n  \"Business_API_Endpoint\": \"https://192.168.68.63:40081/\",\r\n  \"URL_LabelPrint\": \"\",\r\n  \"URL_Custodian\": \"https://192.168.68.63:40082/\"\r\n}";
    string pa = "{\r\n  \"ConnectionStrings\": { \"ConnectionString\": \"secret\" },\r\n  \"BusinessApiEndPoint\": \"https://192.168.68.63:40081/\"\r\n}";
    string api = "{\r\n  \"AllowedOrigins\": [ \"https://192.168.68.63:40099\", \"https://ULTRA:40099\", \"https://localhost:40099\", \"https://192.168.68.63:40080\", \"https://192.168.68.70:40080\" ]\r\n}";
    string cus = "{\r\n  \"AllowedOrigins\": [ \"https://192.168.68.63:40099\" ]\r\n}";
    var files = new Dictionary<GraniteAppKind, (string, byte[])>
    {
        [GraniteAppKind.WebDesktop] = ("wd.json", enc.GetBytes(wd)),
        [GraniteAppKind.ProcessApp] = ("pa.json", enc.GetBytes(pa)),
        [GraniteAppKind.BusinessApi] = ("api.json", enc.GetBytes(api)),
        [GraniteAppKind.Custodian] = ("cus.json", enc.GetBytes(cus))
    };
    var plan = AddressChange.Plan(files, "ULTRA", machine);
    string Out(GraniteAppKind k) => enc.GetString(plan.Edits.Single(e => e.App == k).Updated);
    Check(plan.OldHosts.SequenceEqual(new[] { "192.168.68.63" }), "old host found");
    Check(Out(GraniteAppKind.WebDesktop).Contains("\"https://ULTRA:40081/\"") && Out(GraniteAppKind.WebDesktop).Contains("\"https://ULTRA:40082/\"") && Out(GraniteAppKind.WebDesktop).Contains("\"URL_LabelPrint\": \"\""), "Web Desktop endpoints moved, empty one left");
    Check(Out(GraniteAppKind.ProcessApp).Contains("\"https://ULTRA:40081/\"") && Out(GraniteAppKind.ProcessApp).Contains("secret"), "Process App moved, rest untouched");
    var apiOrigins = Granite.Toolkit.Core.Json.JsonTextEditor.GetStringArray(plan.Edits.Single(e => e.App == GraniteAppKind.BusinessApi).Updated, "AllowedOrigins")!;
    Check(!apiOrigins.Any(o => o.Contains("192.168.68.63")), "stale IP origins removed from the API");
    Check(apiOrigins.Contains("https://ultra:40099") && apiOrigins.Contains("https://ultra:40080"), "new host allowed on every origin port");
    Check(apiOrigins.Contains("https://localhost:40099") && apiOrigins.Contains("https://192.168.68.70:40080"), "origins for addresses this machine still has are kept");
    Check(apiOrigins.Count == apiOrigins.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "no duplicate origins");
    var cusOrigins = Granite.Toolkit.Core.Json.JsonTextEditor.GetStringArray(plan.Edits.Single(e => e.App == GraniteAppKind.Custodian).Updated, "AllowedOrigins")!;
    Check(cusOrigins.SequenceEqual(new[] { "https://ultra:40099" }), "Custodian origin moved");
    Check(plan.Changes.Count(c => c.Setting != AddressChange.OriginsKey) == 3, "three endpoint changes listed");

    // Moving to an address the machine still has keeps the old one's origins.
    var keep = AddressChange.Plan(files, "ULTRA", machine with { DhcpIPv4 = new[] { "192.168.68.63" } });
    var keptOrigins = Granite.Toolkit.Core.Json.JsonTextEditor.GetStringArray(keep.Edits.Single(e => e.App == GraniteAppKind.BusinessApi).Updated, "AllowedOrigins")!;
    Check(keptOrigins.Contains("https://192.168.68.63:40099"), "origins kept while the old IP is still this machine's (scanners using it keep working)");

    // Already on the new host: nothing to do.
    var moved = plan.Edits.ToDictionary(e => e.App, e => (e.Path, e.Updated));
    var again = AddressChange.Plan(moved, "ULTRA", machine);
    Check(again.NothingToDo && again.Edits.Count == 0, "running it twice changes nothing the second time");

    // Shipped placeholders ("https::5001/") are left alone with a note.
    var shipped = AddressChange.Plan(new Dictionary<GraniteAppKind, (string, byte[])> { [GraniteAppKind.WebDesktop] = ("x", enc.GetBytes("{\"Business_API_Endpoint\": \"https::5001/\"}")) }, "ULTRA", machine);
    Check(shipped.NothingToDo && shipped.Notes.Any(n => n.Contains("isn't a URL")), "unconfigured release values left alone, with a note");
    bool threwLocal = false;
    try { AddressChange.Plan(files, "localhost", machine); } catch (ArgumentException) { threwLocal = true; }
    Check(threwLocal, "localhost refused as a new address");
}

// ---- Origins and site bindings ----------------------------------------------------
{
    Check(GraniteAddress.NormalizeOrigin(" https://Ultra:40099/ ") == "https://ultra:40099", "origin: lower case, no trailing slash");
    Check(GraniteAddress.NormalizeOrigin("https://wms.Client.com:443") == "https://wms.client.com", "origin: default port dropped, as browsers send it");
    Check(GraniteAddress.NormalizeOrigin("not a url") == "not a url", "origin: non-URL left as it is");
    var machine = new MachineAddresses(new[] { "ULTRA" }, Array.Empty<string>(), new[] { "192.168.68.61" });
    var mixed = AddressChange.Plan(new Dictionary<GraniteAppKind, (string, byte[])> { [GraniteAppKind.BusinessApi] = ("x", System.Text.Encoding.UTF8.GetBytes("{\"AllowedOrigins\": [ \"https://Ultra:40099\" ]}")) }, "ultra", machine);
    Check(Granite.Toolkit.Core.Json.JsonTextEditor.GetStringArray(mixed.Edits.Single().Updated, "AllowedOrigins")!.SequenceEqual(new[] { "https://ultra:40099" }), "mixed-case origin lower-cased");
    var bindings = new[] { new IisBinding("https", "192.168.68.63", 40099, ""), new IisBinding("http", "*", 80, "wms") };
    Check(SiteBindings.AllAddressesBindingList(bindings) == "https/*:40099:,http/*:80:wms", "unpinned binding list keeps every binding");
    Check(IisCommands.IpPort("192.168.68.63", 40099) == "192.168.68.63:40099" && IisCommands.IpPort("*", 40099) == "0.0.0.0:40099" && IisCommands.IpPort("fe80::1", 1) == "[fe80::1]:1", "http.sys ip:port keys");
    Check(IisCommands.BindingList(bindings) == "https/192.168.68.63:40099:,http/*:80:wms", "binding list as it is, for undo");
    Check(SiteBindings.IsAllAddresses(new IisBinding("https", "0.0.0.0", 1, "")) && SiteBindings.IsAllAddresses(new IisBinding("https", "", 1, "")), "all-addresses forms");
}

// ---- Custodian process repository ---------------------------------------------------
{
    string bad = "{\"StoreConnection\":\"Connection error One or more errors occurred. (Bad credentials). Please double-check your settings, ensuring that your repoID and token are correct and not expired.\",\"Stores\":[\"Approved\"],\"ConnectionValid\":true}";
    Check(CustodianRepository.FromConfig(bad).Health == RepositoryHealth.TokenRejected, "Bad credentials: token rejected (the real reply from Ultra)");
    Check(CustodianRepository.FromConfig("{\"StoreConnection\":\"Connection error No such host is known.\"}").Health == RepositoryHealth.Failed, "other connection error: failed");
    Check(CustodianRepository.FromConfig("{\"StoreConnection\":\"Connected\"}").Health == RepositoryHealth.Connected, "connected");
    Check(CustodianRepository.FromConfig("{\"Stores\":[]}").Health == RepositoryHealth.Unknown && CustodianRepository.FromConfig("<html>").Health == RepositoryHealth.Unknown, "no StoreConnection or not JSON: unknown");
    Check(CustodianRepository.FromResponse(401, "").Health == RepositoryHealth.Unknown && CustodianRepository.FromResponse(500, bad).Health == RepositoryHealth.Unknown, "sign-in or server error: unknown, never a false alarm");
    Check(CustodianRepository.ConfigUrl("https://Ultra:40082/") == "https://Ultra:40082/config", "config URL without a double slash");
}

// ---- CertificateCoverage ------------------------------------------------------------
{
    Check(CertificateCoverage.Covers(new[] { "ULTRA", "192.168.68.63" }, "ultra"), "exact name, any case");
    Check(!CertificateCoverage.Covers(new[] { "ULTRA", "192.168.68.63" }, "192.168.68.70"), "new IP not covered");
    Check(CertificateCoverage.Covers(new[] { "*.client.com" }, "wms.client.com") && !CertificateCoverage.Covers(new[] { "*.client.com" }, "a.wms.client.com") && !CertificateCoverage.Covers(new[] { "*.client.com" }, "client.com"), "wildcard one level only");
    string netshEn = "SSL Certificate bindings:\r\n    IP:port                      : 0.0.0.0:40081\r\n    Certificate Hash             : 3f2a9c1b8e7d6c5b4a3928170615f4e3d2c1b0a9\r\n    Application ID               : {5b9e0c3a-6a47-4a9e-9d3c-7e1f2a8b4c61}\r\n";
    string netshDe = netshEn.Replace("Certificate Hash", "Zertifikathash").Replace("Application ID", "Anwendungs-ID");
    Check(CertificateCoverage.ThumbprintFromNetsh(netshEn) == "3F2A9C1B8E7D6C5B4A3928170615F4E3D2C1B0A9", "thumbprint from netsh");
    Check(CertificateCoverage.ThumbprintFromNetsh(netshDe) == "3F2A9C1B8E7D6C5B4A3928170615F4E3D2C1B0A9", "thumbprint from translated netsh");
    Check(CertificateCoverage.ThumbprintFromNetsh("The system cannot find the file specified.") is null, "no binding: null");
    var machine = new MachineAddresses(new[] { "ULTRA" }, Array.Empty<string>(), new[] { "192.168.68.70" });
    var (dns, ips) = CertificateCoverage.NamesForReissue(new[] { "ULTRA", "localhost", "192.168.68.63" }, "wms.home.lan", machine);
    Check(dns[0] == "wms.home.lan" && dns.Contains("ULTRA") && dns.Contains("localhost"), "reissue: new name first, old names kept");
    Check(!ips.Contains("192.168.68.63") && ips.Contains("192.168.68.70"), "reissue: stale IP dropped, current IP added");
}

// ---- .NET release metadata (Hosting Bundle download, Install Wizard 0.9.0) ----
{
    // Trimmed from Microsoft's real 8.0 releases.json (2026-10-25): same keys, same nesting.
    string hash33 = "0da4a03349a86a2e028b26f2d0ee705f556e59bf4821fa9432ef9a7b6608e0fcce225250829c92d58e14e57da0758cf564b4205d4f7c69a6079658e6ee0dea1e";
    string meta = """
        {
          "channel-version": "8.0", "latest-release": "8.0.33", "latest-release-date": "2026-10-25", "latest-release-security": true,
          "support-phase": "maintenance", "release-type": "lts", "eol-date": "2026-11-10",
          "releases": [
            { "release-date": "2026-10-25", "release-version": "8.0.33", "security": true,
              "aspnetcore-runtime": { "version": "8.0.33", "files": [
                { "name": "aspnetcore-runtime-win-x64.exe", "rid": "win-x64", "url": "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/8.0.33/aspnetcore-runtime-8.0.33-win-x64.exe", "hash": "aa" },
                { "name": "dotnet-hosting-win.exe", "rid": "", "url": "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/8.0.33/dotnet-hosting-8.0.33-win.exe", "hash": "HASH33", "akams": "https://aka.ms/dotnetcore-8-0-windowshosting" } ] } },
            { "release-date": "2026-09-09", "release-version": "8.0.32", "security": false,
              "aspnetcore-runtime": { "version": "8.0.32", "files": [
                { "name": "dotnet-hosting-win.exe", "rid": "", "url": "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/8.0.32/dotnet-hosting-8.0.32-win.exe", "hash": "HASH33" } ] } }
          ]
        }
        """.Replace("HASH33", hash33);
    var hb = DotNetReleaseMetadata.LatestHostingBundle(meta, 8);
    Check(hb.Version == "8.0.33" && hb.FileName == "dotnet-hosting-8.0.33-win.exe", "latest Hosting Bundle picked by latest-release, not list order luck");
    Check(hb.Sha512 == hash33 && hb.Security && hb.ReleaseDate == new DateOnly(2026, 10, 25) && hb.EndOfLife == new DateOnly(2026, 11, 10), "hash, security flag, dates read");
    Check(DotNetReleaseMetadata.InstallerPattern(8) == "dotnet-hosting-8.*-win.exe" &&
          System.Text.RegularExpressions.Regex.IsMatch(hb.FileName, "^dotnet-hosting-8\\..*-win\\.exe$"), "downloaded name matches the pattern the wizard looks for");
    Check(DotNetReleaseMetadata.MetadataUrl(8).ToString() == "https://builds.dotnet.microsoft.com/dotnet/release-metadata/8.0/releases.json", "metadata from Microsoft's official address");

    bool Refused(string json, int major = 8)
    {
        try { DotNetReleaseMetadata.LatestHostingBundle(json, major); return false; } catch (InvalidDataException) { return true; }
    }
    Check(Refused(meta, 6), "8.0 metadata refused when 6.0 was asked for");
    Check(Refused(meta.Replace("https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/8.0.33/dotnet-hosting", "http://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/8.0.33/dotnet-hosting")), "plain http download refused");
    Check(Refused(meta.Replace("https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/8.0.33/dotnet-hosting", "https://evil.example.com/dotnet-hosting")), "non-Microsoft host refused");
    Check(Refused(meta.Replace("https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/8.0.33/dotnet-hosting", "https://builds.dotnet.microsoft.com.evil.example/dotnet-hosting")), "look-alike host refused");
    Check(Refused(meta.Replace("8.0.33-win.exe\", \"hash\": \"" + hash33, "8.0.33-win.exe\", \"hash\": \"abc")), "a hash that isn't SHA-512 refused");
    Check(Refused(meta.Replace("dotnet-hosting-8.0.33-win.exe", "evil.exe")), "unexpected file name refused");
    Check(Refused(meta.Replace("dotnet-hosting-8.0.33-win.exe", "..%2Fdotnet-hosting-8.0.33-win.exe")), "a file name with a path in it refused");
    Check(Refused(meta.Replace("\"latest-release\": \"8.0.33\"", "\"latest-release\": \"8.0.99\"")), "latest release missing from the list: refused, not an older one");
    Check(Refused("not json") && Refused("[]"), "garbage refused");

    Check(DotNetReleaseMetadata.IsTrustedDownload(new Uri("https://download.visualstudio.microsoft.com/download/pr/x/dotnet-hosting-8.0.1-win.exe")), "older releases' host trusted");
    Check(!DotNetReleaseMetadata.IsTrustedDownload(new Uri("https://builds.dotnet.microsoft.com:8443/x.exe")), "non-default port refused");
    Check(!DotNetReleaseMetadata.IsTrustedDownload(new Uri("https://user@builds.dotnet.microsoft.com/x.exe")), "user info refused");

    byte[] digest = Convert.FromHexString(hash33);
    Check(DotNetReleaseMetadata.HashMatches(digest, hash33) && DotNetReleaseMetadata.HashMatches(digest, hash33.ToUpperInvariant()), "hash compare, any case");
    digest[0] ^= 1;
    Check(!DotNetReleaseMetadata.HashMatches(digest, hash33) && !DotNetReleaseMetadata.HashMatches(digest, "zz"), "one changed bit, or a bad hex string: no match");

    Check(DotNetReleaseMetadata.IsMicrosoftSigner("CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US"), "Microsoft's code signing subject accepted");
    Check(!DotNetReleaseMetadata.IsMicrosoftSigner("CN=Microsoft Corporation Fake, O=Evil Ltd, C=US"), "look-alike signer refused");
    Check(!DotNetReleaseMetadata.IsMicrosoftSigner("CN=Microsoft Corporation, O=Someone Else") && !DotNetReleaseMetadata.IsMicrosoftSigner(null), "CN alone isn't enough; no signer refused");

    Check(DotNetReleaseMetadata.Describe(hb, new DateOnly(2026, 11, 5)).Contains("support for .NET 8 ends 2026-11-10"), "end of support close: said");
    Check(DotNetReleaseMetadata.Describe(hb, new DateOnly(2026, 12, 1)).Contains("ended support for .NET 8"), "end of support passed: said");
    Check(!DotNetReleaseMetadata.Describe(hb, new DateOnly(2025, 1, 1)).Contains("Note"), "end of support far off: not mentioned");

    // Optional: the real file, e.g. dotnet run -- /path/to/releases.json
    string? real = args.FirstOrDefault(a => a.EndsWith("releases.json", StringComparison.OrdinalIgnoreCase) && File.Exists(a));
    if (real is not null)
    {
        var r = DotNetReleaseMetadata.LatestHostingBundle(File.ReadAllText(real), 8);
        Console.WriteLine($"  real metadata: {r.FileName}, {r.Url.Host}, released {r.ReleaseDate}");
        Check(r.FileName.StartsWith("dotnet-hosting-8.") && r.Sha512.Length == 128, "Microsoft's real releases.json parses");
    }
}

// ---- Custodian token (shared by the Install Wizard and the Custodian token tool) ----
{
    string fakeToken = Convert.ToBase64String(Enumerable.Range(0, 192).Select(i => (byte)(i * 7)).ToArray());
    string fakeKey = Convert.ToBase64String(Enumerable.Range(0, 16).Select(i => (byte)(i + 1)).ToArray());
    string md = $"# Custodian\r\n\r\n```sql\r\nUPDATE SystemSettings SET Value = '{fakeToken}', EncryptionKey = '{fakeKey}', Version = 7 WHERE [Key] = 'Token' AND Application = 'Granite.Custodian'\r\n```\r\n";
    Check(MarkdownSql.ExtractSqlBlocks(md).Count == 1, "CRLF markdown: sql block found");
    Check(CustodianToken.Parse(md, "t").Version == 7, "token parses from Core");
    Check(CustodianToken.OtherSettingKeys(md).Count == 0, "token-only file: nothing else to report");
    string mdRepo = md + "\n```sql\nUPDATE SystemSettings SET Value = 'abc' WHERE [Key] = N'Repo_id' AND Application = 'Granite.Custodian'\n```\n";
    Check(CustodianToken.OtherSettingKeys(mdRepo).SequenceEqual(new[] { "Repo_id" }), "a Repo_id change is named, not silently skipped");
    Check(CustodianToken.Parse(mdRepo, "t").Token == fakeToken, "the token is still read when other settings are in the file");
    Check(!CustodianToken.ReadSql.Contains("SELECT [Value]") && !CustodianToken.ReadSql.Contains("[EncryptionKey]") && CustodianToken.ReadSql.Contains("HasValue"), "status query never reads the token or key back");
    Check(CustodianToken.ToolAuditUser != CustodianToken.AuditUser, "the tool and the wizard sign the row differently");

    // Custodian's connection string, read the way ASP.NET Core does (V7's Custodian uses Server=/Database= keywords).
    byte[] Json(string text) => System.Text.Encoding.UTF8.GetBytes(text);
    string v7 = "﻿{\n  // comment\n  \"connectionStrings\": { \"Connection\": \"Server=EAIR-SQL-01;Database=GraniteDatabase;User Id=Granite;Password=p;w'd\\\"x;\", },\n  \"Other\": 1\n}";
    Check(Granite.Toolkit.Core.Json.AppSettingsReader.ConnectionString(Json(v7), "CONNECTION") == "Server=EAIR-SQL-01;Database=GraniteDatabase;User Id=Granite;Password=p;w'd\"x;", "connection string read: BOM, comments, trailing comma, any case");
    Check(Granite.Toolkit.Core.Json.AppSettingsReader.ConnectionString(Json("{\"ConnectionStrings\":{\"CONNECTION\":\"\"}}"), "CONNECTION") is null, "empty connection string: null");
    Check(Granite.Toolkit.Core.Json.AppSettingsReader.ConnectionString(Json("{\"ConnectionStrings\":{}}"), "CONNECTION") is null, "missing: null");
    Check(Granite.Toolkit.Core.Json.AppSettingsReader.ConnectionString(Json("not json"), "CONNECTION") is null, "broken file: null, no throw");
}

// ---- App pool account (Install Wizard 0.10.0) ----
{
    Check(IisCommands.AddAppPool("P").Last() == "/processModel.identityType:ApplicationPoolIdentity" && IisCommands.AddAppPool("P").Length == 7,
        "no account: ApplicationPoolIdentity, as before, and no user or password switch");
    var add = IisCommands.AddAppPool("Granite Business API", @"ACME\svc granite", "p w;\"d");
    Check(add.Contains("/processModel.identityType:SpecificUser") && add.Contains(@"/processModel.userName:ACME\svc granite") && add.Contains("/processModel.password:p w;\"d"),
        "account: SpecificUser, name and password each one whole argument");
    Check(add.Contains("/managedRuntimeVersion:") && add.Contains("/startMode:AlwaysRunning") && add[2] == "/name:Granite Business API", "account: the other pool settings are unchanged");
    var set = IisCommands.ConfigureAppPool("P", @"ACME\gmsa$", "");
    Check(set[0] == "set" && set.Contains(@"/processModel.userName:ACME\gmsa$") && set.Last() == "/processModel.password:", "managed service account: empty password switch clears any older one");
    Check(IisCommands.ConfigureAppPool("P", "  ").Last().EndsWith("ApplicationPoolIdentity"), "blank account counts as none");
    var red = IisCommands.Redact(add);
    Check(!string.Join(" ", red).Contains("p w") && red.Contains("/processModel.password:********") && red.Length == add.Length, "Redact hides the password for the log and keeps everything else");
    Check(IisCommands.Redact(set).SequenceEqual(set), "Redact leaves an empty password switch alone");
    Check(IisCommands.GrantFolderModify(@"C:\G\X", "Pool")[2] == @"IIS AppPool\Pool:(OI)(CI)M", "icacls: pool identity when there is no account");
    Check(IisCommands.GrantFolderModify(@"C:\G\X", "Pool", @"ACME\svc")[2] == @"ACME\svc:(OI)(CI)M", "icacls: the account when there is one");
    Check(IisCommands.AddToIisUsers(@"ACME\svc").SequenceEqual(new[] { "localgroup", "IIS_IUSRS", @"ACME\svc", "/add" }), "net localgroup IIS_IUSRS /add");

    Check(AppPoolAccount.Normalize(@" .\granite ", "SRV01") == @"SRV01\granite", @".\user becomes MACHINE\user");
    Check(AppPoolAccount.Normalize(@"ACME\svc", "SRV01") == @"ACME\svc" && AppPoolAccount.Normalize("svc@acme.local", "SRV01") == "svc@acme.local", @"DOMAIN\user and user@domain kept");
    Check(AppPoolAccount.UserPart(@"ACME\svc") == "svc" && AppPoolAccount.DomainPart(@"ACME\svc") == "ACME" && AppPoolAccount.DomainPart("svc@acme.local") is null, "user and domain parts");
    Check(AppPoolAccount.IsManagedServiceAccount(@"ACME\gmsa$") && !AppPoolAccount.IsManagedServiceAccount(@"ACME\svc") && !AppPoolAccount.IsManagedServiceAccount("gmsa$"), "managed service account: DOMAIN\\name$ only");
    Check(AppPoolAccount.Problems(false, "", "").Count == 0, "option off: nothing to check");
    Check(AppPoolAccount.Problems(true, " ", "x").Count == 1, "option on, no account: refused");
    Check(AppPoolAccount.Problems(true, "svc", "x").Single().Contains(@"DOMAIN\svc"), "bare name refused (local or domain is never guessed)");
    Check(AppPoolAccount.Problems(true, @"ACME\svc", "").Single().Contains("password"), "ordinary account needs a password");
    Check(AppPoolAccount.Problems(true, @"ACME\svc", "x").Count == 0 && AppPoolAccount.Problems(true, @".\svc", "x").Count == 0 && AppPoolAccount.Problems(true, "svc@acme.local", "x").Count == 0, "the three accepted forms");
    Check(AppPoolAccount.Problems(true, @"ACME\gmsa$", "").Count == 0, "managed service account needs no password");
    Check(AppPoolAccount.Problems(true, @"ACME\", "x").Count == 1 && AppPoolAccount.Problems(true, @"\svc", "x").Count == 1 && AppPoolAccount.Problems(true, @"A\B\c", "x").Count == 1, "malformed names refused");
    Check(AppPoolAccount.Problems(true, @"ACME\sv:c", "x").Count == 1 && AppPoolAccount.Problems(true, "ACME\\sv\"c", "x").Count == 1, "characters Windows doesn't allow refused");
}

// ---- Remove install: what belongs to an install, and what never does (toolkit 0.5.0) ----
{
    const string root = @"C:\Program Files\GraniteWMS";
    var protectedFolders = new[] { @"C:\Windows", @"C:\Program Files", @"C:\ProgramData", @"C:\inetpub", @"C:\inetpub\wwwroot", @"C:\Users" };
    IisSite S(string name, int id, params int[] ports) => new(name, id, ports.Select(p => new IisBinding("https", "*", p, "")).ToList());
    var rmSites = new[] { S("Default Web Site", 1, 443), S("Granite WebDesktop", 2, 40099), S("Granite Business API", 3, 40081), S("Granite Scheduler", 4, 40093), S("Other App", 5, 40081), S("Granite WebDesktop V7", 6, 40199) };
    var rmApps = new[]
    {
        new IisApp("Default Web Site/", "Default Web Site", "DefaultAppPool", "/"),
        new IisApp("Granite WebDesktop/", "Granite WebDesktop", "Granite WebDesktop", "/"),
        new IisApp("Granite Business API/", "Granite Business API", "Granite Business API", "/"),
        new IisApp("Granite Scheduler/", "Granite Scheduler", "SharedPool", "/"),
        new IisApp("Other App/", "Other App", "SharedPool", "/"),
        new IisApp("Granite WebDesktop V7/", "Granite WebDesktop V7", "Granite WebDesktop V7", "/")
    };
    var rmVdirs = new[]
    {
        new IisVdir("Default Web Site/", "/", @"%SystemDrive%\inetpub\wwwroot"),
        new IisVdir("Granite WebDesktop/", "/", root + @"\GraniteWebdesktop"),
        new IisVdir("Granite Business API/", "/", @"c:\program files\granitewms\GraniteBusinessAPI\"),
        new IisVdir("Granite Scheduler/", "/", root + @"\GraniteScheduler"),
        new IisVdir("Other App/", "/", @"D:\Apps\Other"),
        new IisVdir("Granite WebDesktop V7/", "/", @"C:\Program Files\GraniteWMSVersion7\GraniteWebdesktop")
    };
    var rmServices = new[]
    {
        new ServiceOnServer("granite-elasticsearch-x64", "\"" + root + @"\GraniteTelemetry\elasticsearch\bin\elasticsearch-service-x64.exe"" //RS//granite-elasticsearch-x64"),
        new ServiceOnServer("granite-jaeger-ui", @"C:\Tools\nssm.exe " + root + @"\GraniteTelemetry\Jaeger\jaeger-query.exe"),
        new ServiceOnServer("granite-jaeger-collector", root + @"\GraniteTelemetry\nssm\nssm.exe"),
        new ServiceOnServer("Spooler", @"C:\Windows\System32\spoolsv.exe"),
        new ServiceOnServer("OtherGranite", @"C:\Program Files\GraniteWMSVersion7\GraniteTelemetry\x.exe")
    };
    string Expand(string p) => p.Replace("%SystemDrive%", "C:");

    var plan = RemovalPlan.Build(root, rmSites, rmApps, rmVdirs, rmServices, hasInstallProfile: true, protectedFolders, Expand);
    Check(plan.CanRun && plan.InstalledByWizard, "wizard install: can be removed");
    Check(plan.Sites.Select(s => s.SiteName).SequenceEqual(new[] { "Granite WebDesktop", "Granite Business API", "Granite Scheduler" }),
        "sites in the folder are found by path, any case, trailing slash or not, Scheduler included; the V7 install next door and other sites are not");
    Check(plan.Sites[0].AppPools.SequenceEqual(new[] { "Granite WebDesktop" }) && plan.Sites[0].SharedPools.Count == 0, "a site's own app pool goes with it");
    Check(plan.Sites[2].AppPools.Count == 0 && plan.Sites[2].SharedPools.SequenceEqual(new[] { "SharedPool" }) && plan.LeftAlone.Any(l => l.Contains("SharedPool")),
        "an app pool another site also uses stays, and the plan says so");
    Check(plan.SharedPorts.SequenceEqual(new[] { 40081 }) && plan.Ports.SequenceEqual(new[] { 40093, 40099 }) && plan.LeftAlone.Any(l => l.Contains("40081")),
        "a port another site also listens on keeps its HTTPS binding and firewall rule");
    Check(plan.Services.SequenceEqual(new[] { "granite-jaeger-collector", "granite-jaeger-ui", "granite-elasticsearch-x64" }),
        "services started from the folder (directly or through NSSM), Elasticsearch last; other services are not touched");
    Check(plan.Folders.SequenceEqual(new[] { root }), "wizard install: the whole install folder");
    Check(plan.LeftAlone.Any(l => l.Contains("database")) && plan.LeftAlone.Any(l => l.Contains("certificate")), "database and certificate are always listed as left alone");
    var described = plan.Describe(deleteFolders: false, ".bak-x");
    Check(described.Any(l => l.Contains("FOLDERS RENAMED")) && plan.Describe(true, "").Any(l => l.Contains("DELETED (permanently)")), "the description says rename or delete");
    Check(RemovalPlan.CandidateFirewallRules(new[] { 40099 }).Contains("Granite WMS - Web Desktop (40099)") && RemovalPlan.CandidateFirewallRules(new[] { 40099 }).Count == RemovalPlan.FirewallRuleTitles.Count,
        "firewall rules are looked for by the wizard's own rule names only");

    var byHand = RemovalPlan.Build(root, rmSites, rmApps, rmVdirs, rmServices, hasInstallProfile: false, protectedFolders, Expand);
    Check(byHand.CanRun && !byHand.InstalledByWizard && byHand.Folders.Count == 3 && byHand.Folders.All(f => f.Length > root.Length) && byHand.LeftAlone.Any(l => l.Contains("wasn't made by the Install Wizard")),
        "install not made by the wizard: only the sites' own folders, and it is marked as such");
    Check(byHand.Describe(false, "x")[0].Contains("NOT installed by the Install Wizard"), "the description marks a hand-built install");

    var flat = RemovalPlan.Build(@"C:\Granite", new[] { S("G", 1, 40099) }, new[] { new IisApp("G/", "G", "G", "/") }, new[] { new IisVdir("G/", "/", @"C:\Granite") },
        Array.Empty<ServiceOnServer>(), hasInstallProfile: false, protectedFolders);
    Check(!flat.CanRun && flat.Problems.Single().Contains("by hand"), "hand-built site whose folder is the install folder itself: refused");

    var reaching = rmVdirs.Append(new IisVdir("Other App/reports", "/", root + @"\Reports")).ToArray();
    var blocked = RemovalPlan.Build(root, rmSites, rmApps, reaching, rmServices, true, protectedFolders, Expand);
    Check(!blocked.CanRun && blocked.Problems.Single().Contains("Other App"), "another site with a virtual directory inside the folder: refused, naming it");

    Check(!RemovalPlan.Build(@"C:\Empty\Folder", rmSites, rmApps, rmVdirs, rmServices, true, protectedFolders, Expand).CanRun, "a folder nothing runs from: nothing to remove");
    foreach (string unsafeRoot in new[] { "", @"C:\", "C:", @"C:\Windows", @"c:\program files\", @"C:\inetpub\wwwroot", @"\\server\share\Granite", @"C:\Users" })
        Check(RemovalPlan.UnsafeRootReason(unsafeRoot, protectedFolders) is not null, $"never an install folder: \"{unsafeRoot}\"");
    Check(RemovalPlan.UnsafeRootReason(root, protectedFolders) is null && RemovalPlan.UnsafeRootReason(@"D:\Granite", protectedFolders) is null, "ordinary install folders are fine");
    var wwwroot = RemovalPlan.Build(@"C:\inetpub\wwwroot", rmSites, rmApps, rmVdirs, rmServices, true, protectedFolders, Expand);
    Check(!wwwroot.CanRun && wwwroot.Sites.Count == 0 && wwwroot.Folders.Count == 0, "a protected folder gives an empty plan that can't run");

    Check(RemovalPlan.IsUnder(@"C:\A\B", @"c:\a") && RemovalPlan.IsUnder(@"C:\A", @"C:\A\") && !RemovalPlan.IsUnder(@"C:\AB", @"C:\A") && !RemovalPlan.IsUnder(@"C:\", @"C:\A"), "IsUnder: whole folder names only");
    Check(!RemovalPlan.StartsFrom(@"C:\Program Files\GraniteWMSVersion7\x.exe", root) && RemovalPlan.StartsFrom("\"" + root + @"\x.exe"" -a", root), "StartsFrom: a longer folder name with the same start doesn't match");
    Check(RemovalPlan.SiteOf("Granite WebDesktop/") == "Granite WebDesktop" && RemovalPlan.SiteOf("A/b/c") == "A", "site name from appcmd's app name");

    var profileLines = RemovalPlan.DescribeProfile("{\"SqlServer\":\"SRV\\\\SQL\",\"DatabaseName\":\"GraniteLive\",\"AppLogin\":\"Granite\",\"UseAppPoolAccount\":true,\"AppPoolUser\":\"ACME\\\\svc\"}");
    Check(profileLines.Count == 2 && profileLines[0].Contains("GraniteLive") && profileLines[0].Contains(@"SRV\SQL") && profileLines[1].Contains(@"ACME\svc"), "profile: names the database and account that stay");
    Check(RemovalPlan.DescribeProfile("{\"DatabaseName\":\"G\",\"AppLogin\":\"Granite\"}").Any(l => l.Contains("SQL login Granite")), "profile: SQL login named when no account is used");
    Check(RemovalPlan.DescribeProfile("not json").Count == 0 && RemovalPlan.DescribeProfile(null).Count == 0, "unreadable profile: nothing said, no throw");
}

// ---- Remove install: "also drop its database" (Remove Install 0.2.0) ----
{
    const string pc = "ULTRA";
    var sqlTarget = DatabaseTargets.Parse("Data Source=ULTRA\\SQL2025;Initial Catalog=GraniteNew;Persist Security Info=True;User ID=Granite;Password=\"p;w=d\";TrustServerCertificate=True;");
    Check(sqlTarget is { Server: @"ULTRA\SQL2025", Database: "GraniteNew", SqlLogin: "Granite", WindowsAuth: false }, "SQL login connection string: server, database and login read, a quoted password with ; and = doesn't confuse it");
    var winTarget = DatabaseTargets.Parse("Server=.\\SQL2025;Database=GraniteNew;Integrated Security=True;TrustServerCertificate=True;");
    Check(winTarget is { Database: "GraniteNew", SqlLogin: null, WindowsAuth: true }, "Windows authentication connection string: no login");
    Check(DatabaseTargets.Parse("Integrated Security=SSPI;Initial Catalog=G;Data Source=S;User ID=ignored")!.WindowsAuth, "SSPI counts as Windows authentication even with a stray user");
    Check(DatabaseTargets.Parse("Data Source=S;") is null && DatabaseTargets.Parse(null) is null && DatabaseTargets.Parse("nonsense") is null, "no server or no database: no target");
    Check(DatabaseTargets.Split("A = 1 ; b='x;''y' ;C=\"q\"\"r\"").SequenceEqual(new[] { ("a", "1"), ("b", "x;'y"), ("c", "q\"r") }), "connection string split: keys lower-cased, quotes and doubled quotes honoured");

    Check(DatabaseTargets.NormalizeServer(@".\SQL2025", pc) == @"ultra\sql2025" && DatabaseTargets.NormalizeServer(@"(local)\SQL2025", pc) == @"ultra\sql2025"
          && DatabaseTargets.NormalizeServer(@"tcp:Ultra.acme.local\sql2025", pc) == @"ultra\sql2025" && DatabaseTargets.NormalizeServer("localhost, 1433", pc) == "ultra,1433",
        "server names: local spellings all become the machine's name");
    Check(DatabaseTargets.Same(sqlTarget!, winTarget!, pc), @"ULTRA\SQL2025 and .\SQL2025 are the same database on ULTRA");
    Check(!DatabaseTargets.Same(sqlTarget!, new DatabaseTarget(@"OTHER\SQL2025", "GraniteNew", null), pc) && !DatabaseTargets.Same(sqlTarget!, new DatabaseTarget(@"ULTRA\SQL2025", "GraniteLive", null), pc),
        "another server or another database is not the same");

    var resolved = DatabaseTargets.Resolve(new[] { "Server=.\\SQL2025;Database=GraniteNew;Integrated Security=True", null, "Data Source=ULTRA\\SQL2025;Initial Catalog=granitenew;User ID=Granite;Password=x" }, pc);
    Check(resolved.Problem is null && resolved.Target is { Database: "granitenew", SqlLogin: "Granite" }, "apps that agree: one target, and the SQL login is picked up from the app that names it");
    Check(DatabaseTargets.Resolve(new string?[] { null, "junk" }, pc).Target is null, "no readable connection string: no target, with a reason");
    var split = DatabaseTargets.Resolve(new[] { "Server=S;Database=A;User ID=u;Password=p", "Server=S;Database=B;User ID=u;Password=p" }, pc);
    Check(split.Target is null && split.Problem!.Contains("different databases"), "apps pointing at different databases: refused, never guessed");
    Check(DatabaseTargets.Resolve(new[] { "Server=S;Database=master;Integrated Security=True" }, pc).Target is null && DatabaseTargets.IsSystemDatabase(" MSDB "), "system databases are never a target");

    var others = new (string, DatabaseTarget?)[] { (@"C:\A", null), (@"C:\Program Files\GraniteWMS", new DatabaseTarget(@"(local)\SQL2025", "GRANITENEW", "Granite")) };
    Check(DatabaseTargets.SharedWith(sqlTarget!, others, pc) == @"C:\Program Files\GraniteWMS", "a database another install also uses is found, and named");
    Check(DatabaseTargets.SharedWith(sqlTarget!, new (string, DatabaseTarget?)[] { (@"C:\A", new DatabaseTarget(@"ULTRA\SQL2025", "Other", null)) }, pc) is null, "an install on another database doesn't count");

    var none = Array.Empty<string>();
    Check(DatabaseTargets.LoginKeptReason("Granite", exists: true, isSqlLogin: true, hasServerRole: false, none) is null, "an ordinary SQL login nothing else uses may be dropped");
    Check(DatabaseTargets.LoginKeptReason("Granite", true, true, false, new[] { "GraniteLive" })!.Contains("GraniteLive"), "a login used in another database stays, naming it");
    Check(DatabaseTargets.LoginKeptReason("Granite", true, true, true, none) is not null && DatabaseTargets.LoginKeptReason("SA", true, true, false, none) is not null, "a login with a server role, and sa, stay");
    Check(DatabaseTargets.LoginKeptReason(@"ACME\svc", true, false, false, none) is not null && DatabaseTargets.LoginKeptReason(null, false, false, false, none) is not null && DatabaseTargets.LoginKeptReason("Gone", false, true, false, none) is not null,
        "Windows logins, Windows authentication and a login that isn't there: nothing is dropped");

    string backupName = DatabaseTargets.BackupFileName("Granite New;DROP", "20261116-140000");
    Check(backupName == "Granite_New_DROP-before-removal-20261116-140000.bak", "backup file name: only safe characters");
    Check(DatabaseTargets.BackupFileName(new string('x', 200), "20261116-140000").Length < 100, "backup file name stays short enough for QUOTENAME");
}

Console.WriteLine($"{passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
