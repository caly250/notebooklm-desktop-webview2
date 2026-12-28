# NotebookLM Desktop (WebView2)

An ultra-lightweight (~85 KB EXE), native Windows frameless desktop wrapper for **Google NotebookLM** built with C# WinForms + Microsoft Edge WebView2, with optional local **ZipVoice** auto-read TTS.

> Unofficial community tool. Not affiliated with or endorsed by Google.

## Why?

- **Edge / Chrome PWA** adds a forced dark title bar (`theme_color`) on NotebookLM and doesn't ship `window-controls-overlay` (WCO).
- **F11 fullscreen** hides the title bar, but also hides the Windows taskbar / Dock.
- **Electron wrappers** (like [`GyaneshSamanta/NotebookLM-for-Windows`](https://github.com/GyaneshSamanta/NotebookLM-for-Windows)) ship a full Chromium bundle (~100–200+ MB).

This project uses the **system WebView2 Runtime** directly with a ~85 KB native `.exe` host — zero Electron, zero Python runtime required unless you enable local ZipVoice TTS.

## Features

- **Frameless native window** (`WM_NCCALCSIZE` + `WS_THICKFRAME`) with the extra title bar removed
- **Windows 11 Snap Layouts** preserved (drag to top edge, `Win + Z`, Aero Snap, rounded corners, shadow)
- **Taskbar / Dock stays visible** on maximize (`WorkingArea`)
- **Trusted-Types-safe window controls** (`—`, `□`, `×`) injected into the top-level document only (never duplicated inside popups/iframes) via pure DOM / SVG (zero `innerHTML`)
- **Local ZipVoice Auto-Read (Optional)** — speaker toggle button in the top bar automatically watches new NotebookLM chat replies and reads them aloud sentence-by-sentence via a local CPU `sherpa-onnx` ZipVoice sidecar
- **Drag blank space in the top bar** to move the window (native Win32 `WM_NCLBUTTONDOWN`), double-click blank space to maximize/restore
- **Per-Monitor DPI Awareness v2** for sharp rendering on HiDPI displays (125% / 150% / 200%)
- **Built-in localhost debug port (`127.0.0.1:18766`)** for inspecting live app state, TTS logs, and DOM reply selectors (`/debug/status`, `/debug/replies`, `/debug/tts_speak`, `/debug/tts_stop`)
- **Persistent login** stored locally under `./profile` (gitignored)
- **Standalone app identity** (`SetCurrentProcessExplicitAppUserModelID`) so the taskbar / Dock displays the EXE's own icon

## Build

Requires Windows 10/11, the built-in .NET Framework 4.x `csc.exe`, and the Microsoft Edge WebView2 Runtime.

1. Place the following x64 files next to `NotebookLM.cs` (from NuGet package `Microsoft.Web.WebView2`):
   - `Microsoft.Web.WebView2.Core.dll`
   - `Microsoft.Web.WebView2.WinForms.dll`
   - `WebView2Loader.dll`
2. Optionally place your own `notebooklm.ico` next to `NotebookLM.cs` so it gets embedded into `NotebookLM.exe`.
3. Run:
   ```powershell
   .\build.ps1 -CreateDesktopShortcut
   ```

## Optional: Local Auto-Read TTS (Rust `gpt-sovits-onnx-rs` or Python ZipVoice)

Model weights are **not** committed to git. Two local CPU backends are supported with automatic 1-ahead pre-fetch pipelining:

### Option A: Rust `gpt-sovits-onnx-rs` (`V2Pro-mobile`, recommended for anime voice cloning)
- **Fastest way**: Download the prebuilt zip from [GitHub Releases (`v0.2.0`)](https://github.com/caly250/notebooklm-desktop-webview2/releases/tag/v0.2.0) (already includes `NotebookLM.exe`, WebView2 DLLs, and statically-linked `gsv_http_server.exe` — no Rust or Python required!).
- Run the one-click model downloader (auto-detects Windows system proxy):
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\tts\setup_gsv_rs.ps1
  ```
- Place your own 3–10s mono WAV at `tts\ref.wav` and update `ref_text` / `ref_lang` in `tts\config.json` (gitignored, generated from `tts\config.example.json`).
- *(To build from source instead, compile [`tts/gsv_http_server.rs`](tts/gsv_http_server.rs) inside [`bailu-dev/gpt-sovits-onnx-rs`](https://github.com/bailu-dev/gpt-sovits-onnx-rs) and place `gsv_http_server.exe` under `tts/`.)*

### Option B: Python ZipVoice (Fallback)
Run the setup script once on any Windows PC (requires Python 3.9+):

```powershell
powershell -ExecutionPolicy Bypass -File .\tts\setup_zipvoice.ps1
```

This creates `tts\.venv`, installs `sherpa-onnx` and `numpy`, and downloads `sherpa-onnx-zipvoice-distill-int8-zh-en-emilia` + `vocos_24khz.onnx` from official `k2-fsa/sherpa-onnx` GitHub Releases.

To customize the voice, place a mono WAV file at `tts\ref.wav` and create `tts\config.json` (gitignored):

```json
{
  "ref_wav": "ref.wav",
  "ref_text": "exact transcript of ref.wav",
  "num_steps": 4,
  "speed": 1.0,
  "port": 18765
}
```

### Option C (Fastest on Intel Arc / XPU): OpenVINO Bert-VITS2 v2.3 (`mygo_ov`)
Non-autoregressive split pipeline achieving **`RTF ≈ 0.50–0.65`** (faster than real-time, 44.1 kHz) on Intel Arc integrated GPU with automatic CPU fallback and zero PyTorch / Transformers / BERT downloads:
- `vits_enc_dp.onnx` + `vits_flow.onnx` run on ONNX Runtime CPU (4 threads, dynamic exact length — avoids Transformer attention zero-padding leaks).
- `vits_dec.onnx` (pure HiFi-GAN Conv1d/ConvTranspose1d vocoder) runs static `Ty=448` on OpenVINO **GPU FP32** (or CPU FP32 fallback when no Intel GPU is available).
- Pure-`ZH` (`lang_id=0`) frontend with crisp Chinese letter spelling for short ASCII acronyms (`A–E`, `CPU`, `GPU`, `PDF`, etc.) and `NOTEBOOKLM` -> `笔记本`.
- Copy `tts/config.mygo_ov.example.json` to `tts/config.json` (gitignored), place exported ONNX models + `text/` helpers under `tts/mygo_v23/`, and run Python 3.10+ with `openvino`, `onnxruntime`, `numpy`, `jieba`, `pypinyin`, `cn2an` (either in your environment or isolated inside `tts/_pydeps/`).

## 中文简介

一个超轻量的 Windows 原生无边框 NotebookLM 桌面壳（C# + 系统自带 Edge WebView2，编译后 EXE 仅约 85 KB，无需 Electron）。

- 去掉 Edge PWA 讨厌的黑色顶栏，同时保留底部任务栏 / Dock 栏；
- 使用纯 DOM / SVG（无 `innerHTML`，兼容 Google Trusted Types CSP）将最小化 / 最大化 / 关闭按钮融入顶栏右侧，**且仅注入顶层窗口，修复头像弹窗等 iframe 内重复显示金刚键的问题**；
- 内置可选 **ZipVoice 本地离线自动朗读**（CPU 运行，无需显卡）：顶栏右侧新增喇叭开关按钮，新回复输出完成后自动拆句朗读；
- 附带一键部署脚本 `tts/setup_zipvoice.ps1`，在任何兼容机上拉下仓库即可自动安装依赖并下载模型；
- 支持拖动顶栏空白处移动窗口、双击最大化/还原；
- 保留 Windows 11 原生顶部悬停分屏布局（Snap Layouts）、圆角阴影与 `Win + Z`；
- 开启 Per-Monitor DPI Awareness v2，高分屏渲染清晰锐利；
- 登录态保存在本地 `./profile` 目录（已被 `.gitignore` 排除，不会上传）。

> 注意：仓库不包含任何个人登录数据、缓存、模型权重、自定义参考音频或第三方品牌图标文件。

## License

Licensed under the **GNU Affero General Public License v3.0 (AGPL-3.0)**. See [LICENSE](LICENSE).
