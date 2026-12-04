# Read-only probe: logs OS cursor state + raw input events from every device.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File cursor-probe.ps1 -Seconds 480 -Log <path>
# Creates one hidden window for WM_INPUT only; injects nothing, changes nothing.
# Columns: ms | time | ok flags(CURSOR_SHOWING) h(cursor handle) xy idle(system) midle(since last real mouse event) fg | mouse buttons | device events per window
#   /M mouse, /K keyboard, /H HID (joysticks, gamepads); sig=N = distinct HID payloads in the window (1 = identical reports streaming).
param(
  [int]$Seconds = 480,
  [string]$Log = "$env:TEMP\msfs-cursor-diag\probe.log",
  [int]$WindowMs = 500
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

Add-Type -TypeDefinition @"
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class RawProbe {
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
  public struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public long extra; }
  [StructLayout(LayoutKind.Sequential)]
  public struct LASTINPUTINFO { public int cbSize; public int dwTime; }
  [StructLayout(LayoutKind.Sequential)]
  public struct POINT { public int X; public int Y; }
  [StructLayout(LayoutKind.Sequential)]
  public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }

  [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassExW(ref WNDCLASSEX lpwcx);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int w, int h, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
  [DllImport("user32.dll")] static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
  [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);
  [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint GetRawInputDeviceInfoW(IntPtr hDevice, uint uiCommand, StringBuilder pData, ref uint pcbSize);
  [DllImport("user32.dll")] static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
  [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG lpMsg);
  [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref MSG lpMsg);
  [DllImport("user32.dll", SetLastError = true)] static extern bool GetCursorInfo(ref CURSORINFO pci);
  [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
  [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
  [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);

  static WndProcDelegate keepAlive;
  static Dictionary<long, int> Counts = new Dictionary<long, int>();
  static Dictionary<long, string> Names = new Dictionary<long, string>();
  static Dictionary<long, int> Types = new Dictionary<long, int>();
  static Dictionary<long, HashSet<long>> Sigs = new Dictionary<long, HashSet<long>>();
  static Dictionary<long, int> Bytes = new Dictionary<long, int>();
  public static int LastMouseTick = Environment.TickCount;
  static string Buttons = "";
  public static int Errors = 0;
  public static int Total = 0;

  static string Bf(int f) {
    StringBuilder sb = new StringBuilder();
    if ((f & 0x0001) != 0) sb.Append("L- ");
    if ((f & 0x0002) != 0) sb.Append("L+ ");
    if ((f & 0x0004) != 0) sb.Append("R- ");
    if ((f & 0x0008) != 0) sb.Append("R+ ");
    if ((f & 0x0010) != 0) sb.Append("M- ");
    if ((f & 0x0020) != 0) sb.Append("M+ ");
    if ((f & 0x0040) != 0) sb.Append("B4- ");
    if ((f & 0x0080) != 0) sb.Append("B4+ ");
    if ((f & 0x0100) != 0) sb.Append("B5- ");
    if ((f & 0x0200) != 0) sb.Append("B5+ ");
    if ((f & 0x0C00) != 0) sb.Append("wheel ");
    return sb.ToString();
  }

  static IntPtr WndProc(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam) {
    if (msg == 0x00FF) {
      uint size = 0;
      uint hdrSize = (uint)Marshal.SizeOf(typeof(RAWINPUTHEADER));
      GetRawInputData(lParam, 0x10000003, IntPtr.Zero, ref size, hdrSize);
      if (size > 0) {
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        if (GetRawInputData(lParam, 0x10000003, buf, ref size, hdrSize) == size) {
          RAWINPUTHEADER hdr = (RAWINPUTHEADER)Marshal.PtrToStructure(buf, typeof(RAWINPUTHEADER));
          long dev = (long)hdr.hDevice;
          lock (Counts) {
            int c; Counts.TryGetValue(dev, out c); Counts[dev] = c + 1; Types[dev] = (int)hdr.dwType; Total++;
          }
          if (hdr.dwType == 0) {
            LastMouseTick = Environment.TickCount;
            int bflags = Marshal.ReadInt16(buf, 24 + 4);
            if ((bflags & 0x0FFF) != 0) { string b = Bf(bflags); lock (Counts) { Buttons += b; } }
          } else if (hdr.dwType == 2) {
            int cnt = Marshal.ReadInt32(buf, 24);
            int sz = Marshal.ReadInt32(buf, 28);
            if (cnt > 0 && sz > 0 && sz <= 1024) {
              long sum = 0; int total = cnt * sz; if (total > 1024) total = 1024;
              for (int i = 0; i < total; i++) sum = sum * 31 + Marshal.ReadByte(buf, 32 + i);
              lock (Counts) {
                HashSet<long> set; if (!Sigs.TryGetValue(dev, out set)) { set = new HashSet<long>(); Sigs[dev] = set; }
                if (set.Count < 500) set.Add(sum);
                int bs; Bytes.TryGetValue(dev, out bs); Bytes[dev] = bs + total;
              }
            }
          }
        } else { Errors++; }
        Marshal.FreeHGlobal(buf);
      }
    }
    return DefWindowProcW(h, msg, wParam, lParam);
  }

  static string ShortName(long dev) {
    if (dev == 0) return "INJECTED";
    uint n = 0;
    GetRawInputDeviceInfoW(new IntPtr(dev), 0x20000007, null, ref n);
    if (n == 0) return "dev" + dev.ToString("X");
    StringBuilder sb = new StringBuilder((int)n + 8);
    GetRawInputDeviceInfoW(new IntPtr(dev), 0x20000007, sb, ref n);
    string p = sb.ToString();
    string[] parts = p.Split('#');
    if (parts.Length >= 3) {
      string a = parts[1]; if (a.Length > 64) a = a.Substring(0, 64);
      string b = parts[2]; if (b.Length > 8) b = b.Substring(0, 8);
      return a + "|" + b;
    }
    return p;
  }

  public static string Start() {
    keepAlive = new WndProcDelegate(WndProc);
    IntPtr hInst = GetModuleHandleW(null);
    WNDCLASSEX wc = new WNDCLASSEX();
    wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
    wc.lpfnWndProc = keepAlive;
    wc.hInstance = hInst;
    wc.lpszClassName = "ZC_RawProbe_" + Guid.NewGuid().ToString("N");
    if (RegisterClassExW(ref wc) == 0) return "RegisterClass failed err=" + Marshal.GetLastWin32Error();
    // hidden top-level window (never shown)
    IntPtr hwnd = CreateWindowExW(0, wc.lpszClassName, "rawprobe", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
    if (hwnd == IntPtr.Zero) return "CreateWindow failed err=" + Marshal.GetLastWin32Error();
    ushort[] usages = new ushort[] { 2, 4, 5, 6, 0x39 };   // mouse, joystick, gamepad, keyboard, multi-axis controller
    RAWINPUTDEVICE[] rids = new RAWINPUTDEVICE[usages.Length];
    for (int i = 0; i < usages.Length; i++) {
      rids[i].usUsagePage = 1; rids[i].usUsage = usages[i]; rids[i].dwFlags = 0x00000100; rids[i].hwndTarget = hwnd;
    }
    if (!RegisterRawInputDevices(rids, (uint)rids.Length, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)))) return "RegisterRawInputDevices failed err=" + Marshal.GetLastWin32Error();
    return "ok hwnd=" + hwnd;
  }

  // Pumps the message queue; returns events counted since the previous call.
  public static string Pump() {
    MSG m;
    while (PeekMessageW(out m, IntPtr.Zero, 0, 0, 1)) {
      TranslateMessage(ref m);
      DispatchMessageW(ref m);
    }
    lock (Counts) {
      StringBuilder sb = new StringBuilder();
      if (Counts.Count > 0) {
        List<long> keys = new List<long>(Counts.Keys);
        foreach (long k in keys) {
          string nm;
          if (!Names.TryGetValue(k, out nm)) { nm = ShortName(k); Names[k] = nm; }
          int ty = 0; Types.TryGetValue(k, out ty);
          string ts = ty == 0 ? "M" : (ty == 1 ? "K" : (ty == 2 ? "H" : ty.ToString()));
          sb.Append(nm).Append('/').Append(ts).Append("x").Append(Counts[k]);
          HashSet<long> set;
          if (ty == 2 && Sigs.TryGetValue(k, out set)) { int bs; Bytes.TryGetValue(k, out bs); sb.Append(" sig=").Append(set.Count).Append(" bytes=").Append(bs); }
          sb.Append("  ");
        }
      }
      Counts.Clear(); Sigs.Clear(); Bytes.Clear();
      string btn = Buttons; Buttons = "";
      string res = sb.ToString().TrimEnd();
      if (btn != "") res = "BTN[" + btn.TrimEnd() + "]  " + res;
      return res;
    }
  }

  public static string Read() {
    CURSORINFO ci = new CURSORINFO(); ci.cbSize = 24;   // this OS build (26300) accepts cbSize=24
    bool ok = GetCursorInfo(ref ci);
    LASTINPUTINFO li = new LASTINPUTINFO(); li.cbSize = Marshal.SizeOf(li);
    GetLastInputInfo(ref li);
    POINT p; GetCursorPos(out p);
    uint pid = 0; GetWindowThreadProcessId(GetForegroundWindow(), out pid);
    return "ok=" + (ok ? 1 : 0) + " flags=" + ci.flags + " h=" + (long)ci.hCursor + " xy=" + p.X + "," + p.Y + " idle=" + (Environment.TickCount - (int)li.dwTime) + " midle=" + (Environment.TickCount - LastMouseTick) + " fg=" + pid;
  }
}
"@

$game = Get-Process -Name FlightSimulator2024 -ErrorAction SilentlyContinue | Select-Object -First 1
$gameId = -1
if ($game) { $gameId = $game.Id }
$enc = New-Object System.Text.UTF8Encoding($false)
function W([string]$s) {
  [System.IO.File]::AppendAllText($Log, $s + "`r`n", $enc)
  Write-Output $s
}
function A([string]$s) {
  $s = $s -replace '\{00001812-0000-1000-8000-00805f9b34fb\}_Dev_VID&02046d_PID&b037[^/]*', 'LOGI-MOUSE'
  $s = $s -replace '\{00001812-0000-1000-8000-00805f9b34fb\}_Dev_VID&02046d_PID&b378[^/]*', 'LOGI-KEYS'
  $s = $s -replace '[^ ]*02045e[^/]*', 'XBOX'
  $s = $s -replace 'VID_048D&PID_C988\|[^/]*', 'LENOVO-KB'
  $s = $s -replace 'VID_4098&PID_BC27\|[^/]*', 'DEV-4098BC27'
  $s = $s -replace 'VID_1038&PID_22A1[^/]*', 'STEELSERIES'
  $s = $s -replace 'ELAN06FA\|[^/]*', 'ELAN-TOUCHPAD'
  $s = $s -replace 'HIDCLASS\|[^/]*', 'ROOT-HID'
  $s = $s -replace 'FEIZHI_VIRTUAL_[A-Z]+\\[^/]*', 'FEIZHI'
  return $s
}
$st = [RawProbe]::Start()
W ("start " + (Get-Date -Format 'dd.MM.yyyy HH:mm:ss') + " gamePid=$gameId probe=" + $st)
if (-not $st.StartsWith('ok')) { exit 2 }
$t0 = Get-Date
$end = $t0.AddSeconds($Seconds)
$prevFlags = ''
$prevFg = ''
$lastBeat = $t0
while ((Get-Date) -lt $end) {
  $state = [RawProbe]::Read()
  if ($gameId -gt 0) { $state = $state.Replace(" fg=$gameId ", " fg=$gameId=GAME ") }
  $flags = [regex]::Match($state, 'flags=(\d+)').Groups[1].Value
  $fg = [regex]::Match($state, 'fg=(\d+)').Groups[1].Value
  $now = Get-Date
  $change = ($flags -ne $prevFlags) -or ($fg -ne $prevFg)
  if ($change -or (($now - $lastBeat).TotalMilliseconds -ge $WindowMs)) {
    $ev = A ([RawProbe]::Pump())
    $t = [int](($now - $t0).TotalMilliseconds)
    $line = '{0,7} {1} {2} | {3}' -f $t, $now.ToString('HH:mm:ss.fff'), $state, $ev
    if ($change) { $line = '### ' + $line }
    W $line
    $prevFlags = $flags; $prevFg = $fg; $lastBeat = $now
  }
  Start-Sleep -Milliseconds 15
}
W ("end " + (Get-Date -Format 'dd.MM.yyyy HH:mm:ss') + " totalEvents=" + [RawProbe]::Total + " errors=" + [RawProbe]::Errors)
