# BaroHub

BaroHub lets independent crews share one Barotrauma campaign. Crews can explore different parts of Europa at the same time, meet in the same playable area, and leave a station independently. The master advances one shared map and routes each player from the login lobby to the worker hosting their session.

## What the playtest covers

- One campaign entry point with automatic worker handoffs and Steam-account character saves.
- Persistent submarines, carried gear, station progress, faction reputation and travelling NPC ships.
- Crews for the current session, plus persistent posses for sharing individually owned submarines and stations.
- Home & Harbor construction, research and work shifts. The world can pause when nobody is loaded into a round.

The 0.1.7 playtest targets **Windows**, **Barotrauma 1.15.38.1**, and **Home & Harbor 1.29.3.1**. All players need Home & Harbor enabled. Both sides should run the same BaroHub version. The Workshop client uses Barotrauma's native C# plugin system. Your host provides the campaign address and password.

## Join a playtest

1. Enable Home & Harbor and BaroHub in Steam Barotrauma. Approve the game's custom-code prompt for BaroHub.
2. Open Server Browser and join using the campaign entry address.
3. Enter the password when Barotrauma prompts. BaroHub loads you into your saved station or voyage and reuses the password for worker handoffs.
4. Use `!crew status` in regular game chat to check your crew. `!posse` and `!gift` list the related asset commands.

## Build and test

Use PowerShell 7, .NET 8, and a matching Barotrauma installation. The compiler references the local game assemblies and the release ZIPs contain BaroHub files.

```powershell
dotnet run --project tests/BaroHub.Harness -c Release
./scripts/Build-BaroHubRelease.ps1 -BarotraumaDir 'D:\SteamLibrary\steamapps\common\Barotrauma' -OutputDirectory 'D:\BaroHubRelease' -Version 0.1.7
```

- [Hosting and installation](docs/hosting.md)
- [Campaign design and native integration](docs/design.md)
- [Playtest checklist](docs/two-player-playtest.md)
