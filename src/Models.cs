using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace BasaltTray
{
    // 对应 Basalt /v1/status 的 models 行。Created 属于这个模型服务，不是整个进程。
    internal sealed class ModelOption
    {
        internal readonly string Id, State, Error, DefaultEffort;
        internal readonly long Created, Context;
        internal readonly bool Image, Video;
        internal readonly string[] ReasoningEfforts;
        internal ModelOption(string id, string state, long created, long context, bool image,
            bool video = false, string error = null, string[] reasoningEfforts = null, string defaultEffort = null)
        {
            Id=id; State=state; Created=created; Context=context; Image=image; Video=video; Error=error;
            ReasoningEfforts = reasoningEfforts ?? new string[0];
            DefaultEffort = String.IsNullOrWhiteSpace(defaultEffort) ? null : defaultEffort.Trim();
        }

        internal bool Available { get { return State=="unloaded" || State=="loaded"; } }
    }

    internal sealed partial class Snapshot
    {
        internal double RamUsedGiB = Double.NaN, RamTotalGiB;
        internal bool ConfigChanged;
        internal string[] UnregisteredPacks = new string[0];
        internal bool HasRam
        {
            get
            {
                return RamTotalGiB > 0 && !Double.IsInfinity(RamTotalGiB) &&
                    RamUsedGiB >= 0 && RamUsedGiB <= RamTotalGiB;
            }
        }
        internal ModelOption[] Models = new ModelOption[0];
        // 首选来自本地目录。null 表示还未核对，空串才表示用户确实没有首选。
        internal string Selected;
        internal bool Multiple { get { return Models.Length > 1; } }
        internal ModelOption Find(string id) { return Array.Find(Models, m => m.Id == id); }

        internal bool CanChoose(string id)
        {
            if (!Online || Active || Paused) return false;
            var choice = Find(id);
            return choice != null && choice.Available && (choice.State != "loaded" || id != Selected);
        }

        // 使用完整目录标识实例。多模型时，卸载后顶层 model 和 started 会切回第一项。
        internal void SetModels(string stamp, ModelOption[] rows, bool multiResident)
        {
            if (rows.Length == 0 || rows.Select(m=>m.Id).Distinct(StringComparer.Ordinal).Count()!=rows.Length)
                throw new InvalidDataException(I18n.T("模型列表为空或重名", "Model list is empty or contains duplicate IDs"));
            Models = rows;
            if (Multiple)
            {
                if (multiResident)
                    throw new InvalidDataException(I18n.T("仅支持单模型驻留", "Only single-model VRAM residency is supported"));
                // 暂停记录不能随模型数量增长。保留进程标识，用定长摘要核对完整有序目录。
                var ids = new JavaScriptSerializer().Serialize(rows.Select(m=>new {m.Id,m.Created}).ToArray());
                using (var sha = SHA256.Create())
                    Instance = stamp + "-" + Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(ids)));
            }
            Starting |= rows.Any(m=>m.State=="starting");
            Loading |= rows.Any(m=>m.State=="loading");
            if (Loading || Starting) return;
            var top = Find(Model);
            // 顶层状态与列表分两次采样。换模交界时只等待下一次采样，禁止基于混合快照执行操作。
            if (top==null || top.Created!=Started || (top.State=="loaded")!=Loaded ||
                rows.Count(m=>m.State=="loaded")!=(Loaded ? 1 : 0))
                throw new InvalidDataException(I18n.T("模型状态不一致", "Inconsistent model residency state"));
        }
    }

    internal sealed partial class LocalStore
    {
        private string cachedModelsJson;
        private string cachedSelected;
        private DateTime cachedModelsWriteUtc;

        // 持久化的选择与当前显存驻留分离。文件仅含公开的模型能力，使用同目录原子替换供 OpenCode 读取。
        internal void SyncModels(Snapshot data, string choice=null)
        {
            if (data.Models.Length==0 || data.Starting) return;
            var path = Path.Combine(directory,"models.json");
            var json = new JavaScriptSerializer();
            string previous = null;
            string selected = "";
            bool exists = File.Exists(path);
            if (exists)
            {
                DateTime writeUtc = File.GetLastWriteTimeUtc(path);
                if (cachedModelsJson != null && writeUtc == cachedModelsWriteUtc)
                {
                    previous = cachedModelsJson;
                    selected = cachedSelected;
                }
                else
                {
                    previous = File.ReadAllText(path);
                    var old = json.Deserialize<Dictionary<string,object>>(previous);
                    if (old==null || !old.ContainsKey("version") || !Equals(old["version"],1) ||
                        !old.ContainsKey("selected") || !(old["selected"] is string))
                        throw new InvalidDataException(I18n.T("本地选模记录无效", "Invalid local model selection record"));
                    selected = (string)old["selected"];
                    cachedModelsJson = previous;
                    cachedSelected = selected;
                    cachedModelsWriteUtc = writeUtc;
                }
            }
            else
            {
                cachedModelsJson = null;
                cachedSelected = null;
            }
            // 加载中只读已有首选，供同一轮加载结束后的状态复核使用，不发布过渡中的目录。
            if (data.Loading) { data.Selected=selected; return; }
            if (choice!=null) selected=choice;
            else if (selected.Length==0 && data.Models.Length==1 && data.Models[0].Available)
                selected=data.Models[0].Id;
            var models = data.Models.Select(m => new {
                id=m.Id, context=m.Context, image=m.Image, video=m.Video,
                reasoning=m.ReasoningEfforts, defaultEffort=m.DefaultEffort, available=m.Available
            }).ToArray();
            var next = json.Serialize(new {version=1,selected,models});
            if (previous!=next)
            {
                Save(path,next);
                cachedModelsJson = next;
                cachedSelected = selected;
                cachedModelsWriteUtc = File.GetLastWriteTimeUtc(path);
            }
            data.Selected = selected;
        }
    }
}
