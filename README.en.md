# FRPDeskLink

[简体中文](README.md) · English | [User guide](docs/UserGuide.en.md) · [使用指南](docs/UserGuide.zh-CN.md) | [Apache-2.0](LICENSE)

FRPDeskLink is a tray app for 64-bit Windows 10 and later. It connects PCs through an existing FRP server. Pick a computer from the device list to launch Windows Remote Desktop.

**[Download FRPDeskLink 1.9.5 for Windows x64 (full ZIP, about 81 MiB)](dist/full/FRPDeskLink-v1.9.5-full-win-x64.zip?raw=true)**

Extract the full ZIP into an empty folder and run `FRPDeskLink.exe`. Keep `dotnet`, `tools`, `frpc.exe` and `release.json` together. No system-wide .NET installation is required.

![Controller view showing this PC, the other PC, assigned ports and local addresses](docs/images/devices.en.png)

## Quick start

1. Have a working frps server ready. Extract the complete release to a permanent folder on each PC. Start `FRPDeskLink.exe`.
2. On A, choose **Servers → Add server** and enter a label, address, port and token. Under **This PC**, enter a unique device name and select **Use this PC as the controller**. Save and click **Enable**. Choose one controller per group.
3. On B, add the same server and credentials with a different device name. Leave the controller option unchecked. Check that Windows Remote Desktop is enabled, select **Share this desktop with the group**, save and enable the card.
4. On A, click **Connect** beside B. In the example above, use `127.0.0.1:17511` on WORK-A to reach OFFICE-B. Sign in with a Windows account authorized for remote access on OFFICE-B.

Share the server token only with trusted devices. Desktop sharing is off by default. FRPDeskLink uses STCP so you do not need a public desktop port for each PC.

## Everyday use

- On first launch, 1.9.0 moves your existing configuration to an active card named **Default server** under **Servers**. The default name follows the display language. Custom names stay as entered. You can save several profiles and run one at a time. Switching tests the target before asking to disconnect. Editing a card keeps its identity and ports. Adding a card creates a separate identity.
- Open **Devices** to connect or copy addresses. When A connects to B, A shows **Using remote desktop** and B shows **Desktop in use**. Other PCs receive only the activity status of each PC. Choose **Manage server** to edit ports, remove or readmit devices and review registration requests.
- Open **Logs** between Settings and About. Filter by server, level or date, search, copy or clear entries. You can view history for disabled servers. Logs are encrypted per server and stored by day. Change retention in Settings from the default 30 days to any value from 1 to 99.
- **About** See the app, .NET and selected frpc versions, running status and developer details. Copy the contact email or open the GitHub, Gitee and license pages.
- **FRP components** In Settings, import a trusted Windows x64 ZIP or matching frpc.exe and frps.exe files. A local test checks compatibility before switching all servers on this PC to a newer version. A failed switch rolls back automatically. You can also restore the bundled version. See [Manage FRP components](docs/UserGuide.en.md#manage-frp-components). Run the checks with `frpc` to exercise import, STCP and recovery.
- **Sharing status** Upgrade the group to 1.9.3 to distinguish **Sharing off**, **Shared** and **Failed to share** on each PC. Desktop activity is shown separately.
- **Updates** Version 1.7.5 and later can update directly to the latest release. For 1.7.4 and earlier, follow the [manual upgrade instructions](docs/UserGuide.en.md#first-migration-or-manual-upgrade) with the latest full ZIP. A new app release triggers component checks. If .NET and frpc are intact and unchanged, the updater downloads only the client ZIP.
- **Update sources** Starting in 1.9.1, the updater checks GitHub Raw and Gitee in parallel using the current Windows proxy settings. For each required package it tries the faster direct source first. It uses the GitHub API only if both direct sources fail to provide a valid file. The update button shows the source and progress.
- **Download recovery** If this PC cannot download, select **Update via group**. The app picks an online helper automatically. The helper shows a status message and streams the ZIP without caching it. Relaying component packages requires 1.7.5 or later on both PCs.
- **Configuration protection** Windows DPAPI encrypts server settings and backups. The client sends runtime configuration to frpc through a local pipe and leaves no plaintext runtime JSON files.

- **Language** follows the Windows display language on first launch. Chinese locales use Simplified Chinese. The fallback is English. A selection in **Settings → 语言 / Language** takes effect immediately.
- **Sharing a server with FRPLINK** Both apps can use the same frps host, port (typically 7000) and token. Each manages its own frpc. New desktop entries and local mappings use **7001–7999**. FRPLINK uses ports from **8000** as needed. Existing ports keep working. Internal port conflicts recover automatically without changing your desktop address.
- **Tray** mode keeps connections active when you minimize or close the window. Hover over the icon to see the active server, this PC’s name and role, connection status, local desktop activity and the number of other PCs online. Click for troubleshooting details or settings. Exiting stops the connections and frpc processes managed by the app.
- **Start at boot** optionally uses Windows Task Scheduler to connect before sign-in. The app installs no Windows service.

The [user guide](docs/UserGuide.en.md) covers offline controllers, removal and readmission, port changes, upgrades, local data and troubleshooting. If you use a boot task, read the upgrade steps first. The task runs a separate copy of the program.

## Build and test

Use Windows x64, PowerShell 7.5+, an SDK supporting .NET 10, the Visual Studio Desktop development with C++ workload and a Windows SDK. Place a trusted Windows x64 client at `frp/frpc.exe`. Integration checks also use a matching `frps.exe` in that folder.

```powershell
pwsh -NoProfile -File ./build.ps1
```

Unsigned test builds go to `dist/local`. Extract the ZIP under `full`. Online updates and production startup tasks require a signed build. For development, run `dotnet run --project src/FRPDeskLink.csproj`.

Run the three-node loopback test from the project root. Use a fresh directory for every run.

```powershell
$testDir = Join-Path $PWD ".work\check-$([guid]::NewGuid())"
dotnet run --project checks/DeskLink.Checks.csproj -- $PWD.Path $testDir
```

Append `ui` to exercise the window and tray, `cleanup` to test canceling and confirming a reset, or `boot` to validate the task definition, background attachment and connection continuity. Checks use synthetic credentials and isolated registry keys. They do not register a real task.

Append `profiles` to test three loopback servers, identity isolation, migration, encrypted logs and recovery. Append `language` to check Chinese and English resources, configuration imports and error messages without starting FRP. Use `presence` to check both ends of a desktop session and the tray count during heartbeat and controller sync outages. With the signed upgrade samples available, append `update` to test signatures, license folder migration, boot selection and rollback. Use `rejoin` for client resets. Run `update-live` after the signed catalog for 1.8.0 or later is available on the public mirrors.

`update-network` simulates source switching, sign-in restrictions, partial downloads and corrupt files. `update-group` uses a local frps, three isolated clients and a signed ZIP to test automatic selection, failover, cancellation and revocation. For `update`, `update-group` and `components`, set `FRPDESKLINK_TEST_ARCHIVES` to the archived ZIP directory described in the [signing and test notes](docs/Signing.en.md). `update-network` runs without archived ZIPs.

Append `components` to check package signatures, download requests, full ZIP parity, repair and boot fallback. Set `FRPDESKLINK_TEST_DIST` to exercise a signed preview directory.

## Publishing an update

To move signing to a new PC, double-click [tools/SigningKey.cmd](tools/SigningKey.cmd) in a trusted checkout. Choose 1 to export on the old PC, then 2 to import and 3 to verify on the new PC. Store the migration passphrase separately from the backup.

Increment the three-part app version and run `pwsh -NoProfile -File ./build.ps1 -SignRelease`. The build looks up the stable .NET 10 patch and reads the version of the supplied frpc. It reuses existing component ZIPs and hashes, rejecting different content under the same version.

Keep the three most recent stable releases in both `dist/client` and `dist/full`. Retain every dependency required by those releases in `dist/runtime` and `dist/frp`. The signed `dist/latest.json` points to the newest release. Update the allowlist in `.gitignore` and both README links. Publish identical files on GitHub and Gitee, with the catalog last. See [release signing and backup](docs/Signing.en.md).

## License

FRPDeskLink code and documentation use the [Apache License 2.0](LICENSE). FRP, .NET and the Windows Desktop runtime retain their respective licenses and notices. The source tree includes the FRP license at `licenses/frp-LICENSE.txt`. The release contains third-party notices in `licenses`.
