// Adapted from claude-win-attention (MIT, Copyright 2026 luzhifang).
// Windows Terminal notification cards for Codex CLI in WSL.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Web.Script.Serialization;

namespace CodexAttention {

[ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ITaskbarList3 {
  void HrInit(); void AddTab(IntPtr h); void DeleteTab(IntPtr h); void ActivateTab(IntPtr h); void SetActiveAlt(IntPtr h);
  void MarkFullscreenWindow(IntPtr h, [MarshalAs(UnmanagedType.Bool)] bool f);
  void SetProgressValue(IntPtr h, ulong done, ulong total); void SetProgressState(IntPtr h, int flags);
  void RegisterTab(IntPtr t, IntPtr m); void UnregisterTab(IntPtr t); void SetTabOrder(IntPtr t, IntPtr b); void SetTabActive(IntPtr t, IntPtr m, uint r);
  void ThumbBarAddButtons(IntPtr h, uint c, IntPtr b); void ThumbBarUpdateButtons(IntPtr h, uint c, IntPtr b); void ThumbBarSetImageList(IntPtr h, IntPtr i);
  void SetOverlayIcon(IntPtr h, IntPtr icon, [MarshalAs(UnmanagedType.LPWStr)] string d);
}
[ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090"), ClassInterface(ClassInterfaceType.None)] class TaskbarListCls {}

static class W {
  [StructLayout(LayoutKind.Sequential)] public struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }
  [DllImport("user32.dll")] public static extern bool FlashWindowEx(ref FLASHWINFO p);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int n);
  [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
  [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);
  [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
  public const string WtClass = "CASCADIA_HOSTING_WINDOW_CLASS";
}

class Alert {
  public string Id = Guid.NewGuid().ToString("N");
  public string Key, Project, Label, Summary, Hint, Glyph, Probe, ThreadName;
  public Color Color; public int Progress; public bool Demo;
  public DateTime Created = DateTime.Now;
  public IntPtr Wt = IntPtr.Zero; public AutomationElement Tab;
  public bool FocusRequested, Located, WaitFg, Badged, Closing, CardHidden, Loaded, Positioned, Overflow;
  public volatile bool TabSelected, TabGone;
  public double TargetTop = double.NaN;
  public Window Card;
}

class Host {
  const double CardSeconds = 1800, BadgeSeconds = 1800, ProbeMs = 3000;
  const int MaxCards = 4;

  readonly string pipeName, foundDir;
  readonly Mutex mutex;
  readonly object gate = new object();
  Application app; Dispatcher disp;
  readonly List<Alert> alerts = new List<Alert>();
  readonly Dictionary<IntPtr, string> badgeOwner = new Dictionary<IntPtr, string>();
  readonly Dictionary<IntPtr, IntPtr> badgeIcon = new Dictionary<IntPtr, IntPtr>();
  ITaskbarList3 tb;
  Window pill; TextBlock pillText;
  DateTime emptySince = DateTime.Now;
  volatile bool exiting; bool uiaBusy; int tickNo;

  public Host(string pipeName, string foundDir, Mutex mutex) { this.pipeName = pipeName; this.foundDir = foundDir; this.mutex = mutex; }

  // ---------- entry ----------
  [STAThread]
  static void Main(string[] args) {
    string msg = args.Length > 0 ? args[0] : "";
    string exe = Assembly.GetEntryAssembly().Location;
    string errLog = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(exe), "error.log");
    AppDomain.CurrentDomain.UnhandledException += (s, e) => {
      try { File.AppendAllText(errLog, DateTime.Now.ToString("s") + " " + e.ExceptionObject + "\r\n"); } catch { }
    };
    string name = System.IO.Path.GetFileNameWithoutExtension(exe) + "-" + Environment.UserName;
    var mutex = new Mutex(false, "Local\\" + name);
    var sw = Stopwatch.StartNew();
    while (sw.ElapsedMilliseconds < 8000) {
      if (TrySend(name, msg)) return;
      bool own;
      try { own = mutex.WaitOne(0); } catch (AbandonedMutexException) { own = true; }
      if (own) { new Host(name, System.IO.Path.GetDirectoryName(exe), mutex).Run(msg); return; }
      Thread.Sleep(150);
    }
  }

  static bool TrySend(string pipe, string msg) {
    try {
      using (var c = new NamedPipeClientStream(".", pipe, PipeDirection.InOut)) {
        c.Connect(250);
        var b = Encoding.UTF8.GetBytes(msg + "\n");
        c.Write(b, 0, b.Length); c.Flush();
        return c.ReadByte() == '1';
      }
    } catch { return false; }
  }

  void Run(string first) {
    app = new Application(); app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
    disp = app.Dispatcher;
    string errLog = System.IO.Path.Combine(foundDir, "error.log");
    app.DispatcherUnhandledException += (s, e) => {
      try { File.AppendAllText(errLog, DateTime.Now.ToString("s") + " " + e.Exception + "\r\n"); } catch { }
      e.Handled = true;
    };
    var t = new Thread(PipeLoop); t.IsBackground = true; t.Start();
    disp.BeginInvoke(new Action(() => Add(first)));
    var timer = new DispatcherTimer(); timer.Interval = TimeSpan.FromMilliseconds(300);
    timer.Tick += (s, e) => Tick(); timer.Start();
    app.Run();
    alerts.Clear(); UpdateBadges();
    try { mutex.ReleaseMutex(); } catch { }
  }

  void PipeLoop() {
    while (true) {
      try {
        using (var s = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte)) {
          s.WaitForConnection();
          var buf = new List<byte>(); int b;
          while ((b = s.ReadByte()) >= 0 && b != '\n') buf.Add((byte)b);
          string m = Encoding.UTF8.GetString(buf.ToArray());
          bool ok;
          lock (gate) { ok = !exiting; if (ok) disp.BeginInvoke(new Action(() => Add(m))); }
          s.WriteByte(ok ? (byte)'1' : (byte)'0'); s.Flush();
          try { s.WaitForPipeDrain(); } catch { }
        }
      } catch { Thread.Sleep(200); }
    }
  }

  // ---------- payload ----------
  readonly object logLock = new object();  // locate threads log concurrently; unlocked appends collide and get dropped
  void Log(string line) {
    lock (logLock) try {
      string f = System.IO.Path.Combine(foundDir, "host.log");
      if (File.Exists(f) && new FileInfo(f).Length > 200000) File.Delete(f);
      File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + line + "\r\n");
    } catch { }
  }

  static Dictionary<string, string> Parse(string b64) {
    try {
      var json = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
      return new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(json);
    } catch { return null; }
  }
  static string G(Dictionary<string, string> d, string k) { string v; return d.TryGetValue(k, out v) ? v : ""; }

  void Add(string b64) {
    var d = Parse(b64);
    if (d == null || G(d, "label") == "") return;
    var a = new Alert();
    a.Project = G(d, "project"); a.Label = G(d, "label"); a.Summary = G(d, "summary"); a.Hint = G(d, "hint"); a.Glyph = G(d, "glyph");
    a.Key = G(d, "key") != "" ? G(d, "key") : a.Project;
    a.Probe = G(d, "probe"); a.Demo = G(d, "demo") == "1";
    a.ThreadName = G(d, "thread_name");
    int.TryParse(G(d, "progress"), out a.Progress);
    try { a.Color = (Color)ColorConverter.ConvertFromString(G(d, "color")); } catch { a.Color = Color.FromRgb(0x60, 0xA5, 0xFA); }

    foreach (var old in alerts.Where(x => x.Key == a.Key).ToList()) Dismiss(old);   // same session and event: replace
    alerts.Add(a); emptySince = DateTime.MaxValue;
    BuildCard(a);
    StartLocate(a);
  }

  // ---------- tab lookup (UI Automation runs off the UI thread) ----------
  void StartLocate(Alert a) {
    ThreadPool.QueueUserWorkItem(_ => {
      IntPtr hwnd = IntPtr.Zero; AutomationElement tab = null; bool sel = false;
      string how = "unresolved";
      if (a.Probe != "") {
        int n = 0;
        try { Probe(a.Probe, out hwnd, out tab, out n); } catch { }
        if (tab != null) how = "progress(" + n + ")";
      }
      if (tab == null && a.ThreadName != "") {
        try { FindTabByTitle(a.ThreadName, out hwnd, out tab); } catch { }
        if (tab != null) how = "title";
      }
      if (hwnd == IntPtr.Zero) {
        try { hwnd = SingleTerminalWindow(); } catch { }
        if (hwnd != IntPtr.Zero) how = "single-window";
      }
      if (tab != null) { try { sel = ((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected; } catch { } }
      Log(string.Format("locate key={0} by={1} selected={2}", a.Key.Length > 8 ? a.Key.Substring(0, 8) : a.Key, how, sel));
      disp.BeginInvoke(new Action(() => OnLocated(a, hwnd, tab, sel)));
    });
  }

  // ---------- progress probe ----------
  // WT exposes each tab's progress ring (OSC 9;4) through UIA as HeaderProgressRing with its value (0-100; the
  // normal/warning/error state is not exposed). Handshake with the hook's background process (win-attention.py):
  //   1. snapshot every tab's ring, pick N in 1..99 that no tab shows and no other probe uses, write ready-<id> = N
  //   2. the hook keeps writing OSC 9;4;1;N to Codex's tty; the one tab whose ring reads N is ours
  //   3. write found-<id> = "<state>;<value>" (that tab's ring before the probe); the hook writes it back and stops
  static readonly HashSet<int> probeBusy = new HashSet<int>();
  static readonly Random rng = new Random();
  static readonly PropertyCondition RingCond = new PropertyCondition(AutomationElement.AutomationIdProperty, "HeaderProgressRing");

  class Ring { public IntPtr Hwnd; public AutomationElement Tab; public string Rid, Spec; public int Value = -1; }

  static List<Ring> ScanRings() {
    var list = new List<Ring>();
    var walker = TreeWalker.ControlViewWalker;
    foreach (AutomationElement w in TerminalWindows()) {
      foreach (AutomationElement r in w.FindAll(TreeScope.Descendants, RingCond)) {
        try {
          var t = walker.GetParent(r);
          while (t != null && t.Current.ControlType != ControlType.TabItem) t = walker.GetParent(t);
          if (t == null) continue;
          var ring = new Ring { Hwnd = new IntPtr(w.Current.NativeWindowHandle), Tab = t, Rid = string.Join(".", t.GetRuntimeId()), Spec = "3;0" };
          object p;   // indeterminate rings have no RangeValue
          if (r.TryGetCurrentPattern(RangeValuePattern.Pattern, out p)) {
            ring.Value = (int)Math.Round(((RangeValuePattern)p).Current.Value);
            ring.Spec = "1;" + ring.Value.ToString(CultureInfo.InvariantCulture);
          }
          list.Add(ring);
        } catch { }
      }
    }
    return list;
  }

  void WriteAtomic(string path, string text) {
    string tmp = path + ".tmp";
    File.WriteAllText(tmp, text);
    try { File.Delete(path); } catch { }
    File.Move(tmp, path);
  }

  void Probe(string id, out IntPtr hwnd, out AutomationElement tab, out int picked) {
    hwnd = IntPtr.Zero; tab = null; picked = 0;
    string ready = System.IO.Path.Combine(foundDir, "ready-" + id), found = System.IO.Path.Combine(foundDir, "found-" + id);
    List<Ring> before;
    try { before = ScanRings(); } catch { before = new List<Ring>(); }
    int n; HashSet<int> ours;
    lock (probeBusy) {
      var free = Enumerable.Range(1, 99).Where(v => !probeBusy.Contains(v) && !before.Any(r => r.Value == v)).ToList();
      if (free.Count == 0) return;
      n = free[rng.Next(free.Count)];
      ours = new HashSet<int>(probeBusy);   // rings showing these are other probes' markers, not something to restore
      probeBusy.Add(n);
    }
    picked = n;
    string restore = "0;0";
    try {
      WriteAtomic(ready, n.ToString(CultureInfo.InvariantCulture));
      var sw = Stopwatch.StartNew();
      while (sw.ElapsedMilliseconds < ProbeMs) {
        List<Ring> hits = null;
        try { hits = ScanRings().Where(r => r.Value == n).ToList(); } catch { }
        if (hits != null && hits.Count == 1) {
          hwnd = hits[0].Hwnd; tab = hits[0].Tab;
          var prev = before.FirstOrDefault(r => r.Rid == hits[0].Rid);
          if (prev != null && !ours.Contains(prev.Value)) restore = prev.Spec;
          break;
        }
        Thread.Sleep(100);
      }
    } finally {
      try { WriteAtomic(found, restore); } catch { }   // also on timeout, so the hook stops writing at once
      try { File.Delete(ready); } catch { }
      lock (probeBusy) probeBusy.Remove(n);
    }
  }

  static AutomationElementCollection TerminalWindows() {
    return AutomationElement.RootElement.FindAll(TreeScope.Children,
      new PropertyCondition(AutomationElement.ClassNameProperty, W.WtClass));
  }

  static readonly PropertyCondition TabCond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);
  static readonly string[] TitlePrefixes = { "[ ! ] Action Required", "[ . ] Action Required" };

  static bool MatchesThreadTitle(string title, string threadName) {
    if (string.IsNullOrWhiteSpace(title)) return false;
    title = title.Trim();
    foreach (var prefix in TitlePrefixes) {
      if (!title.StartsWith(prefix + " ", StringComparison.Ordinal)) continue;
      title = title.Substring(prefix.Length).TrimStart();
      if (title.StartsWith("| ", StringComparison.Ordinal)) title = title.Substring(2);
      break;
    }
    if (title.Length >= 2 && "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏".IndexOf(title[0]) >= 0 && title[1] == ' ')
      title = title.Substring(2);
    if (title == threadName) return true;
    int separator = title.LastIndexOf(" | ", StringComparison.Ordinal);
    return separator >= 0 && title.Substring(0, separator) == threadName;
  }

  static void FindTabByTitle(string threadName, out IntPtr hwnd, out AutomationElement tab) {
    hwnd = IntPtr.Zero; tab = null;
    IntPtr matchHwnd = IntPtr.Zero;
    AutomationElement match = null;
    foreach (AutomationElement window in TerminalWindows()) {
      foreach (AutomationElement candidate in window.FindAll(TreeScope.Descendants, TabCond)) {
        if (!MatchesThreadTitle(candidate.Current.Name, threadName)) continue;
        if (match != null) return;
        matchHwnd = new IntPtr(window.Current.NativeWindowHandle);
        match = candidate;
      }
    }
    if (matchHwnd == IntPtr.Zero) return;
    hwnd = matchHwnd; tab = match;
  }

  static IntPtr SingleTerminalWindow() {
    var windows = TerminalWindows();
    return windows.Count == 1 ? new IntPtr(windows[0].Current.NativeWindowHandle) : IntPtr.Zero;
  }

  void OnLocated(Alert a, IntPtr hwnd, AutomationElement tab, bool sel) {
    a.Wt = hwnd; a.Tab = tab; a.TabSelected = sel; a.Located = true;
    if (a.Closing) return;
    if (tab == null) {
      string hint = hwnd != IntPtr.Zero ? "点击打开终端窗口 · 右键关闭" : "未定位到终端 · 右键关闭";
      ((TextBlock)a.Card.FindName("Hint")).Text = hint;
    }
    if (a.FocusRequested) { OpenAlert(a); return; }
    bool watching = hwnd != IntPtr.Zero && W.GetForegroundWindow() == hwnd && (tab == null || sel);
    a.WaitFg = !a.Demo && !watching && tab != null;
    if (a.Closing || hwnd == IntPtr.Zero || (watching && !a.Demo)) return;
    Flash(hwnd); a.Badged = true; UpdateBadges();
  }

  // ---------- watcher ----------
  void Tick() {
    tickNo++;
    var now = DateTime.Now; IntPtr fg = W.GetForegroundWindow();
    foreach (var a in alerts.ToList()) {
      if (a.Closing) continue;
      double age = (now - a.Created).TotalSeconds;
      if (a.Located && a.Wt != IntPtr.Zero && !W.IsWindow(a.Wt)) { Dismiss(a); continue; }   // terminal window closed
      if (a.TabGone) { Dismiss(a); continue; }                                                // tab closed
      bool watching = a.Located && a.Wt != IntPtr.Zero && fg == a.Wt && (a.Tab == null || a.TabSelected);
      if (!a.FocusRequested && a.WaitFg && watching && age > 0.8) { Dismiss(a); continue; }
      if (age > CardSeconds) { if (!a.WaitFg) { Dismiss(a); continue; } if (!a.CardHidden) HideCard(a); }
      if (age > BadgeSeconds) Dismiss(a);
    }

    if (alerts.Count == 0 && (now - emptySince).TotalSeconds > 3) {
      lock (gate) exiting = true;
      disp.BeginInvoke(DispatcherPriority.Background, new Action(() => {
        if (alerts.Count == 0) app.Shutdown(); else lock (gate) exiting = false;
      }));
      return;
    }

    if (uiaBusy) return;
    var snap = alerts.Where(x => x.Located && x.Tab != null && !x.Closing).ToList();
    if (snap.Count == 0) return;
    uiaBusy = true; bool checkAlive = tickNo % 10 == 0;
    ThreadPool.QueueUserWorkItem(_ => {
      foreach (var a in snap) {
        try {
          if (fg == a.Wt) a.TabSelected = ((SelectionItemPattern)a.Tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected;
          else { a.TabSelected = false; if (checkAlive) { var n = a.Tab.Current.Name; } }
        } catch (ElementNotAvailableException) { a.TabGone = true; } catch { }
      }
      disp.BeginInvoke(new Action(() => uiaBusy = false));
    });
  }

  // ---------- cards ----------
  const string CardXaml = @"
<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
  WindowStyle='None' AllowsTransparency='True' Background='Transparent' Topmost='True' ShowInTaskbar='False' ShowActivated='False'
  ResizeMode='NoResize' SizeToContent='Height' Width='396' WindowStartupLocation='Manual' Left='-10000' Top='-10000' Opacity='0'
  FontFamily='Segoe UI Variable Text, Segoe UI, Microsoft JhengHei UI'>
  <Grid Margin='18'>
    <Grid.RenderTransform><TranslateTransform x:Name='Slide' X='48'/></Grid.RenderTransform>
    <Border x:Name='Card' CornerRadius='14' Background='#F2202024' BorderBrush='#2EFFFFFF' BorderThickness='1' Cursor='Hand'>
      <Border.Effect><DropShadowEffect BlurRadius='28' ShadowDepth='6' Direction='270' Opacity='0.5' Color='Black'/></Border.Effect>
      <Grid>
        <Grid.ColumnDefinitions><ColumnDefinition Width='5'/><ColumnDefinition/></Grid.ColumnDefinitions>
        <Border x:Name='Accent' CornerRadius='14,0,0,14'/>
        <StackPanel Grid.Column='1' Margin='18,14,18,14'>
          <DockPanel LastChildFill='True'>
            <Ellipse x:Name='Dot' Width='8' Height='8' VerticalAlignment='Center' Margin='0,0,8,0'/>
            <TextBlock x:Name='Time' DockPanel.Dock='Right' Foreground='#80FFFFFF' FontSize='11' VerticalAlignment='Center'/>
            <TextBlock Text='Codex' Foreground='#B3FFFFFF' FontSize='11.5' FontWeight='SemiBold' VerticalAlignment='Center'/>
          </DockPanel>
          <TextBlock x:Name='Project' Foreground='White' FontSize='16' FontWeight='SemiBold' Margin='0,10,0,0' TextTrimming='CharacterEllipsis'/>
          <TextBlock x:Name='Label' FontSize='13.5' FontWeight='SemiBold' Margin='0,2,0,0'/>
          <TextBlock x:Name='Summary' Foreground='#D0FFFFFF' FontSize='12.5' TextWrapping='Wrap' TextTrimming='CharacterEllipsis'
                     LineHeight='19' MaxHeight='57' Margin='0,8,0,0'/>
          <TextBlock x:Name='Hint' Foreground='#66FFFFFF' FontSize='11' HorizontalAlignment='Right' Margin='0,12,0,0'/>
        </StackPanel>
      </Grid>
    </Border>
  </Grid>
</Window>";

  static SolidColorBrush Br(Color c, byte alpha) { return new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B)); }

  static void NoActivate(Window w) {
    w.SourceInitialized += (s, e) => {
      var h = new WindowInteropHelper(w).Handle;
      W.SetWindowLong(h, -20, W.GetWindowLong(h, -20) | 0x80 | 0x08000000);   // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
    };
  }

  void BuildCard(Alert a) {
    var w = (Window)XamlReader.Parse(CardXaml);
    a.Card = w;   // Loaded can fire inside Show()
    ((Border)w.FindName("Accent")).Background = Br(a.Color, 255);
    ((Ellipse)w.FindName("Dot")).Fill = Br(a.Color, 255);
    ((Border)w.FindName("Card")).BorderBrush = Br(a.Color, 70);
    var label = (TextBlock)w.FindName("Label"); label.Text = a.Label; label.Foreground = Br(a.Color, 255);
    ((TextBlock)w.FindName("Time")).Text = a.Created.ToString("HH:mm");
    ((TextBlock)w.FindName("Project")).Text = a.Project;
    var sum = (TextBlock)w.FindName("Summary"); sum.Text = a.Summary;
    if (a.Summary == "") sum.Visibility = Visibility.Collapsed;
    ((TextBlock)w.FindName("Hint")).Text = a.Hint;
    w.MouseLeftButtonUp += (s, e) => OpenAlert(a);
    w.MouseRightButtonUp += (s, e) => Dismiss(a);
    w.Loaded += (s, e) => { a.Loaded = true; Layout(); };
    w.Show();
  }

  static void Anim(DependencyObject o, DependencyProperty p, double from, double to, int ms) {
    var an = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms));
    var ease = new CubicEase(); ease.EasingMode = EasingMode.EaseOut; an.EasingFunction = ease;
    ((IAnimatable)o).BeginAnimation(p, an);
  }

  static void FadeOut(Window w, int ms, Action done) {
    var an = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(ms));
    an.Completed += (s, e) => done();
    w.BeginAnimation(UIElement.OpacityProperty, an);
  }

  // newest card sits in the corner, older ones stack upwards; past MaxCards a "+N" pill appears on top
  void Layout() {
    var vis = alerts.Where(x => !x.Closing && !x.CardHidden).OrderByDescending(x => x.Created).ToList();
    if (vis.Take(MaxCards).Any(x => !x.Loaded)) return;   // wait until every shown card has measured itself
    var wa = SystemParameters.WorkArea;
    double bottom = wa.Bottom; int shown = 0;
    foreach (var a in vis) {
      var w = a.Card;
      if (shown >= MaxCards) { if (!a.Overflow) { a.Overflow = true; w.Hide(); } continue; }
      if (a.Overflow) { a.Overflow = false; w.Show(); }
      double top = bottom - w.ActualHeight;
      w.Left = wa.Right - w.ActualWidth;
      if (!a.Positioned) {
        a.Positioned = true; w.Top = top;
        Anim(w, UIElement.OpacityProperty, 0, 1, 320);
        Anim((TranslateTransform)w.FindName("Slide"), TranslateTransform.XProperty, 48, 0, 420);
      } else if (Math.Abs(a.TargetTop - top) > 0.5) {
        Anim(w, Window.TopProperty, w.Top, top, 260);
      }
      a.TargetTop = top;
      bottom = top + 26;   // 18px shadow margin on each window -> 10px visual gap
      shown++;
    }
    int extra = vis.Count - shown;
    if (extra <= 0) { if (pill != null) pill.Hide(); return; }
    EnsurePill();
    pillText.Text = "还有 " + extra + " 个提醒";
    pill.Show(); pill.UpdateLayout();
    pill.Left = wa.Right - 18 - pill.ActualWidth;
    pill.Top = bottom - 16 - pill.ActualHeight;
  }

  void EnsurePill() {
    if (pill != null) return;
    pill = new Window();
    pill.WindowStyle = WindowStyle.None; pill.AllowsTransparency = true; pill.Background = Brushes.Transparent;
    pill.Topmost = true; pill.ShowInTaskbar = false; pill.ShowActivated = false; pill.ResizeMode = ResizeMode.NoResize;
    pill.SizeToContent = SizeToContent.WidthAndHeight; pill.Left = -10000; pill.Top = -10000;
    pillText = new TextBlock(); pillText.Foreground = Br(Colors.White, 0xCC); pillText.FontSize = 12;
    pillText.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft JhengHei UI");
    var b = new Border(); b.CornerRadius = new CornerRadius(10); b.Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x20, 0x20, 0x24));
    b.BorderBrush = Br(Colors.White, 0x2E); b.BorderThickness = new Thickness(1); b.Padding = new Thickness(12, 5, 12, 5);
    b.Child = pillText; pill.Content = b;
    NoActivate(pill);
  }

  void HideCard(Alert a) {
    a.CardHidden = true;
    var w = a.Card;
    if (a.Overflow || !w.IsVisible) { w.Hide(); Layout(); return; }
    FadeOut(w, 300, () => { if (a.CardHidden) w.Hide(); });
    Layout();
  }

  void Dismiss(Alert a) {
    if (a.Closing) return;
    a.Closing = true; alerts.Remove(a);
    var w = a.Card;
    if (w != null) { if (w.IsVisible && !a.CardHidden) FadeOut(w, 220, () => w.Close()); else w.Close(); }
    UpdateBadges(); Layout();
    if (alerts.Count == 0) emptySince = DateTime.Now;
  }

  void OpenAlert(Alert a) {
    a.FocusRequested = true;
    if (!a.Located) return;
    IntPtr h = a.Wt;
    if (h == IntPtr.Zero || !W.IsWindow(h)) return;
    if (W.IsIconic(h)) W.ShowWindow(h, 9);
    if (!W.SetForegroundWindow(h) && W.GetForegroundWindow() != h) {
      Flash(h);
      Log("focus blocked by Windows");
      return;
    }
    var tab = a.Tab;
    if (tab == null) { Dismiss(a); return; }
    ThreadPool.QueueUserWorkItem(_ => {
      string result;
      try {
        var selection = (SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern);
        int[] previous = selection.Current.IsSelected ? null : TermRid(h);
        if (!selection.Current.IsSelected) selection.Select();
        result = FocusTerminal(h, previous);
      } catch (Exception e) { result = "fail(" + e.GetType().Name + ")"; }
      Log("focus " + result);
      if (result.StartsWith("ok(")) disp.BeginInvoke(new Action(() => Dismiss(a)));
    });
  }

  static readonly PropertyCondition TermCond = new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl");

  static int[] TermRid(IntPtr h) {
    try { var t = AutomationElement.FromHandle(h).FindFirst(TreeScope.Descendants, TermCond); return t == null ? null : t.GetRuntimeId(); }
    catch { return null; }
  }

  // UIA Select only switches the tab; keyboard focus does not follow, so typing / Enter went nowhere.
  // Wait for the new tab's terminal (only the shown tab's TermControl is in the tree) and focus it.
  static string FocusTerminal(IntPtr h, int[] old) {
    string last = "none";
    for (int i = 0; i < 12; i++) {
      Thread.Sleep(i == 0 ? 30 : 80);
      try {
        if (W.GetForegroundWindow() != h) return "fail(background)";
        var term = AutomationElement.FromHandle(h).FindFirst(TreeScope.Descendants, TermCond);
        if (term == null) { last = "no-term"; continue; }
        if (old != null && term.GetRuntimeId().SequenceEqual(old)) { last = "old-term"; continue; }
        if (term.Current.HasKeyboardFocus) return "ok(already)";
        term.SetFocus();
        if (term.Current.HasKeyboardFocus) return "ok(set)";
        last = "focused=" + AutomationElement.FocusedElement.Current.ClassName;
      } catch (Exception e) { last = e.GetType().Name; }
    }
    return "fail(" + last + ")";
  }

  // ---------- taskbar ----------
  ITaskbarList3 TB() { if (tb == null) { tb = (ITaskbarList3)new TaskbarListCls(); tb.HrInit(); } return tb; }

  static void Flash(IntPtr h) {
    var fi = new W.FLASHWINFO();
    fi.cbSize = (uint)Marshal.SizeOf(typeof(W.FLASHWINFO)); fi.hwnd = h; fi.dwFlags = 14;   // FLASHW_TRAY | FLASHW_TIMERNOFG
    W.FlashWindowEx(ref fi);
  }

  // each terminal window shows the badge of its newest pending alert; cleared when none is left
  void UpdateBadges() {
    var want = new Dictionary<IntPtr, Alert>();
    foreach (var a in alerts) {
      if (!a.Badged || a.Closing || a.Wt == IntPtr.Zero) continue;
      Alert cur;
      if (!want.TryGetValue(a.Wt, out cur) || a.Created > cur.Created) want[a.Wt] = a;
    }
    foreach (var h in badgeOwner.Keys.ToList()) {
      if (want.ContainsKey(h)) continue;
      try { TB().SetOverlayIcon(h, IntPtr.Zero, ""); TB().SetProgressState(h, 0); } catch { }
      FreeIcon(h); badgeOwner.Remove(h);
    }
    foreach (var kv in want) {
      string owner;
      if (badgeOwner.TryGetValue(kv.Key, out owner) && owner == kv.Value.Id) continue;
      IntPtr icon = MakeIcon(kv.Value);
      int p = kv.Value.Progress;
      try {
        TB().SetOverlayIcon(kv.Key, icon, "Codex");
        TB().SetProgressState(kv.Key, p);
        if (p == 2 || p == 4 || p == 8) TB().SetProgressValue(kv.Key, 100, 100);
      } catch { }
      FreeIcon(kv.Key);
      badgeIcon[kv.Key] = icon; badgeOwner[kv.Key] = kv.Value.Id;
    }
  }

  void FreeIcon(IntPtr h) {
    IntPtr icon;
    if (badgeIcon.TryGetValue(h, out icon)) { W.DestroyIcon(icon); badgeIcon.Remove(h); }
  }

  static IntPtr MakeIcon(Alert a) {
    using (var bmp = new System.Drawing.Bitmap(32, 32))
    using (var g = System.Drawing.Graphics.FromImage(bmp)) {
      g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
      g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
      using (var fill = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, a.Color.R, a.Color.G, a.Color.B)))
        g.FillEllipse(fill, 1, 1, 30, 30);
      using (var pen = new System.Drawing.Pen(System.Drawing.Color.White, 2)) g.DrawEllipse(pen, 1, 1, 30, 30);
      using (var sf = new System.Drawing.StringFormat())
      using (var font = new System.Drawing.Font("Segoe UI Symbol", 16, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel)) {
        sf.Alignment = System.Drawing.StringAlignment.Center; sf.LineAlignment = System.Drawing.StringAlignment.Center;
        g.DrawString(a.Glyph, font, System.Drawing.Brushes.White, new System.Drawing.RectangleF(0, 1, 32, 32), sf);
      }
      return bmp.GetHicon();
    }
  }
}
}
