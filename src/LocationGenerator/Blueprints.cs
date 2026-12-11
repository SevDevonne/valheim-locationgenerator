using System.Collections.Generic;
using System;
using UnityEngine;

namespace ValeriusLocationGenerator
{
    using global::System.Globalization;
    using global::System.IO;
    using global::System.Security.Cryptography;
    using global::System.Text;

    public static class Blueprints
    {
        private static readonly Dictionary<string, BlueprintSource> Sources = new Dictionary<string, BlueprintSource>(StringComparer.Ordinal);

        private sealed class BlueprintSource
        {
            internal byte[] Contents
            {
                get;
            }
            internal byte[] Hash
            {
                get;
            }

            internal BlueprintSource(string path)
            {
                Contents = File.ReadAllBytes(path);
                using (var sha = SHA256.Create())
                {
                    Hash = sha.ComputeHash(Contents);
                }
            }
        }

        private static BlueprintSource Source(string path)
        {
            if (!Sources.TryGetValue(path, out BlueprintSource source))
            {
                source = new BlueprintSource(path);
                Sources.Add(path, source);
            }
            return source;
        }

        public static byte[] Hash(string path) => (byte[])Source(path).Hash.Clone();

        private static IEnumerable<string> Lines(string path)
        {
            using (var stream = new MemoryStream(Source(path).Contents, writable: false))
            using (var reader = new StreamReader(stream))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {

                    yield return line;
                }
            }
        }

        public static string Resolve(string directory, string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            if (!name.EndsWith(".blueprint", StringComparison.OrdinalIgnoreCase))
            {
                name += ".blueprint";
            }

            if (name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0 || name.Contains(".."))
            {
                return null;
            }

            string path = Path.Combine(directory, name);
            return File.Exists(path) ? path : null;
        }

        public sealed class BlueprintPiece
        {
            public string Prefab;
            public Vector3 Position;
            public Quaternion Rotation;
            public Vector3 Scale;
            public string Record;
            public BlueprintData Data;
            internal string EncodedData;
        }

        public static Vector3 CenterFootprint(List<BlueprintPiece> pieces)
        {
            if (pieces.Count == 0)
            {

                return Vector3.zero;
            }

            Vector3 min = pieces[0].Position;
            Vector3 max = min;
            foreach (BlueprintPiece piece in pieces)
            {
                min = Vector3.Min(min, piece.Position);
                max = Vector3.Max(max, piece.Position);
            }
            Vector3 center = (min + max) * 0.5f;
            center.y = 0f;
            foreach (BlueprintPiece piece in pieces)
            {
                piece.Position -= center;
            }

            return center;
        }

        public static List<BlueprintPiece> Parse(string path) => Parse(path, false);

        internal static List<BlueprintPiece> Parse(string path, bool forLocation)
        {
            var result = new List<BlueprintPiece>();
            bool inPieces = false;
            int lineNumber = 0;
            using (var sha = SHA256.Create())
            {

                foreach (string raw in Lines(path))
                {
                    lineNumber++;
                    string line = raw.Trim();
                    if (line.StartsWith("#", StringComparison.Ordinal))
                    {
                        inPieces = line.Equals("#Pieces", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    if (!inPieces || line.Length == 0)
                    {
                        continue;
                    }

                    string[] parts = line.Split(';');
                    if (parts.Length < 10)
                    {
                        throw new System.FormatException(string.Format("piece record at line {0} has fewer than 10 fields", lineNumber));
                    }

                    string prefab = parts[0].Trim();
                    // Merchant replacement skips effects; location registration skips terrain components when constructing.
                    if (prefab.Equals("LocationProxy", StringComparison.OrdinalIgnoreCase) ||
                        (!forLocation && (prefab.StartsWith("terrain_", StringComparison.OrdinalIgnoreCase) ||
                        prefab.StartsWith("raise_", StringComparison.OrdinalIgnoreCase) ||
                        prefab.StartsWith("sfx_", StringComparison.OrdinalIgnoreCase) ||
                        prefab.StartsWith("vfx_", StringComparison.OrdinalIgnoreCase))))
                    {
                        continue;
                    }

                    float Read(int i) => float.Parse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture);
                    string encoded = parts.Length >= 14 ? parts[13] : null;
                    result.Add(new BlueprintPiece
                    {
                        Prefab = prefab,
                        Position = new Vector3(Read(2), Read(3), Read(4)),
                        Rotation = new Quaternion(Read(5), Read(6), Read(7), Read(8)),
                        Scale = parts.Length >= 13 && !string.IsNullOrEmpty(parts[10]) ? new Vector3(Read(10), Read(11), Read(12)) : Vector3.one,
                        Record = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(line))),
                        Data = BlueprintData.Read(encoded),
                        EncodedData = encoded
                    });
                }
            }

            return result;
        }
    }
}

namespace ValeriusLocationGenerator
{
    using global::System.IO;

    // Infinity Hammer stores typed ZDO values in its extended blueprint field.
    public sealed class BlueprintData
    {
        private readonly List<KeyValuePair<int, object>> _fields = new List<KeyValuePair<int, object>>();

        internal bool HasFields => _fields.Count > 0;

        internal static BlueprintData Read(string encoded)
        {
            var data = new BlueprintData();
            if (string.IsNullOrWhiteSpace(encoded))
            {
                return data;
            }

            using (var stream = new MemoryStream(Convert.FromBase64String(encoded)))
            using (var reader = new BinaryReader(stream))
            {
                int flags = reader.ReadInt32();
                if ((flags & ~0xDF) != 0)
                {

                    throw new System.FormatException(string.Format("Unsupported blueprint ZDO flags: {0}", flags));
                }

                void Group(int flag, Func<object> read)
                {
                    if ((flags & flag) == 0)
                    {
                        return;
                    }

                    int count = reader.ReadByte();
                    for (int i = 0; i < count; i++)
                    {
                        int hash = reader.ReadInt32();
                        data._fields.Add(new KeyValuePair<int, object>(hash, read()));
                    }
                }
                Group(1, () => reader.ReadSingle());
                Group(2, () => new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()));
                Group(4, () => new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()));
                Group(8, () => reader.ReadInt32());
                Group(64, () => reader.ReadInt64());
                Group(16, () => reader.ReadString());
                Group(128, () =>
                {
                    int length = reader.ReadInt32();
                    if (length < 0 || length > stream.Length - stream.Position)
                    {

                        throw new System.FormatException("Invalid blueprint byte array length");
                    }

                    return reader.ReadBytes(length);
                });
                if (stream.Position != stream.Length)
                {

                    throw new System.FormatException("Unexpected trailing blueprint ZDO data");
                }
            }
            return data;
        }

        internal void Apply(ZDO zdo)
        {
            foreach (var field in _fields)
            {
                int key = field.Key;
                switch (field.Value)
                {
                    case float f:
                        zdo.Set(key, f);
                        break;
                    case Vector3 v:
                        zdo.Set(key, v);
                        break;
                    case Quaternion q:
                        zdo.Set(key, q);
                        break;
                    case int i:
                        zdo.Set(key, i);
                        break;
                    case long l:
                        zdo.Set(key, l);
                        break;
                    case string s:
                        zdo.Set(key, s);
                        break;
                    case byte[] b:
                        zdo.Set(key, b);
                        break;
                }
            }
        }
    }
}

