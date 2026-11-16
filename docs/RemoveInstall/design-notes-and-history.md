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

## Not checked on Windows yet

Everything: this was written without a compiler or a server. In particular the registry read of services, `appcmd delete site` with the pools still stopping, renaming a folder straight after the worker processes stop, and the form's layout.
