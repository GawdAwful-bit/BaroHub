# BaroHub Windows host and Steam client

Use PowerShell 7 on Windows with Barotrauma 1.15.38.1 and Home & Harbor 1.29.3.1. The host runs the authority and workers on one computer. It uses your local game install for content. The release ZIPs contain only BaroHub code and setup files.

## Host a campaign

Extract the host ZIP to its own directory. From that directory, start the host with a data directory outside the package. Keep the PowerShell session open while hosting.

```powershell
pwsh -File ./scripts/Start-BaroHubHost.ps1 -BarotraumaDir 'D:\SteamLibrary\steamapps\common\Barotrauma' -DataDirectory 'D:\BaroHubWorld'
```

The host creates a new world on its first run. Run the same command to reopen it. Use `-InitialSave` only to import the initial map into a fresh data directory. Existing Home & Harbor ownership flags or shared research in an imported save do not identify individual owners.

For other players, choose the network interface with `-BindAddress` and the address guests can reach with `-AdvertiseHost` on first start. The default is loopback. Use `-InstallFirewall` to install Windows rules for the campaign entry and workers. Approve the Windows administrator prompt. Add `-InternetGuests` when installing rules for internet play.

Add `-ListPublicly -ServerName 'Your campaign name'` to advertise the hub in Barotrauma’s server browser. Only the master lobby advertises. Private hosting is the default, and `-ListPublicly:$false` disables the listing on the next start. With the default three worker slots, share port **28206** for Direct Join and forward UDP 28206 and 28207 for the game and Steam queries. Also forward the three UDP worker game ports 28200, 28202 and 28204 so redirected clients can reach their sessions. BaroHub keeps worker addresses out of the player’s join workflow. The entry port is `BasePort + 2 * WorkerSlots`, followed by its query port. [Barotrauma dedicated server port forwarding](https://barotraumagame.com/wiki/Hosting_a_Dedicated_Server)

Share the campaign’s entry address and password with invited players. The host's password is in `host.json` in the data directory. The generated `barohub.client.json` is also available for earlier clients and scripted local tests.

In a fresh world, the first crew leader to depart in the starter submarine becomes its player owner.

## Set the work-shift duration

Edit `world/barohub.settings.json` inside the host data directory. Set `shiftSeconds` to a whole number from `1` to `86400`. The default `600` gives ten-minute shifts. For five-minute shifts, use `"shiftSeconds": 300`.

The host reads changes while running. It preserves how far the current shift has progressed, including when the clock is paused, and processes overdue shifts on the previous schedule before applying the new one. If an older settings file omits the field, the host keeps its campaign's saved duration. On first launch, `-ShiftSeconds` sets the initial duration. Use the settings file for later changes.

## Install the Steam client

Subscribe to the matching Workshop item, or extract the matching Steam ZIP’s `LocalMods` folder into the Barotrauma installation. When switching from the ZIP to Workshop, close Barotrauma and move the old `LocalMods/BaroHub` folder outside the game installation before enabling the Workshop copy. Barotrauma 1.15.38.1 can select an installed local copy over the enabled Workshop copy during login. With BaroHub 0.1.7 or later on the client and host, players can join through the campaign lobby without a connection profile. Players on the host network use the LAN address, and internet players use the advertised address. Handoffs keep the address used for the first connection.

Start Barotrauma from Steam, enable BaroHub in the Mods menu, and approve its custom code when prompted. Select the campaign in **Server Browser** or use **Direct Join** with the host's entry address. Enter the password in Barotrauma’s normal prompt. After authentication, the lobby supplies the worker ports and BaroHub joins the destination round automatically. The client keeps the password in memory for handoffs during that visit. First-time players start at the campaign's entry station. Returning players rejoin their former crew's original worker if it is still running with a crewmate aboard. Otherwise they return to the last station they visited. A handoff in progress or a recovered hosted session can already have a worker assigned in the save.

To leave, disconnect to the main menu through the game. The worker saves your living character and carried gear when it handles the disconnect. If you close with Alt+F4 or lose your connection, that save can still happen when the worker detects the disconnect. If the worker cannot finish the save, your character returns from its last committed checkpoint. The lobby does not need to stay open for the worker to save.

### Steam Workshop distribution

Barotrauma supports publishing native C# plugins from the Mods menu. Stage only the release mod folder for upload. Keep connection profiles, campaign saves, and Windows host scripts outside the upload folder. After publishing, close the game and move the local publishing copy outside the game installation before testing the subscription. Barotrauma asks players to approve the first load of a code mod. Test a subscription against the matching host build before widening the item's visibility. [Workshop publishing guide](https://regalis11.github.io/BaroModDoc/Intro/Publishing.html) [Plugin approval guide](https://regalis11.github.io/BaroModDoc/Plugins/WhatArePlugins.html)

## Share and gift assets

Enter these commands in normal game chat. `!posse` and `!gift` show all commands.

- Create a group with `!posse create <name>` and get its code with `!posse list`. Invite a player with `!posse invite <posse code> <player name>`. They can find the invitation with `!posse invites` and accept it with `!posse accept <invite code>`.
- Find your asset IDs with `!posse assets`. Use `!posse share sub <asset ID> <posse code>` or `!posse share station <asset ID> <posse code>` to share an asset. Use `!posse unshare <sub/station> <asset ID>` to remove its designation.
- Posse members find available shared submarines in **Switch Submarine**. An owner present in the station round approves a swap away from their docked hull. For a shared hull whose owner is absent, a posse member in the round can approve. At a shared station, posse members can manage construction and settings. Research stays personal.
- Offer an asset with `!gift offer <sub/station> <asset ID> <player name>`. The recipient uses `!gift list` and `!gift accept <offer code>`. Either side can close a pending offer, and both must be loaded in the campaign when the gift is accepted.

## Stop, back up, and update

While the host runs, use a second PowerShell window to stop it. The command waits for the workers to commit their checkpoints and for the authority to exit.

```powershell
pwsh -File ./scripts/Start-BaroHubHost.ps1 -DataDirectory 'D:\BaroHubWorld' -Action Stop
pwsh -File ./scripts/Start-BaroHubHost.ps1 -DataDirectory 'D:\BaroHubWorld' -Action Backup -Archive 'D:\Backups\Europa.zip'
pwsh -File ./scripts/Start-BaroHubHost.ps1 -DataDirectory 'D:\BaroHubRestored' -Action Restore -Archive 'D:\Backups\Europa.zip'
```

A backup contains the host connection settings and campaign data, including native checkpoints, parked hulls, characters, research, station progress, and the generator ID counter. Restore into a new directory and start it using the same host command and the new data path. Use one copy at a time when both use the same ports.

For an update, stop the host, make a backup, install the matching host and client releases, and start the new host with the existing data directory. For the password-only flow, move any old `LocalMods/BaroHub/barohub.client.json` out of the game folder before launching. If a worker or the host process crashes, the host recovers from the latest committed checkpoint. After a crash, work since that checkpoint may need to be repeated. Read `runtime/status.json` and the logs under `instances` to diagnose startup or recovery.
