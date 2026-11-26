# AissMultiplayer

Co-op multiplayer mod for **AI Startup Simulator (Demo)**, built on BepInEx 5 and Harmony.

The host runs the authoritative game. Guests join the host's world, see each other as avatars, and build the
data center together. Racks, GPUs, boxes, money, services, AI Lab, jobs and the day cycle stay in sync.

## Installation

1. Install [BepInEx 5.4.23+ (win x64)](https://github.com/BepInEx/BepInEx/releases) into the game folder.
   On Linux/Proton, set the launch option `WINEDLLOVERRIDES="winhttp=n,b" %command%`.
2. Copy `AissMultiplayer.dll` to `BepInEx/plugins/AissMultiplayer/`.
3. Every player needs the same mod version (the protocol version is checked when joining).

## Playing

- **Host:** load or start a game, press **F9**, then click *Host this game*. Open TCP port **27515**, or use a
  VPN such as Tailscale or ZeroTier.
- **Guest:** on the title screen press **F9**, enter your name and the host IP, then click *Join*.
- Settings are in `BepInEx/config/aiss.multiplayer.cfg` (name, port, maximum players, default 4).

## How it works

- The host keeps the world as a document built from the game's own save participants. Every player's local
  changes become delta patches (numbers are added, lists are merged per instance). The host validates and merges
  them, then broadcasts the changed fields.
- Guests apply only the changes. Hardware is rebuilt step by step over several frames, and never while the
  player is carrying or placing something.
- The guest's simulation is frozen. The clock, income and NPCs come from the host, and NPCs appear as proxies.
- Guest actions on host-simulated state (AI Lab, service plans, jobs, coin trades, purchases) run on the host
  as validated commands. Actions that cannot be shared safely are blocked on the guest with a notice.
- Guests never save. Their inventory is stored with the host's save slot.

## Known limitations

- Placing a fully populated rack on the other side can still cause a short frame spike (up to about 340 ms).
- Tested with 2 players. More players (up to 4) are possible but untested.
- The reception desk and dataset processing are host-only.

## Development

```
dotnet build -c Release -p:GameDir="/path/to/AI Startup Simulator Demo"   # build and copy into BepInEx/plugins
cd tests && dotnet run                                                      # merge engine unit tests
```

The scripted two-instance test mode is in `src/Testing` and is enabled with `--mp-test-host` or
`--mp-test-join=ADDR`.

## Releases

`scripts/release.sh` builds against the local game install and tags `v<version>` from `src/Plugin.cs`. The
GitHub workflow then checks that the tag matches the plugin version, runs the unit tests and creates the
release. The script attaches `AissMultiplayer.dll` to it afterwards. The DLL cannot be built in CI because the
game's assemblies cannot be redistributed.
