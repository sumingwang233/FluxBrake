"""Unit tests for FluxBrake fnOS service & FPK manifest."""
from __future__ import annotations

import json
import sys
import tempfile
import threading
import unittest
import urllib.error
import urllib.request
from http.server import ThreadingHTTPServer
from pathlib import Path

FNOS_DIR = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(FNOS_DIR / "app"))

import fluxbrake_fnos as fb  # noqa: E402


class FluxBrakeFnosTests(unittest.TestCase):
    def test_build_ffmpeg_command_vaapi_and_sw(self) -> None:
        vaapi_cmd = fb.build_ffmpeg_command("/usr/bin/ffmpeg", Path("in.mkv"), Path("out.mp4"), {"quality": 26, "maxWidth": 1280, "maxHeight": 720}, use_vaapi=True)
        self.assertIn("-vaapi_device", vaapi_cmd)
        self.assertIn("hevc_vaapi", vaapi_cmd)
        self.assertIn("hwupload", " ".join(vaapi_cmd))
        self.assertIn("+faststart", vaapi_cmd)

        sw_cmd = fb.build_ffmpeg_command("/opt/bin/ffmpeg", Path("in.mkv"), Path("out.mp4"), {"quality": 28, "preset": "speed", "maxWidth": 1280, "maxHeight": 720}, use_vaapi=False)
        self.assertIn("libx265", sw_cmd)
        self.assertIn("veryfast", sw_cmd)
        self.assertIn("hvc1", sw_cmd)

    def test_disk_free_info_and_size_summary(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            st = fb.FluxBrakeState(FNOS_DIR / "app", Path(td) / "cfg.json", Path(td) / "work")
            free_gb, _ = fb.disk_free_info(Path(td))
            self.assertGreater(free_gb, 0.0)
            st.queue = [
                {"state": "Completed", "inputBytes": 1000, "outputBytes": 400},
                {"state": "Completed", "inputBytes": 1000, "outputBytes": 600},
                {"state": "Waiting", "inputBytes": 9000, "outputBytes": 0},
            ]
            tin, tout, saved, delta, smaller = st.total_size_summary()
            self.assertEqual((tin, tout, saved, smaller), (2000, 1000, 1000, True))
            self.assertAlmostEqual(delta, -50.0, places=1)

    def test_tcp_api_auth_and_endpoints(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            cfg_p = Path(td) / "cfg.json"
            cfg_p.write_text(json.dumps({"apiToken": "tok-123"}), encoding="utf-8")
            st = fb.FluxBrakeState(FNOS_DIR / "app", cfg_p, Path(td) / "work")
            srv = ThreadingHTTPServer(("127.0.0.1", 0), fb._make_handler(st, gateway_mode=False))
            port = srv.server_address[1]
            t = threading.Thread(target=srv.serve_forever, daemon=True)
            t.start()
            try:
                base = f"http://127.0.0.1:{port}"
                with urllib.request.urlopen(f"{base}/api/v1/health", timeout=3) as r:
                    data = json.loads(r.read())
                    self.assertTrue(data["ok"])
                    self.assertEqual(data["platform"], "fnos")
                    self.assertTrue(data["authRequired"])

                with self.assertRaises(urllib.error.HTTPError) as ctx:
                    urllib.request.urlopen(f"{base}/api/v1/worker/info", timeout=3)
                self.assertEqual(ctx.exception.code, 401)

                req = urllib.request.Request(f"{base}/api/v1/worker/info", headers={"Authorization": "Bearer tok-123"})
                with urllib.request.urlopen(req, timeout=3) as r:
                    info = json.loads(r.read())
                    self.assertEqual(info["version"], "1.0.6")

                req_s = urllib.request.Request(f"{base}/api/v1/status", headers={"Authorization": "Bearer tok-123"})
                with urllib.request.urlopen(req_s, timeout=3) as r:
                    snap = json.loads(r.read())
                    self.assertIn("diskFreeGb", snap)
                    self.assertIn("nodes", snap)
            finally:
                srv.shutdown()
                srv.server_close()

    def test_gateway_mode_requires_admin(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            st = fb.FluxBrakeState(FNOS_DIR / "app", Path(td) / "cfg.json", Path(td) / "work")
            srv = ThreadingHTTPServer(("127.0.0.1", 0), fb._make_handler(st, gateway_mode=True))
            port = srv.server_address[1]
            t = threading.Thread(target=srv.serve_forever, daemon=True)
            t.start()
            try:
                base = f"http://127.0.0.1:{port}/app/fluxbrake"
                with self.assertRaises(urllib.error.HTTPError) as ctx:
                    urllib.request.urlopen(f"{base}/api/v1/status", timeout=3)
                self.assertEqual(ctx.exception.code, 403)
                req = urllib.request.Request(f"{base}/api/v1/status", headers={"X-Trim-Isadmin": "1"})
                with urllib.request.urlopen(req, timeout=3) as r:
                    self.assertEqual(r.status, 200)
            finally:
                srv.shutdown()
                srv.server_close()

    def test_manifest_fields(self) -> None:
        text = (FNOS_DIR / "fpk" / "manifest").read_text(encoding="utf-8")
        for expected in ("appname=fluxbrake", "version=1.0.6", "desktop_applaunchname=fluxbrake.main"):
            self.assertIn(expected, text)
        self.assertNotIn("install_dep_apps=", text)

    def test_parse_multipart_streaming(self) -> None:
        import io
        boundary = "----FluxTestBoundary"
        payload = (
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="options"\r\n\r\n'
            f'{{"fileName":"sample.mkv","ext":".mp4"}}\r\n'
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="file"; filename="sample.mkv"\r\n'
            f"Content-Type: application/octet-stream\r\n\r\n"
            f"FAKEVIDEOBYTES12345\r\n"
            f"--{boundary}--\r\n"
        ).encode("utf-8")
        with tempfile.TemporaryDirectory() as td:
            out_file = Path(td) / "in.mp4"
            opts, got_file, err = fb.parse_multipart_streaming(
                io.BytesIO(payload),
                f"multipart/form-data; boundary={boundary}",
                len(payload),
                out_file,
            )
            self.assertEqual(err, "")
            self.assertTrue(got_file)
            self.assertEqual(opts.get("fileName"), "sample.mkv")
            self.assertEqual(out_file.read_bytes(), b"FAKEVIDEOBYTES12345")


if __name__ == "__main__":
    unittest.main()
