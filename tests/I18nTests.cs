using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace BasaltTray
{
    internal sealed class CctorOrderProbe : MarshalByRefObject
    {
        public string VerifyPathsDoesNotTriggerI18n()
        {
            string prev = Environment.GetEnvironmentVariable("BASALT_LANG");
            try
            {
                Environment.SetEnvironmentVariable("BASALT_LANG", "zh-CN");
                int port = Paths.Port; // 第一时间触发全新 AppDomain 的 Paths..cctor（严禁连带触发 I18n..cctor）
                string langFile = Path.Combine(Paths.Home, "language.txt");
                string cfgFile = Path.Combine(Paths.Home, "paths.json");
                if (File.Exists(langFile) || File.Exists(cfgFile))
                    return port > 0 ? "EXISTING:" + LanguageTag.Code(I18n.Current) : "BAD";
                Environment.SetEnvironmentVariable("BASALT_LANG", "en-US");
                return port.ToString() + ":" + LanguageTag.Code(I18n.Current);
            }
            finally
            {
                Environment.SetEnvironmentVariable("BASALT_LANG", prev);
            }
        }
    }

    internal static partial class Tests
    {
        private static void I18nResolutionAndShortcutScenarios(string sandbox)
        {
            // 1. 系统语言自动识别：zh* 默认简体中文，其余国际语种默认 English
            Check(I18n.DetectSystemLanguage("zh-CN") == UiLanguage.ZhCn &&
                I18n.DetectSystemLanguage("zh-TW") == UiLanguage.ZhCn &&
                I18n.DetectSystemLanguage("zh-Hans") == UiLanguage.ZhCn &&
                I18n.DetectSystemLanguage("en-US") == UiLanguage.EnUs &&
                I18n.DetectSystemLanguage("ja-JP") == UiLanguage.EnUs &&
                I18n.DetectSystemLanguage("de-DE") == UiLanguage.EnUs &&
                I18n.DetectSystemLanguage("") == UiLanguage.EnUs,
                "系统语言自动判定：zh* 默认简体中文，其他国际语种默认 English");

            // 2. 完整优先级：language.txt > paths.json(language) > BASALT_LANG > System UI Culture
            Check(I18n.ResolveInitialLanguage(null, null, null, "fr-FR") == UiLanguage.EnUs &&
                I18n.ResolveInitialLanguage(null, null, "zh-CN", "fr-FR") == UiLanguage.ZhCn &&
                I18n.ResolveInitialLanguage(null, "en-US", "zh-CN", "zh-CN") == UiLanguage.EnUs &&
                I18n.ResolveInitialLanguage("zh", "en-US", "en", "en-US") == UiLanguage.ZhCn &&
                I18n.ResolveInitialLanguage("invalid-tag", "en", "zh", "zh-CN") == UiLanguage.EnUs,
                "语言解析优先级：language.txt > paths.json > BASALT_LANG > 系统语言");

            PathSettings ps = Paths.ParsePathSettings("// JSONC\n{\"language\":\"en\"}", k => null);
            Check(ps.Language == "en-US", "paths.json 支持解析可选 language 字段");

            // 验证隔离 AppDomain 下生产真实入口顺序（先触发 Paths..cctor 再访问 I18n.Current）绝无循环 .cctor（CRITICAL-1）
            AppDomain isolated = AppDomain.CreateDomain("I18nCctorProbe", null, AppDomain.CurrentDomain.SetupInformation);
            try
            {
                var probe = (CctorOrderProbe)isolated.CreateInstanceAndUnwrap(
                    typeof(CctorOrderProbe).Assembly.FullName, typeof(CctorOrderProbe).FullName);
                string probeRes = probe.VerifyPathsDoesNotTriggerI18n();
                Check(probeRes.EndsWith(":en-US", StringComparison.Ordinal) ||
                    probeRes.StartsWith("EXISTING:", StringComparison.Ordinal),
                    "全新 AppDomain 先触发 Paths..cctor 绝不反向提前触发 I18n..cctor: " + probeRes);
            }
            finally { AppDomain.Unload(isolated); }

            var store = new LocalStore(Path.Combine(sandbox, "store"));
            Check(store.SavedLanguage == null, "未设置语言偏好时 SavedLanguage 为空");
            store.SaveLanguage(UiLanguage.EnUs);
            Check(store.SavedLanguage == UiLanguage.EnUs, "SaveLanguage 原子保存并回读 en-US");
            store.SaveLanguage(UiLanguage.ZhCn);
            Check(store.SavedLanguage == UiLanguage.ZhCn, "SaveLanguage 原子覆盖更新为 zh-CN");

            // 3. 快捷方式兼容迁移测试（C-4）：新建使用 Basalt Tray.lnk，原地兼容旧版「Basalt 本地模型.lnk」
            string linkDir = Path.Combine(sandbox, "links");
            Directory.CreateDirectory(linkDir);
            string selfExe = System.Reflection.Assembly.GetExecutingAssembly().Location;

            // 先手工创建旧版「Basalt 本地模型.lnk」模拟 v1.4.0 老用户升级
            string legacyLnk = Path.Combine(linkDir, Brand.LegacyChineseShortcutName + ".lnk");
            string primaryLnk = Path.Combine(linkDir, Brand.PrimaryShortcutName + ".lnk");
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            try
            {
                dynamic lnk = shell.CreateShortcut(legacyLnk);
                try
                {
                    lnk.TargetPath = selfExe;
                    lnk.Arguments = "--login";
                    lnk.WorkingDirectory = Path.GetDirectoryName(selfExe);
                    lnk.Save();
                }
                finally { Marshal.FinalReleaseComObject(lnk); }
            }
            finally { Marshal.FinalReleaseComObject(shell); }

            var loginLink = new Shortcut(linkDir, "--login", selfExe);
            I18n.SetCurrent(UiLanguage.EnUs);
            Check(loginLink.Exists && File.Exists(legacyLnk) && !File.Exists(primaryLnk),
                "切换到英文界面时原地识别既有合法的旧中文快捷方式，不丢自启状态且不制造双份快捷方式");
            loginLink.Set(true);
            Check(loginLink.Exists && File.Exists(legacyLnk) && !File.Exists(primaryLnk),
                "已有合法旧快捷方式时 Set(true) 幂等保留");
            loginLink.Set(false);
            Check(!loginLink.Exists && !File.Exists(legacyLnk) && !File.Exists(primaryLnk),
                "关闭自启动时干净移除旧中文快捷方式");
            loginLink.Set(true);
            Check(loginLink.Exists && File.Exists(primaryLnk) && !File.Exists(legacyLnk),
                "新创建快捷方式统一使用国际通用名称 Basalt Tray.lnk");
            loginLink.Set(false);

            // 反例回归（HIGH-1）：当目录内存在指向无关目标的旧名「Basalt 本地模型.lnk」时，不阻断正式 Basalt Tray.lnk 创建与移除，亦不误删他人文件
            dynamic shellForeign = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            try
            {
                dynamic lnkForeign = shellForeign.CreateShortcut(legacyLnk);
                try
                {
                    lnkForeign.TargetPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                    lnkForeign.Arguments = "/c echo foreign";
                    lnkForeign.Save();
                }
                finally { Marshal.FinalReleaseComObject(lnkForeign); }
            }
            finally { Marshal.FinalReleaseComObject(shellForeign); }

            Check(!loginLink.Exists, "无关程序的旧中文同名文件不被认领且不抛异常阻断");
            loginLink.Set(true);
            Check(loginLink.Exists && File.Exists(primaryLnk) && File.Exists(legacyLnk),
                "存在无关旧名文件时仍可正常创建正式 Basalt Tray.lnk");
            loginLink.Set(false);
            Check(!loginLink.Exists && !File.Exists(primaryLnk) && File.Exists(legacyLnk),
                "关闭自启动时仅移除本程序 Basalt Tray.lnk，绝不抛异常亦不误删无关旧名文件");
            File.Delete(legacyLnk);

            // 4. Win32 NotifyIcon Tooltip 63 字符上限在中英文全 Mode + 超长模型名下均严格安全（C-5）
            var longSnap = new Snapshot {
                Instance = "1-2-3",
                Model = "deepseek-r1-distill-qwen-32b-abliterated-nvfp4-ultra-long-alias",
                EngineVersion = "0.11.0",
                Loaded = true
            };
            foreach (UiLanguage lang in new[] { UiLanguage.ZhCn, UiLanguage.EnUs })
            {
                I18n.SetCurrent(lang);
                foreach (Mode mode in Enum.GetValues(typeof(Mode)))
                {
                    var v = new View(mode, ActionKind.None, longSnap,
                        I18n.T("超长状态详情文本测试", "Very long status detail description for tooltip bounds test"));
                    string tip = Brand.Tooltip(v);
                    Check(!String.IsNullOrEmpty(tip) && tip.Length <= 63,
                        "Tooltip 长度不越界 (" + I18n.Code(lang) + "/" + mode + "): len=" + tip.Length);
                }
            }
        }

        private static void I18nHotSwitchAndEnglishRenderScenarios(string sandbox)
        {
            Directory.CreateDirectory(Path.Combine(Dir, "previews"));
            I18n.SetCurrent(UiLanguage.ZhCn);

            // 验证 Controller / UpdateCoordinator / TraySelfUpdater 在途状态即时重本地化（C-3）
            var rig = new Rig();
            rig.Time = 1480;
            rig.Data.Model = "qwen4-35b-a3b";
            rig.Data.EngineVersion = "0.11.0";
            rig.Data.Loaded = true;
            rig.Data.Used = 22630;
            rig.Data.Total = 24463;
            rig.Data.Temperature = 54;
            rig.Data.RamUsedGiB = 39.4;
            rig.Data.RamTotalGiB = 63.4;

            View zhReady = rig.Engine.Step();
            Check(zhReady.Detail.Contains("分钟后自动卸载"), "中文态初始倒计时文案");

            var upCoord = new UpdateCoordinator(new StubTrayUpdateEnv(new byte[0], new byte[0]), sandbox, sandbox);
            var trayCoord = new TraySelfUpdater(new StubTrayUpdateEnv(new byte[0], new byte[0]), sandbox, "1.5.0",
                System.Reflection.Assembly.GetExecutingAssembly().Location);

            // 验证失败态、暂缓态与 Mode.Fault 故障态热切换语言无残留（HIGH-2）
            I18n.SetCurrent(UiLanguage.ZhCn);
            View faultZh = View.Error(I18n.T("无法确认服务状态，暂不操作，稍后自动重试",
                "Cannot verify service status; retrying automatically"));
            string warnZh = I18n.T("本地服务鉴权未通过", "Local service authentication failed") + "：invalid token";
            trayCoord.BeginCheck(); // 空 manifest 触发解析失败进入 TrayUpdatePhase.Failed
            WaitTrayPhase(trayCoord, TrayUpdatePhase.Failed);
            Check(trayCoord.Snapshot().Message.Contains("检查托盘更新未完成"), "中文态记录自更新失败提示");

            I18n.SetCurrent(UiLanguage.EnUs);
            View faultEn = rig.Engine.RelocalizeView(faultZh);
            string warnEn = I18n.RelocalizeText(warnZh);
            trayCoord.Relocalize();
            Check(faultEn.Detail == "Cannot verify service status; retrying automatically" &&
                warnEn == "Local service authentication failed: invalid token" &&
                trayCoord.Snapshot().Message.Contains("Tray update check failed"),
                "热切换至英文后，Mode.Fault、带后缀 API 警告与 TraySelfUpdater 失败态全部即时重本地化无中文残留");
            trayCoord.Dismiss();
            I18n.SetCurrent(UiLanguage.ZhCn);

            var f = new Flyout();
            var win = f.Window;
            win.ShowActivated = false;
            win.Topmost = false;
            win.Opacity = 0; win.Left = -5000; win.Top = -5000;
            try
            {
                string curVer = TraySelfUpdater.CurrentAssemblyDisplayVersion();
                f.Theme(false);
                f.UpdateOptions(30, true);
                f.UpdateUpgrade(new UpdateStatus { InstalledVersion = "0.11.0", Phase = UpdatePhase.Idle });
                f.UpdateTraySelf(new TrayUpdateStatus { CurrentVersion = curVer, Phase = TrayUpdatePhase.Idle });
                f.Display(zhReady);
                win.Show();
                win.UpdateLayout();
                double zhBaseHeight = win.ActualHeight;

                Check(f.Part<TextBlock>("BrandTitle").Text == "Basalt" &&
                    f.Part<TextBlock>("OpenPanelLabel").Text == "管理台" &&
                    AutomationProperties.GetName(f.Part<Button>("OpenPanel")) == "打开 Basalt 管理页面" &&
                    f.Part<TextBlock>("LangBtnText").Text == "EN" &&
                    f.Part<TextBlock>("VramLabel").Text == "整卡显存" &&
                    f.Part<TextBlock>("RamPercent").Text == "62%" &&
                    f.Part<TextBlock>("FooterVersion").Text == "Basalt Tray · v" + curVer,
                    "中文态主卡右上显示管理台胶囊、页脚微胶囊显示 EN 且版本号为 v" + curVer);

                // 刷新 v1.6.0 中文版预览图（带页脚 [EN] 微胶囊）
                Keyboard.ClearFocus();
                Capture(f, "light");
                f.Theme(true);
                Capture(f, "dark");
                f.Theme(false);

                // 绑定真实热切换回调（模拟 App.OnToggleLanguage）
                f.ToggleLanguage += () => {
                    I18n.Toggle();
                    upCoord.Relocalize();
                    trayCoord.Relocalize();
                    View reloc = rig.Engine.RelocalizeView(zhReady);
                    f.ApplyLanguage();
                    f.Display(reloc);
                };

                // 单击页脚版本号右侧 [EN] 微胶囊 -> 即时无重启切换至纯英文界面
                Click(f.Part<Button>("LangBtn"));
                win.UpdateLayout();
                double enBaseHeight = win.ActualHeight;

                Check(I18n.Current == UiLanguage.EnUs &&
                    f.Part<TextBlock>("BrandTitle").Text == "Basalt" &&
                    f.Part<TextBlock>("OpenPanelLabel").Text == "Console" &&
                    AutomationProperties.GetName(f.Part<Button>("OpenPanel")) == "Open Basalt Console" &&
                    f.Part<TextBlock>("LangBtnText").Text == "中" &&
                    f.Part<TextBlock>("VramLabel").Text == "GPU VRAM" &&
                    f.Part<TextBlock>("RamLabel").Text == "Host RAM" &&
                    f.Part<TextBlock>("IdleMenuLabel").Text == "Auto-Unload When Idle" &&
                    f.Part<TextBlock>("Interval").Text == "30 min" &&
                    f.Part<TextBlock>("AutorunLabel").Text == "Launch at Sign-In" &&
                    f.Part<TextBlock>("ServiceMenuLabel").Text == "Basalt Service" &&
                    f.Part<TextBlock>("UpdateMenuLabel").Text == "Basalt Engine Update" &&
                    f.Part<TextBlock>("QuitText").Text == "Quit Tray" &&
                    f.Part<TextBlock>("Hint").Text.Contains("Auto-unloads in ~"),
                    "点击页脚 [EN] 后全界面与在途倒计时瞬间切换为纯正英文，零残留旧语种");

                Check(Math.Abs(enBaseHeight - zhBaseHeight) < 0.5,
                    "中英热切换保持主菜单 4 行基准高度零膨胀 (" + zhBaseHeight + " vs " + enBaseHeight + ")");

                // 像素级几何防截断与防碰撞核验（无顶栏主卡眉栏 + 双列 Bento 硬件小卡 + 页脚版本旁语言胶囊）
                Check(Bounds(f.Part<Grid>("Readings"), win).Top >= Bounds(f.Part<Border>("Card"), win).Bottom + 4 &&
                    Math.Abs(Bounds(f.Part<TextBlock>("Used"), win).Top - Bounds(f.Part<TextBlock>("RamUsed"), win).Top) < 0.5 &&
                    Bounds(f.Part<TextBlock>("VramLabel"), win).Right <= Bounds(f.Part<StackPanel>("Heat"), win).Left &&
                    Bounds(f.Part<TextBlock>("RamLabel"), win).Right <= Bounds(f.Part<TextBlock>("RamPercent"), win).Left,
                    "双列 Bento 硬件小卡与主卡独立分层、左右等高对齐且标签与温度/百分比零截断");
                Check(Bounds(f.Part<TextBlock>("BrandTitle"), win).Right < Bounds(f.Part<Border>("StatusPill"), win).Left &&
                    Bounds(f.Part<Border>("StatusPill"), win).Right + 8 <= Bounds(f.Part<Button>("OpenPanel"), win).Left,
                    "主卡眉栏品牌、着色状态胶囊与右上 Console 快捷胶囊间距充裕");
                Check(Bounds(f.Part<Button>("TrayUpdateBtn"), win).Right <= Bounds(f.Part<Button>("LangBtn"), win).Left &&
                    Bounds(f.Part<Button>("LangBtn"), win).Right + 8 < Bounds(f.Part<Button>("Quit"), win).Left,
                    "页脚版本号、语言切换微胶囊与右侧退出按钮零重叠");

                // 捕获英文版日常浅色与深色高清实拍图（供 README.en.md 使用）
                Keyboard.ClearFocus();
                Capture(f, "en-light");
                f.Theme(true);
                Capture(f, "en-dark");

                // 英文版配置变更 + 新权重发现实拍图（浅色）
                f.Theme(false);
                var cfgSnap = new Snapshot {
                    Instance = "srv-en", Model = "qwen4-35b-a3b", EngineVersion = "0.11.0",
                    Loaded = true, Used = 22016, Total = 24463, Temperature = 54,
                    RamUsedGiB = 37.5, RamTotalGiB = 63.4,
                    ConfigChanged = true,
                    UnregisteredPacks = new[] { "DeepSeek-R1-NVFP4.basalt" }
                };
                f.UpdateUpgrade(new UpdateStatus { InstalledVersion = "0.11.0", Phase = UpdatePhase.UpToDate });
                f.Display(new View(Mode.Ready, ActionKind.Pause, cfgSnap, "Auto-unloads in ~18 min"));
                Click(f.Part<Button>("ServiceMenu"));
                Keyboard.ClearFocus();
                Capture(f, "en-config-light");

                // 刷新中文版同场景 v1.5.0 实拍图
                I18n.SetCurrent(UiLanguage.ZhCn);
                f.ApplyLanguage();
                f.UpdateUpgrade(new UpdateStatus { InstalledVersion = "0.11.0", Phase = UpdatePhase.UpToDate });
                f.Display(new View(Mode.Ready, ActionKind.Pause, cfgSnap, "约 18 分钟后自动卸载"));
                Keyboard.ClearFocus();
                Capture(f, "light-v150-config");

                // 英文版一键回滚确认实拍图（深色）
                I18n.SetCurrent(UiLanguage.EnUs);
                f.ApplyLanguage();
                f.Theme(true);
                f.Display(new View(Mode.Ready, ActionKind.Pause, cfgSnap, "Auto-unloads in ~18 min"));
                f.UpdateUpgrade(new UpdateStatus {
                    InstalledVersion = "0.11.0",
                    TargetVersion = "0.10.0",
                    RollbackVersion = "0.10.0",
                    RollbackBackupDir = @"D:\Basalt\backups\v0.10.0-before-0.11.0-20261225-120000",
                    Phase = UpdatePhase.ConfirmingRollback,
                    Message = "Stop service and roll back Basalt to backup v0.10.0?"
                });
                Click(f.Part<Button>("UpdateMenu"));
                Keyboard.ClearFocus();
                Capture(f, "en-rollback-dark");

                // 刷新中文版一键回滚 v1.5.0 实拍图
                I18n.SetCurrent(UiLanguage.ZhCn);
                f.ApplyLanguage();
                f.Display(new View(Mode.Ready, ActionKind.Pause, cfgSnap, "约 18 分钟后自动卸载"));
                f.UpdateUpgrade(new UpdateStatus {
                    InstalledVersion = "0.11.0",
                    TargetVersion = "0.10.0",
                    RollbackVersion = "0.10.0",
                    RollbackBackupDir = @"D:\Basalt\backups\v0.10.0-before-0.11.0-20261225-120000",
                    Phase = UpdatePhase.ConfirmingRollback,
                    Message = "确认停机并将 Basalt 回退至备份版本 v0.10.0？"
                });
                Keyboard.ClearFocus();
                Capture(f, "dark-v150-rollback");

                // 英文版托盘原位热自更新实拍图（深色）
                I18n.SetCurrent(UiLanguage.EnUs);
                f.ApplyLanguage();
                PressEscape(win); // 退出 ConfirmingRollback
                PressEscape(win); // 收起 UpdateMenu 抽屉
                f.UpdateUpgrade(new UpdateStatus { InstalledVersion = "0.11.0", Phase = UpdatePhase.Idle });
                f.Display(rig.Engine.RelocalizeView(zhReady));
                f.UpdateTraySelf(new TrayUpdateStatus {
                    CurrentVersion = curVer,
                    TargetVersion = "1.7.0",
                    TargetBytes = 115782,
                    Phase = TrayUpdatePhase.Available,
                    Message = "Tray v1.7.0 ready · 113 KB\nZero-downtime tray update"
                });
                Keyboard.ClearFocus();
                Capture(f, "en-self-update-dark");

                // 刷新中文版托盘原位热自更新 v1.6.0 实拍图
                I18n.SetCurrent(UiLanguage.ZhCn);
                f.ApplyLanguage();
                f.Display(rig.Engine.RelocalizeView(zhReady));
                f.UpdateTraySelf(new TrayUpdateStatus {
                    CurrentVersion = curVer,
                    TargetVersion = "1.7.0",
                    TargetBytes = 115782,
                    Phase = TrayUpdatePhase.Available,
                    Message = "发现托盘新版本 v1.7.0 · 113 KB\n热更新全程不中断模型服务"
                });
                Keyboard.ClearFocus();
                Capture(f, "dark-v150-self-update");

                // 英文版恢复风险内嵌确认框无碰撞、防误触热区隔离、无界测量零截断（HIGH-1）与升级在途互锁（HIGH-2）
                I18n.SetCurrent(UiLanguage.EnUs);
                f.ApplyLanguage();
                f.UpdateTraySelf(new TrayUpdateStatus {
                    CurrentVersion = curVer, TargetVersion = "1.7.0", TargetBytes = 115782,
                    Phase = TrayUpdatePhase.Available, Message = "Tray v1.7.0 ready"
                });
                var extPaused = new View(Mode.External, ActionKind.Resume, cfgSnap,
                    "Paused externally, confirm to take over");
                f.Display(extPaused);
                win.UpdateLayout();
                Rect enPrimaryArea = Bounds(f.Part<Button>("Primary"), win);
                Click(f.Part<Button>("Primary"));
                win.UpdateLayout();
                Check(f.Part<Grid>("Question").IsVisible &&
                    f.Part<Grid>("Readings").IsVisible &&
                    !f.Part<Button>("TrayUpdateBtn").IsEnabled &&
                    !f.Part<Button>("TrayUpdateAction").IsEnabled &&
                    f.Part<TextBlock>("QuestionText").Text == "External pause" &&
                    !enPrimaryArea.IntersectsWith(Bounds(f.Part<Button>("ConfirmResume"), win)) &&
                    Bounds(f.Part<TextBlock>("QuestionText"), win).Right <
                    Bounds(f.Part<Button>("ConfirmResume"), win).Left &&
                    Bounds(f.Part<Button>("ConfirmResume"), win).Right <
                    Bounds(f.Part<Button>("CancelResume"), win).Left,
                    "英文恢复确认框避开原 Resume 按钮热区、锁定托盘自更新入口，且三段零碰撞");

                // 逐一核验英文全部风险分支下 QuestionSubHint 渲染无省略截断（DesiredWidth <= ActualWidth）
                var noMemSnap = new Snapshot { Instance = "srv-en-nomem", Model = "qwen4-35b-a3b", Paused = true,
                    Used = Double.NaN, Total = Double.NaN };
                View[] riskViews = new[] {
                    extPaused,
                    new View(Mode.External, ActionKind.Resume, noMemSnap, "Paused externally"),
                    new View(Mode.Paused, ActionKind.Resume, cfgSnap, "Low VRAM") {
                        Receipt = new Claim { Since = 10, Before = 23000, After = 1000 }
                    },
                    new View(Mode.Paused, ActionKind.Resume, noMemSnap, "Unknown VRAM") {
                        Receipt = new Claim { Since = 11 }
                    },
                    new View(Mode.Paused, ActionKind.Resume, cfgSnap, "No release log") {
                        Receipt = new Claim { Since = 12 }
                    }
                };
                foreach (View rv in riskViews)
                {
                    if (f.Part<Grid>("Question").IsVisible) PressEscape(win);
                    f.Display(rv);
                    win.UpdateLayout();
                    Rect rvPrimary = Bounds(f.Part<Button>("Primary"), win);
                    Click(f.Part<Button>("Primary"));
                    win.UpdateLayout();
                    var sub = f.Part<TextBlock>("QuestionSubHint");
                    var probeSub = new TextBlock {
                        Text = sub.Text, FontFamily = win.FontFamily, FontSize = sub.FontSize, FontWeight = sub.FontWeight
                    };
                    probeSub.Measure(new Size(Double.PositiveInfinity, Double.PositiveInfinity));
                    Check(f.Part<Grid>("Question").IsVisible &&
                        !rvPrimary.IntersectsWith(Bounds(f.Part<Button>("ConfirmResume"), win)) &&
                        probeSub.DesiredSize.Width <= sub.ActualWidth + 0.25,
                        "英文确认副提示零渲染截断且热区隔离: [" + sub.Text + "] " +
                        probeSub.DesiredSize.Width.ToString("0.00") + " <= " + sub.ActualWidth.ToString("0.00"));
                }

                // 验证托盘自更新进入 Applying 时立即收起 asking 确认框（HIGH-2）
                Check(f.Part<Grid>("Question").IsVisible, "前置处于确认态");
                f.UpdateTraySelf(new TrayUpdateStatus {
                    CurrentVersion = curVer, TargetVersion = "1.7.0", Phase = TrayUpdatePhase.Applying,
                    Message = "Restarting tray…"
                });
                win.UpdateLayout();
                Check(!f.Part<Grid>("Question").IsVisible && !f.Part<Button>("LangBtn").IsEnabled,
                    "托盘热自更新切换期间自动撤销未决恢复确认并锁定全局入口");
                f.UpdateTraySelf(new TrayUpdateStatus { CurrentVersion = curVer, Phase = TrayUpdatePhase.Idle });

                // 验证先 Display(多模型就绪) 再 UpdateUpgrade(Applying) 时全局与 ModelMenu 同步上锁（HIGH-2）
                var multiEn = new Snapshot {
                    Instance = "srv-multi-en", Model = "qwen4-35b-a3b", Selected = "qwen4-35b-a3b",
                    Loaded = true, Used = 12000, Total = 24463,
                    Models = new[] {
                        new ModelOption("qwen4-35b-a3b", "loaded", 1000, 32768, true),
                        new ModelOption("qwen3-8b", "unloaded", 1001, 8192, false)
                    }
                };
                f.Display(new View(Mode.Ready, ActionKind.Pause, multiEn, "Ready"));
                Check(f.Part<Button>("ModelMenu").IsEnabled && f.Part<Button>("OpenPanel").IsEnabled,
                    "常规多模型就绪态允许切模与打开管理台");
                f.UpdateUpgrade(new UpdateStatus {
                    InstalledVersion = "0.11.0", TargetVersion = "0.12.0", Phase = UpdatePhase.Applying
                });
                win.UpdateLayout();
                Check(!f.Part<Button>("ModelMenu").IsEnabled && !f.Part<Button>("OpenPanel").IsEnabled &&
                    !f.Part<Button>("Primary").IsEnabled && !f.Part<Button>("Quit").IsEnabled &&
                    !f.Part<Button>("IdleMenu").IsEnabled && !f.Part<Button>("Autorun").IsEnabled &&
                    !f.Part<Button>("LangBtn").IsEnabled,
                    "引擎二进制切换期间同步锁定多模型切换菜单及全部全局控件");
                f.UpdateUpgrade(new UpdateStatus { InstalledVersion = "0.11.0", Phase = UpdatePhase.Idle });

                var pausedKeepQuit = new View(Mode.Paused, ActionKind.Resume, cfgSnap, "Model unloaded");
                f.Display(pausedKeepQuit);
                f.UpdateTraySelf(new TrayUpdateStatus {
                    CurrentVersion = curVer,
                    TargetVersion = "1.7.0",
                    TargetBytes = 115782,
                    Phase = TrayUpdatePhase.Available,
                    Message = "Tray v1.7.0 ready"
                });
                win.UpdateLayout();
                Check(f.Part<TextBlock>("FooterVersion").Text == "v" + curVer &&
                    f.Part<TextBlock>("QuitText").Text == "Keep Paused & Quit" &&
                    Bounds(f.Part<Button>("LangBtn"), win).Right + 6 < Bounds(f.Part<Button>("Quit"), win).Left,
                    "页脚在暂停长退出文案与更新徽标并发时自动收敛版本前缀，确保语言微胶囊与退出按钮零挤压");
            }
            finally
            {
                I18n.SetCurrent(UiLanguage.ZhCn);
                f.AllowClose = true;
                win.Close();
            }
        }

        private static void I18nSuite()
        {
            string sandbox = Path.Combine(Drive, "i18n-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sandbox);
            try
            {
                I18nResolutionAndShortcutScenarios(sandbox);
                I18nHotSwitchAndEnglishRenderScenarios(sandbox);
            }
            finally
            {
                I18n.SetCurrent(UiLanguage.ZhCn);
                if (Directory.Exists(sandbox))
                {
                    try { Directory.Delete(sandbox, true); }
                    catch (IOException) { }
                }
            }
        }
    }
}
