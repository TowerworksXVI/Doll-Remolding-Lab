namespace Remold.Core.Migoto;

/// <summary>How a build turns a Replace of a part the game skins into a mod. Every other change builds the
/// same in every mode, and the mod folder has one name, so installing a build of one mode replaces
/// a build of the other.</summary>
public enum BuildMode
{
    /// <summary>The default. Include both paths when every skinned replacement can use them.
    /// A mod needing the game's skinning pass keeps that requirement.</summary>
    Automatic,

    /// <summary>The game's own GPU skinning pass skins a replacement
    /// (<see cref="StreamDump.ReplaceRoute.Skinned"/>), so a mod holding one shows only with the game's
    /// GPU-skinning switch on.</summary>
    GpuSkinning,

    /// <summary>Release 0.5's route: a replacement of a skinned part is posed by bone matrices recovered from
    /// the part's posed vertices (<see cref="StreamDump.ReplaceRoute.Pooled"/>), which needs no switch. A
    /// part the game moves on its own spring chains has no build in this mode
    /// (<see cref="StreamDump.CompatibilityRefusal"/>).</summary>
    Compatibility,
}
