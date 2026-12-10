using System;
using System.Collections.Generic;
using Remold.Core.Migoto;
using Remold.Core.Project;

namespace Remold.Core.Workbench;

/// <summary>The first Replace in a plan that compatibility mode cannot build, and why.</summary>
public sealed record CompatibilityBlock(TargetPart Part, StreamDump.CompatibilityRefusal Reason);

/// <summary>What a planned mod means for the two build modes (<see cref="BuildMode"/>), known from the plan
/// and the replaced parts' meshes before any build, so the Build page can say which buttons apply.</summary>
/// <param name="HoldsGameSkinnedReplace">some Replace is one the game skins in GPU-skinning mode: the two
/// modes build it differently, and the GPU-skinning build needs the game's switch on.</param>
/// <param name="HoldsUnreadReplace">some Replace's mesh could not be read right now, so whether the modes
/// differ for it is not known.</param>
/// <param name="CompatibilityBlocked">the first Replace compatibility mode cannot build, or null.</param>
public sealed record BuildModeFacts(bool HoldsGameSkinnedReplace, bool HoldsUnreadReplace,
    CompatibilityBlock? CompatibilityBlocked)
{
    /// <summary>A plan holding no Replace: the same mod in both modes.</summary>
    public static BuildModeFacts None { get; } = new(false, false, null);

    /// <summary>Nothing in the mod depends on how the game skins, so a compatibility build would be the same
    /// mod as the default one.</summary>
    public bool BuildsTheSameInBothModes =>
        !HoldsGameSkinnedReplace && !HoldsUnreadReplace && CompatibilityBlocked is null;

    /// <summary>Read the facts off every geometry replacement in <paramref name="plan"/>, in plan order.
    /// <paramref name="modesOf"/> answers one mesh, or null while it cannot be read.</summary>
    public static BuildModeFacts Of(AuthoredBuildPlan plan, Func<GameAssetRef, PartSkinGate.ModeAnswer?> modesOf)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(modesOf);
        bool skinned = false, unread = false;
        CompatibilityBlock? blocked = null;
        foreach (var binding in plan.Bindings)
        {
            if (binding.AuthoredSlot.Input != TargetInputKind.Geometry
                || binding.EffectiveValue?.Kind is not (EffectiveValueKind.ProjectAsset
                    or EffectiveValueKind.SourceGameSlot)
                || binding.CurrentSlot?.Mesh is not { } mesh)
                continue;
            if (modesOf(mesh) is not { } answer)
            {
                unread = true;
                continue;
            }
            skinned |= answer.GameSkins;
            if (blocked is null && answer.Compatibility is { } reason)
                blocked = new CompatibilityBlock(binding.CurrentSlot.Part, reason);
        }
        return new BuildModeFacts(skinned, unread, blocked);
    }

    /// <summary><see cref="Of"/> through the install's memoized mesh gate.</summary>
    public static BuildModeFacts Of(AuthoredBuildPlan plan, MeshEditGate gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        return Of(plan, mesh => gate.Modes(mesh.LogicalBundle, mesh.Name ?? "", mesh.PathId));
    }
}
