"""Create original geometry, export real FBX, cold-import, then export sealed GLB.
Run only in a separate Blender --background --factory-startup --disable-autoexec
process, with a new explicit output directory after --. No retail assets or user
documents are opened. This is an independent authoring QA fixture, not a general
untrusted FBX importer or a native Detroit asset compiler.
"""
import argparse
import hashlib
import json
import math
import pathlib
import sys

import bpy

parser = argparse.ArgumentParser()
parser.add_argument("output", type=pathlib.Path)
args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:])
root = args.output.resolve()
root.mkdir(parents=False, exist_ok=False)

def reset():
    bpy.ops.wm.read_factory_settings(use_empty=True)

def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def report_meshes():
    result=[]
    for obj in bpy.context.scene.objects:
        if obj.type != "MESH":
            continue
        mesh=obj.data
        mesh.calc_loop_triangles()
        bounds=[[min(v.co[k] for v in mesh.vertices) for k in range(3)],
                [max(v.co[k] for v in mesh.vertices) for k in range(3)]]
        result.append({"name": obj.name, "vertices": len(mesh.vertices),
                       "triangles": len(mesh.loop_triangles), "bounds": bounds,
                       "worldVertices": [[float(x) for x in obj.matrix_world @ v.co] for v in mesh.vertices],
                       "world": [[float(v) for v in row] for row in obj.matrix_world]})
    return result

def roundtrip(name, expected_triangles):
    source=root / (name+".fbx")
    output=root / (name+".glb")
    before=report_meshes()
    assert sum(x["triangles"] for x in before)==expected_triangles
    result=bpy.ops.export_scene.fbx(filepath=str(source), use_selection=False,
        object_types={"MESH","EMPTY"}, use_mesh_modifiers=False, add_leaf_bones=False,
        bake_anim=False, axis_forward="-Z", axis_up="Y", path_mode="STRIP")
    assert "FINISHED" in result and source.is_file()
    source_hash=sha(source)
    reset()
    result=bpy.ops.import_scene.fbx(filepath=str(source), use_image_search=False,
        use_anim=False, ignore_leaf_bones=True)
    assert "FINISHED" in result
    after=report_meshes()
    assert len(after)==len(before)
    assert sum(x["triangles"] for x in after)==expected_triangles
    # For these original fixtures, compare independent world-space vertex positions;
    # the FBX axis conversion may move the local axes into the node transform.
    for left,right in zip(before,after):
        lv,rv=left["worldVertices"],right["worldVertices"]
        assert len(lv)==len(rv)
        assert all(any(math.dist(v,w)<2e-4 for w in rv) for v in lv), (left,right)
    result=bpy.ops.export_scene.gltf(filepath=str(output), export_format="GLB",
        export_apply=False, export_animations=False, export_yup=True,
        export_normals=True, export_texcoords=True)
    assert "FINISHED" in result and output.is_file() and sha(source)==source_hash
    return {"fixture":name,"fbx_bytes":source.stat().st_size,"fbx_sha256":source_hash,
            "glb_bytes":output.stat().st_size,"glb_sha256":sha(output),
            "before":before,"after":after}

reset()
bpy.ops.mesh.primitive_cube_add(size=1)
bpy.context.object.name="Crane original cube"
cube=roundtrip("original-cube",12)

reset()
verts=[(-.6,-.25,-.1),(1.1,-.25,-.1),(-.6,-.25,.7),
       (-.6,.4,-.1),(1.1,.4,-.1),(-.6,.4,.7)]
faces=[(0,1,2),(3,5,4),(0,3,4,1),(1,4,5,2),(2,5,3,0)]
mesh=bpy.data.meshes.new("Original asymmetric wedge")
mesh.from_pydata(verts,[],faces);mesh.update()
obj=bpy.data.objects.new("Crane original wedge",mesh)
parent=bpy.data.objects.new("Wedge parent",None)
bpy.context.collection.objects.link(parent)
bpy.context.collection.objects.link(obj)
parent.location=(1.25,-.75,.5);obj.parent=parent
obj.location=(.4,.2,.1);obj.rotation_euler=(0,0,math.radians(21))
obj.scale=(1.3,.8,1.1)
bpy.context.view_layer.update()
wedge=roundtrip("original-wedge",8)
reset()
bpy.ops.mesh.primitive_cylinder_add(vertices=6, radius=.6, depth=1.5)
bpy.context.object.name="Crane original hex prism"
prism=roundtrip("original-prism",20)

reset()
bpy.ops.mesh.primitive_cone_add(vertices=12, radius1=.8, radius2=.25, depth=1.2)
bpy.context.object.name="Crane original tapered column"
column=roundtrip("original-column",44)

receipt={"blender":bpy.app.version_string,"fixtures":[cube,wedge,prism,column]}
(root/"receipt.json").write_text(json.dumps(receipt,indent=2),encoding="utf-8")
print("PASS AUTHORED FBX",json.dumps(receipt,separators=(",",":")))
