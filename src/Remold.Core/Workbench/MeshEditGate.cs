using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Remold.Core.Bundles;
using Remold.Core.Migoto;

namespace Remold.Core.Workbench;

/// <summary>
/// <see cref="PartSkinGate.Blocked"/> memoized per install: the ② Edit page's verbs, the Blender session's
/// writability and the Build plan's geometry verdict all ask the same question of the same mesh, and each
/// read costs a bundle deobfuscate plus a Mesh deserialize. One instance serves them all; a force rescan
/// swaps the install object, and the next ask builds a fresh gate. What a Replace on the mesh means for the
/// two build modes (<see cref="Modes"/>) is kept the same way.
///
/// <para>A bundle or mesh field that cannot be read RIGHT NOW answers clear and is not memoized — a held
/// file or throwing parse is not a fact about the mesh, and the next ask retries. Only a read and parse
/// that completed settles the answer for this install either way.</para>
/// </summary>
public sealed class MeshEditGate
{
    private readonly Func<string, byte[]?> _tryDeobfuscate;
    private readonly ConcurrentDictionary<(string Bundle, string Mesh, MeshSelector Which),
        StreamDump.SkinRefusal?> _answers = new();
    private readonly ConcurrentDictionary<(string Bundle, string Mesh, MeshSelector Which),
        bool> _collapsed = new();
    private readonly ConcurrentDictionary<(string Bundle, string Mesh, MeshSelector Which),
        PartSkinGate.ModeAnswer> _modes = new();
    private readonly ConcurrentDictionary<(string Bundle, string Mesh, MeshSelector Which),
        IReadOnlyList<uint>> _ownBones = new();

    /// <param name="tryDeobfuscate">non-throwing logical-bundle → plain bytes (null when
    /// absent/unreadable).</param>
    public MeshEditGate(Func<string, byte[]?> tryDeobfuscate)
    {
        _tryDeobfuscate = tryDeobfuscate ?? throw new ArgumentNullException(nameof(tryDeobfuscate));
    }

    /// <summary>Why this mesh's geometry can't be replaced, or null when it can — the
    /// <see cref="PartSkinGate.Blocked"/> answer, settled once per mesh per install.</summary>
    public StreamDump.SkinRefusal? Blocked(string bundle, string meshName, MeshSelector which = default)
    {
        var key = (bundle, meshName, which);
        if (_answers.TryGetValue(key, out var settled)) return settled;
        if (!PartSkinGate.TryBlocked(_tryDeobfuscate, bundle, meshName, which, out var answer))
            return null;
        _answers[key] = answer;
        return answer;
    }

    /// <summary>What a Replace on this mesh means for the two build modes
    /// (<see cref="PartSkinGate.Modes"/>), settled once per mesh per install. Null while the mesh cannot be
    /// read RIGHT NOW, and not memoized then.</summary>
    public PartSkinGate.ModeAnswer? Modes(string bundle, string meshName, MeshSelector which = default)
    {
        var key = (bundle, meshName, which);
        if (_modes.TryGetValue(key, out var settled)) return settled;
        return ReadModes(key) ? _modes[key] : null;
    }

    /// <summary>The bones a replacement of this mesh may be weighted to: the mesh's own bone table, for a
    /// mesh the game skins. Null for a mesh the game does not skin, whose replacement carries no weights the
    /// build reads, and while the mesh cannot be read RIGHT NOW. Settled by the same read as
    /// <see cref="Modes"/>.</summary>
    public IReadOnlyList<uint>? OwnBones(string bundle, string meshName, MeshSelector which = default)
    {
        var key = (bundle, meshName, which);
        if (!_modes.TryGetValue(key, out var modes))
        {
            if (!ReadModes(key)) return null;
            modes = _modes[key];
        }
        return modes.GameSkins && _ownBones.TryGetValue(key, out var bones) ? bones : null;
    }

    private bool ReadModes((string Bundle, string Mesh, MeshSelector Which) key)
    {
        if (!PartSkinGate.TryModes(_tryDeobfuscate, key.Bundle, key.Mesh, key.Which, out var answer, out var bones))
            return false;
        _ownBones[key] = bones;
        _modes[key] = answer;
        return true;
    }

    /// <summary>Both per-mesh answers the Blender-edit surfaces read
    /// (<see cref="PartSkinGate.TryBlenderEditAnswers"/>), settled together from one bundle read so the
    /// second question never costs a second deobfuscate. A settled read also settles
    /// <see cref="Blocked"/>'s memo, and a refusal <see cref="Blocked"/> already settled short-circuits
    /// here — including while the bundle cannot be read RIGHT NOW, since a refusal once read is a fact
    /// about the mesh. The not-memoized-while-unreadable contract otherwise holds.</summary>
    public (StreamDump.SkinRefusal? Refusal, bool CollapsedBillboard) BlenderEditAnswers(
        string bundle, string meshName, MeshSelector which = default)
    {
        var key = (bundle, meshName, which);
        if (_answers.TryGetValue(key, out var settledRefusal))
        {
            // a settled refusal answers the whole question — no consumer reads the billboard half past
            // one — and a settled clear answer waits only on the geometry half
            if (settledRefusal is not null) return (settledRefusal, false);
            if (_collapsed.TryGetValue(key, out var settledCollapsed))
                return (settledRefusal, settledCollapsed);
        }
        if (!PartSkinGate.TryBlenderEditAnswers(_tryDeobfuscate, bundle, meshName, which,
                out var refusal, out var collapsed))
            return (_answers.TryGetValue(key, out var prior) ? prior : null, false);
        _answers[key] = refusal;
        _collapsed[key] = collapsed;
        return (refusal, collapsed);
    }
}
