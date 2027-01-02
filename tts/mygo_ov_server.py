#!/usr/bin/env python3
"""OpenVINO GPU-accelerated MyGO Bert-VITS2 v2.3 TTS HTTP Server (Split Pipeline).

Architecture (fixes Transformer attention zero-padding leak on OpenVINO GPU):
  - zh_bert.onnx     : optional OpenVINO GPU FP16 (static_seq=96, pure-Python vocab.txt
                       tokenizer; auto-fallback to CPU or zero-BERT if absent)
  - vits_enc_dp.onnx : ORT CPU (4 threads, dynamic exact length)
  - vits_flow.onnx   : ORT CPU (4 threads, dynamic exact length, zero padding leak)
  - vits_dec.onnx    : pure HiFi-GAN Conv1d/ConvTranspose1d vocoder, static Ty=448
                       on OpenVINO GPU FP32 (auto-fallback to OpenVINO CPU FP32)

Uses 100% pure-ZH (lang_id=0) phoneme encoding with crisp Chinese letter/word
mapping for short ASCII acronyms (no torch/transformers required at runtime).

HTTP API (compatible with NotebookLM Desktop WebView2 wrapper):
  GET  /health  -> JSON status
  POST /tts     -> JSON {"text": "...", "speaker": "...", "length_scale": ...} -> audio/wav
  POST /cancel  -> interrupts pending synthesis requests
"""

import argparse
import io
import json
import math
import os
import re
import sys
import threading
import time
import wave
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

TTS_DIR = os.path.dirname(os.path.abspath(__file__))

# Allow isolated pure-Python / OpenVINO dependencies inside tts/_pydeps
PYDEPS_DIR = os.path.join(TTS_DIR, "_pydeps")
if os.path.isdir(PYDEPS_DIR) and PYDEPS_DIR not in sys.path:
    sys.path.insert(0, PYDEPS_DIR)

import numpy as np
import onnxruntime as ort

CONFIG_PATH = os.path.join(TTS_DIR, "config.json")


def load_server_config():
    cfg = {
        "model_dir": "mygo_v23",
        "speaker": "そよ",
        "device": "auto",
        "length_scale": 1.22,
        "noise_scale": 0.6,
        "port": 18765,
        "static_ty": 448,
        "use_bert": True,
        "bert_static_seq": 96,
        "clarity_db": 0.0,
    }
    if os.path.exists(CONFIG_PATH):
        try:
            with open(CONFIG_PATH, "r", encoding="utf-8") as f:
                data = json.load(f)
            for k in (
                "model_dir",
                "speaker",
                "device",
                "length_scale",
                "noise_scale",
                "port",
                "static_ty",
                "use_bert",
                "bert_static_seq",
                "clarity_db",
            ):
                if k in data and data[k] is not None:
                    cfg[k] = data[k]
        except Exception as e:
            print(f"[mygo_ov] config load warning: {e}", flush=True)
    return cfg


SERVER_CFG = load_server_config()
MODEL_DIR = (
    SERVER_CFG["model_dir"]
    if os.path.isabs(SERVER_CFG["model_dir"])
    else os.path.join(TTS_DIR, SERVER_CFG["model_dir"])
)
if os.path.isdir(MODEL_DIR) and MODEL_DIR not in sys.path:
    sys.path.insert(0, MODEL_DIR)

from text.symbols import symbols
from text import chinese as zh_frontend

# Fix common TCM / classical Chinese polyphones misread by default pypinyin/jieba
try:
    import jieba as _jieba
    from pypinyin import load_phrases_dict as _load_phrases_dict

    _TCM_WORDS = [
        "而恶",
        "恶抑郁",
        "喜条达而恶",
        "喜条达而恶抑郁",
        "恶寒",
        "恶风",
        "恶热",
        "恶湿",
        "恶燥",
        "恶暑",
    ]
    for _w in _TCM_WORDS:
        _jieba.add_word(_w, freq=1000000)
    _load_phrases_dict(
        {
            "喜条达而恶": [["xǐ"], ["tiáo"], ["dá"], ["ér"], ["wù"]],
            "喜条达而恶抑郁": [["xǐ"], ["tiáo"], ["dá"], ["ér"], ["wù"], ["yì"], ["yù"]],
            "而恶": [["ér"], ["wù"]],
            "恶抑郁": [["wù"], ["yì"], ["yù"]],
            "恶寒": [["wù"], ["hán"]],
            "恶风": [["wù"], ["fēng"]],
            "恶热": [["wù"], ["rè"]],
            "恶湿": [["wù"], ["shī"]],
            "恶燥": [["wù"], ["zào"]],
            "恶暑": [["wù"], ["shǔ"]],
        },
        style="default",
    )
except Exception as _pe:
    print(f"[mygo_ov] polyphone dict warning: {_pe}", flush=True)

SYMBOL_TO_ID = {s: i for i, s in enumerate(symbols)}

# Pure-ZH crisp pronunciation mapping (avoids untrained EN/JP zero-BERT artifacts)
LETTER_ZH = {
    "A": "诶", "B": "必", "C": "西", "D": "迪", "E": "一", "F": "艾夫", "G": "吉",
    "H": "艾尺", "I": "艾", "J": "杰", "K": "开", "L": "艾勒", "M": "艾姆", "N": "恩",
    "O": "欧", "P": "批", "Q": "丘", "R": "阿尔", "S": "艾丝", "T": "踢", "U": "优",
    "V": "维", "W": "达布溜", "X": "艾克斯", "Y": "歪", "Z": "贼",
}

WORD_ZH = {
    "NOTEBOOKLM": "笔记本",
    "NOTEBOOK": "笔记本",
    "INTEL": "英特尔",
    "WINDOWS": "温斗斯",
    "PYTHON": "派森",
    "PDF": "批、迪、艾夫",
    "API": "诶、批、艾",
    "AI": "诶、艾",
    "GPU": "吉、批、优",
    "CPU": "西、批、优",
    "NPU": "恩、批、优",
}


def ascii_to_zh(text):
    def repl(m):
        w = m.group(0)
        up = w.upper()
        if up in WORD_ZH:
            return WORD_ZH[up]
        if len(w) <= 5:
            return "，" + "，".join(LETTER_ZH.get(ch, ch) for ch in up) + "，"
        return ""

    s = re.sub(r"[A-Za-z]+", repl, text)
    s = re.sub(r"[，、]+", lambda m: "，" if "，" in m.group(0) else m.group(0), s)
    s = re.sub(r"([，。、！？；])\1+", r"\1", s)
    s = re.sub(r"^，+|，+$", "", s)
    return s


def intersperse(lst, item):
    result = [item] * (len(lst) * 2 + 1)
    result[1::2] = lst
    return result


def clean_and_encode_zh(text, add_blank=True):
    """Convert Chinese + ASCII text into (phone_ids, tone_ids, lang_ids, norm_text, w2p_blank)."""
    text = text.strip()
    if not text:
        return [], [], [], "", None

    spoken = ascii_to_zh(text)
    norm = zh_frontend.text_normalize(spoken)
    if not norm:
        return [], [], [], "", None

    w2p_raw = None
    try:
        phs, tns, w2p_raw = zh_frontend.g2p(norm)
    except Exception:
        phs, tns, _ = zh_frontend._g2p([norm])
        phs = ["_"] + phs + ["_"]
        tns = [0] + tns + [0]

    phone_ids = [SYMBOL_TO_ID[x] for x in phs if x in SYMBOL_TO_ID]
    tone_ids = [tn for x, tn in zip(phs, tns) if x in SYMBOL_TO_ID]
    lang_ids = [0] * len(phone_ids)

    if len(phone_ids) <= 2:
        return [], [], [], "", None

    w2p_blank = None
    if add_blank:
        phone_ids = intersperse(phone_ids, 0)
        tone_ids = intersperse(tone_ids, 0)
        lang_ids = intersperse(lang_ids, 0)
        if w2p_raw is not None and len(w2p_raw) == len(norm) + 2:
            cand = [w * 2 for w in w2p_raw]
            cand[0] += 1
            if sum(cand) == len(phone_ids):
                w2p_blank = cand
    elif w2p_raw is not None and len(w2p_raw) == len(norm) + 2 and sum(w2p_raw) == len(phone_ids):
        w2p_blank = list(w2p_raw)

    return phone_ids, tone_ids, lang_ids, norm, w2p_blank


def generate_path_np(duration, mask):
    # duration: [b, 1, t_x], mask: [b, 1, t_y, t_x]
    b, _, t_y, t_x = mask.shape
    cum_dur = np.cumsum(duration, axis=-1).reshape(b * t_x)
    idx = np.arange(t_y, dtype=np.float32)[None, :]
    path = (idx < cum_dur[:, None]).astype(np.float32)
    path = path.reshape(b, t_x, t_y).transpose(0, 2, 1)
    path[:, :, 1:] = path[:, :, 1:] - path[:, :, :-1]
    return path[:, None, :, :] * mask


def apply_vocal_clarity(audio, sr=44100, presence_hz=2500.0, gain_db=2.5, hp_hz=105.0, mud_hz=260.0, mud_db=-1.8):
    arr = np.asarray(audio, dtype=np.float32)
    if arr.size < 64 or gain_db <= 0.0:
        return arr
    x = arr.astype(np.float64)
    n = x.size
    freqs = np.fft.rfftfreq(n, d=1.0 / float(sr))
    f_safe = np.maximum(freqs, 1.0)
    # 1) Smooth 2nd-order high-pass (remove low-end rumble/boom)
    hp = 1.0 / np.sqrt(1.0 + (hp_hz / f_safe) ** 4)
    hp[0] = 0.0
    # 2) Gentle low-mid de-mud dip around 260 Hz (reduce boxiness/muffled tone)
    mud_lin = 10.0 ** (mud_db / 20.0)
    mud_bell = np.exp(-0.5 * (np.log2(f_safe / mud_hz) / 0.75) ** 2)
    mud_eq = 1.0 + (mud_lin - 1.0) * mud_bell
    # 3) Smooth presence bell around 2.5 kHz (clarify consonants without boosting harsh 6kHz+ hiss)
    g_lin = 10.0 ** (gain_db / 20.0)
    pres_bell = np.exp(-0.5 * (np.log2(f_safe / presence_hz) / 0.95) ** 2)
    pres_eq = 1.0 + (g_lin - 1.0) * pres_bell
    # 4) Soft roll-off above 10 kHz? Keep natural highs untouched
    spec = np.fft.rfft(x) * (hp * mud_eq * pres_eq)
    y = np.fft.irfft(spec, n=n)
    pk = float(np.max(np.abs(y)))
    if pk > 0.95:
        y = y * (0.95 / pk)
    return y.astype(np.float32)


def join_audio_chunks(chunks, sr=44100, pause_ms=80, fade_ms=8):
    valid = [c for c in chunks if c is not None and len(c) > 0]
    if not valid:
        return np.zeros((0,), dtype=np.float32)
    if len(valid) == 1:
        return valid[0]
    fade_n = min(int(sr * fade_ms / 1000.0), 512)
    gap = np.zeros((int(sr * pause_ms / 1000.0),), dtype=np.float32)
    out = []
    for i, c in enumerate(valid):
        seg = np.asarray(c, dtype=np.float32).copy()
        if fade_n > 1 and seg.size > fade_n * 2:
            if i > 0:
                seg[:fade_n] *= np.linspace(0.0, 1.0, fade_n, dtype=np.float32)
            if i < len(valid) - 1:
                seg[-fade_n:] *= np.linspace(1.0, 0.0, fade_n, dtype=np.float32)
        out.append(seg)
        if i < len(valid) - 1:
            out.append(gap)
    return np.concatenate(out)


def pcm_to_wav_bytes(audio, sr):
    arr = np.clip(np.asarray(audio, dtype=np.float32), -1.0, 1.0)
    pcm = (arr * 32767.0).astype(np.int16)
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(int(sr))
        w.writeframes(pcm.tobytes())
    return buf.getvalue()


def split_text_halves(text):
    text = text.strip()
    if len(text) <= 2:
        return [text]
    mid = len(text) // 2
    puncs = set("，。！？；、,.!?;")
    best_idx = -1
    best_dist = len(text)
    for i, ch in enumerate(text):
        if ch in puncs and 0 < i < len(text) - 1:
            d = abs(i - mid)
            if d < best_dist:
                best_dist = d
                best_idx = i
    if best_idx > 0:
        return [text[: best_idx + 1].strip(), text[best_idx + 1 :].strip()]
    return [text[:mid].strip(), text[mid:].strip()]


class MygoOvEngine:
    def __init__(self, cfg, model_dir):
        self.cfg = cfg
        self.model_dir = model_dir
        self.static_ty = int(cfg.get("static_ty", 448))
        self.bert_static_seq = int(cfg.get("bert_static_seq", 96))
        self.want_bert = bool(cfg.get("use_bert", True))
        self.default_speaker = cfg.get("speaker", "そよ")
        self.default_length_scale = float(cfg.get("length_scale", 1.22))
        self.default_noise_scale = float(cfg.get("noise_scale", 0.6))
        self.clarity_db = float(cfg.get("clarity_db", 0.0))
        self.requested_device = str(cfg.get("device", "auto")).upper()

        self.ready = False
        self.error = None
        self.active_device = "uninitialized"
        self.bert_device = "disabled"
        self.use_static_gpu = False
        self.sample_rate = 44100
        self.add_blank = True
        self.hop_length = 512
        self.inter_channels = 192
        self.gin_channels = 512
        self.spk2id = {}
        self.vocab = None
        self.unk_id = 100
        self.cls_id = 101
        self.sep_id = 102
        self.sess_enc = None
        self.sess_flow = None
        self.ov_dec = None
        self.ov_bert = None
        self.lock = threading.Lock()
        self.cancel_gen = 0

    def _load_bert(self, ov, avail, want_gpu, gpu_dev=None):
        if not self.want_bert:
            self.bert_device = "disabled"
            return
        bert_path = os.path.join(self.model_dir, "zh_bert.onnx")
        vocab_path = os.path.join(self.model_dir, "vocab.txt")
        if not (os.path.exists(bert_path) and os.path.exists(vocab_path)):
            print("[mygo_ov] zh_bert.onnx or vocab.txt not found; using zero-BERT", flush=True)
            self.bert_device = "zero"
            return
        try:
            vocab = {}
            with open(vocab_path, "r", encoding="utf-8") as f:
                for idx, line in enumerate(f):
                    vocab[line.rstrip("\n")] = idx
            self.vocab = vocab
            self.unk_id = vocab.get("[UNK]", 100)
            self.cls_id = vocab.get("[CLS]", 101)
            self.sep_id = vocab.get("[SEP]", 102)

            b_core = ov.Core()
            b_cache = os.path.join(TTS_DIR, "ov_cache_bert_f16_" + (gpu_dev.replace(".", "_") if want_gpu and gpu_dev else "cpu"))
            os.makedirs(b_cache, exist_ok=True)
            b_core.set_property({"CACHE_DIR": b_cache})

            b_model = b_core.read_model(bert_path)
            S = self.bert_static_seq
            if want_gpu:
                try:
                    b_model_gpu = b_core.read_model(bert_path)
                    b_model_gpu.reshape(
                        {
                            "input_ids": [1, S],
                            "attention_mask": [1, S],
                            "token_type_ids": [1, S],
                        }
                    )
                    print(
                        f"[mygo_ov] compiling static zh_bert (seq={S}) on GPU FP16...",
                        flush=True,
                    )
                    self.ov_bert = b_core.compile_model(
                        b_model_gpu,
                        gpu_dev or "GPU",
                        {
                            "INFERENCE_PRECISION_HINT": "f16",
                            "PERFORMANCE_HINT": "LATENCY",
                        },
                    )
                    self.bert_device = "GPU"
                    return
                except Exception as ge:
                    print(f"[mygo_ov] zh_bert GPU compile failed, falling back to CPU: {ge}", flush=True)

            print("[mygo_ov] compiling dynamic zh_bert on CPU FP32 (4 threads)...", flush=True)
            self.ov_bert = b_core.compile_model(
                b_model,
                "CPU",
                {
                    "INFERENCE_PRECISION_HINT": "f32",
                    "INFERENCE_NUM_THREADS": "4",
                },
            )
            self.bert_device = "CPU"
        except Exception as e:
            print(f"[mygo_ov] zh_bert load error (falling back to zero-BERT): {e}", flush=True)
            self.ov_bert = None
            self.bert_device = "zero"

    def _compute_zh_bert(self, norm_text, w2p_blank, T):
        if self.ov_bert is None or not w2p_blank or self.vocab is None:
            return np.zeros((1, 1024, T), dtype=np.float32)
        if len(norm_text) + 2 > self.bert_static_seq and self.bert_device == "GPU":
            return np.zeros((1, 1024, T), dtype=np.float32)
        try:
            ids = (
                [self.cls_id]
                + [self.vocab.get(ch.lower(), self.unk_id) for ch in norm_text]
                + [self.sep_id]
            )
            n = len(ids)
            if self.bert_device == "GPU":
                S = self.bert_static_seq
                inp = np.zeros((1, S), dtype=np.int64)
                mask = np.zeros((1, S), dtype=np.int64)
                ttype = np.zeros((1, S), dtype=np.int64)
                inp[0, :n] = ids
                mask[0, :n] = 1
            else:
                inp = np.array([ids], dtype=np.int64)
                mask = np.ones((1, n), dtype=np.int64)
                ttype = np.zeros((1, n), dtype=np.int64)
            hid = np.asarray(
                self.ov_bert(
                    {
                        "input_ids": inp,
                        "token_type_ids": ttype,
                        "attention_mask": mask,
                    }
                )[self.ov_bert.output(0)],
                dtype=np.float32,
            )
            if hid.ndim == 3:
                hid = hid[0]
            hid = hid[:n, :]
            if not np.isfinite(hid).all():
                return np.zeros((1, 1024, T), dtype=np.float32)
            feats = [np.repeat(hid[i : i + 1], w2p_blank[i], axis=0) for i in range(len(w2p_blank))]
            out = np.concatenate(feats, axis=0).T[None, :, :].astype(np.float32)
            if out.shape[2] != T:
                return np.zeros((1, 1024, T), dtype=np.float32)
            return out
        except Exception as e:
            print(f"[mygo_ov] zh_bert infer warning: {e}", flush=True)
            return np.zeros((1, 1024, T), dtype=np.float32)

    def load(self):
        t0 = time.time()
        try:
            hps_path = os.path.join(self.model_dir, "config.json")
            enc_path = os.path.join(self.model_dir, "vits_enc_dp.onnx")
            flow_path = os.path.join(self.model_dir, "vits_flow.onnx")
            dec_path = os.path.join(self.model_dir, "vits_dec.onnx")

            with open(hps_path, "r", encoding="utf-8") as f:
                hps = json.load(f)
            self.sample_rate = int(hps["data"]["sampling_rate"])
            self.add_blank = bool(hps["data"].get("add_blank", True))
            self.hop_length = int(hps["data"].get("hop_length", 512))
            self.inter_channels = int(hps["model"].get("inter_channels", 192))
            self.gin_channels = int(hps["model"].get("gin_channels", 512))
            self.spk2id = {k: int(v) for k, v in hps["data"]["spk2id"].items()}

            print("[mygo_ov] warming jieba...", flush=True)
            _ = zh_frontend.g2p(zh_frontend.text_normalize("你好。"))

            print("[mygo_ov] loading enc_dp + flow on ORT CPU (4 threads)...", flush=True)
            so = ort.SessionOptions()
            so.intra_op_num_threads = 8
            so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
            self.sess_enc = ort.InferenceSession(
                enc_path, sess_options=so, providers=["CPUExecutionProvider"]
            )
            self.sess_flow = ort.InferenceSession(
                flow_path, sess_options=so, providers=["CPUExecutionProvider"]
            )

            print("[mygo_ov] initializing OpenVINO for vits_dec...", flush=True)
            import openvino as ov

            core = ov.Core()
            avail = list(core.available_devices)
            print(f"[mygo_ov] OpenVINO devices={avail}", flush=True)

            # Prefer AMD dGPU (gfx/radeon) over Intel iGPU; OV names them GPU.0/GPU.1...
            gpu_dev = None
            for d in avail:
                if not d.startswith("GPU"):
                    continue
                try:
                    name = str(core.get_property(d, "FULL_DEVICE_NAME")).lower()
                except Exception:
                    name = ""
                if any(k in name for k in ("gfx", "amd", "radeon")):
                    gpu_dev = d
                    break
            if gpu_dev is None:
                for d in avail:
                    if d.startswith("GPU"):
                        gpu_dev = d
                        break
            print(f"[mygo_ov] picked GPU device: {gpu_dev}", flush=True)

            # NOTE: do NOT set CACHE_DIR here — the OV AMD GPU plugin (gfx1100)
            # hard-crashes ('utf-8' codec / native segfault) when reading or
            # writing its compile cache. Fresh compile each start costs ~19s.
            model = core.read_model(dec_path)
            want_gpu = self.requested_device in ("AUTO", "GPU") and gpu_dev is not None

            compiled = False
            if want_gpu:
                try:
                    model_gpu = core.read_model(dec_path)
                    model_gpu.reshape(
                        {
                            "z": [1, self.inter_channels, self.static_ty],
                            "g": [1, self.gin_channels, 1],
                        }
                    )
                    print(
                        f"[mygo_ov] compiling static vits_dec (Ty={self.static_ty}) on {gpu_dev} FP32...",
                        flush=True,
                    )
                    self.ov_dec = core.compile_model(
                        model_gpu,
                        gpu_dev,
                        {
                            "INFERENCE_PRECISION_HINT": "f32",
                            "PERFORMANCE_HINT": "LATENCY",
                        },
                    )
                    self.active_device = "GPU"
                    self.use_static_gpu = True
                    compiled = True
                except Exception as ge:
                    print(f"[mygo_ov] GPU compile failed, falling back to CPU: {ge}", flush=True)

            if not compiled:
                print("[mygo_ov] compiling dynamic vits_dec on CPU FP32 (4 threads)...", flush=True)
                self.ov_dec = core.compile_model(
                    model,
                    "CPU",
                    {
                        "INFERENCE_PRECISION_HINT": "f32",
                        "INFERENCE_NUM_THREADS": "4",
                    },
                )
                self.active_device = "CPU"
                self.use_static_gpu = False

            # Optional real Chinese RoBERTa BERT (OpenVINO GPU FP16 / CPU FP32)
            self._load_bert(ov, avail, want_gpu, gpu_dev)

            # Warmup once
            _ = self._synth_one("你好。", self.default_speaker, self.default_length_scale)

            self.ready = True
            self.error = None
            print(
                f"[mygo_ov] READY in {time.time() - t0:.2f}s device={self.active_device} "
                f"bert={self.bert_device} static_ty={self.static_ty if self.use_static_gpu else 0} "
                f"spk={self.default_speaker}",
                flush=True,
            )
        except Exception as e:
            self.error = str(e)
            self.ready = False
            print(f"[mygo_ov] LOAD ERROR: {e}", flush=True)

    def _run_dec(self, z, g):
        y_len = z.shape[2]
        if self.use_static_gpu:
            z_pad = np.zeros((1, self.inter_channels, self.static_ty), dtype=np.float32)
            z_pad[:, :, :y_len] = z
            res = self.ov_dec([z_pad, g])
            audio = np.asarray(res[self.ov_dec.output(0)], dtype=np.float32)[0, 0]
            return audio[: y_len * self.hop_length]
        else:
            res = self.ov_dec([z, g])
            return np.asarray(res[self.ov_dec.output(0)], dtype=np.float32)[0, 0]

    def _synth_one(self, text, speaker, length_scale, depth=0):
        phone, tone, language, norm_text, w2p_blank = clean_and_encode_zh(
            text, add_blank=self.add_blank
        )
        if not phone:
            return np.zeros((0,), dtype=np.float32)

        sid_val = self.spk2id.get(speaker, self.spk2id.get(self.default_speaker, 64))
        sid = np.array([sid_val], dtype=np.int64)
        T = len(phone)
        x = np.array([phone], dtype=np.int64)
        x_lengths = np.array([T], dtype=np.int64)
        tone_arr = np.array([tone], dtype=np.int64)
        lang_arr = np.array([language], dtype=np.int64)
        zeros_b = np.zeros((1, 1024, T), dtype=np.float32)
        zh_bert = self._compute_zh_bert(norm_text, w2p_blank, T)

        m_p, logs_p, x_mask, logw, g = self.sess_enc.run(
            None,
            {
                "x": x,
                "x_lengths": x_lengths,
                "sid": sid,
                "tone": tone_arr,
                "language": lang_arr,
                "bert": zh_bert,
                "ja_bert": zeros_b,
                "en_bert": zeros_b,
            },
        )
        w = np.exp(logw) * x_mask * float(length_scale)
        w_ceil = np.ceil(w)
        y_len = max(1, int(np.sum(w_ceil)))

        if self.use_static_gpu and y_len > self.static_ty:
            if depth < 4 and len(text) > 2:
                parts = split_text_halves(text)
                if len(parts) > 1:
                    chunks = [
                        self._synth_one(p, speaker, length_scale, depth + 1)
                        for p in parts
                        if p
                    ]
                    return join_audio_chunks(chunks, sr=self.sample_rate)
            y_len = self.static_ty

        y_mask = np.ones((1, 1, y_len), dtype=np.float32)
        attn_mask = (x_mask[:, :, None, :] * y_mask[:, :, :, None]).astype(np.float32)
        attn = generate_path_np(w_ceil, attn_mask).squeeze(1)

        m_p_y = np.matmul(attn, m_p.transpose(0, 2, 1)).transpose(0, 2, 1)
        logs_p_y = np.matmul(attn, logs_p.transpose(0, 2, 1)).transpose(0, 2, 1)
        z_p = (
            m_p_y
            + np.random.randn(*m_p_y.shape).astype(np.float32)
            * np.exp(logs_p_y)
            * self.default_noise_scale
        ).astype(np.float32)

        # Flow runs on exact unpadded length (no Transformer attention padding leak)
        z = self.sess_flow.run(None, {"z_p": z_p, "y_mask": y_mask, "g": g})[0]
        return self._run_dec(z, g)

    def synthesize(self, text, speaker=None, length_scale=None, req_gen=None):
        spk = speaker if speaker in self.spk2id else self.default_speaker
        ls = float(length_scale) if length_scale is not None else self.default_length_scale
        with self.lock:
            if req_gen is not None and req_gen != self.cancel_gen:
                return None, 0.0
            t0 = time.time()
            audio = self._synth_one(text, spk, ls)
            if self.clarity_db > 0.0 and audio is not None and len(audio) > 0:
                audio = apply_vocal_clarity(audio, sr=self.sample_rate, gain_db=self.clarity_db)
            elapsed = time.time() - t0
            return audio, elapsed


ENGINE = MygoOvEngine(SERVER_CFG, MODEL_DIR)


class Handler(BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):
        pass

    def _send_json(self, code, payload):
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        try:
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        except (ConnectionAbortedError, BrokenPipeError, ConnectionResetError):
            pass

    def do_GET(self):
        if self.path.startswith("/health"):
            self._send_json(
                200,
                {
                    "ok": True,
                    "ready": ENGINE.ready,
                    "engine": "mygo_ov",
                    "device": ENGINE.active_device,
                    "use_bert": bool(ENGINE.ov_bert is not None),
                    "bert_device": ENGINE.bert_device,
                    "speaker": ENGINE.default_speaker,
                    "sample_rate": ENGINE.sample_rate,
                    "static_ty": ENGINE.static_ty if ENGINE.use_static_gpu else 0,
                    "pipeline": "split_flow_cpu_dec_ov",
                    "error": ENGINE.error,
                },
            )
            return
        self._send_json(404, {"ok": False, "error": "not found"})

    def do_POST(self):
        if self.path.startswith("/cancel"):
            ENGINE.cancel_gen += 1
            self._send_json(200, {"ok": True})
            return

        if self.path.startswith("/tts"):
            if not ENGINE.ready:
                self._send_json(503, {"ok": False, "error": ENGINE.error or "model loading"})
                return
            length = int(self.headers.get("Content-Length", "0") or 0)
            raw = self.rfile.read(length) if length > 0 else b"{}"
            try:
                data = json.loads(raw.decode("utf-8"))
            except Exception as e:
                self._send_json(400, {"ok": False, "error": f"bad json: {e}"})
                return

            text = str(data.get("text", "")).strip()
            if not text:
                self._send_json(400, {"ok": False, "error": "empty text"})
                return
            speaker = data.get("speaker")
            length_scale = data.get("length_scale")
            my_gen = ENGINE.cancel_gen

            try:
                audio, elapsed = ENGINE.synthesize(
                    text, speaker=speaker, length_scale=length_scale, req_gen=my_gen
                )
            except Exception as e:
                print(f"[mygo_ov] synth error: {e}", flush=True)
                self._send_json(500, {"ok": False, "error": str(e)})
                return

            if audio is None or audio.size == 0:
                self._send_json(204, {"ok": False, "error": "cancelled or empty"})
                return

            dur = float(len(audio)) / float(ENGINE.sample_rate)
            rtf = elapsed / dur if dur > 0 else 0.0
            print(
                f"[mygo_ov] dev={ENGINE.active_device} bert={ENGINE.bert_device} dur={dur:.2f}s el={elapsed:.3f}s rtf={rtf:.3f} text={text[:40]}",
                flush=True,
            )
            wav_bytes = pcm_to_wav_bytes(audio, ENGINE.sample_rate)
            try:
                self.send_response(200)
                self.send_header("Content-Type", "audio/wav")
                self.send_header("Content-Length", str(len(wav_bytes)))
                self.send_header("X-Audio-Duration", f"{dur:.3f}")
                self.send_header("X-Synth-Elapsed", f"{elapsed:.3f}")
                self.send_header("X-RTF", f"{rtf:.3f}")
                self.end_headers()
                self.wfile.write(wav_bytes)
            except (ConnectionAbortedError, BrokenPipeError, ConnectionResetError):
                pass
            return

        self._send_json(404, {"ok": False, "error": "not found"})


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=int(SERVER_CFG.get("port", 18765)))
    parser.add_argument("--host", default="127.0.0.1")
    args = parser.parse_args()

    loader = threading.Thread(target=ENGINE.load, daemon=True)
    loader.start()

    server = ThreadingHTTPServer((args.host, args.port), Handler)
    print(f"[mygo_ov] listening on http://{args.host}:{args.port}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
