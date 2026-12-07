// MSFS 2024 Cursor Keeper v2.3.2 - standalone build.
// Event-driven: resets the sim's mouse-inactivity timer by injecting a 1 px move-and-return
// whenever the LEFT mouse button is pressed or the wheel is scrolled while MSFS 2024 is the
// foreground window (pointer over it, right button not held). No periodic keeping: without
// clicks/scrolls the cursor behaves exactly as vanilla. Injected events (hDevice=NULL) never
// count as input here, so the tool cannot re-trigger itself. Self-exits ~60 s after the sim closes.
// Build: csc /nologo /target:winexe /win32icon:icon.ico /win32manifest:keeper.manifest
//        /out:msfs-cursor-keeper.exe keeper.cs keeper-attrs.cs
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

static class Keeper {
  public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  public struct WNDCLASSEX {
    public uint cbSize; public uint style; public WndProcDelegate lpfnWndProc; public int cbClsExtra; public int cbWndExtra;
    public IntPtr hInstance; public IntPtr hIcon; public IntPtr hCursor; public IntPtr hbrBackground;
    [MarshalAs(UnmanagedType.LPWStr)] public string lpszMenuName;
    [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
    public IntPtr hIconSm;
  }
  [StructLayout(LayoutKind.Sequential)]
  public struct RAWINPUTDEVICE { public ushort usUsagePage; public ushort usUsage; public uint dwFlags; public IntPtr hwndTarget; }
  [StructLayout(LayoutKind.Sequential)]
  public struct RAWINPUTHEADER { public uint dwType; public uint dwSize; public IntPtr hDevice; public IntPtr wParam; }
  [StructLayout(LayoutKind.Sequential)]
  public struct POINT { public int X; public int Y; }
  [StructLayout(LayoutKind.Sequential)]
  public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }
  [StructLayout(LayoutKind.Sequential)]
  public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
  [StructLayout(LayoutKind.Sequential)]
  public struct INPUT { public uint type; public MOUSEINPUT mi; }

  [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassExW(ref WNDCLASSEX lpwcx);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int w, int h, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
  [DllImport("user32.dll")] static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
  [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);
  [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);
  [DllImport("user32.dll")] static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
  [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG lpMsg);
  [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref MSG lpMsg);
  [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
  [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
  [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
  [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);

  static WndProcDelegate keepAlive;
  static object Gate = new object();
  static int PendLMB = 0;
  static int PendWheel = 0;
  static string LogPath = "";
  static object LogLock = new object();
  static NotifyIcon tray = null;
  static int LogDays = 30;
  static bool ClearLog = false;
  static DateTime lastRotationDate = DateTime.Now.Date;
  const string Version = "2.3.2";

  static IntPtr WndProc(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam) {
    if (msg == 0x00FF) {
      uint size = 0;
      uint hdrSize = (uint)Marshal.SizeOf(typeof(RAWINPUTHEADER));
      GetRawInputData(lParam, 0x10000003, IntPtr.Zero, ref size, hdrSize);
      if (size >= 40) {
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        if (GetRawInputData(lParam, 0x10000003, buf, ref size, hdrSize) == size) {
          RAWINPUTHEADER hdr = (RAWINPUTHEADER)Marshal.PtrToStructure(buf, typeof(RAWINPUTHEADER));
          if (hdr.dwType == 0 && hdr.hDevice != IntPtr.Zero) {   // physical mouse only; injected (hDevice=NULL) never counts
            short bf = Marshal.ReadInt16(buf, 28);               // RAWMOUSE.ulButtons
            if ((bf & 0x0001) != 0) { Interlocked.Increment(ref PendLMB); }     // left button DOWN
            if ((bf & 0x0600) != 0) { Interlocked.Increment(ref PendWheel); }   // wheel / h-wheel
          }
        }
        Marshal.FreeHGlobal(buf);
      }
    }
    return DefWindowProcW(h, msg, wParam, lParam);
  }

  static string Start() {
    keepAlive = new WndProcDelegate(WndProc);
    IntPtr hInst = GetModuleHandleW(null);
    WNDCLASSEX wc = new WNDCLASSEX();
    wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
    wc.lpfnWndProc = keepAlive;
    wc.hInstance = hInst;
    wc.lpszClassName = "MSFS_CursorKeeper_WndClass";   // fixed name: no per-run randomness
    if (RegisterClassExW(ref wc) == 0) return "RegisterClass failed err=" + Marshal.GetLastWin32Error();
    IntPtr hwnd = CreateWindowExW(0, wc.lpszClassName, "msfs-cursor-keeper", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
    if (hwnd == IntPtr.Zero) return "CreateWindow failed err=" + Marshal.GetLastWin32Error();
    RAWINPUTDEVICE[] rids = new RAWINPUTDEVICE[1];
    rids[0].usUsagePage = 1; rids[0].usUsage = 2; rids[0].dwFlags = 0x00000100; rids[0].hwndTarget = hwnd;   // mouse, RIDEV_INPUTSINK
    if (!RegisterRawInputDevices(rids, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)))) return "RegisterRawInputDevices failed err=" + Marshal.GetLastWin32Error();
    return "ok hwnd=" + hwnd.ToString();
  }

  static void Pump() {
    MSG m;
    while (PeekMessageW(out m, IntPtr.Zero, 0, 0, 1)) {
      TranslateMessage(ref m);
      DispatchMessageW(ref m);
    }
  }

  static string DrainPending() {
    int l, w;
    lock (Gate) { l = PendLMB; w = PendWheel; PendLMB = 0; PendWheel = 0; }
    if (l == 0 && w == 0) return "";
    StringBuilder sb = new StringBuilder();
    if (l > 0) sb.Append("LMB-down x").Append(l).Append(' ');
    if (w > 0) sb.Append("wheel x").Append(w);
    return sb.ToString().TrimEnd();
  }

  static uint ForegroundPid() { uint pid = 0; GetWindowThreadProcessId(GetForegroundWindow(), out pid); return pid; }
  static uint UnderCursorPid() { POINT p; GetCursorPos(out p); uint pid = 0; GetWindowThreadProcessId(WindowFromPoint(p), out pid); return pid; }
  // Live async state, not raw-input tracking: v2.3.1 tracked button flags here and a missed
  // right-button UP event (queue overflow under load, or driver re-injection with hDevice=NULL)
  // stuck the free-look gate at "held" for the whole session. GetAsyncKeyState cannot get stuck.
  static bool RButtonDown() { return (GetAsyncKeyState(0x02) & 0x8000) != 0; }

  static int Nudge(int gapMs) {
    INPUT[] a = new INPUT[1];
    int size = Marshal.SizeOf(typeof(INPUT));
    a[0].type = 0; a[0].mi.dx = 1; a[0].mi.dy = 0; a[0].mi.dwFlags = 0x0001; a[0].mi.dwExtraInfo = new IntPtr(0x4B4550);
    int n = (int)SendInput(1, a, size);
    if (gapMs > 0) Thread.Sleep(gapMs);
    a[0].mi.dx = -1;
    n += (int)SendInput(1, a, size);
    return n;
  }

  // Age-based log pruning: removes lines whose leading timestamp (dd.MM.yyyy HH:mm:ss.fff)
  // is older than LogDays. Unrecognized lines are kept. Runs at startup and once per calendar day.
  static void RotateLog() {
    if (LogDays <= 0) return;   // 0 = keep everything
    try {
      if (!File.Exists(LogPath)) return;
      DateTime cutoff = DateTime.Now.AddDays(-LogDays);
      string[] lines = File.ReadAllLines(LogPath);
      StringBuilder keep = new StringBuilder();
      int removed = 0;
      foreach (string line in lines) {
        DateTime ts = DateTime.MinValue;
        bool parsed = line.Length > 23 &&
          DateTime.TryParseExact(line.Substring(0, 23), "dd.MM.yyyy HH:mm:ss.fff",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out ts);
        if (parsed && ts < cutoff) { removed++; continue; }
        keep.AppendLine(line);
      }
      if (removed > 0) {
        File.WriteAllText(LogPath, keep.ToString(), new UTF8Encoding(false));
        W("log rotation: removed " + removed + " line(s) older than " + LogDays + " day(s)");
      }
    } catch (Exception ex) { try { W("log rotation failed: " + ex.Message); } catch { } }
  }

  static void HideTray() {
    try {
      if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
    } catch { }
  }

  static void W(string s) {
    try {
      string line = DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss.fff") + " " + s;
      lock (LogLock) { File.AppendAllText(LogPath, line + "\r\n", new UTF8Encoding(false)); }
    } catch { }
  }

  [STAThread]
  static int Main(string[] args) {
    bool dryRun = false, quiet = false;
    int gap = 30, maxMin = 0, maxSec = 0;
    LogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MSFS-CursorKeeper", "keeper.log");
    for (int i = 0; i < args.Length; i++) {
      string a = args[i].ToLowerInvariant().TrimStart('-', '/');
      if (a == "nudgegapms" && i + 1 < args.Length) { int.TryParse(args[++i], out gap); }
      else if (a == "maxminutes" && i + 1 < args.Length) { int.TryParse(args[++i], out maxMin); }
      else if (a == "maxseconds" && i + 1 < args.Length) { int.TryParse(args[++i], out maxSec); }
      else if (a == "dryrun") { dryRun = true; }
      else if (a == "quiet") { quiet = true; }
      else if (a == "logdays" && i + 1 < args.Length) { int.TryParse(args[++i], out LogDays); }
      else if (a == "clearlog") { ClearLog = true; }
      else if (a == "log" && i + 1 < args.Length) { LogPath = args[++i]; }
    }
    bool createdNew = false;
    Mutex mx = null;
    try { mx = new Mutex(true, "MSFS_CursorKeeper_SingleInstance", out createdNew); } catch { }
    if (!createdNew) return 3;   // already running - exit silently
    try {
      Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
    } catch { }
    if (ClearLog) { try { File.Delete(LogPath); } catch { } }
    RotateLog();
    if (quiet) { /* kept for compatibility: file logging still on */ }
    string st = Start();
    if (!st.StartsWith("ok")) { W("FATAL " + st); return 2; }

    // system tray icon (same artwork as the exe icon) with an Open log / Exit menu
    try {
      Icon appIcon = Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName);
      tray = new NotifyIcon();
      tray.Icon = appIcon ?? SystemIcons.Application;
      tray.Text = "MSFS Cursor Keeper";
      tray.Visible = true;
      ContextMenuStrip menu = new ContextMenuStrip();
      ToolStripMenuItem miLog = new ToolStripMenuItem("Open log");
      miLog.Click += delegate {
        try { Process.Start(new ProcessStartInfo(LogPath) { UseShellExecute = true }); }
        catch { try { Process.Start("explorer.exe", "/select,\"" + LogPath + "\""); } catch { } }
      };
      ToolStripMenuItem miExit = new ToolStripMenuItem("Exit");
      miExit.Click += delegate {
        W("stop: exit requested from tray");
        HideTray();
        Environment.Exit(0);
      };
      menu.Items.Add(miLog);
      menu.Items.Add(new ToolStripSeparator());
      menu.Items.Add(miExit);
      tray.ContextMenuStrip = menu;
    } catch (Exception tex) {
      tray = null;
      W("tray icon unavailable: " + tex.Message);
    }

    string mode = dryRun ? "DRY-RUN" : "LIVE";
    W("start v" + Version + " mode=" + mode + " nudgeGapMs=" + gap + " maxMinutes=" + maxMin + " maxSeconds=" + maxSec + " logDays=" + LogDays + " clearLog=" + ClearLog + " " + st + " exe=" + Process.GetCurrentProcess().MainModule.FileName);
    DateTime t0 = DateTime.Now;
    int nNudge = 0;
    DateTime lastIgnoreLog = DateTime.MinValue;
    Process game = null;
    DateTime? gameGoneSince = null;
    DateTime nextGameQuery = DateTime.MinValue;
    while (true) {
      Pump();
      DateTime now = DateTime.Now;
      if (maxMin > 0 && (now - t0).TotalMinutes >= maxMin) { W("stop: time limit reached"); break; }
      if (maxSec > 0 && (now - t0).TotalSeconds >= maxSec) { W("stop: time limit reached"); break; }
      if (DateTime.Now.Date != lastRotationDate) { lastRotationDate = DateTime.Now.Date; RotateLog(); }
      try { if (game != null && game.HasExited) game = null; } catch { game = null; }
      if (game == null && now >= nextGameQuery) {
        nextGameQuery = now.AddSeconds(1);
        Process[] ps = Process.GetProcessesByName("FlightSimulator2024");
        if (ps.Length > 0) { game = ps[0]; gameGoneSince = null; W("game found pid=" + game.Id); }
      }
      if (game == null) {
        if (gameGoneSince == null) { gameGoneSince = now; W("waiting for the game"); }
        else if ((now - gameGoneSince.Value).TotalSeconds > 60) { W("stop: game is not running"); break; }
        Thread.Sleep(200);
        continue;
      }
      string ev = DrainPending();
      if (ev != "") {
        uint fg = ForegroundPid(), under = UnderCursorPid();
        bool rmb = RButtonDown();
        if (fg == (uint)game.Id && under == (uint)game.Id && !rmb) {
          if (dryRun) { W("would nudge (reason: " + ev + ")"); }
          else {
            int n = Nudge(gap);
            nNudge++;
            W("nudge #" + nNudge + " (reason: " + ev + ") accepted=" + n);
          }
        } else if ((now - lastIgnoreLog).TotalSeconds >= 5) {
          lastIgnoreLog = now;
          W("ignored (reason: " + ev + ") foreground=" + fg + " under-cursor=" + under + " rmb-down=" + rmb + " (game pid " + game.Id + ")");
        }
      }
      Thread.Sleep(15);
    }
    HideTray();
    W("end nudges=" + nNudge);
    if (mx != null) { try { mx.ReleaseMutex(); } catch { } }
    return 0;
  }
}
