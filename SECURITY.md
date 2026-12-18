# Security Policy

## Reporting a Vulnerability

If you discover a security vulnerability in Parachute, please report it privately by creating a [security advisory](https://github.com/cyberjunky/parachute/security/advisories/new) on GitHub.

**Please do NOT open a public issue for security vulnerabilities.** This allows us to address the issue before it becomes public knowledge.

Please include the Parachute version (*Settings → About*), your Windows and Proxmox Backup Server versions, the steps to reproduce, and logs with secrets, host names and fingerprints removed.

## Supported Versions

Only the latest release receives security fixes. Please update before reporting.

## Security Considerations

### What Parachute protects

- **Token secrets** are encrypted with Windows DPAPI (machine scope) in `C:\ProgramData\Parachute\secrets\`. That folder, the configuration and the logs are readable only by Administrators and SYSTEM.
- **Backups**, if you turn on *Settings → Encryption*, are encrypted on your computer with AES-256-GCM, the same way as `proxmox-backup-client`. The manifest is signed with the key, and Parachute checks that signature, the indexes and every chunk on restore. A backup fails rather than going out unencrypted when the key is missing.
- **Encryption keys** are stored like the token secrets. Key files you save yourself are as safe as their password and the place you keep them.
- **Server certificates** are checked by Windows, or pinned by their SHA-256 fingerprint for a self-signed server. A changed certificate is refused until you confirm it again.
- **The data folder** is checked before the service or the elevated app uses it. If `C:\ProgramData\Parachute` existed before Parachute made it (owned by another user), or contains a junction or symbolic link, it is renamed to `Parachute.untrusted-<date>` and a new one is created. The service logs this in the Windows event log.
- **The app and the service** talk over a local named pipe that only Administrators and SYSTEM can open. The service refuses to start its pipe if another process already owns the name, and the app only talks to a pipe served by the Parachute service process.
- **Restores** never write through a junction or symbolic link in the destination path: such files are skipped with a warning in the restore log.
- **The sign-in task** (*Show in notification area at sign-in*) starts the app elevated without a prompt, so it starts `Parachute.exe` from the package install folder, which only Windows can write to, and not the per-user app alias. Started this way the app runs without package identity, which only changes how its notifications are registered.
- **The backup service** runs as LocalSystem so it can read every file and use Volume Shadow Copy. Install it only from a trusted build, in a folder normal users cannot write to (the MSIX package and *Program Files* both qualify).

### What it does not do

- Backups are **not encrypted by default**. Unless you turn on *Settings → Encryption*, anyone with access to the datastore can read them. Snapshots made before you turned it on stay readable.
- Encryption does not hide the group name, backup times and sizes, and someone who controls the server can still delete snapshots or replace one with an older or an unencrypted one. The snapshot list shows which snapshots are encrypted.
- **The signing certificate** is self-signed. Trusting `Parachute.cer` in *Trusted People* lets that computer install packages signed with this certificate's key, and nothing else. The key is created non-exportable and stays in the builder's own certificate store. Remove the certificate from *Trusted People* (`certlm.msc`) if you stop using Parachute.
- An administrator on the Windows computer can read the token secret and the encryption keys. Give the API token only the rights it needs (`DatastoreBackup` on its own datastore or namespace).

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
