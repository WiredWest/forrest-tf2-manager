# Contributing

Forrest TF2 Manager is under active pre-1.0 development. Focused bug reports, reproducible installation failures, TF2/SourceMod package examples, and narrowly scoped pull requests are useful.

## Bug reports

Include:

- Forrest version;
- Windows version;
- TF2 server/SteamCMD paths when relevant, with private credentials removed;
- what package/content was being installed;
- the expected result;
- the actual result; and
- the relevant Forrest installation report/log with passwords, tokens, and private URLs redacted.

## Building

Use Windows PowerShell from the repository root:

```powershell
.\build-release.ps1
```

The current projects target .NET 10 and the desktop project uses WPF.

## Pull requests

Keep changes focused. Do not commit generated server data, RCON credentials, API tokens, private package URLs, Steam credentials, local ProgramData contents, or build output.
