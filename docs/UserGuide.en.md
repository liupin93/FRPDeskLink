# FRPDeskLink user guide

[简体中文](UserGuide.zh-CN.md) · [Project home](../README.en.md) · [Apache-2.0](../LICENSE)

FRPDeskLink is a tray application for 64-bit Windows 10 or later. One PC acts as the controller. It keeps the device list and assigns stable access ports. Each PC creates local FRP STCP connections to the desktops it can access. The package includes frpc 0.68.1. Windows Remote Desktop handles sign-in.

## Choose a language

On first launch, including after an upgrade from a version without language preferences, the app uses the current Windows user's display language. Chinese variants, including Traditional Chinese, select Simplified Chinese. All other languages select English.

Starting with 1.7.1, import errors for duplicate settings, invalid server ports and missing token files appear in your chosen language. Device names and configuration keys stay unchanged so you can match them to their source. If the app encounters an unrecognized system error, include the displayed error code when reporting the issue.

Open **Settings → 语言 / Language** and choose **English**, **简体中文** or **Use system language**. The change applies immediately, even before you configure a server. It preserves unsaved fields and active connections. You do not need to click **Save settings**.

Each Windows user has their own preference in `%LOCALAPPDATA%\FRPDeskLink\ui-language.txt`. Choosing **Use system language** removes that override. On subsequent launches, the app reads the Windows display language again. Other computers keep their own preferences. Windows controls the language of system dialogs, including credential prompts, file pickers and administrator approval.

## About the app

Select **About** in the sidebar to see the installed version, developer and email address. Select the copy icon beside the email address to copy it. The GitHub, Gitee and Apache License 2.0 links open in your default browser. Visiting **About** and returning to **Settings** preserves unsaved fields. Use the version button at the bottom left to check for updates.

## Manage FRP components

About shows the .NET runtime and the active frpc version, including the worker running before sign-in. When stopped, the selected version is shown. Compare it with the bundled version under **Settings → FRP components**.

1. Run the app without elevation. Click **Import components**. Choose a Windows x64 ZIP containing one frpc.exe and frps.exe pair, or select the two EXEs separately. Self-built binaries are supported. Both must report the same three-part numeric version, newer than the current selection.
2. Check the source and SHA-256 hashes before consenting. Both programs run. Compatibility checks cannot establish safety. Only use trusted builds because frpc receives server credentials.
3. A temporary frps listens on loopback to test login, configuration reload and bidirectional STCP traffic. The app ignores configuration files in the ZIP, removes the temporary frps and keeps the import local to this PC.
4. With Start at boot enabled, grant administrator approval before the switch. When a server is active, the app tests login and lists affected sessions. Cancel to keep your connection. Switching restarts local connections. You may need to reconnect Remote Desktop.
5. All servers on this PC use the selected frpc. With no active server, the local test and your confirmation activate it. The first real connection checks compatibility again. Failed switches automatically roll back. **Restore bundled version** is also available.

Imported components live in the user data directory under `FrpcComponents`. The boot task uses an approved protected copy. Keep the original `frpc.exe` and `release.json` in the installation. App updates take over only when the bundled client is newer and passes verification. Clearing user data removes manual imports.

## Manage servers

New installations start on **Servers**. A configured older installation is automatically converted into one active card named **Default server**. This default name follows the display language. Custom names stay as entered. The conversion retains the identity, role, roster, removals, ports, mappings and recovery information. Automatic updates keep the previous data format until startup succeeds. After migration, avoid editing the data with an older app. An active server opens on **Devices** at launch.

- **Add server** creates a separate identity, roster and history. Newly saved cards start disabled. Each server can have a different role for this PC. Renaming a card leaves connections open.
- **Manage** edits the existing group. To migrate it, update its connection settings on each PC. Enter the token again if you change the address or port. Credentials stay local. After a token change, members renew recovery credentials when they authenticate.
- **Test connection** uses a temporary frpc login with the chosen transport, TLS and authentication settings. It times out after 10 seconds and can be cancelled. It does not register devices, publish a desktop or open mapping ports. Check the controller and RDP separately.
- **Enable** runs one server at a time. Switching tests the target before listing affected desktop sessions and update transfers. Save your work before confirming. If startup fails, the previous server restarts. Reconnect any interrupted desktop sessions manually. Clients wait when their controller is offline. Finish or cancel an update before switching.
- **Devices → Manage server** opens the same tools as **Servers → Manage → Manage devices**. Disabled profiles show a saved roster. Enable the server before changing it. Port changes and device actions take effect separately from the settings form. Deleting a disabled card removes its local identity, roster and logs. Deleting a controller can lose the group's registrations.
- **Start at boot** restores the last enabled server. Choosing **Disable** leaves all servers off across restarts. Exiting preserves the selection. Minimizing keeps the connection running.

## View connection logs

Open **Logs** between **Settings** and **About**. By default the page follows the active server. A manual selection keeps the chosen history visible even for a disabled server. Select **Follow active** to resume following. Filter by severity, search text and date (today, last 7 or 30 days, all dates or a custom range). Turn off auto-scroll to read older entries. Select one or more rows to copy. Device references use the first eight characters of the ID. Adjacent identical failures show a count. Recovery events show when connectivity returned.

The worker and tray share `%LOCALAPPDATA%\FRPDeskLink\Logs\<server ID>\yyyy-MM-dd.log`. Each record is encrypted with a server-specific key protected with the configuration by Windows DPAPI. Use the app to read logs. Tokens, server addresses, raw configuration and raw frpc output are excluded.

Use **Settings** to open the folder or keep 1–99 days including today (default 30). Expired records are removed on startup, when the date changes and after a retention change. **Clear logs** deletes all dates for the selected server even when filters are active. **Settings → Clear all logs** affects every server. Both actions require confirmation and keep connections running.

## Connect two PCs

You need a working FRP server (frps) and two trusted PCs. In this example, A manages the group and you want to access B's desktop from A.

1. Extract the entire ZIP to a permanent folder on each PC. Run `FRPDeskLink.exe` as your usual Windows user. Keep `frpc.exe` next to it. The .NET desktop runtime is included.
2. On A, open **Servers → Add server**. Enter a local label, server address, port and authentication token. Enter a unique device name under **This PC**. Alternatively, choose **Import FRP config**. If you need a template, download the [example configuration](../examples/frpc.toml) from the repository and replace the placeholders in a local copy. Select **Use this PC as the controller** and click **Save settings**, then **Enable** on the card.
3. On B, use the same server and authentication settings and a different device name. Leave the controller option unchecked. Select **Share this desktop with the group**, save and enable the card. Windows on B must support Remote Desktop hosting and have it enabled. Check **Windows Remote Desktop** and the listening port under **This PC**. FRPDeskLink leaves Windows firewall rules and Remote Desktop settings unchanged.
4. On A, open **Devices**, find B and click **Connect**. You can also select B and use **Copy address** in the Windows Remote Desktop client (`mstsc`). Verify the certificate and sign in with an account authorized on **B**. FRPDeskLink does not store Windows passwords.

The controller can also share its desktop with registered PCs. **Online · Shared** means that the PC recently responded and published its FRP endpoint. **Connect** also checks for a Remote Desktop response. A successful desktop connection clears an earlier tunnel error, including when connecting directly with mstsc. A port conflict clears once the local listener can bind.

Starting in 1.9.2, **Devices** shows desktop activity below the connection status. When A connects to B, A shows **Using remote desktop** and B shows **Desktop in use**. If B also connects to another PC, it shows **Incoming and outgoing**. The tray panel and tooltip show only this PC’s activity. Each indicator clears after the last connection in that direction closes.

An observer C receives each PC’s status without the identity of its connection partner. Upgrade all three PCs to 1.9.2 or later for C to see both sides. This status covers desktop channels through FRPDeskLink. It cannot tell whether someone has signed in to Windows or is actively using the keyboard. Desktop availability checks and update transfers do not count. A's sharing settings still determine whether B can connect back. If a PC is online and its sharing status is unknown, you can try connecting.

The app tracks device list sync separately from desktop connections. A brief sync timeout does not immediately trigger a warning. If sync keeps failing while the controller is still reachable, the app shows **Device list sync interrupted. Retrying.** If the app also loses contact with the controller, it reports the controller as unavailable. Other PCs can continue using their existing desktop channels.

From 1.9.3 the controller and other clients display each computer's sharing status in their own UI language. Older clients and stale reports may leave the reason unknown. You can still try connecting. Outgoing sessions do not change the local sharing setting.

## Understand the controller

- On A, the first row reads **This PC · Controller**. On another PC, **This PC** identifies the current computer and **Controller** identifies A.
- A new PC C waits with a **Pending** port while A is offline. An enrolled B can tell C which controller to wait for. C registers automatically when A returns. Clients never promote themselves.
- Registered B and C can still use cached addresses while A is offline. New registrations and group-wide access port changes require A.
- Select one controller per group. The app refuses a second controller when the first one is reachable. The FRP server does not keep a permanent device list. A fresh installation cannot identify an existing controller when the whole group is offline. Leave it waiting as a client.
- If a PC is still unassigned and is meant to be the first controller, select the controller option in Settings and save.

## Upgrade an existing installation

For a new installation, download the full ZIP linked on the home page. Keep `dotnet`, `frpc.exe`, `tools`, `release.json` and the license files beside the app. Hover over the version in **About** to see the installed .NET and frpc versions.

Versions 1.7.0 and 1.7.1 go through 1.7.2 first. Versions 1.7.2–1.7.4 download the 1.7.5 bridge. After restarting, the bridge checks for the component release and continues migration when available. The first migration downloads a private .NET 10 Desktop runtime and can restart the app twice. If interrupted, retry from the version button in 1.7.5.

After a successful update or on first launch after a manual upgrade, the app moves the four notices, removes identical duplicates and deletes the old `许可证` folder once empty. It retries locked files on the next launch. It leaves unrelated files, subfolders and conflicting copies in place.

### Update from within version 1.7.0 or later

**Upgrading from 1.6.0 or 1.6.1** can still trigger an approval prompt after the connection closes. For PCs with Start at boot enabled, follow the manual steps below with local access or a separate connection.

1. The tray app checks the [GitHub folder](https://github.com/liupin93/FRPDeskLink/tree/main/dist) and [Gitee folder](https://gitee.com/liup666/FRPDeskLink/tree/main/dist) at startup and every six hours. If neither responds, it retries after 15 minutes. Click the current version at the bottom left to check manually. These requests do not include your FRP server settings.
2. Click **New version** to begin. Only a new app release triggers component checks. The updater skips downloads and speed tests for unchanged, intact .NET and frpc installations. Starting in 1.9.1, it tests GitHub Raw and Gitee in parallel for every required package and tries the faster source first. The button shows the source and progress. Click again to cancel. Skipping releases downloads only the required target components.
3. Migrating an old boot task requests administrator approval once before disconnecting. Canceling leaves the existing app and connection running. The fixed `BootHost3.exe` verifies future workers without prompting during routine updates.
4. **Remote Desktop connections through this PC will disconnect during the switch.** Save your work first. If the PC was online, the new client waits about 45 seconds for FRP to reconnect. On failure the updater attempts to restore the previous version. Reconnect Remote Desktop when the PC is online.
5. Verify the version at the bottom left. Your server settings, language, identity, ports and removal history stay in the user profile. If manual recovery is required, retain the `.FRPDeskLink-update-*` backup folder in the application directory and extract the full release. Keep your local data.

The updater verifies the signatures of `latest.json` and `release.json`, versions, ZIP Git blob IDs and SHA-256 hashes, then checks each file. It rejects component downgrades and failed verification. Windows may still show an unknown publisher on initial approval. The app does not sign in to download hosts.

If a damaged runtime prevents startup, close the app and run `tools\Maintenance.exe`. Confirm to repair damaged or missing .NET or frpc files using the exact version in the signed local inventory. After a component download fails, the updater can offer the full ZIP. If the inventory or repair tool is damaged, download the full ZIP from the project home page and follow the manual upgrade steps.

### Download recovery, Windows proxy and group assistance

**Component downloads require version 1.7.5 or later on both PCs.** Version 1.7.4 can still request the bridge using the original protocol.

1. **Retry on this PC first.** Retry after changing your Windows proxy settings. The updater selects sources separately for the signed catalog and each package. It uses the GitHub API for a file only when both direct sources fail to provide a valid copy. It skips sign-in pages. For Gitee it allows one HTTPS redirect to the same repository and file on `raw.giteeusercontent.com`, including for speed tests and resumed transfers. Versions through 1.9.0 still use their original download logic. If that first upgrade fails, download the full ZIP manually.
2. **Confirm on the requesting PC.** Scheduled checks retry locally. If a manual check fails, **Check via group** only retrieves release information. Starting the update still tries this PC's own connection first. **Update via group** appears only after local sources fail and a compatible PC is online. Canceling sends no request to the group. The next retry starts locally.
3. **The app picks a helper.** It asks up to three online PCs at a time for release details. The controller and ordinary clients can both help. Within each batch, the quickest response with a matching version and Git blob ID wins. Only one PC relays the package at a time. If it fails, the app tries another. Hover over the download button to see the helper's name.
4. **The helper needs no approval.** It streams the official ZIP on demand, using download and upload bandwidth. The main window and tray panel show a temporary status. The helper does not cache the ZIP, install it or restart. Canceling, disconnecting or receiving a membership revocation stops the relay. Before sign-in, the boot task uses its own network settings. Once the tray connects, the helper uses the signed-in user's Windows proxy.
5. **Only the requester saves progress and verifies the package.** An interrupted transfer may leave per-component `update.partial.*` and verified `update.ready.*` files in the local data folder. A retry resumes only the same Git blob and starts over if the source ignores range requests. Completing the transfer or clearing local data removes this file. A failed signature or package check leaves the current version in place. Save your remote work before installation.

### First migration or manual upgrade

Exiting interrupts sessions forwarded by this PC. Upgrade while you have local access. Keep the current data folder.

1. If a boot task is enabled, turn off **Start at boot** in the old version and save. The task uses a separate copy of the program. Replacing the extracted files alone leaves that copy unchanged.
2. Exit the old version from the tray. Extract the full ZIP into an empty folder to avoid mixing runtime versions. Open it as the same Windows user.
3. Verify the device name, controller and ports. Enable **Start at boot** again and save if you want the new version to run before sign-in.

Since version 1.4, the app converts older `device.dat` files before use. It validates the original identity, device list and ports, writes a temporary file and reads it back before replacing the original. A rotating backup holds the previous file. If decryption or validation fails, or the file comes from a newer unsupported version, startup stops and leaves it intact. Keep the data for diagnosis.

Existing groups retain the controller, identities, ports and removal history. An untouched, automatically created single-PC list from 1.2 returns to the waiting state. Select the controller option if that PC should manage the group. A manually designated controller keeps its role.

## Start before Windows sign-in

On each PC that should come online at boot, select **Settings → Start at boot**, click **Save settings** and approve the Windows administrator prompt. A legacy sign-in entry keeps its old behavior until you opt in.

| Action | Result |
|---|---|
| Enable | A visible task named `FRPDeskLink - <user SID>` runs under Windows LocalService. The fixed boot host and frpc are copied to the protected folder `%ProgramFiles%\FRPDeskLink-<user SID>`. No Windows service or personal Windows password is required. |
| Restart the PC | The worker connects with the saved identity once the network is available. To access the desktop before sign-in, enable Remote Desktop in Windows and desktop sharing in the app. |
| Sign in, lock or sign out | The sign-in entry opens the tray and attaches to the existing worker. The worker started at boot keeps its connections during lock and sign-out. |
| Exit the app | The managed worker and frpc stop. The task remains enabled for the next boot. You can also reopen the app manually. |
| Turn off and save | With administrator approval, the app removes the task and sign-in entry. Current connections last until exit. Program files still in use may remain in the protected folder. |

To verify, leave the target at the Windows sign-in screen and wait for network access. From another PC, check its status and connect to the usual address. After sign-in, check Settings for confirmation that the tray attached to the background process. If the task failed, the tray can attempt to reconnect at sign-in. Check **Last Run Result** in Task Scheduler.

## Choose the right port

If B has port 7002, run mstsc **on A** with `127.0.0.1:7002` to reach B. The loopback address belongs to the PC making the connection.

| Example | Purpose |
|---|---|
| 7000 | The server port that both PCs use to reach frps. Use your actual server configuration. |
| 7002 | B's assigned **Access port**. The **Address** column on A shows the exact local endpoint to use. |
| 3389 | The usual Windows RDP listening port on B. Changing the access port leaves this setting alone. |

STCP uses the existing FRP connection. You do not need to expose the desktop ports on the public server.

- From 1.9.4, **Starting port**, new desktop access ports and local mappings use **7001–7999**. The controller searches upward from the starting port (default 7001), skipping assigned and reserved ports. If it reaches 7999 without finding a free port, lower the starting port or free an entry. Restarting or renaming the PC keeps its identity and assignments.
- Upgrades retain previous ports and manual mappings. Change an out-of-range starting port before allocating another entry. If an older controller sends a new out-of-range assignment, the client keeps the device on the list and blocks the new listener. Choose a local mapping in range or upgrade the controller and change the assignment.
- To change how others reach this PC, use **Edit port** in the first row of **Manage devices**. The controller checks the requested port and preserves the previous assignment on a conflict.
- To change another PC's assignment, select it on the controller, enter an **Access port** and click **Save port**. The controller checks the group and its own local listeners. Only the target restarts frpc. Sessions involving that PC may briefly disconnect. The controller shows a pending change until the target confirms it.
- For an offline target, the latest assignment on the controller takes effect when the target reconnects, even if its old port is free.
- If another program is using the local port, free it and wait for a retry, or choose **Manage server** and set a free **Local port**. On the controller, select **Change the mapping on this PC only** first. A local override takes precedence over future group assignments. The previous mapping is kept if a new local port cannot bind. Existing local overrides from older versions are preserved.

For example, A is connected to B when A changes C's port from 7003 to 7004. Only C restarts frpc. A's session with B can continue. Once the update reaches A, use `127.0.0.1:7004` for C unless A has a local override. Always use the **Address** shown on the connecting PC.

### Running alongside FRPLINK

Both apps can use the same frps endpoint (typically port 7000) and token. FRPDeskLink keeps its own `fdl-` namespace and manages only its own frpc processes. FRPLINK uses STCP entries from 8000 on demand, for example 8000 and 8001. The ranges do not reserve unused ports or restrict the server port, Windows RDP service, XTCP hole punching or virtual network traffic.

Private STCP visitors prefer 1024–6999, with free ports in 7001–7999 as a fallback. User entries take priority. The system assigns the frpc administration port dynamically. After a confirmed conflict, FRPDeskLink tries a local reload first. If a restart is needed, it waits for live desktop sessions and update transfers to finish. An exited frpc is restarted automatically. Peers only see “Recovering internal communication”. The occupying process name appears locally when identifiable. Free a busy desktop entry to restore the original address automatically.

## Tray and exit

Minimize or close the window to keep connections running in the tray. Hover over the monitor icon to see the server, this PC’s name, role, connection status and the number of other PCs online. Click or right-click to open the panel. The gear in the upper right opens **Settings**. Use the bottom row to open FRPDeskLink or select **Exit**. Double-click the tray icon to open the main window directly. Press Esc or click outside to dismiss the panel.

The panel shows the server and PC names on separate lines. Hover over a shortened name to read it in full. If no server is configured, the panel prompts you to add one. If all servers are disabled, it prompts you to enable one. In both cases the online count is hidden.

The active server card and the tray show the same status. Green means connected, blue means connecting and gray means no active server. For amber or red, open the panel or hover over the status on the card for details. For example, if a registered client is still connected to FRP but cannot reach the controller, the panel shows **Controller unavailable** and explains that the app is retrying.

The count excludes this PC. When the controller is unavailable, the panel still counts other PCs it can reach. **Unknown** means the app cannot confirm the count. **0** means it has confirmed that no other PCs are online.

Selecting **Exit** releases local listeners, disconnects active sessions and stops the frpc processes managed by the app.

## Remove or readmit a device

Only share the FRP server token with trusted users. Desktop sharing starts off. Each device uses a local certificate to prove its identity. Registration and desktop traffic use STCP without a separate dashboard account.

On the controller, select the PC in **Manage devices** and choose **Remove**. Devices close related sessions and release mappings as they receive the update. Offline devices can keep cached permissions until they synchronize.

1. On the controller, open **Servers → Manage → Manage devices → Removed devices**. Click **Allow** at the end of the relevant row. Repeat for other rows as needed. To identify an older unnamed record, compare its first 12 characters with **Servers → Manage → This PC → Device ID** on that PC.
2. Keep the controller online. A running client registers again automatically. An offline client rejoins when it next connects. It keeps its identity and requests its previous port if available. Check the new assignment in **Devices**. While removed, the client only checks for readmission through the private registration channel.

### Register a client again after clearing its data

Keep your local data during routine upgrades. If you cleared a client, keep the controller's data and enter the original server settings, credentials and device name on the client. Leave the controller option off. Turn desktop sharing back on if needed.

- After both PCs have synced on version 1.6.1 or later, the controller stores a recovery key protected by the client's Windows installation. If the previous device is offline and the same Windows installation proves its identity, the new client automatically keeps the latest port assigned by the controller. Updated peers retain their own local port overrides.
- If you cleared the data before that sync or reinstalled Windows, select **Review ID** in the original row on the controller. Compare the first 12 characters with **Servers → Manage → This PC → Device ID** on the client. Approve only if you recognize the PC and the ID matches. The previous ID then becomes invalid. You can skip removal. If you already removed the device, select **Allow** first.
- An active device cannot be replaced. After a sudden disconnect or controller restart, allow about 12 seconds for the status check. Give a different computer its own name.

## Import, data protection and reset

**Import FRP config** reads supported TOML settings, including token authentication and transport options. Confirm external token files only when you recognize the path. Existing proxies, plugins and startup commands remain in the original file. The app reports unsupported required settings during import.

Open **Settings → Local data** to view or copy the current data path. It defaults to `%LOCALAPPDATA%\FRPDeskLink`, separate from the program folder. In regular mode Windows DPAPI protects device state for the current user. Boot mode uses machine-scope DPAPI in the restricted `FRPDeskLink.Boot` subfolder. Access is limited to the user, SYSTEM and LocalService. Keep these files private. Server addresses, ports, tokens, transport settings and identity credentials are part of the encrypted state.

From 1.7.0, a local in-memory pipe supplies the runtime configuration only to the frpc child process. After loading the device state, the app removes `managed.json`, `managed.json.bak`, `managed.json.next` and `candidate.json` from its data folder. If an older worker is still running, use the manual steps to replace it. Language preferences, startup flags, binaries and signatures stay readable. You manage the original TOML, external token files and independent copies or backups.

After disabling boot startup, the app transfers the latest state back to user-scope protection when the worker stops or on the next manual launch. Keep the subfolder intact until the transfer completes. To return to an earlier, independently managed FRP setup, turn off startup, save and exit. The app leaves unrelated frpc and frps processes alone.

To reset this PC, select **Clear local data and exit…**, review the warning and choose **Clear and exit**. This removes the startup entries, disconnects sessions, clears saved server credentials, identity, device list, language preference, port records, logs and backups, then exits. Declining administrator approval leaves the task and data in place. Unrelated user files remain. The next launch starts with a fresh setup.

**Clearing the controller also deletes its registration list and removal history.** Other PCs may need to register again. To restore one removed device, use **Allow** and keep both profiles.

## Troubleshooting

| Symptom | What to check |
|---|---|
| FRP is connected but the controller is unavailable | Confirm the controller is online, the server and credentials match and the device has permission to join. Keep only one controller. |
| Online · Sharing off | Enable desktop sharing on the target under Servers → Manage → This PC. |
| Online · Failed to share | Sharing is enabled but the FRP desktop endpoint is unavailable. Check that server's logs and publishing settings. |
| Shared but unable to connect | Check the target's RDP listener and network. If Windows asks for credentials, check the account and its sign-in permissions on the target. |
| Port in use | Choose **Manage server** on the connecting PC, set a free local port and copy the updated address. |
| Offline until sign-in | Check the boot task, network availability before sign-in and the last task result. |
