using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace ValeriusLocationGenerator
{
    public static partial class Generator
    {
        private const int TerrainFormat = 3;
        private static readonly List<Site> Sites = [];
        private static long _siteWorld;
        private static bool _sitesDirty = true;
        private static bool _siteFileLoaded;
        internal static event Action TerrainChanged;

        private sealed class Site
        {
            internal string Name;
            internal Vector3 Center;
            internal float PlatformRadius, ProtectionRadius, VegetationRadius, ClutterRadius;
            internal bool Smooth, HasSnapshot;
            internal float BaseOffset;
            internal float? Yaw;
            internal BlendProfile BlendProfile;

            internal float OuterRadius =>
                PlatformRadius + (BlendProfile?.Maximum ?? 0f);
        }

        private static bool SamePoint(Vector3 a, Vector3 b) =>
            new Vector2(a.x, a.z).Equals(new Vector2(b.x, b.z));
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool Inside(Vector3 a, Vector3 b, float radius)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return dx * dx + dz * dz < radius * radius;
        }

        private static Site FindSite(string name, Vector3 center) => Sites.Find(s => s.Name == name && SamePoint(s.Center, center));

        private static string SitePath => Path.Combine(Paths.ConfigPath, "ValeriusLocationGenerator", "world_" + _siteWorld + ".terrain");

        private static void EnsureSites()
        {
            if (ZNet.m_loadError || ZNet.instance == null || ZNet.World == null || !ZNet.instance.IsServer() || ZoneSystem.instance == null || WorldGenerator.instance == null)
            {
                return;
            }

            long uid = ZNet.instance.GetWorldUID();
            bool loadedNow = _siteWorld != uid || !_siteFileLoaded;
            if (loadedNow)
            {
                ReadSites(uid);
            }

            if (!_sitesDirty)
            {
                return;
            }

            _sitesDirty = false;
            var previous = Sites.ToArray();
            var next = CollectSites(previous, loadedNow);
            bool changed = previous.Length != next.Count || next.Any(s => !previous.Contains(s));
            Sites.Clear();
            Sites.AddRange(next.OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Center.x).ThenBy(s => s.Center.z));
            if (!changed)
            {
                if (loadedNow)
                {
                    RefreshTerrain(Sites);
                }

                return;
            }
            SaveSites();
            RefreshTerrain(previous.Concat(Sites));
            TerrainChanged?.Invoke();
        }

        private static List<Site> CollectSites(Site[] previous, bool loadedNow)
        {
            var next = new List<Site>();
            List<ZDO> proxies = null;
            var anchors = new Dictionary<string, List<ZDO>>(StringComparer.Ordinal);
            foreach (var instance in ZoneSystem.instance.GetLocationList())
            {
                Definition definition = Find(instance.m_location);
                if (definition == null) continue;

                Vector3 center = instance.m_position;
                Site old = Array.Find(previous, s => s.Name == definition.Name && SamePoint(s.Center, center));
                var snapshot = definition.TerrainSnapshot;
                float baseOffset = snapshot?.BaseOffset ?? 0f;
                bool sameSettings = old != null && old.HasSnapshot == (snapshot != null) &&
                    old.Smooth == definition.SmoothTerrain && old.PlatformRadius == definition.PlatformRadius &&
                    old.ProtectionRadius == definition.ProtectionRadius && old.VegetationRadius == definition.VegetationRadius &&
                    old.ClutterRadius == definition.ClutterRadius && old.BaseOffset == baseOffset;

                // Reconcile placed procedural terrain too, not only blueprint height snapshots.
                if (sameSettings && (!instance.m_placed || (!loadedNow && old.Yaw.HasValue)))
                {
                    next.Add(old);
                    continue;
                }

                float? yaw = old?.Yaw;
                if (instance.m_placed)
                {
                    ZDO placed = null;
                    if (definition.IsAnchor != null && ZDOMan.instance != null)
                    {
                        if (!anchors.TryGetValue(definition.Name, out List<ZDO> candidates))
                        {
                            candidates = CollectAnchors(instance.m_location, definition);
                            anchors.Add(definition.Name, candidates);
                        }
                        placed = candidates.Find(z => SamePoint(z.GetPosition(), center));
                    }
                    if (placed == null && ZDOMan.instance != null)
                    {
                        proxies ??= CollectZdos(ZoneSystem.instance.m_locationProxyPrefab.name);
                        placed = FindProxy(definition.Name, center, proxies);
                    }
                    if (placed != null)
                    {
                        center = placed.GetPosition();
                        yaw = placed.GetRotation().eulerAngles.y;
                    }
                    else
                    {
                        // Never derive a new natural platform elevation under an existing building.
                        if (old != null) center = old.Center;
                        if (loadedNow || old == null)
                            _log.LogWarning($"Could not find the placed structure for {definition.Name}; retaining its saved location elevation.");
                    }
                }

                // Preserve cached profiles when all relevant inputs still match. Rebuild older
                // procedural sites without a recorded placement rotation once they are reconciled.
                if (sameSettings && old.Center.Equals(center) && old.Yaw.Equals(yaw) &&
                    (!instance.m_placed || old.Yaw.HasValue || !loadedNow))
                {
                    next.Add(old);
                    continue;
                }

                var natural = new NaturalTerrain(WorldGenerator.instance);
                if (!instance.m_placed && definition.SmoothTerrain)
                {
                    natural.PlatformRange(center, definition.PlatformRadius, out float minimum, out float maximum);
                    center.y = Mathf.Max(ZoneSystem.instance.m_waterLevel + Mathf.Max(0f, instance.m_location.m_minAltitude), (minimum + maximum) * .5f);
                }
                var site = new Site
                {
                    Name = definition.Name,
                    Center = center,
                    PlatformRadius = definition.PlatformRadius,
                    ProtectionRadius = definition.ProtectionRadius,
                    VegetationRadius = definition.VegetationRadius,
                    ClutterRadius = definition.ClutterRadius,
                    Smooth = definition.SmoothTerrain,
                    HasSnapshot = snapshot != null,
                    BaseOffset = baseOffset,
                    Yaw = yaw
                };
                if (site.Smooth)
                {
                    site.BlendProfile = BlendProfile.Calculate(center + Vector3.up * site.BaseOffset, site.PlatformRadius, TargetGradient, MaximumBlend, natural);
                }
                next.Add(site);
            }

            return next;
        }

        private static List<ZDO> CollectAnchors(ZoneSystem.ZoneLocation location, Definition definition)
        {
            var result = new List<ZDO>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                location.m_prefab.Load();
                try
                {
                    GameObject asset = location.m_prefab.Asset;
                    if (asset != null)
                        foreach (ZNetView view in asset.GetComponentsInChildren<ZNetView>(true))
                            if (definition.IsAnchor(view.gameObject)) names.Add(view.gameObject.name);
                }
                finally { location.m_prefab.Release(); }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"Could not inspect anchors for {definition.Name}: {ex.Message}");
            }
            foreach (string name in names)
                result.AddRange(CollectZdos(name));
            return result;
        }

        private static List<ZDO> CollectZdos(string prefab)
        {
            var records = new List<ZDO>();
            int index = 0;
            bool complete;
            do
            {
                complete = ZDOMan.instance.GetAllZDOsWithPrefabIterative(prefab, records, ref index);
            }
            while (!complete);
            return records;
        }

        private static ZDO FindProxy(string name, Vector3 center, List<ZDO> proxies)
        {
            int hash = name.GetStableHashCode();
            return proxies.Find(z => z.GetInt(ZDOVars.s_location) == hash &&
                SamePoint(z.GetPosition(), center));
        }

        private static void ReadSites(long uid)
        {
            Sites.Clear();
            _siteWorld = uid;
            _siteFileLoaded = true;
            _sitesDirty = true;

            try
            {
                if (File.Exists(SitePath))
                {
                    Sites.AddRange(Decode(new ZPackage(File.ReadAllBytes(SitePath))));
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"Could not load saved location terrain: {ex.Message}");
            }
        }

        private static void SaveSites()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SitePath));
                string temp = SitePath + ".tmp";

                var packet = new ZPackage();
                Encode(packet);

                using (var stream = new FileStream(temp, FileMode.Create,
                    FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = packet.GetArray();
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(SitePath))
                {
                    File.Replace(temp, SitePath, SitePath + ".bak");
                }
                else
                {
                    File.Move(temp, SitePath);
                }
            }
            catch (Exception ex)
            {
                _log.LogError($"Could not save location terrain: {ex.Message}");
            }
        }

        private static void Encode(ZPackage packet)
        {
            packet.Write(TerrainFormat);
            packet.Write(Sites.Count);
            foreach (Site site in Sites)
            {
                packet.Write(site.Name);
                packet.Write(site.Center);
                packet.Write(site.PlatformRadius);
                packet.Write(site.ProtectionRadius);
                packet.Write(site.VegetationRadius);
                packet.Write(site.ClutterRadius);
                packet.Write(site.Smooth);
                packet.Write(site.HasSnapshot);
                packet.Write(site.BaseOffset);
                packet.Write(site.Yaw.HasValue);
                if (site.Yaw.HasValue) packet.Write(site.Yaw.Value);
                float[] widths = site.BlendProfile?.GetWidths() ?? Array.Empty<float>();
                packet.Write(widths.Length);
                foreach (float width in widths)
                {
                    packet.Write(width);
                }
            }
        }

        private static List<Site> Decode(ZPackage packet)
        {
            int format = packet.ReadInt();
            if (format < 1 || format > TerrainFormat)
            {
                throw new InvalidDataException("Unsupported location terrain format");
            }

            int count = packet.ReadInt();
            if (count < 0)
            {
                throw new InvalidDataException("Invalid location terrain count");
            }

            var result = new List<Site>();
            for (int i = 0; i < count; i++)
            {
                var site = new Site
                {
                    Name = packet.ReadString(),
                    Center = packet.ReadVector3(),
                    PlatformRadius = packet.ReadSingle(),
                    ProtectionRadius = packet.ReadSingle(),
                    VegetationRadius = packet.ReadSingle(),
                    ClutterRadius = format >= 3 ? packet.ReadSingle() : 0f,
                    Smooth = packet.ReadBool()
                };

                if (format >= 2)
                {
                    site.HasSnapshot = packet.ReadBool();
                    site.BaseOffset = packet.ReadSingle();
                    if (packet.ReadBool()) site.Yaw = packet.ReadSingle();
                }

                if (!Finite(site.BaseOffset) || (site.Yaw.HasValue && !Finite(site.Yaw.Value)) ||
                    site.Name.Length > 200 ||
                    !Finite(site.Center.x) ||
                    !Finite(site.Center.y) ||
                    !Finite(site.Center.z) ||
                    !Finite(site.PlatformRadius) || site.PlatformRadius < 0f ||
                    !Finite(site.ProtectionRadius) || site.ProtectionRadius < 0f ||
                    !Finite(site.VegetationRadius) || site.VegetationRadius < 0f ||
                    !Finite(site.ClutterRadius) || site.ClutterRadius < 0f ||
                    (site.Smooth && site.PlatformRadius <= 0f))
                {
                    throw new InvalidDataException("Invalid location terrain footprint");
                }

                site.BlendProfile = DecodeProfile(packet, site.Smooth);
                result.Add(site);
            }

            return result;
        }

        private static BlendProfile DecodeProfile(ZPackage packet, bool smooth)
        {
            int length = packet.ReadInt();

            if (smooth ? length < BlendProfile.MinimumDirections || length > BlendProfile.MaximumDirections : length != 0)
            {

                throw new InvalidDataException("Invalid blend profile length");
            }

            if (!smooth)
            {

                return null;
            }

            var widths = new float[length];

            for (int i = 0; i < length; i++)
            {
                widths[i] = packet.ReadSingle();

                if (!(widths[i] > 0f && widths[i] <= 150.01f))
                {

                    throw new InvalidDataException("Invalid blend width");
                }
            }

            return new BlendProfile(widths);
        }

        internal static void WriteTerrain(ZPackage packet)
        {
            EnsureSites();
            Encode(packet);
        }

        internal static void ReadTerrain(ZPackage packet)
        {
            var next = Decode(packet);
            if (packet.GetPos() != packet.Size())
            {

                throw new InvalidDataException("Unexpected terrain data");
            }

            var previous = Sites.ToArray();
            Sites.Clear();
            Sites.AddRange(next);
            RefreshTerrain(previous.Concat(Sites));
        }

        private static void RefreshTerrain(IEnumerable<Site> affected, bool immediate = false)
        {
            Site[] areas = affected.ToArray();
            if (ClutterSystem.instance != null)
            {
                foreach (Site site in areas)
                    if (site.ClutterRadius > 0f)
                        ClutterSystem.instance.ResetGrass(site.Center, site.ClutterRadius);
            }
            foreach (Heightmap map in Heightmap.GetAllHeightmaps().ToArray())
            {

                if (map != null && areas.Any(site => Intersects(map, site)))
                {
                    map.Poke(immediate ? 0 : 1);
                }
            }
        }

        private static bool Intersects(Heightmap map, Site site)
        {
            Vector3 point = map.transform.position;
            float half = map.m_width * map.m_scale * .5f;
            return Mathf.Abs(point.x - site.Center.x) <= half + site.OuterRadius && Mathf.Abs(point.z - site.Center.z) <= half + site.OuterRadius;
        }

        [HarmonyPatch(typeof(ZNet), "ServerLoadWorld")]
        private static class LoadSites
        {
            [HarmonyPostfix]
            private static void Postfix() => EnsureSites();
        }

        [HarmonyPatch(typeof(ZoneSystem), "RegisterLocation")]
        private static class DirtySites
        {
            [HarmonyPostfix]
            private static void Postfix(ZoneSystem.ZoneLocation location)
            {
                if (Find(location) != null)
                {

                    _sitesDirty = true;
                }
            }
        }

        [HarmonyPatch(typeof(ZoneSystem), "ClearNonPlacedLocations")]
        private static class ClearSites
        {
            [HarmonyPostfix]
            private static void Postfix() => _sitesDirty = true;
        }

        [HarmonyPatch(typeof(ZoneSystem), "RemoveUnplacedLocations")]
        private static class RemovedSites
        {
            [HarmonyPostfix]
            private static void Postfix(ZoneSystem.ZoneLocation location)
            {
                if (Find(location) != null)
                {

                    _sitesDirty = true;
                }
            }
        }

        [HarmonyPatch(typeof(ZoneSystem), "SpawnZone")]
        private static class PrepareSites
        {
            [HarmonyPrefix]
            private static void Prefix() => EnsureSites();
        }

        [HarmonyPatch(typeof(ZoneSystem), "OnDestroy")]
        private static class ResetSites
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                Sites.Clear();
                _siteWorld = 0;
                _siteFileLoaded = false;
                _sitesDirty = true;
            }
        }

        [HarmonyPatch(typeof(Location), nameof(Location.IsInsideNoBuildLocation))]
        private static class Protection
        {
            [HarmonyPostfix]
            private static void Postfix(Vector3 point, ref bool __result)
            {
                if (!__result)
                {

                    __result = Sites.Any(site => Inside(point, site.Center, site.ProtectionRadius));
                }
            }
        }
    }
}
