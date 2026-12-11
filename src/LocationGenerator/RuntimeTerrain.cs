using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ValeriusLocationGenerator
{
    public static partial class Generator
    {
        // Use vanilla terrain compiler records so runtime edits are saved and synchronized normally.
        internal static bool ApplyBlueprintTerrain(BlueprintTerrain snapshot, Vector3 origin, Quaternion rotation)
        {
            if (snapshot == null) return true;
            if (ZoneSystem.instance == null || ZNet.instance == null) return false;
            if (!Finite(origin.x) || !Finite(origin.y) || !Finite(origin.z) || !Finite(rotation.eulerAngles.y))
                throw new ArgumentException("The blueprint position or rotation is invalid.");
            return RuntimeTerrain.Apply(snapshot.Heights, snapshot.Paint, origin, rotation.eulerAngles.y);
        }

        private static class RuntimeTerrain
        {
            private static readonly FieldInfo ModifiedHeight = AccessTools.Field(typeof(TerrainComp), "m_modifiedHeight");
            private static readonly FieldInfo LevelDelta = AccessTools.Field(typeof(TerrainComp), "m_levelDelta");
            private static readonly FieldInfo SmoothDelta = AccessTools.Field(typeof(TerrainComp), "m_smoothDelta");
            private static readonly FieldInfo ModifiedPaint = AccessTools.Field(typeof(TerrainComp), "m_modifiedPaint");
            private static readonly FieldInfo PaintMask = AccessTools.Field(typeof(TerrainComp), "m_paintMask");
            private static readonly FieldInfo SnowSettled = AccessTools.Field(typeof(TerrainComp), "m_snowSettled");
            private static readonly FieldInfo Operations = AccessTools.Field(typeof(TerrainComp), "m_operations");
            private static readonly FieldInfo LastOpPoint = AccessTools.Field(typeof(TerrainComp), "m_lastOpPoint");
            private static readonly FieldInfo LastOpRadius = AccessTools.Field(typeof(TerrainComp), "m_lastOpRadius");
            private static readonly MethodInfo Load = AccessTools.Method(typeof(TerrainComp), "CheckLoad");
            private static readonly MethodInfo Save = AccessTools.Method(typeof(TerrainComp), "Save", new[] { typeof(bool) });

            private sealed class Patch
            {
                internal Heightmap Map;
                internal TerrainComp Compiler;
                internal readonly Dictionary<int, float> Heights = new();
                internal readonly Dictionary<int, Color> Colors = new();
                internal bool[] HeightFlags, PaintFlags, Snow;
                internal float[] Levels, Smooth;
                internal Color[] Mask;
            }

            internal static bool Apply(BlueprintTerrain.Grid<float> heights, BlueprintTerrain.Grid<Color> paint,
                Vector3 origin, float yaw)
            {
                if (Load == null || Save == null || Operations == null || LastOpPoint == null || LastOpRadius == null ||
                    (heights != null && (ModifiedHeight == null || LevelDelta == null || SmoothDelta == null)) ||
                    (paint != null && (ModifiedPaint == null || PaintMask == null || SnowSettled == null)))
                    throw new InvalidOperationException("This Valheim version does not support the required terrain editing methods.");

                Vector3 min = Vector3.zero, max = Vector3.zero;
                if (heights != null) heights.Bounds(yaw, out min, out max);
                if (paint != null)
                {
                    paint.Bounds(yaw, out Vector3 paintMin, out Vector3 paintMax);
                    min = heights == null ? paintMin : Vector3.Min(min, paintMin);
                    max = heights == null ? paintMax : Vector3.Max(max, paintMax);
                }
                // Shared border vertices and paint cells extend into the neighboring zone.
                Vector3 padding = new Vector3(1f, 0f, 1f);
                Vector2s first = ZoneSystem.GetZone(origin + min - padding);
                Vector2s last = ZoneSystem.GetZone(origin + max + padding);
                Quaternion heightGrid = heights?.ToGrid(yaw) ?? Quaternion.identity;
                Quaternion paintGrid = paint?.ToGrid(yaw) ?? Quaternion.identity;
                var patches = new List<Patch>();
                for (int z = first.y; z <= last.y; z++)
                    for (int x = first.x; x <= last.x; x++)
                    {
                        var zone = new Vector2s(x, z);
                        if (!ZoneSystem.instance.IsZoneLoaded(zone)) return false;
                        Heightmap map = Heightmap.FindHeightmap(ZoneSystem.GetZonePos(zone));
                        if (map == null || map.IsDistantLod || map.GetPaintMask() == null) return false;
                        var patch = new Patch { Map = map };
                        int pitch = map.m_width + 1;
                        Vector3 center = map.transform.position;
                        float half = map.m_width * map.m_scale * .5f;
                        for (int row = 0; row < pitch; row++)
                            for (int col = 0; col < pitch; col++)
                            {
                                int index = row * pitch + col;
                                if (heights != null)
                                {
                                    Vector3 relative = center + new Vector3(col * map.m_scale - half, 0f, row * map.m_scale - half) - origin;
                                    if (heights.SampleNearest(relative, heightGrid, out float nearest) &&
                                        heights.Sample(relative, heightGrid, nearest, out float height))
                                        patch.Heights.Add(index, origin.y + height - center.y);
                                }
                                if (paint != null && paint.SampleNearest(map.VertexMaskToWorld(col, row) - origin, paintGrid, out Color color))
                                    patch.Colors.Add(index, color);
                            }
                        if (patch.Heights.Count > 0 || patch.Colors.Count > 0) patches.Add(patch);
                    }

                // Check every affected compiler before changing any data. Do not take another peer's ownership.
                foreach (Patch patch in patches)
                {
                    patch.Compiler = patch.Map.GetAndCreateTerrainCompiler();
                    if (patch.Compiler == null) return false;
                    ZNetView view = patch.Compiler.GetComponent<ZNetView>();
                    if (view == null || !view.IsValid()) return false;
                    if (!view.HasOwner()) view.ClaimOwnership();
                    if (!patch.Compiler.IsOwner()) return false;
                    Load.Invoke(patch.Compiler, null);
                    int pitch = patch.Map.m_width + 1;
                    int length = pitch * pitch;
                    if (patch.Heights.Count > 0)
                    {
                        patch.HeightFlags = GetArray<bool>(ModifiedHeight, patch.Compiler, length);
                        patch.Levels = GetArray<float>(LevelDelta, patch.Compiler, length);
                        patch.Smooth = GetArray<float>(SmoothDelta, patch.Compiler, length);
                        // Refresh pending edits before computing the delta, just as native leveling uses current heights.
                        patch.Map.Poke();
                    }
                    if (patch.Colors.Count > 0)
                    {
                        patch.PaintFlags = GetArray<bool>(ModifiedPaint, patch.Compiler, length);
                        patch.Mask = GetArray<Color>(PaintMask, patch.Compiler, length);
                        patch.Snow = GetArray<bool>(SnowSettled, patch.Compiler, length);
                    }
                }
                foreach (Patch patch in patches)
                {
                    int pitch = patch.Map.m_width + 1;
                    foreach (var height in patch.Heights)
                    {
                        int index = height.Key;
                        float current = patch.Map.GetHeight(index % pitch, index / pitch);
                        // Same delta calculation and +/-8m level limit as TerrainComp.LevelTerrain.
                        patch.Levels[index] = Mathf.Clamp(patch.Levels[index] + patch.Smooth[index] + height.Value - current, -8f, 8f);
                        patch.Smooth[index] = 0f;
                        patch.HeightFlags[index] = true;
                    }
                    foreach (var color in patch.Colors)
                    {
                        patch.PaintFlags[color.Key] = true;
                        patch.Mask[color.Key] = color.Value;
                        patch.Snow[color.Key] = false;
                    }
                    Vector3 center = patch.Map.transform.position;
                    float radius = patch.Map.m_width * patch.Map.m_scale * .5f;
                    Operations.SetValue(patch.Compiler, (int)Operations.GetValue(patch.Compiler) + 1);
                    LastOpPoint.SetValue(patch.Compiler, center);
                    LastOpRadius.SetValue(patch.Compiler, radius);
                    // Full serialization preserves both channels and bypasses the paint-only hash shortcut.
                    Save.Invoke(patch.Compiler, new object[] { false });
                    patch.Map.Poke(1, patch.Heights.Count == 0);
                    if (ClutterSystem.instance != null)
                        ClutterSystem.instance.ResetGrass(center, radius);
                }
                return true;
            }

            private static T[] GetArray<T>(FieldInfo field, TerrainComp compiler, int length)
            {
                if (field.GetValue(compiler) is T[] array && array.Length == length) return array;
                throw new InvalidOperationException("Saved terrain data does not match the loaded terrain grid.");
            }
        }
    }
}
