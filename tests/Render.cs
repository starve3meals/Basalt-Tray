using System;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace BasaltTray
{
    internal static partial class Tests
    {
        private static void Click(Button b)
        {
            if (!b.IsEnabled) throw new InvalidOperationException("禁用控件不能点击");
            b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        private static void Capture(Flyout f, string name)
        {
            f.Window.UpdateLayout();
            f.Window.Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => {}));
            int w = (int)Math.Ceiling(f.Window.ActualWidth);
            int h = (int)Math.Ceiling(f.Window.ActualHeight);
            Check(w==380 && h>350 && h<=640, "菜单尺寸 " + name + " " + w + " × " + h);
            var render = new RenderTargetBitmap(w*2,h*2,192,192,PixelFormats.Pbgra32);
            // 取窗口内容的实际尺寸和间距，外层窗口始终透明、无激活、无任务栏按钮。
            var surface = (FrameworkElement)f.Window.Content;
            render.Render(surface);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(render));
            using (var stream=File.Create(Path.Combine(Dir,"previews",name+".png"))) encoder.Save(stream);
        }

        private static byte[] IconPixels(System.Drawing.Icon icon, int pixels)
        {
            var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon.Handle,
                Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(pixels,pixels));
            var data = new byte[pixels*pixels*4];
            new FormatConvertedBitmap(src,PixelFormats.Pbgra32,null,0).CopyPixels(data,pixels*4,0);
            return data;
        }

        private static void CheckLogo(System.Drawing.Icon icon)
        {
            int n = icon.Width;
            using (var original = Brand.Base())
            {
                // 上半部不含状态点，按实际合成颜色逐通道核对图案及透明边缘。
                var source = IconPixels(original,n);
                var result = IconPixels(icon,n);
                int maxError = 0;
                for (int i=0; i<n*(n/2)*4; i++)
                    maxError = Math.Max(maxError,Math.Abs(result[i]-source[i]));
                Check(maxError<=2,"托盘图案颜色与透明度 " + n + "，最大偏差 " + maxError);
                int center = (n*3/4)*(n+1)*4;
                Check(result[center]==147 && result[center+1]==223 && result[center+2]==57 &&
                      result[center+3]==255,"就绪状态点 " + n);
            }
        }

        private static void CheckAction(Flyout f, string status, string label, string caption, bool enabled)
        {
            var button=f.Part<Button>("Primary");
            Check(f.Part<TextBlock>("Status").Text==status &&
                f.Part<TextBlock>("PrimaryText").Text==label && (string)button.ToolTip==caption &&
                button.Visibility==(label.Length>0 ? Visibility.Visible : Visibility.Collapsed) &&
                AutomationProperties.GetName(button)==caption && button.IsEnabled==enabled,
                "状态、按钮与读屏同步 " + status + " " + caption);
        }

        private static void PressEscape(Window window)
        {
            var key = new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(window),
                Environment.TickCount,Key.Escape) { RoutedEvent=Keyboard.PreviewKeyDownEvent };
            window.RaiseEvent(key);
            Check(key.Handled,"Esc 由当前层处理");
        }

        private static Rect Bounds(FrameworkElement element, Window window)
        {
            return new Rect(element.TranslatePoint(new Point(),window),element.RenderSize);
        }

        private static void Confirmations(Flyout f)
        {
            var win = f.Window;
            var primary = f.Part<Button>("Primary");
            var cancel = f.Part<Button>("CancelResume");
            var confirm = f.Part<Button>("ConfirmResume");
            var question = f.Part<Grid>("Question");
            var meter = f.Part<Border>("Meter");
            var idle = f.Part<Button>("IdleMenu");
            var r = new Rig();
            r.Data.Model = "qwen4-35b-a3b";
            r.Data.Total = 24463;
            r.Data.Used = 8079;
            r.Used = 20685;
            var low = PauseAndMeasure(r);
            View intent = null;
            int clicks = 0;
            f.Execute += v => { clicks++; intent=v; };
            foreach (bool dark in new[] {true,false})
            {
                string prefix = dark ? "dark-" : "light-";
                f.Theme(dark);
                f.Display(low);
                Keyboard.ClearFocus();
                Capture(f,prefix+"low");
                double h = win.ActualHeight;
                Rect area = Bounds(primary,win);
                Check(primary.ActualWidth==72 && primary.ActualHeight==32 &&
                    f.Part<TextBlock>("Hint").Text.Contains("16.0 GiB") && !f.Part<Border>("NoticeBox").IsVisible,
                    "低显存仅在卡内展示对照值");
                Click(idle);
                Click(primary);
                win.UpdateLayout();
                Check(question.IsVisible && cancel.IsKeyboardFocused && !primary.IsVisible &&
                    !f.Part<Grid>("ModelControlRow").IsVisible &&
                    !f.Part<TextBlock>("QuestionSubHint").Text.Contains("…") &&
                    !f.Part<Border>("Options").IsVisible && !idle.IsEnabled && f.Part<Grid>("Readings").IsVisible &&
                    meter.IsVisible && f.Part<Border>("RamMeter").IsVisible && clicks==0,
                    "确认默认聚焦取消，仅在主卡内原位切换无省略确认条，下方双列显存与系统内存小卡全程可见");
                Check(win.ActualHeight==h && !area.IntersectsWith(Bounds(confirm,win)) &&
                    Bounds(f.Part<TextBlock>("QuestionText"),win).Right < Bounds(confirm,win).Left &&
                    Bounds(confirm,win).Right < Bounds(cancel,win).Left,
                    "确认不改变窗口高度，继续按钮避开原热区且三段横向零重叠");
                Capture(f,prefix+"confirm");
                primary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(clicks==0 && question.IsVisible,"原按钮重复触发不授权");
                f.Display(r.Look());
                Check(question.IsVisible && cancel.IsKeyboardFocused,"同一暂停的轮询不打断确认");
                PressEscape(win);
                Check(!question.IsVisible && primary.IsKeyboardFocused && win.IsVisible && clicks==0,"Esc 返回卡片且不恢复");
                Click(primary);
                Click(cancel);
                Check(!question.IsVisible && clicks==0 && idle.IsEnabled,"显式取消后可以修改空闲时间");
            }
            Click(primary);
            r.Data.Used=Double.NaN;
            f.Display(r.Look());
            Check(!question.IsVisible && f.Part<TextBlock>("Used").Text=="—" && meter.Width==0,"读数失效撤销旧确认");
            Click(primary);
            Check(f.Part<TextBlock>("QuestionText").Text=="可用显存未知","缺失读数明确说明原因");
            Capture(f,"light-unknown");
            r.Occupied=true;
            f.Display(r.Look());
            Check(!question.IsVisible && !primary.IsEnabled && clicks==0,"交接到来立即撤销确认");
            r.Occupied=false;
            r.Data.Used=8079;
            f.Display(r.Look());
            Click(primary);
            f.Hide();
            f.Display(r.Look());
            win.Show();
            Check(!question.IsVisible && clicks==0,"关闭托盘弹窗后不保留确认");
            Click(primary);
            Click(confirm);
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(clicks==1 && intent.Confirmed && intent.SamePause(low) && !low.Confirmed &&
                r.Run(intent).Mode==Mode.Ready && r.Resumes==1,"确认仅发一次可执行的本轮恢复意图");
            File.Delete(Path.Combine(Drive,"idle-minutes.txt"));
        }

        private static void ConcurrentModelFeedback(Flyout f)
        {
            const string preferred = "qwen4-35b-a3b", other = "qwen3-8b";
            var hint = f.Part<TextBlock>("Hint");
            var status = f.Part<TextBlock>("Status");
            var r = new Rig();
            r.Data.Models = new[] {
                new ModelOption(preferred,"loaded",1000,65536,true),
                new ModelOption(other,"unloaded",1001,8192,false)
            };
            r.Data.Used=22118;
            r.Store.SyncModels(r.Data,preferred);
            var file = Path.Combine(Drive,"models.json");
            foreach (bool inLock in new[] {false,true})
            {
                string prefix = inLock ? "dark-" : "light-";
                f.Theme(inLock);
                r.SetResident(preferred);
                var ready = r.Look();
                string saved = File.ReadAllText(file);
                if (inLock) r.OnLock = () => r.SetResident(other);
                else r.DuringCounters = () => r.SetResident(other);
                var changed = r.Run(ready);
                r.OnLock = null;
                f.Display(changed);
                Check(changed.Data.Model==other && changed.Data.Selected==preferred &&
                    f.Part<TextBlock>("Model").Text=="Qwen3 8B" && hint.Text=="OpenCode 首选 Qwen4 35B A3B",
                    "暂停复核中驻留变化，首次绘制就显示原首选");
                Check(r.Pauses==0 && r.Store.Owner==null && File.ReadAllText(file)==saved,
                    "取消过期暂停不改首选文件和暂停归属");
                Capture(f,prefix+"concurrent-preference");
                string first = hint.Text;
                f.Display(r.Look());
                Check(hint.Text==first,"首选提示无需等下次刷新纠正");

                r.SetResident(preferred);
                var click = r.Look().Choose(other);
                Action startRequest = () => { r.Data.Busy=true; r.Data.InFlight=1; };
                if (inLock) r.OnLock=startRequest;
                else startRequest();
                var busy = r.Run(click);
                r.OnLock = null;
                f.Display(busy);
                f.ShowSelectionFailure(click);
                Check(status.Text=="推理中" && hint.Text=="切换未完成，请在推理结束后重试" &&
                    AutomationProperties.GetName(hint)==hint.Text && !f.Part<Border>("NoticeBox").IsVisible &&
                    !f.Part<Button>("ModelMenu").IsEnabled && f.Part<Button>("Primary").IsEnabled,
                    "推理抢先时立即显示换模结果并保留真实状态");
                Capture(f,prefix+"concurrent-busy");
                r.Time+=10;
                f.Display(r.Look());
                Check(!hint.Text.Contains("切换未完成") && status.Text=="推理中" && r.Loads==0 &&
                    r.Unloads==0 && File.ReadAllText(file)==saved,"长推理仍在进行，临时提示结束后没有后台重试或首选变更");
                r.Data.Busy=false; r.Data.InFlight=0;
            }
            var pause = r.Look();
            string beforeLoad = File.ReadAllText(file);
            r.Data.Loading=true;
            r.OnLock = () => { r.Data.Loading=false; r.SetResident(other); };
            f.Display(r.Run(pause));
            Check(hint.Text=="OpenCode 首选 Qwen4 35B A3B" && r.Pauses==0 && File.ReadAllText(file)==beforeLoad,
                "首读正在加载，锁内换模完成时首帧也保留首选");
            r.SetResident(preferred);
            var choose = r.Look().Choose(other);
            r.OnLock = () => r.Data.Loading=true;
            f.Display(r.Run(choose));
            f.ShowSelectionFailure(choose);
            Check(status.Text=="加载中" && hint.Text=="切换未完成，请在加载完成后重试","区分抢先加载与推理");
            r.Data.Loading=false;
            r.OnLock = () => r.Occupied=true;
            f.Display(r.Run(choose));
            f.ShowSelectionFailure(choose);
            Check(status.Text=="由 ComfyUI 管理" && hint.Text=="切换未完成，请在交接完成后重试" &&
                !f.Part<Button>("Primary").IsEnabled,"交接提示不掩盖显卡归属");
            r.Occupied=false;
            r.SetResident(other);
            var prefer = r.Look().Choose(other);
            r.OnLock = () => r.Data.Busy=true;
            f.Display(r.Run(prefer));
            f.ShowSelectionFailure(prefer);
            Check(hint.Text=="未设为首选，请在推理结束后重试" && r.Look().Data.Selected==preferred,
                "只改首选被打断时明确反馈");
            r.Data.Busy=false;
            f.Display(r.Look());
            f.ShowSelectionFailure(prefer);
            Check(hint.Text=="设置未成功，已保留原首选","短推理结束后，提示仍对应设置首选操作");
            r.OnLock = () => r.Data.Instance="server-B";
            var replaced = r.Run(r.Look());
            f.Display(replaced);
            f.ShowSelectionFailure(prefer);
            Check(replaced.Data.Selected==null && hint.Text==replaced.Detail && r.Pauses==0 && r.Loads==0,
                "新实例未核对时不沿用旧首选或旧操作反馈，也不误报尚未设置");
            r.Store.SyncModels(r.Data,"");
            f.Display(r.Look());
            Check(hint.Text=="OpenCode 尚未设置首选","只有读到明确的空首选时才显示尚未设置");
            r.OnLock = null;
            r.SetResident(preferred);
            r.Store.SyncModels(r.Data,preferred);
            foreach (bool loading in new[] {false,true})
            {
                var click = r.Look().Choose(other);
                int loads = r.Loads;
                r.AfterLoad = () => {
                    r.SetResident(preferred);
                    r.Data.Loading=loading;
                    r.Data.Busy=!loading;
                    r.Data.InFlight=loading ? 0 : 1;
                };
                var after = r.Run(click);
                f.Display(after);
                f.ShowSelectionFailure(click);
                Check(after.Mode==Mode.Busy && status.Text==(loading ? "加载中" : "推理中") &&
                    after.Data.Selected==preferred && after.Data.Model==preferred && hint.Text.Contains("切换未完成") &&
                    f.Part<Button>("Primary").IsEnabled && f.Part<TextBlock>("Used").Text!="—",
                    "加载后被外部请求抢先，保留真实状态、显存和暂停入口");
                r.Data.Loading=false; r.Data.Busy=false; r.Data.InFlight=0;
                Check(r.Look().Data.Selected==preferred && r.Loads==loads+1 && r.Unloads==0,
                    "最终复核被打断后不写首选且只加载一次");
            }
            var attempt = r.Look().Choose(other);
            r.AfterLoad = () => r.Data.Instance="server-C";
            var different = r.Run(attempt);
            f.Display(different);
            f.ShowSelectionFailure(attempt);
            Check(different.Data.Instance=="server-C" && different.Data.Selected==null &&
                hint.Text==different.Detail && r.Look().Data.Selected==preferred,
                "最终复核发现实例更换时不带入上一个实例的首选或失败提示");
            File.Delete(file);
            File.Delete(Path.Combine(Drive,"idle-minutes.txt"));
        }

        private static void RepeatedClick(Flyout f)
        {
            var win = f.Window;
            var d = Multi("two");
            d.Selected = "one";
            d.Models = new[] { d.Models[0],new ModelOption("extra","unloaded",1003,4096,false),
                new ModelOption("another","unloaded",1004,4096,false),d.Models[1] };
            var ready = new View(Mode.Ready,ActionKind.Pause,d,"已加载");
            f.Display(ready);
            Click(f.Part<Button>("ModelMenu"));
            win.UpdateLayout();
            var fourth = (Button)f.Part<StackPanel>("ModelChoices").Children[3];
            var point = fourth.TranslatePoint(new Point(fourth.ActualWidth/2,fourth.ActualHeight/2),win);
            Click(fourth);
            f.Display(ready,ActionKind.SelectModel,d.Model);
            d.Selected = d.Model;
            f.Display(ready);
            win.UpdateLayout();
            var target = (DependencyObject)win.InputHitTest(point);
            while (target!=null && !(target is Button)) target=VisualTreeHelper.GetParent(target);
            Check((target==f.Part<Button>("IdleMenu") || target==f.Part<Button>("Autorun")) &&
                ((Button)target).IsEnabled,"选模后第四行与下方菜单项重叠区域受连击保护");
            foreach (int count in new[] { 1,2,3 })
            {
                var mouse = new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Left) {
                    RoutedEvent=Mouse.PreviewMouseDownEvent
                };
                // WPF 只允许输入管理器写入连击次数。离屏测试避免发送系统鼠标事件。
                typeof(MouseButtonEventArgs).GetProperty("ClickCount").SetValue(mouse,count,null);
                ((Button)target).RaiseEvent(mouse);
                Check(mouse.Handled==(count>1),"只拦截同一次鼠标连击的后续按下 " + count);
            }
        }

        private static void ModelCards(Flyout f)
        {
            var win = f.Window;
            var list = f.Part<StackPanel>("ModelChoices");
            var picker = f.Part<Button>("ModelMenu");
            var name = f.Part<TextBlock>("Model");
            var arrow = f.Part<System.Windows.Shapes.Path>("ModelArrow");
            var hint = f.Part<TextBlock>("Hint");
            var scroll = f.Part<ScrollViewer>("ModelScroll");
            var d = Multi("one");
            d.Models = new[] {
                new ModelOption("qwen4-35b-a3b","loaded",1000,65536,true),
                new ModelOption("qwen3-8b","unloaded",1001,8192,false),
                new ModelOption("qwen3-coder-30b-a3b-instruct","unloaded",1002,8192,false),
                new ModelOption("GLM-4.5-Air","failed",1003,4096,false)
            };
            d.Model=d.Models[0].Id;
            d.Selected=d.Models[1].Id;
            d.Used=23142; d.Total=24463; d.Temperature=60;
            var ready = new View(Mode.Ready,ActionKind.Pause,d,"约 21 分钟后自动卸载");
            View intent = null;
            f.Execute += v => intent=v;
            foreach (bool dark in new[] {true,false})
            {
                string prefix = dark ? "dark-" : "light-";
                f.Theme(dark);
                f.Display(ready);
                Keyboard.ClearFocus();
                Capture(f,prefix+"multi");
                Check(arrow.IsVisible && picker.IsEnabled && name.Text=="Qwen4 35B A3B" &&
                    hint.Text=="OpenCode 首选 Qwen3 8B","卡片区分当前驻留与 OpenCode 首选");
                double h = win.ActualHeight;
                Click(picker);
                win.UpdateLayout();
                Check(win.ActualHeight==h && !f.Part<StackPanel>("Home").IsVisible && list.IsVisible &&
                    scroll.ScrollableHeight==0 && !list.Children[3].IsEnabled,"四行原位列表不增高，不可用项禁用");
                var first = (Button)list.Children[0];
                Check(first.IsEnabled && AutomationProperties.GetName(first).Contains("已加载，设为首选") &&
                    AutomationProperties.GetName((Button)list.Children[1]).Contains("首选，加载并设为首选"),
                    "逐行读出状态与点击动作");
                Keyboard.ClearFocus();
                Capture(f,prefix+"catalog");
                first.Focus();
                f.Display(ready);
                Check(first.IsKeyboardFocused && first==list.Children[0],"普通轮询保留选项与焦点");
                PressEscape(win);
                Check(!list.IsVisible && picker.IsKeyboardFocused && win.IsVisible,"Esc 返回模型名");
                Click(picker);
                Click(f.Part<Button>("BackToHome"));
                Check(!list.IsVisible && picker.IsKeyboardFocused,"点击返回模型概览");
            }
            Click(picker);
            Click((Button)list.Children[0]);
            Check(intent.Target==d.Model && intent.Data.Selected!=d.Model && !list.IsVisible,"仅请求把已加载模型设为首选");
            f.Display(ready,ActionKind.SelectModel,intent.Target);
            Check(!picker.IsEnabled && arrow.IsVisible && hint.Text.Contains("更新 OpenCode 首选"),"设置首选与加载的进度不同");
            f.Display(ready,ActionKind.SelectModel,d.Selected);
            Check(!picker.IsEnabled && hint.Text=="正在加载 Qwen3 8B","切换期间标明目标，丢弃旧倒计时");

            f.Theme(true);
            f.Display(View.Error("正在重新核对模型状态"));
            f.ShowSelectionFailure(intent);
            Check(!hint.Text.Contains("保留"),"未重新核对时不承诺已保留首选");
            f.Display(ready);
            f.ShowSelectionFailure(intent);
            Check(hint.Text.Contains("已保留原首选") && !f.Part<Border>("NoticeBox").IsVisible,"失败提示收在卡内");
            Capture(f,"dark-selection-failed");
            f.Display(ready);
            Click(picker);
            d.Busy=true;
            f.Display(new View(Mode.Busy,ActionKind.Pause,d,"暂停会等待当前任务完成"));
            Check(!list.IsVisible && !picker.IsEnabled && arrow.IsVisible && arrow.Opacity<1 &&
                f.Part<Button>("Primary").IsEnabled,"推理开始收起列表，保留置灰箭头和暂停操作");
            d.Busy=false;
            d.Loaded=false;
            d.Paused=true;
            d.Models[0]=new ModelOption(d.Model,"unloaded",1000,65536,true);
            d.Used=2355;
            var paused = new View(Mode.Paused,ActionKind.Resume,d,"模型已卸载");
            f.Display(paused);
            Keyboard.ClearFocus();
            Capture(f,"dark-multi-paused");
            Check(arrow.IsVisible && !picker.IsEnabled && name.Text=="Qwen3 8B" &&
                hint.Text=="首选模型 · 未加载","暂停时不把路由首项当成驻留模型");
            Click(f.Part<Button>("Primary"));
            Check(intent==paused && !f.Part<Grid>("Question").IsVisible,"多模型一键恢复待命");
            d.Paused=false;
            var cold = new View(Mode.Cold,ActionKind.Pause,d,"按需加载");
            f.Display(cold);
            Capture(f,"dark-multi-cold");
            Check(picker.IsEnabled && hint.Text=="首选模型 · 按需加载","待命恢复切换入口");
            d.Selected="removed";
            f.Display(cold);
            Check(name.Text=="选择本地模型" && hint.Text=="选择模型后立即加载","失效首选不伪装为当前模型");

            Array.Resize(ref d.Models,8);
            for (int i=4;i<8;i++)
                d.Models[i]=new ModelOption("Qwen3 Coder 30B A3B Instruct Extended Context " +
                    (i==5 ? "Q4_K_M" : i==6 ? "Q8_0" : i.ToString()),"unloaded",1000+i,8192,false);
            d.Selected=d.Models[6].Id;
            f.Display(cold);
            Capture(f,"dark-long-name");
            Check(name.Text.EndsWith("Q8_0") && name.Text.Contains("…") &&
                AutomationProperties.GetName(picker).Contains(d.Selected),"长名称保留量化后缀与完整读屏名");
            Click(picker);
            win.UpdateLayout();
            scroll.ScrollToBottom();
            Keyboard.ClearFocus();
            Capture(f,"dark-long-list");
            for (int i=4;i<8;i++)
            {
                var content = (DockPanel)((Button)list.Children[i]).Content;
                var label = (TextBlock)((StackPanel)content.Children[1]).Children[0];
                string full = d.Models[i].Id;
                var measure = new TextBlock { FontFamily=label.FontFamily, FontSize=label.FontSize,
                    FontWeight=label.FontWeight, Text=label.Text };
                measure.Measure(new Size(Double.PositiveInfinity,Double.PositiveInfinity));
                Check(label.Text.EndsWith(full.Substring(full.LastIndexOf(' ')+1)) &&
                    measure.DesiredSize.Width<=label.ActualWidth,"滚动条旁的量化后缀完整可见 " + label.Text);
            }
            double y = scroll.VerticalOffset;
            var last = (Button)list.Children[6];
            f.Display(cold);
            win.UpdateLayout();
            Check(y>0 && y==scroll.VerticalOffset && last==list.Children[6] &&
                ((string)last.ToolTip).Contains("Q8_0"),"长目录内部滚动，刷新保留位置和完整提示");
            Click(last);
            Check(intent.Target==d.Models[6].Id && !list.IsVisible,"提交完整模型别名");
        }

        private static void Render()
        {
            Directory.CreateDirectory(Path.Combine(Dir,"previews"));
            var f = new Flyout();
            var win=f.Window;
            win.ShowActivated=false;
            win.Topmost=false;
            win.Opacity=0;win.Left=-5000;win.Top=-5000;
            int selected=30;
            View intent=null;
            f.SetTimer+= m=> {selected=m; f.UpdateOptions(m,true);};
            f.Execute+=v=>intent=v;
            var s = new Snapshot { Model="qwen4-35b-a3b", Instance="test", Loaded=true, Temperature=54, Used=22647, Total=24463,
                RamUsedGiB=39.4, RamTotalGiB=63.4 };
            var v1 = new View(Mode.Ready,ActionKind.Pause,s,"约 22 分钟后自动卸载");
            var v2 = new View(Mode.Paused,ActionKind.Resume,new Snapshot {
                    Instance="test",Model=s.Model, Paused=true, Used=2180,Total=24463, Temperature=44,
                    RamUsedGiB=18.2, RamTotalGiB=63.4 },
                    "已释放约 20.0 GiB") { Receipt=new Claim {Since=100,Before=20480,After=0} };
            var v3 = new View(Mode.Handoff,ActionKind.None,new Snapshot {
                    Instance="test",Model=s.Model, Paused=true, Used=18200,Total=24463,Temperature=68,
                    RamUsedGiB=29.5, RamTotalGiB=63.4 },
                    "ComfyUI 正在接管显卡，等待交接完成");
            try
            {
                f.Theme(false);f.UpdateOptions(30,true);
                f.Display(v1);win.Show();
                Check(!win.ShowInTaskbar && !win.ShowActivated,"无任务栏窗口");
                var primary=f.Part<Button>("Primary");
                CheckAction(f,"就绪","暂停","暂停并释放显存",true);
                Capture(f,"light");
                Click(primary);
                Check(intent==v1,"主操作保留原意图");
                f.Display(v1,intent.Action);
                CheckAction(f,"暂停中","暂停中","正在暂停…",false);
                Check(!f.Part<TextBlock>("Hint").Text.Contains("分钟"),"暂停时不显示旧倒计时");
                Check(!primary.IsEnabled && !f.Part<Button>("Quit").IsEnabled,"操作互锁");
                Capture(f,"light-pausing");
                f.Theme(true);f.UpdateOptions(30,true);
                CheckAction(f,"暂停中","暂停中","正在暂停…",false);
                Capture(f,"dark-pausing");
                f.Theme(false);f.UpdateOptions(30,true);
                f.Display(v1);
                CheckAction(f,"就绪","暂停","暂停并释放显存",true);
                Click(f.Part<Button>("IdleMenu"));
                Capture(f,"intervals");
                f.Fit(340,390);win.UpdateLayout();
                Check(win.ActualWidth<=340 && win.ActualHeight<=390,"缩小工作区完整显示");
                f.Fit(1920,1080);win.UpdateLayout();
                Check(Math.Abs(win.ActualWidth-380)<1,"还原正常比例");
                var times=f.Part<UniformGrid>("Times");
                Check(times.Children.Count==5 && times.IsVisible,"展开时长");
                Click((Button)times.Children[4]);
                Check(selected==0 && !times.IsVisible && f.Part<TextBlock>("Interval").Text=="从不","选择时长");
                System.Windows.Input.Keyboard.ClearFocus();
                f.Theme(true);f.UpdateOptions(30,true);f.Display(v2);
                CheckAction(f,"已暂停","恢复","恢复 Basalt",true);
                Check(f.Part<TextBlock>("QuitText").Text=="保持暂停并退出托盘" &&
                       !f.Part<Border>("NoticeBox").IsVisible && !f.Part<Grid>("Question").IsVisible,"普通暂停无黄条，保持暂停退出");
                Capture(f,"dark-paused");
                f.Theme(false);f.UpdateOptions(30,true);
                Capture(f,"light-paused");
                f.Theme(true);f.UpdateOptions(30,true);
                Click(primary);
                Check(intent==v2,"显存充足一键恢复");
                f.Display(v2,intent.Action);
                CheckAction(f,"恢复中","恢复中","正在恢复…",false);
                Check(!f.Part<TextBlock>("Hint").Text.Contains("等待手动恢复") &&
                    !f.Part<Border>("NoticeBox").IsVisible,"恢复时清除旧提示");
                Check(f.Part<TextBlock>("QuitText").Text=="退出托盘" && !f.Part<Button>("Quit").IsEnabled,
                    "恢复过程中不再提示保持暂停且禁止退出");
                Capture(f,"dark-resuming");
                f.Theme(false);f.UpdateOptions(30,true);
                CheckAction(f,"恢复中","恢复中","正在恢复…",false);
                Capture(f,"light-resuming");
                f.Theme(true);f.UpdateOptions(30,true);
                f.Display(View.Error("操作未确认，正在重新核对服务状态"));
                CheckAction(f,"需检查","","控制暂不可用",false);
                f.Display(v1);Capture(f,"dark");
                CheckAction(f,"就绪","暂停","暂停并释放显存",true);
                f.Display(v3);
                Check(!primary.IsEnabled,"交接时禁用控制");
                Capture(f,"handoff");
                var r=new Rig();
                r.Data.Busy=true;r.Data.InFlight=1;
                f.Display(r.Run(r.Look()));
                CheckAction(f,"暂停中","等待中","等待当前任务完成…",false);
                Check(!f.Part<Button>("Quit").IsEnabled,"尚未完成排空时不提前结束控制进程");
                r.Data.Busy=false;r.Data.InFlight=0;
                f.Display(r.Look());
                CheckAction(f,"释放中","释放中","正在释放显存…",false);
                r.Time+=4;
                f.Display(r.Run());
                CheckAction(f,"释放中","核对中","正在核对显存…",false);
                r.Time+=3;
                f.Display(r.Run());
                CheckAction(f,"已暂停","恢复","恢复 Basalt",true);
                Check(f.Part<Button>("Quit").IsEnabled,"核对结束后允许带暂停退出");
                f.Display(r.Run(r.Look()));
                CheckAction(f,"就绪","暂停","暂停并释放显存",true);
                File.Delete(Path.Combine(Drive,"idle-minutes.txt"));
                f.Display(new View(Mode.Draining,ActionKind.Finish,s,"仍有模型占用，请重试释放"));
                CheckAction(f,"释放中","重试释放","继续释放显存",true);
                Click(primary);
                f.Display(intent,intent.Action);
                CheckAction(f,"释放中","释放中","正在释放显存…",false);
                f.Theme(false);f.UpdateOptions(30,false);
                f.Display(new View(Mode.Offline,ActionKind.Start,null,"服务未运行，可手动启动"));
                Check(!f.Part<Button>("OpenPanel").IsEnabled && primary.IsEnabled,"离线不打开管理网页");
                Capture(f,"offline");
                Click(primary);
                f.Display(intent,intent.Action);
                CheckAction(f,"启动中","启动中","正在启动…",false);
                var pair=Multi("two");
                pair.Selected="two"; pair.Used=s.Used; pair.Total=s.Total; pair.Temperature=53;
                pair.Models=new[] { new ModelOption("qwen4-35b-a3b","unloaded",1000,65536,true),
                    new ModelOption("future-model-with-an-extra-long-friendly-name","loaded",1002,8192,false),
                    new ModelOption("example-model","failed",1001,4096,false),
                    new ModelOption("test","unloaded",1001,4096,true) };
                pair.Model=pair.Selected=pair.Models[1].Id;
                var many=new View(Mode.Ready,ActionKind.Pause,pair,"若无新请求，约 22 分钟后卸载");
                f.Display(many);
                var choose=f.Part<Button>("ModelMenu");
                var single=Multi(null);
                single.Models=new[]{single.Models[0]}; single.Selected=single.Model;
                f.Display(new View(Mode.Cold,ActionKind.Pause,single,"待命"));
                Click(choose);
                Check(intent.Target==single.Model,"单模型待命时可直接加载");
                f.Display(many);
                var list=f.Part<StackPanel>("ModelChoices");
                Click(choose);
                Capture(f,"models-light");
                Check(list.IsVisible && list.Children.Count==4 && !list.Children[1].IsEnabled &&
                    !list.Children[2].IsEnabled,"已选及失效项不可点击");
                f.Theme(true);f.Display(many);Capture(f,"models-dark");
                Check(list.IsVisible,"轮询不关闭选择器");
                Click((Button)list.Children[0]);
                Check(intent.Action==ActionKind.SelectModel && intent.Target==pair.Models[0].Id &&
                    intent.Data==pair && !list.IsVisible,"按原快照请求精确模型");
                f.Display(many,intent.Action);
                CheckAction(f,"切换中","切换中","正在切换模型…",false);
                Check(!choose.IsEnabled && !primary.IsEnabled && !f.Part<Button>("Quit").IsEnabled &&
                    f.Part<TextBlock>("PrimaryText").Text=="切换中","切换操作互锁与进度提示");
                f.Display(new View(Mode.Handoff,ActionKind.None,pair,"显卡交接中"));
                Check(!choose.IsEnabled && !list.IsVisible,"交接禁止选择模型");
                f.Display(v1);Check(!choose.IsEnabled && !f.Part<System.Windows.Shapes.Path>("ModelArrow").IsVisible &&
                    !f.Part<TextBlock>("ModelMenuLabel").IsVisible,"单模型就绪保留名称，隐藏切换入口");
                Confirmations(f);
                ModelCards(f);
                ConcurrentModelFeedback(f);
                RepeatedClick(f);
                foreach (int size in new[] {16,20,24,32,40,48})
                    using (var ready = Brand.Badge(Mode.Ready,size))
                    {
                        Check(ready.Width==size && ready.Height==size,"原生托盘尺寸 " + size);
                        CheckLogo(ready);
                    }
                foreach(Mode mode in Enum.GetValues(typeof(Mode)))
                {
                    using(var badge=Brand.Badge(mode,Brand.TrayPixels()))
                        Check(badge.Width>0 && Brand.Tooltip(new View(mode,ActionKind.None,s,"测试")).Length<=63,
                              "图标与提示 " + mode);
                }
            }
            finally { f.AllowClose=true; win.Close(); }
        }
    }
}
