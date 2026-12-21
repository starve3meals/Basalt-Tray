using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace BasaltTray
{
    internal static class Brand
    {
        internal const string Title = "Basalt 本地模型";
        private const string Logo = Paths.Root + @"\Basalt.ico";

        internal static Icon Base()
        {
            try { if (File.Exists(Logo)) return new Icon(Logo, 32, 32); }
            catch (IOException) { }
            catch (ArgumentException) { }
            return (Icon)SystemIcons.Application.Clone();
        }

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        internal static Icon Badge(Mode mode)
        {
            Color color;
            switch (mode)
            {
                case Mode.Cold: color = Color.WhiteSmoke; break;
                case Mode.Ready: color = Color.FromArgb(57,223,147); break;
                case Mode.Starting:
                case Mode.Busy: color = Color.FromArgb(59,157,255); break;
                case Mode.Handoff: color = Color.FromArgb(186,133,255); break;
                case Mode.Draining:
                case Mode.External:
                case Mode.Paused: color = Color.FromArgb(255,172,58); break;
                default: color = Color.FromArgb(255,98,103); break;
            }
            using (var source = Base())
            using (var bmp = new Bitmap(32,32))
            {
                using (var g = Graphics.FromImage(bmp))
                using (var dot = new SolidBrush(color))
                using (var edge = new SolidBrush(Color.FromArgb(25,35,49)))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawIcon(source, new Rectangle(0,0,30,30));
                    g.FillEllipse(edge, 17,17,15,15);
                    g.FillEllipse(dot, 19,19,11,11);
                }
                IntPtr h = bmp.GetHicon();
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
            string text = Title + "  ·  " + Flyout.Label(value.Mode) + "\n" + hint;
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
            if (badge != v.Mode)
            {
                var previous = image;
                image = Brand.Badge(v.Mode);
                icon.Icon = image;
                badge = v.Mode;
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
