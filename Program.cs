// Wisp: a tiny browser. The page engine is the WebView2 (Edge) runtime that ships with Windows 11,
// so this app is only the window, the tabs and the interface (ui/index.html).
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Wisp;

static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

class Settings
{
    public string engine { get; set; } = "google";
    public bool adblock { get; set; } = true;
    public int sleepMin { get; set; } = 10;
    public bool darkPages { get; set; } = true;
    public string accent { get; set; } = "#8b7cff";
    public bool restore { get; set; } = true;
    public string proxy { get; set; } = "";          // e.g. socks5://127.0.0.1:9050 or http://host:port (applies after restart)
    public bool httpsOnly { get; set; } = true;
    public bool strict { get; set; } = true;         // strict tracker prevention
    public bool clearOnExit { get; set; } = false;
    public bool noWebRtcLeak { get; set; } = true;
}
class SavedTab { public string url { get; set; } public string title { get; set; } public string fav { get; set; } public bool pinned { get; set; } }
class Session { public List<SavedTab> tabs { get; set; } = new(); public int active { get; set; } }
class Visit { public string url { get; set; } public string title { get; set; } public long time { get; set; } public int count { get; set; } }

class Tab
{
    public int Id;
    public string Url = MainForm.NewTabUrl, Title = "New Tab", Fav = "";
    public bool Pinned, Private, Loading, Sleeping, Audio, Muted, CanBack, CanFwd, SkipFirstNav;
    public int Blocked;
    public DateTime LastActive = DateTime.Now;
    public WebView2 View;
    public Task Ready;
}

class MainForm : Form
{
    public const string NewTabUrl = "https://wisp.ui/newtab.html";
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Wisp");
    static readonly JsonSerializerOptions Js = new() { WriteIndented = false };

    // Ad and tracker hosts. Requests to them are refused before they leave the browser.
    static readonly string[] BlockHosts = (
        "doubleclick.net googlesyndication.com googleadservices.com google-analytics.com adservice.google.com " +
        "app-measurement.com amazon-adsystem.com adnxs.com adsrvr.org advertising.com criteo.com criteo.net " +
        "taboola.com outbrain.com scorecardresearch.com quantserve.com moatads.com rubiconproject.com pubmatic.com " +
        "openx.net casalemedia.com smartadserver.com yieldmo.com sharethrough.com teads.tv 3lift.com bidswitch.net " +
        "adform.net mathtag.com rlcdn.com demdex.net everesttech.net hotjar.com mouseflow.com fullstory.com " +
        "crazyegg.com clarity.ms bat.bing.com analytics.tiktok.com ads.tiktok.com analytics.twitter.com " +
        "ads-twitter.com ads.linkedin.com px.ads.linkedin.com adcolony.com popads.net propellerads.com adsterra.com " +
        "exoclick.com juicyads.com mgid.com revcontent.com zedo.com media.net contextweb.com lijit.com sovrn.com " +
        "indexww.com spotxchange.com springserve.com gumgum.com serving-sys.com flashtalking.com imrworldwide.com " +
        "nr-data.net adition.com undertone.com kargo.com trafficjunky.net onclickads.net adskeeper.com").Split(' ');

    CoreWebView2Environment env;
    readonly WebView2 ui = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Transparent };
    readonly List<Tab> tabs = new();
    readonly Stack<string> closed = new();
    List<Visit> history = new();
    Settings settings = new();
    Tab active, split;
    Rectangle content = new(260, 44, 800, 600);
    bool overlay, uiReady, dirty, pageFullscreen, winFullscreen;
    int nextId, blockedTotal;
    FormWindowState savedState; Rectangle savedBounds;
    readonly System.Windows.Forms.Timer pump = new() { Interval = 70 };
    readonly System.Windows.Forms.Timer slow = new() { Interval = 3000 };
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(3) };
    int slowTicks;

    public MainForm()
    {
        Text = "Wisp";
        BackColor = Color.Black;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1500, 940);
        MinimumSize = new Size(720, 460);
        KeyPreview = true;
        Controls.Add(ui);
        Load += async (s, e) => await Init();
        FormClosing += (s, e) =>
        {
            SaveAll();
            if (settings.clearOnExit)   // wipe history and the profile folder's browsing data on exit
            {
                history.Clear(); Save("history.json", history);
                try { ui.CoreWebView2?.Profile.ClearBrowsingDataAsync().GetAwaiter(); } catch { }
            }
        };
        pump.Tick += (s, e) => { if (dirty) { dirty = false; PushTabs(); } };
        slow.Tick += async (s, e) => await SlowTick();
    }

    // ---------------------------------------------------------------- window chrome (Windows 11 Mica, no title bar)
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int s);
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr h, ref Margins m);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int i, uint dpi);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int a, int b, int c, int d, int e, int f);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    struct Margins { public int l, r, t, b; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1, mica = 2, round = 2;
        DwmSetWindowAttribute(Handle, 20, ref on, 4);      // dark title/frame
        DwmSetWindowAttribute(Handle, 38, ref mica, 4);    // Mica backdrop
        DwmSetWindowAttribute(Handle, 33, ref round, 4);   // rounded corners
        var m = new Margins { l = -1, r = -1, t = -1, b = -1 };
        DwmExtendFrameIntoClientArea(Handle, ref m);
        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0027); // SWP_FRAMECHANGED|NOMOVE|NOSIZE|NOZORDER
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0083 && m.WParam != IntPtr.Zero && !winFullscreen) // WM_NCCALCSIZE: drop the caption, keep resize borders
        {
            int top = Marshal.PtrToStructure<RECT>(m.LParam).T;
            base.WndProc(ref m);
            var r = Marshal.PtrToStructure<RECT>(m.LParam);
            r.T = top + (IsZoomed(Handle) ? GetSystemMetricsForDpi(33, (uint)DeviceDpi) + GetSystemMetricsForDpi(92, (uint)DeviceDpi) : 0);
            Marshal.StructureToPtr(r, m.LParam, false);
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    void WinCmd(string c)
    {
        switch (c)
        {
            case "min": WindowState = FormWindowState.Minimized; break;
            case "max": WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized; break;
            case "close": Close(); break;
            case "drag": ReleaseCapture(); SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); break;   // like grabbing a title bar
            case "top": ReleaseCapture(); SendMessage(Handle, 0xA1, (IntPtr)12, IntPtr.Zero); break;   // resize from the top edge
            case "topleft": ReleaseCapture(); SendMessage(Handle, 0xA1, (IntPtr)13, IntPtr.Zero); break;
            case "topright": ReleaseCapture(); SendMessage(Handle, 0xA1, (IntPtr)14, IntPtr.Zero); break;
        }
    }

    void SetWinFullscreen(bool on)
    {
        if (on == winFullscreen) return;
        winFullscreen = on;
        if (on)
        {
            savedState = WindowState; savedBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = Screen.FromControl(this).Bounds;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = savedBounds;
            WindowState = savedState;
        }
        Send(new { t = "fullscreen", on = winFullscreen, page = pageFullscreen });
        LayoutViews();
    }

    // ---------------------------------------------------------------- start up
    async Task Init()
    {
        Directory.CreateDirectory(Dir);
        settings = LoadJson<Settings>("settings.json") ?? new Settings();
        history = LoadJson<List<Visit>>("history.json") ?? new();
        var args = "--enable-features=msWebView2EnableDraggableRegions";
        if (!string.IsNullOrWhiteSpace(settings.proxy)) args += " --proxy-server=\"" + settings.proxy.Trim() + "\" --proxy-bypass-list=\"<-loopback>\"";
        if (settings.noWebRtcLeak) args += " --force-webrtc-ip-handling-policy=disable_non_proxied_udp";
        var opts = new CoreWebView2EnvironmentOptions(args);
        env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Dir, "Profile"), opts);
        await ui.EnsureCoreWebView2Async(env);
        var c = ui.CoreWebView2;
        c.SetVirtualHostNameToFolderMapping("wisp.ui", Path.Combine(AppContext.BaseDirectory, "ui"), CoreWebView2HostResourceAccessKind.Allow);
        c.Settings.AreDefaultContextMenusEnabled = false;
        c.Settings.IsZoomControlEnabled = false;
        c.Settings.IsStatusBarEnabled = false;
        c.Settings.IsSwipeNavigationEnabled = false;
        c.WebMessageReceived += (s, e) => { try { OnUi(JsonDocument.Parse(e.WebMessageAsJson).RootElement); } catch (Exception ex) { Debug.WriteLine(ex); } };
        c.NewWindowRequested += (s, e) => { e.Handled = true; _ = NewTab(e.Uri); };
        c.Navigate("https://wisp.ui/index.html");
        pump.Start(); slow.Start();
    }

    async Task Restore()
    {
        var ses = settings.restore ? LoadJson<Session>("session.json") : null;
        if (ses != null && ses.tabs.Count > 0)
        {
            foreach (var st in ses.tabs)
                tabs.Add(new Tab { Id = ++nextId, Url = st.url, Title = st.title ?? st.url, Fav = st.fav ?? "", Pinned = st.pinned, Sleeping = true });
            await Activate(tabs[Math.Clamp(ses.active, 0, tabs.Count - 1)]);   // the rest load only when you open them
        }
        else await NewTab(null);
    }

    // ---------------------------------------------------------------- tabs
    async Task<Tab> NewTab(string url, bool priv = false, bool activate = true, Tab after = null)
    {
        var t = new Tab { Id = ++nextId, Url = string.IsNullOrEmpty(url) ? NewTabUrl : url, Private = priv };
        int at = after != null ? tabs.IndexOf(after) + 1 : (active != null && !active.Pinned ? tabs.IndexOf(active) + 1 : tabs.Count);
        tabs.Insert(Math.Clamp(at, 0, tabs.Count), t);
        if (activate) await Activate(t); else dirty = true;
        return t;
    }

    Task EnsureView(Tab t)
    {
        if (t.Ready != null) return t.Ready;
        t.Ready = CreateView(t);
        return t.Ready;
    }

    async Task CreateView(Tab t)
    {
        var v = new WebView2 { DefaultBackgroundColor = Color.FromArgb(255, 24, 24, 27), Bounds = content };
        t.View = v;
        Controls.Add(v);
        v.BringToFront();
        if (t.Private)
        {
            var o = env.CreateCoreWebView2ControllerOptions();
            o.IsInPrivateModeEnabled = true;
            o.ProfileName = "private";
            await v.EnsureCoreWebView2Async(env, o);
        }
        else await v.EnsureCoreWebView2Async(env);
        Wire(t);
        if (!t.SkipFirstNav) v.CoreWebView2.Navigate(t.Url);
        LayoutViews();
    }

    void Wire(Tab t)
    {
        var c = t.View.CoreWebView2;
        c.SetVirtualHostNameToFolderMapping("wisp.ui", Path.Combine(AppContext.BaseDirectory, "ui"), CoreWebView2HostResourceAccessKind.Allow);
        c.Profile.PreferredColorScheme = settings.darkPages ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Auto;
        c.Profile.PreferredTrackingPreventionLevel = settings.strict ? CoreWebView2TrackingPreventionLevel.Strict : CoreWebView2TrackingPreventionLevel.Balanced;
        c.Settings.IsPasswordAutosaveEnabled = false;
        c.Settings.IsGeneralAutofillEnabled = false;
        c.SourceChanged += (s, e) => { t.Url = c.Source; dirty = true; };
        c.DocumentTitleChanged += (s, e) =>
        {
            t.Title = string.IsNullOrWhiteSpace(c.DocumentTitle) ? t.Url : c.DocumentTitle; dirty = true;
            var h = history.LastOrDefault(); if (h != null && h.url == t.Url && !t.Private) h.title = t.Title;
        };
        c.FaviconChanged += (s, e) => { t.Fav = c.FaviconUri ?? ""; dirty = true; };
        c.NavigationStarting += (s, e) =>
        {
            // HTTPS-only: plain http pages are upgraded (local addresses are left alone)
            if (settings.httpsOnly && e.Uri.StartsWith("http://") && !System.Text.RegularExpressions.Regex.IsMatch(e.Uri, @"^http://(localhost|127\.|10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|\[::1\])"))
            { e.Cancel = true; c.Navigate("https://" + e.Uri.Substring(7)); return; }
            t.Loading = true; t.Blocked = 0; dirty = true;
        };
        c.NavigationCompleted += (s, e) =>
        {
            t.Loading = false; dirty = true;
            if (e.IsSuccess && !t.Private && c.Source.StartsWith("http") && !c.Source.StartsWith("https://wisp.ui")) Remember(c.Source, c.DocumentTitle);
        };
        c.HistoryChanged += (s, e) => { t.CanBack = c.CanGoBack; t.CanFwd = c.CanGoForward; dirty = true; };
        c.IsDocumentPlayingAudioChanged += (s, e) => { t.Audio = c.IsDocumentPlayingAudio; dirty = true; };
        c.IsMutedChanged += (s, e) => { t.Muted = c.IsMuted; dirty = true; };
        c.ContainsFullScreenElementChanged += (s, e) =>
        {
            pageFullscreen = c.ContainsFullScreenElement;   // a video went full screen: the page gets the whole monitor
            SetWinFullscreen(pageFullscreen);
        };
        c.NewWindowRequested += async (s, e) =>
        {
            var d = e.GetDeferral();
            try
            {
                var nt = await NewTab(e.Uri, t.Private, !e.IsUserInitiated ? true : true, t);
                nt.SkipFirstNav = true;
                await EnsureView(nt);
                e.NewWindow = nt.View.CoreWebView2;
                e.Handled = true;
            }
            finally { d.Complete(); }
        };
        c.WebMessageReceived += (s, e) =>   // only the built-in new tab page talks to the browser
        {
            if (!c.Source.StartsWith("https://wisp.ui/")) return;
            try
            {
                var m = JsonDocument.Parse(e.WebMessageAsJson).RootElement;
                var type = m.GetProperty("t").GetString();
                if (type == "go") c.Navigate(ToUrl(m.GetProperty("q").GetString()));
                else if (type == "top") c.PostWebMessageAsJson(JsonSerializer.Serialize(new { t = "top", sites = TopSites(), accent = settings.accent }));
                else if (type == "palette") Send(new { t = "palette" });
            }
            catch { }
        };
        foreach (var hst in BlockHosts)
        {
            c.AddWebResourceRequestedFilter("*://" + hst + "/*", CoreWebView2WebResourceContext.All);
            c.AddWebResourceRequestedFilter("*://*." + hst + "/*", CoreWebView2WebResourceContext.All);
        }
        c.AddWebResourceRequestedFilter("*://connect.facebook.net/*fbevents*", CoreWebView2WebResourceContext.All);
        c.WebResourceRequested += (s, e) =>
        {
            if (!settings.adblock) return;
            e.Response = env.CreateWebResourceResponse(null, 403, "Blocked by Wisp", "");
            t.Blocked++; blockedTotal++; dirty = true;
        };
    }

    async Task Activate(Tab t)
    {
        if (t == null) return;
        if (active != null) active.LastActive = DateTime.Now;
        active = t; t.LastActive = DateTime.Now; t.Sleeping = false;
        if (split == t) split = null;
        dirty = true;
        await EnsureView(t);
        LayoutViews();
        if (!overlay) t.View?.Focus();
    }

    async Task CloseTab(Tab t)
    {
        if (t == null) return;
        int i = tabs.IndexOf(t);
        if (!t.Private && !t.Url.StartsWith("https://wisp.ui")) closed.Push(t.Url);
        tabs.Remove(t);
        if (split == t) split = null;
        if (t.View != null) { Controls.Remove(t.View); t.View.Dispose(); }
        if (tabs.Count == 0) { active = null; await NewTab(null); return; }
        if (active == t) { active = null; await Activate(tabs[Math.Clamp(i, 0, tabs.Count - 1)]); }
        dirty = true;
    }

    Tab Find(JsonElement m) { int id = m.TryGetProperty("id", out var p) ? p.GetInt32() : active?.Id ?? 0; return tabs.FirstOrDefault(x => x.Id == id); }

    void LayoutViews()
    {
        Rectangle r = pageFullscreen ? ClientRectangle : content;
        int gap = (int)(8 * DeviceDpi / 96.0), rad = pageFullscreen ? 0 : (int)(10 * DeviceDpi / 96.0);
        bool sp = split != null && split != active && split.View != null && !pageFullscreen;
        foreach (var t in tabs)
        {
            if (t.View == null) continue;
            bool show = !overlay && (t == active || (sp && t == split));
            Rectangle b = r;
            if (sp && t == active) b = new Rectangle(r.X, r.Y, (r.Width - gap) / 2, r.Height);
            if (sp && t == split) b = new Rectangle(r.X + (r.Width + gap) / 2, r.Y, r.Width - (r.Width + gap) / 2, r.Height);
            if (t.View.Bounds != b || t.View.Tag as string != rad + "") { t.View.Bounds = b; t.View.Tag = rad + ""; SetRound(t.View, b.Size, rad); }
            if (t.View.Visible != show) t.View.Visible = show;
            try { if (t.View.CoreWebView2 != null) t.View.CoreWebView2.MemoryUsageTargetLevel = show ? CoreWebView2MemoryUsageTargetLevel.Normal : CoreWebView2MemoryUsageTargetLevel.Low; } catch { }
        }
    }

    static void SetRound(Control c, Size s, int rad)
    {
        if (rad <= 0) { c.Region = null; return; }
        var h = CreateRoundRectRgn(0, 0, s.Width + 1, s.Height + 1, rad * 2, rad * 2);
        c.Region = Region.FromHrgn(h);
        DeleteObject(h);
    }

    // ---------------------------------------------------------------- messages from the interface
    async void OnUi(JsonElement m)
    {
        string type = m.GetProperty("t").GetString();
        Tab t;
        switch (type)
        {
            case "ready":
                uiReady = true;
                Send(new { t = "init", settings, version = "1.0" });
                if (tabs.Count == 0) await Restore();
                PushTabs();
                break;
            case "rect":
                double dpr = m.GetProperty("dpr").GetDouble();
                content = new Rectangle((int)Math.Round(m.GetProperty("x").GetDouble() * dpr), (int)Math.Round(m.GetProperty("y").GetDouble() * dpr),
                                        (int)Math.Round(m.GetProperty("w").GetDouble() * dpr), (int)Math.Round(m.GetProperty("h").GetDouble() * dpr));
                LayoutViews();
                break;
            case "go":
                string q = m.GetProperty("q").GetString();
                bool inNew = m.TryGetProperty("newTab", out var nt) && nt.GetBoolean();
                if (inNew || active == null) await NewTab(ToUrl(q));
                else { await EnsureView(active); active.View.CoreWebView2.Navigate(ToUrl(q)); active.View.Focus(); }
                break;
            case "newTab": await NewTab(m.TryGetProperty("url", out var u) ? u.GetString() : null, m.TryGetProperty("private", out var pv) && pv.GetBoolean()); break;
            case "activate": await Activate(Find(m)); break;
            case "close": await CloseTab(Find(m)); break;
            case "pin": t = Find(m); if (t != null) { t.Pinned = !t.Pinned; tabs.Remove(t); tabs.Insert(t.Pinned ? tabs.Count(x => x.Pinned) : tabs.Count(x => x.Pinned), t); dirty = true; } break;
            case "move":
                t = Find(m); int to = m.GetProperty("to").GetInt32();
                if (t != null) { tabs.Remove(t); tabs.Insert(Math.Clamp(to, 0, tabs.Count), t); dirty = true; }
                break;
            case "back": if (active?.View?.CoreWebView2?.CanGoBack == true) active.View.CoreWebView2.GoBack(); break;
            case "fwd": if (active?.View?.CoreWebView2?.CanGoForward == true) active.View.CoreWebView2.GoForward(); break;
            case "reload": if (active?.Loading == true) active.View?.CoreWebView2?.Stop(); else active?.View?.CoreWebView2?.Reload(); break;
            case "win": WinCmd(m.GetProperty("c").GetString()); break;
            case "overlay":
                bool on = m.GetProperty("on").GetBoolean();
                if (on && active?.View?.CoreWebView2 != null && !overlay)
                {
                    string img = "";
                    try
                    {
                        using var ms = new MemoryStream();
                        await active.View.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, ms);
                        img = "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
                    }
                    catch { }
                    Send(new { t = "snap", img, split = split != null });
                }
                else if (!on) { overlay = false; LayoutViews(); if (m.TryGetProperty("focusPage", out var fp) && fp.GetBoolean()) active?.View?.Focus(); }
                break;
            case "hideViews": overlay = true; LayoutViews(); ui.Focus(); break;
            case "suggest": _ = Suggest(m.GetProperty("q").GetString()); break;
            case "hist": Send(new { t = "hist", items = history.OrderByDescending(h => h.time).Take(1500) }); break;
            case "settings":
                settings = JsonSerializer.Deserialize<Settings>(m.GetProperty("s").GetRawText()) ?? settings;
                Save("settings.json", settings);
                foreach (var x in tabs) try { if (x.View?.CoreWebView2 != null) x.View.CoreWebView2.Profile.PreferredColorScheme = settings.darkPages ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Auto; } catch { }
                break;
            case "cmd": await Command(m.GetProperty("c").GetString(), m); break;
        }
    }

    async Task Command(string c, JsonElement m)
    {
        var cw = active?.View?.CoreWebView2;
        switch (c)
        {
            case "split":
                if (split != null) split = null;
                else
                {
                    Tab other = m.TryGetProperty("id", out _) ? Find(m) : tabs.Where(x => x != active).OrderByDescending(x => x.LastActive).FirstOrDefault();
                    if (other == null || other == active) other = await NewTab(null, false, false);
                    split = other; other.Sleeping = false;
                    await EnsureView(other);
                }
                dirty = true; LayoutViews(); break;
            case "swap": if (split != null) { var a = active; active = split; split = a; dirty = true; LayoutViews(); } break;
            case "reopen": if (closed.Count > 0) await NewTab(closed.Pop()); break;
            case "private": await NewTab(null, true); break;
            case "mute": if (cw != null) cw.IsMuted = !cw.IsMuted; break;
            case "devtools": cw?.OpenDevToolsWindow(); break;
            case "zoomIn": if (active?.View != null) active.View.ZoomFactor = Math.Min(3, active.View.ZoomFactor + 0.1); Toast("Zoom " + Math.Round(active.View.ZoomFactor * 100) + "%"); break;
            case "zoomOut": if (active?.View != null) active.View.ZoomFactor = Math.Max(0.3, active.View.ZoomFactor - 0.1); Toast("Zoom " + Math.Round(active.View.ZoomFactor * 100) + "%"); break;
            case "zoomReset": if (active?.View != null) active.View.ZoomFactor = 1; Toast("Zoom 100%"); break;
            case "copy": if (active != null) { Clipboard.SetText(active.Url); Toast("Link copied"); } break;
            case "duplicate": if (active != null) await NewTab(active.Url, active.Private); break;
            case "print": cw?.ShowPrintUI(CoreWebView2PrintDialogKind.Browser); break;
            case "find": active?.View?.Focus(); SendKeys.Send("^f"); break;
            case "shot":
                if (cw == null) break;
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Wisp");
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, "wisp-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png");
                using (var fs = File.Create(file)) await cw.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                Toast("Screenshot saved to Pictures\\Wisp");
                break;
            case "pip":
                if (cw == null) break;
                var r = await cw.ExecuteScriptAsync("(async()=>{const v=[...document.querySelectorAll('video')].sort((a,b)=>b.clientWidth*b.clientHeight-a.clientWidth*a.clientHeight)[0];if(!v)return 'none';try{await v.requestPictureInPicture();return 'ok'}catch(e){return 'blocked'}})()");
                Toast(r.Contains("none") ? "No video on this page" : "Picture in picture");
                break;
            case "clearData":
                history.Clear(); Save("history.json", history);
                await ui.CoreWebView2.Profile.ClearBrowsingDataAsync();
                Toast("History, cookies and cache cleared");
                break;
            case "sleepAll":
                int n = 0;
                foreach (var x in tabs.Where(x => x != active && x != split && x.View?.CoreWebView2 != null && !x.Audio))
                    if (await x.View.CoreWebView2.TrySuspendAsync()) { x.Sleeping = true; n++; }
                dirty = true; Toast(n + " tab" + (n == 1 ? "" : "s") + " put to sleep");
                break;
            case "closeOthers":
                foreach (var x in tabs.Where(x => x != active && !x.Pinned).ToList()) await CloseTab(x);
                break;
            case "fullscreen": SetWinFullscreen(!winFullscreen); break;
            case "openDownloads": cw?.OpenDefaultDownloadDialog(); break;
            case "restart": SaveAll(); Process.Start(Environment.ProcessPath); Close(); break;
        }
    }

    // ---------------------------------------------------------------- keyboard shortcuts (work wherever focus is)
    protected override bool ProcessCmdKey(ref Message msg, Keys k)
    {
        bool ctrl = (k & Keys.Control) != 0, shift = (k & Keys.Shift) != 0, alt = (k & Keys.Alt) != 0;
        Keys key = k & Keys.KeyCode;
        string send = null;
        if (ctrl && !alt)
        {
            if (key == Keys.T && !shift) { _ = NewTab(null); return true; }
            if (key == Keys.T && shift) { _ = Command("reopen", default); return true; }
            if (key == Keys.N && shift) { _ = Command("private", default); return true; }
            if (key == Keys.W) { _ = CloseTab(active); return true; }
            if (key == Keys.L || key == Keys.K) send = "palette";
            if (key == Keys.F && shift) send = "focus";
            if (key == Keys.S && shift) { _ = Command("split", default); return true; }
            if (key == Keys.B && shift) send = "sidebar";
            if (key == Keys.D) { if (active != null) { active.Pinned = !active.Pinned; tabs.Remove(active); tabs.Insert(tabs.Count(x => x.Pinned), active); dirty = true; } return true; }
            if (key == Keys.Tab) { Cycle(shift ? -1 : 1); return true; }
            if (key >= Keys.D1 && key <= Keys.D9 && !shift) { int i = key - Keys.D1; var list = tabs; _ = Activate(i == 8 ? list.LastOrDefault() : list.ElementAtOrDefault(i)); return true; }
            if (key == Keys.R) { active?.View?.CoreWebView2?.Reload(); return true; }
        }
        if (key == Keys.F11) { SetWinFullscreen(!winFullscreen); return true; }
        if (key == Keys.F5) { active?.View?.CoreWebView2?.Reload(); return true; }
        if (alt && key == Keys.Left) { if (active?.View?.CoreWebView2?.CanGoBack == true) active.View.CoreWebView2.GoBack(); return true; }
        if (alt && key == Keys.Right) { if (active?.View?.CoreWebView2?.CanGoForward == true) active.View.CoreWebView2.GoForward(); return true; }
        if (key == Keys.Escape && winFullscreen && !pageFullscreen) { SetWinFullscreen(false); return true; }
        if (send != null) { Send(new { t = send }); if (send == "palette") ui.Focus(); return true; }
        return base.ProcessCmdKey(ref msg, k);
    }

    void Cycle(int d)
    {
        if (tabs.Count < 2 || active == null) return;
        int i = (tabs.IndexOf(active) + d + tabs.Count) % tabs.Count;
        _ = Activate(tabs[i]);
    }

    // ---------------------------------------------------------------- helpers
    string ToUrl(string q)
    {
        q = (q ?? "").Trim();
        if (q.Length == 0) return NewTabUrl;
        if (q.StartsWith("http://") || q.StartsWith("https://") || q.StartsWith("file:") || q.StartsWith("edge:") || q.StartsWith("about:")) return q;
        if (!q.Contains(' ') && (q.StartsWith("localhost") || System.Text.RegularExpressions.Regex.IsMatch(q, @"^[\w-]+(\.[\w-]+)+(:\d+)?(/.*)?$") || System.Net.IPAddress.TryParse(q.Split('/')[0].Split(':')[0], out _)))
            return (q.StartsWith("localhost") || char.IsDigit(q[0]) ? "http://" : "https://") + q;
        string e = Uri.EscapeDataString(q);
        return settings.engine switch
        {
            "duckduckgo" => "https://duckduckgo.com/?q=" + e,
            "bing" => "https://www.bing.com/search?q=" + e,
            "brave" => "https://search.brave.com/search?q=" + e,
            _ => "https://www.google.com/search?q=" + e,
        };
    }

    async Task Suggest(string q)
    {
        if (string.IsNullOrWhiteSpace(q)) return;
        try
        {
            var txt = await http.GetStringAsync("https://suggestqueries.google.com/complete/search?client=firefox&q=" + Uri.EscapeDataString(q));
            var arr = JsonDocument.Parse(txt).RootElement[1].EnumerateArray().Select(x => x.GetString()).Take(6).ToArray();
            Send(new { t = "suggest", q, items = arr });
        }
        catch { }
    }

    void Remember(string url, string title)
    {
        var h = history.FirstOrDefault(x => x.url == url);
        long now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        if (h != null) { history.Remove(h); h.count++; h.time = now; if (!string.IsNullOrEmpty(title)) h.title = title; history.Add(h); }
        else history.Add(new Visit { url = url, title = string.IsNullOrEmpty(title) ? url : title, time = now, count = 1 });
        if (history.Count > 4000) history.RemoveRange(0, history.Count - 4000);
    }

    object TopSites()
    {
        return history.GroupBy(h => { try { return new Uri(h.url).Host.Replace("www.", ""); } catch { return h.url; } })
            .Select(g => new { host = g.Key, url = g.OrderByDescending(x => x.count).First().url, title = g.OrderByDescending(x => x.count).First().title, score = g.Sum(x => x.count) })
            .OrderByDescending(x => x.score).Take(8).ToList();
    }

    void Toast(string text) => Send(new { t = "toast", text });

    void Send(object o) { if (uiReady) try { ui.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(o, Js)); } catch { } }

    void PushTabs()
    {
        Send(new
        {
            t = "tabs",
            active = active?.Id ?? 0,
            split = split?.Id ?? 0,
            tabs = tabs.Select(x => new
            {
                id = x.Id, url = x.Url, title = x.Title, fav = x.Fav, pinned = x.Pinned, priv = x.Private, loading = x.Loading,
                sleeping = x.Sleeping || x.View == null, audio = x.Audio, muted = x.Muted, back = x.CanBack, fwd = x.CanFwd, blocked = x.Blocked
            })
        });
    }

    async Task SlowTick()
    {
        // memory used by the whole browser: this app plus every WebView2 process it owns
        long mem = 0;
        try
        {
            mem = Process.GetCurrentProcess().PrivateMemorySize64;
            foreach (var p in env.GetProcessInfos()) try { mem += Process.GetProcessById(p.ProcessId).PrivateMemorySize64; } catch { }
        }
        catch { }
        Send(new { t = "stats", mem = mem / 1048576, blocked = blockedTotal, tabs = tabs.Count, awake = tabs.Count(x => x.View != null && !x.Sleeping) });

        // tab sleeping: hidden tabs you haven't looked at for a while stop using CPU and most memory
        if (settings.sleepMin > 0)
            foreach (var x in tabs.Where(x => x != active && x != split && !x.Sleeping && !x.Audio && x.View?.CoreWebView2 != null && (DateTime.Now - x.LastActive).TotalMinutes >= settings.sleepMin).ToList())
                try { if (await x.View.CoreWebView2.TrySuspendAsync()) { x.Sleeping = true; dirty = true; } } catch { }

        if (++slowTicks % 20 == 0) SaveAll();
    }

    void SaveAll()
    {
        try
        {
            var keep = tabs.Where(x => !x.Private).ToList();
            Save("session.json", new Session
            {
                tabs = keep.Select(x => new SavedTab { url = x.Url, title = x.Title, fav = x.Fav, pinned = x.Pinned }).ToList(),
                active = Math.Max(0, keep.IndexOf(active))
            });
            Save("history.json", history);
        }
        catch { }
    }

    static T LoadJson<T>(string f) where T : class
    {
        try { var p = Path.Combine(Dir, f); return File.Exists(p) ? JsonSerializer.Deserialize<T>(File.ReadAllText(p)) : null; } catch { return null; }
    }
    static void Save(string f, object o)
    {
        var p = Path.Combine(Dir, f);
        File.WriteAllText(p + ".tmp", JsonSerializer.Serialize(o, Js));
        File.Move(p + ".tmp", p, true);
    }
}
