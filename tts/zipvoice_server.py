#!/usr/bin/env python3
"""Local HTTP TTS server powered by ZipVoice (sherpa-onnx int8, CPU).

Zero web-framework dependencies: uses Python standard library + sherpa-onnx + numpy.

Endpoints:
  GET  /health  -> {"ok": true, "ready": bool, "error": str|null}
  POST /tts     -> JSON {"text": "...", "speed": 1.0, "steps": 4} -> audio/wav (PCM16 mono)
"""
import argparse
import io
import json
import os
import pathlib
import sys
import threading
import time
import wave
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import numpy as np
import sherpa_onnx

SCRIPT_DIR = pathlib.Path(__file__).resolve().parent
DEFAULT_MODEL_DIR = SCRIPT_DIR / "models" / "sherpa-onnx-zipvoice-distill-int8-zh-en-emilia"
DEFAULT_VOCODER = SCRIPT_DIR / "models" / "vocos_24khz.onnx"
DEFAULT_CONFIG = SCRIPT_DIR / "config.json"


def load_config():
    cfg = {
        "model_dir": str(DEFAULT_MODEL_DIR),
        "vocoder": str(DEFAULT_VOCODER),
        "ref_wav": "",
        "ref_text": "",
        "num_steps": 4,
        "num_threads": max(2, min(4, os.cpu_count() or 4)),
        "speed": 1.0,
        "host": "127.0.0.1",
        "port": 18765,
    }
    if DEFAULT_CONFIG.exists():
        try:
            user_cfg = json.loads(DEFAULT_CONFIG.read_text(encoding="utf-8"))
            if isinstance(user_cfg, dict):
                cfg.update(user_cfg)
        except Exception as e:
            print(f"[zipvoice] Warning: failed to read {DEFAULT_CONFIG}: {e}", flush=True)

    # Resolve relative paths against SCRIPT_DIR
    for key in ("model_dir", "vocoder", "ref_wav"):
        val = cfg.get(key, "")
        if val and not pathlib.Path(val).is_absolute():
            cfg[key] = str((SCRIPT_DIR / val).resolve())

    # Fallback reference audio bundled with the official ZipVoice model archive
    if not cfg["ref_wav"] or not pathlib.Path(cfg["ref_wav"]).exists():
        bundled = pathlib.Path(cfg["model_dir"]) / "test_wavs" / "leijun-1.wav"
        if bundled.exists():
            cfg["ref_wav"] = str(bundled)
            if not cfg["ref_text"]:
                cfg["ref_text"] = "那还是三十六年前, 一九八七年. 我呢考上了武汉大学的计算机系."
    return cfg


def read_wav_mono_float(path):
    with wave.open(str(path), "rb") as w:
        n_channels = w.getnchannels()
        sampwidth = w.getsampwidth()
        framerate = w.getframerate()
        raw = w.readframes(w.getnframes())

    if sampwidth == 2:
        data = np.frombuffer(raw, dtype=np.int16).astype(np.float32) / 32768.0
    elif sampwidth == 4:
        data = np.frombuffer(raw, dtype=np.int32).astype(np.float32) / 2147483648.0
    elif sampwidth == 1:
        data = (np.frombuffer(raw, dtype=np.uint8).astype(np.float32) - 128.0) / 128.0
    else:
        raise ValueError(f"Unsupported WAV sample width: {sampwidth} bytes")

    if n_channels > 1:
        data = data.reshape(-1, n_channels)[:, 0]

    return data.tolist(), int(framerate)


def encode_wav_bytes(samples, sample_rate):
    arr = np.clip(np.asarray(samples, dtype=np.float32), -1.0, 1.0)
    pcm = (arr * 32767.0).astype(np.int16)
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(int(sample_rate))
        w.writeframes(pcm.tobytes())
    return buf.getvalue()


class ZipVoiceEngine:
    def __init__(self, cfg):
        self.cfg = cfg
        self.ready = False
        self.error = None
        self.tts = None
        self.ref_samples = None
        self.ref_sr = 24000
        self.lock = threading.Lock()
        self.synth_lock = threading.Lock()
        self.gen = 0

    def cancel(self):
        with self.lock:
            self.gen += 1
            return self.gen

    def load(self):
        try:
            model_dir = pathlib.Path(self.cfg["model_dir"])
            vocoder = pathlib.Path(self.cfg["vocoder"])
            ref_wav = pathlib.Path(self.cfg["ref_wav"]) if self.cfg.get("ref_wav") else None

            if not model_dir.exists():
                raise FileNotFoundError(f"Model directory not found: {model_dir}")
            if not vocoder.exists():
                raise FileNotFoundError(f"Vocoder not found: {vocoder}")
            if not ref_wav or not ref_wav.exists():
                raise FileNotFoundError(f"Reference WAV not found: {ref_wav}")

            t0 = time.time()
            self.ref_samples, self.ref_sr = read_wav_mono_float(ref_wav)

            tts_cfg = sherpa_onnx.OfflineTtsConfig(
                model=sherpa_onnx.OfflineTtsModelConfig(
                    zipvoice=sherpa_onnx.OfflineTtsZipvoiceModelConfig(
                        encoder=str(model_dir / "encoder.int8.onnx"),
                        decoder=str(model_dir / "decoder.int8.onnx"),
                        data_dir=str(model_dir / "espeak-ng-data"),
                        lexicon=str(model_dir / "lexicon.txt"),
                        tokens=str(model_dir / "tokens.txt"),
                        vocoder=str(vocoder),
                    ),
                    num_threads=int(self.cfg["num_threads"]),
                    provider="cpu",
                ),
                rule_fsts="",
            )
            self.tts = sherpa_onnx.OfflineTts(tts_cfg)
            self.ready = True
            self.error = None
            print(f"[zipvoice] Ready in {time.time() - t0:.2f}s (ref={ref_wav.name}, sr={self.ref_sr})", flush=True)
        except Exception as e:
            self.ready = False
            self.error = str(e)
            print(f"[zipvoice] Load error: {e}", flush=True)

    def synthesize(self, text, speed=None, steps=None, req_gen=None):
        if not self.ready:
            raise RuntimeError(self.error or "Model is still loading")
        spd = float(speed if speed is not None else self.cfg["speed"])
        st = int(steps if steps is not None else self.cfg["num_steps"])
        ref_txt = self.cfg.get("ref_text", "")
        with self.synth_lock:
            if req_gen is not None:
                with self.lock:
                    if req_gen != self.gen:
                        return None
            t0 = time.time()
            gen = self.tts.generate(
                text,
                ref_txt,
                self.ref_samples,
                self.ref_sr,
                speed=spd,
                num_steps=st,
            )
            if req_gen is not None:
                with self.lock:
                    if req_gen != self.gen:
                        return None
            wav_bytes = encode_wav_bytes(gen.samples, gen.sample_rate)
            dur = len(gen.samples) / float(gen.sample_rate) if gen.sample_rate else 0.0
            el = time.time() - t0
            print(f"[zipvoice] synth {el:.2f}s -> {dur:.2f}s audio | {text[:40]}", flush=True)
            return wav_bytes


def make_handler(engine):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, fmt, *args):
            return

        def _send_json(self, code, payload):
            body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            if self.path.split("?", 1)[0] == "/health":
                self._send_json(200, {
                    "ok": True,
                    "ready": engine.ready,
                    "error": engine.error,
                    "engine": "zipvoice-int8",
                })
                return
            self._send_json(404, {"ok": False, "error": "not found"})

        def do_POST(self):
            route = self.path.split("?", 1)[0]
            if route == "/cancel":
                g = engine.cancel()
                self._send_json(200, {"ok": True, "gen": g})
                return
            if route != "/tts":
                self._send_json(404, {"ok": False, "error": "not found"})
                return
            try:
                length = int(self.headers.get("Content-Length", "0"))
                raw = self.rfile.read(length) if length > 0 else b"{}"
                data = json.loads(raw.decode("utf-8"))
                text = str(data.get("text", "")).strip()
                if not text:
                    self._send_json(400, {"ok": False, "error": "empty text"})
                    return
                with engine.lock:
                    my_gen = engine.gen
                wav_bytes = engine.synthesize(
                    text,
                    speed=data.get("speed"),
                    steps=data.get("steps"),
                    req_gen=my_gen,
                )
                if wav_bytes is None:
                    self._send_json(200, {"ok": False, "cancelled": True})
                    return
                self.send_response(200)
                self.send_header("Content-Type", "audio/wav")
                self.send_header("Content-Length", str(len(wav_bytes)))
                self.end_headers()
                self.wfile.write(wav_bytes)
            except Exception as e:
                self._send_json(500, {"ok": False, "error": str(e)})

    return Handler


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default=None)
    ap.add_argument("--port", type=int, default=None)
    args = ap.parse_args()

    cfg = load_config()
    host = args.host or cfg["host"]
    port = int(args.port or cfg["port"])

    engine = ZipVoiceEngine(cfg)
    loader = threading.Thread(target=engine.load, daemon=True)
    loader.start()

    server = ThreadingHTTPServer((host, port), make_handler(engine))
    print(f"[zipvoice] Listening on http://{host}:{port}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
