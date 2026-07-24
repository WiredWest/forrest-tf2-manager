# Security policy

## Supported version

The current development line is **0.7.x**. Security fixes are expected to target the newest release rather than older pre-1.0 builds.

## Deployment guidance

Forrest TF2 Manager includes a local service/API used by the Windows desktop application. It is designed for management from the same Windows host and should not be exposed directly to untrusted networks or the public Internet.

Use normal Windows account security, firewalling, restricted server filesystem permissions, and a strong RCON password for the managed TF2 server.

## Content packages

Third-party server content is untrusted input. Forrest stages and inspects packages, rejects archive traversal paths, and avoids automatically executing arbitrary installer scripts/executables found inside packages. Administrators should still review the source and reputation of third-party content before installation.

## Reporting a security issue

Do not publish working exploit details in a public issue. Use GitHub's private vulnerability reporting/security advisory feature when it is available for the repository. Otherwise, open a minimal issue requesting a private contact path without including exploit details.
