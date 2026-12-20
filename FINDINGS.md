# Findings: kamikaze drones return to base

Date: 2026-12-20. Evidence: code in this repo plus public Nuclear Option 0.35 modding/decompile notes
(`AlexandrKobalt/NuclearOption-HammerheadKamikaze`, `simonsimme/Ground-Controll-RTS`,
`netmaster296/NOAIFlightFix`, `baanish/MRB-100-Centurion`, Nuclear Option wiki). No game assemblies were
available locally, so none of this is runtime-verified.

## Root causes

### 1. The identity gate misses spawned drones

`IsKamikazeAircraft()` is true only when:

- the `KamikazeDroneMarker` component is present, or
- `Aircraft.definition.unitName` contains `Kamikaze`.

The marker is added in the `Spawner.SpawnAircraft` postfix only when
`ReferenceEquals(loadout, _kamikazeLoadout)`. `_kamikazeLoadout` is a `MemberwiseClone` taken from the
encyclopedia prefab; the loadout used at launch is rebuilt or deserialized, so reference equality is not
guaranteed. The name fallback fails as well, because `SpawnAircraft` does not assign
`Aircraft.definition` from the swapped `MountedUnit` (see the comment in `KamikazeDronesPlugin.cs`), so the
spawned drone keeps the base `Q-4D Hammerhead` definition.

Result: `KamikazeDivePatch`, `KamikazeHeloDivePatch`, `WeaponFirePatch` and `PilotSwitchStatePatch` all
skip, and the drone flies stock Q-4D AI.

### 2. `NoTarget` is never suppressed

`PilotSwitchStatePatch` only cancels `AILandingState`, `AIHeloLandingState`, `AITaxiState`,
`parkedState` and `AITransportState`. But `NoTarget` is what flies the drone home:

- `AIPilotCombatModes.NoTarget` counts time without a target and requests the landing state after about
  15 no-target ticks; its fuel check also sends the aircraft home when low.
- `AIHeloCombatState.NoTarget` flies at the nearest friendly airbase and lands after about 15 s within
  3 km of it.

So the drone heads for its airbase and orbits there even though landing is blocked - observed as RTB.
`timeWithoutTarget` is also never reset when `currentTarget` is injected from `Update()`.

### 3. Target assignment is gated on a local player aircraft

`RefreshAssignments()` runs only when `GameManager.GetLocalAircraft()` succeeds, and assigns only
hostiles within `MaxRange` (25 km default). With no local aircraft, or no hostile in range, the drone has
no target and falls into `NoTarget`.

## Explosion

The current blast runs from `Update()`: a 12 m proximity sphere around the target transform, then
`DamageEffects.BlastFrag(BlastYield, ...)`. Failure modes:

- The drone can collide with the target or terrain and be disabled/destroyed before the check runs.
- A building's aim point is its transform, effectively half its height (`Building.radarAlt =
  definition.height * 0.5`), so roof hits are far from the checked point.
- At 300-400 m/s the drone moves 6-8 m per step; a grazing pass can tunnel through a 12 m sphere.
- `BlastFrag` reach is `20 * cbrt(yield)`, about 158 m at 500 kg, which also kills friendlies. Real
  warheads above 200 kg use a `Shockwave`; `BlastFrag` alone is fragmentation only.

## Fix plan

1. Identity: add `KamikazeDroneMarker` to the cloned prefab(s) so spawned instances inherit it, and accept
   `unitName` containing `Hammerhead`. Log `prefab.name`, `__result.definition?.unitName` and
   `loadoutMatch` once at spawn.
2. Suppress `NoTarget` for both state families:

```csharp
[HarmonyPatch(typeof(AIPilotCombatModes), "NoTarget")]
static class KamikazePlaneNoTargetPatch
{
    static readonly AccessTools.FieldRef<AIPilotCombatModes, float> Timer =
        AccessTools.FieldRefAccess<AIPilotCombatModes, float>("timeWithoutTarget");

    static bool Prefix(AIPilotCombatModes __instance, Aircraft ___aircraft)
    {
        if (!IsKamikazeAircraft(___aircraft)) return true;
        Unit target = CurrentTargetField?.GetValue(__instance) as Unit
                   ?? NearestHostile(___aircraft);
        if (target == null) return true;
        DestinationField?.SetValue(__instance, target.GlobalPosition());
        Timer(__instance) = 0f;
        var inputs = ___aircraft.GetInputs();
        if (inputs != null) inputs.throttle = 1f;
        return false; // never run vanilla NoTarget
    }
}
// same shape for AIHeloCombatState with its own timeWithoutTarget
```

3. Detonate on contact, with a one-shot guard:

```csharp
[HarmonyPatch(typeof(AeroPart), "OnCollisionEnter", typeof(Collision))]
static class KamikazeImpactPatch
{
    static void Postfix(AeroPart __instance, Collision collision)
    {
        Aircraft drone = __instance.parentUnit as Aircraft;
        if (!IsKamikazeAircraft(drone) || !drone.LocalSim) return;
        if (collision.contactCount == 0 || collision.relativeVelocity.sqrMagnitude < 4f) return;
        if (!DetonateOnce(drone)) return;
        Vector3 point = collision.GetContact(0).point;
        DamageEffects.BlastFrag(BlastYield, point, drone.persistentID, PersistentID.None);
        Destroy(drone.gameObject);
    }
}
```

Keep a swept segment check in the dive step as backup (previous position to current position, distance
to target <= radius + target.radarAlt), sharing the one-shot guard.

4. Prefer a real explosion over raw `BlastFrag`: spawn a conventional `Missile` via
`Spawner.SpawnMissile`, set its `blastYield`, then `Arm()` + `Detonate(normal, hitArmor, hitTerrain)`.
That gives the native shockwave, fragments, networked effects and kill credit to the drone owner
(pattern from `NuclearOption-HammerheadKamikaze`). 500 kg is excessive for a Q-4D.

5. Weapons: keep the `Weapon.Fire` prefix as a backstop, add `Pilot.Fire`, and allow fire only when the
current target is a `Missile` or an incoming missile is within a closing-distance threshold. AI target
selection often picks the launching aircraft rather than the missile.
