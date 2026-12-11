using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace ValeriusLocationGenerator
{
    // Infinity Hammer terrain sections use X,Z,Y headers and relative height samples.
    internal sealed class BlueprintTerrain
    {
        internal Grid<float> Heights;
        internal Grid<Color> Paint;
        internal float Radius => Mathf.Max(Heights?.Radius ?? 0f, Paint?.Radius ?? 0f);
        internal float BaseOffset => Heights?.MeanHeight ?? 0f;

        internal static BlueprintTerrain Read(string path, bool heights = true, bool paint = true)
        {
            var result = new BlueprintTerrain();
            string section = null;
            var rows = new List<string>();

            void Finish()
            {
                if (section == null) return;
                int separator = section.IndexOf(':');
                string[] header = section.Substring(separator + 1).Split(';');
                if (header.Length != 3) throw new FormatException("Invalid blueprint terrain header.");
                string[] center = header[0].Split(',');
                if (center.Length != 3) throw new FormatException("Invalid blueprint terrain center.");
                Vector2 origin = new Vector2(Number(center[0]), Number(center[1]));
                Number(center[2]); // Height values are relative to the blueprint root, not the grid center.
                float yaw = Number(header[1]), spacing = Number(header[2]);
                if (spacing <= 0f || rows.Count == 0) throw new FormatException("Invalid blueprint terrain grid.");
                if (section.StartsWith("#TerrainHeight:", StringComparison.OrdinalIgnoreCase))
                {
                    if (result.Heights != null) throw new FormatException("Duplicate terrain height section.");
                    result.Heights = new Grid<float>(origin, yaw, spacing, rows, Number, Mathf.Lerp, value => value);
                }
                else
                {
                    if (result.Paint != null) throw new FormatException("Duplicate terrain paint section.");
                    result.Paint = new Grid<Color>(origin, yaw, spacing, rows, ReadColor, Color.Lerp, null);
                }
                rows.Clear();
                section = null;
            }

            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (line.StartsWith("#", StringComparison.Ordinal))
                {
                    Finish();
                    if ((heights && line.StartsWith("#TerrainHeight:", StringComparison.OrdinalIgnoreCase)) ||
                        (paint && line.StartsWith("#TerrainPaint:", StringComparison.OrdinalIgnoreCase))) section = line;
                }
                else if (section != null && line.Length > 0) rows.Add(line);
            }
            Finish();
            return result.Heights == null && result.Paint == null ? null : result;
        }

        private static float Number(string value)
        {
            float number = float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (float.IsNaN(number) || float.IsInfinity(number)) throw new FormatException("Non-finite blueprint terrain value.");
            return number;
        }

        private static Color ReadColor(string value)
        {
            string[] parts = value.Split(':');
            if (parts.Length != 4) throw new FormatException("Invalid blueprint terrain paint value.");
            return new Color(Number(parts[0]), Number(parts[1]), Number(parts[2]), Number(parts[3]));
        }

        internal sealed class Grid<T> where T : struct
        {
            private readonly T?[,] _values;
            private readonly Vector2 _first;
            private readonly float _yaw, _spacing;
            private readonly Func<T, T, float, T> _lerp;
            internal readonly float Radius, MeanHeight;

            internal Grid(Vector2 center, float yaw, float spacing, List<string> rows,
                Func<string, T> parse, Func<T, T, float, T> lerp, Func<T, float> height)
            {
                int width = rows[0].Split(';').Length;
                int depth = rows.Count;
                if ((long)width * depth > 1048576) throw new FormatException("Blueprint terrain grid is too large.");
                _values = new T?[width, depth];
                _first = center - new Vector2((width - 1) * spacing, (depth - 1) * spacing) * .5f;
                _yaw = yaw;
                _spacing = spacing;
                _lerp = lerp;
                double total = 0;
                int count = 0;
                for (int z = 0; z < depth; z++)
                {
                    string[] row = rows[z].Split(';');
                    if (row.Length != width) throw new FormatException("Inconsistent blueprint terrain row width.");
                    for (int x = 0; x < width; x++)
                    {
                        if (string.IsNullOrWhiteSpace(row[x])) continue;
                        T value = parse(row[x]);
                        _values[x, z] = value;
                        Radius = Mathf.Max(Radius, (_first + new Vector2(x * spacing, z * spacing)).magnitude);
                        if (height != null) total += height(value);
                        count++;
                    }
                }
                if (count == 0) throw new FormatException("Blueprint terrain section is empty.");
                MeanHeight = (float)(total / count);
                Radius += spacing;
            }

            internal Quaternion ToGrid(float placementYaw) => Quaternion.Euler(0f, _yaw - placementYaw, 0f);

            internal bool SampleNearest(Vector3 relative, Quaternion toGrid, out T value)
            {
                Vector3 point = toGrid * relative;
                int x = Mathf.FloorToInt((point.x - _first.x) / _spacing + .5f);
                int z = Mathf.FloorToInt((point.z - _first.y) / _spacing + .5f);
                if (x >= 0 && x < _values.GetLength(0) && z >= 0 && z < _values.GetLength(1) &&
                    _values[x, z].HasValue)
                {
                    value = _values[x, z].Value;
                    return true;
                }
                value = default;
                return false;
            }

            internal void Bounds(float placementYaw, out Vector3 min, out Vector3 max)
            {
                Quaternion rotation = Quaternion.Inverse(ToGrid(placementYaw));
                float x0 = _first.x - _spacing * .5f, z0 = _first.y - _spacing * .5f;
                float x1 = x0 + _values.GetLength(0) * _spacing;
                float z1 = z0 + _values.GetLength(1) * _spacing;
                min = max = rotation * new Vector3(x0, 0f, z0);
                foreach (Vector3 corner in new[] { new Vector3(x1, 0f, z0), new Vector3(x0, 0f, z1), new Vector3(x1, 0f, z1) })
                {
                    Vector3 point = rotation * corner;
                    min = Vector3.Min(min, point);
                    max = Vector3.Max(max, point);
                }
            }

            // Blend only available samples. Empty cells retain the independently generated base terrain.
            internal bool Sample(Vector3 relative, Quaternion toGrid, T fallback, out T value)
            {
                Vector3 point = toGrid * relative;
                float x = (point.x - _first.x) / _spacing, z = (point.z - _first.y) / _spacing;
                int ix = Mathf.FloorToInt(x), iz = Mathf.FloorToInt(z);
                float tx = x - ix, tz = z - iz;
                T sum = default;
                float coverage = 0f;
                void Add(int sx, int sz, float weight)
                {
                    if (weight <= 0f || sx < 0 || sz < 0 || sx >= _values.GetLength(0) || sz >= _values.GetLength(1)) return;
                    T? sample = _values[sx, sz];
                    if (!sample.HasValue) return;
                    sum = coverage == 0f ? sample.Value : _lerp(sum, sample.Value, weight / (coverage + weight));
                    coverage += weight;
                }
                Add(ix, iz, (1f - tx) * (1f - tz));
                Add(ix + 1, iz, tx * (1f - tz));
                Add(ix, iz + 1, (1f - tx) * tz);
                Add(ix + 1, iz + 1, tx * tz);
                value = coverage > 0f ? _lerp(fallback, sum, Mathf.Clamp01(coverage)) : fallback;
                return coverage > 0f;
            }
        }
    }
}
