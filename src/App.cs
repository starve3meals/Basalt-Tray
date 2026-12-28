using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

[assembly: AssemblyTitle("Basalt Tray")]
[assembly: AssemblyProduct("Basalt Tray")]
[assembly: AssemblyVersion("1.6.1.0")]
[assembly: AssemblyDescription("Native Windows system tray supervisor for the Basalt local LLM engine")]

namespace BasaltTray
{
    /// <summary>
    /// 标识本地诊断日志中的受控故障类别（不含任何服务器响应原文、路径、凭据或会话数据）。
    /// </summary>
    internal enum ErrorCode
    {
        StartupFault,
        LoginStartFault,
        StatusPollFault,
        ServiceControlFault,
        ModelSwitchFault,
        IdleTimerSaveFault,
        AutorunToggleFault,
        SettingsReadFault,
        BrowserOpenFault,
        UpdateApplyFault,
        RollbackApplyFault,
        TraySelfUpdateFault
    }

    /// <summary>
    /// 维护最多 10 条、总字节不超过 2 KiB 的定长环形故障记录，用于排查偶发状态异常而不泄露用户隐私。
    /// </summary>
    internal static class ErrorLog
    {
        private const int MaxEntries = 10;
        private const int MaxBytes = 2048;
        private static readonly object Sync = new object();

        internal static void Record(string homeDir, string stage, ErrorCode code, Exception ex)
        {
            try
            {
                lock (Sync)
                {
                    Directory.CreateDirectory(homeDir);
                    string file = Path.Combine(homeDir, "last-error.txt");
                    var lines = new List<string>();
                    if (File.Exists(file) && new FileInfo(file).Length <= MaxBytes * 2)
                    {
                        foreach (string existing in File.ReadAllLines(file, Encoding.UTF8))
                            if (!String.IsNullOrWhiteSpace(existing)) lines.Add(existing.Trim());
                    }
                    string exName = ex == null ? "None" : ex.GetType().Name;
                    var apiEx = ex as BasaltApiException;
                    if (apiEx != null && apiEx.StatusCode > 0)
                        exName += ":" + apiEx.StatusCode;
                    lines.Add(DateTime.Now.ToString("s") + " " + stage + " " + code + " " + exName);
                    while (lines.Count > MaxEntries) lines.RemoveAt(0);
                    string joined = String.Join(Environment.NewLine, lines.ToArray());
                    while (lines.Count > 1 && Encoding.UTF8.GetByteCount(joined) > MaxBytes)
                    {
                        lines.RemoveAt(0);
                        joined = String.Join(Environment.NewLine, lines.ToArray());
                    }
                    string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllText(temp, joined, new UTF8Encoding(false));
                        if (File.Exists(file)) File.Replace(temp, file, null);
                        else File.Move(temp, file);
                    }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>只为登录启动重试短暂故障。普通轮询和手动操作始终只执行一次。</summary>
    internal static class ServiceStartup
    {
        private static bool Transient(Exception ex)
        {
            if (ex is Basalt.EarlyExitException || ex is TimeoutException) return true;
            var socket = ex.GetBaseException() as SocketException;
            return socket != null && (socket.SocketErrorCode == SocketError.TimedOut ||
                socket.SocketErrorCode == SocketError.ConnectionReset ||
                socket.SocketErrorCode == SocketError.ConnectionAborted ||
                socket.SocketErrorCode == SocketError.NetworkDown);
        }

        // 单独保留启动记录，避免被后续轮询覆盖。仅写固定结果和故障代码，不写响应、路径或异常消息。
        private static void Record(string home, bool login, int attempt, string result)
        {
            try
            {
                Directory.CreateDirectory(home);
                string file = Path.Combine(home, "startup.log");
                string line = DateTime.Now.ToString("s") + (login ? " 登录启动 " : " 手动启动 ") +
                    attempt + " " + result + Environment.NewLine;
                if (File.Exists(file) && new FileInfo(file).Length + Encoding.UTF8.GetByteCount(line) > 65536)
                    File.WriteAllText(file, line);
                else File.AppendAllText(file, line);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static View Run(Controller control, View click, bool login, string home, Action<int> delay)
        {
            if (!login && (click == null || click.Action != ActionKind.Start)) return control.Step(click);
            for (int attempt = 1; ; attempt++)
            {
                View view;
                try { view = control.Step(click, login); }
                catch (Exception ex)
                {
                    bool retry = login && attempt < 3 && Transient(ex);
                    Record(home, login, attempt, ex.GetType().Name + " " + ex.HResult.ToString("X8") +
                        (retry ? " 将重试" : " 已停止"));
                    if (!retry) throw;
                    // Step 已归还显卡锁。退避后重新读取状态，尊重期间出现的外部服务和显卡交接。
                    delay(attempt * 2000);
                    continue;
                }
                Record(home, login, attempt, (view.Data.Started > 0 ? "已注册 " : "") + view.Mode);
                return view;
            }
        }
    }

    /// <summary>
    /// 协调托盘弹窗的瞬时警告黄条（`Warning`）与卡片内选模失败提示（`FailedSelection`），防止新旧状态互相吞没或残留。
    /// </summary>
    internal sealed class NoticeBannerState
    {
        internal View FailedSelection;
        internal string Warning;
        internal long UntilMs;

        internal void Clear()
        {
            FailedSelection = null;
            Warning = null;
            UntilMs = 0;
        }

        internal void RecordWarning(string text, long nowMs, long ttlMs = 8500)
        {
            FailedSelection = null;
            Warning = text;
            UntilMs = String.IsNullOrEmpty(text) ? 0 : nowMs + ttlMs;
        }

        internal void ExpireIfNeeded(long nowMs)
        {
            if (nowMs >= UntilMs) Clear();
        }

        internal void OnActionDispatched()
        {
            Clear();
        }

        internal void OnStepCompleted(View click, View currentResult, string actionNotice, long nowMs, long ttlMs = 8500)
        {
            if (!String.IsNullOrEmpty(actionNotice))
            {
                RecordWarning(actionNotice, nowMs, ttlMs);
                return;
            }
            if (click == null) return;
            string selecting = click.Action == ActionKind.SelectModel ? click.Target : null;
            if (selecting != null && (currentResult == null || currentResult.Mode == Mode.Fault ||
                currentResult.Data.Selected != selecting || currentResult.Data.Model != selecting ||
                !currentResult.Data.Loaded))
            {
                FailedSelection = click;
                Warning = null;
                UntilMs = nowMs + ttlMs;
            }
            else
            {
                Clear();
            }
        }
    }

    internal sealed class App : Application
    {
        private static string SingleName { get { return @"Local\BasaltTray_" + Paths.Port + "_Instance"; } }
        private static string SignalName { get { return @"Local\BasaltTray_" + Paths.Port + "_Show"; } }
        private readonly LocalStore store = new LocalStore(Paths.Home);
        private readonly Basalt service = new Basalt();
        private readonly IUpdateEnv updateEnv = new SystemUpdateEnv();
        private readonly UpdateCoordinator updater;
        private readonly TraySelfUpdater trayUpdater;
        private readonly Controller control;
        private readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background);
        private readonly EventWaitHandle signal;
        private RegisteredWaitHandle signalRegistration;
        private readonly bool login, show, relaunched;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly NoticeBannerState banner = new NoticeBannerState();
        private View current = new View(Mode.Starting,ActionKind.None,null,
            I18n.T("正在核对服务状态…", "Checking service status…"));
        private View queued;
        private Flyout menu;
        private TrayIcon tray;
        private bool working, exiting, applyQueued, selfUpdating;
        private ActionKind acting;
        private string selection;
        private long closedAt = -500;

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length > 1) return 2;
            string flag = args.Length == 0 ? "" : args[0];
            try
            {
                if (flag == "--install-links") { Shortcut.Install(); return 0; }
                if (flag != "" && flag != "--login" && flag != "--show" && flag != "--relaunch") return 2;
                bool isRelaunch = flag == "--relaunch";
                using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName))
                using (var mutex = new Mutex(false, SingleName))
                {
                    bool acquired = false;
                    try
                    {
                        try { acquired = mutex.WaitOne(isRelaunch ? 8000 : 0); }
                        catch (AbandonedMutexException) { acquired = true; }

                        if (!acquired)
                        {
                            if (flag != "--login") signal.Set();
                            return isRelaunch ? 1 : 0;
                        }
                        TraySelfUpdater.CleanupOldBinaries(Assembly.GetExecutingAssembly().Location);
                        // 小型菜单无需保持额外的显卡渲染上下文。
                        System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
                        var app = new App(signal, flag);
                        return app.Run();
                    }
                    finally
                    {
                        if (acquired)
                        {
                            try { mutex.ReleaseMutex(); }
                            catch (ApplicationException) { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Record(Paths.Home, "启动", ErrorCode.StartupFault, ex);
                return 1;
            }
        }

        private App(EventWaitHandle signal, string flag)
        {
            this.signal = signal;
            login = flag == "--login";
            relaunched = flag == "--relaunch";
            show = flag == "--show" || relaunched;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            control = new Controller(service, new GpuGuard(), store, () => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            updater = new UpdateCoordinator(updateEnv, Paths.Root, Paths.Home);
            updater.Changed += () => Dispatcher.BeginInvoke(new Action(RefreshUpgradeUi));
            updater.ReadyForApply += () => Dispatcher.BeginInvoke(new Action(() => RequestApplyUpdate(true)));
            trayUpdater = new TraySelfUpdater(updateEnv, Paths.Home,
                TraySelfUpdater.CurrentAssemblyDisplayVersion(), Assembly.GetExecutingAssembly().Location,
                null, null,
                () => (string)Dispatcher.Invoke(new Func<string>(TryAcquireSelfUpdateGate)),
                () => Dispatcher.BeginInvoke(new Action(ReleaseSelfUpdateGate)));
            trayUpdater.Changed += () => Dispatcher.BeginInvoke(new Action(RefreshTraySelfUi));
            trayUpdater.RelaunchReady += () => Dispatcher.BeginInvoke(new Action(CompleteSelfRelaunchExit));
        }

        private bool IsTraySelfBusy()
        {
            if (selfUpdating || trayUpdater == null) return selfUpdating;
            var phase = trayUpdater.Snapshot().Phase;
            return phase == TrayUpdatePhase.Downloading || phase == TrayUpdatePhase.Applying;
        }

        private string TryAcquireSelfUpdateGate()
        {
            if (exiting || selfUpdating)
                return I18n.T("托盘正在退出，请稍候", "Tray is shutting down, please wait");
            var up = updater.Snapshot(current.Data.EngineVersion);
            if (working || acting != ActionKind.None || queued != null ||
                up.Phase == UpdatePhase.Applying || up.Phase == UpdatePhase.RollingBack)
                return I18n.T("引擎正在执行操作，请待完成后再点击立即更新",
                    "Engine operation in progress; click Update Now when finished");
            selfUpdating = true;
            timer.Stop();
            if (menu != null && menu.Window.IsVisible) Paint();
            return null;
        }

        private void ReleaseSelfUpdateGate()
        {
            selfUpdating = false;
            if (exiting) return;
            if (menu != null && menu.Window.IsVisible) Paint();
            ScheduleNextPoll();
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            if (relaunched)
                banner.RecordWarning(
                    I18n.T("已更新并重启至 Basalt Tray v", "Updated and restarted Basalt Tray v") +
                    TraySelfUpdater.CurrentAssemblyDisplayVersion(),
                    clock.ElapsedMilliseconds, 6500);
            tray = new TrayIcon(p => Dispatcher.BeginInvoke(new Action(() => {
                if (clock.ElapsedMilliseconds - closedAt > 180) Open(p);
            })));
            // 跨进程唤醒采用事件驱动注册，避免后台 500ms 空转轮询。
            signalRegistration = ThreadPool.RegisterWaitForSingleObject(signal,
                (state, timedOut) => {
                    if (!timedOut && !exiting)
                        Dispatcher.BeginInvoke(new Action(OpenNearClock));
                }, null, -1, false);
            timer.Tick += delegate {
                timer.Stop();
                if (!working && !exiting && !selfUpdating) Begin(null, false);
            };
            Begin(null,login);
            if (show) OpenNearClock();
        }

        private void ScheduleNextPoll()
        {
            if (exiting || selfUpdating || working) return;
            timer.Stop();
            bool visible = menu != null && menu.Window.IsVisible;
            bool fast = visible || current.Mode == Mode.Draining || current.Mode == Mode.Starting;
            int delayMs;
            if (fast) delayMs = 1400;
            else if (!current.Data.Online || store.Minutes == 0) delayMs = 12000;
            else delayMs = 4600;
            timer.Interval = TimeSpan.FromMilliseconds(delayMs);
            timer.Start();
        }

        private void OpenNearClock()
        {
            Open(Brand.TaskbarAnchor());
        }

        private void RefreshUpgradeUi()
        {
            if (exiting || menu == null) return;
            menu.UpdateUpgrade(updater.Snapshot(current.Data.EngineVersion));
        }

        private void RefreshTraySelfUi()
        {
            if (exiting || menu == null) return;
            menu.UpdateTraySelf(trayUpdater.Snapshot());
        }

        private void CompleteSelfRelaunchExit()
        {
            if (exiting) return;
            exiting = true;
            timer.Stop();
            if (menu != null)
            {
                menu.AllowClose = true;
                menu.Window.Hide();
            }
            if (tray != null)
            {
                tray.Dispose();
                tray = null;
            }
            Shutdown(0);
        }

        private void RequestApplyUpdate(bool autoTriggered)
        {
            if (exiting || selfUpdating) return;
            var snap = updater.Snapshot(current.Data.EngineVersion);
            if (snap.Phase != UpdatePhase.ReadyToApply || String.IsNullOrEmpty(snap.StagedDir))
                return;
            // 严禁覆盖用户正在执行或已排队的控制意图，或与在途托盘热自更新交叠退出。
            if (acting != ActionKind.None || queued != null || IsTraySelfBusy())
            {
                if (autoTriggered)
                    updater.MarkDeferredBusy(IsTraySelfBusy()
                        ? I18n.T("请等待托盘热更新完成后点击应用", "Apply after tray self-update finishes")
                        : I18n.T("等待当前操作完成后可点击应用", "Apply after current action finishes"));
                return;
            }
            if (!current.CanApplyUpdate)
            {
                string reason = current.Mode == Mode.Handoff
                    ? I18n.T("请等待 ComfyUI 交接完成后点击应用", "Apply after ComfyUI handoff finishes")
                    : current.Mode == Mode.External
                        ? I18n.T("请先恢复或停止服务后再点击应用", "Resume or stop service before applying")
                        : I18n.T("请在当前任务结束后点击应用", "Apply after active task finishes");
                updater.MarkDeferredBusy(reason);
                return;
            }
            var applyIntent = current.WithAction(ActionKind.ApplyUpdate, snap.TargetVersion);
            banner.OnActionDispatched();
            acting = ActionKind.ApplyUpdate;
            selection = snap.TargetVersion;
            updater.MarkApplying();
            tray.Update(new View(Mode.Starting, ActionKind.None, current.Data,
                I18n.T("正在升级 Basalt v" + snap.TargetVersion + "…",
                    "Upgrading Basalt to v" + snap.TargetVersion + "…")));
            if (menu != null && menu.Window.IsVisible) Paint();
            if (working) { applyQueued = true; queued = applyIntent; }
            else Begin(applyIntent, false);
        }

        private void RequestRollback()
        {
            if (exiting || selfUpdating) return;
            var snap = updater.Snapshot(current.Data.EngineVersion);
            if (snap.Phase != UpdatePhase.ConfirmingRollback || String.IsNullOrEmpty(snap.RollbackBackupDir))
                return;
            if (acting != ActionKind.None || queued != null || IsTraySelfBusy())
            {
                updater.MarkRollbackDeferred(IsTraySelfBusy()
                    ? I18n.T("请等待托盘热更新完成后再次确认", "Confirm after tray self-update finishes")
                    : I18n.T("等待当前操作完成后可再次确认", "Confirm after current action finishes"));
                return;
            }
            if (!current.CanApplyUpdate)
            {
                string reason = current.Mode == Mode.Handoff
                    ? I18n.T("请等待 ComfyUI 交接完成后重试", "Retry after ComfyUI handoff finishes")
                    : current.Mode == Mode.External
                        ? I18n.T("请先恢复或停止外部暂停的服务后再回滚", "Resume or stop externally paused service first")
                        : I18n.T("请在当前任务结束后重试", "Retry after active task finishes");
                updater.MarkRollbackDeferred(reason);
                return;
            }
            var rbIntent = current.WithAction(ActionKind.RollbackUpdate, snap.RollbackVersion);
            banner.OnActionDispatched();
            acting = ActionKind.RollbackUpdate;
            selection = snap.RollbackVersion;
            updater.MarkRollingBack();
            tray.Update(new View(Mode.Starting, ActionKind.None, current.Data,
                I18n.T("正在回滚 Basalt 至 v" + snap.RollbackVersion + "…",
                    "Rolling back Basalt to v" + snap.RollbackVersion + "…")));
            if (menu != null && menu.Window.IsVisible) Paint();
            if (working) { applyQueued = true; queued = rbIntent; }
            else Begin(rbIntent, false);
        }

        private void Open(System.Drawing.Point point)
        {
            if (exiting) return;
            if (menu == null)
            {
                menu = new Flyout();
                menu.Execute += action => {
                    if (selfUpdating || IsTraySelfBusy() || acting != ActionKind.None || action.Action == ActionKind.None)
                        return;
                    banner.OnActionDispatched();
                    acting = action.Action;
                    selection = action.Target;
                    if (acting == ActionKind.Stop)
                        tray.Update(new View(Mode.Draining, ActionKind.None, current.Data,
                            I18n.T("正在停止本地服务…", "Stopping local service…")));
                    else if (acting == ActionKind.Restart)
                        tray.Update(new View(Mode.Starting, ActionKind.None, current.Data,
                            I18n.T("正在重启本地服务…", "Restarting local service…")));
                    Paint();
                    if (working) queued = action; else Begin(action,false);
                };
                menu.SetTimer += minutes => {
                    try { store.Minutes = minutes; banner.Clear(); Settings(); ScheduleNextPoll(); }
                    catch (Exception ex)
                    {
                        Warn(I18n.T("无法保存空闲时间，请检查本地目录权限。",
                            "Could not save idle timeout; check local folder permissions."),
                            ErrorCode.IdleTimerSaveFault, ex);
                    }
                };
                menu.ToggleLogin += delegate {
                    try
                    {
                        if (Shortcut.Login.DisabledByWindows)
                        {
                            Warn(I18n.T("此启动项已被 Windows 禁用，请在系统启动应用设置中开启。",
                                "This startup item is disabled by Windows; enable it in Startup Apps settings."),
                                ErrorCode.AutorunToggleFault, null);
                            return;
                        }
                        Shortcut.Login.Set(!Shortcut.Login.Exists);
                        banner.Clear();
                        Settings();
                    }
                    catch (Exception ex)
                    {
                        Warn(I18n.T("无法更改自启动，请检查启动目录中的同名快捷方式。",
                            "Could not change startup setting; check Startup folder for conflicting shortcuts."),
                            ErrorCode.AutorunToggleFault, ex);
                    }
                };
                menu.ToggleLanguage += OnToggleLanguage;
                menu.CheckUpdate += () => updater.BeginCheck(current.Data.EngineVersion);
                menu.StartUpdate += () => updater.BeginPrepare(false);
                menu.ConfirmUnsignedUpdate += () => updater.BeginPrepare(true);
                menu.ApplyReadyUpdate += () => RequestApplyUpdate(false);
                menu.CancelUpdate += () => updater.Cancel();
                menu.RequestRollbackPrompt += () => updater.PromptRollback(current.Data.EngineVersion);
                menu.ConfirmRollback += () => RequestRollback();
                menu.SelectLocalUpdate += path => updater.SelectLocalArchive(path, current.Data.EngineVersion);
                menu.CheckTrayUpdate += () => trayUpdater.BeginCheck();
                menu.ApplyTrayUpdate += delegate {
                    var up = updater.Snapshot(current.Data.EngineVersion);
                    if (selfUpdating || acting != ActionKind.None || queued != null ||
                        up.Phase == UpdatePhase.Applying || up.Phase == UpdatePhase.RollingBack)
                    {
                        Warn(I18n.T("请等待当前引擎操作完成后再更新托盘。",
                            "Please wait for the active engine operation to finish before updating the tray."),
                            ErrorCode.TraySelfUpdateFault, null);
                        return;
                    }
                    trayUpdater.BeginDownloadAndApply();
                };
                menu.DismissTrayUpdate += () => trayUpdater.Dismiss();
                menu.Panel += delegate {
                    if (selfUpdating || IsTraySelfBusy() || acting != ActionKind.None) return;
                    panelQueued = true;
                    if (!working) Begin(null,false);
                };
                menu.Closed += delegate { panelQueued=false; closedAt = clock.ElapsedMilliseconds; ScheduleNextPoll(); };
                menu.Exit += delegate {
                    if (!selfUpdating && !IsTraySelfBusy() && acting == ActionKind.None) Shutdown();
                };
            }
            menu.UpdateUpgrade(updater.Snapshot(current.Data.EngineVersion));
            Paint();
            Settings();
            menu.Show(point);
            if (!working) Begin(null, false);
        }

        private void RefreshTrayForCurrentState()
        {
            if (tray == null) return;
            if (acting == ActionKind.Stop)
            {
                tray.Update(new View(Mode.Draining, ActionKind.None, current.Data,
                    I18n.T("正在停止本地服务…", "Stopping local service…")));
                return;
            }
            if (acting == ActionKind.Restart)
            {
                tray.Update(new View(Mode.Starting, ActionKind.None, current.Data,
                    I18n.T("正在重启本地服务…", "Restarting local service…")));
                return;
            }
            if (acting == ActionKind.ApplyUpdate && !String.IsNullOrEmpty(selection))
            {
                tray.Update(new View(Mode.Starting, ActionKind.None, current.Data,
                    I18n.T("正在升级 Basalt v" + selection + "…", "Upgrading Basalt to v" + selection + "…")));
                return;
            }
            if (acting == ActionKind.RollbackUpdate && !String.IsNullOrEmpty(selection))
            {
                tray.Update(new View(Mode.Starting, ActionKind.None, current.Data,
                    I18n.T("正在回滚 Basalt 至 v" + selection + "…", "Rolling back Basalt to v" + selection + "…")));
                return;
            }
            tray.Update(current);
        }

        private void OnToggleLanguage()
        {
            UiLanguage next = I18n.Toggle();
            Exception saveFault = null;
            try { store.SaveLanguage(next); }
            catch (Exception ex) { saveFault = ex; }

            updater.Relocalize();
            trayUpdater.Relocalize();
            current = control.RelocalizeView(current);
            RefreshTrayForCurrentState();
            if (!String.IsNullOrEmpty(banner.Warning))
                banner.Warning = I18n.RelocalizeText(banner.Warning);
            if (menu != null)
            {
                menu.ApplyLanguage();
                Settings();
                Paint();
                if (saveFault != null)
                    Warn(I18n.T("语言已切换，但无法保存偏好设置。",
                        "Language switched, but preference could not be saved."),
                        ErrorCode.SettingsReadFault, saveFault);
            }
        }

        private void Settings()
        {
            try { menu.UpdateOptions(store.Minutes,Shortcut.Login.Exists && !Shortcut.Login.DisabledByWindows); }
            catch (Exception ex)
            {
                Warn(I18n.T("无法核对自启动或空闲设置，请检查当前用户权限。",
                    "Could not verify startup or idle settings; check user permissions."),
                    ErrorCode.SettingsReadFault, ex);
            }
        }

        private void Paint()
        {
            menu.UpdateUpgrade(updater.Snapshot(current.Data.EngineVersion));
            menu.UpdateTraySelf(trayUpdater.Snapshot());
            menu.Display(current,acting,selection);
            banner.ExpireIfNeeded(clock.ElapsedMilliseconds);
            if (banner.FailedSelection != null) menu.ShowSelectionFailure(banner.FailedSelection);
            else menu.Note(banner.Warning);
        }

        private void Warn(string text, ErrorCode code, Exception ex)
        {
            if (ex != null) ErrorLog.Record(Paths.Home, "操作", code, ex);
            banner.RecordWarning(text, clock.ElapsedMilliseconds);
            menu.Note(text);
        }

        private bool panelQueued;
        private void OpenPanel()
        {
            if (!current.Data.Online) return;
            try
            {
                string panelUrl = service.ActivePanelUrl();
                using (Process.Start(new ProcessStartInfo(panelUrl) { UseShellExecute = true })) { }
                menu.Hide();
            }
            catch (Exception ex)
            {
                Warn(I18n.T("浏览器未能打开，请检查默认浏览器。",
                    "Could not open browser; check your default browser setting."),
                    ErrorCode.BrowserOpenFault, ex);
            }
        }

        private static string ExtractUserDiagnostic(Exception ex)
        {
            if (ex == null) return null;
            if (ex is BasaltApiException || ex is InvalidDataException || ex is InvalidOperationException)
            {
                string msg = (ex.Message ?? "").Trim();
                if (msg.Length > 0 && msg.Length <= 180) return msg;
            }
            return null;
        }

        // 始终只有一次后台调用。轮询期间点击的意图保留，执行前仍需再验实例与归属。
        private void Begin(View click, bool atLogin)
        {
            if (exiting || selfUpdating) return;
            timer.Stop();
            working = true;
            if (atLogin) acting = ActionKind.Start;
            bool isUpgrade = click != null && click.Action == ActionKind.ApplyUpdate;
            bool isRollback = click != null && click.Action == ActionKind.RollbackUpdate;
            UpdateStatus upSnap = (isUpgrade || isRollback) ? updater.Snapshot(current.Data.EngineVersion) : null;
            Dictionary<string, string> hashes = isUpgrade ? updater.GetStagedHashes() : null;

            Task.Run(() => {
                if (isUpgrade)
                {
                    if (upSnap == null || String.IsNullOrEmpty(upSnap.StagedDir) || hashes == null)
                        throw new InvalidOperationException(I18n.T("未找到已验证的升级预备文件",
                            "Verified staged upgrade files not found"));
                    int minDriver = upSnap.Candidate != null ? upSnap.Candidate.MinDriver : 0;
                    bool allowSame = upSnap.Candidate != null && upSnap.Candidate.LocalZipPath != null;
                    string deferred;
                    View res = control.ApplyStagedUpdate(updateEnv, Paths.Root, Paths.Config,
                        upSnap.TargetVersion, minDriver, allowSame, upSnap.StagedDir, hashes, out deferred);
                    return new StepOutcome { Result = res, DeferredReason = deferred, UpgradedTo = deferred == null ? upSnap.TargetVersion : null };
                }
                if (isRollback)
                {
                    if (upSnap == null || String.IsNullOrEmpty(upSnap.RollbackBackupDir))
                        throw new InvalidOperationException(I18n.T("未找到可回退的受管升级备份",
                            "No managed upgrade backup found for rollback"));
                    string restoredVer, deferred;
                    View res = control.ApplyRollback(updateEnv, Paths.Root, Paths.Config,
                        upSnap.RollbackBackupDir, out restoredVer, out deferred);
                    return new StepOutcome { Result = res, DeferredReason = deferred, RolledBackTo = deferred == null ? restoredVer : null };
                }
                try
                {
                    return new StepOutcome { Result = ServiceStartup.Run(control, click, atLogin, Paths.Home, Thread.Sleep) };
                }
                catch (Exception ex)
                {
                    ErrorCode code = atLogin ? ErrorCode.LoginStartFault : click == null ? ErrorCode.StatusPollFault :
                        (click.Action == ActionKind.SelectModel ? ErrorCode.ModelSwitchFault : ErrorCode.ServiceControlFault);
                    ErrorLog.Record(Paths.Home, atLogin ? "登录启动" : click == null ? "状态" : "操作", code, ex);
                    string diag = click != null ? ExtractUserDiagnostic(ex) : null;
                    return new StepOutcome {
                        ActionNotice = diag,
                        Result = View.Error(atLogin ?
                            I18n.T("登录时未能确认服务启动，请检查状态后手动启动",
                                "Could not confirm startup at sign-in. Check the service and start it manually.") :
                            click == null ?
                            I18n.T("无法确认服务状态，暂不操作，稍后自动重试",
                                "Cannot verify service status; retrying automatically") :
                            (diag ?? I18n.T("操作未确认，正在重新核对服务状态",
                                "Action unconfirmed; rechecking service status")))
                    };
                }
            }).ContinueWith(done => Dispatcher.BeginInvoke(new Action(() => {
                if (exiting) return;
                working = false;
                if (done.IsFaulted)
                {
                    Exception root = done.Exception != null && done.Exception.InnerException != null
                        ? done.Exception.InnerException : done.Exception;
                    ErrorLog.Record(Paths.Home, isRollback ? "回滚" : "升级",
                        isRollback ? ErrorCode.RollbackApplyFault : ErrorCode.UpdateApplyFault, root);
                    if (isUpgrade || isRollback)
                        updater.MarkApplyFailed(root != null ? root.Message
                            : (isRollback
                                ? I18n.T("回滚过程未完成", "Rollback did not complete")
                                : I18n.T("升级过程未完成", "Upgrade did not complete")));
                    acting = ActionKind.None;
                    selection = null;
                    applyQueued = false;
                    if (menu != null && menu.Window.IsVisible) Paint();
                    Begin(null, false);
                    return;
                }

                StepOutcome outcome = done.Result;
                current = outcome.Result;
                if (isUpgrade)
                {
                    applyQueued = false;
                    banner.Clear();
                    if (outcome.DeferredReason != null) updater.MarkDeferredBusy(outcome.DeferredReason);
                    else if (outcome.UpgradedTo != null) updater.MarkSucceeded(outcome.UpgradedTo);
                }
                else if (isRollback)
                {
                    applyQueued = false;
                    banner.Clear();
                    if (outcome.DeferredReason != null) updater.MarkRollbackDeferred(outcome.DeferredReason);
                    else if (outcome.RolledBackTo != null) updater.MarkRollbackSucceeded(outcome.RolledBackTo);
                }
                else
                {
                    banner.OnStepCompleted(click, current, outcome.ActionNotice, clock.ElapsedMilliseconds);
                }

                tray.Update(current);
                if (queued != null)
                {
                    var next = queued; queued = null; panelQueued = false;
                    if (!applyQueued)
                    {
                        if (next.Action == ActionKind.ApplyUpdate) updater.MarkApplying();
                        else if (next.Action == ActionKind.RollbackUpdate) updater.MarkRollingBack();
                    }
                    Begin(next,false); return;
                }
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
                ScheduleNextPoll();
            })));
        }

        private sealed class StepOutcome
        {
            internal View Result;
            internal string DeferredReason;
            internal string UpgradedTo;
            internal string RolledBackTo;
            internal string ActionNotice;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            exiting = true;
            timer.Stop();
            if (signalRegistration != null)
            {
                signalRegistration.Unregister(null);
                signalRegistration = null;
            }
            updater.Dispose();
            trayUpdater.Dispose();
            if (menu != null) menu.AllowClose = true;
            if (tray != null) tray.Dispose();
            base.OnExit(e);
        }
    }
}
