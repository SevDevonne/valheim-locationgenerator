using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ValeriusLocationGenerator
{

    public static partial class Generator
    {
        private sealed class PlacementContext
        {
            internal readonly Definition Definition;
            internal readonly Vector3 Point;

            internal PlacementContext(Definition definition, Vector3 point)
            {
                Definition = definition;
                Point = point;
            }
        }

        private static PlacementContext _placement;

        [HarmonyPatch(typeof(ZoneSystem), "SpawnLocation")]
        private static class Placement
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.Last)]
            private static void Prefix(ZoneSystem.ZoneLocation location,
                            ref Vector3 pos, Quaternion __3, ZoneSystem.SpawnMode mode, out PlacementContext __state)
            {
                __state = _placement;
                _placement = null;
                Definition definition = Find(location);
                if (definition == null)
                {
                    return;
                }

                location.m_prefab.Load();
                try
                {
                    GameObject asset = location.m_prefab.Asset;
                    if (asset == null)
                    {
                        return;
                    }

                    definition.PrepareAsset?.Invoke(asset);
                    if (mode == ZoneSystem.SpawnMode.Client)
                    {
                        return;
                    }

                    Site site = FindSite(definition.Name, pos);
                    if (site != null && (site.Smooth || (site.HasSnapshot && definition.TerrainSnapshot?.Heights != null)))
                    {
                        pos.y = site.Center.y;
                    }
                    else if (definition.IsAnchor != null)
                    {
                        pos.y = Sample(pos);
                    }

                    SetPlacement(definition, pos, asset);
                    if (site != null && site.HasSnapshot && ZNet.instance.IsServer())
                    {
                        bool rotationChanged = !site.Yaw.HasValue || Mathf.Abs(Mathf.DeltaAngle(site.Yaw.Value, __3.eulerAngles.y)) > .001f;
                        site.Yaw = __3.eulerAngles.y;
                        RefreshTerrain(new[] { site }, immediate: true);
                        if (rotationChanged)
                        {
                            SaveSites();
                            TerrainChanged?.Invoke();
                        }
                    }
                }
                finally { location.m_prefab.Release(); }
            }

            private static float Sample(Vector3 point)
            {
                if (TryGround(point, out float height) && Finite(height))
                {

                    return height;
                }

                return WorldGenerator.instance.GetHeight(point);
            }

            private static void SetPlacement(Definition definition, Vector3 point, GameObject asset)
            {
                _placement = new PlacementContext(definition, point);
                if (definition.IsAnchor == null)
                {
                    return;
                }

                foreach (ZNetView view in asset.GetComponentsInChildren<ZNetView>(true))
                {
                    if (!definition.IsAnchor(view.gameObject))
                    {
                        continue;
                    }

                    view.transform.localPosition = Vector3.zero;
                    view.transform.localRotation = Quaternion.identity;
                    view.transform.localScale = Vector3.one;
                    definition.PrepareAsset?.Invoke(view.gameObject);
                }
            }

            [HarmonyFinalizer]
            private static Exception Finalizer(Exception __exception, PlacementContext __state)
            {
                _placement = __state;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(ZNetView), "Awake")]
        private static class Anchor
        {
            [HarmonyPostfix]
            private static void Postfix(ZNetView __instance)
            {
                PlacementContext context = _placement;
                if (context != null && context.Definition.Config.ProtectPieces)
                    PieceProtection.Mark(__instance.GetZDO(), true);
                if (context == null || context.Definition.IsAnchor == null ||
                    !context.Definition.IsAnchor(__instance.gameObject))
                {
                    return;
                }

                ZDO zdo = __instance.GetZDO();
                if (zdo == null || !zdo.IsOwner())
                {
                    return;
                }

                __instance.transform.position = context.Point;
                zdo.SetPosition(context.Point);
            }
        }

        private static readonly FieldInfo GeneratedZones = AccessTools.Field(typeof(ZoneSystem), "m_generatedZones");

        private static float Footprint(ZoneSystem.ZoneLocation location)
        {
            Definition definition = Find(location);
            float radius = Mathf.Max(location.m_exteriorRadius, location.m_interiorRadius);

            return definition == null
                ? radius
                : Mathf.Max(radius, definition.Config.ExteriorRadius, definition.PlatformRadius);
        }

        private static SelectionStats CreateStats(ZoneSystem system, ZoneSystem.ZoneLocation location, bool dense)
        {
            return new SelectionStats
            {
                System = system,
                Location = location,
                PreferDense = dense,
                LargestRadius = system.m_locations.Where(l => l != null).Select(Footprint).DefaultIfEmpty(Definition.MaximumPlacementRadius).Max(),
                Generated = (HashSet<Vector2s>)GeneratedZones.GetValue(system),
                Managed = system.GetLocationList().Where(l => Find(l.m_location) != null).ToArray()
            };
        }

        private static bool Conflicts(SelectionStats stats, Vector3 center, Definition definition)
        {
            float radius = Footprint(stats.Location);

            if (definition == null)
            {
                return stats.Managed.Any(existing =>
                    Inside(center, existing.m_position, radius + Footprint(existing.m_location)));
            }

            float reach = radius + stats.LargestRadius;
            Vector2s first = ZoneSystem.GetZone(center - new Vector3(reach, 0f, reach));
            Vector2s last = ZoneSystem.GetZone(center + new Vector3(reach, 0f, reach));

            for (int z = first.y; z <= last.y; z++)
            {
                for (int x = first.x; x <= last.x; x++)
                {
                    var zone = new Vector2s(x, z);

                    if (stats.System.m_locationInstances.TryGetValue(zone, out var existing) &&
                        existing.m_location != null &&
                        Inside(center, existing.m_position, radius + Footprint(existing.m_location)))
                    {
                        return true;
                    }

                    if (radius > definition.NativeRadius &&
     stats.Generated.Contains(zone) &&
     IntersectsZone(center, radius, zone))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IntersectsZone(Vector3 center, float radius, Vector2s zone)
        {
            Vector3 zoneCenter = ZoneSystem.GetZonePos(zone);
            float dx = Mathf.Max(0f, Mathf.Abs(center.x - zoneCenter.x) - NaturalTerrain.ZoneHalfWidth);
            float dz = Mathf.Max(0f, Mathf.Abs(center.z - zoneCenter.z) - NaturalTerrain.ZoneHalfWidth);

            return dx * dx + dz * dz < radius * radius;
        }

        private static SelectionStats _selection;

        private sealed class SelectionStats
        {
            internal ZoneSystem.ZoneLocation Location;
            internal ZoneSystem System;
            internal bool PreferDense;
            internal float LargestRadius;
            internal HashSet<Vector2s> Generated;
            internal ZoneSystem.LocationInstance[] Managed;
            internal int DenseRejected;
        }

        [HarmonyPatch(typeof(ZoneSystem), "GenerateLocationsTimeSliced",
            typeof(ZoneSystem.ZoneLocation),
            typeof(Stopwatch),
            typeof(ZPackage))]
        private static class Selection
        {
            private static bool _creatingFallback;

            [HarmonyPostfix]
            private static void Postfix(ZoneSystem __instance, ZoneSystem.ZoneLocation location,
                            Stopwatch timeSliceStopwatch, ZPackage iterationsPkg,
                            MethodBase __originalMethod, ref IEnumerator __result)
            {
                if (!_creatingFallback)
                {
                    __result = Scope(__instance, location, timeSliceStopwatch, iterationsPkg, __originalMethod, __result);
                }
            }

            private static int CountLocations(ZoneSystem system, ZoneSystem.ZoneLocation location) =>
                system.GetLocationList().Count(instance =>
                    instance.m_location != null &&
                    instance.m_location.m_prefabName == location.m_prefabName);

            private static IEnumerable RunSelection(IEnumerator source, SelectionStats stats)
            {
                while (true)
                {
                    bool next;
                    SelectionStats previous = _selection;
                    _selection = stats;

                    try
                    {
                        next = source.MoveNext();
                    }
                    finally
                    {
                        _selection = previous;
                    }

                    if (!next)
                    {
                        yield break;
                    }

                    yield return source.Current;
                }
            }

            private static IEnumerator Scope(ZoneSystem system, ZoneSystem.ZoneLocation location,
    Stopwatch stopwatch, ZPackage iterations, MethodBase method, IEnumerator source)
            {
                var stats = CreateStats(system, location, true);

                try
                {
                    foreach (var result in RunSelection(source, stats))
                    {
                        yield return result;
                    }
                }
                finally
                {
                    (source as IDisposable)?.Dispose();
                }

                if (Find(location) == null)
                {
                    yield break;
                }

                int count = CountLocations(system, location);
                if (count >= location.m_quantity || (location.m_unique && count > 0) || stats.DenseRejected == 0)
                {
                    yield break;
                }

                // Fall back to native generation without relaxing user settings.
                // Keep existing locations; generate only the missing quantity.
                iterations.SetPos(0);
                int firstPassIterations = iterations.ReadInt();
                var retryIterations = new ZPackage();
                IEnumerator retry;

                _creatingFallback = true;
                try
                {
                    retry = (IEnumerator)method.Invoke(system, new object[] { location, stopwatch, retryIterations });
                }
                finally
                {
                    _creatingFallback = false;
                }

                try
                {
                    var fallback = CreateStats(system, location, false);
                    foreach (var result in RunSelection(retry, fallback))
                    {
                        yield return result;
                    }
                }
                finally
                {
                    (retry as IDisposable)?.Dispose();
                }

                retryIterations.SetPos(0);
                iterations.SetPos(0);
                iterations.Write(firstPassIterations + retryIterations.ReadInt());
                iterations.SetPos(0);

                count = CountLocations(system, location);
                if (count < location.m_quantity)
                {
                    _log.LogWarning($"Could not find enough suitable locations for {location.m_prefabName} ({count}/{location.m_quantity}).");
                }
            }
        }

        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetTerrainDelta))]
        private static class Suitability
        {
            [HarmonyPostfix]
            private static void Postfix(WorldGenerator __instance, Vector3 center, float radius, ref float delta)
            {
                SelectionStats stats = _selection;

#pragma warning disable S1244 // Exact radius matching is intentional.
                if (stats == null || radius != stats.Location.m_exteriorRadius)
                {
                    return;
                }
#pragma warning restore S1244

                ZoneSystem.ZoneLocation location = stats.Location;
                Definition definition = Find(location);

                if (delta > location.m_maxTerrainDelta || delta < location.m_minTerrainDelta)
                {
                    return;
                }

                if (Conflicts(stats, center, definition))
                {
                    delta = float.PositiveInfinity;
                    return;
                }

                if (definition == null || !stats.PreferDense || definition.PlatformRadius <= 0f)
                {
                    return;
                }

                radius = definition.PlatformRadius + SuitabilityMargin;
                var terrain = new NaturalTerrain(__instance);

                if (!terrain.PlatformRange(center, radius,
                    out float minimum, out float maximum,
                    location.m_maxTerrainDelta, sampleEdge: true))
                {
                    stats.DenseRejected++;
                    delta = maximum - minimum;
                    return;
                }

                delta = Mathf.Max(delta, maximum - minimum);
            }
        }
    }
}
