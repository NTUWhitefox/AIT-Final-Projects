"""Join two Kobo shop-house bays around one shared stair entrance."""
import argparse
import sys
from pathlib import Path

import bmesh
import bpy
from mathutils import Vector


WIDTH = 6.5
DEPTH = 10.0
HALF_BAY = WIDTH / 2
LEVELS = ((.15, .15), (2.6, 2.25), (3.35, 3.15), (6.25, 6.15), (9.2, 9.15))


def calibrated_height(z):
    if z <= LEVELS[0][0]:
        return z
    for (start, low), (end, high) in zip(LEVELS, LEVELS[1:]):
        if z <= end:
            return low + (z - start) * (high - low) / (end - start)
    return LEVELS[-1][1] + z - LEVELS[-1][0]


def regions(mesh):
    seen = set()
    for vertex in mesh.verts:
        if vertex in seen:
            continue
        pending = [vertex]
        seen.add(vertex)
        group = []
        while pending:
            current = pending.pop()
            group.append(current)
            for edge in current.link_edges:
                adjacent = edge.other_vert(current)
                if adjacent not in seen:
                    seen.add(adjacent)
                    pending.append(adjacent)
        yield group


def envelope(group):
    return tuple((min(v.co[i] for v in group), max(v.co[i] for v in group)) for i in range(3))


def pane_sample(mesh, uv_layer):
    for face in mesh.faces:
        (xmin, xmax), (ymin, ymax), (zmin, zmax) = envelope(face.verts)
        if (abs(xmin - .33) < .012 and abs(xmax - 1.32) < .012 and abs(ymin - .11) < .012
                and abs(ymax - ymin) < .003 and abs(zmin - .23) < .012 and abs(zmax - 2.05) < .012):
            centre = sum((loop[uv_layer].uv for loop in face.loops), Vector((0, 0))) / len(face.loops)
            return face.material_index, centre
    raise ValueError("Original Kobo shop window was not found")


def panel(mesh, uv_layer, material, texture_point, x1, x2, z1, z2, y):
    face = mesh.faces.new([mesh.verts.new((x, y, z)) for x, z in ((x1, z1), (x2, z1), (x2, z2), (x1, z2))])
    face.material_index = material
    for loop in face.loops:
        loop[uv_layer].uv = texture_point


def shorten_right_bay(mesh, uv_layer):
    # Keep the balcony window and the original outside wall. Take out the plain
    # window column between them, with cuts in the solid wall margins.
    cut = 3.12
    far_cut = cut + HALF_BAY
    epsilon = 1e-5
    for group in regions(mesh):
        (xmin, xmax), (ymin, ymax), (zmin, zmax) = envelope(group)
        if (xmin >= .19 and xmax <= 4.61 and ymin < .09 and ymax <= .125
                and zmin >= .14 and zmax <= 3.33):
            # Retain the complete shopfront, shutter and awning in the narrower bay.
            for vertex in group:
                vertex.co.x *= 3.04 / 4.601

    for station in (cut, far_cut):
        bmesh.ops.bisect_plane(mesh, geom=[*mesh.verts, *mesh.edges, *mesh.faces],
                              dist=epsilon, plane_co=(station, 0, 0), plane_no=(1, 0, 0))
    removed = [face for face in mesh.faces if cut + epsilon < face.calc_center_median().x < far_cut - epsilon]
    bmesh.ops.delete(mesh, geom=removed, context="FACES_ONLY")
    bmesh.ops.delete(mesh, geom=[vertex for vertex in mesh.verts if not vertex.link_faces], context="VERTS")
    for vertex in mesh.verts:
        if vertex.co.x >= far_cut - epsilon:
            vertex.co.x -= HALF_BAY
    bmesh.ops.remove_doubles(mesh, verts=list(mesh.verts), dist=epsilon)

    # Finish the narrow shopfront at its outer pier, including the small reveal before the side wall.
    corners = [mesh.verts.new((x, y, z))
               for z in (.15, 2.67) for x, y in ((3.016, -.018), (3.25, -.018), (3.25, .18), (3.016, .18))]
    for indices in ((3, 2, 1, 0), (4, 5, 6, 7), (0, 1, 5, 4), (1, 2, 6, 5), (2, 3, 7, 6), (3, 0, 4, 7)):
        face = mesh.faces.new([corners[i] for i in indices])
        for loop in face.loops:
            loop[uv_layer].uv = (.0625, .875)


def build_bay(source, source_matrix, assembly, right_bay, three_windows=False):
    mesh = bmesh.new()
    mesh.from_mesh(source)
    bmesh.ops.transform(mesh, verts=list(mesh.verts), matrix=source_matrix)
    bmesh.ops.remove_doubles(mesh, verts=list(mesh.verts), dist=1e-5)
    uv_layer = mesh.loops.layers.uv.active
    glass_material, glass_uv = pane_sample(mesh, uv_layer)
    removed_door = False
    excess = []
    for group in regions(mesh):
        (xmin, xmax), (ymin, ymax), (zmin, zmax) = envelope(group)
        if len(group) < 3:
            continue
        at_party_wall = ((right_bay and xmax <= .025 and xmin < -.012)
                         or (not right_bay and xmin >= WIDTH - .012 and xmax > WIDTH + .04))
        second_entrance = (right_bay and xmin >= 4.88 and xmax <= 6.37 and ymin >= -.62 and ymax <= .17
                           and zmin >= .14 and zmax <= 2.80)
        if second_entrance and abs(xmin - 5) < .015 and abs(xmax - 6) < .015 and zmax > 2.58:
            removed_door = True
        if at_party_wall or second_entrance:
            excess.extend(group)
    if right_bay and not removed_door:
        raise ValueError("The duplicate stair door could not be identified")
    bmesh.ops.delete(mesh, geom=excess, context="VERTS")
    inside = 0 if right_bay else WIDTH
    hidden = [face for face in mesh.faces if all(abs(v.co.x - inside) < 1e-4 and
              -.001 <= v.co.y <= DEPTH + .001 for v in face.verts)]
    bmesh.ops.delete(mesh, geom=hidden, context="FACES_ONLY")
    if right_bay and three_windows:
        shorten_right_bay(mesh, uv_layer)
    elif right_bay:
        # A fixed display pane occupies the opening left by the redundant entrance.
        panel(mesh, uv_layer, glass_material, glass_uv, 4.97, 6.03, .18, 2.61, -.012)
    for vertex in mesh.verts:
        vertex.co.x += WIDTH if right_bay else 0
        vertex.co.z = calibrated_height(vertex.co.z)
    mesh.normal_update()
    data = bpy.data.meshes.new("East shop bay" if right_bay else "West shop and stair bay")
    for material in source.materials:
        data.materials.append(material)
    mesh.to_mesh(data)
    mesh.free()
    result = bpy.data.objects.new(data.name, data)
    bpy.context.scene.collection.objects.link(result)
    result.parent = assembly


def marker(parent, name, location):
    obj = bpy.data.objects.new(name, None)
    bpy.context.scene.collection.objects.link(obj)
    obj.parent = parent
    obj.location = location


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--three-windows", action="store_true")
    args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:])
    source_path, destination = args.source, args.destination
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.fbx(filepath=str(source_path))
    source = bpy.data.objects["tb_shop_house_3f_01"]
    imported = list(bpy.context.scene.objects)
    assembly = bpy.data.objects.new("Joined apartment", None)
    bpy.context.scene.collection.objects.link(assembly)
    for right in (False, True):
        build_bay(source.data, source.matrix_world, assembly, right, args.three_windows)
    for obj in imported:
        bpy.data.objects.remove(obj, do_unlink=True)
    for index, (_, z) in enumerate((LEVELS[0], LEVELS[2], LEVELS[3])):
        marker(assembly, f"Floor datum {index}", (0, 0, z))
    marker(assembly, "Shared stair entrance", (5.5, 0, .15))
    marker(assembly, "Stair doorway head", (5.5, 0, 2.25))
    marker(assembly, "Shell end", (WIDTH * 2 - (HALF_BAY if args.three_windows else 0), 0, .15))
    marker(assembly, "Shell rear", (0, DEPTH, .15))
    destination.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.export_scene.fbx(filepath=str(destination), object_types={"MESH", "EMPTY"},
                             axis_forward="-Z", axis_up="Y", path_mode="STRIP",
                             add_leaf_bones=False, bake_anim=False)


if __name__ == "__main__":
    main()
