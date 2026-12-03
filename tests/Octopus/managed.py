"""Prepare the optional native-Skia-free desktop fixture at the pinned Octopus and Arc revisions."""
import hashlib
import json
import os
import shutil
import subprocess
import urllib.request
from pathlib import Path
from PIL import Image

FIXTURE = Path(__file__).resolve().parent
ARC_REVISION = "1b6c751a905f7f3ddd7e9782d4303f8850300587"
# Git blob IDs from the Arc commit recorded in Octopus's Mermaid NuGet package.
ARC_FILES = {
    "LICENSE": "1298538dc2cf69db44c25ea85485f6a83c724f5c",
    "CssColorResolver.cs": "cf9d97cfb52b87b41fcc969853cdff45887d7842",
    "MermaidDiagramRenderer.cs": "adfd221cf2f8aab1020a79ebfc1aad0523d46a3d",
    "MermaidPalette.cs": "4e78c0c588d66fa2e58ae97aab553916e12d3134",
    "MermaidPlugin.cs": "da17d5576b1266d307a6754e95c5a6e4cd6f7800",
    "MermaidTheme.cs": "a8ac37bc614f56abb5c70f8655aafa3ca2d16ee4",
    "MermaidThemer.cs": "65c86e97a7423a38ddc1c9a0c8b889aac0c19145",
}


def prepare(source):
    app = source / "src/Octopus.App"
    folder = app / "ManagedMermaid"
    patch = str(FIXTURE / "managed.patch")
    applied = subprocess.run(["git", "apply", "--reverse", "--check", patch], cwd=source,
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    if applied.returncode:
        folder.mkdir(exist_ok=True)
        for name, digest in ARC_FILES.items():
            path = name if name == "LICENSE" else "src/TKCode.Arc.StreamMark.Mermaid/" + name
            local = os.getenv("OCTOPUS_ARC_SOURCE")
            if local:
                data = (Path(local) / path).read_bytes()
            else:
                url = f"https://raw.githubusercontent.com/AIDotNet/TKCode.Arc/{ARC_REVISION}/{path}"
                with urllib.request.urlopen(url, timeout=60) as response:
                    data = response.read()
            if hashlib.sha1(b"blob " + str(len(data)).encode() + b"\0" + data).hexdigest() != digest:
                raise ValueError("Unexpected pinned Arc source: " + path)
            (folder / name).write_bytes(data)
        subprocess.run(["git", "apply", "--check", patch], cwd=source, check=True)
        subprocess.run(["git", "apply", patch], cwd=source, check=True)
    shutil.copyfile(FIXTURE / "ManagedMediaSmoke.cs", app / "ManagedMediaSmoke.cs")


def verify_graph(assets, output):
    graph = json.loads(assets.read_text(encoding="utf-8-sig"))["libraries"]
    forbidden = {"Avalonia.Skia", "Svg.Skia", "Svg.Animation", "SimdSkia.Avalonia.SkiaSharpInterop",
                 "TKCode.Arc.StreamMark.Mermaid", "SkiaSharp"}
    ids = {identity.split("/")[0] for identity in graph}
    unexpected = sorted(i for i in ids if i in forbidden or i.startswith("SkiaSharp."))
    if unexpected:
        raise ValueError(f"Unexpected native dependency chain: {unexpected}")
    required = {"SimdSkia.Avalonia.ManagedCanvas", "SimdSkia.Avalonia.Svg", "SimdSkia.Compatibility", "Mermaider"}
    if required - ids:
        raise ValueError(f"Missing managed dependencies: {sorted(required - ids)}")
    files = [p for p in output.rglob("*") if p.is_file() and
             ("libskiasharp" in p.name.lower() or "libskottie" in p.name.lower() or p.name.lower() == "skiasharp.dll")]
    if files:
        raise ValueError(f"Unexpected native output: {files}")


def verify_diagram(output):
    with Image.open(output / "svg.png") as source:
        label = source.convert("RGBA").crop((18,142,150,198))
        if sum(a > 160 and max(r,g,b) < 70 for r,g,b,a in label.getdata()) < 40:
            raise ValueError("Missing text in the file preview SVG")
    # Octopus's light Mermaid theme paints two lavender nodes. Count text inside
    # each node, excluding its border and the arrow connecting the nodes.
    with Image.open(output / "mermaid.png") as source:
        im = source.convert("RGB")
    def lavender(x, y):
        r, g, b = im.getpixel((x,y))
        return b > 210 and b - r > 8 and b - g > 8
    best = None
    for y in range(im.height // 5, im.height * 2 // 3):
        spans = []
        left = None
        for x in range(im.width):
            if lavender(x,y):
                if left is None: left = x
            elif left is not None:
                if x-left >= 35: spans.append((left,x))
                left = None
        if len(spans) == 2 and (best is None or sum(b-a for a,b in spans) > best[0]):
            best = (sum(b-a for a,b in spans),y,spans)
    if best is None:
        raise ValueError("Missing Mermaid nodes in the Markdown window")
    counts = []
    for left,right in best[2]:
        x = left + 8
        ys = [y for y in range(max(0,best[1]-50),min(im.height,best[1]+50)) if lavender(x,y)]
        count = sum(max(im.getpixel((px,y))) < 145 for y in range(min(ys)+4,max(ys)-3)
                    for px in range(left+5,right-5))
        if count < 14: raise ValueError(f"Missing Mermaid label inside node {left}..{right} ({count} dark pixels)")
        counts.append(count)
    return counts
