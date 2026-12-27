#!/usr/bin/env python3
"""Build FluxBrake fnOS .fpk package using official fnpack 1.2.3.

Reuses cached fnpack and static linux64 ffmpeg/ffprobe from D:\\Official\\fnos_Dev\\.tools
when available, otherwise downloads official binaries into fnos/.tools/.
"""
from __future__ import annotations

import hashlib
import io
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import tarfile
import time
import urllib.request
import uuid
from pathlib import Path

ROOT = Path(__file__).resolve().parent
REPO_ROOT = ROOT.parent
DEV_TOOLS_FALLBACK = Path(r"D:\Official\fnos_Dev\.tools")
FFMPEG_URL = "https://johnvansickle.com/ffmpeg/releases/ffmpeg-release-amd64-static.tar.xz"
VERSION = next(
    line.split("=", 1)[1].strip()
    for line in (ROOT / "fpk" / "manifest").read_text(encoding="utf-8").splitlines()
    if line.startswith("version=")
)


def normalize_package(package: Path) -> None:
    """Fix Windows tar executable bits and recalculate app.tgz MD5 in manifest."""
    with tarfile.open(package, "r:gz") as archive:
        members = [(m, archive.extractfile(m).read() if m.isfile() else None) for m in archive.getmembers()]
    app = next(data for member, data in members if member.name == "app.tgz")
    assert app is not None
    output = io.BytesIO()
    with tarfile.open(fileobj=io.BytesIO(app), mode="r:gz") as src, tarfile.open(
        fileobj=output, mode="w:gz", format=tarfile.PAX_FORMAT
    ) as dst:
        for member in src.getmembers():
            member.mode = 0o755 if member.isdir() or member.name.lstrip("./").startswith("bin/") else 0o644
            data = src.extractfile(member).read() if member.isfile() else None
            if member.isfile() and data is not None:
                # Normalize line endings on python/text scripts only
                if member.name.endswith((".py", ".sh")):
                    data = data.replace(b"\r\n", b"\n")
                    member.size = len(data)
            dst.addfile(member, io.BytesIO(data) if data is not None else None)
    app_bytes = output.getvalue()
    app_md5 = hashlib.md5(app_bytes, usedforsecurity=False).hexdigest()
    temp = package.with_suffix(".normalized.fpk")
    with tarfile.open(temp, "w:gz", format=tarfile.PAX_FORMAT) as dst:
        for member, data in members:
            is_cmd = member.name.startswith("cmd/")
            member.mode = 0o755 if member.isdir() or is_cmd else 0o644
            if member.name == "app.tgz":
                data = app_bytes
            elif member.name == "manifest" and data is not None:
                text = data.decode("utf-8").replace("\r\n", "\n")
                text = re.sub(r"(?m)^(checksum\s*=\s*)[a-f0-9]{32}", lambda m: m[1] + app_md5, text)
                data = text.encode("utf-8")
            elif is_cmd and data is not None:
                data = data.replace(b"\r\n", b"\n")
            if data is not None:
                member.size = len(data)
            dst.addfile(member, io.BytesIO(data) if data is not None else None)
    for attempt in range(5):
        try:
            package.unlink(missing_ok=True)
            os.replace(temp, package)
            break
        except PermissionError:
            if attempt == 4:
                raise
            time.sleep(1)


def find_fnpack() -> Path:
    local_bin = ROOT / ".tools" / ("fnpack.exe" if os.name == "nt" else "fnpack")
    if local_bin.is_file():
        return local_bin
    fb = DEV_TOOLS_FALLBACK / ("fnpack.exe" if os.name == "nt" else "fnpack")
    if fb.is_file():
        return fb
    system = {"Windows": "windows", "Linux": "linux", "Darwin": "darwin"}[platform.system()]
    arch = {"amd64": "amd64", "x86_64": "amd64", "arm64": "arm64", "aarch64": "arm64"}[platform.machine().lower()]
    local_bin.parent.mkdir(parents=True, exist_ok=True)
    urllib.request.urlretrieve(f"https://static2.fnnas.com/fnpack/fnpack-1.2.3-{system}-{arch}", local_bin)
    local_bin.chmod(0o755)
    return local_bin


def find_ffmpeg_pair() -> tuple[Path, Path]:
    for base in (ROOT / ".tools" / "ffmpeg-linux64", DEV_TOOLS_FALLBACK / "ffmpeg-linux64"):
        ff, fp = base / "ffmpeg", base / "ffprobe"
        if ff.is_file() and fp.is_file():
            return ff, fp
    cache = ROOT / ".tools" / "ffmpeg-linux64"
    cache.mkdir(parents=True, exist_ok=True)
    arc = ROOT / ".tools" / "ffmpeg-release-amd64-static.tar.xz"
    if not arc.is_file():
        urllib.request.urlretrieve(FFMPEG_URL, arc)
    with tarfile.open(arc, "r:xz") as tf:
        for member in tf.getmembers():
            name = member.name.split("/")[-1]
            if name in ("ffmpeg", "ffprobe") and member.isfile():
                member.name = name
                tf.extract(member, cache)
                (cache / name).chmod(0o755)
    return cache / "ffmpeg", cache / "ffprobe"


def generate_icons(fpk_stage: Path) -> None:
    logo = REPO_ROOT / "assets" / "logo.png"
    ui_imgs = fpk_stage / "app" / "ui" / "images"
    ui_imgs.mkdir(parents=True, exist_ok=True)
    try:
        from PIL import Image  # type: ignore

        with Image.open(logo) as im:
            im = im.convert("RGBA")
            i64 = im.resize((64, 64), Image.Resampling.LANCZOS)
            i256 = im.resize((256, 256), Image.Resampling.LANCZOS)
            i64.save(fpk_stage / "ICON.PNG")
            i256.save(fpk_stage / "ICON_256.PNG")
            i64.save(ui_imgs / "icon_64.png")
            i256.save(ui_imgs / "icon_256.png")
            return
    except Exception:
        pass
    logo128 = REPO_ROOT / "assets" / "logo-128.png"
    shutil.copy2(logo128, fpk_stage / "ICON.PNG")
    shutil.copy2(logo, fpk_stage / "ICON_256.PNG")
    shutil.copy2(logo128, ui_imgs / "icon_64.png")
    shutil.copy2(logo, ui_imgs / "icon_256.png")


def build() -> dict[str, str]:
    fnpack = find_fnpack()
    ff, fp = find_ffmpeg_pair()
    dist_dir = REPO_ROOT / "dist"
    dist_dir.mkdir(parents=True, exist_ok=True)
    stage_parent = Path(os.environ.get("TEMP") or str(ROOT / "dist")) / f"fluxbrake-fpk-{uuid.uuid4().hex[:8]}"
    stage = stage_parent / "pkg"
    stage_out = stage_parent / "out"
    stage_out.mkdir(parents=True, exist_ok=True)
    try:
        shutil.copytree(ROOT / "fpk", stage)
        shutil.copy2(ROOT / "app" / "fluxbrake_fnos.py", stage / "app" / "fluxbrake_fnos.py")
        shutil.copytree(ROOT / "app" / "static", stage / "app" / "static")
        shutil.copy2(ROOT / "fpk" / "manifest", stage / "app" / "manifest")
        bin_dir = stage / "app" / "bin"
        bin_dir.mkdir(parents=True, exist_ok=True)
        shutil.copy2(ff, bin_dir / "ffmpeg")
        shutil.copy2(fp, bin_dir / "ffprobe")
        generate_icons(stage)
        for p in (stage / "cmd").iterdir():
            p.chmod(0o755)
        (bin_dir / "ffmpeg").chmod(0o755)
        (bin_dir / "ffprobe").chmod(0o755)
        res = subprocess.run(
            [str(fnpack), "build", "--directory", str(stage)],
            cwd=stage_out,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
        if res.returncode != 0:
            raise RuntimeError(f"fnpack failed:\n{res.stdout}\n{res.stderr}")
        built = next((p for p in list(stage_out.glob("*.fpk")) + list(stage.glob("*.fpk")) if p.name == "fluxbrake.fpk"), None)
        if built is None:
            raise RuntimeError(f"fnpack did not emit fluxbrake.fpk: {res.stdout}")
        normalize_package(built)
        final_fpk = dist_dir / f"FluxBrake-{VERSION}-fnos-x86.fpk"
        shutil.copy2(built, final_fpk)
        sha = hashlib.sha256(final_fpk.read_bytes()).hexdigest()
        return {"fpk": str(final_fpk), "sha256": sha, "size": str(final_fpk.stat().st_size)}
    finally:
        shutil.rmtree(stage_parent, ignore_errors=True)


if __name__ == "__main__":
    info = build()
    print(json.dumps(info, ensure_ascii=False, indent=2))
