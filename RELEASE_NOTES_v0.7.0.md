# Forrest TF2 Manager v0.7.0 — Intelligent Package Installer

v0.7.0 is a major content-management upgrade focused on making third-party TF2 server packages understandable, installable, recoverable, and diagnosable from the Forrest desktop application.

## Highlights

- **Package-aware installation:** Forrest inspects downloads before copying anything to the server.
- **Automatic content routing:** maps, SourceMod plugins, SourcePawn source/includes, SourceMod support trees, TF2 assets, configs, and VPK files are routed to recognized destinations.
- **Archive handling:** ZIP, 7Z, RAR, TAR, TGZ, and GZip packages can be staged and inspected with explicit prerequisite reporting.
- **SourcePawn builds:** source-only plugins can be compiled with an installed or package-supplied `spcomp` compiler.
- **Manifest support:** `forrest-package.json` schema v1 provides deterministic file destinations, builds, safe configuration edits, metadata, and post-install instructions.
- **Detailed results:** every install produces a readable desktop report plus persistent JSON/plain-text logs.
- **Transactional changes:** replaced files are backed up and a failed installation attempts rollback.
- **Automatic map registration:** newly installed BSPs populate Forrest's selectable map lists immediately; no second import is required.
- **Desktop identity:** the application now carries a multi-resolution Windows icon and matching desktop/Start Menu shortcuts.
- **Safer application upgrades:** the Windows application updater logs each stage and preserves the prior installation until the replacement service is validated.

## Package safety

Forrest does not automatically run arbitrary installer scripts or executable payloads found inside content archives. Unsupported or unsafe content is ignored and explained in the installation report. Archive traversal attempts are rejected.

## Installation reports

Reports are saved under:

`%ProgramData%\Forrest TF2 Manager\Content\InstallReports`

They include package inspection, extraction, classification, planned destinations, build/compiler output, configuration edits, committed files, map registration, warnings, failures, and rollback results.

## Upgrade

Download `Forrest-TF2-Manager-v0.7.0-Intelligent-Package-Installer.zip`, extract it, and run `1-APPLY-FORREST-V0.7.0.bat` as Administrator.

The updater is designed to preserve the previous installed copy until the v0.7.0 service starts and its local API passes validation.
