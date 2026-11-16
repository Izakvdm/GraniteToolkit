using System.Text.Json.Nodes;
using GraniteInstallWizard.Core;
using GraniteInstallWizard.Models;
using SqlClientBuilder = Microsoft.Data.SqlClient.SqlConnectionStringBuilder;

// Usage:  dotnet run -c Release -- "C:\Users\izakm\Documents\Granite WMS\Granite V6.0"
//         dotnet run -c Release -- "C:\Users\izakm\Documents\Granite WMS\Granite V7.0.zip"
// The release only needs the four apps' appsettings.json,
// GraniteDatabase\GraniteDatabase\GraniteDatabase_Create.sql and the
// Hotfix folder for every check to run; a full release works too. A zip,
// or a V7-style folder whose apps are inner zips, is unpacked first with
// the wizard's own ReleaseSource, so that path is tested for real too.
string releaseArg = args.Length > 0 ? args[0] : @"C:\Users\izakm\Documents\Granite WMS\Granite V6.0";
string harnessExtract = Path.Combine(Path.GetTempPath(), "gw-harness-releases");
string release;
string releaseKind;
if (ReleaseSource.IsZip(releaseArg))
{
    release = ReleaseSource.ExtractZip(releaseArg, harnessExtract, null, CancellationToken.None);
    releaseKind = "zip, unpacked with ReleaseSource.ExtractZip";
}
else if (!Directory.Exists(releaseArg)) { Console.WriteLine($"Release folder not found: {releaseArg}"); return 2; }
else if (ReleaseSource.FindReleaseRoot(releaseArg) is string plain)
{
    release = plain;
    releaseKind = "folder";
}
else if (ReleaseSource.FindPackedReleaseRoot(releaseArg) is string packedRoot)
{
    release = ReleaseSource.PreparePackedFolder(packedRoot, harnessExtract, null, CancellationToken.None);
    releaseKind = "folder of inner zips, unpacked with ReleaseSource.PreparePackedFolder";
}
else
{
    release = releaseArg; // a trimmed copy (appsettings, create script, Hotfix) is enough for the checks
    releaseKind = "folder, partial release";
}
Console.WriteLine($"Release: {release} ({releaseKind})");
Console.WriteLine();

int failures = 0, passes = 0;
void Check(bool condition, string description)
{
    if (condition) { passes++; Console.WriteLine($"  [PASS] {description}"); }
    else { failures++; Console.WriteLine($"  [FAIL] {description}"); }
}
string P(params string[] parts) => ReleaseLayout.Resolve(release, parts);

var vars = new Dictionary<string, string> { ["DatabaseName"] = "GraniteTest1", ["DefaultFilePrefix"] = "GraniteTest1" };

Console.WriteLine("=== 1. GraniteDatabase_Create.sql, parsed for real ===");
string createRaw = File.ReadAllText(P("GraniteDatabase", "GraniteDatabase", "GraniteDatabase_Create.sql"));
var create = GraniteSqlScriptParser.Parse(createRaw, vars);
Console.WriteLine($"  {create.Batches.Count} batches, line endings: {(createRaw.Contains("\r\n") ? "CRLF" : "LF")}");
Check(create.Batches.Count > 500, $"splits into hundreds of batches ({create.Batches.Count})");
Check(create.UnresolvedVariables.Count == 0, "no unresolved $(...) variables");
Check(create.Batches.Count(b => b.Text.Contains("CREATE DATABASE [GraniteTest1]")) == 1, "CREATE DATABASE uses the caller's DatabaseName");
Check(create.Batches.All(b => !b.Text.Contains("$(DatabaseName)")), "no $(DatabaseName) token survives into any batch");
Check(create.Variables["DatabaseName"] == "GraniteTest1", "caller's DatabaseName wins over any :setvar");
Check(create.Variables["__IsSqlCmdEnabled"] == "True", ":setvar __IsSqlCmdEnabled \"True\" honoured (quotes stripped)");
Check(create.Variables["DefaultDataPath"] == string.Empty, ":setvar DefaultDataPath \"\" gives an empty value");
Check(create.Batches.Count(b => b.Text.Contains("N'True' NOT LIKE N'True'")) == 1, "the SQLCMD-mode guard batch resolves to 'True' NOT LIKE 'True' (so NOEXEC is never switched on)");
Check(create.Batches.All(b => !System.Text.RegularExpressions.Regex.IsMatch(GraniteSqlScriptParser.StripCommentsPreservingLayout(b.Text), @"(?im)^\s*:(setvar|on\s+error|r)\b")), "no SQLCMD directive left in any batch");
Check(create.Batches.All(b => !System.Text.RegularExpressions.Regex.IsMatch(GraniteSqlScriptParser.StripCommentsPreservingLayout(b.Text), @"(?im)^\s*GO\s*$")), "no GO separator left inside any batch");
Check(create.Batches.Any(b => b.Text.Contains("--") || b.Text.Contains("/*")), "comments are kept in executed text (object definitions keep them)");
Check(create.Batches.All(b => b.StartLine >= 1 && b.StartLine <= createRaw.Split('\n').Length), "every batch has a valid start line");
int useBatches = create.Batches.Count(b => b.Text.TrimStart().StartsWith("USE [GraniteTest1]", StringComparison.OrdinalIgnoreCase));
Check(useBatches >= 1, $"USE [GraniteTest1] present ({useBatches}x) so later batches run in the new database");
string lf = createRaw.Replace("\r\n", "\n");
var createLf = GraniteSqlScriptParser.Parse(lf, vars);
Check(createLf.Batches.Count == create.Batches.Count, "same batch count whether the file is CRLF or LF");

Console.WriteLine();
Console.WriteLine("=== 2. Hotfix database scripts ===");
string clrPath = P("Hotfix", "Database", "SQLCLR_Install.sql");
if (File.Exists(clrPath))
{
    string clrRaw = File.ReadAllText(clrPath); // UTF-16 with BOM on disk
    var clr = GraniteSqlScriptParser.Parse(GraniteSqlScriptParser.ToCreateOrAlter(clrRaw), vars);
    Console.WriteLine($"  SQLCLR_Install.sql: {clr.Batches.Count} batches");
    Check(clr.Batches.Count > 50, "SQLCLR_Install.sql (UTF-16) decodes and splits");
    Check(clr.UnresolvedVariables.Count == 0, "SQLCLR_Install.sql has no unresolved variables");
    Check(clr.Batches.Any(b => b.Text.Contains("USE [GraniteTest1]")), "SQLCLR_Install.sql switches to the Granite database");
}
else Console.WriteLine("  (SQLCLR_Install.sql not present, skipped)");

string viewPath = P("Hotfix", "Database", "dbo.API_QueryDocumentProgress.sql");
if (File.Exists(viewPath))
{
    string converted = GraniteSqlScriptParser.ToCreateOrAlter(File.ReadAllText(viewPath));
    Check(converted.Contains("CREATE OR ALTER VIEW [dbo].[API_QueryDocumentProgress]"), "hotfix view rewritten as CREATE OR ALTER");
    Check(!GraniteSqlScriptParser.ToCreateOrAlter(converted).Contains("OR ALTER OR ALTER"), "rewriting twice does nothing more");
}
string mdPath = P("Hotfix", "Custodian.md");
if (File.Exists(mdPath))
{
    var blocks = GraniteSqlScriptParser.ExtractMarkdownSqlBlocks(File.ReadAllText(mdPath));
    Check(blocks.Count == 1 && blocks[0].Contains("UPDATE SystemSettings"), "Custodian.md yields its one UPDATE SystemSettings block");
    Check(GraniteSqlScriptParser.Parse(blocks[0], vars).Batches.Count == 1, "that block is one batch");
}

Console.WriteLine();
Console.WriteLine("=== 3. Parser edge cases (synthetic) ===");
var p1 = GraniteSqlScriptParser.Parse("SELECT 1\nGO\n/*\nGO\nCREATE LOGIN x WITH PASSWORD='p'\nGO\n*/\nSELECT 2\n-- GO\nGO\n");
Check(p1.Batches.Count == 2, $"GO inside a block comment or line comment is not a separator ({p1.Batches.Count} batches)");
Check(!p1.Batches.Any(b => b.Text.Trim().StartsWith("CREATE LOGIN")), "commented-out CREATE LOGIN never becomes its own batch");
var p2 = GraniteSqlScriptParser.Parse("--:setvar DatabaseName \"Wrong\"\n:setvar Other \"x\"\nSELECT '$(Other)', '$(Missing)'\nGO 3\n");
Check(p2.Batches.Count == 1 && p2.Batches[0].Text.Contains("'x'"), "commented :setvar ignored, real :setvar applied, GO n accepted");
Check(p2.UnresolvedVariables.SequenceEqual(new[] { "Missing" }), "unknown $(Missing) reported as unresolved");
bool threw = false;
try { GraniteSqlScriptParser.Parse(":r other.sql\nGO\n"); } catch (NotSupportedException) { threw = true; }
Check(threw, ":r include is refused rather than silently skipped");
Check(!GraniteSqlScriptParser.ToCreateOrAlter("-- CREATE VIEW x\nSELECT 1").Contains("OR ALTER"), "CREATE VIEW inside a comment is not rewritten");
Check(GraniteSqlScriptParser.ToCreateOrAlter("create procedure dbo.p as select 1").StartsWith("create OR ALTER procedure"), "lower-case create procedure rewritten");

Console.WriteLine();
Console.WriteLine("=== 4. appsettings.json rewrite, against the real shipped files ===");
var ctx = new InstallContext
{
    ReleaseFolder = release,
    SqlServer = @"SRV01\SQL2022",
    DatabaseName = "GraniteLive",
    AppLogin = "Granite",
    AppPassword = "p@ss;w\"rd",
    CompanyName = "Acme \"Test\"; Ltd",
    DateFormat = "DD/MM/YYYY",
    PublicHost = "192.168.1.50",
    CertDnsNames = new List<string> { "srv01.acme.local", "SRV01", "localhost" },
    CertIpAddresses = new List<string> { "192.168.1.50" }
};
JsonObject Rewrite(string key, out AppSettingsResult result)
{
    var comp = GraniteComponent.Get(key);
    string shipped = File.ReadAllText(ReleaseLayout.Resolve(release, comp.ReleaseFolder, "appsettings.json"));
    result = AppSettingsWriter.Apply(comp, shipped, ctx);
    return JsonNode.Parse(result.Json)!.AsObject();
}
string ConnStr(JsonObject o, string name) => o["ConnectionStrings"]![name]!.GetValue<string>();

var api = Rewrite(GraniteComponent.BusinessApi, out var apiResult);
var apiConn = new SqlClientBuilder(ConnStr(api, "CONNECTION"));
Check(apiConn.Password == "p@ss;w\"rd", "Business API: password with ; and \" survives the round trip through SqlClient");
Check(apiConn.DataSource == @"SRV01\SQL2022" && apiConn.InitialCatalog == "GraniteLive" && apiConn.UserID == "Granite", "Business API: server, database, login");
Check(apiConn.MaxPoolSize == 25 && apiConn.MinPoolSize == 5, "Business API: shipped pool sizes kept");
Check(apiConn.TrustServerCertificate, "Business API: TrustServerCertificate on");
Check(!ConnStr(api, "CONNECTION").Contains("Trust Server Certificate"), "Business API: classic TrustServerCertificate keyword (System.Data.SqlClient accepts it)");
var apiOrigins = api["AllowedOrigins"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
Check(apiOrigins.Contains("https://192.168.1.50:40099") && apiOrigins.Contains("https://srv01:40099") && apiOrigins.Contains("https://localhost:40086"), $"Business API: CORS covers Web Desktop and Process App by IP, name and localhost ({apiOrigins.Count} origins)");
Check(api["DateTimeFormat"]!.GetValue<string>() == "dd'/'MM'/'yyyy", "Business API: DateTimeFormat dd'/'MM'/'yyyy");
Check(apiResult.Json.Contains("dd'/'MM'/'yyyy"), "Business API: apostrophes written literally, not \\u0027");
Check(api["servicestack"]?["license"]?.GetValue<string>().Length > 50, "Business API: ServiceStack licence carried over");
Check(api["Telemetry"]?["ServiceName"]?.GetValue<string>() == "business-api", "Business API: Telemetry section carried over");

var cus = Rewrite(GraniteComponent.Custodian, out _);
Check(new SqlClientBuilder(ConnStr(cus, "CONNECTION")).InitialCatalog == "GraniteLive", "Custodian: CONNECTION points at the Granite database");
var test = new SqlClientBuilder(ConnStr(cus, "Granite_Test"));
Check(test.InitialCatalog == "GraniteDatabaseTest" && test.DataSource == @"SRV01\SQL2022" && test.UserID == "Granite", "Custodian: Granite_Test keeps its catalog but uses this server and login");
Check(!ConnStr(cus, "Granite_Test").Contains(@".\SQL2022"), "Custodian: developer's .\\SQL2022 server gone");
var cusOrigins = cus["AllowedOrigins"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
Check(cusOrigins.All(o => o.EndsWith(":40099")) && cusOrigins.Contains("https://localhost:40099"), "Custodian: CORS allows Web Desktop only");

var pa = Rewrite(GraniteComponent.ProcessApp, out _);
Check(pa["BusinessApiEndPoint"]!.GetValue<string>() == "https://192.168.1.50:40081/", "Process App: BusinessApiEndPoint uses the Step 4 address");
Check(new SqlClientBuilder(ConnStr(pa, "ConnectionString")).TrustServerCertificate, "Process App: connection string now trusts the server certificate (shipped one didn't)");
Check(pa["Company"]!.GetValue<string>() == "Acme \"Test\"; Ltd", "Process App: company name with quotes and ; kept exactly");
bool paHasDate = JsonNode.Parse(File.ReadAllText(ReleaseLayout.Resolve(release, "GraniteProcessApp", "appsettings.json")),
    documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject().ContainsKey("DateTimeFormat");
Check(paHasDate ? pa["DateTimeFormat"]!.GetValue<string>() == "dd'/'MM'/'yyyy" : !pa.ContainsKey("DateTimeFormat"),
      paHasDate ? "Process App: DateTimeFormat (new in V7) set to dd'/'MM'/'yyyy" : "Process App: no DateTimeFormat key added where the release has none (V6.0)");

var wd = Rewrite(GraniteComponent.WebDesktop, out _);
Check(wd["Business_API_Endpoint"]!.GetValue<string>() == "https://192.168.1.50:40081/", "Web Desktop: Business_API_Endpoint");
Check(wd["URL_Custodian"]!.GetValue<string>() == "https://192.168.1.50:40082/", "Web Desktop: URL_Custodian");
Check(wd["URL_LabelPrint"]!.GetValue<string>() == "https://192.168.1.50:40092/" && wd["URL_Integration"]!.GetValue<string>() == "", "Web Desktop: URL_LabelPrint points at the ZPL site (the default add-on), Integration placeholder cleared");
Check(wd["DateTimeFormat"]!.GetValue<string>() == "DD/MM/YYYY", "Web Desktop: DateTimeFormat DD/MM/YYYY");

ctx.Sites[GraniteComponent.Custodian].Enabled = false;
var wd2 = Rewrite(GraniteComponent.WebDesktop, out _);
Check(wd2["URL_Custodian"]!.GetValue<string>() == "", "Web Desktop: URL_Custodian blank when Custodian isn't installed");
var api2 = Rewrite(GraniteComponent.BusinessApi, out _);
Check(api2["AllowedOrigins"]!.AsArray().Count == apiOrigins.Count, "Business API: origins unchanged by Custodian being off");
ctx.Sites[GraniteComponent.Custodian].Enabled = true;

Console.WriteLine();
Console.WriteLine("=== 5. Date formats and connection-string quoting ===");
Check(DateFormatConverter.ToDotNet("DD/MM/YYYY") == "dd'/'MM'/'yyyy", "DD/MM/YYYY");
Check(DateFormatConverter.ToDotNet("MM/DD/YYYY") == "MM'/'dd'/'yyyy", "MM/DD/YYYY");
Check(DateFormatConverter.ToDotNet("YYYY-MM-DD") == "yyyy'-'MM'-'dd", "YYYY-MM-DD");
foreach (string pwd in new[] { "simple", "a;b", "a'b", "a\"b", "a'b\"c;d", " lead", "trail ", "x=y" })
{
    string cs = ConnectionStringFormatter.ForApp("S", "D", "U", pwd);
    Check(new SqlClientBuilder(cs).Password == pwd, $"password {pwd.Replace("\"", "\\\"")} round-trips");
}

Console.WriteLine();
Console.WriteLine("=== 6. IIS / netsh commands and appcmd output parsing ===");
Check(IisCommands.AddSite("Granite WebDesktop", 3, @"C:\Granite WMS\GraniteWebdesktop", 40080)
        .SequenceEqual(new[] { "add", "site", "/name:Granite WebDesktop", "/id:3", @"/physicalPath:C:\Granite WMS\GraniteWebdesktop", "/bindings:https/*:40080:" }),
      "add site: one argument per switch, paths with spaces kept whole");
Check(IisCommands.AddAppPool("Granite Business API").Contains("/managedRuntimeVersion:") && IisCommands.AddAppPool("x").Contains("/startMode:AlwaysRunning"), "add apppool: No Managed Code, AlwaysRunning");
var guid = Guid.Parse("5b9e0c3a-6a47-4a9e-9d3c-7e1f2a8b4c61");
Check(IisCommands.AddSslCert(40081, "ABCDEF", guid).SequenceEqual(new[] { "http", "add", "sslcert", "ipport=0.0.0.0:40081", "certhash=ABCDEF", "appid={5b9e0c3a-6a47-4a9e-9d3c-7e1f2a8b4c61}", "certstorename=MY" }), "netsh sslcert: appid in braces");
Check(IisCommands.GrantFolderModify(@"C:\G\X", "Granite Process App")[2] == @"IIS AppPool\Granite Process App:(OI)(CI)M", "icacls grant for the pool identity");
const string sitesXml = """
<?xml version="1.0" encoding="UTF-8"?>
<appcmd>
    <SITE SITE.NAME="Default Web Site" SITE.ID="1" bindings="http/*:80:,https/*:443:" state="Started" />
    <SITE SITE.NAME="Granite Old" SITE.ID="7" bindings="https/192.168.1.5:40081:,http/[fe80::1]:8080:host.local" state="Stopped" />
</appcmd>
""";
var sites = IisCommands.ParseSites(sitesXml);
Check(sites.Count == 2 && sites.Max(s => s.Id) == 7, "appcmd list site parsed; next id would be 8");
Check(sites[1].Bindings.Any(b => b.Port == 40081) && sites[1].Bindings.Any(b => b.Port == 8080 && b.HostName == "host.local"), "bindings parsed, including an IPv6 address");
Check(IisCommands.ParseAppPools("<appcmd><APPPOOL APPPOOL.NAME=\"DefaultAppPool\" /><APPPOOL APPPOOL.NAME=\"Granite WebDesktop\" /></appcmd>").Count == 2, "appcmd list apppool parsed");
Check(IisCommands.ParseSites(string.Empty).Count == 0, "no IIS yet: empty site list");

Console.WriteLine();
Console.WriteLine("=== 7. DISM feature table ===");
const string dism = """
Deployment Image Servicing and Management tool

------------------------------------------- | --------
Feature Name                                | State
------------------------------------------- | --------
IIS-WebServerRole                           | Enabled
IIS-WebServer                               | Enable Pending
IIS-StaticContent                           | Disabled
IIS-DefaultDocument                         | Disabled with Payload Removed

The operation completed successfully.
""";
var table = WindowsFeatureList.ParseFeatureTable(dism);
Check(table["IIS-WebServerRole"] && table["IIS-WebServer"] && !table["IIS-StaticContent"] && !table["IIS-DefaultDocument"], "Enabled / Enable Pending / Disabled / Payload Removed read correctly");
var missing = WindowsFeatureList.Missing(table);
Check(missing.Contains("IIS-StaticContent") && !missing.Contains("IIS-WebServerRole") && missing.Contains("IIS-ManagementConsole"), "missing = required minus enabled (features not listed count as missing)");
Check(WindowsFeatureList.EnableFeaturesArgs(new[] { "A", "B" }).SequenceEqual(new[] { "/online", "/enable-feature", "/featurename:A", "/featurename:B", "/all", "/norestart", "/quiet" }), "one DISM call enables all missing features");

Console.WriteLine();
Console.WriteLine("=== 8. Profiles, origins, release check, hotfix exclusions ===");
ctx.SqlAdminPassword = "sa-secret";
ctx.DropExistingDatabase = true;
string json = InstallProfile.From(ctx, "v0.2.0").ToJson();
Check(!json.Contains("p@ss") && !json.Contains("sa-secret"), "profile holds no passwords");
Check(!json.Contains("DropExistingDatabase"), "profile never carries \"drop the database\"");

// App pool account (v0.10.0): the name is saved, the password never is.
var poolCtx = new InstallContext { UseAppPoolAccount = true, AppPoolUser = @".\svc_granite", AppPoolPassword = "pool-secret-1" };
Check(new InstallContext().AppPoolAccountName is null && new InstallContext { AppPoolUser = @"ACME\svc" }.AppPoolAccountName is null, "app pools default to ApplicationPoolIdentity; a name alone doesn't switch the option on");
Check(poolCtx.AppPoolAccountName == Environment.MachineName + @"\svc_granite", @".\user becomes MACHINE\user for IIS");
string poolJson = InstallProfile.From(poolCtx, "v0.10.0").ToJson();
Check(!poolJson.Contains("pool-secret-1") && !poolJson.Contains("AppPoolPassword"), "profile never carries the app pool account's password");
var poolBack = new InstallContext { AppPoolPassword = "typed-again" };
InstallProfile.FromJson(poolJson).ApplyTo(poolBack);
Check(poolBack.UseAppPoolAccount && poolBack.AppPoolUser == @".\svc_granite" && poolBack.AppPoolPassword == "typed-again", "profile round-trips the app pool account and leaves the password alone");
var poolOld = new InstallContext { UseAppPoolAccount = true, AppPoolUser = @"ACME\svc" };
InstallProfile.FromJson("{\"SqlServer\":\"OLD\"}").ApplyTo(poolOld);
Check(poolOld.UseAppPoolAccount && poolOld.AppPoolUser == @"ACME\svc", "a profile from before v0.10.0 leaves the app pool account as it is");
Check(json.Contains("\"SqlAuth\": \"Windows\""), "enums saved by name");
var restored = new InstallContext();
InstallProfile.FromJson(json).ApplyTo(restored);
Check(restored.SqlServer == ctx.SqlServer && restored.Sites[GraniteComponent.ProcessApp].Port == 40086 && restored.CertIpAddresses.SequenceEqual(ctx.CertIpAddresses), "profile round-trips");
Check(restored.AppPassword == string.Empty && !restored.DropExistingDatabase, "loading a profile leaves passwords blank and drop off");
Check(ctx.AllHostNames().SequenceEqual(new[] { "192.168.1.50", "srv01.acme.local", "SRV01", "localhost" }), "host names: Step 4 address first, then certificate names, localhost once");
Check(ReleaseFolderCheck.Problems(Path.GetTempPath()).Count == 1, "a folder that isn't a release is rejected with one clear message");
Check(ReleaseFolderCheck.Problems(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).Single() == "The release folder doesn't exist.", "a missing release folder is reported as such");
foreach (var (name, excluded) in new[] { ("appsettings.json", true), ("appsettings.Production.json", true), ("web.config", true), ("nlog.config", true), ("README.md", true), ("Granite.Process.App.dll", false), ("Granite.Process.App.deps.json", false) })
    Check(FileDeployer.IsHotfixExcluded(name) == excluded, $"hotfix overlay {(excluded ? "skips" : "copies")} {name}");

Console.WriteLine();
Console.WriteLine("=== 9. New vs existing database: what blocks, what warns ===");
SqlServerInfo Info(bool exists, bool granite, bool sysadmin = true, bool winOnly = false) =>
    new("16.0 Express", 16, "SRV\\admin", sysadmin, winOnly, exists, false, granite);
var db = new InstallContext { DatabaseName = "GraniteLive" };

db.DatabaseMode = DatabaseMode.CreateNew; db.DropExistingDatabase = false;
Check(SqlServerInspector.Blockers(Info(false, false), db).Count == 0, "new: database absent -> go");
Check(SqlServerInspector.Blockers(Info(true, true), db).Single().Contains("already exists"), "new: database exists, no drop -> blocked, and the message points at \"Use an existing\"");
Check(SqlServerInspector.Blockers(Info(true, true), db).Single().Contains("Use an existing Granite database"), "new: blocked message offers the existing-database option");
db.DropExistingDatabase = true;
Check(SqlServerInspector.Blockers(Info(true, true), db).Count == 0 && SqlServerInspector.Warnings(Info(true, true), db).Any(w => w.Contains("WILL BE DROPPED")), "new: exists + drop ticked -> go, with a drop warning");

db.DatabaseMode = DatabaseMode.UseExisting; db.DropExistingDatabase = false; db.DatabaseHotfixChoice = null;
Check(SqlServerInspector.Blockers(Info(false, false), db).Single().Contains("doesn't exist"), "existing: database absent -> blocked");
Check(SqlServerInspector.Blockers(Info(true, false), db).Single().Contains("doesn't look like a Granite database"), "existing: not a Granite database -> blocked");
Check(SqlServerInspector.Blockers(Info(true, true), db).Count == 0, "existing: Granite database -> go");
var existingWarnings = SqlServerInspector.Warnings(Info(true, true), db);
Check(existingWarnings.Any(w => w.Contains("data is kept")) && !existingWarnings.Any(w => w.Contains("Hotfix")), "existing, hotfix scripts off: says data is kept, no hotfix warning");
db.DatabaseHotfixChoice = true;
db.ReleaseFolder = release;
if (HotfixScripts.Find(db).Count > 0)
    Check(SqlServerInspector.Warnings(Info(true, true), db).Any(w => w.Contains("backup")), "existing, hotfix scripts on: warns to take a backup, naming the scripts");
else
    Check(!SqlServerInspector.Warnings(Info(true, true), db).Any(w => w.Contains("Hotfix")), "existing, hotfix scripts on but the release has none: no hotfix warning");
db.DropExistingDatabase = true;
Check(!SqlServerInspector.Warnings(Info(true, true), db).Any(w => w.Contains("DROPPED")), "existing: a stray drop flag never produces a drop");
Check(SqlServerInspector.Blockers(Info(true, true, sysadmin: false, winOnly: true), db).Count == 2, "existing: not sysadmin and Windows-only auth both still block");
Check(db.SqlCheckKey != new InstallContext { DatabaseName = "GraniteLive", DatabaseMode = DatabaseMode.CreateNew }.SqlCheckKey, "switching mode invalidates an earlier Test Connection");

// Apps on Windows authentication (v0.11.0).
string me = Environment.MachineName;
var wa = new InstallContext { DatabaseName = "GraniteLive", DatabaseMode = DatabaseMode.UseExisting, SqlServer = @".\SQL2022" };
Check(SqlServerInspector.Blockers(Info(true, true, winOnly: true), wa).Single().Contains("Windows authentication"), "Windows-only server, apps on a SQL login: blocked, and the message offers Windows authentication");
wa.AppsUseWindowsAuth = true;
Check(SqlServerInspector.Blockers(Info(true, true, winOnly: true), wa).Count == 0, "Windows-only server, apps on Windows authentication: go");
Check(wa.SqlCheckKey != new InstallContext { DatabaseName = "GraniteLive", DatabaseMode = DatabaseMode.UseExisting, SqlServer = @".\SQL2022" }.SqlCheckKey, "switching the apps' authentication invalidates an earlier Test Connection");
Check(SqlServerInspector.WindowsAuthProblems(new InstallContext(), me).Count == 0, "Windows authentication off: nothing to check");
Check(SqlServerInspector.WindowsAuthProblems(wa, me).Single().Contains("Websites step"), "Windows authentication without an app pool account: blocked, pointing at the Websites step");
wa.UseAppPoolAccount = true; wa.AppPoolUser = @".\svc_granite";
Check(SqlServerInspector.WindowsAuthProblems(wa, me).Count == 0 && wa.AppDbPrincipal == me + @"\svc_granite", "local account and local SQL Server: go, signing in as MACHINE\\account");
wa.SqlServer = @"OTHERSQL01\PROD";
Check(SqlServerInspector.WindowsAuthProblems(wa, me).Single().Contains("local account"), "local account and SQL Server on another machine: blocked");
wa.AppPoolUser = @"ACME\svc_granite";
Check(SqlServerInspector.WindowsAuthProblems(wa, me).Count == 0 && wa.AppDbAccessText.Contains(@"ACME\svc_granite") && wa.AppDbAccessText.Contains("Windows authentication"), "domain account and remote SQL Server: go");
wa.LabelPrinting = LabelPrintingProvider.BarTender;
Check(SqlServerInspector.WindowsAuthProblems(wa, me).Single().Contains("BarTender"), "BarTender service (Local System) with Windows authentication: blocked");
Check(new InstallContext().AppDbPrincipal == "Granite" && new InstallContext().AppDbAccessText == "Granite (SQL login)", "default: the apps use the SQL login");
foreach (string local in new[] { ".", @".\SQLEXPRESS", "(local)", "localhost,1433", "tcp:" + me + @"\X", me.ToLowerInvariant(), me + ".acme.local", "127.0.0.1" })
    Check(SqlServerInspector.IsLocalServer(local, me), $"local server: {local}");
Check(!SqlServerInspector.IsLocalServer(@"OTHERSQL01\PROD", me) && !SqlServerInspector.IsLocalServer(me + "2", me), "another machine is not local");

var integrated = new SqlClientBuilder(ConnectionStringFormatter.ForAppIntegrated(@"SRV01\SQL2022", "GraniteLive"));
Check(integrated.IntegratedSecurity && integrated.UserID.Length == 0 && integrated.Password.Length == 0 && integrated.TrustServerCertificate && integrated.InitialCatalog == "GraniteLive", "Windows authentication connection string: Integrated Security, no user, no password");
ctx.AppsUseWindowsAuth = true;
foreach (var (key, name) in new[] { (GraniteComponent.BusinessApi, "CONNECTION"), (GraniteComponent.Custodian, "CONNECTION"), (GraniteComponent.ProcessApp, "ConnectionString") })
{
    var rewritten = Rewrite(key, out var waResult);
    var waConn = new SqlClientBuilder(ConnStr(rewritten, name));
    Check(waConn.IntegratedSecurity && waConn.Password.Length == 0 && !waResult.Json.Contains("p@ss") && !ConnStr(rewritten, name).Contains("User ID"), $"{key}: Windows authentication, and the SQL password is nowhere in appsettings.json");
    if (key == GraniteComponent.BusinessApi) Check(waConn.MaxPoolSize == 25 && waConn.MinPoolSize == 5, "Business API on Windows authentication keeps its pool sizes");
}
ctx.AppsUseWindowsAuth = false;
var waProfile = new InstallContext();
InstallProfile.FromJson(InstallProfile.From(wa, "v0.11.0").ToJson()).ApplyTo(waProfile);
Check(waProfile.AppsUseWindowsAuth && waProfile.UseAppPoolAccount && waProfile.AppPoolUser == @"ACME\svc_granite", "profile round-trips Windows authentication for the apps");
// "Leave the database exactly as it is" (v0.11.0): no server rights needed, nothing run.
var ro = new InstallContext { DatabaseName = "GraniteLive", DatabaseMode = DatabaseMode.UseExisting, ReleaseFolder = release, DatabaseHotfixChoice = true };
Check(SqlServerInspector.Blockers(Info(true, true, sysadmin: false), ro).Single().Contains("Leave the database exactly as it is"), "existing database, not sysadmin: blocked, and the message offers leaving the database alone");
ro.DatabaseReadOnly = true;
Check(ro.LeaveDatabaseAlone && SqlServerInspector.Blockers(Info(true, true, sysadmin: false), ro).Count == 0, "database left alone: sysadmin is not needed");
Check(!ro.ApplyDatabaseHotfix, "database left alone: the Hotfix database scripts are never run, even when chosen");
Check(SqlServerInspector.Blockers(Info(false, false, sysadmin: false), ro).Single().Contains("doesn't exist"), "database left alone: it still has to exist");
Check(SqlServerInspector.Blockers(Info(true, false, sysadmin: false), ro).Single().Contains("doesn't look like a Granite database"), "database left alone: it still has to be a Granite database");
Check(ro.SqlCheckKey != new InstallContext { DatabaseName = "GraniteLive", DatabaseMode = DatabaseMode.UseExisting }.SqlCheckKey, "ticking it invalidates an earlier Test Connection");
var roProfile = new InstallContext();
InstallProfile.FromJson(InstallProfile.From(ro, "v0.11.0").ToJson()).ApplyTo(roProfile);
Check(roProfile.LeaveDatabaseAlone, "profile round-trips \"leave the database as it is\"");
ro.DatabaseMode = DatabaseMode.CreateNew;
Check(!ro.LeaveDatabaseAlone && SqlServerInspector.Blockers(Info(false, false, sysadmin: false), ro).Count == 1, "a new database is never \"left alone\": sysadmin is still needed");

var waOld = new InstallContext { AppsUseWindowsAuth = true };
InstallProfile.FromJson("{\"SqlServer\":\"OLD\"}").ApplyTo(waOld);
Check(waOld.AppsUseWindowsAuth, "a profile from before v0.11.0 leaves the apps' authentication as it is");

var modeProfile = new InstallContext();
InstallProfile.FromJson(InstallProfile.From(db, "v0.2.1").ToJson()).ApplyTo(modeProfile);
Check(modeProfile.DatabaseMode == DatabaseMode.UseExisting && modeProfile.ApplyDatabaseHotfix, "profile carries the database mode and the hotfix-scripts choice");
var defaults = new InstallContext();
Check(defaults.ApplyDatabaseHotfix, "hotfix scripts default ON for a new database");
defaults.DatabaseMode = DatabaseMode.UseExisting;
Check(!defaults.ApplyDatabaseHotfix, "hotfix scripts default OFF for an existing database (v0.3.1: re-entering Step 3 can't flip it back on)");
defaults.DatabaseHotfixChoice = true;
Check(defaults.ApplyDatabaseHotfix, "an explicit tick wins over the existing-database default");
defaults.DatabaseMode = DatabaseMode.CreateNew; defaults.DatabaseHotfixChoice = false;
Check(!defaults.ApplyDatabaseHotfix, "an explicit untick wins over the new-database default");

var loginCtx = new InstallContext { AppLogin = "Granite" };
Check(SqlServerInspector.ExistingLoginMismatchMessage(loginCtx, "Login failed").Contains("change its password"), "login mismatch without reset: message points at the \"change its password\" option");
loginCtx.ResetExistingAppLoginPassword = true;
Check(SqlServerInspector.ExistingLoginMismatchMessage(loginCtx, "Login failed").Contains("WILL BE CHANGED"), "login mismatch with reset: message says the password will change");
string resetJson = InstallProfile.From(loginCtx, "v0.3.1").ToJson();
Check(!resetJson.Contains("ResetExistingAppLoginPassword"), "profile never carries \"change its password\"");
var resetBack = new InstallContext { ResetExistingAppLoginPassword = true };
InstallProfile.FromJson(resetJson).ApplyTo(resetBack);
Check(!resetBack.ResetExistingAppLoginPassword, "loading a profile switches \"change its password\" off");

Check(IisCommands.RecycleAppPool("Granite Business API").SequenceEqual(new[] { "recycle", "apppool", "/apppool.name:Granite Business API" }), "recycle apppool command (v0.2.1 clean start)");

Console.WriteLine();
Console.WriteLine("=== 10. Reinstalling over an earlier install: IIS site and port conflicts ===");
// The first real install on Ultra used Web Desktop 40099 and Process App 40080, now the defaults.
IisSite Site(string name, int id, int port) => new(name, id, new[] { new IisBinding("https", "*", port, "") });
var ultra = new List<IisSite>
{
    new("Default Web Site", 1, new[] { new IisBinding("http", "*", 80, "") }),
    Site("Granite WebDesktop", 2, 40099), Site("Granite Business API", 3, 40081),
    Site("Granite Custodian", 4, 40082), Site("Granite Process App", 5, 40080)
};
var listeningNow = new HashSet<int> { 80, 40099, 40081, 40082, 40080 };
var re = new InstallContext(); // Step 4 defaults: WD 40099, API 40081, Custodian 40082, PA 40080
var noReplace = SiteConflictCheck.Evaluate(ultra, listeningNow, re);
Check(noReplace.Errors.Count == 4, $"replace off: one problem per existing site, no duplicate port errors for the same site ({noReplace.Errors.Count})");
Check(!noReplace.Errors.Any(e => e.StartsWith("Port ")), "replace off: ports held by same-named sites are covered by the name message");
Check(noReplace.Errors.Where(e => e.Contains("already exists")).All(e => e.Contains("Replace existing IIS sites")), "replace off: name clashes point at the Replace option");
var moved = new InstallContext();
moved.Sites[GraniteComponent.WebDesktop].Port = 40080; // clashes with the old Process App site
Check(SiteConflictCheck.Evaluate(ultra, listeningNow, moved).Errors.Any(e => e.Contains("Port 40080 (Web Desktop)") && e.Contains("Granite Process App")), "replace off: a port held by a DIFFERENT existing site is still reported");
re.ReplaceExistingSites = true;
var withReplace = SiteConflictCheck.Evaluate(ultra, listeningNow, re);
Check(withReplace.Errors.Count == 0, "replace on: no errors (ports held by sites being replaced are free)");
Check(withReplace.Warnings.Count == 4 && withReplace.SitesToReplace.Count == 4, "replace on: 4 sites to replace, 4 warnings");
Check(!withReplace.SitesToReplace.Any(x => x.Name == "Default Web Site"), "replace on: sites with other names are never touched");
re.Sites[GraniteComponent.ProcessApp].Port = 80;
Check(SiteConflictCheck.Evaluate(ultra, listeningNow, re).Errors.Single().Contains("\"Default Web Site\", which isn't being replaced"), "replace on: a port held by an unrelated site still blocks");
re.Sites[GraniteComponent.ProcessApp].Port = 5000;
Check(SiteConflictCheck.Evaluate(ultra, new HashSet<int>(listeningNow) { 5000 }, re).Errors.Single().Contains("another program"), "replace on: a port held by a non-IIS program still blocks");
re.Sites[GraniteComponent.ProcessApp].Port = 40080;
Check(SiteConflictCheck.Evaluate(Array.Empty<IisSite>(), new HashSet<int>(), new InstallContext()).Errors.Count == 0, "fresh server (no IIS yet): nothing to clash with");
var replaceProfile = new InstallContext { ReplaceExistingSites = true };
InstallProfile.FromJson(InstallProfile.From(re, "v0.3.2").ToJson()).ApplyTo(replaceProfile);
Check(!replaceProfile.ReplaceExistingSites && !InstallProfile.From(re, "v0.3.2").ToJson().Contains("ReplaceExistingSites"), "profile never carries \"Replace existing IIS sites\"");
Check(IisCommands.DeleteSite("Granite WebDesktop").SequenceEqual(new[] { "delete", "site", "/site.name:Granite WebDesktop" })
      && IisCommands.DeleteAppPool("Granite WebDesktop").SequenceEqual(new[] { "delete", "apppool", "/apppool.name:Granite WebDesktop" })
      && IisCommands.DeleteFirewallRule("Granite WMS - Process App (40080)").SequenceEqual(new[] { "advfirewall", "firewall", "delete", "rule", "name=Granite WMS - Process App (40080)" }),
      "delete site / apppool / firewall rule commands");

Console.WriteLine();
Console.WriteLine("=== 11. Release from a folder or a .zip ===");
string zipWork = Path.Combine(Path.GetTempPath(), "gw-zip-" + Guid.NewGuid().ToString("N"));
void MakeFakeRelease(string root)
{
    foreach (var comp in GraniteComponent.CoreStack) Directory.CreateDirectory(Path.Combine(root, comp.ReleaseFolder));
    Directory.CreateDirectory(Path.Combine(root, "GraniteDatabase", "GraniteDatabase"));
    File.WriteAllText(Path.Combine(root, "GraniteDatabase", "GraniteDatabase", "GraniteDatabase_Create.sql"), "SELECT 1");
    Directory.CreateDirectory(Path.Combine(root, "GraniteScaffold", "Prerequisites"));
    File.WriteAllText(Path.Combine(root, "GraniteBusinessAPI", "appsettings.json"), "{}");
}
string staging = Path.Combine(zipWork, "staging");
MakeFakeRelease(Path.Combine(staging, "Granite V7.0"));
string zipPath = Path.Combine(zipWork, "Granite V7.0.zip");
System.IO.Compression.ZipFile.CreateFromDirectory(staging, zipPath);
string extractRoot = Path.Combine(zipWork, "Releases");
var pcts = new List<int>();
string extracted = ReleaseSource.ExtractZip(zipPath, extractRoot, new SyncProgress(pcts.Add), CancellationToken.None);
Check(extracted.EndsWith(Path.Combine("Granite V7.0", "Granite V7.0")) && ReleaseFolderCheck.Problems(extracted).Count == 0, "zip with a top-level folder: release found inside it");
Check(pcts.Count > 0 && pcts[^1] == 100, "extraction reports progress up to 100%");
File.WriteAllText(Path.Combine(extracted, "touched.txt"), "x");
string again = ReleaseSource.ExtractZip(zipPath, extractRoot, null, CancellationToken.None);
Check(again == extracted && File.Exists(Path.Combine(extracted, "touched.txt")), "same zip again: earlier extraction reused, not re-extracted");
File.SetLastWriteTimeUtc(zipPath, DateTime.UtcNow.AddMinutes(5));
ReleaseSource.ExtractZip(zipPath, extractRoot, null, CancellationToken.None);
Check(!File.Exists(Path.Combine(extracted, "touched.txt")), "changed zip: extracted fresh");
Check(ReleaseSource.IsZip(zipPath) && !ReleaseSource.IsZip(staging), "zip vs folder detection");
Check(ReleaseSource.FindReleaseRoot(staging) == Path.Combine(staging, "Granite V7.0"), "folder: a release one level down is found");

string evilZip = Path.Combine(zipWork, "evil.zip");
using (var z = System.IO.Compression.ZipFile.Open(evilZip, System.IO.Compression.ZipArchiveMode.Create))
    using (var w = new StreamWriter(z.CreateEntry("../../outside.txt").Open())) w.Write("x");
bool refused = false;
try { ReleaseSource.ExtractZip(evilZip, extractRoot, null, CancellationToken.None); } catch (InvalidDataException) { refused = true; }
Check(refused && !File.Exists(Path.Combine(zipWork, "outside.txt")), "zip slip: an entry pointing outside the extraction folder is refused");

// Granite V6.0.zip stores its root as an entry named "/" (v0.5.1 fix).
string rootEntryZip = Path.Combine(zipWork, "rootentry.zip");
using (var z = System.IO.Compression.ZipFile.Open(rootEntryZip, System.IO.Compression.ZipArchiveMode.Create))
{
    z.CreateEntry("/");
    foreach (string entryDir in Directory.GetDirectories(Path.Combine(staging, "Granite V7.0"), "*", SearchOption.AllDirectories))
        z.CreateEntry(Path.GetRelativePath(Path.Combine(staging, "Granite V7.0"), entryDir).Replace('\\', '/') + "/");
    foreach (string entryFile in Directory.GetFiles(Path.Combine(staging, "Granite V7.0"), "*", SearchOption.AllDirectories))
        System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(z, entryFile, Path.GetRelativePath(Path.Combine(staging, "Granite V7.0"), entryFile).Replace('\\', '/'));
    using (var w = new StreamWriter(z.CreateEntry("/leading-slash.txt").Open())) w.Write("x");
}
string fromRootEntry = ReleaseSource.ExtractZip(rootEntryZip, extractRoot, null, CancellationToken.None);
Check(ReleaseFolderCheck.Problems(fromRootEntry).Count == 0 && fromRootEntry == Path.Combine(extractRoot, "rootentry"), "zip with a \"/\" root entry (like Granite V6.0.zip): extracted, not refused");
Check(File.Exists(Path.Combine(fromRootEntry, "leading-slash.txt")), "entry with a leading slash lands inside the extraction folder");

string notRelease = Path.Combine(zipWork, "notrelease.zip");
using (var z = System.IO.Compression.ZipFile.Open(notRelease, System.IO.Compression.ZipArchiveMode.Create))
    using (var w = new StreamWriter(z.CreateEntry("readme.txt").Open())) w.Write("x");
bool rejected = false;
try { ReleaseSource.ExtractZip(notRelease, extractRoot, null, CancellationToken.None); } catch (InvalidDataException) { rejected = true; }
Check(rejected, "a zip with no Granite release in it is rejected");

string two = Path.Combine(zipWork, "two");
MakeFakeRelease(Path.Combine(two, "A"));
MakeFakeRelease(Path.Combine(two, "B"));
Check(ReleaseSource.FindReleaseRoot(two) is null, "two releases side by side: ambiguous, not guessed");
Check(new InstallContext().InstallRoot.EndsWith("GraniteWMS") && new InstallContext().InstallRoot.Contains("Program Files"), $"default install folder is Program Files\\GraniteWMS ({new InstallContext().InstallRoot})");
Directory.Delete(zipWork, recursive: true);

Console.WriteLine();
Console.WriteLine("=== 12. V7-style releases: apps packed as inner zips ===");
string v7Work = Path.Combine(Path.GetTempPath(), "gw-v7-" + Guid.NewGuid().ToString("N"));
// Build a release shaped like the real V7.0 zip: each app is its own zip
// with its own top folder, spelled the V7 way.
string packed = Path.Combine(v7Work, "src", "Granite V7.0");
Directory.CreateDirectory(packed);
void InnerZip(string zipPath, string topFolder, params (string Name, string Text)[] files)
{
    Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
    using var z = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create);
    z.CreateEntry(topFolder + "/");
    foreach (var (name, text) in files)
        using (var w = new StreamWriter(z.CreateEntry($"{topFolder}/{name}").Open())) w.Write(text);
}
InnerZip(Path.Combine(packed, "GraniteBusinessApi.zip"), "GraniteBusinessApi", ("appsettings.json", "{}"), ("Granite.Business.API.dll", "v7"));
InnerZip(Path.Combine(packed, "GraniteCustodian.zip"), "GraniteCustodian", ("appsettings.json", "{}"));
InnerZip(Path.Combine(packed, "GraniteWebDesktop.zip"), "GraniteWebDesktop", ("appsettings.json", "{}"), ("web.config", "<configuration/>"));
InnerZip(Path.Combine(packed, "GraniteProcessApp.zip"), "GraniteProcessApp", ("appsettings.json", "{}"));
InnerZip(Path.Combine(packed, "GraniteScaffold.zip"), "GraniteScaffold", ("Prerequisites/.NET/dotnet-hosting-8.0.30-win.exe", ""));
InnerZip(Path.Combine(packed, "GraniteTelemetry.zip"), "GraniteTelemetry", ("big.bin", "not needed"));
InnerZip(Path.Combine(packed, "GraniteDatabase", "GraniteDatabase.zip"), "GraniteDatabase", ("GraniteDatabase_Create.sql", "SELECT 1"));
InnerZip(Path.Combine(packed, "GraniteDatabase", "Accpac.zip"), "Accpac", ("x.sql", "SELECT 1"));
InnerZip(Path.Combine(packed, "Hotfix", "ProcessApp.zip"), "ProcessApp", ("Granite.Process.App.dll", "hotfix"));
Directory.CreateDirectory(Path.Combine(packed, "Hotfix", "Business Api"));
File.WriteAllText(Path.Combine(packed, "Hotfix", "Business Api", "Granite.Business.API.ServiceInterface.dll"), "hotfix");
File.WriteAllText(Path.Combine(packed, "Hotfix", "SQLCLR_Install.sql"), "SELECT 1");
File.WriteAllText(Path.Combine(packed, "GraniteDatabase", "7.2 Upgrade.sql"), "SELECT 1");

Check(ReleaseFolderCheck.Problems(packed).Count == 1 && ReleaseSource.IsPackedRelease(packed), "packed folder: not a release as it stands, but recognised as a packed one");
Check(ReleaseSource.FindPackedReleaseRoot(Path.Combine(v7Work, "src")) == packed, "packed folder one level down is found");
foreach (var (name, needed) in new[] { ("GraniteBusinessApi.zip", true), ("GraniteBusinessAPI.zip", true), ("GraniteWebDesktop.zip", true), ("GraniteScaffold.zip", true),
                                      ("GraniteDatabase.zip", true), ("ProcessApp.zip", true), ("Business Api.zip", true), ("GraniteTelemetry.zip", true),
                                      ("GraniteScheduler.zip", true), ("GraniteLabelPrintingZPL.zip", true), ("GraniteLabelPrintingBartender.zip", true),
                                      ("GraniteIntegration.zip", false), ("Accpac.zip", false), ("GraniteSQLCLR.zip", false), ("agroserve-intacct-config.zip", false) })
    Check(ReleaseLayout.IsNeededInnerZip(name) == needed, $"inner zip {name}: {(needed ? "unpacked" : "left alone")}");

string v7Out = Path.Combine(v7Work, "Releases");
string fromFolder = ReleaseSource.PreparePackedFolder(packed, v7Out, null, CancellationToken.None);
Check(ReleaseFolderCheck.Problems(fromFolder).Count == 0, "packed folder: unpacked copy is a complete release");
Check(File.Exists(Path.Combine(packed, "GraniteBusinessApi.zip")) && !Directory.Exists(Path.Combine(packed, "GraniteBusinessApi")), "packed folder: the user's own folder is left untouched");
Check(File.Exists(Path.Combine(fromFolder, "GraniteTelemetry", "big.bin")) && !File.Exists(Path.Combine(fromFolder, "GraniteTelemetry.zip")), "packed folder: Telemetry unpacked (an add-on since v0.8.0), its zip not copied");
Check(!Directory.Exists(Path.Combine(fromFolder, "GraniteDatabase", "Accpac")), "packed folder: ERP database packs left alone");
Check(File.Exists(Path.Combine(fromFolder, "Hotfix", "ProcessApp", "Granite.Process.App.dll")), "packed folder: Hotfix\\ProcessApp.zip unpacked to Hotfix\\ProcessApp");
Check(ReleaseSource.PreparePackedFolder(packed, v7Out, null, CancellationToken.None) == fromFolder, "packed folder: unchanged folder reuses the earlier unpack");

var v7ctx = new InstallContext { ReleaseFolder = fromFolder };
Check(File.Exists(Path.Combine(v7ctx.ReleasePathFor(GraniteComponent.Get(GraniteComponent.BusinessApi)), "Granite.Business.API.dll")), "GraniteBusinessAPI resolves to V7's GraniteBusinessApi folder");
Check(File.Exists(v7ctx.CreateScriptPath), "create script found in the unpacked GraniteDatabase.zip");
Check(v7ctx.HotfixPathFor(GraniteComponent.Get(GraniteComponent.BusinessApi))?.EndsWith("Business Api") == true, "Hotfix\\BusinessAPI matches V7's Hotfix\\Business Api");
Check(v7ctx.HotfixPathFor(GraniteComponent.Get(GraniteComponent.Custodian)) is null, "no Hotfix folder for Custodian: nothing to apply");
Check(HotfixScripts.Find(v7ctx).Count == 0, "loose Hotfix\\SQLCLR_Install.sql and 7.2 Upgrade.sql are NOT picked up as hotfix database scripts");

string packedZip = Path.Combine(v7Work, "Granite V7.0.zip");
System.IO.Compression.ZipFile.CreateFromDirectory(Path.Combine(v7Work, "src"), packedZip);
var v7pcts = new List<int>();
string fromZip = ReleaseSource.ExtractZip(packedZip, v7Out, new SyncProgress(v7pcts.Add), CancellationToken.None);
Check(ReleaseFolderCheck.Problems(fromZip).Count == 0, "packed zip: extracted and unpacked to a complete release");
Check(!Directory.GetFiles(fromZip, "*.zip", SearchOption.AllDirectories).Any(f => ReleaseLayout.IsNeededInnerZip(Path.GetFileName(f))), "packed zip: needed inner zips removed after unpacking");
Check(Directory.Exists(Path.Combine(fromZip, "GraniteTelemetry")) && !File.Exists(Path.Combine(fromZip, "GraniteTelemetry.zip")), "packed zip: Telemetry unpacked, its zip removed");
Check(v7pcts.Count > 0 && v7pcts[^1] == 100 && v7pcts.SequenceEqual(v7pcts.OrderBy(x => x)), "packed zip: progress climbs to 100% without going backwards");

// V6.0 layout still resolves the same way.
var v6ctx = new InstallContext { ReleaseFolder = release };
Console.WriteLine($"  This release: hotfix database scripts = {HotfixScripts.Describe(HotfixScripts.Find(v6ctx))}; hotfix app folders = "
    + string.Join(", ", GraniteComponent.CoreStack.Where(c => v6ctx.HotfixPathFor(c) is not null).Select(c => Path.GetFileName(v6ctx.HotfixPathFor(c)!))));
Check(GraniteComponent.CoreStack.All(c => Directory.Exists(v6ctx.ReleasePathFor(c))), "this release: every core app folder resolves");
Check(!HotfixScripts.Find(v6ctx).Any(h => h.Path.EndsWith("Custodian.md", StringComparison.OrdinalIgnoreCase)), "Custodian.md is never run as a hotfix script (it overwrote a working token)");

Directory.Delete(v7Work, recursive: true);

Console.WriteLine();
Console.WriteLine("=== 13. Custodian token (chosen file, release copy, nothing bundled, upsert) ===");
// A made-up Custodian.md in the release's shape. No real token or key lives in the toolkit, its tests included.
string fakeToken = Convert.ToBase64String(Enumerable.Range(0, 192).Select(i => (byte)(i * 7)).ToArray());
string fakeKey = Convert.ToBase64String(Enumerable.Range(0, 16).Select(i => (byte)(i + 1)).ToArray());
string fakeMd = $"# Custodian\n\n```sql\nUPDATE SystemSettings SET Value = '{fakeToken}', EncryptionKey = '{fakeKey}', Version = 7 WHERE [Key] = 'Token' AND Application = 'Granite.Custodian'\n```\n";
var parsed = CustodianToken.Parse(fakeMd, "test");
Check(parsed.Token == fakeToken && parsed.Token.Length == 256, "token read whole (256 base64 chars)");
Check(parsed.EncryptionKey == fakeKey && parsed.Version == 7, "EncryptionKey and Version read");
Check(!CustodianToken.UpsertSql.Contains(fakeToken) && !CustodianToken.UpsertSql.Contains(fakeKey), "upsert SQL carries no token or key, only parameters");
if (File.Exists(mdPath))
    Check(CustodianToken.Parse(File.ReadAllText(mdPath), "release").Token.Length > 0, "this release's Hotfix\\Custodian.md parses");
else Console.WriteLine("  (no Hotfix\\Custodian.md in this release)");

bool Rejects(string md)
{
    try { CustodianToken.Parse(md, "test"); return false; } catch (InvalidDataException) { return true; }
}
Check(Rejects("# nothing here"), "a file with no SQL block is refused");
Check(Rejects(fakeMd.Replace(fakeToken, "not base64!")), "a token that isn't base64 is refused");
Check(Rejects(fakeMd.Replace(fakeKey, "")), "a missing EncryptionKey is refused");
Check(Rejects(fakeMd.Replace("Version = 7", "Version = x")), "a missing Version is refused");
Check(Rejects("```sql\nUPDATE SystemSettings SET Value = 'abc' WHERE [Key] = 'Other'\n```"), "SQL for a different setting is refused");

string chosen = Path.Combine(Path.GetTempPath(), $"custodian-{Guid.NewGuid():N}.md");
File.WriteAllText(chosen, fakeMd);
string noRelease = Path.Combine(Path.GetTempPath(), "no-such-folder", "Custodian.md");
Check(CustodianToken.ChooseSource(null, noRelease) is null && CustodianToken.ChooseSource("", null) is null, "no file and no release copy: no token source (nothing bundled)");
Check(CustodianToken.ChooseSource(chosen, File.Exists(mdPath) ? mdPath : null)?.Label.Contains("chosen") == true, "a file chosen on Step 3 wins over the release copy");
if (File.Exists(mdPath)) Check(CustodianToken.ChooseSource(null, mdPath)?.Label.Contains("from the release") == true, "otherwise the release's Hotfix\\Custodian.md");
bool missingThrows = false;
try { CustodianToken.ChooseSource(chosen + ".gone", null); } catch (FileNotFoundException) { missingThrows = true; }
Check(missingThrows, "a chosen file that has gone stops the install rather than silently skipping the token");
File.Delete(chosen);
string? srcRoot = AppContext.BaseDirectory;
while (srcRoot is not null && !File.Exists(Path.Combine(srcRoot, "GraniteToolkit.sln"))) srcRoot = Path.GetDirectoryName(srcRoot.TrimEnd(Path.DirectorySeparatorChar));
if (srcRoot is not null)
{
    Check(!File.Exists(Path.Combine(srcRoot, "src", "GraniteInstallWizard", "Resources", "Custodian.md")), "no Custodian.md in the wizard's source");
    Check(!File.ReadAllText(Path.Combine(srcRoot, "src", "GraniteInstallWizard", "GraniteInstallWizard.csproj")).Contains("Custodian.md"), "nothing token-shaped embedded in the exe");
}

// Custodian's Report Server address from netsh http show urlacl (shapes from real SSRS 2019/2022, 2016 named instance, PBIRS on 8080, a translated netsh).
string acl2022 = "URL Reservations:\r\n-----------------\r\n\r\n    Reserved URL            : http://+:80/ReportServer/\r\n        User: NT SERVICE\\SQLServerReportingServices\r\n\r\n    Reserved URL            : http://+:80/Reports/\r\n        User: NT SERVICE\\SQLServerReportingServices\r\n";
Check(ReportServerSetting.FromUrlAcl(acl2022, "ULTRA") == "http://ULTRA/ReportServer", "SSRS 2022 default: http://ULTRA/ReportServer (portal /Reports ignored)");
Check(ReportServerSetting.FromUrlAcl("    Reserved URL : http://+:80/ReportServer_SQLEXPRESS/\r\n", "SRV") == "http://SRV/ReportServer_SQLEXPRESS", "SSRS 2016 named instance path kept");
Check(ReportServerSetting.FromUrlAcl("    URL reservada : https://wms.client.com:443/ReportServer/\r\n    URL reservada : http://+:8080/ReportServer/\r\n", "SRV") == "http://SRV:8080/ReportServer", "HTTP preferred, port kept, any netsh language");
Check(ReportServerSetting.FromUrlAcl("    Reserved URL : https://+:443/ReportServer/\r\n", "SRV") == "https://SRV/ReportServer", "HTTPS only: used");
Check(ReportServerSetting.FromUrlAcl("    Reserved URL : http://+:80/Temporary_Listen_Addresses/\r\n", "SRV") is null, "no Report Server: null (setting left alone)");
Check(ReportServerSetting.UpsertSql.Contains("= N''") && !ReportServerSetting.UpsertSql.Contains("@overwrite"), "SSRS URL only fills an empty setting, never replaces one");

Check(CustodianToken.UpsertSql.Contains("N'GRANITECUSTODIAN', N'Granite.Custodian'"), "upsert looks under both application names");
Check(CustodianToken.UpsertSql.Contains("@overwrite = 1 OR"), "upsert keeps an existing token unless told to overwrite");
Check(CustodianToken.DescribeResult(0, 1, 0, true).Contains("added"), "result text: inserted");
Check(CustodianToken.DescribeResult(1, 0, 1, true).Contains("1 Token setting updated"), "result text: updated");
Check(CustodianToken.DescribeResult(1, 0, 0, false).Contains("left as it is"), "result text: existing token kept");

Console.WriteLine();
Console.WriteLine("=== 14. Installing alongside: free ports, site names, Windows reserved ranges ===");
var alDefaults = GraniteComponent.CoreStack.Select(c => (c.Key, c.DefaultPort)).ToList();

// Nothing installed yet: the defaults are kept.
var alEmpty = new PortUse(Array.Empty<IisSite>(), Array.Empty<int>(), Array.Empty<PortRange>());
var alP0 = PortPlanner.Suggest(alDefaults, alEmpty.IsFree);
Check(GraniteComponent.CoreStack.All(c => alP0[c.Key] == c.DefaultPort), "empty server: default ports kept");

// V6 on the defaults (Ultra's sites from section 10): the whole block moves up by 100.
var alOnUltra = new PortUse(ultra, ultra.SelectMany(s => s.Bindings).Select(b => b.Port), Array.Empty<PortRange>());
var alP1 = PortPlanner.Suggest(alDefaults, alOnUltra.IsFree);
Check(alP1[GraniteComponent.WebDesktop] == 40199 && alP1[GraniteComponent.BusinessApi] == 40181 && alP1[GraniteComponent.Custodian] == 40182 && alP1[GraniteComponent.ProcessApp] == 40186,
    $"V6 on the defaults: V7 gets 40199/40181/40182/40186 ({string.Join("/", alP1.Values)})");
Check(alOnUltra.WhyTaken(40099)!.Contains("Granite WebDesktop"), "a taken port names the IIS site holding it");

// One port of the +100 block taken by another program: the next whole block (+200) is used.
var alP2 = PortPlanner.Suggest(alDefaults, new PortUse(ultra, ultra.SelectMany(s => s.Bindings).Select(b => b.Port).Append(40181), Array.Empty<PortRange>()).IsFree);
Check(alP2.Values.All(p => p >= 40280 && p <= 40299), $"+100 block partly taken: the +200 block is used ({string.Join("/", alP2.Values)})");

// Windows reserves 40000-40999 (Hyper-V/WSL style): every block is blocked, so ports are picked one by one above it.
var alReservedUse = new PortUse(ultra, Array.Empty<int>(), new[] { new PortRange(40000, 40999) });
var alP3 = PortPlanner.Suggest(alDefaults, alReservedUse.IsFree);
Check(alP3.Values.All(p => p >= 41000 && p <= PortPlanner.SafeMax) && alP3.Values.Distinct().Count() == 4, $"reserved range: four distinct ports above it ({string.Join("/", alP3.Values)})");
Check(alReservedUse.WhyTaken(40500)!.Contains("reserved by Windows"), "a port in a reserved range says so");

// Replacing the V6 sites frees their ports.
var alReplacing = new PortUse(ultra, ultra.SelectMany(s => s.Bindings).Select(b => b.Port), Array.Empty<PortRange>(), ultra.Select(s => s.Name));
Check(alReplacing.IsFree(40099) && alReplacing.IsFree(40080), "sites being replaced give their ports back");
Check(!alReplacing.IsFree(80) && !alOnUltra.IsFree(50000), "ports below 1024 or above 49151 are never suggested");

// netsh output, as Windows prints it.
string alNetshOut = "\r\nProtocol tcp Port Exclusion Ranges\r\n\r\nStart Port    End Port\r\n----------    --------\r\n      5357        5357\r\n     50000       50059     *\r\n     40180       40279\r\n\r\n* - Administered port exclusions.\r\n";
var alParsed = PortPlanner.ParseExcludedRanges(alNetshOut);
Check(alParsed.Count == 3 && alParsed[1] == new PortRange(50000, 50059) && alParsed[2] == new PortRange(40180, 40279), $"netsh excluded ranges parsed, administered (*) ones included ({string.Join(", ", alParsed)})");
Check(PortPlanner.ParseExcludedRanges("").Count == 0, "no netsh output: no ranges");
var alDodge = PortPlanner.Suggest(alDefaults, new PortUse(ultra, ultra.SelectMany(s => s.Bindings).Select(b => b.Port), alParsed).IsFree);
Check(alDodge.Values.All(p => p < 40180 || p > 40279) && !alDodge.Values.Any(p => ultra.Any(s => s.Bindings.Any(b => b.Port == p))), $"suggestion steps around both V6 and the reserved block ({string.Join("/", alDodge.Values)})");

// Pre-flight blocks a reserved port too.
var alRctx = new InstallContext();
alRctx.Sites[GraniteComponent.WebDesktop].Port = 40200;
var alRcheck = SiteConflictCheck.Evaluate(Array.Empty<IisSite>(), new HashSet<int>(), alRctx, new[] { new PortRange(40150, 40250) });
Check(alRcheck.Errors.Count == 1 && alRcheck.Errors[0].Contains("reserved by Windows"), "pre-flight: a port in a Windows reserved range is an error");

// Site names.
var alBaseNames = GraniteComponent.CoreStack.Select(c => c.DefaultSiteName).ToList();
Check(PortPlanner.SuggestNameSuffix(alBaseNames, new[] { "Default Web Site" }, @"C:\x\Granite V7.0.zip") == "", "no Granite sites yet: names unchanged");
Check(PortPlanner.SuggestNameSuffix(alBaseNames, ultra.Select(s => s.Name), @"C:\Users\izakm\Documents\Granite WMS\Granite V7.0.zip") == " V7", "V6 installed, V7 release: suffix \" V7\"");
Check(PortPlanner.SuggestNameSuffix(alBaseNames, ultra.Select(s => s.Name).Concat(alBaseNames.Select(n => n + " V7")), "Granite V7.0") == " 2", "V7 names taken too: \" 2\"");
Check(PortPlanner.SuggestNameSuffix(alBaseNames, ultra.Select(s => s.Name), @"D:\release") == " 2", "no version in the release name: \" 2\"");
Check(PortPlanner.ReleaseVersion(@"C:\Granite WMS\Granite V6.0\") == "6" && PortPlanner.ReleaseVersion(null) is null, "release version read from a folder name, trailing slash and all");

// Profiles keep the choice; replace is still never restored.
var alActx = new InstallContext { InstallAlongside = true, ReplaceExistingSites = true };
var alAback = new InstallContext();
InstallProfile.FromJson(InstallProfile.From(alActx, "test").ToJson()).ApplyTo(alAback);
Check(alAback.InstallAlongside && !alAback.ReplaceExistingSites, "profile keeps \"install alongside\", never \"replace\"");

Console.WriteLine();
Console.WriteLine("=== 15. Add-ons: Scheduler, label printing (ZPL / BarTender), Telemetry (v0.8.0) ===");
Check(GraniteComponent.Get(GraniteComponent.WebDesktop).DefaultPort == 40099 && GraniteComponent.Get(GraniteComponent.ProcessApp).DefaultPort == 40086,
      "default ports: Web Desktop 40099, Process App 40086");
Check(GraniteComponent.Get(GraniteComponent.LabelPrinting).DefaultPort == 40092 && GraniteComponent.Get(GraniteComponent.Scheduler).DefaultPort == 40093,
      "default ports: Label Printing 40092 (the release's BarTender endpoint), Scheduler 40093");
Check(GraniteComponent.AllSites.Select(c => c.DefaultPort).Distinct().Count() == GraniteComponent.AllSites.Count, "every site has its own default port");
var aoDefaults = new InstallContext();
Check(aoDefaults.InstallScheduler && aoDefaults.LabelPrinting == LabelPrintingProvider.Zpl && aoDefaults.InstallTelemetry, "everything on by default (Scheduler, ZPL label printing, Telemetry)");
Check(aoDefaults.EnabledComponents.Select(c => c.Key).SequenceEqual(GraniteComponent.AllSites.Select(c => c.Key)), "default install: six IIS sites, core stack first");

// The add-on apps' own config, rewritten against the real shipped files.
string? schedPath = File.Exists(ReleaseLayout.Resolve(release, "GraniteScheduler", "appsettings.json")) ? ReleaseLayout.Resolve(release, "GraniteScheduler", "appsettings.json") : null;
string? zplPath = File.Exists(ReleaseLayout.Resolve(release, "GraniteLabelPrintingZPL", "appsettings.json")) ? ReleaseLayout.Resolve(release, "GraniteLabelPrintingZPL", "appsettings.json") : null;
if (schedPath is not null)
{
    var sch = Rewrite(GraniteComponent.Scheduler, out _);
    Check(new SqlClientBuilder(ConnStr(sch, "GraniteConnection")).InitialCatalog == "GraniteLive" && new SqlClientBuilder(ConnStr(sch, "GraniteConnection")).Password == "p@ss;w\"rd",
          "Scheduler: GraniteConnection points at this database and login");
    var schOrigins = sch["AllowedOrigins"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
    Check(!schOrigins.Contains("*") && schOrigins.Contains("https://localhost:40099") && schOrigins.Contains("https://192.168.1.50:40093"), "Scheduler: CORS is Web Desktop and itself, never the shipped \"*\"");
    Check(sch["Coravel"]?["Queue"] is not null && sch["Telemetry"]?["ServiceName"]?.GetValue<string>() == "scheduler", "Scheduler: Coravel and Telemetry sections carried over");
}
else Console.WriteLine("  (no GraniteScheduler in this release, skipped)");
if (zplPath is not null)
{
    var zpl = Rewrite(GraniteComponent.LabelPrinting, out _);
    Check(new SqlClientBuilder(ConnStr(zpl, "CONNECTION")).InitialCatalog == "GraniteLive", "Label Printing (ZPL): CONNECTION points at this database");
    var zplOrigins = zpl["AllowedOrigins"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
    Check(!zplOrigins.Contains("*") && zplOrigins.All(o => o.EndsWith(":40099") || o.EndsWith(":40086")) && zplOrigins.Contains("https://srv01:40086"),
          "Label Printing (ZPL): CORS is Web Desktop and Process App only, never \"*\"");
    Check(zpl["DefaultLabelPath"]!.GetValue<string>() == ctx.LabelFolder && ctx.LabelFolder.EndsWith(Path.DirectorySeparatorChar), $"Label Printing (ZPL): DefaultLabelPath = {ctx.LabelFolder}");
    Check(zpl["DefaultTrackingEntityLabel"]?["LabelName"]?.GetValue<string>() == "TrackingEntity.zpl" && zpl.ContainsKey("PrinterName"), "Label Printing (ZPL): label templates and printer kept as shipped");
}
else Console.WriteLine("  (no GraniteLabelPrintingZPL in this release, skipped)");

var paZ = Rewrite(GraniteComponent.ProcessApp, out _);
Check(paZ["LabelPrintingEndPoint"]!.GetValue<string>() == "https://192.168.1.50:40092/", "Process App: LabelPrintingEndPoint = the ZPL site");

ctx.LabelPrinting = LabelPrintingProvider.BarTender;
Check(!ctx.IsEnabled(GraniteComponent.LabelPrinting) && !ctx.EnabledComponents.Any(c => c.Key == GraniteComponent.LabelPrinting), "BarTender: no Label Printing IIS site");
Check(Rewrite(GraniteComponent.WebDesktop, out _)["URL_LabelPrint"]!.GetValue<string>() == "http://192.168.1.50:40092/", "BarTender: URL_LabelPrint is the service over HTTP");
ctx.LabelPrinting = LabelPrintingProvider.None;
Check(Rewrite(GraniteComponent.WebDesktop, out _)["URL_LabelPrint"]!.GetValue<string>() == "" && Rewrite(GraniteComponent.ProcessApp, out _)["LabelPrintingEndPoint"]!.GetValue<string>() == "",
      "no label printing: URL_LabelPrint and LabelPrintingEndPoint empty");
ctx.LabelPrinting = LabelPrintingProvider.Zpl;

ctx.CollectorPort = 4400;
var keysWithTelemetry = new[] { GraniteComponent.BusinessApi, GraniteComponent.Custodian, GraniteComponent.ProcessApp }
    .Concat(schedPath is null ? Array.Empty<string>() : new[] { GraniteComponent.Scheduler })
    .Concat(zplPath is null ? Array.Empty<string>() : new[] { GraniteComponent.LabelPrinting });
Check(keysWithTelemetry.All(k => Rewrite(k, out _)["Telemetry"]?["CollectorEndpoint"]?.GetValue<string>() == "http://localhost:4400"), "Telemetry on: every app reports to the chosen collector port on localhost");
ctx.InstallTelemetry = false;
Check(Rewrite(GraniteComponent.BusinessApi, out _)["Telemetry"]?["CollectorEndpoint"]?.GetValue<string>() == "http://localhost:4317", "Telemetry off: the shipped CollectorEndpoint is kept");
ctx.InstallTelemetry = true;
ctx.CollectorPort = AddOnServices.CollectorDefaultPort;

// BarTender builds and config.
var btVersions = AddOnServices.BarTenderVersions(release);
Console.WriteLine($"  BarTender builds: {string.Join(", ", btVersions)}");
Check(AddOnServices.VersionSortKey("BT2019R10").CompareTo(AddOnServices.VersionSortKey("BT2019R6")) > 0 && AddOnServices.VersionSortKey("BT2020").CompareTo(AddOnServices.VersionSortKey("BT2019R10")) > 0,
      "BarTender versions sort by year then release number (BT2019R6 < BT2019R10 < BT2020)");
if (btVersions.Count > 0)
{
    Check(ctx.EffectiveBarTenderVersion == btVersions[^1], $"BarTender: newest build by default ({btVersions[^1]})");
    string btConfigPath = Path.Combine(ctx.BarTenderReleasePath, AddOnServices.BarTenderExe + ".config");
    string btShipped = File.ReadAllText(btConfigPath);
    var btResult = AddOnConfig.ApplyBarTenderConfig(btShipped, ctx);
    var btDoc = System.Xml.Linq.XDocument.Parse(btResult.Json);
    string? btConn = btDoc.Root!.Element("connectionStrings")!.Elements("add").First(e => (string?)e.Attribute("name") == "CONNECTION").Attribute("connectionString")?.Value;
    var btBuilder = new SqlClientBuilder(btConn);
    Check(btBuilder.Password == "p@ss;w\"rd" && btBuilder.DataSource == @"SRV01\SQL2022" && btBuilder.InitialCatalog == "GraniteLive", "BarTender config: connection string (password with ; and \" survives the XML attribute)");
    string? Setting(string key) => btDoc.Root!.Element("appSettings")!.Elements("add").FirstOrDefault(e => (string?)e.Attribute("key") == key)?.Attribute("value")?.Value;
    Check(Setting("EndPoint") == "http://+:40092/", "BarTender config: listens on every address, port 40092");
    Check(Setting("DefaultLabelPath") == ctx.LabelFolder && Setting("DefaultTrackingEntityLabel") == "TrackingEntity.btw", "BarTender config: label folder set, label names kept");
    Check(btResult.Json.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>"), "BarTender config: declared UTF-8 (it's saved as UTF-8)");
    int Redirects(string xml) => System.Text.RegularExpressions.Regex.Matches(xml, "<bindingRedirect").Count;
    Check(Redirects(btResult.Json) == Redirects(btShipped) && Redirects(btShipped) > 0, $"BarTender config: all {Redirects(btShipped)} binding redirects kept");
    Check(!btResult.Json.Contains("w1sd0m"), "BarTender config: the release's sample password is gone");
}
else Console.WriteLine("  (no BarTender builds in this release, skipped)");
Check(AddOnConfig.ScCreate(AddOnServices.BarTenderServiceName, @"C:\Program Files\GraniteWMS\GraniteLabelPrintingBartender\Granite.LabelPrinting.exe", "x")
        .SequenceEqual(new[] { "create", "Granite Label Printing Service", "binPath=", "\"C:\\Program Files\\GraniteWMS\\GraniteLabelPrintingBartender\\Granite.LabelPrinting.exe\"", "start=", "delayed-auto", "DisplayName=", "x" }),
      "sc create: option= and value as separate arguments, the path quoted inside binPath");

// Telemetry config.
string esYmlPath = Path.Combine(ctx.TelemetryReleasePath, "Elasticsearch", "config", "elasticsearch.yml");
if (File.Exists(esYmlPath))
{
    string esShipped = File.ReadAllText(esYmlPath);
    string esYml = AddOnConfig.ApplyElasticsearchYml(esShipped, 9201);
    var live = esYml.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => !l.TrimStart().StartsWith('#') && l.Trim().Length > 0).ToList();
    Check(live.Count(l => l.StartsWith("http.port:")) == 1 && live.Contains("http.port: 9201"), "elasticsearch.yml: one http.port line, the chosen port");
    Check(live.Contains("network.host: 127.0.0.1"), "elasticsearch.yml: bound to 127.0.0.1 (security is off in the shipped config)");
    Check(esYml.Contains("#http.port: 9200") && esShipped.Split('\n').Length + 2 == esYml.Split('\n').Length, "elasticsearch.yml: comments kept, two lines added");
    Check(AddOnConfig.ApplyElasticsearchYml(esYml, 9202).Split('\n').Length == esYml.Split('\n').Length && AddOnConfig.ApplyElasticsearchYml(esYml, 9202).Contains("http.port: 9202"),
          "elasticsearch.yml: applying again updates in place (safe on reinstall)");
    Check(esYml.Contains("\r\n") == esShipped.Contains("\r\n"), "elasticsearch.yml: line endings kept");
    string installPs1 = File.ReadAllText(Path.Combine(ctx.TelemetryReleasePath, "install.ps1"));
    Check(installPs1.Contains("granite-elasticsearch-x64") && installPs1.Contains("granite-jaeger-collector") && installPs1.Contains("granite-jaeger-ui"),
          "service names match the release's install.ps1");
}
else Console.WriteLine("  (no GraniteTelemetry in this release, skipped)");
Check(AddOnConfig.MemoryOptions("2g") == "-Xms2g\r\n-Xmx2g\r\n", "memory.options: -Xms and -Xmx the same");
foreach (var (heap, ok) in new[] { ("1g", true), ("512m", true), ("256m", true), ("31g", true), ("100m", false), ("32g", false), ("1 g", false), ("1gb", false), ("", false) })
    Check(AddOnServices.IsValidHeap(heap) == ok, $"heap \"{heap}\" {(ok ? "accepted" : "refused")}");
var hostPorts = AddOnConfig.CollectorArguments(ctx).Concat(AddOnConfig.QueryArguments(ctx)).Where(a => a.Contains("host-port=")).ToList();
Check(hostPorts.Count == 8 && hostPorts.All(a => a.Split('=')[1].StartsWith("127.0.0.1:")), "Jaeger: all 8 listeners (OTLP gRPC/HTTP, legacy gRPC/HTTP, collector admin, UI, query gRPC, query admin) on 127.0.0.1");
Check(AddOnConfig.CollectorArguments(ctx).Contains("--collector.otlp.grpc.host-port=127.0.0.1:4317") && AddOnConfig.QueryArguments(ctx).Contains("--query.http-server.host-port=127.0.0.1:16686"),
      "Jaeger: OTLP on 4317 and the UI on 16686 by default");
Check(AddOnConfig.CollectorArguments(ctx).Contains("--es.server-urls=http://127.0.0.1:9200"), "Jaeger: talks to Elasticsearch on loopback");
var nssmCalls = AddOnConfig.NssmInstall("svc", "Svc", "desc", @"C:\T\Jaeger\jaeger-collector.exe", new[] { "--a=1" }, @"C:\T\Jaeger", "jaeger-collector");
Check(nssmCalls[0].SequenceEqual(new[] { "install", "svc", @"C:\T\Jaeger\jaeger-collector.exe", "--a=1" }), "nssm install: service, program, then its arguments");
Check(nssmCalls.Any(c => c.SequenceEqual(new[] { "set", "svc", "DependOnService", AddOnServices.ElasticsearchService }))
      && nssmCalls.Any(c => c.SequenceEqual(new[] { "set", "svc", "AppEnvironmentExtra", "SPAN_STORAGE_TYPE=elasticsearch" }))
      && nssmCalls.Any(c => c[2] == "AppRotateFiles"), "nssm: depends on Elasticsearch, Elasticsearch storage, rotated logs");
Check(AddOnConfig.RolloverAlreadyDone("... resource_already_exists_exception ...") && !AddOnConfig.RolloverAlreadyDone("connection refused"), "rollover init: \"already exists\" is fine, anything else isn't");

// Pre-flight rules for the add-on services.
var noServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var noPorts = new HashSet<int>();
var aoCtx = new InstallContext { ReleaseFolder = release, PublicHost = "192.168.1.50" };
bool releaseHasAll = schedPath is not null && zplPath is not null && File.Exists(esYmlPath);
var aoClean = AddOnConflictCheck.Evaluate(noServices, noPorts, aoCtx);
if (releaseHasAll) Check(aoClean.Errors.Count == 0 && aoClean.Warnings.Count == 0, $"add-ons on a clean server: nothing blocks ({string.Join(" | ", aoClean.Errors)})");
var telemetryHere = new HashSet<string>(AddOnServices.TelemetryServices, StringComparer.OrdinalIgnoreCase);
var esListening = new HashSet<int> { 9200, 4317, 16686 };
var aoExists = AddOnConflictCheck.Evaluate(telemetryHere, esListening, aoCtx);
Check(aoExists.Errors.Any(e => e.Contains("granite-elasticsearch-x64") && e.Contains("Replace")), "Telemetry services already there: blocks, and says to tick Replace");
aoCtx.ReplaceExistingSites = true;
var aoReplace = AddOnConflictCheck.Evaluate(telemetryHere, esListening, aoCtx);
Check(!aoReplace.Errors.Any(e => e.Contains("Telemetry") || e.Contains("9200") || e.Contains("4317")) && aoReplace.Warnings.Any(w => w.Contains("Telemetry")),
      "Telemetry services with Replace ticked: a warning, and their own ports don't count as taken");
aoCtx.ReplaceExistingSites = false;
aoCtx.InstallAlongside = true;
Check(AddOnConflictCheck.Evaluate(telemetryHere, esListening, aoCtx).Errors.Any(e => e.Contains("Untick Telemetry")), "alongside, Telemetry already there: says to untick it (one per server)");
aoCtx.InstallAlongside = false;
Check(AddOnConflictCheck.Evaluate(noServices, new HashSet<int> { 9200 }, aoCtx).Errors.Any(e => e.Contains("9200") && e.Contains("another program")), "Elasticsearch port in use by something else: blocks");
aoCtx.ElasticsearchMemory = "lots";
Check(AddOnConflictCheck.Evaluate(noServices, noPorts, aoCtx).Errors.Any(e => e.Contains("memory")), "bad Elasticsearch memory: blocks");
aoCtx.ElasticsearchMemory = "1g";
aoCtx.JaegerUiPort = 9200;
Check(AddOnConflictCheck.Evaluate(noServices, noPorts, aoCtx).Errors.Any(e => e.Contains("both")), "two Telemetry listeners on one port: blocks");
aoCtx.JaegerUiPort = 16686;
aoCtx.LabelPrinting = LabelPrintingProvider.BarTender;
aoCtx.BarTenderPort = 40099;
Check(AddOnConflictCheck.Evaluate(noServices, noPorts, aoCtx).Errors.Any(e => e.Contains("40099") && e.Contains("another component")), "BarTender port the same as Web Desktop's: blocks");
aoCtx.BarTenderPort = 40092;
if (btVersions.Count > 0)
{
    Check(!AddOnConflictCheck.Evaluate(noServices, noPorts, aoCtx).Errors.Any(e => e.Contains("BarTender")), "BarTender with the release's newest build: nothing blocks");
    aoCtx.BarTenderVersion = "BT1999";
    Check(AddOnConflictCheck.Evaluate(noServices, noPorts, aoCtx).Errors.Any(e => e.Contains("BT1999")), "BarTender build not in the release: blocks");
    aoCtx.BarTenderVersion = "";
}
var btHere = new HashSet<string> { AddOnServices.BarTenderServiceName };
Check(AddOnConflictCheck.Evaluate(btHere, new HashSet<int> { 40092 }, aoCtx).Errors.Any(e => e.Contains(AddOnServices.BarTenderServiceName)), "BarTender service already there: blocks without Replace");
var emptyRelease = new InstallContext { ReleaseFolder = Path.Combine(Path.GetTempPath(), "gw-no-such-release") };
Check(AddOnConflictCheck.Evaluate(noServices, noPorts, emptyRelease).Errors.Count(e => e.Contains("release has no")) == 3, "add-ons missing from the release: Scheduler, Label Printing and Telemetry each named");

// Profiles keep the add-ons; an old profile leaves the defaults alone.
var aoSave = new InstallContext { LabelPrinting = LabelPrintingProvider.BarTender, BarTenderVersion = "BT2019R6", BarTenderPort = 40192, InstallTelemetry = false, ElasticsearchMemory = "2g", JaegerUiPort = 16700 };
aoSave.InstallScheduler = false;
var aoBack = new InstallContext();
InstallProfile.FromJson(InstallProfile.From(aoSave, "test").ToJson()).ApplyTo(aoBack);
Check(aoBack.LabelPrinting == LabelPrintingProvider.BarTender && aoBack.BarTenderVersion == "BT2019R6" && aoBack.BarTenderPort == 40192 && !aoBack.InstallTelemetry
      && aoBack.ElasticsearchMemory == "2g" && aoBack.JaegerUiPort == 16700 && !aoBack.InstallScheduler, "profile round-trips the add-on choices");
var oldBack = new InstallContext();
InstallProfile.FromJson("{\"SqlServer\":\"OLD\",\"Sites\":{\"ProcessApp\":{\"Enabled\":true,\"SiteName\":\"Granite Process App\",\"Port\":40080}}}").ApplyTo(oldBack);
Check(oldBack.InstallTelemetry && oldBack.LabelPrinting == LabelPrintingProvider.Zpl && oldBack.InstallScheduler && oldBack.Sites[GraniteComponent.ProcessApp].Port == 40080,
      "a profile from before v0.8.0: add-ons keep their defaults, its own ports are kept");

// Certificate installer script for client PCs (v0.12.0).
string trustScript = CertificateTrustScript.Build("Granite WMS.cer");
Check(trustScript.Contains("certutil -addstore -f Root \"%~dp0Granite WMS.cer\"") && trustScript.StartsWith("@echo off\r\n"), "certificate script: adds the .cer beside it to Trusted Root");
Check(trustScript.Contains("net session") && trustScript.Contains("Run as administrator"), "certificate script: says so when it isn't run as administrator");
Check(trustScript.All(ch => ch < 128), "certificate script: plain ASCII, so cmd.exe reads it in any code page");
Check(CertificateTrustScript.Build("100% Granite.cer").Contains("%~dp0100%% Granite.cer"), "certificate script: a % in the file name is kept literal");
bool scriptRefused = false;
try { CertificateTrustScript.Build("..\\evil\".cer"); } catch (ArgumentException) { scriptRefused = true; }
Check(scriptRefused, "certificate script: only a bare file name is accepted");

// Restart-the-browser notice at the end of an install (v0.13.0).
Check(InstallNotices.BrowserRestartNotice(new InstallContext())!.Contains("Close every browser window"), "new self-signed certificate: the finish box says to restart the browser");
Check(InstallNotices.BrowserRestartNotice(new InstallContext { DryRun = true }) is null, "dry run: no restart notice (nothing was installed)");
Check(InstallNotices.BrowserRestartNotice(new InstallContext { CertMode = CertificateMode.UseExisting }) is null, "existing certificate: no restart notice");

Console.WriteLine();
Console.WriteLine($"{passes} passed, {failures} failed.");
return failures == 0 ? 0 : 1;

/// <summary>IProgress that reports synchronously (Progress&lt;T&gt; posts to the thread pool, so a check right after could miss values).</summary>
sealed class SyncProgress : IProgress<int>
{
    private readonly Action<int> _report;
    public SyncProgress(Action<int> report) => _report = report;
    public void Report(int value) => _report(value);
}
