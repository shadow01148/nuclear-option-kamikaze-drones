# Kamikaze Drones — Nuclear Option

BepInEx 5 / Mono plugin (singleplayer only) that turns friendly Q-4D Hammerhead drones into on-impact kamikaze drones targeting hostile naval and ground units (`GroundVehicle`, `Ship`, `Building`).

If a drone has no assigned target, it automatically picks the nearest hostile naval/ground unit within `MaxRange` and dives at full throttle.

## Build

```powershell
dotnet build KamikazeDrones.csproj -c Release
```

Output: `bin\Release\NuclearOption-KamikazeDrones.dll` -> `<game>\BepInEx\plugins\KamikazeDrones\`.
