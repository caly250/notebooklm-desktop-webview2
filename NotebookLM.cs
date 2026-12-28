using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Media;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

static class NativeMethods {
    public const int WM_NCLBUTTONDOWN = 0x00A1;
    public const int WM_SETICON = 0x0080;
    public const int WM_NCCALCSIZE = 0x0083;
    public const int WM_NCHITTEST = 0x0084;
    public const int WS_CAPTION = 0x00C00000;
    public const int WS_THICKFRAME = 0x00040000;
    public const int WS_SYSMENU = 0x00080000;
    public const int WS_MINIMIZEBOX = 0x00020000;
    public const int WS_MAXIMIZEBOX = 0x00010000;
    public const int SM_CXSIZEFRAME = 32;
    public const int SM_CYSIZEFRAME = 33;
    public const int SM_CXPADDEDBORDER = 92;
    public const int HTCAPTION = 2;
    public const int HTLEFT = 10;
    public const int HTRIGHT = 11;
    public const int HTTOP = 12;
    public const int HTTOPLEFT = 13;
    public const int HTTOPRIGHT = 14;
    public const int HTBOTTOM = 15;
    public const int HTBOTTOMLEFT = 16;
    public const int HTBOTTOMRIGHT = 17;
    public const int ICON_SMALL = 0;
    public const int ICON_BIG = 1;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWCP_ROUND = 2;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SetCurrentProcessExplicitAppUserModelID(string AppID);

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NCCALCSIZE_PARAMS {
        public RECT rgrc0, rgrc1, rgrc2;
        public IntPtr lppos;
    }
}

class TtsManager : IDisposable {
    private readonly string appDir;
    private readonly string ttsDir;
    private readonly string serverScript;
    private readonly Action<bool> onSpeakingChanged;
    private readonly int port;
    private readonly string pythonExe;
    private readonly object syncLock = new object();

    private Process serverProc;
    private CancellationTokenSource speakCts;
    private SoundPlayer activePlayer;
    private int speakGeneration;

    public TtsManager(string appDir, Action<bool> onSpeakingChanged) {
        this.appDir = appDir;
        this.ttsDir = Path.Combine(appDir, "tts");
        this.serverScript = Path.Combine(ttsDir, "zipvoice_server.py");
        this.onSpeakingChanged = onSpeakingChanged;
        this.port = 18765;
        this.pythonExe = "";

        string cfgPath = Path.Combine(ttsDir, "config.json");
        if (File.Exists(cfgPath)) {
            try {
                string json = File.ReadAllText(cfgPath, Encoding.UTF8);
                Match mp = Regex.Match(json, @"""port""\s*:\s*(\d+)");
                if (mp.Success) {
                    int parsed;
                    if (int.TryParse(mp.Groups[1].Value, out parsed) && parsed > 0 && parsed < 65536) {
                        this.port = parsed;
                    }
                }
                Match mpy = Regex.Match(json, @"""python_exe""\s*:\s*""([^""]+)""");
                if (mpy.Success) {
                    this.pythonExe = mpy.Groups[1].Value.Replace(@"\\", @"\");
                }
            } catch {}
        }
    }

    private string ResolvePythonExe() {
        if (!string.IsNullOrWhiteSpace(pythonExe) && File.Exists(pythonExe)) {
            return pythonExe;
        }
        string[] candidates = new[] {
            Path.Combine(ttsDir, @".venv\Scripts\python.exe"),
            Path.Combine(ttsDir, @"python\python.exe"),
        };
        foreach (string c in candidates) {
            if (File.Exists(c)) return c;
        }
        try {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(';')) {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string cand = Path.Combine(dir.Trim(), "python.exe");
                if (File.Exists(cand)) return cand;
            }
        } catch {}
        return null;
    }

    public void EnsureServerStarted() {
        if (!File.Exists(serverScript)) return;
        lock (syncLock) {
            if (serverProc != null) {
                try {
                    if (!serverProc.HasExited) return;
                } catch {}
                serverProc = null;
            }
            if (IsServerReachable(400)) return;

            string py = ResolvePythonExe();
            if (string.IsNullOrEmpty(py)) return;

            try {
                var psi = new ProcessStartInfo {
                    FileName = py,
                    Arguments = "\"" + serverScript + "\" --port " + port,
                    WorkingDirectory = ttsDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false
                };
                serverProc = Process.Start(psi);
            } catch {}
        }
    }

    private bool IsServerReachable(int timeoutMs) {
        try {
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/health");
            req.Method = "GET";
            req.Timeout = timeoutMs;
            using (var resp = (HttpWebResponse)req.GetResponse()) {
                return resp.StatusCode == HttpStatusCode.OK;
            }
        } catch {
            return false;
        }
    }

    private bool WaitUntilReady(int maxWaitMs, CancellationToken token) {
        int waited = 0;
        while (waited < maxWaitMs && !token.IsCancellationRequested) {
            try {
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/health");
                req.Method = "GET";
                req.Timeout = 1000;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) {
                    string body = sr.ReadToEnd();
                    if (body.Contains("\"ready\": true") || body.Contains("\"ready\":true")) {
                        return true;
                    }
                    if (body.Contains("\"error\": \"") || body.Contains("\"error\":\"")) {
                        return false;
                    }
                }
            } catch {}
            Thread.Sleep(500);
            waited += 500;
        }
        return false;
    }

    public void Stop() {
        CancellationTokenSource oldCts = null;
        SoundPlayer oldPlayer = null;
        lock (syncLock) {
            speakGeneration++;
            oldCts = speakCts;
            speakCts = null;
            oldPlayer = activePlayer;
            activePlayer = null;
        }
        try { if (oldCts != null) oldCts.Cancel(); } catch {}
        try { if (oldPlayer != null) oldPlayer.Stop(); } catch {}
        NotifySpeaking(false);
    }

    public void Speak(string text) {
        if (string.IsNullOrWhiteSpace(text)) return;
        EnsureServerStarted();

        List<string> chunks = SplitSentences(text);
        if (chunks.Count == 0) return;

        CancellationTokenSource cts = new CancellationTokenSource();
        CancellationTokenSource prevCts = null;
        SoundPlayer prevPlayer = null;
        int myGen;

        lock (syncLock) {
            myGen = ++speakGeneration;
            prevCts = speakCts;
            speakCts = cts;
            prevPlayer = activePlayer;
            activePlayer = null;
        }
        try { if (prevCts != null) prevCts.Cancel(); } catch {}
        try { if (prevPlayer != null) prevPlayer.Stop(); } catch {}

        Task.Run(() => {
            bool notified = false;
            try {
                if (!WaitUntilReady(20000, cts.Token)) return;

                foreach (string chunk in chunks) {
                    if (cts.Token.IsCancellationRequested) break;
                    byte[] wavBytes = RequestTtsWav(chunk, cts.Token);
                    if (wavBytes == null || wavBytes.Length <= 44 || cts.Token.IsCancellationRequested) continue;

                    if (!notified) {
                        notified = true;
                        NotifySpeaking(true);
                    }

                    using (var ms = new MemoryStream(wavBytes))
                    using (var player = new SoundPlayer(ms)) {
                        lock (syncLock) {
                            if (cts.Token.IsCancellationRequested || myGen != speakGeneration) break;
                            activePlayer = player;
                        }
                        try {
                            player.PlaySync();
                        } catch {}
                        lock (syncLock) {
                            if (activePlayer == player) activePlayer = null;
                        }
                    }
                }
            } catch {} finally {
                bool shouldReset = false;
                lock (syncLock) {
                    if (myGen == speakGeneration) {
                        activePlayer = null;
                        shouldReset = true;
                    }
                }
                if (shouldReset) NotifySpeaking(false);
                cts.Dispose();
            }
        });
    }

    private void NotifySpeaking(bool speaking) {
        try {
            if (onSpeakingChanged != null) onSpeakingChanged(speaking);
        } catch {}
    }

    private byte[] RequestTtsWav(string text, CancellationToken token) {
        if (token.IsCancellationRequested) return null;
        try {
            string payload = "{\"text\":\"" + JsonEscape(text) + "\"}";
            byte[] body = Encoding.UTF8.GetBytes(payload);
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/tts");
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.ContentLength = body.Length;
            req.Timeout = 45000;
            req.ReadWriteTimeout = 45000;
            using (var rs = req.GetRequestStream()) {
                rs.Write(body, 0, body.Length);
            }
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var ms = new MemoryStream()) {
                byte[] buf = new byte[8192];
                int read;
                while ((read = s.Read(buf, 0, buf.Length)) > 0) {
                    if (token.IsCancellationRequested) return null;
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
        } catch {
            return null;
        }
    }

    private static string JsonEscape(string s) {
        var sb = new StringBuilder(s.Length + 16);
        foreach (char c in s) {
            switch (c) {
                case '\\': sb.Append(@"\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.AppendFormat(@"\u{0:x4}", (int)c);
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    private static List<string> SplitSentences(string text) {
        var result = new List<string>();
        string cleaned = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        if (cleaned.Length == 0) return result;

        // Limit maximum read length to avoid excessively long monologue queues
        if (cleaned.Length > 2000) {
            cleaned = cleaned.Substring(0, 2000);
        }

        string[] parts = Regex.Split(cleaned, @"(?<=[。！？!?；;\n])");
        var current = new StringBuilder();
        foreach (string raw in parts) {
            string p = raw.Trim();
            if (p.Length == 0) continue;
            if (current.Length > 0 && current.Length + p.Length > 100) {
                result.Add(current.ToString().Trim());
                current.Clear();
            }
            if (p.Length > 120) {
                for (int i = 0; i < p.Length; i += 100) {
                    result.Add(p.Substring(i, Math.Min(100, p.Length - i)).Trim());
                }
            } else {
                if (current.Length > 0) current.Append(" ");
                current.Append(p);
            }
        }
        if (current.Length > 0) result.Add(current.ToString().Trim());
        return result;
    }

    public void Dispose() {
        Stop();
        lock (syncLock) {
            if (serverProc != null) {
                try {
                    if (!serverProc.HasExited) serverProc.Kill();
                } catch {}
                try { serverProc.Dispose(); } catch {}
                serverProc = null;
            }
        }
    }
}

class MainForm : Form {
    private readonly WebView2 webView;
    private readonly string profileDir;
    private readonly string iconPath;
    private readonly TtsManager tts;
    private const string TargetUrl = "https://notebooklm.google.com/";
    private const int ResizeBorder = 6;

    // Trusted-Types-safe JS: zero innerHTML, native DOM/SVG creation only.
    // Top-level window guard prevents injecting duplicate controls into iframes/popups.
    private const string InjectJs = @"
(function () {
    if (window !== window.top) return;

    const BAR_ID = 'nlm-wco-bar';
    const STYLE_ID = 'nlm-wco-style';
    const SVG_NS = 'http://www.w3.org/2000/svg';
    const BAR_WIDTH = 140;
    const SAFE_GAP = 10;
    const TOP_DRAG_HEIGHT = 64;
    const TTS_KEY = 'nlm_tts_auto';

    function isTtsEnabled() {
        try {
            const v = localStorage.getItem(TTS_KEY);
            return v === null ? true : v === '1';
        } catch (e) {
            return true;
        }
    }

    function setTtsEnabled(enabled) {
        try { localStorage.setItem(TTS_KEY, enabled ? '1' : '0'); } catch (e) {}
        const btn = document.getElementById('nlm-tts-btn');
        if (btn) {
            btn.setAttribute('data-enabled', enabled ? '1' : '0');
            btn.title = enabled ? '自动朗读：开（点击关闭）' : '自动朗读：关（点击开启）';
            btn.setAttribute('aria-label', btn.title);
            syncTtsIcon(btn, enabled);
        }
        if (!enabled) post('tts_stop');
    }

    function post(msg) {
        try {
            if (window.chrome && window.chrome.webview) {
                window.chrome.webview.postMessage(msg);
            }
        } catch (e) {}
    }

    function isDarkColor(rgbStr) {
        if (!rgbStr) return false;
        const m = rgbStr.match(/rgba?\((\d+),\s*(\d+),\s*(\d+)(?:,\s*([\d.]+))?\)/);
        if (!m) return false;
        const a = m[4] === undefined ? 1 : parseFloat(m[4]);
        if (a < 0.2) return false;
        const r = parseInt(m[1], 10), g = parseInt(m[2], 10), b = parseInt(m[3], 10);
        return (0.2126 * r + 0.7152 * g + 0.0722 * b) < 128;
    }

    function getPageBg() {
        for (const el of [document.body, document.documentElement]) {
            if (!el) continue;
            const bg = getComputedStyle(el).backgroundColor;
            if (bg && bg !== 'rgba(0, 0, 0, 0)' && bg !== 'transparent') return bg;
        }
        return 'rgb(255, 255, 255)';
    }

    function updateTheme() {
        try {
            const bar = document.getElementById(BAR_ID);
            if (!bar) return;
            const bg = getPageBg();
            bar.setAttribute('data-theme', isDarkColor(bg) ? 'dark' : 'light');
            bar.style.backgroundColor = bg;
        } catch (e) {}
    }

    function makeSvg(children, size) {
        const s = size || 12;
        const svg = document.createElementNS(SVG_NS, 'svg');
        svg.setAttribute('viewBox', '0 0 12 12');
        svg.setAttribute('width', String(s));
        svg.setAttribute('height', String(s));
        svg.setAttribute('fill', 'none');
        svg.setAttribute('stroke', 'currentColor');
        svg.setAttribute('stroke-width', '1.25');
        svg.setAttribute('stroke-linecap', 'round');
        svg.setAttribute('stroke-linejoin', 'round');
        svg.setAttribute('aria-hidden', 'true');
        svg.style.pointerEvents = 'none';
        for (const [tag, attrs] of children) {
            const el = document.createElementNS(SVG_NS, tag);
            for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, String(v));
            svg.appendChild(el);
        }
        return svg;
    }

    function syncTtsIcon(btn, enabled) {
        while (btn.firstChild) btn.removeChild(btn.firstChild);
        if (enabled) {
            btn.appendChild(makeSvg([
                ['polygon', { points: '1.8,4.5 4.2,4.5 6.8,2.2 6.8,9.8 4.2,7.5 1.8,7.5', fill: 'currentColor', stroke: 'none' }],
                ['path', { d: 'M8.5,4.1 C9.5,5.1 9.5,6.9 8.5,7.9' }],
                ['path', { d: 'M10.1,2.6 C11.8,4.3 11.8,7.7 10.1,9.4' }],
            ], 13));
        } else {
            btn.appendChild(makeSvg([
                ['polygon', { points: '1.8,4.5 4.2,4.5 6.8,2.2 6.8,9.8 4.2,7.5 1.8,7.5', fill: 'currentColor', stroke: 'none', opacity: '0.55' }],
                ['line', { x1: 8.3, y1: 4.3, x2: 11.0, y2: 7.7 }],
                ['line', { x1: 11.0, y1: 4.3, x2: 8.3, y2: 7.7 }],
            ], 13));
        }
    }

    window.__nlmTtsSetSpeaking = function (speaking) {
        const btn = document.getElementById('nlm-tts-btn');
        if (btn) btn.setAttribute('data-speaking', speaking ? '1' : '0');
    };

    function ensureStyle() {
        if (document.getElementById(STYLE_ID)) return;
        const style = document.createElement('style');
        style.id = STYLE_ID;
        style.textContent = [
            `#${BAR_ID} {`,
            '  position: fixed;',
            '  top: 0;',
            '  right: 0;',
            `  width: ${BAR_WIDTH}px;`,
            '  height: 64px;',
            '  display: flex;',
            '  align-items: center;',
            '  justify-content: flex-end;',
            '  gap: 1px;',
            '  padding: 0 6px 0 6px;',
            '  box-sizing: border-box;',
            '  z-index: 2147483647;',
            '  font-family: ""Segoe UI"", system-ui, -apple-system, sans-serif;',
            '  user-select: none;',
            '  pointer-events: auto;',
            '}',
            `#${BAR_ID}[data-theme=""light""] { color: #202124; }`,
            `#${BAR_ID}[data-theme=""dark""] { color: #e8eaed; }`,
            `#${BAR_ID} .nlm-wco-btn {`,
            '  width: 30px;',
            '  height: 28px;',
            '  border: none;',
            '  border-radius: 6px;',
            '  background: transparent;',
            '  color: inherit;',
            '  display: inline-flex;',
            '  align-items: center;',
            '  justify-content: center;',
            '  cursor: pointer;',
            '  padding: 0;',
            '  outline: none;',
            '  transition: background-color 0.12s ease, color 0.12s ease, opacity 0.12s ease;',
            '}',
            `#${BAR_ID}[data-theme=""light""] .nlm-wco-btn:hover { background: rgba(32, 33, 36, 0.08); }`,
            `#${BAR_ID}[data-theme=""dark""] .nlm-wco-btn:hover { background: rgba(255, 255, 255, 0.14); }`,
            `#${BAR_ID} .nlm-wco-btn.nlm-close:hover { background: #e81123 !important; color: #ffffff !important; }`,
            `#${BAR_ID} #nlm-tts-btn[data-enabled=""0""] { opacity: 0.55; }`,
            `#${BAR_ID} #nlm-tts-btn[data-speaking=""1""] { color: #1a73e8; background: rgba(26, 115, 232, 0.12); }`,
            `#${BAR_ID}[data-theme=""dark""] #nlm-tts-btn[data-speaking=""1""] { color: #8ab4f8; background: rgba(138, 180, 248, 0.18); }`,
            `#${BAR_ID}::before {`,
            '  content: """";',
            '  width: 1px;',
            '  height: 18px;',
            '  margin-right: 4px;',
            '  opacity: 0.16;',
            '  background: currentColor;',
            '}',
        ].join('\n');

        if (/notebook(lm)?\.google\.com/i.test(location.hostname)) {
            const ogbRight = BAR_WIDTH + SAFE_GAP;
            style.textContent += '\n' + [
                '.boqOnegoogleliteOgbOneGoogleBar {',
                `  right: ${ogbRight}px !important;`,
                '}',
                'page-header > .container {',
                `  padding-right: ${BAR_WIDTH + 2}px !important;`,
                '  box-sizing: border-box !important;',
                '}',
                '@media (max-width: 850px) {',
                '  .welcome-page-navbar pro-badge,',
                '  .lumi-welcome-header-buttons nb-segmented-button-row {',
                '    display: none !important;',
                '  }',
                '}',
                '@media (max-width: 750px) {',
                '  .welcome-page-navbar .logo-text {',
                '    display: none !important;',
                '  }',
                '}',
            ].join('\n');
        }
        (document.head || document.documentElement).appendChild(style);
    }

    function reserveTopRightSpace() {
        if (!/notebook(lm)?\.google\.com/i.test(location.hostname) || !document.body) return;
        const bar = document.getElementById(BAR_ID);
        if (!bar) return;

        const ogb = document.querySelector('.boqOnegoogleliteOgbOneGoogleBar');
        if (ogb) {
            const r = ogb.getBoundingClientRect();
            if (r.height >= 40 && r.height <= 88) {
                bar.style.height = Math.round(r.height) + 'px';
            }
            return;
        }

        const headerBands = document.querySelectorAll('notebook-header, header, mat-toolbar, [role=""banner""]');
        for (const h of headerBands) {
            const r = h.getBoundingClientRect();
            if (r.top <= 8 && r.height >= 40 && r.height <= 88 && r.width >= window.innerWidth * 0.65) {
                bar.style.height = Math.round(r.height) + 'px';
                break;
            }
        }
    }

    function ensureBar() {
        try {
            ensureStyle();
        } catch (e) {}
        const host = document.documentElement || document.body;
        if (!host) return;

        let bar = document.getElementById(BAR_ID);
        if (!bar) {
            bar = document.createElement('div');
            bar.id = BAR_ID;
            bar.setAttribute('data-theme', 'light');
            bar.style.position = 'fixed';
            bar.style.top = '0';
            bar.style.right = '0';
            bar.style.width = BAR_WIDTH + 'px';
            bar.style.height = '64px';
            bar.style.display = 'flex';
            bar.style.alignItems = 'center';
            bar.style.justifyContent = 'flex-end';
            bar.style.zIndex = '2147483647';

            const btnTts = document.createElement('button');
            btnTts.id = 'nlm-tts-btn';
            btnTts.className = 'nlm-wco-btn nlm-tts';
            const en = isTtsEnabled();
            btnTts.setAttribute('data-enabled', en ? '1' : '0');
            btnTts.setAttribute('data-speaking', '0');
            btnTts.title = en ? '自动朗读：开（点击关闭）' : '自动朗读：关（点击开启）';
            btnTts.setAttribute('aria-label', btnTts.title);
            syncTtsIcon(btnTts, en);
            btnTts.addEventListener('click', (e) => {
                e.stopPropagation();
                setTtsEnabled(!isTtsEnabled());
            });

            const btnMin = document.createElement('button');
            btnMin.className = 'nlm-wco-btn nlm-min';
            btnMin.title = '最小化';
            btnMin.setAttribute('aria-label', '最小化');
            btnMin.appendChild(makeSvg([['line', { x1: 2, y1: 6.5, x2: 10, y2: 6.5 }]]));
            btnMin.addEventListener('click', (e) => { e.stopPropagation(); post('min'); });

            const btnMax = document.createElement('button');
            btnMax.className = 'nlm-wco-btn nlm-max';
            btnMax.title = '最大化 / 还原';
            btnMax.setAttribute('aria-label', '最大化 / 还原');
            btnMax.appendChild(makeSvg([['rect', { x: 2.2, y: 2.2, width: 7.6, height: 7.6, rx: 1 }]]));
            btnMax.addEventListener('click', (e) => { e.stopPropagation(); post('max'); });

            const btnClose = document.createElement('button');
            btnClose.className = 'nlm-wco-btn nlm-close';
            btnClose.title = '关闭';
            btnClose.setAttribute('aria-label', '关闭');
            btnClose.appendChild(makeSvg([
                ['line', { x1: 2.5, y1: 2.5, x2: 9.5, y2: 9.5 }],
                ['line', { x1: 9.5, y1: 2.5, x2: 2.5, y2: 9.5 }],
            ]));
            btnClose.addEventListener('click', (e) => { e.stopPropagation(); post('close'); });

            bar.appendChild(btnTts);
            bar.appendChild(btnMin);
            bar.appendChild(btnMax);
            bar.appendChild(btnClose);
            host.appendChild(bar);
        } else if (bar.parentElement !== host) {
            host.appendChild(bar);
        }

        updateTheme();
        try { reserveTopRightSpace(); } catch (e) {}
    }

    function isInteractive(target) {
        if (!target || !target.closest) return false;
        return Boolean(target.closest(
            'a, button, input, textarea, select, option, label, iframe, ' +
            '[role=""button""], [role=""link""], [role=""tab""], [role=""menuitem""], ' +
            '[role=""combobox""], [role=""searchbox""], [role=""option""], ' +
            '[contenteditable=""true""], .nlm-wco-btn, mat-form-field'
        ));
    }

    // --- Auto-read watcher for NotebookLM assistant replies ---
    if (!window.__nlmTtsWatcher && /notebook(lm)?\.google\.com/i.test(location.hostname)) {
        const REPLY_SELECTORS = [
            'chat-message .to-user-container',
            'chat-message .to-user-message-card-content',
            'chat-message .message-text-content',
            '.to-user-message-card-content',
            '.to-user-container .message-content'
        ];
        const seen = new WeakSet();
        let lastUrl = location.href;
        let baselineReady = false;
        let lastSpoken = '';
        let pendingEl = null;
        let pendingText = '';
        let stableTimer = null;

        function getReplyNodes() {
            for (const sel of REPLY_SELECTORS) {
                const list = document.querySelectorAll(sel);
                if (list && list.length > 0) return Array.from(list);
            }
            return [];
        }

        function extractCleanText(el) {
            if (!el) return '';
            const clone = el.cloneNode(true);
            const drop = clone.querySelectorAll(
                'button, mat-icon, .citation-marker, source-inline-chip, sup, [aria-hidden=""true""], [role=""button""], .action-buttons, .message-actions'
            );
            for (const d of drop) d.remove();
            return (clone.textContent || '')
                .replace(/\s+/g, ' ')
                .replace(/\s*([，。！？；：、,.!?;:])\s*/g, '$1')
                .trim();
        }

        function snapshotBaseline() {
            for (const node of getReplyNodes()) seen.add(node);
            baselineReady = true;
            pendingEl = null;
            pendingText = '';
            if (stableTimer) { clearTimeout(stableTimer); stableTimer = null; }
        }

        function checkReplies() {
            if (location.href !== lastUrl) {
                lastUrl = location.href;
                baselineReady = false;
                lastSpoken = '';
                post('tts_stop');
                setTimeout(snapshotBaseline, 1200);
                return;
            }
            const nodes = getReplyNodes();
            if (!baselineReady) {
                snapshotBaseline();
                return;
            }
            if (!isTtsEnabled() || nodes.length === 0) return;

            const latest = nodes[nodes.length - 1];
            if (seen.has(latest)) return;

            const txt = extractCleanText(latest);
            if (!txt || txt.length < 2) return;
            // Skip placeholder loading messages
            if (/^(正在思考|思考中|Thinking|Generating|Searching)/i.test(txt) && txt.length < 24) return;

            if (latest !== pendingEl || txt !== pendingText) {
                pendingEl = latest;
                pendingText = txt;
                if (stableTimer) clearTimeout(stableTimer);
                stableTimer = setTimeout(() => {
                    const finalTxt = extractCleanText(pendingEl);
                    seen.add(pendingEl);
                    pendingEl = null;
                    pendingText = '';
                    stableTimer = null;
                    if (!isTtsEnabled() || !finalTxt || finalTxt.length < 2) return;
                    if (finalTxt === lastSpoken) return;
                    lastSpoken = finalTxt;
                    post('tts_speak:' + finalTxt);
                }, 1400);
            }
        }

        const mo = new MutationObserver(() => checkReplies());
        function startObserve() {
            if (document.body) {
                mo.observe(document.body, { childList: true, subtree: true, characterData: true });
                setTimeout(snapshotBaseline, 1500);
            }
        }
        if (document.readyState === 'loading') {
            document.addEventListener('DOMContentLoaded', startObserve);
        } else {
            startObserve();
        }
        window.__nlmTtsWatcher = setInterval(checkReplies, 1200);

        document.addEventListener('keydown', (e) => {
            if (e.key === 'Escape') {
                const btn = document.getElementById('nlm-tts-btn');
                if (btn && btn.getAttribute('data-speaking') === '1') {
                    post('tts_stop');
                }
            }
        }, true);
    }

    if (!window.__nlmWcoDragBound) {
        window.__nlmWcoDragBound = true;

        document.addEventListener('mousedown', (e) => {
            if (e.button !== 0 || e.clientY > TOP_DRAG_HEIGHT) return;
            if (isInteractive(e.target)) return;
            const bar = document.getElementById(BAR_ID);
            if (bar && bar.contains(e.target)) return;
            e.preventDefault();
            post('drag');
        }, true);

        document.addEventListener('dblclick', (e) => {
            if (e.button !== 0 || e.clientY > TOP_DRAG_HEIGHT) return;
            if (isInteractive(e.target)) return;
            const bar = document.getElementById(BAR_ID);
            if (bar && bar.contains(e.target)) return;
            e.preventDefault();
            post('max');
        }, true);
    }

    ensureBar();
    document.addEventListener('DOMContentLoaded', ensureBar);
    window.addEventListener('load', () => {
        ensureBar();
        setTimeout(reserveTopRightSpace, 300);
        setTimeout(reserveTopRightSpace, 1000);
        setTimeout(reserveTopRightSpace, 2500);
    });
    window.addEventListener('resize', reserveTopRightSpace);

    if (!window.__nlmWcoObserver) {
        window.__nlmWcoObserver = setInterval(() => {
            ensureBar();
            reserveTopRightSpace();
        }, 1200);
    }
})();
";

    public MainForm() {
        string appDir = AppDomain.CurrentDomain.BaseDirectory;
        profileDir = Path.Combine(appDir, "profile");
        iconPath = Path.Combine(appDir, "notebooklm.ico");
        Directory.CreateDirectory(profileDir);

        tts = new TtsManager(appDir, SetSpeakingUi);

        Text = "NotebookLM";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1360, 860);
        MinimumSize = new Size(760, 520);
        BackColor = Color.FromArgb(240, 244, 249);
        ShowInTaskbar = true;
        ShowIcon = true;

        ApplyAppIcon();
        UpdateWorkingAreaBounds();

        webView = new WebView2 {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(240, 244, 249)
        };
        Controls.Add(webView);

        Load += async (s, e) => {
            Task.Run(() => tts.EnsureServerStarted());
            await InitWebViewAsync();
        };
        FormClosing += (s, e) => tts.Dispose();
        LocationChanged += (s, e) => UpdateWorkingAreaBounds();
        Resize += (s, e) => UpdateWorkingAreaBounds();
    }

    private void SetSpeakingUi(bool speaking) {
        try {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke((Action)(async () => {
                try {
                    if (webView != null && webView.CoreWebView2 != null) {
                        await webView.CoreWebView2.ExecuteScriptAsync(
                            "window.__nlmTtsSetSpeaking && window.__nlmTtsSetSpeaking(" + (speaking ? "true" : "false") + ");");
                    }
                } catch {}
            }));
        } catch {}
    }

    private void ApplyAppIcon() {
        try {
            Icon ico = File.Exists(iconPath)
                ? new Icon(iconPath)
                : Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (ico != null) {
                Icon = ico;
                if (IsHandleCreated) {
                    NativeMethods.SendMessage(Handle, NativeMethods.WM_SETICON, (IntPtr)NativeMethods.ICON_SMALL, ico.Handle);
                    NativeMethods.SendMessage(Handle, NativeMethods.WM_SETICON, (IntPtr)NativeMethods.ICON_BIG, ico.Handle);
                }
            }
        } catch {}
    }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        ApplyAppIcon();
        try {
            int pref = NativeMethods.DWMWCP_ROUND;
            NativeMethods.DwmSetWindowAttribute(Handle, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        } catch {}
    }

    private void UpdateWorkingAreaBounds() {
        try {
            MaximizedBounds = Screen.FromControl(this).WorkingArea;
        } catch {}
    }

    private async Task InitWebViewAsync() {
        try {
            var env = await CoreWebView2Environment.CreateAsync(null, profileDir);
            await webView.EnsureCoreWebView2Async(env);

            var core = webView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsZoomControlEnabled = true;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsStatusBarEnabled = false;

            core.WebMessageReceived += OnWebMessage;
            core.NewWindowRequested += OnNewWindowRequested;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(InjectJs);

            core.NavigationCompleted += async (s, e) => {
                try { await core.ExecuteScriptAsync(InjectJs); } catch {}
            };
            core.SourceChanged += async (s, e) => {
                try { await core.ExecuteScriptAsync(InjectJs); } catch {}
            };

            core.Navigate(TargetUrl);
        } catch (Exception ex) {
            MessageBox.Show("启动 NotebookLM 失败：\n" + ex.Message, "NotebookLM", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e) {
        string uri = e.Uri ?? "";
        if (uri.Contains("google.com") || uri.Contains("notebooklm.google.com") || uri.Contains("gstatic.com")) {
            e.Handled = true;
            webView.CoreWebView2.Navigate(uri);
            return;
        }
        try {
            e.Handled = true;
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        } catch {}
    }

    private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e) {
        string msg = "";
        try { msg = e.TryGetWebMessageAsString(); } catch { return; }
        if (string.IsNullOrEmpty(msg)) return;

        if (msg.StartsWith("tts_speak:", StringComparison.Ordinal)) {
            tts.Speak(msg.Substring("tts_speak:".Length));
            return;
        }

        switch (msg) {
            case "tts_stop":
                tts.Stop();
                break;
            case "drag":
                NativeMethods.ReleaseCapture();
                NativeMethods.PostMessage(Handle, NativeMethods.WM_NCLBUTTONDOWN, (IntPtr)NativeMethods.HTCAPTION, IntPtr.Zero);
                break;
            case "min":
                WindowState = FormWindowState.Minimized;
                break;
            case "max":
                UpdateWorkingAreaBounds();
                WindowState = WindowState == FormWindowState.Maximized
                    ? FormWindowState.Normal
                    : FormWindowState.Maximized;
                break;
            case "close":
                Close();
                break;
        }
    }

    protected override CreateParams CreateParams {
        get {
            var cp = base.CreateParams;
            cp.Style |= NativeMethods.WS_CAPTION
                     | NativeMethods.WS_THICKFRAME
                     | NativeMethods.WS_SYSMENU
                     | NativeMethods.WS_MINIMIZEBOX
                     | NativeMethods.WS_MAXIMIZEBOX;
            return cp;
        }
    }

    protected override void WndProc(ref Message m) {
        if (m.Msg == NativeMethods.WM_NCCALCSIZE && m.WParam != IntPtr.Zero) {
            if (WindowState == FormWindowState.Maximized) {
                var p = (NativeMethods.NCCALCSIZE_PARAMS)Marshal.PtrToStructure(
                    m.LParam, typeof(NativeMethods.NCCALCSIZE_PARAMS));
                int fx = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSIZEFRAME)
                       + NativeMethods.GetSystemMetrics(NativeMethods.SM_CXPADDEDBORDER);
                int fy = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSIZEFRAME)
                       + NativeMethods.GetSystemMetrics(NativeMethods.SM_CXPADDEDBORDER);
                p.rgrc0.Left += fx;
                p.rgrc0.Top += fy;
                p.rgrc0.Right -= fx;
                p.rgrc0.Bottom -= fy;
                Marshal.StructureToPtr(p, m.LParam, false);
            }
            m.Result = IntPtr.Zero;
            return;
        }
        if (m.Msg == NativeMethods.WM_NCHITTEST && WindowState == FormWindowState.Normal) {
            base.WndProc(ref m);
            Point pt = PointToClient(Cursor.Position);
            bool left = pt.X <= ResizeBorder;
            bool right = pt.X >= ClientSize.Width - ResizeBorder;
            bool top = pt.Y <= ResizeBorder;
            bool bottom = pt.Y >= ClientSize.Height - ResizeBorder;
            if (top && left) m.Result = (IntPtr)NativeMethods.HTTOPLEFT;
            else if (top && right) m.Result = (IntPtr)NativeMethods.HTTOPRIGHT;
            else if (bottom && left) m.Result = (IntPtr)NativeMethods.HTBOTTOMLEFT;
            else if (bottom && right) m.Result = (IntPtr)NativeMethods.HTBOTTOMRIGHT;
            else if (left) m.Result = (IntPtr)NativeMethods.HTLEFT;
            else if (right) m.Result = (IntPtr)NativeMethods.HTRIGHT;
            else if (top) m.Result = (IntPtr)NativeMethods.HTTOP;
            else if (bottom) m.Result = (IntPtr)NativeMethods.HTBOTTOM;
            return;
        }
        base.WndProc(ref m);
    }
}

static class Program {
    [STAThread]
    static void Main() {
        try {
            if (!NativeMethods.SetProcessDpiAwarenessContext((IntPtr)(-4))) {
                NativeMethods.SetProcessDPIAware();
            }
        } catch {
            try { NativeMethods.SetProcessDPIAware(); } catch {}
        }
        try { NativeMethods.SetCurrentProcessExplicitAppUserModelID("Google.NotebookLM.Desktop"); } catch {}
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }
}
