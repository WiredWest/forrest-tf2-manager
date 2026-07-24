# Forrest TF2 Manager roadmap

## Implemented in v0.7.0

- Transactional, package-aware Content Store and manual import pipeline
- ZIP/7Z/RAR/TAR/TGZ/GZip extraction with path validation and prerequisite explanations
- Automatic TF2 map, SourceMod plugin, source, framework, extension, configuration, and asset routing
- SourcePawn compilation with compiler output reporting
- `forrest-package.json` schema version 1
- Configuration edit rules with backups and rollback
- Persistent installation reports and desktop report viewer
- Immediate map inventory refresh with no second import
- Embedded Windows application icon and transactional Windows installation logs

## Next planned work

- Publisher signatures, trust policies, and allowlists
- Installed-content update detection and version comparisons
- Package dependency version constraints and conflict rules
- Plugin load-state verification through SourceMod after restart
- Map dependency inspection for missing materials, models, sounds, and particles
- FastDL `.bz2` generation and remote upload providers
- Multi-server profiles and remote agents
