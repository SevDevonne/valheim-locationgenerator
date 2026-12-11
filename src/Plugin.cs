using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Jotunn.Utils;

namespace ValeriusLocationGenerator
{
    [BepInDependency(Jotunn.Main.ModGuid)]
    [BepInDependency("server_devcommands", BepInDependency.DependencyFlags.SoftDependency)]
    [NetworkCompatibility(CompatibilityLevel.EveryoneMustHaveMod, VersionStrictness.Patch)]
    [BepInPlugin(Guid, ModIdentity.Name, ModIdentity.Version)]
    public sealed class LocationGeneratorPlugin : BaseUnityPlugin
    {
        public const string Guid = "valerius.locationgenerator";
        internal static ManualLogSource Log { get; private set; }

        private void Awake()
        {
            Log = Logger;
            Handshake.Initialize();
            var harmony = new Harmony(Guid);
            harmony.PatchAll();
            DevcommandsCompatibility.Install(harmony);
            StartCoroutine(StructureNetwork.CleanupOrphans());
        }

        private void OnDestroy()
        {
            Handshake.Dispose();
            new Harmony(Guid).UnpatchSelf();
        }
    }
}
