using System;
using System.Collections.Generic;
using System.Linq;
using Remold.Core.Bundles;
using Remold.Core.Model;

namespace Remold.Core.Workbench;

/// <summary>The two items that are not a prefab: a scene, whose parts are the distinct meshes its renderers
/// draw, and a single mesh, an item of one part. Both are read into the same <see cref="SubjectModel"/> every
/// other item is, so every page and the build take their parts as they take an enemy's.</summary>
public static partial class SubjectModelBuilder
{
    /// <summary>A scene read whole. Its renderers are read off every serialized file the scene bundle files
    /// the scene under; each reference to another object is followed by its exact identity, into another file
    /// of the same bundle or into one of the route's other bundles, whose serialized files are found by name.
    /// One part per mesh object, however many renderers draw it, carrying the materials its first renderer
    /// draws it with; where its renderers draw it with different materials the part is marked
    /// (<see cref="SubjectPart.AmbiguousMaterials"/>). A part is static only where every renderer drawing its
    /// mesh is a plain one. A part is named after its mesh; two meshes of one name are told apart by their
    /// vertex counts, then by the material their first renderer draws first, and only where even those agree
    /// by their order. A reference that cannot be followed is said in <see cref="SubjectModel.Problems"/>.</summary>
    private static SubjectModel BuildScene(Func<string, byte[]?> tryDeobfuscate, Outfit outfit, string character)
    {
        var route = outfit.Route!;
        string sceneName = route.RootName;
        var problems = new List<string>();
        SubjectModel Empty(string why)
        {
            problems.Insert(0, why);
            return new SubjectModel(character, outfit.Stem, SubjectSource.Prefab, Array.Empty<SubjectPart>(),
                Skeleton: null, problems, PartsPoolAlone: outfit.PartsPoolAlone);
        }
        // the roster test, on the scene's own name, before anything is read
        if (RosterBlacklist.IsBlacklisted(outfit.Stem) || RosterBlacklist.IsBlacklisted(sceneName))
            return Empty(NoReadableParts);

        var reader = new BundleReader();
        string own = route.Bundle!;
        byte[]? Read(string logical)
        {
            try { return tryDeobfuscate(logical); }
            catch (Exception e) when (e is not GameFileHeldException) { return null; }
        }
        var sceneBytes = Read(own);
        if (sceneBytes is null) return Empty(NoReadableParts);
        var renderers = reader.SceneRenderers(sceneBytes, sceneName);
        if (renderers.Count == 0) return Empty(NoReadableParts);

        // every serialized file the route reaches, by the name another file's references name it by
        var bundles = new List<string> { own };
        foreach (string extra in route.ExtraBundles)
            if (!bundles.Contains(extra, StringComparer.Ordinal)) bundles.Add(extra);
        var fileByName = new Dictionary<string, (string Bundle, int File)>(StringComparer.OrdinalIgnoreCase);
        void Files(string bundle, byte[] bytes)
        {
            var names = reader.SerializedFileNames(bytes);
            for (int f = 0; f < names.Count; f++) fileByName.TryAdd(names[f], (bundle, f));
        }
        Files(own, sceneBytes);
        var unread = new List<string>();
        foreach (string bundle in bundles.Skip(1))
        {
            if (Read(bundle) is { } bytes) Files(bundle, bytes);
            else unread.Add(bundle);
        }
        foreach (string bundle in unread)
            problems.Add($"The scene's bundle '{bundle}' couldn't be read. The parts it holds can't be read.");

        (string Bundle, int File, long PathId)? Follow(string bundle, BundleReader.ObjectPointer pointer)
        {
            if (pointer.FileName is null) return (bundle, pointer.File, pointer.PathId);
            if (IsBuiltin(pointer.FileName)) return null;
            return fileByName.TryGetValue(pointer.FileName, out var at) ? (at.Bundle, at.File, pointer.PathId) : null;
        }

        // the renderers by the mesh object each draws
        var byMesh = new Dictionary<(string Bundle, int File, long PathId), List<BundleReader.SceneRenderer>>();
        var unresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var renderer in renderers)
        {
            if (renderer.Mesh is not { } pointer) continue;
            if (pointer.FileName is { } name && IsBuiltin(name)) continue;
            if (Follow(own, pointer) is not { } mesh) { unresolved.Add(pointer.FileName ?? ""); continue; }
            if (!byMesh.TryGetValue(mesh, out var list)) byMesh[mesh] = list = new List<BundleReader.SceneRenderer>();
            list.Add(renderer);
        }
        foreach (string file in unresolved.OrderBy(f => f, StringComparer.Ordinal))
            problems.Add($"Some of the scene's meshes sit in '{file}', which isn't in this install. Those parts can't be read.");

        // each mesh's name, vertex count and skin, read bundle by bundle
        var heads = new Dictionary<(string Bundle, int File, long PathId), (string Name, int VertexCount, bool Skinned)>();
        foreach (var group in byMesh.Keys.GroupBy(key => key.Bundle, StringComparer.Ordinal))
        {
            if (Read(group.Key) is not { } bytes) continue;
            foreach (var key in group)
                if (reader.MeshHead(bytes, key.PathId, key.File) is { } head) heads[key] = head;
        }
        int missing = byMesh.Keys.Count(key => !heads.ContainsKey(key));
        if (missing > 0)
            problems.Add($"{missing} of the scene's meshes couldn't be read. Those parts can't be read.");

        // each material position's identity, the first renderer's array standing for the part
        (string Bundle, int File, long PathId)? MaterialAt(BundleReader.ObjectPointer? pointer) =>
            pointer is { } p ? Follow(own, p) : null;
        var materialKeys = new HashSet<(string Bundle, int File, long PathId)>();
        foreach (var list in byMesh.Values)
            foreach (var pointer in list[0].Materials)
                if (MaterialAt(pointer) is { } key) materialKeys.Add(key);
        var materials = new Dictionary<(string Bundle, int File, long PathId), SubjectMaterial>();
        var materialBundles = new HashSet<string>(StringComparer.Ordinal);
        var textureNames = new Dictionary<(string Bundle, int File, long PathId), string?>();
        var pending = new List<((string Bundle, int File, long PathId) Key, string Name,
            List<(string Slot, (string Bundle, int File, long PathId) Texture)> Maps)>();
        foreach (var group in materialKeys.GroupBy(key => key.Bundle, StringComparer.Ordinal))
        {
            if (Read(group.Key) is not { } bytes) continue;
            materialBundles.Add(group.Key);
            foreach (var key in group)
            {
                var envs = reader.GetMaterialTexEnvsByPathId(bytes, key.PathId, key.File);
                if (envs is not { } te) continue;
                var maps = new List<(string, (string, int, long))>();
                foreach (var slot in te.Slots)
                {
                    string? fileName = slot.FileId == 0 ? null
                        : slot.FileId - 1 < te.ExternalCabs.Count ? te.ExternalCabs[slot.FileId - 1] : null;
                    if (slot.FileId != 0 && fileName is null) continue;
                    if (Follow(key.Bundle, new BundleReader.ObjectPointer(key.File, fileName, slot.PathId)) is not { } texture)
                        continue;
                    maps.Add((slot.Slot, texture));
                    textureNames.TryAdd(texture, null);
                }
                pending.Add((key, te.Name, maps));
            }
        }
        foreach (var group in textureNames.Keys.ToList().GroupBy(key => key.Bundle, StringComparer.Ordinal))
        {
            if (Read(group.Key) is not { } bytes) continue;
            foreach (var key in group) textureNames[key] = reader.TextureNameByPathId(bytes, key.PathId, key.File);
        }
        foreach (var (key, name, maps) in pending)
            materials[key] = new SubjectMaterial(name, key.PathId, null,
                maps.Where(map => textureNames[map.Texture] is not null)
                    .Select(map => new SubjectMap(map.Slot, textureNames[map.Texture]!, map.Texture.Bundle,
                        map.Texture.PathId, map.Texture.File))
                    .Distinct().ToList(),
                Bundle: key.Bundle, File: key.File);

        SubjectMaterial MaterialOf(BundleReader.ObjectPointer? pointer)
        {
            if (pointer is null) return new SubjectMaterial("", 0, null, Array.Empty<SubjectMap>());
            if (MaterialAt(pointer) is { } key && materials.TryGetValue(key, out var material)) return material;
            string why = "A material of this part couldn't be read.";
            return new SubjectMaterial("", pointer.Value.PathId, pointer.Value.FileName ?? "",
                Array.Empty<SubjectMap>(), why);
        }

        // the parts, named after their meshes
        var read = byMesh.Where(pair => heads.ContainsKey(pair.Key)).ToList();
        var names = new Dictionary<(string Bundle, int File, long PathId), string>();
        foreach (var named in read.GroupBy(pair => heads[pair.Key].Name, StringComparer.Ordinal))
        {
            var group = named.OrderBy(pair => pair.Key.Bundle, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.File).ThenBy(pair => pair.Key.PathId).ToList();
            if (group.Count == 1) { names[group[0].Key] = named.Key; continue; }
            string Label(KeyValuePair<(string, int, long), List<BundleReader.SceneRenderer>> pair, bool material) =>
                $"{named.Key} ({heads[pair.Key].VertexCount}"
                + (material ? ", " + (MaterialOf(pair.Value[0].Materials.FirstOrDefault()).Name is { Length: > 0 } m ? m : "-") : "")
                + ")";
            bool vertices = group.Select(pair => heads[pair.Key].VertexCount).Distinct().Count() == group.Count;
            bool byMaterial = !vertices && group.Select(pair => Label(pair, true)).Distinct().Count() == group.Count;
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var pair in group)
            {
                string label = Label(pair, !vertices);
                int n = seen[label] = seen.GetValueOrDefault(label) + 1;
                names[pair.Key] = vertices || byMaterial || n == 1 ? label : $"{label} {n}";
            }
        }

        var parts = new List<SubjectPart>(read.Count);
        foreach (var (mesh, drawers) in read)
        {
            var first = drawers[0];
            var ids = first.Materials.Select(MaterialAt).ToList();
            bool ambiguous = drawers.Skip(1).Any(other =>
                !other.Materials.Select(MaterialAt).SequenceEqual(ids));
            string name = names[mesh];
            parts.Add(new SubjectPart(name, name, MeshAddress: "",
                first.Materials.Select(MaterialOf).ToList(), SourceRoot: sceneName,
                MeshBundle: mesh.Bundle, MeshPathId: mesh.PathId, MeshFile: mesh.File,
                IsStatic: drawers.All(renderer => !renderer.Skinned),
                CastsShadows: first.CastsShadows,
                RendererBundle: own, RendererPathId: first.PathId, RendererFile: first.File,
                AmbiguousMaterials: ambiguous));
        }
        parts.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.SlotName, b.SlotName) is var c and not 0
            ? c : StringComparer.Ordinal.Compare(a.SlotName, b.SlotName));
        if (parts.Count == 0) return Empty(NoReadableParts);
        return new SubjectModel(character, outfit.Stem, SubjectSource.Prefab, parts, Skeleton: null, problems,
            PrimaryRoot: sceneName, PrimaryBundle: own, PrefabBundles: new[] { own },
            MaterialBundles: materialBundles.OrderBy(b => b, StringComparer.Ordinal).ToList(),
            PartsPoolAlone: outfit.PartsPoolAlone);
    }

    /// <summary>A file of Unity's engine-shipped archives, which no game bundle holds.</summary>
    private static bool IsBuiltin(string fileName) =>
        fileName.Equals("unity default resources", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("unity_builtin_extra", StringComparison.OrdinalIgnoreCase);

    /// <summary>A single mesh: an item of one part, the mesh itself, read where the route names it. It has no
    /// materials and no renderer, since nothing the app can read draws it; the part is static where the mesh
    /// carries no skin.</summary>
    private static SubjectModel BuildMesh(Func<string, byte[]?> tryDeobfuscate, Outfit outfit, string character)
    {
        var route = outfit.Route!;
        var problems = new List<string>();
        SubjectModel Empty()
        {
            problems.Add(NoReadableParts);
            return new SubjectModel(character, outfit.Stem, SubjectSource.Prefab, Array.Empty<SubjectPart>(),
                Skeleton: null, problems, PartsPoolAlone: outfit.PartsPoolAlone);
        }
        // the roster test, on the mesh's own name, before anything is read
        if (RosterBlacklist.IsBlacklisted(outfit.Stem) || RosterBlacklist.IsBlacklisted(route.RootName)) return Empty();
        byte[]? bytes;
        try { bytes = tryDeobfuscate(route.Bundle!); }
        catch (Exception e) when (e is not GameFileHeldException) { bytes = null; }
        if (bytes is null || new BundleReader().MeshHead(bytes, route.MeshPathId, route.MeshFile) is not { } head
            || !string.Equals(head.Name, route.RootName, StringComparison.Ordinal))
            return Empty();
        var part = new SubjectPart(route.RootName, route.RootName, MeshAddress: "", Array.Empty<SubjectMaterial>(),
            SourceRoot: route.RootName, MeshBundle: route.Bundle, MeshPathId: route.MeshPathId,
            MeshFile: route.MeshFile, IsStatic: !head.Skinned);
        return new SubjectModel(character, outfit.Stem, SubjectSource.Prefab, new[] { part }, Skeleton: null,
            problems, PrimaryRoot: route.RootName, PrimaryBundle: route.Bundle!, PrefabBundles: new[] { route.Bundle! },
            MaterialBundles: Array.Empty<string>(), PartsPoolAlone: outfit.PartsPoolAlone);
    }
}
