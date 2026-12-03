# GraniteWMS Toolkit

One install for the GraniteWMS installer tools. A dashboard shows what's on the server and opens the right module: Install GraniteWMS, Deploy BI reporting, Deploy NiFi integration, plus DB Switcher as an optional developer tool. All of them share one core library and ship as one signed MSI.

> **Status (v0.2.0, 2026-10-02): NiFi Deploy added as a module; not yet run on Windows.**
> NiFi Deploy, the launcher changes and the shared-core changes were compiled with the C# compiler (Roslyn) against the .NET 8 reference assemblies and the Windows Forms and SqlClient assemblies from the 0.1.1 build: **0 warnings, 0 errors** for Core, UI, the dashboard, Attach and NiFi Deploy. Not yet built with `dotnet build` (no SDK or NuGet access in that session). Harnesses: Core **21/0**, Launcher **58/0**, NiFi Deploy **112/0**.
> NiFi Deploy's NiFi side was run for real against NiFi 2.11.0 (Linux, Java 25): its edits to the shipped nifi.cmd, nifi.properties and bootstrap.conf, the credentials tool with quotes, & and ! in the password, the certificate pin, sign-in, flow upload, parameters, NiFi's own SQL connection check, enable, start and clean-up. The Windows parts (NSSM, the service, ACLs) and the SQL deployment against a real Granite database are still to do. See "Confirm on the next run".
>
> **v0.1.0 (2026-10-01): launcher, packaging and security work done; not yet run on Windows.**
> All 12 projects build with **0 warnings, 0 errors**. Harnesses: Core **21/0**, Launcher **50/0**, DB Switcher **275/0**, Install Wizard **165/0** (V6.0 release), BI Deploy **218/0** (real BI scripts).
> The dashboard was published as a self-contained win-x64 build and run under Wine: it read the machine, showed every module and started the Install Wizard through the signature check. Wine isn't Windows, so the first real run, the MSI build (WiX can't be downloaded here) and signing are still to do. See "Confirm on the next run".

Security design and the release checklist are in [SECURITY.md](SECURITY.md).

## What's in it

| Project | What it is |
|---|---|
| `src/GraniteToolkit` | The dashboard and launcher, `GraniteToolkit.exe` |
| `src/Granite.Toolkit.Core` | Shared code: processes, logging, IIS commands, SQL instance discovery, Granite install discovery, prerequisite checks, signature and folder security |
| `src/Granite.Toolkit.UI` | Shared Windows Forms wizard base class |
| `src/GraniteInstallWizard` | Core stack installer, v0.13.0 |
| `src/GraniteAddressTool` | Change server address, v0.2.0 |
| `src/GraniteCustodianTool` | Custodian token: applies a Custodian.md and recycles Custodian, v0.1.0 |
| `src/GraniteRemoveTool` | Remove an install: sites, app pools, bindings, firewall rules, services and files, optionally the database, v0.2.0 |
| `src/GraniteBiDeployWizard` | BI deployment wizard, v1.6.1 |
| `src/GraniteNiFiDeploy` | NiFi Deploy: Apache NiFi and the Granite CSV import, v0.1.0 |
| `src/GraniteDbSwitcher` | Developer tool, v0.2.0 |
| `tests/Harness.*` | Logic harnesses that run with only the .NET SDK |
| `installer/` | The WiX MSI (Package.wxs; the file list is generated at build time) |
| `build/` | `Publish.ps1` (the release build) and `Signing.psm1` |

## The dashboard

`GraniteToolkit.exe` (Start menu: GraniteWMS Toolkit) runs as administrator and shows two things.

- **This server (read-only):** IIS and URL Rewrite, the ASP.NET Core 8 Hosting Bundle, local SQL Server instances, each GraniteWMS install found in IIS with its version and apps, Granite Attach, and the BI sync scheduled task. "Copy summary" copies it as text for a ticket or email.
- **Tools:** a tile for each module installed next to it, with a line about this server ("No GraniteWMS install found. Start here.", "Already installed", and so on). Opening a module checks its signature first. One module runs at a time, and the status refreshes when it closes.

Banners at the top flag a development (unsigned) build, a toolkit running from a folder ordinary users can change, or a log folder that couldn't be secured.

The launcher log is in `C:\ProgramData\Granite Toolkit\Logs`.

## NiFi Deploy

Installs Apache NiFi 2.x as a Windows service and sets up the Granite CSV import, end to end, from one wizard: a client system drops a CSV into `Inbound\<Feed>` and it lands in Granite, validated and audited. The design (staging tables, one import log, insert/update procs) comes from the NiFiDeploy project; this module is how it gets onto a server.

| Step | What you give it |
|---|---|
| 1. Install media | A folder, or a bundle zip, holding the NiFi 2.x zip, a JDK 21+ zip for Windows x64, NSSM, and the Microsoft SQL Server JDBC driver. Each zip is opened and checked (NiFi version, Java version from the JDK's release file, 64-bit nssm.exe, the right jre driver jar). Nothing is downloaded. |
| 2. NiFi service | Install folder, service name, port, heap, the NiFi sign-in, the import folder and (optional) the Windows account that drops files. Port, service name and folder clashes are checked here. |
| 3. Granite database | Server, sign-in and database. Test connection checks mixed-mode auth, permission to create logins and objects, and that it's a Granite database. Choose the feeds (MasterItem, TradingPartner, SalesOrder, PurchaseOrder); the order Type, Status and Site are offered from the values already in `dbo.Document`. |
| 4. Review and install | One button. |

What Install does, in order (SQL first, because that's where permissions usually fail and nothing on disk has changed yet):
1. Runs the framework and feed scripts (embedded in the exe) and creates or resets NiFi's SQL login with a random 32-character password, in role `Custom_NiFiImport` only.
2. Extracts NiFi and the JDK, writes `nifi-env.cmd`, removes `start /MIN` from `nifi.cmd`, sets the port and heap, sets the single-user login, copies the JDBC driver.
3. Creates `Inbound\<Feed>`, `Archive` and `Error`, admin-only, plus Modify on Inbound for the drop account.
4. Installs the NSSM service (automatic start), starts it and waits for the port.
5. Through NiFi's REST API: signs in, uploads the Granite CSV Import flow, sets its parameters (the SQL password as a sensitive value), has NiFi test its SQL connection, enables the services and starts the flow.
6. Writes a deployment record without passwords to `C:\ProgramData\Granite NiFi Deploy\Deployments`, and the full log to `...\Logs`.

If steps 2 to 4 fail, the service and NiFi folder this run created are removed, so the wizard can simply be run again. If NiFi can't reach SQL Server yet (TCP/IP off, SQL Browser off for a named instance, firewall), the install still finishes and the log says what to fix; imports retry on their own.

## Building

On Windows with the .NET 8 SDK or later:

| Command | Does |
|---|---|
| `Build-And-Test.cmd` | Builds everything and runs the harnesses that need no extra data |
| `Install-Local.cmd` | Installs the newest built MSI on this machine with DB Switcher, getting past the DisableMSI policy for the install only |
| `Run-DbSwitcher.cmd` | Builds DB Switcher and starts it, without installing anything |
| `Publish.cmd` | Development build in `artifacts\release\<version>`: unsigned MSI, portable zip, checksums |
| `Publish.cmd -Sign ArtifactSigning -Publisher "Exact Company Name"` | Signed release (setup in SECURITY.md) |
| `Publish.cmd -Sign CertificateStore -CertificateThumbprint <sha1> -TimestampUrl <url> -Publisher "..."` | Signed with a certificate in the Windows store, e.g. on a hardware token |

What `build\Publish.ps1` does, stopping at the first problem:
1. Checks for uncommitted changes (signed releases only) and for packages with known vulnerabilities.
2. Builds the solution and runs the harnesses.
3. Publishes the five apps, self-contained for win-x64, as normal files rather than single-file exes. Then merges them into one folder, stopping if two modules ship different copies of a file.
4. Signs and timestamps every exe and dll that isn't already signed, then verifies all of them.
5. Builds the MSI from the signed files, signs it and verifies it.
6. Writes the portable zip (without DB Switcher), `SHA256SUMS.txt` and `build-info.json`.

The MSI build downloads the WiX v5 SDK from NuGet the first time. WiX v5 is free under its MS-RL licence. WiX v6 and later ask commercial users to pay the Open Source Maintenance Fee, so staying on v5 is deliberate until that's decided.

Package versions are all in `Directory.Packages.props`. Module versions stay in each module's csproj, and the toolkit and MSI version is in `src/GraniteToolkit/GraniteToolkit.csproj`.

## Installing

- **Client server:** run `GraniteToolkit-x.y.z.msi`. It installs to `C:\Program Files\Granite Toolkit`, adds a Start menu shortcut, and creates an admin-only `C:\ProgramData\Granite Toolkit`.
- **Developer machine:** double-click `Install-Local.cmd`. It installs the newest MSI in `artifacts\release` with DB Switcher (`ADDLOCAL=ALL`), checks it against `SHA256SUMS.txt` and its signature first, and handles the error 1625 policy below for you. `-CoreOnly`, `-Msi <path>` and `-Uninstall` are optional. (By hand: `msiexec /i GraniteToolkit-x.y.z.msi ADDLOCAL=ALL`.)
- **Upgrade:** run the newer MSI. Downgrades are refused.
- **"The system administrator has set policies to prevent this installation" (error 1625):** the "Turn off Windows Installer" policy (`DisableMSI` under `HKLM\SOFTWARE\Policies\Microsoft\Windows\Installer`) blocks installs that weren't deployed through policy. On a client server, ask their IT to deploy the MSI (Intune or Group Policy), or use the portable zip. On your own machine, `Install-Local.cmd` does this automatically: it sets `DisableMSI` to 0 and restarts the Windows Installer service (which holds on to the old value) only for the length of the install, then always puts the value back exactly as it was, even if the install fails. The original value is saved under `HKLM\SOFTWARE\Granite Toolkit\PendingPolicyRestore` first, so a run that's killed midway is restored by the next run. If it's still refused, the script says whether AppLocker or Software Restriction Policies are the cause. `msiexec /i ... /l*v install.log` shows which policy refused it.
- **No install allowed:** unzip the portable zip into a folder only administrators can change, such as `C:\Tools\Granite Toolkit`. The dashboard warns if the folder is writable by others.

## Testing

| Harness | Run with | Needs |
|---|---|---|
| `Harness.Core` | `dotnet run --project tests\Harness.Core -c Release` | nothing |
| `Harness.Launcher` | `dotnet run --project tests\Harness.Launcher -c Release` | nothing |
| `Harness.DbSwitcher` | `dotnet run --project tests\Harness.DbSwitcher -c Release` | nothing (optionally a folder of real appsettings files) |
| `Harness.InstallWizard` | `dotnet run --project tests\Harness.InstallWizard -c Release -- "C:\Users\izakm\Documents\Granite WMS\Granite V6.0"` | a release folder or zip |
| `Harness.BiDeploy` | `dotnet run --project tests\Harness.BiDeploy -c Release` | the BI scripts at `/tmp/harness-scripts/` (path hard-coded, as before) |
| `Harness.NiFiDeploy` | `dotnet run --project tests\Harness.NiFiDeploy -c Release` | nothing |
| NiFi Deploy, live | `dotnet run --project tests\Harness.NiFiDeploy -c Release -- live <NiFi home> <user> <password> [port]` | a running NiFi 2.x **without** the Granite flow (it refuses to touch an existing Granite CSV Import context). Uploads the flow under a test name, sets parameters, runs NiFi's SQL check, starts, then stops and deletes it |

## Changes in this version

**0.5.2** (2026-12-03)
- **DB Switcher 0.2.0: switch to a database on another SQL Server.** Found on Ultra: the install was on `ULTRA\SQL2025`, the list was loaded from `ULTRA\SQLEXPRESS`, and the switch was refused with "Cannot open database ... Login failed", because only the database name was changed and the check went looking for it on the old server. A switch now goes to the server the database list was loaded from, and rewrites the server in the connection strings as well when that is a different one. Login, password and every other part of the string stay as written; the server text is left alone when it is the same server spelled differently (`.` and `localhost`).
- Moving to another server asks first, and says what it needs: an app on a SQL login needs that login with the same password there, an app on Windows authentication needs its app pool identity to have access there.
- Before any file is touched, on the target server: the database must exist ("There is no database called X on Y" instead of a login error), login access is fixed there, and each SQL login is tried exactly as the app will use it.
- Apps on Windows authentication are no longer "checked" under the account of the person running the switcher, which said nothing about the app pool identity. The database is checked to be readable and the log says the identity's access is yours to confirm.
- The current-database dot needs the same name on the same server, so a database of the same name on another instance is no longer marked. A failed load clears the list rather than leaving another server's databases under the box.
- Harness: `ServerSwitch` checks added; DB Switcher 288/0. `SameServer` and `ConnectionStringFor` live in `AppConnectionReader` so the harness compiles the real code (it can't compile `SwitchRunner`).
- Built and released as toolkit 0.5.2 (unsigned dev build). Not yet checked on Windows: a real switch to a database on another SQL Server instance.

**0.5.1** (2026-11-16)
- **Remove an install 0.2.0: "Also drop its database and SQL login".** Asked for after the first real removal on Ultra (toolkit 0.5.0: clean, nothing of the removed install left in IIS, services, firewall rules or http.sys, the other install untouched) left the test database behind. A tick box, off by default and cleared whenever another install is picked.
- Which database is the install's own is read from its apps' connection strings. The option isn't offered when they disagree, when none can be read, when it is a system database, or when another install on the server uses the same database.
- Order: the database is checked and **backed up first** (copy-only, with checksum, into SQL Server's own backup folder), before anything at all is removed. Then the sites and services go, then the database is dropped. If something else is still connected at that point, it is not dropped: the log names who, and gives the statement to run in SSMS. The backup's path is in the log.
- The SQL login is dropped only when it is an ordinary SQL login with no server role and no user in any other database. `sa`, Windows logins, and logins used elsewhere always stay, and the log says why.
- It connects as the person running the tool (Windows authentication), never with the apps' login, and needs to own the database or be sysadmin. Confirmation needs REMOVE and the database's name typed.
- Shared core 0.4.1: `DatabaseTargets` (pure, checked in the Core harness).
- **Install Wizard 0.13.0: "restart your browser" can't be missed.** In 0.12.0 it was in the summary, in the same green as everything else, and was read past. A finished install with a new certificate now ends with a message box saying to close and reopen the browser before opening Web Desktop on the server, the status line says it too, and the to-do lines of the summary are shown in the warning colour. A dry run no longer shows the note (nothing was installed).
- Confirmed on Ultra with toolkit 0.5.0: an install with the apps on Windows authentication (existing database, app pools as a local account) signs in to Web Desktop with no SQL password anywhere.

**0.5.0** (2026-11-16, not yet built or run: written the same day as 0.4.2, without a compiler)
- **New module: Remove an install** (`GraniteRemoveTool.exe`, v0.1.0). An install has too many parts to take off a server by hand without leaving something running. Pick the install; the tool lists exactly what belongs to it and what stays, offers a dry run, and removes it after the word REMOVE is typed. It removes the IIS sites whose folders are in the install folder (the Scheduler and ZPL label printing included), their app pools, the HTTPS port bindings, the wizard's firewall rules for those ports, and the Windows services that run from the folder (BarTender label printing, Elasticsearch, the two Jaeger services). The folder is renamed to `.bak-<date>-<time>` by default, or deleted if chosen.
- What it never touches: the Granite database and its SQL login, the HTTPS certificate, the app pool account. An app pool or port that a site outside the install also uses stays. Windows' own folders (Program Files itself, inetpub, the Windows folder, a whole drive) are refused as install folders, and so is an install whose folder another site reaches into.
- Installs that the Install Wizard didn't make (no `InstallProfile.json`) are listed and marked as such. For those only the sites' own folders are renamed or deleted, never the parent folder, since the tool can't know what else is in it.
- It can be run again after a failure: the plan is rebuilt from what is on the server each time. Log: `C:\ProgramData\Granite Toolkit\Logs\remove-<date>.log`.
- **Install Wizard 0.12.0: trusting the certificate.** The summary now says to close and reopen the browser on the server before opening Web Desktop (an open browser doesn't know a certificate added to Trusted Root a moment ago, and Web Desktop then reports "API unreachable"), and how client PCs and scanners get the certificate. A one-click `Install certificate on this PC.cmd` is written next to the exported `.cer` for client PCs.
- **Install Wizard 0.12.0: tick-box texts no longer cut off.** A Windows Forms tick box doesn't wrap, so "Replace existing IIS sites...", "Leave the database exactly as it is..." and two others ran off the page edge. They are now short, with the detail in a line underneath.
- Shared core 0.4.0: `RemovalPlan` (pure, checked in the Core harness).
- Not done: a Browse button for the app pool account, the BarTender service account, and precise rights checks for an existing database without "Leave the database as it is".

**0.4.2** (2026-11-16, for Craig: a client whose SQL Server only allows Windows authentication)
- **Install Wizard 0.11.0: the apps can sign in to SQL Server with Windows authentication.** Step 3 has a new option, off by default: the apps sign in as the app pool account from the Websites step instead of a SQL login. Every app's connection string is then written with `Integrated Security=True` and no user or password, so no SQL password is stored in any `appsettings.json`. The wizard creates the account's Windows login in SQL Server (`CREATE LOGIN ... FROM WINDOWS`) if it isn't there, and makes it db_owner of the Granite database. A SQL Server in Windows Authentication mode no longer blocks the install when this option is on.
- The option needs "Run the app pools as a specific Windows account" on the Websites step; the Websites step and pre-flight both say so. A local account is refused when SQL Server is on another machine (it couldn't recognise the account). BarTender label printing is refused with this option, because its service runs as Local System; ZPL label printing works.
- If the app pool account is the same Windows account that runs the wizard, it owns the new database (dbo); the wizard recognises that and doesn't try to add it to db_owner, which SQL Server refuses.
- The verify stage can't sign in as the account itself, so with this option it checks from its own connection that the account's login has full rights in the database.
- **Install Wizard 0.11.0: "Leave the database exactly as it is".** A second new option on Step 3, only with an existing database, for sites where a DBA prepares the database and the person installing has no server rights. The wizard then changes nothing in SQL Server: no login, user, role membership, script, Custodian token or Report Server setting. Test Connection no longer asks for sysadmin with this option. Instead the wizard checks, read-only, that the apps' sign-in already works: a SQL login must open the database with the password entered; a Windows account must be the database's owner or in db_owner (when it only has rights through a Windows group, which can't be seen from outside, that is a warning, not a stop). Without the option, an existing database still needs sysadmin, and the message now points at the option.
- Shared core 0.3.2: `WindowsLogon.DownLevelName` and `IsCurrentUser`.

**0.4.1** (2026-11-16, for Craig: a client install that must use a named service account)
- **Install Wizard 0.10.0: the app pools can run as a specific Windows account.** The Websites step has a new option, off by default, with the account, its password and a **Test account** button. Accepted forms are `DOMAIN\account`, `.\account` for a local account and `account@domain`; a bare name is refused so the wizard never guesses between a local and a domain account. A group managed service account (`DOMAIN\name$`) needs no password. Every pool (core stack, Scheduler, ZPL label printing) then runs as that account, which is added to `IIS_IUSRS` (that is what gives it "Log on as a batch job" on a default server) and gets the Modify rights on the app folders that the pool identity got before. Without the option, nothing changes: each pool runs as its own ApplicationPoolIdentity.
- Pre-flight looks the account up and checks its password with one Windows logon, so a typo stops the install before anything changes. After the pools start, the wizard names any pool IIS has stopped and the usual cause (the batch-logon right taken away by a domain policy).
- The password is passed to `appcmd`, which stores it encrypted in `applicationHost.config`. It is masked in the log (`/processModel.password:********`), never saved in a profile, `InstallProfile.json` or the summary, and not kept when the option is unticked. Profiles do remember the option and the account name.
- Not covered yet: the BarTender label printing service still installs as Local System.
- Shared core 0.3.1: `AppPoolAccount` (the name rules) and `WindowsLogon` (look-up and password check) are new; `IisCommands` takes the optional account. Builds with 0 warnings. Harnesses: Core 149/0, Launcher 79/0, DB Switcher 275/0, NiFi Deploy 125/0, Install Wizard 281/0 against V6.0. Not yet run on a server: see "Not checked on Windows yet" in the Install Wizard design notes.

**0.4.0** (2026-11-05, after the first client install at EAIR)
- **New module: Custodian token** (`GraniteCustodianTool.exe`, v0.1.0). Pick the install and a Custodian.md from Granite; it shows the token the database holds now (version, who set it, when) and whether Custodian reaches its process repository, then applies the token and recycles the Custodian app pool in one go. Custodian only reads the token when it starts, so running Custodian.md in SSMS without recycling the pool looked like a bad token. The file's SQL is never run: the same checked, parameterised insert-or-update as the Install Wizard, which also works when the database has no Token row (Custodian.md's own UPDATE silently changes nothing then). It connects with Custodian's own SQL login, or the operator's Windows account if ticked. "Recycle Custodian only" covers a token someone already ran by hand. After a recycle it waits up to a minute for Custodian and says plainly whether the repository connected, GitHub refused the token, or the server can't reach GitHub. The dashboard has a tile for it, suggested when the Custodian check fails, and the red Custodian row now points to it.
- **Install Wizard 0.9.0: a release without the Hosting Bundle no longer stops the install halfway.** EAIR's V7.0 package had no `GraniteScaffold\Prerequisites\.NET` folder, and the dry run only found out in stage 2. Now Step 2 lists which installer each missing prerequisite will use and, when the release has no Hosting Bundle, offers **Download from Microsoft**: it reads Microsoft's .NET release metadata, downloads the current Hosting Bundle (8.0.33 today) into `C:\ProgramData\Granite Install Wizard\Prerequisites\.NET`, and keeps it only if its SHA-512 matches Microsoft's and its signature is Microsoft's. Step 2 won't move on while an installer is missing, and pre-flight checks the same thing, so nothing is changed before the gap is found. A server with no internet can have the file copied into that folder by hand.
- **Install Wizard 0.9.0: prerequisite installers must be signed by Microsoft.** URL Rewrite and the Hosting Bundle, from the release or downloaded, run only after Windows verifies a Microsoft Corporation signature.
- Shared core 0.3.0: `CustodianToken` moved to `Granite.Toolkit.Core.Custodian` (shared by the wizard and the new tool); `MarkdownSql`, `AppSettingsReader`, `DotNetReleaseMetadata` and `HostingBundleDownloader` are new. Harnesses: Core 127/0, Launcher 79/0, Install Wizard 255/1 against a trimmed V6.0 (the one failure is the Telemetry ports check, which needs the full release's Telemetry files and fails the same way before these changes).
- Note: Microsoft's support for .NET 8, which every Granite V6.0 and V7.0 app runs on, ends on 2026-11-10. Step 2 says so when it downloads the Hosting Bundle.

**0.3.5** (2026-10-27, build for Craig)
- **Install Wizard 0.8.0: add-ons.** A new Add-ons step (all on by default) installs the Granite Scheduler (IIS site, 40093), label printing as ZPL (IIS site, 40092) or BarTender (Windows service for the chosen BarTender build, HTTP 40092), and Telemetry (Elasticsearch and the Jaeger collector and UI as Windows services, all on 127.0.0.1). Web Desktop, Process App and every app's telemetry are pointed at them. Process App now defaults to port 40086. The wizard has seven steps.

**0.3.4** (2026-10-13, first build for the test team)
- **NiFi Deploy 0.1.2:** the NiFi service restarts itself if the NiFi process exits unexpectedly (NSSM AppExit Restart, with a restart delay and throttle), instead of staying down until someone notices.

**0.3.2** (2026-10-06)
- **Install Wizard 0.7.0: install alongside an existing Granite install** (V7 next to V6, a test stack next to live). Step 4 has a new "Install alongside" option: it adds a suffix to the site names (" V7" from the release name, otherwise " 2", " 3"...), picks free ports, and switches "Replace existing IIS sites" off. A "Find free ports" button does the port part on its own, and Step 4 says straight away whether the chosen ports are free and, if not, what holds them.
- Ports are checked against the IIS sites on the server, anything else listening, and the port ranges Windows reserves for Hyper-V, WSL and Docker (`netsh int ipv4 show excludedportrange`), which IIS can't bind to. Suggestions stay between 1024 and 49151 and move as a block where possible (40080-40099 becomes 40180-40199), so the second install is easy to recognise.
- Pre-flight now blocks a port in a Windows reserved range, and, with "Install alongside" ticked, an install folder that already holds files (the existing install's folders would otherwise be moved to `.bak`). The review on Step 6 shows when an install is alongside, and profiles remember the option.

**0.3.1** (2026-10-05)
- **Install Wizard 0.6.0: the Custodian token is set on every install that includes Custodian, and nothing secret is bundled.** Before, it only reached the database through V6.0's `Hotfix\Custodian.md`, and only with the Hotfix database scripts ticked; V7.0 doesn't ship the file at all. Now it's its own step, from a Custodian.md picked on Step 3 (which replaces any token already in the database) or else the release's `Hotfix\Custodian.md` (which only fills a gap). The wizard carries no copy of its own: the token opens a shared GitHub repository, and a copy compiled into a signed exe would ship to every server and go stale (the V6.0 release's Version 6 token is already refused with "Bad credentials"; Version 7 from Granite works). The token, key and version are read out of the file and written with a parameterised insert-or-update, so the file's SQL is never run as-is. Verification asks Custodian whether it can reach its process repository and says plainly when GitHub refuses the token; the dashboard shows the same check as a red row. The wizard also finds Reporting Services on the server (its http.sys URL reservation) and sets Custodian's `SSRSWebServiceUrl` when it's empty, so Custodian stops logging Report Server errors on every page load; a URL already set is never replaced.

**0.3.0** (2026-10-05)
- **Granite Attach is no longer part of the toolkit.** It's a separate commercial product, so its installer moved back to the Granite Attach repo (as standalone v0.2.0) and isn't in the toolkit's solution, MSI or portable zip any more. The dashboard still shows, read-only, whether Attach is installed on a server, but has no tile for it. The harness checks that no Attach module is in the catalog. MSIs and zips from 0.1.0 to 0.2.1 still contain the Attach installer: don't hand those out.

**0.2.1** (first Windows run of NiFi Deploy, 2026-10-04)
- **Tested on Ultra (Windows 11, SQL Server 2022 Express, NiFi 2.11.0, Java 26):** the service installs and starts, NiFi connects to the Granite database, and all four sample files import (MasterItem 3 inserted, TradingPartner 2 inserted, PurchaseOrder 1 order and 2 lines, SalesOrder 2 orders and 3 lines). Orders whose trading partner doesn't exist yet are refused with a clear message, as designed. The two SQL fixes below were applied to Ultra by running the feed scripts by hand; the wizard itself still needs a rerun from a 0.2.1 build.
- **NiFi Deploy 0.1.1:** the service stopped straight away ("Unexpected status SERVICE_STOPPED in response to START control"). NSSM writes the service's output to `logs\service.log` but doesn't create the folder, and the NiFi zip has no `logs` folder (NiFi makes it on its first run). The `logs` and `run` folders are now created before the service is installed, and the harness checks that every NSSM output folder is on that list.
- **NiFi Deploy 0.1.1:** when the service fails to start, NSSM's own reason is read from the Application event log and shown in the wizard, and NiFi's logs are copied to `C:\ProgramData\Granite NiFi Deploy\Logs\failed-start-<time>` before the roll-back deletes the NiFi folder.
- **NiFi Deploy 0.1.1:** the SQL connection check always failed with "Login failed for user 'svc_granite_nifi'", even though the running flow connects. NiFi's API returns every set sensitive property as `********` and its verification uses the properties it's sent as they are, so the check was logging in with the password `********`. The check now sends the flow's `#{granite.db.password}` reference for masked sensitive properties, and a refused login gets its own advice (read the 18456 state with `xp_readerrorlog`) instead of the TCP/IP and firewall hint.
- **NiFi Deploy 0.1.1:** the first CSV import failed with error 468 (collation conflict) where the server's default collation (`SQL_Latin1_General_CP1_CI_AS`, so tempdb's) differs from the Granite database's (`Latin1_General_CI_AS`, set by the Granite create script). Every text column in the feed procedures' temp tables now says `COLLATE DATABASE_DEFAULT`, the pattern Granite's own views use; the harness checks all of them. Same fix in `Documents\Claude\NiFiDeploy\sql`.
- `Install-Local.cmd` installs a built MSI on a developer machine, lifting the DisableMSI policy for the install only. `Run-DbSwitcher.cmd` builds and starts DB Switcher without installing.
- Fixed the NiFi Deploy harness project file (a `--` inside an XML comment stopped the restore).

**0.2.0**
- New module: NiFi Deploy (`GraniteNiFiDeploy.exe`, v0.1.0), with its harness. The SQL scripts and the NiFi flow are embedded in the exe, so the signature covers them.
- Dashboard: an "Apache NiFi" row and a NiFi Deploy tile. NiFi services are found read-only, from the registry (NSSM services running `nifi.cmd`) and `sc query`.
- Shared core 0.2.0: `ProcessRunner.RunAsync` takes an optional working folder (NiFi's tools read `./conf`); `NiFiService` and `NiFiServiceDiscovery`.
- Release build, `Build-And-Test.cmd`, the solution and the MSI's feature text include the new module and harness.

**0.1.x**
- The dashboard and launcher (`GraniteToolkit.exe`), the MSI and the release build.
- Shared core: Granite install discovery (from DB Switcher) and the prerequisite checks (from the Install Wizard) now live in `Granite.Toolkit.Core`, so the dashboard uses the same logic. Signature checking, folder security and the toolkit paths are new there.
- Central package management. `System.Diagnostics.EventLog` is pinned to 8.0.1, because BI and the others shipped different copies.

**Security fixes in the modules** (details in SECURITY.md)
- **Install Wizard 0.5.2:** the release extraction and log folders in ProgramData are admin-only. An extraction from a folder that was open is never reused. A setup problem shows as an error on Step 6 instead of crashing the wizard.
- **BI Deploy 1.6.1:** `Run_BI_Sync.bat` now goes in `C:\ProgramData\Granite BI Deploy\Tasks\<BI database>` (admin-only), and the scheduled task runs there, not in the script folder. Re-running the wizard on a server updates the existing task to the new location. The old .bat in the script folder isn't used any more and can be deleted.
- **DB Switcher 0.1.1:** settings and logs are kept in an admin-only folder. Settings from a folder that was open are ignored.
- **Attach installer 0.1.1:** targets .NET 8, the same as the rest. (Moved out of the toolkit in 0.3.0.)

## Confirm on the next run

1. `Build-And-Test.cmd`, then `Publish.cmd`. Check that the MSI builds and note any ICE warnings.
2. Install the MSI on a test server and open the toolkit from the Start menu. Check the dashboard matches the server, and that `C:\ProgramData\Granite Toolkit` shows only Administrators and SYSTEM under Properties, Security.
3. Open each module from the dashboard and do a dry run of the Install Wizard.
4. BI on a test server with Windows Task Scheduler: confirm the task points at `C:\ProgramData\Granite BI Deploy\Tasks\...\Run_BI_Sync.bat` and a sync runs.
5. Once you have a certificate, do a signed build and check the MSI's Digital Signatures tab, the dashboard's "Signed by" badge, and that a module replaced with an unsigned copy is refused.

6. NiFi Deploy on a Windows test server with a Granite database: run all four steps, then check the service in services.msc (automatic, LocalSystem), that `C:\nifi` and `C:\GraniteImport` show only Administrators and SYSTEM (plus the drop account on Inbound), that `https://localhost:8443/nifi` shows the Granite CSV Import flow running, and that a sample CSV dropped into `Inbound\MasterItem` shows SUCCESS in `dbo.Custom_NiFiImportLog`. Then stop SQL Server's TCP/IP and run it again on a fresh folder and service name to see the "couldn't connect" follow-up, and make step 4 fail (stop the service mid-start) to check the roll-back.

7. **0.4.0, Custodian token:** on a server with Granite, open the tool from the dashboard, check it shows the token version and "Connected", then use "Recycle Custodian only" and confirm Web Desktop's Ctrl+Shift+X still opens the repository. Apply a current Custodian.md once with Custodian's login and once with "Connect with my Windows account" ticked. Check `C:\ProgramData\Granite Toolkit\Logs\custodian-*.log` holds no token, key or password.
8. **0.4.0, Hosting Bundle download:** with a release whose `GraniteScaffold\Prerequisites\.NET` is removed, on a server without the Hosting Bundle, check Step 2 shows the installer as missing, won't go on, and that "Download from Microsoft" fetches and verifies it (and that it then installs in Step 7). Then try it with no internet to see the "copy it in by hand" message. Check the signature check passes for the release's own `rewrite_amd64_en-US.msi` and Hosting Bundle (Windows' WinVerifyTrust on an MSI and a WiX bundle).
9. **0.5.0, Remove an install:** on a test server with a second install made by the wizard (e.g. "Install alongside", with Telemetry), open the tool, check the list shows every site, pool and service of that install and none of the other install's, run the dry run, then remove it with the folder renamed. Confirm in IIS Manager and services.msc that only that install is gone, the other install still works, the firewall rules for its ports are gone, and the folder is now `.bak-...`. Then check a hand-built install is marked "not installed by the Install Wizard".

## Next

- Merge the Install Wizard's `GraniteSqlScriptParser` and BI's `ScriptBatchParser`, and share the log console and SQL connection helpers.
- A security pass through each module's own code: secrets in logs, and SQL permissions requested versus needed.
