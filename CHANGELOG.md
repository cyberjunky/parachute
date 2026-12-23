# Changelog

All notable changes to Parachute are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/).

## [1.1.9] - 2026-12-23

### Security

- The sign-in task is no longer registered from a file in the temp folder, where another program could have replaced it to get administrator rights.

### Changed

- When the server finds the new snapshot damaged during verification, the job's retention is skipped, so that good older snapshots stay.
- Variables such as `%USERPROFILE%` in a job's exclusions are replaced with your own folders when you save the job. In the backup service they pointed to the folders of the SYSTEM account. The log warns about jobs that still have them.

### Fixed

- A file that could only be read in part was stored incomplete, and later backups reused that copy without a warning as long as the file did not change. It is now read again in the next backup.
- A job did not start any more, until the service restarted, after its log or state could not be written once. A scheduled job also no longer starts again at every check when its state cannot be saved.
- One damaged chunk on the server ended a whole restore. Now only the files in it are skipped, with a warning.
- The data folder could be set aside, with all jobs in it, when a file in it was deleted during the security check.
- A backup was reported as failed when the server took too long to answer during verification or retention, although the snapshot was saved.
- *Cancel restore* could be used only once until the app was restarted.
- The service did not start with a damaged configuration file.
- The buttons of the window were higher than the title bar.

## [1.1.8] - 2026-12-18

### Added

- *Settings → Encryption*: backups can be encrypted on your computer before they are sent (off by default). Snapshots, keys and key files are compatible with `proxmox-backup-client`: each can restore what the other made.
- Encrypted snapshots can be restored, also those made by `proxmox-backup-client`, after importing the key file. The snapshot list shows which ones are encrypted.
- *Settings → Encryption → Delete key…* removes a key you no longer need from this computer.

### Changed

- The indexes of a snapshot are checked against its manifest before they are used, as the official client does.

### Fixed

- Snapshots that `proxmox-backup-client` made with `--change-detection-mode metadata` or `data` could not be browsed or restored: "Corrupt goodbye table".

## [1.1.7] - 2026-12-15

### Fixed

- The window sometimes did not close with the X. A click on the notification area icon could create two windows, and the X then closed the hidden one.
- The warning that the backup server is running out of space also came with plenty of room left, because the server's forecast assumes that every backup is as large as a big first one. The forecast now only counts when less than 20% is free.

## [1.1.6] - 2026-12-14

### Added

- After an update, Parachute shows what changed since the version you had. *Settings → About → Release notes* shows the whole list.
- *Settings → Updates*: *Check for updates* looks for a new version, shows what is new in it and starts Setup to install it. With *Check for updates every day* (off by default) a notification and a message on *Home* tell you about a new version.
- *Settings → Performance and logs → Detailed logs* (off by default) adds the DEBUG lines to the logs.

### Changed

- Logs no longer contain DEBUG lines, such as a line for every skipped link, unless *Detailed logs* is on. Skipped links are counted in one line at the end.
- Clicking a notification opens the Parachute window.

### Fixed

- A Unix socket, such as Docker's `engine.sock`, made a backup end "with warnings". It has no contents to back up, so it is skipped without a warning.

## [1.1.5] - 2026-12-13

### Added

- Free space on the backup server: the log and the job on *Home* show it, and *Home* and a notification warn when less than 10% is left or when the server expects its storage to be full within two weeks.
- The service reads the free space when it starts and every hour, so it shows without running a backup first.
- The free space is checked every 30 seconds during the upload. The backup stops when less than 1% (at most 1 GB) is left, instead of filling the server's disk completely.

### Changed

- When the server's storage is full, the job says so, with what to do about it, instead of "HTTP 400 Bad Request (inserting chunk on store … failed)".

### Fixed

- The *Restore* page kept the snapshot it showed open, also behind other pages and with the window closed to the notification area. The server locks an open snapshot, so pruning it failed with "unable to acquire snapshot lock". The connection now closes when you leave the page or after a minute without use, and opens again when needed.
- *Remove old snapshots* ran while the backup still had the previous snapshot open, which could keep the server from removing that one.

## [1.1.4] - 2026-12-13

### Added

- `ParachuteSetup.exe` on the release page installs or updates Parachute: open it, confirm the Windows prompt and click *Install*. It picks the x64 or ARM64 package by itself.
- `install.ps1` installs or updates Parachute with one command. Double-clicking the `.msix` could get stuck at *Restart as administrator*.

## [1.1.3] - 2026-12-13

### Fixed

- *Skip unchanged files* never took effect: every run read all files again, with the warning "The previous snapshot cannot be used to skip unchanged files: Authentication failed". The API token was not the problem; the app did not request the previous snapshot's index in the right session. Existing snapshots are used as they are.
- Checking whether a file changed no longer opens it for reading. That made antivirus software scan every unchanged file, which took far longer than the check itself.
- Restoring only files (no folder) to a target folder that did not exist yet failed with "The system cannot find the file specified".
- Progress keeps counting during a long series of unchanged files instead of appearing to hang.
- A backup no longer fails for good when the connection drops (Wi-Fi, standby) or is not ready yet just after the PC wakes up (a VPN that is still connecting, for example). The job waits until the server can be reached and tries again, up to 5 attempts. Wrong credentials and other errors that waiting cannot solve still fail at once. Waiting for the server to release an earlier session that was cut off does not use up an attempt.

### Changed

- When the connection is lost, the log says how: closed by the server, a network error, or a server that stopped answering, with the time of the last data received.
- After the upload, the status reads "Backup saved, server is verifying" instead of staying at 99% with the name of the last file. The percentage is marked as an estimate: it follows from the speed of the previous verification, so it appears from the second one on; the server does not report one.
- While a backup runs, Parachute asks Windows not to go to standby by itself. Closing the lid still does, and on battery Windows may ignore the request; the job then tries again after the PC wakes up.

## [1.1.2] - 2026-12-06

### Added

- Restores write a log file to the logs folder (`Restore_<date>-<time>.log`), like backups. It lists the source snapshot, the selected items, the target and every item that could not be restored. Each restore also appears in *Activity* as a "Restore" entry.

### Fixed

- *Restore* shows new snapshots after a backup without clicking reload: the lists refresh when a backup finishes and when you come back to the page. The group you chose stays selected, and a snapshot you are browsing is left open.
- Two jobs may now use the same backup group when they back up the same data (same folders and excludes, no conflicting retention), for example a scheduled job and a disabled copy for manual runs. Jobs with different data are still refused, now with the reason.

## [1.1.1] - 2026-12-05

### Fixed

- *Open logs folder* and opening a run's log failed with "Access is denied". Explorer and Notepad never run elevated, so the app now gives your own account read-only access to the logs folder when you open it. The rest of the data folder stays limited to Administrators and SYSTEM.
- *Settings → Open data folder* is now *Open logs folder*, for the same reason.
- Opening a folder from the app (logs, a restore target) could silently do nothing; folders now always open in Explorer.

### Added

- `Parachute.exe` and `ParachuteService.exe` are signed too, not only the package. With `msix.ps1 -Install -TrustRoot` the certificate is also trusted as a root, and the UAC prompt shows Parachute as a verified publisher instead of "Unknown publisher".

- Automatic builds and tests on GitHub, and signed releases with x64 and ARM64 packages when a version tag is pushed.

## 1.1.0 - 2026-12-05

### Changed

- Renamed to **Parachute**: `Parachute.exe` and `ParachuteService.exe`, service and package name `Parachute`, data in `%ProgramData%\Parachute`. Installing over the old *ProxmoxBackupClient* package removes it and moves your jobs, servers, secrets and history along.
- The sign-in task starts the app from the package install folder instead of the per-user app alias.

### Security

- The data folder is checked before use. A folder made by another user, or one containing a junction or symbolic link, is renamed aside and a new one is created.
- Restores never write through a junction or symbolic link in the destination path.
- The app only talks to a named pipe served by the Parachute service, and the service refuses to start its pipe if another process already owns the name.
- Stricter checks on record sizes in backup archives.
- The package signing key is created non-exportable.

## 1.0.3 - 2026-12-05

- First version in this repository: backup jobs with Volume Shadow Copy, scheduling, restore, the notification area icon and the MSIX package.

[1.1.9]: https://github.com/cyberjunky/parachute/releases/tag/v1.1.9
[1.1.8]: https://github.com/cyberjunky/parachute/releases/tag/v1.1.8
[1.1.7]: https://github.com/cyberjunky/parachute/releases/tag/v1.1.7
[1.1.6]: https://github.com/cyberjunky/parachute/releases/tag/v1.1.6
[1.1.5]: https://github.com/cyberjunky/parachute/releases/tag/v1.1.5
[1.1.4]: https://github.com/cyberjunky/parachute/releases/tag/v1.1.4
[1.1.3]: https://github.com/cyberjunky/parachute/releases/tag/v1.1.3
[1.1.2]: https://github.com/cyberjunky/parachute/releases/tag/v1.1.2
[1.1.1]: https://github.com/cyberjunky/parachute/releases/tag/v1.1.1
