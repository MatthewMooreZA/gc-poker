pastel-gcpoker - fix for Pastel Partner 19 recurring invoices dying with
"HY001 insufficient memory for statement processing" (Actian PSQL v13, 32-bit engine).

Cause: Pastel never disposes its OdbcCommand objects. Each one holds engine memory until .NET garbage
collection runs, about 3 MB per contract, so the engine runs out of address space at about 720 contracts.
Fix: once a second while Partner.exe is busy, force a full .NET GC in it via ETW (the
Microsoft-Windows-DotNETRuntime provider, GCHeapCollect keyword). Tested on 2026-12-04:
5,022 invoices in one run, engine memory flat.

QUICK START
  Download PastelGcPokerSetup.exe from the repository's Releases page (or build it with
  build-pastel-gcpoker-tray.ps1). Double-click it on the server and on every PC that runs Pastel, and follow the
  wizard (it asks for administrator rights). That is all. To change settings or remove it later:
  Apps & Features -> Pastel GC Poker, or the tray icon -> "Change settings or remove...".
  Silent, for rolling out to many PCs:   PastelGcPokerSetup.exe -install -quiet   (exit code 0 = OK)
  Silent removal:   "C:\PastelGcPoker\pastel-gcpoker-tray.exe" -uninstall -quiet
  Every setup run appends to %TEMP%\pastel-gcpoker-setup.log.

LAYOUT (keep it: both build scripts find their files relative to their own folder)
  pastel-gcpoker-setup\PastelGcPokerSetup.exe  THE INSTALLER (built; ~52 MB, one file, poker embedded, no runtime needed)
  setup-screens\*.png                          what the wizard pages look like
  .github\workflowsuild.yml                  GitHub Actions: builds the installer; a v* tag publishes a release
  Directory.Build.props                        keeps local build paths out of the binaries
  build-pastel-gcpoker.ps1                     rebuild the exe (needs the .NET 10 SDK and NuGet access)
  pastel-gcpoker\Program.cs                    all of the source
  pastel-gcpoker\pastel-gcpoker.csproj         net10.0, win-x64, self-contained single file
  pastel-gcpoker\publish\pastel-gcpoker.exe    built; needs no .NET runtime on the target
  pastel-gcpoker-tray\pastel-gcpoker-tray.cs           tray icon source (.NET 10 WinForms)
  pastel-gcpoker-tray\Setup.cs                         setup wizard + installer (same exe; "setup" in the name or -setup)
  pastel-gcpoker-tray\bin-icon.ico                     the exe's icon (pastel-gcpoker-tray.exe -makeico)
  pastel-gcpoker-tray\pastel-gcpoker-tray.csproj       net10.0-windows, win-x64, self-contained single file (not trimmed: WinForms can't be)
  pastel-gcpoker-tray\publish\pastel-gcpoker-tray.exe  built tray icon (~47 MB); needs no .NET runtime
  pastel-gcpoker-tray\icon-preview.png                 the bin icon in each state (pastel-gcpoker-tray.exe -preview out.png)
  build-pastel-gcpoker-tray.ps1                        rebuild tray + PastelGcPokerSetup.exe (builds the poker first if missing;
                                                       needs the .NET 10 SDK and NuGet access)

TRAY ICON
  The poker runs as SYSTEM and cannot show UI; it writes pastel-gcpoker.status every second instead.
  pastel-gcpoker-tray.exe (started for every user at logon) reads it. The icon is a cartoon rubbish bin (GC = garbage
  collection); its colour shows the state: green = running, blue with the lid popping open = poking a
  busy Pastel, amber = a poke failed / no status, red = stopped. Right-click: live stats, details window
  (status + per-Pastel-session table + recent log), open log, Stop / Start / Restart (UAC prompt).
  Stop DISABLES the task as well as ending it (End alone is undone by restart-on-failure within a
  minute), so a stopped poker stays stopped across reboots until started again from the icon.

WHAT SETUP INSTALLS
  On the server AND on every workstation that runs Partner.exe (ETW only reaches local processes).
  The "Pastel GC Poker" scheduled task (SYSTEM, at startup, restarts every minute on failure, no time
  limit) in C:\PastelGcPoker; its log is C:\PastelGcPoker\pastel-gcpoker.log (rotates at 10 MB).
  -mode auto works with or without a local PSQL engine (setup detects w3dbsmgr / ntdbsmgr).
  The tray icon for every user (HKLM Run key "Pastel GC Poker tray"), and an Apps & Features entry.

AI USE DISCLOSURE
  AI tools (Anthropic's Claude) were used in developing this project and preparing it for publication.
  Test it in your own environment before relying on it. It is provided without warranty (see LICENSE).
