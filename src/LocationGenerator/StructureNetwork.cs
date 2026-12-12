using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace ValeriusLocationGenerator
{
    // A location's saved networked root owns its pieces. Local holders are recreated on each peer.
    internal sealed class StructureNetwork : MonoBehaviour
    {
        private const string ParentKey = "valerius.location.parent";
        private const string IdentityKey = "valerius.location.identity";
        private const string RecordKey = "valerius.location.record";
        private const string AppliedKey = "valerius.location.applied";
        private const string RetiredKey = "valerius.location.retired";
        private const string OrphanKey = "valerius.location.orphan";
        private const string ScopeKey = "valerius.location.scope";
        private static readonly Dictionary<string, bool> LegacyPrefixes = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, Func<Type, bool>> ContentRecoveryFilters = new(StringComparer.Ordinal);

        internal static void SetContentRecoveryFilter(string key, Func<Type, bool> filter)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("A structure key is required.", nameof(key));
            if (filter == null) ContentRecoveryFilters.Remove(key);
            else ContentRecoveryFilters[key] = filter;
        }

        internal static bool HasContentRecoveryFilter(string key) =>
            !string.IsNullOrEmpty(key) && ContentRecoveryFilters.ContainsKey(key);

        internal ZNetView Root;
        internal List<StructurePart> Parts;
        internal string Stamp;
        internal bool Protect;
        internal string Key;

        internal static void RegisterLegacyPrefix(string prefix, bool protect)
        {
            if (!string.IsNullOrEmpty(prefix)) LegacyPrefixes[prefix] = protect;
        }

        private static string LegacyScope(ZDO zdo) => LegacyPrefixes.Keys.FirstOrDefault(prefix =>
            !string.IsNullOrEmpty(zdo.GetString(prefix + "_parent")));

        internal static bool IsManaged(ZDO zdo, string key = null)
        {
            if (zdo == null) return false;
            if (!string.IsNullOrEmpty(zdo.GetString(ParentKey)))
            {
                string scope = zdo.GetString(ScopeKey);
                if (key == null || scope == key) return true;
                if (!string.IsNullOrEmpty(scope)) return false;
            }
            string legacy = LegacyScope(zdo);
            return legacy != null && (key == null || legacy == key);
        }

        internal static bool LegacyProtected(ZDO zdo)
        {
            if (zdo == null || !string.IsNullOrEmpty(zdo.GetString(ParentKey))) return false;
            string prefix = LegacyScope(zdo);
            return prefix != null && LegacyPrefixes[prefix];
        }

        // Retired records may survive a save between recovering contents and destroying the piece.
        [HarmonyPatch(typeof(ZNetScene), "CreateObject")]
        private static class SkipRetired
        {
            private static bool Prefix(ZDO zdo)
            {
                if (zdo == null) return true;
                if (!string.IsNullOrEmpty(zdo.GetString(ParentKey))) return !zdo.GetBool(RetiredKey);
                string prefix = LegacyScope(zdo);
                return prefix == null || !zdo.GetBool(prefix + "_function_retired");
            }
        }

        private IEnumerator Start()
        {
            // Allow the initial network records to arrive before reconciling.
            yield return new WaitForSeconds(2f);
            var delay = new WaitForSeconds(5f);
            while (Root != null)
            {
                if (Root.IsValid() && ZDOMan.instance != null && ZNetScene.instance != null)
                {
                    ZDO root = Root.GetZDO();
                    if (root.GetString(AppliedKey) == Stamp) yield break;
                    if (Root.IsOwner())
                    {
                        bool complete = false;
                        try { complete = Reconcile(root, Parts, Stamp, Protect, Key); }
                        catch (Exception ex) { Structures.WarnOnce($"Could not update networked location pieces: {ex.GetBaseException().Message}"); }
                        if (complete) yield break;
                    }
                }
                yield return delay;
            }
        }

        // Query the actual saved associations, including pieces moved beyond their original zone.
        private static List<ZDO> Children(string identity) => ZDOExtraData
            .GetAllZDOIDsWithHash(ZDOExtraData.Type.String, ParentKey.GetStableHashCode())
            .Select(ZDOMan.instance.GetZDO)
            .Where(zdo => zdo != null && zdo.GetString(ParentKey) == identity).ToList();

        private static bool Reconcile(ZDO root, List<StructurePart> desired, string stamp, bool protect, string key)
        {
            string legacyIdentity = !string.IsNullOrEmpty(key) && LegacyPrefixes.ContainsKey(key)
                ? root.GetString(key + "_function_id") : "";
            string identity = root.GetString(IdentityKey);
            if (string.IsNullOrEmpty(identity))
            {
                identity = string.IsNullOrEmpty(legacyIdentity) ? Guid.NewGuid().ToString("N") : legacyIdentity;
                root.Set(IdentityKey, identity);
            }
            PieceProtection.Mark(root, protect);
            if (!string.IsNullOrEmpty(legacyIdentity)) AdoptLegacy(key, legacyIdentity, identity, protect);

            List<ZDO> previous = Children(identity);
            var existing = previous.Where(child => !child.GetBool(RetiredKey))
                .ToLookup(child => child.GetString(RecordKey));
            var keep = new HashSet<ZDO>();
            var missing = new List<StructurePart>();
            foreach (StructurePart part in desired)
            {
                int hash = part.Prefab.name.GetStableHashCode();
                ZDO match = existing[part.Record ?? ""].FirstOrDefault(child => !keep.Contains(child) &&
                    child.GetPrefab() == hash && (child.GetPosition() - part.Position).sqrMagnitude < .01f &&
                    Quaternion.Angle(child.GetRotation(), part.Rotation) < .2f &&
                    (child.GetVec3(ZDOVars.s_scaleHash, Vector3.one) - part.Scale).sqrMagnitude < .0001f);
                if (match == null) missing.Add(part);
                else keep.Add(match);
            }

            // Do not spawn replacements until old pieces can be retired safely.
            foreach (ZDO child in previous)
            {
                if (keep.Contains(child)) continue;
                if (!Retire(child)) return false;
            }
            foreach (ZDO child in keep)
            {
                bool scopeChanged = child.GetString(ScopeKey) != (key ?? "");
                if (PieceProtection.IsMarked(child) == protect && !scopeChanged) continue;
                if (!child.IsOwner()) child.SetOwner(ZDOMan.GetSessionID());
                if (scopeChanged) child.Set(ScopeKey, key ?? "");
                PieceProtection.Mark(child, protect);
            }
            foreach (StructurePart part in missing)
            {
                int hash = part.Prefab.name.GetStableHashCode();
                ZNetView template = part.Prefab.GetComponent<ZNetView>();
                ZDO child = ZDOMan.instance.CreateNewZDO(part.Position, hash);
                try
                {
                    child.Persistent = true;
                    child.SetType(template.m_type);
                    child.SetDistant(template.m_distant);
                    child.SetPrefab(hash);
                    child.SetRotation(part.Rotation);
                    part.Data?.Apply(child);
                    child.Set(ZDOVars.s_scaleHash, part.Scale);
                    child.Set(ParentKey, identity);
                    child.Set(RecordKey, part.Record ?? "");
                    if (!string.IsNullOrEmpty(key)) child.Set(ScopeKey, key);
                    PieceProtection.Mark(child, protect);
                }
                catch
                {
                    ZDOMan.instance.DestroyZDO(child);
                    throw;
                }
            }
            root.Set(AppliedKey, stamp);
            return true;
        }

        private static void AdoptLegacy(string key, string legacyIdentity, string identity, bool protect)
        {
            string parent = key + "_parent";
            var children = ZDOExtraData.GetAllZDOIDsWithHash(ZDOExtraData.Type.String, parent.GetStableHashCode())
                .Select(ZDOMan.instance.GetZDO)
                .Where(child => child != null && child.GetString(parent) == legacyIdentity).ToList();
            foreach (ZDO child in children)
            {
                if (!string.IsNullOrEmpty(child.GetString(ParentKey))) continue;
                if (!child.IsOwner()) child.SetOwner(ZDOMan.GetSessionID());
                string record = child.GetString(key + "_blueprint_record");
                int suffix = record.IndexOf(":y=", StringComparison.Ordinal);
                if (suffix >= 0) record = record.Substring(0, suffix);
                child.Set(RecordKey, record);
                child.Set(RetiredKey, child.GetBool(key + "_function_retired"));
                child.Set(ScopeKey, key);
                PieceProtection.Mark(child, protect);
                // Write the new association last, so interrupted adoption can be retried safely.
                child.Set(ParentKey, identity);
            }
        }

        private static readonly Type[] Storage =
        {
            typeof(Container), typeof(ItemStand), typeof(ArmorStand),
            typeof(Smelter), typeof(CookingStation), typeof(Fermenter)
        };

        private static bool Retire(ZDO child)
        {
            GameObject instance = ZNetScene.instance.FindInstance(child.m_uid);
            GameObject prefab = ZNetScene.instance.GetPrefab(child.GetPrefab());
            if (!child.GetBool(RetiredKey))
            {
                if (prefab == null) return false;
                string key = child.GetString(ScopeKey);
                if (string.IsNullOrEmpty(key)) key = LegacyScope(child);
                Type[] recover = HasContentRecoveryFilter(key)
                    ? Storage.Where(ContentRecoveryFilters[key]).ToArray() : Storage;
                bool hasContents = recover.Any(type => prefab.GetComponentInChildren(type, true) != null);
                if (hasContents && instance == null) return false;
                if (recover.Contains(typeof(Container)) && instance != null && instance.GetComponentsInChildren<Container>(true).Any(container => container.IsInUse()))
                    return false;
                if (!child.IsOwner()) child.SetOwner(ZDOMan.GetSessionID());
                if (hasContents) RecoverContents(instance, recover);
                child.Set(RetiredKey, true);
            }
            if (!child.IsOwner()) child.SetOwner(ZDOMan.GetSessionID());
            if (instance != null) ZNetScene.instance.Destroy(instance);
            else ZDOMan.instance.DestroyZDO(child);
            return true;
        }

        private static void RecoverContents(GameObject instance, IEnumerable<Type> recover)
        {
            foreach (Type type in recover)
            {
                foreach (Component component in instance.GetComponentsInChildren(type, true))
                {
                    if (component is ArmorStand armor)
                    {
                        var drop = AccessTools.Method(type, "DropItem", new[] { typeof(int) });
                        for (int i = 0; i < armor.m_slots.Count; i++) drop.Invoke(armor, new object[] { i });
                    }
                    else
                    {
                        string method = component is ItemStand ? "DropItem" : "DropAllItems";
                        AccessTools.Method(type, method, Type.EmptyTypes).Invoke(component, null);
                    }
                }
            }
        }

        [HarmonyPatch(typeof(ZDOMan), "HandleDestroyedZDO")]
        private static class Cleanup
        {
            private static void Prefix(ZDOMan __instance, ZDOID uid)
            {
                if (ZNet.instance == null || !ZNet.instance.IsServer() || ZNetScene.instance == null) return;
                ZDO root = __instance.GetZDO(uid);
                string identity = root?.GetString(IdentityKey);
                if (string.IsNullOrEmpty(identity)) return;
                foreach (ZDO child in Children(identity))
                {
                    child.SetOwner(ZDOMan.GetSessionID());
                    child.Set(OrphanKey, true);
                    // Unloaded storage pieces will be retired when they next load.
                    try { Retire(child); }
                    catch (Exception ex) { Structures.WarnOnce($"Could not retire location piece: {ex.GetBaseException().Message}"); }
                }
            }
        }

        // Orphaned storage may belong to an area not loaded when the root was deleted.
        internal static IEnumerator CleanupOrphans()
        {
            var delay = new WaitForSeconds(30f);
            while (true)
            {
                if (ZDOMan.instance != null && ZNetScene.instance != null)
                {
                    foreach (ZDOID id in ZDOExtraData.GetAllZDOIDsWithHash(ZDOExtraData.Type.Int, OrphanKey.GetStableHashCode()))
                    {
                        ZDO child = ZDOMan.instance.GetZDO(id);
                        if (child == null || !child.IsOwner() || !child.GetBool(OrphanKey)) continue;
                        try { Retire(child); }
                        catch (Exception ex) { Structures.WarnOnce($"Could not retire location piece: {ex.GetBaseException().Message}"); }
                    }
                }
                yield return delay;
            }
        }
    }
}
