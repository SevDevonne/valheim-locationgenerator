using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using Jotunn.Entities;
using Jotunn.Managers;
using UnityEngine;

namespace ValeriusLocationGenerator
{
    public static partial class Generator
    {
        private static readonly ManualLogSource _log =
            BepInEx.Logging.Logger.CreateLogSource("ValeriusLocationGenerator");

        private static readonly Dictionary<string, Definition> Definitions = new(StringComparer.Ordinal);
        private const float TargetGradient = .2f;
        private const float MaximumBlend = 150f;
        private const float SuitabilityMargin = 20f;

        private static bool IsRegistered(string name) => Definitions.ContainsKey(name);

        private static Definition Find(ZoneSystem.ZoneLocation location)
        {
            if (location == null || location.m_prefabName == null)
            {
                return null;
            }

            return Definitions.TryGetValue(location.m_prefabName, out Definition definition) ? definition : null;
        }

        /// <summary>
        /// Registers a prepared location prefab without modifying the original asset.
        /// </summary>
        public static bool Register(GameObject prefab, LocationOptions config)
        {
            if (prefab == null) throw new ArgumentNullException(nameof(prefab));
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (IsRegistered(prefab.name)) return true;

            try
            {
                if (config.VerticalOffset != 0f)
                    throw new ArgumentOutOfRangeException(nameof(config.VerticalOffset),
                        "Set the vertical offset in the prefab itself. This option applies to blueprint structures.");
                if (prefab.GetComponent<ZNetView>() != null)
                    throw new ArgumentException("The location prefab must have a non-networked root.", nameof(prefab));

                var definition = new Definition(prefab.name, config);
                ReadBlueprintTerrain(definition, config.BlueprintPath);
                return RegisterAsset(definition, () => ZoneManager.Instance.CreateLocationContainer(prefab), true);
            }
            catch (Exception ex)
            {
                return RegistrationError(prefab.name, ex);
            }
        }

        /// <summary>
        /// Constructs and registers a location from a PlanBuild blueprint.
        /// </summary>
        public static bool Register(string name, string blueprintPath, LocationOptions config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Location name is required.", nameof(name));
            if (IsRegistered(name)) return true;

            try
            {
                if (string.IsNullOrWhiteSpace(blueprintPath)) throw new ArgumentException("Blueprint path is required.", nameof(blueprintPath));
                if (!Finite(config.VerticalOffset)) throw new ArgumentOutOfRangeException(nameof(config.VerticalOffset));
                var definition = new Definition(name, config);
                ReadBlueprintTerrain(definition, config.BlueprintPath ?? blueprintPath);
                return RegisterAsset(definition,
                    () => CreateBlueprintContainer(name, blueprintPath, config.VerticalOffset), false);
            }
            catch (Exception ex)
            {
                return RegistrationError(name, ex);
            }
        }

        private static bool RegistrationError(string name, Exception exception)
        {
            _log.LogError($"Could not register location '{name}': {exception.GetBaseException().Message}");
            return false;
        }

        private static void ReadBlueprintTerrain(Definition definition, string path)
        {
            LocationOptions config = definition.Config;
            if (!config.TerrainHeight && !config.TerrainPaint) return;
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A terrain blueprint path is required.", nameof(path));

            BlueprintTerrain snapshot = BlueprintTerrain.Read(path, config.TerrainHeight, config.TerrainPaint);
            definition.TerrainSnapshot = snapshot;
            if (snapshot != null)
            {
                definition.PlatformRadius = Mathf.Max(definition.PlatformRadius, snapshot.Radius);
            }
        }

        private static GameObject CreateBlueprintContainer(string name, string path, float offset)
        {
            GameObject container = ZoneManager.Instance.CreateLocationContainer(name);
            try
            {
                BlueprintLocation.Populate(container, path, offset);
                return container;
            }
            catch
            {
                UnityEngine.Object.Destroy(container);
                throw;
            }
        }

        private static bool RegisterAsset(Definition definition, Func<GameObject> create, bool fixReference)
        {
            if (!Finite(definition.PlatformRadius) || definition.PlatformRadius < 0f ||
                !Finite(definition.ProtectionRadius) || definition.ProtectionRadius < 0f ||
                !Finite(definition.VegetationRadius) || definition.VegetationRadius < 0f ||
                !Finite(definition.ClutterRadius) || definition.ClutterRadius < 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(definition), "Invalid location radius.");
            }

            if (definition.SmoothTerrain && definition.PlatformRadius <= 0f)
            {
                throw new ArgumentException("Terrain smoothing requires a platform radius.");
            }

            if (IsRegistered(definition.Name)) return true;

            GameObject container = create();
            if (definition.Config.ProtectPieces) container.AddComponent<PieceProtection>();
            float exteriorRadius = definition.Config.ExteriorRadius;
            bool clearArea = definition.Config.ClearArea;
            bool registered = false;
            try
            {
                definition.Config.ExteriorRadius = definition.NativeRadius;
                // Use circular vegetation clearing instead of native square clearing.
                if (definition.VegetationRadius > 0f)
                {
                    definition.Config.ClearArea = false;
                }

                var custom = new CustomLocation(container, fixReference, definition.Config);
                custom.ZoneLocation.m_biomeArea = definition.Config.BiomeArea;
                // An asset-bundle location can already have a Location component.
                custom.ZoneLocation.m_exteriorRadius = definition.NativeRadius;
                custom.Location.m_exteriorRadius = definition.NativeRadius;
                if (definition.VegetationRadius > 0f)
                {
                    custom.ZoneLocation.m_clearArea = false;
                    custom.Location.m_clearArea = false;
                }
                if (definition.ProtectionRadius > 0f)
                {
                    custom.Location.m_noBuild = false;
                }
                definition.Config.ExteriorRadius = exteriorRadius;
                registered = ZoneManager.Instance.AddCustomLocation(custom);
                if (!registered) return false;
            }
            finally
            {
                definition.Config.ExteriorRadius = exteriorRadius;
                definition.Config.ClearArea = clearArea;
                if (!registered)
                {
                    UnityEngine.Object.Destroy(container);
                }
            }

            Definitions.Add(definition.Name, definition);
            _sitesDirty = true;
            if (definition.TerrainSnapshot != null)
                RefreshTerrain(Sites.Where(site => site.Name == definition.Name));
            return true;
        }
    }
}
