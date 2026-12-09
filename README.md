# Pastel GC Poker

Stops large recurring-invoice runs in Pastel Partner 19 from failing with
`HY001 insufficient memory for statement processing` (Actian PSQL v13, 32-bit engine).

![Setup wizard](setup-screens/1-welcome.png)

**[Download page and user guide](https://matthewmooreza.github.io/gc-poker/)**

## Install

1. Download `PastelGcPokerSetup.exe` from [Releases](../../releases).
2. Run it on every PC that runs Pastel. A server that only hosts the database doesn't need it; install it
   there only if people also run Pastel on the server (for example over Remote Desktop). It needs administrator rights.
3. Follow the wizard.

No .NET runtime is needed. To change settings or remove it, use **Apps & Features → Pastel GC Poker**, or
**Change settings or remove...** on the tray icon.

For rolling out to many PCs:

```bat
:: silent install (exit code 0 = OK)
PastelGcPokerSetup.exe -install -quiet

:: silent removal
"C:\PastelGcPoker\pastel-gcpoker-tray.exe" -uninstall -quiet
```

## How it works

Pastel never disposes its database commands. Each one holds engine memory until .NET garbage collection runs
(about 3 MB per contract), so the engine runs out of address space at about 720 contracts.

While `Partner.exe` is busy, Pastel GC Poker forces a full garbage collection in it once a second, using ETW.
In testing, one run created 5,022 invoices with engine memory staying flat.

## Tray icon

| Bin colour | Meaning |
|---|---|
| Green | Running |
| Blue, lid open | Poking a busy Pastel |
| Amber | A poke failed, or the status stopped updating |
| Red | Stopped |

Right-click it for live stats, details, the log, and Stop / Start / Restart. Stopping needs an administrator,
and the poker stays stopped, even after a reboot, until you start it again.

## What gets installed

- The programs and log in `C:\PastelGcPoker` (the log rotates at 10 MB)
- A scheduled task, **Pastel GC Poker**, which runs as SYSTEM at startup and restarts if it fails
- The tray icon, started for every user at logon
- An **Apps & Features** entry

Setup log: `%TEMP%\pastel-gcpoker-setup.log`

## Building

You need the .NET 10 SDK and NuGet access.

```powershell
.\build-pastel-gcpoker-tray.ps1 -RebuildPoker
```

The installer is written to `pastel-gcpoker-setup\PastelGcPokerSetup.exe`.

| Path | Contents |
|---|---|
| `pastel-gcpoker\` | The poker |
| `pastel-gcpoker-tray\` | Tray icon and setup wizard |
| `setup-screens\` | Wizard screenshots |
| `docs\` | The download page (GitHub Pages) |
| `.github\workflows\build.yml` | Builds the installer; pushing a `v*` tag publishes a release |

## AI use disclosure

AI tools (Anthropic's Claude) were used in developing this project and preparing it for publication.
Test it in your own environment before relying on it.

## License

[MIT](LICENSE). Provided without warranty.
