using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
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
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using ShapePath = System.Windows.Shapes.Path;

namespace BasaltTray
{
    internal sealed class Flyout
    {
        internal readonly Window Window;
        private readonly Button primary, open, interval, startup, quit, modelMenu;
        private readonly StackPanel choices;
        private readonly Border modelOptions;
        private readonly Border options, notice;
        private readonly UniformGrid times;
        private View shown;
        private ActionKind shownAction;
        private string modelHint = "";
        private void ShowHint()
        {
            Part<TextBlock>("Hint").Text = modelOptions.Visibility==Visibility.Visible ?
                "选中后立即加载，OpenCode 将跟随此选择" : modelHint;
        }
        private Forms.Screen monitor;
        private System.Drawing.Point anchor;
        private int minutes;
        private double scale = 1;
        private bool autorun, dark, expanded, placing;
        internal event Action<View> Execute;
        internal event Action Panel, Exit, ToggleLogin;
        internal event Action<int> SetTimer;
        internal event Action Closed;

        internal T Part<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }

        internal Flyout()
        {
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("BasaltTray.Flyout"))
                Window = (Window)XamlReader.Load(resource);
            primary = Part<Button>("Primary"); open = Part<Button>("OpenPanel");
            interval = Part<Button>("IdleMenu"); startup = Part<Button>("Autorun"); quit = Part<Button>("Quit");
            options = Part<Border>("Options"); notice = Part<Border>("NoticeBox");
            times = Part<UniformGrid>("Times");
            modelMenu=Part<Button>("ModelMenu");
            modelOptions=Part<Border>("ModelOptions");
            choices=Part<StackPanel>("ModelChoices");
            modelMenu.Click += delegate {
                if (shown==null) return;
                var data=shown.Data;
                if (data.Models.Length==1 && data.CanChoose(data.Model)) Execute(shown.Choose(data.Model));
                else ExpandModels(modelOptions.Visibility!=Visibility.Visible);
            };
            using (var icon = Brand.Base())
            {
                Part<Image>("Brand").Source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle,
                    Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32,32));
            }
            for (int i = 0; i < 12; i++)
            {
                int y = 37 + i * 4;
                string path = String.Format(CultureInfo.InvariantCulture,
                    "M0,{0} C45,{1} 48,{2} 84,{3} S112,{4} 155,{5}",y,y+5,y-38,y-43,y-14,y-21);
                Part<Canvas>("Contours").Children.Add(new ShapePath {
                    Data = Geometry.Parse(path), Stroke = Brush("#79DACC"), StrokeThickness = 0.8,
                    Opacity = 0.94 - i * 0.065
                });
            }
            foreach (int choice in LocalStore.Choices)
            {
                int selected = choice;
                var b = new Button {
                    Content = choice == 0 ? "从不" : choice + " 分",
                    Tag = choice, MinHeight = 31, Margin = new Thickness(1), Padding = new Thickness(0,4,0,4),
                    HorizontalContentAlignment = HorizontalAlignment.Center, FontSize = 12
                };
                AutomationProperties.SetName(b, choice == 0 ? "从不自动卸载" : "空闲 " + choice + " 分钟后卸载");
                b.Click += delegate { SetTimer(selected); Expand(false); interval.Focus(); };
                times.Children.Add(b);
            }
            primary.Click += delegate { if (shown != null) Execute(shown); };
            open.Click += delegate { Panel(); };
            quit.Click += delegate { Exit(); };
            interval.Click += delegate { Expand(!expanded); };
            startup.Click += delegate { ToggleLogin(); };
            Window.PreviewKeyDown += KeyDown;
            Window.Deactivated += delegate { if (Window.IsVisible) Hide(); };
            Window.SizeChanged += delegate { if (Window.IsVisible) Place(); };
            Window.DpiChanged += delegate { if (Window.IsVisible) Window.Dispatcher.BeginInvoke(new Action(Place)); };
            Window.Closing += (sender, e) => { if (!AllowClose) { e.Cancel = true; Hide(); } };
            KeyboardNavigation.SetTabNavigation(Window, KeyboardNavigationMode.Cycle);
            Theme(UseDark());
            UpdateOptions(30,false);
        }

        internal bool AllowClose { get; set; }

        private void KeyDown(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Escape)
            {
                if (modelOptions.Visibility==Visibility.Visible) { ExpandModels(false); modelMenu.Focus(); }
                else if (expanded) { Expand(false); interval.Focus(); } else Hide();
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

        internal void Theme(bool value)
        {
            dark = value;
            var r = Window.Resources;
            r["SurfaceColor"] = Brush(dark ? "#181E27" : "#FCFDFE");
            r["Edge"] = Brush(dark ? "#34404D" : "#DFE6ED");
            r["Ink"] = Brush(dark ? "#F1F5FA" : "#152536");
            r["Muted"] = Brush(dark ? "#ADBBCB" : "#526477");
            r["Accent"] = Brush(dark ? "#79DECC" : "#056D63");
            r["OnAccent"] = Brush(dark ? "#092F2C" : "#FFFFFF");
            r["Over"] = Brush(dark ? "#99E7DE" : "#224563");
            r["Inset"] = Brush(dark ? "#0E151F" : "#EDF2F6");
            r["Focus"] = Brush(dark ? "#B1EFFF" : "#1487AF");
            r["NoticeColor"] = Brush(dark ? "#40311D" : "#FFF3DC");
            r["NoticeText"] = Brush(dark ? "#FFDC96" : "#804604");
            if (shown != null) Display(shown,shownAction);
        }

        private void Expand(bool show)
        {
            if (show) ExpandModels(false);
            options.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            Part<ShapePath>("Chevron").RenderTransform = new RotateTransform(show ? 180 : 0);
            expanded = show;
            if (show) foreach (Button b in times.Children) if ((int)b.Tag == minutes) b.Focus();
        }

        internal void UpdateOptions(int current, bool atLogin)
        {
            minutes = current; autorun = atLogin;
            string caption = minutes == 0 ? "从不" : minutes + " 分钟";
            Part<TextBlock>("Interval").Text = caption;
            AutomationProperties.SetName(interval, "空闲自动卸载，" + caption);
            AutomationProperties.SetName(startup, "登录时自动启动，" + (autorun ? "已开启" : "已关闭"));
            Part<Border>("Track").Background = autorun ? Brush(dark ? "#249D8A" : "#08796B") :
                Brush(dark ? "#536273" : "#A1ADBA");
            Part<System.Windows.Shapes.Ellipse>("Knob").HorizontalAlignment =
                autorun ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            foreach (Button b in times.Children)
            {
                bool selected = minutes == (int)b.Tag;
                b.Background = selected ? (System.Windows.Media.Brush)Window.Resources["Accent"] : Brushes.Transparent;
                b.Foreground = (System.Windows.Media.Brush)Window.Resources[selected ? "OnAccent" : "Ink"];
                b.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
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
            if (string.IsNullOrWhiteSpace(alias)) return "Basalt";
            string s = alias.Replace('-', ' ').Replace('_',' ').Trim();
            if (s.StartsWith("qwen", StringComparison.OrdinalIgnoreCase))
                return "Qwen" + s.Substring(4).ToUpperInvariant();
            return s;
        }

        private void ExpandModels(bool show)
        {
            if (show) Expand(false);
            modelOptions.Visibility=show ? Visibility.Visible : Visibility.Collapsed;
            ShowHint();
            Part<ShapePath>("ModelArrow").RenderTransform = new RotateTransform(show ? 180 : 0);
            if (show)
            {
                Part<ScrollViewer>("ModelScroll").ScrollToTop();
                foreach (Button row in choices.Children)
                    if (row.IsEnabled) { row.Focus(); break; }
            }
        }

        private Button NewChoice(string id)
        {
            var grid = new DockPanel();
            var note = new TextBlock { FontSize=12, Margin=new Thickness(10,0,0,0), VerticalAlignment=VerticalAlignment.Center };
            DockPanel.SetDock(note,Dock.Right);
            grid.Children.Add(note);
            grid.Children.Add(new TextBlock { Text=PrettyName(id), TextTrimming=TextTrimming.CharacterEllipsis,
                VerticalAlignment=VerticalAlignment.Center });
            var row = new Button { Content=grid, MinHeight=36, FontSize=13, Tag=id, ToolTip=id, Opacity=1 };
            row.Click += delegate {
                if (shown==null || !shown.Data.CanChoose(id)) return;
                var intent=shown.Choose(id);
                ExpandModels(false);
                Execute(intent);
            };
            return row;
        }

        private void DisplayModels(View v)
        {
            Snapshot d=v.Data;
            bool visible=d.Multiple || (d.Models.Length==1 && (v.Mode==Mode.Cold || d.Selected!=d.Model));
            modelMenu.Visibility=visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible) { ExpandModels(false); return; }
            bool allowed=(v.Mode==Mode.Cold || v.Mode==Mode.Ready) && !d.Active && !d.Paused;
            Part<TextBlock>("ModelMenuLabel").Text=d.Multiple ? "切换" : d.Loaded ? "首选" : "加载";
            AutomationProperties.SetName(modelMenu,"选择本地模型，共 " + d.Models.Length + " 个");
            if (!allowed) ExpandModels(false);
            modelMenu.IsEnabled=allowed && (d.Multiple || d.CanChoose(d.Model));
            bool rebuild=choices.Children.Count!=d.Models.Length;
            for(int i=0; !rebuild && i<d.Models.Length; i++)
                rebuild=(string)((Button)choices.Children[i]).Tag!=d.Models[i].Id;
            if (rebuild)
            {
                choices.Children.Clear();
                foreach (var m in d.Models) choices.Children.Add(NewChoice(m.Id));
            }
            for(int i=0; i<d.Models.Length; i++)
            {
                var m=d.Models[i];
                var row=(Button)choices.Children[i];
                bool selected=m.Id==d.Selected;
                row.IsEnabled=allowed && d.CanChoose(m.Id);
                row.Opacity=m.State=="failed" ? 0.78 : 1;
                string status=m.State=="failed" ? "不可用" : m.State=="starting" ? "检查中" :
                    m.State=="loading" ? "加载中" : m.State=="loaded" ? "已加载" : "未加载";
                string label=selected ? "首选 · " + status : status;
                var note=(TextBlock)((DockPanel)row.Content).Children[0];
                note.Text=label;
                note.SetResourceReference(TextBlock.ForegroundProperty,selected ? "Accent" : "Muted");
                row.FontWeight=selected ? FontWeights.SemiBold : FontWeights.Normal;
                row.SetResourceReference(Button.BackgroundProperty,selected ? "SurfaceColor" : "Inset");
                AutomationProperties.SetName(row,m.Id + "，" + label);
            }
        }

        internal static string Caption(View v)
        {
            switch (v.Action)
            {
                case ActionKind.Start: return "启动 Basalt";
                case ActionKind.Pause: return "暂停并释放显存";
                case ActionKind.Resume: return "恢复 Basalt";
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
            var neutral = mode == Mode.Cold;
            var amber = mode == Mode.Draining || mode == Mode.Paused || mode == Mode.External;
            var red = mode == Mode.Offline || mode == Mode.Fault;
            var blue = mode == Mode.Busy || mode == Mode.Starting;
            var purple = mode == Mode.Handoff;
            string fg = dark ? (neutral?"#D2DCEA":amber?"#FFCE83":blue?"#A7D6FF":purple?"#D6C4FF":"#78E6C2") :
                (neutral?"#53647A":amber?"#96510E":blue?"#165AAE":purple?"#6948A8":"#006A4C");
            string bg = dark ? (neutral?"#303A48":amber?"#49361D":blue?"#1A3A58":purple?"#3E305C":"#153F36") :
                (neutral?"#E9EFF5":amber?"#FFF0D7":blue?"#E3F0FF":purple?"#F0E8FF":"#DDF6ED");
            if (red) { fg = dark ? "#FFAFB4" : "#AD333C"; bg = dark ? "#54272D" : "#FFE9EB"; }
            Part<Border>("Badge").Background = Brush(bg);
            Part<System.Windows.Shapes.Ellipse>("Dot").Fill = Brush(fg);
            var badge = Part<TextBlock>("Status");
            badge.Text = label ?? Label(mode); badge.Foreground = Brush(fg);
        }

        // 操作期间保留真实快照，按实际点击的动作同步按钮、角标和说明。
        private void ShowAction(View v, ActionKind action)
        {
            var d = v.Data;
            string hint = v.Detail;
            string caption = Caption(v);
            switch (action)
            {
                case ActionKind.Pause:
                    ShowBadge(Mode.Draining,"暂停中");
                    caption = "正在暂停…";
                    hint = d.Active ? "当前任务完成后将释放显存" : "暂停后将不再接收新请求";
                    break;
                case ActionKind.Resume:
                    ShowBadge(Mode.Busy,"恢复中");
                    caption = "正在恢复…";
                    hint = "恢复后可接收新请求";
                    break;
                case ActionKind.Finish:
                    ShowBadge(Mode.Draining);
                    caption = "正在释放显存…";
                    hint = "正在重试卸载模型";
                    break;
                case ActionKind.Start:
                    ShowBadge(Mode.Starting);
                    caption = "正在启动…";
                    break;
                case ActionKind.SelectModel:
                    ShowBadge(Mode.Busy,"切换中");
                    caption = "正在切换模型…";
                    break;
                default:
                    ShowBadge(v.Mode, v.Mode == Mode.Draining && d.Active ? "暂停中" : null);
                    if (v.Mode == Mode.Cold && d.Multiple && (d.Find(d.Selected)==null || !d.Find(d.Selected).Available))
                        hint="请选择可用模型，再使用 OpenCode 跟随功能";
                    break;
            }
            modelHint = hint;
            ShowHint();
            Part<TextBlock>("PrimaryText").Text = caption;
            AutomationProperties.SetName(primary,caption);
        }

        internal void Display(View v, ActionKind action = ActionKind.None)
        {
            shown = v;
            shownAction = action;
            var d = v.Data;
            bool work = action != ActionKind.None;
            var model = Part<TextBlock>("Model");
            DisplayModels(v);
            string name=d.Multiple && !d.Loaded && !d.Loading ? d.Selected : d.Model;
            model.Text = name=="" && d.Multiple ? "选择本地模型" : PrettyName(name);
            model.ToolTip = name.Length > 0 ? name : null;
            modelMenu.ToolTip = name.Length > 0 ? name : null;
            if (work)
            {
                ExpandModels(false);
                modelMenu.IsEnabled = false;
            }
            choices.IsEnabled = !work;
            ShowAction(v,action);
            Part<TextBlock>("Used").Text = d.Total > 0 ? (d.Used/1024).ToString("0.0") : "—";
            Part<TextBlock>("Capacity").Text = d.Total > 0 ? "/ " + (d.Total/1024).ToString("0.0") + " GiB" : "";
            Part<Border>("Meter").Width = d.Total > 0 ? Math.Min(296,Math.Max(0,296*d.Used/d.Total)) : 0;
            Part<TextBlock>("Temp").Text = Math.Round(d.Temperature) + " °C";
            Part<StackPanel>("Heat").Visibility = d.Temperature > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool pause = v.Action == ActionKind.Pause;
            Part<ShapePath>("ActionIcon").Data = Geometry.Parse(pause ?
                "M1,0 H6 V16 H1 Z M10,0 H15 V16 H10 Z" : "M2,0 L16,8 L2,16 Z");
            primary.IsEnabled = !work && v.Action != ActionKind.None;
            Part<ShapePath>("ActionIcon").Visibility = primary.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            bool keepPaused = action != ActionKind.Resume && (v.Mode == Mode.Paused || v.Mode == Mode.Draining);
            string quitLabel = keepPaused ? "保持暂停并退出托盘" : "退出托盘";
            Part<TextBlock>("QuitText").Text = quitLabel;
            AutomationProperties.SetName(quit,quitLabel);
            Note(!work && v.Mode == Mode.Paused ? "恢复后可能立即加载模型，请确保显存充足。" : "");
            open.IsEnabled = !work && d.Online;
            startup.IsEnabled = interval.IsEnabled = times.IsEnabled = !work;
            quit.IsEnabled = !work && (v.Mode != Mode.Draining || v.Action == ActionKind.Finish);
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
            if (dark != UseDark()) { Theme(!dark); UpdateOptions(minutes,autorun); }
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
            Expand(false);
            ExpandModels(false);
            Window.Hide();
            if (Closed != null) Closed();
        }
    }
}
