# Changelog

## 0.7.0 — Intelligent Package Installer

### Added
- Package classification and staged installation planning.
- ZIP, 7Z, RAR, TAR, TGZ, and GZip archive handling with safety checks.
- Automatic destination routing for maps, SourceMod plugins, SourcePawn source/includes, framework/support files, configs, TF2 asset trees, and VPK packages.
- SourcePawn compilation using available `spcomp64.exe` or `spcomp.exe`.
- `forrest-package.json` schema version 1.
- Safe manifest-driven configuration edits.
- Persistent JSON and plain-text installation reports.
- Desktop installation-results viewer.
- Content transaction backups and rollback attempts.
- Immediate map inventory refresh after content installation.
- Multi-resolution Forrest Server Manager application icon.
- Transactional Windows application upgrade logging and recovery.

### Changed
- Content Store installs and manual imports now use the same package-aware pipeline.
- Managed-content inventory records installed package results for later management.
- Map installation no longer requires a second import to populate Forrest selectors.

### Safety
- Reject archive paths that escape the staging directory.
- Do not automatically execute arbitrary scripts, MSI packages, or executables from content packages.
- Fail explicitly when a requested SourcePawn build cannot find a compiler.
