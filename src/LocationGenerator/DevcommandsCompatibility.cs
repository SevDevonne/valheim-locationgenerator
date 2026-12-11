using BepInEx.Bootstrap;
using HarmonyLib;

namespace ValeriusLocationGenerator
{
    internal static class DevcommandsCompatibility
    {
        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue("server_devcommands", out var plugin))
                return;

            var type = plugin.Instance?.GetType().Assembly.GetType("Common.ServerIds");
            var method = type == null ? null : AccessTools.Method(type, "IsValid", new[] { typeof(ZoneSystem.ZoneLocation) });
            if (method == null || !method.IsStatic || method.ReturnType != typeof(bool))
            {
                LocationGeneratorPlugin.Log.LogWarning("Could not enable location autocomplete compatibility with this version of Server Devcommands.");
                return;
            }

            harmony.Patch(method, prefix: new HarmonyMethod(typeof(DevcommandsCompatibility), nameof(ValidateLocation)));
        }

        // A missing soft asset ID must not abort enumeration of every valid location.
        private static bool ValidateLocation(ZoneSystem.ZoneLocation __0, ref bool __result)
        {
            if (__0 != null && __0.m_prefab.IsValid)
                return true;

            __result = false;
            return false;
        }
    }
}
