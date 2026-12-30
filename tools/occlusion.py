"""Draws the same shapes with ambient occlusion in unity and Renderite.Godot, and compares the pictures. Needs Python with Pillow and numpy.

  python tools/occlusion.py unity --amplify <folder> --project <folder>    unity's pictures, only needed again when the cases change
  python tools/occlusion.py godot                       the renderer's pictures, and the comparison if there are unity's
  python tools/occlusion.py times                       the renderer's times with and without it

<folder> has the scripts and shaders of Amplify Occlusion 2 (MIT license, github.com/AmplifyCreations/AmplifyOcclusion), which Resonite's
unity renderer uses. They're only copied to the temporary project, which should be outside of the repository. Unity 2022.3 (UNITY). Results go to .qa/occlusion/, compare.png has unity on the left,
Renderite.Godot in the middle and the difference times 8 on the right.
"""
import argparse, glob, json, math, os, shutil, subprocess, sys
import numpy as np
from PIL import Image, ImageDraw

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, ".qa", "occlusion")
UNITY = os.environ.get("UNITY", "C:/Program Files/Unity/Hub/Editor/2022.3.22f1/Editor/Unity.exe")
WHITE, GRAY = [1, 1, 1, 1], [0.5, 0.5, 0.5, 1]
meshes = []


def add_mesh(positions, indices):
    meshes.append(dict(positions=[float(v) for p in positions for v in p], indices=[int(i) for i in indices]))
    return len(meshes) - 1


def box(center, size, kind="forward", color=WHITE, turn=0):
    c, s = math.cos(math.radians(turn)), math.sin(math.radians(turn))
    corners = [[(x - .5) * size[0], (y - .5) * size[1], (z - .5) * size[2]] for x in (0, 1) for y in (0, 1) for z in (0, 1)]
    corners = [[center[0] + x * c + z * s, center[1] + y, center[2] - x * s + z * c] for x, y, z in corners]
    quads = [(0, 1, 3, 2), (4, 6, 7, 5), (0, 4, 5, 1), (2, 3, 7, 6), (0, 2, 6, 4), (1, 5, 7, 3)]
    return dict(mesh=add_mesh(corners, [i for a, b, c, d in quads for i in (a, b, c, a, c, d)]), kind=kind, color=color)


def ball(center, radius, kind="forward", color=WHITE, rows=32, columns=64):
    points = [[center[0] + radius * math.sin(math.pi * r / rows) * math.cos(2 * math.pi * c / columns), center[1] + radius * math.cos(math.pi * r / rows),
               center[2] + radius * math.sin(math.pi * r / rows) * math.sin(2 * math.pi * c / columns)] for r in range(rows + 1) for c in range(columns + 1)]
    indices = []
    for r in range(rows):
        for c in range(columns):
            a = r * (columns + 1) + c
            indices += [a, a + 1, a + columns + 1, a + 1, a + columns + 2, a + columns + 1]
    return dict(mesh=add_mesh(points, indices), kind=kind, color=color)


def room(kind="forward", scale=1.0):
    def b(center, size, **values):
        return box([v * scale for v in center], [v * scale for v in size], kind, **values)
    return [b([0, -.05, 3], [10, .1, 10]), b([0, 2, 6], [10, 4, .2]), b([-3.5, 2, 3], [.2, 4, 8]), b([1, .5, 3.5], [1, 1, 1], turn=30), b([1.1, 1.2, 3.5], [.4, .4, .4]),
            b([-1.5, .75, 4.5], [.3, 1.5, .3]), b([-2.4, .1, 2.5], [.8, .2, .8]), b([-2.6, .3, 2.6], [.4, .2, .4]), ball([-.4 * scale, .5 * scale, 3 * scale], .5 * scale, kind)]


def make_cases():
    cases = []

    def case(name, objects, **values):
        cases.append({**dict(name=name, width=960, height=540, position=[0, 1.7, -1.5], target=[0, .8, 3], fov=60, size=0, near=.05, far=1000, intensity=1, main=True, objects=objects), **values})

    base = room()
    case("room", base)
    case("camera", base, main=False)
    case("half intensity", base, intensity=.5)
    case("none", base, intensity=0)
    case("deferred", room("deferred"))
    case("odd size", base, width=961, height=541)
    case("small", base, width=256, height=256)
    case("wide angle", base, fov=100)
    case("close", base, position=[.3, .3, 2.6], target=[1, .3, 3.5])
    case("far clip", base, near=.01, far=4096)
    case("large and far", room(scale=12), position=[0, 20, -18], target=[0, 9, 36])
    case("flat angle", base, position=[0, .15, -1.5], target=[0, .3, 3])
    case("orthographic", base, size=2)
    # the renderer draws those with a queue above 2500 after the effect
    others = [box([0, .8, 2], [.8, .5, .1], "late", GRAY), box([-1, 1.5, 5.8], [1, 1, .05], "late", GRAY), box([1.9, .25, 2.4], [.5, .5, .5], "late", GRAY)]
    case("late", base + others)
    case("transparent", base + [box([.6, .8, 2.2], [1.6, 1, .02], "transparent", [1, .2, .2, .5])])
    case("without depth", base + [box([0, .8, 2], [.8, .5, .1], "noshadow", GRAY)])
    return cases


def prepare(cases, mode):
    for engine in ("godot", "unity"):
        os.makedirs(os.path.join(OUT, engine), exist_ok=True)
    for case in cases:  # so that a failed run can't be compared with old pictures
        path = os.path.join(OUT, mode, case["name"] + ".raw")
        if os.path.exists(path):
            os.remove(path)
    with open(os.path.join(ROOT, ".qa", ".gitignore"), "w") as f:
        f.write("*\n")
    with open(os.path.join(OUT, "cases.json"), "w") as f:
        json.dump(dict(meshes=meshes, cases=cases), f)


def run_unity(amplify, project):
    for folder in ("Packages", "ProjectSettings", "Assets/Editor", "Assets/Amplify", "Assets/Shaders"):
        os.makedirs(os.path.join(project, folder), exist_ok=True)
    if not os.path.exists(os.path.join(project, "Library")):
        with open(os.path.join(project, "Packages/manifest.json"), "w") as f:
            json.dump(dict(dependencies={"com.unity.modules." + m: "1.0.0" for m in ("imageconversion", "jsonserialize", "xr", "vr")}), f)
        with open(os.path.join(project, "ProjectSettings/ProjectVersion.txt"), "w") as f:
            f.write("m_EditorVersion: 2022.3.22f1\n")
    for path in glob.glob(os.path.join(amplify, "*")):
        if os.path.basename(path) not in ("About.cs", "StartScreen.cs") and os.path.isfile(path):  # those are only for the editor
            shutil.copy(path, os.path.join(project, "Assets/Amplify"))
    template = open(os.path.join(ROOT, "tools/occlusion/OcclusionTest.shader.txt")).read()
    shadow = "UsePass \"Legacy Shaders/VertexLit/ShadowCaster\""
    for kind, queue, state, casts in (("forward", "Geometry", "", True), ("deferred", "Geometry", "", True), ("noshadow", "Geometry", "", False), ("late", "AlphaTest+100", "", False),
                                      ("transparent", "Transparent", "Blend SrcAlpha OneMinusSrcAlpha ZWrite Off", False)):
        code = template.replace("KIND", kind).replace("QUEUE", queue).replace("STATE", state).replace("SHADOW", shadow if casts else "").replace("MODE", "Deferred" if kind == "deferred" else "Always")
        if kind == "deferred":
            code = code.replace("CGPROGRAM", "CGPROGRAM\n            #define IS_DEFERRED")
        with open(os.path.join(project, "Assets/Shaders", kind + ".shader"), "w") as f:
            f.write(code)
    shutil.copy(os.path.join(ROOT, "tools/occlusion/OcclusionCompare.cs.txt"), os.path.join(project, "Assets/Editor/OcclusionCompare.cs"))
    log = os.path.join(OUT, "unity.log")
    result = subprocess.run([UNITY, "-batchmode", "-projectPath", project, "-executeMethod", "OcclusionCompare.Run", "-logFile", log], env={**os.environ, "OCCLUSION_FOLDER": OUT})
    text = open(log, encoding="utf-8", errors="replace").read()
    if result.returncode or "Cannot find shader" in text or "ArgumentNullException" in text or "Shader error" in text:
        sys.exit(f"unity failed, see {log}")


def run_godot(*arguments):
    build = subprocess.run(["dotnet", "build", os.path.join(ROOT, "Renderite.Godot.csproj"), "-v", "q", "-clp:ErrorsOnly"], capture_output=True, text=True)
    if build.returncode:
        sys.exit(build.stdout)
    godot = os.environ.get("GODOT") or subprocess.run(["gdvm", "show", "csharp:4.8.0-stable"], capture_output=True, text=True, check=True).stdout.strip()
    result = subprocess.run([godot, "--path", ROOT, "--xr-mode", "off", "--windowed", "--resolution", "320x180", "--position", "0,0", "res://Scenes/QaOcclusion.tscn", "--", OUT, *arguments],
                            capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=300)
    text = result.stdout + result.stderr
    with open(os.path.join(OUT, "times.log" if arguments else "godot.log"), "w", encoding="utf-8") as f:
        f.write(text)
    print(*sorted({line for line in text.splitlines() if "ERROR" in line or "Exception" in line or "occlusion:" in line})[:20], sep="\n")
    print(*(line for line in text.splitlines() if line.startswith("TIME")), sep="\n")
    if result.returncode or "Fatal error" in text:
        print(f"FAILED: godot ended with {result.returncode}, see the log in {OUT}")


def load(engine, case):
    path = os.path.join(OUT, engine, case["name"] + ".raw")
    if not os.path.exists(path):
        return None
    data = np.fromfile(path, np.float32).reshape(case["height"], case["width"], -1)[:, :, :3]
    return data[::-1] if engine == "unity" else data  # unity's textures start at the bottom


def to_srgb(c):
    c = np.clip(c, 0, 1)
    return np.where(c <= .0031308, c * 12.92, 1.055 * c ** (1 / 2.4) - .055) * 255


def compare(cases):
    rows = []
    for case in cases:
        godot, unity = load("godot", case), load("unity", case)
        if godot is None:
            print(f"{case['name']:16} FAILED: no picture from the renderer")
            continue
        godot = to_srgb(godot)
        if unity is None:
            print(f"{case['name']:16} average {godot.mean():6.2f}, nothing from unity")
            unity = np.zeros_like(godot)
        else:
            unity = to_srgb(unity)
            difference = np.abs(godot - unity).max(2)
            print(f"{case['name']:16} average {godot.mean():6.2f}, unity {unity.mean():6.2f}  difference: mean {difference.mean():5.2f}, 99% below {np.percentile(difference, 99):6.2f}, more than 8: {(difference > 8).mean() * 100:5.2f}%")
        rows.append((case["name"], unity, godot, np.minimum(np.abs(godot - unity) * 8, 255)))
    width, height = 480, 290
    sheet = Image.new("RGB", (width * 3, height * len(rows)), "white")
    for y, row in enumerate(rows):
        ImageDraw.Draw(sheet).text((4, y * height + 4), row[0], fill="black")
        for x, data in enumerate(row[1:]):
            image = Image.fromarray(data.round().astype(np.uint8))
            image.thumbnail((width - 4, height - 20))
            sheet.paste(image, (x * width, y * height + 18))
    sheet.save(os.path.join(OUT, "compare.png"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("mode", choices=["unity", "godot", "times", "compare"])
    parser.add_argument("--amplify", help="folder with the files of Amplify Occlusion")
    parser.add_argument("--project", help="folder for the temporary unity project")
    parser.add_argument("--only", default="", help="cases that contain this")
    options = parser.parse_args()
    cases = [c for c in make_cases() if options.only in c["name"]]
    if options.mode == "times":
        cases = [{**c, "width": w, "height": h, "name": f"{c['name']} {w}"} for c in cases if c["name"] in ("room", "camera") for w, h in ((1920, 1080), (3840, 2160))]
    if options.mode != "compare":
        prepare(cases, "unity" if options.mode == "unity" else "godot")
    if options.mode == "unity":
        run_unity(*(os.path.abspath(i) if i else sys.exit("--amplify or --project is missing") for i in (options.amplify, options.project)))
    elif options.mode == "times":
        run_godot("times")
    elif options.mode == "godot":
        run_godot()
    if options.mode != "times":
        compare(cases)
