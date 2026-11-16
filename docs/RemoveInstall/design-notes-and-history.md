# Remove an install: design notes

## Why this exists

2026-11-16, Izak, after a day of test installs on Ultra: an install is IIS sites, app pools, http.sys certificate bindings, firewall rules, up to four Windows services and a folder tree. Taking one off by hand is tedious, and whatever gets missed (Elasticsearch, usually) keeps running and using memory.

## Decisions

- **A module of its own** (`GraniteRemoveTool.exe`), one screen, modelled on the Custodian token tool. Not a mode of the Install Wizard: it must work on installs the wizard didn't make.
- **An install is its folder.** Same idea as `InstallDiscovery`, which finds installs by what is in the folders. `RemovalPlan.Build` takes the install folder and claims every IIS site whose root folder is in it and every Windows service whose command line starts a program in it (the registry's `ImagePath`, plus NSSM's `Parameters\Application`). So the Scheduler and ZPL label printing sites, which `InstallDiscovery` doesn't name, are covered without a list of names.
- **Folder: rename by default, delete on request** (Izak). Renamed to `<folder>.bak-yyyyMMdd-HHmmss`, the Install Wizard's own form.
- **Installs not made by the wizard are listed but marked** (Izak). The mark is the absence of `InstallProfile.json`. For those, only each site's own folder is renamed or deleted; the parent folder may hold anything. A hand-built site whose folder is the "install folder" itself is refused.
- **Left alone, always:** the database and its login (dropping a database is a different order of risk, and wasn't asked for), the certificate (it may serve other sites; only the bindings on the removed ports go), the app pool account and its IIS_IUSRS membership.
- **Shared things stay:** an app pool used by a site outside the install, DefaultAppPool, and a port another site also binds (its certificate binding and firewall rule stay).
- **Refused outright:** a whole drive, a network path, Windows' folders, Program Files itself, ProgramData, inetpub, the toolkit's own folders, and an install folder that another site has an application or virtual directory in.
- **Firewall rules** are only ever looked up by the Install Wizard's own names (`Granite WMS - <title> (<port>)`) for the removed ports, plus the BarTender service's port read from its config. No rule is matched by port alone.
- **Order:** sites and pools, certificate bindings, firewall rules, services (Elasticsearch last), a short wait, then folders. A folder still locked after five tries is a warning, not a failure: everything else is gone and the message says what to do.
- **Run again safely:** the plan is rebuilt from the server every time, so a second run only sees what is still there.
- **Confirmation:** the word REMOVE, typed. Enter is not wired to the Remove button.

## 0.2.0: the database (2026-11-16)

Izak, after removing the V7 test install: the database and its login were the only things left, and for test installs that is clutter. The first version left them out on purpose.

- **Opt-in, per run.** Off by default, cleared when another install is selected, and its own typed confirmation (the database's name).
- **Which database:** the one every app of the install names in its connection string (`DatabaseTargets.Resolve`). The profile isn't used: DB Switcher or a hand edit may have changed where the apps point since the install. Disagreement means no offer.
- **Never a shared one:** every other install's connection strings are read too (`SharedWith`), with server names compared in one spelling (`.`, `(local)`, the machine name).
- **Backup before anything.** Once the sites are gone the install can't be selected again, so the check and the backup run first and any failure stops the whole removal with nothing changed. The drop itself comes after the sites and services, when the apps' connections are gone.
- **Still connected means not dropped.** With the install stopped, anything else connected (SSMS, an integration, a report) isn't Granite's own, so the tool doesn't kill it. The log gives the statement to finish by hand.
- **Login:** `DatabaseTargets.LoginKeptReason`. The SQLCLR certificate and `GraniteClrLogin` in master are shared by every Granite database on the server and stay.

## Not checked on Windows yet

0.1.0 ran clean on Ultra (2026-11-16): a wizard install with six sites and Telemetry removed, the neighbouring install untouched. Still unchecked: a hand-built install, a locked folder, and everything in 0.2.0's database part. Originally noted as unchecked: the registry read of services, `appcmd delete site` with the pools still stopping, renaming a folder straight after the worker processes stop, and the form's layout.
