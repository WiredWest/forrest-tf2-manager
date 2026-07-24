# Forrest v0.7.0 package installation behavior

## Automatic package recognition

Forrest stages and inspects every package before changing the TF2 server. When no explicit package manifest is present, it recognizes common TF2 layouts and routes files as follows:

| Package content | Server destination |
|---|---|
| `*.bsp`, `*.nav`, `*.res` | `tf\maps` |
| standalone map text sidecars | `tf\maps` |
| `*.smx` | `tf\addons\sourcemod\plugins` |
| `*.sp` | `tf\addons\sourcemod\scripting` |
| `*.inc` | `tf\addons\sourcemod\scripting\include` |
| SourceMod `configs`, `gamedata`, `translations`, `extensions`, `data` trees | corresponding `tf\addons\sourcemod` folders |
| complete `tf`, `addons`, `cfg`, `maps`, `materials`, `models`, `particles`, `resource`, `scripts`, `sound`, `custom`, or `bin` trees | preserved beneath the TF2 `tf` directory |
| `*.vpk` without an existing TF root | `tf\custom\ForrestManaged` |

Unrecognized files are not installed merely because they are present in an archive. Script and installer formats such as BAT, CMD, PowerShell, MSI, VBS, and arbitrary EXE files are skipped. The only automatically accepted executable is a recognized SourcePawn compiler whose filename begins with `spcomp`.

## SourcePawn builds

When a package contains `.sp` source with no matching `.smx`:

1. Forrest searches the installed SourceMod scripting folder for `spcomp64.exe` or `spcomp.exe`.
2. It then searches the package for a supplied SourcePawn compiler.
3. Installed SourceMod and package `include` directories are supplied to the compiler.
4. Successful `.smx` output is installed in `tf\addons\sourcemod\plugins`.
5. Compiler output and errors are preserved in the installation report.

A source-only plugin fails with an explicit prerequisite message when no compiler is available. This behavior can be disabled from the Content Store installation options.

## `forrest-package.json`

Package authors can place `forrest-package.json` anywhere in the archive. Forrest uses the shallowest copy and supports schema version 1.

Properties:

- `schemaVersion`: must be `1`.
- `name`, `type`, `version`: package identity shown in managed content.
- `files`: exact source-to-destination file or directory rules. Destinations are relative to the server's `tf` folder.
- `build`: SourcePawn compilation rules.
- `configEdits`: safe text-only configuration changes.
- `postInstallInstructions`: instructions shown to the administrator after installation.

Supported configuration edit modes:

- `append-if-missing` / `ensure-line`: adds `content` only when it is not already present.
- `replace`: requires `search` to exist and replaces it with `value`.
- `set-convar`: replaces or creates a configuration line using `key` and `value`.

All changed configuration files are backed up before modification. A required search string that is not found causes installation to fail and roll back instead of silently producing an unknown configuration state.

## Reports and rollback

Forrest saves reports under:

`%ProgramData%\Forrest TF2 Manager\Content\InstallReports`

Each installation receives a unique ID and a plain-text `.log` plus JSON report. Reports identify:

- inspection and archive extraction
- package/manifest classification
- ignored unsafe or unsupported content
- planned destinations
- SourcePawn compiler command results
- every committed and replaced file
- automatic configuration changes
- map registration
- FastDL synchronization
- restart status
- rollback results and the exact failure phase

Files replaced during an install are copied beneath `%ProgramData%\Forrest TF2 Manager\Backups\Content`. If a later step fails, newly installed files are removed and replaced files are restored from that transaction's backup.

## Maps

A BSP installed into `tf\maps` is immediately included in the next `/api/maps` inventory response. The desktop application refreshes that inventory after installation, populating both the Maps tab and dashboard map selector without another import. Content Store options can also add every newly detected map to `mapcycle.txt` and load the first installed map immediately.
