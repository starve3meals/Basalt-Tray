using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Basalt 本地模型")]
[assembly: AssemblyProduct("Basalt Tray")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyDescription("本机模型状态、延时卸载与显存交接")]

namespace BasaltTray
{
    internal sealed class App : Application
    {
        private const string Single = @"Local\BasaltTray_17891_Instance";
        private const string Signal = @"Local\BasaltTray_17891_Show";
        private readonly LocalStore store = new LocalStore(Paths.Home);
        private readonly Controller control;
        private readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background);
        private readonly EventWaitHandle signal;
        private readonly bool login, show;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private View current = new View(Mode.Starting,ActionKind.None,null,"正在核对服务状态…");
        private View queued;
        private View failedSelection;
        private Flyout menu;
        private TrayIcon tray;
        private bool working, exiting;
        private ActionKind acting;
        private string selection;
        private long due, closedAt = -500, until;
        private string warning;

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length > 1) return 2;
            string flag = args.Length == 0 ? "" : args[0];
            try
            {
                if (flag == "--install-links") { Shortcut.Install(); return 0; }
                if (flag != "" && flag != "--login" && flag != "--show") return 2;
                bool first;
                using (var signal = new EventWaitHandle(false,EventResetMode.AutoReset,Signal))
                using (var mutex = new Mutex(false,Single,out first))
                {
                    if (!first)
                    {
                        if (flag != "--login") signal.Set();
                        return 0;
                    }
                    // 小型菜单无需保持额外的显卡渲染上下文。
                    System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
                    var app = new App(signal,flag);
                    int result = app.Run();
                    GC.KeepAlive(mutex);
                    return result;
                }
            }
            catch (Exception ex)
            {
                Log("启动",ex);
                return 1;
            }
        }

        private static void Log(string stage, Exception ex)
        {
            // 只留故障类别，不记录服务器响应、命令行、凭据或聊天内容。
            try
            {
                Directory.CreateDirectory(Paths.Home);
                string file = Path.Combine(Paths.Home,"last-error.txt");
                File.WriteAllText(file,DateTime.Now.ToString("s") + " " + stage + " " + ex.GetType().Name);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private App(EventWaitHandle signal, string flag)
        {
            this.signal = signal;
            login = flag == "--login"; show = flag == "--show";
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            control = new Controller(new Basalt(), new GpuGuard(), store, () => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            tray = new TrayIcon(p => Dispatcher.BeginInvoke(new Action(() => {
                if (clock.ElapsedMilliseconds - closedAt > 180) Open(p);
            })));
            timer.Interval = TimeSpan.FromMilliseconds(500);
            timer.Tick += delegate {
                if (signal.WaitOne(0)) OpenNearClock();
                if (!working && clock.ElapsedMilliseconds >= due) Begin(null,false);
            };
            timer.Start();
            Begin(null,login);
            if (show) OpenNearClock();
        }

        private void OpenNearClock()
        {
            var area = Forms.Screen.PrimaryScreen.WorkingArea;
            Open(new System.Drawing.Point(area.Right-16, area.Bottom-1));
        }

        private void Open(System.Drawing.Point point)
        {
            if (exiting) return;
            if (menu == null)
            {
                menu = new Flyout();
                menu.Execute += action => {
                    if (acting != ActionKind.None || action.Action == ActionKind.None) return;
                    acting = action.Action;
                    selection = action.Target;
                    Paint();
                    if (working) queued = action; else Begin(action,false);
                };
                menu.SetTimer += minutes => {
                    try { store.Minutes = minutes; until = 0; due = 0; Settings(); }
                    catch (Exception ex) { Warn("无法保存空闲时间，请检查本地目录权限。",ex); }
                };
                menu.ToggleLogin += delegate {
                    try
                    {
                        if (Shortcut.Login.DisabledByWindows)
                        {
                            Warn("此启动项已被 Windows 禁用，请在系统启动应用设置中开启。",null);
                            return;
                        }
                        Shortcut.Login.Set(!Shortcut.Login.Exists);
                        until = 0;
                        Settings();
                    }
                    catch (Exception ex) { Warn("无法更改自启动，请检查启动目录中的同名快捷方式。",ex); }
                };
                menu.Panel += delegate {
                    if (acting != ActionKind.None) return;
                    panelQueued = true;
                    if (!working) Begin(null,false);
                };
                menu.Closed += delegate { panelQueued=false; closedAt = clock.ElapsedMilliseconds; };
                menu.Exit += delegate { if (acting == ActionKind.None) Shutdown(); };
            }
            Paint();
            Settings();
            menu.Show(point);
            due = 0;
        }

        private void Settings()
        {
            try { menu.UpdateOptions(store.Minutes,Shortcut.Login.Exists && !Shortcut.Login.DisabledByWindows); }
            catch (Exception ex) { Warn("无法核对自启动或空闲设置，请检查当前用户权限。",ex); }
        }

        private void Paint()
        {
            menu.Display(current,acting,selection);
            if (clock.ElapsedMilliseconds >= until) failedSelection = null;
            else if (failedSelection != null) menu.ShowSelectionFailure(failedSelection);
            else menu.Note(warning);
        }

        private void Warn(string text, Exception ex)
        {
            if (ex != null) Log("操作",ex);
            failedSelection = null;
            warning = text;
            until = clock.ElapsedMilliseconds + 8500;
            menu.Note(text);
        }

        private bool panelQueued;
        private void OpenPanel()
        {
            if (!current.Data.Online) return;
            try
            {
                using (Process.Start(new ProcessStartInfo(Paths.BaseUrl) { UseShellExecute = true })) { }
                menu.Hide();
            }
            catch (Exception ex) { Warn("浏览器未能打开，请检查默认浏览器。",ex); }
        }

        // 始终只有一次后台调用。轮询期间点击的意图保留，执行前仍需再验实例与归属。
        private void Begin(View click, bool atLogin)
        {
            if (exiting) return;
            working = true;
            if (atLogin) acting = ActionKind.Start;
            Task.Run(() => {
                try { return control.Step(click,atLogin); }
                catch (Exception ex)
                {
                    Log(click == null ? "状态" : "操作",ex);
                    return View.Error(click == null ?
                        "无法确认服务状态，暂不操作，稍后自动重试" :
                        "操作未确认，正在重新核对服务状态");
                }
            }).ContinueWith(done => Dispatcher.BeginInvoke(new Action(() => {
                if (exiting) return;
                working = false;
                current = done.Result;
                tray.Update(current);
                if (queued != null)
                {
                    var next = queued; queued = null; panelQueued = false;
                    Begin(next,false); return;
                }
                string selecting = click == null ? null : click.Target;
                if (selecting!=null && (current.Mode==Mode.Fault || current.Data.Selected!=selecting ||
                    current.Data.Model!=selecting || !current.Data.Loaded))
                {
                    failedSelection=click;
                    until=clock.ElapsedMilliseconds+8500;
                }
                else if (selecting!=null) until=0;
                acting = ActionKind.None;
                selection = null;
                bool visible = menu != null && menu.Window.IsVisible;
                if (visible)
                {
                    Paint();
                    // 排队期间显存变紧或读数丢失，仍由用户在当前卡片上决定是否继续。
                    if (current.SamePause(click) && current.Risk != click.Risk)
                        menu.AskResume();
                }
                if (panelQueued)
                {
                    panelQueued = false;
                    if (visible) OpenPanel();
                }
                bool fast = visible || current.Mode == Mode.Draining || current.Mode == Mode.Starting;
                due = clock.ElapsedMilliseconds + (fast ? 1400 : 4600);
            })));
        }

        protected override void OnExit(ExitEventArgs e)
        {
            exiting = true; timer.Stop();
            if (menu != null) menu.AllowClose = true;
            if (tray != null) tray.Dispose();
            base.OnExit(e);
        }
    }
}
