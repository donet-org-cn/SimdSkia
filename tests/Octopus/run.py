"""Run the pinned Octopus UI with stock Avalonia and fresh local SimdSkia packages."""
import base64
import hashlib
import json
import os
import platform
import re
import shutil
import subprocess
import time
from pathlib import Path

from PIL import Image, ImageStat


ROOT = Path(__file__).resolve().parents[2]
FIXTURE = Path(__file__).resolve().parent
SOURCE = ROOT / "artifacts/octopus-source"
RESULTS = ROOT / "artifacts/octopus-results"
FEED = ROOT / "artifacts/octopus-test-feed"
# NuGet caches by ID and version. Each invocation must consume the binaries
# it has just packed even when a developer reruns the fixture in one checkout.
FROZEN_VERSION = os.getenv("OCTOPUS_PACKAGE_VERSION")
MANAGED = os.getenv("OCTOPUS_MANAGED_DRAWING") == "1"
VERSION = FROZEN_VERSION or f"0.1.16-preview.{int(time.time())}"
REVISION = "7423aac13f28178298e11549b05d33438e507d48"
PROJECT = "src/Octopus.App/Octopus.App.csproj"
MODULES = ("Core", "Cpu", "Text", "Imaging", "Gpu", "Gpu.Direct2D", "Avalonia",
           "Avalonia.Gpu", "Avalonia.Desktop", "Avalonia.SkiaSharpInterop")
if MANAGED:
    import managed
    MODULES = (*MODULES[:-1], "Compatibility", "Avalonia.ManagedCanvas", "Avalonia.Svg")


def verify_frame(path, name):
    with Image.open(path) as raw:
        # Presented frames are device pixels. The offscreen reference is rendered at 96 DPI.
        im = raw.convert("RGB").resize((411, 245), Image.Resampling.BOX)
    def is_mascot(color):
        red, green, blue = color
        return red > 230 and green < 45 and 90 < blue < 165
    pink = [(x, y) for y in range(10, 160) for x in range(198, 329)
            if is_mascot(im.getpixel((x, y)))]
    if len(pink) < 45:
        raise ValueError(f"{path}: missing mascot")
    cx = sum(x for x, _ in pink) / len(pink)
    cy = sum(y for _, y in pink) / len(pink)
    # Anchor relative to the mascot so platform-specific client chrome is outside the sample.
    dy = round(cy - 62)
    glass = im.crop((38, 36 + dy, 138, 76 + dy)).convert("L")
    stats = ImageStat.Stat(glass)
    contrast = stats.stddev[0]
    fire = im.crop((25, 118 + dy, 372, 204 + dy))
    saturated = sum(max(c) - min(c) > 64 for c in fire.getdata())
    with Image.open(path.with_name("effects-off.png")) as raw:
        off = raw.convert("L").resize((411, 245), Image.Resampling.BOX).crop((38, 36 + dy, 138, 76 + dy))
    if ImageStat.Stat(off).stddev[0] < 85 or not 45 < stats.mean[0] < 225 or contrast >= 40 or saturated < 800:
        raise ValueError(f"{name}: glass contrast {contrast:.2f}, slider pixels {saturated}")
    return {"mascotX": round(cx, 1), "glassContrast": round(contrast, 2), "sliderPixels": saturated}


def verify_run(output, mode, expected_gpu=None):
    lines = (output / "smoke.txt").read_text(encoding="utf-8").splitlines()
    required = ("settings=loaded", "terminal=ANSI output", "skiaLeaseAvailable=True", "effects=Octopus")
    if mode != "stock":
        required += ("animation-previews=managed GIF and WebP pixels, timing and loop count",)
        if MANAGED:
            required += ("managed-media=SVG, Mermaid, thumbnails, Lottie, scaled GIF and WebP",)
    if lines[-1] != "complete" or not all(any(x in l for l in lines) for x in required):
        raise ValueError("\n".join(lines[-15:]))
    runtime = next(l for l in lines if l.startswith("runtime="))
    backend = next(l for l in lines if l.startswith("end renderer="))
    if ("runtime=AOT" in runtime) != mode.startswith("aot-"):
        raise ValueError(runtime)
    if mode.endswith("cpu") and "submitted=0 completed=0 GPU=0" not in backend:
        raise ValueError(backend)
    if expected_gpu and mode in ("auto", "aot-auto"):
        if f"renderer={expected_gpu}" not in backend or not re.search(r"\bGPU=[1-9]", backend):
            raise ValueError(f"Expected {expected_gpu}: {backend}")
    frames = {}
    for name in ("effects-on", "effects-next"):
        suffix = "" if mode == "stock" else "-presented"
        frames[name] = verify_frame(output / (name + suffix + ".png"), name)
    if frames["effects-next"]["mascotX"] - frames["effects-on"]["mascotX"] < 26:
        raise ValueError(f"Expected mascot to advance: {frames}")
    timings = {m[1]: float(m[2]) for l in lines if
               (m := re.fullmatch(r"timing (settings-[\w-]+)=([.\d]+) ms", l))}
    resize = next((line for line in lines if line.startswith("resize actual=")), None)
    if mode != "stock" and resize is None:
        raise ValueError("Missing presented framebuffer dimensions")
    result = dict(runtime=runtime, backend=backend, resize=resize, timingsMs=timings, effects=frames)
    if MANAGED and mode != "stock":
        result["mermaidLabelPixels"] = managed.verify_diagram(output)
    return result


def verify_consumed_packages(feed):
    assets = json.loads((SOURCE / "src/Octopus.App/obj/project.assets.json").read_text(encoding="utf-8-sig"))
    verified = {}
    for identity, library in assets["libraries"].items():
        name, version = identity.split("/", 1)
        if not name.startswith("SimdSkia."):
            continue
        if version != VERSION or library["type"] != "package":
            raise ValueError(f"Unexpected renderer dependency {identity}")
        with (feed / f"{name}.{version}.nupkg").open("rb") as package:
            digest = base64.b64encode(hashlib.file_digest(package, "sha512").digest()).decode()
        if library["sha512"] != digest:
            raise ValueError(f"Octopus restored different bytes for {identity}")
        verified[name] = digest
    lease = "SimdSkia.Avalonia.ManagedCanvas" if MANAGED else "SimdSkia.Avalonia.SkiaSharpInterop"
    if not {"SimdSkia.Avalonia.Desktop", "SimdSkia.Avalonia", lease} <= verified.keys():
        raise ValueError("Missing packaged renderer or SkiaSharp lease")
    return verified


def main():
    results_dir = RESULTS
    if results_dir.exists() and any(results_dir.iterdir()):
        results_dir = RESULTS.with_name(f"octopus-results-{VERSION}")
    results_dir.mkdir(parents=True, exist_ok=True)
    print(f"Local SimdSkia {VERSION}, results: {results_dir}", flush=True)
    actual = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=SOURCE, text=True).strip()
    if actual != REVISION:
        raise ValueError("Unexpected Octopus revision: " + actual)
    patch = str(FIXTURE / "integration.patch")
    applied = subprocess.run(["git", "apply", "--reverse", "--check", patch],
                             cwd=SOURCE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    managed_patch = subprocess.run(["git", "apply", "--reverse", "--check", str(FIXTURE / "managed.patch")],
                                   cwd=SOURCE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    if applied.returncode and managed_patch.returncode:
        subprocess.run(["git", "apply", patch], cwd=SOURCE, check=True)
    shutil.copyfile(FIXTURE / "RendererSmoke.cs", SOURCE / "src/Octopus.App/RendererSmoke.cs")
    shutil.copyfile(FIXTURE / "ManagedAnimationPreview.cs", SOURCE / "src/Octopus.App/Files/Images/ManagedAnimationPreview.cs")
    if MANAGED:
        managed.prepare(SOURCE)
    if FROZEN_VERSION:
        desktop_package, = (ROOT / "artifacts/octopus-frozen").rglob(f"SimdSkia.Avalonia.Desktop.{VERSION}.nupkg")
        feed = desktop_package.parent
        manifest = feed / "manifest.json"
        if not all(row["version"] == VERSION for row in json.loads(manifest.read_text(encoding="utf-8-sig"))):
            raise ValueError("Release artifact contains a different SimdSkia version")
    else:
        feed = FEED
        feed.mkdir(parents=True, exist_ok=True)
        for suffix in MODULES:
            p = "SimdSkia." + suffix
            subprocess.run(["dotnet", "pack", f"src/{p}/{p}.csproj", "-c", "Release", "-m:1",
                            "-p:Version=" + VERSION, "-p:PackageVersion=" + VERSION, "-o", str(feed)], cwd=ROOT, check=True)
    env = dict(os.environ, RestoreSources=f"{feed};https://api.nuget.org/v3/index.json")
    arch = "arm64" if platform.machine().lower() in ("arm64", "aarch64") else "x64"
    system = platform.system()
    rid = {"Darwin": "osx", "Linux": "linux", "Windows": "win"}[system] + "-" + arch
    executable = "Octopus.exe" if system == "Windows" else "Octopus"
    results = {}
    failures = []
    for build, modes in (("stock", ["stock"]), ("simd", ["auto", "cpu"]), ("aot", ["aot-auto", "aot-cpu"])):
        dest = ROOT / "artifacts" / (("octopus-managed-bin-" if MANAGED else "octopus-bin-") + build)
        cmd = ["dotnet", "publish" if build == "aot" else "build", PROJECT, "-c", "Release", "-m:1",
               "-p:RunAnalyzersDuringBuild=false", "-p:OctopusSmokeVersion=" + VERSION,
               "-p:OctopusUseSimdSkia=" + ("false" if build == "stock" else "true"), "-o", str(dest)]
        if build == "aot":
            cmd += ["-r", rid, "-p:PublishAot=true"]
        if MANAGED and build != "stock":
            cmd += ["-p:OctopusManagedDrawing=true"]
        subprocess.run(cmd, cwd=SOURCE, env=env, check=True)
        if build != "stock":
            if MANAGED:
                managed.verify_graph(SOURCE / "src/Octopus.App/obj/project.assets.json", dest)
            hashes = verify_consumed_packages(feed)
            (results_dir / f"{build}-package-hashes.json").write_text(json.dumps(hashes, indent=2) + "\n", encoding="utf-8")
        for mode in modes:
            output = results_dir / mode
            output.mkdir(exist_ok=True)
            data = ROOT / "artifacts" / f"octopus-data-{VERSION}-{mode}"
            run_env = dict(env, OCTOPUS_DATA_DIR=str(data), OCTOPUS_RENDER_SMOKE_OUTPUT=str(output),
                           OCTOPUS_SMOKE_CPU="1" if mode.endswith("cpu") else "0")
            try:
                subprocess.run([str(dest / executable)], cwd=dest, env=run_env, check=True, timeout=120)
                results[mode] = verify_run(output, mode, os.getenv("OCTOPUS_EXPECT_GPU"))
            except (OSError, ValueError, subprocess.SubprocessError) as error:
                failures.append(f"{mode}: {error}")
                print(failures[-1], flush=True)
            finally:
                if (output / "smoke.txt").exists():
                    print((output / "smoke.txt").read_text(encoding="utf-8"), flush=True)
                for log in (data / "logs").glob("startup-*.log"):
                    shutil.copy2(log, output)
            (results_dir / "results.json").write_text(json.dumps(results, indent=2) + "\n", encoding="utf-8")
    if failures:
        raise SystemExit("\n".join(failures))


if __name__ == "__main__":
    main()
