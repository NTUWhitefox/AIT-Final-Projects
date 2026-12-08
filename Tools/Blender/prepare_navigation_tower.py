"""Remove nine repeated residential levels from the Kobo tower."""
import argparse
import sys
from pathlib import Path

import bmesh
import bpy


FLOOR_PITCH = 3.1
REMOVED_HEIGHT = 9 * FLOOR_PITCH
# Identical points in the facade above the balcony windows on floors 14 and 23.
LOWER_SEAM = 45.57
UPPER_SEAM = LOWER_SEAM + REMOVED_HEIGHT
EPSILON = 0.0001


def shorten(tower):
    mesh = bmesh.new()
    mesh.from_mesh(tower.data)
    mesh.transform(tower.matrix_world)
    for height in (LOWER_SEAM, UPPER_SEAM):
        bmesh.ops.bisect_plane(mesh, geom=[*mesh.verts, *mesh.edges, *mesh.faces],
                              dist=EPSILON, plane_co=(0, 0, height), plane_no=(0, 0, 1))
    removed = [face for face in mesh.faces
               if LOWER_SEAM < face.calc_center_median().z < UPPER_SEAM]
    bmesh.ops.delete(mesh, geom=removed, context="FACES")
    for vertex in mesh.verts:
        if vertex.co.z >= UPPER_SEAM - EPSILON:
            vertex.co.z -= REMOVED_HEIGHT
    seam = [vertex for vertex in mesh.verts if abs(vertex.co.z - LOWER_SEAM) < EPSILON]
    bmesh.ops.remove_doubles(mesh, verts=seam, dist=EPSILON)
    mesh.normal_update()

    data = bpy.data.meshes.new("Tower Apartment 15F")
    for material in tower.data.materials:
        data.materials.append(material)
    mesh.to_mesh(data)
    mesh.free()
    return data


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:])
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.fbx(filepath=str(args.source.resolve()))
    mesh = shorten(bpy.data.objects["tb_tower_mansion_24f_01"])
    for obj in list(bpy.context.scene.objects):
        bpy.data.objects.remove(obj, do_unlink=True)
    assembly = bpy.data.objects.new("Tower Apartment", None)
    bpy.context.scene.collection.objects.link(assembly)
    tower = bpy.data.objects.new(mesh.name, mesh)
    bpy.context.scene.collection.objects.link(tower)
    tower.parent = assembly
    args.destination.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.export_scene.fbx(filepath=str(args.destination.resolve()), object_types={"MESH", "EMPTY"},
                             axis_forward="-Z", axis_up="Y", path_mode="STRIP",
                             add_leaf_bones=False, bake_anim=False)


if __name__ == "__main__":
    main()
