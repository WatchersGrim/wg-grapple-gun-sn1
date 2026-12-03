import bpy, os, sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
FBX = str(ROOT / "NewModel" / "wg-grapple-gun.fbx")
OBJ = str(ROOT / "GrappleGunBundle" / "Assets" / "grapplegun.obj")
TARGET_TRIS = 250000

def log(m): print("NEWMODEL " + m, flush=True)

def tri_count(me):
    return sum(len(p.vertices) - 2 for p in me.polygons)

bpy.ops.wm.read_factory_settings(use_empty=True)
log("importing %s (%.1f MB)" % (FBX, os.path.getsize(FBX)/1048576.0))
bpy.ops.import_scene.fbx(filepath=FBX)

meshes = [o for o in bpy.data.objects if o.type == 'MESH']
log("mesh objects after import: %d" % len(meshes))
if not meshes:
    log("NO_MESH_FOUND"); sys.exit(1)

bpy.ops.object.select_all(action='DESELECT')
for o in meshes: o.select_set(True)
bpy.context.view_layer.objects.active = meshes[0]
bpy.context.view_layer.update()
bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)

if len(meshes) > 1:
    bpy.ops.object.join()

obj = bpy.context.view_layer.objects.active
me = obj.data
log("tris before = %d" % tri_count(me))

if tri_count(me) > TARGET_TRIS * 1.5:
    ratio = TARGET_TRIS / tri_count(me)
    m = obj.modifiers.new(name="dec", type='DECIMATE')
    m.decimate_type = 'COLLAPSE'
    m.ratio = ratio
    bpy.ops.object.modifier_apply(modifier=m.name)
    me = obj.data
    log("tris after = %d" % tri_count(me))

uv_ok = False
if me.uv_layers:
    uvl = me.uv_layers[0]
    with_uv = sum(1 for d in uvl.data if d.uv != (0.0, 0.0) or True)
    log("uv_layers=%d, uv loop count=%d" % (len(me.uv_layers), len(uvl.data)))
    uv_ok = True
else:
    log("NO_UV_LAYERS")

# Bounds so the plugin/hand scale can be sanity-checked against the old model
import mathutils
log("bounds min=%s max=%s" % (tuple(round(c,3) for c in min((v.co for v in me.vertices), key=lambda c: c.x)),
                              tuple(round(c,3) for c in max((v.co for v in me.vertices), key=lambda c: c.x))))

bpy.ops.wm.obj_export(filepath=OBJ, export_materials=False, apply_modifiers=True,
                      export_uv=True, export_normals=True)
log("OBJ_DONE size=%.2f MB uv_ok=%s" % (os.path.getsize(OBJ)/1048576.0, uv_ok))
