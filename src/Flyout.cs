using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using ShapePath = System.Windows.Shapes.Path;

namespace BasaltTray
{
    internal sealed class Flyout
    {
        private enum Drawer { None, Idle, Service, Update }

        internal readonly Window Window;
        private readonly Button primary, open, interval, startup, quit, modelMenu, langBtn;
        private readonly Button serviceMenu, restartService, stopService;
        private readonly Button updateMenu, updatePrimary, updateSecondary, updateRollback;
        private readonly Button trayUpdateBtn, trayUpdateAction, trayUpdateDismiss;
        private readonly StackPanel choices;
        private readonly Grid modelOptions;
        private readonly Button cancel, confirm;
        private readonly Border options, serviceBox, updateBox, trayUpdateBar, notice;
        private readonly UniformGrid times;
        private View shown;
        private ActionKind shownAction;
        private string shownTarget;
        private UpdateStatus upgrade = new UpdateStatus();
        private TrayUpdateStatus trayUpgrade = new TrayUpdateStatus();
        private UpdatePhase lastPromptedPhase = UpdatePhase.Idle;
        private string lastPromptedMessage = "";
        private bool asking, modalOpen;
        private Drawer activeDrawer = Drawer.None;
        private bool Browsing { get { return modelOptions.Visibility == Visibility.Visible; } }
        private Forms.Screen monitor;
        private System.Drawing.Point anchor;
        private int minutes;
        private double scale = 1;
        private bool autorun, dark, placing;
        internal event Action<View> Execute;
        internal event Action Panel, Exit, ToggleLogin, ToggleLanguage;
        internal event Action CheckUpdate, StartUpdate, ConfirmUnsignedUpdate, ApplyReadyUpdate, CancelUpdate;
        internal event Action RequestRollbackPrompt, ConfirmRollback;
        internal event Action CheckTrayUpdate, ApplyTrayUpdate, DismissTrayUpdate;
        internal event Action<string> SelectLocalUpdate;
        internal event Action<int> SetTimer;
        internal event Action Closed;

        internal T Part<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }

        internal Flyout()
        {
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("BasaltTray.Flyout"))
                Window = (Window)XamlReader.Load(resource);
            primary = Part<Button>("Primary"); open = Part<Button>("OpenPanel");
            interval = Part<Button>("IdleMenu"); startup = Part<Button>("Autorun"); quit = Part<Button>("Quit");
            langBtn = Part<Button>("LangBtn");
            serviceMenu = Part<Button>("ServiceMenu");
            restartService = Part<Button>("RestartService");
            stopService = Part<Button>("StopService");
            updateMenu = Part<Button>("UpdateMenu");
            updatePrimary = Part<Button>("UpdatePrimary");
            updateSecondary = Part<Button>("UpdateSecondary");
            updateRollback = Part<Button>("UpdateRollback");
            trayUpdateBtn = Part<Button>("TrayUpdateBtn");
            trayUpdateAction = Part<Button>("TrayUpdateAction");
            trayUpdateDismiss = Part<Button>("TrayUpdateDismiss");
            options = Part<Border>("Options");
            serviceBox = Part<Border>("ServiceBox");
            updateBox = Part<Border>("UpdateBox");
            trayUpdateBar = Part<Border>("TrayUpdateBar");
            notice = Part<Border>("NoticeBox");
            times = Part<UniformGrid>("Times");
            modelMenu = Part<Button>("ModelMenu");
            modelOptions = Part<Grid>("ModelOptions");
            choices = Part<StackPanel>("ModelChoices");
            cancel = Part<Button>("CancelResume");
            confirm = Part<Button>("ConfirmResume");
            modelMenu.Click += delegate {
                if (!modelMenu.IsEnabled || Browsing) return;
                if (shown.Data.Multiple) ExpandModels(true);
                else if (shown.Data.CanChoose(shown.Data.Model)) Execute(shown.Choose(shown.Data.Model));
            };
            Part<Button>("BackToHome").Click += delegate { ExpandModels(false); modelMenu.Focus(); };
            foreach (int choice in LocalStore.Choices)
            {
                int selected = choice;
                var b = new Button {
                    Content = FormatIdleChoiceButton(choice),
                    Tag = choice, MinHeight = 31, Margin = new Thickness(1), Padding = new Thickness(0,4,0,4),
                    HorizontalContentAlignment = HorizontalAlignment.Center, FontSize = 12
                };
                AutomationProperties.SetName(b, FormatIdleChoiceA11y(choice));
                b.Click += delegate { SetTimer(selected); SetDrawer(Drawer.None); interval.Focus(); };
                times.Children.Add(b);
            }
            langBtn.Click += delegate {
                if (ToggleLanguage != null) ToggleLanguage();
                else
                {
                    I18n.Toggle();
                    ApplyLanguage();
                }
            };
            // 原位换页后，第二击可能落在管理入口或自启动开关上。先于控件命中处理同一次连击。
            Window.PreviewMouseDown += (sender, e) => {
                if (e.ChangedButton == MouseButton.Left && e.ClickCount > 1) e.Handled = true;
            };
            primary.Click += delegate {
                if (shown == null || !primary.IsEnabled || asking || Browsing) return;
                SetDrawer(Drawer.None);
                if (shown.Risk != ResumeRisk.None) AskResume();
                else Execute(shown);
            };
            cancel.Click += delegate { CancelResume(); };
            confirm.Click += delegate {
                if (!asking || shown.Risk == ResumeRisk.None) return;
                var intent = shown.ConfirmResume();
                asking = false;
                Display(shown);
                Execute(intent);
            };
            open.Click += delegate { Panel(); };
            quit.Click += delegate { Exit(); };
            interval.Click += delegate { SetDrawer(activeDrawer == Drawer.Idle ? Drawer.None : Drawer.Idle); };
            serviceMenu.Click += delegate { SetDrawer(activeDrawer == Drawer.Service ? Drawer.None : Drawer.Service); };
            updateMenu.Click += delegate { SetDrawer(activeDrawer == Drawer.Update ? Drawer.None : Drawer.Update); };
            restartService.Click += delegate {
                if (shown == null || !restartService.IsEnabled || Execute == null) return;
                SetDrawer(Drawer.None);
                Execute(shown.WithAction(ActionKind.Restart));
            };
            stopService.Click += delegate {
                if (shown == null || !stopService.IsEnabled || Execute == null) return;
                SetDrawer(Drawer.None);
                Execute(shown.WithAction(ActionKind.Stop));
            };
            updatePrimary.Click += OnUpdatePrimaryClick;
            updateSecondary.Click += OnUpdateSecondaryClick;
            updateRollback.Click += delegate {
                if (!updateRollback.IsEnabled) return;
                if (RequestRollbackPrompt != null) RequestRollbackPrompt();
            };
            trayUpdateBtn.Click += delegate {
                if (!trayUpdateBtn.IsEnabled) return;
                if (trayUpgrade.Phase == TrayUpdatePhase.Available)
                {
                    if (trayUpdateBar.Visibility != Visibility.Visible) RenderTrayUpdate();
                    else if (ApplyTrayUpdate != null) ApplyTrayUpdate();
                    return;
                }
                if (CheckTrayUpdate != null) CheckTrayUpdate();
            };
            trayUpdateAction.Click += delegate {
                if (!trayUpdateAction.IsEnabled) return;
                if (trayUpgrade.Phase == TrayUpdatePhase.Available)
                {
                    if (ApplyTrayUpdate != null) ApplyTrayUpdate();
                }
                else if (trayUpgrade.Phase == TrayUpdatePhase.Failed)
                {
                    if (CheckTrayUpdate != null) CheckTrayUpdate();
                }
            };
            trayUpdateDismiss.Click += delegate {
                if (!trayUpdateDismiss.IsEnabled) return;
                if (DismissTrayUpdate != null) DismissTrayUpdate();
            };
            startup.Click += delegate { ToggleLogin(); };
            Window.PreviewKeyDown += KeyDown;
            Window.Deactivated += delegate { if (Window.IsVisible && !modalOpen) Hide(); };
            Window.SizeChanged += delegate { if (Window.IsVisible) Place(); };
            Window.DpiChanged += delegate { if (Window.IsVisible) Window.Dispatcher.BeginInvoke(new Action(Place)); };
            SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
            Window.Closing += (sender, e) => {
                if (!AllowClose) { e.Cancel = true; Hide(); }
                else SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
            };
            KeyboardNavigation.SetTabNavigation(Window, KeyboardNavigationMode.Cycle);
            minutes = 30;
            ApplyStaticLanguageLabels();
            Theme(UseDark());
        }

        private static string FormatIdleChoiceButton(int choice)
        {
            if (choice == 0) return I18n.T("从不", "Never");
            return I18n.IsEnglish ? choice + "m" : choice + " 分";
        }

        private static string FormatIdleChoiceA11y(int choice)
        {
            if (choice == 0) return I18n.T("从不自动卸载", "Never unload automatically");
            return I18n.IsEnglish
                ? "Unload after " + choice + " minutes idle"
                : "空闲 " + choice + " 分钟后卸载";
        }

        private void ApplyStaticLanguageLabels()
        {
            Window.Title = Brand.Title;
            Part<TextBlock>("LangBtnText").Text = I18n.IsEnglish ? "中" : "EN";
            string langTip = I18n.IsEnglish ? "切换界面语言为简体中文" : "Switch interface language to English";
            langBtn.ToolTip = langTip;
            AutomationProperties.SetName(langBtn, langTip);

            Part<TextBlock>("VramLabel").Text = I18n.T("整卡显存", "GPU VRAM");
            Part<TextBlock>("RamLabel").Text = I18n.T("系统内存", "Host RAM");
            cancel.Content = I18n.T("取消", "Cancel");
            confirm.Content = I18n.T("仍要恢复", "Proceed");
            AutomationProperties.SetName(cancel, I18n.T("取消恢复", "Cancel resume"));
            AutomationProperties.SetName(confirm, I18n.T("确认仍要恢复", "Proceed to resume anyway"));

            Part<TextBlock>("OpenPanelLabel").Text = I18n.T("管理台", "Console");
            string openTip = I18n.T("打开 Basalt 管理页面", "Open Basalt Console");
            open.ToolTip = openTip;
            AutomationProperties.SetName(open, openTip);

            Part<TextBlock>("IdleMenuLabel").Text = I18n.T("空闲自动卸载", "Auto-Unload When Idle");
            Part<TextBlock>("AutorunLabel").Text = I18n.T("登录时自动启动", "Launch at Sign-In");
            Part<TextBlock>("ServiceMenuLabel").Text = I18n.T("Basalt 服务管理", "Basalt Service");
            restartService.Content = I18n.T("重启服务", "Restart Service");
            AutomationProperties.SetName(restartService,
                I18n.T("重启 Basalt 服务并重读配置", "Restart Basalt service and reload config"));
            stopService.Content = I18n.T("停止服务", "Stop Service");
            AutomationProperties.SetName(stopService,
                I18n.T("停止 Basalt 服务并退出引擎进程", "Stop Basalt service and terminate engine"));

            Part<TextBlock>("UpdateMenuLabel").Text = I18n.T("Basalt 版本更新", "Basalt Engine Update");
            Part<TextBlock>("BackToHomeLabel").Text = I18n.T("切换模型", "Switch Model");
            AutomationProperties.SetName(Part<Button>("BackToHome"),
                I18n.T("返回模型概览", "Back to model overview"));
            Part<TextBlock>("ModelSubHint").Text = I18n.T("加载成功后设为首选", "Set as preferred once loaded");
            trayUpdateBtn.ToolTip = I18n.T("点击检查 Basalt Tray 托盘更新", "Click to check for Basalt Tray updates");

            foreach (Button b in times.Children)
            {
                int choice = (int)b.Tag;
                b.Content = FormatIdleChoiceButton(choice);
                AutomationProperties.SetName(b, FormatIdleChoiceA11y(choice));
            }
        }

        /// <summary>即时刷新整个打开面板的全部静态标签、动态状态、抽屉与无障碍属性。</summary>
        internal void ApplyLanguage()
        {
            string existingNotice = Part<TextBlock>("Notice").Text;
            bool hadNotice = notice.Visibility == Visibility.Visible && !String.IsNullOrEmpty(existingNotice);
            ApplyStaticLanguageLabels();
            UpdateOptions(minutes, autorun);
            if (shown != null)
            {
                Display(shown, shownAction, shownTarget);
                if (hadNotice) Note(existingNotice);
            }
            else
            {
                RenderMaintenance(false);
                RenderTrayUpdate();
            }
        }

        internal bool AllowClose { get; set; }

        private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            Window.Dispatcher.BeginInvoke(new Action(() => {
                if (AllowClose) return;
                bool systemDark = UseDark();
                if (dark != systemDark) Theme(systemDark);
            }));
        }

        private void OnUpdatePrimaryClick(object sender, RoutedEventArgs e)
        {
            if (!updatePrimary.IsEnabled) return;
            switch (upgrade.Phase)
            {
                case UpdatePhase.Available:
                    if (StartUpdate != null) StartUpdate();
                    break;
                case UpdatePhase.NeedTrustConfirm:
                    if (ConfirmUnsignedUpdate != null) ConfirmUnsignedUpdate();
                    break;
                case UpdatePhase.ReadyToApply:
                    if (ApplyReadyUpdate != null) ApplyReadyUpdate();
                    break;
                case UpdatePhase.ConfirmingRollback:
                    if (ConfirmRollback != null) ConfirmRollback();
                    break;
                default:
                    if (CheckUpdate != null) CheckUpdate();
                    break;
            }
        }

        private void OnUpdateSecondaryClick(object sender, RoutedEventArgs e)
        {
            if (!updateSecondary.IsEnabled) return;
            if (upgrade.Phase == UpdatePhase.Checking || upgrade.Phase == UpdatePhase.Preparing ||
                upgrade.Phase == UpdatePhase.NeedTrustConfirm || upgrade.Phase == UpdatePhase.ConfirmingRollback)
            {
                if (CancelUpdate != null) CancelUpdate();
                return;
            }
            BrowseLocalArchive();
        }

        private void BrowseLocalArchive()
        {
            modalOpen = true;
            try
            {
                var dialog = new OpenFileDialog {
                    Title = I18n.T("选择 Basalt Windows x64 发行归档 (.zip)", "Select Basalt Windows x64 Release Archive (.zip)"),
                    Filter = I18n.T("Basalt 发行归档 (*.zip)|*.zip", "Basalt Release Archive (*.zip)|*.zip"),
                    CheckFileExists = true,
                    Multiselect = false
                };
                bool? picked = dialog.ShowDialog(Window);
                if (picked == true && !String.IsNullOrWhiteSpace(dialog.FileName) && SelectLocalUpdate != null)
                    SelectLocalUpdate(dialog.FileName);
            }
            finally
            {
                modalOpen = false;
                if (Window.IsVisible) Window.Activate();
            }
        }

        private void KeyDown(object sender, KeyEventArgs args)
        {
            if (args.IsRepeat && (args.Key == Key.Enter || args.Key == Key.Space))
            {
                args.Handled = true;
                return;
            }
            if (args.Key == Key.Escape)
            {
                if (asking) CancelResume();
                else if (Browsing) { ExpandModels(false); modelMenu.Focus(); }
                else if (activeDrawer == Drawer.Update && upgrade.Phase == UpdatePhase.ConfirmingRollback)
                {
                    upgrade.Phase = UpdatePhase.Idle;
                    upgrade.Message = "";
                    RenderMaintenance(shownAction != ActionKind.None);
                    if (CancelUpdate != null) CancelUpdate();
                    if (updatePrimary.IsEnabled) updatePrimary.Focus();
                }
                else if (activeDrawer != Drawer.None)
                {
                    Drawer prev = activeDrawer;
                    SetDrawer(Drawer.None);
                    if (prev == Drawer.Idle) interval.Focus();
                    else if (prev == Drawer.Service) serviceMenu.Focus();
                    else if (prev == Drawer.Update) updateMenu.Focus();
                }
                else if (trayUpdateBar.Visibility == Visibility.Visible && trayUpgrade.Phase != TrayUpdatePhase.Applying)
                {
                    trayUpgrade.Phase = TrayUpdatePhase.Idle;
                    trayUpgrade.Message = "";
                    RenderTrayUpdate();
                    if (DismissTrayUpdate != null) DismissTrayUpdate();
                    if (trayUpdateBtn.IsEnabled) trayUpdateBtn.Focus();
                }
                else Hide();
                args.Handled = true;
            }
            if (args.Key == Key.Down || args.Key == Key.Up)
            {
                var selected = Keyboard.FocusedElement as UIElement;
                if (selected != null) selected.MoveFocus(new TraversalRequest(
                    args.Key == Key.Down ? FocusNavigationDirection.Next : FocusNavigationDirection.Previous));
                args.Handled = true;
            }
        }

        internal static bool UseDark()
        {
            return !SystemParameters.HighContrast &&
                Convert.ToInt32(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 1)) == 0;
        }

        private static SolidColorBrush Brush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        private void SetColor(string key, string night, string day)
        {
            Window.Resources[key] = Brush(dark ? night : day);
        }

        internal void Theme(bool value)
        {
            dark = value;
            SetColor("Surface", "#1B2027", "#FDFEFF");
            SetColor("Edge", "#353C46", "#D9E0E7");
            SetColor("Ink", "#F4F7FA", "#172232");
            SetColor("MenuInk", "#DDE3EA", "#263446");
            SetColor("Muted", "#B6C0CE", "#47596D");
            SetColor("Quiet", "#9CAABD", "#5D6E80");
            SetColor("Divider", "#343D48", "#E2E7EE");
            SetColor("Control", "#2B343F", "#FAFBFD");
            SetColor("Mint", "#80DECC", "#087564");
            SetColor("OnMint", "#0B302C", "#FFFFFF");
            SetColor("Caution", "#F1BF76", "#9A530C");
            SetColor("Amber", "#EDB164", "#B26A12");
            SetColor("Switch", "#229380", "#097766");
            SetColor("Meter", "#70D6C1", "#128371");
            SetColor("RamMeter", "#6CA9D4", "#3B7A9E");
            SetColor("QuestionBg", "#1D252E", "#FFF8EC");
            SetColor("CautionEdge", "#664B26", "#E5C190");
            SetColor("Focus", "#95D9FF", "#086CA8");
            SetColor("Blue", "#80B3FA", "#3171AE");
            SetColor("CardInk", "#F1F7FA", "#152D36");
            SetColor("CardMuted", "#B1C4CF", "#455F69");
            SetColor("SoftButton", "#264249", "#E0EFEC");
            SetColor("SoftBorder", "#47616D", "#C2D3D5");
            SetColor("CardEdge", "#344651", "#D8E3E8");
            SetColor("SubCardBg", "#212832", "#F5F8FA");
            SetColor("SubCardEdge", "#313B47", "#E1E8EE");
            SetColor("PillBtnBg", "#26313B", "#F8FAFC");
            SetColor("PillBtnEdge", "#3C4C59", "#CFDCE3");
            SetColor("PillReadyBg", "#1B3B36", "#DFF2EC");
            SetColor("PillReadyEdge", "#2D5E56", "#B7DFD3");
            SetColor("PillReadyInk", "#84E6D1", "#0A6657");
            SetColor("PillWarnBg", "#392C1B", "#FDF0DF");
            SetColor("PillWarnEdge", "#634B2A", "#EACA9E");
            SetColor("PillWarnInk", "#F5C784", "#8F4D0A");
            SetColor("PillBlueBg", "#1D2F44", "#E3EFFB");
            SetColor("PillBlueEdge", "#335275", "#BDD6F2");
            SetColor("PillBlueInk", "#9CC4FC", "#1F578C");
            SetColor("PillFaultBg", "#3A2227", "#FCEBEC");
            SetColor("PillFaultEdge", "#613740", "#ECC2C7");
            SetColor("PillFaultInk", "#FFAAB1", "#9E2733");
            SetColor("PillHandoffBg", "#2D2440", "#EFE9FA");
            SetColor("PillHandoffEdge", "#4D3D6E", "#D5C5F0");
            SetColor("PillHandoffInk", "#D1BAFA", "#5E3D91");
            SetColor("PillQuietBg", "#26303A", "#EAF0F4");
            SetColor("PillQuietEdge", "#3B4957", "#CFDCE4");
            SetColor("PillQuietInk", "#C2CEDB", "#465869");
            SetColor("Rail", "#364652", "#DCE4EA");
            SetColor("Link", "#70D6C1", "#096B5C");
            SetColor("Fault", "#FF959D", "#B43440");
            SetColor("Handoff", "#C1A4F6", "#7653AA");
            SetColor("Inset", "#151A21", "#EDF2F6");
            SetColor("NoticeColor", "#40311D", "#FFF3DC");
            SetColor("NoticeText", "#FFDC96", "#804604");
            var bg = new LinearGradientBrush { StartPoint = new Point(0,0), EndPoint = new Point(1,1) };
            bg.GradientStops.Add(new GradientStop(Brush(dark ? "#222E3A" : "#F4F8FA").Color,0));
            bg.GradientStops.Add(new GradientStop(Brush(dark ? "#20323D" : "#EEF4F7").Color,.72));
            bg.GradientStops.Add(new GradientStop(Brush(dark ? "#1E3640" : "#E9F1F4").Color,1));
            Part<Border>("Card").Background = bg;
            UpdateOptions(minutes,autorun);
            if (shown != null) Display(shown,shownAction,shownTarget);
        }

        internal void AskResume()
        {
            if (shown == null || shown.Risk == ResumeRisk.None || shownAction != ActionKind.None ||
                IsEngineTransitioning || IsTraySelfTransitioning || Browsing) return;
            SetDrawer(Drawer.None);
            asking = true;
            Display(shown);
            cancel.Focus();
        }

        private void CancelResume()
        {
            if (!asking) return;
            asking = false;
            Display(shown);
            primary.Focus();
        }

        private void SetDrawer(Drawer next)
        {
            if (next != Drawer.None && (asking || Browsing)) return;
            if (next == Drawer.Service && (shown == null || !shown.CanManageService)) next = Drawer.None;
            activeDrawer = next;
            options.Visibility = next == Drawer.Idle ? Visibility.Visible : Visibility.Collapsed;
            serviceBox.Visibility = next == Drawer.Service ? Visibility.Visible : Visibility.Collapsed;
            updateBox.Visibility = next == Drawer.Update ? Visibility.Visible : Visibility.Collapsed;
            Part<ShapePath>("Chevron").RenderTransform = new RotateTransform(next == Drawer.Idle ? 180 : 0);
            Part<ShapePath>("ServiceChevron").RenderTransform = new RotateTransform(next == Drawer.Service ? 180 : 0);
            Part<ShapePath>("UpdateChevron").RenderTransform = new RotateTransform(next == Drawer.Update ? 180 : 0);
            if (next == Drawer.Idle)
            {
                foreach (Button b in times.Children)
                    if ((int)b.Tag == minutes) { b.Focus(); break; }
            }
            else if (next == Drawer.Service && restartService.IsEnabled)
                restartService.Focus();
            else if (next == Drawer.Update && updatePrimary.IsEnabled)
                updatePrimary.Focus();
        }

        internal void UpdateOptions(int current, bool atLogin)
        {
            minutes = current; autorun = atLogin;
            string caption = minutes == 0
                ? I18n.T("从不", "Never")
                : (I18n.IsEnglish ? minutes + " min" : minutes + " 分钟");
            Part<TextBlock>("Interval").Text = caption;
            AutomationProperties.SetName(interval,
                I18n.T("空闲自动卸载，", "Auto-Unload When Idle, ") + caption);
            AutomationProperties.SetName(startup,
                I18n.T("登录时自动启动，", "Launch at Sign-In, ") +
                (autorun ? I18n.T("已开启", "On") : I18n.T("已关闭", "Off")));
            Part<Border>("Track").Background = autorun ? (System.Windows.Media.Brush)Window.Resources["Switch"] :
                Brush(dark ? "#536273" : "#A1ADBA");
            Part<System.Windows.Shapes.Ellipse>("Knob").HorizontalAlignment =
                autorun ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            foreach (Button b in times.Children)
            {
                int choice = (int)b.Tag;
                b.Content = FormatIdleChoiceButton(choice);
                AutomationProperties.SetName(b, FormatIdleChoiceA11y(choice));
                bool selected = minutes == choice;
                b.Background = selected ? (System.Windows.Media.Brush)Window.Resources["Mint"] : Brushes.Transparent;
                b.Foreground = (System.Windows.Media.Brush)Window.Resources[selected ? "OnMint" : "Ink"];
                b.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }

        private bool IsEngineTransitioning
        {
            get
            {
                return upgrade != null && (upgrade.Phase == UpdatePhase.Applying ||
                    upgrade.Phase == UpdatePhase.RollingBack);
            }
        }

        private bool IsTraySelfTransitioning
        {
            get
            {
                return trayUpgrade != null && (trayUpgrade.Phase == TrayUpdatePhase.Downloading ||
                    trayUpgrade.Phase == TrayUpdatePhase.Applying);
            }
        }

        private void SyncShownInterlocks()
        {
            if (shown == null) return;
            bool work = shownAction != ActionKind.None;
            bool busyApplying = IsEngineTransitioning || IsTraySelfTransitioning;
            if (asking && (work || busyApplying)) asking = false;
            if (Browsing && (work || busyApplying)) ExpandModels(false);
            if ((work || busyApplying) && (activeDrawer == Drawer.Idle || activeDrawer == Drawer.Service))
                SetDrawer(Drawer.None);
            ShowAction(shown, shownAction);
            DisplayModels(shown, work);
            RenderMaintenance(work);
            open.IsEnabled = !work && !busyApplying && shown.Data.Online;
            langBtn.IsEnabled = !busyApplying;
            startup.IsEnabled = interval.IsEnabled = times.IsEnabled = !work && !asking && !busyApplying;
            quit.IsEnabled = !work && !busyApplying &&
                (shown.Mode != Mode.Draining || shown.Action == ActionKind.Finish);
        }

        /// <summary>刷新页脚微胶囊版本号标签及原位紧凑托盘自更新条。</summary>
        internal void UpdateTraySelf(TrayUpdateStatus state)
        {
            trayUpgrade = state != null ? state.Clone() : new TrayUpdateStatus();
            SyncShownInterlocks();
            RenderTrayUpdate();
        }

        private bool IsKeepPausedQuitActive
        {
            get
            {
                return shown != null && shownAction != ActionKind.Resume &&
                    shownAction != ActionKind.Stop && shownAction != ActionKind.Restart &&
                    (shown.Mode == Mode.Paused || shown.Mode == Mode.Draining);
            }
        }

        private void RenderTrayUpdate()
        {
            string curVer = !String.IsNullOrEmpty(trayUpgrade.CurrentVersion)
                ? trayUpgrade.CurrentVersion : TraySelfUpdater.CurrentAssemblyDisplayVersion();

            var badge = Part<TextBlock>("TrayUpdateBadge");
            string badgeText = "";
            string badgeColor = "Link";
            bool showBar = false;
            bool actionVisible = false;
            string actionLabel = I18n.T("立即更新", "Update Now");
            bool dismissEnabled = true;
            string dismissLabel = I18n.T("收起", "Dismiss");

            switch (trayUpgrade.Phase)
            {
                case TrayUpdatePhase.Checking:
                    badgeText = I18n.T("· 检查中…", "· Checking…");
                    badgeColor = "Muted";
                    break;
                case TrayUpdatePhase.UpToDate:
                    badgeText = I18n.T("· 已是最新", "· Up to date");
                    badgeColor = "Link";
                    break;
                case TrayUpdatePhase.Available:
                    badgeText = I18n.IsEnglish
                        ? "· v" + trayUpgrade.TargetVersion + " ready"
                        : "· 可升 v" + trayUpgrade.TargetVersion;
                    badgeColor = "Link";
                    showBar = true;
                    actionVisible = true;
                    actionLabel = I18n.T("立即更新", "Update Now");
                    dismissLabel = I18n.T("稍后", "Later");
                    break;
                case TrayUpdatePhase.Downloading:
                    badgeText = I18n.IsEnglish
                        ? "· " + trayUpgrade.Percent + "%"
                        : "· 下载 " + trayUpgrade.Percent + "%";
                    badgeColor = "Blue";
                    showBar = true;
                    actionVisible = false;
                    dismissLabel = I18n.T("取消", "Cancel");
                    break;
                case TrayUpdatePhase.Applying:
                    badgeText = I18n.T("· 重启中…", "· Restarting…");
                    badgeColor = "Blue";
                    showBar = true;
                    actionVisible = false;
                    dismissEnabled = false;
                    dismissLabel = I18n.T("请稍候", "Please wait");
                    break;
                case TrayUpdatePhase.Failed:
                    badgeText = I18n.T("· 检查未完成", "· Check failed");
                    badgeColor = "Caution";
                    showBar = !String.IsNullOrEmpty(trayUpgrade.Message);
                    actionVisible = true;
                    actionLabel = I18n.T("重试", "Retry");
                    dismissLabel = I18n.T("收起", "Dismiss");
                    break;
            }

            // 页脚右侧同时处于「保持暂停并退出托盘」长文案且左侧存在更新徽标时，收敛版本前缀防与 [EN]/[中] 胶囊挤压
            bool compactPrefix = badgeText.Length > 0 && IsKeepPausedQuitActive;
            Part<TextBlock>("FooterVersion").Text = (compactPrefix ? "v" : "Basalt Tray · v") + curVer;

            badge.Text = badgeText;
            badge.Visibility = badgeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            badge.SetResourceReference(TextBlock.ForegroundProperty, badgeColor);

            bool engineTransition = IsEngineTransitioning || shownAction != ActionKind.None;
            trayUpdateBtn.IsEnabled = !asking && !engineTransition && trayUpgrade.Phase != TrayUpdatePhase.Checking &&
                trayUpgrade.Phase != TrayUpdatePhase.Downloading && trayUpgrade.Phase != TrayUpdatePhase.Applying;
            string btnA11y = "Basalt Tray v" + curVer +
                (badgeText.Length > 0 ? " " + badgeText : I18n.T("，点击检查托盘更新", ", click to check for tray updates"));
            AutomationProperties.SetName(trayUpdateBtn, btnA11y);

            trayUpdateBar.Visibility = showBar ? Visibility.Visible : Visibility.Collapsed;
            if (showBar)
            {
                var msgBlock = Part<TextBlock>("TrayUpdateText");
                msgBlock.Text = trayUpgrade.Message ?? "";
                msgBlock.SetResourceReference(TextBlock.ForegroundProperty,
                    trayUpgrade.Phase == TrayUpdatePhase.Failed ? "Caution" : "Muted");
                trayUpdateAction.Content = actionLabel;
                trayUpdateAction.Visibility = actionVisible ? Visibility.Visible : Visibility.Collapsed;
                trayUpdateAction.IsEnabled = actionVisible && !asking && !engineTransition;
                AutomationProperties.SetName(trayUpdateAction,
                    I18n.IsEnglish ? actionLabel + " Basalt Tray" : actionLabel + "托盘");
                trayUpdateDismiss.Content = dismissLabel;
                trayUpdateDismiss.IsEnabled = dismissEnabled;
                AutomationProperties.SetName(trayUpdateDismiss,
                    I18n.IsEnglish ? dismissLabel + " tray update bar" : dismissLabel + "托盘更新提示");
            }
        }
        internal void UpdateUpgrade(UpdateStatus state)
        {
            upgrade = state != null ? state.Clone() : new UpdateStatus();
            bool shouldPrompt = upgrade.Phase == UpdatePhase.NeedTrustConfirm ||
                upgrade.Phase == UpdatePhase.ReadyToApply || upgrade.Phase == UpdatePhase.Failed;
            if (shouldPrompt)
            {
                bool isNewPrompt = upgrade.Phase != lastPromptedPhase ||
                    !String.Equals(upgrade.Message, lastPromptedMessage, StringComparison.Ordinal);
                if (isNewPrompt)
                {
                    lastPromptedPhase = upgrade.Phase;
                    lastPromptedMessage = upgrade.Message ?? "";
                    if (!asking && !Browsing && Window.IsVisible && activeDrawer == Drawer.None)
                        SetDrawer(Drawer.Update);
                }
            }
            else
            {
                lastPromptedPhase = UpdatePhase.Idle;
                lastPromptedMessage = "";
            }
            if (shown != null) SyncShownInterlocks();
            else RenderMaintenance(shownAction != ActionKind.None);
            RenderTrayUpdate();
        }

        private void RenderMaintenance(bool work)
        {
            var d = shown == null ? new Snapshot() : shown.Data;
            bool engineTransition = upgrade.Phase == UpdatePhase.Applying || upgrade.Phase == UpdatePhase.RollingBack ||
                shownAction == ActionKind.ApplyUpdate || shownAction == ActionKind.RollbackUpdate;
            bool transitioning = engineTransition || IsTraySelfTransitioning;
            bool canManage = shown != null && shown.CanManageService && !work && !asking && !transitioning;
            serviceMenu.IsEnabled = canManage;
            restartService.IsEnabled = canManage;
            stopService.IsEnabled = canManage;
            if (!canManage && activeDrawer == Drawer.Service) SetDrawer(Drawer.None);

            int packCount = d.UnregisteredPacks != null ? d.UnregisteredPacks.Length : 0;
            string serviceState;
            string serviceColor = "Muted";
            if (!d.Online)
            {
                serviceState = packCount > 0
                    ? I18n.T("未运行 · " + packCount + " 个新权重",
                        "Offline · " + packCount + (packCount == 1 ? " new pack" : " new packs"))
                    : I18n.T("未运行", "Offline");
            }
            else if (shown.Mode == Mode.Handoff)
            {
                serviceState = shown.Handoff.Caption;
            }
            else if (d.Busy || d.Loading || d.Starting)
            {
                serviceState = I18n.T("忙碌中", "Busy");
            }
            else if (d.ConfigChanged)
            {
                serviceState = I18n.T("配置已改 · 需重启", "Config changed");
                serviceColor = "Caution";
            }
            else if (packCount > 0)
            {
                serviceState = I18n.T("发现 " + packCount + " 个新权重",
                    packCount + (packCount == 1 ? " new pack" : " new packs"));
                serviceColor = "Link";
            }
            else
            {
                serviceState = I18n.T("重启 / 停止", "Restart / Stop");
            }
            var serviceCaption = Part<TextBlock>("ServiceCaption");
            serviceCaption.Text = serviceState;
            serviceCaption.SetResourceReference(TextBlock.ForegroundProperty, serviceColor);
            AutomationProperties.SetName(serviceMenu,
                I18n.T("Basalt 服务管理，", "Basalt Service, ") + serviceState);

            var serviceHint = Part<TextBlock>("ServiceHint");
            var notes = new System.Collections.Generic.List<string>(2);
            if (d.Online && d.ConfigChanged)
                notes.Add(I18n.T("配置文件已在外部更新，重启服务后生效",
                    "basalt_config.json was modified externally; restart service to apply"));
            if (packCount > 0)
            {
                string firstPack = d.UnregisteredPacks[0];
                if (I18n.IsEnglish)
                {
                    notes.Add(packCount == 1
                        ? "Unregistered pack: " + firstPack + " (add in Console)"
                        : "Unregistered packs: " + firstPack + " and " + (packCount - 1) + " more (add in Console)");
                }
                else
                {
                    notes.Add(packCount == 1
                        ? "未登记权重：" + firstPack + "（可在管理页面添加）"
                        : "未登记权重：" + firstPack + " 等 " + packCount + " 项（可在管理页面添加）");
                }
            }
            serviceHint.Text = String.Join("\n", notes.ToArray());
            serviceHint.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            serviceHint.SetResourceReference(TextBlock.ForegroundProperty, d.ConfigChanged ? "Caution" : "Muted");

            bool highlightRestart = canManage && d.ConfigChanged;
            restartService.SetResourceReference(Control.BackgroundProperty, highlightRestart ? "Mint" : "Control");
            restartService.SetResourceReference(Control.ForegroundProperty, highlightRestart ? "OnMint" : "Ink");
            restartService.BorderBrush = highlightRestart ? Brushes.Transparent :
                (System.Windows.Media.Brush)Window.Resources["SoftBorder"];

            string installed = !String.IsNullOrEmpty(d.EngineVersion) ? d.EngineVersion : upgrade.InstalledVersion;
            var verText = Part<TextBlock>("EngineVersionText");
            string rightBadge;
            string rightColor = "Muted";
            switch (upgrade.Phase)
            {
                case UpdatePhase.Checking:
                    rightBadge = I18n.T("检查中…", "Checking…");
                    break;
                case UpdatePhase.Available:
                    rightBadge = I18n.IsEnglish ? "v" + upgrade.TargetVersion + " available" : "可升 v" + upgrade.TargetVersion;
                    rightColor = "Link";
                    break;
                case UpdatePhase.NeedTrustConfirm:
                    rightBadge = I18n.IsEnglish ? "Confirm v" + upgrade.TargetVersion : "待确认 v" + upgrade.TargetVersion;
                    rightColor = "Caution";
                    break;
                case UpdatePhase.Preparing:
                    rightBadge = I18n.IsEnglish ? "Downloading " + upgrade.Percent + "%" : "下载 " + upgrade.Percent + "%";
                    rightColor = "Blue";
                    break;
                case UpdatePhase.ReadyToApply:
                    rightBadge = I18n.IsEnglish ? "Apply v" + upgrade.TargetVersion : "待切换 v" + upgrade.TargetVersion;
                    rightColor = "Link";
                    break;
                case UpdatePhase.Applying:
                    rightBadge = I18n.T("升级中…", "Updating…");
                    rightColor = "Blue";
                    break;
                case UpdatePhase.ConfirmingRollback:
                    rightBadge = I18n.IsEnglish ? "Rollback v" + upgrade.RollbackVersion : "待回滚 v" + upgrade.RollbackVersion;
                    rightColor = "Caution";
                    break;
                case UpdatePhase.RollingBack:
                    rightBadge = I18n.T("回滚中…", "Rolling back…");
                    rightColor = "Blue";
                    break;
                case UpdatePhase.Succeeded:
                    rightBadge = "v" + (!String.IsNullOrEmpty(installed) ? installed : upgrade.InstalledVersion) +
                        I18n.T(" · 已就绪", " · Ready");
                    rightColor = "Link";
                    break;
                case UpdatePhase.UpToDate:
                    rightBadge = (!String.IsNullOrEmpty(installed) ? "v" + installed + " · " : "") +
                        I18n.T("已是最新", "Up to date");
                    break;
                default:
                    rightBadge = !String.IsNullOrEmpty(installed) ? "v" + installed : I18n.T("检查更新", "Check");
                    break;
            }
            verText.Text = rightBadge;
            verText.SetResourceReference(TextBlock.ForegroundProperty, rightColor);
            AutomationProperties.SetName(updateMenu,
                I18n.T("Basalt 版本更新，", "Basalt Engine Update, ") + rightBadge);

            updateMenu.IsEnabled = !asking && (!work || shownAction == ActionKind.ApplyUpdate ||
                shownAction == ActionKind.RollbackUpdate);

            string summary = upgrade.Message;
            if (String.IsNullOrEmpty(summary))
            {
                summary = !String.IsNullOrEmpty(installed)
                    ? I18n.T("当前引擎版本 v" + installed + "，可在线验签升级或导入本地归档",
                        "Installed engine v" + installed + " · check signed releases or import a local zip")
                    : I18n.T("检查官方签名发布包或从本地归档升级 Basalt",
                        "Check official Minisign releases or upgrade Basalt from a local zip");
            }
            var summaryBlock = Part<TextBlock>("UpdateSummary");
            summaryBlock.Text = summary;
            summaryBlock.SetResourceReference(TextBlock.ForegroundProperty,
                upgrade.Phase == UpdatePhase.Failed || upgrade.Phase == UpdatePhase.NeedTrustConfirm ||
                upgrade.Phase == UpdatePhase.ConfirmingRollback ? "Caution" : "Muted");

            bool showProgress = upgrade.Phase == UpdatePhase.Preparing || engineTransition;
            Part<Grid>("UpdateProgressRail").Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
            int pct = engineTransition ? 100 : Math.Max(0, Math.Min(100, upgrade.Percent));
            Part<Border>("UpdateProgressBar").Width = 298.0 * (pct / 100.0);

            string primaryText = I18n.T("检查更新", "Check Updates");
            bool primaryEnabled = !work && !asking && !transitioning;
            bool primaryAccent = false;
            switch (upgrade.Phase)
            {
                case UpdatePhase.Checking:
                    primaryText = I18n.T("检查中…", "Checking…");
                    primaryEnabled = false;
                    break;
                case UpdatePhase.Available:
                    primaryText = I18n.IsEnglish ? "Upgrade to v" + upgrade.TargetVersion : "升级至 v" + upgrade.TargetVersion;
                    primaryAccent = true;
                    break;
                case UpdatePhase.NeedTrustConfirm:
                    primaryText = I18n.T("信任并继续", "Trust & Continue");
                    primaryAccent = true;
                    break;
                case UpdatePhase.Preparing:
                    primaryText = I18n.T("准备中…", "Preparing…");
                    primaryEnabled = false;
                    break;
                case UpdatePhase.ReadyToApply:
                    primaryText = I18n.IsEnglish ? "Apply v" + upgrade.TargetVersion : "应用 v" + upgrade.TargetVersion;
                    primaryEnabled = !work && !asking && !transitioning && shown != null && shown.CanApplyUpdate;
                    primaryAccent = primaryEnabled;
                    break;
                case UpdatePhase.Applying:
                    primaryText = I18n.T("正在切换…", "Applying…");
                    primaryEnabled = false;
                    break;
                case UpdatePhase.ConfirmingRollback:
                    primaryText = I18n.T("确认回滚", "Confirm Rollback");
                    primaryEnabled = !work && !asking && !transitioning && shown != null && shown.CanApplyUpdate;
                    primaryAccent = primaryEnabled;
                    break;
                case UpdatePhase.RollingBack:
                    primaryText = I18n.T("正在回滚…", "Rolling back…");
                    primaryEnabled = false;
                    break;
            }
            updatePrimary.Content = primaryText;
            updatePrimary.IsEnabled = primaryEnabled;
            updatePrimary.SetResourceReference(Control.BackgroundProperty, primaryAccent ? "Mint" : "SoftButton");
            updatePrimary.SetResourceReference(Control.ForegroundProperty, primaryAccent ? "OnMint" : "CardInk");
            updatePrimary.BorderBrush = primaryAccent ? Brushes.Transparent :
                (System.Windows.Media.Brush)Window.Resources["SoftBorder"];
            AutomationProperties.SetName(updatePrimary, primaryText);

            bool cancellable = upgrade.Phase == UpdatePhase.Checking || upgrade.Phase == UpdatePhase.Preparing ||
                upgrade.Phase == UpdatePhase.NeedTrustConfirm || upgrade.Phase == UpdatePhase.ConfirmingRollback;
            string secondaryText = cancellable ? I18n.T("取消", "Cancel") : I18n.T("本地归档…", "Local Zip…");
            updateSecondary.Content = secondaryText;
            updateSecondary.IsEnabled = cancellable ? !transitioning : (!work && !asking && !transitioning);
            AutomationProperties.SetName(updateSecondary,
                cancellable
                    ? I18n.T("取消当前更新或回滚操作", "Cancel current update or rollback")
                    : I18n.T("从本地 zip 归档升级 Basalt", "Upgrade Basalt from a local zip archive"));

            bool canOfferRollback = !String.IsNullOrEmpty(upgrade.RollbackVersion) &&
                (upgrade.Phase == UpdatePhase.Idle || upgrade.Phase == UpdatePhase.UpToDate ||
                 upgrade.Phase == UpdatePhase.Succeeded || upgrade.Phase == UpdatePhase.Failed);
            updateRollback.Visibility = canOfferRollback ? Visibility.Visible : Visibility.Collapsed;
            if (canOfferRollback)
            {
                string rbLabel = I18n.IsEnglish ? "Rollback v" + upgrade.RollbackVersion : "回滚 v" + upgrade.RollbackVersion;
                updateRollback.Content = rbLabel;
                updateRollback.IsEnabled = !work && !asking && !transitioning && shown != null && shown.CanApplyUpdate;
                updateRollback.ToolTip = shown != null && shown.CanApplyUpdate
                    ? I18n.T("回退至上一受管备份版本 v" + upgrade.RollbackVersion,
                        "Roll back to previous managed backup v" + upgrade.RollbackVersion)
                    : I18n.T("当前任务或外部暂停处理完成后可回退版本",
                        "Available after active task or external pause finishes");
                AutomationProperties.SetName(updateRollback,
                    I18n.T("回退至备份版本 v" + upgrade.RollbackVersion,
                        "Roll back to backup version v" + upgrade.RollbackVersion));
            }
        }

        internal static string Label(Mode state)
        {
            switch (state)
            {
                case Mode.Cold: return I18n.T("待命", "Standby");
                case Mode.Ready: return I18n.T("就绪", "Ready");
                case Mode.Busy: return I18n.T("工作中", "Busy");
                case Mode.Paused: return I18n.T("已暂停", "Paused");
                case Mode.Draining: return I18n.T("释放中", "Releasing");
                case Mode.Handoff: return "ComfyUI";
                case Mode.External: return I18n.T("外部暂停", "Ext. Paused");
                case Mode.Starting: return I18n.T("启动中", "Starting");
                case Mode.Offline: return I18n.T("离线", "Offline");
                default: return I18n.T("需检查", "Check");
            }
        }

        private static string PrettyName(string alias)
        {
            if (String.IsNullOrWhiteSpace(alias)) return "Basalt";
            string s = alias.Replace('-', ' ').Trim();
            if (!s.StartsWith("qwen", StringComparison.OrdinalIgnoreCase)) return s;
            string[] parts = s.Split(new[] {' '}, StringSplitOptions.RemoveEmptyEntries);
            parts[0] = "Qwen" + parts[0].Substring(4);
            for (int i = 1; i < parts.Length; i++)
            {
                string token = parts[i];
                parts[i] = Array.Exists(token.ToCharArray(),Char.IsDigit) ? token.ToUpperInvariant() :
                    Char.ToUpperInvariant(token[0]) + token.Substring(1);
            }
            return String.Join(" ",parts);
        }

        // 长别名优先保留尾部量化规格。按实际字宽截断，避免仅末尾不同的两个模型显示成同一行。
        private string FitName(string name, double width, double size, FontWeight weight)
        {
            var label = new TextBlock { Text = name, FontSize = size, FontWeight = weight, FontFamily = Window.FontFamily };
            var limit = new Size(Double.PositiveInfinity, Double.PositiveInfinity);
            label.Measure(limit);
            if (label.DesiredSize.Width <= width) return name;
            int[] chars = StringInfo.ParseCombiningCharacters(name);
            int tail = Math.Max(name.LastIndexOf(' ') + 1, chars[Math.Max(0,chars.Length-10)]);
            if (tail == 0) return name;
            string suffix = "… " + name.Substring(tail);
            int left = 0, right = Array.BinarySearch(chars,tail);
            while (left < right)
            {
                int mid = (left + right + 1) / 2;
                label.Text = name.Substring(0,chars[mid]) + suffix;
                label.Measure(limit);
                if (label.DesiredSize.Width <= width) left = mid;
                else right = mid-1;
            }
            string prefix = name.Substring(0,chars[left]).TrimEnd(' ','·');
            int space = prefix.LastIndexOf(' ');
            if (space >= 5 && name[chars[left]] != ' ')
                prefix = prefix.Substring(0,space);
            return prefix + suffix;
        }

        private void ExpandModels(bool show)
        {
            if (show && (!modelMenu.IsEnabled || !shown.Data.Multiple || asking)) return;
            if (show) SetDrawer(Drawer.None);
            modelOptions.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            Part<StackPanel>("Home").Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            if (!show) return;
            UpdateRows(shown.Data);
            Part<ScrollViewer>("ModelScroll").ScrollToTop();
            Part<Button>("BackToHome").Focus();
        }

        private Button NewChoice(string id)
        {
            var action = new TextBlock { FontSize=11.5, Margin=new Thickness(12,0,0,0), VerticalAlignment=VerticalAlignment.Center };
            var full = PrettyName(id);
            var name = new TextBlock { Text=full, FontSize=13.5, TextTrimming=TextTrimming.CharacterEllipsis };
            // 滚动条和右侧状态都会占用空间。按最终列宽排字，避免 WPF 再次截掉量化后缀。
            name.SizeChanged += delegate { FitRowName(name,full); };
            var loaded = new TextBlock { Text=I18n.T("已加载", "Loaded"), FontSize=11, Margin=new Thickness(0,1,0,0) };
            loaded.SetResourceReference(TextBlock.ForegroundProperty,"CardMuted");
            var summary = new StackPanel { VerticalAlignment=VerticalAlignment.Center };
            summary.Children.Add(name);
            summary.Children.Add(loaded);
            var grid = new DockPanel();
            DockPanel.SetDock(action,Dock.Right);
            grid.Children.Add(action);
            grid.Children.Add(summary);
            var row = new Button { Content=grid, Height=46, Margin=new Thickness(0,3,0,3),
                Padding=new Thickness(12,0,12,0), Tag=id };
            ToolTipService.SetShowOnDisabled(row,true);
            row.Click += delegate {
                if (!Browsing || !modelMenu.IsEnabled || !shown.Data.CanChoose(id)) return;
                var intent = shown.Choose(id);
                ExpandModels(false);
                Execute(intent);
            };
            return row;
        }

        private void FitRowName(TextBlock name, string full)
        {
            if (name.ActualWidth > 4)
                name.Text = FitName(full,name.ActualWidth-3,name.FontSize,name.FontWeight);
        }

        // 保留同一目录的控件实例，让轮询不打断键盘焦点和列表滚动。
        private void UpdateRows(Snapshot d)
        {
            bool rebuild = choices.Children.Count != d.Models.Length;
            for (int i=0; !rebuild && i<d.Models.Length; i++)
                rebuild = (string)((Button)choices.Children[i]).Tag != d.Models[i].Id;
            if (rebuild)
            {
                choices.Children.Clear();
                foreach (var model in d.Models) choices.Children.Add(NewChoice(model.Id));
            }
            for (int i=0; i<d.Models.Length; i++)
            {
                var m = d.Models[i];
                var row = (Button)choices.Children[i];
                bool selected = m.Id == d.Selected, resident = m.State == "loaded";
                string state = !m.Available
                    ? (selected ? I18n.T("首选 · 不可用", "Preferred · Unavailable") : I18n.T("不可用", "Unavailable"))
                    : resident
                        ? (selected ? I18n.T("已加载 · 首选", "Loaded · Preferred") : I18n.T("已加载", "Loaded"))
                        : selected ? I18n.T("首选", "Preferred") : I18n.T("未加载", "Unloaded");
                string verb = !m.Available
                    ? I18n.T("暂时无法使用", "Currently unavailable")
                    : !resident
                        ? I18n.T("加载并设为首选", "Load & set preferred")
                        : selected
                            ? I18n.T("当前模型已是首选", "Already set as preferred")
                            : I18n.T("设为首选", "Set Preferred");
                string detailTip = !m.Available && !String.IsNullOrEmpty(m.Error)
                    ? (I18n.IsEnglish ? verb + " (" + m.Error + ")" : verb + "（" + m.Error + "）")
                    : verb;
                string sep = I18n.IsEnglish ? ", " : "，";
                string description = m.Id + sep + state + sep + verb;
                if (AutomationProperties.GetName(row) == description && Equals(row.ToolTip, m.Id + " · " + detailTip))
                    continue;
                row.IsEnabled = d.CanChoose(m.Id);
                row.Opacity = m.Available ? 1 : 0.65;
                if (resident) row.SetResourceReference(Button.BackgroundProperty,"SoftButton");
                else row.Background = Brushes.Transparent;
                row.ToolTip = m.Id + " · " + detailTip;
                AutomationProperties.SetName(row,description);
                var grid = (DockPanel)row.Content;
                var action = (TextBlock)grid.Children[0];
                var summary = (StackPanel)grid.Children[1];
                var label = (TextBlock)summary.Children[0];
                var residentSub = (TextBlock)summary.Children[1];
                residentSub.Text = I18n.T("已加载", "Loaded");
                residentSub.Visibility = resident && !selected ? Visibility.Visible : Visibility.Collapsed;
                action.Text = resident && !selected ? verb : state;
                action.SetResourceReference(TextBlock.ForegroundProperty,resident ? "Link" : selected ? "CardInk" : "Quiet");
                action.FontWeight = label.FontWeight = resident ? FontWeights.SemiBold : FontWeights.Normal;
                FitRowName(label,PrettyName(m.Id));
            }
        }

        private void DisplayModels(View v, bool work)
        {
            var d = v.Data;
            bool available = (v.Mode == Mode.Ready || v.Mode == Mode.Cold) && !work && !asking &&
                !IsEngineTransitioning && !IsTraySelfTransitioning && !d.Active && !d.Paused;
            bool single = d.Models.Length == 1 && d.CanChoose(d.Model) && available;
            modelMenu.IsEnabled = available && (d.Multiple || single);
            if (Browsing && (!modelMenu.IsEnabled || !d.Multiple)) ExpandModels(false);
            if (Browsing) UpdateRows(d);
            var arrow = Part<ShapePath>("ModelArrow");
            arrow.Visibility = d.Multiple ? Visibility.Visible : Visibility.Collapsed;
            arrow.Opacity = modelMenu.IsEnabled ? 1 : .35;
            var label = Part<TextBlock>("ModelMenuLabel");
            label.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
            label.Text = d.Loaded ? I18n.T("首选", "Prefer") : I18n.T("加载", "Load");

            string id = d.Model;
            if (d.Multiple && !d.Loaded && v.Mode == Mode.Handoff)
                id = v.Handoff.OriginalModel ?? "";
            else if (d.Multiple && !d.Loaded && !d.Loading)
            {
                var preferred = d.Find(d.Selected);
                id = preferred != null && preferred.Available ? d.Selected : "";
            }
            string name = d.Multiple && String.IsNullOrEmpty(id) ?
                (available ? I18n.T("选择本地模型", "Select Local Model") : I18n.T("本地模型", "Local Model")) : PrettyName(id);
            var model = Part<TextBlock>("Model");
            double width = primary.Visibility == Visibility.Visible ? 211 : 289;
            model.Text = FitName(name,width - (d.Multiple ? 19 : single ? 36 : 0),model.FontSize,model.FontWeight);
            string tip = String.IsNullOrEmpty(id) ? name : id;
            if (d.Multiple)
            {
                tip += " · " + (available ? I18n.T("切换模型", "Switch model")
                    : work ? I18n.T("请等待当前操作完成", "Wait for current action to finish")
                    : v.Mode == Mode.Handoff ? v.Handoff.Detail
                    : d.Paused || d.Held ? I18n.T("恢复后可切换", "Resume service to switch")
                    : I18n.T("当前任务完成后可切换", "Available after active task finishes"));
            }
            else if (single)
            {
                tip += d.Loaded
                    ? I18n.T(" · 设为 OpenCode 首选", " · Set as OpenCode preferred")
                    : I18n.T(" · 加载并设为首选", " · Load and set preferred");
            }
            if (!String.IsNullOrEmpty(d.VisionWarning))
            {
                tip += I18n.IsEnglish
                    ? " (Vision notice: " + d.VisionWarning + ")"
                    : "（视觉提示：" + d.VisionWarning + "）";
            }
            modelMenu.ToolTip = tip;
            AutomationProperties.SetName(modelMenu,tip);
        }

        internal static string Caption(View v)
        {
            switch (v.Action)
            {
                case ActionKind.Start: return I18n.T("启动 Basalt", "Start Basalt");
                case ActionKind.Pause: return I18n.T("暂停并释放显存", "Pause and free VRAM");
                case ActionKind.Resume:
                    return v.Mode == Mode.External
                        ? I18n.T("接管并恢复 Basalt", "Take over and resume Basalt")
                        : I18n.T("恢复 Basalt", "Resume Basalt");
                case ActionKind.Finish: return I18n.T("继续释放显存", "Retry freeing VRAM");
            }
            switch (v.Mode)
            {
                case Mode.External: return I18n.T("等待原程序恢复", "Waiting for external owner");
                case Mode.Handoff: return v.Handoff.Detail;
                case Mode.Draining:
                    return v.Data.Active
                        ? I18n.T("等待当前任务完成…", "Waiting for active task…")
                        : v.Data.Loaded
                            ? I18n.T("正在释放显存…", "Freeing VRAM…")
                            : I18n.T("正在核对显存…", "Verifying VRAM…");
                case Mode.Starting: return I18n.T("正在启动", "Starting");
                default: return I18n.T("控制暂不可用", "Controls temporarily unavailable");
            }
        }

        private void ShowBadge(Mode mode, string label = null)
        {
            string dotColor, pillBg, pillEdge, pillInk;
            switch (mode)
            {
                case Mode.Ready:
                    dotColor = "Meter"; pillBg = "PillReadyBg"; pillEdge = "PillReadyEdge"; pillInk = "PillReadyInk";
                    break;
                case Mode.Draining:
                case Mode.Paused:
                case Mode.External:
                    dotColor = "Amber"; pillBg = "PillWarnBg"; pillEdge = "PillWarnEdge"; pillInk = "PillWarnInk";
                    break;
                case Mode.Busy:
                case Mode.Starting:
                    dotColor = "Blue"; pillBg = "PillBlueBg"; pillEdge = "PillBlueEdge"; pillInk = "PillBlueInk";
                    break;
                case Mode.Fault:
                case Mode.Offline:
                    dotColor = "Fault"; pillBg = "PillFaultBg"; pillEdge = "PillFaultEdge"; pillInk = "PillFaultInk";
                    break;
                case Mode.Handoff:
                    dotColor = "Handoff"; pillBg = "PillHandoffBg"; pillEdge = "PillHandoffEdge"; pillInk = "PillHandoffInk";
                    break;
                default:
                    dotColor = "Quiet"; pillBg = "PillQuietBg"; pillEdge = "PillQuietEdge"; pillInk = "PillQuietInk";
                    break;
            }
            var pill = Part<Border>("StatusPill");
            pill.SetResourceReference(Border.BackgroundProperty, pillBg);
            pill.SetResourceReference(Border.BorderBrushProperty, pillEdge);
            Part<System.Windows.Shapes.Ellipse>("Dot").SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotColor);
            var statusBlock = Part<TextBlock>("Status");
            statusBlock.SetResourceReference(TextBlock.ForegroundProperty, pillInk);
            statusBlock.Text = label ?? Label(mode);
        }

        private static string GiB(double mib)
        {
            return (mib / 1024.0).ToString("0.0",CultureInfo.InvariantCulture);
        }

        private string Hint(View v)
        {
            var d = v.Data;
            if (asking && v.Risk == ResumeRisk.ExternalOwner)
            {
                return d.HasMemory
                    ? I18n.T("当前可用约 " + GiB(d.Total - d.Used) + " GiB · 请确认无外部占用",
                        "~" + GiB(d.Total - d.Used) + " GiB free · confirm external app released GPU")
                    : I18n.T("可用显存未知 · 请确认原暂停程序已不再占用显卡",
                        "Free VRAM unknown · confirm external app released GPU");
            }
            if (asking && v.Risk != ResumeRisk.LowMemory)
                return I18n.T("恢复后可能立即加载模型", "Model may load into VRAM immediately");
            if (v.Risk == ResumeRisk.LowMemory)
            {
                return I18n.IsEnglish
                    ? (asking ? "Free ~" : "Free ~") + GiB(d.Total - d.Used) +
                        " GiB · last freed ~" + GiB(v.ReleasedMiB) + " GiB"
                    : (asking ? "当前可用约 " : "可用约 ") + GiB(d.Total - d.Used) +
                        " GiB · 上次释放约 " + GiB(v.ReleasedMiB) + " GiB";
            }
            if (!d.Multiple || d.Selected == null) return v.Detail;
            var preferred = d.Find(d.Selected);
            bool valid = preferred != null && preferred.Available;
            if (v.Mode == Mode.Paused)
                return valid
                    ? I18n.T("首选模型 · 未加载", "Preferred model · unloaded")
                    : I18n.T("当前没有已加载的模型", "No model currently loaded");
            if (v.Mode == Mode.Cold)
                return valid
                    ? I18n.T("首选模型 · 按需加载", "Preferred model · loads on demand")
                    : I18n.T("选择模型后立即加载", "Select a model to load");
            if (v.Mode == Mode.Ready && d.Model != d.Selected)
            {
                if (valid)
                    return I18n.T("OpenCode 首选 ", "OpenCode preferred: ") + PrettyName(d.Selected);
                return d.Selected.Length > 0
                    ? I18n.T("OpenCode 首选不可用", "OpenCode preferred model unavailable")
                    : I18n.T("OpenCode 尚未设置首选", "No OpenCode preferred model set");
            }
            return v.Detail;
        }

        // 操作期间保留真实快照，按实际点击的动作同步按钮、角标和说明。
        private void ShowAction(View v, ActionKind action)
        {
            var d = v.Data;
            string hint = Hint(v);
            string caption = Caption(v);
            string button = "";
            switch (action)
            {
                case ActionKind.Pause:
                    button = I18n.T("暂停中", "Pausing");
                    ShowBadge(Mode.Draining,button);
                    caption = I18n.T("正在暂停…", "Pausing…");
                    hint = d.Active
                        ? I18n.T("当前任务完成后将释放显存", "VRAM will be freed after active task")
                        : I18n.T("暂停后将不再接收新请求", "New requests will be paused");
                    break;
                case ActionKind.Resume:
                    button = I18n.T("恢复中", "Resuming");
                    ShowBadge(Mode.Busy,button);
                    caption = I18n.T("正在恢复…", "Resuming…");
                    hint = I18n.T("恢复后可接收新请求", "Resuming request handling");
                    break;
                case ActionKind.Finish:
                    button = I18n.T("释放中", "Freeing");
                    ShowBadge(Mode.Draining);
                    caption = I18n.T("正在释放显存…", "Freeing VRAM…");
                    hint = I18n.T("正在重试卸载模型", "Retrying model unload");
                    break;
                case ActionKind.Start:
                    button = I18n.T("启动中", "Starting");
                    ShowBadge(Mode.Starting);
                    caption = hint = I18n.T("正在启动…", "Starting…");
                    break;
                case ActionKind.Stop:
                    button = I18n.T("停止中", "Stopping");
                    ShowBadge(Mode.Draining, button);
                    caption = I18n.T("正在停止服务…", "Stopping service…");
                    hint = I18n.T("正在释放显存并退出本地服务", "Freeing VRAM and stopping local service");
                    break;
                case ActionKind.Restart:
                    button = I18n.T("重启中", "Restarting");
                    ShowBadge(Mode.Starting, button);
                    caption = I18n.T("正在重启服务…", "Restarting service…");
                    hint = I18n.T("正在重启服务并重新读取配置", "Restarting service and reloading config");
                    break;
                case ActionKind.ApplyUpdate:
                    button = I18n.T("升级中", "Updating");
                    ShowBadge(Mode.Starting, button);
                    caption = I18n.T("正在升级 Basalt…", "Upgrading Basalt…");
                    hint = String.IsNullOrEmpty(shownTarget)
                        ? I18n.T("正在备份并切换新版引擎", "Backing up and switching engine")
                        : I18n.T("正在备份并升级至 v" + shownTarget, "Backing up and upgrading to v" + shownTarget);
                    break;
                case ActionKind.RollbackUpdate:
                    button = I18n.T("回滚中", "Restoring");
                    ShowBadge(Mode.Starting, button);
                    caption = I18n.T("正在回滚 Basalt…", "Rolling back Basalt…");
                    hint = String.IsNullOrEmpty(shownTarget)
                        ? I18n.T("正在还原上一备份版本", "Restoring previous backup version")
                        : I18n.T("正在回退至备份版本 v" + shownTarget, "Rolling back to backup v" + shownTarget);
                    break;
                case ActionKind.SelectModel:
                    button = I18n.T("切换中", "Switching");
                    ShowBadge(Mode.Busy,button);
                    caption = I18n.T("正在切换模型…", "Switching model…");
                    hint = String.IsNullOrEmpty(shownTarget) ? caption :
                        d.Loaded && d.Model == shownTarget
                            ? I18n.T("正在更新 OpenCode 首选", "Updating OpenCode preferred model")
                            : I18n.T("正在加载 ", "Loading ") + PrettyName(shownTarget);
                    break;
                default:
                    ShowBadge(v.Mode, v.Mode == Mode.Draining && d.Active ? I18n.T("暂停中", "Pausing") :
                        v.Mode == Mode.Busy ? (d.Loading ? I18n.T("加载中", "Loading") : I18n.T("推理中", "Generating")) :
                        v.Mode == Mode.Handoff ? v.Handoff.Badge : null);
                    switch (v.Action)
                    {
                        case ActionKind.Start: button = I18n.T("启动", "Start"); break;
                        case ActionKind.Pause: button = I18n.T("暂停", "Pause"); break;
                        case ActionKind.Resume: button = I18n.T("恢复", "Resume"); break;
                        case ActionKind.Finish: button = I18n.T("重试释放", "Retry"); break;
                        default:
                            if (v.Mode == Mode.Draining)
                                button = d.Active ? I18n.T("等待中", "Waiting")
                                    : d.Loaded ? I18n.T("释放中", "Freeing") : I18n.T("核对中", "Checking");
                            break;
                    }
                    break;
            }
            bool busyTransition = upgrade.Phase == UpdatePhase.Applying || upgrade.Phase == UpdatePhase.RollingBack ||
                IsTraySelfTransitioning;
            bool enabled = action == ActionKind.None && v.Action != ActionKind.None && !asking && !busyTransition;
            bool accent = enabled && (v.Action == ActionKind.Resume || v.Action == ActionKind.Start);
            primary.IsEnabled = enabled;
            primary.Visibility = asking || button.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            primary.SetResourceReference(Control.BackgroundProperty,accent ? "Mint" : "SoftButton");
            primary.SetResourceReference(Control.ForegroundProperty,accent ? "OnMint" : "CardInk");
            if (accent) primary.BorderBrush = Brushes.Transparent;
            else primary.SetResourceReference(Control.BorderBrushProperty,"SoftBorder");
            primary.ToolTip = caption;
            AutomationProperties.SetName(primary,caption);
            Part<TextBlock>("PrimaryText").Text = button;
            var icon = Part<ShapePath>("ActionIcon");
            icon.Visibility = enabled && v.Action != ActionKind.Finish ? Visibility.Visible : Visibility.Collapsed;
            icon.Data = Geometry.Parse(v.Action == ActionKind.Pause ?
                "M0,0 H4 V14 H0 Z M8,0 H12 V14 H8 Z" : "M1,0 L12,7 L1,14 Z");
            SetDetail(hint);
            Part<Grid>("ModelControlRow").Visibility = asking ? Visibility.Collapsed : Visibility.Visible;
            Part<Grid>("Question").Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
            if (asking)
            {
                string reason = v.Risk == ResumeRisk.ExternalOwner ? I18n.T("接管外部暂停", "External pause") :
                    v.Risk == ResumeRisk.LowMemory ? I18n.T("显存可能不足", "Low free VRAM") :
                    v.Risk == ResumeRisk.UnknownMemory ? I18n.T("可用显存未知", "VRAM unknown") :
                    I18n.T("缺少释放记录", "No release log");
                var qBlock = Part<TextBlock>("QuestionText");
                qBlock.Text = reason;
                qBlock.ToolTip = reason + " · " + hint;
                string shortSub;
                if (v.Risk == ResumeRisk.LowMemory && d.HasMemory)
                {
                    shortSub = I18n.IsEnglish
                        ? "~" + GiB(d.Total - d.Used) + " free / ~" + GiB(v.ReleasedMiB) + " GiB"
                        : "可用 " + GiB(d.Total - d.Used) + " / 需 " + GiB(v.ReleasedMiB) + " GiB";
                }
                else if (v.Risk == ResumeRisk.ExternalOwner)
                {
                    shortSub = d.HasMemory
                        ? I18n.T("可用 " + GiB(d.Total - d.Used) + " GiB · 确认无占用",
                            "~" + GiB(d.Total - d.Used) + " GiB free · idle?")
                        : I18n.T("请确认外部已释放显卡", "Ensure GPU is idle");
                }
                else
                {
                    shortSub = I18n.T("恢复后可能立即加载模型", "May load into VRAM");
                }
                var qSub = Part<TextBlock>("QuestionSubHint");
                qSub.Text = shortSub;
                qSub.ToolTip = hint;
                string helpSep = I18n.IsEnglish ? ", " : "，";
                AutomationProperties.SetHelpText(cancel, reason + helpSep + hint);
                AutomationProperties.SetHelpText(confirm, reason + helpSep + hint);
            }
        }

        private void SetDetail(string hint, bool warning = false)
        {
            var detail = Part<TextBlock>("Hint");
            detail.Text = FitName(hint,primary.Visibility == Visibility.Visible ? 213 : 295,detail.FontSize,detail.FontWeight);
            detail.SetResourceReference(TextBlock.ForegroundProperty,warning ? "Caution" : "CardMuted");
            detail.ToolTip = hint;
            AutomationProperties.SetName(detail,hint);
        }

        internal void ShowSelectionFailure(View intent)
        {
            var d = shown.Data;
            if (shownAction != ActionKind.None || (d.Online && d.Instance != intent.Data.Instance)) return;
            bool preferenceOnly = intent.Data.Loaded && intent.Data.Model == intent.Target;
            if (d.Selected == intent.Target && (preferenceOnly || (d.Loaded && d.Model == intent.Target))) return;
            // 状态点仍显示实际工作状态。选择被抢先到达的请求打断时，立即说明结果，不等推理结束。
            if (shown.Mode == Mode.Busy || shown.Mode == Mode.Handoff)
            {
                if (I18n.IsEnglish)
                {
                    string result = preferenceOnly ? "Preference not updated" : "Switch interrupted";
                    string retry = shown.Mode == Mode.Handoff ? "handoff" : d.Loading ? "model load" : "generation";
                    SetDetail(result + "; retry after " + retry, true);
                }
                else
                {
                    string result = preferenceOnly ? "未设为首选" : "切换未完成";
                    string retry = shown.Mode == Mode.Handoff ? "交接完成" : d.Loading ? "加载完成" : "推理结束";
                    SetDetail(result + "，请在" + retry + "后重试", true);
                }
                return;
            }
            if (shown.Mode != Mode.Ready && shown.Mode != Mode.Cold && shown.Mode != Mode.Fault) return;
            // 重新读到首选且与点击前一致时，才向用户承诺首选已保留。
            bool retained = !String.IsNullOrEmpty(d.Selected) && d.Selected == intent.Data.Selected && d.Selected != intent.Target;
            if (I18n.IsEnglish)
            {
                string op = preferenceOnly ? "Preference" : "Model switch";
                SetDetail(op + (retained ? " failed; kept previous preferred" : " unconfirmed; check model status"), true);
            }
            else
            {
                string operation = preferenceOnly ? "设置" : "切换";
                SetDetail(operation + (retained ? "未成功，已保留原首选" : "未确认，请检查模型状态"), true);
            }
        }

        internal void Display(View v, ActionKind action = ActionKind.None, string target = null)
        {
            bool work = action != ActionKind.None;
            bool busyApplying = IsEngineTransitioning || IsTraySelfTransitioning;
            if (asking && (work || busyApplying || !v.SamePause(shown) || v.Risk != shown.Risk)) asking = false;
            if (Browsing && (work || busyApplying || v.Data.Instance != shown.Data.Instance)) ExpandModels(false);
            if ((work || busyApplying) && (activeDrawer == Drawer.Idle || activeDrawer == Drawer.Service)) SetDrawer(Drawer.None);
            shown = v;
            shownAction = action;
            shownTarget = target;
            var d = v.Data;
            ShowAction(v,action);
            DisplayModels(v,work);
            RenderMaintenance(work);
            const double DualBarFallbackWidth = 134.0;
            Part<TextBlock>("Used").Text = d.HasMemory ? GiB(d.Used) : "—";
            Part<TextBlock>("Capacity").Text = d.HasMemory ? "/ " + GiB(d.Total) + " GiB" : "";
            double vramRatio = d.HasMemory && d.Total > 0 ? Math.Max(0.0, Math.Min(1.0, d.Used / d.Total)) : 0.0;
            double vramRailWidth = Part<Grid>("Bar").ActualWidth > 0 ? Part<Grid>("Bar").ActualWidth : DualBarFallbackWidth;
            Part<Border>("Meter").Width = vramRailWidth * vramRatio;
            Part<TextBlock>("Temp").Text = Math.Round(d.Temperature) + " °C";
            Part<StackPanel>("Heat").Visibility = d.Temperature > 0 ? Visibility.Visible : Visibility.Collapsed;

            Part<TextBlock>("RamUsed").Text = d.HasRam ? d.RamUsedGiB.ToString("0.0", CultureInfo.InvariantCulture) : "—";
            Part<TextBlock>("RamCapacity").Text = d.HasRam
                ? "/ " + d.RamTotalGiB.ToString("0.0", CultureInfo.InvariantCulture) + " GiB" : "";
            double ramRatio = d.HasRam && d.RamTotalGiB > 0 ? Math.Max(0.0, Math.Min(1.0, d.RamUsedGiB / d.RamTotalGiB)) : 0.0;
            double ramRailWidth = Part<Grid>("RamBar").ActualWidth > 0 ? Part<Grid>("RamBar").ActualWidth : DualBarFallbackWidth;
            Part<Border>("RamMeter").Width = ramRailWidth * ramRatio;
            var ramPercent = Part<TextBlock>("RamPercent");
            if (d.HasRam && d.RamTotalGiB > 0)
            {
                ramPercent.Text = Math.Round(ramRatio * 100.0).ToString("0", CultureInfo.InvariantCulture) + "%";
                ramPercent.Visibility = Visibility.Visible;
            }
            else
            {
                ramPercent.Text = "";
                ramPercent.Visibility = Visibility.Collapsed;
            }
            bool keepPaused = IsKeepPausedQuitActive;
            string quitLabel = keepPaused
                ? I18n.T("保持暂停并退出托盘", "Keep Paused & Quit")
                : I18n.T("退出托盘", "Quit Tray");
            Part<TextBlock>("QuitText").Text = quitLabel;
            AutomationProperties.SetName(quit,quitLabel);
            Note("");
            open.IsEnabled = !work && !busyApplying && d.Online;
            langBtn.IsEnabled = !busyApplying;
            startup.IsEnabled = interval.IsEnabled = times.IsEnabled = !work && !asking && !busyApplying;
            quit.IsEnabled = !work && !busyApplying && (v.Mode != Mode.Draining || v.Action == ActionKind.Finish);
            RenderTrayUpdate();
        }

        internal void Note(string text)
        {
            Part<TextBlock>("Notice").Text = text;
            notice.Visibility = String.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint options);

        // 小屏或高缩放下保留完整菜单，避免展开时长选项后挡住最下面的退出入口。
        internal void Fit(double width, double height)
        {
            Border surface = Part<Border>("Surface");
            if (surface.ActualHeight <= 0 || surface.ActualWidth <= 0) return;
            double ratio = Math.Min((width - 28) / surface.ActualWidth, (height - 28) / surface.ActualHeight);
            double target = Math.Max(0.1, Math.Min(1,ratio));
            if (Math.Abs(scale-target)<0.002) return;
            scale=target;
            surface.LayoutTransform=target==1 ? Transform.Identity : new ScaleTransform(target,target);
            Window.UpdateLayout();
        }

        private void Place()
        {
            if (monitor == null || placing) return;
            placing = true;
            try
            {
                var a = monitor.WorkingArea;
                var src = PresentationSource.FromVisual(Window);
                if (src == null || src.CompositionTarget == null) return;
                var m = src.CompositionTarget.TransformToDevice;
                Fit(a.Width/m.M11,a.Height/m.M22);
                int w = (int)Math.Ceiling(Window.ActualWidth * m.M11);
                int h = (int)Math.Ceiling(Window.ActualHeight * m.M22);
                int x = Math.Max(a.Left, Math.Min(a.Right - w,anchor.X-w/2));
                int y = anchor.Y > a.Top + a.Height/2 ? a.Bottom - h : a.Top;
                if (anchor.X < a.Left || anchor.X >= a.Right)
                    y = Math.Max(a.Top, Math.Min(a.Bottom-h,anchor.Y-h/2));
                SetWindowPos(new WindowInteropHelper(Window).Handle,IntPtr.Zero,x,Math.Max(a.Top,y),0,0,0x0015);
            }
            finally { placing = false; }
        }

        internal void Show(System.Drawing.Point point)
        {
            anchor = point;
            monitor = Forms.Screen.FromPoint(point);
            if (dark != UseDark()) Theme(!dark);
            Window.Opacity = 0;
            Window.Show();
            Window.UpdateLayout();
            Place();
            Window.Opacity = 1;
            Window.Activate();
            Window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(Place));
        }

        internal void Hide()
        {
            if (!Window.IsVisible) return;
            if (activeDrawer == Drawer.Idle || activeDrawer == Drawer.Service) SetDrawer(Drawer.None);
            ExpandModels(false);
            if (asking) CancelResume();
            Window.Hide();
            if (Closed != null) Closed();
        }
    }
}
