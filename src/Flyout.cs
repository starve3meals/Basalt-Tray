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
        private readonly Button primary, open, interval, startup, quit, modelMenu;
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
        internal event Action Panel, Exit, ToggleLogin;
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
                    Content = choice == 0 ? "从不" : choice + " 分",
                    Tag = choice, MinHeight = 31, Margin = new Thickness(1), Padding = new Thickness(0,4,0,4),
                    HorizontalContentAlignment = HorizontalAlignment.Center, FontSize = 12
                };
                AutomationProperties.SetName(b, choice == 0 ? "从不自动卸载" : "空闲 " + choice + " 分钟后卸载");
                b.Click += delegate { SetTimer(selected); SetDrawer(Drawer.None); interval.Focus(); };
                times.Children.Add(b);
            }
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
            Theme(UseDark());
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
                    Title = "选择 Basalt Windows x64 发行归档 (.zip)",
                    Filter = "Basalt 发行归档 (*.zip)|*.zip",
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
            SetColor("QuestionBg", "#1A252F", "#E8EFF4");
            SetColor("Focus", "#95D9FF", "#086CA8");
            SetColor("Blue", "#80B3FA", "#3171AE");
            SetColor("CardInk", "#F1F7FA", "#152D36");
            SetColor("CardMuted", "#B1C4CF", "#455F69");
            SetColor("SoftButton", "#264249", "#E0EFEC");
            SetColor("SoftBorder", "#47616D", "#C2D3D5");
            SetColor("CardEdge", "#344651", "#DFE5EB");
            SetColor("Rail", "#3D515D", "#D8E1E6");
            SetColor("Link", "#70D6C1", "#096B5C");
            SetColor("Fault", "#FF959D", "#B43440");
            SetColor("Handoff", "#C1A4F6", "#7653AA");
            SetColor("Inset", "#151A21", "#EDF2F6");
            SetColor("NoticeColor", "#40311D", "#FFF3DC");
            SetColor("NoticeText", "#FFDC96", "#804604");
            var bg = new LinearGradientBrush { StartPoint = new Point(0,0), EndPoint = new Point(1,1) };
            bg.GradientStops.Add(new GradientStop(Brush(dark ? "#222D39" : "#F6F8FB").Color,0));
            bg.GradientStops.Add(new GradientStop(Brush(dark ? "#21313B" : "#F2F5F8").Color,.72));
            bg.GradientStops.Add(new GradientStop(Brush(dark ? "#20363F" : "#EFF3F7").Color,1));
            Part<Border>("Card").Background = bg;
            UpdateOptions(minutes,autorun);
            if (shown != null) Display(shown,shownAction,shownTarget);
        }

        internal void AskResume()
        {
            if (shown == null || shown.Risk == ResumeRisk.None || shownAction != ActionKind.None || Browsing) return;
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
            string caption = minutes == 0 ? "从不" : minutes + " 分钟";
            Part<TextBlock>("Interval").Text = caption;
            AutomationProperties.SetName(interval, "空闲自动卸载，" + caption);
            AutomationProperties.SetName(startup, "登录时自动启动，" + (autorun ? "已开启" : "已关闭"));
            Part<Border>("Track").Background = autorun ? (System.Windows.Media.Brush)Window.Resources["Switch"] :
                Brush(dark ? "#536273" : "#A1ADBA");
            Part<System.Windows.Shapes.Ellipse>("Knob").HorizontalAlignment =
                autorun ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            foreach (Button b in times.Children)
            {
                bool selected = minutes == (int)b.Tag;
                b.Background = selected ? (System.Windows.Media.Brush)Window.Resources["Mint"] : Brushes.Transparent;
                b.Foreground = (System.Windows.Media.Brush)Window.Resources[selected ? "OnMint" : "Ink"];
                b.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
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

        /// <summary>刷新页脚微胶囊版本号标签及原位紧凑托盘自更新条。</summary>
        internal void UpdateTraySelf(TrayUpdateStatus state)
        {
            trayUpgrade = state != null ? state.Clone() : new TrayUpdateStatus();
            if (shown != null)
            {
                bool work = shownAction != ActionKind.None;
                ShowAction(shown, shownAction);
                DisplayModels(shown, work);
                RenderMaintenance(work);
                bool busyApplying = upgrade.Phase == UpdatePhase.Applying || upgrade.Phase == UpdatePhase.RollingBack ||
                    IsTraySelfTransitioning;
                open.IsEnabled = !work && !busyApplying && shown.Data.Online;
                startup.IsEnabled = interval.IsEnabled = times.IsEnabled = !work && !asking && !busyApplying;
                quit.IsEnabled = !work && !busyApplying &&
                    (shown.Mode != Mode.Draining || shown.Action == ActionKind.Finish);
            }
            RenderTrayUpdate();
        }

        private void RenderTrayUpdate()
        {
            string curVer = !String.IsNullOrEmpty(trayUpgrade.CurrentVersion)
                ? trayUpgrade.CurrentVersion : TraySelfUpdater.CurrentAssemblyDisplayVersion();
            Part<TextBlock>("FooterVersion").Text = "Basalt Tray · v" + curVer;

            var badge = Part<TextBlock>("TrayUpdateBadge");
            string badgeText = "";
            string badgeColor = "Link";
            bool showBar = false;
            bool actionVisible = false;
            string actionLabel = "立即更新";
            bool dismissEnabled = true;
            string dismissLabel = "收起";

            switch (trayUpgrade.Phase)
            {
                case TrayUpdatePhase.Checking:
                    badgeText = "· 检查中…";
                    badgeColor = "Muted";
                    break;
                case TrayUpdatePhase.UpToDate:
                    badgeText = "· 已是最新";
                    badgeColor = "Link";
                    break;
                case TrayUpdatePhase.Available:
                    badgeText = "· 可升 v" + trayUpgrade.TargetVersion;
                    badgeColor = "Link";
                    showBar = true;
                    actionVisible = true;
                    actionLabel = "立即更新";
                    dismissLabel = "稍后";
                    break;
                case TrayUpdatePhase.Downloading:
                    badgeText = "· 下载 " + trayUpgrade.Percent + "%";
                    badgeColor = "Blue";
                    showBar = true;
                    actionVisible = false;
                    dismissLabel = "取消";
                    break;
                case TrayUpdatePhase.Applying:
                    badgeText = "· 重启中…";
                    badgeColor = "Blue";
                    showBar = true;
                    actionVisible = false;
                    dismissEnabled = false;
                    dismissLabel = "请稍候";
                    break;
                case TrayUpdatePhase.Failed:
                    badgeText = "· 检查未完成";
                    badgeColor = "Caution";
                    showBar = !String.IsNullOrEmpty(trayUpgrade.Message);
                    actionVisible = true;
                    actionLabel = "重试";
                    dismissLabel = "收起";
                    break;
            }

            badge.Text = badgeText;
            badge.Visibility = badgeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            badge.SetResourceReference(TextBlock.ForegroundProperty, badgeColor);

            bool engineTransition = upgrade.Phase == UpdatePhase.Applying || upgrade.Phase == UpdatePhase.RollingBack ||
                shownAction != ActionKind.None;
            trayUpdateBtn.IsEnabled = !engineTransition && trayUpgrade.Phase != TrayUpdatePhase.Checking &&
                trayUpgrade.Phase != TrayUpdatePhase.Downloading && trayUpgrade.Phase != TrayUpdatePhase.Applying;
            string btnA11y = "Basalt Tray v" + curVer + (badgeText.Length > 0 ? " " + badgeText : "，点击检查托盘更新");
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
                trayUpdateAction.IsEnabled = actionVisible && !engineTransition;
                AutomationProperties.SetName(trayUpdateAction, actionLabel + "托盘");
                trayUpdateDismiss.Content = dismissLabel;
                trayUpdateDismiss.IsEnabled = dismissEnabled;
                AutomationProperties.SetName(trayUpdateDismiss, dismissLabel + "托盘更新提示");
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
            RenderMaintenance(shownAction != ActionKind.None);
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
                serviceState = packCount > 0 ? "未运行 · " + packCount + " 个新权重" : "未运行";
            }
            else if (shown.Mode == Mode.Handoff)
            {
                serviceState = "显卡交接中";
            }
            else if (d.Busy || d.Loading || d.Starting)
            {
                serviceState = "忙碌中";
            }
            else if (d.ConfigChanged)
            {
                serviceState = "配置已改 · 需重启";
                serviceColor = "Caution";
            }
            else if (packCount > 0)
            {
                serviceState = "发现 " + packCount + " 个新权重";
                serviceColor = "Link";
            }
            else
            {
                serviceState = "重启 / 停止";
            }
            var serviceCaption = Part<TextBlock>("ServiceCaption");
            serviceCaption.Text = serviceState;
            serviceCaption.SetResourceReference(TextBlock.ForegroundProperty, serviceColor);
            AutomationProperties.SetName(serviceMenu, "Basalt 服务管理，" + serviceState);

            var serviceHint = Part<TextBlock>("ServiceHint");
            var notes = new System.Collections.Generic.List<string>(2);
            if (d.Online && d.ConfigChanged)
                notes.Add("配置文件已在外部更新，重启服务后生效");
            if (packCount > 0)
            {
                string firstPack = d.UnregisteredPacks[0];
                notes.Add(packCount == 1
                    ? "未登记权重：" + firstPack + "（可在管理页面添加）"
                    : "未登记权重：" + firstPack + " 等 " + packCount + " 项（可在管理页面添加）");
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
                    rightBadge = "检查中…";
                    break;
                case UpdatePhase.Available:
                    rightBadge = "可升 v" + upgrade.TargetVersion;
                    rightColor = "Link";
                    break;
                case UpdatePhase.NeedTrustConfirm:
                    rightBadge = "待确认 v" + upgrade.TargetVersion;
                    rightColor = "Caution";
                    break;
                case UpdatePhase.Preparing:
                    rightBadge = "下载 " + upgrade.Percent + "%";
                    rightColor = "Blue";
                    break;
                case UpdatePhase.ReadyToApply:
                    rightBadge = "待切换 v" + upgrade.TargetVersion;
                    rightColor = "Link";
                    break;
                case UpdatePhase.Applying:
                    rightBadge = "升级中…";
                    rightColor = "Blue";
                    break;
                case UpdatePhase.ConfirmingRollback:
                    rightBadge = "待回滚 v" + upgrade.RollbackVersion;
                    rightColor = "Caution";
                    break;
                case UpdatePhase.RollingBack:
                    rightBadge = "回滚中…";
                    rightColor = "Blue";
                    break;
                case UpdatePhase.Succeeded:
                    rightBadge = "v" + (!String.IsNullOrEmpty(installed) ? installed : upgrade.InstalledVersion) + " · 已就绪";
                    rightColor = "Link";
                    break;
                case UpdatePhase.UpToDate:
                    rightBadge = (!String.IsNullOrEmpty(installed) ? "v" + installed + " · " : "") + "已是最新";
                    break;
                default:
                    rightBadge = !String.IsNullOrEmpty(installed) ? "v" + installed : "检查更新";
                    break;
            }
            verText.Text = rightBadge;
            verText.SetResourceReference(TextBlock.ForegroundProperty, rightColor);
            AutomationProperties.SetName(updateMenu, "Basalt 版本更新，" + rightBadge);

            updateMenu.IsEnabled = !asking && (!work || shownAction == ActionKind.ApplyUpdate ||
                shownAction == ActionKind.RollbackUpdate);

            string summary = upgrade.Message;
            if (String.IsNullOrEmpty(summary))
            {
                summary = !String.IsNullOrEmpty(installed)
                    ? "当前引擎版本 v" + installed + "，可在线验签升级或导入本地归档"
                    : "检查官方签名发布包或从本地归档升级 Basalt";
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

            string primaryText = "检查更新";
            bool primaryEnabled = !work && !asking && !transitioning;
            bool primaryAccent = false;
            switch (upgrade.Phase)
            {
                case UpdatePhase.Checking:
                    primaryText = "检查中…";
                    primaryEnabled = false;
                    break;
                case UpdatePhase.Available:
                    primaryText = "升级至 v" + upgrade.TargetVersion;
                    primaryAccent = true;
                    break;
                case UpdatePhase.NeedTrustConfirm:
                    primaryText = "信任并继续";
                    primaryAccent = true;
                    break;
                case UpdatePhase.Preparing:
                    primaryText = "准备中…";
                    primaryEnabled = false;
                    break;
                case UpdatePhase.ReadyToApply:
                    primaryText = "应用 v" + upgrade.TargetVersion;
                    primaryEnabled = !work && !asking && !transitioning && shown != null && shown.CanApplyUpdate;
                    primaryAccent = primaryEnabled;
                    break;
                case UpdatePhase.Applying:
                    primaryText = "正在切换…";
                    primaryEnabled = false;
                    break;
                case UpdatePhase.ConfirmingRollback:
                    primaryText = "确认回滚";
                    primaryEnabled = !work && !asking && !transitioning && shown != null && shown.CanApplyUpdate;
                    primaryAccent = primaryEnabled;
                    break;
                case UpdatePhase.RollingBack:
                    primaryText = "正在回滚…";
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
            string secondaryText = cancellable ? "取消" : "本地归档…";
            updateSecondary.Content = secondaryText;
            updateSecondary.IsEnabled = cancellable ? !transitioning : (!work && !asking && !transitioning);
            AutomationProperties.SetName(updateSecondary, cancellable ? "取消当前更新或回滚操作" : "从本地 zip 归档升级 Basalt");

            bool canOfferRollback = !String.IsNullOrEmpty(upgrade.RollbackVersion) &&
                (upgrade.Phase == UpdatePhase.Idle || upgrade.Phase == UpdatePhase.UpToDate ||
                 upgrade.Phase == UpdatePhase.Succeeded || upgrade.Phase == UpdatePhase.Failed);
            updateRollback.Visibility = canOfferRollback ? Visibility.Visible : Visibility.Collapsed;
            if (canOfferRollback)
            {
                string rbLabel = "回滚 v" + upgrade.RollbackVersion;
                updateRollback.Content = rbLabel;
                updateRollback.IsEnabled = !work && !asking && !transitioning && shown != null && shown.CanApplyUpdate;
                updateRollback.ToolTip = shown != null && shown.CanApplyUpdate
                    ? "回退至上一受管备份版本 v" + upgrade.RollbackVersion
                    : "当前任务或外部暂停处理完成后可回退版本";
                AutomationProperties.SetName(updateRollback, "回退至备份版本 v" + upgrade.RollbackVersion);
            }
        }

        internal static string Label(Mode state)
        {
            switch (state)
            {
                case Mode.Cold: return "待命";
                case Mode.Ready: return "就绪";
                case Mode.Busy: return "工作中";
                case Mode.Paused: return "已暂停";
                case Mode.Draining: return "释放中";
                case Mode.Handoff: return "ComfyUI";
                case Mode.External: return "外部暂停";
                case Mode.Starting: return "启动中";
                case Mode.Offline: return "离线";
                default: return "需检查";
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
            var loaded = new TextBlock { Text="已加载", FontSize=11, Margin=new Thickness(0,1,0,0) };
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
                string state = !m.Available ? (selected ? "首选 · 不可用" : "不可用") :
                    resident ? (selected ? "已加载 · 首选" : "已加载") : selected ? "首选" : "未加载";
                string verb = !m.Available ? "暂时无法使用" : !resident ? "加载并设为首选" :
                    selected ? "当前模型已是首选" : "设为首选";
                string detailTip = !m.Available && !String.IsNullOrEmpty(m.Error)
                    ? verb + "（" + m.Error + "）" : verb;
                string description = m.Id + "，" + state + "，" + verb;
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
                summary.Children[1].Visibility = resident && !selected ? Visibility.Visible : Visibility.Collapsed;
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
                !IsTraySelfTransitioning && !d.Active && !d.Paused;
            bool single = d.Models.Length == 1 && d.CanChoose(d.Model) && available;
            modelMenu.IsEnabled = available && (d.Multiple || single);
            if (Browsing && (!modelMenu.IsEnabled || !d.Multiple)) ExpandModels(false);
            if (Browsing) UpdateRows(d);
            var arrow = Part<ShapePath>("ModelArrow");
            arrow.Visibility = d.Multiple ? Visibility.Visible : Visibility.Collapsed;
            arrow.Opacity = modelMenu.IsEnabled ? 1 : .35;
            var label = Part<TextBlock>("ModelMenuLabel");
            label.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
            label.Text = d.Loaded ? "首选" : "加载";

            string id = d.Model;
            if (d.Multiple && !d.Loaded && !d.Loading)
            {
                var preferred = d.Find(d.Selected);
                id = preferred != null && preferred.Available ? d.Selected : "";
            }
            string name = d.Multiple && String.IsNullOrEmpty(id) ?
                (available ? "选择本地模型" : "本地模型") : PrettyName(id);
            var model = Part<TextBlock>("Model");
            double width = primary.Visibility == Visibility.Visible ? 211 : 289;
            model.Text = FitName(name,width - (d.Multiple ? 19 : single ? 36 : 0),model.FontSize,model.FontWeight);
            string tip = String.IsNullOrEmpty(id) ? name : id;
            if (d.Multiple)
                tip += " · " + (available ? "切换模型" : work ? "请等待当前操作完成" :
                    v.Mode == Mode.Handoff ? "显卡交接中" : d.Paused || d.Held ? "恢复后可切换" : "当前任务完成后可切换");
            else if (single) tip += d.Loaded ? " · 设为 OpenCode 首选" : " · 加载并设为首选";
            if (!String.IsNullOrEmpty(d.VisionWarning))
                tip += "（视觉提示：" + d.VisionWarning + "）";
            modelMenu.ToolTip = tip;
            AutomationProperties.SetName(modelMenu,tip);
        }

        internal static string Caption(View v)
        {
            switch (v.Action)
            {
                case ActionKind.Start: return "启动 Basalt";
                case ActionKind.Pause: return "暂停并释放显存";
                case ActionKind.Resume: return v.Mode == Mode.External ? "接管并恢复 Basalt" : "恢复 Basalt";
                case ActionKind.Finish: return "继续释放显存";
            }
            switch (v.Mode)
            {
                case Mode.External: return "等待原程序恢复";
                case Mode.Handoff: return "由 ComfyUI 管理";
                case Mode.Draining: return v.Data.Active ? "等待当前任务完成…" :
                    v.Data.Loaded ? "正在释放显存…" : "正在核对显存…";
                case Mode.Starting: return "正在启动";
                default: return "控制暂不可用";
            }
        }

        private void ShowBadge(Mode mode, string label = null)
        {
            string color;
            switch (mode)
            {
                case Mode.Ready: color = "Meter"; break;
                case Mode.Draining: case Mode.Paused: case Mode.External: color = "Amber"; break;
                case Mode.Busy: case Mode.Starting: color = "Blue"; break;
                case Mode.Fault: case Mode.Offline: color = "Fault"; break;
                case Mode.Handoff: color = "Handoff"; break;
                default: color = "Quiet"; break;
            }
            Part<System.Windows.Shapes.Ellipse>("Dot").SetResourceReference(System.Windows.Shapes.Shape.FillProperty,color);
            Part<TextBlock>("Status").Text = label ?? Label(mode);
        }

        private static string GiB(double mib)
        {
            return (mib / 1024.0).ToString("0.0",CultureInfo.InvariantCulture);
        }

        private string Hint(View v)
        {
            var d = v.Data;
            if (asking && v.Risk == ResumeRisk.ExternalOwner)
                return d.HasMemory
                    ? "当前可用约 " + GiB(d.Total - d.Used) + " GiB · 请确认无外部占用"
                    : "可用显存未知 · 请确认原暂停程序已不再占用显卡";
            if (asking && v.Risk != ResumeRisk.LowMemory) return "恢复后可能立即加载模型";
            if (v.Risk == ResumeRisk.LowMemory)
                return (asking ? "当前可用约 " : "可用约 ") + GiB(d.Total - d.Used) +
                    " GiB · 上次释放约 " + GiB(v.ReleasedMiB) + " GiB";
            if (!d.Multiple || d.Selected == null) return v.Detail;
            var preferred = d.Find(d.Selected);
            bool valid = preferred != null && preferred.Available;
            if (v.Mode == Mode.Paused)
                return valid ? "首选模型 · 未加载" : "当前没有已加载的模型";
            if (v.Mode == Mode.Cold)
                return valid ? "首选模型 · 按需加载" : "选择模型后立即加载";
            if (v.Mode == Mode.Ready && d.Model != d.Selected)
            {
                if (valid) return "OpenCode 首选 " + PrettyName(d.Selected);
                return d.Selected.Length > 0 ? "OpenCode 首选不可用" : "OpenCode 尚未设置首选";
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
                    button = "暂停中";
                    ShowBadge(Mode.Draining,button);
                    caption = "正在暂停…";
                    hint = d.Active ? "当前任务完成后将释放显存" : "暂停后将不再接收新请求";
                    break;
                case ActionKind.Resume:
                    button = "恢复中";
                    ShowBadge(Mode.Busy,button);
                    caption = "正在恢复…";
                    hint = "恢复后可接收新请求";
                    break;
                case ActionKind.Finish:
                    button = "释放中";
                    ShowBadge(Mode.Draining);
                    caption = "正在释放显存…";
                    hint = "正在重试卸载模型";
                    break;
                case ActionKind.Start:
                    button = "启动中";
                    ShowBadge(Mode.Starting);
                    caption = hint = "正在启动…";
                    break;
                case ActionKind.Stop:
                    button = "停止中";
                    ShowBadge(Mode.Draining, button);
                    caption = "正在停止服务…";
                    hint = "正在释放显存并退出本地服务";
                    break;
                case ActionKind.Restart:
                    button = "重启中";
                    ShowBadge(Mode.Starting, button);
                    caption = "正在重启服务…";
                    hint = "正在重启服务并重新读取配置";
                    break;
                case ActionKind.ApplyUpdate:
                    button = "升级中";
                    ShowBadge(Mode.Starting, button);
                    caption = "正在升级 Basalt…";
                    hint = String.IsNullOrEmpty(shownTarget) ? "正在备份并切换新版引擎"
                        : "正在备份并升级至 v" + shownTarget;
                    break;
                case ActionKind.RollbackUpdate:
                    button = "回滚中";
                    ShowBadge(Mode.Starting, button);
                    caption = "正在回滚 Basalt…";
                    hint = String.IsNullOrEmpty(shownTarget) ? "正在还原上一备份版本"
                        : "正在回退至备份版本 v" + shownTarget;
                    break;
                case ActionKind.SelectModel:
                    button = "切换中";
                    ShowBadge(Mode.Busy,button);
                    caption = "正在切换模型…";
                    hint = String.IsNullOrEmpty(shownTarget) ? caption :
                        d.Loaded && d.Model == shownTarget ? "正在更新 OpenCode 首选" : "正在加载 " + PrettyName(shownTarget);
                    break;
                default:
                    ShowBadge(v.Mode, v.Mode == Mode.Draining && d.Active ? "暂停中" :
                        v.Mode == Mode.Busy ? (d.Loading ? "加载中" : "推理中") :
                        v.Mode == Mode.Handoff ? "由 ComfyUI 管理" : null);
                    switch (v.Action)
                    {
                        case ActionKind.Start: button = "启动"; break;
                        case ActionKind.Pause: button = "暂停"; break;
                        case ActionKind.Resume: button = "恢复"; break;
                        case ActionKind.Finish: button = "重试释放"; break;
                        default:
                            if (v.Mode == Mode.Draining)
                                button = d.Active ? "等待中" : d.Loaded ? "释放中" : "核对中";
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
            Part<Grid>("Readings").Visibility = asking ? Visibility.Collapsed : Visibility.Visible;
            Part<Grid>("Question").Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
            if (asking)
            {
                string reason = v.Risk == ResumeRisk.ExternalOwner ? "接管外部暂停" :
                    v.Risk == ResumeRisk.LowMemory ? "显存可能不足" :
                    v.Risk == ResumeRisk.UnknownMemory ? "可用显存未知" : "缺少释放记录";
                Part<TextBlock>("QuestionText").Text = reason;
                AutomationProperties.SetHelpText(cancel,reason + "，" + hint);
                AutomationProperties.SetHelpText(confirm,reason + "，" + hint);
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
                string result = preferenceOnly ? "未设为首选" : "切换未完成";
                string retry = shown.Mode == Mode.Handoff ? "交接完成" : d.Loading ? "加载完成" : "推理结束";
                SetDetail(result + "，请在" + retry + "后重试",true);
                return;
            }
            if (shown.Mode != Mode.Ready && shown.Mode != Mode.Cold && shown.Mode != Mode.Fault) return;
            // 重新读到首选且与点击前一致时，才向用户承诺首选已保留。
            bool retained = !String.IsNullOrEmpty(d.Selected) && d.Selected == intent.Data.Selected && d.Selected != intent.Target;
            string operation = preferenceOnly ? "设置" : "切换";
            SetDetail(operation + (retained ? "未成功，已保留原首选" : "未确认，请检查模型状态"),true);
        }

        internal void Display(View v, ActionKind action = ActionKind.None, string target = null)
        {
            bool work = action != ActionKind.None;
            if (asking && (work || !v.SamePause(shown) || v.Risk != shown.Risk)) asking = false;
            if (Browsing && (work || v.Data.Instance != shown.Data.Instance)) ExpandModels(false);
            if (work && (activeDrawer == Drawer.Idle || activeDrawer == Drawer.Service)) SetDrawer(Drawer.None);
            shown = v;
            shownAction = action;
            shownTarget = target;
            var d = v.Data;
            ShowAction(v,action);
            DisplayModels(v,work);
            RenderMaintenance(work);
            const double BarFullWidth = 296.0;
            Part<TextBlock>("Used").Text = d.HasMemory ? GiB(d.Used) : "—";
            Part<TextBlock>("Capacity").Text = d.HasMemory ? "/ " + GiB(d.Total) + " GiB" : "";
            double vramRatio = d.HasMemory ? Math.Max(0.0, Math.Min(1.0, d.Used / d.Total)) : 0.0;
            Part<Border>("Meter").Width = BarFullWidth * vramRatio;
            Part<TextBlock>("Temp").Text = Math.Round(d.Temperature) + " °C";
            Part<StackPanel>("Heat").Visibility = d.Temperature > 0 ? Visibility.Visible : Visibility.Collapsed;

            Part<TextBlock>("RamUsed").Text = d.HasRam ? d.RamUsedGiB.ToString("0.0", CultureInfo.InvariantCulture) : "—";
            Part<TextBlock>("RamCapacity").Text = d.HasRam
                ? "/ " + d.RamTotalGiB.ToString("0.0", CultureInfo.InvariantCulture) + " GiB" : "";
            double ramRatio = d.HasRam ? Math.Max(0.0, Math.Min(1.0, d.RamUsedGiB / d.RamTotalGiB)) : 0.0;
            Part<Border>("RamMeter").Width = BarFullWidth * ramRatio;
            bool keepPaused = action != ActionKind.Resume && action != ActionKind.Stop &&
                action != ActionKind.Restart && (v.Mode == Mode.Paused || v.Mode == Mode.Draining);
            string quitLabel = keepPaused ? "保持暂停并退出托盘" : "退出托盘";
            Part<TextBlock>("QuitText").Text = quitLabel;
            AutomationProperties.SetName(quit,quitLabel);
            Note("");
            bool busyApplying = upgrade.Phase == UpdatePhase.Applying || upgrade.Phase == UpdatePhase.RollingBack ||
                IsTraySelfTransitioning;
            open.IsEnabled = !work && !busyApplying && d.Online;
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
