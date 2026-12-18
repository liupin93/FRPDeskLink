# Release signing and backup

These steps are for maintainers. Clients only need the embedded public key. Use a trusted checkout on Windows with PowerShell 7.5 or later.

## Move signing to a new PC

Double-click `tools\SigningKey.cmd`, enter `5` and press Enter for help. Press Enter again to return to the main menu. Help works before you import a key.

1. On the original PC, sign in as the Windows user who publishes releases. Double-click `tools\SigningKey.cmd` and enter `1`. Choose a new file outside the project. Enter and confirm a separate migration passphrase of at least 12 characters. Wait for the backup verification message.
2. Back up the `.fdlkey` file to OneDrive or another location. It contains the encrypted PEM and the original key passphrase, protected together by the migration passphrase. Generate a strong passphrase and keep it in a separate password manager. Leave `release-password.dpapi` on the old PC.
3. Install PowerShell 7.5+ on the new PC and obtain a trusted checkout with the tools and the original public key. Double-click the same launcher, enter `2`, select the file and enter the migration passphrase. The tool verifies the backup and pinned public key, restores the key and registers a new local password cache for the current Windows user.
4. Enter `3` to verify the key before retiring the old PC. Enter `0` to exit. Migration preserves the signing identity and leaves GitHub and Gitee credentials alone.

Repeating the import leaves existing files intact. If you copied the entire signing folder, keep a safe copy, move the copied `release-password.dpapi` out of the new PC's signing folder and retry. Never delete your only working key. If you forget the migration passphrase, you can export a fresh backup while the original PC can still sign.

For an existing `.pem` backup, choose `2` and enter the original PEM passphrase. Option `4` on the old PC opens a masked viewer. The normal migration process requires no access to that viewer.

## Manual PEM backup

1. Copy only the encrypted key at `%USERPROFILE%\AppData\Local\FRPDeskLink-Signing\release-signing.encrypted.pem` to your backup location. Keep the rest of the folder, device data and server settings out of cloud storage and source control.
2. Run the following command as the original Windows user on the signing PC. Reveal the passphrase in the local window and save it separately in a password manager. Avoid screenshots, recordings and shared screens.

```powershell
pwsh -NoProfile -File .\tools\ReleaseKey.ps1 -Action ShowPassword
```

Windows protects `release-password.dpapi` for local use by the current account. Restoring on another PC requires both the encrypted PEM and the separately stored password. Losing either can prevent existing clients from accepting future releases. The public key in `src/ReleasePublicKey.txt` belongs in the repository.

## Manual restore and verification

On a new PC, obtain a trusted checkout and place the encrypted PEM at the same user-relative path. Enter the passphrase at the hidden prompt in a local interactive terminal. The script verifies the public key before saving the local password cache. It stops if a cache already exists.

```powershell
pwsh -NoProfile -File .\tools\ReleaseKey.ps1 -Action RestorePassword
pwsh -NoProfile -File .\tools\ReleaseKey.ps1 -Action Check
```

## Build a release

On Windows x64, install an SDK supporting .NET 10, Visual Studio C++ desktop tools and a Windows SDK. Run `pwsh -NoProfile -File .\build.ps1 -SignRelease` with PowerShell 7.5+. Add `-Preview` to stage a signed release in `.work/preview/dist`. These preview files carry production signatures.

- Increment the three-part app version. The build reads the stable .NET 10.0 patch metadata and verifies the Microsoft runtime ZIPs against their SHA-512 hashes. Verify the source of `frp/frpc.exe` before building. Its version comes from `frpc.exe -v`.
- Each component version identifies one immutable ZIP. Unchanged dependencies retain their original bytes. The built-in public key verifies ECDSA P-256 signatures. The `latest.json` catalog binds versions, paths, sizes, Git blob IDs and SHA-256 hashes for all four ZIPs. The `release.json` inventory authenticates files and dependencies. Each signature covers `FRPDeskLink/v2`, an LF and the original UTF-8 JSON before appending the signature field.
- Run the `components`, `update`, `update-network` and `update-group` checks. Mirror identical ZIPs and the same catalog. Keep the private key and password out of all release files.
- Check the signed catalogs for the three latest stable app versions in version order. Keep each version’s `client` and `full` ZIPs, every `runtime` and `frp` package referenced by any of the three, and the newest `latest.json`. Read earlier catalogs from their release commits. Remove expired ZIPs and their `.gitignore` exceptions together, preserve commit history during routine releases, and compare the file IDs on both mirrors.
- The 1.7.2 and 1.7.5 bridges are retired. Omit `-Bridge` for regular releases. Upgrade tests look in the current distribution first, then in `FRPDESKLINK_TEST_ARCHIVES`, which defaults to `FRPDeskLink-Backups/upgrade-fixtures` next to the repository. Restore the ZIPs in the [checksum list](../checks/upgrade-fixtures.sha256) from a trusted backup, preserving paths relative to `dist/`, including `full/`. Tests verify the SHA-256 of each external sample. Before retiring a version still needed by tests, archive its ZIPs outside the repository and update the checksum list.

Use `Initialize` only for a new distribution without an existing key pair or public key. It refuses to overwrite existing files. Preserve the original key for future releases. Public key rotation requires a separate migration plan.
