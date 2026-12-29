using System;
using System.IO;

namespace BasaltTray
{
    // 同一对象模拟接口与互斥协议，任何未持锁的写入都让测试失败。
    internal static partial class Tests
    {
        private sealed class Rig : IService, IGuard, IDisposable
        {
            internal readonly Snapshot Data = new Snapshot {
                Instance = "server-A", Model = "example", Loaded = true, Last = 1000, Requests = 2,
                Used = 2000, Total = 24576, Temperature = 55
            };
            internal readonly LocalStore Store;
            internal long Time = 1100;
            internal Controller Engine;
            internal bool Occupied, Refuse, FailPause, FailResume, Stuck, TakeOver, DropNextRead;
            internal int Pauses, Starts, Resumes, Unloads, Locks, Delays, Loads, Stops;
            internal string DiskVersion = "0.10.0";
            internal Action AfterLoad, AfterUnload, OnStart, AfterStart;
            internal Action<bool> BeforeStart;
            internal long? Used = 22000;
            private bool held;
            internal Action OnLock, DuringCounters, DuringPause;
            internal Rig()
            {
                Store = new LocalStore(Drive);
                Store.Owner = null;
                Store.Minutes = 30;
                Restart();
            }
            internal void Restart() { Engine = new Controller(this,this,Store,()=>Time); }
            internal View Run(View press=null) { return Engine.Step(press); }
            internal View Look() { return Engine.Step(null,false,true); }
            public bool Reserved { get { return Occupied; } }
            internal HandoffStatus Handoff = new HandoffStatus();
            /// <summary>返回测试设置的交接快照，不访问本机交接文件。</summary>
            public HandoffStatus Describe(Snapshot data, long now) { return Handoff; }
            public IDisposable TryAcquire()
            {
                Locks++;
                if (Refuse) return null;
                if (held) throw new InvalidOperationException("重复获取显卡锁");
                held = true;
                if (OnLock != null) OnLock();
                return this;
            }
            public void Dispose() { held=false; }
            private void RequireLock(Snapshot s)
            {
                if (!held || Occupied || (s != null && Data.Instance!=s.Instance)) throw new InvalidOperationException("无锁写入");
            }
            public string InstalledVersion() { return DiskVersion; }
            public Snapshot Read()
            {
                if (DropNextRead) { DropNextRead=false; throw new IOException("回执后的查询中断"); }
                return new Snapshot {Instance=Data.Instance,Model=Data.Model,EngineVersion=Data.EngineVersion,
                    VisionWarning=Data.VisionWarning,Started=Data.Started,Models=Data.Models,
                    Loaded=Data.Loaded,Busy=Data.Busy,Loading=Data.Loading,Starting=Data.Starting,InFlight=Data.InFlight,
                    Held=Data.Held,Paused=Data.Paused,Last=Data.Last,Requests=Data.Requests,
                    Used=Data.Used,Total=Data.Total,Temperature=Data.Temperature,
                    RamUsedGiB=Data.RamUsedGiB,RamTotalGiB=Data.RamTotalGiB};
            }
            public long? Dedicated(Snapshot s)
            {
                if (DuringCounters!=null) { var f=DuringCounters;DuringCounters=null;f(); }
                return Used;
            }
            public void Stop(Snapshot s)
            {
                RequireLock(s); Stops++;
                Data.Instance = ""; Data.Loaded = false; Data.Paused = false;
            }
            public Snapshot Start(bool requireNew = false)
            {
                RequireLock(null); Starts++;
                if (BeforeStart != null) BeforeStart(requireNew);
                if (requireNew && Data.Online) throw new InvalidOperationException("已有其他服务启动");
                if (Delays>0) Basalt.WaitForBinding(()=>{RequireLock(null);return --Delays==0;},ms=>false,5000);
                if (OnStart != null) OnStart();
                var launched = Read();
                if (AfterStart != null) AfterStart();
                return launched;
            }
            public void Load(Snapshot s, string id)
            {
                RequireLock(s); Loads++;
                SetResident(id);
                if (AfterLoad!=null) AfterLoad();
            }
            internal void SetResident(string id)
            {
                Data.Model=id ?? Data.Models[0].Id;
                Data.Loaded=id!=null;
                Data.Models=Array.ConvertAll(Data.Models,m=>new ModelOption(m.Id,
                    id==m.Id ? "loaded" : "unloaded",m.Created,m.Context,m.Image));
            }
            public void Unload(Snapshot s)
            {
                RequireLock(s); Unloads++;
                Data.Loaded=false;
            }
            public string Pause(Snapshot s)
            {
                RequireLock(s); Pauses++;
                if (DuringPause!=null) { var f=DuringPause;DuringPause=null;f(); }
                Data.Paused=true;
                if (FailPause) throw new IOException("故障演练");
                if (Data.Busy || Stuck) return "busy";
                Data.Loaded=false;
                Used=0;
                if (AfterUnload!=null) AfterUnload();
                if (TakeOver) Data.Instance="server-B";
                return s.Loaded ? "unloaded" : "not loaded";
            }
            public void Resume(Snapshot s)
            {
                RequireLock(s); Resumes++;
                if (FailResume) throw new IOException("恢复通信故障");
                Data.Paused=false; Data.Held=false; Data.Loaded=!Data.Multiple;
            }
        }

        private static View PauseAndMeasure(Rig r)
        {
            r.Run(r.Look());
            r.Time += 3;
            return r.Run();
        }

        private static void ResumeScenarios()
        {
            var r = new Rig();
            var paused = PauseAndMeasure(r);
            Check(paused.Risk==ResumeRisk.None && paused.ReleasedMiB==22000,"单模型核对本次进程释放量");
            r.Data.Used = r.Data.Total - paused.ReleasedMiB;
            Check(r.Look().Risk==ResumeRisk.None,"可用量恰好等于释放量时不多问");
            r.Data.Used++;
            var low = r.Run(paused);
            Check(low.Risk==ResumeRisk.LowMemory && r.Resumes==0,"排队后可用显存不足不发恢复");
            Check(r.Run(low).Mode==Mode.Paused && !low.Confirmed && r.Resumes==0,"未确认不能绕过提醒");
            var confirmed = low.ConfirmResume();
            Check(!low.Confirmed && confirmed.Confirmed && confirmed.SamePause(low),"确认与轮询结果隔离");
            r.OnLock = () => r.Data.Used = Double.NaN;
            var unknown = r.Run(confirmed);
            Check(unknown.Risk==ResumeRisk.UnknownMemory && r.Resumes==0,"持锁后风险类别变化须重新确认");
            Check(r.Run(unknown.ConfirmResume()).Mode==Mode.Ready && r.Resumes==1,"读数未知仍可手动确认恢复");
            r.Run(confirmed);
            Check(r.Resumes==1,"过期确认不重复恢复");

            foreach (double previous in new[] { 9000.0, Double.NaN })
            foreach (bool afterLock in new[] { false,true })
            {
                r = new Rig();
                r.Data.Used = previous;
                var click = PauseAndMeasure(r).ConfirmResume();
                if (afterLock) r.OnLock = () => r.Data.Used = 2000;
                else r.Data.Used = 2000;
                Check(click.Risk!=ResumeRisk.None && r.Run(click).Mode==Mode.Ready && r.Resumes==1,
                    "已确认后显存变充足仍执行一次恢复 " + click.Risk + (afterLock ? " 锁内" : " 排队"));
                r.Run(click);
                Check(r.Resumes==1,"已执行的确认不能再次使用");
            }

            r = new Rig();
            paused = PauseAndMeasure(r);
            r.OnLock = () => r.Data.Used = 9000;
            low = r.Run(paused);
            Check(low.Risk==ResumeRisk.LowMemory && r.Resumes==0,"持锁后再读一次可用量");
            r.OnLock = () => r.Occupied = true;
            Check(r.Run(low.ConfirmResume()).Mode==Mode.Handoff && r.Resumes==0,"手动确认不能绕过显卡交接");
            r.Occupied = false;
            r.OnLock = () => {
                var other = r.Store.Owner;
                other.Since++;
                r.Store.Owner = other;
            };
            Check(r.Run(low.ConfirmResume()).Mode==Mode.Paused && r.Resumes==0,"相同进程的另一次暂停不能复用确认");
            r.OnLock = null;
            Check(r.Run(r.Look().ConfirmResume()).Mode==Mode.Ready && r.Resumes==1,"当前暂停可单独核准");

            r = new Rig();
            r.Used = null;
            var noEstimate = PauseAndMeasure(r);
            Check(noEstimate.Risk==ResumeRisk.UnknownRelease && noEstimate.ReleasedMiB==0 &&
                r.Run(noEstimate).Mode==Mode.Paused && r.Resumes==0,"无计量基线不伪造模型占用");
            Check(r.Run(noEstimate.ConfirmResume()).Mode==Mode.Ready && r.Resumes==1,"无计量仍可确认");
            r = Models("two");
            r.Data.Used = Double.NaN;
            paused = PauseAndMeasure(r);
            Check(paused.ReleasedMiB>0 && paused.Risk==ResumeRisk.None &&
                r.Run(paused).Mode==Mode.Cold && r.Resumes==1 && r.Loads==0,"多模型回待命不拿上一模型估算，不触发加载");
            File.Delete(Path.Combine(Drive,"models.json"));
        }

        private static void Scenarios()
        {
            var st=new LocalStore(Drive);
            Check(st.Minutes==30,"默认时长");
            foreach (int choice in LocalStore.Choices)
            {
                st.Minutes=choice;
                Check(new LocalStore(Drive).Minutes==choice,"重开保留 " + choice);
            }
            Reject<ArgumentOutOfRangeException>(()=>st.Minutes=-1,"非法时长");
            var r=new Rig();r.Time=2799;
            Check(r.Run().Mode==Mode.Ready && r.Locks==0,"1799 秒保持，轮询不抢锁");
            r.Time++;
            Check(r.Look().Mode==Mode.Ready && r.Locks==0,"只读查询不执行");
            Check(r.Run().Mode==Mode.Cold && r.Unloads==1 && !r.Data.Paused,"1800 秒执行普通卸载");
            r.Data.Loaded=true;
            Check(r.Run().Mode==Mode.Ready && r.Unloads==1,"下次已加载不立刻再卸载");
            r.Time+=1800;r.Store.Minutes=0;r.Run();
            Check(r.Unloads==1,"从不卸载");

            r=new Rig(); r.Data.Last=0;r.Time=9999;
            Check(r.Run().Mode==Mode.Ready,"缺少最后时间时从发现开始");
            r.Time+=1800;r.Data.Busy=true;
            Check(r.Run().Mode==Mode.Busy && r.Unloads==0,"忙碌不卸载");
            r.Data.Busy=false;
            Check(r.Run().Mode==Mode.Ready && r.Unloads==0,"忙碌结束重新计时");
            r.Data.Held=true;
            Check(r.Run().Mode==Mode.External && r.Look().Action==ActionKind.Resume &&
                r.Look().Risk==ResumeRisk.ExternalOwner && r.Run(r.Look()).Mode==Mode.External && r.Resumes==0,
                "外部休眠不自动唤醒，未确认点击不误发恢复");
            Check(r.Run(r.Look().ConfirmResume()).Mode==Mode.Ready && r.Resumes==1,"显式确认后可手动唤醒外部休眠");
            r=new Rig();r.Time=9500;r.Data.Loading=true;
            Check(r.Run().Mode==Mode.Busy && r.Unloads==0,"加载不卸载");
            r=new Rig();r.Time=9500;r.Data.Starting=true;
            Check(r.Run().Mode==Mode.Starting && r.Unloads==0,"启动期间不操作");
            r=new Rig();r.Time=3000;r.OnLock=()=>r.Data.Requests++;
            r.Run();Check(r.Unloads==0,"卸载前有新请求");
            r=new Rig();r.Time=3000;r.OnLock=()=>r.Data.Busy=true;
            r.Run();Check(r.Unloads==0,"检查后开始推理");
            r=new Rig();r.Time=3000;r.OnLock=()=>r.Occupied=true;
            Check(r.Run().Mode==Mode.Handoff && r.Unloads==0,"锁内出现占用记录");

            r=new Rig();r.Data.Instance="";
            r.Delays=3;
            var start=r.Run();
            Check(start.Mode==Mode.Offline && r.Starts==0,"离线不自拉起");
            Check(r.Engine.Step(null,true).Mode==Mode.Starting && r.Starts==1,"登录静默启动一次");
            Check(r.Delays==0 && r.Locks==1,"确认监听前保持同一把锁");
            Reject<IOException>(()=>Basalt.WaitForBinding(()=>false,ms=>true,1000),"进程在监听前退出");
            Reject<TimeoutException>(()=>Basalt.WaitForBinding(()=>false,ms=>false,0),"启动等待有上限");
            r.Run(start);r.Time+=60;
            Check(r.Run().Mode==Mode.Offline && r.Starts==1,"启动失败不死循环");
            r.Run(r.Look());Check(r.Starts==2,"用户可以重试");
            r=new Rig();r.Data.Instance="";r.Occupied=true;
            Check(r.Engine.Step(null,true).Mode==Mode.Handoff && r.Starts==0,"交接时登录不抢服务");
            r=new Rig();
            Check(r.Engine.Step(null,true).Mode==Mode.Ready && r.Starts==0,"登录复用");
            var startPause=r.Look();r.Data.Instance="server-C";r.Run(startPause);
            Check(r.Pauses==0,"切换实例后旧点击失效");
            startPause=r.Look();r.Refuse=true;
            Check(r.Run(startPause).Mode==Mode.Handoff && r.Pauses==0,"互斥冲突不暂停");
            r=new Rig();r.Data.Paused=true;
            Check(r.Run().Mode==Mode.External && r.Look().Action==ActionKind.Resume &&
                r.Look().Risk==ResumeRisk.ExternalOwner && r.Run(r.Look()).Mode==Mode.External && r.Resumes==0,
                "外部暂停须经二次确认方可恢复");
            r.Occupied=true;
            var extConfirm = new View(Mode.External,ActionKind.Resume,r.Read(),"外部暂停").ConfirmResume();
            Check(r.Run(extConfirm).Mode==Mode.Handoff && r.Resumes==0,"手动确认外部恢复仍严格遵守 ComfyUI 交接互斥");
            r.Occupied=false;
            Check(r.Run(r.Look().ConfirmResume()).Mode==Mode.Ready && r.Resumes==1,"无交接锁时确认后成功接管恢复外部暂停");

            foreach(bool duringCounters in new[]{true,false})
            {
                r=new Rig();
                Action incoming=()=>{ r.Data.Busy=true; r.Data.InFlight=1; r.Data.Requests++; r.Data.Last=r.Time; };
                if(duringCounters) r.DuringCounters=incoming; else r.DuringPause=incoming;
                Check(r.Run(r.Look()).Mode==Mode.Draining && r.Store.Owner.Admitted==1,
                    "读取显存或暂停途中到达的请求归入已接收任务");
                r.Time+=10;r.Data.Busy=false;r.Data.InFlight=0;r.Data.Last=r.Time;
                Check(r.Run().Mode==Mode.Draining && r.Pauses==2,"竞态请求结束后卸载");
                r.Time+=3;
                Check(r.Run().Mode==Mode.Paused && r.Run(r.Look()).Mode==Mode.Ready,"竞态请求可正常手动恢复");
            }
            r=new Rig();r.DuringPause=()=>{r.Data.Requests++;r.Data.Last=r.Time;};
            Check(r.Run(r.Look()).Mode==Mode.Draining && r.Store.Owner.Requests==r.Data.Requests,
                "暂停响应前已完成的短请求也计入确认基线");
            r.Time+=3;
            Check(r.Run().Mode==Mode.Paused && r.Run(r.Look()).Mode==Mode.Ready,
                "短请求在暂停前完成仍可恢复");
            r=new Rig();r.DuringCounters=()=>r.Data.Paused=true;
            Check(r.Run(r.Look()).Mode==Mode.External && r.Pauses==0,"计量期间外部暂停不覆盖");
            r=new Rig();r.Data.Busy=true;r.Data.InFlight=1;
            Check(r.Run(r.Look()).Mode==Mode.Draining && r.Pauses==1,"先停新请求");
            r.Time+=500;
            Check(r.Run().Action==ActionKind.None && r.Pauses==1,"长推理不强制释放");
            r.Data.Busy=false;r.Data.InFlight=0;r.Data.Last=r.Time;
            Check(r.Run().Mode==Mode.Draining && r.Pauses==2,"长任务结束后自动释放并等待读数");
            r.Time+=3;
            var resume=r.Run();
            Check(resume.Mode==Mode.Paused && resume.Detail.Contains("GiB") && !r.Data.Loaded,"按进程核实释放量");
            r.Restart();
            Check(r.Run().Action==ActionKind.Resume && r.Resumes==0,"退出重开保留暂停");
            r.Occupied=true;
            Check(r.Run(resume).Mode==Mode.Handoff && r.Resumes==0,"交接禁止恢复");
            r.Occupied=false;
            Check(r.Run(resume).Mode==Mode.Ready && r.Resumes==1 && r.Store.Owner==null,"同实例手动恢复");
            r.Run(resume);
            Check(r.Resumes==1 && r.Unloads==0,"按钮重复点击不反转");
            r=new Rig();r.Data.Loaded=false;r.Used=null;
            Check(r.Run(r.Look()).Action==ActionKind.Resume && !r.Data.Loaded,"待命时也能阻止后台请求");
            r.Data.Instance="server-B";
            Check(r.Run().Mode==Mode.External && r.Store.Owner==null,"暂停后换进程不能继承");
            r=new Rig();r.Run(r.Look());r.Restart();r.Data.Requests++;r.Data.Last++;
            Check(r.Run().Mode==Mode.External && r.Resumes==0 && r.Store.Owner==null,
                "计量期间重开不能接管已发生新活动的外部暂停");
            r=new Rig();r.Run(r.Look());r.Restart();r.Data.Loaded=true;r.Time+=10;
            Check(r.Run().Mode==Mode.External && r.Pauses==1,"计量期间外部再次暂停并保留权重不能自动卸载");
            r=new Rig();r.Run(r.Look());r.Restart();r.Time+=4;
            Check(r.Run().Action==ActionKind.Resume && r.Resumes==0,"计量未完成但归属不变可以重开");
            r=new Rig();r.Data.Busy=true;r.Data.InFlight=1;r.Run(r.Look());r.Restart();
            r.Data.Busy=false;r.Data.InFlight=0;r.Time+=30;
            Check(r.Run().Mode==Mode.External && r.Pauses==1,"未排空即意外退出后不自动接管");
            r=new Rig();r.Data.Busy=true;r.Data.InFlight=1;r.Run(r.Look());
            r.Data.Busy=false;r.Data.InFlight=0;r.Time+=10;r.Data.Requests++;
            Check(r.Run().Mode==Mode.External && r.Pauses==1,"一条正在执行的请求已计数，新增一条就不再重试");
            r=new Rig();r.Data.Busy=true;r.Data.InFlight=2;r.Run(r.Look());
            r.Data.Busy=false;r.Data.InFlight=0;r.Time+=10;r.Data.Requests++;
            Check(r.Run().Mode==Mode.Draining && r.Pauses==2,"已有排队请求完成后仍能释放");
            r=new Rig();r.DuringPause=()=>r.DropNextRead=true;
            Reject<IOException>(()=>r.Run(r.Look()),"明确收到暂停响应后的查询中断");
            r.Time+=5;r.Restart();
            Check(r.Run().Action==ActionKind.Resume && r.Resumes==0,"回执可核对时允许手动恢复");
            r=new Rig();r.TakeOver=true;
            Check(r.Run(r.Look()).Mode==Mode.External && r.Store.Owner==null,"确认前已换实例");
            r=new Rig();r.FailPause=true;
            Reject<IOException>(()=>r.Run(r.Look()),"中途掉线");
            Check(r.Run().Mode==Mode.External && r.Store.Owner==null,"未确认绝不恢复");
            r=new Rig();r.Run(r.Look());r.Time+=3;resume=r.Run();
            r.Data.Requests++;
            Check(r.Run(resume).Mode==Mode.External && r.Resumes==0,"暂停后曾有新活动失去归属");
            r=new Rig();r.Run(r.Look());r.Time+=3;resume=r.Run();
            r.OnLock=()=>r.Data.Held=true;
            Check(r.Run(resume).Mode==Mode.External && r.Resumes==0,"获取锁后发现他方接手");
            r=new Rig();r.Stuck=true;r.Run(r.Look());
            for(int i=0;i<8;i++) {r.Time+=4;r.Run();}
            Check(r.Pauses==5 && r.Look().Action==ActionKind.Finish,"持续忙时限次不假报成功");
            r.Stuck=false;r.Run(r.Look());r.Time+=3;
            Check(r.Run().Mode==Mode.Paused && r.Pauses==6,"用户重试可恢复流程");
            r.Store.Owner=null;
            ResumeScenarios();
            File.Delete(Path.Combine(Drive,"idle-minutes.txt"));
        }
    }
}
