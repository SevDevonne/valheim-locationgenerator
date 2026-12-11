using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ValeriusLocationGenerator
{
    // Only opted-in location instances are protected, never their shared source prefabs.
    internal sealed class PieceProtection : MonoBehaviour
    {
        private const string Key = "valerius.location.protected";

        internal static bool IsMarked(ZDO zdo) => zdo.GetBool(Key);

        internal static void Mark(ZDO zdo, bool protect)
        {
            if (zdo != null && zdo.IsOwner() && zdo.GetBool(Key) != protect)
                zdo.Set(Key, protect);
        }

        private static bool Protected(Component component)
        {
            ZNetView view = component.GetComponentInParent<ZNetView>();
            ZDO zdo = view != null ? view.GetZDO() : null;
            return (zdo != null && (zdo.GetBool(Key) || StructureNetwork.LegacyProtected(zdo))) ||
                   component.GetComponentInParent<PieceProtection>() != null;
        }

        [HarmonyPatch]
        private static class Wear
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(WearNTear), "UpdateWear");
                yield return AccessTools.Method(typeof(WearNTear), "RPC_Damage");
                yield return AccessTools.Method(typeof(WearNTear), "RPC_Remove");
                yield return AccessTools.Method(typeof(WearNTear), "Destroy");
                yield return AccessTools.Method(typeof(Destructible), "RPC_Damage");
                yield return AccessTools.Method(typeof(Destructible), nameof(Destructible.Destroy));
            }

            private static bool Prefix(Component __instance) => !Protected(__instance);
        }

        [HarmonyPatch(typeof(WearNTear), nameof(WearNTear.ApplyDamage))]
        private static class DirectDamage
        {
            private static bool Prefix(WearNTear __instance, ref bool __result)
            {
                if (!Protected(__instance)) return true;
                __result = false;
                return false;
            }
        }

        [HarmonyPatch(typeof(Piece), nameof(Piece.CanBeRemoved))]
        private static class Removal
        {
            private static bool Prefix(Piece __instance, ref bool __result)
            {
                if (!Protected(__instance)) return true;
                __result = false;
                return false;
            }
        }

        [HarmonyPatch(typeof(WearNTear), "SetHealthVisual")]
        private static class Visual
        {
            private static void Prefix(WearNTear __instance, ref float health)
            {
                if (Protected(__instance)) health = 1f;
            }
        }
    }
}
