using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Remold.Core.Bundles;

namespace Remold.Core.Search;

/// <summary>
/// The stored <see cref="GameSearchIndex"/>: one file per catalog version under the index cache root
/// (<see cref="LabPaths.GameSearchIndexFile"/>), which the cache reset sweeps with every other derived
/// index. The header names the catalog version and the identity of the game's file manifest it was built
/// from; a file whose header does not match the install, or that does not read whole, is not this
/// install's index and is built again. Only a complete index is ever written.
/// </summary>
public static class GameSearchIndexStore
{
    private const string Magic = "DRL-GAME-SEARCH";
    // Changes whenever the stored shape or what the walk records changes; a file of any other schema is
    // not read, and the next search builds the index again.
    private const int Schema = 2;

    /// <summary>What a stored index must match to be used: the manifest's full path, length and write
    /// time, the same guards the manifest snapshot reads.</summary>
    public static string ManifestIdentity(string bundleDir)
    {
        var path = GffManifest.PathIn(bundleDir);
        if (path is null) return "none";
        var info = new FileInfo(path);
        return string.Join("|", Path.GetFullPath(path).ToLowerInvariant(), info.Length, info.LastWriteTimeUtc.Ticks);
    }

    /// <summary>The stored index for this catalog version and manifest, or null when there is none that
    /// matches or reads whole.</summary>
    public static GameSearchIndex? TryLoad(string path, string catalogVersion, string manifestIdentity)
    {
        if (catalogVersion == GameInfo.UnknownVersion || !File.Exists(path)) return null;
        try
        {
            using var file = File.OpenRead(path);
            using var head = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
            if (head.ReadString() != Magic || head.ReadInt32() != Schema
                || head.ReadString() != catalogVersion || head.ReadString() != manifestIdentity
                || head.ReadString() != RosterBlacklist.PolicyStamp)
                return null;
            using var body = new BrotliStream(file, CompressionMode.Decompress);
            using var r = new BinaryReader(body, Encoding.UTF8);
            return Read(r, catalogVersion);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or EndOfStreamException
            or ArgumentOutOfRangeException or IndexOutOfRangeException or FormatException
            or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Write the index atomically: a unique temp file, then a move over the final name.</summary>
    public static void Save(string path, GameSearchIndex index, string manifestIdentity)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = File.Create(tmp))
            {
                using (var head = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true))
                {
                    head.Write(Magic);
                    head.Write(Schema);
                    head.Write(index.CatalogVersion);
                    head.Write(manifestIdentity);
                    head.Write(RosterBlacklist.PolicyStamp);
                }
                using var body = new BrotliStream(file, CompressionLevel.Optimal);
                using var w = new BinaryWriter(body, Encoding.UTF8);
                Write(w, index);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private static void Write(BinaryWriter w, GameSearchIndex index)
    {
        var strings = new Dictionary<string, int>(StringComparer.Ordinal);
        var table = new List<string>();
        int S(string s)
        {
            if (!strings.TryGetValue(s, out int i)) { strings[s] = i = table.Count; table.Add(s); }
            return i;
        }
        foreach (var b in index.Bundles) S(b);
        foreach (var a in index.Assets) S(a.Name);
        foreach (var m in index.Materials) S(m.Name);
        foreach (var m in index.Models) S(m.Name);
        foreach (var s in index.Slots) S(s.Name);

        // counts and indices are written 7-bit encoded, an index shifted by one so that -1 stays one byte
        w.Write7BitEncodedInt(table.Count);
        foreach (var s in table) w.Write(s);
        w.Write7BitEncodedInt(index.Bundles.Count);
        foreach (var b in index.Bundles) w.Write7BitEncodedInt(strings[b]);
        w.Write7BitEncodedInt(index.Assets.Count);
        foreach (var a in index.Assets)
        {
            w.Write((byte)a.Kind); w.Write7BitEncodedInt(strings[a.Name]); w.Write7BitEncodedInt(a.Bundle);
            w.Write7BitEncodedInt(a.File); w.Write(a.PathId); w.Write7BitEncodedInt(a.Width);
            w.Write7BitEncodedInt(a.Height); w.Write7BitEncodedInt(a.Format); w.Write7BitEncodedInt(a.Sheet + 1);
        }
        w.Write7BitEncodedInt(index.Materials.Count);
        foreach (var m in index.Materials)
        {
            w.Write7BitEncodedInt(strings[m.Name]); w.Write7BitEncodedInt(m.Bundle); w.Write7BitEncodedInt(m.File);
            w.Write(m.PathId);
            Ints(w, m.Textures);
        }
        w.Write7BitEncodedInt(index.Models.Count);
        foreach (var m in index.Models)
        {
            w.Write7BitEncodedInt(strings[m.Name]); w.Write((byte)m.Kind); w.Write7BitEncodedInt(m.Bundle);
            w.Write(m.RootPathId);
        }
        w.Write7BitEncodedInt(index.Slots.Count);
        foreach (var s in index.Slots)
        {
            w.Write7BitEncodedInt(s.Model); w.Write7BitEncodedInt(strings[s.Name]);
            w.Write(s.Skinned); w.Write7BitEncodedInt(s.Mesh);
            Ints(w, s.Materials);
        }
    }

    private static void Ints(BinaryWriter w, int[] values)
    {
        w.Write7BitEncodedInt(values.Length);
        foreach (int v in values) w.Write7BitEncodedInt(v + 1);
    }

    private static GameSearchIndex Read(BinaryReader r, string catalogVersion)
    {
        var table = new string[Count(r)];
        for (int i = 0; i < table.Length; i++) table[i] = r.ReadString();
        var bundles = new string[Count(r)];
        for (int i = 0; i < bundles.Length; i++) bundles[i] = table[r.Read7BitEncodedInt()];
        var assets = new FoundAsset[Count(r)];
        for (int i = 0; i < assets.Length; i++)
            assets[i] = new FoundAsset((FoundAssetKind)r.ReadByte(), table[r.Read7BitEncodedInt()],
                r.Read7BitEncodedInt(), r.Read7BitEncodedInt(), r.ReadInt64(), r.Read7BitEncodedInt(),
                r.Read7BitEncodedInt(), r.Read7BitEncodedInt(), r.Read7BitEncodedInt() - 1);
        var materials = new FoundMaterial[Count(r)];
        for (int i = 0; i < materials.Length; i++)
            materials[i] = new FoundMaterial(table[r.Read7BitEncodedInt()], r.Read7BitEncodedInt(),
                r.Read7BitEncodedInt(), r.ReadInt64(), ReadInts(r));
        var models = new FoundModel[Count(r)];
        for (int i = 0; i < models.Length; i++)
            models[i] = new FoundModel(table[r.Read7BitEncodedInt()], (FoundModelKind)r.ReadByte(),
                r.Read7BitEncodedInt(), r.ReadInt64());
        var slots = new FoundSlot[Count(r)];
        for (int i = 0; i < slots.Length; i++)
        {
            int model = r.Read7BitEncodedInt();
            string name = table[r.Read7BitEncodedInt()];
            bool skinned = r.ReadBoolean();
            slots[i] = new FoundSlot(model, name, skinned, r.Read7BitEncodedInt(), ReadInts(r));
        }
        if (r.BaseStream.ReadByte() >= 0) throw new InvalidDataException("the stored search index has trailing data");
        return new GameSearchIndex(catalogVersion, bundles, assets, materials, models, slots);
    }

    private static int Count(BinaryReader r)
    {
        int n = r.Read7BitEncodedInt();
        if (n < 0) throw new InvalidDataException("the stored search index has a negative count");
        return n;
    }

    private static int[] ReadInts(BinaryReader r)
    {
        var values = new int[Count(r)];
        for (int i = 0; i < values.Length; i++) values[i] = r.Read7BitEncodedInt() - 1;
        return values;
    }
}
