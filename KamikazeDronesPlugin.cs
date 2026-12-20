using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace KamikazeDrones
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class KamikazeDronesPlugin : BaseUnityPlugin
    {
        public const string PluginGuid    = "com.shadow01148.kamikazedrones";
        public const string PluginName    = "Kamikaze Drones";
        public const string PluginVersion = "1.2.2";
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

        private ConfigEntry<bool>  _enabled;
        private ConfigEntry<float> _scanInterval;
        private ConfigEntry<float> _maxRange;
        private ConfigEntry<float> _impactRadius;
        private ConfigEntry<float> _blastYield;
        private ConfigEntry<bool>  _verbose;

        private readonly Dictionary<Aircraft, Unit> _assignments = new Dictionary<Aircraft, Unit>();
        private Harmony _harmony;
        private float _nextScan;
        private bool _registered;

        private static bool IsKamikazeAircraft(Aircraft a)
        {
            if (a == null || a.definition == null) return false;
            string n = a.definition.unitName;
            return !string.IsNullOrEmpty(n) && n.IndexOf("Kamikaze", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void Awake()
        {
            _enabled      = Config.Bind("General", "Enabled",      true,   "Enable Q-4D (Kamikaze) runtime variant and dive behavior. Singleplayer only.");
            _scanInterval = Config.Bind("General", "ScanInterval", 0.5f,   "Seconds between target assignment scans.");
            _maxRange     = Config.Bind("General", "MaxRange",     25000f, "Maximum distance (m) to search for hostile naval/ground targets.");
            _impactRadius = Config.Bind("General", "ImpactRadius", 12f,    "Proximity radius (m) considered an impact.");
            _blastYield   = Config.Bind("General", "BlastYield",   500f,   "Explosion blast yield (kg) applied via DamageEffects.BlastFrag on impact.");
            _verbose      = Config.Bind("Debug",   "VerboseLogging", false, "Log registration, target locks, and impacts.");

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(PilotSwitchStatePatch));
            _harmony.PatchAll(typeof(WeaponFirePatch));
            _harmony.PatchAll(typeof(KamikazeDivePatch));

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
            if (!GameManager.GetLocalAircraft(out Aircraft local) || local == null) return;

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

                var pilot = drone.GetComponent<Pilot>();
                if (pilot != null)
                {
                    var currentState = PilotCurrentStateField.GetValue(pilot) as PilotBaseState;
                    if (!(currentState is AIPilotCombatModes) && pilot.AICombatState != null)
                    {
                        pilot.SwitchState(pilot.AICombatState);
                        currentState = pilot.AICombatState;
                    }
                    if (currentState is AIPilotCombatModes combat)
                    {
                        CurrentTargetField.SetValue(combat, target);
                        DestinationField?.SetValue(combat, target.transform.position.ToGlobalPosition());
                        if (ControlInputsField?.GetValue(combat) is ControlInputs inputs)
                            inputs.throttle = 1f;
                    }
                }

                float distSqr = (target.transform.position - drone.transform.position).sqrMagnitude;
                if (distSqr <= impactSqr)
                {
                    if (_verbose.Value)
                        Logger.LogInfo($"Kamikaze impact: {drone.name} -> {target.name} (yield {_blastYield.Value})");
                    DamageEffects.BlastFrag(_blastYield.Value, drone.transform.position, drone.persistentID, PersistentID.None);
                    (done ?? (done = new List<Aircraft>())).Add(drone);
                    Destroy(drone.gameObject);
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
            foreach (var u in FindObjectsOfType<Unit>())
            {
                if (u == null || u.NetworkHQ == null || u.NetworkHQ == local.NetworkHQ) continue;
                if (u is GroundVehicle || u is Ship || u is Building)
                    hostiles.Add(u);
            }

            float maxRangeSqr = _maxRange.Value * _maxRange.Value;
            foreach (var a in FindObjectsOfType<Aircraft>())
            {
                if (a == null || a == local || a.NetworkHQ != local.NetworkHQ || a.definition == null) continue;
                string name = a.definition.unitName;
                if (string.IsNullOrEmpty(name) || name.IndexOf("Kamikaze", System.StringComparison.OrdinalIgnoreCase) < 0) continue;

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

                if (best != null)
                {
                    _assignments[a] = best;
                    if (_verbose.Value)
                        Logger.LogInfo($"Kamikaze assigned: {a.name} -> {best.name}");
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
                if (!IsKamikazeAircraft(aircraft)) return true;

                Unit target = CurrentTargetField?.GetValue(__instance) as Unit;
                if (target == null) return true;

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
                return false;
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
                 || ReferenceEquals(state, __instance.AITaxiState)
                 || ReferenceEquals(state, __instance.parkedState)
                 || ReferenceEquals(state, __instance.AITransportState))
                    return false;
                return true;
            }
        }
    }
}
