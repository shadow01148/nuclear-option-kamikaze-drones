using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using NuclearOption.SavedMission;
using UnityEngine;

namespace KamikazeDrones
{
    // Added to the cloned drone prefab. The spawn path assigns the Aircraft its definition from
    // that prefab, not from the MountedUnit we swap, so a name check alone can miss the drone.
    public class KamikazeDroneMarker : MonoBehaviour { }

    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class KamikazeDronesPlugin : BaseUnityPlugin
    {
        public const string PluginGuid    = "com.shadow01148.kamikazedrones";
        public const string PluginName    = "Kamikaze Drones";
        public const string PluginVersion = "1.2.3";
        public const string KamikazeName  = "Q-4D (Kamikaze)";

        private static readonly FieldInfo PilotCurrentStateField =
            typeof(Pilot).GetField("currentState",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo CurrentTargetField =
            typeof(AIPilotCombatModes).GetField("currentTarget",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo DestinationField =
            typeof(PilotBaseState).GetField("destination",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo ControlInputsField =
            typeof(PilotBaseState).GetField("controlInputs",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        // Helo/tiltwing drones (Pilot.pilotType != Plane) never get an AIPilotCombatModes:
        // Pilot.SetStartingAiState leaves AICombatState null and runs AIHeloCombatState instead.
        private static readonly FieldInfo HeloCurrentTargetField =
            typeof(AIHeloCombatState).GetField("currentTarget",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        // SpawnAircraft instantiates the prefab and never assigns Aircraft.definition, so the spawned
        // drone keeps the base Q-4D definition. The kamikaze Drop Bay's MountedUnit gets a unique
        // Loadout instance instead; RailLaunch passes that exact reference to SpawnAircraft, which is
        // the only reliable way to tell our drone from an ordinary Q-4D launch.
        private static readonly FieldInfo MountedUnitLoadoutField =
            typeof(MountedUnit).GetField("loadout",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly MethodInfo MemberwiseCloneMethod =
            typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);
        private static object _kamikazeLoadout;
        private static WeaponMount _kamikazeMount;
        private static float _blastYieldStatic;
        private static float _impactRadiusStatic;
        private static readonly HashSet<Aircraft> _detonated = new HashSet<Aircraft>();
        private static readonly Dictionary<Aircraft, Vector3> _lastPositions = new Dictionary<Aircraft, Vector3>();
        private static MissileDefinition _referenceMissile;
        private static readonly AccessTools.FieldRef<Missile, float> MissileBlastYieldField =
            AccessTools.FieldRefAccess<Missile, float>("blastYield");
        private static readonly Dictionary<Aircraft, float> _diveLogTimes = new Dictionary<Aircraft, float>();

        // Warhead arming: spammed drones can bump the launching aircraft or each other right
        // after release, and a detonation there puts a full-yield warhead next to the carrier.
        private static readonly Dictionary<Aircraft, float> _spawnTimes = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, Vector3> _spawnPositions = new Dictionary<Aircraft, Vector3>();
        private static readonly Dictionary<Aircraft, float> _armLogTimes = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, Aircraft> _launchers = new Dictionary<Aircraft, Aircraft>();

        private ConfigEntry<bool>  _enabled;
        private ConfigEntry<float> _scanInterval;
        private ConfigEntry<float> _maxRange;
        private ConfigEntry<float> _impactRadius;
        private ConfigEntry<float> _blastYield;
        private static ConfigEntry<bool> _verbose;
        private static ConfigEntry<float> _armingDelay;
        private static ConfigEntry<float> _armingDistance;
        private static BepInEx.Logging.ManualLogSource _log;

        private readonly Dictionary<Aircraft, Unit> _assignments = new Dictionary<Aircraft, Unit>();
        private Harmony _harmony;
        private float _nextScan;
        private bool _registered;

        // Pilot lives on a child object, not the Aircraft root - GetComponent<Pilot>() returns null
        // and silently disables every pilot-level patch. Aircraft.pilots[] is the real list.
        private static Pilot GetPilot(Aircraft a)
        {
            if (a == null || a.pilots == null || a.pilots.Length == 0) return null;
            return a.pilots[0];
        }

        private static bool IsKamikazeAircraft(Aircraft a)
        {
            if (a == null) return false;
            if (a.GetComponentInChildren<KamikazeDroneMarker>(true) != null) return true;
            if (a.definition == null) return false;
            string n = a.definition.unitName;
            return !string.IsNullOrEmpty(n) && n.IndexOf("Kamikaze", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // The launch path copies loadouts, so reference equality alone misses drones. Same mounts
        // in the same order is the best identity we get without a marker on the aircraft prefab.
        private static bool SameLoadout(Loadout a, Loadout b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            var am = a.mounts;
            var bm = b.mounts;
            if (am == null || bm == null || am.Count != bm.Count) return false;
            for (int i = 0; i < am.Count; i++)
                if (am[i].WeaponMount != bm[i].WeaponMount) return false;
            return true;
        }

        private void Awake()
        {
            _enabled      = Config.Bind("General", "Enabled",      true,   "Enable Q-4D (Kamikaze) runtime variant and dive behavior. Singleplayer only.");
            _scanInterval = Config.Bind("General", "ScanInterval", 0.5f,   "Seconds between target assignment scans.");
            _maxRange     = Config.Bind("General", "MaxRange",     25000f, "Maximum distance (m) to search for hostile naval/ground targets.");
            _impactRadius = Config.Bind("General", "ImpactRadius", 12f,    "Proximity radius (m) considered an impact.");
            _blastYield   = Config.Bind("General", "BlastYield",   500f,   "Explosion blast yield (kg) applied via DamageEffects.BlastFrag on impact.");
            _verbose      = Config.Bind("Debug",   "VerboseLogging", false, "Log registration, target locks, and impacts.");
            _armingDelay  = Config.Bind("General", "ArmingDelay",    2.5f,  "Seconds after release before the warhead can detonate. Prevents spammed drones from blowing up the launching aircraft.");
            _armingDistance = Config.Bind("General", "ArmingDistance", 250f, "Minimum distance (m) from the release point before the warhead can detonate.");

            _log = Logger;
            _blastYieldStatic = _blastYield.Value;
            _impactRadiusStatic = _impactRadius.Value;
            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(PilotSwitchStatePatch));
            _harmony.PatchAll(typeof(WeaponFirePatch));
            _harmony.PatchAll(typeof(KamikazeDivePatch));
            _harmony.PatchAll(typeof(KamikazeHeloDivePatch));
            _harmony.PatchAll(typeof(KamikazePlaneNoTargetPatch));
            _harmony.PatchAll(typeof(KamikazeHeloNoTargetPatch));
            _harmony.PatchAll(typeof(KamikazeImpactPatch));
            _harmony.PatchAll(typeof(KamikazeFragmentsPatch));
            _harmony.PatchAll(typeof(SpawnAircraftPatch));

            Logger.LogInfo($"{PluginName} v{PluginVersion} loaded — SINGLEPLAYER ONLY.");
        }

        private void OnDestroy()
        {
            _harmony?.UnpatchSelf();
        }

        private void Update()
        {
            if (!_enabled.Value) return;

            if (!_registered)
                TryRegisterKamikazeVariant();

            if (PilotCurrentStateField == null || CurrentTargetField == null) return;
            if (!GameManager.GetLocalAircraft(out Aircraft local) || local == null)
            {
                // Host/server or spectator: any aircraft of a faction is enough to run the scans.
                foreach (var candidate in FindObjectsOfType<Aircraft>())
                    if (candidate != null && candidate.NetworkHQ != null) { local = candidate; break; }
            }
            if (local == null) return;

            if (Time.time >= _nextScan)
            {
                _nextScan = Time.time + Mathf.Max(0.1f, _scanInterval.Value);
                RefreshAssignments(local);
            }

            List<Aircraft> done = null;
            float impactSqr = _impactRadius.Value * _impactRadius.Value;
            foreach (var kv in _assignments)
            {
                var drone = kv.Key;
                var target = kv.Value;
                if (drone == null || target == null)
                {
                    (done ?? (done = new List<Aircraft>())).Add(drone);
                    continue;
                }

                // Never steer or throttle a drone that is still inside / stuck in its carrier.
                if (!IsArmed(drone)) continue;

                var pilot = GetPilot(drone);
                if (pilot != null)
                {
                    var currentState = PilotCurrentStateField?.GetValue(pilot) as PilotBaseState;
                    if (currentState is AIPilotCombatModes combat)
                    {
                        CurrentTargetField.SetValue(combat, target);
                    }
                    else if (currentState is AIHeloCombatState helo)
                    {
                        HeloCurrentTargetField?.SetValue(helo, target);
                    }
                    else if (pilot.AICombatState != null)
                    {
                        pilot.SwitchState(pilot.AICombatState);
                        currentState = pilot.AICombatState;
                        if (currentState is AIPilotCombatModes forced) CurrentTargetField.SetValue(forced, target);
                    }
                    if (currentState != null)
                    {
                        DestinationField?.SetValue(currentState, target.transform.position.ToGlobalPosition());
                        if (ControlInputsField?.GetValue(currentState) is ControlInputs inputs)
                            inputs.throttle = 1f;
                    }
                }

                float distSqr = (target.transform.position - drone.transform.position).sqrMagnitude;
                if (target.disabled)
                {
                    (done ?? (done = new List<Aircraft>())).Add(drone);
                    continue;
                }
                if (distSqr <= impactSqr)
                {
                    if (Detonate(drone, target.transform.position, "proximity"))
                        (done ?? (done = new List<Aircraft>())).Add(drone);
                }
            }

            if (done != null)
                foreach (var d in done) _assignments.Remove(d);
        }

        private void TryRegisterKamikazeVariant()
        {
            var enc = Encyclopedia.i;
            if (enc == null || enc.aircraft == null) return;

            AircraftDefinition baseDef = null;
            foreach (var def in enc.aircraft)
            {
                if (def == null || string.IsNullOrEmpty(def.unitName)) continue;
                if (def.unitName == KamikazeName) { _registered = true; return; }
                if (baseDef == null && def.unitName.IndexOf("Q-4D", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    baseDef = def;
            }
            if (baseDef == null) return;

            var clone = Instantiate(baseDef);
            clone.name = baseDef.name + "_Kamikaze";
            clone.unitName = KamikazeName;
            clone.jsonKey = string.IsNullOrEmpty(baseDef.jsonKey) ? "Q4D_Kamikaze" : baseDef.jsonKey + "_Kamikaze";

            enc.aircraft.Add(clone);
            if (enc.IndexLookup != null && !enc.IndexLookup.Contains(clone))
            {
                ((INetworkDefinition)clone).LookupIndex = enc.IndexLookup.Count;
                enc.IndexLookup.Add(clone);
            }

            RegisterDropBayMount(enc, baseDef, clone);

            _registered = true;
            if (_verbose.Value)
                Logger.LogInfo($"Registered runtime variant: {KamikazeName} (cloned from {baseDef.unitName})");
        }

        private void RegisterDropBayMount(Encyclopedia enc, AircraftDefinition baseDef, AircraftDefinition kamikazeDef)
        {
            if (enc.weaponMounts == null) return;

            WeaponMount baseMount = null;
            foreach (var wm in new List<WeaponMount>(enc.weaponMounts))
            {
                if (wm == null) continue;
                bool isQ4D = (!string.IsNullOrEmpty(wm.mountName) && wm.mountName.IndexOf("Q-4D", System.StringComparison.OrdinalIgnoreCase) >= 0)
                          || (!string.IsNullOrEmpty(wm.name)      && wm.name.IndexOf("Q-4D", System.StringComparison.OrdinalIgnoreCase) >= 0)
                          || (!string.IsNullOrEmpty(wm.jsonKey)   && wm.jsonKey.IndexOf("Q4D", System.StringComparison.OrdinalIgnoreCase) >= 0);
                if (!isQ4D) continue;
                if (!string.IsNullOrEmpty(wm.mountName) && wm.mountName.IndexOf("Kamikaze", System.StringComparison.OrdinalIgnoreCase) >= 0) continue;

                if (baseMount == null || (!string.IsNullOrEmpty(wm.mountName) && wm.mountName.IndexOf("A2G", System.StringComparison.OrdinalIgnoreCase) >= 0))
                    baseMount = wm;
            }

            if (baseMount == null)
            {
                Logger.LogWarning("No Q-4D WeaponMount found in Encyclopedia.weaponMounts for Drop Bays.");
                return;
            }

            var wmClone = Instantiate(baseMount);
            wmClone.name = baseMount.name + "_Kamikaze";
            wmClone.mountName = KamikazeName;
            wmClone.jsonKey = string.IsNullOrEmpty(baseMount.jsonKey) ? "Q4D_Kamikaze_Mount" : baseMount.jsonKey + "_Kamikaze";
            wmClone.description = "Kamikaze variant: dives into hostile ground, naval, or building targets on impact.";
            _kamikazeMount = wmClone;
            if (wmClone.info != null)
            {
                var infoClone = Instantiate(wmClone.info);
                infoClone.name = wmClone.info.name + "_Kamikaze";
                infoClone.weaponName = KamikazeName;
                infoClone.shortName = "Q-4D K";
                infoClone.description = wmClone.description;
                wmClone.info = infoClone;

                if (wmClone.prefab != null)
                {
                    var prefabClone = Instantiate(wmClone.prefab);
                    prefabClone.name = wmClone.prefab.name + "_Kamikaze";
                    prefabClone.SetActive(false);
                    DontDestroyOnLoad(prefabClone);
                    foreach (var w in prefabClone.GetComponentsInChildren<Weapon>(true))
                    {
                        if (w != null) w.info = infoClone;
                    }
                    int swapped = 0;
                    foreach (var mb in prefabClone.GetComponentsInChildren<MonoBehaviour>(true))
                    {
                        if (mb == null) continue;
                        var fields = mb.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        foreach (var f in fields)
                        {
                            if (typeof(UnitDefinition).IsAssignableFrom(f.FieldType))
                            {
                                var val = f.GetValue(mb) as UnitDefinition;
                                if (val == baseDef)
                                {
                                    f.SetValue(mb, kamikazeDef);
                                    swapped++;
                                }
                            }
                        }
                    }
                    if (_verbose.Value || swapped > 0)
                        Logger.LogInfo($"Swapped {swapped} UnitDefinition reference(s) on {prefabClone.name} -> {kamikazeDef.unitName}.");

                    foreach (var mu in prefabClone.GetComponentsInChildren<MountedUnit>(true))
                    {
                        if (mu == null || !ReferenceEquals(mu.definition, kamikazeDef)) continue;
                        if (MountedUnitLoadoutField == null || MemberwiseCloneMethod == null) break;
                        object original = MountedUnitLoadoutField.GetValue(mu);
                        if (original == null)
                        {
                            Logger.LogWarning("Kamikaze Drop Bay MountedUnit has no loadout; spawned drones cannot be identified.");
                            break;
                        }
                        object copy = MemberwiseCloneMethod.Invoke(original, null);
                        MountedUnitLoadoutField.SetValue(mu, copy);
                        _kamikazeLoadout = copy;
                    }
                    if (_kamikazeLoadout == null)
                        Logger.LogWarning("Could not tag the kamikaze Drop Bay loadout; spawned drones fall back to name matching.");
                    wmClone.prefab = prefabClone;
                }
            }
            enc.weaponMounts.Add(wmClone);
            if (enc.IndexLookup != null && !enc.IndexLookup.Contains(wmClone))
            {
                ((INetworkDefinition)wmClone).LookupIndex = enc.IndexLookup.Count;
                enc.IndexLookup.Add(wmClone);
            }

            int attached = 0;
            foreach (var def in enc.aircraft)
            {
                if (def == null || def.unitPrefab == null) continue;
                var wm = def.unitPrefab.GetComponentInChildren<WeaponManager>(true);
                if (wm == null || wm.hardpointSets == null) continue;
                foreach (var hs in wm.hardpointSets)
                {
                    if (hs == null || hs.weaponOptions == null) continue;
                    bool hasQ4D = false;
                    for (int i = 0; i < hs.weaponOptions.Count; i++)
                    {
                        var opt = hs.weaponOptions[i];
                        if (opt != null && !string.IsNullOrEmpty(opt.mountName) && opt.mountName.IndexOf("Q-4D", System.StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            hasQ4D = true;
                            break;
                        }
                    }
                    if (hasQ4D && !hs.weaponOptions.Contains(wmClone))
                    {
                        hs.weaponOptions.Add(wmClone);
                        attached++;
                    }
                }
            }

            if (attached == 0)
            {
                foreach (var wm in Resources.FindObjectsOfTypeAll<WeaponManager>())
                {
                    if (wm == null || wm.hardpointSets == null) continue;
                    foreach (var hs in wm.hardpointSets)
                    {
                        if (hs == null || hs.weaponOptions == null) continue;
                        bool hasQ4D = false;
                        for (int i = 0; i < hs.weaponOptions.Count; i++)
                        {
                            var opt = hs.weaponOptions[i];
                            if (opt != null && !string.IsNullOrEmpty(opt.mountName) && opt.mountName.IndexOf("Q-4D", System.StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                hasQ4D = true;
                                break;
                            }
                        }
                        if (hasQ4D && !hs.weaponOptions.Contains(wmClone))
                        {
                            hs.weaponOptions.Add(wmClone);
                            attached++;
                        }
                    }
                }
            }

            Logger.LogInfo($"Registered Drop Bay mount '{KamikazeName}' (from '{baseMount.mountName}'), attached to {attached} hardpoint set(s).");
        }

        private void RefreshAssignments(Aircraft local)
        {
            var hostiles = new List<Unit>();
            var anyHostiles = new List<Unit>();
            foreach (var u in FindObjectsOfType<Unit>())
            {
                if (u == null || u.NetworkHQ == null || u.NetworkHQ == local.NetworkHQ) continue;
                anyHostiles.Add(u);
                if (u is GroundVehicle || u is Ship || u is Building)
                    hostiles.Add(u);
            }

            float maxRangeSqr = _maxRange.Value * _maxRange.Value;
            foreach (var a in FindObjectsOfType<Aircraft>())
            {
                if (a == null || a == local || a.NetworkHQ != local.NetworkHQ) continue;
                if (!IsKamikazeAircraft(a)) continue;

                if (_verbose.Value)
                {
                    var p = GetPilot(a);
                    string st = (p != null && PilotCurrentStateField != null)
                        ? (PilotCurrentStateField.GetValue(p)?.GetType().Name ?? "null") : "no pilot";
                    Logger.LogInfo($"Kamikaze drone {a.name}: pilotType={(p != null ? p.pilotType.ToString() : "?")} state={st} definition={(a.definition != null ? a.definition.unitName : "null")}");
                }

                if (_assignments.TryGetValue(a, out var existing) && existing != null)
                    continue;

                Unit best = null;
                float bestDist = maxRangeSqr;
                Vector3 pos = a.transform.position;
                foreach (var h in hostiles)
                {
                    float d = (h.transform.position - pos).sqrMagnitude;
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = h;
                    }
                }
                // No ground/naval/building target in range: fall back to any hostile so the drone
                // still has a dive target instead of dropping into NoTarget and turning home.
                if (best == null)
                {
                    foreach (var h in anyHostiles)
                    {
                        float d = (h.transform.position - pos).sqrMagnitude;
                        if (d < bestDist)
                        {
                            bestDist = d;
                            best = h;
                        }
                    }
                }

                if (best != null)
                {
                    _assignments[a] = best;
                    if (_verbose.Value)
                        Logger.LogInfo($"Kamikaze assigned: {a.name} -> {best.name}");
                }
                else if (_verbose.Value)
                {
                    Logger.LogInfo($"Kamikaze {a.name}: no hostile within {_maxRange.Value:0} m ({anyHostiles.Count} hostile(s) in mission).");
                }
            }
        }
        [HarmonyPatch(typeof(Weapon), "Fire")]
        private static class WeaponFirePatch
        {
            private static readonly FieldInfo AttachedUnitField =
                typeof(Weapon).GetField("attachedUnit",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

            private static readonly FieldInfo CurrentTargetField =
                typeof(Weapon).GetField("currentTarget",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

            private static bool Prefix(Weapon __instance)
            {
                if (__instance == null || AttachedUnitField == null) return true;
                if (AttachedUnitField.GetValue(__instance) is Aircraft a && IsKamikazeAircraft(a))
                {
                    var target = CurrentTargetField?.GetValue(__instance) as Unit;
                    if (target == null || !(target is Missile))
                        return false;
                }
                return true;
            }
        }

        // The combat AI never rams. With no usable weapon it sits in AttackMode.NoTarget and
        // circles (or heads for an airbase); with weapons it attacks from standoff and breaks
        // off at close range. It also clamps targetHeight above the ground and follows terrain.
        // Writing currentTarget/destination from Update cannot beat that: the state overwrites
        // both every FixedUpdate. For kamikaze drones, replace the state's flight step with a
        // straight dive: terrain-following at altitude 0 (the waypoint becomes the ground along
        // the line to the target), collision avoidance off, full throttle. The impact blast is
        // still handled in Update().
        [HarmonyPatch(typeof(AIPilotCombatModes), "FixedUpdateState")]
        private static class KamikazeDivePatch
        {
            private static bool Prefix(AIPilotCombatModes __instance, Pilot pilot)
            {
                Aircraft aircraft = pilot != null ? pilot.aircraft : null;
                if (!IsKamikazeAircraft(aircraft) || !IsArmed(aircraft)) return true;

                Unit target = CurrentTargetField?.GetValue(__instance) as Unit;
                if (target == null) return true;

                ApplyKamikazeAim(aircraft, target);
                return false;
            }
        }

        // Same override for helo/tiltwing drones: their Pilot runs AIHeloCombatState, and
        // AIPilotCombatModes is never instantiated for them (AICombatState stays null), so the
        // patch above alone can never fire on those airframes.
        [HarmonyPatch(typeof(AIHeloCombatState), "FixedUpdateState")]
        private static class KamikazeHeloDivePatch
        {
            private static bool Prefix(AIHeloCombatState __instance, Pilot pilot)
            {
                Aircraft aircraft = pilot != null ? pilot.aircraft : null;
                if (!IsKamikazeAircraft(aircraft) || !IsArmed(aircraft)) return true;

                Unit target = HeloCurrentTargetField?.GetValue(__instance) as Unit;
                if (target == null) return true;

                ApplyKamikazeAim(aircraft, target);
                return false;
            }
        }

        private static void ApplyKamikazeAim(Aircraft aircraft, Unit target)
        {
            if (_verbose.Value && (!_diveLogTimes.TryGetValue(aircraft, out float t) || Time.time - t > 2f))
            {
                _diveLogTimes[aircraft] = Time.time;
                _log?.LogInfo($"Kamikaze dive override: {aircraft.name} -> {target.name}");
            }

            Vector3 now = aircraft.transform.position;
            if (WaterManager.IsUnderWater(now))
            {
                Detonate(aircraft, now, "water");
                return;
            }
            if (_lastPositions.TryGetValue(aircraft, out Vector3 previous))
            {
                float radius = _impactRadiusStatic + Mathf.Max(target.radarAlt, 0f);
                if (SegmentDistanceSqr(previous, now, target.transform.position) <= radius * radius)
                {
                    Detonate(aircraft, now, "swept");
                    return;
                }
            }
            _lastPositions[aircraft] = now;

            var inputs = aircraft.GetInputs();
            if (inputs != null) inputs.throttle = 1f;

            GlobalPosition aim = target.GlobalPosition();
            Vector3 targetVel = target.rb != null ? target.rb.linearVelocity : Vector3.zero;
            if (targetVel.sqrMagnitude > 1f)
            {
                float lead = Mathf.Min(FastMath.Distance(aim, aircraft.GlobalPosition()) / Mathf.Max(aircraft.speed, 10f), 10f);
                aim += targetVel * lead;
            }

            if (aircraft.autopilot is AutopilotHelo)
                aircraft.autopilot.AutoAim(aim, 0f, aircraft.transform.forward, targetVel, followTerrain: true);
            else
                aircraft.autopilot.AutoAim(aim, aimVelocity: true, ignoreCollisions: true, runwayAlign: false,
                    effort: 1f, bankAllowed: 180f, followTerrain: true, altitudeHold: 0f, targetVelocity: targetVel);
        }

        private static Unit NearestHostile(Aircraft a)
        {
            if (a == null || a.NetworkHQ == null) return null;
            Unit best = null;
            float bestSqr = float.MaxValue;
            foreach (var u in FindObjectsOfType<Unit>())
            {
                if (u == null || u.disabled || u.NetworkHQ == null || u.NetworkHQ == a.NetworkHQ) continue;
                float d = (u.transform.position - a.transform.position).sqrMagnitude;
                if (d < bestSqr) { bestSqr = d; best = u; }
            }
            return best;
        }

        // NoTarget is the actual RTB path: AIPilotCombatModes.NoTarget switches to the landing
        // state after 15 s without a target (and immediately when fuel is low), and
        // AIHeloCombatState.NoTarget flies at the nearest airbase and lands after 15 s within
        // 3 km. Blocking SwitchState alone leaves the drone flying home, so skip NoTarget
        // entirely and keep it pointed at a target.
        [HarmonyPatch(typeof(AIPilotCombatModes), "NoTarget")]
        private static class KamikazePlaneNoTargetPatch
        {
            private static readonly AccessTools.FieldRef<AIPilotCombatModes, float> TimeWithoutTarget =
                AccessTools.FieldRefAccess<AIPilotCombatModes, float>("timeWithoutTarget");

            private static bool Prefix(AIPilotCombatModes __instance, Aircraft ___aircraft)
            {
                if (!IsKamikazeAircraft(___aircraft) || !IsArmed(___aircraft)) return true;
                TimeWithoutTarget(__instance) = 0f;
                Unit target = CurrentTargetField?.GetValue(__instance) as Unit;
                if (target == null || target.disabled) target = NearestHostile(___aircraft);
                GlobalPosition aim = target != null
                    ? target.GlobalPosition()
                    : ___aircraft.GlobalPosition() + ___aircraft.transform.forward * 10000f;
                DestinationField?.SetValue(__instance, aim);
                var inputs = ___aircraft.GetInputs();
                if (inputs != null) inputs.throttle = 1f;
                return false;
            }
        }

        [HarmonyPatch(typeof(AIHeloCombatState), "NoTarget")]
        private static class KamikazeHeloNoTargetPatch
        {
            private static readonly AccessTools.FieldRef<AIHeloCombatState, float> TimeWithoutTarget =
                AccessTools.FieldRefAccess<AIHeloCombatState, float>("timeWithoutTarget");

            private static bool Prefix(AIHeloCombatState __instance, Aircraft ___aircraft)
            {
                if (!IsKamikazeAircraft(___aircraft) || !IsArmed(___aircraft)) return true;
                TimeWithoutTarget(__instance) = 0f;
                Unit target = HeloCurrentTargetField?.GetValue(__instance) as Unit;
                if (target == null || target.disabled) target = NearestHostile(___aircraft);
                GlobalPosition aim = target != null
                    ? target.GlobalPosition()
                    : ___aircraft.GlobalPosition() + ___aircraft.transform.forward * 10000f;
                DestinationField?.SetValue(__instance, aim);
                return false;
            }
        }

        // Contact is the reliable impact: the drone can crash and be disabled before the
        // per-frame proximity check sees it, and a fast grazing pass can tunnel the sphere.
        [HarmonyPatch(typeof(AeroPart), "OnCollisionEnter", typeof(Collision))]
        private static class KamikazeImpactPatch
        {
            private static void Postfix(AeroPart __instance, Collision collision)
            {
                Aircraft drone = __instance.parentUnit as Aircraft;
                if (drone == null || !drone.LocalSim || !IsKamikazeAircraft(drone)) return;
                if (collision.contactCount == 0 || collision.relativeVelocity.sqrMagnitude < 4f) return;
                // Never detonate against a friendly unit (the launching carrier, a wingman,
                // another drone): the blast would kill them.
                Unit hit = collision.collider != null ? collision.collider.GetComponentInParent<Unit>() : null;
                if (hit != null && hit.NetworkHQ == drone.NetworkHQ) return;
                ContactPoint contact = collision.GetContact(0);
                Detonate(drone, contact.point, "collision");
            }
        }

        // Shot down in the air: a shattered part means the airframe is breaking up, so the
        // warhead goes off instead of the drone falling as inert debris.
        [HarmonyPatch(typeof(UnitPart), "SpawnFragments")]
        private static class KamikazeFragmentsPatch
        {
            private static void Postfix(UnitPart __instance)
            {
                Aircraft drone = __instance.parentUnit as Aircraft;
                if (drone == null || !drone.LocalSim || !IsKamikazeAircraft(drone)) return;
                Detonate(drone, __instance.xform.position, "fragments");
            }
        }

        private static MissileDefinition GetReferenceMissile()
        {
            if (_referenceMissile != null) return _referenceMissile;
            if (Encyclopedia.i == null || Encyclopedia.i.missiles == null) return null;
            foreach (var def in Encyclopedia.i.missiles)
            {
                if (def == null || def.unitPrefab == null) continue;
                var m = def.unitPrefab.GetComponent<Missile>();
                if (m == null) continue;
                var info = m.GetWeaponInfo();
                if (info != null && info.nuclear) continue;
                if (m.GetYield() <= 0f) continue;
                _referenceMissile = def;
                break;
            }
            return _referenceMissile;
        }

        // Armed = past the delay, clear of the release point, and clear of the aircraft it came
        // from. A drone that never dropped out of the bay, or got stuck in the cargo hold, stays
        // inside the carrier and is therefore never allowed to detonate.
        private static bool IsArmed(Aircraft drone)
        {
            if (drone == null) return false;
            if (_spawnTimes.TryGetValue(drone, out float spawnedAt)
                && Time.time - spawnedAt < _armingDelay.Value) return false;
            if (_spawnPositions.TryGetValue(drone, out Vector3 spawnPos)
                && (drone.transform.position - spawnPos).sqrMagnitude
                   < _armingDistance.Value * _armingDistance.Value) return false;
            if (_launchers.TryGetValue(drone, out Aircraft carrier))
            {
                if (carrier == null) { _launchers.Remove(drone); return true; }
                float safe = Mathf.Max(carrier.maxRadius, 20f) + 30f;
                if ((drone.transform.position - carrier.transform.position).sqrMagnitude < safe * safe)
                    return false;
            }
            return true;
        }

        private static bool Detonate(Aircraft drone, Vector3 position, string reason)
        {
            if (drone == null || !_detonated.Add(drone)) return false;

            // Not a one-shot failure: release the guard so a later real impact still counts.
            if (!IsArmed(drone))
            {
                _detonated.Remove(drone);
                if (_verbose.Value && (!_armLogTimes.TryGetValue(drone, out float t) || Time.time - t > 2f))
                {
                    _armLogTimes[drone] = Time.time;
                    _log?.LogInfo($"Kamikaze detonation held ({reason}): drone still inside arming zone of its carrier.");
                }
                return false;
            }
            _spawnTimes.Remove(drone);
            _spawnPositions.Remove(drone);
            _launchers.Remove(drone);

            if (_verbose.Value)
                _log?.LogInfo($"Kamikaze impact: {drone.name} at {position} via {reason} (yield {_blastYieldStatic})");

            if (drone.LocalSim)
            {
                // A real missile warhead gives the native shockwave, fragments, effects and
                // kill credit. BlastFrag alone is fragmentation with no visual explosion.
                MissileDefinition reference = GetReferenceMissile();
                if (reference != null)
                {
                    try
                    {
                        Missile blast = NetworkSceneSingleton<Spawner>.i.SpawnMissile(
                            reference, position, Quaternion.LookRotation(Vector3.up), Vector3.zero, null, drone);
                        MissileBlastYieldField(blast) = _blastYieldStatic;
                        blast.Arm();
                        blast.Detonate(Vector3.up, hitArmor: false, hitTerrain: false);
                    }
                    catch (System.Exception ex)
                    {
                        _log?.LogWarning($"Kamikaze blast failed ({ex.Message}); falling back to BlastFrag.");
                        DamageEffects.BlastFrag(_blastYieldStatic, position, drone.persistentID, PersistentID.None);
                    }
                }
                else
                {
                    DamageEffects.BlastFrag(_blastYieldStatic, position, drone.persistentID, PersistentID.None);
                }
            }
            Destroy(drone.gameObject);
            return true;
        }

        private static float SegmentDistanceSqr(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = b - a;
            float t = ab.sqrMagnitude > 0.0001f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
            return (a + ab * t - p).sqrMagnitude;
        }

        [HarmonyPatch(typeof(Spawner), "SpawnAircraft")]
        private static class SpawnAircraftPatch
        {
            private static void Postfix(Aircraft __result, GameObject prefab, NuclearOption.SavedMission.Loadout loadout)
            {
                if (_verbose.Value)
                {
                    var p = __result != null ? __result.GetComponent<Pilot>() : null;
                    _log?.LogInfo($"SpawnAircraft '{(__result != null ? __result.name : "null")}' prefab='{(prefab != null ? prefab.name : "null")}' "
                        + $"loadoutMatch={ReferenceEquals(loadout, _kamikazeLoadout)} "
                        + $"pilotType={(p != null ? p.pilotType.ToString() : "none")}");
                }
                if (__result == null || _kamikazeLoadout == null) return;
                Loadout actual = loadout != null ? loadout : __result.loadout;
                if (!SameLoadout(actual, (Loadout)_kamikazeLoadout)) return;
                __result.gameObject.AddComponent<KamikazeDroneMarker>();
                _spawnTimes[__result] = Time.time;
                _spawnPositions[__result] = __result.transform.position;

                // Remember the aircraft it came out of. Drones released inside the bay (or
                // stuck in the hold afterwards) sit within its bounds and must not detonate.
                Aircraft carrier = null;
                float carrierSqr = 200f * 200f;
                foreach (var other in FindObjectsOfType<Aircraft>())
                {
                    if (other == null || other == __result || other.NetworkHQ != __result.NetworkHQ) continue;
                    float d = (other.transform.position - __result.transform.position).sqrMagnitude;
                    if (d < carrierSqr) { carrierSqr = d; carrier = other; }
                }
                if (carrier != null) _launchers[__result] = carrier;

                if (_verbose.Value) _log?.LogInfo($"Marked spawned drone '{__result.name}' as kamikaze (carrier '{(carrier != null ? carrier.name : "none")}').");
            }
        }

        [HarmonyPatch(typeof(Pilot), "SwitchState")]
        private static class PilotSwitchStatePatch
        {
            private static bool Prefix(Pilot __instance, PilotBaseState state)
            {
                if (__instance == null || state == null) return true;
                var aircraft = __instance.aircraft;
                if (!IsKamikazeAircraft(aircraft)) return true;
                if (ReferenceEquals(state, __instance.AILandingState)
                 || ReferenceEquals(state, __instance.AIHeloLandingState)
                 || ReferenceEquals(state, __instance.AITaxiState)
                 || ReferenceEquals(state, __instance.parkedState)
                 || ReferenceEquals(state, __instance.AITransportState))
                    return false;
                return true;
            }
        }
    }
}
