using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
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

class MainForm : Form {
    private readonly WebView2 webView;
    private readonly string profileDir;
    private readonly string iconPath;
    private const string TargetUrl = "https://notebooklm.google.com/";
    private const int ResizeBorder = 6;

    // Trusted-Types-safe JS: zero innerHTML, native DOM/SVG creation only
    private const string InjectJs = @"
(function () {
    const BAR_ID = 'nlm-wco-bar';
    const STYLE_ID = 'nlm-wco-style';
    const SVG_NS = 'http://www.w3.org/2000/svg';
    const BAR_WIDTH = 108;
    const SAFE_GAP = 10;
    const TOP_DRAG_HEIGHT = 64;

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
        const bar = document.getElementById(BAR_ID);
        if (!bar) return;
        const bg = getPageBg();
        bar.setAttribute('data-theme', isDarkColor(bg) ? 'dark' : 'light');
        bar.style.backgroundColor = bg;
    }

    function makeSvg(children) {
        const svg = document.createElementNS(SVG_NS, 'svg');
        svg.setAttribute('viewBox', '0 0 12 12');
        svg.setAttribute('width', '12');
        svg.setAttribute('height', '12');
        svg.setAttribute('fill', 'none');
        svg.setAttribute('stroke', 'currentColor');
        svg.setAttribute('stroke-width', '1.25');
        svg.setAttribute('aria-hidden', 'true');
        svg.style.pointerEvents = 'none';
        for (const [tag, attrs] of children) {
            const el = document.createElementNS(SVG_NS, tag);
            for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, String(v));
            svg.appendChild(el);
        }
        return svg;
    }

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
            '  height: 56px;',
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
            '  transition: background-color 0.12s ease, color 0.12s ease;',
            '}',
            `#${BAR_ID}[data-theme=""light""] .nlm-wco-btn:hover { background: rgba(32, 33, 36, 0.08); }`,
            `#${BAR_ID}[data-theme=""dark""] .nlm-wco-btn:hover { background: rgba(255, 255, 255, 0.14); }`,
            `#${BAR_ID} .nlm-wco-btn.nlm-close:hover { background: #e81123 !important; color: #ffffff !important; }`,
            `#${BAR_ID}::before {`,
            '  content: """";',
            '  width: 1px;',
            '  height: 18px;',
            '  margin-right: 4px;',
            '  opacity: 0.16;',
            '  background: currentColor;',
            '}',
        ].join('\n');
        (document.head || document.documentElement).appendChild(style);
    }

    // Reserve right space on the actual header / top-right cluster so PRO, apps icon,
    // and Google avatar are ALL cleanly visible left of the divider.
    function reserveTopRightSpace() {
        if (!location.hostname.includes('notebooklm.google.com') || !document.body) return;
        const bar = document.getElementById(BAR_ID);
        if (!bar) return;

        const reservePx = BAR_WIDTH + SAFE_GAP;
        const safeRightEdge = window.innerWidth - reservePx;

        // 1. Align bar height with header and clamp any standard header row width
        const headerBands = document.querySelectorAll('header, mat-toolbar, [role=""banner""], .header-container, welcome-page header');
        for (const h of headerBands) {
            const r = h.getBoundingClientRect();
            if (r.top <= 8 && r.height >= 40 && r.height <= 88 && r.width >= window.innerWidth * 0.6) {
                const cs = getComputedStyle(h);
                if (cs.position === 'fixed' || cs.position === 'absolute') {
                    h.style.setProperty('right', reservePx + 'px', 'important');
                    h.style.setProperty('width', 'auto', 'important');
                } else {
                    h.style.setProperty('width', 'calc(100vw - ' + reservePx + 'px)', 'important');
                    h.style.setProperty('max-width', 'calc(100vw - ' + reservePx + 'px)', 'important');
                    h.style.setProperty('box-sizing', 'border-box', 'important');
                }
                bar.style.height = Math.round(r.height) + 'px';
            }
        }

        // 2. Scan visible top-bar items including iframes (Google OneBar)
        const items = document.querySelectorAll(
            'button, a, img, iframe, [role=""button""], [role=""link""], [aria-label]'
        );
        const offending = [];
        for (let i = 0; i < items.length; i++) {
            const el = items[i];
            if (bar.contains(el)) continue;
            const r = el.getBoundingClientRect();
            if (r.width < 12 || r.height < 12) continue;
            if (r.top < -4 || r.bottom > 84) continue;
            const cs = getComputedStyle(el);
            if (cs.visibility === 'hidden' || cs.display === 'none' || parseFloat(cs.opacity) < 0.05) continue;
            if (r.right > safeRightEdge + 2) {
                offending.push({ el, right: r.right });
            }
        }
        if (offending.length === 0) return;

        // 3. Shift the highest top-bar row or fixed/absolute cluster containing offending elements
        const seen = new Set();
        for (const item of offending) {
            let shifted = false;
            let el = item.el;
            while (el && el !== document.body && el !== document.documentElement) {
                const r = el.getBoundingClientRect();
                const cs = getComputedStyle(el);
                if (r.top <= 16 && r.height >= 28 && r.height <= 96) {
                    if (cs.position === 'fixed' || cs.position === 'absolute') {
                        if (!seen.has(el)) {
                            seen.add(el);
                            const cur = parseFloat(cs.right) || 0;
                            const need = Math.ceil(r.right - safeRightEdge);
                            if (need > 0) {
                                el.style.setProperty('right', (cur + need) + 'px', 'important');
                            }
                        }
                        shifted = true;
                        break;
                    }
                    if (r.width >= window.innerWidth * 0.72) {
                        if (!seen.has(el)) {
                            seen.add(el);
                            el.style.setProperty('width', 'calc(100vw - ' + reservePx + 'px)', 'important');
                            el.style.setProperty('max-width', 'calc(100vw - ' + reservePx + 'px)', 'important');
                            el.style.setProperty('box-sizing', 'border-box', 'important');
                            bar.style.height = Math.round(r.height) + 'px';
                        }
                        shifted = true;
                        break;
                    }
                }
                el = el.parentElement;
            }
            if (!shifted) {
                const p = item.el.parentElement || item.el;
                if (!seen.has(p)) {
                    seen.add(p);
                    const cur = parseFloat(getComputedStyle(p).marginRight) || 0;
                    p.style.setProperty('margin-right', (cur + Math.ceil(item.right - safeRightEdge)) + 'px', 'important');
                }
            }
        }
    }

    function ensureBar() {
        ensureStyle();
        if (!document.body) return;

        let bar = document.getElementById(BAR_ID);
        if (!bar) {
            bar = document.createElement('div');
            bar.id = BAR_ID;
            bar.setAttribute('data-theme', 'light');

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

            bar.appendChild(btnMin);
            bar.appendChild(btnMax);
            bar.appendChild(btnClose);
            document.body.appendChild(bar);
        }

        updateTheme();
        reserveTopRightSpace();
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

        Load += async (s, e) => await InitWebViewAsync();
        LocationChanged += (s, e) => UpdateWorkingAreaBounds();
        Resize += (s, e) => UpdateWorkingAreaBounds();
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

        switch (msg) {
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
            // Keep native WS_THICKFRAME/WS_CAPTION/WS_MAXIMIZEBOX so Windows 11 Snap Layouts
            // (drag to top edge, Win+Z, Aero Snap) work natively while WM_NCCALCSIZE hides the bar.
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
        // Enable Per-Monitor DPI Awareness v2 for razor-sharp rendering on HiDPI displays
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
