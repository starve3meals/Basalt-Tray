using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Media = System.Windows.Media;
using Forms = System.Windows.Forms;

namespace BasaltTray
{
    internal static class Brand
    {
        internal const string Title = "Basalt 本地模型";
        private static string Logo { get { return Path.Combine(Paths.Root, "Basalt.ico"); } }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            internal int Left, Top, Right, Bottom;
        }

        internal static Icon Base()
        {
            try { if (File.Exists(Logo)) return new Icon(Logo, 32, 32); }
            catch (IOException) { }
            catch (ArgumentException) { }
            return (Icon)SystemIcons.Application.Clone();
        }

        [DllImport("user32.dll", SetLastError=true)]
        private static extern IntPtr CreateIconFromResourceEx(byte[] image, int length, bool isIcon,
            int version, int width, int height, int flags);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        [DllImport("user32.dll", CharSet=CharSet.Unicode)]
        private static extern IntPtr FindWindow(string className, string title);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetricsForDpi(int index, uint dpi);

        // 以任务栏所在屏幕为准。资源管理器重启或系统缺少分屏缩放接口时沿用系统小图标尺寸。
        internal static int TrayPixels()
        {
            const int SmallIconWidth = 49;
            try
            {
                IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
                uint dpi = taskbar == IntPtr.Zero ? 0 : GetDpiForWindow(taskbar);
                int size = dpi == 0 ? 0 : GetSystemMetricsForDpi(SmallIconWidth, dpi);
                if (size > 0) return size;
            }
            catch (EntryPointNotFoundException) { }
            return Forms.SystemInformation.SmallIconSize.Width;
        }

        /// <summary>
        /// 按当前任务栏实际所在显示器及停靠边缘（底/顶/左/右）计算开始菜单唤醒时的贴靠锚点。
        /// </summary>
        internal static Point TaskbarAnchor()
        {
            try
            {
                IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
                NativeRect r;
                if (taskbar != IntPtr.Zero && GetWindowRect(taskbar, out r) && r.Right > r.Left && r.Bottom > r.Top)
                {
                    var center = new Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
                    var screen = Forms.Screen.FromPoint(center);
                    var area = screen.WorkingArea;
                    bool horizontal = (r.Right - r.Left) >= (r.Bottom - r.Top);
                    if (horizontal)
                    {
                        int y = center.Y <= area.Top ? area.Top + 1 : area.Bottom - 1;
                        return new Point(area.Right - 16, y);
                    }
                    int x = center.X <= area.Left ? area.Left + 1 : area.Right - 1;
                    return new Point(x, area.Bottom - 16);
                }
            }
            catch (Exception) { }
            var fallback = Forms.Screen.PrimaryScreen.WorkingArea;
            return new Point(fallback.Right - 16, fallback.Bottom - 1);
        }

        internal static Icon Badge(Mode mode, int pixels)
        {
            Media.Color color;
            switch (mode)
            {
                case Mode.Cold: color = Media.Colors.WhiteSmoke; break;
                case Mode.Ready: color = Media.Color.FromRgb(57,223,147); break;
                case Mode.Starting:
                case Mode.Busy: color = Media.Color.FromRgb(59,157,255); break;
                case Mode.Handoff: color = Media.Color.FromRgb(186,133,255); break;
                case Mode.Draining:
                case Mode.External:
                case Mode.Paused: color = Media.Color.FromRgb(255,172,58); break;
                default: color = Media.Color.FromRgb(255,98,103); break;
            }
            // 让 Windows 解码 PNG 压缩帧。直接 DrawIcon 会在 .NET Framework 下把压缩字节当成像素。
            var visual = new Media.DrawingVisual();
            using (var source = Base())
            using (var draw = visual.RenderOpen())
            {
                var logo = Imaging.CreateBitmapSourceFromHIcon(source.Handle, System.Windows.Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(pixels,pixels));
                draw.DrawImage(logo,new System.Windows.Rect(0,0,pixels,pixels));
                double radius = Math.Round(pixels*0.45)/2;
                var center = new System.Windows.Point(pixels-radius,pixels-radius);
                draw.DrawEllipse(new Media.SolidColorBrush(Media.Color.FromRgb(25,35,49)),null,center,radius,radius);
                radius -= pixels/16.0;
                draw.DrawEllipse(new Media.SolidColorBrush(color),null,center,radius,radius);
            }
            var bitmap = new RenderTargetBitmap(pixels,pixels,96,96,Media.PixelFormats.Pbgra32);
            bitmap.Render(visual);
            // 保留边缘的透明度，避免经 GDI+ GetHicon 对半透明像素重复预乘。
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new MemoryStream())
            {
                encoder.Save(stream);
                IntPtr h = CreateIconFromResourceEx(stream.GetBuffer(),(int)stream.Length,true,0x30000,pixels,pixels,0);
                if (h == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
                try { using (var result = Icon.FromHandle(h)) return (Icon)result.Clone(); }
                finally { DestroyIcon(h); }
            }
        }

        internal static string Tooltip(View value)
        {
            string hint;
            switch (value.Mode)
            {
                case Mode.Ready: hint = value.Data.Model + " 已加载，可随时响应"; break;
                case Mode.Busy: hint = value.Data.Loading ? "正在加载模型" : "正在处理请求"; break;
                case Mode.Handoff: hint = "ComfyUI 正在使用显卡"; break;
                case Mode.Paused: hint = "模型已卸载，等待手动恢复"; break;
                default: hint = value.Detail; break;
            }
            string ver = !String.IsNullOrEmpty(value.Data.EngineVersion) ? " v" + value.Data.EngineVersion : "";
            string text = Title + ver + "  ·  " + Flyout.Label(value.Mode) + "\n" + hint;
            return text.Length <= 63 ? text : text.Substring(0,61) + "…";
        }
    }

    // 开始菜单与启动目录只管理同名、同目标、同参数的当前用户快捷方式。
    internal sealed class Shortcut
    {
        private readonly string path, argument, executable;
        private static readonly string Program = Assembly.GetExecutingAssembly().Location;
        private const string StartupKey =
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

        internal static readonly Shortcut Login = new Shortcut(
            Environment.GetFolderPath(Environment.SpecialFolder.Startup), "--login", Program);
        internal static readonly Shortcut Menu = new Shortcut(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs), "--show", Program);

        internal Shortcut(string directory, string argument, string target)
        {
            if (String.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory))
                throw new IOException("找不到本机快捷方式目录");
            path = Path.Combine(directory, Brand.Title + ".lnk");
            this.argument = argument; executable = target;
        }

        private bool Link(string name, bool create)
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            try
            {
                dynamic link = shell.CreateShortcut(name);
                try
                {
                    if (create)
                    {
                        link.TargetPath = executable;
                        link.Arguments = argument;
                        link.WorkingDirectory = Path.GetDirectoryName(executable);
                        link.Description = argument == "--login" ? "登录后静默启动，按需加载本地模型" : "打开 Basalt 托盘菜单";
                        link.IconLocation = executable + ",0";
                        link.Save();
                    }
                    return String.Equals((string)link.TargetPath, executable, StringComparison.OrdinalIgnoreCase) &&
                        (string)link.Arguments == argument;
                }
                finally { Marshal.FinalReleaseComObject(link); }
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }

        internal bool DisabledByWindows
        {
            get
            {
                var setting = Registry.GetValue(StartupKey, Path.GetFileName(path), null) as byte[];
                return argument == "--login" && setting != null && setting.Length > 0 && (setting[0] & 1) != 0;
            }
        }

        internal bool Exists
        {
            get
            {
                if (!File.Exists(path)) return false;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || !Link(path, false))
                    throw new IOException("同名快捷方式已被占用");
                return true;
            }
        }

        internal void Set(bool enabled)
        {
            if (enabled && DisabledByWindows) throw new InvalidOperationException("系统已禁用此启动项");
            if (Exists == enabled) return;
            if (enabled)
            {
                string parent = Path.GetDirectoryName(path);
                Directory.CreateDirectory(parent);
                string temp = Path.Combine(parent, "Basalt-" + Guid.NewGuid().ToString("N") + ".lnk");
                try
                {
                    if (!Link(temp,true) || !Link(temp,false)) throw new IOException("无法核对快捷方式");
                    File.Move(temp,path);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            else File.Delete(path);
            if (Exists != enabled) throw new IOException("快捷方式未生效");
        }

        internal static void Install()
        {
            bool hadMenu = Menu.Exists;
            bool hadLogin = Login.Exists;
            try
            {
                if (!hadMenu) Menu.Set(true);
                Login.Set(true);
            }
            catch
            {
                if (!hadLogin && Login.Exists) Login.Set(false);
                if (!hadMenu && Menu.Exists) Menu.Set(false);
                throw;
            }
        }
    }

    internal sealed class TrayIcon : IDisposable
    {
        private readonly Forms.NotifyIcon icon = new Forms.NotifyIcon();
        private Icon image;
        private Mode? badge;
        private int lastPixels;

        internal TrayIcon(Action<Point> open)
        {
            icon.MouseClick += (sender,e) => {
                if (e.Button == Forms.MouseButtons.Left || e.Button == Forms.MouseButtons.Right)
                    open(Forms.Cursor.Position);
            };
            Update(new View(Mode.Starting,ActionKind.None,null,"正在核对服务状态…"));
            icon.Visible = true;
        }

        internal void Update(View v)
        {
            int size = Brand.TrayPixels();
            if (badge != v.Mode || image == null || lastPixels != size)
            {
                var previous = image;
                image = Brand.Badge(v.Mode,size);
                icon.Icon = image;
                badge = v.Mode;
                lastPixels = size;
                if (previous != null) previous.Dispose();
            }
            string tip = Brand.Tooltip(v);
            if (icon.Text != tip) icon.Text = tip;
        }

        /// <summary>移除本程序的托盘图标并归还本机句柄，不操作 Basalt 进程。</summary>
        public void Dispose()
        {
            icon.Visible = false; icon.Dispose();
            if (image != null) image.Dispose();
        }
    }
}
