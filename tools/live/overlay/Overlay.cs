using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal class Feed {
    public string status, encounter, message;
    public int floor;
    public bool won;
    public int startHp, endHp;
    public ActionInfo action;
    public State view;
    public Turn[] turns;
    public Decision[] decisions;
}
internal class ActionInfo { public string type, name, target, text; public int slot; }
internal class State { public int floor, turn; }
internal class Turn { public State state; public ActionInfo[] actions; }
internal class Decision { public string kind, pick; public bool untrained; }

internal sealed class Overlay : Form {
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int left, top, right, bottom; }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr window, ref Point point);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [StructLayout(LayoutKind.Sequential)] struct Pt { public int x, y; public Pt(int x, int y) { this.x = x; this.y = y; } }
    [StructLayout(LayoutKind.Sequential)] struct Sz { public int cx, cy; public Sz(int w, int h) { cx = w; cy = h; } }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct Blend { public byte op, flags, alpha, format; }
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref Pt pos, ref Sz size, IntPtr src, ref Pt srcPos, int key, ref Blend blend, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

    readonly HttpClient client = new HttpClient(new HttpClientHandler { UseProxy = false }) {
        BaseAddress = new Uri("http://127.0.0.1:8766/"), Timeout = TimeSpan.FromSeconds(2)
    };
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 250 };
    NotifyIcon tray;
    readonly Panel_ view = new Panel_();
    Dictionary<string,string> names = new Dictionary<string,string>();
    Feed plan, choices;
    DateTime nextPlan, nextNames;
    bool fetching, paused, onLeft;
    int lastPid, turn, floor;
    bool gameFocused;
    string drawn = "";
    Rectangle gameArea;

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams {
        get {
            var p = base.CreateParams;
            p.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020 | 0x00080000; // no activate, tool window, click-through, layered
            return p;
        }
    }
    Overlay() {
        Text = "RAI 전투 추천"; TopMost = true; ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual;
        var menu = new ContextMenuStrip();
        menu.Items.Add("왼쪽 / 오른쪽 전환", null, delegate { onLeft = !onLeft; });
        var pause = new ToolStripMenuItem("잠시 숨기기") { CheckOnClick = true };
        pause.CheckedChanged += delegate { paused = pause.Checked; }; menu.Items.Add(pause);
        menu.Items.Add("종료", null, delegate { Close(); Application.ExitThread(); });
        tray = new NotifyIcon { Icon = SystemIcons.Information, Text = Text, ContextMenuStrip = menu, Visible = true };
        timer.Tick += Tick; timer.Start();
    }
    bool PositionOverGame() {
        var hwnd = GetForegroundWindow(); int pid; GetWindowThreadProcessId(hwnd,out pid);
        if (pid != lastPid) {
            lastPid = pid; gameFocused = false;
            try { using (var p = Process.GetProcessById(pid)) gameFocused = p.ProcessName.Equals("SlayTheSpire2",StringComparison.OrdinalIgnoreCase); }
            catch (ArgumentException) {} catch (InvalidOperationException) {}
        }
        Rect r; var origin = new Point();
        if (paused || !gameFocused || !GetClientRect(hwnd,out r) || !ClientToScreen(hwnd,ref origin)) return false;
        gameArea = new Rectangle(origin.X, origin.Y, r.right, r.bottom);
        return true;
    }
    /// <summary>Render the panel and hand it to Windows with per-pixel alpha (smooth corners and shadow).</summary>
    void Paint_() {
        if (gameArea.Width <= 0) return;
        float scale = Math.Max(.8f, Math.Min(1.8f, gameArea.Height / 1080f));
        string signature = view.Signature() + "|" + gameArea + "|" + onLeft;
        if (signature == drawn) return;
        using (var bmp = view.Render(scale, gameArea.Height * 3 / 4)) {
            int margin = (int)(10 * scale);
            var pos = new Pt(gameArea.X + (onLeft ? margin : gameArea.Width - bmp.Width - margin), gameArea.Y + gameArea.Height / 8);
            var size = new Sz(bmp.Width, bmp.Height);
            var src = new Pt(0, 0);
            var blend = new Blend { op = 0, flags = 0, alpha = 255, format = 1 };
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hbmp = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, hbmp);
            try { if (UpdateLayeredWindow(Handle, screen, ref pos, ref size, mem, ref src, 0, ref blend, 2)) drawn = signature; }
            finally { SelectObject(mem, old); DeleteObject(hbmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen); }
        }
    }
    async Task<T> Read<T>(string path) { return json.Deserialize<T>(await client.GetStringAsync(path)); }
    string Tr(string s) {
        return Regex.Replace(s ?? "", @"[A-Z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)*", m => {
            string name; return names.TryGetValue(m.Value,out name) ? name : m.Value;
        });
    }
    void Render(Feed current) {
        view.Clear();
        if (current.status == "play" && current.action != null && current.view != null) {
            var a = current.action; turn = current.view.turn; floor = current.view.floor;
            view.Context = floor + "층 · " + turn + "턴";
            view.Now = new Step { Kind = a.type, Name = Tr(a.type == "턴 종료" ? "턴 종료" : a.name), Target = Tr(a.target), Slot = a.slot };
        } else {
            if (current.status != "busy") { floor = 0; turn = 0; }
            view.Status = current.status == "busy" ? "행동 처리 중…" : current.status == "idle" ? "전투 대기 중" :
                current.status == "unsupported" ? "추천할 수 없는 상태" : "게임 연결 대기 중";
        }
        if (plan == null) return;
        if (floor > 0 && plan.floor > 0 && plan.floor != floor) { view.PlanNote = "현재 층 계획 대기 중"; return; }
        if (plan.status == "ready" && floor > 0 && plan.turns != null) {
            view.PlanTitle = "오라클 계획 · " + turn + "턴";
            view.Encounter = Tr(plan.encounter);
            view.Outcome = plan.won ? "HP " + plan.startHp + " → " + plan.endHp : "패배 예상";
            view.Won = plan.won;
            var t = plan.turns.FirstOrDefault(x=>x.state.turn == turn);
            if (t == null) view.PlanNote = "이 턴의 계획 없음";
            else foreach (var a in t.actions) view.Plan.Add(Step.Parse(Tr(a.text)));
        } else if (choices != null && choices.status == "ready" && current.status == "idle" && choices.decisions != null) {
            view.Status = null;
            view.Context = choices.floor + "층";
            foreach (var d in choices.decisions.Where(x=>!x.untrained))
                view.Choices.Add(new Step { Kind = Tr(d.kind), Name = Tr(d.pick) });
        } else if (plan.status == "computing") view.PlanNote = "오라클 계산 중…";
    }
    async void Tick(object sender, EventArgs e) {
        if (!PositionOverGame()) { if (Visible) Hide(); return; }
        if (!Visible) { drawn = ""; Show(); }
        Paint_();
        if (fetching) return;
        fetching = true;
        try {
            var current = await Read<Feed>("advice"); if (IsDisposed) return;
            if (DateTime.UtcNow >= nextPlan) {
                nextPlan = DateTime.UtcNow.AddSeconds(1);
                plan = await Read<Feed>("plan.json"); choices = await Read<Feed>("choices.json");
            }
            if (names.Count == 0 && DateTime.UtcNow >= nextNames) {
                nextNames = DateTime.UtcNow.AddSeconds(10);
                names = await Read<Dictionary<string,string>>("names_ko.json");
            }
            if (!IsDisposed) { Render(current); Paint_(); }
        } catch (Exception) {
            if (!IsDisposed) { plan = choices = null; view.Clear(); view.Status = "추천기 연결 대기 중"; Paint_(); }
        } finally { fetching = false; }
    }
    protected override void Dispose(bool disposing) {
        if (disposing) { timer.Dispose(); tray.Visible = false; tray.Dispose(); client.Dispose(); }
        base.Dispose(disposing);
    }
    [STAThread] static void Main(string[] args) {
        if (args.Length == 2 && args[0] == "--preview") { Panel_.Preview(args[1]); return; }
        bool first;
        using (var instance = new Mutex(true,@"Local\STS2RAIOverlay",out first)) {
            if (!first) return;
            SetProcessDPIAware(); Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            using (var overlay = new Overlay()) Application.Run();
        }
    }
}
