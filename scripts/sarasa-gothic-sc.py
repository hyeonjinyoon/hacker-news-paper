#!/usr/bin/env python3
"""중국어판 웹폰트(Sarasa Gothic SC)를 만든다: wwwroot/fonts/sarasa-gothic-sc/에 글자 범위별 woff2 조각과 @font-face CSS.

  python3 -m venv /tmp/venv && /tmp/venv/bin/pip install fonttools brotli
  /tmp/venv/bin/python scripts/sarasa-gothic-sc.py

7z 압축은 macOS의 tar(bsdtar)로 푼다.
"""
import argparse
import hashlib
import re
import shutil
import subprocess
import tempfile
import urllib.request
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

from fontTools import subset
from fontTools.ttLib import TTFont

VERSION = "1.0.44"
WEIGHTS = {"Regular": "400", "SemiBold": "500 600", "Bold": "700"}
FAMILY = "Sarasa Gothic SC"
OUT = Path(__file__).resolve().parent.parent / "src/HnPaper.Web/wwwroot/fonts/sarasa-gothic-sc"
GOOGLE_CSS = "https://fonts.googleapis.com/css2?family=Noto+Sans+SC&display=swap"
# Google Fonts는 woff2를 받는 브라우저에게만 unicode-range로 나눈 CSS를 준다.
CHROME_UA = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"


def fetch(url: str, ua: str | None = None) -> bytes:
    req = urllib.request.Request(url, headers={"User-Agent": ua} if ua else {})
    with urllib.request.urlopen(req) as r:
        return r.read()


def google_ranges() -> list[set[int]]:
    css = fetch(GOOGLE_CSS, CHROME_UA).decode()
    blocks = []
    for m in re.finditer(r"unicode-range:\s*([^;]+);", css):
        cps = set()
        for part in m.group(1).split(","):
            a, _, b = part.strip()[2:].partition("-")
            cps.update(range(int(a, 16), int(b or a, 16) + 1))
        blocks.append(cps)
    if len(blocks) < 50:
        raise SystemExit(f"Google Fonts CSS에서 범위를 {len(blocks)}개밖에 못 찾았다. CHROME_UA가 낡았는지 본다.")
    return blocks


def unicode_range(cps: set[int]) -> str:
    runs, start, prev = [], None, None
    for cp in sorted(cps):
        if start is None:
            start = prev = cp
        elif cp == prev + 1:
            prev = cp
        else:
            runs.append((start, prev))
            start = prev = cp
    runs.append((start, prev))
    return ",".join(f"U+{a:x}" if a == b else f"U+{a:x}-{b:x}" for a, b in runs)


def make_slice(job: tuple[Path, list[int], Path]) -> None:
    src, cps, out = job
    font = TTFont(src, lazy=True, recalcTimestamp=False)
    opts = subset.Options()
    opts.flavor = "woff2"
    opts.hinting = False
    opts.drop_tables += ["vhea", "vmtx", "VORG"]
    s = subset.Subsetter(opts)
    s.populate(unicodes=cps)
    s.subset(font)
    font.flavor = "woff2"
    font.save(out)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--version", default=VERSION)
    args = ap.parse_args()

    blocks = google_ranges()
    with tempfile.TemporaryDirectory() as tmp:
        tmp = Path(tmp)
        archive = tmp / "sc.7z"
        url = f"https://github.com/be5invis/Sarasa-Gothic/releases/download/v{args.version}/SarasaGothicSC-TTF-Unhinted-{args.version}.7z"
        print("받는 중:", url)
        archive.write_bytes(fetch(url))
        subprocess.run(["tar", "-xf", str(archive), "-C", str(tmp)], check=True)

        if OUT.exists():
            shutil.rmtree(OUT)
        OUT.mkdir(parents=True)
        (OUT / "LICENSE.txt").write_bytes(fetch(f"https://raw.githubusercontent.com/be5invis/Sarasa-Gothic/v{args.version}/LICENSE"))

        fonts = {style: tmp / f"SarasaGothicSC-{style}.ttf" for style in WEIGHTS}
        cmaps = {w: set(TTFont(src, lazy=True).getBestCmap()) for w, src in fonts.items()}
        jobs, faces = [], []
        for i, block in enumerate(blocks):
            for style, src in fonts.items():
                cps = block & cmaps[style]
                if not cps:
                    continue
                out = OUT / f"{style.lower()}-{i}.woff2"
                jobs.append((src, sorted(cps), out))
                faces.append((WEIGHTS[style], out, cps))
        with ProcessPoolExecutor() as pool:
            list(pool.map(make_slice, jobs, chunksize=4))

    css = [f"/* Sarasa Gothic SC {args.version} (SIL OFL 1.1, LICENSE.txt). scripts/sarasa-gothic-sc.py가 만든다. 손으로 고치지 않는다. */"]
    for weight, out, cps in faces:
        v = hashlib.sha256(out.read_bytes()).hexdigest()[:10]
        css.append(
            f'@font-face{{font-family:"{FAMILY}";font-style:normal;font-weight:{weight};font-display:swap;'
            f'src:url({out.name}?v={v}) format("woff2");unicode-range:{unicode_range(cps)}}}'
        )
    (OUT / "sarasa-gothic-sc.css").write_text("\n".join(css) + "\n")
    total = sum(p.stat().st_size for p in OUT.glob("*.woff2"))
    print(f"조각 {len(faces)}개, {total / 1e6:.1f}MB -> {OUT}")


if __name__ == "__main__":
    main()
