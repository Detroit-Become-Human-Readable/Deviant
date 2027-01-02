using System.Globalization;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

public sealed record SceneScriptTemplateRole(ResourceIdentity Bundle, uint BundleId, ulong ChunkKey,
    DecodedExtent ReferenceType, DecodedExtent ReferenceId, DecodedExtent ReferenceKey, DecodedExtent Bytecode,
    string BundleSha256, string BytecodeSha256);

public sealed record SceneScriptTemplate(ResourceIdentity Group, SourceRevision Revision, string GroupSha256,
    ulong OwnerGuid, string Context, string? Label, Guid TemplateUuid, SceneScriptTemplateRole Factory,
    SceneScriptTemplateRole Retirement)
{
    public string NativeSpawn => "Unverified";
}
public sealed record SceneScriptTemplateCensus(IReadOnlyList<SceneScriptTemplate> Templates,
    IReadOnlyList<string> Diagnostics, int UnassignedSlots, long ReadBytes);

/// <summary>Read exact authored GC_SCRIPT_CONTEXT role pairs and independently decode their
/// Lua instance factory and retirement evidence. Does not create native objects or resolve live handles.</summary>
public static class SceneScriptTemplateReader
{
    private const uint FactoryRole=0x0150D6D2, RetirementRole=0x0BBC95D2;
    private const int MaximumGroupBytes=1<<20, MaximumBundleBytes=4<<20, MaximumTotalBytes=16<<20;
    public static async Task<SceneScriptTemplateCensus> ReadAsync(ArchiveSnapshot snapshot,long groupOrdinal,
        AssetMemoryBudget budget,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentNullException.ThrowIfNull(budget);
        token.ThrowIfCancellationRequested();
        if(!snapshot.IndexStamp.Reliable || !snapshot.ReliableVolumeStamps)
            throw new InvalidDataException("Unreliable script template archive.");
        var revision=new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp);
        var group=snapshot.RequireRecord(groupOrdinal);
        if(group.Type!=GameObjectRegistryReader.GroupType || group.Validity!=ResourceValidity.Valid ||
            group.StoredSize is <27 or >MaximumGroupBytes ||
            snapshot.Records.Count(r=>r.Type==group.Type && r.Id==group.Id)!=1)
            throw new InvalidDataException("Unqualified or ambiguous script group.");
        using var scratch=budget.Reserve(192L<<20,"scene script template evidence");
        await using var lease=ArchiveSourceSession.Acquire(snapshot,budget.Reserve);
        long charged=0;
        async Task<FlowchartEvidenceReader.Input> Open(ResourceRecord row)
        {
            token.ThrowIfCancellationRequested();
            if(row.StoredSize<1 || row.StoredSize>MaximumBundleBytes || row.Validity!=ResourceValidity.Valid ||
                row.StoredSize>MaximumTotalBytes-charged)throw new InvalidDataException("Scene script source cap or validity.");
            charged+=row.StoredSize;
            var identity=new ResourceIdentity(snapshot.IndexContentId,row.Ordinal);
            byte[] raw=await lease.Session.ReadAsync(identity,0,(int)row.StoredSize,token).ConfigureAwait(false);
            return new(row,new(identity,row.Type,row.Id,new(row.VolumeName,row.Offset,row.StoredSize,Hash(raw))),raw);
        }
        var input=await Open(group).ConfigureAwait(false);
        var registry=GameObjectRegistryReader.ReadGroup(input.Bytes.ToArray(),input.Source.Identity,revision,group.Id,input.Source.Extent,token);
        if(!registry.Complete)throw new InvalidDataException("Incomplete authored group.");
        var owners=new Dictionary<FlowchartVariableOwner,FlowchartEvidenceReader.Input>();
        var links=new List<FlowchartEvidenceReader.GroupReference>();
        int unassigned=0;
        FlowchartEvidenceReader.ReadLinks(input,revision,true,owners,links,token,_=>unassigned++,scriptOnly:true);
        if(links.Count>4096)throw new InvalidDataException("Scene script binding cap.");
        var results=new List<SceneScriptTemplate>();var diagnostics=new List<string>();
        var typed=links.Where(l=>l.Type==63).GroupBy(l=>l.Id).ToDictionary(g=>g.Key,g=>g.ToArray());
        if(typed.Count>32)throw new InvalidDataException("Scene script resource count cap.");
        var decodedRoles=new Dictionary<FlowchartEvidenceReader.GroupReference,(Guid Uuid,SceneScriptTemplateRole Role)>();
        foreach(var id in typed.Keys)
        {
            token.ThrowIfCancellationRequested();
            var rows=snapshot.Records.Where(r=>r.Type==63 && r.Id==id).Take(2).ToArray();
            if(rows is not [var row]){diagnostics.Add($"Script collection {id} missing or ambiguous.");continue;}
            try
            {
                var data=await Open(row).ConfigureAwait(false);
                var decoded=new ScriptBundleReader().Read(data.Bytes,data.Source.Identity,revision,
                    new(data.Source.Identity,0,data.Bytes.Length),[data.Source.Extent],cancellationToken:token);
                if(decoded.Value is not {} document)throw new InvalidDataException("Unsupported script bundle.");
                // Retain compact receipts only. Each bundle and Lua tree can be released
                // before advancing to the next bounded source.
                foreach(var reference in typed[id])
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if(reference.ScriptRole is not (FactoryRole or RetirementRole))throw new InvalidDataException("Unknown script role.");
                        if(!decodedRoles.TryAdd(reference,Decode(reference,reference.ScriptRole==FactoryRole,data,document)))
                            throw new InvalidDataException("Duplicate exact role receipt.");
                    }
                    catch(InvalidDataException e){diagnostics.Add($"Owner {reference.Owner.ObjectId:x16}, collection {id}: {e.Message}");}
                }
            }
            catch(InvalidDataException e){diagnostics.Add($"Script collection {id}: {e.Message}");}
        }
        foreach(var owner in links.Where(l=>l.Type==63).GroupBy(l=>l.Owner))
        {
            token.ThrowIfCancellationRequested();
            var fs=owner.Where(l=>l.ScriptRole==FactoryRole).Take(2).ToArray();
            var rs=owner.Where(l=>l.ScriptRole==RetirementRole).Take(2).ToArray();
            if(fs is not [var factory] || rs is not [var retirement])
            {diagnostics.Add($"Owner {owner.Key.ObjectId:x16}: unpaired or ambiguous script roles.");continue;}
            try
            {
                var declarations=registry.Objects.Where(o=>o.Guid==owner.Key.ObjectId).Take(2).ToArray();
                if(declarations is not [var declaration] || declaration.GuidExtent!=factory.OwnerExtent ||
                    declaration.GuidExtent!=retirement.OwnerExtent)throw new InvalidDataException("Foreign or ambiguous authored owner.");
                if(!decodedRoles.TryGetValue(factory,out var f) || !decodedRoles.TryGetValue(retirement,out var r))
                    throw new InvalidDataException("One or both exact role receipts are unavailable.");
                if(f.Uuid!=r.Uuid)throw new InvalidDataException("Factory and retirement UUIDs differ.");
                results.Add(new(input.Source.Identity,revision,input.Source.Extent.PayloadSha256!,owner.Key.ObjectId,
                    owner.Key.Context,declaration.StoredLabel,f.Uuid,f.Role,r.Role));
            }
            catch(InvalidDataException e){diagnostics.Add($"Owner {owner.Key.ObjectId:x16}: {e.Message}");}
        }
        lease.Session.EnsureCurrent();token.ThrowIfCancellationRequested();
        return new(results.AsReadOnly(),diagnostics.AsReadOnly(),unassigned,charged);

        (Guid Uuid,SceneScriptTemplateRole Role) Decode(FlowchartEvidenceReader.GroupReference reference,bool factory,
            FlowchartEvidenceReader.Input selected,ScriptBundleDocument document)
        {
            if(reference.ChunkKey is not {} key || reference.ChunkKeyExtent is not {} ke)throw new InvalidDataException("Unqualified typed bundle/key.");
            var matches=document.Chunks.Where(c=>c.OpaqueKey==key).Take(2).ToArray();
            if(matches is not [var chunk])throw new InvalidDataException("Missing or ambiguous exact chunk key.");
            var lua=new Lua51ChunkReader().Read(chunk.BytecodeBytes.Span,chunk.Identity,revision,chunk.BytecodeSpan,
                [selected.Source.Extent],cancellationToken:token).Value??throw new InvalidDataException("Unqualified Lua chunk.");
            var uuid=factory?FindFactoryUuid(lua.RootPrototype,reference.Owner.ObjectId,token):
                FindRetirementUuid(lua.RootPrototype,reference.Owner.ObjectId,token);
            if(uuid is null)throw new InvalidDataException(factory?"Unsupported or ambiguous factory.":"Unsupported retirement.");
            return (uuid.Value,new(selected.Source.Identity,reference.Id,key,reference.TypeExtent,reference.IdExtent,ke,
                chunk.BytecodeSpan,selected.Source.Extent.PayloadSha256!,Hash(chunk.BytecodeBytes.Span)));
        }
    }

    /// <summary>Pure structural match on an already-decoded Lua prototype. Requires exact stored
    /// owner tag and the generated factory's explicit native game-object and context argument order.</summary>
    public static Guid? FindFactoryUuid(Lua51Prototype root,ulong owner,CancellationToken token=default)
    {
        if(!Owner(root,owner))return null;
        Guid? found=null;int count=0;
        var todo=new Stack<Lua51Prototype>();todo.Push(root);
        while(todo.TryPop(out var p))
        {
            token.ThrowIfCancellationRequested();
            if(++count>100_000)throw new InvalidDataException("Template prototype cap.");
            foreach(var c in p.Children)todo.Push(c);
            var code=p.Code;
            if(p.ParameterCount!=3 || p.UpvalueNames.Count!=1 || p.UpvalueNames[0].DisplayText!="QDR" || code.Count<7 ||
                !Op(code,0,4,3,0,0) || !Table(p,1,3,3,"Luna") ||
                !Table(p,2,3,3,"_create_template_instance") ||
                code[3].Role!=Lua51InstructionRole.Instruction || code[3].RawOpcode!=1 || code[3].A!=4 ||
                !Uuid(Constant(p,code[3].Bx),out var uuid) || !Op(code,4,0,5,2,0) ||
                !Op(code,5,0,6,1,0) || !Op(code,6,28,3,4,2))continue;
            if(found!=null)return null;
            found=uuid;
        }
        return found;
    }

    /// <summary>Recognize the stored script retirement closure that clears its QDR template key.
    /// This is not native deactivation, unregistration or destruction.</summary>
    public static Guid? FindRetirementUuid(Lua51Prototype root,ulong owner,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(!Owner(root,owner) || root.Children is not [var p] || root.Code.Count!=3 ||
            !Op(root.Code,0,36,0,0,0) || !Op(root.Code,1,28,0,1,1) || !Op(root.Code,2,30,0,1,0) ||
            p.ParameterCount!=0 || p.Children.Count!=0 || p.Code.Count!=3 ||
            p.Code[0].Role!=Lua51InstructionRole.Instruction || p.Code[0].RawOpcode!=5 || p.Code[0].A!=0 ||
            Constant(p,p.Code[0].Bx)?.StringValue?.DisplayText!="QDR" ||
            p.Code[1].Role!=Lua51InstructionRole.Instruction || p.Code[1].RawOpcode!=9 || p.Code[1].A!=0 ||
            !Uuid(Rk(p,p.Code[1].B),out var uuid) || Rk(p,p.Code[1].C)?.Kind!=Lua51ConstantKind.Nil ||
            !Op(p.Code,2,30,0,1,0))return null;
        return uuid;
    }

    private static bool Op(IReadOnlyList<Lua51InstructionWord> code,int i,byte op,byte a,ushort b,ushort c)
        =>i<code.Count && code[i].Role==Lua51InstructionRole.Instruction && code[i].RawOpcode==op &&
            code[i].A==a && code[i].B==b && code[i].C==c;
    private static bool Table(Lua51Prototype p,int i,byte a,ushort b,string text)
        =>i<p.Code.Count && p.Code[i].Role==Lua51InstructionRole.Instruction && p.Code[i].RawOpcode==6 &&
            p.Code[i].A==a && p.Code[i].B==b && Rk(p,p.Code[i].C)?.StringValue?.DisplayText==text;
    private static Lua51Constant? Constant(Lua51Prototype p,uint i)=>i<p.Constants.Count?p.Constants[(int)i]:null;
    private static Lua51Constant? Rk(Lua51Prototype p,ushort i)=>i>=256?Constant(p,(uint)(i-256)):null;
    private static bool Uuid(Lua51Constant? k,out Guid uuid)
    {uuid=default;return k?.StringValue is {IsNull:false,ContentBytes.Length:36} s && Guid.TryParseExact(s.DisplayText,"D",out uuid) && uuid!=Guid.Empty;}
    private static bool Owner(Lua51Prototype p,ulong owner)
    {
        var tag=p.SourceName.ContentBytes;
        return owner!=0 && !p.SourceName.IsNull && tag.Length>=18 && tag[0]=='{' && tag[17]=='}' &&
            ulong.TryParse(tag.AsSpan(1,16),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out ulong actual)&&actual==owner;
    }
    private static string Hash(ReadOnlySpan<byte> b)=>Convert.ToHexStringLower(SHA256.HashData(b));
}
