[![GitHub Release][releases-shield]][releases]
[![GitHub Activity][commits-shield]][commits]
[![License][license-shield]](LICENSE)
![Project Maintenance][maintenance-shield]

[![Donate via PayPal](https://img.shields.io/badge/Donate-PayPal-blue.svg?style=for-the-badge&logo=paypal)](https://www.paypal.me/cyberjunkynl/)
[![Sponsor on GitHub](https://img.shields.io/badge/Sponsor-GitHub-red.svg?style=for-the-badge&logo=github)](https://github.com/sponsors/cyberjunky)

# Parachute

<img src="src/Pbs.App/Assets/AppIcon.png" width="96" align="right" alt="">

**Parachute** (Proxmox Backup Client for Windows) is a native Windows client for [Proxmox Backup Server](https://www.proxmox.com/en/proxmox-backup-server) (PBS).
It backs up files and folders to a PBS datastore and restores them again, with:

- **Deduplication.** Data is split into chunks the same way as the official client. Unchanged data is not uploaded again, and chunks are shared with all other backups on the datastore.
- **Fast incremental backups.** Files whose size, modification time and attributes are unchanged since the previous snapshot are not read again. The snapshot refers to their stored data instead. This is the *metadata change detection* of the official client, in the same split-archive format (`.mpxar` + `.ppxar`).
- **Volume Shadow Copy.** The backup is a consistent point-in-time copy, including files that are open or locked.
- **Verification.** Optionally, the server checks every new snapshot right after the backup.
- **Client-side encryption** (optional). Backups are encrypted on your computer before they are sent, in the format of the official client and with the same key files.
- **Upload speed limit**, so the network stays usable during backups.
- **Scheduled backups.** A Windows service runs the jobs, also when nobody is signed in.
- **Browsing and restore.** You can restore single files, folders or whole drives, to their original location or to another folder.
- **Standard snapshots.** Snapshots can also be browsed in the PBS web interface.

## Install

Download **ParachuteSetup.exe** from the [latest release](https://github.com/cyberjunky/parachute/releases/latest) and open it. If Windows shows *Windows protected your PC*, click **More info** and then **Run anyway**: Parachute is signed with its own certificate, which Windows does not know.

Or open PowerShell, paste this line and press Enter:

```powershell
irm https://raw.githubusercontent.com/cyberjunky/parachute/main/install.ps1 | iex
```

Both ask for administrator rights and install or update Parachute. Details are under [Installation](#installation).

## Screenshots

![Home: the backup service, a backup in progress and the next run of every job](docs/screenshots/home.png)

| Backup jobs | Activity |
|---|---|
| ![Backup jobs: what is backed up, where it goes and when](docs/screenshots/jobs.png) | ![Activity: every run with its result, size and duration](docs/screenshots/activity.png) |

| Servers | Settings |
|---|---|
| ![Servers: Proxmox Backup Servers with their API token and certificate](docs/screenshots/servers.png) | ![Settings: the backup service, notification area and notifications](docs/screenshots/settings.png) |

## Prerequisites

| | |
|---|---|
| Windows | Windows 10 version 2004 (build 19041) or later, or Windows 11; x64 or ARM64 |
| Server | Proxmox Backup Server 3.2 or later (tested with 4.2). Older servers store the backups, but their web interface cannot browse split archives. |
| Rights | Administrator rights on the PC, to install the package and to change settings |

Nothing else needs to be installed: the .NET runtime and Windows App SDK are included.

## Prepare the backup server

Do these steps once in the PBS web interface.

1. **Create an API token.**
   - Go to *Configuration → Access Control → API Token → Add*.
   - Choose a user, for example `backup@pbs`, and a token name, for example `windows`.
   - Copy the **token ID** (for example `backup@pbs!windows`) and the **secret**. The secret is shown only once.
2. **Give the token access to the datastore.**
   - Go to *Configuration → Access Control → Permissions → Add → API Token Permission*.
   - Set **Path** to `/datastore/<your datastore>`.
   - Set **API Token** to the token from step 1.
   - Set **Role** to `DatastorePowerUser`. `DatastoreBackup` is enough if you won't use *Remove old snapshots*, because pruning needs the extra rights.
   - If the token was created with **Privilege Separation** (the default), it only gets rights that its user also has. Add the same permission once more with *Add → User Permission* for the user (for example `backup@pbs`), or create the token without privilege separation.
3. **Note the certificate fingerprint.** PBS uses a self-signed certificate by default. On the *Dashboard*, click *Show Fingerprint* and keep the value at hand to check it when you add the server.

## Installation

Parachute is installed as an MSIX package. The package holds the app **and** the backup service: Windows installs, starts and removes the service together with the app, and Parachute shows up in *Start* and *Settings → Apps* like any other app.

Open **ParachuteSetup.exe** from the [latest release](https://github.com/cyberjunky/parachute/releases/latest), or run this in PowerShell:

```powershell
irm https://raw.githubusercontent.com/cyberjunky/parachute/main/install.ps1 | iex
```

Both ask for administrator rights, download the latest release for your computer (x64 or ARM64), check its signature, trust the certificate and install the package ([install.ps1](install.ps1), [Setup](src/Pbs.Setup)). Run them from an account that is an administrator: Windows installs the app for the account that confirms the prompt.

**Do not double-click the `.msix`.** It contains a Windows service, and the Windows installer window may get stuck at *Restart as administrator*.

### By hand

The package is signed with a self-signed certificate, so each computer must trust that certificate once. From an **administrator** PowerShell, in the folder with `Parachute.cer` and the `.msix` (from the [releases](https://github.com/cyberjunky/parachute/releases), or [build it yourself](#building-from-source)):

```powershell
Import-Certificate -FilePath .\Parachute.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
Add-AppxPackage -Path .\Parachute-<version>-win-x64.msix
```

Trusting the certificate allows only packages signed with its key; see [SECURITY.md](SECURITY.md). Install it as an administrator: Windows registers a packaged service only then. On the computer you build on, `.\msix.ps1 -Install` does all of this and checks that the service runs. Add `-TrustRoot` to also trust the certificate as a root, so the UAC prompt shows a verified publisher instead of *Unknown publisher*; do that only on your own computers (see [SECURITY.md](SECURITY.md)).

Then start **Parachute** from the Start menu and accept the administrator (UAC) prompt.

**Updating:** use *Settings → Updates → Check for updates* in the app, open Setup or run the command again, or install a newer package by hand. Windows stops the service and the app, replaces the files and starts the service again; a backup that is running is cancelled. Jobs, servers and history are kept in `%ProgramData%\Parachute`.

## Configuration

### Add the server

1. Open **Servers → Add server**.
2. Enter the server address (for example `192.168.1.10` or `pbs.example.lan`), the port (default `8007`), the token ID and the secret.
3. Click **Test connection**.
   - **Self-signed certificate:** the app shows the server's SHA-256 fingerprint. Compare it with the one from the PBS dashboard. If it matches, tick *Trust this certificate*. The app pins this certificate: if it ever changes, the app refuses to connect until you check it again.
   - **Certificate trusted by Windows:** for example, one from your own certificate authority or Let's Encrypt. Nothing needs to be confirmed.
4. Click **Save**.

The secret is encrypted with Windows DPAPI (machine scope) and only administrators and SYSTEM can read it.

### The backup service

Windows installs the service with the package. Backups, also the ones you start yourself, run in it. You see it in **Settings → Backup service**, and in `services.msc` as *Parachute*. It:

- runs as LocalSystem, so it can read every file and create shadow copies;
- starts with Windows, also when nobody signs in.

### Create a backup job

Go to **Backup jobs → New job**.

| Section | Notes |
|---|---|
| **Destination** | Server, datastore and optional namespace. The **backup group name** becomes `host/<name>` on the server. Give each job its own group: a job only deduplicates against its own previous snapshot. |
| **What to back up** | *Add folder*, *Add drive*, or *Add user folders* (Documents, Desktop, Pictures, Music, Videos and Downloads of every user profile: personal files without the rest of the profile, such as AppData and caches; a new job starts with your whole profile folder instead). Only local drives are supported; network shares are not. |
| **Exclusions** | *Skip temporary and system files* is recommended. It skips the page and hibernation files, the Recycle Bin, temp folders and browser caches, plus everything Windows lists under `FilesNotToBackup`. Below that is the job's own list, one pattern per line (see below). New jobs start with **suggested exclusions** for AI assistants and developer caches: `.claude`, `.copilot`, `.gemini`, `.codex`, `.cursor`, `.agents`, local AI models, `.cache`, `.nuget\packages`, `.npm`, `node_modules` and similar. Edit or delete them as you like. *Add suggested exclusions* adds only the ones that are missing, also to existing jobs. |
| **Volume Shadow Copy** | Leave it on. If a shadow copy cannot be created, the job logs a warning and backs up the live files instead. |
| **Skip unchanged files** | Leave it on. Unchanged files are not read again, so a repeat backup of a large drive takes minutes instead of hours. The first backup, and the first after an update from an earlier version of this client, still reads everything. Turn it off to read every file on each run; unchanged data is still not uploaded twice. |
| **Verify the snapshot after each backup** | The server reads back and checks every chunk of the new snapshot and marks it *ok* or *failed* in its web interface. A failure turns the run into *completed with warnings*, the log shows the server's messages, and no older snapshots are removed. It costs server disk load for large backups; a verify job on the server (*Datastore → Verify Jobs*) is the alternative. |
| **Schedule** | *Daily or weekly* at one or more times, *Every few hours*, or *Only manually*. *Run a missed backup* catches up after the PC was off. If the connection fails, the job waits for the server and tries again, up to 5 attempts. |
| **Keep snapshots** | Off: the server's own prune jobs clean up. On: after each backup, the job prunes its own group with the counts you enter (latest/hourly/daily/weekly/monthly/yearly). |

**Exclusion patterns**

| Pattern | Matches |
|---|---|
| `*.iso` | every `.iso` file, in every folder |
| `node_modules` | every folder or file with that name |
| `C:\Users\*\Downloads` | that folder for every user (`*` stays within one folder level) |
| `C:\Data\**\cache` | `cache` at any depth below `C:\Data` (`**` spans folders) |
| `\Temp\**` | a path starting with `\` matches on every drive |
| `%USERPROFILE%\Downloads` | your own folder: variables are replaced with their value when you save the job |
| `# comment` | ignored |

## Usage

- **Home** shows the service status, a running backup with its progress (you can cancel it), and every job with its last and next run. *Back up now* starts a job immediately. Manual backups also run in the service; if it is not installed or not running, the app explains this and offers to install or start it.
- **Restore**:
  1. Choose server, datastore, namespace, group and snapshot.
  2. Browse the files. Use double-click or Enter to open a folder, Backspace or Alt+Up to go up, and Ctrl or Shift to select several items.
  3. Click **Restore** and choose:
     - **Original location:** puts the items back where they were. Existing files are replaced, unless you choose to keep them.
     - **Another folder:** restores into a new folder, by default on your Desktop. It opens when done.
  4. Restored files get their original modified time and their hidden/system/read-only attributes back.
- **Activity** lists every run with its result. Click a run to open its log. *Clear* removes runs older than 7 or 30 days, or all runs, of the job selected in the filter, together with their logs. Snapshots on the server are not affected. Runs older than *Settings → Keep run logs for (days)* are removed automatically.
- **Notification area:** the app keeps running there when you close the window. You can change this in Settings.
  - Left-click the icon to open the window.
  - Right-click it for *Back up now* and *Exit*.
  - *Settings → Show in the notification area when I sign in* starts it at sign-in without a UAC prompt.
- **Notifications:** Windows notifications for failed (and optionally successful) backups appear while the app is running.
- **Updates:** *Settings → Updates → Check for updates* asks GitHub for the latest version, shows what is new in it and starts Setup to install it. *Check for updates every day* does that check by itself while the app is running, and tells you with a notification and on *Home*; it is off by default and never installs anything without asking. After an update, the app shows what changed since the version you had.
- **Detailed logs:** *Settings → Performance and logs → Detailed logs* adds DEBUG lines to the logs, such as every skipped link and the technical details of an error. Turn it on when you are looking for the cause of a problem.
- **Upload speed limit:** *Settings → Performance and logs → Upload speed limit (Mbit/s)* caps the upload of every backup from the next run on. 0 means no limit.

### Encrypt your backups

Turn on *Settings → Encryption → Encrypt backups on this computer*. Parachute asks you to create a key, or to import one you already have. It applies to all jobs from their next run on.

- **Keep a copy of the key file somewhere other than this computer.** Without the key nobody can restore the backups. Parachute only starts using a new key after it was saved to a file, optionally protected with a password. *Save a copy of the key…* makes another one.
- **To restore on another computer,** import the key file there first. The snapshot list marks encrypted snapshots, and Parachute picks the right key by itself.
- **The official client can use the same key file:** `proxmox-backup-client restore host/<name>/<time> files.pxar /target --keyfile key.json`. In the other direction, key files made with `proxmox-backup-client key create` can be imported, and encrypted file backups of the official client can be restored.
- **The first backup after turning encryption on or off, or after changing the key, uploads everything again.** Encrypted data cannot share chunks with unencrypted data or with another key. Older snapshots stay as they are: encryption does not change what is already on the server.
- **To delete a key,** use *Delete key…*. The key that new backups use cannot be deleted while encryption is on. Backups made with a deleted key can only be restored after importing its key file again.
- **What the server can still see:** the group name, times, sizes and the names of the archives, but no file names or contents. Its web interface cannot show the files, and its verification checks that encrypted chunks are undamaged, not what is in them. Parachute checks the contents when it restores.

Backups run in the service, so they continue when you close the app or sign out.

### Where things are stored

| What | Where |
|---|---|
| Jobs, servers, settings | `C:\ProgramData\Parachute\config.json` |
| Token secrets and encryption keys (encrypted) | `C:\ProgramData\Parachute\secrets\` |
| Run history and job state | `C:\ProgramData\Parachute\history.jsonl`, `state.json` |
| Run logs | `C:\ProgramData\Parachute\logs\<yyyy-MM>\` (kept 90 days by default) |
| Service events | Event Viewer → *Windows Logs → Application*, source `Parachute` |
| Window position (per user) | `%LocalAppData%\Parachute\window.json` |
| App error log (per user) | `%LocalAppData%\Parachute\app-errors.log` |

`C:\ProgramData\Parachute` is readable only by administrators and SYSTEM.

With the MSIX package, Windows keeps the two per-user files in the package's own folder: `%LocalAppData%\Packages\Parachute_<id>\LocalCache\Local\Parachute\`.

## Uninstall

1. If it's on, turn off *Show in the notification area when I sign in* (*Settings*).
2. Remove **Parachute** in *Settings → Apps*. Windows removes the backup service with it.
3. Optionally, delete `C:\ProgramData\Parachute`, which holds your jobs, server settings, secrets, encryption keys and logs. If your backups are encrypted, make sure you have a copy of the key file first.

Snapshots on the server are not touched. Remove them in the PBS web interface if you no longer need them.

## Troubleshooting

| Problem | What to do |
|---|---|
| *Permission denied … missing permissions 'Datastore.Backup'* | The token has no rights on the datastore. Add the permission from [Prepare the backup server](#prepare-the-backup-server). |
| *The API token cannot see any datastores* | Same cause. With privilege separation, the token needs the permission **and** its user needs it too. Check both under *Configuration → Access Control → Permissions*. |
| *The storage of datastore … is full* or *running out of space* | Remove old snapshots on the server (datastore → *Prune & GC Jobs*, or *Content*), then start garbage collection there. Garbage collection only frees data that has not been used for 24 hours, so it can take a day before all space is back. Snapshots that are kept are never affected. |
| *The backup group on the server belongs to …* (PBS: *backup owner check failed*) | The group `host/<group name>` was created by another user or token, for example by an earlier backup with the user's own login. A token may only add snapshots to groups it owns. In the PBS web interface open the datastore, then *Content*, select the group, and use *Change Owner* to set it to the job's token. Or give the job a different backup group name. The job editor warns about this when you choose the destination. |
| *Authentication failed: check the API token ID and secret* | The secret does not match. If you regenerated or recreated the token on the server, edit the server in the app and enter the new secret. |
| *This snapshot is encrypted and its key is not on this computer* | Import the key file in *Settings → Encryption*. The message shows the start of the fingerprint of the key it needs. |
| *The server certificate has changed* | The server got a new certificate. Check the new fingerprint on the PBS dashboard, then edit the server, test, and trust it again. |
| *Backup service not installed / stopped* | Settings → Backup service → Install or Start. If it does not start, check Event Viewer (source `Parachute`). |
| A job completes *with warnings* | Open the run in Activity. Usually some files could not be read; the log lists each one. If it says *Verification failed*, the server found damaged or missing chunks: check the datastore's disks, then run a new backup (it uploads the missing data again). |
| *Running without administrator rights* | The app was started without elevation. Close it and start it again, accepting the UAC prompt. |
| The app shows an unexpected error | The details are in `%LocalAppData%\Parachute\app-errors.log`. |

## Limitations

- File-level backups of local NTFS/ReFS drives only. Network shares, VM images and block devices are not supported.
- The official client's *master key* (`--master-pubkey`) and `sign-only` mode are not supported for new backups.
- A file whose contents changed but whose size, modification time and attributes did not is treated as unchanged (as in the official client). Programs practically never do this, but tools that reset the modification time can. Turn off *Skip unchanged files* for a job if that matters.
- ACLs, alternate data streams and extended attributes are not backed up. The modified time and the hidden/system/archive/read-only attributes are.
- Symbolic links, junctions, Unix sockets and online-only (cloud placeholder) files are skipped.

## Building from source

The icon is drawn in `art\AppIcon.svg` (and `AppIcon-small.svg` for 16–32 px); `art\make-icon.ps1` renders `AppIcon.ico` and `AppIcon.png` from them with Microsoft Edge.

Requirements: the [.NET 11 SDK](https://dot.net) on Windows. Visual Studio is optional.

```powershell
# Build and run the tests
dotnet build Parachute.slnx -p:Platform=x64
dotnet test --project tests\Pbs.Core.Tests -p:Platform=x64

# App + service in one folder (artifacts\publish\win-x64); runs the unit tests first, -SkipTests skips them
.\publish.ps1
.\publish.ps1 -Runtime all            # x64 and ARM64

# Signed MSIX package from the published folder: artifacts\Parachute-<version>-win-x64.msix
.\msix.ps1                    # add -Publish to run publish.ps1 first, -Runtime all for x64 and ARM64
.\msix.ps1 -Install           # also install it on this computer
```

`msix.ps1` needs no Windows SDK: `makeappx` and `signtool` come from the `Microsoft.Windows.SDK.BuildTools` NuGet package that the build already downloads. The first run creates a self-signed code-signing certificate (*CN=Parachute self-signed*, valid for 5 years) in *Current User → Personal* and reuses it afterwards, so new packages can update installed ones. Its public part is saved as `artifacts\Parachute.cer`. Increase `<Version>` in `Directory.Build.props` for each release you hand out; `msix.ps1 -Install` also reinstalls the same version.

**Tests against a real server.** These tests back up a test folder twice, browse it, restore it, compare every file, and delete their snapshots again. They run only when these environment variables are set:

```powershell
$env:PBS_TEST_HOST = "192.168.1.10"
$env:PBS_TEST_DATASTORE = "store1"
$env:PBS_TEST_TOKEN_ID = "backup@pbs!windows"
$env:PBS_TEST_SECRET = "<token secret>"
$env:PBS_TEST_FINGERPRINT = "<sha256 fingerprint, for a self-signed certificate>"
dotnet test --project tests\Pbs.Core.Tests -p:Platform=x64 --filter "ClassName~ServerIntegration"
```

**Debug builds.** `Parachute.exe --no-elevate` runs without UAC; settings are then read-only. Add `--side-by-side` to run next to an installed copy without a tray icon.

### Making the screenshots

The screenshots come from a Debug build in demo mode, which runs on made-up servers, jobs and history in a folder of its own and never contacts a server or the real service:

```powershell
.\src\Pbs.App\bin\x64\Debug\net11.0-windows10.0.26100.0\win-x64\Parachute.exe --demo $env:TEMP\parachute-demo --no-elevate
```

### Releases

Every push and pull request is built and tested by GitHub Actions. To publish a release, bump `<Version>` in `Directory.Build.props`, add a section for it to [CHANGELOG.md](CHANGELOG.md), then push a matching tag:

```powershell
git tag v1.1.1
git push origin v1.1.1
```

The release workflow builds and tests both architectures, signs the packages with the certificate in the `SIGNING_PFX` / `SIGNING_PASSWORD` secrets, and attaches the `.msix` files and `Parachute.cer` to a GitHub release, with that version's changelog section as notes.

### Project layout

| Project | Contents |
|---|---|
| `src/Pbs.Core` | PBS protocol (HTTP/2 backup and reader sessions, REST API), formats (pxar, dynamic index, data blobs, catalog, chunker), backup and restore engines, VSS, configuration |
| `src/Pbs.Service` | Windows service: scheduler, job runner, named-pipe interface for the app |
| `src/Pbs.App` | WinUI 3 app: jobs, restore browser, activity, settings, notification-area icon |
| `tests/Pbs.Core.Tests` | Unit tests for the formats and logic, plus optional tests against a real server |

## Support This Project

If you find Parachute useful, please consider supporting its development:

[![Donate via PayPal](https://img.shields.io/badge/Donate-PayPal-blue.svg?style=for-the-badge&logo=paypal)](https://www.paypal.me/cyberjunkynl/)
[![Sponsor on GitHub](https://img.shields.io/badge/Sponsor-GitHub-red.svg?style=for-the-badge&logo=github)](https://github.com/sponsors/cyberjunky)

- Star this repository
- [Report issues](https://github.com/cyberjunky/parachute/issues)
- Share it with other Proxmox Backup Server users

Parachute itself asks too, but rarely: a small card in the corner of the window, first 14 days after you start using it. *Maybe later* waits 30, 60 and then 90 days; *Don't show again* or a donation ends it.

## Community

Questions, ideas or just want to chat? Join The Junkyard on Discord:

<a href="https://discord.gg/hUBQxRhJCU">
  <img src="https://raw.githubusercontent.com/cyberjunky/cyberjunky/main/assets/junkyard-discord.svg"
       alt="Join The Junkyard on Discord" width="600">
</a>

## Security

Please report vulnerabilities privately, as described in [SECURITY.md](SECURITY.md).

## License

This project is licensed under the MIT License — see the [LICENSE](LICENSE) file for details.

Parachute is independent and not affiliated with or endorsed by Proxmox Server Solutions GmbH. Proxmox is a registered trademark of Proxmox Server Solutions GmbH.

---

[releases-shield]: https://img.shields.io/github/release/cyberjunky/parachute.svg?style=for-the-badge
[releases]: https://github.com/cyberjunky/parachute/releases
[commits-shield]: https://img.shields.io/github/commit-activity/y/cyberjunky/parachute.svg?style=for-the-badge
[commits]: https://github.com/cyberjunky/parachute/commits/main
[license-shield]: https://img.shields.io/github/license/cyberjunky/parachute.svg?style=for-the-badge
[maintenance-shield]: https://img.shields.io/badge/maintainer-cyberjunky-blue.svg?style=for-the-badge
