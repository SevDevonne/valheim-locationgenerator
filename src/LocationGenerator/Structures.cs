using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using BlueprintPiece = ValeriusLocationGenerator.Blueprints.BlueprintPiece;

namespace ValeriusLocationGenerator
{
    internal sealed class StructurePart
    {
        internal GameObject Prefab;
        internal Vector3 Position;
        internal Quaternion Rotation;
        internal Vector3 Scale;
        internal string Record;
        internal BlueprintData Data;
    }

    public static class Structures
    {
        // The consumer decides when a location changes. Networked pieces and terrain are updated by the owner.
        public static bool Update(ref GameObject current, Transform parent, LocationOptions config,
            IEnumerable<BlueprintPiece> pieces = null, Func<string, bool> skip = null,
            Vector3 centerOffset = default)
        {
            ZNetView root = parent.GetComponent<ZNetView>();
            if (root == null || !root.IsValid() || ZNetScene.instance == null) return false;

            GameObject holder = null;
            try
            {
                if ((config.TerrainHeight || config.TerrainPaint) && string.IsNullOrWhiteSpace(config.BlueprintPath))
                    throw new ArgumentException("A blueprint path is required for terrain restoration.");
                pieces = pieces ?? Blueprints.Parse(config.BlueprintPath);
                holder = new GameObject("LocationStructure");
                holder.SetActive(false);
                holder.transform.SetParent(parent, false);
                holder.transform.localPosition = Vector3.up * config.VerticalOffset;
                if (config.ProtectPieces) holder.AddComponent<PieceProtection>();

                var networked = new List<StructurePart>();
                int loaded = 0;
                foreach (BlueprintPiece piece in pieces)
                {
                    if (skip != null && skip(piece.Prefab)) continue;
                    GameObject source = ZNetScene.instance.GetPrefab(piece.Prefab);
                    if (source == null && ObjectDB.instance != null)
                        source = ObjectDB.instance.GetItemPrefab(piece.Prefab);
                    if (source == null)
                        throw new InvalidDataException($"Missing prefab '{piece.Prefab}'.");
                    if (source.GetComponentInChildren<TerrainModifier>(true) != null ||
                        source.GetComponentInChildren<TerrainOp>(true) != null) continue;

                    var views = source.GetComponentsInChildren<ZNetView>(true);
                    if (views.Length == 1 && source.GetComponent<ZNetView>() != null &&
                        ZNetScene.instance.GetPrefab(source.name) != null)
                    {
                        networked.Add(new StructurePart
                        {
                            Prefab = source,
                            Position = holder.transform.TransformPoint(piece.Position),
                            Rotation = parent.rotation * piece.Rotation,
                            Scale = Vector3.Scale(parent.lossyScale, piece.Scale),
                            Record = piece.Record,
                            Data = piece.Data
                        });
                    }
                    else if (views.Length == 0)
                    {
                        GameObject model = UnityEngine.Object.Instantiate(source, holder.transform, false);
                        model.name = piece.Prefab;
                        model.transform.localPosition = piece.Position;
                        model.transform.localRotation = piece.Rotation;
                        model.transform.localScale = piece.Scale;
                    }
                    else throw new InvalidDataException($"Prefab '{piece.Prefab}' has unsupported network views.");
                    loaded++;
                }
                if (loaded == 0) throw new InvalidDataException("The blueprint contains no placeable pieces.");

                var lifecycle = holder.AddComponent<StructureNetwork>();
                lifecycle.Root = root;
                lifecycle.Parts = networked;
                lifecycle.Protect = config.ProtectPieces;
                lifecycle.Key = config.StructureKey;
                lifecycle.Stamp = Stamp(networked, config.ProtectPieces, config.StructureKey);
                if (config.TerrainHeight || config.TerrainPaint)
                {
                    var terrain = holder.AddComponent<StructureTerrain>();
                    terrain.Path = config.BlueprintPath;
                    terrain.CenterOffset = centerOffset;
                    terrain.ApplyHeight = config.TerrainHeight;
                    terrain.ApplyPaint = config.TerrainPaint;
                }

                holder.SetActive(true);
                if (current != null)
                {
                    current.SetActive(false);
                    UnityEngine.Object.Destroy(current);
                }
                current = holder;
                return true;
            }
            catch (Exception ex)
            {
                if (holder != null) UnityEngine.Object.Destroy(holder);
                WarnOnce($"Could not update location from '{Path.GetFileName(config.BlueprintPath)}': {ex.GetBaseException().Message}");
                return false;
            }
        }

        // Register the old prefix before loading a world. Structures with the same StructureKey adopt these pieces.
        public static void RegisterLegacyPrefix(string prefix, bool protect = false) =>
            StructureNetwork.RegisterLegacyPrefix(prefix, protect);

        // Filter which storage component types return their contents when a scoped structure is replaced.
        public static void SetContentRecoveryFilter(string structureKey, Func<Type, bool> filter) =>
            StructureNetwork.SetContentRecoveryFilter(structureKey, filter);

        // An optional key limits interaction rules to the consuming mod's own structures.
        public static bool IsManaged(Component component) => IsManaged(component, null);

        public static bool IsManaged(Component component, string structureKey)
        {
            if (component == null) return false;
            for (Transform current = component.transform; current != null; current = current.parent)
            {
                ZNetView view = current.GetComponent<ZNetView>();
                if (view != null && StructureNetwork.IsManaged(view.GetZDO(), structureKey)) return true;
                StructureNetwork holder = current.GetComponent<StructureNetwork>();
                if (holder != null && (structureKey == null || holder.Key == structureKey)) return true;
            }
            return false;
        }

        private static string Stamp(List<StructurePart> parts, bool protect, string key)
        {
            var text = new StringBuilder(protect ? "1" : "0");
            if (StructureNetwork.HasContentRecoveryFilter(key)) text.Append("|recovery:2");
            if (!string.IsNullOrEmpty(key)) text.Append("|scope:").Append(key);
            foreach (StructurePart part in parts)
            {
                var p = part.Position;
                var r = part.Rotation;
                var s = part.Scale;
                text.Append(FormattableString.Invariant($"|{part.Prefab.name}:{part.Record}:{p.x:R},{p.y:R},{p.z:R}:{r.x:R},{r.y:R},{r.z:R},{r.w:R}:{s.x:R},{s.y:R},{s.z:R}"));
            }
            using var sha = System.Security.Cryptography.SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString())));
        }

        private static readonly HashSet<string> Warnings = new();
        internal static void WarnOnce(string message)
        {
            if (Warnings.Add(message)) LocationGeneratorPlugin.Log.LogWarning(message);
        }
    }

    // The holder lives under the persistent networked structure root. Destroying it cancels pending restoration.
    internal sealed class StructureTerrain : MonoBehaviour
    {
        private const string TerrainKey = "valerius.location.structureTerrain";
        internal string Path;
        internal Vector3 CenterOffset;
        internal bool ApplyHeight;
        internal bool ApplyPaint;
        private string _stamp;
        private BlueprintTerrain _snapshot;
        private bool _read;

        private IEnumerator Start()
        {
            ZNetView owner = GetComponentInParent<ZNetView>();
            if (owner == null)
            {
                LocationGeneratorPlugin.Log.LogWarning("Structure terrain restoration requires a networked parent.");
                yield break;
            }

            var delay = new WaitForSeconds(5f);
            while (!Restore(owner))
            {
                yield return delay;
            }
            _snapshot = null;
        }

        private bool Restore(ZNetView owner)
        {
            if (owner == null) return true;
            if (!owner.IsValid()) return false;

            try
            {
                if (_stamp == null)
                {
                    // Ignore vertical adjustments for paint-only replacements, preserving existing paint behaviour.
                    _stamp = Convert.ToBase64String(Blueprints.Hash(Path)) + FormattableString.Invariant(
                        $":{ApplyHeight}:{ApplyPaint}:{CenterOffset.x:R}:{CenterOffset.z:R}:{(ApplyHeight ? transform.localPosition.y : 0f):R}");
                }
                ZDO zdo = owner.GetZDO();
                if (zdo.GetString(TerrainKey) == _stamp) return true;
                if (!owner.IsOwner()) return false;
                if (!_read)
                {
                    _snapshot = BlueprintTerrain.Read(Path, ApplyHeight, ApplyPaint);
                    _read = true;
                }

                Quaternion rotation = Quaternion.Euler(0f, transform.eulerAngles.y, 0f);
                Vector3 origin = transform.position - rotation * CenterOffset;
                if (!Generator.ApplyBlueprintTerrain(_snapshot, origin, rotation)) return false;

                zdo.Set(TerrainKey, _stamp);
                return true;
            }
            catch (Exception ex)
            {
                LocationGeneratorPlugin.Log.LogWarning($"Could not restore structure terrain from '{System.IO.Path.GetFileName(Path)}': {ex.GetBaseException().Message}");
                return true;
            }
        }
    }
}
