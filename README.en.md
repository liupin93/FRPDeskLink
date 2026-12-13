# FRPDeskLink

[简体中文](README.md) · English | [User guide](docs/UserGuide.en.md) · [使用指南](docs/UserGuide.zh-CN.md) | [Apache-2.0](LICENSE)

FRPDeskLink is a tray app for 64-bit Windows 10 and later. It connects PCs through an existing FRP server. Pick a computer from the device list to launch Windows Remote Desktop.

**[Download FRPDeskLink 1.8.1 for Windows x64 (full ZIP, about 81 MiB)](dist/full/FRPDeskLink-v1.8.1-full-win-x64.zip?raw=true)**

Extract the full ZIP into an empty folder and run `FRPDeskLink.exe`. Keep `dotnet`, `tools`, `frpc.exe` and `release.json` together. No system-wide .NET installation is required.

![Controller view showing this PC, the other PC, assigned ports and local addresses](docs/images/devices.en.png)

## Quick start

1. Have a working frps server ready. Extract the complete release to a permanent folder on each PC. Start `FRPDeskLink.exe`.
2. On A, open **Settings**, enter the server address, port, token and a unique device name. Select **Use this PC as the controller** and save. Choose one controller per group.
3. On B, enter the same server and credentials with a different name. Leave the controller option unchecked. Check that Windows Remote Desktop is enabled, select **Share this desktop with the group** and save.
4. On A, click **Connect** beside B. In the example above, use `127.0.0.1:17511` on WORK-A to reach OFFICE-B. Sign in with a Windows account authorized for remote access on OFFICE-B.

Share the server token only with trusted devices. Desktop sharing is off by default. FRPDeskLink uses STCP so you do not need a public desktop port for each PC.

## Everyday use

- **About** Select **About** in the sidebar to see the installed version and developer, copy the contact email or open the GitHub, Gitee and license pages.
- **Updates** Existing 1.7.x clients migrate through 1.7.5. From 1.8.0, a new app release specifies the required .NET and frpc versions. When both components are intact and unchanged, the updater downloads only the client ZIP. Approve any boot migration while still connected. On 1.6.x with Start at boot enabled, read the [manual upgrade instructions](docs/UserGuide.en.md) first.
- **Download recovery** Starting in 1.7.4, the updater reads the current Windows proxy settings and tries GitHub Raw, the GitHub API and eligible Gitee mirrors. If this PC cannot download, select **Update via group**. The app picks an online helper automatically. The helper shows a status message and streams the ZIP without caching it. Relaying component packages requires 1.7.5 or later on both PCs.
- **Configuration protection** Windows DPAPI encrypts server settings and backups. The client sends runtime configuration to frpc through a local pipe and leaves no plaintext runtime JSON files.

- **Language** follows the Windows display language on first launch. Chinese locales use Simplified Chinese. The fallback is English. A selection in **Settings → 语言 / Language** takes effect immediately.
- **Ports** stay with each device identity. The controller checks for conflicts before a change. You can also adjust a mapping on the connecting PC alone.
- **Tray** mode keeps connections active when you minimize or close the window. Hover over the icon for local status and the number of other PCs online. Click for details or settings. Exiting stops the connections and frpc processes managed by the app.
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

Append `language` to check Chinese and English resources, configuration imports and error messages without starting FRP. Use `presence` to check both ends of a desktop session and the tray count during heartbeat and controller sync outages. With a matching signed release in `dist`, append `update` to test signatures, license folder migration, boot selection and rollback. Use `rejoin` for client resets. Run `update-live` after the signed catalog for 1.8.0 or later is available on the public mirrors.

`update-network` simulates switching sources, sign-in restrictions, partial downloads and corrupt files. `update-group` uses local frps, three isolated clients and a signed ZIP in `dist` to test automatic selection, failover, cancellation and revocation.

Append `components` to check package signatures, download requests, full ZIP parity, repair and boot fallback. Set `FRPDESKLINK_TEST_DIST` to exercise a signed preview directory.

## Publishing an update

Increment the three-part app version and run `pwsh -NoProfile -File ./build.ps1 -SignRelease`. The build looks up the stable .NET 10 patch and reads the version of the supplied frpc. It reuses existing component ZIPs and hashes, rejecting different content under the same version.

Under `dist`, the `client` folder holds the app, `runtime` and `frp` use independent versions, and `full` holds the complete download. The signed `latest.json` binds all four ZIPs. Review the file allowlist in `.gitignore` and both README links. Publish identical artifacts on GitHub and Gitee, with the catalog last. Keep the old compatibility ZIPs at the root and all future versions in their subdirectories. See [release signing and backup](docs/Signing.en.md).

## License

FRPDeskLink code and documentation use the [Apache License 2.0](LICENSE). FRP, .NET and the Windows Desktop runtime retain their respective licenses and notices. The source tree includes the FRP license at `licenses/frp-LICENSE.txt`. The release contains third-party notices in `licenses`.
