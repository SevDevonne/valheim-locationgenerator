using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using System.Linq;

namespace ValeriusLocationGenerator
{
    public static partial class Generator
    {

        private static bool _placingVegetation;

        [HarmonyPatch(typeof(ZoneSystem), "PlaceVegetation")]
        private static class VegetationScope
        {
            [HarmonyPrefix]
            private static void Prefix(out bool __state)
            {
                __state = _placingVegetation;
                _placingVegetation = true;
            }

            [HarmonyFinalizer]
            private static Exception Finalizer(Exception __exception, bool __state)
            {
                _placingVegetation = __state;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(ZoneSystem), "InsideClearArea")]
        private static class VegetationCheck
        {
            [HarmonyPostfix]
            private static void Postfix(Vector3 point, ref bool __result)
            {
                if (__result || !_placingVegetation)
                {
                    return;
                }

                __result = Sites.Any(site => Inside(point, site.Center, site.VegetationRadius));
            }
        }
        private static bool _placingClutter;

        [HarmonyPatch(typeof(ClutterSystem), "GenerateVegPatch")]
        private static class ClutterScope
        {
            [HarmonyPrefix]
            private static void Prefix(out bool __state)
            {
                __state = _placingClutter;
                _placingClutter = true;
            }

            [HarmonyFinalizer]
            private static Exception Finalizer(Exception __exception, bool __state)
            {
                _placingClutter = __state;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(ClutterSystem), nameof(ClutterSystem.GetGroundInfo))]
        private static class ClutterCheck
        {
            [HarmonyPostfix]
            private static void Postfix(Vector3 p, ref bool __result)
            {
                if (!__result || !_placingClutter) return;
                foreach (Site site in Sites)
                {
                    if (site.ClutterRadius > 0f && Inside(p, site.Center, site.ClutterRadius))
                    {
                        __result = false;
                        return;
                    }
                }
            }
        }

        // The base paint mask is rebuilt by Heightmap.Generate. Suppress paint from
        // world-generation modifiers whose origins fall in our vegetation clearance.
        [HarmonyPatch(typeof(Heightmap), "ApplyModifier")]
        private static class ClearedTerrainPaint
        {
            [HarmonyPrefix]
            private static void Prefix(TerrainModifier modifier, out bool __state)
            {
                __state = modifier.m_paintCleared && !modifier.m_playerModifiction &&
                    Sites.Any(site => Inside(modifier.transform.position, site.Center, site.VegetationRadius));
                if (__state)
                    modifier.m_paintCleared = false;
            }

            [HarmonyFinalizer]
            private static Exception Finalizer(TerrainModifier modifier, bool __state, Exception __exception)
            {
                if (__state)
                    modifier.m_paintCleared = true;
                return __exception;
            }
        }

        internal static bool TryGround(Vector3 point, out float height)
        {
            foreach (Heightmap map in Heightmap.GetAllHeightmaps())
            {

                if (map != null && !map.IsDistantLod && map.IsPointInside(point) && map.GetWorldHeight(point, out height))
                {

                    return true;
                }
            }

            height = 0f;
            return false;
        }

        // Native modifiers are sorted with world-generation modifiers first. Apply
        // managed terrain after those modifiers, before player terrain captures its base heights.
        private sealed class TerrainPass
        {
            internal Heightmap Map;
            internal TerrainModifier LastWorldModifier;
        }

        private static TerrainPass _terrainPass;

        [HarmonyPatch(typeof(Heightmap), "ApplyModifiers")]
        private static class PersistentBlend
        {
            [HarmonyPrefix]
            private static void Prefix(Heightmap __instance, out TerrainPass __state)
            {
                __state = _terrainPass;
                _terrainPass = null;
                if (!Sites.Any(site => (site.Smooth || site.HasSnapshot) && Intersects(__instance, site))) return;

                TerrainModifier last = null;
                foreach (TerrainModifier modifier in TerrainModifier.GetAllInstances())
                {
                    if (modifier.enabled && !modifier.m_playerModifiction && __instance.TerrainVSModifier(modifier))
                        last = modifier;
                }

                if (last == null)
                    ApplyManagedTerrain(__instance);
                else
                    _terrainPass = new TerrainPass { Map = __instance, LastWorldModifier = last };
            }

            [HarmonyFinalizer]
            private static Exception Finalizer(TerrainPass __state, Exception __exception)
            {
                _terrainPass = __state;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(Heightmap), "ApplyModifier")]
        private static class WorldTerrainBoundary
        {
            [HarmonyPostfix]
            [HarmonyPriority(Priority.Last)]
            private static void Postfix(Heightmap __instance, TerrainModifier modifier)
            {
                if (_terrainPass == null || _terrainPass.Map != __instance || _terrainPass.LastWorldModifier != modifier) return;
                _terrainPass = null;
                ApplyManagedTerrain(__instance);
            }
        }

        private static void ApplyManagedTerrain(Heightmap map)
        {
            foreach (Site site in Sites)
            {
                if ((!site.Smooth && !site.HasSnapshot) || !Intersects(map, site)) continue;
                if (site.Smooth)
                    Apply(map, site.Center + Vector3.up * site.BaseOffset, site.PlatformRadius, site.BlendProfile);
                if (site.HasSnapshot && site.Yaw.HasValue && Definitions.TryGetValue(site.Name, out Definition definition))
                    ApplySnapshot(map, site, definition.TerrainSnapshot);
            }
        }

        private static void ApplySnapshot(Heightmap map, Site site, BlueprintTerrain snapshot)
        {
            if (snapshot == null) return;
            Vector3 origin = map.transform.position;
            float half = map.m_width * map.m_scale * .5f;
            Vector3 corner = origin - new Vector3(half, 0f, half);
            if (snapshot.Heights != null)
            {
                Quaternion toGrid = snapshot.Heights.ToGrid(site.Yaw.Value);
                float root = site.Center.y - origin.y;
                for (int z = 0; z <= map.m_width; z++)
                    for (int x = 0; x <= map.m_width; x++)
                    {
                        Vector3 relative = corner + new Vector3(x * map.m_scale, 0f, z * map.m_scale) - site.Center;
                        if (snapshot.Heights.Sample(relative, toGrid, map.GetHeight(x, z) - root, out float height))
                            map.SetHeight(x, z, root + height);
                    }
            }
            if (snapshot.Paint != null)
            {
                Quaternion toGrid = snapshot.Paint.ToGrid(site.Yaw.Value);
                Texture2D mask = map.GetPaintMask();
                int width = mask.width, height = mask.height;
                for (int z = 0; z < height; z++)
                    for (int x = 0; x < width; x++)
                    {
                        Vector3 relative = map.VertexMaskToWorld(x, z) - site.Center;
                        Color natural = map.GetPaintMask(x, z);
                        if (snapshot.Paint.Sample(relative, toGrid, natural, out Color paint))
                            mask.SetPixel(x, z, paint);
                    }
                mask.Apply();
            }
        }

        private static void Apply(Heightmap map, Vector3 center, float inner, BlendProfile profile)
        {
            Vector3 origin = map.transform.position;
            float outer = inner + (profile?.Maximum ?? 0f);
            float scale = map.m_scale;
            int width = map.m_width;
            float half = width * scale * 0.5f;
            float startX = origin.x - half;
            float startZ = origin.z - half;
            float target = center.y - origin.y;
            int minX = Mathf.Max(0, Mathf.CeilToInt((center.x - outer - startX) / scale));
            int maxX = Mathf.Min(width, Mathf.FloorToInt((center.x + outer - startX) / scale));
            int minZ = Mathf.Max(0, Mathf.CeilToInt((center.z - outer - startZ) / scale));
            int maxZ = Mathf.Min(width, Mathf.FloorToInt((center.z + outer - startZ) / scale));

            for (int z = minZ; z <= maxZ; z++)
            {
                float dz = startZ + z * scale - center.z;
                for (int x = minX; x <= maxX; x++)
                {
                    float dx = startX + x * scale - center.x;
                    float distance = Mathf.Sqrt(dx * dx + dz * dz);
                    if (distance > outer)
                    {
                        continue;
                    }

                    if (distance <= inner)
                    {
                        map.SetHeight(x, z, target);
                        continue;
                    }

                    if (profile == null)
                    {
                        continue;
                    }

                    float blendWidth = profile.Width(dx, dz);
                    if (distance >= inner + blendWidth)
                    {
                        continue;
                    }

                    float blend = BlendProfile.Weight((distance - inner) / blendWidth);
                    float height = Mathf.Lerp(target, map.GetHeight(x, z), blend);
                    map.SetHeight(x, z, height);
                }
            }
        }
    }

    // Estimate natural terrain height in unloaded zones, including biome transitions.
    internal sealed class NaturalTerrain
    {
        internal const float ZoneWidth = 64f;
        internal const float ZoneHalfWidth = ZoneWidth / 2f;
        private const float SampleSpacing = 2f;
        private const int MinimumEdgeSamples = 8;
        private readonly WorldGenerator _world;
        private readonly Dictionary<Vector2s, Heightmap.Biome[]> _corners = new();

        internal NaturalTerrain(WorldGenerator world)
        {
            _world = world;
        }

        internal float Sample(float x, float z)
        {
            Vector2s zone = ZoneSystem.GetZone(new Vector3(x, 0f, z));
            Vector3 center = ZoneSystem.GetZonePos(zone);
            float left = center.x - ZoneHalfWidth;
            float bottom = center.z - ZoneHalfWidth;

            if (!_corners.TryGetValue(zone, out var corners))
            {
                corners = new[]
                {
            _world.GetBiome(left, bottom),
            _world.GetBiome(left + ZoneWidth, bottom),
            _world.GetBiome(left, bottom + ZoneWidth),
            _world.GetBiome(left + ZoneWidth, bottom + ZoneWidth)
        };
                _corners.Add(zone, corners);
            }

            float sw = _world.GetBiomeHeight(corners[0], x, z, out _);
            if (corners[0] == corners[1] && corners[0] == corners[2] && corners[0] == corners[3])
            {
                return sw;
            }

            float tx = Mathf.SmoothStep(0f, 1f, (x - left) / ZoneWidth);
            float tz = Mathf.SmoothStep(0f, 1f, (z - bottom) / ZoneWidth);
            float se = _world.GetBiomeHeight(corners[1], x, z, out _);
            float nw = _world.GetBiomeHeight(corners[2], x, z, out _);
            float ne = _world.GetBiomeHeight(corners[3], x, z, out _);

            return Mathf.Lerp(Mathf.Lerp(sw, se, tx), Mathf.Lerp(nw, ne, tx), tz);
        }

        internal bool PlatformRange(Vector3 center, float radius,
    out float minimum, out float maximum,
    float limit = float.PositiveInfinity, bool sampleEdge = false)
        {
            float low = Sample(center.x, center.z);
            float high = low;

            bool Accept(float x, float z)
            {
                float height = Sample(x, z);
                low = Mathf.Min(low, height);
                high = Mathf.Max(high, height);
                return high - low <= limit;
            }

            minimum = low;
            maximum = high;

            if (sampleEdge)
            {
                int edges = Mathf.Max(MinimumEdgeSamples,
                    Mathf.CeilToInt(2f * Mathf.PI * radius / SampleSpacing));

                for (int i = 0; i < edges; i++)
                {
                    float angle = i * 2f * Mathf.PI / edges;
                    if (!Accept(center.x + radius * Mathf.Cos(angle),
                                center.z + radius * Mathf.Sin(angle)))
                    {
                        minimum = low;
                        maximum = high;
                        return false;
                    }
                }
            }

            int steps = Mathf.Max(1, Mathf.CeilToInt(radius / SampleSpacing));
            float step = radius / steps;

            for (int z = -steps; z <= steps; z++)
            {
                for (int x = -steps; x <= steps; x++)
                {
                    if (x == 0 && z == 0)
                    {
                        continue;
                    }

                    float dx = x * step;
                    float dz = z * step;

                    if (dx * dx + dz * dz > radius * radius)
                    {
                        continue;
                    }

                    if (!Accept(center.x + dx, center.z + dz))
                    {
                        minimum = low;
                        maximum = high;
                        return false;
                    }
                }
            }

            minimum = low;
            maximum = high;
            return true;
        }
    }

    internal sealed class BlendProfile
    {
        internal const int MinimumDirections = 64;
        internal const int MaximumDirections = 256;

        private const float DirectionSpacing = 6f;
        private const float SampleSpacing = 2f;
        private const int SmoothingPasses = 4;
        private const float RoundingTolerance = 0.0001f;
        private const float WidthTolerance = 0.001f;
        private const float SlopeTolerance = 0.01f;
        private const float MinimumStepLimit = 2f;
        private readonly float[] _widths;
        internal readonly float Maximum;

        internal BlendProfile(float[] widths)
        {
            _widths = widths;
            foreach (float width in widths)
            {
                Maximum = Mathf.Max(Maximum, width);
            }
        }

        public float[] GetWidths() => (float[])_widths.Clone();

        internal float Width(float dx, float dz)
        {
            float angle = Mathf.Atan2(dz, dx);
            if (angle < 0f)
            {
                angle += 2f * Mathf.PI;
            }

            float index = angle * _widths.Length / (2f * Mathf.PI);
            int first = Mathf.FloorToInt(index);
            return Mathf.Lerp(_widths[first % _widths.Length], _widths[(first + 1) % _widths.Length], index - first);
        }

        internal static float Weight(float t)
        {
            t = Mathf.Clamp01(t);
            return t * t * (3f - 2f * t);
        }

        internal static BlendProfile Calculate(Vector3 center, float radius, float gradient, float maximum, NaturalTerrain terrain)
        {
            int directions = Mathf.Clamp(
                Mathf.CeilToInt(2f * Mathf.PI * radius / DirectionSpacing),
                MinimumDirections, MaximumDirections);

            int steps = Mathf.Max(1, Mathf.CeilToInt(maximum / SampleSpacing));
            float spacing = maximum / steps;
            float[] widths = new float[directions];
            float[][] heights = new float[directions][];

            for (int i = 0; i < directions; i++)
            {
                float angle = i * 2f * Mathf.PI / directions;
                float dx = Mathf.Cos(angle), dz = Mathf.Sin(angle);
                float[] ray = heights[i] = new float[steps + 1];

                for (int j = 0; j <= steps; j++)
                {
                    float distance = radius + j * spacing;
                    ray[j] = terrain.Sample(center.x + dx * distance, center.z + dz * distance);
                }

                widths[i] = FindWidth(ray, center.y, gradient, spacing, 1) * spacing;
            }

            // Never shorten a direction below the width found by its slope check.
            // Recheck wider rays because they may cross new hills.
            for (int pass = 0; pass < SmoothingPasses; pass++)
            {
                widths = SmoothWidths(widths, radius, maximum);
                bool changed = false;

                for (int i = 0; i < directions; i++)
                {
                    int start = Mathf.Clamp(
                        Mathf.CeilToInt(widths[i] / spacing - RoundingTolerance), 1, steps);

                    int next = FindWidth(heights[i], center.y, gradient, spacing, start);
                    float width = Mathf.Min(maximum, next * spacing);

                    if (width > widths[i] + WidthTolerance)
                    {
                        widths[i] = width;
                        changed = true;
                    }
                }

                if (!changed)
                {
                    break;
                }
            }

            widths = SmoothWidths(widths, radius, maximum);
            return new BlendProfile(widths);
        }

        private static int FindWidth(float[] ray, float target, float gradient, float spacing, int start)
        {
            for (int step = start; step < ray.Length; step++)
            {

                if (Accept(ray, target, gradient, spacing, step * spacing))
                {

                    return step;
                }
            }

            return ray.Length - 1;
        }

        private static bool Accept(float[] ray, float target, float gradient, float spacing, float width)
        {
            float previous = target;
            int last = Mathf.Min(ray.Length - 1, Mathf.CeilToInt(width / spacing));
            for (int i = 1; i <= last; i++)
            {
                float height = Mathf.Lerp(target, ray[i], Weight(i * spacing / width));
                float naturalSlope = Mathf.Abs(ray[i] - ray[i - 1]) / spacing;
                float slope = Mathf.Abs(height - previous) / spacing;
                // Preserve natural cliffs without exceeding the target or existing slope.
                if (slope > Mathf.Max(gradient, naturalSlope) + SlopeTolerance)
                {

                    return false;
                }

                previous = height;
            }
            return true;
        }

        private static float[] SmoothWidths(float[] widths, float radius, float maximum)
        {
            int count = widths.Length;
            float[] envelope = new float[count];
            float stepLimit = Mathf.Max(MinimumStepLimit, radius * Mathf.PI / count);
            for (int i = 0; i < count; i++)
            {
                float width = widths[i];
                for (int j = 0; j < count; j++)
                {
                    int offset = Mathf.Abs(i - j);
                    offset = Mathf.Min(offset, count - offset);
                    width = Mathf.Max(width, widths[j] - offset * stepLimit);
                }
                envelope[i] = width;
            }
            float[] smoothed = new float[count];
            for (int i = 0; i < count; i++)
            {
                float average = (envelope[(i + count - 2) % count] + 2f * envelope[(i + count - 1) % count] +
                    3f * envelope[i] + 2f * envelope[(i + 1) % count] + envelope[(i + 2) % count]) / 9f;
                smoothed[i] = Mathf.Min(maximum, Mathf.Max(envelope[i], average));
            }
            return smoothed;
        }
    }
}
