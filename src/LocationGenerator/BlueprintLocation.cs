using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Jotunn.Managers;
using UnityEngine;

namespace ValeriusLocationGenerator
{
    // Unlike runtime merchant replacements, native location spawning owns the networked pieces.
    internal static class BlueprintLocation
    {
        private enum Failure
        {
            Empty,
            MissingPrefab,
            InvalidNetwork,
            InvalidTransform
        }

        private static Exception Error(Failure failure, string context)
        {
            string message;
            switch (failure)
            {
                case Failure.Empty:
                    message = "The blueprint contains no placeable pieces.";
                    break;
                case Failure.MissingPrefab:
                    message = $"Missing prefab '{context}'. Install the mod that provides it before registering the location.";
                    break;
                case Failure.InvalidNetwork:
                    message = $"Prefab '{context}' has unsupported network components or saved data.";
                    break;
                default:
                    message = $"Prefab '{context}' has an invalid position, rotation, or scale.";
                    break;
            }
            return new InvalidDataException(message);
        }

        internal static void Populate(GameObject container, string path, float offset)
        {
            List<Blueprints.BlueprintPiece> pieces = Blueprints.Parse(path, true);
            int count = 0;
            foreach (var piece in pieces)
            {
                GameObject prefab = PrefabManager.Instance.GetPrefab(piece.Prefab);
                if (prefab == null) throw Error(Failure.MissingPrefab, piece.Prefab);
                // Terrain operations are represented by the captured terrain grids, not live tools.
                if (prefab.GetComponentInChildren<TerrainModifier>(true) != null ||
                    prefab.GetComponentInChildren<TerrainOp>(true) != null)
                {
                    continue;
                }

                var views = prefab.GetComponentsInChildren<ZNetView>(true);
                ZNetView view = prefab.GetComponent<ZNetView>();
                bool networked = view != null;
                if (views.Length != (networked ? 1 : 0) ||
                    (networked && (ZNetScene.instance == null || ZNetScene.instance.GetPrefab(prefab.name) == null)) ||
                    (!networked && piece.Data.HasFields))
                {
                    throw Error(Failure.InvalidNetwork, piece.Prefab);
                }

                if (!Finite(piece.Position) || !Finite(piece.Scale) ||
                    !Finite(new Vector3(piece.Rotation.x, piece.Rotation.y, piece.Rotation.z)) ||
                    float.IsNaN(piece.Rotation.w) || float.IsInfinity(piece.Rotation.w) ||
                    Quaternion.Dot(piece.Rotation, piece.Rotation) < .000001f)
                {
                    throw Error(Failure.InvalidTransform, piece.Prefab);
                }

                GameObject child = UnityEngine.Object.Instantiate(prefab, container.transform, false);
                child.name = prefab.name;
                child.transform.localPosition = piece.Position + Vector3.up * offset;
                child.transform.localRotation = piece.Rotation;
                child.transform.localScale = piece.Scale;
                foreach (SnapToGround snap in child.GetComponentsInChildren<SnapToGround>(true))
                {
                    UnityEngine.Object.DestroyImmediate(snap);
                }

                if (networked)
                {
                    child.GetComponent<ZNetView>().m_persistent = true;
                    var initial = child.AddComponent<BlueprintSpawn>();
                    initial.Encoded = piece.EncodedData;
                    initial.SaveScale = piece.Scale != prefab.transform.localScale;
                }
                child.SetActive(true);
                count++;
            }
            if (count == 0) throw Error(Failure.Empty, path);
        }

        private static bool Finite(Vector3 value) =>
            !float.IsNaN(value.x) && !float.IsInfinity(value.x) &&
            !float.IsNaN(value.y) && !float.IsInfinity(value.y) &&
            !float.IsNaN(value.z) && !float.IsInfinity(value.z);
    }

    // Unity copies these fields from the inactive template when Valheim spawns a networked piece.
    internal sealed class BlueprintSpawn : MonoBehaviour
    {
        [SerializeField] internal string Encoded;
        [SerializeField] internal bool SaveScale;

        private static readonly int ScaleKey = "valerius.location.scale".GetStableHashCode();

        [HarmonyPatch(typeof(ZNetView), "Awake")]
        private static class SpawnData
        {
            private static void Prefix(ZNetView __instance, out bool __state)
            {
                ZDO existing = ZNetView.m_initZDO;
                __state = existing != null;
                if (existing != null &&
                    ((StructureNetwork.IsManaged(existing) && existing.GetVec3(ZDOVars.s_scaleHash, out Vector3 scale)) ||
                     existing.GetVec3(ScaleKey, out scale)))
                {
                    __instance.transform.localScale = scale;
                }
            }

            private static void Postfix(ZNetView __instance, bool __state)
            {
                if (__state) return;
                var initial = __instance.GetComponent<BlueprintSpawn>();
                if (initial == null) return;
                ZDO zdo = __instance.GetZDO();
                if (zdo == null || !zdo.IsOwner()) return;

                if (!string.IsNullOrEmpty(initial.Encoded))
                {
                    BlueprintData.Read(initial.Encoded).Apply(zdo);
                }
                if (initial.SaveScale)
                {
                    Vector3 scale = __instance.transform.localScale;
                    // Prefabs without native scale synchronization still need their captured scale on reload.
                    zdo.Set(__instance.m_syncInitialScale ? ZDOVars.s_scaleHash : ScaleKey, scale);
                }
            }
        }
    }
}
