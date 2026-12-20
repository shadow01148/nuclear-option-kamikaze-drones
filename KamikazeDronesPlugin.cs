using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace KamikazeDrones
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class KamikazeDronesPlugin : BaseUnityPlugin
    {
        public const string PluginGuid    = "com.shadow01148.kamikazedrones";
        public const string PluginName    = "Kamikaze Drones";
        public const string PluginVersion = "1.0.1";
        public const string KamikazeName  = "Q-FD (Kamikaze)";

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
        private float _nextScan;
        private bool _registered;

        private void Awake()
        {
            _enabled      = Config.Bind("General", "Enabled",      true,   "Enable Q-FD (Kamikaze) runtime variant and dive behavior. Singleplayer only.");
            _scanInterval = Config.Bind("General", "ScanInterval", 0.5f,   "Seconds between target assignment scans.");
            _maxRange     = Config.Bind("General", "MaxRange",     25000f, "Maximum distance (m) to search for hostile naval/ground targets.");
            _impactRadius = Config.Bind("General", "ImpactRadius", 12f,    "Proximity radius (m) considered an impact.");
            _blastYield   = Config.Bind("General", "BlastYield",   500f,   "Explosion blast yield (kg) applied via DamageEffects.BlastFrag on impact.");
            _verbose      = Config.Bind("Debug",   "VerboseLogging", false, "Log registration, target locks, and impacts.");

            Logger.LogInfo($"{PluginName} v{PluginVersion} loaded — SINGLEPLAYER ONLY.");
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
                if (pilot != null && PilotCurrentStateField.GetValue(pilot) is AIPilotCombatModes combat)
                {
                    CurrentTargetField.SetValue(combat, target);
                    DestinationField?.SetValue(combat, target.transform.position.ToGlobalPosition());
                    if (ControlInputsField?.GetValue(combat) is ControlInputs inputs)
                        inputs.throttle = 1f;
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
                if (baseDef == null && def.unitName.IndexOf("Q-FD", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    baseDef = def;
            }
            if (baseDef == null) return;

            var clone = Instantiate(baseDef);
            clone.name = baseDef.name + "_Kamikaze";
            clone.unitName = KamikazeName;
            clone.jsonKey = string.IsNullOrEmpty(baseDef.jsonKey) ? "QFD_Kamikaze" : baseDef.jsonKey + "_Kamikaze";
            enc.aircraft.Add(clone);

            _registered = true;
            if (_verbose.Value)
                Logger.LogInfo($"Registered runtime variant: {KamikazeName} (cloned from {baseDef.unitName})");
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
    }
}
