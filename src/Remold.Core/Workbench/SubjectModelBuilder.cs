using System;
using System.Collections.Generic;
using System.Linq;
using Remold.Core.Bundles;
using Remold.Core.Export;
using Remold.Core.Materials;
using Remold.Core.Model;

namespace Remold.Core.Workbench;

/// <summary>
/// Builds one <see cref="SubjectModel"/> — the read-only Outfit Workbench's whole picture of a subject.
/// Pure and synchronous: the view-model calls it OFF the UI thread and assigns the immutable result whole.
///
/// <para><b>Recipe-first.</b> Parts, materials, and skeleton come from the subject's assembly prefab via its
/// <see cref="SubjectScope"/>, using the same slot-match the renderer-first texture tier uses, so the tree
/// reflects what the game loads, CAB-exact, independent of what the project materialized. No assembly
/// prefab for the stem ⇒ a part-less model with a loud Problems note; the build never throws.</para>
///
/// <para><b>Loud, order-preserving.</b> Material order IS the submesh binding — an empty renderer slot
/// (PPtr 0:0) becomes a placeholder material <c>""</c> and is never dropped or reordered. Every resolution
/// failure surfaces as a per-node problem AND rolls up into <see cref="SubjectModel.Problems"/>.</para>
///
/// <para>Deobfuscated bundles are memoized for the build's duration, reusing the same byte[] reference so
/// <see cref="BundleReader"/>'s parse cache hits. No texture pixels or mesh vertices are decoded here.</para>
/// </summary>
public static partial class SubjectModelBuilder
{
    /// <summary>The subject-level problem for a prefab that resolved and yielded no usable renderer slot.
    /// Distinct from the absent-prefab sentence, because the two send the reader to different places.</summary>
    public const string NoReadableParts =
        "No readable parts in this subject's assembly prefab. Its renderer slots carry no mesh this app can read.";

    /// <param name="catalog">the game's parsed catalog (address → bundle + dependency closures).</param>
    /// <param name="tryDeobfuscate">logical-bundle → plain bytes (null when absent/unreadable). Its
    /// <see cref="GameFileHeldException"/> is the one failure that throws out of the build.</param>
    /// <param name="outfit">the subject's outfit/model (its <see cref="Outfit.Stem"/> + mesh prefix).</param>
    /// <param name="character">the character's internal key (rendered friendly by the VM, never shown raw).</param>
    public static SubjectModel Build(
        CatalogIndex catalog, Func<string, byte[]?> tryDeobfuscate, Outfit outfit, string character)
    {
        var model = Read(catalog, tryDeobfuscate, outfit, character);
        // An item read by a route can hold renderers, meshes, materials and images of any name, where a
        // roster outfit's are its own. The roster's content policy covers each of those names too.
        return outfit.Route is null ? model : WithoutBlockedNames(model, outfit, tryDeobfuscate);
    }

    /// <summary>The content policy (<see cref="RosterBlacklist"/>) on what a routed item holds: a part whose
    /// renderer, part name, mesh address or mesh is blocked is no part, a tier of such a name is no tier, a
    /// blocked material stands as an empty position so the order of the rest holds, and a blocked image is no
    /// map. Silent, as every use of that list is.</summary>
    private static SubjectModel WithoutBlockedNames(SubjectModel model, Outfit outfit,
        Func<string, byte[]?> tryDeobfuscate)
    {
        static bool Blocked(string? name) => name is { Length: > 0 } && RosterBlacklist.IsBlacklisted(name);

        // A prefab's part is named after its renderer, so the mesh it draws is asked for its own name. A
        // scene's and a single mesh's parts are named after their meshes already.
        bool namedByMesh = outfit.Route is { IsScene: true } or { MeshPathId: not 0 };
        var bytes = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        BundleReader? reader = null;
        bool MeshBlocked(SubjectPart part)
        {
            if (namedByMesh || part.MeshBundle is not { } bundle || part.MeshPathId == 0) return false;
            if (!bytes.TryGetValue(bundle, out var plain))
            {
                try { plain = tryDeobfuscate(bundle); }
                catch (Exception e) when (e is not GameFileHeldException) { plain = null; }
                bytes[bundle] = plain;
            }
            return plain is not null
                && (reader ??= new BundleReader()).MeshHead(plain, part.MeshPathId, part.MeshFile) is { } head
                && Blocked(head.Name);
        }

        SubjectMaterial Clean(SubjectMaterial material) =>
            material.IsPlaceholder ? material
            : Blocked(material.Name) ? new SubjectMaterial("", 0, null, Array.Empty<SubjectMap>())
            : material.Maps.Any(map => Blocked(map.TextureName))
                ? material with { Maps = material.Maps.Where(map => !Blocked(map.TextureName)).ToList() }
                : material;

        var parts = new List<SubjectPart>(model.Parts.Count);
        bool changed = false;
        foreach (var part in model.Parts)
        {
            if (Blocked(part.SlotName) || Blocked(part.Token) || Blocked(part.MeshAddress) || MeshBlocked(part))
            {
                changed = true;
                continue;
            }
            var materials = part.Materials.Select(Clean).ToList();
            var tiers = part.SiblingTiers?.Where(tier => !Blocked(tier.SlotName) && !Blocked(tier.MeshAddress)).ToList();
            bool same = materials.SequenceEqual(part.Materials)
                && (tiers?.Count ?? 0) == (part.SiblingTiers?.Count ?? 0);
            if (same) { parts.Add(part); continue; }
            changed = true;
            parts.Add(part with { Materials = materials, SiblingTiers = tiers });
        }
        return changed ? model with { Parts = parts } : model;
    }

    private static SubjectModel Read(
        CatalogIndex catalog, Func<string, byte[]?> tryDeobfuscate, Outfit outfit, string character)
    {
        // a scene and a single mesh are no prefab: their own reads build the model
        if (outfit.Route is { IsScene: true }) return BuildScene(tryDeobfuscate, outfit, character);
        if (outfit.Route is { MeshPathId: not 0 }) return BuildMesh(tryDeobfuscate, outfit, character);

        var problems = new List<string>();

        var cache = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        byte[]? Deobfuscate(string logical)
        {
            if (cache.TryGetValue(logical, out var hit)) return hit;
            byte[]? bytes;
            // A held file throws through: a model built without it would be memoized as the subject's
            // answer, short the parts that file holds.
            try { bytes = tryDeobfuscate(logical); } catch (Exception e) when (e is not GameFileHeldException) { bytes = null; }
            return cache[logical] = bytes;
        }

        // ---- locate the subject's assembly prefabs (the scope's formula-priority candidate order) ----
        // Fight/Dorm coats, props and shadow rigs live in stem-SIBLING roots, not the stem's own prefab, so
        // take EVERY scope candidate and merge their slots rather than the first that parses.
        var scope = SubjectScope.Build(catalog, Deobfuscate, outfit);
        // The scope's own reader, not a second one: the scope's CAB walk and the reads below open the same
        // bundles, and two readers means each of them parses every one of them again. Per-operation and
        // single-threaded either way, which is the scope's own rule.
        var reader = scope.Reader;
        var candidates = scope.Candidates.Select(c => new Candidate(c.Bundle, c.Dec, c.Prefab)).ToList();

        if (candidates.Count == 0)
        {
            // Two different failures, said apart: a prefab that was THERE and yielded no readable slot is a
            // gap in what this app can read, and saying "no prefab" about it sends the modder hunting an
            // asset that exists. Only a subject nothing resolved for gets the absent-prefab sentence.
            problems.Insert(0, scope.DeclinedRoot
                ? NoReadableParts
                : "No assembly prefab found for this subject. Its parts can't be read.");
            problems.AddRange(scope.Problems);
            return new SubjectModel(character, outfit.Stem, SubjectSource.Prefab,
                Array.Empty<SubjectPart>(), Skeleton: null, problems,
                PartsPoolAlone: outfit.PartsPoolAlone);
        }

        var primary = candidates[0];   // the highest-priority candidate — the skeleton and part-priority baseline

        // ---- skeleton (rig under the PRIMARY prefab's container root) ----
        // Scoped to that root's own subtree: a bundle shipping a second root ships a second copy of the
        // rig, and pooling both would make every bone name a duplicate (see PrefabRig.Subtree).
        // Exclude the non-bone Transforms every prefab also carries: the container root and each
        // renderer-slot GameObject (× LOD tiers). Exclusion is by NAME; a name two Transforms carry costs
        // the SKELETON (null + the read's own loud sentence) rather than dropping the second one silently.
        // The degradation stops there: the skeleton is one display node, and the parts stand without it —
        // which is why the sentence rides SkeletonProblem, its own channel, and never Problems.
        var rigExclude = new HashSet<string>(StringComparer.Ordinal) { primary.Prefab.RootName };
        foreach (var s in primary.Prefab.Slots) rigExclude.Add(s.Name);
        SubjectSkeleton? skeleton = PrefabRig.TryRead(reader, primary.Dec, primary.Prefab.RootName,
            rigExclude, out var rigProblem);
        string? skeletonProblem = skeleton is null
            ? rigProblem ?? "Skeleton structure unavailable. The assembly prefab carried no "
                + "readable rig hierarchy for this subject."
            : null;

        // recipe leaf name → mesh addressable, PER candidate (a part's mesh address comes from its OWNING
        // candidate's recipe, not the primary's).
        for (int i = 0; i < candidates.Count; i++)
        {
            var byLeaf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in candidates[i].Prefab.Recipe)
                if (!byLeaf.ContainsKey(Leaf(e.SlotPath))) byLeaf[Leaf(e.SlotPath)] = e.MeshAddress;
            // and each slot's geometry, once — see Candidate.GeometryByPathId
            var geometry = new Dictionary<long, SlotGeometry>(candidates[i].Prefab.Slots.Count);
            foreach (var s in candidates[i].Prefab.Slots)
                geometry[s.PathId] = GeometryOf(catalog, byLeaf.GetValueOrDefault(s.Name, ""), s);
            candidates[i] = candidates[i] with { MeshAddressByLeaf = byLeaf, GeometryByPathId = geometry };
        }

        // The dorm visibility lists come from the SCOPE, not from this candidate list: the context copies of
        // one stem share a root name, so the candidate dedupe keeps only one of them, and the components
        // ride whichever copy the game authored them on. The scope unions every prefab it parsed.
        var visibilityByNode = scope.VisibilityOverrides;
        VisibilityOverride VisibilityOf(string slotName) =>
            visibilityByNode.TryGetValue(slotName, out var v) ? v : VisibilityOverride.None;

        // every slot name across ALL parsed candidates — a recipe entry pointing outside this set is an orphan
        var allSlotNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
            foreach (var s in c.Prefab.Slots) allSlotNames.Add(s.Name);

        // Slot-level ownership (see SlotIsOwned). A dropped foreign-prefixed sibling slot is CORRECTLY
        // absent — another subject's part — so it earns no Problems entry: the loudness invariant is about
        // OUR failures to resolve OUR parts.
        bool OwnsSlot(Candidate c, string slotName) => SlotIsOwned(c.Prefab.RootName, slotName, outfit);

        // ---- parts: UNION the renderer slots across candidates, ONE part per token ----
        // Fight/Dorm variants stay distinct parts. Slots and tokens come from the SHARED OwnedMeshSlots +
        // TokenRule pair the Pick roster reads, so the two can't drift.
        var ownedSlots = new List<(int Candidate, PrefabSlot Slot)>();
        for (int i = 0; i < candidates.Count; i++)
            foreach (var s in OwnedMeshSlots(candidates[i].Prefab, outfit))
                ownedSlots.Add((i, s));
        var tokenOf = TokenRule(ownedSlots.Select(o => o.Slot.Name), outfit.MeshPrefix, problems);

        var specs = new List<PartSpec>();
        foreach (var g in ownedSlots.GroupBy(o => tokenOf(o.Slot.Name), StringComparer.OrdinalIgnoreCase))
        {
            // The owner is whoever carries the token's lod0 tier, and only then the highest-priority
            // candidate: the fold pools every candidate, so a variant lod0 can live in a LATER candidate
            // than the bare tier it absorbed. Candidate-first would crown the tier slot and the part would
            // lose the mesh it is actually made of.
            var pick = g.OrderBy(o => MeshName.Lod(o.Slot.Name) == "lod0" ? 0 : 1)
                        .ThenBy(o => o.Candidate).First();
            var cand = candidates[pick.Candidate];
            // representative = the token's lod0 slot; fall back to the slot the token was found on, since
            // FindSlot re-derives the raw token and misses the part-less token fallback
            var slot = RendererResolver.FindSlot(cand.Prefab, outfit.MeshPrefix, g.Key) ?? pick.Slot;
            specs.Add(new PartSpec(g.Key, cand, slot, Problem: null));
        }

        // recipe entries whose slot leaf matches NO slot in ANY candidate: never silently dropped — a loud
        // placeholder row plus a subject Problems entry
        var orphanLeaves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cand in candidates)
        {
            foreach (var e in cand.Prefab.Recipe)
            {
                var leaf = Leaf(e.SlotPath);
                if (!OwnsSlot(cand, leaf)) continue;   // sibling's own foreign recipe row → not our orphan
                if (allSlotNames.Contains(leaf) || !orphanLeaves.Add(leaf)) continue;
                var token = MeshName.Part(leaf, outfit.MeshPrefix);
                if (string.IsNullOrEmpty(token)) token = leaf;   // orphan fallback = the leaf itself
                var msg = $"Recipe entry '{leaf}' has no renderer slot. Its part can't be shown yet.";
                problems.Add(msg);
                specs.Add(new PartSpec(token, cand, Slot: null, Problem: msg));
            }
        }

        // filled by ResolveSlotMaterials as each material is READ — see the MaterialBundles note below
        var materialBundles = new HashSet<string>(StringComparer.Ordinal);

        var parts = new List<SubjectPart>(specs.Count);
        foreach (var spec in specs.OrderBy(p => p.Token, StringComparer.OrdinalIgnoreCase))
        {
            var cand = spec.Owner;
            if (spec.Slot is null)
            {
                parts.Add(new SubjectPart(spec.Token, SlotName: "", MeshAddress: "",
                    Materials: Array.Empty<SubjectMaterial>(), SourceRoot: cand.Prefab.RootName, Problem: spec.Problem));
                continue;
            }
            var meshAddress = cand.MeshAddressByLeaf.TryGetValue(spec.Slot.Name, out var addr) ? addr : "";

            // Candidates can serialize DIFFERENT m_Materials for one renderer slot, and every reader —
            // the tree, the Edit page, the build — has to consume the same arrays or they disagree about
            // which material a submesh binds. One candidate supplies all of this part's arrays: the one
            // they agree on, or the one whose array fills another's empty slots (the game draws no
            // material at an empty slot, so the filled array is right wherever either is). Where they
            // genuinely differ, the highest-priority candidate stands and the part is marked: only a Build
            // acting on it can say which configuration the modder is looking at.
            var holders = candidates.OrderBy(c => ReferenceEquals(c, cand) ? 0 : 1)
                .Select(c => (Cand: c, Slots: OwnedMeshSlots(c.Prefab, outfit)
                    .Where(s => tokenOf(s.Name).Equals(spec.Token, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(s => s.Name, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal)))
                .Where(h => h.Slots.Count > 0).ToList();
            var arraysByHolder = holders
                .Select(h => (IReadOnlyDictionary<string, IReadOnlyList<TierMaterialRef>>)h.Slots
                    .ToDictionary(kv => kv.Key,
                        kv => (IReadOnlyList<TierMaterialRef>)TierMaterialIdentities(scope, h.Cand.Bundle, kv.Value),
                        StringComparer.Ordinal))
                .ToList();
            var (chosen, ambiguousMaterials) = ReconcileMaterialArrays(arraysByHolder);

            // the chosen candidate's array for one of the part's slots; a slot only the others carry falls
            // back to the same three rules among the candidates that do carry it
            IReadOnlyList<TierMaterialRef>? ChosenMaterials(string slotName)
            {
                if (holders.Count == 0) return null;
                if (arraysByHolder[chosen].TryGetValue(slotName, out var own)) return own;
                var carriers = Enumerable.Range(0, holders.Count)
                    .Where(i => arraysByHolder[i].ContainsKey(slotName)).ToList();
                if (carriers.Count == 0) return null;
                var only = carriers
                    .Select(i => (IReadOnlyDictionary<string, IReadOnlyList<TierMaterialRef>>)
                        new Dictionary<string, IReadOnlyList<TierMaterialRef>>(StringComparer.Ordinal)
                        { [slotName] = arraysByHolder[i][slotName] })
                    .ToList();
                var (pick, ambiguousHere) = ReconcileMaterialArrays(only);
                ambiguousMaterials |= ambiguousHere;
                return arraysByHolder[carriers[pick]][slotName];
            }

            // the representative slot's own materials are read from the same candidate, so a part's lod0
            // and its reduced tiers cannot state different material identities for one region
            var lod0Owner = holders.Count > 0 && holders[chosen].Slots.TryGetValue(spec.Slot.Name, out var own0)
                ? (Cand: holders[chosen].Cand, Slot: own0)
                : (Cand: cand, Slot: spec.Slot);
            var materials = ResolveSlotMaterials(
                scope, reader, Deobfuscate, lod0Owner.Cand.Bundle, lod0Owner.Cand.Dec, lod0Owner.Slot,
                spec.Token, outfit, problems, materialBundles);

            // smr-body mesh identity: a slot whose geometry is its serialized renderer mesh (no recipe
            // address, or one the catalog does not resolve — see GeometryOf) resolves its CAB to the owning
            // scope bundle here, so the part carries bundle+path-id down to the exporter. A CAB nothing in
            // scope provides is a LOUD per-part problem, not a blank. A slot backed neither way keeps the
            // recipe's answer as it stands, dead address included, so the build's own refusal names it.
            string? partProblem = null;
            var geometry = cand.GeometryByPathId[spec.Slot.PathId];
            if (geometry == SlotGeometry.Serialized) meshAddress = "";
            var (meshBundle, meshPathId) = geometry == SlotGeometry.Serialized
                ? ResolveSlotMesh(scope, cand, spec.Slot.Mesh!, spec.Token, problems, out partProblem)
                : (null, 0L);

            // The part's OTHER tier slots (same token) for the prefab-exact LOD fan-out, single-sourced off
            // the SAME TokenRule grouping that claims the representative, so a part's tiers can't drift
            // between the tree and the exporter — variant fold included, so …_cloth2_lod1 lands on the
            // variant part owning …_cloth2_lod0_Fight instead of becoming its own part. Gathered across ALL
            // candidates, since a folded tier can sit in a different prefab from its lod0; each tier reads
            // its mesh identity from ITS OWN candidate. A slot name repeated across candidates is taken
            // ONCE, owning candidate first — the owner holds the lod0, so its copy is the real one. Same
            // OwnedMeshSlots gate as the part union: a filler slot carries no mesh to fan out.
            var tierNames = new HashSet<string>(StringComparer.Ordinal) { spec.Slot.Name };
            var siblingTiers = new List<RecipeTierSlot>();
            foreach (var tierCand in candidates.OrderBy(c => ReferenceEquals(c, cand) ? 0 : 1))
                foreach (var x in OwnedMeshSlots(tierCand.Prefab, outfit))
                {
                    if (!tokenOf(x.Name).Equals(spec.Token, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!tierNames.Add(x.Name)) continue;
                    var tierAddr = tierCand.MeshAddressByLeaf.GetValueOrDefault(x.Name, "");
                    // each tier's shadow-pass flag and visibility override are its OWN node's: the tiers are
                    // separate draws, and the dorm lists name them one tier at a time. A tier the same
                    // GeometryOf rule backs neither way is not a tier: the prefab names a detail level the
                    // install ships no mesh for, so there is no draw for a mod to cover and nothing to
                    // report — the part stands on the tiers that exist.
                    switch (tierCand.GeometryByPathId[x.PathId])
                    {
                        case SlotGeometry.RecipeResolved:
                            siblingTiers.Add(new RecipeTierSlot(x.Name, tierAddr, CastsShadows: x.CastsShadows,
                                Visibility: VisibilityOf(x.Name), RendererBundle: tierCand.Bundle,
                                RendererPathId: x.PathId,
                                Materials: ChosenMaterials(x.Name)
                                    ?? TierMaterialIdentities(scope, tierCand.Bundle, x)));
                            break;
                        case SlotGeometry.Serialized:
                            var (tb, tp) = ResolveSlotMesh(scope, tierCand, x.Mesh!, spec.Token, problems, out _);
                            siblingTiers.Add(new RecipeTierSlot(x.Name, "", tb, tp, x.CastsShadows,
                                VisibilityOf(x.Name), tierCand.Bundle, x.PathId,
                                ChosenMaterials(x.Name)
                                    ?? TierMaterialIdentities(scope, tierCand.Bundle, x)));
                            break;
                    }
                }
            // Mirror the exporter's whole-part texture miss: a part whose real materials ALL resolved cleanly
            // yet bind ZERO texture maps will export untextured, so flag it for the tree's ⚠ badge. A part
            // with any bound map, any resolution problem, or only placeholder slots is not this case.
            string? noTexProblem = null;
            if (materials.All(m => m.Maps.Count == 0)
                && materials.All(m => m.Problem is null)
                && materials.Any(m => !m.IsPlaceholder))
                noTexProblem = "No textures: this part's prefab material(s) bind no texture maps. It will export untextured.";
            parts.Add(new SubjectPart(spec.Token, spec.Slot.Name, meshAddress, materials,
                SourceRoot: cand.Prefab.RootName, Problem: partProblem ?? noTexProblem, SiblingTiers: siblingTiers,
                MeshBundle: meshBundle, MeshPathId: meshPathId,
                IsStatic: spec.Slot.Renderer == SlotRenderer.Static,
                CastsShadows: spec.Slot.CastsShadows,
                Visibility: VisibilityOf(spec.Slot.Name),
                RendererBundle: cand.Bundle, RendererPathId: spec.Slot.PathId,
                AmbiguousMaterials: ambiguousMaterials,
                Pose: RigPoseOf(scope, cand, spec.Slot)));
        }

        // Defensive: renderer slots existed but nothing became a part — loud rather than a silent empty
        // tree. Unreachable while SlotToken gives every slot a token, so it's a net, not a live path.
        if (parts.Count == 0 && candidates.Any(c => c.Prefab.Slots.Count > 0))
            problems.Add("The assembly prefab has renderer slots but none resolved to a part. Nothing to show.");

        // the scope accrues problems lazily — fold them in last so none are lost
        problems.AddRange(scope.Problems);

        // The bundles this model was PARSED out of, for a caller that has to notice one being rewritten in
        // place: the candidates, not the scope — the scope opens bundles speculatively (every closure entry
        // gets a prefab parse attempt, and the CAB walk opens more), and a bundle that yielded no prefab
        // shaped nothing here. Recording those instead would re-measure rows for content they never read.
        // PLUS the visibility contributors: the candidate dedupe keeps one copy per root name while the
        // dorm lists ride whichever context copy the game authored them on, so a contributing copy can
        // shape every part's withheld marker without being a candidate at all.
        var prefabBundles = candidates.Select(c => c.Bundle)
            .Concat(scope.VisibilityContributors)
            .Distinct(StringComparer.Ordinal).ToList();

        return new SubjectModel(character, outfit.Stem, SubjectSource.Prefab,
            parts, skeleton, problems, PrimaryRoot: primary.Prefab.RootName, PrimaryBundle: primary.Bundle,
            SkeletonProblem: skeletonProblem, PrefabBundles: prefabBundles,
            // sorted rather than read-ordered: the set is what a caller uses, and part order is not a fact
            // worth pinning tests to
            MaterialBundles: materialBundles.OrderBy(b => b, StringComparer.Ordinal).ToList(),
            PartsPoolAlone: outfit.PartsPoolAlone);
    }

    /// <summary>The candidate's renderer slots that can become parts: OWNED (<see cref="SlotIsOwned"/>) and
    /// carrying SOME mesh identity — a recipe row addressing the slot, or a serialized renderer mesh. A slot
    /// with neither is game filler (the combat copies' empty <c>HPMesh</c>) that can never materialize, so
    /// it is CORRECTLY absent from the part union, not a resolution failure. A mesh in Unity's BUILT-IN
    /// resources (a shadow-blob or glow quad) counts as no mesh: those archives ship with the engine, not
    /// in the game's corpus, so nothing can read or replace them and the slot can never be a part. The ONE
    /// gate <see cref="Build"/>'s union and <see cref="OwnedSlotTokens"/> enumerate, in prefab slot
    /// order.</summary>
    internal static List<PrefabSlot> OwnedMeshSlots(CharacterPrefab prefab, Outfit outfit)
    {
        var recipeLeaves = prefab.Recipe.Select(e => Leaf(e.SlotPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return prefab.Slots
            .Where(s => SlotIsOwned(prefab.RootName, s, outfit)
                     && (recipeLeaves.Contains(s.Name) || (s.Mesh is not null && !IsBuiltinMesh(s.Mesh))))
            .ToList();
    }

    /// <summary><see cref="SlotIsOwned(string, string, Outfit)"/> on the slot itself: the root-name clause
    /// claims only a renderer that sits under the root's own Transform (<see cref="PrefabSlot.InRoot"/>).
    /// In a bundle shipping several container roots — a support team's three members, a weapon beside
    /// its ammunition — a sibling root's renderers share the file but are that sibling's parts, and a
    /// name-only clause would hand every member all three members. The prefix clause is unchanged: a
    /// slot named for this subject is this subject's wherever it hangs.</summary>
    internal static bool SlotIsOwned(string candidateRoot, PrefabSlot slot, Outfit outfit) =>
        (slot.InRoot && string.Equals(candidateRoot, outfit.Stem, StringComparison.Ordinal))
        || slot.Name.StartsWith(outfit.MeshPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a serialized mesh reference points into one of Unity's engine-shipped archives
    /// rather than a game bundle.</summary>
    private static bool IsBuiltinMesh(Bundles.PrefabMeshRef mesh) =>
        mesh.Cab is { } cab
        && (cab.Equals("unity default resources", StringComparison.OrdinalIgnoreCase)
            || cab.Equals("unity_builtin_extra", StringComparison.OrdinalIgnoreCase)
            || cab.EndsWith("/unity default resources", StringComparison.OrdinalIgnoreCase)
            || cab.EndsWith("/unity_builtin_extra", StringComparison.OrdinalIgnoreCase));

    /// <summary>The subject's token rule as one function: slot name → part token, i.e.
    /// <see cref="SlotTokens"/> with <see cref="VariantFold"/> applied. Built once per subject over ALL its
    /// owned slots, since both the fold and the foreign-prefix rule are whole-subject questions, then read
    /// by the part union, the tier grouping, and <see cref="OwnedSlotTokens"/> — so the workbench tree and
    /// the Pick roster can't disagree about what the parts are.</summary>
    private static Func<string, string> TokenRule(IEnumerable<string> ownedSlotNames, string meshPrefix,
        List<string>? problems = null)
    {
        var names = ownedSlotNames.ToList();
        var slotToken = SlotTokens(names, meshPrefix);
        var fold = VariantFold(names, slotToken);
        return name =>
        {
            var token = slotToken(name);
            return fold.TryGetValue(token, out var into) ? into : token;
        };
    }

    /// <summary>The variant fold: bare part token → the outfit-state variant token whose LOD tiers it is
    /// really part OF. Some parts ship their lod0 tier ONLY under a variant name (<c>…_cloth2_lod0_Fight</c>
    /// plus <c>…_cloth2_lod1</c>, no plain <c>…_cloth2_lod0</c>). <see cref="MeshName.Part"/> keeps the
    /// variant suffix, so those derive different tokens and the bare one would enter the roster as a phantom
    /// part owning no mesh.
    ///
    /// <para>Rule: a token with no variant suffix, owning NO lod0-tier slot, whose base has EXACTLY ONE
    /// variant sibling that DOES own one, is not a part — its slots are extra LOD tiers of that sibling. A
    /// token that owns a lod0 tier is always a part, so two real garments stay two parts. Nothing folds when
    /// no variant sibling owns a lod0 tier, and nothing when TWO do: which garment the tier belongs to is
    /// then unknowable from the names.</para></summary>
    private static Dictionary<string, string> VariantFold(IEnumerable<string> ownedSlotNames,
        Func<string, string> slotToken)
    {
        // token → does it own a lod0-tier slot? (the variant's lod0 is INFIXED: …_lod0_Fight)
        var ownsLod0 = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ownedSlotNames)
        {
            var token = slotToken(name);
            var isLod0 = MeshName.Lod(name) == "lod0";
            ownsLod0[token] = ownsLod0.TryGetValue(token, out var had) ? had || isLod0 : isLod0;
        }

        var fold = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (token, hasLod0) in ownsLod0)
        {
            if (hasLod0 || MeshName.SplitVariant(token).Variant is not null) continue;
            string? only = null;
            bool ambiguous = false;
            foreach (var (other, otherHasLod0) in ownsLod0)
            {
                if (!otherHasLod0) continue;
                var (otherBase, otherVariant) = MeshName.SplitVariant(other);
                if (otherVariant is null || !otherBase.Equals(token, StringComparison.OrdinalIgnoreCase)) continue;
                if (only is not null) { ambiguous = true; break; }
                only = other;
            }
            if (!ambiguous && only is not null) fold[token] = only;
        }
        return fold;
    }

    /// <summary>Resolve an smr-body slot's serialized mesh reference to (owning logical bundle, path id): a
    /// local reference is the candidate's own bundle, an external CAB resolves scope-bounded. An
    /// unresolvable CAB yields (null, 0) with a loud per-part problem — the part still lists,
    /// marked.</summary>
    private static (string? Bundle, long PathId) ResolveSlotMesh(SubjectScope scope, Candidate cand,
        Bundles.PrefabMeshRef mesh, string token, List<string> problems, out string? partProblem)
    {
        partProblem = null;
        var bundle = mesh.Cab is null ? cand.Bundle : scope.BundleForCab(mesh.Cab);
        if (bundle is null)
        {
            partProblem = $"Part '{token}': mesh dependency (CAB '{mesh.Cab}') isn't in this install. Its mesh can't be read.";
            problems.Add(partProblem);
            return (null, 0);
        }
        return (bundle, mesh.PathId);
    }

    /// <summary>The saved rest pose the rig drawing a skinned slot names, resolved to the bundle holding it.
    /// An Avatar is a rig asset rather than a material, so an external one resolves through
    /// <see cref="SubjectScope.BundleForRigCab"/>. A renderer with no Avatar answers with no pose, and its rig
    /// rests at the prefab's saved Transforms; so does one this read can't follow, whose placement read then
    /// finds no rig at all (<see cref="RigPlacement.Read"/>). A read that throws answers with a pose that can't
    /// be read.</summary>
    private static RigPose? RigPoseOf(SubjectScope scope, Candidate cand, PrefabSlot slot)
    {
        if (slot.Renderer != SlotRenderer.Skinned) return null;
        try
        {
            if (scope.Reader.RendererRig(cand.Dec, slot.PathId) is not { Avatar: { } avatar }) return null;
            return new RigPose(avatar.Cab is null ? cand.Bundle : scope.BundleForRigCab(avatar.Cab), avatar.PathId);
        }
        catch (Exception) { return new RigPose(null, 0); }
    }

    /// <summary>The part a part-less summon or prop reads as: its mesh set carries no part segment at all, so
    /// the token parses empty and there is nothing to name the single part by. This word is what the tree, the
    /// change list and every part-grain message call it, so it is chosen to be read rather than
    /// decoded — the game's own <c>_slg_</c> mesh naming is not it.</summary>
    public const string PartlessToken = "addon";

    /// <summary>
    /// Slot name → part token, before the variant fold. A slot carrying the subject's own mesh prefix is
    /// parsed against it; a slot whose name parses to an EMPTY token is the single part of a part-less
    /// summon/prop, named <see cref="PartlessToken"/> so it appears rather than vanishing.
    ///
    /// <para>A slot admitted by the root-name ownership clause (see <see cref="SlotIsOwned"/>) can carry a
    /// FOREIGN prefix — a shared mesh named for another skin's family — which the subject's own prefix
    /// cannot strip, leaving the whole raw name as the token. Such a slot is parsed against the prefix it
    /// carries ITSELF (<see cref="MeshName.OwnPrefix"/>), so it reads as the part it is. The short token is
    /// declined when one of the subject's own slots already derives it: merging two different meshes into
    /// one part would lose one, so the slot keeps its raw name — a complete answer, not a resolution
    /// problem; the full name in the tree is its own explanation. The twin lookup is
    /// <see cref="Materials.RendererResolver.FindSlot"/>, which resolves a token back to its slot by the
    /// same two prefixes.</para>
    ///
    /// <para>The one home for "which part is this mesh", read by the part union, the tier grouping and
    /// <see cref="OwnedSlotTokens"/> alike, so the tree and the roster cannot name one slot differently.</para>
    /// </summary>
    internal static Func<string, string> SlotTokens(IReadOnlyList<string> ownedSlotNames, string meshPrefix)
    {
        string Raw(string name)
        {
            var token = MeshName.Part(name, meshPrefix);
            return string.IsNullOrEmpty(token) ? PartlessToken : token;
        }
        bool Foreign(string name) => !name.StartsWith(meshPrefix, StringComparison.OrdinalIgnoreCase);

        var ownTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ownedSlotNames)
            if (!Foreign(name)) ownTokens.Add(Raw(name));

        // short token → the foreign family that claimed it, so a second family's identical token is a
        // collision too, not a silent merge of two meshes into one part
        var claimedBy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var shortOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in ownedSlotNames)
        {
            if (!Foreign(name) || !seen.Add(name)) continue;
            if (MeshName.OwnPrefix(name) is not { } carried) continue;
            var token = MeshName.Part(name, carried);
            if (string.IsNullOrEmpty(token)) continue;
            bool taken = ownTokens.Contains(token)
                || (claimedBy.TryGetValue(token, out var by)
                    && !by.Equals(carried, StringComparison.OrdinalIgnoreCase));
            if (taken) continue;
            claimedBy[token] = carried;
            shortOf[name] = token;
        }
        return name => shortOf.TryGetValue(name, out var t) ? t : Raw(name);
    }

    /// <summary>The slot-ownership rule, shared by <see cref="Build"/> and <see cref="OwnedSlotTokens"/>:
    /// a slot is this subject's iff it lives in the subject's own
    /// EXACT-STEM prefab root (whatever its slots are named) OR its name carries the subject's mesh prefix.
    /// A sibling's foreign-prefixed slots belong to a different subject and are dropped silently — correctly
    /// absent, not a resolution failure.</summary>
    internal static bool SlotIsOwned(string candidateRoot, string slotName, Outfit outfit) =>
        string.Equals(candidateRoot, outfit.Stem, StringComparison.Ordinal)
        || slotName.StartsWith(outfit.MeshPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a prefab the scope parsed is part of THIS subject rather than merely reachable from
    /// it: its container root IS the stem (the subject's own prefab and every context copy of it, which
    /// <see cref="SubjectScope.Candidates"/> dedupes away), or it contributes at least one slot this subject
    /// draws (<see cref="OwnedMeshSlots"/>) — the stem-SIBLING roots that carry coats, props and shadow rigs.
    ///
    /// <para>A scope is a dependency closure, so it also holds prefabs belonging to OTHER subjects entirely
    /// (another doll's weapon in this doll's closure). Those are neither, and whole-prefab data read off them
    /// — the dorm visibility lists — would be attributed to a subject whose parts they say nothing about.
    /// This is deliberately weaker than root == stem: a <c>c_&lt;stem&gt;_slg_skin_model</c> sibling owns real
    /// parts of the subject under a root of its own, and gating on the root alone would drop its lists.</para>
    ///
    /// <para>The second arm is the SAME gate the part union enumerates, so a prefab that contributes a part
    /// always passes: the guard can never withhold data from a prefab the subject is actually built
    /// from.</para></summary>
    internal static bool IsSubjectConstituent(CharacterPrefab prefab, Outfit outfit) =>
        string.Equals(prefab.RootName, outfit.Stem, StringComparison.OrdinalIgnoreCase)
        || OwnedMeshSlots(prefab, outfit).Count > 0;

    /// <summary>The subject's part tokens as the Pick roster shows them: the union of OWNED renderer-slot
    /// tokens across the scope's parsed candidates, deduped and sorted. The SAME
    /// <see cref="OwnedMeshSlots"/> + <see cref="TokenRule"/> pair <see cref="Build"/> claims its parts with,
    /// so the Pick tree and the workbench can't drift. Recipe orphans are Build's loud-placeholder concern,
    /// not a pickable token.</summary>
    public static IReadOnlyList<string> OwnedSlotTokens(IReadOnlyList<SubjectCandidate> candidates, Outfit outfit)
    {
        var slotNames = candidates.SelectMany(c => OwnedMeshSlots(c.Prefab, outfit)).Select(s => s.Name).ToList();
        var tokenOf = TokenRule(slotNames, outfit.MeshPrefix);

        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokens = new List<string>();
        foreach (var name in slotNames)
        {
            var token = tokenOf(name);
            if (claimed.Add(token)) tokens.Add(token);
        }
        tokens.Sort(StringComparer.OrdinalIgnoreCase);
        return tokens;
    }

    /// <summary>What geometry a renderer slot is backed by, as the exporter will read it. This is the ONE
    /// rule for recipe-versus-serialized precedence, read by <see cref="Build"/> for the representative slot
    /// and every sibling tier and by <see cref="HasGeometryBackedSlot"/> for the roster's confirm gate.</summary>
    internal enum SlotGeometry
    {
        /// <summary>The recipe names a mesh address the catalog resolves: recipe-backed, the address wins.</summary>
        RecipeResolved,
        /// <summary>The renderer carries a serialized mesh and no resolving address: smr-backed. A recipe
        /// address the catalog does NOT resolve is inert data — a prefab family ships its meshes as local
        /// objects under dead addresses, and the serialized pointer is the only route that can draw.</summary>
        Serialized,
        /// <summary>Neither: no serialized mesh, and no address or one the catalog does not resolve.</summary>
        None,
    }

    /// <summary>See <see cref="SlotGeometry"/>. <paramref name="recipeAddress"/> is the recipe's address for
    /// the slot, or "" when the recipe names none.</summary>
    internal static SlotGeometry GeometryOf(CatalogIndex catalog, string recipeAddress, PrefabSlot slot)
    {
        if (recipeAddress.Length > 0 && catalog.ResolveAddress(recipeAddress) is not null)
            return SlotGeometry.RecipeResolved;
        return slot.Mesh is not null ? SlotGeometry.Serialized : SlotGeometry.None;
    }

    /// <summary>Whether any owned renderer slot across the candidates is geometry-backed — the roster's
    /// confirm gate: a subject lists iff the forward route yields at least one mesh a mod can reach.
    /// Recipe rows alone confirm nothing, because a prefab can name meshes an install does not ship.</summary>
    public static bool HasGeometryBackedSlot(IReadOnlyList<SubjectCandidate> candidates, Outfit outfit,
        CatalogIndex catalog)
    {
        foreach (var c in candidates)
        {
            var byLeaf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in c.Prefab.Recipe)
                if (!byLeaf.ContainsKey(Leaf(e.SlotPath))) byLeaf[Leaf(e.SlotPath)] = e.MeshAddress;
            foreach (var s in OwnedMeshSlots(c.Prefab, outfit))
                if (GeometryOf(catalog, byLeaf.GetValueOrDefault(s.Name, ""), s) != SlotGeometry.None)
                    return true;
        }
        return false;
    }

    /// <summary>One parsed candidate assembly prefab: the logical bundle + deobfuscated bytes it came from
    /// (materials/mesh addresses resolve against THESE, not the primary's), the parsed prefab, and its
    /// recipe leaf→mesh-address map, filled after parse.</summary>
    private sealed record Candidate(string Bundle, byte[] Dec, CharacterPrefab Prefab)
    {
        public IReadOnlyDictionary<string, string> MeshAddressByLeaf { get; init; }
            = new Dictionary<string, string>();

        /// <summary>Each slot's <see cref="SlotGeometry"/> by the slot's path id, decided ONCE per slot
        /// when the candidate is prepared: the answer does not depend on the part, and the parts loop
        /// asks it for every slot of every part. Keyed by path id, not name — a file can carry one slot
        /// name under two container roots.</summary>
        public IReadOnlyDictionary<long, SlotGeometry> GeometryByPathId { get; init; }
            = new Dictionary<long, SlotGeometry>();
    }

    /// <summary>A resolved part before materials are read: its token, the owning candidate, its representative
    /// slot (null for a FindSlot anomaly or a recipe orphan), and any per-part problem.</summary>
    private readonly record struct PartSpec(string Token, Candidate Owner, PrefabSlot? Slot, string? Problem);

    /// <summary>Which candidate's material arrays a part takes, and whether the candidates disagree about
    /// them in a way nothing here can settle. <paramref name="byHolder"/> is one entry per candidate
    /// carrying any of the part's slots, in the order the part reads them (its own candidate first), each
    /// mapping slot name to that candidate's ordered material identities.
    ///
    /// <para>Three rules, in order. AGREEMENT: every candidate states the same identities for every slot
    /// two of them share — the first candidate's arrays are everyone's. COMPLETION: one candidate's arrays
    /// are another's with empty slots filled in; the filled arrays win, because the game draws nothing at
    /// an empty slot and the filled array is therefore correct wherever the other is. Otherwise the
    /// candidates state genuinely different configurations: the first stands, and the part is marked so a
    /// Build acting on it can say so.</para></summary>
    private static (int Chosen, bool Ambiguous) ReconcileMaterialArrays(
        IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<TierMaterialRef>>> byHolder)
    {
        if (byHolder.Count <= 1) return (0, false);

        bool agree = true;
        for (int i = 0; i < byHolder.Count && agree; i++)
            for (int j = i + 1; j < byHolder.Count && agree; j++)
                foreach (var (name, mine) in byHolder[i])
                    if (byHolder[j].TryGetValue(name, out var theirs) && !mine.SequenceEqual(theirs))
                    {
                        agree = false;
                        break;
                    }
        if (agree) return (0, false);

        for (int r = 0; r < byHolder.Count; r++)
        {
            bool fills = true;
            for (int o = 0; o < byHolder.Count && fills; o++)
            {
                if (o == r) continue;
                foreach (var (name, mine) in byHolder[r])
                    if (byHolder[o].TryGetValue(name, out var theirs) && !Completes(mine, theirs))
                    {
                        fills = false;
                        break;
                    }
            }
            if (fills) return (r, false);
        }
        return (0, true);
    }

    /// <summary>The same ordered materials as <paramref name="other"/>, except that where the other holds
    /// an empty renderer slot this one binds a material. Same length and same identity everywhere else:
    /// a different material at a position, a different ORDER, or a different count is a different
    /// configuration, not a completed one.</summary>
    private static bool Completes(IReadOnlyList<TierMaterialRef> filled, IReadOnlyList<TierMaterialRef> other)
    {
        if (filled.Count != other.Count) return false;
        for (int i = 0; i < filled.Count; i++)
        {
            if (filled[i] == other[i]) continue;
            if (other[i].IsPlaceholder && !filled[i].IsPlaceholder) continue;
            return false;
        }
        return true;
    }

    /// <summary>One tier renderer slot's ordered <c>m_Materials</c> reduced to <see cref="TierMaterialRef"/>
    /// identities, resolved by the SAME rule <see cref="ResolveSlotMaterials"/> applies to the
    /// representative slot's materials: a null CAB means the prefab's own bundle, anything else goes
    /// through the scope. Nothing is read out of the resolved bundle — the correspondence question is
    /// answered by bundle + path id, and opening every tier material to learn its name would cost a read
    /// per tier material for nothing.</summary>
    private static List<TierMaterialRef> TierMaterialIdentities(
        SubjectScope scope, string prefabBundle, PrefabSlot slot)
    {
        var refs = new List<TierMaterialRef>(slot.Materials.Count);
        foreach (var mref in slot.Materials)
        {
            // empty renderer slot (PPtr 0:0): a placeholder that HOLDS the submesh order
            if (mref.Cab is null && mref.PathId == 0)
            {
                refs.Add(new TierMaterialRef(null, 0, true));
                continue;
            }
            string? bundle = mref.Cab is null ? prefabBundle : scope.BundleForCab(mref.Cab);
            // a CAB nothing in scope provides names a material this install cannot identify; it is kept in
            // position (order IS the submesh binding) but marked unresolved, so no correspondence rests on it
            refs.Add(bundle is null
                ? new TierMaterialRef(null, mref.PathId, false)
                : new TierMaterialRef(bundle, mref.PathId, true));
        }
        return refs;
    }

    /// <summary>Resolve one renderer slot's ordered <c>m_Materials</c> to <see cref="SubjectMaterial"/>s,
    /// preserving order and placeholders. Unlike the exporter's renderer tier, which silently emits an empty
    /// group for an absent dependency to keep submesh alignment, this is LOUD: a non-empty material that
    /// can't resolve gets a per-material problem that also rolls up to the subject. Engine-shared
    /// textures stay on the surface: a retexture of one is scoped at build time to the subject's own
    /// mesh draws (the sharing measurement decides), so exposing it is safe.
    ///
    /// <para><paramref name="materialBundles"/> collects every bundle a material was actually READ out of —
    /// see <see cref="SubjectModel.MaterialBundles"/>. Recorded once the bytes are in hand, so a bundle
    /// <see cref="SubjectScope.BundleForCab"/> merely opened while walking for the CAB never lands in it,
    /// and neither does one the deobfuscate could not produce.</para></summary>
    private static List<SubjectMaterial> ResolveSlotMaterials(
        SubjectScope scope, BundleReader reader, Func<string, byte[]?> deobfuscate,
        string prefabBundle, byte[] prefabDec, PrefabSlot slot, string token, Outfit outfit,
        List<string> problems, ISet<string> materialBundles)
    {
        var result = new List<SubjectMaterial>(slot.Materials.Count);
        foreach (var mref in slot.Materials)
        {
            // empty renderer slot (PPtr 0:0): a placeholder that HOLDS the submesh order — never dropped
            if (mref.Cab is null && mref.PathId == 0)
            {
                result.Add(new SubjectMaterial("", 0, null, Array.Empty<SubjectMap>()));
                continue;
            }

            string? matBundle = mref.Cab is null ? prefabBundle : scope.BundleForCab(mref.Cab);
            if (matBundle is null)
            {
                var msg = $"Part '{token}': material dependency (CAB '{mref.Cab}') isn't in this install.";
                problems.Add(msg);
                result.Add(new SubjectMaterial("", mref.PathId, mref.Cab, Array.Empty<SubjectMap>(), msg));
                continue;
            }
            byte[]? matDec = matBundle == prefabBundle ? prefabDec : deobfuscate(matBundle);
            if (matDec is null)
            {
                var msg = $"Part '{token}': couldn't read the material's bundle.";
                problems.Add(msg);
                result.Add(new SubjectMaterial("", mref.PathId, mref.Cab, Array.Empty<SubjectMap>(), msg,
                    Bundle: matBundle));
                continue;
            }
            // The bytes are in hand and the material is about to be read out of them: this bundle's CONTENT
            // is what says which maps the material binds and where they live, so it belongs on the record
            // whether or not the read below finds the material. The prefab's own bundle passes through here
            // too when a material is local to it — deduped, and PrefabBundles names it anyway.
            materialBundles.Add(matBundle);
            var te = reader.GetMaterialTexEnvsByPathId(matDec, mref.PathId);
            if (te is null)
            {
                var msg = $"Part '{token}': no material found at the expected location in its bundle.";
                problems.Add(msg);
                result.Add(new SubjectMaterial("", mref.PathId, mref.Cab, Array.Empty<SubjectMap>(), msg,
                    Bundle: matBundle));
                continue;
            }

            var maps = MaterialResolver
                .ResolveTexSlots(scope.BundleForCab, reader, deobfuscate, matBundle, matDec, te.Value.ExternalCabs, te.Value.Slots)
                .Select(m => new SubjectMap(m.Slot, m.TextureName, m.BundleHash, m.PathId))
                .ToList();
            result.Add(new SubjectMaterial(te.Value.Name, mref.PathId, mref.Cab, maps,
                Bundle: matBundle));
        }
        return result;
    }


    /// <summary>The leaf (last '/'-segment) of a recipe <c>TransfromPath</c> — the renderer slot's own
    /// GameObject name, matching <see cref="PrefabSlot.Name"/>.</summary>
    internal static string Leaf(string slotPath)
    {
        int i = slotPath.LastIndexOf('/');
        return i >= 0 ? slotPath[(i + 1)..] : slotPath;
    }
}
