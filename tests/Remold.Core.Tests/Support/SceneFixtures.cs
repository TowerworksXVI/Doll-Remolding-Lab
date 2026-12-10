using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace Remold.Core.Tests.Support;

/// <summary>
/// A hand-built scene bundle: two serialized files, as a scene bundle ships them. The first holds the
/// AssetBundle object, which files the scene and names the file it is stored in; the second, the scene's own,
/// holds its renderers (plain ones with a MeshFilter beside them, and skinned ones), and any meshes the scene
/// stores itself. A renderer's mesh and materials are either local to the scene file or in another bundle,
/// named by that bundle's file. No game data.
/// </summary>
internal sealed class SceneBundle
{
    private const uint SerializedVersion = 17;
    private const string UnityVersion = "2019.4.29f1";
    private const string SceneFile = "CAB-scenefixture";

    private readonly string _logical;
    private readonly string _scene;
    private readonly List<string> _externals = new();
    private readonly List<Action<AssetsFile>> _objects = new();
    private long _next = 1;

    public SceneBundle(string logical, string scene)
    {
        _logical = logical;
        _scene = scene;
    }

    /// <summary>Name another bundle's serialized file; its file id is its 1-based position.</summary>
    public int External(string fileName)
    {
        _externals.Add(fileName);
        return _externals.Count;
    }

    /// <summary>A mesh the scene stores itself, in the scene's own file; answers its path id.</summary>
    public long Mesh(string name, float[] positions, int[] triangles)
    {
        long pathId = _next++;
        _objects.Add(file => SyntheticBundle.AddInlineMesh(file, pathId, name, positions, triangles));
        return pathId;
    }

    /// <summary>A plain renderer drawing <paramref name="mesh"/> with <paramref name="materials"/>, under a
    /// GameObject of its own.</summary>
    public SceneBundle Plain(string objectName, (int FileId, long PathId) mesh, params (int FileId, long PathId)[] materials)
    {
        long go = _next++, renderer = _next++, filter = _next++;
        _objects.Add(file =>
        {
            Add(file, go, 1, f => GameObject(f, objectName, renderer, filter));
            Add(file, renderer, 23, f => { Ptr(f["m_GameObject"], 0, go); f["m_CastShadows"].AsInt = 1; Materials(f, materials); });
            Add(file, filter, 33, f => { Ptr(f["m_GameObject"], 0, go); Ptr(f["m_Mesh"], mesh.FileId, mesh.PathId); });
        });
        return this;
    }

    /// <summary>A skinned renderer drawing <paramref name="mesh"/> with <paramref name="materials"/>.</summary>
    public SceneBundle Skinned(string objectName, (int FileId, long PathId) mesh, params (int FileId, long PathId)[] materials)
    {
        long go = _next++, renderer = _next++;
        _objects.Add(file =>
        {
            Add(file, go, 1, f => GameObject(f, objectName, renderer));
            Add(file, renderer, 137, f =>
            {
                Ptr(f["m_GameObject"], 0, go);
                f["m_CastShadows"].AsInt = 1;
                Materials(f, materials);
                Ptr(f["m_Mesh"], mesh.FileId, mesh.PathId);
            });
        });
        return this;
    }

    public void Write(string path)
    {
        // the first file: the AssetBundle object, filing the scene in the scene file
        var first = NewFile(Array.Empty<string>());
        first.Metadata.TypeTreeTypes.Add(AssetBundleType());
        Add(first, 1, 142, f =>
        {
            f["m_Name"].AsString = _logical;
            var container = f["m_Container"]["Array"];
            var entry = ValueBuilder.DefaultValueFieldFromArrayTemplate(container);
            entry["first"].AsString = $"Assets/Scenes/{_scene}.unity";
            Ptr(entry["second"]["asset"], 0, 0);
            container.Children = new List<AssetTypeValueField> { entry };
            f["m_IsStreamedSceneAssetBundle"].AsBool = true;
            var hashes = f["m_SceneHashes"]["Array"];
            var hash = ValueBuilder.DefaultValueFieldFromArrayTemplate(hashes);
            hash["first"].AsString = $"Assets/Scenes/{_scene}.unity";
            hash["second"].AsString = SceneFile;
            hashes.Children = new List<AssetTypeValueField> { hash };
        });

        var scene = NewFile(_externals);
        scene.Metadata.TypeTreeTypes.Add(GameObjectType());
        scene.Metadata.TypeTreeTypes.Add(PlainType());
        scene.Metadata.TypeTreeTypes.Add(FilterType());
        scene.Metadata.TypeTreeTypes.Add(SkinnedType());
        scene.Metadata.TypeTreeTypes.Add(SyntheticBundle.MeshTypeTree());
        foreach (var add in _objects) add(scene);

        var bun = new AssetBundleFile
        {
            Header = new AssetBundleHeader
            {
                Signature = "UnityFS", Version = 7, GenerationVersion = "5.x.x", EngineVersion = UnityVersion,
                FileStreamHeader = new AssetBundleFSHeader { Flags = AssetBundleFSHeaderFlags.HasDirectoryInfo },
            },
            BlockAndDirInfo = new AssetBundleBlockAndDirInfo
            {
                Hash = default, BlockInfos = Array.Empty<AssetBundleBlockInfo>(),
                DirectoryInfos = new List<AssetBundleDirectoryInfo>(),
            },
        };
        foreach (var (file, name) in new[] { (first, SceneFile + ".sharedAssets"), (scene, SceneFile) })
        {
            using var ms = new MemoryStream();
            using (var w = new AssetsFileWriter(ms)) file.Write(w);
            var dir = new AssetBundleDirectoryInfo { Flags = 4, Name = name };
            dir.SetNewData(ms.ToArray());
            bun.BlockAndDirInfo.DirectoryInfos.Add(dir);
        }
        using var fw = new AssetsFileWriter(path);
        bun.Write(fw);
    }

    private static AssetsFile NewFile(IEnumerable<string> externals)
    {
        var file = new AssetsFile
        {
            Header = new AssetsFileHeader { Version = SerializedVersion },
            Metadata = new AssetsFileMetadata
            {
                UnityVersion = UnityVersion, TargetPlatform = 5, TypeTreeEnabled = true,
                TypeTreeTypes = new List<TypeTreeType>(), AssetInfos = new List<AssetFileInfo>(),
                ScriptTypes = new List<AssetPPtr>(), Externals = new List<AssetsFileExternal>(),
                RefTypes = new List<TypeTreeType>(), UserInformation = "",
            },
        };
        foreach (var name in externals)
            file.Metadata.Externals.Add(new AssetsFileExternal
            {
                PathName = $"archive:/{name}/{name}", VirtualAssetPathName = "", Guid = default,
                Type = AssetsFileExternalType.Normal, OriginalPathName = "",
            });
        return file;
    }

    private static void Add(AssetsFile file, long pathId, int classId, Action<AssetTypeValueField> fill)
    {
        var info = AssetFileInfo.Create(file, pathId, classId, classDatabase: null, preferEditor: false)
            ?? throw new InvalidOperationException($"class {classId} has no type tree");
        var tpl = new AssetTypeTemplateField();
        tpl.FromTypeTree(file.Metadata.TypeTreeTypes[info.TypeIdOrIndex]);
        var bf = ValueBuilder.DefaultValueFieldFromTemplate(tpl);
        fill(bf);
        info.SetNewData(bf);
        file.Metadata.AssetInfos.Add(info);
    }

    private static void Ptr(AssetTypeValueField field, int fileId, long pathId)
    {
        field["m_FileID"].AsInt = fileId;
        field["m_PathID"].AsLong = pathId;
    }

    private static void GameObject(AssetTypeValueField f, string name, params long[] components)
    {
        f["m_Name"].AsString = name;
        var arr = f["m_Component"]["Array"];
        arr.Children = components.Select(c =>
        {
            var e = ValueBuilder.DefaultValueFieldFromArrayTemplate(arr);
            Ptr(e, 0, c);
            return e;
        }).ToList();
    }

    private static void Materials(AssetTypeValueField f, (int FileId, long PathId)[] materials)
    {
        var arr = f["m_Materials"]["Array"];
        arr.Children = materials.Select(m =>
        {
            var e = ValueBuilder.DefaultValueFieldFromArrayTemplate(arr);
            Ptr(e, m.FileId, m.PathId);
            return e;
        }).ToList();
    }

    // ---- type trees: only the fields the readers read --------------------------------------------------

    private static TypeTreeType GameObjectType()
    {
        var b = new Tree(1, "GameObject");
        b.VectorOfPtr("m_Component", 1);
        b.Str("m_Name", 1);
        return b.Build();
    }

    private static TypeTreeType PlainType()
    {
        var b = new Tree(23, "MeshRenderer");
        b.Ptr("m_GameObject", 1);
        b.Value("UInt8", "m_CastShadows", 1, 1, align: true);
        b.VectorOfPtr("m_Materials", 1);
        return b.Build();
    }

    private static TypeTreeType FilterType()
    {
        var b = new Tree(33, "MeshFilter");
        b.Ptr("m_GameObject", 1);
        b.Ptr("m_Mesh", 1);
        return b.Build();
    }

    private static TypeTreeType SkinnedType()
    {
        var b = new Tree(137, "SkinnedMeshRenderer");
        b.Ptr("m_GameObject", 1);
        b.Value("UInt8", "m_CastShadows", 1, 1, align: true);
        b.VectorOfPtr("m_Materials", 1);
        b.Ptr("m_Mesh", 1);
        return b.Build();
    }

    private static TypeTreeType AssetBundleType()
    {
        var b = new Tree(142, "AssetBundle");
        b.Str("m_Name", 1);
        b.Vector("m_Container", 1, "pair", e =>
        {
            e.Str("first", 4);
            e.Struct("AssetInfo", "second", 4);
            e.Value("int", "preloadIndex", 5, 4);
            e.Value("int", "preloadSize", 5, 4);
            e.Ptr("asset", 5);
        });
        b.Value("bool", "m_IsStreamedSceneAssetBundle", 1, 1, align: true);
        b.Vector("m_SceneHashes", 1, "pair", e =>
        {
            e.Str("first", 4);
            e.Str("second", 4);
        });
        return b.Build();
    }

    /// <summary>A from-scratch type tree.</summary>
    private sealed class Tree
    {
        private readonly List<TypeTreeNode> _nodes = new();
        private readonly StringBuilder _strings = new();
        private readonly Dictionary<string, uint> _offsets = new(StringComparer.Ordinal);
        private readonly int _typeId;

        public Tree(int typeId, string baseType)
        {
            _typeId = typeId;
            Add(baseType, "Base", 0, -1, TypeTreeNodeFlags.None, 0);
        }

        public void Value(string type, string name, byte level, int size, bool align = false) =>
            Add(type, name, level, size, TypeTreeNodeFlags.None, align ? 0x4000u : 0);

        public void Struct(string type, string name, byte level) => Add(type, name, level, -1, TypeTreeNodeFlags.None, 0);

        public void Str(string name, byte level)
        {
            Add("string", name, level, -1, TypeTreeNodeFlags.None, 0x4000);
            Add("Array", "Array", (byte)(level + 1), -1, TypeTreeNodeFlags.Array, 0x4000);
            Add("int", "size", (byte)(level + 2), 4, TypeTreeNodeFlags.None, 0);
            Add("char", "data", (byte)(level + 2), 1, TypeTreeNodeFlags.None, 0);
        }

        public void Ptr(string name, byte level)
        {
            Add("PPtr<Object>", name, level, -1, TypeTreeNodeFlags.None, 0);
            Add("int", "m_FileID", (byte)(level + 1), 4, TypeTreeNodeFlags.None, 0);
            Add("SInt64", "m_PathID", (byte)(level + 1), 8, TypeTreeNodeFlags.None, 0);
        }

        public void VectorOfPtr(string name, byte level) => Vector(name, level, "PPtr<Object>", e =>
        {
            e.Add("int", "m_FileID", (byte)(level + 3), 4, TypeTreeNodeFlags.None, 0);
            e.Add("SInt64", "m_PathID", (byte)(level + 3), 8, TypeTreeNodeFlags.None, 0);
        });

        public void Vector(string name, byte level, string elementType, Action<Tree> element)
        {
            Add("vector", name, level, -1, TypeTreeNodeFlags.None, 0x4000);
            Add("Array", "Array", (byte)(level + 1), -1, TypeTreeNodeFlags.Array, 0x4000);
            Add("int", "size", (byte)(level + 2), 4, TypeTreeNodeFlags.None, 0);
            Add(elementType, "data", (byte)(level + 2), -1, TypeTreeNodeFlags.None, 0);
            element(this);
        }

        private void Add(string type, string name, byte level, int size, TypeTreeNodeFlags flags, uint meta) =>
            _nodes.Add(new TypeTreeNode
            {
                Version = 1, Level = level, TypeFlags = flags, TypeStrOffset = Offset(type),
                NameStrOffset = Offset(name), ByteSize = size, Index = 0, MetaFlags = meta, RefTypeHash = 0,
            });

        private uint Offset(string s)
        {
            if (_offsets.TryGetValue(s, out uint at)) return at;
            at = (uint)_strings.Length;
            _strings.Append(s).Append('\0');
            return _offsets[s] = at;
        }

        public TypeTreeType Build()
        {
            for (int i = 0; i < _nodes.Count; i++) _nodes[i].Index = (uint)i;
            return new TypeTreeType
            {
                TypeId = _typeId, IsStrippedType = false, ScriptTypeIndex = ushort.MaxValue, Nodes = _nodes,
                StringBufferBytes = Encoding.ASCII.GetBytes(_strings.ToString()),
                TypeDependencies = Array.Empty<int>(),
                TypeHash = new Hash128(new byte[16]), ScriptIdHash = new Hash128(new byte[16]),
            };
        }
    }
}
