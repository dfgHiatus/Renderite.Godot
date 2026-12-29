"""Draws the same particles, trails, lights and stacks of materials with unity and Renderite.Godot, and compares the pictures. Needs Python with Pillow and numpy.

  python tools/particles.py unity --shaders <Resonite.UnityShaders>    unity's pictures, only needed again when the cases change
  python tools/particles.py godot                                      the renderer's pictures, and the comparison
  python tools/particles.py benchmark                                  times with many particles

Unity 2019.4.19f1 (UNITY) is what Resonite uses, 2022.3 draws the same. Results go to .qa/particles/, compare.png has unity on the left,
Renderite.Godot in the middle and the difference on the right.
"""
import argparse, json, math, os, random, shutil, subprocess, sys
import numpy as np
from PIL import Image, ImageDraw

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, ".qa", "particles")
UNITY = os.environ.get("UNITY", "C:/Program Files/Unity/Hub/Editor/2019.4.19f1/Editor/Unity.exe")


def euler(x, y, z):
    """Like unity's Quaternion.Euler"""
    def multiply(a, b):
        ax, ay, az, aw = a
        bx, by, bz, bw = b
        return [aw * bx + ax * bw + ay * bz - az * by, aw * by - ax * bz + ay * bw + az * bx, aw * bz + ax * by - ay * bx + az * bw, aw * bw - ax * bx - ay * by - az * bz]
    s = [math.sin(math.radians(a) / 2) for a in (x, y, z)]
    c = [math.cos(math.radians(a) / 2) for a in (x, y, z)]
    return multiply(multiply([0, s[1], 0, c[1]], [s[0], 0, 0, c[0]]), [0, 0, s[2], c[2]])


def flat(rows):
    return [float(v) for row in rows for v in row]


NODES = {
    "plain": dict(position=[0, 0, 0], rotation=euler(0, 0, 0), scale=[1, 1, 1]),
    "turned": dict(position=[0.2, 0.1, 0.3], rotation=euler(10, 50, 20), scale=[1.3, 1.3, 1.3]),
    "mirrored": dict(position=[0.2, 0.1, 0.3], rotation=euler(10, 50, 20), scale=[-1, 1, 1]),
    "behind": dict(position=[0.3, 0.2, 0.8], rotation=euler(0, 0, 0), scale=[1, 1, 1]),
    "stretched": dict(position=[0.2, 0.1, 0.3], rotation=euler(10, 50, 20), scale=[1.6, 1, 0.6]),
}
CAMERA = dict(position=[1, 2, -4], target=[0, 0.5, 0], roll=0, fov=60, size=3, orthographic=False)


def material(shader="Unlit", blend="alpha", texture="pattern", normal="", cull=0, color=(1, 1, 1, 1), queue=None):
    unlit = shader == "Unlit"
    keywords = (["_TEXTURE", "_COLOR", "_VERTEXCOLORS"] if unlit else ["_ALBEDOTEX"]) if texture else ["_VERTEXCOLORS"] if unlit else []
    if normal:
        keywords.append("_NORMALMAP")
    path = lambda name: os.path.join(OUT, name + ".png").replace("\\", "/") if name else ""
    source, target, write, default = {"alpha": (5, 10, 0, 3000), "opaque": (1, 0, 1, 2000), "additive": (1, 1, 0, 3000), "cutout": (1, 0, 1, 2450), "hidden": (1, 0, 0, 2000)}[blend]
    if blend == "cutout":
        keywords.append("_ALPHATEST")
    return dict(shader=shader, keywords=keywords, texture=path(texture), normalMap=path(normal), color=list(color), srcBlend=source, dstBlend=target, zWrite=write, cull=cull, queue=queue or default)


def renderer(kind, node="plain", **values):
    result = dict(kind=kind, alignment=0, textureMode=0, lightType=0, shadow=0, minSize=0, maxSize=10, lighting=False, grid=[1, 1], frames=[], trails=[], positions=[], rotations=[], sizes=[],
                  colors=[], lights=[], mesh="", material=material(), materials=[], sortingOrder=0, node=NODES[node])
    result.update(values)
    return result


def points(kind="billboard", node="plain", count=12, sizes=None, rotated=True, **values):
    rng = random.Random(5)
    positions, rotations, scales, colors = [], [], [], []
    for i in range(count):
        positions.append([(i % 4 - 1.5) * 0.9, (i // 4 - 1) * 0.9 + 0.5, (i * 7 % 5 - 2) * 0.3])
        rotations.append(euler(rng.uniform(-60, 60), rng.uniform(-60, 60), rng.uniform(-180, 180)) if rotated and i else euler(0, 0, 0))
        scales.append(sizes[i % len(sizes)] if sizes else [rng.uniform(0.4, 0.8), rng.uniform(0.4, 0.8), rng.uniform(0.4, 0.8)])
        colors.append([1, 1, 1, 1] if i % 3 == 0 else [rng.random(), rng.random(), rng.random(), rng.uniform(0.5, 1)])
    return renderer(kind, node, positions=flat(positions), rotations=flat(rotations), sizes=flat(scales), colors=flat(colors), **values)


def trails(node="plain", **values):
    rng = random.Random(3)
    positions, sizes, colors, offsets = [], [], [], []
    for t, (capacity, start, count) in enumerate([(12, 0, 12), (10, 7, 8), (6, 0, 2), (5, 0, 1), (9, 0, 9)]):
        offsets += [len(sizes), capacity, start, count]
        for slot in range(capacity):
            i = (slot - start) % capacity
            a = i / 3 + t
            positions.append([math.cos(a) * (0.5 + 0.1 * t) + i * 0.08 - 1.2 + t * 0.5, 0.9 - t * 0.35 + i * 0.09, math.sin(a) * 0.8])
            sizes.append(0.08 + 0.015 * i)
            colors.append([1, i / capacity, t / 4, 0.4 + 0.6 * i / capacity] if t % 2 else [rng.random(), 1, 0.5, 1])
    return renderer("trail", node, positions=flat(positions), sizes=sizes, colors=flat(colors), trails=offsets, **values)


def lights(kind, *values, node="plain", shadow=0):
    return renderer("lights", node, lightType=["point", "directional", "spot"].index(kind), lights=flat(values), shadow=shadow)


def stack(mesh, *materials, node="plain", x=0, **values):
    """An ordinary mesh with these materials"""
    result = renderer("stack", node, mesh=mesh, materials=list(materials), **values)
    result["node"] = dict(result["node"], position=[result["node"]["position"][0] + x, *result["node"]["position"][1:]])
    return result


def stacks(case):
    """Unity draws the materials of a mesh by queue, then in their order. The ones after the last submesh draw that one again"""
    def solid(*color, blend="opaque", **values):
        result = material(blend=blend, texture="", color=(*color, 0.6 if blend == "alpha" else 1), **values)
        return {**result, "keywords": ["_COLOR"]}

    red, green, blue = (1, 0.1, 0.1), (0.1, 0.8, 0.1), (0.1, 0.2, 1)
    overlay = material()
    # the same materials in every order, so that it can't be right by accident
    for mesh in ("quad", "stacked", "copies"):
        for name, values in dict(opaque={}, **{"opaque 2550": dict(queue=2550)}, alpha=dict(blend="alpha")).items():
            r, g, b = (solid(*c, **values) for c in (red, green, blue))
            orders = [(r, g, b), (r, b, g), (g, r, b), (g, b, r), (b, r, g), (b, g, r)]
            case(f"stack {mesh} {name}", *(stack(mesh, *order, x=(i % 3 - 1) * 1.2, node="plain" if i < 3 else "behind") for i, order in enumerate(orders)))
    for mesh in ("quad", "stacked"):
        case(f"stack {mesh} overlay", stack(mesh, solid(*red), overlay, x=-1.2), stack(mesh, overlay, solid(*red)), stack(mesh, solid(*blue, queue=2550), overlay, x=1.2))
        cutout = material(blend="cutout")
        case(f"stack {mesh} cutout", stack(mesh, solid(*red), cutout, x=-1.2), stack(mesh, cutout, solid(*red)), stack(mesh, cutout, solid(*blue), overlay, x=1.2))
        case(f"stack {mesh} additive", stack(mesh, solid(*red), solid(*blue, blend="additive"), x=-1.2), stack(mesh, solid(*green, blend="alpha"), solid(*blue, blend="additive")), stack(mesh, solid(*blue, blend="additive"), solid(*green, blend="alpha"), x=1.2))
        case(f"stack {mesh} queues", stack(mesh, solid(*red, queue=2002), solid(*green, queue=2001), x=-1.2), stack(mesh, solid(*red, blend="alpha", queue=3002), solid(*green, blend="alpha", queue=3001)), stack(mesh, solid(*red, blend="alpha", queue=2460), solid(*green, blend="alpha", queue=3000), x=1.2))
        two = material("PBSDualSidedTransparent", texture="", color=(1, 0.2, 0.2, 0.6))
        case(f"stack {mesh} passes", stack(mesh, two, solid(*blue, blend="alpha"), x=-1.2), stack(mesh, solid(*blue, blend="alpha"), two), stack(mesh, two, overlay, two, x=1.2), lights("directional", [0, 0, 0, *euler(40, 30, 0), 1, 1, 1, 1, 10, 30]))
        case(f"stack {mesh} sorting order", stack(mesh, solid(*red), solid(*green), sortingOrder=2, x=-1.2), stack(mesh, solid(*red, blend="alpha"), solid(*green, blend="alpha"), overlay, sortingOrder=-1), stack(mesh, solid(*green), solid(*red, blend="alpha"), solid(*blue, blend="alpha"), sortingOrder=1, x=1.2))
    # opaque ones are sorted by when they were made instead, the oldest is on top. so these are made in different orders
    def pbs(*color):
        return material("PBSMetallic", blend="opaque", texture="", color=(*color, 1))

    sun = lights("directional", [0, 0, 0, *euler(40, 30, 0), 1, 1, 1, 1, 10, 30])
    for name, first, second in (("same", solid, solid), ("lit", pbs, pbs), ("lit unlit", pbs, solid), ("unlit lit", solid, pbs)):
        for i, (x, y) in enumerate(((red, blue), (blue, red), (green, blue))):
            shade = 0.01 * (i + 1)
            a, b = first(*(v + shade for v in x)), second(*(v + shade for v in y))
            case(f"stack made {name} {i}", stack("quad", a, b, x=-1.2), stack("quad", b, a), stack("stacked", b, a, b, x=1.2), sun)
    textured, plain = material(blend="opaque"), solid(0.9, 0.5, 0.1)
    case("stack made keywords 0", stack("quad", textured, plain, x=-1.2), stack("quad", plain, textured))
    textured, plain = material(blend="opaque", color=(1, 0.9, 1, 1)), solid(0.1, 0.9, 0.5)
    case("stack made keywords 1", stack("quad", plain, textured, x=-1.2), stack("quad", textured, plain))
    case("stack two then more", stack("two", solid(*red), solid(*green), solid(*blue), x=-1), stack("two", solid(*red), solid(*green), overlay, x=1))
    case("stack fewer", stack("two", solid(*red)))
    case("stack objects", stack("quad", solid(*red, blend="alpha", queue=2460), x=-0.6), stack("quad", solid(*green, blend="alpha"), x=-0.3, node="behind"), stack("quad", solid(*blue, blend="hidden"), x=1), stack("quad", solid(*green, blend="alpha"), x=1.1, node="behind"))




def floor():
    return renderer("mesh", mesh="floor", alignment=2, positions=[0, -0.6, 0], rotations=euler(0, 0, 0), sizes=[1, 1, 1], colors=[1, 1, 1, 1],
                    material=material("PBSVertexColorTransparent", texture="", cull=2, blend="opaque"))


def make_cases():
    cases = []

    def case(name, *renderers, camera=None, width=480, height=480):
        cases.append(dict(name=name, width=width, height=height, camera={**CAMERA, **(camera or {})}, renderers=list(renderers)))

    alignments = ["view", "facing", "local", "global", "direction"]
    for i, name in enumerate(alignments):
        for node in NODES:
            case(f"billboard {name} {node}", points(node=node, alignment=i))
        case(f"billboard {name} rolled", points(alignment=i, count=8, rotated=i > 1), camera=dict(roll=35))
        case(f"billboard {name} rolled close", points(alignment=i, count=8), camera=dict(position=[0.6, 1.2, -1.8], roll=35, fov=90))
    case("billboard orthographic", points(alignment=0), camera=dict(orthographic=True))
    case("billboard direction orthographic", points(alignment=4), camera=dict(orthographic=True))
    for i, name in enumerate(alignments):
        case(f"screen size smallest {name}", points(alignment=i, minSize=0.2, count=6, node="turned"), width=640)
        case(f"screen size largest {name}", points(alignment=i, maxSize=0.06), width=640)
    case("screen size orthographic", points(maxSize=0.06), camera=dict(orthographic=True), width=640)
    case("screen size stretched", points(maxSize=0.06, node="stretched"), height=640)
    sheet = dict(grid=[4, 2], frames=[0, 1, 2, 3, 4, 5, 6, 7, 9, 0, 3, 7], material=material(texture="sheet"))
    case("frames", points(rotated=False, **sheet))
    case("frames mesh", points("mesh", mesh="quad", alignment=2, rotated=False, **sheet))
    for i, name in enumerate(alignments):
        case(f"one side {name}", points(alignment=i, material=material(cull=2)))
    case("order", points(rotated=False, sizes=[[1.8, 1.8, 1]]))
    case("additive", points(sizes=[[1.8, 1.8, 1]], material=material(texture="", blend="additive")))
    case("opaque", points(sizes=[[1.4, 1.4, 1]], material=material(blend="opaque")))
    for i, name in enumerate(alignments[:4]):
        for node in NODES:
            case(f"mesh {name} {node}", points("mesh", mesh="wedge", alignment=i, node=node, material=material(blend="opaque", cull=2)))
    case("mesh facing rolled", points("mesh", mesh="wedge", alignment=1, count=8, material=material(blend="opaque", cull=2)), camera=dict(position=[0.6, 1.2, -1.8], roll=35, fov=90))
    case("mesh view rolled", points("mesh", mesh="wedge", alignment=0, count=8, material=material(blend="opaque", cull=2)), camera=dict(position=[0.6, 1.2, -1.8], roll=35, fov=90))
    case("mesh two submeshes", points("mesh", mesh="two", alignment=2, material=material(blend="opaque")), renderer("mesh", mesh="wedge", alignment=2, positions=[0, 0, 0], rotations=euler(0, 0, 0), sizes=[.3, .3, .3], colors=[1, 1, 1, 1]))
    for i, name in enumerate(["stretch", "tile", "distribute", "repeat"]):
        case(f"trail {name}", trails(textureMode=i))
    case("trail turned", trails("turned"))
    case("trail tile turned", trails("turned", textureMode=1))
    case("trail mirrored", trails("mirrored"))
    case("trail stretched", trails("stretched"))
    case("trail tile stretched", trails("stretched", textureMode=1))
    case("trail one side", trails(material=material(cull=2)))
    case("trail orthographic", trails(), camera=dict(orthographic=True))
    case("trail close", trails(), camera=dict(position=[0.6, 1.4, -1.2], roll=20, fov=90))
    case("two systems", points(alignment=0), points(alignment=0, node="behind"))
    case("two systems other way", points(alignment=0, node="behind"), points(alignment=0))
    case("behind solid", points("mesh", mesh="wedge", alignment=2, material=material(blend="opaque", cull=2)), points(alignment=0, node="behind"))
    sun = lights("directional", [0, 0, 0, *euler(40, 30, 0), 1, 1, 1, 1, 10, 30])
    lit = dict(material=material("PBSVertexColorTransparent", texture="", normal="bumps", cull=2))
    case("lit billboards", points(alignment=0, **lit), sun)
    case("lit billboards local", points(alignment=2, **lit), sun)
    case("lit billboards direction", points(alignment=4, **lit), sun)
    case("lit mesh", points("mesh", mesh="wedge", alignment=2, **lit), sun)
    case("lit mesh view", points("mesh", mesh="wedge", alignment=0, **lit), sun)
    case("lit mesh stretched", points("mesh", mesh="wedge", alignment=2, node="stretched", **lit), sun)
    case("lit mesh view stretched", points("mesh", mesh="wedge", alignment=0, node="stretched", **lit), sun)
    case("lit billboards stretched", points(alignment=2, node="stretched", **lit), sun)
    case("lit trail", trails(lighting=True, **lit), sun)
    case("lit trail without lighting data", trails(**lit), sun)
    case("lights point", floor(), lights("point", [-1, 0.2, 0, 0, 0, 0, 1, 1, 0.3, 0.2, 1, 3, 30], [1, 0, 0.5, 0, 0, 0, 1, 0.2, 1, 0.3, 2, 2, 30], [0, 0.5, -1, 0, 0, 0, 1, 0.3, 0.4, 1, 1, 4, 30]))
    case("lights point turned", floor(), lights("point", [-1, 0.2, 0, 0, 0, 0, 1, 1, 0.3, 0.2, 1, 3, 30], [1, 0, 0.5, 0, 0, 0, 1, 0.2, 1, 0.3, 2, 2, 30], node="turned"))
    for intensity in (0.5, 1, 1.5):
        case(f"light point {intensity}", floor(), lights("point", [0, 0, 0, 0, 0, 0, 1, 0.8, 0.8, 0.8, intensity, 3, 30]))
    case("light spot 60", floor(), lights("spot", [0, 1, 0, *euler(90, 0, 0), 0.8, 0.8, 0.8, 1, 5, 60]))
    case("light spot 30", floor(), lights("spot", [0, 1.4, 0, *euler(90, 0, 0), 0.8, 0.8, 0.8, 1, 5, 30]))
    case("light spot 120", floor(), lights("spot", [0, 0.2, 0, *euler(90, 0, 0), 0.8, 0.8, 0.8, 1, 5, 120]))
    case("light spot turned", floor(), lights("spot", [-0.3, 1, 0, *euler(80, 0, 0), 1, 0.5, 0.2, 1, 5, 60], node="turned"))
    case("light negative", floor(), lights("point", [0, 0, 0, 0, 0, 0, 1, 0.8, 0.8, 0.8, 1.2, 3, 30], [0.6, 0, 0, 0, 0, 0, 1, 0.8, 0.8, 0.8, -0.6, 3, 30]))
    case("lights spot", floor(), lights("spot", [-0.8, 1, 0, *euler(80, 0, 0), 1, 0.5, 0.2, 2, 5, 60], [1, 1.4, 0, *euler(60, -40, 0), 0.3, 0.6, 1, 2, 5, 40]))
    stacks(case)
    return cases


def wedge(offset=0):
    """Without any symmetry, three sides with their own normals"""
    corners = [[-0.5, -0.4, -0.4], [0.6, -0.4, -0.3], [-0.2, 0.7, -0.1], [-0.1, -0.3, 0.6]]
    positions, normals, tangents, uv, colors = [], [], [], [], []
    for face in [(0, 2, 1), (0, 1, 3), (1, 2, 3), (0, 3, 2)]:
        a, b, c = (np.array(corners[i]) for i in face)
        normal = np.cross(b - a, c - a)
        normal /= np.linalg.norm(normal)
        tangent = (b - a) / np.linalg.norm(b - a)
        for i, corner in enumerate((a, b, c)):
            positions.append(corner + offset)
            normals.append(normal)
            tangents.append([*tangent, -1])
            uv.append([[0, 0], [1, 0], [0, 1]][i])
            colors.append([255, 255, 255, 255] if i else [128, 255, 200, 255])
    return dict(positions=flat(positions), normals=flat(normals), tangents=flat(tangents), uv=flat(uv), colors=[int(c) for c in flat(colors)], indices=list(range(12)), submeshes=[12])


def make_meshes():
    def quad(size, up):
        corners = [(-size, -size), (-size, size), (size, size), (size, -size)]
        return dict(positions=flat([[x, 0, y] if up else [x, y, 0] for x, y in corners]), normals=flat([[0, 1, 0] if up else [0, 0, -1]] * 4), tangents=[1, 0, 0, -1] * 4,
                    uv=flat([[0, 0], [0, 1], [1, 1], [1, 0]]), colors=[255] * 16, indices=[0, 1, 2, 0, 2, 3], submeshes=[6])
    return [dict(name="wedge", **wedge()), dict(name="two", **{**wedge(), "submeshes": [6, 6]}), dict(name="quad", **quad(0.5, False)), dict(name="floor", **quad(3, True)),
            # three submeshes in the same place, with the same vertices and with their own
            dict(name="stacked", **{**quad(0.5, False), "indices": [0, 1, 2, 0, 2, 3] * 3, "submeshes": [6] * 3}),
            dict(name="copies", **{k: v * 3 for k, v in quad(0.5, False).items() if k != "indices"}, indices=[i + s * 4 for s in range(3) for i in (0, 1, 2, 0, 2, 3)])]


def make_textures():
    image = Image.new("RGBA", (128, 128), (255, 255, 255, 255))
    draw = ImageDraw.Draw(image)
    draw.rectangle((0, 0, 127, 127), outline=(40, 40, 40, 255), width=8)
    draw.rectangle((14, 14, 60, 40), fill=(255, 60, 60, 255))
    draw.rectangle((70, 14, 112, 60), fill=(60, 200, 60, 128))
    draw.polygon([(20, 112), (60, 112), (20, 60)], fill=(60, 90, 255, 255))
    draw.rectangle((80, 80, 112, 112), fill=(0, 0, 0, 0))
    image.save(os.path.join(OUT, "pattern.png"))
    sheet = Image.new("RGBA", (256, 128))
    draw = ImageDraw.Draw(sheet)
    for i in range(8):
        x, y = i % 4 * 64, i // 4 * 64
        draw.rectangle((x, y, x + 63, y + 63), fill=[(255, 0, 0), (255, 160, 0), (255, 255, 0), (0, 255, 0), (0, 255, 255), (0, 0, 255), (160, 0, 255), (255, 255, 255)][i] + (255,))
        for dot in range(i + 1):
            draw.rectangle((x + 8 + dot % 4 * 13, y + 8 + dot // 4 * 13, x + 16 + dot % 4 * 13, y + 16 + dot // 4 * 13), fill=(0, 0, 0, 255))
    sheet.save(os.path.join(OUT, "sheet.png"))
    y, x = np.mgrid[0:64, 0:64] / 64 * 2 * np.pi
    normal = np.dstack([np.sin(x) * 0.5, np.cos(y * 2) * 0.3, np.ones_like(x)])
    normal /= np.linalg.norm(normal, axis=2, keepdims=True)
    # unity's normal maps without DXT5nm: x is multiplied with alpha
    Image.fromarray(np.dstack([(normal * 127.5 + 127.5).round(), np.full_like(x, 255)]).astype(np.uint8), "RGBA").save(os.path.join(OUT, "bumps.png"))


def prepare(cases):
    os.makedirs(os.path.join(OUT, "godot"), exist_ok=True)
    os.makedirs(os.path.join(OUT, "unity"), exist_ok=True)
    with open(os.path.join(ROOT, ".qa", ".gitignore"), "w") as f:
        f.write("*\n")
    make_textures()
    with open(os.path.join(OUT, "cases.json"), "w") as f:
        json.dump(dict(meshes=make_meshes(), cases=cases), f)


def run_unity(shaders):
    project = os.path.join(OUT, "project")
    for folder in ("Packages", "ProjectSettings", "Assets/Editor", "Assets/Shaders/Common"):
        os.makedirs(os.path.join(project, folder), exist_ok=True)
    if not os.path.exists(os.path.join(project, "Library")):
        with open(os.path.join(project, "Packages/manifest.json"), "w") as f:
            json.dump(dict(dependencies={"com.unity.modules." + m: "1.0.0" for m in ("imageconversion", "particlesystem", "jsonserialize")}), f)
        with open(os.path.join(project, "ProjectSettings/ProjectVersion.txt"), "w") as f:
            f.write("m_EditorVersion: 2019.4.19f1\n")
    for name in ("Common.cginc", "EVRPoissonDisc.cginc", "Common/Unlit.shader", "Common/PBSVertexColorTransparent.shader", "Common/PBSDualSidedTransparent.shader", "Common/PBSMetallic.shader"):
        shutil.copy(os.path.join(shaders, "Assets/Shaders", name), os.path.join(project, "Assets/Shaders", name))
    shutil.copy(os.path.join(ROOT, "tools/particles/ParticleCompare.cs.txt"), os.path.join(project, "Assets/Editor/ParticleCompare.cs"))
    log = os.path.join(OUT, "unity.log")
    result = subprocess.run([UNITY, "-batchmode", "-projectPath", project, "-executeMethod", "ParticleCompare.Run", "-logFile", log], env={**os.environ, "PARTICLES_FOLDER": OUT})
    if result.returncode:
        sys.exit(f"unity failed, see {log}")


def run_godot(*arguments):
    build = subprocess.run(["dotnet", "build", os.path.join(ROOT, "Renderite.Godot.csproj"), "-v", "q", "-clp:ErrorsOnly"], capture_output=True, text=True)
    if build.returncode:
        sys.exit(build.stdout)
    godot = os.environ.get("GODOT") or subprocess.run(["gdvm", "show", "csharp:4.8.0-stable"], capture_output=True, text=True, check=True).stdout.strip()
    result = subprocess.run([godot, "--path", ROOT, "--xr-mode", "off", "--windowed", "--resolution", "320x180", "--position", "0,0", "res://Scenes/QaParticles.tscn", "--", OUT, *arguments],
                            capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=500)
    with open(os.path.join(OUT, "godot.log"), "w", encoding="utf-8") as f:
        f.write(result.stdout + result.stderr)
    errors = [line for line in (result.stdout + result.stderr).splitlines() if "ERROR" in line or "Exception" in line]
    print(*sorted(set(errors))[:20], sep="\n")
    return result.stdout


def compare(cases):
    rows = []
    for case in cases:
        paths = [os.path.join(OUT, engine, case["name"] + ".png") for engine in ("unity", "godot")]
        if not all(map(os.path.exists, paths)):
            print(f"{case['name']:40} missing")
            continue
        unity, godot = (np.asarray(Image.open(path).convert("RGB")).astype(int) for path in paths)
        difference = np.abs(unity - godot).max(axis=2)
        drawn = (np.abs(unity - unity[0, 0]).max(axis=2) > 8) | (np.abs(godot - godot[0, 0]).max(axis=2) > 8)
        # the edges of shapes differ by a pixel because the samples aren't at the same places
        shifted = np.min([np.abs(np.roll(unity, (y, x), (0, 1)) - godot).max(axis=2) for y in (-1, 0, 1) for x in (-1, 0, 1)], axis=0)
        inside = shifted[drawn].mean() if drawn.any() else 0
        wrong = (shifted > 24).sum() / max(drawn.sum(), 1) * 100
        rows.append((case["name"], unity, godot, difference))
        print(f"{case['name']:40} drawn {drawn.mean() * 100:5.1f}%  mean difference {inside:6.2f}  wrong pixels {wrong:6.2f}%{'  <--' if wrong > 1 or inside > 4 or not drawn.any() else ''}")
    width = 240
    for sheet in range(0, len(rows), 15):
        part = rows[sheet:sheet + 15]
        picture = Image.new("RGB", (3 * (width * 3 + 12), 5 * (width + 20)), "white")
        for i, (name, unity, godot, difference) in enumerate(part):
            x, y = i % 3 * (width * 3 + 12), i // 3 * (width + 20)
            ImageDraw.Draw(picture).text((x + 4, y + 4), name, fill="black")
            for j, data in enumerate((unity, godot, np.repeat(np.minimum(difference * 3, 255)[:, :, None], 3, 2))):
                image = Image.fromarray(data.astype(np.uint8))
                image.thumbnail((width - 2, width))
                picture.paste(image, (x + j * width, y + 20))
        picture.save(os.path.join(OUT, f"compare{sheet // 15 + 1}.png"))


def benchmark_cases():
    cases = []
    for count in (1000, 10000, 50000):
        rng = np.random.default_rng(1)
        values = dict(positions=[float(v) for v in rng.uniform(-3, 3, count * 3)], rotations=flat([euler(0, 0, a) for a in rng.uniform(0, 360, count)]), sizes=[0.03] * count * 3, colors=[1.0, 0.5, 0.2, 0.8] * count)
        cases.append(dict(name=f"{count} billboards", width=1600, height=900, camera=CAMERA, renderers=[renderer("billboard", **values)]))
        cases.append(dict(name=f"{count} meshes", width=1600, height=900, camera=CAMERA, renderers=[renderer("mesh", mesh="wedge", alignment=2, **values)]))
        if count == 1000:
            cases.append(dict(name="100 systems with 1000 billboards", width=1600, height=900, camera=CAMERA, renderers=[renderer("billboard", **values) for _ in range(100)]))
        length = 50
        cases.append(dict(name=f"{count // length} trails with {length} points", width=1600, height=900, camera=CAMERA, renderers=[renderer(
            "trail", trails=[v for t in range(count // length) for v in (t * length, length, 0, length)], sizes=[0.02] * count, colors=values["colors"],
            positions=flat(np.repeat(rng.uniform(-3, 3, (count // length, 3)), length, 0) + np.stack([np.tile(np.arange(length) * 0.02, count // length)] * 3, 1)))]))
    cases.append(dict(name="nothing", width=1600, height=900, camera=CAMERA, renderers=[]))
    return cases


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("mode", choices=["unity", "godot", "compare", "benchmark"])
    parser.add_argument("--shaders", help="folder of Resonite's unity shaders")
    parser.add_argument("--only", default="", help="cases that contain this")
    options = parser.parse_args()
    cases = benchmark_cases() if options.mode == "benchmark" else [c for c in make_cases() if options.only in c["name"]]
    prepare(cases)
    if options.mode == "unity":
        run_unity(options.shaders)
    elif options.mode == "benchmark":
        print("\n".join(line for line in run_godot("benchmark").splitlines() if " ms, " in line))
    else:
        if options.mode == "godot":
            run_godot()
        compare(cases)
