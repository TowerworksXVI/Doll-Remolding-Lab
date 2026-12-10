using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using Remold.Core.Bundles;

namespace Remold.Core.Tests.Support;

/// <summary>
/// One hand-built bundle for the game-search index: any mix of meshes, textures, sprites, materials,
/// GameObjects with their Transforms, skinned and plain renderers, recipe components and container entries,
/// each at a path id the test chooses. Every type tree carries only the fields the index reads. No game
/// data.
/// </summary>
internal sealed class SearchBundle
{
    private const uint SerializedVersion = 17;
    private const string UnityVersion = "2019.4.29f1";

    private readonly string _logical;
    private readonly string _cab;
    private readonly List<string> _externals = new();
    private readonly List<(long PathId, int ClassId, Action<AssetTypeValueField> Fill)> _objects = new();
    private readonly List<(string Key, long PathId)> _container = new();

    public SearchBundle(string logical, string cab)
    {
        _logical = logical;
        _cab = cab;
    }

    /// <summary>Name an external file; its file id is its 1-based position.</summary>
    public int External(string cab)
    {
        _externals.Add(cab);
        return _externals.Count;
    }

    public SearchBundle Mesh(long pathId, string name, int vertices = 3, bool skinned = false) =>
        Add(pathId, 43, f =>
        {
            f["m_Name"].AsString = name;
            f["m_VertexData"]["m_VertexCount"].AsUInt = (uint)vertices;
            var arr = f["m_BoneNameHashes"]["Array"];
            arr.Children = skinned ? new List<AssetTypeValueField> { Element(arr, e => e.AsUInt = 7) }
                : new List<AssetTypeValueField>();
        });

    public SearchBundle Texture(long pathId, string name, int width = 4, int height = 4, int format = 4) =>
        Add(pathId, 28, f =>
        {
            f["m_Name"].AsString = name;
            f["m_Width"].AsInt = width;
            f["m_Height"].AsInt = height;
            f["m_TextureFormat"].AsInt = format;
        });

    public SearchBundle Sprite(long pathId, string name, (int FileId, long PathId) sheet) =>
        Add(pathId, 213, f =>
        {
            f["m_Name"].AsString = name;
            f["m_Rect"]["width"].AsFloat = 2;
            f["m_Rect"]["height"].AsFloat = 2;
            f["m_RD"]["texture"]["m_FileID"].AsInt = sheet.FileId;
            f["m_RD"]["texture"]["m_PathID"].AsLong = sheet.PathId;
        });

    public SearchBundle Material(long pathId, string name, params (int FileId, long PathId)[] textures) =>
        Add(pathId, 21, f =>
        {
            f["m_Name"].AsString = name;
            var arr = f["m_SavedProperties"]["m_TexEnvs"]["Array"];
            arr.Children = textures.Select((t, i) => Element(arr, e =>
            {
                e["first"].AsString = "_Map" + i;
                e["second"]["m_Texture"]["m_FileID"].AsInt = t.FileId;
                e["second"]["m_Texture"]["m_PathID"].AsLong = t.PathId;
            })).ToList();
        });

    public SearchBundle GameObject(long pathId, string name, params long[] components) =>
        Add(pathId, 1, f =>
        {
            f["m_Name"].AsString = name;
            var arr = f["m_Component"]["Array"];
            arr.Children = components.Select(c => Element(arr, e =>
            {
                e["m_FileID"].AsInt = 0;
                e["m_PathID"].AsLong = c;
            })).ToList();
        });

    public SearchBundle Transform(long pathId, long gameObject, long father = 0) =>
        Add(pathId, 4, f =>
        {
            f["m_GameObject"]["m_PathID"].AsLong = gameObject;
            f["m_Father"]["m_PathID"].AsLong = father;
        });

    public SearchBundle Skinned(long pathId, long gameObject, (int FileId, long PathId)? mesh,
        params (int FileId, long PathId)[] materials) =>
        Add(pathId, 137, f =>
        {
            f["m_GameObject"]["m_PathID"].AsLong = gameObject;
            Materials(f, materials);
            f["m_Mesh"]["m_FileID"].AsInt = mesh?.FileId ?? 0;
            f["m_Mesh"]["m_PathID"].AsLong = mesh?.PathId ?? 0;
        });

    public SearchBundle Plain(long rendererPathId, long filterPathId, long gameObject, (int FileId, long PathId) mesh,
        params (int FileId, long PathId)[] materials)
    {
        Add(rendererPathId, 23, f =>
        {
            f["m_GameObject"]["m_PathID"].AsLong = gameObject;
            Materials(f, materials);
        });
        return Add(filterPathId, 33, f =>
        {
            f["m_GameObject"]["m_PathID"].AsLong = gameObject;
            f["m_Mesh"]["m_FileID"].AsInt = mesh.FileId;
            f["m_Mesh"]["m_PathID"].AsLong = mesh.PathId;
        });
    }

    public SearchBundle Recipe(long pathId, long gameObject, params (string SlotPath, string MeshAddress)[] rows) =>
        Add(pathId, 114, f =>
        {
            f["m_GameObject"]["m_PathID"].AsLong = gameObject;
            var arr = f["MeshResList"]["Array"];
            arr.Children = rows.Select(r => Element(arr, e =>
            {
                e["TransfromPath"].AsString = r.SlotPath;
                e["MeshResPath"].AsString = r.MeshAddress;
            })).ToList();
        });

    /// <summary>File an object in the bundle's container under a key.</summary>
    public SearchBundle Contain(string key, long pathId)
    {
        _container.Add((key, pathId));
        return this;
    }

    private SearchBundle Add(long pathId, int classId, Action<AssetTypeValueField> fill)
    {
        _objects.Add((pathId, classId, fill));
        return this;
    }

    private static void Materials(AssetTypeValueField f, (int FileId, long PathId)[] materials)
    {
        var arr = f["m_Materials"]["Array"];
        arr.Children = materials.Select(m => Element(arr, e =>
        {
            e["m_FileID"].AsInt = m.FileId;
            e["m_PathID"].AsLong = m.PathId;
        })).ToList();
    }

    private static AssetTypeValueField Element(AssetTypeValueField array, Action<AssetTypeValueField> fill)
    {
        var e = ValueBuilder.DefaultValueFieldFromArrayTemplate(array);
        fill(e);
        return e;
    }

    /// <summary>Write the bundle, plain, at <paramref name="path"/>.</summary>
    public void Write(string path)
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
        foreach (var cab in _externals)
            file.Metadata.Externals.Add(new AssetsFileExternal
            {
                PathName = $"archive:/{cab}/{cab}", VirtualAssetPathName = "", Guid = default,
                Type = AssetsFileExternalType.Normal, OriginalPathName = "",
            });
        foreach (int classId in _objects.Select(o => o.ClassId).Append(142).Distinct())
            file.Metadata.TypeTreeTypes.Add(TypeFor(classId));
        foreach (var (pathId, classId, fill) in _objects) AddObject(file, pathId, classId, fill);
        long bundlePathId = _objects.Count == 0 ? 1 : _objects.Max(o => o.PathId) + 1;
        AddObject(file, bundlePathId, 142, f =>
        {
            f["m_Name"].AsString = _logical;
            var arr = f["m_Container"]["Array"];
            arr.Children = _container.Select(c => Element(arr, e =>
            {
                e["first"].AsString = c.Key;
                e["second"]["asset"]["m_FileID"].AsInt = 0;
                e["second"]["asset"]["m_PathID"].AsLong = c.PathId;
            })).ToList();
        });

        using var ms = new MemoryStream();
        using (var w = new AssetsFileWriter(ms)) file.Write(w);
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
        var dir = new AssetBundleDirectoryInfo { Flags = 4, Name = _cab };
        dir.SetNewData(ms.ToArray());
        bun.BlockAndDirInfo.DirectoryInfos.Add(dir);
        using var fw = new AssetsFileWriter(path);
        bun.Write(fw);
    }

    private static void AddObject(AssetsFile file, long pathId, int classId, Action<AssetTypeValueField> fill)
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

    private static TypeTreeType TypeFor(int classId)
    {
        var b = new Tree(classId);
        switch (classId)
        {
            case 1:
                b.VectorOfPtr("m_Component", 1);
                b.Str("m_Name", 1);
                break;
            case 4:
                b.Ptr("m_GameObject", 1);
                b.Ptr("m_Father", 1);
                break;
            case 21:
                b.Str("m_Name", 1);
                b.Struct("m_SavedProperties", 1);
                b.Vector("m_TexEnvs", 2, e =>
                {
                    e.Str("first", 5);
                    e.Struct("second", 5);
                    e.Ptr("m_Texture", 6);
                });
                break;
            case 23:
                b.Ptr("m_GameObject", 1);
                b.VectorOfPtr("m_Materials", 1);
                break;
            case 28:
                b.Str("m_Name", 1);
                b.Value("int", "m_Width", 1, 4);
                b.Value("int", "m_Height", 1, 4);
                b.Value("int", "m_TextureFormat", 1, 4);
                break;
            case 33:
                b.Ptr("m_GameObject", 1);
                b.Ptr("m_Mesh", 1);
                break;
            case 43:
                b.Str("m_Name", 1);
                b.Vector("m_BoneNameHashes", 1, e => e.Scalar("unsigned int", 4));
                b.Struct("m_VertexData", 1);
                b.Value("unsigned int", "m_VertexCount", 2, 4);
                break;
            case 114:
                b.Ptr("m_GameObject", 1);
                b.Str("m_Name", 1);
                b.Vector("MeshResList", 1, e =>
                {
                    e.Str("TransfromPath", 4);
                    e.Str("MeshResPath", 4);
                });
                break;
            case 137:
                b.Ptr("m_GameObject", 1);
                b.VectorOfPtr("m_Materials", 1);
                b.Ptr("m_Mesh", 1);
                break;
            case 142:
                b.Str("m_Name", 1);
                b.Vector("m_Container", 1, e =>
                {
                    e.Str("first", 4);
                    e.Struct("second", 4);
                    e.Value("int", "preloadIndex", 5, 4);
                    e.Value("int", "preloadSize", 5, 4);
                    e.Ptr("asset", 5);
                });
                break;
            case 213:
                b.Str("m_Name", 1);
                b.Struct("m_Rect", 1);
                foreach (var c in new[] { "x", "y", "width", "height" }) b.Value("float", c, 2, 4);
                b.Struct("m_RD", 1);
                b.Ptr("texture", 2);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(classId));
        }
        return b.Build();
    }

    /// <summary>A from-scratch type tree, enough for the fields above.</summary>
    private sealed class Tree
    {
        private readonly int _typeId;
        private readonly List<TypeTreeNode> _nodes = new();
        private readonly StringBuilder _strings = new();
        private readonly Dictionary<string, uint> _offsets = new();
        // the element level of the vector being filled; element helpers write relative to it
        private byte _element;

        public Tree(int typeId)
        {
            _typeId = typeId;
            Node("Base", "Base", 0, -1, TypeTreeNodeFlags.None, 0);
        }

        public void Value(string type, string name, byte level, int size) =>
            Node(type, name, level, size, TypeTreeNodeFlags.None, 0);

        public void Struct(string name, byte level) => Node("Struct", name, level, -1, TypeTreeNodeFlags.None, 0);

        public void Str(string name, byte level)
        {
            Node("string", name, level, -1, TypeTreeNodeFlags.None, 0x4000);
            Node("Array", "Array", (byte)(level + 1), -1, TypeTreeNodeFlags.Array, 0x4000);
            Node("int", "size", (byte)(level + 2), 4, TypeTreeNodeFlags.None, 0);
            Node("char", "data", (byte)(level + 2), 1, TypeTreeNodeFlags.None, 0);
        }

        public void Ptr(string name, byte level)
        {
            Node("PPtr<Object>", name, level, -1, TypeTreeNodeFlags.None, 0);
            Node("int", "m_FileID", (byte)(level + 1), 4, TypeTreeNodeFlags.None, 0);
            Node("SInt64", "m_PathID", (byte)(level + 1), 8, TypeTreeNodeFlags.None, 0);
        }

        public void VectorOfPtr(string name, byte level) => Vector(name, level, e =>
        {
            e.Node("int", "m_FileID", (byte)(e._element + 1), 4, TypeTreeNodeFlags.None, 0);
            e.Node("SInt64", "m_PathID", (byte)(e._element + 1), 8, TypeTreeNodeFlags.None, 0);
        }, "PPtr<Object>");

        /// <summary>A vector whose element is a struct filled by <paramref name="element"/> (fields at
        /// level + 3), or a scalar written by <see cref="Scalar"/>.</summary>
        public void Vector(string name, byte level, Action<Tree> element, string elementType = "data")
        {
            Node("vector", name, level, -1, TypeTreeNodeFlags.None, 0x4000);
            Node("Array", "Array", (byte)(level + 1), -1, TypeTreeNodeFlags.Array, 0x4000);
            Node("int", "size", (byte)(level + 2), 4, TypeTreeNodeFlags.None, 0);
            _element = (byte)(level + 2);
            int before = _nodes.Count;
            element(this);
            if (_nodes.Count == before || _nodes[before].Level != _element)
                _nodes.Insert(before, NewNode(elementType, "data", _element, -1, TypeTreeNodeFlags.None, 0));
        }

        /// <summary>The element of a vector of scalars.</summary>
        public void Scalar(string type, int size) => Node(type, "data", _element, size, TypeTreeNodeFlags.None, 0);

        private void Node(string type, string name, byte level, int size, TypeTreeNodeFlags flags, uint meta) =>
            _nodes.Add(NewNode(type, name, level, size, flags, meta));

        private TypeTreeNode NewNode(string type, string name, byte level, int size, TypeTreeNodeFlags flags,
            uint meta) => new()
        {
            Version = 1, Level = level, TypeFlags = flags, TypeStrOffset = Offset(type),
            NameStrOffset = Offset(name), ByteSize = size, MetaFlags = meta,
        };

        private uint Offset(string s)
        {
            if (_offsets.TryGetValue(s, out uint at)) return at;
            at = (uint)Encoding.ASCII.GetByteCount(_strings.ToString());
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

/// <summary>A fixture install for the search index: bundles written under one folder, a manifest that
/// addresses them, and a catalog that names them.</summary>
internal sealed class SearchInstall : IDisposable
{
    private readonly List<(string Logical, string Phys)> _bundles = new();
    private readonly List<(string Address, string Owner)> _rows = new();
    private int _next;

    public SearchInstall()
    {
        Root = Path.Combine(Path.GetTempPath(), "drl-search-" + Guid.NewGuid().ToString("N"));
        BundleDir = Path.Combine(Root, "AssetBundles_Windows");
        Directory.CreateDirectory(BundleDir);
    }

    public string Root { get; }
    public string BundleDir { get; }

    /// <summary>Write a bundle and register it with the manifest and catalog. Returns its file path.</summary>
    public string Add(string logical, SearchBundle bundle)
    {
        string phys = (++_next).ToString("x32");
        string path = Path.Combine(BundleDir, phys + ".bundle");
        bundle.Write(path);
        _bundles.Add((logical, phys));
        return path;
    }

    /// <summary>A catalog address owned by a bundle.</summary>
    public void Address(string address, string ownerBundle) => _rows.Add((address, ownerBundle));

    /// <summary>The forward view over everything added. <paramref name="extraManifestEntries"/> are
    /// manifest entries with no file behind them.</summary>
    public GameVfs Vfs(int extraManifestEntries = 0)
    {
        var all = _bundles.Select(b => new TestVfs.Bundle(b.Logical, b.Phys, 1, true)).ToList();
        for (int i = 0; i < extraManifestEntries; i++)
            all.Add(new TestVfs.Bundle($"missing{i}.bundle", (0xF000 + i).ToString("x32"), 1, true));
        return TestVfs.CreateWith(Root, _rows, null, all.ToArray());
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
