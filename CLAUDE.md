# CLAUDE.md

## What this is
GraniteWMS Toolkit (Cradle Technology Services): one installer suite for GraniteWMS warehouse management servers. A dashboard (`GraniteToolkit.exe`) shows what's on the server and launches modules: Install Wizard, Remove Install, BI Deploy, NiFi Deploy, Address Tool, Custodian Tool, and DB Switcher (developer-only). Ships as one MSI plus a portable zip. Windows-only, runs as administrator. Security design is in `SECURITY.md`; `README.md` is the main reference, including the per-version changelog.

## Stack
- C# / .NET 8 (`net8.0-windows`), Windows Forms, nullable + implicit usings on.
- Central NuGet package management: all package versions live in `Directory.Packages.props` (transitive pinning on; `System.Diagnostics.EventLog` pinned). Never put versions in csproj files.
- MSI: WiX **v5** (deliberately not v6, which has a commercial fee). `installer/Package.wxs`; the file list is generated at build time.
- No unit-test framework: tests are console "logic harnesses" in `tests/Harness.*`.

## Layout
- `src/Granite.Toolkit.Core`: shared logic (discovery, IIS, SQL instances, ProcessRunner, logging, signature and folder-ACL security, certificates, addressing, Custodian).
- `src/Granite.Toolkit.UI`: shared WinForms wizard base class (`WizardStepControl`).
- `src/GraniteToolkit`: dashboard/launcher (also holds the toolkit and MSI version).
- `src/GraniteInstallWizard`, `GraniteBiDeployWizard`, `GraniteNiFiDeploy`, `GraniteAddressTool`, `GraniteCustodianTool`, `GraniteRemoveTool`, `GraniteDbSwitcher`: modules, each with `Core/` (logic), `UI/` step controls, `MainForm.cs`. NiFi Deploy embeds its SQL and NiFi flow in `Resources/` (that copy is the one to change, not `docs/NiFiDeploy`).
- `tests/Harness.{Core,Launcher,DbSwitcher,InstallWizard,BiDeploy,NiFiDeploy}`.
- `build/` (`Publish.ps1`, `Signing.psm1`, `Install-Local.ps1`, `signing.example.json`), `installer/`, root `*.cmd` wrappers.
- `docs/`: manuals (docx/pdf), test pack, checksum instructions, per-module design notes (reference only; `docs/README.md` indexes them).
- Git-ignored: `bin/ obj/ dist/ artifacts/ .staging/ build/signing.json Custodian.md`. **Never commit a `Custodian.md`** (holds a live GitHub token).

## Commands (Windows, .NET 8 SDK; run from repo root)
```bash
dotnet build GraniteToolkit.sln -c Release
Build-And-Test.cmd                     # build + Core, Launcher, DbSwitcher, NiFiDeploy harnesses
dotnet run --project tests/Harness.Core -c Release        # a single harness (same for Launcher/DbSwitcher/NiFiDeploy)
dotnet run --project tests/Harness.InstallWizard -c Release -- "<Granite release folder or zip>"   # needs a real release, e.g. Granite V6.0
dotnet run --project tests/Harness.BiDeploy -c Release    # needs BI scripts at /tmp/harness-scripts/ (hard-coded)
dotnet run --project tests/Harness.NiFiDeploy -c Release -- live <NiFi home> <user> <password> [port]   # live NiFi test
Run-DbSwitcher.cmd                     # build and run DB Switcher without installing
Install-Local.cmd [-CoreOnly|-Msi <path>|-Uninstall]   # install newest built MSI locally (handles DisableMSI error 1625 temporarily)
Publish.cmd                            # dev build: unsigned MSI, portable zip, checksums -> artifacts/release/<version>
```
Harnesses exit non-zero on failure and print pass/fail counts.

## Release process
1. Bump versions: module version in its csproj; toolkit/MSI version in `src/GraniteToolkit/GraniteToolkit.csproj`. Add an entry to "Changes in this version" in `README.md`.
2. Commit everything (signed releases refuse a dirty tree, skipped tests, or any unsigned/untimestamped file).
3. `Publish.cmd` (dev) or `Publish.cmd -Sign ArtifactSigning -Publisher "Exact Company Name"` / `-Sign CertificateStore -CertificateThumbprint <sha1> -TimestampUrl <url> -Publisher "..."`. `Publish.ps1` checks vulnerable packages, builds, runs harnesses, publishes the apps self-contained win-x64 (not single-file), merges into one folder (fails if two modules ship different copies of a file), signs/verifies, builds MSI, writes portable zip (without DB Switcher), `SHA256SUMS.txt` and `build-info.json` (records the commit). Signing setup is in `SECURITY.md`.
4. Keep the whole `artifacts/release/<version>` folder.
5. Docs per release: user manual (`docs/Toolkit/GraniteWMS_Toolkit_User_Manual_vX.docx/.pdf`), test pack xlsx, and `docs/Toolkit/Checksum_Instructions_vX.txt` containing the MSI and portable-zip SHA-256 values from `SHA256SUMS.txt`. The maintainer (Izak) also sends the MSI hash separately by email/Teams. Dev builds are unsigned, so testers get a SmartScreen warning ("More info" > "Run anyway"); a checksum mismatch means do not install.
- Do not hand out MSIs/zips from 0.1.0 to 0.2.1 (they contain the old Granite Attach installer, now a separate product).

## Conventions
- Shared logic goes in `Granite.Toolkit.Core`, not duplicated per module (known duplicates still to merge: `GraniteSqlScriptParser` vs `ScriptBatchParser`, SQL connection helpers).
- Every module is signature-checked by the launcher before it opens; keep modules and shared files byte-identical across modules in the merged publish folder.
- Security first: ProgramData folders (`C:\ProgramData\Granite Toolkit`, `Granite BI Deploy`, `Granite NiFi Deploy`) are admin-only; settings from world-writable folders are ignored; no secrets in logs or bundled in exes; SQL via parameters.
- New logic gets checks in the matching `tests/Harness.*` (plain `Check(cond, "message")` style).
- Windows-only code can't be exercised on other OSes; README tracks what still needs a real Windows run ("Confirm on the next run").
- Commit style: short imperative subject with area prefix (e.g. `Docs: ...`, `Versions: ...`, `NiFi Deploy: ...`).

## Current versions (as of 2026-11)
Toolkit 0.5.2 (unreleased, not yet built); Install Wizard 0.13.0; Remove Install 0.2.0; BI Deploy 1.6.1; NiFi Deploy 0.1.2; Address Tool 0.2.0 (check csproj); Custodian Tool 0.1.0; DB Switcher 0.2.0 (unreleased, not yet built); shared core 0.4.1.
