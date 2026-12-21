using System;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
            Check(w==380 && h>350 && h<=600, "菜单尺寸 " + name + " " + w + " × " + h);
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

        private static void CheckAction(Flyout f, string status, string caption, bool enabled)
        {
            var button=f.Part<Button>("Primary");
            Check(f.Part<TextBlock>("Status").Text==status &&
                f.Part<TextBlock>("PrimaryText").Text==caption &&
                AutomationProperties.GetName(button)==caption && button.IsEnabled==enabled,
                "状态、按钮与读屏同步 " + status + " " + caption);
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
            var s = new Snapshot { Model="qwen4-35b-a3b", Instance="test", Loaded=true, Temperature=54, Used=22647, Total=24463 };
            var v1 = new View(Mode.Ready,ActionKind.Pause,s,"若无新请求，约 22 分钟后卸载");
            var v2 = new View(Mode.Paused,ActionKind.Resume,new Snapshot {
                    Instance="test",Model=s.Model, Paused=true, Used=2180,Total=24463, Temperature=44 },
                    "已释放约 20.0 GiB · 等待手动恢复");
            var v3 = new View(Mode.Handoff,ActionKind.None,new Snapshot {
                    Instance="test",Model=s.Model, Paused=true, Used=18200,Total=24463,Temperature=68 },
                    "ComfyUI 正在接管显卡，等待交接完成");
            try
            {
                f.Theme(false);f.UpdateOptions(30,true);
                f.Display(v1);win.Show();
                Check(!win.ShowInTaskbar && !win.ShowActivated,"无任务栏窗口");
                var primary=f.Part<Button>("Primary");
                CheckAction(f,"就绪","暂停并释放显存",true);
                Capture(f,"light");
                Click(primary);
                Check(intent==v1,"主操作保留原意图");
                f.Display(v1,intent.Action);
                CheckAction(f,"暂停中","正在暂停…",false);
                Check(!f.Part<TextBlock>("Hint").Text.Contains("分钟"),"暂停时不显示旧倒计时");
                Check(!primary.IsEnabled && !f.Part<Button>("Quit").IsEnabled,"操作互锁");
                Capture(f,"light-pausing");
                f.Theme(true);f.UpdateOptions(30,true);
                CheckAction(f,"暂停中","正在暂停…",false);
                Capture(f,"dark-pausing");
                f.Theme(false);f.UpdateOptions(30,true);
                f.Display(v1);
                CheckAction(f,"就绪","暂停并释放显存",true);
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
                CheckAction(f,"已暂停","恢复 Basalt",true);
                Check(f.Part<TextBlock>("QuitText").Text=="保持暂停并退出托盘" &&
                       f.Part<TextBlock>("Notice").Text=="恢复后可能立即加载模型，请确保显存充足。","暂停提示与退出文案");
                Capture(f,"dark-paused");
                f.Theme(false);f.UpdateOptions(30,true);
                Capture(f,"light-paused");
                f.Theme(true);f.UpdateOptions(30,true);
                Click(primary);
                f.Display(v2,intent.Action);
                CheckAction(f,"恢复中","正在恢复…",false);
                Check(!f.Part<TextBlock>("Hint").Text.Contains("等待手动恢复") &&
                    !f.Part<Border>("NoticeBox").IsVisible,"恢复时清除旧提示");
                Check(f.Part<TextBlock>("QuitText").Text=="退出托盘" && !f.Part<Button>("Quit").IsEnabled,
                    "恢复过程中不再提示保持暂停且禁止退出");
                Capture(f,"dark-resuming");
                f.Theme(false);f.UpdateOptions(30,true);
                CheckAction(f,"恢复中","正在恢复…",false);
                Capture(f,"light-resuming");
                f.Theme(true);f.UpdateOptions(30,true);
                f.Display(View.Error("操作未确认，正在重新核对服务状态"));
                CheckAction(f,"需检查","控制暂不可用",false);
                f.Display(v1);Capture(f,"dark");
                CheckAction(f,"就绪","暂停并释放显存",true);
                f.Display(v3);
                Check(!primary.IsEnabled,"交接时禁用控制");
                Capture(f,"handoff");
                var r=new Rig();
                r.Data.Busy=true;r.Data.InFlight=1;
                f.Display(r.Run(r.Look()));
                CheckAction(f,"暂停中","等待当前任务完成…",false);
                Check(!f.Part<Button>("Quit").IsEnabled,"尚未完成排空时不提前结束控制进程");
                r.Data.Busy=false;r.Data.InFlight=0;
                f.Display(r.Look());
                CheckAction(f,"释放中","正在释放显存…",false);
                r.Time+=4;
                f.Display(r.Run());
                CheckAction(f,"释放中","正在核对显存…",false);
                r.Time+=3;
                f.Display(r.Run());
                CheckAction(f,"已暂停","恢复 Basalt",true);
                Check(f.Part<Button>("Quit").IsEnabled,"核对结束后允许带暂停退出");
                f.Display(r.Run(r.Look()));
                CheckAction(f,"就绪","暂停并释放显存",true);
                File.Delete(Path.Combine(Drive,"idle-minutes.txt"));
                f.Display(new View(Mode.Draining,ActionKind.Finish,s,"仍有模型占用，请重试释放"));
                CheckAction(f,"释放中","继续释放显存",true);
                Click(primary);
                f.Display(intent,intent.Action);
                CheckAction(f,"释放中","正在释放显存…",false);
                f.Theme(false);f.UpdateOptions(30,false);
                f.Display(new View(Mode.Offline,ActionKind.Start,null,"服务未运行，可手动启动"));
                Check(!f.Part<Button>("OpenPanel").IsEnabled && primary.IsEnabled,"离线不打开管理网页");
                Capture(f,"offline");
                Click(primary);
                f.Display(intent,intent.Action);
                CheckAction(f,"启动中","正在启动…",false);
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
                CheckAction(f,"切换中","正在切换模型…",false);
                Check(!choose.IsEnabled && !primary.IsEnabled && !f.Part<Button>("Quit").IsEnabled &&
                    f.Part<TextBlock>("PrimaryText").Text=="正在切换模型…","切换操作互锁与进度提示");
                f.Display(new View(Mode.Handoff,ActionKind.None,pair,"显卡交接中"));
                Check(!choose.IsEnabled && !list.IsVisible,"交接禁止选择模型");
                f.Display(v1);Check(!choose.IsVisible,"单模型就绪维持简洁");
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
