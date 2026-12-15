# BaroHub master design

BaroHub is a multiplayer Barotrauma campaign for several crews sharing one Europa map. A master server owns the campaign world, including Home & Harbor work shifts and travelling NPC ships. Dedicated game servers start and stop on demand. Two crews can explore different parts of the map at the same time, meet in an already-running session, and leave an outpost independently.

**Status:** The headless authority and dedicated session workers run concurrently. The manual LAN playtest transferred a player's flashlight. The automatic LAN playtest verified that the BaroHub client connected to a running station without a password prompt or Join click, regained its character, and received the station's attachment confirmation. The empty voyage shut down and the station kept running.

## Barotrauma modding findings

The Companion Update introduced a native C# plugin loader, which Home & Harbor itself uses. Start with a native server plugin for round integration and a native client plugin for the shared map, crew controls, and server handoffs. Use the documented plugin lifecycle, hooks, and networking first. Keep any game-internal patches behind a version-specific adapter and test them against the installed binaries. The two plugins can be built and tested separately. [Companion Update announcement](https://barotraumagame.com/announcements/home-harbor-in-under-two-weeks/), [official plugin guide](https://regalis11.github.io/BaroModDoc/Plugins/GettingStarted.html), [plugin networking](https://regalis11.github.io/BaroModDoc/Plugins/Networking.html)

Every Steam player in the current BaroHub playtest needs Home & Harbor because the launcher enables the expansion on the server. The free Companion Update supplies the plugin loader and roaming NPC submarines. The current launch and station-save paths also use Home & Harbor for claimed outposts, construction, and the expanded station economy. [Home & Harbor multiplayer requirements](https://store.steampowered.com/app/3714450/Barotrauma_Home_Harbor_Expansion/)

The local Steam install has base game and dedicated server **1.15.38.1**, Home & Harbor client and server DLLs **1.29.3.1**, and Steam build **27259409**. The dedicated server uses .NET 8. Public source references below are pinned to the December 9 public commit. The installed binaries report a different source commit, so match signatures and test behavior on the installed build before relying on a hook. Record executable and content-package fingerprints in each integration run. [Public source commit](https://github.com/FakeFishGames/Barotrauma/commit/7a1781da463d2cb955f56aa212e5ae047459745f), [dedicated server guide](https://www.barotraumagame.com/wiki/Hosting_a_Dedicated_Server)

### Campaign and work shifts

The stock multiplayer campaign has one game session with one current map location and selected destination. Its server transition code advances the world before saving or reloading the campaign. The stock step calculation uses ten minutes of round time per shift, rounded down and capped, with a minimum shift for forward travel. A shortcut lacks that minimum. A world step updates missions, stores, location and faction state, and calls the DLC economy hook. The hook runs outpost production, resource updates and taxes, and revalidates research. It can skip generators whose effects have already been simulated during an outpost round. These behaviors make both the elapsed time and the round context part of the integration. [Multiplayer transition](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaServer/ServerSource/GameSession/GameModes/MultiPlayerCampaign.cs#L392-L456), [shift calculation](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaShared/SharedSource/GameSession/GameModes/CampaignMode.cs#L960-L986), [map progression](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaShared/SharedSource/Map/Map/Map.cs#L1357-L1490), [DLC economy hook](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/DLC/Home%20%26%20Harbor/SharedSource/Economy/EconomyHooks.cs#L93-L158)

### Travelling NPC submarines

Timed submarine encounters use mission state. The map draws an icon along the route using mission age and an estimate based on the client's local round time. The installed DLC mission definitions include travelling missions that complete when their time limit is reached. This affects game state as well as the map display because a successful shipment can deliver resources and an interception can change that outcome. BaroHub therefore needs authoritative encounter state and progress, a shared rendering input, and a way to arbitrate live encounters. [Client map icon and local estimate](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaClient/ClientSource/Map/Map/Map.cs#L51-L70), [encounter placement](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaShared/SharedSource/Events/Missions/SubmarineEncounterMission.cs#L485-L510), [Home & Harbor release notes](https://store.steampowered.com/oldnews/?appgroupname=Barotrauma&appids=602960&feed=steam_community_announcements&l=english)

### Mid-round join and character state

The stock server has a mid-round entity sync path and a plugin hook after a joining client is ready. Campaign character data has save and restore paths for health, inventory, orders, and wallet. These are starting points for boarding and reconnecting. Cross-server handoffs still need explicit identity, spawn placement, and source character retirement. Prove that the stock join and respawn paths can hydrate the right character at an authorized point without restarting the destination round. [Server mid-round sync](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaServer/ServerSource/Networking/GameServer.cs#L1395-L1444), [character persistence](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaServer/ServerSource/GameSession/GameModes/CharacterCampaignData.cs#L157-L200)

## Shared world architecture

The master owns one versioned map and an ordered history of accepted changes. Store the map seed and content fingerprint, world shift, locations and connections, discovery and gate state, mission and event state, faction and story state, outposts, economy, research, shortcuts, NPC traffic, and persistent crew, submarine and player records. Assign stable campaign IDs to map objects and encounters so another process can refer to the same object. Use the same map topology and content in every process and keep each crew's location, route and mission selection in its own record.

A dedicated server owns the live entities and physics for its assigned session. The supervisor starts it with isolated settings, saves and ports, then waits for plugin readiness and a matching campaign revision before routing players there. Resolve simultaneous requests for the same station or reserved encounter to one worker. Open separate workers for independent trips. Lease persistent entities to one worker at a time and attach a generation number that changes on reassignment so a recovered old process cannot commit stale changes. Drain an empty worker only after transfers and final checkpoints are resolved. Reopen from the last confirmed checkpoint after a crash or idle shutdown.

Workers send gameplay outcomes and validated mutation requests to the master with stable operation IDs and expected state versions. The master serializes shared mutations, records the outcome once, and publishes a new revision. For example, an old worker cannot resurrect a finished shipment, and simultaneous orders cannot spend the same inventory. Clients receive a full snapshot on join and ordered updates afterward. A gap triggers a fresh snapshot. The game can keep running locally through a brief master outage, while shared commits and handoffs wait for recovery.

### World shift authority

One headless authority holds the campaign map, controls its world clock, and hosts the initial connection lobby. It directs authenticated players to session workers. Workers report loaded players, location, transition, active missions and outpost effects, and must suppress their own authoritative world advancement. Validate the transition call sites and save/load hooks because the world progress callback runs after core mutations have begun. Commit each shift together with its resulting world state. Retries and restarts must neither repeat a shipment delivery nor lose an accepted step. [DLC campaign save and load hooks](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/DLC/Home%20%26%20Harbor/SharedSource/Campaign/CampaignSaveLoadHooks.cs#L8-L107)

The master reads `shiftSeconds` and `runWhileEmpty` from the world's copy of [barohub.settings.json](barohub.settings.json). The default shift interval is ten minutes (`600` seconds). A live duration change keeps the current shift's progress, including a paused shift. With the default `runWhileEmpty` set to `false`, the last loaded player leaving pauses the clock and the first player loading into any game server resumes the remainder of the shift. A lobby connection or saved character alone does not count. After a master restart, workers must re-confirm which players are loaded. With `runWhileEmpty` set to `true`, an empty world keeps advancing and restart catches up elapsed deadlines. Local round completions, shortcuts and short trips contribute no additional shift credit. Offline raid protection for player-owned stations is deferred.

Before enabling concurrent work shifts, prove that an occupied station can account for resources consumed or produced in the live level. The same work cannot be credited by the station worker and the master. The master also needs each active mission that should be protected from expiry and the relevant location and destination context for map changes while crews are present or inbound.

### Live station progress

Station workers capture native Home & Harbor progress about every 15 seconds during play. Native departure, station reload, station split and Save and Quit also capture the saved station. The worker waits for master acknowledgement before completing a managed departure or reload. Queued module moves are recorded in the station checkpoint and restored on reopen. The native reload applies the geometry changes and rebuilds hallways.

When the game saves newly spawned bots during startup, BaroHub keeps the station layout that generated the current round in the join archive. Connecting clients use the same inputs for Barotrauma’s level verification.

The master checks the worker's station, process generation and preceding station checkpoint. It merges the worker's changes into the latest native world archive. Construction and casualty timers can advance while a snapshot is in transit. Changes to a shared numeric resource can be merged with the intervening work-shift change. Conflicting edits are retained in the worker's checkpoint for recovery. The master keeps its own unrelated stations, clock and ship traffic.

The master ages temporary station effects, including happiness penalties from casualties. A live save appends newly applied effects while keeping the master’s timers and expirations. The next round’s startup gets a fresh deadline after the station save is acknowledged. An ended round reports zero loaded players while waiting.

Station saves include casualty records, population, station type, faction, conquest state, and pending location type changes. If a crew leaves a depopulated station, the master can run the native abandonment and succession rules while the area is empty. Future visits use the resulting location and faction. The headless world's anchor is eligible for the same progression as other empty locations. The normal clock setting still determines whether shifts run with nobody online. [Native location progression](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaShared/SharedSource/Map/Map/Map.cs#L1493-L1560)

A forced process kill can lose changes since the last completed checkpoint. [DLC station serialization](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/DLC/Home%20%26%20Harbor/SharedSource/Outposts/PersistentOutpostData.cs#L926-L1055)

### Personal research and generator IDs

The master stores each authenticated player's projects and completed technologies in `campaign.json`. All stations that player owns contribute to the same active project on the master’s work shift. Research tiers use that player’s active workstations, including facilities at other stations they own. A player can select or clear their project at a station they own. Station events can unlock technologies for that station’s owner. Personal research and research-gated recipes follow the account through crew changes, station loss and travel. The BaroHub client receives its account’s profile and uses the existing Home & Harbor research screen. The master and clients should use matching BaroHub builds. [Native research manager](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/DLC/Home%20%26%20Harbor/SharedSource/Research/ResearchManager.cs), [native research production](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/DLC/Home%20%26%20Harbor/SharedSource/Economy/ResourceGenerator.cs#L959-L965)

Research changes saved by a station are committed with its station checkpoint. Concurrent shifts preserve newer research points, and duplicate station publications have no effect. Legacy campaign-wide research has no authenticated owner. Personal profiles start with the DLC defaults when upgrading such a save.

The master and workers reserve generator IDs from `generator-ids.txt` in the hub world directory. The file records the last reserved number and survives every worker restart. Existing generator IDs are kept in their station or submarine archives with the native dweller assignments. Unused IDs from a retired worker stay reserved. Back up and restore the entire hub world directory together. [Native generator ID persistence](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/DLC/Home%20%26%20Harbor/SharedSource/Items/ResourceGeneratorBaseComponent.cs)

### NPC ship authority

The master publishes the native travelling ship roster with each committed world checkpoint. Workers send clients each ship's route, direction, age, and remaining path. Clients refresh the master clock every two seconds and interpolate within its current work shift. They stop at the shift boundary until the master publishes the next snapshot. The clock's pause setting also freezes map movement. On BaroHub workers, the native renderer draws the icons and arrival tooltips once the shared roster is available.

Before a voyage round starts, the master reserves its eligible timed NPC encounters for one worker. The client receives the same encounter plan in the native round-start packet and uses it to generate the NPC hulls. A crew joining that route enters the live encounter through the occupied-voyage handoff. The master holds each reserved leg's age and freezes its map icon while the encounter is active.

The worker reports confirmed defeats and the native end-of-round result. A surviving transport resumes the itinerary when the round ends, or delivers if it has reached the correct exit. The master applies cargo, faction, and route-continuation effects once, and keeps the ship's encounter ID on its next leg. A terminated worker releases unresolved leases. NPC damage and crew casualties remain in the live round. The worker applies the native player payout at round end when the encounter completes.

The plan is fixed at round start so late joiners generate the same level. A ship moving onto a route after the round has already started becomes eligible at the next round start.

## Crews and in-progress sessions

A crew is a live party with its own membership, invitations and leader. Track crew membership, asset ownership, physical location and game connection independently. Multiple crews can coexist inside the same loaded level and keep their crews after joining it. Leaving a crew at a station keeps the player at that station and offers a way to form or join another crew. Membership changes at sea leave the player physically in the current session until an eligible transfer occurs.

The crew leader selects a route and missions on the campaign map. Crew membership determines who goes, including crew members ashore and members of other crews aboard the departing submarine. When another crew remains at the station and the route is empty, BaroHub starts a voyage worker for the departing crew. Once that worker has loaded the saved hull and missions, BaroHub checkpoints the remaining characters and restarts the station on its original address with the berth empty. The client reconnects to the assigned round. The vacated station uses a static outpost module because Barotrauma requires a primary submarine file at startup.

Crew membership is locked during a prepared departure. Everyone in the departing crew must be assigned to the source station. A player already included in the prepared handoff can finish their voyage join later. Joining, leaving or inviting into a crew in port keeps the player's character at its current location.

### Faction reputation

Players keep a personal standing with each faction across crew changes, transfers and restarts. For faction interactions, use the current leader's personal standing. A solo player is their own leader. A credited crew action adjusts the personal standings of the members who are loaded in that crew's session. Each adjustment starts from that player's own standing. A leadership change updates the crew's effective standing without altering anyone's personal history.

The master persists personal standings and applies each worker-reported action once. The worker records the participants when the action happens so a disconnect or late join before publication cannot change who gets credit. Faction bounds, initial standings and passive recovery come from Barotrauma's faction definitions. The worker sends each client their crew's effective standings through the native campaign update and uses those standings for faction checks that have a known player, including NPC friendliness. Native penalties for attacking NPCs, damaging structures, uprooting plants and witnessed theft use the acting crew. Mission rewards use the voyage crew when known. Scripted changes use the event's player target or the sole active crew. Events with no identifiable crew, station-wide security alarms and native spawn-point selection still use Barotrauma's campaign or team state. [Native reputation rules](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaShared/SharedSource/GameSession/Data/Factions.cs)

### Area occupancy and handoffs

| Destination | Routing |
| --- | --- |
| Empty station or route with one travelling hull | Keep the current server, address, connected crew, and native campaign hull. Let Barotrauma transition rounds and apply the master's current map, work shift, and travelling ship state before opening the next round. |
| Empty route, with another crew staying at the source station | Keep the station address for the crew staying behind. Start a separate voyage worker for the departing crew. |
| Station with loaded players | Join the existing station round. Spawn the arriving crew in the station, preferably inside the airlock, and make the arriving player's saved hull available at the submarine switch terminal. Keep the currently docked hull and its inventory in place until a switch is approved. |
| Route with loaded players | Join the same route session even if the other crew entered from the opposite end. Keep the arriving submarine and crew at the source until the destination can reserve a clear spawn for the full hull near its entry side. Attach the crew when the destination has spawned the hull. |

The authority uses authenticated players loaded into a round to determine occupancy. An unused worker can yield its area without a reconnect. An idle worker with saved or assigned state needs a safe way to hand that state back before it can yield. Until then the move waits. Arrival reservations prevent two crews from independently opening the same empty area. On a failed handoff before commit, release the reservation and restore play at the source. Once a station confirms an occupied arrival, retire the empty voyage worker.

The worker selects the native round transition for an unoccupied destination and requests a shared-station handoff only while the destination has loaded players. Station handoffs persist the incoming hull and spawn the arrivals inside the station. The preferred airlock placement is still open.

### Joining an occupied voyage

The crew leader selects the route on the campaign map. When the route is occupied, the station saves the crew and their hull and waits for the voyage worker to find room at the correct end of the route. The destination checks terrain, loaded hulls, and swimmers. It repeats the clearance check immediately before spawning. Approaching from the opposite station uses the other end of the same level.

The voyage stays in its current round with its current missions. Its clients load the incoming hull with the same native entity IDs as the server before receiving updates for it. The crew then reconnects directly and takes control aboard its own hull. A late crewmate follows the same path. Each vessel retains independent helm settings. The server checks personal ownership and current crew membership at the helm.

Occupied voyages require the matching BaroHub client on all connected players and support standalone player submarines. A crew can dock at either outpost on a shared voyage. BaroHub saves the docked hull and its crew, then removes that hull from the voyage once the destination is ready. The remaining crew keeps its current level, helm and cargo. When the outpost has no worker holding gameplay state, a new station worker loads the arriving ship in its berth. When an existing worker holds the station, the crew joins that round and its ship appears in the owner's **Switch Submarine** list. The final hull can return to either end through the native round transition when the station is vacant and available.

The landing station can reopen from the arriving submarine archive if it crashes after release and before the crew arrives. In a shared voyage, the worker checkpoints its registered hulls and loaded characters together about every 30 seconds and again when preparing a split landing. Recovery opens a fresh round on the same route from the latest complete checkpoint. It restores the surviving hulls and their cargo and places secondary hulls at their saved positions when clear. A hull already released to a station is excluded from the recovered fleet. Players displaced by an unexpected worker exit follow the last-station reconnect rule, and players already in a prepared handoff resume that handoff. Transient level activity resumes under the fresh native round, and changes after the last accepted checkpoint can be lost.

At a station with two live registered submarines, the departing leader chooses their crew's docked hull through the normal map departure. The restart keeps the other hull and its cargo at the station. The supervisor reopens that station on its original address and the remaining players reconnect with their saved characters. Occupied station arrivals normally park the incoming hull, so exercising two live hulls at a station requires staging that fixture.

### Player ownership and crew access

Each player submarine and claimed station belongs to an individual account. Store its player ID on the asset. Crew invitations, departures, leadership changes, and station or voyage handoffs preserve that owner. The submarine owner and members of their current crew can pilot it while aboard. A former crewmate can still be a passenger and loses crew-based helm access. A player can provision a personal vessel while serving in someone else's crew.

An accepted Home & Harbor claim binds the station to the authenticated claimant. Station management is available to the owner. Joining the owner's crew, leading that crew, or hosting the city round grants no station ownership. NPC and faction stations remain world locations until a player claim is accepted. The game stores a campaign-level `IsPlayerOwned` flag, so BaroHub records the account separately and will use it to authorize DLC management actions. Offline protection can use the owner's account presence once it is implemented. [Home & Harbor claim and management](https://www.barotraumagame.com/wiki/Outpost_Ownership), [DLC ownership flag and claim method](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/DLC/Home%20%26%20Harbor/SharedSource/Outposts/PersistentOutpostData.cs#L613-L642)

Existing submarine records with a player owner retain that ID when the master loads them. Pending swaps from earlier saves are cancelled if the recorded requester or approver lacks the required ownership. A legacy vessel record that contains only a crew requires an explicit player assignment before loading.

### Posses, gifts, and reconnects

After the server confirms a disconnect, the player leaves their live crew and loses crew-based access. The master remembers which crew and worker the player left so it can check whether they can rejoin. BaroHub's own handoffs and round restarts preserve crew membership.

A posse is a persistent group with independent membership and invitations. A player can belong to multiple posses. The master saves membership across logouts and host restarts. Posse members can be in different crews and sessions, and the posse has no effect on crew departures or faction reputation.

An owner can designate a submarine or station for one of their posses. Members can use the shared asset while its owner is offline or elsewhere. The master reserves a shared submarine for the crew using it, including when two posse crews share a live level. At a posse station, members can manage construction and station settings. Research stays personal. Only the owner can give the asset away or change its posse designation.

The owner can offer a submarine or station to another online player. The recipient has to accept while both players are online. A gifted submarine must be docked or parked when the transfer is accepted. The master rejects transfers during a conflicting voyage, swap, or station transition. Ownership changes on the existing asset record, preserving its cargo or station progress. The gift clears its prior posse designation and the new owner can share it again.

The campaign has one stable entry address and an optional single server-browser listing. The master runs the login lobby beside the world clock. After the game authenticates the connection, it matches the account to the character save and directs the BaroHub client to a ready worker. The worker loads the character and its gear. The login lobby has no playable level and does not count as an occupied area. Workers stay hidden in the browser, and their UDP game ports remain reachable for automatic handoffs.

The master records the last station each account successfully visits. A reconnect in the middle of a BaroHub handoff follows the handoff destination. Otherwise, if the worker the player left is still running and at least one member of their former crew is still loaded there, the player rejoins that crew and spawns with it on that worker. If either condition fails, the character loads from their last committed save at their last visited station, or at the campaign entry station if there is no prior visit. Returning to port moves the character and carried gear. The vessel stays where it was. Before restoring the player, the master must ensure there is only one playable character and one set of carried items across workers.

Workers capture native station and character state on the game thread. Status and presence messages, station-progress file writes, and durable flushes for periodic recovery archives run in the background. The master acknowledges each checkpoint after its files are written and flushed. A completed capture alone cannot release a character or let a worker shut down.

### Submarine swaps at a station

At a friendly station, open the native **Switch Submarine** terminal. The list shows the authenticated player's own BaroHub hulls and those shared with their posses. Hulls away from the station appear with their availability and cannot be selected for a swap. Choose a hull berthed at the station and use the normal Switch button. The owner of the docked submarine gets an approve or deny prompt. If a shared hull's owner is absent, a present posse member can authorize the switch. An empty berth can take an available personal or posse hull directly.

After approval and once the outgoing hull is clear, the worker saves the hull with its cargo and records the characters ashore. The master commits both hull assignments and a station recovery checkpoint together. The worker calls Barotrauma's native submarine switch with item transfer disabled. It loads the next station round on the same dedicated process and port. If the process fails after the commit, the supervisor can recover the station from the checkpoint. [Native submarine switch](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaShared/SharedSource/GameSession/GameSession.cs#L430-L449)

The native adapter swaps unoccupied player hulls at a vertical station berth. Barotrauma's stock submarine ID allocator uses the number of live hulls, so removing an earlier hull can make a later load try to reuse an active ID. The adapter allocates a free ID when loading a replacement. A client must load and register the matching hull and entity IDs before the worker can enable this adapter in a player session. [Stock submarine ID assignment](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaShared/SharedSource/Map/Submarine.cs#L2060-L2069)

### PvP and permadeath

Set `pvpEnabled` and `permadeath` in [barohub.settings.json](barohub.settings.json). Both default to `false`. For a running world, edit its copy of the file. PvP changes apply to active workers. Permadeath changes apply when each worker starts its next round.

- `pvpEnabled` enables native friendly fire and player-attributed attacks against other player hulls. With it disabled, those damage paths are blocked. Damage from AI and environmental hazards follows the game's rules.
- `permadeath` uses Barotrauma's permanent character death. The master invalidates the previous character's saves so reconnecting, switching workers, or replaying a pending handoff cannot recreate carried loot. A player can obtain a new character under native campaign rules. [Barotrauma server settings](https://barotraumagame.com/wiki/Serversettings.xml)

### Sunk submarines and salvage

The worker confirms a registered hull as sunk when it stays at least 90% flooded for ten seconds while grounded on terrain or in the game's crush-damage zone. Passing the game's deepest entity boundary also counts as a loss. The wreck keeps its remaining physical contents in the live level. Crews can move salvage into their own inventories or onto a surviving submarine, where it follows the ordinary save rules.

The master retires the sunk hull's playable record and its earlier archives. A worker filters old campaign saves against that record, including linked hulls. With permadeath on, the hull is permanently lost. With permadeath off, the next reload of that submarine uses a replacement of the same hull with its fixed equipment and an empty hold. Recoverable items stay with the wreck until players salvage them or the round unloads. Reloading replaces the wreck, so items already salvaged cannot turn up again in the replacement. [Native wreck behavior](https://github.com/FakeFishGames/Barotrauma/blob/7a1781da463d2cb955f56aa212e5ae047459745f/Barotrauma/BarotraumaShared/SharedSource/Map/Submarine.cs#L457-L465)

The two-player checklist covers independent helm input, physics, docking, spawn assignment and a station split that preserves the other hull's cargo.

## Test harness

Use a .NET 8 test runner that can run from a clean checkout without Steam for model and process tests. A second mode uses the user-owned installation to stage isolated, disposable game workers with unique ports, working directories, save roots and logs. Exercise native plugin contracts on the server process and use a scripted client or in-engine test probe for join and entity-state checks where available. Record build fingerprints, fixture seed, ordered operations, player and worker assignment, world revisions, canonical state hashes and worker logs for failed runs.

### Model and process checks

| Area | Automated proof |
| --- | --- |
| Shared map | Two workers take different routes, commit changes in both orders, catch up after missing a delta, and converge on the master's global state while preserving distinct local destinations. |
| Work shifts | Verify both empty-world settings, preserve a partial shift across disconnect and restart, and inject a failure before a shift commits. Compare shift counts, outpost output, stock and research after restart and replay. |
| NPC ships | Compare progress and direction across workers at the same revision and at different local round ages. Race two intercepts and race an interception with arrival. Verify one authoritative outcome and at most one delivery. |
| Parties | Exercise concurrent invitations, duplicate accepts, leave, leader departure, seat reservation and station split, with stable membership and no unwanted relocation. |
| Player ownership | Verify that a non-leader can own a submarine, ownership survives crew changes and restart, former crewmates lose helm access, and a station claim grants management to the claimant. |
| Transfers | Exercise in-progress admission, lost acknowledgements, duplicate delivery, reconnect and crashes at each transfer phase. Assert at most one playable copy of each character, inventory and submarine. |
| Area routing | Keep the same worker and hull on unoccupied moves, distinguish an idle process from loaded players, race concurrent arrivals, preserve the latest master revision, and recognize the same occupied voyage in both directions. |
| Submarine swaps | Exercise denial, owner approval, another player's attempt to approve, occupied hulls, competing requests and a swap back. Compare submarine inventories and check that the station's players and round persist. |
| Worker lifecycle | Exercise simultaneous launch requests, a failed boot, port conflicts, idle draining, recovery and stale-generation rejection. Verify isolation by running multiple workers together. |

### Dedicated server and DLC checks

1. Boot an isolated server with Home & Harbor and verify that the native plugin loads, connects to the coordinator and can open a disposable campaign without an interactive admin.
2. Capture native save/load and world-step fixtures without entering a playable level. Compare ship age and arrival, shipment effects, outpost resources, construction progress, research, and active outpost resource accounting.
3. Run two real workers with independent routes. Apply the same master revisions, verify their projected NPC ship and outpost state, then interrupt a worker and check recovery against the committed state. Check that a local transition never independently advances shared state.
4. Use the actual network and game spawn paths where scriptable. Join an active session with an authorized character, check its placement, inventory and health, and verify that the round ID and existing roster survive. Exercise station split, departure and return. If scripted clients cannot exercise a path, report it as pending player validation.

### Player testing

Use the [release playtest checklist](docs/two-player-playtest.md) to verify live behavior and record results. It identifies which checks can run solo, which need a second Steam player with Home & Harbor, and which need three concurrent players.

## Implementation order

1. Build the deterministic test harness, the master state store and a fake worker. Prove convergence, worker lifecycles and transfer failure recovery.
2. Spike the pinned dedicated server and native plugin to verify headless boot, transition interception, DLC save/load, authoritative world stepping and shipment projection. Treat the one-crew fixture comparison as the gate for concurrent DLC simulation.
3. Prove a running-station arrival with real workers while preserving the player's character, carried gear, and docked submarine. The manual LAN playtest completed this step.
4. Send an authorized handoff instruction once the destination is ready and the character checkpoint is durable. BaroHub reuses the client connection flow used by Steam invites and the stock mid-round join request. The retry harness and automatic one-player LAN arrival passed. [Client connection flow](https://github.com/FakeFishGames/Barotrauma/blob/master/Barotrauma/BarotraumaClient/ClientSource/GameMain.cs), [plugin networking](https://regalis11.github.io/BaroModDoc/Plugins/Networking.html)
5. Verify a station split, an occupied-voyage entry, and an owner-approved switch through the native terminal with two players.
6. Compare the shared NPC traffic display on two workers that started at different times. The solo Steam client already verified motion and disappearance through one work shift.

## Run the harness

### Persistent Windows host and release packages

Use [the hosting guide](docs/hosting.md) to start a persistent campaign, install the Steam client, shut down the host, back up and restore a world, or install an update. The host reuses its worker ports and rotates stale process mailboxes on startup. Worker recovery uses the latest committed station or voyage checkpoint. The release packages pair the Windows host scripts and binaries with a Steam `LocalMods` ZIP.

```powershell
./scripts/Build-BaroHubRelease.ps1 -BarotraumaDir 'D:\SteamLibrary\steamapps\common\Barotrauma' -OutputDirectory '.barohub/release-0.1.0'
./tests/Run-HostProbe.ps1 -BarotraumaDir 'D:\SteamLibrary\steamapps\common\Barotrauma' -ReleaseDirectory '.barohub/release-0.1.0' -RunDirectory '.barohub/host-probe'
```

### Windows network access

Local probes bind the game socket to `127.0.0.1` and skip Steam server registration. The live probe checks the actual Windows UDP binding before proceeding. To host players on the LAN, use stable slots under `.barohub/lan` so Windows can reuse the firewall rules when a worker restarts. Run the LAN setup once from the project root and approve its Windows administrator prompt.

```powershell
./scripts/Enable-BaroHubLan.ps1 -Slots 3
```

Use `-Preview` to see the exact paths and ports. Each rule allows inbound UDP on just the assigned server and query ports, for the full dedicated-server executable path and the local subnet. The same rules work when Windows classifies the interface as Public. [Microsoft Windows Firewall application rules](https://learn.microsoft.com/windows/security/operating-system-security/network-security/windows-firewall/rules)

### Live worker probe

Use PowerShell 7. The native probe produces a `probe.save` checkpoint that the live probe can use for reproducible NPC traffic.

```powershell
./tests/Run-LiveProbe.ps1 -BarotraumaDir 'D:\SteamLibrary\steamapps\common\Barotrauma' -InitialSave 'path\to\probe.save'
```

The live probe starts a headless master, a station worker, and a separate voyage worker. The workers read the master state and immutable checkpoints on the same host. The test toggles empty-world progression, compares NPC ship age and route across workers, and verifies each worker keeps its own round, level seed and destination.

Add `-CheckIdleJoin` to verify that both workers still accept network handshakes after the stock two-minute empty-round timeout.

Use `-CheckNpcInterception` with the native probe's `probe.save` to start two workers on the same shipment route. The probe checks that exactly one physical NPC hull loads, the master holds its age across a shift, and the claim clears after its worker exits.

Run `tests/Run-VoyageFleetProbe.ps1` with the same `-BarotraumaDir` and the native probe's artifact directory as `-NativeProbeRun`. It opens a recovered two-hull voyage and a separate landing station in real dedicated processes, then checks that both hulls reload and the station's arrival hull physically docks.

### Authenticated handoff playtest

`scripts/Start-BaroHubPlaytest.ps1` starts a private master and a pair of campaign servers. The optional `-Lan` mode uses the stable firewall-approved paths. Its first use installs the scoped rules if needed. A single authenticated player joins the voyage. The lab docks the vessel once the player is loaded, saves and retires their source character, then sends the station address in chat. Join that address to validate character control, carried items, and the berth handoff. A second player can remain in the station to check that the round continues. This is a disposable playtest campaign.

To reopen a released or completed handoff in the disposable playtest, pass `-ResumeRun` with the previous playtest folder. The launcher restarts the master and destination station from the saved arrival checkpoint. Join the station directly with the password the launcher prints.

Use `-WaitForDockSignal` to give the player time to collect a test item on the voyage. Create the printed signal file when the player is ready to dock. LAN playtests can use `-StationSlot` and `-VoyageSlot` to select two of the three firewall-approved server slots.

Pass `-AutomaticHandoff` to stage a separate Windows client and install the same BaroHub package on both workers. Quit any other Barotrauma client, then run `scripts/Start-BaroHubClient.ps1 -PlaytestRun <folder printed by the launcher>`. Barotrauma asks the player to approve the local BaroHub custom-code mod on first use. The test client uses the temporary password and accepts a handoff only between the configured workers. After docking, the voyage releases the saved character and sends the station address through the plugin. The client reconnects, requests entry to the running round, and waits for the station to confirm it attached the character. If the client cannot connect, the station keeps the saved arrival available for a manual join.

### Shared station departure

Pass `-StationDeparture -AutomaticHandoff -Lan` and set `-AdvertiseHost` to the host's LAN IPv4 address. The launcher starts one station and reserves the remaining free LAN slots for voyages. The host and guest can extract their respective `host-client-mod.zip` and `guest-client-mod.zip` into the root of their Barotrauma installations. Each ZIP puts the plugin and temporary connection settings in `LocalMods/BaroHub`. Start Barotrauma from Steam, enable BaroHub in the Mods screen and approve its custom code, then Direct Join the station once. The plugin handles later transfers and the station restart. The launcher also provides a separate staged client and the PowerShell guest bundle for players who prefer an isolated copy.

For an internet guest, forward UDP `28200–28205` to the server PC using the same internal ports. These cover the game and query ports for all three worker slots. The master stays on loopback. Run `./scripts/Enable-BaroHubLan.ps1 -InternetGuests` and approve the Windows administrator prompt. This opens the dedicated worker programs and ports through Windows Firewall for authenticated, password-protected play. Use `-GuestAddress '<guest public IPv4>'` to limit access to a single source address if desired. Start the playtest with `-AdvertiseHost '<host public IPv4>' -LocalClientHost '<host LAN IPv4>'` and share the resulting guest bundle. Your own client connects and follows handoffs over the LAN even when the router lacks NAT loopback. [Barotrauma dedicated server port forwarding](https://www.barotraumagame.com/wiki/Hosting_a_Dedicated_Server)

In chat, use `!crew status` to check membership, `!crew reputation` to see personal and effective faction standings, `!crew invite <name>` to invite another player in the round, `!crew accept` or `!crew decline` to respond, and `!crew leave` to return to a solo crew. With multiple invitations, use `!crew invites` and supply the printed invitation code. Every first-time player starts in a solo crew. The playtest assigns the starter hull to the first crew leader who departs in it.

For the player test, have the departing leader stand inside the outpost and a player from a different crew stand aboard the docked submarine. Give both recognizable items. The leader picks a destination and mission and starts the voyage through the campaign map. Verify that the leader reconnects to the voyage, the other player reconnects to the station, and each keeps their item. An additional member of the departing crew can stand anywhere in the round to check that the whole crew reconnects to the voyage.

For manual recovery testing, omit `-AutomaticHandoff` to run BaroHub server-side with regular Steam clients. The operator can submit `depart.json` to the run's `world` folder using the crew leader's exact in-game name and the printed route. Publish the request by renaming a temporary file once its contents are written. The departing crew uses Direct Join on the voyage port and all other crews use the original station port. Both workers use the printed password.

```json
{"Pilot":"PlayerName","Route":"92>105"}
```

The native server probe saves the departing hull, reopens the outpost and loads a selected mission into the voyage. The departure process probe uses those artifacts and synthetic worker reports to exercise on-demand worker startup, same-port station recovery and voyage shutdown. It also forces a cross-server arrival at an empty destination to test the legacy handoff and recovery path. Use a native run's `crew-playtest.save` as the initial save to give the crew a known selectable mission at the starting outpost.

```powershell
./tests/Run-DepartureProbe.ps1 -BarotraumaDir 'D:\SteamLibrary\steamapps\common\Barotrauma' -NativeProbeRun 'path\to\native-probe-run'
```

### Solo departure and arrival

Use `-Solo` for a one-player run. It keeps the authority on loopback and binds the crew-enabled server to one local IPv4 interface on UDP 28400. The launcher stages a BaroHub client and a Steam `LocalMods` ZIP. Pass `-AdvertiseHost '<host LAN IPv4>'` to choose the interface. Use the LAN address for Steam-authenticated Direct Join. The launcher does not install firewall rules or use the forwarded multiplayer test ports.

```powershell
./scripts/Start-BaroHubPlaytest.ps1 -BarotraumaDir 'D:\SteamLibrary\steamapps\common\Barotrauma' -InitialSave 'path\to\crew-playtest.save' -Solo -WaitForDockSignal
```

The staged solo client automatically enters the initial station round. Take a recognizable item and choose **Killing Hammerheads** from the campaign map while ashore. Verify the same server launches the voyage and your character is aboard with the item. If using `-WaitForDockSignal`, create the empty file `world/dock-playtest.ready` under the run directory when the player is ready. The test worker performs the native docking operation with the sole authenticated pilot aboard. Omit the flag to sail and dock normally.

At the empty destination, verify the worker changes to the station on UDP 28400, your original submarine is docked, and the item is still in your inventory.

For a station abandonment playtest, `-ShiftSeconds 25` gives the master time to run several shifts while a player stays at another outpost. `-SoloPortBase 28500` runs an isolated copy alongside the default solo ports.

For a fresh solo run, `-SoloCheatsAccount` accepts the playtest pilot's Steam account ID. The staged worker grants that account `enablecheats`, `godmode`, and `give` through Barotrauma's console permissions.

For a saved arrival from the legacy two-worker playtest, `-Solo -ResumeRun <playtest folder>` can recover the destination on its previous port using the saved character checkpoint.

Run the deterministic scenarios from the project root with .NET 8.

```powershell
dotnet run --project tests/BaroHub.Harness -c Release
```

Run the native Windows probe against the installed game and DLC. It stages disposable dedicated server processes and writes logs, build fingerprints, saves and JSON results under `.barohub`. The probe targets Barotrauma 1.15.38.1 and Home & Harbor 1.29.3.1. Use `-KeepServerFiles` if you need the staged binaries and settings after a run.

```powershell
./tests/Run-GameProbe.ps1 -BarotraumaDir 'D:\SteamLibrary\steamapps\common\Barotrauma'
```

### Verified behavior

- The coordination harness covers pause, resume, reconnect, personal ownership, owner-authorized swaps, local worker handoffs, mixed LAN and internet handoffs, crew membership during departure, late crew joins, atomic station publication, occupancy-based routing, concurrent area reservations, and stale character saves after permadeath. The native probe round-trips the crew departure, automatic handoff and shipyard messages through the game's serializer.
- The headless authority ran the native clock path in a 126-location campaign with 62 Home & Harbor resource managers. The default setting paused the native map while empty. After opt-in, retrying a failed native checkpoint commit still produced one food delivery. A second dedicated server process loaded the mid-route checkpoint and reported the same map size, shift, ship age and route direction.
- The station worker loaded two player hulls in one level and retained separate helm commands. It exercised a denied request, an approved replacement and a swap back through the same coordinator used by the model. The station stayed loaded, and a wrench and a screwdriver marked with different conditions remained in their respective hull inventories. Probe identities supplied the two owners' decisions.
- The native switch probe docked a replacement submarine, then switched back on the same server and campaign session. Each hull kept its own cargo marker. The coordination harness verified atomic publication of both hull assignments and station character checkpoints, plus direct activation of a personal hull at an empty berth.
- The station probe also exercised the native DLC ownership flag and verified it in the game save. The master separately recorded the claiming account, restricted station management to it, and preserved each hull's personal owner.
- The station probes merged a live rename and queued module move across a work shift, then loaded the name, move and stored item in a fresh dedicated process. They verified saved casualties and abandonment, advanced an empty station, and completed a native repopulation rule. The live process probe with `-CheckStationTakeover` verified that a vacant worker reloaded its published station type on the same process and port.
- The native departure probe reopened the same outpost with an empty berth and loaded the departing hull and its stored crowbar without altering the live source hull. The selected Killing Hammerheads mission ran in the voyage.
- The native character probe restored the ID card, headset and outfit to their saved slots and verified that the item-spawn packets carry those same slot numbers for a late join.
- In one native station, the reputation probe sent different personal crew standings to two clients and checked the NPC's faction response to each. A native attack by one crew member changed that member's and their leader's saved standings, while the other crew's values stayed the same.
- In the solo Steam playtest, a guard caught the pilot stealing a fire extinguisher. The master saved a single Coalition penalty of 0.225 to the pilot's account, changing their standing from +5 to +4.775. After the pilot disconnected and rejoined the same worker, the master still held +4.775 with one recorded penalty. The pilot was still handcuffed, and the disconnect checkpoint included the handcuffs.
- In a Steam rejoin to the recovered Killing Hammerheads voyage, the pilot confirmed the ID, headset and outfit were equipped and the SMG and ammunition were present. At Dolgovskoy Facility, the pilot confirmed the Dugong was docked and the gear and ammunition were still present. The worker kept its process and UDP port 28502.
- The Topol checkpoint had 15 casualty records at shift 28, including ten fresh casualties and five older records. The native simulation queued the normal research conversion at shift 34 and completed it at shift 38. At Dolgovskoy, the voyage save still carried the Coalition reputation of about −60.5 from the assault and the station denied entry. The corresponding master campaign save still carried +7.
- The native same-server probe cycled one campaign from a station through a voyage to another station. The original submarine was docked with its stored crowbar, and the master shift and ship age were unchanged. The probe ran the native round save/load sequence without a connected player.
- In the native occupied-voyage probe, an existing hull blocked a candidate until it moved clear. Both route ends provided an entry. Loading the second hull preserved the running round and each helm's separate input. Reconstructing the hull reproduced its native entity IDs. The coordination probe guards against release before clearance and attachment before replication.
- The departure process probe confirmed that the supervisor started the voyage and its selected mission on demand and recovered the original station, with its resident checkpoint, on the original UDP port.
- The legacy solo process probe opened a new destination with an empty berth, committed the arriving pilot and parked hull, and shut down the empty voyage. It used synthetic worker messages for the two handoffs.
- The solo Steam test kept the same server process and UDP port throughout departure, Killing Hammerheads and docking at Dolgovskoy Facility. The player confirmed the flashlight stayed in hand and the Dugong was docked at the berth.
- In the solo Steam NPC map test, the clock resumed from an empty-world pause when the player loaded into the station. The player watched the Coalition food transport move from Uusi-Turcu toward Hecta and disappear. The master and station worker removed the shipment at shift 2 while the player stayed connected in the same round.
- In the solo Steam interception test, the updated client joined the Uusi-Turcu–Hecta voyage and the player confirmed the Coalition food transport was physically present. Its age stayed at zero as the master advanced from shift 1 to shift 3. Two dedicated workers on that route loaded one transport between them. The native authority probe suppressed delivery after defeat, kept the ship's ID on a continued leg, and delivered its cargo once on arrival.
- In the solo Steam research test, the client joined the saved player-owned station at Topol after the worker preserved its round layout in the join archive. The player selected Power Grid in the native Research tab at shift 2. A staffed facility at another station they owned contributed one point in each of the next two shifts. The master saved Power Grid as complete and cleared the active project at shift 4.
- The packaged host probe killed a running station worker, recovered it on the original port, shut down the host, and reopened the backup in a new directory. The populated Topol recovery test preserved the assistant’s wrench, the owner’s completed Power Grid research, the station claim, the parked hull, and the generator counter. The player confirmed that the wrench survived reconnect and the repeated download and reputation messages stopped.
- In the two-player internet playtest, one authenticated guest boarded with a flashlight and the host stayed ashore. The station reopened on UDP 28200 and the voyage started on UDP 28202. Both players used Direct Join from regular Steam clients and confirmed they returned to the right rounds. The guest still had the flashlight after taking control aboard the voyage.

Workers on the same host report loaded accounts and consume committed world revisions. The authenticated arrival, carried inventory, and automatic reconnect into a running station passed LAN tests. The next player tests cover crew commands, automatic station handoffs, owner-approved swaps, shared-voyage entry and landing, multi-hull recovery, shared NPC ship positions, and different crews joining one physical interception. Station claim attribution and enforcement still need multiplayer validation.
