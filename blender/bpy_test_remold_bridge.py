"""Blender-headless fixtures for the bridge's collection attribution, export scope and panel.

Run them with Blender itself (nothing here works under plain CPython — it is all bpy):

    blender --background --factory-startup --python blender/bpy_test_remold_bridge.py

The filename deliberately sits outside the `test*.py` pattern: the bridge's other suite is a pure
CPython one found by `python -m unittest discover -s blender`, and that discovery must not try to
import this file against a stub bpy.

Exit code 0 = all green, 1 = a failure (each one printed with its assertion). The suite builds
synthetic scenes only: three-vertex meshes and a one-bone skeleton, never game data.

Two things are asserted for every case, because they can disagree: the (severity, message) pairs
`gf2_run_checks` returns, and the object set that actually lands in a written .glb. A check that
reports a clean scene while the export drops a part is the failure this suite exists to catch.
"""
import contextlib
import io
import json
import os
import struct
import subprocess
import sys
import tempfile

import bpy

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import remold_bridge as rb   # noqa: E402

BRIDGE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "remold_bridge.py")

PART_A = "c_VesnaSSR0101_slg_P1_body1_lod0"
PART_B = "c_VesnaSSR0101_slg_cloth1_lod0"


# ---------------------------------------------------------------- scene + glb helpers

def _reset():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def _mesh(name, coll=None):
    """A three-vertex mesh object linked into `coll` (the scene root when omitted)."""
    me = bpy.data.meshes.new(name)
    me.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
    me.update()
    ob = bpy.data.objects.new(name, me)
    (coll or bpy.context.scene.collection).objects.link(ob)
    return ob


def _armature(name="Armature", coll=None, bone="root"):
    """A skeleton object. `bone` names its bone, or its bones when a sequence, so a donor rig's bones
    are distinguishable from the session armature's in what a fill writes and what a glb ships."""
    arm = bpy.data.armatures.new(name)
    ob = bpy.data.objects.new(name, arm)
    (coll or bpy.context.scene.collection).objects.link(ob)
    bpy.context.view_layer.objects.active = ob
    bpy.ops.object.mode_set(mode="EDIT")
    for i, bone_name in enumerate([bone] if isinstance(bone, str) else bone):
        b = arm.edit_bones.new(bone_name)
        b.head, b.tail = (0, 0, i), (0, 0, i + 1)
    bpy.ops.object.mode_set(mode="OBJECT")
    return ob


def _weight_all(obj, group="root"):
    """Give every vertex full weight in one group, so the unsolvable-weight check has nothing to do."""
    vg = obj.vertex_groups.new(name=group)
    vg.add([v.index for v in obj.data.vertices], 1.0, "REPLACE")
    return obj


def _bind(obj, arm):
    """Parent + Armature modifier: what makes the glTF exporter write a skin at all. An imported part
    arrives bound this way, so a fixture that sends with an armature in the scene has to match — or the
    send's skinless-glb tripwire fires on the fixture instead of on a regression."""
    obj.parent = arm
    obj.modifiers.new(name="Armature", type="ARMATURE").object = arm
    return obj


def _part_mesh(name, coll):
    """A fully weighted mesh in a part collection, bound to the session armature when the scene has
    one, as an imported part arrives: what the weight and binding checks consider unremarkable, so an
    attribution fixture reports attribution problems and nothing else."""
    mo = _weight_all(_mesh(name, coll))
    arm = rb._session_armature()
    return _bind(mo, arm) if arm is not None else mo


def _add_uv_sets(obj, count=3):
    """Distinct per-loop UV layers, in the order glTF must preserve as TEXCOORD_0..N."""
    fixture = (
        ((0.0, 0.0), (1.0, 0.0), (0.0, 1.0)),
        ((2.0, 3.0), (4.0, 3.0), (2.0, 5.0)),
        ((-1.0, 8.0), (0.0, 8.0), (-1.0, 9.0)),
    )
    for index in range(count):
        layer = obj.data.uv_layers.new(name="UVMap" if index == 0 else f"UVMap.{index:03d}")
        for loop in obj.data.loops:
            layer.data[loop.index].uv = fixture[index][loop.vertex_index]
    return fixture[:count]


def _uv_sets(obj):
    return [[tuple(round(float(v), 6) for v in layer.data[loop.index].uv)
             for loop in obj.data.loops]
            for layer in obj.data.uv_layers]


def _collection(name, parent, part=False):
    coll = bpy.data.collections.new(name)
    parent.children.link(coll)
    if part:
        coll[rb.PART_MARKER] = name     # what gf2_build_collections stamps on a real part
    return coll


def _layout(part_names=(PART_A,), armature=False, reference=True, bones="root"):
    """Build the import layout by hand: Mod/<part> per name, Reference, optionally Mod/Armature
    carrying `bones`. Returns (mod, reference or None, {part name: collection}, armature or None)."""
    root = bpy.context.scene.collection
    mod = _collection(rb.MOD_COLLECTION, root)
    ref = _collection(rb.REFERENCE_COLLECTION, root) if reference else None
    parts = {n: _collection(n, mod, part=True) for n in part_names}
    arm = _armature(coll=_collection(rb.ARMATURE_COLLECTION, mod), bone=bones) if armature else None
    return mod, ref, parts, arm


def _scene_meshes():
    return [o for o in bpy.data.objects if o.type == "MESH"]


def _check():
    """The operator's own pairing: every mesh in the scene, and the SESSION armature."""
    return rb.gf2_run_checks(_scene_meshes(), rb._session_armature())


def _severities(issues, sev):
    return [m for s, m in issues if s == sev]


def _glb_json(path):
    """The JSON chunk of a .glb, parsed. Plain container walk — no importer, so what is asserted is
    what the file says rather than what a second Blender read makes of it."""
    with open(path, "rb") as f:
        data = f.read()
    magic, _version, length = struct.unpack_from("<III", data, 0)
    assert magic == 0x46546C67, f"not a glb: magic {magic:#x}"
    off = 12
    while off + 8 <= length:
        clen, ctype = struct.unpack_from("<II", data, off)
        off += 8
        if ctype == 0x4E4F534A:                      # 'JSON'
            return json.loads(data[off:off + clen].decode("utf-8"))
        off += clen
    raise AssertionError("the glb carries no JSON chunk")


def _sent_mesh_names(out_dir, stem):
    """The mesh names in a sent .glb: the export scope as the file records it, under the names the app
    re-splits the glb by. glTF takes a mesh's name from the Blender mesh DATA block (the node's from
    the object), which is the name the send rewrites to the part collection's."""
    doc = _glb_json(os.path.join(out_dir, stem + ".glb"))
    return sorted(m.get("name", "") for m in doc.get("meshes", []))


def _sent_node_names(out_dir, stem):
    """The node names in a sent .glb: the Blender OBJECT names, untouched by the send's renaming."""
    doc = _glb_json(os.path.join(out_dir, stem + ".glb"))
    return sorted(n.get("name", "") for n in doc.get("nodes", []))


def _sent_doc(out_dir, stem):
    return _glb_json(os.path.join(out_dir, stem + ".glb"))


def _send(stem="part"):
    """Run a real gf2_send into a temp dir; returns (dir, mesh names in the written glb)."""
    out = tempfile.mkdtemp(prefix="gf2send_")
    rb.gf2_send(out, stem + ".glb")
    return out, _sent_mesh_names(out, stem)


def _write_session(glb_path, part=None, parts=()):
    """A producer-shaped session beside a glb, including each part's live edit inventory."""
    entries = []
    for name, edited in parts:
        entry = {"name": name, "writable": True, "defaultEditName": "Edit 1", "edits": []}
        if edited:
            edit_id = name + "-edit-1"
            entry["editId"] = edit_id
            entry["edits"] = [
                {"id": edit_id, "label": "Edit 1", "holdsAuthoredMesh": True}]
        entries.append(entry)
    with open(rb.session_path(glb_path), "w", encoding="utf-8") as f:
        json.dump({"revision": 1, "part": part, "parts": entries}, f)
    return glb_path


def _sent_sidecar(out_dir, stem):
    with open(os.path.join(out_dir, stem + ".gf2send.json"), "r", encoding="utf-8") as f:
        return json.load(f)


def _reference_names():
    return sorted(o.name for o in rb._reference_root().all_objects if o.type == "MESH")


def _build_source_glb(part_names, path, uv_sets=0):
    """Export a synthetic multi-part rigged .glb to feed gf2_import, the way the app would."""
    _reset()
    arm = _armature()
    for n in part_names:
        ob = _mesh(n)
        if uv_sets:
            _add_uv_sets(ob, uv_sets)
        _weight_all(ob)
        ob.parent = arm
        ob.modifiers.new(name="Armature", type="ARMATURE").object = arm
    for o in bpy.data.objects:
        o.select_set(True)
    bpy.ops.export_scene.gltf(filepath=path, export_format="GLB", export_skins=True,
                              use_selection=True)
    return path


# ---------------------------------------------------------------- import lays out the collections

def test_import_builds_the_collection_layout():
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A, PART_B], os.path.join(d, "combined.glb"))
        _reset()
        meshes, arms = rb.gf2_import(src)

    root = bpy.context.scene.collection
    assert root.children.get(rb.MOD_COLLECTION) is not None, "import made no Mod collection"
    assert root.children.get(rb.REFERENCE_COLLECTION) is not None, "import made no Reference collection"
    parts = {c.name for c in rb.gf2_part_collections()}
    assert parts == {PART_A, PART_B}, f"part collections are {parts}"
    for mo in meshes:
        part = rb._part_of(mo)
        assert part is not None and part.name == mo.name, f"{mo.name} landed in {part}"
        assert len(mo.users_collection) == 1, \
            f"{mo.name} is linked into {len(mo.users_collection)} collections"
    assert arms, "the fixture glb carried no armature"
    arm_coll = root.children[rb.MOD_COLLECTION].children.get(rb.ARMATURE_COLLECTION)
    assert arm_coll is not None and arm_coll.objects.get(arms[0].name) is arms[0], \
        "armature is not in Mod/Armature"
    assert rb._in_tree(arms[0], rb._mod_root()), "armature is outside the Mod tree"
    assert not arms[0].hide_get(), "the skeleton imported hidden"
    assert _check() == [], f"a fresh import is not clean: {_check()}"


def test_import_of_several_parts_activates_mod():
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A, PART_B], os.path.join(d, "combined.glb"))
        _reset()
        rb.gf2_import(src)
    active = bpy.context.view_layer.active_layer_collection.collection.name
    assert active == rb.MOD_COLLECTION, f"active collection is {active}, want Mod for a multi-part session"


def test_import_of_one_part_activates_that_part():
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "one.glb"))
        _reset()
        rb.gf2_import(src)
    active = bpy.context.view_layer.active_layer_collection.collection.name
    assert active == PART_A, f"active collection is {active}, want the single part"


def test_non_game_bones_lose_their_deform_flag():
    """Hierarchy glue (no _<hash8> in the name: connectors, wrapper roots) must not receive
    Automatic Weights — a weight painted onto one can never ship, and the send-back refuses the
    whole part when it exists. Non-deform bones are exactly what bone-heat skips."""
    _reset()
    arm = _armature(bone="spine_aabbccdd")
    bpy.ops.object.mode_set(mode="EDIT")
    eb = arm.data.edit_bones.new("helper")
    eb.head = (0, 0, 1)
    eb.tail = (0, 0, 1.2)
    bpy.ops.object.mode_set(mode="OBJECT")

    rb._demote_non_game_bones(arm)

    assert arm.data.bones["spine_aabbccdd"].use_deform, "a game bone was demoted"
    assert not arm.data.bones["helper"].use_deform, "hierarchy glue kept its deform flag"


def test_a_rig_with_no_game_bones_keeps_deforming():
    """A hand-built rig (nothing hash-named) is not ours to judge: demoting everything would break
    Automatic Weights outright."""
    _reset()
    arm = _armature(bone="root")
    rb._demote_non_game_bones(arm)
    assert arm.data.bones["root"].use_deform


def test_a_per_part_session_shows_its_reference_context_by_default():
    """Reference context is visible unless viewportVisible is explicitly false, while only the session
    part is selected for initial framing."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A, PART_B], os.path.join(d, "combined.glb"))
        _write_session(src, part=PART_A, parts=[(PART_A, False), (PART_B, False)])
        _reset()
        meshes, _arms = rb.gf2_import(src)

        by = {m.name: m for m in meshes}
        assert not by[PART_B].hide_get(), "the Reference context part imported hidden"
        assert not by[PART_A].hide_get(), "the session's own part imported hidden"
        assert by[PART_A].select_get(), "the session part must be selected, it is what framing centres on"
        assert not by[PART_B].select_get(), "a Reference part imported selected"


def test_viewport_visible_false_is_hidden_and_skipped_by_initial_framing():
    """A hidden writable part cannot be selected; framing skips it and leaves visible context active."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A, PART_B], os.path.join(d, "combined.glb"))
        _write_session(src, part=PART_A, parts=[(PART_A, False), (PART_B, False)])
        with open(rb.session_path(src), "r", encoding="utf-8") as stream:
            session = json.load(stream)
        session["parts"][0]["viewportVisible"] = False
        with open(rb.session_path(src), "w", encoding="utf-8") as stream:
            json.dump(session, stream)
        _reset()
        meshes, _arms = rb.gf2_import(src)

        by = {mesh.name: mesh for mesh in meshes}
        assert by[PART_A].hide_get(), "viewportVisible=false did not hide the writable part"
        assert not by[PART_A].select_get(), "the hidden writable part was selected for framing"
        assert bpy.context.view_layer.objects.active is by[PART_B], \
            "visible Reference context was not left active when no shipping mesh was visible"


def test_import_leaves_a_pre_existing_mesh_alone():
    """A prop from the user's startup .blend is not part of the session. It keeps its place, the
    attribution check reports it, and it stays out of the deliverable — the alternative is a startup
    prop silently shipping as a part."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "one.glb"))
        _reset()
        startup_prop = _mesh("StartupProp")
        rb.gf2_import(src)

    assert rb._part_of(startup_prop) is None, "the startup prop was handed a part collection"
    parts = {c.name for c in rb.gf2_part_collections()}
    assert parts == {PART_A}, f"part collections are {parts}, want only the imported part"
    hard = _severities(_check(), "HARD")
    assert any("StartupProp" in m for m in hard), f"the startup prop was not reported: {hard}"
    _out, sent = _send()
    assert "StartupProp" not in sent, f"the startup prop shipped: {sent}"


def test_import_leaves_a_pre_existing_armature_alone():
    """A rig already in the user's startup .blend is not this session's skeleton. Promoting it into
    Mod/Armature would make it the bone-heat source and the bone-rename baseline, and would ship it."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "one.glb"))
        _reset()
        startup_rig = _armature("AAA_startup_rig", bone="startup_root")
        meshes, arms = rb.gf2_import(src)

    assert startup_rig not in arms, "the import claimed the startup rig as its own"
    assert not rb._in_tree(startup_rig, rb._mod_root()), "the startup rig was promoted into Mod"
    session = rb._session_armature()
    assert session is not None and session is not startup_rig, \
        f"the session armature is {session and session.name}, want the imported one"
    hard = _severities(_check(), "HARD")
    assert not any("renamed or removed" in m for m in hard), f"the startup rig was consulted: {hard}"
    out, _sent = _send()
    assert startup_rig.name not in _sent_node_names(out, "part"), "the startup rig shipped"
    assert "startup_root" not in _sent_node_names(out, "part"), "the startup rig's bones shipped"


# ---------------------------------------------------------------- the session decides what Mod holds

def test_a_named_session_part_puts_the_rest_of_the_outfit_in_reference():
    """Every open carries the whole outfit on one armature so a weight can be painted against the whole
    skeleton. Only the named part may come back, and the collection layout is what enforces that."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A, PART_B], os.path.join(d, "_combined.glb"))
        _write_session(src, part=PART_B, parts=[(PART_A, False), (PART_B, False)])
        _reset()
        _meshes, arms = rb.gf2_import(src)

    assert [c.name for c in rb.gf2_part_collections()] == [PART_B], \
        f"part collections are {[c.name for c in rb.gf2_part_collections()]}, want only the session part"
    assert _reference_names() == [PART_A], f"the context part is in {_reference_names()}"
    assert rb._in_tree(arms[0], rb._mod_root()), "the union armature left the Mod tree"
    assert _check() == [], f"a single-part session is not clean: {_check()}"


def test_a_named_session_part_ships_alone():
    """The end-to-end half of the same contract: a context part must not reach the deliverable."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A, PART_B], os.path.join(d, "_combined.glb"))
        _write_session(src, part=PART_B, parts=[(PART_A, False), (PART_B, False)])
        _reset()
        rb.gf2_import(src)
    _out, sent = _send("_combined")
    assert sent == [PART_B], f"the sent glb carries {sent}, want the session part alone"


def test_no_session_description_leaves_every_mesh_writable():
    """A hand-opened glb and the headless round trip have no session file; both want every part."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A, PART_B], os.path.join(d, "combined.glb"))
        _reset()
        rb.gf2_import(src)
    assert {c.name for c in rb.gf2_part_collections()} == {PART_A, PART_B}, \
        f"part collections are {[c.name for c in rb.gf2_part_collections()]}"
    assert _reference_names() == [], f"a part was held back: {_reference_names()}"


def test_the_session_armature_is_the_whole_skeletons_and_stays_exportable():
    """One armature, always. A weight painted onto a bone that belongs to another part has to reach the
    send, so the rig is neither filtered to the session part nor duplicated."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A, PART_B], os.path.join(d, "_combined.glb"))
        _write_session(src, part=PART_A, parts=[(PART_A, False), (PART_B, False)])
        _reset()
        rb.gf2_import(src)
    out, sent = _send("_combined")
    assert sent == [PART_A], f"the sent glb carries {sent}"
    doc = _sent_doc(out, "_combined")
    assert len(doc.get("skins", [])) == 1, \
        f"the send wrote {len(doc.get('skins', []))} skins, want the one union rig"


# ---------------------------------------------------------------- an emptied part = Hide

def test_an_emptied_part_is_named_in_the_send_sidecar():
    """Absence is never the signal — under the session layout most of the outfit is absent by design — so
    the emptied part is named explicitly, and the part that still has a mesh ships as normal."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B])
    _mesh(PART_A, parts[PART_A])              # PART_B's collection is left empty
    out, sent = _send()
    assert sent == [PART_A], f"the sent glb carries {sent}"
    assert _sent_sidecar(out, "part")["hiddenParts"] == [PART_B], \
        f"the sidecar says {_sent_sidecar(out, 'part')}"


def test_nothing_emptied_hides_nothing():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B])
    _mesh(PART_A, parts[PART_A])
    _mesh(PART_B, parts[PART_B])
    out, _sent = _send()
    assert _sent_sidecar(out, "part")["hiddenParts"] == [], \
        f"the sidecar says {_sent_sidecar(out, 'part')}"


def test_an_emptied_part_warns_and_does_not_block():
    """Deliberate, not accidental: it shows on the live status line before anything exports, and on the
    Send dialog (which draws the same warnings). It must not be a block."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A, PART_B], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    issues = _check()
    assert _severities(issues, "HARD") == [], f"an emptied part must not block: {issues}"
    soft = _severities(issues, "SOFT")
    assert len(soft) == 1 and rb.gf2_label(PART_B) in soft[0], f"want one emptied-part warning, got {soft}"
    assert "move a mesh back into the collection" in soft[0], \
        f"the warning must include the remedy: {soft[0]}"
    assert rb._refresh_live_status() == "1 warning — click Check Mesh for details", \
        rb._refresh_live_status()


def test_every_part_emptied_blocks_and_refuses():
    """One emptied part is a Hide. All of them is no deliverable at all, and there is nothing left to
    hide against either."""
    _reset()
    _mod, _ref, _parts, _arm = _layout([PART_A, PART_B], armature=True)
    hard = _severities(_check(), "HARD")
    assert any("Every part collection is empty" in m for m in hard), f"want the all-empty block, got {hard}"
    out = tempfile.mkdtemp(prefix="gf2send_")
    try:
        rb.gf2_send(out, "part.glb")
        assert False, "an all-empty scene must refuse to send"
    except RuntimeError as e:
        assert "Every part collection is empty" in str(e), f"the refusal must name the cause, got: {e}"
    assert not os.listdir(out), "a refused send must write nothing"


def test_an_open_all_session_emptied_to_nothing_still_blocks():
    """The same block, stated against the session that makes it meaningful: an open-all can write every
    part, so emptying them all really does leave an empty deliverable."""
    _reset()
    _mod, _ref, _parts, _arm = _layout([PART_A, PART_B], armature=True)
    rb._store_session({"part": None, "parts": [
        {"name": PART_A, "defaultEditName": "Body Edit 1", "edits": []},
        {"name": PART_B, "defaultEditName": "Cloth Edit 1", "edits": []}]})
    hard = _severities(_check(), "HARD")
    assert any("Every part collection is empty" in m for m in hard), f"want the all-empty block, got {hard}"
    out = tempfile.mkdtemp(prefix="gf2send_")
    try:
        rb.gf2_send(out, "_combined.glb")
        assert False, "an all-empty open-all session must refuse to send"
    except RuntimeError as e:
        assert "Every part collection is empty" in str(e), f"the refusal must name the cause, got: {e}"
    assert not os.listdir(out), "a refused send must write nothing"


def test_a_per_part_session_may_empty_its_one_part_to_hide_it():
    """A session that names one part holds exactly one part collection, so emptying it is the only way
    to say "hide this part". It warns, it sends, and the sidecar names the part — the rest of the mod
    still ships from its own files, so the deliverable is not empty."""
    _reset()
    _mod, _ref, _parts, _arm = _layout([PART_B], armature=True)
    _mesh(PART_A, rb._reference_root())          # the rest of the outfit rode along as context
    rb._store_session({"part": PART_B, "parts": [
        {"name": PART_A, "defaultEditName": "Body Edit 1", "edits": []},
        {"name": PART_B, "defaultEditName": "Cloth Edit 1", "edits": []}]})

    issues = _check()
    assert _severities(issues, "HARD") == [], f"a deliberate Hide must not block: {issues}"
    soft = _severities(issues, "SOFT")
    assert any("move a mesh back into the collection" in m for m in soft), \
        f"want the Hide remedy, got {soft}"

    out, sent = _send("_combined")
    assert sent == [], f"a Hide carries no mesh, but the glb holds {sent}"
    assert _sent_sidecar(out, "_combined")["hiddenParts"] == [PART_B], \
        f"the sidecar says {_sent_sidecar(out, '_combined')}"
    # a Hide writes the session glb and its sidecar, never the part's own workspace file
    assert sorted(os.listdir(out)) == ["_combined.gf2send.json", "_combined.glb"], \
        f"the send wrote {sorted(os.listdir(out))}"


def test_a_per_part_session_that_is_the_whole_mod_still_blocks_on_empty():
    """Hiding the only part the mod has leaves nothing to build, which is what the block is for. That
    session also sends over the part's own workspace file, so passing here would erase it."""
    _reset()
    _mod, _ref, _parts, _arm = _layout([PART_A], armature=True)
    rb._store_session({"part": PART_A, "parts": [
        {"name": PART_A, "defaultEditName": "Edit 1", "edits": []}]})
    hard = _severities(_check(), "HARD")
    assert any("Every part collection is empty" in m for m in hard), f"want the all-empty block, got {hard}"
    out = tempfile.mkdtemp(prefix="gf2send_")
    try:
        rb.gf2_send(out, "part.glb")
        assert False, "hiding the mod's only part must refuse to send"
    except RuntimeError as e:
        assert "Every part collection is empty" in str(e), f"the refusal must name the cause, got: {e}"
    assert not os.listdir(out), "a refused send must write nothing"


# ---------------------------------------------------------------- the edit each part was opened on

def test_the_send_sidecar_echoes_the_edit_each_part_was_opened_on():
    """The app stamps the edit id a part was opened on, and the send hands it straight back — that is how a
    return lands on the answer the modder was editing rather than on whichever one the part shows by the
    time it arrives. Blender reads none of it, so the only rule is that what goes out comes back."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B])
    _mesh(PART_A, parts[PART_A])
    _mesh(PART_B, parts[PART_B])
    rb._store_session({"part": None, "parts": [
        {"name": PART_A, "editId": "edit-0007", "defaultEditName": "Edit 2",
         "edits": [{"id": "edit-0007", "label": "Edit 1", "holdsAuthoredMesh": True}]},
        {"name": PART_B, "editId": "edit-0012", "defaultEditName": "Edit 2",
         "edits": [{"id": "edit-0012", "label": "Edit 1", "holdsAuthoredMesh": True}]},
    ]})
    out, _sent = _send("_combined")
    assert _sent_sidecar(out, "_combined")["editIds"] == {PART_A: "edit-0007", PART_B: "edit-0012"}, \
        f"the sidecar says {_sent_sidecar(out, '_combined')}"


def test_parts_with_no_opened_edit_target_new_destinations():
    """A session inventory with no opened existing id targets New using each producer default name."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B])
    _mesh(PART_A, parts[PART_A])
    _mesh(PART_B, parts[PART_B])
    rb._store_session({"part": None, "parts": [
        {"name": PART_A, "defaultEditName": "Body Edit 1", "edits": []},
        {"name": PART_B, "defaultEditName": "Cloth Edit 1", "edits": []},
    ]})
    out, _sent = _send("_combined")
    assert _sent_sidecar(out, "_combined")["editIds"] == {
        PART_A: {"new": "Body Edit 1"}, PART_B: {"new": "Cloth Edit 1"}}, \
        f"the sidecar says {_sent_sidecar(out, '_combined')}"


def test_an_emptied_part_still_carries_its_edit_id():
    """A Hide is an edit like any other and lands on the same named answer, so the echo covers the parts a
    session emptied as well as the ones it still holds a mesh for."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B])
    _mesh(PART_A, parts[PART_A])                             # PART_B's collection is left empty
    rb._store_session({"part": None, "parts": [
        {"name": PART_A, "editId": "edit-0001", "edits": [
            {"id": "edit-0001", "label": "Edit 1", "holdsAuthoredMesh": True}]},
        {"name": PART_B, "editId": "edit-0002", "edits": [
            {"id": "edit-0002", "label": "Edit 1", "holdsAuthoredMesh": True}]},
    ]})
    sidecar = _sent_sidecar(_send("_combined")[0], "_combined")
    assert sidecar["hiddenParts"] == [PART_B], f"the sidecar says {sidecar}"
    assert sidecar["editIds"] == {PART_A: "edit-0001", PART_B: "edit-0002"}, \
        f"the sidecar says {sidecar}"


# ---------------------------------------------------------------- what a send would replace

def test_the_send_dialog_warns_when_the_target_already_carries_an_edit():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._store_session({"part": PART_A, "parts": [{"name": PART_A, "editId": "edit-1",
                       "edits": [{"id": "edit-1", "label": "Edit 1",
                                  "holdsAuthoredMesh": True}]}]})
    _register(tempfile.mkdtemp(prefix="gf2op_"))

    op = _FakeOp()
    assert _send_operator()._gate(op, bpy.context) is None, f"a clean scene was blocked: {op.reports}"
    op._scope = rb._send_scope_lines()
    op._overwrite = rb._send_overwrite_warning(edit_targets=op._targets)
    _send_operator().draw(op, bpy.context)

    lines = op.layout.lines
    assert lines[0] == "Sending replaces the mesh work stored in Edit 1.", \
        f"the dialog drew {lines}"


def test_the_send_dialog_says_nothing_about_a_first_send():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._store_session({"part": PART_A, "parts": [
        {"name": PART_A, "defaultEditName": "Edit 1", "edits": []}]})
    _register(tempfile.mkdtemp(prefix="gf2op_"))
    assert rb._send_overwrite_warning() is None, rb._send_overwrite_warning()


def test_a_pending_send_does_not_claim_overwrite_before_live_acknowledgment():
    """Export completion is not app intake; only adopted live inventory may claim authored mesh work."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._store_session({"revision": 1, "part": PART_A, "parts": [
        {"name": PART_A, "defaultEditName": "Edit 1", "edits": []}]})
    _register(tempfile.mkdtemp(prefix="gf2op_"))
    assert rb._send_overwrite_warning() is None, "a first send has nothing to replace"

    _send()

    assert rb._send_overwrite_warning() is None, \
        "a pending export was treated as acknowledged inventory"
    assert rb._load_send_snapshot() is not None, "the pending Send snapshot was not retained"


def test_a_send_snapshot_matches_every_sidecar_target_including_a_hide():
    """The pending snapshot is the exact target union written to the sidecar, including emptied parts."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A, PART_B], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)     # PART_B's collection is emptied — a Hide
    rb._store_session({"part": None, "parts": [
        {"name": PART_A, "defaultEditName": "Body Edit 1", "edits": []},
        {"name": PART_B, "defaultEditName": "Cloth Edit 1", "edits": []}]})
    out, _sent = _send()
    sidecar = _sent_sidecar(out, "part")
    assert rb._load_send_snapshot()["targets"] == sidecar["editIds"], \
        f"snapshot {rb._load_send_snapshot()} does not match {sidecar}"


def test_no_session_description_warns_about_no_overwrite():
    """A hand-opened glb has nothing to say about the app's state, so the dialog stays quiet."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    assert rb._send_overwrite_warning() is None, rb._send_overwrite_warning()


class _FakeWm:
    """Records what invoke asked the window manager for, instead of opening a modal dialog a
    background run cannot show."""

    def __init__(self):
        self.dialogs = []

    def invoke_props_dialog(self, op, width=0):
        self.dialogs.append(op)
        return {'RUNNING_MODAL'}


class _CtxWithWm:
    """bpy.context with the window manager swapped for the recording fake: invoke decides between
    "dialog first" and "just send", and the decision is only observable through what it calls."""

    def __init__(self, wm):
        self.window_manager = wm

    def __getattr__(self, name):
        return getattr(bpy.context, name)


def _wired_op(cls):
    """A _FakeOp whose gate/execute route back through the operator class, so cls.invoke(op, …) runs
    the real decision logic against the fake instance."""
    op = _FakeOp()
    op._gate = lambda ctx: cls._gate(op, ctx)
    op.execute = lambda ctx: cls.execute(op, ctx)
    return op


def test_a_first_send_skips_the_dialog_and_confirms():
    """Nothing is replaced, so there is nothing to confirm BEFORE the send: it just goes, and the
    popup after the export is the feedback (the status-bar report alone is easy to miss)."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._store_session({"part": PART_A, "parts": [
        {"name": PART_A, "defaultEditName": "Edit 1", "edits": []}]})
    out = tempfile.mkdtemp(prefix="gf2op_")
    _register(out)

    cls = _send_operator()
    op = _wired_op(cls)
    wm = _FakeWm()
    with _captured_popups() as seen:
        result = cls.invoke(op, _CtxWithWm(wm), None)

    assert result == {'FINISHED'}, f"invoke returned {result} ({op.reports})"
    assert wm.dialogs == [], "a first send opened the confirm dialog"
    # the synthetic mesh also earns the tangent warning; the contract here is that the confirmation
    # popup CLOSES the send, whatever advisories preceded it
    assert [t for t, _ in seen][-1:] == ["Sent"], f"the export must confirm itself, popped: {seen}"
    assert os.path.exists(os.path.join(out, "part.glb")), "nothing was exported"


def test_an_overwriting_send_asks_before_writing_anything():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._store_session({"part": PART_A, "parts": [{"name": PART_A, "editId": "edit-1",
                       "edits": [{"id": "edit-1", "label": "Edit 1",
                                  "holdsAuthoredMesh": True}]}]})
    out = tempfile.mkdtemp(prefix="gf2op_")
    _register(out)

    cls = _send_operator()
    op = _wired_op(cls)
    wm = _FakeWm()
    with _captured_popups() as seen:
        cls.invoke(op, _CtxWithWm(wm), None)

    assert wm.dialogs == [op], "an overwriting send must confirm first"
    assert seen == [], f"nothing should pop before the dialog decides: {seen}"
    assert not os.path.exists(os.path.join(out, "part.glb")), "the send ran ahead of the confirm"


def test_plain_sent_popup_lists_an_emptied_part_after_export():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A, PART_B], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._store_session({"part": None, "parts": [
        {"name": PART_A, "defaultEditName": "Body Edit 1", "edits": []},
        {"name": PART_B, "defaultEditName": "Cloth Edit 1", "edits": []}]})
    out = tempfile.mkdtemp(prefix="gf2op_")
    _register(out)

    cls = _send_operator()
    op = _wired_op(cls)
    with _captured_popups() as seen:
        result = cls.invoke(op, _CtxWithWm(_FakeWm()), None)

    assert result == {'FINISHED'}, f"invoke returned {result} ({op.reports})"
    title, lines = seen[-1]
    assert title == "Sent", f"the final popup was {seen}"
    assert rb.gf2_emptied_part_confirm_line(PART_B) in lines, \
        f"the post-send popup omitted the emptied part: {lines}"


# ---------------------------------------------------------------- attribution checks

def test_object_in_a_part_collection_is_clean():
    _reset()
    _mod, _ref, parts, _arm = _layout(armature=True)
    _part_mesh(PART_A, parts[PART_A])
    assert _check() == [], f"a correctly attributed part reported {_check()}"


def test_mesh_directly_in_mod_is_hard_and_names_the_parts():
    _reset()
    mod, _ref, parts, _arm = _layout([PART_A, PART_B], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    _part_mesh(PART_B, parts[PART_B])
    _part_mesh("new_piece", mod)
    hard = _severities(_check(), "HARD")
    assert len(hard) == 1, f"want one HARD, got {hard}"
    assert "new_piece" in hard[0] and PART_A in hard[0] and PART_B in hard[0], \
        f"the message must name the parts it could move to: {hard[0]}"


def test_mesh_in_the_armature_collection_is_hard():
    _reset()
    mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    _part_mesh("stray", mod.children[rb.ARMATURE_COLLECTION])
    hard = _severities(_check(), "HARD")
    assert len(hard) == 1 and "stray" in hard[0], f"want one HARD naming stray, got {hard}"


def test_object_in_reference_raises_nothing():
    _reset()
    _mod, ref, parts, _arm = _layout(armature=True)
    _part_mesh(PART_A, parts[PART_A])
    _mesh("donor_body", ref)
    assert _check() == [], f"a Reference object reported {_check()}"


def test_scene_root_stray_is_hard():
    _reset()
    _mod, _ref, parts, _arm = _layout(armature=True)
    _part_mesh(PART_A, parts[PART_A])
    _mesh("dropped_here")                     # scene root: in neither tree
    hard = _severities(_check(), "HARD")
    assert len(hard) == 1, f"want one HARD, got {hard}"
    assert "dropped_here" in hard[0], hard[0]
    assert "will not be sent" in hard[0], f"the message must say it is not sent: {hard[0]}"
    assert rb.REFERENCE_COLLECTION in hard[0], f"the message must offer Reference: {hard[0]}"


def test_name_disagreeing_with_the_collection_is_soft():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B], armature=True)
    _part_mesh(PART_A, parts[PART_B])         # named for one part, sitting in the other
    _part_mesh("Cube", parts[PART_A])         # a name that claims nothing, so only the mismatch warns
    issues = _check()
    assert _severities(issues, "HARD") == [], f"a name mismatch must not block: {issues}"
    soft = _severities(issues, "SOFT")
    a, b = rb.gf2_label(PART_A), rb.gf2_label(PART_B)
    assert len(soft) == 1 and a in soft[0] and b in soft[0], f"want one SOFT, got {soft}"
    assert f"is sent as {b}" in soft[0], f"the warning must say which part it is sent as: {soft[0]}"
    # the message is read at a glance in a narrow sidebar popup, not parsed from full asset names
    assert PART_A not in soft[0] and len(soft[0]) < 110, f"the warning is too long to read: {soft[0]}"


def test_duplicate_of_a_part_in_its_own_collection_is_hard():
    """Blender's duplicate suffix means the copy is the same part by name, but a part compiles to one
    mesh, so two objects in one collection is a block and not a name warning."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    _part_mesh(PART_A + ".001", parts[PART_A])
    issues = _check()
    assert _severities(issues, "SOFT") == [], f"a duplicate must not read as a name mismatch: {issues}"
    hard = _severities(issues, "HARD")
    assert len(hard) == 1 and "2 meshes" in hard[0], f"want the one-mesh-per-part block, got {hard}"


def test_unnamed_new_object_in_a_part_is_clean():
    """A name that matches no part carries no claim, so only the collection speaks."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    _part_mesh("Cube", parts[PART_B])
    assert _check() == [], f"a freshly named object reported {_check()}"


def test_two_meshes_in_one_part_is_hard():
    """The designed workflow puts new geometry in the active part collection, which is exactly the case
    that must not slip through: unblocked, the addition exports alongside the part and the app reads
    one of them as the part."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    _part_mesh(PART_B, parts[PART_B])
    _part_mesh("added_horn", parts[PART_A])
    hard = _severities(_check(), "HARD")
    assert len(hard) == 1, f"want one HARD, got {hard}"
    assert rb.gf2_label(PART_A) in hard[0] and "added_horn" in hard[0], \
        f"the message must name both: {hard[0]}"
    assert "Ctrl+J" in hard[0], f"the message must say how to fix it: {hard[0]}"


def test_single_part_session_with_a_stray_added_mesh_is_hard():
    """The single-part session: the app reads the returned glb with FirstOrDefault, so an extra mesh
    landing at index 0 replaces the part's geometry. It must never get that far."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    _part_mesh("Cube", parts[PART_A])         # added with the part collection active
    hard = _severities(_check(), "HARD")
    assert len(hard) == 1 and "Cube" in hard[0], f"want one HARD naming the addition, got {hard}"


def test_nested_mesh_counts_toward_the_part():
    """The count reads the whole part tree, the same depth the export scope does."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    _part_mesh("tucked_away", _collection("sub", parts[PART_A]))
    hard = _severities(_check(), "HARD")
    assert any("tucked_away" in m and "2 meshes" in m for m in hard), \
        f"a mesh nested under the part must count: {hard}"


def test_empty_mod_blocks():
    _reset()
    _mod, ref, _parts, _arm = _layout([], armature=True)
    _mesh("donor_body", ref)
    hard = _severities(_check(), "HARD")
    assert len(hard) == 1 and rb.MOD_COLLECTION in hard[0], f"want one HARD about Mod, got {hard}"


def test_an_empty_scene_blocks():
    """The check gate has to match the send's, or an all-empty scene reads as ready and then the Send
    raises instead of reporting."""
    _reset()
    _layout([], armature=True)
    hard = _severities(_check(), "HARD")
    assert any(rb.MOD_COLLECTION in m for m in hard), f"an empty scene must block, got {_check()}"


def test_excluded_part_collection_is_hard():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    lc = rb._layer_collection_for(parts[PART_A])
    lc.exclude = True
    hard = _severities(_check(), "HARD")
    assert any(PART_A in m and "excluded" in m for m in hard), \
        f"an excluded part collection must block, got {hard}"


def test_a_modders_own_folder_under_mod_is_not_a_part():
    """A collection the modder makes under Mod is a folder, not a part. Its meshes have no part, and
    the message offering somewhere to move them must not offer the folder."""
    _reset()
    mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    scratch = _collection("scratch stuff", mod)
    _part_mesh("wip_blob", scratch)
    assert [c.name for c in rb.gf2_part_collections()] == [PART_A], \
        f"an unmarked folder became a part: {[c.name for c in rb.gf2_part_collections()]}"
    hard = _severities(_check(), "HARD")
    assert len(hard) == 1 and "wip_blob" in hard[0], f"want one HARD naming the blob, got {hard}"
    assert "scratch stuff" not in hard[0], f"the folder must not be offered as a part: {hard[0]}"


def test_a_part_collection_squatted_out_of_its_name_is_hard():
    """`bpy.data.collections.new` resolves a name taken anywhere in the file by suffixing `.001`, so
    a collection already carrying the part's name pushes the real part off its own name and the mesh
    would ship as a part the app has no target for."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "one.glb"))
        _reset()
        _collection(PART_A, bpy.context.scene.collection)   # a squatter, outside Mod entirely
        rb.gf2_import(src)

    parts = [c.name for c in rb.gf2_part_collections()]
    assert parts == [PART_A + ".001"], f"the part collection is {parts}, want the suffixed one"
    hard = _severities(_check(), "HARD")
    assert any(PART_A in m and "already named" in m for m in hard), \
        f"a squatted part name must block, got {hard}"


def test_an_unsquatted_part_name_raises_nothing():
    """The suffix check keys on the name, so the ordinary case must stay silent."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    assert _check() == [], f"an unsquatted part reported {_check()}"


def test_a_renamed_part_collection_is_hard_and_send_refuses():
    """The marker carries the part's contract name. A renamed collection would ship its mesh as a
    part the app has no target for, so it blocks at the checks AND at the send choke point."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    parts[PART_A].name = "my_edit"
    hard = _severities(_check(), "HARD")
    assert any("my_edit" in m and "renamed" in m for m in hard), \
        f"a renamed part collection must block, got {hard}"
    out = tempfile.mkdtemp(prefix="gf2send_")
    try:
        rb.gf2_send(out, "part.glb")
        assert False, "a renamed part collection must refuse to send"
    except RuntimeError as e:
        assert "renamed" in str(e), f"the refusal must name the cause, got: {e}"
    assert not os.listdir(out), "a refused send must write nothing"


def test_stray_message_offers_reference_only_when_it_exists():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True, reference=False)
    _part_mesh(PART_A, parts[PART_A])
    _mesh("dropped_here")
    hard = _severities(_check(), "HARD")
    assert len(hard) == 1 and "dropped_here" in hard[0], f"want one HARD, got {hard}"
    assert rb.REFERENCE_COLLECTION not in hard[0], \
        f"a collection that isn't there must not be offered: {hard[0]}"


def test_object_linked_into_both_trees_ships():
    """Mod wins. The docstring states it; this pins it."""
    _reset()
    _mod, ref, parts, _arm = _layout([PART_A])
    both = _mesh(PART_A, parts[PART_A])
    ref.objects.link(both)
    assert rb._in_tree(both, ref), "the fixture failed to link the object into Reference"
    _out, sent = _send()
    assert sent == [PART_A], f"an object in both trees must ship: {sent}"


def _imported_slots(mo):
    """Two material slots recorded in the baseline, as an imported part arrives with them."""
    for name in ("skin_mat", "cloth_mat"):
        mo.data.materials.append(bpy.data.materials.new(name))
    rb._snapshot_baseline([mo], None)


def test_material_slot_change_is_soft():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    mo = _part_mesh(PART_A, parts[PART_A])
    _imported_slots(mo)
    first, second = mo.data.materials[0], mo.data.materials[1]
    mo.data.materials[0], mo.data.materials[1] = second, first      # reorder the imported slots
    soft = _severities(_check(), "SOFT")
    assert len(soft) == 1 and "material slots changed" in soft[0], f"want the slot warning, got {soft}"
    assert "face range" in soft[0], f"the warning must say what a reorder does: {soft[0]}"


def test_a_slot_appended_after_the_imported_ones_is_not_warned():
    """An appended slot is a new submesh the app takes; only the imported slots have face ranges."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    mo = _part_mesh(PART_A, parts[PART_A])
    _imported_slots(mo)
    mo.data.materials.append(bpy.data.materials.new("added_mat"))
    assert _check() == [], _check()


# ---------------------------------------------------------------- a slot's position survives the trip

def _slotted_mesh(name, coll, materials, face_slots):
    """A part mesh of one triangle per entry of `face_slots`, each on that material slot, over the slots
    `materials` names. A name repeated in `materials` is one material in two slots."""
    verts, faces = [], []
    for i in range(len(face_slots)):
        verts += [(i, 0, 0), (i + 0.9, 0, 0), (i, 0.9, 0)]
        faces.append((3 * i, 3 * i + 1, 3 * i + 2))
    me = bpy.data.meshes.new(name)
    me.from_pydata(verts, [], faces)
    me.update()
    for material in materials:
        me.materials.append(bpy.data.materials.get(material) or bpy.data.materials.new(material))
    for poly, slot in zip(me.polygons, face_slots):
        poly.material_index = slot
    ob = bpy.data.objects.new(name, me)
    coll.objects.link(ob)
    _weight_all(ob)
    arm = rb._session_armature()
    return _bind(ob, arm) if arm is not None else ob


def _sent_slots(out_dir, stem="part"):
    """What each primitive of the sent glb's one mesh says: (material name, the slot it names)."""
    doc = _sent_doc(out_dir, stem)
    materials = doc.get("materials", [])
    return [(materials[p["material"]]["name"] if "material" in p else None,
             (p.get("extras") or {}).get(rb.SUBMESH_EXTRA))
            for p in doc["meshes"][0]["primitives"]]


def _face_slots(mo):
    return [poly.material_index for poly in mo.data.polygons]


def test_send_names_the_slot_of_each_primitive():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _slotted_mesh(PART_A, parts[PART_A], ["first", "second", "third"], [0, 1, 2])
    out, _sent = _send()
    assert _sent_slots(out) == [("first", 0), ("second", 1), ("third", 2)], _sent_slots(out)


def test_a_slot_with_no_faces_keeps_the_later_slots_in_place():
    """The exporter writes nothing for a slot with no faces. The slots after it still say which they
    are, so their faces do not come back one material lower."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _slotted_mesh(PART_A, parts[PART_A], ["first", "second", "third"], [1, 2, 2])
    out, _sent = _send()
    assert _sent_slots(out) == [("second", 1), ("third", 2)], _sent_slots(out)


def test_a_slot_emptied_in_the_middle_is_skipped_the_same_way():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _slotted_mesh(PART_A, parts[PART_A], ["first", "second", "third"], [0, 2])
    out, _sent = _send()
    assert _sent_slots(out) == [("first", 0), ("third", 2)], _sent_slots(out)


def test_faces_a_modifier_leaves_on_their_slot_are_named_as_sent():
    """The slots are read off the mesh the export writes, modifiers applied."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    mo = _slotted_mesh(PART_A, parts[PART_A], ["first", "second", "third"], [1, 2])
    mirror = mo.modifiers.new(name="Mirror", type="MIRROR")
    mirror.use_axis[0] = True
    out, _sent = _send()
    assert _sent_slots(out) == [("second", 1), ("third", 2)], _sent_slots(out)


def test_two_slots_sharing_a_material_each_keep_a_named_slot():
    """One material in two slots: whatever the exporter writes for it, every primitive names a slot
    that holds its material, and no two name the same one."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True)
    _slotted_mesh(PART_A, parts[PART_A], ["shared", "other", "shared"], [0, 1, 2])
    out, _sent = _send()
    sent = _sent_slots(out)
    slots = [slot for _material, slot in sent]
    assert len(set(slots)) == len(slots) and None not in slots, sent
    for material, slot in sent:
        assert ["shared", "other", "shared"][slot] == material, sent


def _named_source_glb(path, materials, face_slots, positions):
    """A rigged one-part glb as the app writes one: a primitive per slot in use, each naming its position."""
    _reset()
    arm = _armature()
    ob = _slotted_mesh(PART_A, bpy.context.scene.collection, materials, face_slots)
    ob.parent = arm
    ob.modifiers.new(name="Armature", type="ARMATURE").object = arm
    for o in bpy.data.objects:
        o.select_set(True)
    bpy.ops.export_scene.gltf(filepath=path, export_format="GLB", export_skins=True, use_selection=True)
    root, binary = rb._gf2_glb_read(path)
    primitives = root["meshes"][0]["primitives"]
    assert len(primitives) == len(positions), (len(primitives), positions)
    for primitive, position in zip(primitives, positions):
        primitive["extras"] = {rb.SUBMESH_EXTRA: position}
    rb._gf2_glb_write(path, root, binary)
    return path


def test_import_puts_a_slot_with_no_faces_back_in_its_place():
    """A part whose first slot has no faces arrives as two primitives naming slots 1 and 2. It opens with
    three slots, the first holding no faces, and each face on the material it came with."""
    with tempfile.TemporaryDirectory() as d:
        src = _named_source_glb(os.path.join(d, "one.glb"), ["second", "third"], [0, 1, 1], [1, 2])
        _reset()
        meshes, _arms = rb.gf2_import(src)
    mo = meshes[0]
    names = [slot.material.name for slot in mo.material_slots]
    assert len(names) == 3 and names[1:] == ["second", "third"], names
    assert names[0].startswith("gf2_submesh0"), names
    assert _face_slots(mo) == [1, 2, 2], _face_slots(mo)
    assert _check() == [], f"a fresh import is not clean: {_check()}"


def test_import_leaves_a_part_whose_slots_are_in_order_alone():
    with tempfile.TemporaryDirectory() as d:
        src = _named_source_glb(os.path.join(d, "one.glb"), ["first", "second"], [0, 1], [0, 1])
        _reset()
        meshes, _arms = rb.gf2_import(src)
    mo = meshes[0]
    assert [slot.material.name for slot in mo.material_slots] == ["first", "second"]
    assert _face_slots(mo) == [0, 1], _face_slots(mo)


def test_import_refuses_a_file_whose_slots_cannot_be_put_in_order():
    """Two primitives naming slots 1 and 2 over ONE material import as one slot, so nothing says which
    faces belong on which. The open stops and names the part."""
    with tempfile.TemporaryDirectory() as d:
        src = _named_source_glb(os.path.join(d, "one.glb"), ["same", "same"], [0, 1], [1, 2])
        _reset()
        try:
            rb.gf2_import(src)
        except RuntimeError as e:
            assert PART_A in str(e) and "material slots" in str(e), str(e)
        else:
            raise AssertionError("the open went ahead with its slots out of order")


def test_a_part_with_an_empty_slot_goes_out_as_it_came_in():
    """Opened and sent back untouched, the part names the same slots it arrived naming."""
    with tempfile.TemporaryDirectory() as d:
        src = _named_source_glb(os.path.join(d, "part.glb"), ["second", "third"], [0, 1], [1, 2])
        _reset()
        rb.gf2_import(src)
        out = tempfile.mkdtemp(prefix="gf2send_")
        rb.gf2_send(out, "part.glb")
    assert _sent_slots(out) == [("second", 1), ("third", 2)], _sent_slots(out)


def test_faces_moved_onto_the_restored_slot_send_on_it():
    """The slot put back with no faces is an ordinary slot: faces assigned to it send as that slot."""
    with tempfile.TemporaryDirectory() as d:
        src = _named_source_glb(os.path.join(d, "part.glb"), ["second", "third"], [0, 1], [1, 2])
        _reset()
        meshes, _arms = rb.gf2_import(src)
        meshes[0].data.polygons[0].material_index = 0
        out = tempfile.mkdtemp(prefix="gf2send_")
        rb.gf2_send(out, "part.glb")
    sent = _sent_slots(out)
    assert [slot for _material, slot in sent] == [0, 2], sent


# ---------------------------------------------------------------- checks scope to what ships

def test_reference_object_gets_no_transform_warning():
    """Reference is scenery: a donor body dragged aside to work against is exactly what the collection
    is for, and it never reaches the export."""
    _reset()
    _mod, ref, parts, _arm = _layout(armature=True)
    mine = _part_mesh(PART_A, parts[PART_A])
    donor = _mesh("donor_body", ref)
    rb._snapshot_baseline([mine, donor], rb._session_armature())
    donor.location = (0.0, 3.0, 0.0)
    donor.scale = (-2.0, 2.0, 2.0)
    assert _check() == [], f"a moved and mirrored Reference object warned: {_check()}"


def test_a_scaled_skinned_mod_object_is_not_warned():
    """The exporter bakes a skinned mesh's object transform into its vertices once and writes the node
    at identity, so the part arrives as it looks here. Nothing to say."""
    _reset()
    _mod, _ref, parts, arm = _layout(armature=True)
    mo = _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._snapshot_baseline([mo], arm)
    mo.location = (0.0, 3.0, 0.0)
    mo.scale = (2.0, 2.0, 2.0)
    assert _check() == [], f"an ordinary Object-mode transform warned: {_check()}"


def test_a_mirrored_skinned_mod_object_reads_inside_out():
    """The one thing the bake does not carry: the geometry mirrors and the winding does not."""
    _reset()
    _mod, _ref, parts, arm = _layout(armature=True)
    mo = _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._snapshot_baseline([mo], arm)
    mo.scale = (-1.0, 1.0, 1.0)
    soft = _severities(_check(), "SOFT")
    assert len(soft) == 1 and "inside-out" in soft[0], f"want the mirror warning, got {soft}"


def test_an_unskinned_mod_objects_transform_is_warned_as_dropped():
    """A declared unskinned part exports with no skin, so its transform rides the glb node — and the
    app reads positions only. The whole placement is lost, silently, without this."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A])
    mo = _mesh(PART_A, parts[PART_A])
    rb._store_session({"part": PART_A,
                       "parts": [{"name": PART_A, "unskinned": True,
                                  "defaultEditName": "Edit 1", "edits": []}]})
    rb._snapshot_baseline([mo], None)
    mo.location = (0.0, 3.0, 0.0)
    soft = _severities(_check(), "SOFT")
    assert len(soft) == 1 and "has no skeleton" in soft[0], f"want the dropped-transform warning: {soft}"
    assert "Ctrl+A" in soft[0], f"the warning must name the fix: {soft[0]}"


def test_an_unskinned_mod_object_left_where_it_arrived_is_not_warned():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A])
    mo = _mesh(PART_A, parts[PART_A])
    rb._store_session({"part": PART_A,
                       "parts": [{"name": PART_A, "unskinned": True,
                                  "defaultEditName": "Edit 1", "edits": []}]})
    rb._snapshot_baseline([mo], None)
    assert _check() == [], f"an untouched unskinned part warned: {_check()}"


def test_a_baseline_recorded_before_the_move_check_warns_about_nothing():
    """An older bridge recorded scale alone. A component it never wrote cannot be compared, and an
    absent value must never read as a change."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A])
    mo = _mesh(PART_A, parts[PART_A])
    rb._store_session({"part": PART_A,
                       "parts": [{"name": PART_A, "unskinned": True,
                                  "defaultEditName": "Edit 1", "edits": []}]})
    bpy.context.scene["gf2_baseline"] = json.dumps({"bones": [], "slots": {},
                                                    "scale": {PART_A: [1.0, 1.0, 1.0]}})
    mo.location = (0.0, 3.0, 0.0)
    assert _check() == [], f"a pre-move baseline produced a warning: {_check()}"


def test_reference_object_does_not_block_on_weights():
    _reset()
    _mod, ref, parts, arm = _layout([PART_A], armature=True)
    _part_mesh(PART_A, parts[PART_A])
    _mesh("donor_body", ref)                  # unweighted, and it must not matter
    assert _check() == [], f"an unweighted Reference object blocked the send: {_check()}"


def test_unweighted_mod_object_still_blocks():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A])
    _mesh(PART_A, parts[PART_A])              # unweighted, no armature to solve it
    hard = _severities(_check(), "HARD")
    assert any("no weight" in m for m in hard), f"want the unweighted-vertex block, got {hard}"


def test_a_declared_unskinned_part_does_not_block():
    """A static prop's session: no armature, no weights. Every vertex would count as unsolvable, so
    without the app's declaration the gate blocks the part's every send."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A])
    _mesh(PART_A, parts[PART_A])
    rb._store_session({"part": PART_A,
                       "parts": [{"name": PART_A, "unskinned": True,
                                  "defaultEditName": "Edit 1", "edits": []}]})
    assert _check() == [], f"a declared unskinned part blocked the send: {_check()}"


def test_a_skinned_part_whose_armature_is_gone_still_blocks():
    """The declaration is per part, and this one says the part IS skinned — a deleted armature is a
    real authoring error and has to keep reading as one."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A])
    _mesh(PART_A, parts[PART_A])
    rb._store_session({"part": PART_A,
                       "parts": [{"name": PART_A, "unskinned": False,
                                  "defaultEditName": "Edit 1", "edits": []}]})
    hard = _severities(_check(), "HARD")
    assert any("no weight" in m for m in hard), f"want the unweighted-vertex block, got {hard}"


def test_a_declared_unskinned_part_sends():
    """The gate is only half of it: the send itself runs the bone-heat fill, which must also leave an
    unskinned part alone rather than report on it."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A])
    _mesh(PART_A, parts[PART_A])
    rb._store_session({"part": PART_A,
                       "parts": [{"name": PART_A, "unskinned": True,
                                  "defaultEditName": "Edit 1", "edits": []}]})
    _out, sent = _send()
    assert sent == [PART_A], f"the sent glb carries {sent}"


# ---------------------------------------------------------------- export scope

def test_send_exports_mod_only():
    _reset()
    _mod, ref, parts, _arm = _layout([PART_A, PART_B])
    _mesh(PART_A, parts[PART_A])
    _mesh(PART_B, parts[PART_B])
    _mesh("donor_body", ref)
    _out, sent = _send()
    assert sent == sorted([PART_A, PART_B]), f"the sent glb carries {sent}"


def test_send_leaves_a_modders_own_folder_under_mod_out():
    """The checks bless only the marked part collections, so the export scope must read the same
    place. A mesh in a folder the modder made under Mod is HARD-checked; on the checkless headless
    path nothing else would keep it out of the deliverable."""
    _reset()
    mod, _ref, parts, _arm = _layout([PART_A])
    _mesh(PART_A, parts[PART_A])
    _mesh("wip_blob", _collection("scratch stuff", mod))
    assert [o.name for o in rb.gf2_shipping_meshes()] == [PART_A], \
        f"the export scope is {[o.name for o in rb.gf2_shipping_meshes()]}"
    _out, sent = _send()
    assert sent == [PART_A], f"the folder's mesh shipped: {sent}"


def test_send_leaves_a_mesh_sitting_directly_in_mod_out():
    _reset()
    mod, _ref, parts, _arm = _layout([PART_A])
    _mesh(PART_A, parts[PART_A])
    _mesh("new_piece", mod)
    _out, sent = _send()
    assert sent == [PART_A], f"an unattributed mesh in Mod shipped: {sent}"


def test_send_refuses_when_meshes_exist_but_none_is_in_a_part():
    """The empty-scope refusal covers more than a literally empty Mod: with nothing attributed there
    is no deliverable, and overwriting the workspace glb with an empty one destroys the modder's work."""
    _reset()
    mod, _ref, _parts, _arm = _layout([])
    _mesh("wip_blob", _collection("scratch stuff", mod))
    try:
        _send()
    except RuntimeError as e:
        assert "part collection" in str(e), f"unhelpful refusal: {e}"
        return
    raise AssertionError("a send with nothing in a part collection must refuse")


def test_send_leaves_a_scene_root_stray_out():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A])
    _mesh(PART_A, parts[PART_A])
    _mesh("dropped_here")
    _out, sent = _send()
    assert sent == [PART_A], f"the sent glb carries {sent}"


def test_send_ships_a_hidden_mod_mesh():
    """Hiding is working state. It must not change the deliverable."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B])
    _mesh(PART_A, parts[PART_A])
    _mesh(PART_B, parts[PART_B]).hide_set(True)
    _out, sent = _send()
    assert sent == sorted([PART_A, PART_B]), f"a hidden part dropped out: {sent}"
    assert bpy.data.objects[PART_B].hide_get(), "the send left the hidden part visible"


def test_send_writes_the_sidecar_last():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A])
    _mesh(PART_A, parts[PART_A])
    out, _sent = _send("one")
    assert os.path.exists(os.path.join(out, "one.gf2send.json")), "no write-complete sidecar"


def test_send_names_each_mesh_for_its_part_collection():
    """The collection IS the part. An object named for one part sitting in another must come back as
    the collection's part, because that name is what the app re-splits the glb by."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B])
    _mesh(PART_A, parts[PART_B])              # named body, sitting in cloth
    out, sent = _send()
    assert sent == [PART_B], f"the glb names the mesh {sent}, want the collection's name"
    assert _sent_node_names(out, "part") == [PART_A], \
        f"the object's own name belongs on the node: {_sent_node_names(out, 'part')}"


def test_send_names_a_freshly_added_object_for_its_part():
    """A brand-new object dragged into a part collection ships as that part, not under `Cube`."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A])
    ob = _mesh("Cube", parts[PART_A])
    ob.data.name = "Cube"
    _out, sent = _send()
    assert sent == [PART_A], f"the glb names the mesh {sent}"


def test_send_restores_the_mesh_data_names():
    """The renaming is export plumbing. The modder's scene comes back exactly as it was."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B])
    a = _mesh(PART_A, parts[PART_B])
    b = _mesh("scratch", parts[PART_A])
    b.data.name = PART_B                      # a data name another part wants: the collision case
    before = {me.name for me in bpy.data.meshes}
    _send()
    assert a.data.name == PART_A, f"data name left as {a.data.name}"
    assert b.data.name == PART_B, f"data name left as {b.data.name}"
    assert {me.name for me in bpy.data.meshes} == before, "the send left renamed data blocks behind"


def test_a_failed_send_restores_hide_state():
    """The failure path restores as thoroughly as the happy one. An excluded part collection aborts the
    send midway through, and hide state the send unwound is not something the modder can put back."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B], armature=True)
    a = _mesh(PART_A, parts[PART_A])
    b = _mesh(PART_B, parts[PART_B])
    a.hide_set(True)
    rb._layer_collection_for(parts[PART_B]).exclude = True
    try:
        _send()
    except RuntimeError as e:
        assert PART_B in str(e), f"the refusal must name what it could not select: {e}"
    else:
        raise AssertionError("a send that cannot select a shipping object must refuse")
    assert a.hide_get(), "the failed send left a hidden part unhidden"
    assert b.data.name == PART_B, f"the failed send left a renamed data block: {b.data.name}"


def test_a_failed_send_restores_the_armature_hide_state():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A, PART_B], armature=True)
    _mesh(PART_A, parts[PART_A])
    _mesh(PART_B, parts[PART_B])
    _arm.hide_set(True)                       # an armature the modder hid
    rb._layer_collection_for(parts[PART_B]).exclude = True
    try:
        _send()
    except RuntimeError:
        pass
    assert _arm.hide_get(), "the failed send left the armature unhidden"


def test_a_donor_rig_in_reference_neither_ships_nor_is_consulted():
    """Reference is where a donor body and its rig belong. Neither may reach the deliverable, and the
    donor rig must not become the bone-heat source or the bone-rename baseline."""
    _reset()
    _mod, ref, parts, arm = _layout([PART_A], armature=True)
    mo = _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    # name-sorts ahead of the session armature, and its bones are named differently, so consulting it
    # would show up as renamed bones
    donor_rig = _armature("AAA_donor_rig", coll=ref, bone="donor_root")
    _bind(_weight_all(_mesh("AAA_donor_body", ref), group="donor_root"), donor_rig)
    rb._snapshot_baseline([mo], rb._session_armature())
    assert rb._session_armature() is arm, \
        f"the session armature is {rb._session_armature().name}, want the Mod tree's"
    assert _check() == [], f"a Reference donor rig disturbed the checks: {_check()}"

    out, sent = _send()
    assert sent == [PART_A], f"the sent glb carries {sent}"
    doc = _sent_doc(out, "part")
    assert len(doc.get("skins", [])) == 1, f"the glb carries {len(doc.get('skins', []))} skins, want 1"
    nodes = _sent_node_names(out, "part")
    assert donor_rig.name not in nodes and "AAA_donor_body" not in nodes, f"donor nodes shipped: {nodes}"
    assert "donor_root" not in nodes, f"the donor rig's bones shipped: {nodes}"


def test_the_fill_reaches_a_piece_bone_heat_cannot_heat_on_its_own():
    """A game mesh is cut into pieces along its seams. Bone heat heats a vertex only when its nearest bone
    is in view, and fails for every bone when one piece gets no heat. Here the bone sits inside a closed
    box and a small triangle floats above the lid, cut off from a second triangle only by a seam: alone,
    bone heat weights nothing. The fill welds its throwaway copy across the seam, so the triangle takes
    heat from the piece that reaches a box corner, and the part's own mesh keeps its split vertices."""
    _reset()
    arm = bpy.data.armatures.new("Armature")
    ao = bpy.data.objects.new("Armature", arm)
    bpy.context.scene.collection.objects.link(ao)
    bpy.context.view_layer.objects.active = ao
    bpy.ops.object.mode_set(mode="EDIT")
    b = arm.edit_bones.new("spine_33334444")
    b.head, b.tail = (0, 0, -0.5), (0, 0, 0.5)
    bpy.ops.object.mode_set(mode="OBJECT")
    box = [(-1, -1, -1), (1, -1, -1), (1, 1, -1), (-1, 1, -1), (-1, -1, 1), (1, -1, 1), (1, 1, 1), (-1, 1, 1)]
    box_faces = [(0, 3, 2, 1), (4, 5, 6, 7), (0, 1, 5, 4), (1, 2, 6, 5), (2, 3, 7, 6), (3, 0, 4, 7)]
    floating = [(0, 0, 1.5), (0.5, 0, 1.5), (0, 0.5, 1.5)]            # 8-10, above the lid
    bridge = [(0, 0, 1.5), (1, 1, 1), (0.5, 0.5, 1.8)]                 # 11-13: seam copy, corner copy, tip
    me = bpy.data.meshes.new(PART_A)
    me.from_pydata(box + floating + bridge, [], box_faces + [(8, 9, 10), (11, 12, 13)])
    me.update()
    mo = _bind(bpy.data.objects.new(PART_A, me), ao)
    bpy.context.scene.collection.objects.link(mo)

    filled, still = rb.gf2_fill_missing_weights([mo], ao)

    assert (filled, still) == (14, 0), f"the fill solved {filled} and left {still}"
    assert len(mo.data.vertices) == 14 and len(mo.data.polygons) == 8, "the fill changed the part's own mesh"


def test_the_fill_uses_the_mod_armature_not_a_reference_rig():
    """Bone-heat runs off the session armature, so an unweighted vertex comes back weighted to the
    skeleton the app will compile against."""
    _reset()
    _mod, ref, parts, _arm = _layout([PART_A], armature=True)
    mo = _mesh(PART_A, parts[PART_A])                  # unweighted: the fill has work to do
    _armature("AAA_donor_rig", coll=ref, bone="donor_root")
    filled, still = rb.gf2_fill_missing_weights([mo], rb._session_armature())
    assert (filled, still) == (3, 0), f"the fill solved {filled} and left {still}"
    assert {vg.name for vg in mo.vertex_groups} == {"root"}, \
        f"the fill wrote {[vg.name for vg in mo.vertex_groups]}, want the Mod armature's bone"


def test_send_refuses_an_empty_mod():
    _reset()
    _mod, ref, _parts, _arm = _layout([])
    _mesh("donor_body", ref)
    try:
        _send()
    except RuntimeError as e:
        assert rb.MOD_COLLECTION in str(e), f"unhelpful refusal: {e}"
        return
    raise AssertionError("a send with an empty Mod must refuse, not write a geometry-less glb")


# ---------------------------------------------------------------- a pasted mesh's skin

GAME_BONES = ("hip_11112222", "spine_33334444")


def _refusal(stem="part"):
    """Run gf2_send expecting it to refuse. Returns (refusal message, files the send wrote)."""
    out = tempfile.mkdtemp(prefix="gf2send_")
    try:
        rb.gf2_send(out, stem + ".glb")
    except RuntimeError as e:
        return str(e), os.listdir(out)
    raise AssertionError("the send wrote a glb it must refuse")


def _skin_joint_names(doc):
    return sorted(doc["nodes"][j]["name"] for s in doc.get("skins", []) for j in s["joints"])


def test_a_pasted_mesh_still_bound_to_its_own_rig_blocks_and_send_refuses():
    """The glTF export drops the skin of a mesh whose armature is not exported."""
    _reset()
    _mod, ref, parts, _arm = _layout([PART_A], armature=True, bones=GAME_BONES)
    pasted_rig = _armature("Pasted_Rig", coll=ref, bone=GAME_BONES)
    _bind(_weight_all(_mesh(PART_A, parts[PART_A]), group="hip_11112222"), pasted_rig)
    hard = _severities(_check(), "HARD")
    assert hard == [rb.gf2_binding_line(PART_A, ["Pasted_Rig"])], hard
    msg, written = _refusal()
    assert "'Pasted_Rig'" in msg and written == [], (msg, written)


def test_a_mesh_with_a_second_armature_modifier_for_another_rig_blocks():
    """An armature parent or modifier naming another rig changes what the export writes, so the session
    armature deforming the mesh as well is not enough."""
    _reset()
    _mod, ref, parts, arm = _layout([PART_A], armature=True, bones=GAME_BONES)
    pasted_rig = _armature("Pasted_Rig", coll=ref, bone=GAME_BONES)
    mo = _bind(_weight_all(_mesh(PART_A, parts[PART_A]), group="hip_11112222"), arm)
    mo.modifiers.new(name="Armature.001", type="ARMATURE").object = pasted_rig
    assert _severities(_check(), "HARD") == [rb.gf2_binding_line(PART_A, ["Pasted_Rig"])], _check()


def test_a_weighted_mesh_bound_to_no_armature_blocks():
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A], armature=True, bones=GAME_BONES)
    _weight_all(_mesh(PART_A, parts[PART_A]), group="hip_11112222")
    assert _severities(_check(), "HARD") == [rb.gf2_binding_line(PART_A, [])], _check()


def test_another_rigs_game_bones_block_and_send_refuses():
    """A mesh from another outfit, re-bound to the session armature with its own vertex groups: the
    export would move the weight on the other outfit's bone onto a bone the game does not have, and
    rescale the split vertex onto the shared bone."""
    _reset()
    _mod, ref, parts, arm = _layout([PART_A], armature=True, bones=GAME_BONES)
    _armature("Pasted_Rig", coll=ref, bone=("hip_11112222", "skirt_55556666"))
    mo = _bind(_mesh(PART_A, parts[PART_A]), arm)
    hip, skirt = mo.vertex_groups.new(name="hip_11112222"), mo.vertex_groups.new(name="skirt_55556666")
    hip.add([0], 1.0, "REPLACE")
    skirt.add([1], 1.0, "REPLACE")
    hip.add([2], 0.5, "REPLACE")
    skirt.add([2], 0.5, "REPLACE")
    hard = _severities(_check(), "HARD")
    assert hard == [rb.gf2_off_skeleton_line(PART_A, 2, {"skirt_55556666"})], hard
    msg, written = _refusal()
    assert "'skirt_55556666'" in msg and written == [], (msg, written)


def test_a_foreign_rigs_bones_block_and_are_not_reported_as_unweighted():
    _reset()
    _mod, ref, parts, arm = _layout([PART_A], armature=True, bones=GAME_BONES)
    _armature("Foreign_Rig", coll=ref, bone=("Hips", "Spine"))
    _bind(_weight_all(_mesh(PART_A, parts[PART_A]), group="Spine"), arm)
    hard = _severities(_check(), "HARD")
    assert hard == [rb.gf2_off_skeleton_line(PART_A, 3, {"Spine"})], hard


def test_weight_on_a_session_bone_with_no_game_identity_blocks():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True, bones=GAME_BONES + ("Root",))
    _bind(_weight_all(_mesh(PART_A, parts[PART_A]), group="Root"), arm)
    hard = _severities(_check(), "HARD")
    assert hard == [rb.gf2_off_skeleton_line(PART_A, 3, {"Root"})], hard


def test_a_vertex_weighted_only_to_a_mask_group_is_filled_from_the_skeleton():
    """A group naming no bone is outside the skin. A vertex weighted only there would export onto a
    bone the game does not have, so the send fills it from the session armature like an unweighted
    vertex, and the sent skin names the game bones alone."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True, bones=GAME_BONES)
    mo = _bind(_mesh(PART_A, parts[PART_A]), arm)
    mo.vertex_groups.new(name="Mask").add([0], 1.0, "REPLACE")
    mo.vertex_groups.new(name="hip_11112222").add([1, 2], 1.0, "REPLACE")
    assert _check() == [], _check()
    out, sent = _send()
    assert sent == [PART_A], sent
    joints = _skin_joint_names(_sent_doc(out, "part"))
    assert joints == sorted(GAME_BONES), joints
    skin = {g.index for g in mo.vertex_groups if g.name in GAME_BONES}
    assert sum(g.weight for g in mo.data.vertices[0].groups if g.group in skin) > 0, \
        "the mask-only vertex was not filled from the skeleton"


# ---------------------------------------------------------------- a part's own bones

# A shared armature: the hip is PART_A's own, the spine another part's, the root an ancestor of both. The
# root comes first, so it is the bone nearest a fixture mesh and the one bone heat reaches.
OWN_BONES = ("root_00000001", "hip_11112222", "spine_33334444")


def _own_session(own=("11112222",)):
    rb._store_session({"part": None, "parts": [
        {"name": PART_A, "label": "body1", "writable": True, "ownBones": list(own)}]})


def test_weight_on_another_parts_bone_blocks_and_send_refuses_naming_the_part_and_the_bones():
    """On a shared armature a part can be painted onto a bone another part owns, or onto an ancestor that
    holds its own. The build refuses both, so Check Mesh blocks and Send refuses, naming the part by its
    label, each bone as Blender lists it and the vertices on it."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True, bones=OWN_BONES)
    mo = _bind(_mesh(PART_A, parts[PART_A]), arm)
    mo.vertex_groups.new(name="hip_11112222").add([0, 1, 2], 0.5, "REPLACE")
    mo.vertex_groups.new(name="spine_33334444").add([1, 2], 0.5, "REPLACE")
    mo.vertex_groups.new(name="root_00000001").add([0], 0.5, "REPLACE")
    _own_session()

    line = rb.gf2_off_own_line("body1", [("root_00000001", 1), ("spine_33334444", 2)])
    assert _severities(_check(), "HARD") == [line], _check()
    msg, written = _refusal()
    assert line in msg and written == [], (msg, written)


def test_weight_on_the_parts_own_bones_alone_sends():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True, bones=OWN_BONES)
    _bind(_weight_all(_mesh(PART_A, parts[PART_A]), group="hip_11112222"), arm)
    _own_session()

    assert _check() == [], _check()
    _out, sent = _send()
    assert sent == [PART_A], sent


def test_a_session_declaring_no_own_bones_does_not_check_them():
    """A session file the app wrote before it named a part's own bones says nothing, so nothing is
    blocked for it; the app's own read of the file sent back and the build still check."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True, bones=OWN_BONES)
    _bind(_weight_all(_mesh(PART_A, parts[PART_A]), group="spine_33334444"), arm)
    rb._store_session({"part": None, "parts": [{"name": PART_A, "label": "body1", "writable": True}]})
    assert _check() == [], _check()


def test_the_fill_takes_no_weight_on_a_bone_the_part_does_not_own():
    """The send fills an unweighted vertex from the session armature. On a shared armature bone heat can
    reach a bone that is not the part's own, so a part declaring its own bones is filled from them alone:
    here the only bone heat reaches is the root, so nothing is filled, and Check Mesh says the vertices
    cannot be filled rather than letting the send write weight the build refuses."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True, bones=OWN_BONES)
    control = _bind(_mesh("control", parts[PART_A]), arm)
    # the control: with no own bones declared, bone heat fills from the root
    assert rb.gf2_fill_missing_weights([control], arm) == (3, 0)
    assert "root_00000001" in {vg.name for vg in control.vertex_groups}
    bpy.data.objects.remove(control, do_unlink=True)

    mo = _bind(_mesh(PART_A, parts[PART_A]), arm)       # unweighted: the fill has work to do
    _own_session()
    filled, still = rb.gf2_fill_missing_weights([mo], arm, own=rb.gf2_own_bones(rb.load_session()))
    assert (filled, still) == (0, 3), f"the fill solved {filled} and left {still}"
    assert not mo.vertex_groups, f"the fill wrote {[vg.name for vg in mo.vertex_groups]}"
    hard = _severities(_check(), "HARD")
    assert len(hard) == 1 and "cannot be filled from the skeleton" in hard[0], hard


# ---------------------------------------------------------------- the operators themselves

def _register(send_dir, stem="part"):
    """Register the panel's operators against a send folder, the way an interactive launch does."""
    rb._register_ui(stem + ".glb", send_dir)
    bpy.context.scene.gf2_send_dir = send_dir
    bpy.context.scene.gf2_glb_path = stem + ".glb"


def _run_op(op):
    """Run a panel operator and return (result set, reported error text). `bpy.ops` re-raises an
    operator's ERROR report as a RuntimeError, so the blocked paths are only observable through the
    exception; the clean paths return their result set."""
    try:
        return op(), None
    except RuntimeError as e:
        return None, str(e)


def _capture_op(op):
    """`_run_op` plus the operator's console output. The panel prints every issue it found, which is
    the only way to read a WARNING-level result back: a WARNING report, unlike an ERROR one, does not
    come back through bpy.ops."""
    buf = io.StringIO()
    with contextlib.redirect_stdout(buf):
        result, err = _run_op(op)
    return result, err, buf.getvalue()


def test_check_operator_ignores_a_reference_donor_rig():
    """The operator pairs the scene's meshes with the SESSION armature. Reading a donor rig parked in
    Reference as the skeleton reports the whole imported skeleton as renamed."""
    _reset()
    _mod, ref, parts, arm = _layout([PART_A], armature=True)
    mo = _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._snapshot_baseline([mo], arm)
    _armature("AAA_donor_rig", coll=ref, bone="donor_root")
    _register(tempfile.mkdtemp(prefix="gf2op_"))
    result, err, log = _capture_op(bpy.ops.gf2.check_mesh)
    assert err is None, f"a Reference donor rig blocked the check: {err}"
    assert "renamed or removed" not in log, f"the donor rig was read as the session skeleton: {log}"
    assert result == {'FINISHED'}, f"the check operator returned {result}"


def test_check_operator_reports_a_clean_scene():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    _register(tempfile.mkdtemp(prefix="gf2op_"))
    result, err = _run_op(bpy.ops.gf2.check_mesh)
    assert err is None, f"a clean scene reported {err}"
    assert result == {'FINISHED'}, f"the check operator returned {result}"


def test_check_operator_survives_a_blocked_scene():
    """The blocked path draws a popup, and a background run has no window to draw into. The operator
    has to finish either way, and it reports at WARNING level so its findings popup is not buried
    under a second one from Blender, so the console print is where the block is readable."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    _part_mesh("Cube", parts[PART_A])
    _register(tempfile.mkdtemp(prefix="gf2op_"))
    result, err, out = _capture_op(bpy.ops.gf2.check_mesh)
    assert err is None and result == {'FINISHED'}, f"the check operator returned {result} / {err}"
    assert "GF2 BLOCK:" in out, f"the block must reach the console, got: {out}"


def test_send_operator_is_blocked_by_a_hard_and_writes_nothing():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    _part_mesh("Cube", parts[PART_A])         # the one-mesh-per-part block
    out = tempfile.mkdtemp(prefix="gf2op_")
    _register(out)
    # The blocked send reports at WARNING level so its own popup isn't buried under Blender's error
    # popup, so the block is observable as the result set plus an empty output dir, not an exception.
    with _captured_popups() as seen:
        result, err = _run_op(bpy.ops.gf2.send_to_lab)
    assert err is None, f"a blocked send must not raise: {err}"
    assert result == {'CANCELLED'}, f"the send operator returned {result}"
    assert seen and seen[0][0] == "Send Blocked", f"want the blocked popup, got {seen}"
    assert os.listdir(out) == [], f"a blocked send wrote {os.listdir(out)}"


def test_send_operator_writes_on_a_clean_scene():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    out = tempfile.mkdtemp(prefix="gf2op_")
    _register(out)
    result, err = _run_op(bpy.ops.gf2.send_to_lab)
    assert err is None, f"a clean send reported {err}"
    assert result == {'FINISHED'}, f"the send operator returned {result}"
    assert os.path.exists(os.path.join(out, "part.glb")), f"no glb written: {os.listdir(out)}"
    assert os.path.exists(os.path.join(out, "part.gf2send.json")), f"no sidecar: {os.listdir(out)}"
    assert _sent_mesh_names(out, "part") == [PART_A], f"the operator sent {_sent_mesh_names(out, 'part')}"


# ---------------------------------------------------------------- what the modder is shown

class _FakeLayout:
    """Enough of a Blender UILayout to record what a draw() put on screen, in order. The real
    widgets need a window; what the drawing DECIDES is what these tests are about."""

    def __init__(self):
        self.lines = []

    def column(self, **_kw):
        return self

    def box(self):
        return self

    def row(self, **_kw):
        return self

    def label(self, text=""):
        self.lines.append(text)

    def separator(self):
        self.lines.append("")

    def prop(self, data, name, text=""):
        self.lines.append(f"<property {text or name}: {getattr(data, name)}>")

    def operator(self, idname, **_kw):
        self.lines.append(f"<button {idname}>")


class _FakeOp:
    """A stand-in for the operator instance, so a draw() or a gate can be driven without Blender's
    modal machinery. `reports` keeps what the operator would have put in the status bar."""

    def __init__(self):
        self.layout = _FakeLayout()
        self.reports = []
        self._soft = None
        self._scope = None
        self._overwrite = None
        self._emptied = None
        self._targets = None
        self._mix = None

    def report(self, level, message):
        self.reports.append((set(level), message))


def _send_operator():
    """The registered Send operator class. Blender names an operator's RNA type from its bl_idname
    and not from the Python class name, so this is `GF2_OT_send_to_lab` however the class is
    spelled in the bridge."""
    cls = getattr(bpy.types, "GF2_OT_send_to_lab", None)
    assert cls is not None and hasattr(cls, "_gate"), "the Send operator is not registered"
    return cls


@contextlib.contextmanager
def _captured_popups():
    """Collect the (title, lines) the bridge would have popped up. A background run draws nothing, so
    this is the only way to read the popup text back."""
    seen = []
    original = rb._popup
    rb._popup = lambda title, lines, icon: seen.append((title, list(lines)))
    try:
        yield seen
    finally:
        rb._popup = original


def test_the_send_dialog_lists_the_warnings_above_the_scope():
    """The confirm step is where the send is decided, so the warnings the gate already found belong
    on it — not only in the popup that follows the export."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    mo = _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._snapshot_baseline([mo], arm)
    mo.scale = (-1.0, 1.0, 1.0)
    _register(tempfile.mkdtemp(prefix="gf2op_"))

    op = _FakeOp()
    blocked = _send_operator()._gate(op, bpy.context)
    assert blocked is None, f"a scene with only warnings must not be blocked: {op.reports}"
    assert len(op._soft) == 1 and "inside-out" in op._soft[0], f"the gate kept {op._soft}"
    op._scope = rb._send_scope_lines()
    _send_operator().draw(op, bpy.context)

    lines = op.layout.lines
    warned = [i for i, ln in enumerate(lines) if ln.startswith("⚠ ")]
    scoped = [i for i, ln in enumerate(lines) if "vert" in ln]
    assert len(warned) == 1, f"the dialog drew {lines}"
    assert scoped and warned[0] < scoped[0], f"the warning must lead the scope: {lines}"
    assert "inside-out" in lines[warned[0]], lines[warned[0]]


def test_the_send_dialog_of_a_clean_scene_is_scope_only():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    _register(tempfile.mkdtemp(prefix="gf2op_"))

    op = _FakeOp()
    assert _send_operator()._gate(op, bpy.context) is None, f"a clean scene was blocked: {op.reports}"
    assert op._soft == [], f"the gate found {op._soft}"
    op._scope = rb._send_scope_lines()
    _send_operator().draw(op, bpy.context)
    assert not any(ln.startswith("⚠ ") for ln in op.layout.lines), f"the dialog drew {op.layout.lines}"


def test_the_scope_line_does_not_count_reference():
    """Reference never ships, so the scope counts only what does. The panel's collections row is where
    the Reference population lives."""
    _reset()
    _mod, ref, parts, _arm = _layout([PART_A])
    _part_mesh(PART_A, parts[PART_A])
    _mesh("donor_body", ref)
    line = rb._send_scope_lines()[0]
    assert line == "1 object · 3 vertices", line


def test_the_check_popup_carries_the_severity_glyphs():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A, PART_B], armature=True)
    first = _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    second = _bind(_part_mesh(PART_B, parts[PART_B]), arm)
    rb._snapshot_baseline([first, second], arm)
    second.scale = (-1.0, 1.0, 1.0)                                        # the warning
    _part_mesh("added_horn", parts[PART_A])                                # the blocker
    _register(tempfile.mkdtemp(prefix="gf2op_"))

    with _captured_popups() as seen:
        _result, err = _run_op(bpy.ops.gf2.check_mesh)
    assert len(seen) == 1, f"the check popped up {len(seen)} times"
    title, lines = seen[0]
    assert title == "Check Mesh", f"the popup is titled {title!r}"
    assert sum(1 for ln in lines if ln.startswith("✗ ")) == 1, lines
    assert sum(1 for ln in lines if ln.startswith("⚠ ")) == 1, lines
    # exactly one popup: an ERROR-level report would draw a second one over this one
    assert err is None, f"the check must not raise its findings as an exception: {err}"


def test_a_clean_check_reports_the_status_lines_wording():
    """One phrasing of ready, everywhere it appears."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    _register(tempfile.mkdtemp(prefix="gf2op_"))
    with _captured_popups() as seen:
        result, err = _run_op(bpy.ops.gf2.check_mesh)
    assert err is None and result == {'FINISHED'}, f"a clean check reported {err}"
    assert seen == [("Check Mesh", ["Ready to send."])], f"the popup read {seen}"
    assert rb.gf2_status_line([]) == "Ready to send"


def test_a_blocked_send_popup_uses_the_blocking_glyph():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    _part_mesh("Cube", parts[PART_A])
    out = tempfile.mkdtemp(prefix="gf2op_")
    _register(out)
    with _captured_popups() as seen:
        result, err = _run_op(bpy.ops.gf2.send_to_lab)
    assert err is None and result == {'CANCELLED'}, f"want a quiet cancel, got {result} / {err}"
    title, lines = seen[0]
    assert title == "Send Blocked", f"the popup is titled {title!r}"
    assert lines[0].startswith("✗ "), lines
    assert lines[-1] == "Fix these, then Send again.", lines


def test_the_unweighted_block_names_the_mesh_it_found():
    """Every other check message quotes its subject; this one has to as well, or the modder is told
    a count with nowhere to look."""
    _reset()
    _mod, _ref, parts, _arm = _layout([PART_A])
    _mesh(PART_A, parts[PART_A])              # unweighted, no armature to solve it
    hard = _severities(_check(), "HARD")
    named = [m for m in hard if "no weight" in m]
    assert len(named) == 1, f"want one weight block, got {hard}"
    assert f"'{PART_A}'" in named[0], f"the block must name its mesh: {named[0]}"
    assert "3 vertices have" in named[0], named[0]


def test_the_panel_draws_edit_rows_and_notices():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A, PART_B], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    _bind(_part_mesh(PART_B, parts[PART_B]), arm)
    rb._store_session({"part": None, "notices": ["Texture table was unreadable."], "parts": [
        {"name": PART_A, "defaultEditName": "Body Edit 1", "edits": []},
        {"name": PART_B, "defaultEditName": "Cloth Edit 1", "edits": []}]})
    _register(tempfile.mkdtemp(prefix="gf2op_"), stem="body1")

    panel = _FakeOp()
    bpy.types.GF2_PT_panel.draw(panel, bpy.context)
    lines = panel.layout.lines
    assert rb.gf2_label(PART_A) in lines and rb.gf2_label(PART_B) in lines, lines
    assert "⚠ Texture table was unreadable." in lines, lines


def test_the_panel_calls_parts_by_the_apps_session_label():
    """The app names each part's own short token in the session document; the panel shows THAT —
    a multi-token part name is exactly what no structural cut of the asset name can recover."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A, PART_B], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    _bind(_part_mesh(PART_B, parts[PART_B]), arm)
    rb._store_session({"part": None, "parts": [
        {"name": PART_A, "defaultEditName": "Body Edit 1", "edits": [], "label": "P3_body_fight"},
        {"name": PART_B, "defaultEditName": "Cloth Edit 1", "edits": [], "label": "P1_cloth2"}]})
    _register(tempfile.mkdtemp(prefix="gf2op_"))

    panel = _FakeOp()
    bpy.types.GF2_PT_panel.draw(panel, bpy.context)
    lines = panel.layout.lines
    assert "P3_body_fight" in lines and "P1_cloth2" in lines, lines


def test_the_panel_keeps_an_emptied_parts_destination_row():
    """A Hide still needs an existing-or-New destination, so its empty part retains a target row."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A, PART_B], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._store_session({"part": None, "parts": [
        {"name": PART_A, "defaultEditName": "Body Edit 1", "edits": []},
        {"name": PART_B, "defaultEditName": "Cloth Edit 1", "edits": []}]})
    _register(tempfile.mkdtemp(prefix="gf2op_"))
    panel = _FakeOp()
    bpy.types.GF2_PT_panel.draw(panel, bpy.context)
    assert rb.gf2_label(PART_B) in panel.layout.lines, panel.layout.lines


def test_the_panel_does_not_make_a_target_row_for_an_unmarked_folder():
    _reset()
    mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    _part_mesh("wip_blob", _collection("scratch stuff", mod))
    rb._store_session({"part": PART_A, "parts": [
        {"name": PART_A, "defaultEditName": "Body Edit 1", "edits": []}]})
    _register(tempfile.mkdtemp(prefix="gf2op_"))
    panel = _FakeOp()
    bpy.types.GF2_PT_panel.draw(panel, bpy.context)
    assert not any("scratch stuff" in line or "wip_blob" in line for line in panel.layout.lines), \
        panel.layout.lines


def test_the_panel_says_session_state_is_unreadable_exactly_once():
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    _register(tempfile.mkdtemp(prefix="gf2op_"))

    panel = _FakeOp()
    original = rb.load_session
    rb.load_session = lambda scene=None: (_ for _ in ()).throw(RuntimeError("scene gone"))
    try:
        buf = io.StringIO()
        with contextlib.redirect_stdout(buf):
            bpy.types.GF2_PT_panel.draw(panel, bpy.context)
    finally:
        rb.load_session = original

    lines = panel.layout.lines
    assert lines.count(rb.UNREADABLE) == 1, f"the panel drew {lines}"
    assert lines[0] == rb.UNREADABLE, f"the unreadable row must lead: {lines}"


def test_the_panel_draws_a_status_line_when_the_scene_reads():
    """draw consumes the cached status and never launches a live recomputation itself."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    _register(tempfile.mkdtemp(prefix="gf2op_"))
    rb._LIVE["text"] = "Ready to send"
    panel = _FakeOp()
    original = rb._refresh_live_status
    rb._refresh_live_status = lambda: (_ for _ in ()).throw(AssertionError("draw recomputed"))
    try:
        bpy.types.GF2_PT_panel.draw(panel, bpy.context)
    finally:
        rb._refresh_live_status = original
    assert "Ready to send" in panel.layout.lines, f"the panel drew {panel.layout.lines}"


def test_the_live_status_reflects_a_collection_level_block():
    """The cheap pass carries the attribution blocks, so the status line goes red on a misplaced
    object without waiting for a Check."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True)
    _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    assert rb._refresh_live_status() == "Ready to send", rb._refresh_live_status()
    _mesh("dropped_here")                     # scene root: in neither tree
    assert rb._refresh_live_status() == "1 blocking issue — click Check Mesh for details", \
        rb._refresh_live_status()


def test_the_live_status_pairs_the_session_armature():
    """Never `arms[0]` of every armature: a donor rig in Reference would read as the skeleton and
    report the whole imported bone set as renamed."""
    _reset()
    _mod, ref, parts, arm = _layout([PART_A], armature=True)
    mo = _bind(_part_mesh(PART_A, parts[PART_A]), arm)
    rb._snapshot_baseline([mo], arm)
    _armature("AAA_donor_rig", coll=ref, bone="donor_root")
    assert rb._refresh_live_status() == "Ready to send", rb._refresh_live_status()


# ---------------------------------------------------------------- the headless round trip

def test_blended_preview_setup_is_scoped_remapped_and_idempotent():
    """The post-import helper changes only the new BLENDED material it is handed. Its Blender-only
    overlap/culling settings and exact 254 ceiling graph are pinned against real bpy, while a pre-existing
    shared material and a non-BLENDED imported material prove the scope and class guards. A node squatting
    on the display name proves the bridge's custom-property identity remains idempotent."""
    _reset()

    def alpha_material(name, method):
        material = bpy.data.materials.new(name)
        material.use_nodes = True
        material.surface_render_method = method
        material.use_transparency_overlap = True
        material.use_backface_culling = True
        tree = material.node_tree
        tree.nodes.clear()
        texture = tree.nodes.new("ShaderNodeTexImage")
        texture.name = name + " base"
        principled = tree.nodes.new("ShaderNodeBsdfPrincipled")
        output = tree.nodes.new("ShaderNodeOutputMaterial")
        tree.links.new(texture.outputs["Color"], principled.inputs["Base Color"])
        tree.links.new(texture.outputs["Alpha"], principled.inputs["Alpha"])
        tree.links.new(principled.outputs["BSDF"], output.inputs["Surface"])
        return material, texture, principled

    blended, texture, principled = alpha_material("new blended", "BLENDED")
    squatter = blended.node_tree.nodes.new("ShaderNodeMapRange")
    squatter.name = rb.ALPHA_REMAP_NODE
    opaque, _opaque_texture, _opaque_principled = alpha_material("new opaque", "DITHERED")
    existing, _existing_texture, _existing_principled = alpha_material("user material", "BLENDED")
    imported = _mesh("imported")
    imported.data.materials.append(blended)
    imported.data.materials.append(opaque)
    imported.data.materials.append(existing)  # sharing an old datablock must not broaden the scope
    _mesh("user object").data.materials.append(existing)

    got = rb.gf2_prepare_imported_alpha_materials([imported], [existing])
    assert got == {"blended": 1, "remapped": 1, "missing_overlap": (),
                   "missing_alpha_link": ()}, got
    assert blended.surface_render_method == "BLENDED"
    assert blended.use_transparency_overlap is False
    assert blended.use_backface_culling is False
    # 4.3 and 5.1 retain the 4.0/4.1 property names as live aliases. Their agreement pins that the
    # legacy selector/fallback describes the same render state on every project-supported version.
    assert blended.blend_method == "BLEND"
    assert blended.show_transparent_back is False
    remap = next((node for node in blended.node_tree.nodes if node.get(rb.ALPHA_REMAP_TAG)), None)
    assert remap is not None and remap.bl_idname == "ShaderNodeMapRange"
    assert remap.name != rb.ALPHA_REMAP_NODE, "the squatter should force Blender to mint a suffixed name"
    assert remap.clamp is True
    assert remap.inputs["From Min"].default_value == 0.0
    assert abs(remap.inputs["From Max"].default_value - 254.0 / 255.0) < 1e-7
    assert remap.inputs["To Min"].default_value == 0.0
    assert remap.inputs["To Max"].default_value == 1.0
    assert principled.inputs["Alpha"].links[0].from_node == remap
    assert remap.inputs["Value"].links[0].from_node == texture
    assert remap.inputs["Value"].links[0].from_socket.name == "Alpha"

    # Neither a different imported class nor a material owned before the import is touched.
    assert opaque.use_transparency_overlap is True and opaque.use_backface_culling is True
    assert opaque.node_tree.nodes.get(rb.ALPHA_REMAP_NODE) is None
    assert existing.use_transparency_overlap is True and existing.use_backface_culling is True
    assert existing.node_tree.nodes.get(rb.ALPHA_REMAP_NODE) is None

    second = rb.gf2_prepare_imported_alpha_materials([imported], [existing])
    assert second["remapped"] == 1 and second["missing_alpha_link"] == (), second
    assert len([node for node in blended.node_tree.nodes if node.get(rb.ALPHA_REMAP_TAG)]) == 1

def test_headless_send_to_round_trip():
    """The `--send-to` no-op path end to end, in its own Blender: import builds the layout and the
    send exports the Mod tree it just built, which for a no-op is everything imported."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A, PART_B], os.path.join(d, "combined.glb"))
        out = os.path.join(d, "sent")
        r = subprocess.run([bpy.app.binary_path, "--background", "--factory-startup",
                            "--python", BRIDGE, "--", src, "--send-to", out],
                           capture_output=True, text=True)
        assert r.returncode == 0, f"the headless round trip failed:\n{r.stdout}\n{r.stderr}"
        assert os.path.exists(os.path.join(out, "combined.gf2send.json")), "no sidecar was written"
        sent = _sent_mesh_names(out, "combined")
        assert sent == sorted([PART_A, PART_B]), f"the round trip carries {sent}"
        assert _sent_sidecar(out, "combined")["editIds"] == {}, \
            "a sessionless round trip stamped synthetic New targets"


def test_higher_uv_sets_survive_the_real_bpy_round_trip_in_numeric_order():
    """The app's TEXCOORD_0/1/2 become Blender UV layers 0/1/2 and export back under the same numeric
    semantics. Distinct tiled values make a compacted, swapped or UV0-copied layer visible."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "uvs.glb"), uv_sets=3)
        source_attrs = _glb_json(src)["meshes"][0]["primitives"][0]["attributes"]
        assert all(f"TEXCOORD_{i}" in source_attrs for i in range(3)), source_attrs

        _reset()
        imported, _arms = rb.gf2_import(src)
        expected = [[tuple(round(v, 6) for v in uv) for uv in layer]
                    for layer in (((0.0, 0.0), (1.0, 0.0), (0.0, 1.0)),
                                  ((2.0, 3.0), (4.0, 3.0), (2.0, 5.0)),
                                  ((-1.0, 8.0), (0.0, 8.0), (-1.0, 9.0)))]
        assert _uv_sets(imported[0]) == expected, _uv_sets(imported[0])

        out, _sent = _send("uvs-return")
        returned_path = os.path.join(out, "uvs-return.glb")
        attrs = _glb_json(returned_path)["meshes"][0]["primitives"][0]["attributes"]
        assert all(f"TEXCOORD_{i}" in attrs for i in range(3)), attrs

        _reset()
        returned, _arms = rb.gf2_import(returned_path)
        assert _uv_sets(returned[0]) == expected, _uv_sets(returned[0])


def test_unchanged_property_rows_return_hash_only_through_the_real_bpy_round_trip():
    """Effect and generic bindings remain exact rows, but their clean installed images are never
    exported: each returns as its row with the app-stamped hash and no bytes, and the returned glb
    carries no images at all."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "combined.glb"))
        image = bpy.data.images.new("transport fixture", width=2, height=2, alpha=True)
        image.pixels = [0.2, 0.4, 0.6, 1.0] * 4
        png = rb._gf2_image_png(image)
        bpy.data.images.remove(image)
        stock = {"name": "shared", "bundle": "bundle", "path_id": 71}
        rows = []
        for prop, semantic in (("_BlendTex", "blend"), ("_TurbulenceTex", "texture")):
            rows.append({
                "owner": {"mesh": PART_A, "material": 0, "primitive": 0},
                "property": prop,
                "semantic": semantic,
                "stock": stock,
                "srgb": True,
                "origin": "vanilla",
                "parameters": {"floats": {"future": 2.0}, "keywords": ["FUTURE"]},
                "png": png,
                "image_name": prop,
            })
        rb._gf2_append_texture_transport(src, rows)
        out = os.path.join(d, "sent")
        result = subprocess.run([bpy.app.binary_path, "--background", "--factory-startup",
                                 "--python", BRIDGE, "--", src, "--send-to", out],
                                capture_output=True, text=True)
        assert result.returncode == 0, f"the property transport failed:\n{result.stdout}\n{result.stderr}"

        sent = [os.path.join(out, name) for name in os.listdir(out) if name.lower().endswith(".glb")]
        assert len(sent) == 1, f"the send wrote these files: {os.listdir(out)}\n{result.stdout}"
        returned = rb._gf2_read_texture_transport(sent[0])
        assert [row["property"] for row in returned] == ["_BlendTex", "_TurbulenceTex"], returned
        assert all(row["stock"]["path_id"] == 71 for row in returned), returned
        assert all(row["parameters"]["keywords"] == ["FUTURE"] for row in returned), returned
        assert all("png" not in row and "image" not in row for row in returned), returned
        sent_json = _glb_json(sent[0])
        assert "images" not in sent_json, "the exporter or carrier embedded an unchanged image"
        empties = [key for key, value in sent_json.items() if isinstance(value, list) and not value]
        assert not empties, f"the sent glb carries empty top-level arrays the app's reader refuses: {empties}"


def test_painted_image_still_dirty_at_send_returns_bytes_and_stays_on_the_byte_route():
    """Paint marks the image dirty; the send ships its bytes and stamps it touched, so a later send —
    after the send's own save cleared Blender's flag — ships the bytes again rather than a hash-only
    row under a hash the app never recorded."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "painted.glb"))
        image = bpy.data.images.new("paint fixture", width=2, height=2, alpha=True)
        image.pixels = [0.2, 0.4, 0.6, 1.0] * 4
        png = rb._gf2_image_png(image)
        bpy.data.images.remove(image)
        rb._gf2_append_texture_transport(src, [{
            "owner": {"mesh": PART_A, "material": 0, "primitive": 0},
            "property": "_BaseMap",
            "semantic": "baseColor",
            "stock": {"name": "base", "bundle": "bundle", "path_id": 71},
            "srgb": True,
            "origin": "vanilla",
            "png": png,
            "image_name": "_BaseMap",
        }])

        _reset()
        imported, _arms = rb.gf2_import(src)
        tagged = next(node for node in imported[0].data.materials[0].node_tree.nodes
                      if isinstance(node.get(rb.TEXTURE_TRANSPORT_NODE), str))
        installed = tagged.image
        painted = list(installed.pixels)
        painted[0] = 0.9
        installed.pixels = painted
        installed.update()
        # The detector's load-bearing assumption: a paint leaves the image dirty until something saves it.
        assert installed.is_dirty, "painting did not mark the image dirty; the touch tracking is blind"

        out, _sent = _send("painted-return")
        returned = rb._gf2_read_texture_transport(os.path.join(out, "painted-return.glb"))
        assert len(returned) == 1 and "png" in returned[0] and "image" in returned[0], returned
        assert installed.get(rb.TEXTURE_TRANSPORT_IMAGE_TOUCHED), "the send did not stamp the paint"
        assert not installed.is_dirty, "the send's own save was expected to clear Blender's dirty flag"

        out2, _sent2 = _send("painted-return-2")
        second = rb._gf2_read_texture_transport(os.path.join(out2, "painted-return-2.glb"))
        assert len(second) == 1 and "png" in second[0], second


def test_paint_saved_to_the_install_path_returns_bytes():
    """A save between paint and Send clears Blender's dirty flag, but the file reappearing at the
    image's install path is the save's own trace, and the send ships the bytes."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "saved.glb"))
        image = bpy.data.images.new("save fixture", width=2, height=2, alpha=True)
        image.pixels = [0.2, 0.4, 0.6, 1.0] * 4
        png = rb._gf2_image_png(image)
        bpy.data.images.remove(image)
        rb._gf2_append_texture_transport(src, [{
            "owner": {"mesh": PART_A, "material": 0, "primitive": 0},
            "property": "_BaseMap",
            "semantic": "baseColor",
            "stock": {"name": "base", "bundle": "bundle", "path_id": 71},
            "srgb": True,
            "origin": "vanilla",
            "png": png,
            "image_name": "_BaseMap",
        }])

        _reset()
        imported, _arms = rb.gf2_import(src)
        tagged = next(node for node in imported[0].data.materials[0].node_tree.nodes
                      if isinstance(node.get(rb.TEXTURE_TRANSPORT_NODE), str))
        installed = tagged.image
        painted = list(installed.pixels)
        painted[0] = 0.9
        installed.pixels = painted
        installed.update()
        installed.save()
        assert not installed.is_dirty, "the save was expected to clear Blender's dirty flag"
        assert os.path.exists(installed.filepath_raw), "the save left no file at the install path"

        out, _sent = _send("saved-return")
        returned = rb._gf2_read_texture_transport(os.path.join(out, "saved-return.glb"))
        assert len(returned) == 1 and "png" in returned[0], returned


def test_untagged_shipping_material_image_returns_on_its_standard_channel():
    """A hand-built material keeps its image even though the geometry exporter carries no images."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "hand-built.glb"))
        _reset()
        imported, _arms = rb.gf2_import(src)
        mesh = imported[0]
        material = bpy.data.materials.new(name="Hand built")
        material.use_nodes = True
        mesh.data.materials.append(material)
        principled = next(node for node in material.node_tree.nodes if node.type == "BSDF_PRINCIPLED")
        image = bpy.data.images.new("Hand painted base", width=2, height=2, alpha=True)
        image.pixels = [0.1, 0.3, 0.7, 1.0] * 4
        expected = rb._gf2_image_png(image)
        node = material.node_tree.nodes.new("ShaderNodeTexImage")
        node.image = image
        material.node_tree.links.new(node.outputs["Color"], principled.inputs["Base Color"])

        out, _sent = _send("hand-built-return")
        returned_path = os.path.join(out, "hand-built-return.glb")
        root, binary = rb._gf2_glb_read(returned_path)
        empties = [key for key, value in root.items() if isinstance(value, list) and not value]
        assert not empties, f"the sent glb carries empty top-level arrays the app's reader refuses: {empties}"
        primitive = root["meshes"][0]["primitives"][0]
        material_row = root["materials"][primitive["material"]]
        texture = material_row["pbrMetallicRoughness"]["baseColorTexture"]["index"]
        image_index = root["textures"][texture]["source"]
        assert rb._gf2_image_bytes(root, binary, image_index) == expected
        assert rb._gf2_read_texture_transport(returned_path) == [], \
            "an untagged image was mislabeled as exact-property transport"


def test_explicit_texture_coordinates_pin_images_without_wiring_effect_shading():
    """Known bindings get UV Map inputs by imported layer order. Effect receives coordinates only;
    generic properties remain unpinned, and all three records survive Send unchanged."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "combined.glb"), uv_sets=2)
        image = bpy.data.images.new("coordinate fixture", width=2, height=2, alpha=True)
        image.pixels = [0.2, 0.4, 0.6, 1.0] * 4
        png = rb._gf2_image_png(image)
        bpy.data.images.remove(image)
        stock = {"name": "shared", "bundle": "bundle", "path_id": 71}
        rows = []
        for prop, semantic, tex_coord in (
                ("_BaseMap", "baseColor", 0), ("_BlendTex", "blend", 1),
                ("_TurbulenceTex", "texture", None)):
            row = {
                "owner": {"mesh": PART_A, "material": 0, "primitive": 0},
                "property": prop,
                "semantic": semantic,
                "stock": stock,
                "srgb": True,
                "origin": "vanilla",
                "png": png,
                "image_name": prop,
            }
            if tex_coord is not None:
                row["texCoord"] = tex_coord
            rows.append(row)
        rb._gf2_append_texture_transport(src, rows)

        _reset()
        imported, _arms = rb.gf2_import(src)
        mesh = imported[0]
        material = mesh.data.materials[0]
        tagged = {}
        for node in material.node_tree.nodes:
            raw = node.get(rb.TEXTURE_TRANSPORT_NODE) if hasattr(node, "get") else None
            if isinstance(raw, str):
                tagged[json.loads(raw)["property"]] = node

        assert set(tagged) == {"_BaseMap", "_BlendTex", "_TurbulenceTex"}, tagged
        for prop, index in (("_BaseMap", 0), ("_BlendTex", 1)):
            links = tagged[prop].inputs["Vector"].links
            assert len(links) == 1, f"{prop} has {len(links)} Vector links"
            uv_map = links[0].from_node
            assert uv_map.bl_idname == "ShaderNodeUVMap", uv_map.bl_idname
            assert uv_map.get(rb.TEXTURE_TRANSPORT_UV_NODE) == index, uv_map.items()
            assert uv_map.uv_map == mesh.data.uv_layers[index].name, (uv_map.uv_map, index)
        assert not tagged["_TurbulenceTex"].inputs["Vector"].links, "generic texture was guessed"
        assert all(not output.links for output in tagged["_BlendTex"].outputs), \
            "Effect was connected into invented shading"
        principled = next(node for node in material.node_tree.nodes if node.type == "BSDF_PRINCIPLED")
        assert principled.inputs["Base Color"].links[0].from_node == tagged["_BaseMap"], \
            "the tagged base-color preview is not connected"

        out, _sent = _send("coordinate-return")
        returned = rb._gf2_read_texture_transport(os.path.join(out, "coordinate-return.glb"))
        assert [(row["property"], row.get("texCoord")) for row in returned] == [
            ("_BaseMap", 0), ("_BlendTex", 1), ("_TurbulenceTex", None)], returned


def test_nodes_the_open_adds_never_share_a_place_and_feed_rightward():
    """Every shader node the open adds to a material (pictures, their UV inputs, the normal and channel
    converters, the alpha remap) sits at its own location, each link between them runs left to right into
    the Principled node, and the placement leaves an untouched part's pictures classified unchanged."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "layout.glb"), uv_sets=2)
        image = bpy.data.images.new("layout fixture", width=2, height=2, alpha=True)
        image.pixels = [0.2, 0.4, 0.6, 1.0] * 4
        png = rb._gf2_image_png(image)
        bpy.data.images.remove(image)
        stock = {"name": "shared", "bundle": "bundle", "path_id": 71}
        rows = []
        for prop, semantic, tex_coord in (
                ("_BaseMap", "baseColor", 0), ("_NormalMap", "normal", 0), ("_RMOMap", "rmo", 1),
                ("_BlendTex", "blend", 1), ("_TurbulenceTex", "texture", None)):
            row = {
                "owner": {"mesh": PART_A, "material": 0, "primitive": 0},
                "property": prop,
                "semantic": semantic,
                "stock": stock,
                "srgb": semantic == "baseColor",
                "origin": "vanilla",
                "png": png,
                "image_name": prop,
            }
            if tex_coord is not None:
                row["texCoord"] = tex_coord
            rows.append(row)
        rb._gf2_append_texture_transport(src, rows)

        _reset()
        imported, _arms = rb.gf2_import(src)
        material = imported[0].data.materials[0]
        material.surface_render_method = "BLENDED"
        got = rb.gf2_prepare_imported_alpha_materials(imported)
        assert got["remapped"] == 1, got

        tree = material.node_tree
        added = [node for node in tree.nodes if node.name.startswith("GF2 ")]
        kinds = sorted(node.bl_idname for node in added)
        assert kinds == sorted(["ShaderNodeTexImage"] * 5 + ["ShaderNodeUVMap"] * 2 + [
            "ShaderNodeNormalMap", "ShaderNodeMapRange",
            "ShaderNodeSeparateColor" if bpy.app.version >= (3, 3, 0) else "ShaderNodeSeparateRGB"]), kinds
        places = [(round(node.location.x, 3), round(node.location.y, 3)) for node in added]
        shared = sorted({place for place in places if places.count(place) > 1})
        assert not shared, f"added nodes share a location: {shared}\n" + "\n".join(
            f"  {node.name} {tuple(node.location)}" for node in added)

        principled = next(node for node in tree.nodes if node.type == "BSDF_PRINCIPLED")
        readers = added + [principled]
        for link in tree.links:
            if link.from_node in added and link.to_node in readers:
                assert link.from_node.location.x < link.to_node.location.x, (
                    f"{link.from_node.name} at {tuple(link.from_node.location)} feeds "
                    f"{link.to_node.name} at {tuple(link.to_node.location)} from its right")

        out, _sent = _send("layout-return")
        returned = rb._gf2_read_texture_transport(os.path.join(out, "layout-return.glb"))
        assert [row["property"] for row in returned] == [row["property"] for row in rows], returned
        assert all("png" not in row for row in returned), \
            "an untouched picture was sent as changed after the open placed its nodes"


def test_missing_explicit_texture_coordinate_keeps_transport_without_active_uv_preview():
    """A tagged image whose requested set is absent remains available for exact-property Send, but it
    has no vector or shading links that could quietly sample Blender's active UV map."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A], os.path.join(d, "missing-uv.glb"), uv_sets=1)
        image = bpy.data.images.new("missing coordinate fixture", width=2, height=2, alpha=True)
        image.pixels = [0.2, 0.4, 0.6, 1.0] * 4
        png = rb._gf2_image_png(image)
        bpy.data.images.remove(image)
        rb._gf2_append_texture_transport(src, [{
            "owner": {"mesh": PART_A, "material": 0, "primitive": 0},
            "property": "_BaseMap",
            "semantic": "baseColor",
            "texCoord": 1,
            "stock": {"name": "base", "bundle": "bundle", "path_id": 71},
            "srgb": True,
            "origin": "vanilla",
            "png": png,
            "image_name": "_BaseMap",
        }])

        _reset()
        popups = []
        original_popup = rb._popup
        rb._popup = lambda title, lines, icon: popups.append((title, list(lines), icon))
        try:
            imported, _arms = rb.gf2_import(src)
        finally:
            rb._popup = original_popup
        material = imported[0].data.materials[0]
        tagged = next(node for node in material.node_tree.nodes
                      if isinstance(node.get(rb.TEXTURE_TRANSPORT_NODE), str))
        principled = next(node for node in material.node_tree.nodes
                          if node.type == "BSDF_PRINCIPLED")

        assert not tagged.inputs["Vector"].links, "the missing set fell back to active UV sampling"
        assert all(not output.links for output in tagged.outputs), \
            "the unpinned image was connected into the material preview"
        assert all(link.from_node != tagged for link in principled.inputs["Base Color"].links), \
            "the unpinned image replaced the safe imported preview"
        assert popups and popups[0][0] == "Texture Preview Warnings", popups
        assert "without a material preview" in popups[0][1][1], popups

        out, _sent = _send("missing-uv-return")
        returned = rb._gf2_read_texture_transport(os.path.join(out, "missing-uv-return.glb"))
        assert [(row["property"], row.get("texCoord")) for row in returned] == [
            ("_BaseMap", 1)], returned


def test_headless_send_to_honours_the_session_description():
    """End to end, in its own Blender and through the script's own entry point: a session that names one
    part reads its description off disk, holds the rest of the outfit in `Reference`, and sends the named
    part alone. A context part reaching the deliverable is the failure this guards."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A, PART_B], os.path.join(d, "_combined.glb"))
        _write_session(src, part=PART_B, parts=[(PART_A, True), (PART_B, False)])
        out = os.path.join(d, "sent")
        r = subprocess.run([bpy.app.binary_path, "--background", "--factory-startup",
                            "--python", BRIDGE, "--", src, "--send-to", out],
                           capture_output=True, text=True)
        assert r.returncode == 0, f"the headless round trip failed:\n{r.stdout}\n{r.stderr}"
        sent = _sent_mesh_names(out, "_combined")
        assert sent == [PART_B], f"the round trip carries {sent}, want the session part alone"
        sidecar = _sent_sidecar(out, "_combined")
        assert sidecar["hiddenParts"] == [], \
            "a context part must not read as an emptied one"
        assert sidecar["editIds"] == {PART_B: {"new": "Edit 1"}}, sidecar


# ---------------------------------------------------------------- parts the game starts shrunk

def _hidden_session(src, part=None):
    """A session over PART_A (shown) and PART_B (a part the game starts shrunk), naming `part`."""
    with open(rb.session_path(src), "w", encoding="utf-8") as f:
        json.dump({"revision": 1, "part": part, "parts": [
            {"name": PART_A, "writable": True, "defaultEditName": "Edit 1", "edits": [],
             "label": "body1", "hiddenBones": ["0000abcd"]},
            {"name": PART_B, "writable": True, "defaultEditName": "Edit 1", "edits": [],
             "label": "cloth1", "hidden": True, "hiddenBones": ["0000abcd"]},
        ]}, f)
    return src


def test_a_session_naming_no_part_gathers_hidden_parts_hidden_under_mod():
    """A session that names no part puts the part the game starts shrunk under Mod/Shrunk Parts, hidden in
    the viewport at the collection level so it does not stand inside the body. It is still a part: the
    checks read the scene as clean, and it is not selected until the modder shows it."""
    with tempfile.TemporaryDirectory() as d:
        src = _hidden_session(_build_source_glb([PART_A, PART_B], os.path.join(d, "_combined.glb")))
        _reset()
        meshes, _arms = rb.gf2_import(src)

    hidden_root = rb._shrunk_parts_root()
    assert hidden_root is not None, "the import made no Shrunk Parts collection"
    assert hidden_root.children.get(PART_B) is not None, "the hidden part is not under Shrunk Parts"
    assert rb._mod_root().children.get(PART_A) is not None, "the shown part left Mod"
    assert rb._layer_collection_for(hidden_root).hide_viewport, "Shrunk Parts starts shown"
    assert {c.name for c in rb.gf2_part_collections()} == {PART_A, PART_B}
    assert _check() == [], f"a fresh import is not clean: {_check()}"
    hidden_mesh = next(mo for mo in meshes if mo.name == PART_B)
    assert not hidden_mesh.select_get(), "a part under the hidden collection was selected"


def test_a_send_ships_a_hidden_part_and_leaves_its_collection_as_it_was():
    """Nothing under a hidden collection can be selected, so the send shows Shrunk Parts while it exports
    and hides it again after; the part ships all the same."""
    with tempfile.TemporaryDirectory() as d:
        src = _hidden_session(_build_source_glb([PART_A, PART_B], os.path.join(d, "_combined.glb")))
        _reset()
        rb.gf2_import(src)
        out = os.path.join(d, "sent")
        rb.gf2_send(out, src)
        sent = _sent_mesh_names(out, "_combined")
    assert sent == sorted([PART_A, PART_B]), f"the send carries {sent}"
    assert rb._layer_collection_for(rb._shrunk_parts_root()).hide_viewport, \
        "the send left Shrunk Parts shown"


def test_an_excluded_hidden_parts_collection_blocks_the_send():
    """Excluding Shrunk Parts takes its parts out of the view layer, and that stays the hard block an
    excluded part collection is."""
    with tempfile.TemporaryDirectory() as d:
        src = _hidden_session(_build_source_glb([PART_A, PART_B], os.path.join(d, "_combined.glb")))
        _reset()
        rb.gf2_import(src)
    rb._layer_collection_for(rb._shrunk_parts_root()).exclude = True
    hard = _severities(_check(), "HARD")
    assert any(rb.SHRUNK_PARTS_COLLECTION in m and "excluded" in m for m in hard), hard


def test_a_session_naming_a_hidden_part_opens_it_where_it_can_be_seen():
    """A session that names one part opens that part in its own collection under Mod, hidden by the game
    or not: gathering it away would leave the modder looking at nothing."""
    with tempfile.TemporaryDirectory() as d:
        src = _hidden_session(_build_source_glb([PART_A, PART_B], os.path.join(d, "_combined.glb")),
                              part=PART_B)
        _reset()
        rb.gf2_import(src)
    assert rb._shrunk_parts_root() is None, "a one-part session made a Shrunk Parts collection"
    assert rb._mod_root().children.get(PART_B) is not None, "the named part is not under Mod"


def test_a_hidden_reference_part_starts_hidden_in_the_reference_collection():
    """In a session that opens one part with the outfit around it, a part the game starts shrunk is a
    reference the app starts hidden: it stays in Reference, hidden per object, and nothing gathers it
    under Shrunk Parts."""
    with tempfile.TemporaryDirectory() as d:
        src = _build_source_glb([PART_A, PART_B], os.path.join(d, "_combined.glb"))
        with open(rb.session_path(src), "w", encoding="utf-8") as f:
            json.dump({"revision": 1, "part": PART_A, "parts": [
                {"name": PART_A, "writable": True, "defaultEditName": "Edit 1", "edits": [], "label": "body1"},
                {"name": PART_B, "writable": False, "label": "cloth1", "hidden": True,
                 "viewportVisible": False},
            ]}, f)
        _reset()
        meshes, _arms = rb.gf2_import(src)

    by = {m.name: m for m in meshes}
    assert by[PART_B].hide_get(), "the hidden reference part imported shown"
    assert not by[PART_A].hide_get(), "the named part imported hidden"
    assert rb._reference_root().objects.get(PART_B) is not None, "the hidden reference left Reference"
    assert rb._shrunk_parts_root() is None, "a one-part session made a Shrunk Parts collection"


def _mixed_weights(obj):
    """Half the vertices on a bone only the hidden part moves, half on a body bone."""
    hidden = obj.vertex_groups.new(name="wrench_0000abcd")
    other = obj.vertex_groups.new(name="hip_11112222")
    hidden.add([0], 1.0, "REPLACE")
    other.add([1, 2], 1.0, "REPLACE")
    return obj


def test_a_send_weighting_a_hidden_parts_bones_and_others_warns_and_still_sends():
    """A part weighted both to bones only a part the game starts shrunk moves and to other bones does not
    line up in the game, and the send says so in its warnings popup, in one line under the length cap.
    The send lands all the same. A part whose game original already weights both says nothing."""
    for stock_mixes, want in ((False, True), (True, False)):
        _reset()
        _mod, _ref, parts, _arm = _layout([PART_A])
        _mixed_weights(_mesh(PART_A, parts[PART_A]))
        rb._store_session({"part": None, "parts": [
            {"name": PART_A, "label": "P3_body_fight", "hiddenBones": ["0000abcd"],
             "stockMixes": stock_mixes}]})
        popups = []
        original_popup = rb._popup
        rb._popup = lambda title, lines, icon: popups.append((title, list(lines)))
        try:
            out, sent = _send()
        finally:
            rb._popup = original_popup
        assert sent == [PART_A], f"the send carries {sent}"
        warned = [line for title, lines in popups if title == "Sent With Warnings" for line in lines
                  if "shrunk part's bones" in line]
        if not want:
            assert warned == [], f"a part whose original mixes warned: {warned}"
            continue
        assert warned == ["⚠ " + rb.gf2_hidden_mix_line("P3_body_fight")], popups
        assert len(rb.gf2_hidden_mix_line("P3_body_fight")) < 110, "the warning is too long to read"


def _mixed_scene(out):
    """PART_A bound to the session armature, half its vertices on a bone only a shrunk part moves and
    half on a body bone, in a session that names that bone and says the game's own part does not mix."""
    _reset()
    _mod, _ref, parts, arm = _layout([PART_A], armature=True, bones=("wrench_0000abcd", "hip_11112222"))
    _mixed_weights(_bind(_mesh(PART_A, parts[PART_A]), arm))
    _register(out)
    rb._store_session({"part": None, "parts": [
        {"name": PART_A, "label": "P3_body_fight", "hiddenBones": ["0000abcd"], "stockMixes": False}]})


def test_check_mesh_lists_weight_across_a_shrunk_part_as_a_warning():
    """Check Mesh reports the mixed weights as a warning like the other warnings, and nothing blocks."""
    _mixed_scene(tempfile.mkdtemp(prefix="gf2op_"))
    issues = _check()
    line = rb.gf2_hidden_mix_line("P3_body_fight")
    assert ("SOFT", line) in issues, issues
    assert not _severities(issues, "HARD"), issues


def test_the_send_dialog_lists_weight_across_a_shrunk_part_with_the_other_warnings():
    """The replace confirmation lists the mixed-weight warning where it lists the others."""
    _mixed_scene(tempfile.mkdtemp(prefix="gf2op_"))
    op = _FakeOp()
    assert _send_operator()._gate(op, bpy.context) is None, op.reports
    line = rb.gf2_hidden_mix_line("P3_body_fight")
    assert line in op._soft and op._mix == [line], (op._soft, op._mix)
    op._scope = rb._send_scope_lines()
    _send_operator().draw(op, bpy.context)
    assert "⚠ " + line in op.layout.lines, op.layout.lines


def test_a_send_counts_weight_across_a_shrunk_part_and_says_it_with_the_sent_line():
    """After the send, the mixed-weight warning is counted in the status report and shown in the same
    popup as the line naming the file sent, not in a popup of its own."""
    out = tempfile.mkdtemp(prefix="gf2op_")
    _mixed_scene(out)
    op = _FakeOp()
    # the gate runs first, as invoke runs it; the send then reuses what it read
    assert _send_operator()._gate(op, bpy.context) is None, op.reports
    with _captured_popups() as seen:
        assert _send_operator().execute(op, bpy.context) == {'FINISHED'}, op.reports
    line = "⚠ " + rb.gf2_hidden_mix_line("P3_body_fight")
    carrying = [(title, lines) for title, lines in seen if line in lines]
    assert len(carrying) == 1, f"the warning showed in {len(carrying)} popups: {seen}"
    title, lines = carrying[0]
    assert title == "Sent With Warnings" and any(ln.startswith("Sent: ") for ln in lines), seen
    assert ({'WARNING'}, "Sent with 1 warning(s). See the console.") in op.reports, op.reports


# ---------------------------------------------------------------- runner

def main():
    tests = [v for k, v in sorted(globals().items()) if k.startswith("test_") and callable(v)]
    failed = []
    for t in tests:
        try:
            t()
            print(f"  ok   {t.__name__}")
        except Exception as e:
            failed.append(t.__name__)
            print(f"  FAIL {t.__name__}: {type(e).__name__}: {e}")
    print(f"\n{len(tests) - len(failed)}/{len(tests)} passed"
          + (f"; failed: {', '.join(failed)}" if failed else ""))
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
