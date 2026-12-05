# Security Policy

## Reporting a Vulnerability

If you discover a security vulnerability in Parachute, please report it privately by creating a [security advisory](https://github.com/cyberjunky/parachute/security/advisories/new) on GitHub.

**Please do NOT open a public issue for security vulnerabilities.** This allows us to address the issue before it becomes public knowledge.

Please include the Parachute version (*Settings → About*), your Windows and Proxmox Backup Server versions, the steps to reproduce, and logs with secrets, host names and fingerprints removed.

## Supported Versions

Only the latest release receives security fixes. Please update before reporting.

## Security Considerations

### What Parachute protects

- **Token secrets** are encrypted with Windows DPAPI (machine scope) in `C:\ProgramData\ProxmoxBackupClient\secrets\`. That folder, the configuration and the logs are readable only by Administrators and SYSTEM.
- **Server certificates** are checked by Windows, or pinned by their SHA-256 fingerprint for a self-signed server. A changed certificate is refused until you confirm it again.
- **The app and the service** talk over a local named pipe that only Administrators and SYSTEM can open.
- **The backup service** runs as LocalSystem so it can read every file and use Volume Shadow Copy. Install it only from a trusted build, in a folder normal users cannot write to (the MSIX package and *Program Files* both qualify).

### What it does not do

- Backups are **not encrypted client-side**. Anyone with access to the datastore can read them. Use PBS permissions to limit who can, and an encrypted datastore disk if needed.
- An administrator on the Windows computer can read the token secret. Give the API token only the rights it needs (`DatastoreBackup` on its own datastore or namespace).

### Best Practices

1. **Keep Parachute updated** - security fixes are released with new versions
2. **Install from official sources** - the releases on this repository, or build it yourself
3. **Use a dedicated API token** per computer, with privilege separation, and remove it when the computer is retired
4. **Compare the certificate fingerprint** with the one in the PBS dashboard before you trust it
5. **Review the code** - as an open-source project, you can audit it before use

## Disclosure Timeline

When a vulnerability is confirmed:

1. We will assess the severity and impact
2. A fix will be prepared for the latest version
3. A new release will be published
4. A security advisory will be published on GitHub (with credit to the reporter if desired)

Thank you for helping keep this project secure!
