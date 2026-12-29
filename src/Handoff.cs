using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace BasaltTray
{
    /// <summary>交接期间的展示阶段。所有阶段都沿用同一组只读限制。</summary>
    internal enum HandoffPhase { Managed, Memory, Gpu, Model, Queue, Checking, Restoring, Review }

    /// <summary>从 MCP 的交接快照生成提示。任何读取或验证结果都不能授予显卡控制权。</summary>
    internal struct HandoffStatus
    {
        internal HandoffPhase Phase;
        internal int MissingMiB;       // 仅旧版 MCP 明确按显存差额等待时展示，单位 MiB。
        internal string OriginalModel; // 多模型目录中已核对的原驻留模型别名，未确认时为空。

        internal string Badge
        {
            get
            {
                switch (Phase)
                {
                    case HandoffPhase.Memory: return I18n.T("等待显存", "Waiting for VRAM");
                    case HandoffPhase.Gpu: return I18n.T("等待显卡", "GPU busy");
                    case HandoffPhase.Model: return I18n.T("等待加载", "Load pending");
                    case HandoffPhase.Queue: return I18n.T("等待队列", "Queue busy");
                    case HandoffPhase.Checking: return I18n.T("核对队列", "Checking queue");
                    case HandoffPhase.Restoring: return I18n.T("恢复中", "Resuming");
                    case HandoffPhase.Review: return I18n.T("待核对", "Check handoff");
                    default: return I18n.T("由 ComfyUI 管理", "ComfyUI Handoff");
                }
            }
        }

        internal string Caption
        {
            get { return Phase == HandoffPhase.Managed ? I18n.T("显卡交接中", "GPU handoff") : Badge; }
        }

        internal string Detail
        {
            get
            {
                switch (Phase)
                {
                    case HandoffPhase.Memory:
                        string gap = MissingMiB.ToString(CultureInfo.InvariantCulture) + " MiB";
                        return I18n.T("显存还差 " + gap + "，充足后自动恢复", "Needs " + gap + " more to auto-resume");
                    case HandoffPhase.Gpu:
                        return I18n.T("显卡可用后自动恢复原模型", "Will resume when the GPU is free");
                    case HandoffPhase.Model:
                        return I18n.T("服务已恢复，等待加载原模型", "Service resumed, model load pending");
                    case HandoffPhase.Queue:
                        return I18n.T("ComfyUI 队列空闲后再检查显卡", "Waiting for the ComfyUI queue to clear");
                    case HandoffPhase.Checking:
                        return I18n.T("正在确认 ComfyUI 队列是否空闲", "Checking the ComfyUI queue status");
                    case HandoffPhase.Restoring:
                        return I18n.T("正在恢复原模型", "Restoring the previous model");
                    case HandoffPhase.Review:
                        return I18n.T("请在 ComfyUI-MCP 中核对显卡交接", "Check the GPU handoff in ComfyUI-MCP");
                    default:
                        return I18n.T("交接完成后可操作 Basalt", "Controls return after the handoff");
                }
            }
        }

        private static object Value(Dictionary<string, object> data, string key)
        {
            object value;
            return data.TryGetValue(key, out value) ? value : null;
        }

        private static double Seconds(object value)
        {
            return value is decimal || value is double || value is long || value is int
                ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : Double.NaN;
        }

        private static bool SameStart(long ticks, object born)
        {
            double unix = (ticks - new DateTime(1970, 1, 1).Ticks) / (double)TimeSpan.TicksPerSecond;
            return Math.Abs(unix - Seconds(born)) < 0.01;
        }

        // 只核对本次补载留下的失败摘要，不显示或保存 Basalt 错误正文。
        private static bool SameRefusal(ModelOption target, Dictionary<string, object> data)
        {
            var expected = Value(data, "retry_error_sha256") as string;
            if (String.IsNullOrWhiteSpace(target.Error) || String.IsNullOrEmpty(expected)) return false;
            using (var sha = SHA256.Create())
            {
                var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(target.Error.Trim()));
                return BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant() == expected;
            }
        }

        private static bool SameService(Snapshot s, Dictionary<string, object> data, out string original)
        {
            original = null;
            var id = Value(data, "identity") as IList;
            var stamp = s.Instance.Split(new[] {'-'}, 3);
            long ticks;
            if (id == null || id.Count != 3 || !(id[0] is int) || stamp.Length != 3 ||
                stamp[0] != id[0].ToString() || !Int64.TryParse(stamp[1], out ticks) || !SameStart(ticks, id[1]))
                return false;
            if (!s.Multiple)
                return s.Started > 0 && Seconds(id[2]) == s.Started &&
                    (!data.ContainsKey("model_id") || (!String.IsNullOrEmpty(s.Model) &&
                        String.Equals(s.Model, Value(data, "model_id") as string, StringComparison.Ordinal)));
            var catalog = id[2] as Dictionary<string, object>;
            if (catalog == null || catalog.Count != s.Models.Length) return false;
            foreach (var model in s.Models)
                if (model.Created <= 0 || Seconds(Value(catalog, model.Id)) != model.Created) return false;
            var target = s.Find(Value(data, "model_id") as string);
            if (target == null) return false;
            string state = Value(data, "return_state") as string;
            if (target.State == "failed" && ((state != "waiting_model" && state != "restoring") ||
                !SameRefusal(target, data))) return false;
            if (state == "waiting_model" && target.State != "failed" && data.ContainsKey("retry_error_sha256"))
                return false;
            original = target.Id;
            return true;
        }

        /// <summary>只读一次有限长度的记录，允许 MCP 在读取期间原子替换。超时、进程退出或身份不符时提示核对。</summary>
        internal static HandoffStatus Read(string path, bool locked, Snapshot s, long now)
        {
            var review = new HandoffStatus { Phase = HandoffPhase.Review };
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    return review;
                const int limit = 65536;
                byte[] bytes;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long length = stream.Length;
                    if (length <= 0 || length > limit) return review;
                    using (var reader = new BinaryReader(stream)) bytes = reader.ReadBytes((int)length);
                    if (bytes.Length != length) return review;
                }
                var json = new JavaScriptSerializer { MaxJsonLength = limit, RecursionLimit = 8 };
                var data = json.DeserializeObject(new UTF8Encoding(false, true).GetString(bytes)) as Dictionary<string, object>;
                if (data == null || !(Value(data, "worker") is int) || !Object.Equals(Value(data, "lost"), false))
                    return review;
                using (var worker = Process.GetProcessById((int)data["worker"]))
                    if (!SameStart(worker.StartTime.ToUniversalTime().Ticks, Value(data, "born")) || worker.HasExited)
                        return review;

                var result = new HandoffStatus();
                if (!SameService(s, data, out result.OriginalModel)) return review;
                if (!data.ContainsKey("return_state"))
                    return locked && !Object.Equals(Value(data, "wake_sent"), true) ? result : review;
                string state = data["return_state"] as string;
                double age = now - Seconds(Value(data, "return_checked_at"));
                if (!(age >= -2 && age <= (state == "restoring" ? 360 : 30)) ||
                    !Object.Equals(Value(data, "ack"), true) || !Object.Equals(Value(data, "released"), true) ||
                    !Object.Equals(Value(data, "was_loaded"), true) || s.Held) return review;
                if (state == "restoring" && locked && Object.Equals(Value(data, "wake_sent"), true))
                {
                    result.Phase = HandoffPhase.Restoring;
                    return result;
                }
                if (s.Loaded || s.Active) return review;
                if (state == "waiting_model")
                {
                    // 多模型服务已接受唤醒。原权重仍未就绪，不把开放接单当成交接完成。
                    if (s.Paused || !s.Multiple || !Object.Equals(Value(data, "wake_sent"), true)) return review;
                    var model = s.Find(result.OriginalModel);
                    if (model.State != "unloaded" && model.State != "failed") return review;
                    result.Phase = HandoffPhase.Model;
                    return result;
                }
                if (!s.Paused || data.ContainsKey("wake_sent")) return review;
                if (state == "waiting_gpu") result.Phase = HandoffPhase.Gpu;
                else if (state == "waiting_memory")
                {
                    if (!(Value(data, "reload_mib") is int) || !(Value(data, "free_mib") is int)) return review;
                    int floor = (int)data["reload_mib"], free = (int)data["free_mib"];
                    if (free < 0 || floor <= free) return review;
                    result.MissingMiB = floor - free;
                    result.Phase = HandoffPhase.Memory;
                }
                else if (state == "waiting_queue") result.Phase = HandoffPhase.Queue;
                else if (state == "checking_queue") result.Phase = HandoffPhase.Checking;
                else return review;
                return result;
            }
            catch (FileNotFoundException) { return locked ? new HandoffStatus() : review; }
            catch (DirectoryNotFoundException) { return locked ? new HandoffStatus() : review; }
            catch (Exception) { return review; } // 记录不可读或进程已退出时，仍保持交接锁定。
        }
    }
}
