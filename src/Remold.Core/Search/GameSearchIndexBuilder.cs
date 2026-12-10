using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using Remold.Core.Bundles;

namespace Remold.Core.Search;

/// <summary>What one index build produced: the index when every logical bundle of the install was read
/// whole, else null and the reasons it was not. Never a partial index.</summary>
public sealed record GameSearchBuild(GameSearchIndex? Index, IReadOnlyList<string> Problems)
{
    public bool Complete => Index is not null;
}

/// <summary>
/// Builds <see cref="GameSearchIndex"/> by ONE walk of every logical bundle: every segment of every
/// physical file, packed tails included. The game's VFS manifest addresses a known number of logical
/// bundles, and a walk that read a different number, or could not read any object it reads, builds
/// nothing. This walk is the only route in the app that reads the whole game.
///
/// <para><b>What is read.</b> Every Mesh, Texture2D and Sprite by name; every Material's bound textures;
/// every skinned and plain renderer's mesh and materials, and the models each renderer belongs to — the
/// container prefab roots whose subtree holds it, or the scene whose file holds it. A character assembly
/// prefab names its meshes by address in a recipe, which resolves through the catalog to the object the
/// address loads; a recipe address the catalog resolves wins over the renderer's own serialized mesh, as
/// it does for every subject the roster builds.</para>
///
/// <para><b>Content policy.</b> <see cref="RosterBlacklist"/> is applied while the index is assembled, so
/// the stored index never holds what it covers: an object, material, model or renderer whose own name it
/// matches, and an object used only by such models, renderers or materials. Nothing else is dropped — the
/// other contents of a bundle that holds a match stay. Nothing about a drop is reported anywhere.</para>
/// </summary>
public static class GameSearchIndexBuilder
{
    private const int ClassGameObject = 1, ClassTransform = 4, ClassMaterial = 21, ClassMeshRenderer = 23,
        ClassTexture2D = 28, ClassMeshFilter = 33, ClassMesh = 43, ClassMonoBehaviour = 114,
        ClassSkinnedMeshRenderer = 137, ClassAssetBundle = 142, ClassSprite = 213, ClassRectTransform = 224;

    /// <summary>Walk the install behind <paramref name="vfs"/>. <paramref name="progress"/> receives the
    /// number of logical bundles read so far (out of the manifest's entry count). A file the running game
    /// holds stops the walk with <see cref="GameFileHeldException"/>; cancellation throws
    /// <see cref="OperationCanceledException"/>. Either way nothing is built.</summary>
    public static GameSearchBuild Build(string bundleDir, GameVfs vfs, IProgress<int>? progress = null,
        CancellationToken cancel = default, int? parallelism = null)
    {
        var manifestPath = GffManifest.PathIn(bundleDir);
        var files = Directory.GetFiles(bundleDir, "*.bundle")
            .Where(f => manifestPath is null || !string.Equals(Path.GetFullPath(f), Path.GetFullPath(manifestPath),
                StringComparison.OrdinalIgnoreCase))
            .Select(f => (Path: f, Length: new FileInfo(f).Length))
            .OrderByDescending(f => f.Length)
            .ToArray();
        var facts = new ConcurrentDictionary<string, BundleFacts>(StringComparer.Ordinal);
        var problems = new ConcurrentBag<string>();
        var budget = new ByteBudget(InFlightBytes);
        int read = 0;
        try
        {
            Parallel.ForEach(files, new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism ?? Math.Clamp(Environment.ProcessorCount, 1, 8),
                CancellationToken = cancel,
            }, entry =>
            {
                using var share = budget.Take(entry.Length, cancel);
                string file = entry.Path;
                string phys = Path.GetFileNameWithoutExtension(file);
                FileStream stream;
                try { stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read); }
                catch (IOException e) when (GameFileHeldException.IsHeld(e)) { throw new GameFileHeldException(file, e); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    problems.Add($"{phys}: {FirstLine(e)}");
                    return;
                }
                using (stream)
                {
                    BundleSegments.WalkResult walk;
                    try
                    {
                        walk = BundleSegments.WalkStream(stream, (segment, plain) =>
                        {
                            cancel.ThrowIfCancellationRequested();
                            BundleFacts bundle;
                            try { bundle = ReadBundle(plain); }
                            catch (Exception e) when (e is not OperationCanceledException)
                            {
                                problems.Add($"{phys}@{segment.Offset}: {FirstLine(e)}");
                                return;
                            }
                            if (!facts.TryAdd(bundle.Logical, bundle))
                                problems.Add($"{bundle.Logical} is declared by more than one segment");
                            foreach (var p in bundle.Problems) problems.Add($"{bundle.Logical}: {p}");
                            progress?.Report(Interlocked.Increment(ref read));
                        });
                    }
                    catch (IOException e) when (GameFileHeldException.IsHeld(e)) { throw new GameFileHeldException(file, e); }
                    catch (Exception e) when (e is IOException)
                    {
                        problems.Add($"{phys}: {FirstLine(e)}");
                        return;
                    }
                    if (walk.Segments.Count == 0) problems.Add($"{phys}: no readable bundle");
                }
                // a large file's parse leaves its decompressed copy behind as garbage the size of the
                // file several times over; collecting it here keeps the walk's peak near its allowance
                if (entry.Length >= LargeFile) GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            });
        }
        catch (AggregateException e) when (e.InnerExceptions.OfType<GameFileHeldException>().FirstOrDefault() is { } held)
        {
            throw held;
        }
        catch (AggregateException e) when (cancel.IsCancellationRequested
            && e.InnerExceptions.All(x => x is OperationCanceledException))
        {
            throw new OperationCanceledException(cancel);
        }

        var all = problems.ToList();
        int expected = vfs.Manifest.EntryCount;
        if (facts.Count != expected)
            all.Add($"the game's file manifest addresses {expected:N0} bundles and the walk read {facts.Count:N0}");
        foreach (var missing in vfs.MissingPhysicalFiles().Take(3))
            all.Add($"{missing} is addressed by the manifest and missing on disk");
        if (all.Count > 0) return new GameSearchBuild(null, all.OrderBy(p => p, StringComparer.Ordinal).ToList());
        return new GameSearchBuild(Assemble(vfs.CatalogVersion, vfs.Catalog, facts.Values), Array.Empty<string>());
    }

    private static string FirstLine(Exception e) => e.Message.Split('\n')[0].Trim();

    /// <summary>How many bytes of bundle files the walk reads at once. A file holds its share from the
    /// moment it opens until its last segment is parsed, and a parse holds its segment several times over
    /// while it decompresses, so this is what bounds the walk's memory. A file larger than the whole
    /// allowance is read alone.</summary>
    private const long InFlightBytes = 128L * 1024 * 1024;

    /// <summary>A file at least this large is followed by a full collection.</summary>
    private const long LargeFile = 32L * 1024 * 1024;

    /// <summary>A shared allowance of bytes in flight: <see cref="Take"/> waits until the amount fits, or
    /// until nothing else is in flight.</summary>
    private sealed class ByteBudget(long limit)
    {
        private readonly object _gate = new();
        private long _inFlight;

        public IDisposable Take(long bytes, CancellationToken cancel)
        {
            lock (_gate)
            {
                while (_inFlight > 0 && _inFlight + bytes > limit)
                {
                    cancel.ThrowIfCancellationRequested();
                    Monitor.Wait(_gate, 100);
                }
                _inFlight += bytes;
            }
            return new Share(this, bytes);
        }

        private void Return(long bytes)
        {
            lock (_gate)
            {
                _inFlight -= bytes;
                Monitor.PulseAll(_gate);
            }
        }

        private sealed class Share(ByteBudget owner, long bytes) : IDisposable
        {
            private int _returned;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _returned, 1) == 0) owner.Return(bytes);
            }
        }
    }

    // ---- one bundle --------------------------------------------------------------------------------

    /// <summary>A reference as a serialized file states it: the referring file, then null for a local
    /// pointer or the external file's name, then the path id.</summary>
    private readonly record struct RawRef(int OwnerFile, string? Cab, long PathId);

    private sealed record RawAsset(FoundAssetKind Kind, string Name, int File, long PathId, int Width, int Height,
        int Format, RawRef? Sheet);

    private sealed record RawMaterial(string Name, int File, long PathId, List<RawRef> Textures);

    private sealed record RawModel(string Name, FoundModelKind Kind, long RootPathId,
        Dictionary<string, string>? Recipe);

    private sealed record RawSlot(int Model, string Name, bool Skinned, RawRef? Mesh, List<RawRef?> Materials);

    private sealed class BundleFacts
    {
        public string Logical = "";
        public readonly List<string> Files = new();
        public readonly List<RawAsset> Assets = new();
        public readonly List<RawMaterial> Materials = new();
        public readonly List<RawModel> Models = new();
        public readonly List<RawSlot> Slots = new();
        public readonly HashSet<string> SlotKeys = new(StringComparer.Ordinal);
        /// <summary>File 0's container keys to the Mesh objects each files, compared without case as a
        /// bundle's own load compares them.</summary>
        public readonly Dictionary<string, List<long>> ContainerMeshes = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Problems = new();
    }

    private static BundleFacts ReadBundle(byte[] plain)
    {
        var am = new AssetsManager { UseTemplateFieldCache = true };
        try
        {
            var bun = am.LoadBundleFile(new MemoryStream(plain), "search.bundle");
            var dirs = bun.file.BlockAndDirInfo.DirectoryInfos;
            var facts = new BundleFacts();
            var files = new List<(int Index, AssetsFileInstance Inst)>();
            for (int i = 0; i < dirs.Count; i++)
            {
                if ((dirs[i].Flags & 4) == 0) continue;
                files.Add((facts.Files.Count, am.LoadAssetsFileFromBundle(bun, i, false)));
                facts.Files.Add(dirs[i].Name);
            }
            if (files.Count == 0) throw new InvalidDataException("bundle holds no serialized file");
            var first = files[0].Inst;
            var abInfos = first.file.AssetInfos.Where(i => i.TypeId == ClassAssetBundle).ToList();
            if (abInfos.Count != 1)
                throw new InvalidDataException($"bundle carries {abInfos.Count} AssetBundle objects (expected exactly 1)");
            var ab = am.GetBaseField(first, abInfos[0]);
            facts.Logical = ab["m_Name"].AsString;
            if (string.IsNullOrEmpty(facts.Logical)) throw new InvalidDataException("AssetBundle object declares an empty m_Name");

            bool isScene = !ab["m_IsStreamedSceneAssetBundle"].IsDummy && ab["m_IsStreamedSceneAssetBundle"].AsBool;
            var rootIds = new List<long>();
            foreach (var entry in BundleReader.UnwrapArray(ab["m_Container"]))
            {
                var asset = BundleReader.FindPtr(entry["second"]["asset"].IsDummy ? entry["second"] : entry["second"]["asset"]);
                if (asset is null || asset["m_FileID"].AsInt != 0) continue;
                long pid = asset["m_PathID"].AsLong;
                var info = first.file.GetAssetInfo(pid);
                if (info is null) continue;
                if (info.TypeId == ClassMesh)
                {
                    string key = entry["first"].AsString;
                    if (!facts.ContainerMeshes.TryGetValue(key, out var ids)) facts.ContainerMeshes[key] = ids = new List<long>();
                    if (!ids.Contains(pid)) ids.Add(pid);
                }
                else if (info.TypeId == ClassGameObject && !rootIds.Contains(pid)) rootIds.Add(pid);
            }

            foreach (var (index, inst) in files) ReadObjects(am, inst, index, facts);

            if (isScene) ReadSceneRenderers(am, files, ab, facts);
            else ReadPrefabRenderers(am, first, rootIds, facts);
            facts.SlotKeys.Clear();
            facts.SlotKeys.TrimExcess();
            return facts;
        }
        finally
        {
            am.UnloadAll(true);
        }
    }

    /// <summary>The searchable objects and materials of one serialized file.</summary>
    private static void ReadObjects(AssetsManager am, AssetsFileInstance inst, int file, BundleFacts facts)
    {
        var externals = Externals(inst);
        var heads = new Dictionary<int, AssetTypeTemplateField?>();
        foreach (var info in inst.file.AssetInfos)
        {
            switch (info.TypeId)
            {
                case ClassMesh:
                {
                    var f = Head(am, inst, info, heads, "m_VertexData", "m_VertexCount", facts);
                    if (f is null) break;
                    int vertices = f["m_VertexData"]["m_VertexCount"].IsDummy ? 0 : (int)f["m_VertexData"]["m_VertexCount"].AsUInt;
                    bool skinned = BundleReader.UnwrapArray(f["m_BoneNameHashes"]).Count > 0;
                    facts.Assets.Add(new RawAsset(FoundAssetKind.Mesh, f["m_Name"].AsString, file, info.PathId,
                        vertices, skinned ? 1 : 0, 0, null));
                    break;
                }
                case ClassTexture2D:
                {
                    var f = Head(am, inst, info, heads, "m_TextureFormat", null, facts);
                    if (f is null) break;
                    facts.Assets.Add(new RawAsset(FoundAssetKind.Texture, f["m_Name"].AsString, file, info.PathId,
                        f["m_Width"].AsInt, f["m_Height"].AsInt, f["m_TextureFormat"].AsInt, null));
                    break;
                }
                case ClassSprite:
                {
                    var f = Field(am, inst, info, facts);
                    if (f is null) break;
                    var rect = f["m_Rect"];
                    var tex = f["m_RD"]["texture"];
                    RawRef? sheet = tex.IsDummy || (tex["m_FileID"].AsInt == 0 && tex["m_PathID"].AsLong == 0) ? null
                        : Ref(file, tex["m_FileID"].AsInt, tex["m_PathID"].AsLong, externals);
                    facts.Assets.Add(new RawAsset(FoundAssetKind.Sprite, f["m_Name"].AsString, file, info.PathId,
                        rect.IsDummy ? 0 : (int)Math.Round(rect["width"].AsFloat),
                        rect.IsDummy ? 0 : (int)Math.Round(rect["height"].AsFloat), 0, sheet));
                    break;
                }
                case ClassMaterial:
                {
                    var f = Field(am, inst, info, facts);
                    if (f is null) break;
                    var textures = new List<RawRef>();
                    foreach (var pair in BundleReader.UnwrapArray(f["m_SavedProperties"]["m_TexEnvs"]))
                    {
                        var tx = pair["second"]["m_Texture"];
                        int fid = tx["m_FileID"].AsInt;
                        long pid = tx["m_PathID"].AsLong;
                        if (fid == 0 && pid == 0) continue;
                        if (Ref(file, fid, pid, externals) is { } r) textures.Add(r);
                    }
                    facts.Materials.Add(new RawMaterial(f["m_Name"].AsString, file, info.PathId, textures));
                    break;
                }
            }
        }
    }

    /// <summary>Every renderer of a scene bundle, each under the scene whose file holds it. A scene's
    /// shared-assets file belongs to the scene of the same name.</summary>
    private static void ReadSceneRenderers(AssetsManager am, List<(int Index, AssetsFileInstance Inst)> files,
        AssetTypeValueField ab, BundleFacts facts)
    {
        var sceneByCab = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in BundleReader.UnwrapArray(ab["m_SceneHashes"]))
            sceneByCab[pair["second"].AsString] = SceneName(pair["first"].AsString);
        var containerScenes = BundleReader.UnwrapArray(ab["m_Container"]).Select(e => e["first"].AsString)
            .Where(k => k.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
        var modelByScene = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (index, inst) in files)
        {
            string fileName = facts.Files[index];
            string cab = fileName.EndsWith(".sharedAssets", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^".sharedAssets".Length] : fileName;
            string scene = sceneByCab.TryGetValue(cab, out var named) ? named
                : containerScenes.Count == 1 ? SceneName(containerScenes[0]) : cab;
            ReadRenderers(am, inst, index, facts, goOwners: _ =>
            {
                if (!modelByScene.TryGetValue(scene, out int model))
                {
                    model = facts.Models.Count;
                    facts.Models.Add(new RawModel(scene, FoundModelKind.Scene, 0, null));
                    modelByScene[scene] = model;
                }
                return new[] { model };
            }, slotNames: false);
        }
    }

    private static string SceneName(string scenePath)
    {
        var name = scenePath.Split('/')[^1];
        return name.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? name[..^".unity".Length] : name;
    }

    /// <summary>Every renderer of a prefab bundle, under each container root whose subtree holds it, as the
    /// subject reader claims renderers for a root it parses. A bundle filing one root gives that root the
    /// whole file. With several, a renderer belongs to every filed root on its Transform chain (a root nested
    /// under another holds its renderers for both), and one under no filed root to the top object of its
    /// chain, which the subject reader never reaches. The chain follows Transforms only, as the reader's
    /// subtree walk does.</summary>
    private static void ReadPrefabRenderers(AssetsManager am, AssetsFileInstance inst, List<long> rootIds,
        BundleFacts facts)
    {
        bool anyRenderer = inst.file.AssetInfos.Any(i => i.TypeId is ClassMeshRenderer or ClassSkinnedMeshRenderer);
        if (!anyRenderer) return;

        var modelOfRoot = new Dictionary<long, int>();
        int ModelFor(long goPathId, FoundModelKind kind)
        {
            if (modelOfRoot.TryGetValue(goPathId, out int m)) return m;
            var go = inst.file.GetAssetInfo(goPathId);
            string name = go is null ? "" : Field(am, inst, go, facts)?["m_Name"].AsString ?? "";
            Dictionary<string, string>? recipe = kind == FoundModelKind.Prefab && go is not null
                ? Recipe(am, inst, go, facts) : null;
            m = facts.Models.Count;
            facts.Models.Add(new RawModel(name, kind, goPathId, recipe));
            modelOfRoot[goPathId] = m;
            return m;
        }

        if (rootIds.Count == 1)
        {
            var only = new[] { ModelFor(rootIds[0], FoundModelKind.Prefab) };
            ReadRenderers(am, inst, 0, facts, _ => only, slotNames: true);
            return;
        }

        var transformOfGo = new Dictionary<long, long>();
        var parentOf = new Dictionary<long, long>();
        var goOfTransform = new Dictionary<long, long>();
        foreach (var info in inst.file.AssetInfos)
        {
            if (info.TypeId != ClassTransform) continue;
            var t = Field(am, inst, info, facts);
            if (t is null) continue;
            long go = t["m_GameObject"]["m_FileID"].AsInt == 0 ? t["m_GameObject"]["m_PathID"].AsLong : 0;
            long father = t["m_Father"]["m_FileID"].AsInt == 0 ? t["m_Father"]["m_PathID"].AsLong : 0;
            if (go != 0) { transformOfGo.TryAdd(go, info.PathId); goOfTransform[info.PathId] = go; }
            parentOf[info.PathId] = father;
        }
        var roots = rootIds.ToHashSet();
        var answer = new Dictionary<long, int[]>();
        int[] Owners(long go)
        {
            if (answer.TryGetValue(go, out var known)) return known;
            // the GameObject itself, then every GameObject up its Transform chain, the top one last
            var chain = new List<long> { go };
            if (transformOfGo.TryGetValue(go, out long tr))
            {
                var seen = new HashSet<long> { tr };
                for (long t = parentOf.GetValueOrDefault(tr); t != 0 && seen.Add(t); t = parentOf.GetValueOrDefault(t))
                    if (goOfTransform.TryGetValue(t, out long g)) chain.Add(g);
            }
            var filed = chain.Where(roots.Contains).Distinct()
                .Select(r => ModelFor(r, FoundModelKind.Prefab)).ToArray();
            return answer[go] = filed.Length > 0 ? filed : new[] { ModelFor(chain[^1], FoundModelKind.Unfiled) };
        }
        ReadRenderers(am, inst, 0, facts, Owners, slotNames: true);
    }

    /// <summary>A root's recipe: renderer GameObject name to mesh address, read off the MonoBehaviour that
    /// carries <c>MeshResList</c>. Null when no component carries one.</summary>
    private static Dictionary<string, string>? Recipe(AssetsManager am, AssetsFileInstance inst, AssetFileInfo go,
        BundleFacts facts)
    {
        var goField = Field(am, inst, go, facts);
        if (goField is null) return null;
        Dictionary<string, string>? recipe = null;
        foreach (var component in BundleReader.UnwrapArray(goField["m_Component"]))
        {
            var ptr = BundleReader.FindPtr(component);
            if (ptr is null || ptr["m_FileID"].AsInt != 0) continue;
            var target = inst.file.GetAssetInfo(ptr["m_PathID"].AsLong);
            if (target is null || target.TypeId != ClassMonoBehaviour) continue;
            var mb = Field(am, inst, target, facts);
            if (mb is null || mb["MeshResList"].IsDummy) continue;
            recipe ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in BundleReader.UnwrapArray(mb["MeshResList"]))
            {
                var slot = !e["TransfromPath"].IsDummy ? e["TransfromPath"].AsString
                    : !e["TransformPath"].IsDummy ? e["TransformPath"].AsString : null;
                if (slot is null) { facts.Problems.Add("a recipe row names no renderer"); continue; }
                recipe.TryAdd(Leaf(slot), e["MeshResPath"].AsString);
            }
        }
        return recipe;
    }

    private static string Leaf(string path)
    {
        int i = path.LastIndexOf('/');
        return i >= 0 ? path[(i + 1)..] : path;
    }

    /// <summary>Every skinned and plain renderer of one file: the models its GameObject belongs to, its mesh
    /// (a plain renderer's sits on the MeshFilter beside it) and its ordered materials.</summary>
    private static void ReadRenderers(AssetsManager am, AssetsFileInstance inst, int file, BundleFacts facts,
        Func<long, int[]> goOwners, bool slotNames)
    {
        var externals = Externals(inst);
        Dictionary<long, RawRef?>? filterMesh = null;
        foreach (var info in inst.file.AssetInfos)
        {
            bool skinned = info.TypeId == ClassSkinnedMeshRenderer;
            if (!skinned && info.TypeId != ClassMeshRenderer) continue;
            var r = Field(am, inst, info, facts);
            if (r is null) continue;
            var goPtr = r["m_GameObject"];
            long go = goPtr["m_FileID"].AsInt == 0 ? goPtr["m_PathID"].AsLong : 0;
            RawRef? mesh;
            if (skinned) mesh = Pointer(file, r["m_Mesh"], externals);
            else
            {
                filterMesh ??= MeshFilters(am, inst, file, externals, facts);
                mesh = go != 0 && filterMesh.TryGetValue(go, out var fm) ? fm : null;
            }
            var materials = new List<RawRef?>();
            foreach (var m in BundleReader.UnwrapArray(r["m_Materials"]))
                materials.Add(Pointer(file, m, externals));
            string name = "";
            if (slotNames && go != 0 && inst.file.GetAssetInfo(go) is { } goInfo)
                name = Field(am, inst, goInfo, facts)?["m_Name"].AsString ?? "";
            // a scene places one mesh with one set of materials many times; the index keeps what is drawn
            foreach (int model in goOwners(go))
                if (facts.SlotKeys.Add(SlotKey(model, name, skinned, mesh, materials)))
                    facts.Slots.Add(new RawSlot(model, name, skinned, mesh, materials));
        }
    }

    private static string SlotKey(int model, string name, bool skinned, RawRef? mesh, List<RawRef?> materials)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(model).Append('|').Append(name).Append('|').Append(skinned).Append('|');
        Append(mesh);
        foreach (var m in materials) Append(m);
        return sb.ToString();

        void Append(RawRef? r)
        {
            if (r is { } x) sb.Append(x.OwnerFile).Append(':').Append(x.Cab).Append(':').Append(x.PathId);
            sb.Append(';');
        }
    }

    private static Dictionary<long, RawRef?> MeshFilters(AssetsManager am, AssetsFileInstance inst, int file,
        IReadOnlyList<string> externals, BundleFacts facts)
    {
        var map = new Dictionary<long, RawRef?>();
        foreach (var info in inst.file.AssetInfos)
        {
            if (info.TypeId != ClassMeshFilter) continue;
            var f = Field(am, inst, info, facts);
            if (f is null) continue;
            if (f["m_GameObject"]["m_FileID"].AsInt != 0) continue;
            long go = f["m_GameObject"]["m_PathID"].AsLong;
            if (go != 0) map.TryAdd(go, Pointer(file, f["m_Mesh"], externals));
        }
        return map;
    }

    private static RawRef? Pointer(int file, AssetTypeValueField field, IReadOnlyList<string> externals)
    {
        var p = BundleReader.FindPtr(field);
        if (p is null) return null;
        int fid = p["m_FileID"].AsInt;
        long pid = p["m_PathID"].AsLong;
        if (fid == 0 && pid == 0) return null;
        return Ref(file, fid, pid, externals);
    }

    private static RawRef? Ref(int file, int fileId, long pathId, IReadOnlyList<string> externals) =>
        fileId == 0 ? new RawRef(file, null, pathId)
        : fileId - 1 < externals.Count ? new RawRef(file, externals[fileId - 1], pathId)
        : null;

    private static IReadOnlyList<string> Externals(AssetsFileInstance inst) =>
        inst.file.Metadata.Externals.Select(e => e.PathName.Split('/')[^1]).ToList();

    /// <summary>The leading fields of an object, up to and including <paramref name="last"/> (and inside it
    /// up to <paramref name="lastChild"/>), read without the bulk data that follows them — a mesh's vertex
    /// buffer, a texture's pixels. A type whose tree has no such field is read whole.</summary>
    private static AssetTypeValueField? Head(AssetsManager am, AssetsFileInstance inst, AssetFileInfo info,
        Dictionary<int, AssetTypeTemplateField?> heads, string last, string? lastChild, BundleFacts facts)
    {
        if (!heads.TryGetValue(info.TypeIdOrIndex, out var head))
        {
            try { head = Truncate(am.GetTemplateBaseField(inst, info), last, lastChild); }
            catch (Exception e)
            {
                facts.Problems.Add($"object {info.PathId} (class {info.TypeId}) has no readable type: {FirstLine(e)}");
                return null;
            }
            heads[info.TypeIdOrIndex] = head;
        }
        if (head is null) return Field(am, inst, info, facts);
        try { return head.MakeValue(inst.file.Reader, info.GetAbsoluteByteOffset(inst.file)); }
        catch (Exception e)
        {
            facts.Problems.Add($"object {info.PathId} (class {info.TypeId}) couldn't be read: {FirstLine(e)}");
            return null;
        }
    }

    private static AssetTypeTemplateField? Truncate(AssetTypeTemplateField full, string last, string? lastChild)
    {
        int at = full.Children.FindIndex(c => c.Name == last);
        if (at < 0) return null;
        var head = full.Clone();
        head.Children = full.Children.Take(at + 1).ToList();
        if (lastChild is not null)
        {
            var parent = head.Children[at];
            int inner = parent.Children.FindIndex(c => c.Name == lastChild);
            if (inner < 0) return null;
            var cut = parent.Clone();
            cut.Children = parent.Children.Take(inner + 1).ToList();
            head.Children[at] = cut;
        }
        return head;
    }

    /// <summary>One object's fields, or null with a problem recorded: an object the walk reads and cannot
    /// is a hole in the index, so the build stores nothing.</summary>
    private static AssetTypeValueField? Field(AssetsManager am, AssetsFileInstance inst, AssetFileInfo info,
        BundleFacts facts)
    {
        try { return am.GetBaseField(inst, info); }
        catch (Exception e)
        {
            facts.Problems.Add($"object {info.PathId} (class {info.TypeId}) couldn't be read: {FirstLine(e)}");
            return null;
        }
    }

    // ---- assembly ----------------------------------------------------------------------------------

    private static GameSearchIndex Assemble(string catalogVersion, CatalogIndex catalog, ICollection<BundleFacts> all)
    {
        var bundles = all.OrderBy(b => b.Logical, StringComparer.Ordinal).ToList();
        var bundleIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < bundles.Count; i++) bundleIndex[bundles[i].Logical] = i;
        var cab = new Dictionary<string, (int Bundle, int File)>(StringComparer.OrdinalIgnoreCase);
        for (int b = 0; b < bundles.Count; b++)
            for (int f = 0; f < bundles[b].Files.Count; f++)
                cab.TryAdd(bundles[b].Files[f], (b, f));

        (int Bundle, int File, long PathId)? Resolve(int bundle, RawRef r)
        {
            if (r.Cab is null) return (bundle, r.OwnerFile, r.PathId);
            return cab.TryGetValue(r.Cab, out var at) ? (at.Bundle, at.File, r.PathId) : null;
        }

        // assets and materials, by exact identity
        var assets = new List<FoundAsset>();
        var rawSheets = new List<(int Asset, int Bundle, RawRef Ref)>();
        var assetAt = new Dictionary<(int, int, long), int>();
        var materials = new List<(RawMaterial Raw, int Bundle)>();
        var materialAt = new Dictionary<(int, int, long), int>();
        for (int b = 0; b < bundles.Count; b++)
        {
            foreach (var a in bundles[b].Assets)
            {
                int index = assets.Count;
                assets.Add(new FoundAsset(a.Kind, a.Name, b, a.File, a.PathId, a.Width, a.Height, a.Format, -1));
                assetAt[(b, a.File, a.PathId)] = index;
                if (a.Sheet is { } sheet) rawSheets.Add((index, b, sheet));
            }
            foreach (var m in bundles[b].Materials)
            {
                materialAt[(b, m.File, m.PathId)] = materials.Count;
                materials.Add((m, b));
            }
        }
        foreach (var (asset, b, r) in rawSheets)
            if (Resolve(b, r) is { } at && assetAt.TryGetValue(at, out int t) && assets[t].Kind == FoundAssetKind.Texture)
                assets[asset] = assets[asset] with { Sheet = t };
        var materialTextures = materials.Select(m => m.Raw.Textures
            .Select(r => Resolve(m.Bundle, r) is { } at && assetAt.TryGetValue(at, out int t)
                && assets[t].Kind == FoundAssetKind.Texture ? t : -1)
            .Where(t => t >= 0).Distinct().ToArray()).ToArray();

        // models and their renderers
        var models = new List<FoundModel>();
        var slots = new List<(int Model, string Name, bool Skinned, int Mesh, int[] Materials)>();
        for (int b = 0; b < bundles.Count; b++)
        {
            var facts = bundles[b];
            int baseModel = models.Count;
            foreach (var m in facts.Models) models.Add(new FoundModel(m.Name, m.Kind, b, m.RootPathId));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in facts.Slots)
            {
                var model = facts.Models[s.Model];
                int mesh = SlotMesh(catalog, bundleIndex, bundles, assets, assetAt, model, s, b, Resolve);
                if (mesh < 0) continue;
                var mats = s.Materials.Select(r => r is { } rr && Resolve(b, rr) is { } at
                    && materialAt.TryGetValue(at, out int mi) ? mi : -1).ToArray();
                string key = $"{s.Model}|{s.Name}|{s.Skinned}|{mesh}|{string.Join(",", mats)}";
                if (!seen.Add(key)) continue;
                slots.Add((baseModel + s.Model, s.Name, s.Skinned, mesh, mats));
            }
        }

        return ApplyPolicyAndCompact(catalogVersion, bundles.Select(b => b.Logical).ToList(), assets,
            materials.Select((m, i) => new FoundMaterial(m.Raw.Name, m.Bundle, m.Raw.File, m.Raw.PathId,
                materialTextures[i])).ToList(),
            models, slots);
    }

    /// <summary>The mesh one renderer draws: its model's recipe address when the catalog resolves it (the
    /// object the address's load key files, else the one named for the renderer), otherwise its own
    /// serialized mesh. -1 when it draws nothing the index holds.</summary>
    private static int SlotMesh(CatalogIndex catalog, Dictionary<string, int> bundleIndex, List<BundleFacts> bundles,
        List<FoundAsset> assets, Dictionary<(int, int, long), int> assetAt, RawModel model, RawSlot slot, int bundle,
        Func<int, RawRef, (int, int, long)?> resolve)
    {
        if (model.Recipe is { } recipe && slot.Name.Length > 0 && recipe.TryGetValue(slot.Name, out var address)
            && address.Length > 0 && catalog.ResolveAddress(address) is { } owner)
        {
            if (!bundleIndex.TryGetValue(owner, out int ob)) return -1;
            var target = bundles[ob];
            List<long> candidates;
            if (catalog.LoadKeyForAddress(address) is { Length: > 0 } key)
            {
                if (!target.ContainerMeshes.TryGetValue(key, out var filed)) return -1;
                candidates = filed;
            }
            else candidates = target.Assets.Where(a => a.Kind == FoundAssetKind.Mesh && a.File == 0
                && a.Name == slot.Name).Select(a => a.PathId).Take(1).ToList();
            if (candidates.Count > 1)
                candidates = candidates.Where(pid => assetAt.TryGetValue((ob, 0, pid), out int i)
                    && assets[i].Name == slot.Name).ToList();
            return candidates.Count == 1 && assetAt.TryGetValue((ob, 0, candidates[0]), out int found) ? found : -1;
        }
        if (slot.Mesh is { } mesh && resolve(bundle, mesh) is { } at && assetAt.TryGetValue(at, out int a2)
            && assets[a2].Kind == FoundAssetKind.Mesh)
            return a2;
        return -1;
    }

    /// <summary>The content policy, then the index. Dropped: (1) an object, material, model or renderer whose
    /// own name <see cref="RosterBlacklist"/> matches, and every renderer of a dropped model; (2) a mesh, or a
    /// material, used only by dropped renderers, a texture bound only by dropped materials, and a sprite cut
    /// from a dropped sheet; nothing else.</summary>
    private static GameSearchIndex ApplyPolicyAndCompact(string catalogVersion, List<string> bundles,
        List<FoundAsset> assets, List<FoundMaterial> materials, List<FoundModel> models,
        List<(int Model, string Name, bool Skinned, int Mesh, int[] Materials)> slots)
    {
        var modelOut = models.Select(m => RosterBlacklist.IsBlacklisted(m.Name)).ToArray();
        var materialOut = materials.Select(m => RosterBlacklist.IsBlacklisted(m.Name)).ToArray();
        var assetOut = assets.Select(a => RosterBlacklist.IsBlacklisted(a.Name)).ToArray();
        var slotOut = slots.Select(s => modelOut[s.Model] || RosterBlacklist.IsBlacklisted(s.Name)).ToArray();

        // a material every renderer using it is dropped with
        var materialUsers = new List<int>[materials.Count];
        for (int s = 0; s < slots.Count; s++)
            foreach (int m in slots[s].Materials)
                if (m >= 0) (materialUsers[m] ??= new List<int>()).Add(s);
        for (int m = 0; m < materials.Count; m++)
            if (materialUsers[m] is { Count: > 0 } users && users.All(u => slotOut[u])) materialOut[m] = true;

        // a mesh drawn only by dropped renderers
        var meshUsers = new List<int>[assets.Count];
        for (int s = 0; s < slots.Count; s++) (meshUsers[slots[s].Mesh] ??= new List<int>()).Add(s);
        // a texture bound only by dropped materials, and not cut into any sprite that stays
        var textureUsers = new List<int>[assets.Count];
        for (int m = 0; m < materials.Count; m++)
            foreach (int t in materials[m].Textures) (textureUsers[t] ??= new List<int>()).Add(m);
        var sheetHasSprite = new bool[assets.Count];
        for (int a = 0; a < assets.Count; a++)
            if (assets[a].Kind == FoundAssetKind.Sprite && assets[a].Sheet >= 0 && !assetOut[a])
                sheetHasSprite[assets[a].Sheet] = true;
        for (int a = 0; a < assets.Count; a++)
        {
            if (assetOut[a]) continue;
            if (assets[a].Kind == FoundAssetKind.Mesh && meshUsers[a] is { Count: > 0 } mu && mu.All(u => slotOut[u]))
                assetOut[a] = true;
            if (assets[a].Kind == FoundAssetKind.Texture && textureUsers[a] is { Count: > 0 } tu
                && tu.All(u => materialOut[u]) && !sheetHasSprite[a])
                assetOut[a] = true;
        }
        for (int a = 0; a < assets.Count; a++)
            if (assets[a].Kind == FoundAssetKind.Sprite && assets[a].Sheet >= 0 && assetOut[assets[a].Sheet])
                assetOut[a] = true;

        // renumber what stays
        var assetMap = Renumber(assetOut);
        var materialMap = Renumber(materialOut);
        var modelMap = Renumber(modelOut);
        var keptAssets = new List<FoundAsset>();
        for (int a = 0; a < assets.Count; a++)
            if (!assetOut[a])
                keptAssets.Add(assets[a] with { Sheet = assets[a].Sheet >= 0 ? assetMap[assets[a].Sheet] : -1 });
        var keptMaterials = new List<FoundMaterial>();
        for (int m = 0; m < materials.Count; m++)
            if (!materialOut[m])
                keptMaterials.Add(materials[m] with
                {
                    Textures = materials[m].Textures.Select(t => assetMap[t]).Where(t => t >= 0).ToArray(),
                });
        var keptModels = models.Where((_, i) => !modelOut[i]).ToList();
        var keptSlots = new List<FoundSlot>();
        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            if (slotOut[i] || assetMap[s.Mesh] < 0) continue;
            keptSlots.Add(new FoundSlot(modelMap[s.Model], s.Name, s.Skinned, assetMap[s.Mesh],
                s.Materials.Select(m => m >= 0 ? materialMap[m] : -1).ToArray()));
        }
        return new GameSearchIndex(catalogVersion, bundles, keptAssets, keptMaterials, keptModels, keptSlots);

        static int[] Renumber(bool[] dropped)
        {
            var map = new int[dropped.Length];
            int next = 0;
            for (int i = 0; i < dropped.Length; i++) map[i] = dropped[i] ? -1 : next++;
            return map;
        }
    }
}
