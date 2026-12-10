using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Remold.Core.Bundles;
using Remold.Core.Mesh;
using Remold.Core.Model;
using Remold.Core.Project;
using Remold.Core.Skeleton;
using Remold.Core.Tables;
using Remold.Core.Textures;
using Remold.Core.Text;

namespace Remold.Core.Export;

/// <summary>One file written by an export (or an attempt that failed). <see cref="Bundle"/> is the live
/// bundle the asset was READ from — the package must write the edit back to that same bundle, not
/// re-resolve the name (which can hit a duplicate stub). <see cref="OriginalPath"/> is the pristine copy
/// under <c>originals/</c>, so edit-tolerance (delta, outline restore) survives a restart and a game
/// update. <see cref="BakedRest"/> (mesh only) is the scene-rest uprighting baked into the glb
/// (<see cref="Mesh.RestBake"/>), undone at package build; null = nothing recorded, and the export
/// then bakes the scene rig's own uprighting (<see cref="Mesh.RestBake.Effective"/>).
/// <see cref="TextureMeta"/> (texture only) is the live target's format/dimensions/mip count captured at
/// export so the package build can pre-encode offline.</summary>
public readonly record struct ExportedFile(string Kind, string AssetName, string Path, bool Ok, string? Note,
    string? Bundle = null, string? OriginalPath = null,
    IReadOnlyList<LodSlot>? LodSiblings = null, IReadOnlyList<string>? Users = null,
    IReadOnlyList<float>? BakedRest = null, Bundles.BundleReader.TextureMeta? TextureMeta = null,
    string? Source = null,
    // mesh only — the exact path-id selector, set on smr-body parts (enemy bundles ship same-named mesh
    // copies, so the name alone can select the wrong one). Null on recipe-backed parts.
    long? PathId = null);

public sealed class ExportReport
{
    public required string OutputDir { get; init; }
    public List<ExportedFile> Files { get; } = new();
    public int MeshCount => Files.Count(f => f.Kind == "mesh" && f.Ok);
    // a shared texture stages one entry per using part — count DISTINCT names so the tally reads
    // "textures written", not "texture references"
    public int TextureCount => Files.Where(f => f.Kind == "texture" && f.Ok)
        .Select(f => f.AssetName).Distinct(StringComparer.Ordinal).Count();
    /// <summary>The pristine original (Unity-space) mesh per exported glb path — the Edit step's import
    /// tolerance (vertex/slot delta, outline restore) without re-decoding from the game.</summary>
    public Dictionary<string, Mesh.UnityMesh> OriginalMeshByPath { get; } = new();
    /// <summary>The part tokens that reached commit — a prefix of the requested set when cancelled. The
    /// selection ledger updates from THIS, never the requested set, so a part abandoned by a cancel isn't
    /// recorded as exported.</summary>
    public List<string> CompletedParts { get; } = new();
}

/// <summary>
/// Exports a part's high-detail (lod0) mesh + its textures to a mod working folder for Blender
/// (<see cref="BuildRiggedGlbs"/>): meshes to <c>meshes/</c> as <c>.glb</c>, textures to
/// <c>textures/</c> as <c>.png</c>. Textures resolve renderer-first
/// (<see cref="Textures.PartTextureResolver"/>); a part whose renderer binds no texture reports the miss
/// loudly and exports the mesh untextured.
/// </summary>
public static class AssetExporter
{
    // v3: the outbound texture inventory records each material position's drawability and folds every
    // primitive onto a drawable material, so a cached part's record must be the one this build writes.
    // v4: a part with no recorded rest is baked by its scene rig's own uprighting, and the record beside
    // the glb says so.
    // v5: no exported rest world carries a reflection, and duplicate faces ship on split vertex copies so
    // Blender keeps them.
    // v6: joints stand where the build poses them (BindReference), and no bone is left off the armature.
    // v7: a part the game starts hidden opens centred at full size, its record says by how much, and every
    // part's record says which of its subject's bones only hidden parts weight.
    // v8: a part's armature carries its own bone table and the ancestors that hold it, and its record lists
    // that table.
    // v9: every bone of a part's table stands at the part's own bind, and the ancestors where the subject's
    // skeleton rests them.
    public const string RiggedBuildSpec = "rigged-build-spec-v9";

    /// <summary>Filename of the optional whole-outfit combined glb (all skinned parts, one union-skeleton
    /// armature) written alongside the per-part glbs in <c>meshes/</c>. Deterministic so the Edit pane can
    /// find it without project plumbing.</summary>
    public const string CombinedGlbName = "_combined.glb";

    /// <summary>One part of the SUBJECT as the rigged export reads it for where parts sit in their rig and
    /// for the subject's hidden bones — every part the subject has, not only the ones this run writes a glb
    /// for. <paramref name="Mesh"/> is the representative <c>_lod0</c> slot's name, which is both the key a
    /// part is named by and the name its mesh is looked up in <paramref name="SourceBundle"/> under.</summary>
    /// <param name="RendererBundle">The part's renderer and the saved rest pose its rig names, with
    /// <paramref name="RendererPathId"/> and <paramref name="Pose"/> (<see cref="Workbench.SubjectPart"/>):
    /// what places its mesh space in the rig. A row without a renderer has no placement to read.</param>
    public sealed record RosterPart(string Mesh, string SourceBundle, MeshSelector Which,
        string? RendererBundle = null, long RendererPathId = 0, Workbench.RigPose? Pose = null);

    /// <summary>The subject's parts a rigged export reads where each part sits in its rig and the subject's
    /// hidden bones from: every part of the subject, in the subject model's own order. Null roster at the
    /// export means neither is known: no part opens centred as one the game starts hidden, and no part's
    /// record names hidden bones.</summary>
    public sealed record SubjectRoster(IReadOnlyList<RosterPart> Parts);

    /// <summary>One stock texture a rigged build actually addressed, using the durable stock-PNG cache's
    /// own key plus the run-local filename written into the GLB sidecar.</summary>
    public readonly record struct StockTextureDependency(string BundleContentId, string TextureName,
        long PathId, string DestinationFileName);

    /// <summary>Structured facts observed by one rigged build. They are output state rather than assumptions
    /// at the open call site: cache publication reads these flags and the exact bundles and stock textures
    /// this invocation touched.</summary>
    public sealed class RiggedBuildDiagnostics
    {
        private readonly HashSet<string> _bundleReads = new(StringComparer.Ordinal);
        private readonly HashSet<string> _requiredBundleReads = new(StringComparer.Ordinal);
        private readonly Dictionary<string, StockTextureDependency> _stockTextures =
            new(StringComparer.OrdinalIgnoreCase);
        private int _hadTransientFailures;

        public bool Completed { get; private set; }
        public bool WasCanceled { get; private set; }
        public bool HadProjectAuthoredContent { get; private set; }
        public bool ProducedComposition { get; private set; }
        /// <summary>Whether every build input came from the game-side route. A composition is a product
        /// shape, not authored content; <see cref="ProducedComposition"/> lets per-part and combined cache
        /// publishers require the product shape they own.</summary>
        public bool GameSideOnly => !HadProjectAuthoredContent;
        public bool HadTransientFailures => System.Threading.Volatile.Read(ref _hadTransientFailures) != 0;
        public IReadOnlyList<string> BundleReads =>
            _bundleReads.OrderBy(value => value, StringComparer.Ordinal).ToArray();
        public IReadOnlyList<string> RequiredBundleReads =>
            _requiredBundleReads.OrderBy(value => value, StringComparer.Ordinal).ToArray();
        public IReadOnlyList<StockTextureDependency> StockTextures =>
            _stockTextures.Values.OrderBy(value => value.DestinationFileName, StringComparer.Ordinal).ToArray();

        internal void ObserveInputs(
            IReadOnlyList<(string Part, string SourceBundle, string MeshName, string? GlbOut,
                IReadOnlyList<float>? BakedRest, MeshSelector Which, string? EditedGlb)> parts,
            string? combinedOut,
            IReadOnlyDictionary<string, IReadOnlyList<(string? Base, string? Normal, string? Rmo)>>? authoredMaps,
            IReadOnlyDictionary<string, IReadOnlyList<TextureTransportOverride>>? authoredTextureMaps,
            IReadOnlyCollection<string>? observedGameSidePreparedGlbs)
        {
            ProducedComposition |= combinedOut is not null;
            var gamePrepared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (observedGameSidePreparedGlbs is not null)
                foreach (string path in observedGameSidePreparedGlbs)
                    try { gamePrepared.Add(Path.GetFullPath(path)); } catch { /* malformed cannot certify */ }
            bool IsObservedGamePrepared(string path)
            {
                try { return gamePrepared.Contains(Path.GetFullPath(path)); }
                catch { return false; }
            }
            HadProjectAuthoredContent |= parts.Any(part => part.BakedRest is not null
                    || part.EditedGlb is { } edited && !IsObservedGamePrepared(edited))
                || authoredMaps is { Count: > 0 }
                || authoredTextureMaps is { Count: > 0 };
        }

        internal void ObserveBundle(string logical, bool required)
        {
            if (string.IsNullOrWhiteSpace(logical)) return;
            _bundleReads.Add(logical);
            if (required) _requiredBundleReads.Add(logical);
        }

        internal void ObserveStockTexture(string contentId, string name, long pathId, string destination)
        {
            if (string.IsNullOrWhiteSpace(contentId) || string.IsNullOrWhiteSpace(name)
                || string.IsNullOrWhiteSpace(destination)) return;
            _stockTextures[destination] = new StockTextureDependency(contentId, name, pathId, destination);
        }

        internal void TransientFailure() =>
            System.Threading.Interlocked.Exchange(ref _hadTransientFailures, 1);
        internal void Canceled() => WasCanceled = true;
        internal void Complete() => Completed = true;
    }

    /// <summary>The canonical app-side half of a rig-cache identity. It includes every roster and build-spec
    /// value that can change a per-part rig, but never run-directory paths. List order is preserved where the
    /// exporter preserves it; strings are length-prefixed so no game-produced delimiter can alias another
    /// shape.</summary>
    public static string RiggedBuildFingerprint(Outfit outfit, string character, SubjectRoster? roster,
        IReadOnlyList<(string Part, string SourceBundle, string MeshName, string? GlbOut,
            IReadOnlyList<float>? BakedRest, MeshSelector Which, string? EditedGlb)> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var number = new byte[8];
        void Number(long value)
        {
            BinaryPrimitives.WriteInt64LittleEndian(number, value);
            hash.AppendData(number);
        }
        void Flag(bool value) => Number(value ? 1 : 0);
        void Text(string? value)
        {
            if (value is null) { Number(-1); return; }
            var bytes = Encoding.UTF8.GetBytes(value);
            Number(bytes.Length);
            hash.AppendData(bytes);
        }

        Text(RiggedBuildSpec);
        Number(outfit.ModelConfigId);
        Text(outfit.Stem);
        Number((int)outfit.Kind);
        Text(character);

        Number(parts.Count);
        foreach (var part in parts)
        {
            Text(part.Part);
            Text(part.SourceBundle);
            Text(part.MeshName);
            Flag(part.GlbOut is not null);
            Number(part.Which.PathId);
            Text(part.Which.LoadKey);
            Flag(part.EditedGlb is not null);
            if (part.BakedRest is null) Number(-1);
            else
            {
                Number(part.BakedRest.Count);
                foreach (var value in part.BakedRest) Number(BitConverter.SingleToInt32Bits(value));
            }
        }

        Flag(roster is not null);
        if (roster is not null)
        {
            Number(roster.Parts.Count);
            foreach (var part in roster.Parts)
            {
                Text(part.Mesh);
                Text(part.SourceBundle);
                Number(part.Which.PathId);
                Text(part.Which.LoadKey);
                // what places the part in its rig, which decides whether it opens centred and whether the
                // bones it weights are hidden ones
                Text(part.RendererBundle);
                Number(part.RendererPathId);
                Flag(part.Pose is not null);
                Text(part.Pose?.Bundle);
                Number(part.Pose?.PathId ?? 0);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>The <c>rosterDegraded</c> entry a rigged build adds when no row of the roster measured, so
    /// no record names hidden bones. Parenthesised so it can never collide with a slot name, which is what
    /// every other entry in that collection is.</summary>
    internal const string RosterUnfiltered = "(candidacy unknown)";

    /// <summary>Filename a session's Blender send lands under — what the open declares to the bridge as the
    /// session file's <c>sendAs</c>, on every route that writes one. Distinct from the glb the session was
    /// opened on (<see cref="CombinedGlbName"/>, or the run folder's composition) so a send never writes
    /// over it: that file's map record is what classifies the send's own images.</summary>
    public const string SessionSendGlbName = "return.glb";

    /// <summary>
    /// Lazy open-in-Blender upgrade: rebuild the RIGGED Blender-facing glb(s) for already-exported parts —
    /// the named/posed armature + JOINTS/WEIGHTS + per-submesh preview material the Add skips, since the rig
    /// is ~the entire Add cost and is only needed when the modder actually opens Blender. Each mesh is read
    /// from the SAME bundle the Add recorded, so the geometry is byte-identical to the shipped glb.
    ///
    /// <para>The part's renderer-bound maps are put in <paramref name="texDir"/> here, at the seam every open
    /// route passes: the resolver already names each map and its owning bundle, and the run's own
    /// deobfuscation cache already holds that bundle's bytes (the material walk read them to get the names),
    /// so a map costs a decode and a PNG encode at worst and a hard link at best — see
    /// <see cref="StockTextureCache"/>. The bone-name table is
    /// built per rebuild from the subject's own bundles; a joint it can't name degrades to a hash-named node.
    /// An edited part takes its geometry and skin from its workspace glb but its bone NAMES from the GAME
    /// rigs of the whole subject (<see cref="EditedScenePaths"/>), so it shares the union armature's joints
    /// with the stock parts instead of hanging a second copy of every bone off the root.
    ///
    /// <para>A part's armature carries the part's OWN bones — its full-detail bone table, the only bones a
    /// build lets a replacement of it weight — plus the ancestors that hold them in the hierarchy
    /// (<see cref="ExtraBones"/>). A combined session's one shared armature carries the union of its
    /// included parts' own bones and their ancestors (<see cref="CombinedExtraBones"/>). An edited part
    /// keeps every bone its geometry weights, inside its table or not, so an older edit opens with its
    /// weights where they are.</para>
    ///
    /// <para>Every bone of a part's table stands at the part's OWN bind, the bind the game's skinning pass
    /// poses it by, composed with the uprighting and centring the export applies to that part. In a combined
    /// session a bone two included parts bind differently stands where the lead part binds it
    /// (<see cref="TableRests"/>). An ancestor stands where the subject's skeleton rests it, and a bone an
    /// edit weights outside every included table stands where the edit's own file stood it.</para>
    ///
    /// <para>Ancestors come from the whole subject's skeleton
    /// (<see cref="SubjectSkeleton"/>): a part that this run writes no glb for — no <c>GlbOut</c> and no
    /// <paramref name="combinedOut"/> — is read for its skin alone, which costs its bundle but neither its
    /// geometry nor its textures, and it does not appear in the return. That one read is best-effort: a
    /// bundle the game holds locked drops THAT part's bones from the subject's skeleton, with a line saying
    /// so, rather than failing a run whose own part reads all succeeded. Every other read still propagates
    /// its <see cref="IOException"/> as the whole-run BUSY condition.</para>
    /// Overwrites each part's <c>meshes/&lt;part&gt;.glb</c>, and — with <paramref name="combinedOut"/> set
    /// and ≥2 skinned parts — writes the union-armature combined glb. Textures, <c>originals/</c> and the
    /// project are left untouched here; the single-part caller re-copies the rigged glb over its
    /// <c>originals/</c> baseline so opening a part in Blender doesn't read as Edited. A rigid prop is
    /// skipped. Returns the part tokens that received a rig.
    /// </summary>
    /// <param name="parts">One per part: token, the bundle the mesh was read from at Add, the recorded
    /// object name (the renderer slot's), where to write the rigged per-part glb — or <c>null</c> <c>GlbOut</c> to collect it for
    /// <paramref name="combinedOut"/> WITHOUT rewriting the per-part glb, so a combined build never clobbers
    /// an edited part — the target's recorded <c>baked_rest</c>, the path-id selector, and <c>EditedGlb</c>
    /// (the part's edited workspace glb, or null to take it from the game). The bake is REPLAYED from the
    /// target, never re-derived: the rebuilt glb must sit in the same space as the Add-time
    /// workspace/originals files.</param>
    /// <param name="vanillaFallbacks">Receives the token of every part that named an <c>EditedGlb</c> the
    /// build could not assemble from and therefore took from the game instead. The caller surfaces these —
    /// the modder's own geometry is what they expected to open.</param>
    /// <param name="roster">The SUBJECT's parts, which where each part sits in its rig (and so whether it
    /// opens centred as one the game starts hidden) and the subject's hidden bones are read from. Spans
    /// every part of the subject, not only <paramref name="parts"/> — the union rows are the modder's
    /// PROJECT targets and a subject part they never materialized is absent from them. Null opens no part
    /// centred and records no hidden bones.</param>
    /// <param name="rosterDegraded">Receives the slot name of every <paramref name="roster"/> row whose
    /// weights this run could not measure, plus <see cref="RosterUnfiltered"/> once when no row measured at
    /// all. Diagnostic: it says the hidden bones rest on fewer parts than a fully-measured roster, not
    /// whether a rerun would differ.</param>
    /// <param name="rosterUnreadable">The subset of <paramref name="rosterDegraded"/>'s rows whose BYTES
    /// were unavailable this run — a locked or missing bundle, not content that measured unmeasurable. This
    /// is the one axis of the result a key over this build's own inputs cannot pin: everything else the
    /// measurement reads is a pure function of the catalog version and the workspace stamps, so a row that
    /// measured unmeasurable measures unmeasurable on every rerun and its result would be cacheable. A row
    /// listed HERE may read differently the moment the lock clears, so a caller caching the result must not
    /// keep it. Nothing caches a build today — this is the contract for one that would.</param>
    /// <param name="candidacyCacheFile">Where the roster's weight measurement may memo its per-mesh results
    /// (<see cref="CandidacyCache"/>), or null for no persistence: every part measured fresh, nothing left
    /// behind.
    ///
    /// <para>The memo's rows are TRUSTED as measurement — they are keyed by the content identity the game's
    /// manifest states, so an honest file can only answer for the very bytes that produced it, and a run
    /// that finds one writes what a fresh measurement would have written. Nothing re-checks a row against
    /// the mesh, though: a file tampered with locally can mis-state the subject's hidden bones for as long
    /// as it sits on disk, and deleting the file is what undoes it. No BUILD is affected either way —
    /// <c>ModBuilder</c>'s roster probe measures the game afresh and never reads this file.</para></param>
    /// <param name="ct">Observed between parts, so a speculative build gives the machinery back promptly
    /// when somebody asks for it. Cancelling throws before <paramref name="combinedOut"/> is written, which
    /// is what keeps a half-built session off disk.</param>
    /// <param name="authoredMaps">Per part token, the modder's OWN map files for that part, indexed as
    /// <see cref="OverlayAuthoredMaps"/> indexes them — an entry overrides the stock PNG in its slot. Null
    /// (or a part with no entry) leaves that part on its stock maps alone. This is the combined route's half
    /// of what <see cref="MeshGltf.ReexportPartGlb"/> does for a lone part; without it an open-all session
    /// shows the game texture under the modder's own painted one. Nothing is MARKED authored in the combined
    /// glb's own record: a send back is classified against the part's own prepared glb, which the lone
    /// re-export marks, and a mark written beside the combined file would be read by nothing.</param>
    /// <param name="stockTextureCacheRoot">Where the full-resolution stock PNGs this open needs are kept
    /// between runs (<see cref="StockTextureCache"/>), or null for no persistence: every map decoded and
    /// encoded afresh, nothing left behind. The app passes <see cref="LabPaths.StockTextureRoot"/>.</param>
    /// <param name="unreadableTextures">Receives the NAME of every map this run could not put in front of the
    /// glb writer — an unreadable bundle, a texture the bundle doesn't hold, or a file that turned out not to
    /// decode as a picture (which also drops its cache entry, so the next open re-exports it). A map of the
    /// modder's own lands here under its file name, since nothing else names it. Those material positions
    /// open untextured, so a caller with a status surface says so once for the run. Deliberately data rather
    /// than log lines: the two are one object in the app, and a line per texture is the flashing the
    /// aggregate replaces.</param>
    public static IReadOnlyList<string> BuildRiggedGlbs(string anyGamePath, GameVfs vfs,
        Outfit outfit, string character, IReadOnlyList<(string Part, string SourceBundle, string MeshName, string? GlbOut, IReadOnlyList<float>? BakedRest, MeshSelector Which, string? EditedGlb)> parts,
        string texDir, IProgress<string>? log = null, string? combinedOut = null,
        ICollection<string>? vanillaFallbacks = null, SubjectRoster? roster = null,
        ICollection<string>? rosterDegraded = null, string? candidacyCacheFile = null,
        CancellationToken ct = default, ICollection<string>? rosterUnreadable = null,
        IReadOnlyDictionary<string, IReadOnlyList<(string? Base, string? Normal, string? Rmo)>>? authoredMaps = null,
        string? stockTextureCacheRoot = null, ICollection<string>? unreadableTextures = null,
        IReadOnlyDictionary<string, IReadOnlyList<TextureTransportOverride>>? authoredTextureMaps = null,
        bool reportBlenderTexCoordWarnings = false,
        RiggedBuildDiagnostics? diagnostics = null,
        IReadOnlyCollection<string>? observedGameSidePreparedGlbs = null,
        PreviewBlobMemo? previewMemo = null)
    {
        try
        {
            var built = BuildRiggedGlbsCore(anyGamePath, vfs, outfit, character, parts, texDir, log, combinedOut,
                vanillaFallbacks, roster, rosterDegraded, new CandidacyCache(candidacyCacheFile), ct,
                rosterUnreadable, authoredMaps,
                stockTextureCacheRoot is null ? null : new StockTextureCache(stockTextureCacheRoot),
                unreadableTextures, authoredTextureMaps, reportBlenderTexCoordWarnings, diagnostics,
                observedGameSidePreparedGlbs, previewMemo);
            diagnostics?.Complete();
            return built;
        }
        catch (OperationCanceledException)
        {
            diagnostics?.Canceled();
            throw;
        }
    }

    /// <summary>The body of <see cref="BuildRiggedGlbs"/> on a <see cref="CandidacyCache"/> the caller
    /// owns — the seam the candidacy pass's cost is measured through, since what a run had to read and
    /// scan is otherwise invisible from outside. <paramref name="placementOf"/> states where a part's mesh
    /// space sits in its rig, by slot name and skin, for a synthetic install whose parts carry no skeleton;
    /// null reads it from the part's renderer (<see cref="Workbench.RigPlacement.Read"/>).</summary>
    internal static IReadOnlyList<string> BuildRiggedGlbsCore(string anyGamePath, GameVfs vfs,
        Outfit outfit, string character, IReadOnlyList<(string Part, string SourceBundle, string MeshName, string? GlbOut, IReadOnlyList<float>? BakedRest, MeshSelector Which, string? EditedGlb)> parts,
        string texDir, IProgress<string>? log, string? combinedOut,
        ICollection<string>? vanillaFallbacks, SubjectRoster? roster,
        ICollection<string>? rosterDegraded, CandidacyCache cache, CancellationToken ct,
        ICollection<string>? rosterUnreadable = null,
        IReadOnlyDictionary<string, IReadOnlyList<(string? Base, string? Normal, string? Rmo)>>? authoredMaps = null,
        StockTextureCache? textureCache = null, ICollection<string>? unreadableTextures = null,
        IReadOnlyDictionary<string, IReadOnlyList<TextureTransportOverride>>? authoredTextureMaps = null,
        bool reportBlenderTexCoordWarnings = false,
        RiggedBuildDiagnostics? diagnostics = null,
        IReadOnlyCollection<string>? observedGameSidePreparedGlbs = null,
        PreviewBlobMemo? previewMemo = null,
        Func<string, MeshSkin, Workbench.RigPlacement.Placed>? placementOf = null)
    {
        diagnostics?.ObserveInputs(parts, combinedOut, authoredMaps, authoredTextureMaps,
            observedGameSidePreparedGlbs);
        // the subject-resolution surface resolves these to nothing; this entry point takes the subject
        // directly and answers the same way (ExportBlacklist's contract: empty, no visible trace)
        if (ExportBlacklist.IsBlocked(character) || ExportBlacklist.IsBlocked(outfit.Stem))
            return Array.Empty<string>();
        var subjectSlug = ModNaming.SubjectSlug(character, outfit.Stem, outfit.ItemName);
        var reader = new BundleReader();
        var warnedTexCoordParts = reportBlenderTexCoordWarnings
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : null;
        // the glbs written here are the ones opened in Blender, so the flat maps have to be on disk beside
        // the stock maps before their sidecars are written
        PreviewMaps.WriteNeutrals(texDir);
        var decCache = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        byte[]? Dec(string logical, bool required = true)
        {
            diagnostics?.ObserveBundle(logical, required);
            if (decCache.TryGetValue(logical, out var cached)) return cached;
            byte[]? bytes;
            // IOException (sharing violation = game running) PROPAGATES so the shell's BUSY catch offers
            // "close the game and retry"; swallowing it degrades a game-locked read into empty rig output
            try { bytes = vfs.TryDeobfuscateLogical(logical); }
            catch (IOException) { diagnostics?.TransientFailure(); throw; }
            catch { diagnostics?.TransientFailure(); bytes = null; }
            if (bytes is null) diagnostics?.TransientFailure();
            return decCache[logical] = bytes;
        }
        byte[]? RequiredDec(string logical) => Dec(logical, required: true);
        // A part this run writes no glb for is read for its share of the subject's skeleton and nothing else,
        // so that read is the one place the BUSY rethrow above must NOT fire: a sibling's locked bundle would
        // otherwise fail an open whose own files are all readable. It degrades instead — those bones stay off
        // this session's armature, said out loud. A part the run exports keeps the rethrow: its bundle is what
        // the caller asked for, and empty rig output for it is not an answer.
        bool SkeletonOnly(string? glbOut) => glbOut is null && combinedOut is null;
        var lockedForSkeleton = new HashSet<string>(StringComparer.Ordinal);
        byte[]? DecPart(string logical, string part, string? glbOut)
        {
            if (!SkeletonOnly(glbOut)) return Dec(logical);
            try { return Dec(logical, required: false); }
            catch (IOException)
            {
                // deliberately NOT cached as null: another part off the same bundle, one this run exports,
                // has to reach the rethrow rather than inherit this degrade
                if (lockedForSkeleton.Add(logical))
                    log?.Report(CoreStrings.ExportBonesMissingGameRunning(PartNames.Display(part)));
                return null;
            }
        }
        // One CONTENT identity per bundle: the candidacy memo is keyed on what a bundle HOLDS, not on where
        // it came from, so a game update misses exactly the bundles it rewrote.
        //
        // The identity is read from the game's own manifest — catalog name → internalId → the stub's
        // SubHash — which is the same identity sharing reuse keys on (Workbench.BundleReads
        // .ContentHashLookup), and there is exactly one such home on purpose. Dictionary and in-memory stub
        // lookups only: NO bundle is opened to mint a key, which is the point. Hashing the deobfuscated
        // bytes would answer the same question, but only AFTER the segment read and de-XOR this memo exists
        // to avoid, so a warm open would still pay for every roster row it was about to skip.
        //
        // Null key = the manifest does not name this bundle: no memo row for it, this run or any other, and
        // NO second identity is invented to cover the gap — one identity home or none. (Such a bundle also
        // cannot be read at all, since GameVfs.Locate walks the very same two lookups, so in practice the
        // row degrades rather than measuring.) Failures are null for the same reason: a key that can't be
        // minted costs a re-measure, never an answer.
        var contentIds = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? ContentIdOf(string logical)
        {
            if (contentIds.TryGetValue(logical, out var known)) return known;
            string? id;
            try
            {
                id = vfs.Catalog.BundleNameToInternalId.TryGetValue(logical, out var internalId)
                    && vfs.Manifest.TryLocate(internalId, out var located)
                    ? Convert.ToHexString(located.Stub.SubHash).ToLowerInvariant()
                    : null;
            }
            catch { id = null; }
            return contentIds[logical] = id;
        }
        string? CandidacyKey(string logical, string meshName, MeshSelector which)
        {
            diagnostics?.ObserveBundle(logical, required: false);
            if (!cache.Enabled) return null;
            var id = ContentIdOf(logical);
            return id is null ? null : CandidacyCache.Key(id, meshName, which);
        }
        // The roster rows the export loop's OWN field reads can answer, joined on the slot name the way the
        // hidden-bone facts join them, and only where the row addresses the very same mesh (same bundle, same
        // selector) the loop is about to read. Two rows on one slot name would make that join ambiguous, so a
        // roster carrying them opts out of the reuse entirely and every row goes through the gap pass.
        var rosterByMesh = new Dictionary<string, RosterPart>(StringComparer.OrdinalIgnoreCase);
        if (roster is not null)
            foreach (var r in roster.Parts)
                if (!rosterByMesh.TryAdd(r.Mesh, r)) { rosterByMesh.Clear(); break; }
        var measuredInLoop = new Dictionary<string, PosedPart>(StringComparer.OrdinalIgnoreCase);

        // one scope for the whole rebuild — every part shares the subject's resolution closure and the memo
        var scope = Workbench.SubjectScope.Build(vfs.Catalog, RequiredDec, outfit);
        // a scene's own read, made the first time one of its parts needs its materials
        Workbench.SubjectModel? sceneRead = null;

        // ---- the run's texture folder -------------------------------------------------------------------
        //
        // Put every renderer-bound map the glbs embed on disk under the name ResolvePartPngs looks it up by.
        // This is the ONLY producer on the Blender-open route: without it the folder holds the two flat
        // neutrals and nothing else, every material resolves no image, and the glb ships one material for the
        // whole part.
        //
        // The cost the design turns on: reading and de-obfuscating the owning bundle is already paid — the
        // material walk above opened it through this run's own `Dec` memo just to read the texture names — so
        // what a map costs here is a BCn decode and a PNG encode, and nothing else. That pair is ~95% of a
        // cold open and is why the pictures are kept between runs (StockTextureCache) and, on a miss,
        // decoded across a few threads at once.
        var placedTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missedTextures = new HashSet<string>(StringComparer.Ordinal);
        // Every run-folder map this pass names, by the path the glb writers read it under: the texture it
        // holds and the durable entry that answers for it. Filled on the export thread and read only by the
        // glb writes, which are sequential too. It is what lets a picture that turns out not to BE a picture
        // take its own cache entry down with it — see MapWouldNotDecode.
        var workspaceMaps = new Dictionary<string, (string? ContentId, string Name, long PathId)>(
            StringComparer.OrdinalIgnoreCase);
        var workspaceSrgb = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        void EnsureWorkspacePngs(PartTextures partTex)
        {
            // Every ordinary Texture2D can ride the property-keyed carrier even when the approximation has no
            // honest PBR socket for it. Toon ramps are float lookup data, not ordinary pictures; flattening
            // those values to this 8-bit PNG path would be a lossy representation.
            var wanted = new List<(string Name, string Dest, byte[] Bundle, string? ContentId, long PathId)>();
            foreach (var t in partTex.All)
            {
                if (t.IsRamp || t.Bundle is null) continue;
                var dest = Path.Combine(texDir, WorkspaceTextureName(partTex, t, subjectSlug));
                if (!placedTextures.Add(dest)) continue;   // a sibling part of this run shares the map
                var contentId = ContentIdOf(t.Bundle);
                if (contentId is not null)
                    diagnostics?.ObserveStockTexture(contentId, t.Name, t.PathId, Path.GetFileName(dest));
                else
                    diagnostics?.TransientFailure(); // no durable stock key means a later rig hit cannot re-home it
                // Recorded before any of the early-outs below: a file another run of this open already put
                // there is still one whose entry has to be droppable when it turns out not to decode.
                workspaceMaps[dest] = (contentId, t.Name, t.PathId);
                var bundle = Dec(t.Bundle);
                if (bundle is null) { missedTextures.Add(t.Name); continue; }
                try
                {
                    workspaceSrgb[dest] = reader.GetTextureSrgb(bundle,
                        new BundleReader.TextureRef(t.Name, t.PathId));
                }
                catch { workspaceSrgb[dest] = null; }
                // Already on disk — the open's per-part build and its combined build share one folder, and
                // the second must not decode what the first put there.
                if (File.Exists(dest)) continue;
                // A cache hit is a link, which costs nothing worth parallelizing — take it inline.
                if (contentId is not null && textureCache?.TryGet(contentId, t.Name, t.PathId) is { } cached
                    && StockTextureCache.Place(cached, dest))
                    continue;
                // The bytes are in the run's memo already (see above); reading them HERE keeps every
                // dictionary touch on this thread and leaves the parallel pass pure decode + encode.
                wanted.Add((t.Name, dest, bundle, contentId, t.PathId));
            }
            if (wanted.Count == 0) return;
            // Bounded: the decode+encode pair is CPU-bound and each worker holds a full-resolution image, so
            // a 2048² map is tens of megabytes in flight per thread. Half the machine, at most four.
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                CancellationToken = ct,
            };
            Parallel.ForEach(wanted, options, item =>
            {
                // Every failure here costs ONE map and names it: a texture the bundle no longer holds, a
                // format or a blob the decoder refuses, a file that wouldn't write. The alternative — letting
                // it out — fails the whole open over one picture, and the modder's geometry is what they came
                // for. Cancellation is not a texture failure and goes back to the loop.
                try
                {
                    // A reader per worker: the shared one is not thread-safe, and minting one is free.
                    // Selected by the PATH ID the renderer pinned: a bundle can hold several same-named
                    // Texture2Ds and a name-selected read takes whichever comes first, which is another
                    // texture's pixels under this one's name.
                    var decoded = new BundleReader().GetTexture(item.Bundle,
                        new BundleReader.TextureRef(item.Name, item.PathId));
                    if (decoded is null)
                    {
                        diagnostics?.TransientFailure();
                        lock (missedTextures) missedTextures.Add(item.Name);
                        return;
                    }
                    // Publish to the cache first, then link: the cached file is the one every later open
                    // reads, and a cache that couldn't take it still leaves this run its own copy.
                    if (item.ContentId is not null
                        && textureCache?.Publish(decoded.Value, item.ContentId, item.Name, item.PathId) is { } cached
                        && StockTextureCache.Place(cached, item.Dest))
                        return;
                    TextureExport.WritePng(decoded.Value, item.Dest);
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    diagnostics?.TransientFailure();
                    lock (missedTextures) missedTextures.Add(item.Name);
                }
            });
        }

        // A picture that will not decode costs exactly its own map. The glb writers are what meet the
        // failure — they are the only things that decode these files — and this pass is the only thing that
        // knows where the bytes came from, so the two meet here: the texture is named to the caller, the
        // durable entry that served it and the run copy linked from it are deleted, and the next open
        // exports the map from the game again. Without the delete an entry damaged INSIDE its PNG envelope
        // (the cache's whole-file check reads the signature and the IEND, not the middle) is served to every
        // later open of every subject that binds that texture, forever.
        //
        // A path this pass never named is the modder's OWN map or a shipped neutral: named to the caller
        // too, since the material opens without it either way, but never deleted — it is not this app's file
        // and there is no entry behind it.
        void MapWouldNotDecode(string pngPath)
        {
            diagnostics?.TransientFailure();
            if (!workspaceMaps.TryGetValue(pngPath, out var map))
            {
                lock (missedTextures) missedTextures.Add(Path.GetFileNameWithoutExtension(pngPath));
                return;
            }
            lock (missedTextures) missedTextures.Add(map.Name);
            if (map.ContentId is not null) textureCache?.Invalidate(map.ContentId, map.Name, map.PathId);
            try { File.Delete(pngPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* next open retries */ }
        }

        // Bone-name table, per subject: fold the Transform hierarchies of the scope's candidate prefab
        // bundles (the rig lives in the assembly prefab, not the mesh bundle) plus each part's mesh source
        // bundle (self-rigged props anchor their rig beside the mesh). An unresolved joint exports as a
        // hash-named node, correctly positioned by bind pose and still paintable.
        var boneMap = new Dictionary<uint, string>();
        var boneScanned = new HashSet<string>(StringComparer.Ordinal);
        void CollectBones(string bundle, byte[]? dec)
        {
            if (dec is null || !boneScanned.Add(bundle)) return;
            try { BoneTable.CollectNodes(reader.ListTransforms(dec), boneMap); }
            catch { /* a bundle whose hierarchy won't read contributes no names; joints degrade to hashes */ }
        }
        foreach (var c in scope.Candidates) CollectBones(c.Bundle, c.Dec);
        foreach (var p in parts) CollectBones(p.SourceBundle, DecPart(p.SourceBundle, p.Part, p.GlbOut));
        var bones = BoneTable.FromMap(vfs.CatalogVersion, boneMap);

        var done = new List<string>();
        var rigged = new List<MeshGltf.RiggedPart>();
        // The combined session's included parts by SLOT NAME, filled in lockstep with `rigged` — the key its
        // game skin is found by, which a RiggedPart itself doesn't carry.
        var riggedSlots = new List<string>();
        var riggedTokens = new List<string>();
        // …and the placement each is shown in, which its own table's joints stand in
        var riggedRests = new List<Matrix4x4?>();
        bool anyHashNamedRig = false;   // a skinned part with NO scene rig falls back to the bone table
        // Every part's game skin against what its scene rig names and the bake it carries, in the order they
        // are read — the subject's whole answer for "which path does this bone hash take, and where does it
        // rest", which only the finished loop holds.
        var unionParts = new List<(MeshSkin Skin, IReadOnlyList<string>? BonePaths, Matrix4x4? Uprighting)>();
        // the same GAME skins by slot name, first read wins: a part's own table and binds, whatever skin an
        // edit of it was re-read with
        var skinsByMesh = new Dictionary<string, MeshSkin>(StringComparer.OrdinalIgnoreCase);
        // Edited parts, by their slot in `rigged`: their paths need that whole answer, so they are named
        // after the loop.
        var editedParts = new List<(int Slot, MeshSkin Skin)>();
        // Per-part rigged glbs, written after the loop: the ancestors each armature carries and the hidden
        // bones its record names come from the whole subject, which isn't known until every part is read.
        var pendingLone = new List<PendingLoneGlb>();
        // Where each part's mesh space sits in its rig (RigPlacement), read once per part for two answers:
        // whether the game starts the part shrunk, which decides where this export shows it, and whether the
        // bones it weights are hidden ones. A part the roster doesn't carry has no renderer to read it from,
        // so it can't be said, and such a part is shown where it was modelled.
        var rosterRows = new Dictionary<string, RosterPart>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in roster?.Parts ?? Array.Empty<RosterPart>()) rosterRows.TryAdd(r.Mesh, r);
        var placementPoses = new Dictionary<(string, long), IReadOnlyDictionary<uint, Matrix4x4>>();
        var placements = new Dictionary<string, Workbench.RigPlacement.Placed>(StringComparer.OrdinalIgnoreCase);
        Workbench.RigPlacement.Placed PlacedOf(string mesh, MeshSkin skin)
        {
            if (placements.TryGetValue(mesh, out var known)) return known;
            if (placementOf is not null) return placements[mesh] = placementOf(mesh, skin);
            var row = rosterRows.GetValueOrDefault(mesh);
            return placements[mesh] = Workbench.RigPlacement.Read(reader, logical => Dec(logical, required: false),
                vfs.Catalog.DepsForBundle, row?.RendererBundle, row?.RendererPathId ?? 0, row?.Pose, skin,
                placementPoses);
        }
        // Each skinned part's stock mesh (decoded only when asked) and the uprighting its workspace takes:
        // what fixes a hidden part's centre (Workbench.HiddenPart), for its own export and for any other
        // part's joints carried by where it shows.
        var stockMeshes = new Dictionary<string, (Lazy<UnityMesh> Mesh, Matrix4x4? Uprighting)>(
            StringComparer.OrdinalIgnoreCase);
        var shownAt = new Dictionary<string, (Matrix4x4 Display, Vector3 Centre)?>(StringComparer.OrdinalIgnoreCase);
        // Where this export shows a part the game starts hidden, or null for any other part.
        (Matrix4x4 Display, Vector3 Centre)? HiddenDisplay(string mesh, MeshSkin skin)
        {
            if (shownAt.TryGetValue(mesh, out var known)) return known;
            var stock = stockMeshes[mesh];
            return shownAt[mesh] = Workbench.HiddenPart.For(PlacedOf(mesh, skin).Placement, () => stock.Mesh.Value,
                stock.Uprighting);
        }
        foreach (var (part, srcBundle, meshName, glbOut, bakedRest, which, editedGlb) in parts)
        {
            // OUTSIDE the per-part catch, which would swallow it and carry on building.
            ct.ThrowIfCancellationRequested();
            // per-part isolation: one part failing to decode/rig must not abort the rest
            try
            {
                var dec = DecPart(srcBundle, part, glbOut);
                if (dec is null) continue;
                var field = reader.GetMeshField(dec, meshName, which);
                if (field is null) continue;
                // The roster measurement for THIS slot, taken off the field already in hand — the gap pass
                // below then reads only the roster rows this loop never touched. Isolated from the loop's own
                // failure modes on purpose: a measurement that throws (a mesh whose weights can't be read is
                // the ordinary case) must leave the row UNMEASURED so the gap pass reaches it and reports it
                // degraded, and must never turn into a skipped part.
                //
                // The join is by slot name the way the facts join it (case-insensitively) but the mesh
                // LOOKUP that produced `field` selects m_Name case-SENSITIVELY on a read by name — so a roster
                // row differing from the export row only in case addresses a mesh this loop did not read,
                // and claiming it here would answer a row the gap pass would have dropped. The last clause
                // closes that: for a read by name the names must match exactly, and elsewhere the selector
                // settles it on its own.
                if (rosterByMesh.TryGetValue(meshName, out var rosterRow)
                    && string.Equals(rosterRow.SourceBundle, srcBundle, StringComparison.Ordinal)
                    && rosterRow.Which == which
                    && (which != default || string.Equals(rosterRow.Mesh, meshName, StringComparison.Ordinal))
                    && !measuredInLoop.ContainsKey(meshName))
                {
                    try
                    {
                        // Keyed off the ROSTER ROW's own triple, which is what the gap pass would key on:
                        // one key per asset whichever route mints it, so the two can't memo the same mesh
                        // twice under two names.
                        var key = CandidacyKey(rosterRow.SourceBundle, rosterRow.Mesh, rosterRow.Which);
                        measuredInLoop[meshName] = new PosedPart(rosterRow.Mesh,
                            (cache.TryGet(key) ?? cache.Measure(key, field)).Posed);
                    }
                    catch { /* unmeasured here ⇒ the gap pass measures it, degraded reporting and all */ }
                }
                var skin = MeshSkin.Decode(field);
                // scene rig for NAMES/parenting and for the part's own uprighting. The mesh-bundle read
                // comes first (classes whose own bundle carries the scene), selected by the path id where
                // there is one — the recorded name is the slot's and need not name the mesh object.
                // smr-body parts fall back to the assembly prefab, keyed by the slot's mesh reference.
                // Read ONCE per part: an edited part needs it too, for the map and for its connectors.
                SceneRig? sceneRig = null;
                if (skin is { IsSkinned: true })
                    sceneRig = SceneRig.TryRead(dec, meshName, skin, which)
                        ?? (which.IsExact && scope.Candidates.Count > 0
                            ? SceneRig.TryReadForMeshRef(scope.Candidates[0].Dec, which.PathId, skin)
                            : null);
                // The space this part's workspace sits in: the rest its project record states where one
                // exists (a converted 0.3.x project), else the scene rig's own uprighting — so a body
                // that ships lying down stands up in Blender whether or not anything was ever recorded
                // for it, and the build un-bakes by the same rule. A recorded rest that is not an
                // axis-aligned rotation cannot be un-baked by transpose, so it is refused and the part
                // lands in bind space rather than a skewed one.
                var partRest = RestBake.Effective(bakedRest, sceneRig?.Uprighting, out bool restRefused);
                // the rig's paths are in GAME bone order, so they pair with this part's game skin
                int unionSlot = unionParts.Count;
                // first read wins for the stock mesh as for the skin, so a slot two rows name is centred by
                // the mesh its skin came from
                bool ownsStock = false;
                if (skin is { IsSkinned: true })
                {
                    unionParts.Add((skin, sceneRig?.BonePaths, partRest));
                    skinsByMesh.TryAdd(meshName, skin);
                    var stockField = field;
                    ownsStock = stockMeshes.TryAdd(meshName,
                        (new Lazy<UnityMesh>(() => UnityMesh.Decode(stockField, meshName)), partRest));
                }
                // A part this run writes no glb for has already given what it was read for — its share of
                // the subject's skeleton. Decoding its geometry and resolving its textures would buy
                // nothing, so a rig-only part costs one bundle read rather than a whole part export.
                if (glbOut is null && combinedOut is null) continue;
                if (restRefused)
                    log?.Report(CoreStrings.ExportBindPose(PartNames.Display(part)));
                // Named by the RECORDED name, which is the renderer slot's; on some enemy/prop slots the
                // mesh asset's own m_Name differs, and the send-back joins its parts to the ledger by the
                // name the glb carries.
                var mesh = UnityMesh.Decode(field, meshName);
                if (ownsStock && !stockMeshes[meshName].Mesh.IsValueCreated)
                    stockMeshes[meshName] = (new Lazy<UnityMesh>(mesh), partRest);
                if (warnedTexCoordParts?.Add(part) == true)
                    foreach (string warning in MeshGltf.TexCoordTransportWarnings(mesh, part))
                        log?.Report(warning);
                // A scene's part is named by no prefab: its materials are the ones the scene's own read
                // gives it, read once for the run.
                var partTex = outfit.Route is { IsScene: true }
                    ? PartTextureResolver.FromMaterials(
                        (sceneRead ??= Workbench.SubjectModelBuilder.Build(vfs.Catalog, RequiredDec, outfit, character))
                            .Parts.FirstOrDefault(read => string.Equals(read.Token, part, StringComparison.Ordinal))
                            ?.Materials ?? Array.Empty<Workbench.SubjectMaterial>(),
                        mesh.Submeshes.Count)
                    : PartTextureResolver.Resolve(scope, reader, RequiredDec, outfit, part, mesh.Submeshes.Count);
                // the renderer bound no textures — the preview rebuilds untextured, but never silently
                if (partTex.All.Count == 0)
                    log?.Report(CoreStrings.ExportUntextured(PartNames.Display(part)));
                // the part's maps land in texDir here — this is what makes the resolve below find anything
                EnsureWorkspacePngs(partTex);
                // resolve each renderer texture to its bundle-scoped workspace PNG; a map that isn't there is
                // named to the caller, never silently dropped
                var (baseColorPng, normalPng, perSubmesh) =
                    ResolvePartPngs(texDir, subjectSlug, partTex, missedTextures);
                var stockIndexCounts = mesh.Submeshes.Select(indices => indices.Length).ToList();
                var partAuthored = authoredMaps is null ? null : authoredMaps.GetValueOrDefault(part);
                var partAuthoredTextures = authoredTextureMaps is null
                    ? null : authoredTextureMaps.GetValueOrDefault(part);
                // The modder's OWN maps take their material positions from the stock ones, exactly as the
                // lone route's re-export does, so an open-all session shows the work they painted rather than
                // the game texture under it.
                perSubmesh = OverlayAuthoredMaps(perSubmesh, partAuthored);
                // The outbound inventory, projected over the primitives the session OPENS: the stock mesh's,
                // or an edited part's own, whose extra submeshes fold onto the last drawable material exactly
                // as the build draws them and the edit's cards slot them. The modder's pictures ride the same
                // rows, each on the primitive it was authored for.
                IReadOnlyList<TextureTransportSource> Transport(int primitiveCount, bool reportMissed)
                {
                    var rows = ResolveTextureTransport(texDir, subjectSlug, meshName, partTex, workspaceSrgb,
                        reportMissed ? missedTextures : null, primitiveCount, stockIndexCounts);
                    if (partAuthored is not null)
                    {
                        var fixedOverrides = partAuthored.SelectMany((maps, submesh) => new[]
                        {
                            maps.Base is null ? default(TextureTransportOverride?)
                                : new TextureTransportOverride(submesh, "", maps.Base, MapKind.BaseColor, submesh),
                            maps.Normal is null ? default(TextureTransportOverride?)
                                : new TextureTransportOverride(submesh, "", maps.Normal, MapKind.Normal, submesh),
                            maps.Rmo is null ? default(TextureTransportOverride?)
                                : new TextureTransportOverride(submesh, "", maps.Rmo, MapKind.Rmo, submesh),
                        }).OfType<TextureTransportOverride>().ToList();
                        rows = OverlayAuthoredTextures(rows, fixedOverrides, markAuthored: false);
                    }
                    return OverlayAuthoredTextures(rows, partAuthoredTextures, markAuthored: false);
                }
                var textureTransport = Transport(mesh.Submeshes.Count, reportMissed: true);
                if (skin is { IsSkinned: true })
                {
                    var uprighting = partRest;
                    // A part the game starts shrunk opens centred at full size, its own joints moved with it,
                    // in every session (Workbench.HiddenPart): its geometry takes the uprighting and then the
                    // centring, and everything placed beside it takes the display placement both make.
                    var hidden = HiddenDisplay(meshName, skin);
                    var shown = hidden?.Display ?? uprighting;
                    if (hidden is not null) unionParts[unionSlot] = (skin, sceneRig?.BonePaths, shown);
                    // The modder's own geometry wins for an edited part: its workspace glb holds the authored
                    // mesh AND skin, so the session opens on what they last sent rather than the game copy
                    // their next send would overwrite. It already sits in the space the Add put it in —
                    // centred, for a part the game starts hidden — so it combines with no further uprighting.
                    // Maps come from the workspace PNGs and the part's own authored files — a workspace glb
                    // carries neither.
                    if (editedGlb is not null && glbOut is null)
                    {
                        // A workspace glb that won't parse degrades to the game copy rather than dropping the
                        // part — caught HERE, not by the per-part isolation, which would mistake a locked
                        // workspace file for a game-locked BUSY condition.
                        (UnityMesh Mesh, MeshSkin Skin)? edited;
                        try { edited = MeshGltf.ReadRiggedGlb(editedGlb); }
                        catch { edited = null; }
                        // That read hands back the file's WHOLE joint list — the armature its last send
                        // carried, which may be a whole session's union — so the skin has to be reduced to the
                        // bones the modder's geometry rides before it joins the others. Unreduced, its stale
                        // worlds win the union's first-claim for bones LATER parts pose, and
                        // CombinedExtraBones sees a `posed` set spanning them. A bone the modder weighted
                        // survives, inside the part's own table or not, and stays this part's own joint.
                        if (edited is { } read) edited = MeshSkin.WeightedOnly(read.Mesh, read.Skin);
                        if (edited is { } e)
                        {
                            editedParts.Add((rigged.Count, e.Skin));
                            riggedRests.Add(shown);
                            rigged.Add(new MeshGltf.RiggedPart(e.Mesh, e.Skin, baseColorPng, normalPng,
                                ConnectorRests: Composed(sceneRig?.ConnectorRests, shown),
                                PerSubmesh: perSubmesh,
                                TextureTransport: e.Mesh.Submeshes.Count == mesh.Submeshes.Count
                                    ? textureTransport
                                    : Transport(e.Mesh.Submeshes.Count, reportMissed: false)));
                            riggedSlots.Add(meshName);
                            riggedTokens.Add(part);
                            done.Add(part);
                            continue;
                        }
                        // never silent: the game copy opens instead, and the caller says which part
                        vanillaFallbacks?.Add(part);
                        log?.Report(CoreStrings.ExportEditUnreadable(PartNames.Display(part)));
                    }
                    if (sceneRig is null && bones.Count == 0) anyHashNamedRig = true;
                    // null glbOut ⇒ collect for the combined glb only, don't rewrite the per-part glb. The
                    // lone glb is a REPLACEABLE part's round-trip file, so it takes no prefab placement:
                    // mesh and joints land together at the part's own origin, as the combined session puts a
                    // replaceable part (see CombinedPose).
                    if (glbOut is not null)
                        pendingLone.Add(new PendingLoneGlb(part, meshName, glbOut, mesh, skin, baseColorPng,
                            normalPng, perSubmesh, sceneRig?.BonePaths, uprighting, sceneRig?.ConnectorRests,
                            textureTransport, hidden?.Centre));
                    var (contextPose, connectors) = CombinedPose(sceneRig, uprighting,
                        // the gated read is the expensive half, so it runs only where the answer can matter
                        () => Workbench.PartSkinGate.Blocked(RequiredDec, srcBundle, meshName, which, reader) is null,
                        hidden: hidden is not null);
                    riggedRests.Add(shown);
                    rigged.Add(new MeshGltf.RiggedPart(mesh, skin, baseColorPng, normalPng,
                        sceneRig?.BonePaths, uprighting, connectors,
                        PerSubmesh: perSubmesh,
                        ContextPose: contextPose,
                        TextureTransport: textureTransport,   // for the union combined
                        Shift: hidden?.Centre));
                    riggedSlots.Add(meshName);
                    riggedTokens.Add(part);
                    done.Add(part);
                }
                else if (glbOut is not null)   // rigid prop: no rig, but still upgrade its bare Add glb to textured
                {
                    MeshGltf.ExportGlb(mesh, glbOut, baseColorPng, normalPng, perSubmesh, partRest,
                        onUnreadableMap: MapWouldNotDecode, textureTransport: textureTransport);
                    done.Add(part);
                }
            }
            // A game-locked read is a WHOLE-run BUSY condition, not a per-part failure: game-file-locked must
            // never degrade into empty output. Genuine per-part decode faults stay isolated below.
            catch (IOException) { throw; }
            catch
            {
                diagnostics?.TransientFailure();
                /* skip this part, keep building the others */
            }
        }
        // An edited part is named from the subject's whole rig answer, exactly as a stock part is named from
        // its own, so the two land on the SAME union joints for a shared bone.
        var partRigs = unionParts.Select(p => (p.Skin, p.BonePaths)).ToList();
        foreach (var (slot, editedSkin) in editedParts)
        {
            var paths = EditedScenePaths(editedSkin, partRigs);
            if (bones.Count == 0 && Array.IndexOf(paths, null) >= 0) anyHashNamedRig = true;
            rigged[slot] = rigged[slot] with { ScenePaths = paths };
        }
        // The hash-name warning fires only when a skinned part ACTUALLY degraded: no scene rig to name it AND
        // an empty bone table. An enemy subject legitimately has an empty root/Root_M-anchored table
        // (Bip001/Bone001 rigs) while every part's scene rig supplies real names — not a degrade.
        if (rigged.Count > 0 && anyHashNamedRig)
            log?.Report(CoreStrings.ExportGeneratedBoneNames);

        var skeleton = SubjectSkeleton(unionParts, bones.Path);

        // What each part of the subject POSES — the bones its vertices weight — measured the way the build's
        // roster probe measures it, for the subject's hidden bones. It is read for the whole subject: the rows
        // above cover only the parts this project materialized.
        var posedRoster = CandidacyRoster(roster, reader, logical => Dec(logical, required: false),
            measuredInLoop, cache, CandidacyKey,
            rosterDegraded, rosterUnreadable);
        // Every measurement this run made is in; the memo is published once, best-effort, and nothing after
        // this point depends on it.
        cache.Flush();

        // The subject's hidden bones: the ones parts the game starts shrunk weight and no other part does.
        // Read over the whole roster, since the part being sent may weight a bone only a part outside this
        // session poses. A part whose placement can't be read counts as shown, which leaves its bones out
        // of the set; an unmeasured roster says nothing at all. Recorded beside each part's glb for the
        // Blender session, with whether the game's own part already weights one of them and another bone.
        HashSet<uint>? hiddenBones = null;
        if (posedRoster is not null)
        {
            var hiddenPosed = new HashSet<uint>();
            var shownPosed = new HashSet<uint>();
            foreach (var row in posedRoster)
            {
                bool shrunk = skinsByMesh.TryGetValue(row.Mesh, out var rowSkin)
                    && PlacedOf(row.Mesh, rowSkin).Placement is { } g && BindReference.Hidden(g);
                (shrunk ? hiddenPosed : shownPosed).UnionWith(row.Posed);
            }
            hiddenPosed.ExceptWith(shownPosed);
            hiddenBones = hiddenPosed;
        }
        PreviewMaps.HiddenFacts? HiddenFactsFor(string slot)
        {
            if (hiddenBones is not { Count: > 0 }) return null;
            var posed = posedRoster!.FirstOrDefault(c => string.Equals(c.Mesh, slot, StringComparison.OrdinalIgnoreCase)).Posed;
            bool mixes = posed is not null && posed.Any(hiddenBones.Contains) && posed.Any(b => !hiddenBones.Contains(b));
            return new PreviewMaps.HiddenFacts(hiddenBones.OrderBy(b => b).Select(b => b.ToString("x8")).ToList(),
                mixes);
        }

        foreach (var w in pendingLone)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Every joint of the part's own table stands at the part's own bind, the skin the export
                // read; the ancestors stand in the space this part's joints are shown in.
                var shown = w.Shift is { } centre ? Workbench.HiddenPart.Display(w.Uprighting, centre) : w.Uprighting;
                MeshGltf.ExportRiggedGlb(w.Mesh, w.Skin, bones.Path, w.GlbOut,
                    w.BaseColorPng, w.NormalPng, w.PerSubmesh, w.ScenePaths, w.Uprighting, w.ConnectorRests,
                    ExtraBones(skeleton, w.Skin.BoneHashes, shown),
                    m => log?.Report($"{PartNames.Display(w.Part)} · {m}"), MapWouldNotDecode, w.TextureTransport,
                    previewMemo, w.Shift, HiddenFactsFor(w.MeshName), ownBones: w.Skin.BoneHashes);
            }
            catch (IOException) { throw; }
            catch (Exception e)
            {
                diagnostics?.TransientFailure();
                // the part's own glb is what a lone session opens and what its compile round trips, so a
                // write that didn't land must not be reported as rigged
                done.Remove(w.Part);
                log?.Report(CoreStrings.ExportRigFailed(PartNames.Display(w.Part), e.Message));
            }
        }
        ct.ThrowIfCancellationRequested();
        if (combinedOut is not null && rigged.Count >= 2)
        {
            // One armature serves every part, so a bone two of them bind differently stands where the body
            // binds it, or the session's first part when it carries no body; the game result never depends on
            // where a joint stood in Blender. Every other bone of an included part's table stands at that
            // part's own bind, read off its GAME skin, since an edited part's re-read skin lists only the
            // bones its geometry rides.
            int lead = Math.Max(0, riggedTokens.FindIndex(IsBodyToken));
            var leadFirst = Enumerable.Range(0, rigged.Count).OrderBy(i => i == lead ? 0 : 1)
                .Select(i => (skinsByMesh.GetValueOrDefault(riggedSlots[i]) ?? rigged[i].Skin,
                    riggedRests[i], rigged[i].ContextPose))
                .ToList();
            var tableRests = TableRests(leadFirst);
            MeshGltf.ExportCombinedRiggedGlb(rigged, bones.Path, combinedOut,
                CombinedExtraBones(skeleton, rigged, new HashSet<uint>(tableRests.Keys), tableRests),
                m => log?.Report(m), MapWouldNotDecode, previewMemo, lead, tableRests);
        }
        foreach (var name in missedTextures) unreadableTextures?.Add(name);
        if (parts.Any(part => part.GlbOut is not null
            && (!done.Contains(part.Part) || !File.Exists(part.GlbOut))))
            diagnostics?.TransientFailure();
        return done;
    }

    /// <summary>The per-submesh map set with the modder's own files laid over the stock ones, slot by slot: an
    /// authored base colour replaces the stock base colour and leaves the normal and RMO where they are.
    /// <paramref name="authored"/> is indexed the way the lone route's re-export indexes it — entry <i>i</i>
    /// answers submesh <i>i</i>, and entries past the submesh count are ignored — so the two routes put the
    /// same file in the same place. Returns <paramref name="stock"/> itself when there is nothing to lay
    /// over.</summary>
    private static List<(string?, string?, string?)> OverlayAuthoredMaps(
        List<(string?, string?, string?)> stock,
        IReadOnlyList<(string? Base, string? Normal, string? Rmo)>? authored)
    {
        if (authored is null || authored.Count == 0) return stock;
        for (int i = 0; i < stock.Count && i < authored.Count; i++)
            stock[i] = (authored[i].Base ?? stock[i].Item1,
                        authored[i].Normal ?? stock[i].Item2,
                        authored[i].Rmo ?? stock[i].Item3);
        return stock;
    }

    /// <summary>Lay project pictures over exact property rows without changing their stock resource identity.
    /// Exact property wins; a property-less legacy fixed override may match only its coarse semantic.</summary>
    private static IReadOnlyList<TextureTransportSource> OverlayAuthoredTextures(
        IReadOnlyList<TextureTransportSource> stock, IReadOnlyList<TextureTransportOverride>? authored,
        bool markAuthored = true)
    {
        if (authored is null || authored.Count == 0) return stock;
        return stock.Select(binding =>
        {
            var replacement = authored.FirstOrDefault(candidate =>
                candidate.Covers(binding.MaterialIndex, binding.PrimitiveIndex)
                && string.Equals(candidate.ShaderProperty, binding.ShaderProperty, StringComparison.Ordinal));
            if (replacement.Png is not { Length: > 0 })
                replacement = authored.FirstOrDefault(candidate =>
                    candidate.Covers(binding.MaterialIndex, binding.PrimitiveIndex)
                    && candidate.ShaderProperty.Length == 0 && candidate.Kind == binding.Kind);
            return replacement.Png is { Length: > 0 } png
                ? binding with
                {
                    Png = png,
                    Origin = markAuthored ? MapOrigin.Authored : MapOrigin.Vanilla,
                    Label = replacement.Label ?? binding.Label,
                }
                : binding;
        }).ToList();
    }

    /// <summary>What one roster row POSES: the bones its vertices give a nonzero summed weight, by slot
    /// name.</summary>
    private readonly record struct PosedPart(string Mesh, IReadOnlySet<uint> Posed);

    /// <summary>What each of the subject's parts POSES, measured the way the build's own roster probe measures
    /// it (the weighted hashes off the mesh's skin), for the subject's hidden bones. Null roster in, null out
    /// — nothing is known about the subject, and no record names hidden bones.
    ///
    /// <para>A part whose mesh won't read, or whose weights can't be measured, is left OUT entirely: its
    /// bone TABLE standing in for a posed set would name bones it does not move.</para>
    ///
    /// <para>EVERY row failing is a different answer from every row saying "poses nothing": the subject was
    /// not measured at all, so this returns null, as with no roster. An empty list here would instead say
    /// every part poses nothing, for reasons (a bogus bundle, a game-locked read) that say nothing about the
    /// subject.</para>
    ///
    /// <para><paramref name="degraded"/> receives the slot name of every row dropped.
    /// <paramref name="unreadable"/> receives the subset whose BYTES were unavailable this run — the drops a
    /// rerun might not repeat. A row whose bundle read fine but whose mesh is absent or measures
    /// unmeasurable is a fact of the content: the same catalog serves the same bytes to every rerun, so it
    /// lands in <paramref name="degraded"/> alone, and a caller deciding whether this run's result is
    /// repeatable reads <paramref name="unreadable"/>.</para>
    ///
    /// <para>This is the GAP pass: <paramref name="measured"/> holds the rows the export's own loop already
    /// answered off the mesh fields it fetched for the export itself, and they are taken as they stand. Only
    /// the rows left over cost anything here, and a row the memo can answer costs NOTHING: its key is minted
    /// from the manifest, so the memo is asked before the bundle is opened and a hit skips the bundle read
    /// and the field fetch alike. The list comes back in ROSTER order whichever route filled each
    /// row.</para></summary>
    private static List<PosedPart>? CandidacyRoster(SubjectRoster? roster,
        Bundles.BundleReader reader, Func<string, byte[]?> dec,
        IReadOnlyDictionary<string, PosedPart> measured, CandidacyCache cache,
        Func<string, string, MeshSelector, string?> keyOf, ICollection<string>? degraded = null,
        ICollection<string>? unreadable = null)
    {
        if (roster is not { Parts.Count: > 0 }) return null;
        var bones = new List<PosedPart>();
        foreach (var r in roster.Parts)
        {
            if (measured.TryGetValue(r.Mesh, out var already)) { bones.Add(already); continue; }
            // No failure fails the run, IOException included: this read is a supplement to the export's
            // own, which already ran and already raised the game-locked BUSY condition for the parts this
            // run writes. A sibling nobody asked to export must not turn a readable session into a failed
            // one — it drops out of the roster, and the hidden bones rest on the parts that did read.
            // The memo is consulted FIRST, before the bundle is touched: the key comes off the manifest,
            // so a hit costs no segment read and no de-XOR — which is the whole saving, the read being
            // far dearer than the scan it also spares. A hit is proof the very same bundle content held
            // this mesh and measured, so none of the drops below can be reached for it.
            AssetsTools.NET.AssetTypeValueField? field;
            string? key;
            try
            {
                key = keyOf(r.SourceBundle, r.Mesh, r.Which);
                if (cache.TryGet(key) is { } hit) { bones.Add(new PosedPart(r.Mesh, hit.Posed)); continue; }
                cache.BundleReads++;
                var d = dec(r.SourceBundle);
                // bytes unavailable RIGHT NOW — a lock or a missing file, which a rerun may not repeat
                if (d is null) { degraded?.Add(r.Mesh); unreadable?.Add(r.Mesh); continue; }
                cache.MeshReads++;
                field = reader.GetMeshField(d, r.Mesh, r.Which);
            }
            // conservatively the same class: whatever threw between the manifest and the mesh bytes, this
            // run cannot say the content itself refused
            catch { degraded?.Add(r.Mesh); unreadable?.Add(r.Mesh); continue; }
            // From here the bundle's bytes WERE served, so the verdict is the content's own: a mesh the
            // bundle doesn't hold, or one whose weights refuse measurement, refuses identically on every
            // rerun of the same catalog — degraded, but repeatable.
            if (field is null) { degraded?.Add(r.Mesh); continue; }
            try { bones.Add(new PosedPart(r.Mesh, cache.Measure(key, field).Posed)); }
            catch { degraded?.Add(r.Mesh); /* unmeasurable content: no statement of what it poses */ }
        }
        // Not one row measured ⇒ nothing was learned about this subject, which is not the same as learning
        // that its parts pose nothing.
        if (bones.Count == 0) { degraded?.Add(RosterUnfiltered); return null; }
        return bones;
    }

    /// <summary>One per-part rigged glb waiting on the subject's skeleton (see
    /// <see cref="BuildRiggedGlbs"/>). <see cref="MeshName"/> is the recorded slot name — the key the
    /// roster is joined on, which <see cref="Part"/> (a token on one route and a slot name on the other) is
    /// not.</summary>
    private readonly record struct PendingLoneGlb(string Part, string MeshName, string GlbOut, UnityMesh Mesh,
        MeshSkin Skin, string? BaseColorPng, string? NormalPng,
        IReadOnlyList<(string? Base, string? Normal, string? Rmo)>? PerSubmesh,
        IReadOnlyList<string>? ScenePaths, Matrix4x4? Uprighting,
        IReadOnlyDictionary<string, Matrix4x4>? ConnectorRests,
        IReadOnlyList<TextureTransportSource>? TextureTransport, Vector3? Shift);

    /// <summary>One bone of the subject's skeleton: where it hangs, its rest world in BIND space
    /// (<c>inverse(bindPose)</c>, before any bake), and the uprighting the part it was read from
    /// carries.</summary>
    internal readonly record struct SubjectBone(uint Hash, string Path, Matrix4x4 BindRest, Matrix4x4? Uprighting);

    /// <summary>
    /// The whole subject's skeleton in the order its parts were read: every bone any part skins, named the
    /// way that part's export names it (its scene rig first, then the bone table, then a flat
    /// <c>bone_&lt;hash8&gt;</c>) so one bone reaches one armature node however many parts pose it. The first
    /// part to name a bone fixes its path, and the rest an ancestor stands at.
    /// </summary>
    internal static IReadOnlyList<SubjectBone> SubjectSkeleton(
        IReadOnlyList<(MeshSkin Skin, IReadOnlyList<string>? BonePaths, Matrix4x4? Uprighting)> parts,
        Func<uint, string?> resolveBone)
    {
        var seen = new HashSet<uint>();
        var bones = new List<SubjectBone>();
        foreach (var (skin, bonePaths, uprighting) in parts)
            // a skin whose bind poses don't reach its bone list places nothing past that point, and this runs
            // outside the per-part isolation the reads have
            for (int i = 0; i < skin.BoneCount && i < skin.BindPoses.Count; i++)
            {
                uint hash = skin.BoneHashes[i];
                if (seen.Contains(hash) || !Matrix4x4.Invert(skin.BindPoses[i], out var rest)) continue;
                seen.Add(hash);
                string path = (bonePaths is not null && i < bonePaths.Count ? bonePaths[i] : null)
                              ?? resolveBone(hash) ?? $"bone_{hash:x8}";
                bones.Add(new SubjectBone(hash, path, rest, uprighting));
            }
        return bones;
    }

    /// <summary>Whether a part token names the item's body — <c>body</c>, <c>body1</c>, <c>P2_body_trans</c> —
    /// the part whose bind a combined session's shared armature stands a disputed bone at.</summary>
    internal static bool IsBodyToken(string token)
    {
        var name = System.Text.RegularExpressions.Regex.Replace(token, "^P\\d+_", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        int letters = 0;
        while (letters < name.Length && char.IsLetter(name[letters])) letters++;
        return string.Equals(name[..letters], "body", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The bones a LONE part's armature carries beside its own table (<paramref name="own"/>): the
    /// subject's ancestors of those bones, so the table stands in its hierarchy, and nothing else. A build
    /// lets a replacement weight only the part's own table, so no other bone of the subject is offered.
    /// Each stands where the subject's skeleton rests it (<see cref="SubjectBone.BindRest"/>), composed with
    /// the placement this glb shows the part in, so rig and geometry stand in one space.
    ///
    /// <para>The part's OWN joints are untouched — this selects only the appended tail, so a send that
    /// painted nothing still re-splits onto the same joint indices (see <see cref="Ancestors"/> for why the
    /// ancestors are hash-named joints rather than bare nodes).</para></summary>
    internal static IReadOnlyList<MeshGltf.ExtraBone> ExtraBones(IReadOnlyList<SubjectBone> skeleton,
        IReadOnlyList<uint> own, Matrix4x4? uprighting)
    {
        var offered = Ancestors(skeleton, new HashSet<uint>(own), new HashSet<uint>());
        var extras = new List<MeshGltf.ExtraBone>();
        foreach (var b in skeleton)
            if (offered.Contains(b.Hash))
                extras.Add(new MeshGltf.ExtraBone(b.Hash, b.Path, uprighting is { } g ? b.BindRest * g : b.BindRest));
        return extras;
    }

    /// <summary>
    /// Which of <paramref name="skeleton"/>'s bones an appended tail carries: the bones of
    /// <paramref name="wanted"/> the geometry doesn't already pose (<paramref name="posed"/>), plus every
    /// skeleton ANCESTOR of a bone the armature carries. Returned as a hash set; the callers walk the
    /// skeleton to keep its order.
    ///
    /// <para>The ancestors are what hold the carried bones in their hierarchy. <c>MeshGltf</c>'s armature
    /// build registers every '/'-split prefix of a joint's path as a node, so leaving an ancestor out would
    /// not remove it from the file — it would sit there stripped of its hash suffix and parked at an
    /// identity world. As a hash-named joint it stands where the subject binds it, and weight painted onto
    /// it meets the send check that names a bone outside the part's own table.</para>
    /// </summary>
    private static HashSet<uint> Ancestors(IReadOnlyList<SubjectBone> skeleton, HashSet<uint> posed,
        IReadOnlySet<uint> wanted)
    {
        var offered = new HashSet<uint>();
        foreach (var b in skeleton)
            if (!posed.Contains(b.Hash) && wanted.Contains(b.Hash))
                offered.Add(b.Hash);

        // Every path the armature will carry a hash-named joint for: the tail so far, and the geometry's own
        // bones as the skeleton names them. An ancestor of ANY of them is a node this glb writes regardless.
        var kept = new List<string>();
        foreach (var b in skeleton)
            if (offered.Contains(b.Hash) || posed.Contains(b.Hash)) kept.Add(b.Path);
        // One pass suffices: an ancestor of an ancestor of a kept bone is itself a prefix of that kept bone.
        foreach (var b in skeleton)
        {
            if (offered.Contains(b.Hash) || posed.Contains(b.Hash) || b.Path.Length == 0) continue;
            var prefix = b.Path + "/";
            foreach (var k in kept)
                if (k.StartsWith(prefix, StringComparison.Ordinal)) { offered.Add(b.Hash); break; }
        }
        return offered;
    }

    /// <summary>Where a combined session stands each bone of its included parts' own tables: the rest the
    /// FIRST part of <paramref name="leadFirst"/> to table the bone binds it at, composed with the placement
    /// that part is shown in — or, for a part posed at its prefab's scene rests (its context pose), the
    /// scene rest it is posed at. <paramref name="leadFirst"/> lists every included part's GAME skin with the
    /// lead part first, so a bone two parts bind differently stands where the lead binds it, and every other
    /// bone at its own part's bind. A bind that won't invert places nothing.</summary>
    internal static IReadOnlyDictionary<uint, Matrix4x4> TableRests(
        IReadOnlyList<(MeshSkin Skin, Matrix4x4? Shown, IReadOnlyList<Matrix4x4>? ContextPose)> leadFirst)
    {
        var rests = new Dictionary<uint, Matrix4x4>();
        foreach (var (skin, shown, contextPose) in leadFirst)
            for (int i = 0; i < skin.BoneCount && i < skin.BindPoses.Count; i++)
            {
                uint hash = skin.BoneHashes[i];
                if (rests.ContainsKey(hash)) continue;
                if (contextPose is not null && i < contextPose.Count) rests[hash] = contextPose[i];
                else if (Matrix4x4.Invert(skin.BindPoses[i], out var rest))
                    rests[hash] = shown is { } g ? rest * g : rest;
            }
        return rests;
    }

    /// <summary>The combined session's twin of <see cref="ExtraBones"/>: the bones of
    /// <paramref name="ownTables"/> — the UNION of the included parts' own bone tables — that no part's skin
    /// already lists, plus the ancestors that hold every carried bone (<see cref="Ancestors"/>). This glb
    /// ships ONE shared armature every part binds to, so a part sees the bones its neighbours own; the send
    /// check, not the armature, keeps each part to its own. A bone of an included table stands where
    /// <paramref name="tableRests"/> stands it (<see cref="TableRests"/>); an ancestor stands where the
    /// subject's skeleton rests it, under the placement of the part it was READ from, since this glb bakes no
    /// one uprighting of its own — each part carries its own.
    ///
    /// <para>"Poses" is read off each part's skin, so every part handed here must already list only the
    /// bones its geometry rides (<see cref="MeshSkin.WeightedOnly"/> reduces an edited part's re-read skin
    /// to that). A part whose skin still lists bones it does not ride leaves those to its stale worlds rather
    /// than to the subject's.</para></summary>
    internal static IReadOnlyList<MeshGltf.ExtraBone> CombinedExtraBones(IReadOnlyList<SubjectBone> skeleton,
        IReadOnlyList<MeshGltf.RiggedPart> parts, IReadOnlySet<uint> ownTables,
        IReadOnlyDictionary<uint, Matrix4x4>? tableRests = null)
    {
        var posed = new HashSet<uint>();
        foreach (var p in parts)
            foreach (var h in p.Skin.BoneHashes) posed.Add(h);
        var offered = Ancestors(skeleton, posed, ownTables);
        var extras = new List<MeshGltf.ExtraBone>();
        foreach (var b in skeleton)
            if (offered.Contains(b.Hash))
                extras.Add(new MeshGltf.ExtraBone(b.Hash, b.Path,
                    tableRests is not null && tableRests.TryGetValue(b.Hash, out var stood) ? stood
                    : b.Uprighting is { } m ? b.BindRest * m : b.BindRest));
        return extras;
    }

    /// <summary>
    /// Where a part sits in the combined session: the per-bone scene rest worlds to pose it at (null = its
    /// own bind rest) and the connector rests that go with them.
    ///
    /// <para>A part <paramref name="replaceable"/> answers false for — one no session can send back, because
    /// its Replace is gated — is CONTEXT in every session, so geometry and joints both export at the prefab's
    /// scene rests and a weapon sits at its mount. A REPLACEABLE part's bytes have to stay raw bind space for
    /// its compile to round-trip, so it takes NO pose at all: mesh and armature sit together at its own
    /// origin, whatever offset the prefab mounts it by. <paramref name="uprighting"/> excludes both — a baked
    /// part's geometry already carries its rest.</para>
    ///
    /// <para><paramref name="replaceable"/> is a delegate: answering it costs a bundle read, and only a part
    /// with a scene rig and no bake can reach a different answer.</para>
    ///
    /// <para>A part the game starts <paramref name="hidden"/> takes no pose either: the prefab's rest pose
    /// shrinks it out of sight, so it opens centred at full size in every session, gated or not
    /// (<see cref="Workbench.HiddenPart"/>).</para>
    /// </summary>
    internal static (IReadOnlyList<Matrix4x4>? ContextPose, IReadOnlyDictionary<string, Matrix4x4>? Connectors)
        CombinedPose(SceneRig? sceneRig, Matrix4x4? uprighting, Func<bool> replaceable, bool hidden = false) =>
        !hidden && uprighting is null && sceneRig?.BoneRestWorlds is { } restWorlds && !replaceable()
            // recover the connectors' true SCENE worlds for a posed part: their recorded rests are
            // bind-normalized by inverse(measured G), so composing G back undoes it
            ? (restWorlds, Composed(sceneRig.ConnectorRests, sceneRig.MeasuredRest))
            : (null, sceneRig?.ConnectorRests);

    /// <summary>Connector rests arrive in BIND space and the export composes them with the uprighting it
    /// applies. A part that takes NO uprighting — its geometry already carries the bake — needs that
    /// composition done here, or its connectors land a bake behind the same connectors on a stock
    /// part.</summary>
    private static IReadOnlyDictionary<string, Matrix4x4>? Composed(
        IReadOnlyDictionary<string, Matrix4x4>? rests, Matrix4x4? g)
    {
        if (rests is null || g is not { } m) return rests;
        var composed = new Dictionary<string, Matrix4x4>(rests.Count, StringComparer.Ordinal);
        foreach (var (prefix, rest) in rests) composed[prefix] = rest * m;
        return composed;
    }

    /// <summary>
    /// Scene-bone paths for an EDITED part's workspace skin, in its bone order — named from what the
    /// subject's parts collectively say, each part's <see cref="SceneRig.BonePaths"/> paired with that
    /// part's GAME skin in bone order (first rig to claim a hash wins).
    ///
    /// <para>A workspace glb carries the whole session's union armature, not just the part's own bones, so
    /// the part's own rig alone cannot name it — a bone another part owns is named by that part. A hash no
    /// rig names stays null: the export then falls back to the bone table, and to a flat
    /// <c>bone_&lt;hash8&gt;</c> node only when the table is empty too. Naming the same hash the same way
    /// for every part is what keeps one bone to one joint in the union armature.</para>
    /// </summary>
    internal static string?[] EditedScenePaths(MeshSkin editedSkin,
        IReadOnlyList<(MeshSkin Skin, IReadOnlyList<string>? BonePaths)> partRigs)
    {
        var byHash = new Dictionary<uint, string>();
        foreach (var (skin, bonePaths) in partRigs)
        {
            if (bonePaths is null) continue;
            for (int i = 0; i < skin.BoneCount && i < bonePaths.Count; i++)
                byHash.TryAdd(skin.BoneHashes[i], bonePaths[i]);
        }
        var named = new string?[editedSkin.BoneCount];
        for (int i = 0; i < editedSkin.BoneCount; i++)
            named[i] = byHash.GetValueOrDefault(editedSkin.BoneHashes[i]);
        return named;
    }

    /// <summary>The UV-guide file for a workspace texture PNG: <c>&lt;name&gt;.&lt;bundle&gt;.uvguide.png</c>
    /// beside it. The one naming rule shared by the producers and the texture-card "UV guide"
    /// action.</summary>
    public static string UvGuidePathFor(string texturePngPath) =>
        Path.ChangeExtension(texturePngPath, null) + ".uvguide.png";

    /// <summary>
    /// Per-texture UV guides: for every workspace texture PNG this part's renderer materials reference, plot
    /// the part's own sampling submeshes onto the texture's <c>.uvguide.png</c> sibling
    /// (<see cref="UvGuidePathFor"/>), sized from the texture itself. A submesh's islands land identically on
    /// every map of its material (one UV0). Merge-plot (<see cref="UvGuide.TryRenderMerge"/>): a texture
    /// sampled by several parts accumulates each part's islands as those parts materialize. Failures are
    /// logged per texture, never fatal to the part export.
    /// </summary>
    internal static void WriteTextureUvGuides(UnityMesh mesh, PartTextures partTex,
        IReadOnlyDictionary<string, string> pngByName, IProgress<string>? log, string part,
        Action<string>? onSelfWrite = null)
    {
        var byPng = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var subs = partTex.Submeshes;
        for (int s = 0; s < mesh.Submeshes.Count; s++)
        {
            var maps = s < subs.Count ? subs[s].AllMaps : null;
            if (maps is null) continue;
            foreach (var name in maps)
                if (pngByName.TryGetValue(name, out var png))
                    (byPng.TryGetValue(png, out var l) ? l : byPng[png] = new()).Add(s);
        }
        foreach (var (png, subIdx) in byPng)
        {
            try
            {
                int gw = UvGuide.DefaultSize, gh = UvGuide.DefaultSize;
                if (PngInfo.TrySize(png) is { } size) { gw = size.Width; gh = size.Height; }
                var guidePath = UvGuidePathFor(png);
                onSelfWrite?.Invoke(guidePath);
                if (UvGuide.TryRenderMerge(mesh, subIdx, gw, gh, guidePath))
                    log?.Report(CoreStrings.ExportUvGuideWritten(PartNames.Display(part),
                        Path.GetFileName(guidePath), gw, gh, subIdx.Count));
            }
            catch (Exception e)
            {
                log?.Report(CoreStrings.ExportUvGuideFailed(PartNames.Display(part), Path.GetFileName(png),
                    e.Message));
            }
        }
    }

    /// <summary>
    /// Build one texture's UV guide ON DEMAND — the map card's UV button must work before anything is
    /// materialized. The caller hands the samplers it read off the subject tree: each (lod0 mesh
    /// <c>m_Name</c>, its recipe mesh ADDRESS, submesh index, and the part's edited workspace glb when it has
    /// one) whose renderer material references the texture. Each mesh loads PREFERRING the modder's edited
    /// glb — the guide must show the UVs the mod ships, not the vanilla layout — falling back to the
    /// catalog-resolved game copy. Sampling submeshes merge-plot onto <paramref name="guidePath"/>, sized
    /// from the texture's own metadata. Returns null on success (≥1 mesh plotted), else the user-facing
    /// reason.
    /// </summary>
    public static string? BuildUvGuideOnDemand(GameVfs vfs,
        string textureName, string textureBundleId,
        IReadOnlyList<(string MeshName, string MeshAddress, int Submesh, string? ModdedGlb)> samplers, string guidePath,
        string channel = "TexCoord0", (int Width, int Height)? canvasSize = null)
    {
        if (samplers.Count == 0)
            return CoreStrings.UvGuideNoSampler(textureName);
        var reader = new BundleReader();
        var decCache = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        byte[]? Dec(string logical)
        {
            if (decCache.TryGetValue(logical, out var cached)) return cached;
            byte[]? bytes;
            try { bytes = vfs.TryDeobfuscateLogical(logical); } catch { bytes = null; }
            return decCache[logical] = bytes;
        }

        int gw = UvGuide.DefaultSize, gh = UvGuide.DefaultSize;
        if (canvasSize is { Width: > 0, Height: > 0 } size)
        { gw = size.Width; gh = size.Height; }
        else
        {
            var texDec = Dec(textureBundleId);
            if (texDec is not null && reader.GetTextureMeta(texDec, textureName) is { } meta
                && meta.Width > 0 && meta.Height > 0)
            { gw = meta.Width; gh = meta.Height; }
        }

        // the vanilla fallback: the game mesh the address loads, decoded out of its bundle
        UnityMesh? ResolveVanilla(string meshName, string address)
        {
            if (string.IsNullOrEmpty(address)) return null;
            var (bundle, which) = vfs.Catalog.TierMesh(address, null, 0);
            if (bundle is null) return null;
            var dec = Dec(bundle);
            if (dec is null) return null;
            var field = reader.GetMeshField(dec, meshName, which);
            return field is null ? null : UnityMesh.Decode(field);
        }

        return PlotUvGuide(samplers, gw, gh, textureName, guidePath, ResolveVanilla, channel);
    }

    /// <summary>The guide-rendering core, split out so the modded-vs-vanilla mesh choice is testable without
    /// a <see cref="GameVfs"/>. For each distinct mesh among <paramref name="samplers"/> it loads the
    /// geometry — PREFERRING the part's edited workspace glb (<c>ModdedGlb</c>) for every UV channel it
    /// carries, and using <paramref name="resolveVanilla"/> for an unedited part or a legacy edit that lacks
    /// the requested channel — then merge-plots
    /// its sampling submeshes onto <paramref name="guidePath"/> at
    /// <paramref name="gw"/>×<paramref name="gh"/>. The guide is rebuilt FRESH (prior file deleted) so an
    /// edit's new UV layout replaces the stale one instead of overlaying it. A submesh index past a
    /// merged-down edited mesh's submesh count is skipped, never a crash. Returns null on success (≥1 mesh
    /// plotted), else the user-facing reason.</summary>
    internal static string? PlotUvGuide(
        IReadOnlyList<(string MeshName, string MeshAddress, int Submesh, string? ModdedGlb)> samplers,
        int gw, int gh, string textureName, string guidePath,
        Func<string, string, UnityMesh?> resolveVanilla, string channel = "TexCoord0")
    {
        try { if (File.Exists(guidePath)) File.Delete(guidePath); } catch { /* rebuild overwrites/merges */ }

        int plotted = 0;
        int readable = 0;
        bool missingChannel = false;

        string Refuse(string message)
        {
            try { if (File.Exists(guidePath)) File.Delete(guidePath); } catch { }
            return message;
        }

        foreach (var group in samplers.GroupBy(s => s.MeshName, StringComparer.Ordinal))
        {
            UnityMesh? mesh = null;
            var moddedGlb = group.Select(s => s.ModdedGlb).FirstOrDefault(m => !string.IsNullOrEmpty(m));
            if (moddedGlb is not null)
            {
                try { mesh = MeshGltf.ImportGlb(moddedGlb, null); }
                catch
                {
                    if (channel == "TexCoord0")
                        return Refuse(CoreStrings.UvGuideEditUnreadable);
                    mesh = null;
                }
                if (channel == "TexCoord0" && mesh?.Has(channel) != true)
                    return Refuse(CoreStrings.UvGuideEditNoLayout);
            }
            // A legacy edit may predate higher-UV transport. It falls back to the game layout; a current
            // edit carries the channel and therefore stays authoritative for its own guide.
            if (mesh?.Has(channel) != true)
                mesh = resolveVanilla(group.Key, group.Select(s => s.MeshAddress).FirstOrDefault(a => !string.IsNullOrEmpty(a)) ?? "");
            if (mesh is null) continue;
            readable++;
            if (!mesh.Has(channel)) { missingChannel = true; continue; }
            if (UvGuide.TryRenderMerge(mesh, group.Select(s => s.Submesh).ToList(), gw, gh, guidePath, channel))
                plotted++;
        }
        if (plotted > 0) return null;
        if (channel == "TexCoord1" && missingChannel)
            return Catalog.Plural(readable, CoreStrings.UvGuideNoSecondUv_One(textureName),
                CoreStrings.UvGuideNoSecondUv_Other(textureName));
        if (channel == "TexCoord0" && missingChannel)
            return Catalog.Plural(readable, CoreStrings.UvGuideNoLayout_One(textureName),
                CoreStrings.UvGuideNoLayout_Other(textureName));
        return CoreStrings.UvGuideMeshesUnreadable(textureName);
    }

    /// <summary>Resolve a part's renderer-bound textures to their on-disk workspace PNGs. The file is named
    /// by the renderer PPtr's own pinned bundle through <see cref="TextureExport.BundleScopedName"/> — the
    /// single naming rule every producer of that folder shares, and the one the open's own texture pass
    /// writes under. There is no name-convention re-derivation: resolving name-only would miss every file and
    /// strip the rebuilt glb of its maps. A path that isn't on disk names its texture in
    /// <paramref name="missed"/>, never silently. Returns the part-level base/normal PNGs and the per-submesh
    /// (base, normal, RMO) set — the maps the Blender-facing glb embeds.</summary>
    internal static (string? BaseColor, string? Normal, List<(string?, string?, string?)> PerSubmesh) ResolvePartPngs(
        string texDir, string subjectSlug, PartTextures partTex, ICollection<string>? missed = null)
    {
        // one resolution per exact resource; the name-only fallback remains for old SubmeshMaps rows.
        var resolved = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in partTex.All)
        {
            // Only the maps the glb embeds are resolved: base colour, normal and RMO. A material's other
            // maps — the toon ramp above all — never exist as workspace PNGs, so resolving them here
            // reported a "missing" file per material on every open for maps the export never ships.
            if (!(t.IsBaseColor || t.IsNormal || t.IsRmo)) continue;
            // a null bundle folds to the deterministic "_" segment (as the producers do); that file was never
            // written, so File.Exists is false and the miss is named below
            var file = Path.Combine(texDir, WorkspaceTextureName(partTex, t, subjectSlug));
            if (File.Exists(file)) resolved[ResourceKey(t)] = file;
            else
            {
                resolved[ResourceKey(t)] = null;
                missed?.Add(t.Name);
            }
        }
        string? Png(TexTarget? target, string? name)
        {
            var selected = target ?? partTex.All.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal));
            return selected.Name is not null && resolved.TryGetValue(ResourceKey(selected), out var file)
                ? file : null;
        }
        var perSubmesh = partTex.Submeshes
            .Select(sm => (Png(sm.BaseColorTarget, sm.BaseColor), Png(sm.NormalTarget, sm.Normal),
                Png(sm.RmoTarget, sm.Rmo)))
            .ToList<(string?, string?, string?)>();
        var firstBase = partTex.All.FirstOrDefault(t => t.IsBaseColor);
        var firstNormal = partTex.All.FirstOrDefault(t => t.IsNormal);
        return (Png(firstBase.Name is null ? null : firstBase, firstBase.Name),
                Png(firstNormal.Name is null ? null : firstNormal, firstNormal.Name), perSubmesh);
    }

    /// <summary>Resolve the full installed material inventory to property-keyed transport rows. Primitive
    /// projection follows the renderer rule without truncating the inventory: a short material list repeats
    /// its last position across remaining primitives, while surplus positions carry a null primitive.</summary>
    /// <param name="primitiveCount">The primitives the session opens — an edited part's own submesh count,
    /// which may exceed the stock material list; null projects over the stock mesh's submeshes.</param>
    /// <param name="stockIndexCounts">The stock mesh's index count per submesh, which says which material
    /// positions draw at all; null treats every stock position as drawable.</param>
    internal static IReadOnlyList<TextureTransportSource> ResolveTextureTransport(string texDir,
        string subjectSlug, string meshName, PartTextures partTex,
        IReadOnlyDictionary<string, bool?>? srgb = null, ICollection<string>? missed = null,
        int? primitiveCount = null, IReadOnlyList<int>? stockIndexCounts = null)
    {
        var materials = partTex.Materials ?? Array.Empty<MaterialTextureBindings>();
        if (materials.Count == 0) return Array.Empty<TextureTransportSource>();
        int stockSubmeshCount = partTex.Submeshes.Count;
        int materialCount = materials.Max(material => material.MaterialIndex) + 1;
        // A material position fires only where the stock mesh gives it a submesh with indices; past the
        // stock submesh table it is surplus inventory. Unknown counts keep the older answer: every stock
        // position draws.
        bool Drawable(int position) => position < stockSubmeshCount
            && (stockIndexCounts is null || position >= stockIndexCounts.Count || stockIndexCounts[position] > 0);
        // Every primitive the session opens lands on one material position by the shared fold (see
        // MaterialFold): its own below the material count, the last drawable one past it.
        var primitivesByMaterial = new Dictionary<int, List<int?>>();
        for (int primitive = 0; primitive < (primitiveCount ?? stockSubmeshCount); primitive++)
        {
            int position = MaterialFold.MaterialPosition(primitive, materialCount, Drawable);
            if (position < 0) continue;
            if (!primitivesByMaterial.TryGetValue(position, out var owned))
                primitivesByMaterial[position] = owned = new List<int?>();
            owned.Add(primitive);
        }
        var result = new List<TextureTransportSource>();
        foreach (var material in materials)
        {
            if (!primitivesByMaterial.TryGetValue(material.MaterialIndex, out var primitives))
                primitives = new List<int?> { null };
            bool drawable = Drawable(material.MaterialIndex);

            foreach (var binding in material.Textures)
            {
                var texture = binding.Texture;
                if (texture.IsRamp || texture.Bundle is null) continue;
                string png = Path.Combine(texDir,
                    WorkspaceTextureName(partTex, texture, subjectSlug));
                // A picture this run could not put on disk is named to the caller and still keeps its row:
                // the glb writer finds nothing to read there, and the record beside the file then names the
                // slot as not sent, which is what lets a send back leave the slot as it is.
                if (!File.Exists(png)) missed?.Add(texture.Name);
                var input = texture.IsBaseColor ? TargetInputKind.BaseColor
                    : texture.IsNormal ? TargetInputKind.Normal
                    : texture.IsRmo ? TargetInputKind.Rmo
                    : texture.IsBlend ? TargetInputKind.Blend
                    : TargetInputKind.Texture;
                var kind = UvGuide.MapKindFor(input);
                bool? colorSpace = srgb is not null && srgb.TryGetValue(png, out var known) ? known : null;
                foreach (var primitive in primitives)
                    result.Add(new TextureTransportSource(meshName, material.MaterialIndex, primitive,
                        binding.ShaderProperty, kind, png, texture.Name, texture.Bundle, texture.PathId,
                        colorSpace, TexCoord: UvGuide.TexCoordIndex(input), Drawable: drawable));
            }
        }
        return result;
    }

    private static string ResourceKey(TexTarget texture) =>
        $"{texture.Bundle}\u001f{texture.PathId}\u001f{(texture.PathId == 0 ? texture.Name : "")}";

    /// <summary>The stable workspace name, extended with path id only when this inventory contains another
    /// exact resource with the same bundle and name.</summary>
    private static string WorkspaceTextureName(PartTextures part, TexTarget texture, string subject) =>
        part.All.Any(other => other.PathId != texture.PathId
            && string.Equals(other.Bundle, texture.Bundle, StringComparison.OrdinalIgnoreCase)
            && string.Equals(other.Name, texture.Name, StringComparison.Ordinal))
            ? TextureExport.BundleScopedName(texture.Bundle ?? "", texture.Name, subject, texture.PathId)
            : TextureExport.BundleScopedName(texture.Bundle ?? "", texture.Name, subject);

    private static string Safe(string s) =>
        string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '_'));
}
