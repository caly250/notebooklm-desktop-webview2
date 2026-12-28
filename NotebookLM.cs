using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Media;
using System.Net;
using System.Net.Sockets;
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

static class JsonUtil {
    public static string Escape(string s) {
        if (s == null) return "";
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
}

class DebugLog {
    private readonly object sync = new object();
    private readonly Queue<string> entries = new Queue<string>();
    private const int MaxEntries = 80;

    public void Add(string msg) {
        string line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + (msg ?? "");
        lock (sync) {
            entries.Enqueue(line);
            while (entries.Count > MaxEntries) entries.Dequeue();
        }
    }

    public string[] Snapshot() {
        lock (sync) {
            return entries.ToArray();
        }
    }
}

class TtsManager : IDisposable {
    private readonly string ttsDir;
    private readonly string serverScript;
    private readonly string mygoOvScript;
    private readonly string gsvRsExe;
    private readonly Action<bool> onSpeakingChanged;
    private readonly DebugLog log;
    private readonly int port;
    private readonly int debugPort;
    private readonly string pythonExe;
    private readonly string engine;
    private readonly string modelDir;
    private readonly string refWav;
    private readonly string refText;
    private readonly string refLang;
    private readonly object syncLock = new object();

    private Process serverProc;
    private CancellationTokenSource speakCts;
    private SoundPlayer activePlayer;
    private int speakGeneration;
    public volatile bool IsSpeaking;
    public string LastSpoken = "";

    public int Port { get { return port; } }
    public int DebugPort { get { return debugPort; } }
    public int ServerPid {
        get {
            lock (syncLock) {
                try {
                    return (serverProc != null && !serverProc.HasExited) ? serverProc.Id : 0;
                } catch {
                    return 0;
                }
            }
        }
    }

    public TtsManager(string appDir, Action<bool> onSpeakingChanged, DebugLog log) {
        this.ttsDir = Path.Combine(appDir, "tts");
        this.serverScript = Path.Combine(ttsDir, "zipvoice_server.py");
        this.mygoOvScript = Path.Combine(ttsDir, "mygo_ov_server.py");
        this.gsvRsExe = Path.Combine(ttsDir, "gsv_http_server.exe");
        this.onSpeakingChanged = onSpeakingChanged;
        this.log = log;
        this.port = 18765;
        this.debugPort = 18766;
        this.pythonExe = "";
        this.engine = "";
        this.modelDir = Path.Combine(ttsDir, @"models\V2Pro-mobile");
        this.refWav = "";
        this.refText = "";
        this.refLang = "auto";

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
                Match md = Regex.Match(json, @"""debug_port""\s*:\s*(\d+)");
                if (md.Success) {
                    int parsed;
                    if (int.TryParse(md.Groups[1].Value, out parsed) && parsed > 0 && parsed < 65536) {
                        this.debugPort = parsed;
                    }
                }
                Match mpy = Regex.Match(json, @"""python_exe""\s*:\s*""([^""]+)""");
                if (mpy.Success) this.pythonExe = mpy.Groups[1].Value.Replace(@"\\", @"\");

                Match meng = Regex.Match(json, @"""engine""\s*:\s*""([^""]+)""");
                if (meng.Success) this.engine = meng.Groups[1].Value.Trim();

                Match mmod = Regex.Match(json, @"""model_dir""\s*:\s*""([^""]+)""");
                if (mmod.Success) {
                    string val = mmod.Groups[1].Value.Replace(@"\\", @"\");
                    this.modelDir = Path.IsPathRooted(val) ? val : Path.GetFullPath(Path.Combine(ttsDir, val));
                }

                Match mref = Regex.Match(json, @"""ref_wav""\s*:\s*""([^""]+)""");
                if (mref.Success) {
                    string val = mref.Groups[1].Value.Replace(@"\\", @"\");
                    this.refWav = Path.IsPathRooted(val) ? val : Path.GetFullPath(Path.Combine(ttsDir, val));
                }

                Match mtxt = Regex.Match(json, @"""ref_text""\s*:\s*""([^""]*)""");
                if (mtxt.Success) this.refText = mtxt.Groups[1].Value;

                Match mlang = Regex.Match(json, @"""ref_lang""\s*:\s*""([^""]+)""");
                if (mlang.Success) this.refLang = mlang.Groups[1].Value.Trim();
            } catch (Exception ex) {
                log.Add("[tts] config parse error: " + ex.Message);
            }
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

    public string GetHealthJson(int timeoutMs) {
        try {
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/health");
            req.Method = "GET";
            req.Timeout = timeoutMs;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) {
                return sr.ReadToEnd();
            }
        } catch (Exception ex) {
            return "{\"ok\":false,\"ready\":false,\"error\":\"" + JsonUtil.Escape(ex.Message) + "\"}";
        }
    }

    public void EnsureServerStarted() {
        bool useMygoOv = string.Equals(engine, "mygo_ov", StringComparison.OrdinalIgnoreCase)
            && File.Exists(mygoOvScript);
        bool useGsvRs = !useMygoOv
            && File.Exists(gsvRsExe)
            && (string.Equals(engine, "gsv_rs", StringComparison.OrdinalIgnoreCase) || Directory.Exists(modelDir));

        if (!useMygoOv && !useGsvRs && !File.Exists(serverScript)) {
            log.Add("[tts] no TTS backend found (missing mygo_ov_server.py, gsv_http_server.exe, and zipvoice_server.py)");
            return;
        }
        lock (syncLock) {
            if (serverProc != null) {
                try {
                    if (!serverProc.HasExited) return;
                } catch {}
                serverProc = null;
            }
            if (IsServerReachable(400)) return;

            if (useMygoOv) {
                string pyOv = ResolvePythonExe();
                if (string.IsNullOrEmpty(pyOv)) {
                    log.Add("[tts] python.exe not found for mygo_ov");
                    return;
                }
                try {
                    var psi = new ProcessStartInfo {
                        FileName = pyOv,
                        Arguments = "\"" + mygoOvScript + "\" --port " + port,
                        WorkingDirectory = ttsDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        RedirectStandardOutput = false,
                        RedirectStandardError = false
                    };
                    serverProc = Process.Start(psi);
                    log.Add("[tts] started mygo_ov pid=" + (serverProc != null ? serverProc.Id : 0) + " port=" + port);
                } catch (Exception ex) {
                    log.Add("[tts] failed to start mygo_ov: " + ex.Message);
                }
                return;
            }

            if (useGsvRs) {
                if (string.IsNullOrEmpty(refWav) || !File.Exists(refWav)) {
                    log.Add("[tts] gsv_rs ref_wav missing: " + refWav);
                    return;
                }
                try {
                    string args = "--model-path \"" + modelDir
                        + "\" --ref-audio \"" + refWav
                        + "\" --ref-text \"" + refText.Replace("\"", "\\\"")
                        + "\" --ref-lang " + (string.IsNullOrEmpty(refLang) ? "auto" : refLang)
                        + " --port " + port;
                    var psi = new ProcessStartInfo {
                        FileName = gsvRsExe,
                        Arguments = args,
                        WorkingDirectory = ttsDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        RedirectStandardOutput = false,
                        RedirectStandardError = false
                    };
                    serverProc = Process.Start(psi);
                    log.Add("[tts] started gsv_rs pid=" + (serverProc != null ? serverProc.Id : 0) + " port=" + port);
                } catch (Exception ex) {
                    log.Add("[tts] failed to start gsv_rs: " + ex.Message);
                }
                return;
            }

            string py = ResolvePythonExe();
            if (string.IsNullOrEmpty(py)) {
                log.Add("[tts] python.exe not found");
                return;
            }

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
                log.Add("[tts] started zipvoice pid=" + (serverProc != null ? serverProc.Id : 0) + " port=" + port);
            } catch (Exception ex) {
                log.Add("[tts] failed to start zipvoice: " + ex.Message);
            }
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
                string body = GetHealthJson(1000);
                if (body.Contains("\"ready\": true") || body.Contains("\"ready\":true")) {
                    return true;
                }
                if (body.Contains("\"error\": \"") || body.Contains("\"error\":\"")) {
                    if (!body.Contains("\"error\": null") && !body.Contains("\"error\":null")) {
                        log.Add("[tts] health error: " + body);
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
        Task.Run(() => SendCancel());
        IsSpeaking = false;
        NotifySpeaking(false);
    }

    private void SendCancel() {
        try {
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/cancel");
            req.Method = "POST";
            req.ContentLength = 0;
            req.Timeout = 1000;
            using (var resp = (HttpWebResponse)req.GetResponse()) {}
        } catch {}
    }

    public void Speak(string text) {
        if (string.IsNullOrWhiteSpace(text)) return;
        EnsureServerStarted();

        List<string> chunks = SplitSentences(text);
        if (chunks.Count == 0) return;

        LastSpoken = text.Length > 200 ? text.Substring(0, 200) : text;
        log.Add("[tts] speak chunks=" + chunks.Count + " preview=" + LastSpoken.Substring(0, Math.Min(60, LastSpoken.Length)));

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
        if (prevCts != null) Task.Run(() => SendCancel());

        Task.Run(() => {
            bool notified = false;
            try {
                if (!WaitUntilReady(60000, cts.Token)) {
                    log.Add("[tts] server not ready in time");
                    return;
                }

                // 1-ahead pre-fetch pipeline: synthesize chunk i+1 while playing chunk i
                Task<byte[]> currentTask = Task.Run(() => RequestTtsWav(chunks[0], cts.Token));
                for (int i = 0; i < chunks.Count; i++) {
                    if (cts.Token.IsCancellationRequested || myGen != speakGeneration) break;

                    byte[] wavBytes = null;
                    try { wavBytes = currentTask.Result; } catch {}

                    Task<byte[]> nextTask = null;
                    if (i + 1 < chunks.Count && !cts.Token.IsCancellationRequested && myGen == speakGeneration) {
                        string nextChunk = chunks[i + 1];
                        nextTask = Task.Run(() => RequestTtsWav(nextChunk, cts.Token));
                    }

                    if (wavBytes != null && wavBytes.Length > 44 && !cts.Token.IsCancellationRequested && myGen == speakGeneration) {
                        if (!notified) {
                            notified = true;
                            IsSpeaking = true;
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
                            } catch (Exception ex) {
                                log.Add("[tts] play error: " + ex.Message);
                            }
                            lock (syncLock) {
                                if (activePlayer == player) activePlayer = null;
                            }
                        }
                    }

                    currentTask = nextTask;
                }
            } catch (Exception ex) {
                log.Add("[tts] worker error: " + ex.Message);
            } finally {
                bool shouldReset = false;
                lock (syncLock) {
                    if (myGen == speakGeneration) {
                        activePlayer = null;
                        shouldReset = true;
                    }
                }
                if (shouldReset) {
                    IsSpeaking = false;
                    NotifySpeaking(false);
                }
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
            string payload = "{\"text\":\"" + JsonUtil.Escape(text) + "\"}";
            byte[] body = Encoding.UTF8.GetBytes(payload);
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/tts");
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.ContentLength = body.Length;
            req.Timeout = 60000;
            req.ReadWriteTimeout = 60000;
            using (var rs = req.GetRequestStream()) {
                rs.Write(body, 0, body.Length);
            }
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var ms = new MemoryStream()) {
                string ct = resp.ContentType ?? "";
                if (ct.IndexOf("audio/wav", StringComparison.OrdinalIgnoreCase) < 0) {
                    return null;
                }
                byte[] buf = new byte[8192];
                int read;
                while ((read = s.Read(buf, 0, buf.Length)) > 0) {
                    if (token.IsCancellationRequested) return null;
                    ms.Write(buf, 0, read);
                }
                log.Add("[tts] synth ok bytes=" + ms.Length + " text=" + text.Substring(0, Math.Min(30, text.Length)));
                return ms.ToArray();
            }
        } catch (Exception ex) {
            log.Add("[tts] synth fail: " + ex.Message);
            return null;
        }
    }

    private static List<string> SplitSentences(string text) {
        var result = new List<string>();
        string cleaned = text ?? "";
        // Strip emojis / surrogate pairs / dingbats / markdown formatting symbols
        cleaned = Regex.Replace(cleaned, @"[\uD800-\uDBFF][\uDC00-\uDFFF]", "");
        cleaned = Regex.Replace(cleaned, @"[\u2600-\u27BF\uFE0F\u200D\u2022\u00B7*#`_~]", " ");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        if (cleaned.Length == 0) return result;
        if (cleaned.Length > 1000) cleaned = cleaned.Substring(0, 1000);

        // Split into crisp short clauses so CPU ZipVoice starts speaking fast without timing out
        string[] parts = Regex.Split(cleaned, @"(?<=[。！？!?；;，,：:\n])");
        var current = new StringBuilder();
        foreach (string raw in parts) {
            string p = raw.Trim();
            if (p.Length == 0) continue;
            if (current.Length > 0 && current.Length + p.Length > 38) {
                result.Add(current.ToString().Trim());
                current.Clear();
            }
            if (p.Length > 45) {
                for (int i = 0; i < p.Length; i += 35) {
                    result.Add(p.Substring(i, Math.Min(35, p.Length - i)).Trim());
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
    private readonly DebugLog log = new DebugLog();
    private readonly TtsManager tts;
    private TcpListener debugListener;
    private volatile bool debugRunning;
    private volatile string currentUrl = "";
    private volatile string lastMatchedSelector = "";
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
        post('dbg:tts_toggle=' + (enabled ? 'on' : 'off'));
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
        try { ensureStyle(); } catch (e) {}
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
            'chat-message .to-user-message-card-content .message-text-content',
            'chat-message .to-user-container .message-text-content',
            'chat-message .to-user-message-card-content',
            'chat-message .to-user-container',
            '.to-user-message-card-content',
            '.to-user-container .message-content'
        ];
        const baseline = new WeakSet();
        const spokenMap = new WeakMap();
        let lastUrl = location.href;
        let baselineReady = false;
        let baselineTimer = null;
        let lastSpokenGlobal = '';
        let pendingEl = null;
        let pendingText = '';
        let stableTimer = null;

        function getReplyInfo() {
            for (const sel of REPLY_SELECTORS) {
                const list = document.querySelectorAll(sel);
                if (list && list.length > 0) {
                    return { selector: sel, nodes: Array.from(list) };
                }
            }
            return { selector: '', nodes: [] };
        }

        function extractCleanText(el) {
            if (!el) return '';
            const clone = el.cloneNode(true);
            const drop = clone.querySelectorAll(
                'button, mat-icon, .citation-marker, source-inline-chip, sup, [aria-hidden=""true""], [role=""button""], .action-buttons, .message-actions, mat-expansion-panel, .thinking-container, .thought-container, .thoughts-container, [class*=""thought""], [class*=""thinking""], [class*=""reasoning""]'
            );
            for (const d of drop) d.remove();
            return (clone.textContent || '')
                .replace(/\s+/g, ' ')
                .replace(/\s*([，。！？；：、,.!?;:])\s*/g, '$1')
                .trim();
        }

        function isStatusPlaceholder(txt) {
            if (!txt || txt.length < 2) return true;
            // Filter NotebookLM streaming status lines (scanning text, searching sources, thinking, etc.)
            if (txt.length <= 45 && /^(正在|思考中|加载中|扫描|搜索|查找|分析|阅读|整理|生成|检索|梳理|总结中|Thinking|Searching|Scanning|Generating|Analyzing|Reading|Loading|Refining|Gathering)/i.test(txt)) {
                return true;
            }
            if (txt.length <= 30 && /(扫描文本|查找来源|搜索来源|思考中|生成中|正在思考|正在生成|正在检索|\.\.\.$|…$)/.test(txt)) {
                return true;
            }
            return false;
        }

        function snapshotBaseline() {
            const info = getReplyInfo();
            if (info.nodes.length === 0) {
                // History hasn't rendered yet on notebook load; retry instead of prematurely arming
                baselineReady = false;
                if (baselineTimer) clearTimeout(baselineTimer);
                baselineTimer = setTimeout(snapshotBaseline, 1200);
                return;
            }
            for (const node of info.nodes) baseline.add(node);
            baselineReady = true;
            pendingEl = null;
            pendingText = '';
            if (stableTimer) { clearTimeout(stableTimer); stableTimer = null; }
            post('dbg:baseline count=' + info.nodes.length + ' sel=' + info.selector);
        }

        window.__nlmDebugReplies = function () {
            const info = getReplyInfo();
            const items = info.nodes.slice(-6).map((n, idx) => {
                const t = extractCleanText(n);
                return {
                    idx: idx,
                    tag: n.tagName,
                    cls: String(n.className || '').slice(0, 80),
                    inBaseline: baseline.has(n),
                    spokenLen: (spokenMap.get(n) || '').length,
                    textLen: t.length,
                    isPlaceholder: isStatusPlaceholder(t),
                    preview: t.slice(0, 80)
                };
            });
            return JSON.stringify({
                url: location.href,
                selector: info.selector,
                totalNodes: info.nodes.length,
                ttsEnabled: isTtsEnabled(),
                baselineReady: baselineReady,
                recent: items
            });
        };

        function checkReplies() {
            if (location.href !== lastUrl) {
                lastUrl = location.href;
                baselineReady = false;
                lastSpokenGlobal = '';
                post('tts_stop');
                post('dbg:nav url=' + lastUrl);
                setTimeout(snapshotBaseline, 1200);
                return;
            }
            const info = getReplyInfo();
            if (!baselineReady) {
                snapshotBaseline();
                return;
            }
            if (!isTtsEnabled() || info.nodes.length === 0) return;

            const latest = info.nodes[info.nodes.length - 1];
            if (baseline.has(latest)) return;

            const txt = extractCleanText(latest);
            if (isStatusPlaceholder(txt)) {
                // Do NOT mark as spoken or baseline! Wait for real text to replace placeholder in the same node.
                if (pendingEl === latest && stableTimer) {
                    clearTimeout(stableTimer);
                    stableTimer = null;
                }
                pendingEl = null;
                pendingText = '';
                return;
            }

            const alreadyForEl = spokenMap.get(latest) || '';
            if (txt === alreadyForEl) return;

            if (latest !== pendingEl || txt !== pendingText) {
                pendingEl = latest;
                pendingText = txt;
                if (stableTimer) clearTimeout(stableTimer);
                post('dbg:streaming len=' + txt.length + ' sel=' + info.selector + ' preview=' + txt.slice(0, 40));
                stableTimer = setTimeout(() => {
                    const targetEl = pendingEl;
                    const finalTxt = extractCleanText(targetEl);
                    pendingEl = null;
                    pendingText = '';
                    stableTimer = null;
                    if (!targetEl || !isTtsEnabled()) return;
                    if (isStatusPlaceholder(finalTxt)) {
                        post('dbg:skip_placeholder text=' + finalTxt.slice(0, 40));
                        return;
                    }
                    const prev = spokenMap.get(targetEl) || '';
                    if (finalTxt === prev || finalTxt === lastSpokenGlobal) return;
                    spokenMap.set(targetEl, finalTxt);
                    lastSpokenGlobal = finalTxt;
                    post('dbg:trigger len=' + finalTxt.length + ' preview=' + finalTxt.slice(0, 40));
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

        tts = new TtsManager(appDir, SetSpeakingUi, log);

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
            StartDebugServer();
            var _ = Task.Run(() => tts.EnsureServerStarted());
            await InitWebViewAsync();
        };
        FormClosing += (s, e) => {
            StopDebugServer();
            tts.Dispose();
        };
        LocationChanged += (s, e) => UpdateWorkingAreaBounds();
        Resize += (s, e) => UpdateWorkingAreaBounds();
    }

    private void StartDebugServer() {
        try {
            debugListener = new TcpListener(IPAddress.Loopback, tts.DebugPort);
            debugListener.Start();
            debugRunning = true;
            log.Add("[debug] listening on http://127.0.0.1:" + tts.DebugPort + "/");
            Task.Run(() => DebugLoop());
        } catch (Exception ex) {
            log.Add("[debug] failed to start: " + ex.Message);
        }
    }

    private void StopDebugServer() {
        debugRunning = false;
        try { if (debugListener != null) debugListener.Stop(); } catch {}
    }

    private void DebugLoop() {
        while (debugRunning && debugListener != null) {
            try {
                TcpClient client = debugListener.AcceptTcpClient();
                Task.Run(() => HandleDebugClient(client));
            } catch {
                if (!debugRunning) break;
            }
        }
    }

    private string EvalJsSync(string script, int timeoutMs) {
        string result = "null";
        using (var done = new ManualResetEventSlim(false)) {
            try {
                if (IsDisposed || !IsHandleCreated) return "\"window_disposed\"";
                BeginInvoke((Action)(async () => {
                    try {
                        if (webView != null && webView.CoreWebView2 != null) {
                            result = await webView.CoreWebView2.ExecuteScriptAsync(script);
                        }
                    } catch (Exception ex) {
                        result = "\"" + JsonUtil.Escape(ex.Message) + "\"";
                    } finally {
                        done.Set();
                    }
                }));
                done.Wait(timeoutMs);
            } catch (Exception ex) {
                result = "\"" + JsonUtil.Escape(ex.Message) + "\"";
            }
        }
        return result;
    }

    private void SendDebugJson(NetworkStream ns, int status, string reason, string json) {
        byte[] body = Encoding.UTF8.GetBytes(json ?? "{}");
        string header = "HTTP/1.1 " + status + " " + reason + "\r\n"
                      + "Content-Type: application/json; charset=utf-8\r\n"
                      + "Content-Length: " + body.Length + "\r\n"
                      + "Connection: close\r\n\r\n";
        byte[] hdrBytes = Encoding.ASCII.GetBytes(header);
        ns.Write(hdrBytes, 0, hdrBytes.Length);
        ns.Write(body, 0, body.Length);
        ns.Flush();
    }

    private void HandleDebugClient(TcpClient client) {
        try {
            using (client)
            using (NetworkStream ns = client.GetStream()) {
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 3000;

                var headerBuf = new List<byte>();
                byte[] one = new byte[1];
                int matched = 0;
                while (headerBuf.Count < 8192) {
                    int n = ns.Read(one, 0, 1);
                    if (n <= 0) return;
                    byte b = one[0];
                    headerBuf.Add(b);
                    if ((matched == 0 || matched == 2) && b == '\r') matched++;
                    else if ((matched == 1 || matched == 3) && b == '\n') matched++;
                    else matched = (b == '\r') ? 1 : 0;
                    if (matched == 4) break;
                }
                string hdrText = Encoding.ASCII.GetString(headerBuf.ToArray());
                string[] lines = hdrText.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;
                string[] reqParts = lines[0].Split(' ');
                if (reqParts.Length < 2) return;
                string method = reqParts[0].ToUpperInvariant();
                string path = reqParts[1].Split('?')[0];

                int contentLength = 0;
                foreach (string line in lines) {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) {
                        int.TryParse(line.Substring(15).Trim(), out contentLength);
                    }
                }
                string body = "";
                if (contentLength > 0 && contentLength < 65536) {
                    byte[] bodyBytes = new byte[contentLength];
                    int readTotal = 0;
                    while (readTotal < contentLength) {
                        int n = ns.Read(bodyBytes, readTotal, contentLength - readTotal);
                        if (n <= 0) break;
                        readTotal += n;
                    }
                    body = Encoding.UTF8.GetString(bodyBytes, 0, readTotal);
                }

                if (path == "/debug/status") {
                    string health = tts.GetHealthJson(600);
                    string[] logs = log.Snapshot();
                    var sb = new StringBuilder();
                    sb.Append("{");
                    sb.Append("\"url\":\"").Append(JsonUtil.Escape(currentUrl)).Append("\",");
                    sb.Append("\"ttsPort\":").Append(tts.Port).Append(",");
                    sb.Append("\"debugPort\":").Append(tts.DebugPort).Append(",");
                    sb.Append("\"ttsServerPid\":").Append(tts.ServerPid).Append(",");
                    sb.Append("\"ttsSpeaking\":").Append(tts.IsSpeaking ? "true" : "false").Append(",");
                    sb.Append("\"lastMatchedSelector\":\"").Append(JsonUtil.Escape(lastMatchedSelector)).Append("\",");
                    sb.Append("\"lastSpoken\":\"").Append(JsonUtil.Escape(tts.LastSpoken)).Append("\",");
                    sb.Append("\"ttsHealth\":").Append(health).Append(",");
                    sb.Append("\"logs\":[");
                    for (int i = 0; i < logs.Length; i++) {
                        if (i > 0) sb.Append(",");
                        sb.Append("\"").Append(JsonUtil.Escape(logs[i])).Append("\"");
                    }
                    sb.Append("]}");
                    SendDebugJson(ns, 200, "OK", sb.ToString());
                    return;
                }

                if (path == "/debug/replies") {
                    string raw = EvalJsSync("window.__nlmDebugReplies ? window.__nlmDebugReplies() : JSON.stringify({error:'watcher_missing'})", 3000);
                    string outJson = raw ?? "{}";
                    if (outJson.StartsWith("\"") && outJson.EndsWith("\"")) {
                        outJson = Regex.Unescape(outJson.Substring(1, outJson.Length - 2));
                    }
                    SendDebugJson(ns, 200, "OK", outJson);
                    return;
                }

                if (path == "/debug/tts_stop" && method == "POST") {
                    tts.Stop();
                    log.Add("[debug] tts_stop requested");
                    SendDebugJson(ns, 200, "OK", "{\"ok\":true}");
                    return;
                }

                if (path == "/debug/tts_speak" && method == "POST") {
                    tts.Speak(body);
                    SendDebugJson(ns, 200, "OK", "{\"ok\":true,\"len\":" + body.Length + "}");
                    return;
                }

                SendDebugJson(ns, 404, "Not Found", "{\"ok\":false,\"error\":\"not_found\",\"endpoints\":[\"/debug/status\",\"/debug/replies\",\"/debug/tts_speak\",\"/debug/tts_stop\"]}");
            }
        } catch {}
    }

    private void SetSpeakingUi(bool speaking) {
        try {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke((Action)(() => {
                try {
                    if (webView != null && webView.CoreWebView2 != null) {
                        var _ = webView.CoreWebView2.ExecuteScriptAsync(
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
                currentUrl = core.Source ?? "";
                log.Add("[nav] completed url=" + currentUrl);
                try { await core.ExecuteScriptAsync(InjectJs); } catch {}
            };
            core.SourceChanged += async (s, e) => {
                currentUrl = core.Source ?? "";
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

        if (msg.StartsWith("dbg:", StringComparison.Ordinal)) {
            string d = msg.Substring(4);
            Match msel = Regex.Match(d, @"sel=([^\s]+)");
            if (msel.Success) lastMatchedSelector = msel.Groups[1].Value;
            log.Add("[js] " + d);
            return;
        }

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
