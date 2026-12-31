using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Models;
using Deviant.Formats.Narrative;
using Deviant.Formats.Scenes;
using Census = Deviant.Browser.CinematicOverlapCensus;
using Check = Deviant.Browser.CinematicOverlapQualification;
using Sweep = Deviant.Browser.CinematicIntervalSweep;
using Joint = Deviant.Browser.CinematicIntervalSweep.MaskRigJoint;

internal static class MultiRootMaskChecks
{
    const uint Head=0x9ec266b5, LocalHead=0x83207ffb, Root=uint.MaxValue;
    static readonly MovieAnimationPlaybackProfile Full =
        new(0,0,0,0,0,0,0,0,0,0,0,0,new("StoredA",7),2,0,0,new(0,0),new("",0),0,0,new(0,0),0,0,0,0,0,0,0);
    static readonly MovieAnimationPlaybackProfile Face = Full with { AnimMask=2, SecondaryMaskRaw=2 };
    static readonly MovieAnimationPlaybackProfile Alternate = Full with { AnimMask=8, SecondaryMaskRaw=8 };

    internal static void Synthetic()
    {
        Joint[] rig=[new(4,Root),new(5,Root),new(6,Root),new(Head,0),new(8,3),new(9,4),new(LocalHead,0),new(11,6)];
        Expect(rig,Enumerable.Range(0,rig.Length),[4,5,6,7]);
        Expect([new(4,Root),new(Head,0),new(5,Root),new(6,1)],[0,1,2,3],[3]);
        Expect([new(4,Root),new(Head,0),new(5,1)],[0,1,2],[2]);
        void Refuse(Joint[] input)
        {
            if(Sweep.ProjectStoredMask(Face,input)!=null || Sweep.ProjectStoredMask(Alternate,input)!=null)
                throw new InvalidOperationException("Ambiguous generated mask accepted.");
        }
        Refuse([new(4,Root),new(Head,0),new(5,Root),new(6,2)]);
        Refuse([new(4,Root),new(Head,Root),new(5,0)]);
        Refuse([..rig,new(LocalHead,Root)]);
        Refuse([..rig,new(Head,5)]);
        Refuse([..rig,new(12,9),new(13,8)]);
        Refuse([..rig,new(12,8)]);
        Refuse([..rig,new(12,99)]);
        Refuse([new(4,Root),new(5,Root)]);
        if(Sweep.ProjectStoredMask(Full,[new(1,Root),new(2,Root)])!=null ||
           Sweep.ProjectStoredMask(Full,[..rig,new(12,9),new(13,8)])!=null ||
           Sweep.ProjectStoredMask(Full,[..rig,new(12,1)])!=null ||
           Sweep.ProjectStoredMask(Face with { Mirror=1 },rig)!=null)
            throw new InvalidOperationException("Unsupported hierarchy or profile accepted.");
        try { Sweep.ProjectStoredMask(Face,rig,new CancellationToken(true)); throw new Exception("Cancellation ignored."); }
        catch(OperationCanceledException) {}
        Console.WriteLine("PASS detached roots preserve ordinals, head branches, owner eligibility, ambiguity, malformed trees and cancellation.");
    }

    static void Expect(Joint[] rig,IEnumerable<int> full,IEnumerable<int> face)
    {
        var unmasked=Sweep.ProjectStoredMask(Full,rig);
        if(unmasked is not {SelectorZeroEligible:true} || !unmasked.RigOrdinals.SequenceEqual(full))
            throw new InvalidDataException("Unmasked owner or joint ordinals changed.");
        foreach(var profile in new[]{Face,Alternate})
        {
            var masked=Sweep.ProjectStoredMask(profile,rig);
            if(masked is not {SelectorZeroEligible:false} || !masked.RigOrdinals.SequenceEqual(face))
                throw new InvalidDataException("Generated head mask differs from child-list walk.");
        }
    }

    // These are independent stored NODEAR v14 bodies. Reconstruct expected branch membership
    // using only their serialized children, independent of the production parent projection.
    static async Task VerifyBodiesAsync(ArchiveSnapshot source,AssetMemoryBudget budget,CancellationToken token)
    {
        await using var shared=ArchiveSourceSession.Acquire(source,(n,why)=>budget.Reserve(n,why));
        using var scratch=budget.Reserve(64L<<20,"independent stored child lists");
        var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        foreach(var (ordinal,id,count,head,digest) in new (long,uint,int,int,string)[]
        {
            (185830,633,443,31,"59df709527798b1d6856c79d1eebf414ca59b1bc128b1303dac1b0d20ea557d0"),
            (229094,688,435,34,"df57a83bf8e189b1785c965cb88921727d68cced115e75f82226f80da7d115a7"),
            (120915,493,496,33,"c9d99c4063713737afb075be113276fde0883a6e6cfdd4c7f0975ec644938c9e"),
            (229402,779,16,-1,"8e667b6665060a60de55503d3e34ba41e62037b1df7ce95a2100b7a622bd081f")
        })
        {
            using var model=await NativeContainerLease.OpenMetadataAsync(source,new(source.IndexContentId,ordinal),budget,token);
            if(Convert.ToHexString(SHA256.HashData(model.Directory.RawDirectory)).ToLowerInvariant()!=digest)
                throw new InvalidDataException("Pinned directory changed.");
            var skeleton=model.Directory.FindNative(2013,id).Single();
            var nodes=model.Directory.FindNative(2138,id).Single();
            if(!new SceneEntityReader().TryRead(skeleton,out var entity,out var error,token) || entity==null ||
               !new NativeSkeletonReader().TryRead(skeleton,entity,out var sk,out error,token) || sk==null)
                throw new InvalidDataException(error);
            var prefix=new NativeNodeArrayReader().Read(nodes,revision,model.SourceExtents,token:token);
            var body=new NativeNodeArrayBodyReader().Read(prefix,token:token).Value ?? throw new InvalidDataException("NODEAR body missing.");
            if(!new NativeSkeletonNodeArrayBindingReader().TryRead(sk,revision,body,out var binding,out error,token) ||
               binding==null || binding.Entries.Count!=count) throw new InvalidDataException(error);
            var input=binding.Entries.Select(e=>new Joint(e.Descriptor.Key,e.Node.StoredParent)).ToArray();
            if(head<0)
            {
                if(input.Any(j=>j.DescriptorKey==Head) || Sweep.ProjectStoredMask(Face,input,token)!=null)
                    throw new InvalidDataException("Headless control produced a face mask.");
                Console.WriteLine($"PASS headless rig {id} refuses the generated head mask.");
                continue;
            }
            var roots=body.Nodes.Where(n=>n.StoredParent==Root).Select(n=>n.Ordinal).ToArray();
            if(!roots.SequenceEqual([0,1,2]) || input[head].DescriptorKey!=Head || input.Any(j=>j.DescriptorKey==LocalHead) ||
               roots.Skip(1).Any(i=>body.Nodes[i].Children.Count!=0)) throw new InvalidDataException("Root topology changed.");
            var pending=new Stack<uint>(body.Nodes[head].Children);
            var descendants=new SortedSet<int>();
            while(pending.TryPop(out var child))
            {
                token.ThrowIfCancellationRequested();
                if(!descendants.Add((int)child)) throw new InvalidDataException("Repeated stored child.");
                foreach(var next in body.Nodes[(int)child].Children) pending.Push(next);
            }
            if(descendants.Count==0 || descendants.Overlaps(roots)) throw new InvalidDataException("No independent head subtree.");
            Expect(input,body.Nodes.Select(n=>n.Ordinal),descendants);
            model.EnsureUnchanged();
            Console.WriteLine($"PASS rig {id}, {count} nodes, 3 roots, head {head}, {descendants.Count} descendants in slots 2 and 8.");
        }
    }

    public static async Task RunAsync(string input)
    {
        Synthetic();
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token=deadline.Token;
        var path=ArchiveReader.ResolveIndex(input);
        using var idx=SourceIdentity.OpenPinned(path);
        using var dep=SourceIdentity.OpenPinned(Path.ChangeExtension(path,".dep"));
        const long indexBytes=10465049;
        if(RandomAccess.GetLength(idx)!=indexBytes || RandomAccess.GetLength(dep) is <28 or >67108864)
            throw new InvalidDataException("Unexpected archive extents.");
        long charged=2*indexBytes+(128L<<20);
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,n)=>
        {
            token.ThrowIfCancellationRequested();
            if(n<=0 || Interlocked.Add(ref charged,n)>1280L<<20) throw new Check.ReadLimitException("Mask check read cap.");
        });
        var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4" ||
           !source.IndexStamp.Reliable) throw new InvalidDataException("Pinned source mismatch.");
        var budget=new AssetMemoryBudget(1024L<<20);
        try
        {
            await VerifyBodiesAsync(source,budget,token);
            if(budget.UsedBytes!=0) throw new InvalidOperationException("Retained control rig.");
            using var movies=await MovieCinematicBulkIndex.ReadAsync(source,budget,token:token);
            using var registry=await CinematicRegistryRoleIndex.ReadAsync(source,movies,budget,token);
            using var rigs=await CinematicRigCompatibilityIndex.ReadAsync(source,movies,registry,budget,token);
            long baseline=budget.UsedBytes;
            var entries=movies.Cutscenes.Where(e=>(e.Script.Ordinal,e.ListStart) is (368327,292) or (273918,3889)).ToArray();
            var scope=Census.Analyze(entries,a=>Census.FromRetained(a,registry,rigs),budget,token,
                c=>(c.Entry.Script.Ordinal,c.FirstAction,c.SecondAction) is (368327,0,2) or (273918,3,11));
            // Subset of the prior reviewed batch. No other pair is approved for payload access.
            const string expected="19c1d7f3834390af41b22cae742ebb4b6a66856a9177e4a184847e0b55c3e236";
            var allowance=Check.ResourceAllowanceForIndex(source.IndexStamp);
            var plan=Check.BuildManifest(source,movies,registry,rigs,scope,budget,token,allowance);
            var indexed=Check.ChargeIndexVerification(plan,source.IndexStamp,expected,indexBytes);
            if(!movies.CompleteCandidateScope || !rigs.Complete || entries.Length!=2 ||
               indexed.Groups.Count!=2 || indexed.RequestedBytes!=123755186) throw new InvalidDataException("Unexpected mask sample scope.");
            var reads=new Check.RequestGuard(indexed.RequestedBytes);
            void Progress(Check.Group? group){if(group==null)reads.End();else reads.Begin(group);}
            using var admission=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(reads.Admit);
            var batch=await Check.QualifyAsync(source,movies,registry,rigs,scope,expected,indexBytes,budget,Progress,token,allowance);
            var results=batch.Groups.SelectMany(g=>g.Occurrences).ToArray();
            if(batch.Cancelled || batch.DeferredOccurrences!=0 || results.Length!=2 || reads.Active || budget.UsedBytes!=baseline ||
               results.Any(r=>r.Outcome!=Check.Qualification.SelectorCollision || r.Samples!=0 ||
                   r.FirstClipSha256?.Length!=64 || r.SecondClipSha256?.Length!=64))
                throw new InvalidOperationException("Overlapping channels must remain refused.");
            Console.WriteLine($"PASS both conflicting selector pairs refused after mask resolution, {reads.TotalRequestedBytes} charged.");
        }
        finally
        {
            Console.WriteLine($"Total charged {charged}, peak {budget.PeakBytes}, final {budget.UsedBytes}.");
            if(budget.UsedBytes!=0) throw new InvalidOperationException("Mask check ledger leaked.");
        }
    }
}
