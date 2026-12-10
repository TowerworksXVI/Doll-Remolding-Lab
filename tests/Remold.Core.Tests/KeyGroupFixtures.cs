using System;
using System.Collections.Generic;
using System.Linq;
using Remold.Core.Project;

namespace Remold.Core.Tests;

internal static class KeyGroupFixtures
{
    internal static KeyGroup Keyed(this AuthoredProject project, TargetPart target, string key,
        bool startsOff = false, CompositionState offState = CompositionState.Vanilla)
    {
        var edits = project.EditDefinitions.ToDictionary(edit => edit.Id, StringComparer.Ordinal);
        string editId = project.Always.First(id => edits[id].Kind == EditDefinitionKind.Content
            && edits[id].Target.SameAs(target));
        project.Always.Remove(editId);
        var active = new List<string> { editId };
        var off = new List<string>();
        if (offState == CompositionState.Hidden) off.Add(Hide(project, target));
        if (startsOff) (active, off) = (off, active);
        var group = new KeyGroup
        {
            Id = $"key-{project.KeyGroups.Count + 1:D4}",
            Key = key,
            States = new List<KeyGroupState>
            {
                new() { Id = "state-0001", ActiveEditIds = active },
                new() { Id = "state-0002", ActiveEditIds = off },
            },
        };
        project.KeyGroups.Add(group);
        return group;
    }

    /// <summary>One part answered by several replacements in the positions of one key group. Answer
    /// <c>"A"</c> is the part's one content edit; each of <paramref name="donorFiles"/> makes another, a
    /// copy of it with that file for its mesh, lettered <c>"B"</c>, <c>"C"</c> and on and labelled
    /// "Answer B" and so on. <paramref name="states"/> lists each position's answers by letter, and
    /// <c>"hide"</c> hides the part there; an empty position uses none of them.</summary>
    internal static KeyGroup Answers(this AuthoredProject project, TargetPart target, string key,
        IReadOnlyList<string> donorFiles, params string[][] states)
    {
        var edits = project.EditDefinitions.ToDictionary(edit => edit.Id, StringComparer.Ordinal);
        var first = edits[project.Always.First(id => edits[id].Kind == EditDefinitionKind.Content
            && edits[id].Target.SameAs(target))];
        project.Always.Remove(first.Id);
        first.Label = "Answer A";
        var geometrySlots = project.TargetSlots.Where(slot => slot.Input == TargetInputKind.Geometry)
            .Select(slot => slot.Id).ToHashSet(StringComparer.Ordinal);
        var firstAsset = project.ProjectAssets.Single(asset => first.Bindings.Any(binding =>
            geometrySlots.Contains(binding.SlotId)
            && string.Equals(binding.ProjectAssetId, asset.Id, StringComparison.Ordinal)));
        var ids = new Dictionary<string, string>(StringComparer.Ordinal) { ["A"] = first.Id };
        for (int i = 0; i < donorFiles.Count; i++)
        {
            string letter = ((char)('B' + i)).ToString();
            string assetId = $"mesh-{letter.ToLowerInvariant()}";
            project.ProjectAssets.Add(new ProjectAsset
            {
                Id = assetId, Kind = ProjectAssetKind.Geometry, Label = $"Mesh {letter}", File = donorFiles[i],
                BakedRest = firstAsset.BakedRest, Shift = firstAsset.Shift, HiddenCentred = firstAsset.HiddenCentred,
            });
            string editId = $"edit-answer-{letter.ToLowerInvariant()}";
            project.EditDefinitions.Add(new EditDefinition
            {
                Id = editId, Kind = EditDefinitionKind.Content, Label = $"Answer {letter}",
                Target = new TargetPart
                {
                    Subject = first.Target.Subject, Outfit = first.Target.Outfit,
                    RendererSlot = first.Target.RendererSlot,
                },
                Bindings = first.Bindings.Select(binding => new Binding
                {
                    SlotId = binding.SlotId, Kind = binding.Kind, SourceSlot = binding.SourceSlot,
                    ProjectAssetId = geometrySlots.Contains(binding.SlotId) ? assetId : binding.ProjectAssetId,
                }).ToList(),
            });
            ids[letter] = editId;
        }
        if (states.Any(state => state.Contains("hide"))) ids["hide"] = Hide(project, target);
        var group = new KeyGroup
        {
            Id = $"key-{project.KeyGroups.Count + 1:D4}",
            Key = key,
            States = states.Select((state, i) => new KeyGroupState
            {
                Id = $"state-{i + 1:D4}", ActiveEditIds = state.Select(answer => ids[answer]).ToList(),
            }).ToList(),
        };
        project.KeyGroups.Add(group);
        return group;
    }

    internal static KeyGroup KeyFirstPart(this AuthoredProject project, string key, bool startsOff = false,
        CompositionState offState = CompositionState.Vanilla)
    {
        var edits = project.EditDefinitions.ToDictionary(edit => edit.Id, StringComparer.Ordinal);
        var target = edits[project.Always.First(id => edits[id].Kind == EditDefinitionKind.Content)].Target;
        return project.Keyed(target, key, startsOff, offState);
    }

    internal static string Hide(this AuthoredProject project, TargetPart target)
    {
        var existing = project.EditDefinitions.FirstOrDefault(edit => edit.Kind == EditDefinitionKind.Hide
            && edit.Target.SameAs(target));
        if (existing is not null) return existing.Id;
        var source = project.TargetSlots.First(slot => slot.Targets(target));
        string editId = $"edit-hide-{project.EditDefinitions.Count + 1:D4}";
        string slotId = $"slot-hide-{project.TargetSlots.Count + 1:D4}";
        project.TargetSlots.Add(new TargetSlot
        {
            Id = slotId, Part = target, Tier = source.Tier, Input = TargetInputKind.Visibility,
            Domain = TargetSlotDomain.Game, Renderer = source.Renderer, Mesh = source.Mesh,
        });
        project.EditDefinitions.Add(new EditDefinition
        {
            Id = editId, Kind = EditDefinitionKind.Hide, Target = target, Label = "Hidden",
            Bindings = { new Binding { SlotId = slotId, Kind = BindingKind.Hidden } },
        });
        return editId;
    }

    private static bool Targets(this TargetSlot slot, TargetPart target) => slot.Part.SameAs(target);
}
