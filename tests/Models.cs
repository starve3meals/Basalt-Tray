using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace BasaltTray
{
    internal static partial class Tests
    {
        private static Snapshot Multi(string active, Action<Dictionary<string,object>> change=null)
        {
            var items = new[] {
                new { id="one", created=1000, status=new { value=active=="one" ? "loaded" : "unloaded" },
                      context_length=65536, architecture=new { input_modalities=new[] {"text","image"} } },
                new { id="two", created=1002, status=new { value=active=="two" ? "loaded" : "unloaded" },
                      context_length=8192, architecture=new { input_modalities=new[] {"text"} } }
            };
            var info=new { service="basalt", model=active??"one", started=active=="two" ? 1002 : 1000,
                loaded=active!=null, loading=false, models=items, activity=new {in_flight=0} };
            var json=new JavaScriptSerializer();
            var raw = json.Deserialize<Dictionary<string,object>>(json.Serialize(info));
            if (change!=null) change(raw);
            return Basalt.Parse(raw,"123-456");
        }

        private static Rig Models(string loaded)
        {
            var r=new Rig();
            var s=Multi(loaded);
            r.Data.Instance=s.Instance; r.Data.Models=s.Models; r.Data.Model=s.Model; r.Data.Loaded=s.Loaded;
            r.AfterUnload=()=> { r.SetResident(null); r.Data.Last=950; r.Data.Requests=15; };
            return r;
        }

        private static void ModelScenarios()
        {
            foreach (var value in new object[] { null, "?", -1, 30000, true })
            {
                var partial = Multi(null, d => d["machine"] = new Dictionary<string,object> {
                    { "gpu", new Dictionary<string,object> { { "total_mib",24576 }, { "used_mib",value } } }
                });
                Check(!partial.HasMemory,"缺失、无效或越界读数不能当作显存空闲");
            }
            Check(Multi(null,d => d["machine"] = new Dictionary<string,object> {
                { "gpu", new Dictionary<string,object> { { "total_mib",24576 }, { "used_mib",0 } } }
            }).HasMemory,"真实零占用与读数缺失可区分");
            Check(!Multi("one",d=>d.Remove("loading")).Active,"有完整模型状态时允许省略顶层 loading");
            Check(Multi(null,d=>{
                d.Remove("loading");
                var rows=(System.Collections.IList)d["models"];
                var row=(Dictionary<string,object>)rows[0];
                ((Dictionary<string,object>)row["status"])["value"]="loading";
            }).Active,"顶层缺省仍识别模型加载中");
            Reject<InvalidDataException>(()=>Multi("one",d=>d["loading"]="false"),"loading 存在时须为布尔值");
            var first=Multi("one"); var second=Multi("two");
            Check(first.Instance==second.Instance && first.Instance==Multi(null).Instance &&
                first.Find("one").Image && !first.Find("two").Image && second.Find("two").Context==8192,
                "模型启动时间不同，按同一进程目录识别，能力按各自模型读取");
            Reject<InvalidDataException>(()=>first.SetModels("p",new[]{first.Models[0],first.Models[0]},false),"同名模型拒绝");
            Reject<InvalidDataException>(()=>Multi(null).SetModels("p",second.Models,false),"混合状态不控制");
            Reject<InvalidDataException>(()=>Multi("two").SetModels("p",second.Models,true),"非单卡策略不接管");
            var many = Models(null);
            var catalog = new ModelOption[30];
            for(int i=0;i<catalog.Length;i++)
                catalog[i]=new ModelOption(new String('<',509)+i.ToString("D3"),i==29 ? "loaded":"unloaded",1000+i,8192,false);
            many.Data.Model=catalog[29].Id; many.Data.Started=catalog[29].Created; many.Data.Loaded=true;
            many.Data.SetModels("123-456",catalog,false);
            string signature=many.Data.Instance;
            Check(signature.Length<100 && many.Run(many.Look()).Mode==Mode.Draining &&
                many.Store.Owner.Model==catalog[0].Id,"大量长别名及最坏转义下暂停凭据可读取");
            many.Time+=3; many.Restart();
            Check(many.Run(many.Look()).Mode==Mode.Cold && many.Resumes==1,"长目录重启可恢复");
            catalog[17]=new ModelOption(catalog[17].Id,"unloaded",5000,8192,false);
            many.Data.Model=catalog[29].Id; many.Data.Loaded=true;
            many.Data.SetModels("123-456",catalog,false);
            Check(many.Data.Instance!=signature,"未驻留的服务创建时间变化也能识别");
            var r=Models("one");
            var choice=r.Look().Choose("two");
            Check(r.Run(choice).Mode==Mode.Ready && r.Loads==1 && r.Unloads==0 && r.Data.Model=="two",
                "持锁按别名切换，不先卸载");
            r.Run(choice);r.Run(r.Look().Choose("two"));
            Check(r.Loads==1 && r.Look().Data.Selected=="two","重复操作幂等");
            r.Restart();r.SetResident("one");
            Check(r.Look().Data.Selected=="two","单次显式请求不会修改首选");
            r.Run(r.Look().Choose("one"));
            Check(r.Loads==1 && r.Look().Data.Selected=="one","已加载项可直接改为首选");
            r=Models(null);
            Check(r.Run(r.Look().Choose("two")).Data.Selected=="two" && r.Loads==1,"待命时手动加载");
            r.Time+=1799;r.Run();
            Check(r.Unloads==0,"切换后重新计时");
            r.Time++;r.Run();
            Check(r.Unloads==1 && r.Look().Data.Selected=="two","空闲卸载保留选择");
            foreach(var change in new Action<Rig>[] { a=>a.Data.Busy=true, a=>a.Data.Loading=true,
                a=>a.Data.Paused=true, a=>a.Data.Held=true, a=>a.Data.Starting=true, a=>a.Data.Requests++,
                a=>a.Occupied=true, a=>a.Data.Instance="new", a=>a.SetResident("two"),
                a=>a.Data.Models=Array.FindAll(a.Data.Models,m=>m.Id!="two") })
            {
                r=Models("one");choice=r.Look().Choose("two");
                r.OnLock=()=>change(r);
                r.Run(choice);
                Check(r.Loads==0 && r.Unloads==0,"锁内状态、请求或目录变化拒绝切换");
            }
            r=Models("one");r.Refuse=true;
            Check(r.Run(r.Look().Choose("two")).Mode==Mode.Handoff && r.Loads==0,"MCP 占锁禁止切换");
            r=Models("one");r.Run(r.Look().Choose("missing"));
            Check(r.Loads==0,"未知模型不提交");
            r=Models("one");r.AfterLoad=()=>r.SetResident("one");
            r.Run(r.Look().Choose("one"));
            Check(r.Run(r.Look().Choose("two")).Mode==Mode.Fault && r.Look().Data.Selected=="one","确认失败保留原选择");
            r=Models("two");
            Check(r.Run(r.Look()).Mode==Mode.Draining && r.Store.Owner.Model=="one","卸载非首模型后核对首项活动");
            r.Time+=3; r.Restart();
            Check(r.Run(r.Look()).Mode==Mode.Cold && r.Resumes==1,"重开后仍可恢复自己的多模型暂停");
            r=Models("two");r.Run(r.Look());r.Data.Requests++;
            Check(r.Look().Mode==Mode.External && r.Store.Owner==null,"归属变化不恢复");
            r=Models("two");r.TakeOver=true;
            Check(r.Run(r.Look()).Mode==Mode.External && r.Store.Owner==null,"多模型重启后不继承暂停");
            File.Delete(Path.Combine(Drive,"models.json"));
            File.Delete(Path.Combine(Drive,"idle-minutes.txt"));
        }
    }
}
