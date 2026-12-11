using System;
using Jotunn.Configs;
using UnityEngine;

namespace ValeriusLocationGenerator
{
    /// <summary>
    /// Extends Jötunn location configuration with terrain preparation and blueprint options.
    /// </summary>
    public sealed class LocationOptions : LocationConfig
    {
        public float PlatformRadius { get; set; }
        public float ProtectionRadius { get; set; }
        public bool ProtectPieces { get; set; }
        public string StructureKey { get; set; }
        public float VegetationRadius { get; set; }
        public float ClutterRadius { get; set; }
        public bool SmoothTerrain { get; set; }

        public string BlueprintPath { get; set; }
        public bool TerrainHeight { get; set; }
        public bool TerrainPaint { get; set; }
        public float VerticalOffset { get; set; }
        public Func<GameObject, bool> IsAnchor { get; set; }
        public Action<GameObject> PrepareAsset { get; set; }

        public LocationOptions()
        {
            BiomeArea = Heightmap.BiomeArea.Median;
        }
    }

    internal sealed class Definition
    {
        public const float MaximumPlacementRadius = 25f;

        public string Name { get; }
        internal LocationOptions Config { get; }

        public float PlatformRadius { get; set; }
        public float ProtectionRadius { get; set; }
        public float VegetationRadius { get; set; }
        public float ClutterRadius { get; set; }
        public bool SmoothTerrain { get; set; }

        public Func<GameObject, bool> IsAnchor { get; set; }
        public Action<GameObject> PrepareAsset { get; set; }

        internal BlueprintTerrain TerrainSnapshot;

        internal float NativeRadius =>
            Mathf.Min(MaximumPlacementRadius, Config.ExteriorRadius);

        internal Definition(string name, LocationOptions config)
        {
            if (string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("Location name required", nameof(name));
            }

            Name = name;
            Config = config ?? throw new ArgumentNullException(nameof(config));
            PlatformRadius = config.PlatformRadius;
            ProtectionRadius = config.ProtectionRadius;
            VegetationRadius = config.VegetationRadius;
            ClutterRadius = config.ClutterRadius;
            SmoothTerrain = config.SmoothTerrain;
            IsAnchor = config.IsAnchor;
            PrepareAsset = config.PrepareAsset;
        }
    }
}
