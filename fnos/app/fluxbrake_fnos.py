#!/usr/bin/env python3
"""FluxBrake fnOS service: unified gateway Web UI + Worker API + Monitor API.

Zero third-party Python dependencies (Python 3.12 stdlib only).
Serves:
  1) AF_UNIX socket (--socket) for fnOS desktop iframe (/app/fluxbrake/*),
     enforcing X-Trim-Isadmin on non-static routes.
  2) TCP HTTP server (default 0.0.0.0:19821) implementing both:
     - FluxBrake Worker API (/api/v1/worker/*) for Windows multi-node dispatch
     - FluxBrake Monitor API (/api/v1/health,status,queue,logs,nodes,control/*)
       for Android APK and direct LAN monitoring.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import platform
import re
import secrets
import shutil
import signal
import socket
import socketserver
import subprocess
import sys
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from urllib.parse import parse_qs, unquote, urlparse

APP_VERSION = "1.0.6"
GATEWAY_PREFIX = "/app/fluxbrake"
DEFAULT_API_PORT = 19821
VIDEO_EXTS = {
    ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".flv", ".ts", ".m2ts", ".mts",
    ".webm", ".m4v", ".mpg", ".mpeg", ".rmvb", ".rm", ".3gp", ".vob", ".ogv", ".asf",
}
_TIME_RE = re.compile(r"time=(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)")
_FPS_RE = re.compile(r"fps=\s*([\d.]+)")
_SPEED_RE = re.compile(r"speed=\s*([\d.]+x)")
_CSRF_TOKEN = secrets.token_hex(24)


def parse_env_roots() -> list[str]:
    raw = os.environ.get("TRIM_DATA_ACCESSIBLE_PATHS", "").strip()
    if not raw:
        return []
    roots = []
    for part in raw.split(":"):
        p = part.strip()
        if p and os.path.isdir(p):
            roots.append(os.path.realpath(p))
    return sorted(set(roots))


def default_config() -> dict[str, Any]:
    return {
        "apiPort": DEFAULT_API_PORT,
        "apiToken": "",
        "videoEncoder": "auto",
        "quality": 26,
        "preset": "quality",
        "maxWidth": 1280,
        "maxHeight": 720,
        "allowUpscale": False,
        "copyAac": True,
        "audioBitrateKbps": 160,
        "stereo": True,
        "fastStart": True,
        "minFreeDiskGb": 2.0,
        "enableDiskGuard": True,
        "deleteSourceAfterSuccess": False,
        "outputDir": "",
        "accessibleRoots": [],
    }


def load_config(path: Path) -> dict[str, Any]:
    cfg = default_config()
    if path.is_file():
        try:
            loaded = json.loads(path.read_text(encoding="utf-8"))
            if isinstance(loaded, dict):
                cfg.update(loaded)
        except Exception:
            pass
    wiz_port = os.environ.get("wizard_port", "").strip()
    if wiz_port.isdigit():
        p = int(wiz_port)
        if 1024 <= p <= 65535:
            cfg["apiPort"] = p
    wiz_tok = os.environ.get("wizard_token")
    if wiz_tok is not None and wiz_tok != "":
        cfg["apiToken"] = wiz_tok.strip()
    env_roots = parse_env_roots()
    if env_roots:
        cfg["accessibleRoots"] = env_roots
    return cfg


def save_config(path: Path, cfg: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(tmp, path)


def find_ffmpeg_candidates(app_dir: Path) -> tuple[str | None, str | None]:
    """Return (vaapi_ffmpeg, sw_ffmpeg) paths."""
    bundled = app_dir / "bin" / "ffmpeg"
    sys_ff = shutil.which("ffmpeg")
    candidates: list[str] = []
    for p in ("/usr/bin/ffmpeg", "/usr/local/bin/ffmpeg", sys_ff or "", str(bundled)):
        if p and os.path.isfile(p) and os.access(p, os.X_OK) and p not in candidates:
            candidates.append(p)
    vaapi_ff = None
    sw_ff = str(bundled) if bundled.is_file() and os.access(bundled, os.X_OK) else (candidates[0] if candidates else None)
    if os.path.exists("/dev/dri/renderD128") and os.access("/dev/dri/renderD128", os.R_OK):
        for c in candidates:
            try:
                out = subprocess.check_output([c, "-hide_banner", "-encoders"], stderr=subprocess.STDOUT, text=True, timeout=5)
                if "hevc_vaapi" in out:
                    vaapi_ff = c
                    break
            except Exception:
                continue
    return vaapi_ff, sw_ff


def find_ffprobe(app_dir: Path) -> str | None:
    bundled = app_dir / "bin" / "ffprobe"
    if bundled.is_file() and os.access(bundled, os.X_OK):
        return str(bundled)
    return shutil.which("ffprobe")


def probe_duration(ffprobe_bin: str | None, video_path: Path) -> float:
    if not ffprobe_bin or not video_path.is_file():
        return 0.0
    try:
        out = subprocess.check_output(
            [
                ffprobe_bin, "-v", "error",
                "-show_entries", "format=duration",
                "-of", "default=noprint_wrappers=1:nokey=1",
                str(video_path),
            ],
            stderr=subprocess.DEVNULL,
            text=True,
            timeout=15,
        ).strip()
        return max(0.0, float(out)) if out else 0.0
    except Exception:
        return 0.0


def disk_free_info(probe_path: Path) -> tuple[float, str]:
    target = probe_path if probe_path.exists() else probe_path.parent
    while target and not target.exists():
        parent = target.parent
        if parent == target:
            break
        target = parent
    try:
        usage = shutil.disk_usage(str(target))
        return usage.free / (1024 ** 3), str(target)
    except Exception:
        return 0.0, str(target)


def format_bytes(num: int) -> str:
    if num <= 0:
        return "0 B"
    units = ["B", "KB", "MB", "GB", "TB"]
    v = float(num)
    i = 0
    while v >= 1024 and i < len(units) - 1:
        v /= 1024.0
        i += 1
    return f"{v:.1f} {units[i]}" if i > 0 else f"{int(v)} B"


def _is_path_allowed(candidate: Path, allowed_roots: list[str]) -> bool:
    if not allowed_roots:
        return False
    rp = os.path.realpath(str(candidate))
    for root in allowed_roots:
        rr = os.path.realpath(root)
        if rp == rr or rp.startswith(rr.rstrip(os.sep) + os.sep):
            return True
    return False


def build_ffmpeg_command(
    ffmpeg_bin: str,
    src_path: Path,
    out_path: Path,
    opts: dict[str, Any],
    use_vaapi: bool,
) -> list[str]:
    vcodec_req = str(opts.get("encoder") or "auto").lower()
    want_h264 = str(opts.get("videoCodec") or "hevc").lower() == "h264" or vcodec_req == "libx264"
    quality = int(opts.get("quality") or 26)
    quality = max(0, min(51, quality))
    preset = str(opts.get("preset") or "quality").lower()
    max_w = int(opts.get("maxWidth") or 0)
    max_h = int(opts.get("maxHeight") or 0)
    allow_upscale = bool(opts.get("allowUpscale", False))
    audio_bps = int(opts.get("audioBitrateKbps") or 160)
    stereo = bool(opts.get("stereo", True))
    fast_start = bool(opts.get("fastStart", True)) and out_path.suffix.lower() == ".mp4"

    cmd = [ffmpeg_bin, "-y", "-hide_banner"]
    if use_vaapi:
        cmd += ["-vaapi_device", "/dev/dri/renderD128"]
    cmd += ["-fflags", "+discardcorrupt+genpts", "-err_detect", "ignore_err", "-i", str(src_path), "-max_error_rate", "1.0"]

    if use_vaapi:
        if max_w > 0 and max_h > 0:
            if allow_upscale:
                scale = f"scale=w={max_w}:h={max_h}:force_original_aspect_ratio=decrease:force_divisible_by=2"
            else:
                scale = f"scale=w='min(iw,{max_w})':h='min(ih,{max_h})':force_original_aspect_ratio=decrease:force_divisible_by=2"
            cmd += ["-vf", f"{scale},format=nv12,hwupload"]
        else:
            cmd += ["-vf", "format=nv12,hwupload"]
        cmd += ["-c:v", "h264_vaapi" if want_h264 else "hevc_vaapi", "-qp", str(quality)]
    else:
        if max_w > 0 and max_h > 0:
            if allow_upscale:
                scale = f"scale=w={max_w}:h={max_h}:force_original_aspect_ratio=decrease:force_divisible_by=2"
            else:
                scale = f"scale=w='min(iw,{max_w})':h='min(ih,{max_h})':force_original_aspect_ratio=decrease:force_divisible_by=2"
            cmd += ["-vf", scale]
        x_codec = "libx264" if want_h264 else "libx265"
        x_preset = "veryfast" if preset == "speed" else "medium"
        cmd += ["-c:v", x_codec, "-crf", str(quality), "-preset", x_preset]
        if not want_h264 and out_path.suffix.lower() == ".mp4":
            cmd += ["-tag:v", "hvc1"]

    cmd += ["-map", "0:v:0", "-map", "0:a?", "-c:a", "aac", "-b:a", f"{audio_bps}k"]
    if stereo:
        cmd += ["-ac", "2"]
    if fast_start:
        cmd += ["-movflags", "+faststart"]
    cmd.append(str(out_path))
    return cmd


class FluxBrakeState:
    def __init__(self, app_dir: Path, cfg_path: Path, work_dir: Path) -> None:
        self.app_dir = app_dir
        self.cfg_path = cfg_path
        self.work_dir = work_dir
        self.work_dir.mkdir(parents=True, exist_ok=True)
        self.cfg = load_config(cfg_path)
        self.vaapi_ff, self.sw_ff = find_ffmpeg_candidates(app_dir)
        self.ffprobe = find_ffprobe(app_dir)
        self.lock = threading.RLock()
        self.worker_jobs: dict[str, dict[str, Any]] = {}
        self.queue: list[dict[str, Any]] = []
        self.queue_order = 0
        self.logs: list[str] = []
        self.is_encoding = False
        self.is_paused = False
        self.stop_event = threading.Event()
        self.pause_event = threading.Event()
        self.pause_event.set()
        self.active_proc: subprocess.Popen[str] | None = None
        self.status_text = "就绪"
        self.queue_thread: threading.Thread | None = None

    def add_log(self, line: str) -> None:
        with self.lock:
            self.logs.append(f"[{time.strftime('%H:%M:%S')}] {line}")
            if len(self.logs) > 250:
                self.logs = self.logs[-250:]

    def encoder_label(self) -> str:
        req = str(self.cfg.get("videoEncoder") or "auto")
        if req == "auto":
            return "hevc_vaapi (VAAPI)" if self.vaapi_ff else "libx265"
        if req == "vaapi_hevc":
            return "hevc_vaapi" if self.vaapi_ff else "libx265 (VAAPI fallback)"
        return req

    def worker_info(self) -> dict[str, Any]:
        free_gb, root = disk_free_info(self.work_dir)
        return {
            "ok": True,
            "app": "FluxBrake",
            "platform": "fnos",
            "version": APP_VERSION,
            "hostName": socket.gethostname(),
            "cpu": platform.machine(),
            "cores": os.cpu_count() or 1,
            "encoder": self.encoder_label(),
            "vaapiAvailable": bool(self.vaapi_ff),
            "ffmpegAvailable": bool(self.sw_ff or self.vaapi_ff),
            "diskFreeGb": round(free_gb, 2),
            "diskRoot": root,
            "activeWorkerJobs": sum(1 for j in self.worker_jobs.values() if j["state"] in ("queued", "running", "paused")),
        }

    def total_size_summary(self) -> tuple[int, int, int, float, bool]:
        total_in = 0
        total_out = 0
        for item in self.queue:
            if item["state"] == "Completed" and item["inputBytes"] > 0 and item["outputBytes"] > 0:
                total_in += item["inputBytes"]
                total_out += item["outputBytes"]
        if total_in <= 0:
            return 0, 0, 0, 0.0, True
        saved = total_in - total_out
        delta_pct = ((total_out / total_in) - 1.0) * 100.0
        return total_in, total_out, saved, delta_pct, total_out <= total_in

    def monitor_snapshot(self) -> dict[str, Any]:
        with self.lock:
            total = len(self.queue)
            ok = sum(1 for i in self.queue if i["state"] == "Completed")
            skipped = sum(1 for i in self.queue if i["state"] == "Skipped")
            failed = sum(1 for i in self.queue if i["state"] == "Failed")
            finished = ok + skipped + failed
            pct = (finished / total * 100.0) if total > 0 else 0.0
            total_in, total_out, saved, delta_pct, is_smaller = self.total_size_summary()
            out_probe = Path(self.cfg.get("outputDir") or str(self.work_dir))
            free_gb, root = disk_free_info(out_probe)
            return {
                "isEncoding": self.is_encoding,
                "isPaused": self.is_paused,
                "executionMode": "fnos_local",
                "overallPercent": round(pct, 1),
                "finished": finished,
                "total": total,
                "ok": ok,
                "skipped": skipped,
                "failed": failed,
                "statusText": self.status_text,
                "totalInputBytes": total_in,
                "totalOutputBytes": total_out,
                "savedBytes": saved,
                "sizeDeltaPercent": round(delta_pct, 1),
                "sizeIsSmaller": is_smaller,
                "diskFreeGb": round(free_gb, 2),
                "diskRoot": root,
                "diskThresholdGb": float(self.cfg.get("minFreeDiskGb") or 2.0),
                "diskGuardEnabled": bool(self.cfg.get("enableDiskGuard", True)),
                "gpuBanner": f"fnOS · {self.encoder_label()}",
                "activeNodes": [socket.gethostname()],
                "nodes": [
                    {
                        "id": "fnos_local",
                        "name": socket.gethostname(),
                        "enabled": True,
                        "nodeType": "fnos_native",
                        "host": "127.0.0.1",
                        "port": int(self.cfg.get("apiPort") or DEFAULT_API_PORT),
                        "concurrency": 1,
                    }
                ],
            }

    def sorted_queue_dto(self) -> list[dict[str, Any]]:
        def bucket(st: str) -> int:
            if st == "Failed":
                return 0
            if st in ("EncodingHw", "EncodingSw", "EncodingMac", "Probing", "Paused"):
                return 1
            return 2

        with self.lock:
            items = sorted(self.queue, key=lambda x: (bucket(x["state"]), x["order"]))
            return [
                {
                    "id": i["id"],
                    "fileName": i["fileName"],
                    "state": i["state"],
                    "status": i["status"],
                    "progress": round(i["progress"], 1),
                    "speedInfo": i["speedInfo"],
                    "inputBytes": i["inputBytes"],
                    "outputBytes": i["outputBytes"],
                    "sizeDeltaBadge": i["sizeDeltaBadge"],
                    "assignedNode": i["assignedNode"],
                    "isSelected": i["isSelected"],
                    "errorMessage": i["errorMessage"],
                }
                for i in items
            ]

    def _run_ffmpeg_job(
        self,
        src_path: Path,
        out_path: Path,
        opts: dict[str, Any],
        on_progress: Any,
        set_proc: Any,
        is_canceled: Any,
    ) -> tuple[bool, str]:
        if not self.vaapi_ff and not self.sw_ff:
            return False, "ffmpeg not found on fnOS host"
        dur = probe_duration(self.ffprobe, src_path)
        req_enc = str(opts.get("encoder") or "auto").lower()
        try_vaapi = bool(self.vaapi_ff) and req_enc in ("auto", "vaapi_hevc")
        attempts: list[tuple[str, bool]] = []
        if try_vaapi and self.vaapi_ff:
            attempts.append((self.vaapi_ff, True))
        if self.sw_ff:
            attempts.append((self.sw_ff, False))

        last_err = ""
        for idx, (ff_bin, use_vaapi) in enumerate(attempts):
            if is_canceled():
                return False, "Canceled"
            cmd = build_ffmpeg_command(ff_bin, src_path, out_path, opts, use_vaapi)
            label = "VAAPI" if use_vaapi else "libx265"
            self.add_log(f"[{label}] {src_path.name} -> {out_path.name}")
            try:
                kwargs: dict[str, Any] = {
                    "stdout": subprocess.PIPE,
                    "stderr": subprocess.STDOUT,
                    "text": True,
                    "encoding": "utf-8",
                    "errors": "replace",
                    "bufsize": 1,
                }
                if os.name != "nt":
                    kwargs["start_new_session"] = True
                proc = subprocess.Popen(cmd, **kwargs)
                set_proc(proc)
                if proc.stdout:
                    for raw_line in proc.stdout:
                        if is_canceled():
                            self._signal_proc(proc, "TERM")
                            break
                        line = raw_line.strip()
                        if not line:
                            continue
                        pct = None
                        tm = _TIME_RE.search(line)
                        if tm and dur > 0:
                            cur = int(tm.group(1)) * 3600 + int(tm.group(2)) * 60 + float(tm.group(3))
                            pct = max(0.0, min(99.5, cur / dur * 100.0))
                        parts = []
                        fm = _FPS_RE.search(line)
                        sm = _SPEED_RE.search(line)
                        if fm:
                            parts.append(f"{fm.group(1)} fps")
                        if sm:
                            parts.append(sm.group(1))
                        if pct is not None or parts:
                            on_progress(pct, " · ".join(parts) if parts else None)
                        if any(k in line.lower() for k in ("error", "failed", "invalid", "cannot")):
                            last_err = line[:180]
                rc = proc.wait()
                set_proc(None)
                if is_canceled():
                    out_path.unlink(missing_ok=True)
                    return False, "Canceled"
                if rc == 0 and out_path.is_file() and out_path.stat().st_size > 0:
                    on_progress(100.0, f"{label} 完成")
                    return True, ""
                out_path.unlink(missing_ok=True)
                if idx == 0 and len(attempts) > 1:
                    self.add_log(f"[Fallback] {label} failed (rc={rc}), retrying software encode...")
            except Exception as ex:
                set_proc(None)
                last_err = str(ex)
                out_path.unlink(missing_ok=True)
        return False, last_err or "ffmpeg encode failed"

    @staticmethod
    def _signal_proc(proc: subprocess.Popen[str] | None, sig_name: str) -> None:
        if not proc or proc.poll() is not None:
            return
        try:
            if os.name != "nt":
                sig = getattr(signal, f"SIG{sig_name}", signal.SIGTERM)
                os.killpg(proc.pid, sig)
            else:
                if sig_name in ("TERM", "KILL"):
                    proc.terminate()
        except Exception:
            pass

    # --- Worker Job API ---
    def create_worker_job(self, src_path: Path, out_path: Path, opts: dict[str, Any], cleanup_src: bool) -> dict[str, Any]:
        job_id = uuid.uuid4().hex[:12]
        job: dict[str, Any] = {
            "jobId": job_id,
            "state": "queued",
            "progress": 0.0,
            "speedInfo": "",
            "error": "",
            "sourcePath": str(src_path),
            "outputPath": str(out_path),
            "cleanupSrc": cleanup_src,
            "canceled": False,
            "paused": False,
            "proc": None,
            "workDir": str(self.work_dir / job_id),
        }
        with self.lock:
            self.worker_jobs[job_id] = job

        def run() -> None:
            with self.lock:
                if job["canceled"]:
                    job["state"] = "canceled"
                    return
                job["state"] = "running"

            if bool(self.cfg.get("enableDiskGuard", True)):
                free_gb, root = disk_free_info(out_path)
                min_gb = float(self.cfg.get("minFreeDiskGb") or 2.0)
                if free_gb > 0 and free_gb < min_gb:
                    with self.lock:
                        job["state"] = "failed"
                        job["error"] = f"Low disk space on {root}: {free_gb:.1f} GB < {min_gb:.1f} GB"
                    return

            out_path.parent.mkdir(parents=True, exist_ok=True)
            tmp_out = out_path.with_name(f"{out_path.stem}.fluxtmp.{job_id}{out_path.suffix}")

            def on_prog(pct: float | None, spd: str | None) -> None:
                with self.lock:
                    if pct is not None:
                        job["progress"] = pct
                    if spd is not None:
                        job["speedInfo"] = spd

            def set_proc(p: subprocess.Popen[str] | None) -> None:
                with self.lock:
                    job["proc"] = p

            ok, err = self._run_ffmpeg_job(
                src_path, tmp_out, opts, on_prog, set_proc, lambda: job["canceled"]
            )
            if ok:
                os.replace(tmp_out, out_path)
                with self.lock:
                    job["progress"] = 100.0
                    job["state"] = "completed"
                    job["outputBytes"] = out_path.stat().st_size
            else:
                tmp_out.unlink(missing_ok=True)
                with self.lock:
                    job["state"] = "canceled" if job["canceled"] else "failed"
                    job["error"] = err

        t = threading.Thread(target=run, daemon=True)
        t.start()
        return {"jobId": job_id, "state": job["state"]}

    def pause_worker_job(self, job_id: str, pause: bool) -> bool:
        with self.lock:
            job = self.worker_jobs.get(job_id)
            if not job:
                return False
            job["paused"] = pause
            proc = job.get("proc")
            if job["state"] in ("running", "paused"):
                job["state"] = "paused" if pause else "running"
        self._signal_proc(proc, "STOP" if pause else "CONT")
        return True

    def cancel_worker_job(self, job_id: str) -> bool:
        with self.lock:
            job = self.worker_jobs.get(job_id)
            if not job:
                return False
            job["canceled"] = True
            proc = job.get("proc")
        self._signal_proc(proc, "CONT")
        self._signal_proc(proc, "TERM")
        return True

    def delete_worker_job(self, job_id: str) -> bool:
        with self.lock:
            job = self.worker_jobs.pop(job_id, None)
        if not job:
            return False
        job["canceled"] = True
        self._signal_proc(job.get("proc"), "CONT")
        self._signal_proc(job.get("proc"), "TERM")
        if job.get("cleanupSrc"):
            shutil.rmtree(job["workDir"], ignore_errors=True)
        return True

    # --- Local NAS Queue API ---
    def scan_folder(self, folder: str) -> tuple[int, str]:
        roots = self.cfg.get("accessibleRoots") or []
        p = Path(folder)
        if not roots or not _is_path_allowed(p, roots) or not p.is_dir():
            return 0, "目录未在飞牛「系统设置→应用→访问权限」中授权或不存在"
        existing = {i["sourcePath"] for i in self.queue}
        added = 0
        for root, _, files in os.walk(p):
            for name in sorted(files):
                ext = Path(name).suffix.lower()
                if ext not in VIDEO_EXTS:
                    continue
                fp = os.path.join(root, name)
                if fp in existing:
                    continue
                existing.add(fp)
                with self.lock:
                    self.queue_order += 1
                    try:
                        sz = os.path.getsize(fp)
                    except OSError:
                        sz = 0
                    self.queue.append({
                        "id": uuid.uuid4().hex[:10],
                        "order": self.queue_order,
                        "sourcePath": fp,
                        "fileName": name,
                        "state": "Waiting",
                        "status": "等待中",
                        "progress": 0.0,
                        "speedInfo": "",
                        "inputBytes": sz,
                        "outputBytes": 0,
                        "sizeDeltaBadge": "",
                        "assignedNode": socket.gethostname(),
                        "isSelected": True,
                        "errorMessage": "",
                    })
                    added += 1
        self.add_log(f"扫描 {folder}：新增 {added} 个视频")
        return added, ""

    def control(self, action: str, item_id: str | None = None) -> bool:
        if action == "start":
            with self.lock:
                if self.is_encoding:
                    return True
                self.stop_event.clear()
                self.pause_event.set()
                self.is_paused = False
                self.is_encoding = True
                self.queue_thread = threading.Thread(target=self._run_local_queue, daemon=True)
                self.queue_thread.start()
            return True
        if action == "pause":
            with self.lock:
                self.is_paused = True
                self.pause_event.clear()
                proc = self.active_proc
                self.status_text = "已暂停"
            self._signal_proc(proc, "STOP")
            return True
        if action == "resume":
            with self.lock:
                self.is_paused = False
                self.pause_event.set()
                proc = self.active_proc
                self.status_text = "编码中"
            self._signal_proc(proc, "CONT")
            return True
        if action == "stop":
            with self.lock:
                self.stop_event.set()
                self.pause_event.set()
                self.is_paused = False
                proc = self.active_proc
            self._signal_proc(proc, "CONT")
            self._signal_proc(proc, "TERM")
            return True
        if action == "retry-failed":
            with self.lock:
                for i in self.queue:
                    if i["state"] in ("Failed", "Canceled"):
                        i["state"] = "Waiting"
                        i["status"] = "等待中"
                        i["progress"] = 0.0
                        i["errorMessage"] = ""
                        i["speedInfo"] = ""
            return True
        if action == "clear-done":
            with self.lock:
                self.queue = [i for i in self.queue if i["state"] not in ("Completed", "Skipped")]
            return True
        if action == "toggle-item" and item_id:
            with self.lock:
                for i in self.queue:
                    if i["id"] == item_id:
                        i["isSelected"] = not i["isSelected"]
                        return True
            return False
        if action == "remove-item" and item_id:
            with self.lock:
                for idx, i in enumerate(self.queue):
                    if i["id"] == item_id and i["state"] not in ("EncodingHw", "EncodingSw", "Paused"):
                        self.queue.pop(idx)
                        return True
            return False
        return False

    def _run_local_queue(self) -> None:
        try:
            out_cfg = str(self.cfg.get("outputDir") or "").strip()
            min_gb = float(self.cfg.get("minFreeDiskGb") or 2.0)
            guard_on = bool(self.cfg.get("enableDiskGuard", True))
            opts = dict(self.cfg)
            for item in list(self.queue):
                if self.stop_event.is_set():
                    break
                self.pause_event.wait()
                if self.stop_event.is_set():
                    break
                if not item["isSelected"] or item["state"] != "Waiting":
                    continue
                src = Path(item["sourcePath"])
                out_dir = Path(out_cfg) if out_cfg else src.parent / "FluxBrake_Out"
                if guard_on:
                    free_gb, root = disk_free_info(out_dir)
                    if free_gb > 0 and free_gb < min_gb:
                        msg = f"磁盘 {root} 仅剩 {free_gb:.1f} GB，低于安全阈值 {min_gb:.1f} GB，已停止"
                        self.status_text = msg
                        self.add_log(msg)
                        break
                out_dir.mkdir(parents=True, exist_ok=True)
                out_path = out_dir / f"{src.stem}.mp4"
                tmp_path = out_dir / f"{src.stem}.fluxtmp.{item['id']}.mp4"
                with self.lock:
                    item["state"] = "EncodingHw" if self.vaapi_ff else "EncodingSw"
                    item["status"] = "硬编中" if self.vaapi_ff else "软编中"
                    self.status_text = f"正在编码：{item['fileName']}"

                def on_p(pct: float | None, spd: str | None) -> None:
                    with self.lock:
                        if pct is not None:
                            item["progress"] = pct
                        if spd is not None:
                            item["speedInfo"] = spd

                def set_p(p: subprocess.Popen[str] | None) -> None:
                    with self.lock:
                        self.active_proc = p

                ok, err = self._run_ffmpeg_job(src, tmp_path, opts, on_p, set_p, self.stop_event.is_set)
                with self.lock:
                    if ok:
                        os.replace(tmp_path, out_path)
                        out_sz = out_path.stat().st_size
                        item["outputBytes"] = out_sz
                        item["progress"] = 100.0
                        item["state"] = "Completed"
                        item["status"] = "已完成"
                        if item["inputBytes"] > 0:
                            pct = (1.0 - out_sz / item["inputBytes"]) * 100.0
                            item["sizeDeltaBadge"] = f"-{pct:.0f}%" if pct >= 0 else f"+{abs(pct):.0f}%"
                        if bool(self.cfg.get("deleteSourceAfterSuccess", False)) and src.resolve() != out_path.resolve():
                            try:
                                src.unlink()
                            except OSError:
                                pass
                    else:
                        tmp_path.unlink(missing_ok=True)
                        item["state"] = "Canceled" if self.stop_event.is_set() else "Failed"
                        item["status"] = "已取消" if self.stop_event.is_set() else "失败"
                        item["errorMessage"] = err
        finally:
            with self.lock:
                self.active_proc = None
                self.is_encoding = False
                self.is_paused = False
                if self.status_text.startswith("正在编码"):
                    self.status_text = "全部完成" if not self.stop_event.is_set() else "已停止"


def parse_multipart_streaming(rfile: Any, content_type: str, content_length: int, out_file: Path) -> tuple[dict[str, Any], bool, str]:
    """Stream multipart/form-data without deprecated cgi module; saves 'file' directly to disk."""
    m = re.search(r'boundary=(?:"([^"]+)"|([^;\s]+))', content_type, re.IGNORECASE)
    if not m:
        return {}, False, "Missing multipart boundary"
    boundary = (m.group(1) or m.group(2)).encode("latin1")
    delim = b"--" + boundary
    opts: dict[str, Any] = {}
    got_file = False

    remaining = content_length
    buf = bytearray()
    chunk_size = 256 * 1024

    def fill() -> bool:
        nonlocal remaining
        if remaining <= 0:
            return False
        to_read = min(chunk_size, remaining)
        chunk = rfile.read(to_read)
        if not chunk:
            remaining = 0
            return False
        remaining -= len(chunk)
        buf.extend(chunk)
        return True

    # Seek first boundary
    while delim not in buf:
        if not fill():
            return opts, False, "Boundary not found"
    idx = buf.index(delim)
    del buf[: idx + len(delim)]

    while True:
        while len(buf) < 2 and fill():
            pass
        if buf[:2] == b"--":
            break
        if buf[:2] == b"\r\n":
            del buf[:2]
        elif buf[:1] == b"\n":
            del buf[:1]
        # Read part headers
        while b"\r\n\r\n" not in buf and b"\n\n" not in buf:
            if not fill():
                return opts, got_file, "Truncated part header"
        if b"\r\n\r\n" in buf:
            h_end = buf.index(b"\r\n\r\n")
            header_bytes = bytes(buf[:h_end])
            del buf[: h_end + 4]
        else:
            h_end = buf.index(b"\n\n")
            header_bytes = bytes(buf[:h_end])
            del buf[: h_end + 2]

        header_text = header_bytes.decode("utf-8", errors="replace")
        disp_m = re.search(r'name="([^"]+)"', header_text, re.IGNORECASE)
        field_name = disp_m.group(1) if disp_m else ""
        next_delim = b"\r\n" + delim
        alt_delim = b"\n" + delim

        if field_name == "file":
            with out_file.open("wb") as dst:
                while True:
                    pos = buf.find(next_delim)
                    sep_len = 2
                    if pos < 0:
                        pos = buf.find(alt_delim)
                        sep_len = 1
                    if pos >= 0:
                        dst.write(buf[:pos])
                        del buf[: pos + sep_len + len(delim)]
                        got_file = True
                        break
                    keep = len(next_delim) + 4
                    if len(buf) > keep:
                        dst.write(buf[:-keep])
                        del buf[:-keep]
                    elif not fill():
                        if buf:
                            dst.write(buf)
                            buf.clear()
                        return opts, got_file, "Truncated file part"
        else:
            part_data = bytearray()
            while True:
                pos = buf.find(next_delim)
                sep_len = 2
                if pos < 0:
                    pos = buf.find(alt_delim)
                    sep_len = 1
                if pos >= 0:
                    part_data.extend(buf[:pos])
                    del buf[: pos + sep_len + len(delim)]
                    break
                if len(buf) > len(next_delim) + 4:
                    cut = len(buf) - (len(next_delim) + 4)
                    part_data.extend(buf[:cut])
                    del buf[:cut]
                elif not fill():
                    part_data.extend(buf)
                    buf.clear()
                    break
            if field_name == "options":
                try:
                    parsed = json.loads(part_data.decode("utf-8", errors="replace"))
                    if isinstance(parsed, dict):
                        opts = parsed
                except Exception:
                    pass

    return opts, got_file, ""


def _make_handler(state: FluxBrakeState, gateway_mode: bool):
    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, format: str, *args: Any) -> None:  # noqa: A002
            return

        def _send_bytes(self, code: int, ctype: str, data: bytes) -> None:
            self.send_response(code)
            self.send_header("Content-Type", ctype)
            self.send_header("Content-Length", str(len(data)))
            self.send_header("Access-Control-Allow-Origin", "*")
            self.send_header("Access-Control-Allow-Headers", "Authorization, Content-Type, X-FluxBrake-Token")
            self.send_header("Access-Control-Allow-Methods", "GET, POST, DELETE, OPTIONS")
            self.send_header("Connection", "close")
            self.end_headers()
            if data:
                self.wfile.write(data)

        def _send_json(self, code: int, payload: Any) -> None:
            raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            self._send_bytes(code, "application/json; charset=utf-8", raw)

        def _strip_prefix(self, raw_path: str) -> str:
            if gateway_mode and raw_path.startswith(GATEWAY_PREFIX):
                stripped = raw_path[len(GATEWAY_PREFIX):]
                return stripped if stripped else "/"
            return raw_path

        def _is_authorized_api(self, query: dict[str, list[str]]) -> bool:
            token = str(state.cfg.get("apiToken") or "").strip()
            if not token:
                return True
            auth = self.headers.get("Authorization", "")
            if auth.lower().startswith("bearer ") and auth[7:].strip() == token:
                return True
            if self.headers.get("X-FluxBrake-Token", "").strip() == token:
                return True
            if query.get("token", [""])[0] == token:
                return True
            return False

        def _is_gateway_admin(self) -> bool:
            if not gateway_mode:
                return True
            val = self.headers.get("X-Trim-Isadmin", "").strip().lower()
            return val in ("1", "true", "yes")

        def _read_json(self) -> dict[str, Any]:
            cl = int(self.headers.get("Content-Length") or "0")
            if cl <= 0 or cl > 2 * 1024 * 1024:
                return {}
            try:
                return json.loads(self.rfile.read(cl).decode("utf-8"))
            except Exception:
                return {}

        def do_OPTIONS(self) -> None:  # noqa: N802
            self._send_bytes(204, "text/plain", b"")

        def do_GET(self) -> None:  # noqa: N802
            parsed = urlparse(self.path)
            path = self._strip_prefix(parsed.path)
            query = parse_qs(parsed.query)

            if path == "/static/app.css":
                css = (state.app_dir / "static" / "app.css").read_bytes()
                self._send_bytes(200, "text/css; charset=utf-8", css)
                return

            if path == "/api/v1/health":
                info = state.worker_info()
                info["authRequired"] = bool(str(state.cfg.get("apiToken") or "").strip())
                info["gpuBanner"] = f"fnOS · {info['encoder']}"
                self._send_json(200, info)
                return

            if path in ("/", "/index.html"):
                if gateway_mode and not self._is_gateway_admin():
                    self._send_json(403, {"ok": False, "error": "Admin required"})
                    return
                px = GATEWAY_PREFIX if gateway_mode else ""
                tpl = (state.app_dir / "static" / "index.html").read_text(encoding="utf-8")
                page = tpl.replace("__PX__", px).replace("__CSRF__", _CSRF_TOKEN).replace("__VER__", APP_VERSION)
                self._send_bytes(200, "text/html; charset=utf-8", page.encode("utf-8"))
                return

            if path == "/static/app.js":
                if gateway_mode and not self._is_gateway_admin():
                    self._send_json(403, {"ok": False, "error": "Admin required"})
                    return
                js = (state.app_dir / "static" / "app.js").read_bytes()
                self._send_bytes(200, "text/javascript; charset=utf-8", js)
                return

            if gateway_mode:
                if not self._is_gateway_admin():
                    self._send_json(403, {"ok": False, "error": "Admin required"})
                    return
            elif not self._is_authorized_api(query):
                self._send_json(401, {"ok": False, "error": "Unauthorized"})
                return

            if path == "/api/v1/worker/info":
                self._send_json(200, state.worker_info())
                return

            if path == "/api/v1/status":
                self._send_json(200, state.monitor_snapshot())
                return

            if path == "/api/v1/queue":
                self._send_json(200, state.sorted_queue_dto())
                return

            if path == "/api/v1/nodes":
                self._send_json(200, state.monitor_snapshot()["nodes"])
                return

            if path == "/api/v1/logs":
                try:
                    tail = max(1, min(500, int(query.get("tail", ["80"])[0])))
                except ValueError:
                    tail = 80
                with state.lock:
                    lines = state.logs[-tail:]
                self._send_json(200, {"lines": lines})
                return

            if path == "/api/v1/config":
                safe = dict(state.cfg)
                safe["apiTokenConfigured"] = bool(safe.get("apiToken"))
                safe.pop("apiToken", None)
                self._send_json(200, safe)
                return

            m_dl = re.fullmatch(r"/api/v1/worker/jobs/([a-f0-9]+)/download", path)
            if m_dl:
                jid = m_dl.group(1)
                with state.lock:
                    job = state.worker_jobs.get(jid)
                if not job or job["state"] != "completed":
                    self._send_json(404, {"ok": False, "error": "Output not ready"})
                    return
                out_p = Path(job["outputPath"])
                if not out_p.is_file():
                    self._send_json(404, {"ok": False, "error": "Output missing"})
                    return
                size = out_p.stat().st_size
                self.send_response(200)
                self.send_header("Content-Type", "application/octet-stream")
                self.send_header("Content-Length", str(size))
                self.send_header("Access-Control-Allow-Origin", "*")
                self.send_header("Connection", "close")
                self.end_headers()
                with out_p.open("rb") as f:
                    while True:
                        chunk = f.read(1024 * 1024)
                        if not chunk:
                            break
                        self.wfile.write(chunk)
                return

            m_job = re.fullmatch(r"/api/v1/worker/jobs/([a-f0-9]+)", path)
            if m_job:
                jid = m_job.group(1)
                with state.lock:
                    job = state.worker_jobs.get(jid)
                    if not job:
                        self._send_json(404, {"ok": False, "error": "Not found"})
                        return
                    payload = {
                        "jobId": job["jobId"],
                        "state": job["state"],
                        "progress": round(job["progress"], 1),
                        "speedInfo": job["speedInfo"],
                        "error": job["error"],
                    }
                self._send_json(200, payload)
                return

            self._send_json(404, {"ok": False, "error": "Not Found"})

        def do_POST(self) -> None:  # noqa: N802
            parsed = urlparse(self.path)
            path = self._strip_prefix(parsed.path)
            query = parse_qs(parsed.query)

            if gateway_mode:
                if not self._is_gateway_admin():
                    self._send_json(403, {"ok": False, "error": "Admin required"})
                    return
            elif not self._is_authorized_api(query):
                self._send_json(401, {"ok": False, "error": "Unauthorized"})
                return

            if path == "/api/v1/worker/jobs/upload":
                ctype = self.headers.get("Content-Type", "")
                if "multipart/form-data" not in ctype.lower():
                    self._send_json(400, {"ok": False, "error": "Expected multipart/form-data"})
                    return
                cl = int(self.headers.get("Content-Length") or "0")
                if cl <= 0:
                    self._send_json(400, {"ok": False, "error": "Empty upload"})
                    return
                job_dir = state.work_dir / uuid.uuid4().hex[:12]
                job_dir.mkdir(parents=True, exist_ok=True)
                tmp_in = job_dir / "in.mp4"
                opts, got_file, parse_err = parse_multipart_streaming(self.rfile, ctype, cl, tmp_in)
                if not got_file:
                    shutil.rmtree(job_dir, ignore_errors=True)
                    self._send_json(400, {"ok": False, "error": parse_err or "Missing file field"})
                    return
                orig_name = Path(str(opts.get("fileName") or "input.mp4")).name
                src_ext = Path(orig_name).suffix or ".mp4"
                out_ext = str(opts.get("ext") or ".mp4")
                if not out_ext.startswith("."):
                    out_ext = "." + out_ext
                src_path = job_dir / f"in{src_ext}"
                if src_path != tmp_in:
                    os.replace(tmp_in, src_path)
                out_path = job_dir / f"out{out_ext}"
                res = state.create_worker_job(src_path, out_path, opts, cleanup_src=True)
                with state.lock:
                    state.worker_jobs[res["jobId"]]["workDir"] = str(job_dir)
                self._send_json(200, res)
                return

            if path == "/api/v1/worker/jobs":
                body = self._read_json()
                src_str = str(body.get("sourcePath") or "")
                out_str = str(body.get("outputPath") or "")
                opts = body.get("options") if isinstance(body.get("options"), dict) else {}
                roots = state.cfg.get("accessibleRoots") or []
                src_p = Path(src_str)
                out_p = Path(out_str)
                if not src_str or not out_str or not _is_path_allowed(src_p, roots) or not _is_path_allowed(out_p, roots):
                    self._send_json(403, {"ok": False, "error": "Path not authorized in fnOS app permissions"})
                    return
                if not src_p.is_file():
                    self._send_json(404, {"ok": False, "error": "Source file not found"})
                    return
                res = state.create_worker_job(src_p, out_p, opts, cleanup_src=False)
                self._send_json(200, res)
                return

            m_ctl = re.fullmatch(r"/api/v1/worker/jobs/([a-f0-9]+)/(pause|resume|cancel)", path)
            if m_ctl:
                jid, act = m_ctl.group(1), m_ctl.group(2)
                ok = state.cancel_worker_job(jid) if act == "cancel" else state.pause_worker_job(jid, act == "pause")
                self._send_json(200 if ok else 404, {"ok": ok, "jobId": jid, "action": act})
                return

            if path.startswith("/api/v1/control/"):
                action = path[len("/api/v1/control/"):]
                ok = state.control(action)
                self._send_json(200 if ok else 400, {"ok": ok, "action": action})
                return

            if path in ("/api/v1/queue/toggle", "/api/v1/queue/remove"):
                body = self._read_json()
                iid = str(body.get("id") or "")
                act = "toggle-item" if path.endswith("toggle") else "remove-item"
                ok = state.control(act, iid)
                self._send_json(200 if ok else 400, {"ok": ok, "id": iid})
                return

            if path == "/api/v1/scan":
                body = self._read_json()
                folder = str(body.get("folder") or "").strip()
                added, err = state.scan_folder(folder)
                self._send_json(200 if not err else 400, {"ok": not err, "added": added, "error": err})
                return

            if path == "/api/v1/config":
                body = self._read_json()
                for key in ("videoEncoder", "quality", "preset", "maxWidth", "maxHeight", "minFreeDiskGb", "enableDiskGuard", "deleteSourceAfterSuccess", "outputDir"):
                    if key in body:
                        state.cfg[key] = body[key]
                save_config(state.cfg_path, state.cfg)
                self._send_json(200, {"ok": True})
                return

            self._send_json(404, {"ok": False, "error": "Not Found"})

        def do_DELETE(self) -> None:  # noqa: N802
            parsed = urlparse(self.path)
            path = self._strip_prefix(parsed.path)
            query = parse_qs(parsed.query)
            if gateway_mode and not self._is_gateway_admin():
                self._send_json(403, {"ok": False, "error": "Admin required"})
                return
            if not gateway_mode and not self._is_authorized_api(query):
                self._send_json(401, {"ok": False, "error": "Unauthorized"})
                return
            m_job = re.fullmatch(r"/api/v1/worker/jobs/([a-f0-9]+)", path)
            if m_job:
                ok = state.delete_worker_job(m_job.group(1))
                self._send_json(200 if ok else 404, {"ok": ok})
                return
            self._send_json(404, {"ok": False, "error": "Not Found"})

    return Handler


if os.name != "nt":
    class ThreadingUnixHTTPServer(socketserver.ThreadingMixIn, socketserver.UnixStreamServer):
        daemon_threads = True
        allow_reuse_address = True


def serve(cfg_path: Path, socket_path: str | None, tcp_port_override: int | None) -> int:
    app_dir = Path(__file__).resolve().parent
    pkg_var = Path(os.environ.get("TRIM_PKGVAR") or str(cfg_path.parent))
    work_dir = pkg_var / "work"
    state = FluxBrakeState(app_dir, cfg_path, work_dir)
    port = tcp_port_override if tcp_port_override is not None else int(state.cfg.get("apiPort") or DEFAULT_API_PORT)
    state.add_log(f"FluxBrake fnOS v{APP_VERSION} starting (VAAPI={bool(state.vaapi_ff)}, tcp={port})")

    servers: list[Any] = []

    if socket_path and os.name != "nt":
        sp = Path(socket_path)
        sp.unlink(missing_ok=True)
        unix_srv = ThreadingUnixHTTPServer(str(sp), _make_handler(state, gateway_mode=True))
        os.chmod(str(sp), 0o666)
        servers.append(unix_srv)
        threading.Thread(target=unix_srv.serve_forever, daemon=True).start()

    tcp_srv = ThreadingHTTPServer(("0.0.0.0", port), _make_handler(state, gateway_mode=False))
    servers.append(tcp_srv)

    stop_ev = threading.Event()

    def _handle_sig(_sig: int, _frame: Any) -> None:
        stop_ev.set()
        for srv in servers:
            threading.Thread(target=srv.shutdown, daemon=True).start()

    signal.signal(signal.SIGTERM, _handle_sig)
    signal.signal(signal.SIGINT, _handle_sig)

    try:
        tcp_srv.serve_forever()
    finally:
        if socket_path:
            Path(socket_path).unlink(missing_ok=True)
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="cmd", required=True)

    p_setup = sub.add_parser("setup")
    p_setup.add_argument("--config", required=True)

    p_serve = sub.add_parser("serve")
    p_serve.add_argument("--config", required=True)
    p_serve.add_argument("--socket", default="")
    p_serve.add_argument("--port", type=int, default=None)

    args = parser.parse_args(argv)
    cfg_path = Path(args.config)
    if args.cmd == "setup":
        cfg = load_config(cfg_path)
        save_config(cfg_path, cfg)
        print(f"FluxBrake setup OK: port={cfg['apiPort']} roots={len(cfg.get('accessibleRoots') or [])}")
        return 0
    return serve(cfg_path, args.socket or None, args.port)


if __name__ == "__main__":
    raise SystemExit(main())
