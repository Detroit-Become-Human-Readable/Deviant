using System.Buffers.Binary;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Status = Deviant.Formats.Narrative.MovieConditionStatus;

internal static partial class MovieAddressChecks
{
    internal static void SyntheticConditions(MovieTimelineAction template, Action<bool,string> check)
    {
        const ulong entry = 0xDEADDDDD0000000A;
        const uint itemType = 0x54C1E0E;
        const int start = 20;
        var rev = new SourceRevision("idx","stamp");
        var scriptId = new ResourceIdentity("idx",23);
        var groupId = new ResourceIdentity("idx",40);
        var collectionId = new ResourceIdentity("idx",41);

        byte[] Item(ulong item = entry, uint type = itemType, bool malformed = false) =>
            Obj(Id(0x69ED58,type),Id(0x4EBF4,item),List(0x8FD4173,
                Descriptor(0x54835,0x48DDB57,Text(0x5C83B5,"shared display name")),
                Descriptor(0x8CE512E,0x48DDB57,malformed?Id(0x5C83B5,7):Text(0x5C83B5,"synthetic")),
                Descriptor(0x88,0x99)));
        byte[] Owner(byte[][]? items = null, ulong owner = Target, uint type = itemType) =>
            Record(owner,0,"other label",Obj(Id(0x4F8E898,0x4C53493),List(0x8FD4173,
                Descriptor(0xCE513D3,0xEC5A5A9,Id(0x5C065,type),List(0x489889,items ?? [Item(10),Item()])))));
        byte[] Frame(ulong key, ulong field)
        {
            var data = template.EncodedAction.ToArray();
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(data.Length-16),key);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(data.Length-8),field);
            return data;
        }
        byte[] Script(byte[] alias,byte[][] owners,ulong key=Key,ulong field=entry,bool two=false)
        {
            var root=Obj(List(0x590BAE3,[Record(99,0,"Aliases"),alias,..owners]));
            byte[] extra=two?Frame(key,10):[];
            return [.. "COM_CONT"u8,..U(6),..U(4),..U(0),..Frame(key,field),..extra,0,0,..U((uint)root.Length),..root,0,0,0];
        }
        MovieConditionGraph Read(byte[] input,int[]? offsets=null,string? sha=null,CancellationToken token=default) =>
            MovieConditionReader.Read(input,new(23,4288,1,4,0,0,input.Length,0,"fixture.dat"),scriptId,rev,
                new("fixture.dat",0,input.Length,sha??Hash(input)),offsets??[start],token);
        void Expect(byte[] input, Status status,string label)
        {
            var edge=Read(input).References.Single();
            check(edge.Status==status && edge.Reason!=null && edge.Declaration==null,"condition "+label);
        }
        void Reject(Action run,string label)
        {
            try{run();throw new Exception("Accepted "+label);}
            catch(InvalidDataException){check(true,"condition refused "+label);}
        }

        var local=Script(Alias(),[Owner(),Owner(owner:17)]);
        var match=Read(local).References.Single();
        check(match is { Status:Status.ScriptExpression,Alias.SelectedSlot:MovieAddressSlot.Fallback,
            Declaration:{ OwnerId:Target,EntryId:entry,Name:"shared display name",Membership:null } } &&
            match.Declaration.Resource==scriptId && match.ExpressionKeyOffset==match.EndOffset-8 &&
            match.Declaration.ExpressionSha256==Hash("synthetic"u8),"condition exact two-key fallback and digest");
        check(Read(Script(Alias(Slot(Primary,Target),Slot(Fallback)),[Owner()])).References.Single() is
            { Status:Status.ScriptExpression, Alias.SelectedSlot:MovieAddressSlot.Primary },"condition exact primary slot");
        Expect(Script(Alias(),[Owner()],key:1),Status.MissingAlias,"full alias key");
        Expect(Script(Alias(),[Owner()],field:0),Status.MissingExpression,"zero expression");
        Expect(Script(Alias(),[Owner([Item(10)])]),Status.MissingExpression,"same label and low word");
        Expect(Script(Alias(),[Owner([Item(),Item()])]),Status.Ambiguous,"duplicate entry");
        Expect(Script(Alias(),[Owner(),Owner()]),Status.Ambiguous,"duplicate owner");
        Expect(Script(Alias(),[Alias(),Owner()]),Status.Ambiguous,"duplicate alias");
        Expect(Script(Alias(Slot(Primary,Target)),[Owner()]),Status.Ambiguous,"two populated slots");
        Expect(Script(Alias(fallback:Slot(Fallback,Target,"different")),[Owner()]),Status.NonLocalContext,"foreign scope");
        Expect(Script(Alias(),[Owner(type:55)]),Status.Malformed,"wrong array type");
        Expect(Script(Alias(),[Owner([Item(type:55)])]),Status.Malformed,"wrong entry type");
        Expect(Script(Alias(),[Owner([Item(malformed:true)])]),Status.Malformed,"invalid expression field");
        Expect(Script(Alias(),[Owner([Item(10)]),Owner(owner:11)]),Status.MissingExpression,"foreign owner cannot supply entry");
        Reject(()=>Read(local,[start,start]),"repeated location");
        Reject(()=>Read(local,[start+1]),"foreign action");
        Reject(()=>Read(local,sha:new string('a',64)),"digest mismatch");
        Reject(()=>Read(local,new int[MovieConditionReader.MaximumActions+1]),"action cap");

        var input=Script(Alias(Slot(Primary,Target),Slot(Fallback)),[],two:true);
        var pending=Read(input,[start,start+template.EncodedAction.Length]);
        check(pending.References.All(e=>e.Status==Status.NeedsRegistry),"condition pending without registry");
        var objects=Obj(List(0x590BAE3,Owner()));
        byte[] bytes=[.."QZIP\0NOCHK___"u8,..U(1),..U((uint)objects.Length+6),0,0,..U((uint)objects.Length),..objects];
        var group=GameObjectRegistryReader.ReadGroup(bytes,groupId,rev,12,new("fixture.dat",2000,bytes.Length,Hash(bytes)));
        byte[] members=[.."QZIP\0GOGCCHK_"u8,..U(0),..U(12),..U(1),..U(19000),..U(12)];
        var collection=GameObjectRegistryReader.ReadCollection(members,collectionId,rev,99,new("fixture.dat",3000,members.Length,Hash(members)));
        var registry=new GameObjectRegistryGraph(rev,[group],[collection]);
        int reads=0;
        MovieConditionGraph Resolve(GameObjectRegistryGraph g,byte[]? data=null,CancellationToken token=default) =>
            MovieConditionReader.ResolveExternalAsync(pending,g,(req,_)=>{
                reads++;
                if(req.Identity!=groupId)throw new Exception("wrong group");
                return ValueTask.FromResult(data??bytes);
            },token).GetAwaiter().GetResult();
        var external=Resolve(registry);
        check(reads==1 && external.ResolvedCount==2 && external.References.All(e=>e.Status==Status.RegistryExpression &&
            e.Declaration?.Membership?.Collection==collectionId && e.Declaration.Resource==groupId) &&
            external.References[1].Declaration!.EntryId==10,"condition one read per external owner group");
        check(Resolve(new(rev,[],[])).References.All(e=>e.Status==Status.MissingOwner),"condition missing owner");
        check(Resolve(new(rev,[],[],false)).References.All(e=>e.Status==Status.IncompleteScope),"condition incomplete coverage");
        check(Resolve(new(rev,[group],[])).References.All(e=>e.Status==Status.UnboundCollection),"condition missing membership");
        check(Resolve(new(rev,[group],[collection,collection])).References.All(e=>e.Status==Status.Ambiguous)&&reads==1,
            "condition ambiguous collection with zero reads");
        Reject(()=>Resolve(new(new("idx","other"),[],[])),"registry revision");
        Reject(()=>Resolve(registry,new byte[bytes.Length]),"group digest");
        try{Resolve(registry,token:new(true));throw new Exception("cancel");}
        catch(OperationCanceledException){check(true,"condition cancellation");}
        using var cancel=new CancellationTokenSource();
        try
        {
            _=MovieConditionReader.ResolveExternalAsync(pending,registry,(_,_)=>{
                cancel.Cancel();return ValueTask.FromResult(bytes);
            },cancel.Token).GetAwaiter().GetResult();
            throw new Exception("cancel after read");
        }
        catch(OperationCanceledException){check(true,"condition cancelled after group read");}

        // Distinct aliases, owners and memberships with the same display name and entry key.
        int count=MovieConditionReader.MaximumGroups+1;
        var set=new List<GameObjectRegistryGroup>();
        var payloads=new Dictionary<long,byte[]>();
        var links=new List<byte>();
        var actions=new List<byte>();
        var aliases=new List<byte[]>{Record(99,0,"Aliases")};
        for(int i=0;i<count;i++)
        {
            uint nativeId=(uint)(1000+i);
            ulong id=Target+(ulong)i;
            ulong key=Key+(ulong)i;
            var root=Obj(List(0x590BAE3,Owner(owner:id)));
            byte[] payload=[.."QZIP\0NOCHK___"u8,..U(1),..U((uint)root.Length+6),0,0,..U((uint)root.Length),..root];
            var groupIdentity=new ResourceIdentity("idx",100+i);
            payloads.Add(groupIdentity.Ordinal,payload);
            set.Add(GameObjectRegistryReader.ReadGroup(payload,groupIdentity,rev,nativeId,
                new("fixture.dat",10000+i*10000,payload.Length,Hash(payload))));
            links.AddRange(U(19000));links.AddRange(U(nativeId));
            actions.AddRange(Frame(key,entry));
            aliases.Add(Alias(Slot(Primary,id),Slot(Fallback),key));
        }
        byte[] rawCollection=[.."QZIP\0GOGCCHK_"u8,..U(0),..U((uint)links.Count+4),..U((uint)count),..links];
        var membership=GameObjectRegistryReader.ReadCollection(rawCollection,collectionId,rev,99,
            new("fixture.dat",500000,rawCollection.Length,Hash(rawCollection)));
        var tree=Obj(List(0x590BAE3,aliases.ToArray()));
        byte[] script=[.."COM_CONT"u8,..U(6),..U(4),..U(0),..actions,0,0,..U((uint)tree.Length),..tree,0,0,0];
        var plan=Read(script,Enumerable.Range(0,count).Select(i=>start+i*template.EncodedAction.Length).ToArray());
        int requested=0;
        var bounded=MovieConditionReader.ResolveExternalAsync(plan,new(rev,set,[membership]),(g,_)=>{
            requested++;return ValueTask.FromResult(payloads[g.Identity.Ordinal]);
        }).GetAwaiter().GetResult();
        check(requested==count-1&&bounded.ResolvedCount==count-1&&bounded.References[^1].Status==Status.Limit&&
            bounded.HasUnresolvedReferences,"condition group limit checked before read");
    }
}
