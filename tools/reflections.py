"""Draws the same scene with screen space reflections in unity and Renderite.Godot, and compares the pictures. Needs Python with Pillow and numpy.

  python tools/reflections.py unity --package <folder> --project <folder>    unity's pictures, only needed again when the scene changes
  python tools/reflections.py godot                     the renderer's pictures and times, and the comparison if there are unity's

--package is com.unity.postprocessing 3.4.0, the folder with its package.json. It's only copied to the temporary project, which should be
outside of the repository. Unity 2022.3 (UNITY). Results go to .qa/reflections/, compare.png has unity on the left and Renderite.Godot on the
right. The scene is in tools/reflections/ReflectionCompare.cs.txt and again in Source/QaReflections.cs, change both.
"""
import argparse, json, os, shutil, subprocess, sys
import numpy as np
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, ".qa", "reflections")
UNITY = os.environ.get("UNITY", "C:/Program Files/Unity/Hub/Editor/2022.3.22f1/Editor/Unity.exe")
MODULES = ("animation", "imageconversion", "imgui", "jsonserialize", "physics", "vr", "xr")


def draw_unity(package, project):
    target = os.path.join(project, "Packages", "com.unity.postprocessing")
    if not os.path.exists(target):
        # its tests need another package
        shutil.copytree(package, target, ignore=shutil.ignore_patterns("Tests", "Tests.meta"))
    os.makedirs(os.path.join(project, "Assets"), exist_ok=True)
    with open(os.path.join(project, "Packages", "manifest.json"), "w") as f:
        json.dump({"dependencies": {f"com.unity.modules.{m}": "1.0.0" for m in MODULES}}, f)
    shutil.copy(os.path.join(ROOT, "tools", "reflections", "ReflectionCompare.cs.txt"), os.path.join(project, "Assets", "ReflectionCompare.cs"))
    log = os.path.join(OUT, "unity.log")
    result = subprocess.run([UNITY, "-batchmode", "-projectPath", project, "-executeMethod", "ReflectionCompare.Run", "-logFile", log], env={**os.environ, "REF_OUT": OUT})
    if result.returncode:
        sys.exit(f"unity failed, see {log}")


def draw_godot():
    engine = subprocess.run(["gdvm", "show", "csharp:4.8.0-stable"], capture_output=True, text=True, check=True).stdout.strip()
    subprocess.run([engine, "--path", ROOT, "--headless", "--import"], capture_output=True)
    result = subprocess.run([engine, "--path", ROOT, "--xr-mode", "off", "--windowed", "--resolution", "320x180", "res://Scenes/QaReflections.tscn", "--", OUT],
                            capture_output=True, text=True, encoding="utf-8", errors="replace")
    print("\n".join(l for l in (result.stdout + result.stderr).splitlines() if l.startswith("QA ") or "ERROR" in l))


def load(name):
    """8 bit sRGB as integers"""
    width, height = (1600, 900) if "_1600" in name else (512, 512)
    color = np.fromfile(os.path.join(OUT, name + ".bin"), np.float16).reshape(height, width, -1)[..., :3].astype(np.float32)
    if name.startswith("unity"):
        color = color[::-1]
    color = np.clip(color, 0, 1)
    return (np.where(color <= .0031308, color * 12.92, 1.055 * color ** (1 / 2.4) - .055) * 255 + .5).astype(int)


def compare():
    rows = []
    for size in (1600, 512):
        for view in ("front", "low", "high"):
            unity_off, unity, off, godot = (load(f"{n}_{view}_{size}_{m}") for n, m in (("unity", "off"), ("unity", "on"), ("godot", "off"), ("godot", "on")))
            changed = np.abs(unity - unity_off).max(-1) > 3
            error = np.abs(unity - godot)
            correlation = np.corrcoef((unity - unity_off)[changed].ravel(), (godot - off)[changed].ravel())[0, 1]
            print(f"{view:6}{size:5}: off {np.abs(unity_off - off).mean():.2f}, on {error.mean():.2f}, 99% below {np.percentile(error, 99):.0f}. "
                  f"where unity has reflections: change {np.abs(unity - unity_off)[changed].mean():.1f}, here {np.abs(godot - off)[changed].mean():.1f}, "
                  f"error {error[changed].mean():.2f}, correlation {correlation:.3f}")
            if size == 1600:
                rows.append(np.concatenate([unity, godot], 1))
    error = np.abs(load("unity_turning_1600_on") - load("godot_turning_1600_on"))
    print(f"turning camera: {error.mean():.2f}, 99% below {np.percentile(error, 99):.0f}")
    picture = Image.fromarray(np.concatenate(rows).astype(np.uint8))
    picture.resize((picture.width // 2, picture.height // 2), Image.LANCZOS).save(os.path.join(OUT, "compare.png"))


parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
parser.add_argument("side", choices=("unity", "godot"))
parser.add_argument("--package")
parser.add_argument("--project")
options = parser.parse_args()
os.makedirs(OUT, exist_ok=True)
if options.side == "unity":
    if not options.package or not options.project:
        parser.error("unity needs --package and --project")
    draw_unity(options.package, os.path.abspath(options.project))
else:
    draw_godot()
    if os.path.exists(os.path.join(OUT, "unity_front_1600_on.bin")):
        compare()
