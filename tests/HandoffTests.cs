using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;

namespace BasaltTray
{
    internal static partial class Tests
    {
        private static void HandoffScenarios()
        {
            string file = Path.Combine(Drive, "reservation.json");
            var json = new JavaScriptSerializer();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long ticks;
            int pid;
            using (var p = Process.GetCurrentProcess()) { ticks = p.StartTime.ToUniversalTime().Ticks; pid = p.Id; }
            double born = (ticks - new DateTime(1970, 1, 1).Ticks) / (double)TimeSpan.TicksPerSecond;
            string stamp = "101-" + ticks;
            var data = new Snapshot { Instance = stamp + "-1000", Started = 1000, Model = "first", Paused = true };
            var rec = new Dictionary<string, object> {
                { "id", Guid.NewGuid().ToString("N") }, { "worker", pid }, { "born", born },
                { "identity", new object[] {101, born, 1000} }, { "ack", true }, { "released", true },
                { "was_loaded", true }, { "lost", false }, { "reload_mib", 21575 }
            };
            Func<bool, HandoffStatus> read = held => HandoffStatus.Read(file, held, data, now);
            Action save = () => File.WriteAllText(file, json.Serialize(rec), new UTF8Encoding(false));
            Check(read(true).Phase == HandoffPhase.Managed, "仅互斥锁存在时仍礼让工作进程");
            save();
            Check(read(true).Phase == HandoffPhase.Managed && read(false).Phase == HandoffPhase.Review,
                "老记录只有活跃交接才显示由 ComfyUI 管理，遗留记录不承诺自动恢复");
            rec["return_state"] = "waiting_memory";
            rec["return_checked_at"] = now + 0.125;
            rec["free_mib"] = 20826;
            save();
            string before = File.ReadAllText(file);
            var wait = read(false);
            Check(wait.Phase == HandoffPhase.Memory && wait.MissingMiB == 749 && read(true).Phase == wait.Phase &&
                File.ReadAllText(file) == before, "MCP 采样决定缺口，轮询不修改记录，持锁与复查间隔同样显示");
            Action<string, object> reject = (key, value) => {
                object old;
                bool had = rec.TryGetValue(key, out old);
                rec[key] = value;
                save();
                Check(read(false).Phase == HandoffPhase.Review, "拒绝失效或不可信的自动归还提示 " + key);
                if (had) rec[key] = old; else rec.Remove(key);
            };
            reject("worker", -1);
            reject("born", born - 1);
            reject("identity", new object[] {101, born - 1, 1000});
            reject("identity", new object[] {101, born, 2000});
            reject("identity", new object[] {102, born, 1000});
            reject("return_checked_at", now - 31);
            reject("return_checked_at", now + 60);
            reject("return_state", "arbitrary command");
            reject("lost", true);
            reject("was_loaded", false);
            reject("released", false);
            reject("ack", false);
            reject("wake_sent", true);
            reject("free_mib", -1);
            reject("free_mib", 21575);
            reject("free_mib", "20826");
            reject("reload_mib", 0);
            save();
            data.Paused = false;
            Check(read(false).Phase == HandoffPhase.Review, "暂停已解除时不再承诺自动归还");
            data.Paused = true;
            data.SetModels(stamp, new[] {new ModelOption("first","unloaded",1000,0,false),
                new ModelOption("second","unloaded",1010,0,false)}, false);
            data.Selected = "first";
            rec["identity"] = new object[] {101, born, new Dictionary<string,int> {{"first",1000},{"second",1010}}};
            rec["model_id"] = "second";
            save();
            Check(read(false).OriginalModel == "second", "核对同一服务的完整目录并跟随原驻留模型");
            reject("model_id", "missing");
            reject("identity", new object[] {101, born, new Dictionary<string,int> {{"first",1000},{"second",1011}}});
            rec["return_state"] = "waiting_queue";
            rec["free_mib"] = null;
            save();
            Check(read(false).Phase == HandoffPhase.Queue, "日常队列有任务时不显示显存缺口");
            rec["return_state"] = "checking_queue";
            save();
            Check(read(false).Phase == HandoffPhase.Checking, "无法确认队列时独立提示");
            rec["return_state"] = "restoring";
            rec["wake_sent"] = true;
            rec["return_checked_at"] = now - 100;
            data.Paused = false;
            data.Loading = true;
            save();
            Check(read(true).Phase == HandoffPhase.Restoring && read(false).Phase == HandoffPhase.Review,
                "恢复中须有活跃互斥，适配长时间重载");
            foreach (string broken in new[] {"", "{", "null", "[]", new string(' ', 65537)})
            {
                File.WriteAllText(file, broken);
                Check(read(true).Phase == HandoffPhase.Review, "损坏、过大或未知记录一律待核对");
            }
            var r = new Rig { Occupied = true, Handoff = wait };
            r.Data.Paused = true;
            r.Data.Loaded = false;
            var v = r.Run();
            Check(v.Mode == Mode.Handoff && v.Action == ActionKind.None && !v.CanManageService && !v.CanApplyUpdate &&
                v.Detail.Contains("749 MiB") && r.Locks + r.Resumes + r.Starts + r.Loads == 0,
                "显示自动归还时仍禁用服务、切换和更新，不代发唤醒");
            r.Handoff = new HandoffStatus { Phase = HandoffPhase.Review };
            I18n.SetCurrent(UiLanguage.EnUs);
            var english = r.Engine.RelocalizeView(v);
            Check(english.Detail.Contains("749 MiB") && english.Detail.Contains("auto-resume") &&
                english.Handoff.Phase == HandoffPhase.Memory, "热切换语言保留本帧状态和缺口");
            I18n.SetCurrent(UiLanguage.ZhCn);
            Check(r.Look().Handoff.Phase == HandoffPhase.Review, "下次轮询再更新交接阶段");
        }

        private static void HandoffPreviews(Flyout f)
        {
            var s = new Snapshot { Instance="test", Model="qwen4-35b-a3b", Paused=true, EngineVersion="0.12.0",
                Used=2980, Total=24463, Temperature=61, RamUsedGiB=44.4, RamTotalGiB=63.4 };
            foreach (var language in new[] {UiLanguage.ZhCn, UiLanguage.EnUs})
            {
                I18n.SetCurrent(language);
                f.ApplyLanguage();
                f.UpdateOptions(15, true);
                f.UpdateUpgrade(new UpdateStatus { InstalledVersion="0.12.0", Phase=UpdatePhase.Idle });
                foreach (HandoffPhase phase in Enum.GetValues(typeof(HandoffPhase)))
                {
                    var info = new HandoffStatus { Phase=phase, MissingMiB=phase == HandoffPhase.Memory ? 749 : 0 };
                    var view = View.Shared(s, info);
                    foreach (bool dark in new[] {false, true})
                    {
                        f.Theme(dark);
                        f.Display(view);
                        string name = "handoff-" + phase.ToString().ToLowerInvariant() +
                            (I18n.IsEnglish ? "-en" : "-zh") + (dark ? "-dark" : "-light");
                        Capture(f, name);
                        Check(f.Part<TextBlock>("Status").Text == info.Badge &&
                            f.Part<TextBlock>("Hint").Text == info.Detail &&
                            f.Part<TextBlock>("ServiceCaption").Text == info.Caption &&
                            Brand.Tooltip(view).Contains(info.Badge) && Brand.Tooltip(view).Contains(info.Detail),
                            "交接阶段同步且文案完整 " + name);
                        Check(!f.Part<Button>("ServiceMenu").IsEnabled && !f.Part<Button>("ModelMenu").IsEnabled &&
                            f.Part<Button>("Primary").Visibility == Visibility.Collapsed, "交接时无额外操作 " + name);
                    }
                }
            }
            I18n.SetCurrent(UiLanguage.ZhCn);
            f.ApplyLanguage();
            f.UpdateOptions(30, true);
            s.Models = new[] {new ModelOption("qwen4-35b-a3b","unloaded",42,0,false),
                new ModelOption("second","unloaded",43,0,false)};
            s.Selected = "second";
            var multi = new HandoffStatus { Phase=HandoffPhase.Memory, MissingMiB=749, OriginalModel=s.Model };
            f.Display(View.Shared(s, multi));
            Check(f.Part<TextBlock>("Model").Text == "Qwen4 35B A3B" &&
                !f.Part<Button>("ModelMenu").IsEnabled, "多模型交接使用原驻留名称，不代替用户选择首选");
            Capture(f, "handoff-multi");
        }
    }
}
