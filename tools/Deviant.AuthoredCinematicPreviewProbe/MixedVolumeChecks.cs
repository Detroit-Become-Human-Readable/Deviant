using System.Diagnostics.Tracing;
using System.Reflection;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;

internal static class MixedVolumeChecks
{
    // Observe the fork/join only within this synthetic probe. No dependency on
    // worker count, disk speed or scheduling order for the source decisions.
    private sealed class LoopCounter:EventListener
    {
        private int begins,ends;
        internal (int,int) Counts=>(Volatile.Read(ref begins),Volatile.Read(ref ends));
        protected override void OnEventSourceCreated(EventSource source)
        {
            if(source.Name=="System.Threading.Tasks.Parallel.EventSource")
                EnableEvents(source,EventLevel.Informational);
        }
        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if(e.EventName=="ParallelLoopBegin")Interlocked.Increment(ref begins);
            if(e.EventName=="ParallelLoopEnd")Interlocked.Increment(ref ends);
        }
    }

    internal static void Run(Action<bool,string> check,Action<Action> exerciseSampler)
    {
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
        var type=typeof(AuthoredCinematicClipRequest);
        var ctor=type.GetConstructors(flags).Single();
        var ensure=type.GetMethod("EnsureCurrent",flags)!.CreateDelegate<Action<AuthoredCinematicClipRequest,ArchiveSnapshot,bool>>();
        var options=(ParallelOptions)type.GetField("VolumeChecks",BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!;
        check(options.MaxDegreeOfParallelism==4&&options.TaskScheduler==TaskScheduler.Default,"bounded default scheduler for volume checks");
        var provider=new FileRevisionProvider();
        var directory=Directory.CreateTempSubdirectory("deviant-mixed-volumes-");
        var owned=new List<string>();
        string Create(string name)
        {
            var path=Path.Combine(directory.FullName,name);
            using var stream=new FileStream(path,FileMode.CreateNew);
            owned.Add(path);stream.WriteByte(1);return path;
        }
        try
        {
            string index=Create("fixture.idx"),dep=Create("fixture.dep");
            var volumes=Enumerable.Range(0,30).Select(i=>
            {
                var name="volume"+i;var path=Create(name);
                return new VolumeSource((uint)i,name,path,provider.Capture(path));
            }).ToArray();
            var source=new ArchiveSnapshot(index,"fixture",1,0,[],0,[],volumes,provider.Capture(index),"stamp",[]);
            AuthoredCinematicClipRequest Request(FileStamp dependency)=>(AuthoredCinematicClipRequest)ctor.Invoke(
                [new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp),dependency,null,null,null,false]);
            var first=Request(provider.Capture(dep));var second=Request(provider.Capture(dep));
            var stale=Request(provider.Capture(dep) with{FileIdentity="wrong actor dependency"});
            bool Current(AuthoredCinematicClipRequest actor,ArchiveSnapshot snapshot,bool parallel)
            {
                try{ensure(actor,snapshot,parallel);return true;}
                catch(ArchiveException error)when(error.Code=="SourceChanged"){return false;}
            }
            void Decision(ArchiveSnapshot snapshot,bool expected)
            {
                foreach(bool parallel in new[]{false,true})
                    if(Current(first,snapshot,parallel)!=expected)throw new InvalidDataException("Incorrect volume freshness decision.");
            }

            using(var counter=new LoopCounter())
            {
                ensure(first,source,false);
                ensure(first,source with{Volumes=volumes[..15]},true);
                ensure(first,source with{Volumes=Array.AsReadOnly(volumes)},true);
                check(counter.Counts==(0,0),"ordinary requests, small and non-array batches stay serial");
                ensure(first,source with{Volumes=volumes[..16]},true);
                ensure(second,source,true);
                int loops=Environment.ProcessorCount<4?0:2;
                check(counter.Counts==(loops,loops),$"volume threshold and joins on {Environment.ProcessorCount} processors");
            }
            Decision(source with{IndexContentId="foreign"},false);
            Decision(source with{PhysicalSourceStamp="foreign"},false);
            for(int i=0;i<volumes.Length;i++)
            {
                var v=volumes[i];
                File.AppendAllText(v.FilePath,"!");
                Decision(source,false);
                v=v with{Stamp=provider.Capture(v.FilePath)};
                volumes[i]=v;Decision(source,true);
                volumes[i]=v with{Stamp=v.Stamp with{FileIdentity="foreign"}};Decision(source,false);
                volumes[i]=v with{Stamp=v.Stamp with{ChangeTimeUtcTicks=v.Stamp.ChangeTimeUtcTicks+1}};Decision(source,false);
                volumes[i]=v with{FilePath=v.FilePath+".absent"};Decision(source,false);
                volumes[i]=v;
            }
            check(true,"serial and requested parallel checks see every slot, missing path, identity and timestamp change");

            var wrong=volumes.ToArray();
            wrong[0]=wrong[0] with{Stamp=wrong[0].Stamp with{Length=-1}};
            var foreign=source with{Volumes=wrong};
            Decision(foreign with{Volumes=wrong[..15]},false);
            Decision(foreign with{Volumes=Array.AsReadOnly(wrong)},false);
            // Concurrent requests reference the same paths with different expected
            // stamps. Neither an early stop nor an accepted result may bleed across.
            using(var start=new ManualResetEventSlim())
            {
                var readers=Enumerable.Range(0,4).Select(i=>Task.Factory.StartNew(()=>
                {
                    start.Wait();
                    for(int j=0;j<8;j++)
                    {
                        bool valid=(i+j)%2==0;
                        var snapshot=valid||i<2?source:foreign;
                        var actor=valid?second:i<2?stale:first;
                        if(Current(actor,snapshot,true)!=valid)throw new InvalidDataException("Shared actor freshness result.");
                    }
                },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default)).ToArray();
                start.Set();Task.WaitAll(readers);
            }
            check(true,"concurrent valid, stale-volume and stale-dependency checks remain independent");
            exerciseSampler(()=>{ensure(first,source,true);ensure(second,source,true);});
            File.AppendAllText(dep,"!");Decision(source,false);
            first=Request(provider.Capture(dep));Decision(source,true);
            check(!Current(second,source,true),"each actor checks its own expected dependency");
            File.AppendAllText(index,"!");Decision(source,false);
            check(true,"index mutation invalidates both paths");
        }
        finally
        {
            foreach(var path in owned)File.Delete(path);
            directory.Delete();
        }
    }
}
