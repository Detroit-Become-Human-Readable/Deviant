using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Formats.Containers;
using Deviant.Formats.Models;
using Deviant.Formats.Scenes;
using Deviant.Formats.Textures;

namespace Deviant.Browser;

public sealed record NativeRemapReferenceSite(ResourceIdentity Owner,string Field,uint Type,uint Id,
    DecodedExtent Extent,ReferenceStatus LocalResolution,IReadOnlyList<ResourceIdentity> Targets);
public sealed record NativeRemapRawPairCandidate(ResourceIdentity Owner,uint Type,uint Id,DecodedExtent Extent);
public sealed record NativeRemapFrameAudit(ResourceIdentity Identity,uint NativeType,uint NativeId,string PayloadSha256,
    IReadOnlyList<NativeRemapReferenceSite> ReferenceSites,IReadOnlyList<NativeRemapRawPairCandidate> UntypedLocalPairCandidates,
    IReadOnlyList<string> UnqualifiedRegions);
public sealed record NativeReferenceRemapAuditResult(ResourceIdentity Container,SourceRevision Revision,
    IReadOnlyList<NativeRemapFrameAudit> Frames)
{
    // A raw search is not a reference schema. It cannot establish absence of encoded,
    // implicit, external, bytecode or opaque references, or DEP allocation semantics.
    public bool CanRemap=>false;
    public string AllocationStatus=>"Unqualified";
}

/// <summary>Collects only precise typed reference extents emitted by existing format readers.
/// Separately reports matching local type/id byte pairs in opaque regions without treating
/// them as references. Neither scans nor typed sites authorize a native ID rewrite.</summary>
public static class NativeReferenceRemapAudit
{
    private const int MaximumFrames=256,MaximumBytes=8<<20,MaximumSites=131072;
    public static NativeReferenceRemapAuditResult Inspect(NativeObjectDirectoryDocument directory,
        IReadOnlyList<SourceExtent> physical,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(directory);ArgumentNullException.ThrowIfNull(physical);
        token.ThrowIfCancellationRequested();
        var owner=directory.Identity;var revision=directory.Revision;
        if(owner.MemberPath!=null||owner.IndexContentId!=revision.IndexContentId||
            directory.Objects.Count is <1 or >MaximumFrames||directory.Objects.Sum(x=>(long)x.RawPayload.Length)>MaximumBytes||
            directory.RawDirectory.Length!=24+8*directory.Objects.Count||
            Read(directory.RawDirectory,20)!=directory.Objects.Count||
            directory.Objects.Select(x=>x.DirectoryIndex).Where((index,i)=>index!=i).Any())
            throw Bad("Unqualified native reference audit source.");
        var seen=new HashSet<ResourceIdentity>();
        var keys=new Dictionary<(uint Type,uint Id),List<ResourceIdentity>>();
        var frames=new List<NativeRemapFrameAudit>();
        int totalSites=0;
        foreach(var f in directory.Objects)
        {
            token.ThrowIfCancellationRequested();
            if(f.Identity.MemberPath!=string.Create(CultureInfo.InvariantCulture,$"dc-object/{f.DirectoryIndex}/{f.NativeType}/{f.NativeId}")||
                f.Identity.IndexContentId!=owner.IndexContentId||f.Identity.Ordinal!=owner.Ordinal||
                f.PayloadExtent.Container!=owner||f.PayloadExtent.Length!=f.RawPayload.Length||f.PayloadExtent.Offset<0||
                f.PayloadExtent.Offset>long.MaxValue-f.PayloadExtent.Length||!seen.Add(f.Identity))
                throw Bad("Inconsistent native directory frame.");
            long entry=f.DirectoryEntryExtent.Offset-directory.DirectoryExtent.Offset;
            long payload=f.PayloadExtent.Offset-directory.BodyExtent.Offset;
            long header=f.HeaderExtent.Offset-directory.BodyExtent.Offset;
            if(f.DirectoryEntryExtent.Container!=owner||f.DirectoryEntryExtent.Length!=8||entry!=24+8L*f.DirectoryIndex||
                entry<0||entry>directory.RawDirectory.Length-8||f.HeaderExtent.Container!=owner||f.HeaderExtent.Length!=f.RawHeader.Length||
                payload<0||payload>directory.RawBody.Length-f.RawPayload.Length||header<0||header>directory.RawBody.Length-f.RawHeader.Length||
                header+f.RawHeader.Length!=payload||Read(directory.RawDirectory,(int)entry)!=f.NativeType||
                Read(directory.RawDirectory,(int)entry+4)!=f.NativeId||
                !directory.RawBody.Span.Slice((int)payload,f.RawPayload.Length).SequenceEqual(f.RawPayload.Span)||
                !directory.RawBody.Span.Slice((int)header,f.RawHeader.Length).SequenceEqual(f.RawHeader))
                throw Bad("Native reference directory byte preimage differs.");
            if(!keys.TryGetValue((f.NativeType,f.NativeId),out var list))keys[(f.NativeType,f.NativeId)]=list=[];
            list.Add(f.Identity);
        }
        foreach(var frame in directory.Objects)
        {
            token.ThrowIfCancellationRequested();
            var sites=new List<NativeRemapReferenceSite>();var candidates=new List<NativeRemapRawPairCandidate>();
            var typedOffsets=new HashSet<int>();var unqualified=new List<string>();
            var common=new NativeCommonPrefixReader();
            if(common.TryRead(frame,out var prefix,out _,token)&&prefix!=null)
                for(int i=0;i<prefix.References.Count;i++)
                {
                    var reference=prefix.References[i];
                    Add("COM_CONT.Reference"+i,reference.Extent with{Length=8},reference.Type,reference.Id);
                }
            if(frame.NativeType==NodeRecordReader.NativeType)
            {
                var node=new NodeRecordReader().Read(frame,revision,physical,token:token).Value;
                if(node!=null)
                {
                    Field("NODE.Parent",node.FieldExtents["Parent"],node.Parent);
                    Field("NODE.FirstChild",node.FieldExtents["FirstChild"],node.FirstChild);
                    Field("NODE.NextSibling",node.FieldExtents["NextSibling"],node.NextSibling);
                    unqualified.Add("NODE opaque flags and trailing words");
                }
                else unqualified.Add("NODE unsupported payload");
            }
            else if(frame.NativeType==SceneEnvironmentReader.NativeType)
            {
                if(new SceneEnvironmentReader().TryRead(frame,out var environment,out _,token)&&environment!=null)
                {
                    int count=0;
                    for(int i=0;i<2;i++)
                    {
                        int at=151+i*8;
                        uint type=Read(frame.RawPayload.Span,at),id=Read(frame.RawPayload.Span,at+4);
                        var reference=type==0&&id==0?null:environment.References[count++];
                        Field("SCN_GLBL.Reference"+i,new(owner,frame.PayloadExtent.Offset+at,8),reference);
                    }
                    if(count!=environment.References.Count)throw Bad("Environment reference slot mismatch.");
                }
                else unqualified.Add("SCN_GLBL unsupported payload");
                unqualified.Add("SCN_GLBL opaque environment fields");
            }
            else if(frame.NativeType==2130)
            {
                if(new NativeMeshDataReader().TryRead(frame,out var mesh,out _,token,captureReferenceFields:true)&&mesh!=null)
                    foreach(var site in mesh.ReferenceFields)Field("MESHDATA."+site.Field,site.Extent,site.Reference);
                else unqualified.Add("MESHDATA unsupported payload");
                unqualified.Add("MESHDATA opaque vectors, cluster/blend shapes and scalar controls");
            }
            else if(frame.NativeType==2133)
            {
                var adapter=new TextureContainerObjectFrame(frame.Identity,frame.DirectoryIndex,frame.NativeType,frame.NativeId,
                    frame.DirectoryEntryExtent,frame.HeaderExtent,frame.PayloadExtent,frame.RawHeader,frame.RawPayload,
                    frame.WrapperFlag,frame.WrapperCount,frame.WrapperKey,frame.ClassCount);
                var shader=new TextureUsageReader().ParseShaderSlots(adapter,revision,physical,token).Value;
                if(shader!=null)
                    foreach(var slot in shader.Slots)
                        Add("SHADCUST.Slot"+slot.SlotOrdinal,slot.Reference.Extent,slot.Reference.Type,slot.Reference.Id);
                else unqualified.Add("SHADCUST unsupported slot layout");
                unqualified.Add("SHADCUST opaque shader program, fixed fields and unparsed suffix");
            }
            else if(frame.NativeType==SceneEventReader.NativeType)
            {
                try
                {
                    var events=SceneEventReader.Read(frame,revision,token);
                    foreach(var ev in events.Events)
                        for(int i=0;i<ev.References.Count;i++)
                        {
                            var reference=ev.References[i];
                            Add($"FX_EVNT.Event{ev.Ordinal}.Reference{i}",reference.Extent,reference.Type,reference.Id);
                        }
                }
                catch(InvalidDataException){unqualified.Add("FX_EVNT unsupported payload");}
                unqualified.Add("FX_EVNT opaque embedded chunk, secondary lists and tail");
            }
            else if(new SceneEntityReader().TryRead(frame,out var entity,out _,token)&&entity!=null)
            {
                Field("ENTITY.Node",entity.FieldExtents["Node"],entity.Node);
                int other=0;
                for(int i=1;i<=3;i++)
                {
                    var extent=entity.FieldExtents["Reference"+i];
                    var at=Offset(extent);
                    var type=Read(frame.RawPayload.Span,at);
                    var id=Read(frame.RawPayload.Span,at+4);
                    var reference=type!=0||id!=0?entity.OtherReferences[other++]:null;
                    Field("ENTITY.Reference"+i,extent,reference);
                }
                if(other!=entity.OtherReferences.Count)throw Bad("Entity reference slot mismatch.");
                if(frame.NativeType is 2009 or 2013)
                {
                    if(new NativeMeshPrefixReader().TryRead(frame,entity,out var mesh,out _,token)&&mesh!=null)
                    {
                        for(int i=0;i<mesh.Lods.Count;i++)
                            Field("MESH.Lod"+i,mesh.Lods[i].Extent with{Length=8},mesh.Lods[i].MeshData);
                        Field("MESH.FixedReference0",mesh.FieldExtents["FixedReference0"],mesh.FixedFields.Reference0);
                        Field("MESH.FixedReference1",mesh.FieldExtents["FixedReference1"],mesh.FixedFields.Reference1);
                        foreach(var context in mesh.ContextEntries)
                            Field("MESH.Context"+context.Ordinal,context.ReferenceExtent,context.Reference);
                        for(int i=0;i<mesh.ExtraReferences.Count;i++)
                            Field("MESH.ExtraReference"+i,mesh.ExtraReferences[i].Extent,mesh.ExtraReferences[i].Reference);
                        unqualified.Add("MESH context blobs, opaque final fields and subclass tail");
                    }
                    else if(new NativeMeshEntityReader().TryRead(frame,entity,out var basic,out _,token)&&basic!=null)
                    {
                        for(int i=0;i<basic.Lods.Count;i++)
                            Field("MESH.Lod"+i,basic.Lods[i].Extent with{Length=8},basic.Lods[i].MeshData);
                        unqualified.Add("MESH unsupported extended prefix and tail");
                    }
                    else unqualified.Add("MESH unsupported subclass");
                }
                else if(frame.NativeType==SceneCatalogInstanceReader.NativeType)
                {
                    if(new SceneCatalogInstanceReader().TryRead(frame,entity,out var instance,out _,token)&&instance!=null)
                        Field("ENTCATLG.Catalog",instance.FieldExtents["Catalog"],instance.Catalog);
                    else unqualified.Add("ENTCATLG unsupported payload");
                    unqualified.Add("ENTCATLG authored name and catalog context");
                }
                else if(SceneLightReader.IsLightType(frame.NativeType))
                {
                    try
                    {
                        var light=SceneLightReader.Read(frame,revision,token);
                        if(SceneLightReader.HasConditionalTextureValues(light.Reference.Type,light.Reference.Id))
                            Add("LIGHTABC.StoredReference",light.Reference.Extent,light.Reference.Type,light.Reference.Id);
                    }
                    catch(InvalidDataException){unqualified.Add("LIGHTABC unsupported payload");}
                    unqualified.Add("LIGHTABC opaque subclass and scalar fields");
                }
                else if(frame.NativeType==2211&&entity.ClassCount==4&&entity.NextClassOffset<frame.RawPayload.Length)
                {
                    var context=new TextureContextReader().ParseIblLightV13(frame.RawPayload.Span,entity.NextClassOffset,
                        frame.RawPayload.Length,frame.Identity,revision,frame.PayloadExtent,physical,token).Value;
                    var ibl=context==null?null:IblLightStoredFieldsProjection.Project(context,token).Value;
                    if(ibl!=null)
                    {
                        TextureField("IBLLIGHT.StoredReference",ibl.StoredReference);
                        for(int i=0;i<ibl.TextureReferences.Count;i++)
                            TextureField("IBLLIGHT.Texture"+i,ibl.TextureReferences[i]);
                    }
                    else unqualified.Add("IBLLIGHT unsupported payload");
                    unqualified.Add("IBLLIGHT opaque lighting and context fields");
                }
                else unqualified.Add("ENTITY subclass payload");
                unqualified.Add("ENTITY opaque flags/word");
            }
            else unqualified.Add("No complete typed payload reader");
            if(NativeAuxiliaryReferenceReader.TryRead(frame,out var auxiliary,token))
                foreach(var field in auxiliary)Field(field.Field,field.Extent,field.Reference);
            // Scan only for exact typed keys already present in this directory. A raw match
            // at any untyped offset is a candidate, not a reference or a proof of completeness.
            var bytes=frame.RawPayload.Span;
            for(int at=0;at<=bytes.Length-8;at++)
            {
                if((at&4095)==0)token.ThrowIfCancellationRequested();
                if(typedOffsets.Contains(at))continue;
                uint type=Read(bytes,at),id=Read(bytes,at+4);
                if(keys.ContainsKey((type,id)))
                {
                    if(++totalSites>MaximumSites)throw Bad("Native reference audit candidate cap.");
                    candidates.Add(new(frame.Identity,type,id,new(owner,frame.PayloadExtent.Offset+at,8)));
                }
            }
            frames.Add(new(frame.Identity,frame.NativeType,frame.NativeId,Convert.ToHexStringLower(SHA256.HashData(bytes)),
                sites.AsReadOnly(),candidates.AsReadOnly(),unqualified.AsReadOnly()));

            int Offset(DecodedExtent extent)
            {
                if(extent.Container!=owner||extent.Length!=8||extent.Offset<frame.PayloadExtent.Offset||
                    extent.Offset-frame.PayloadExtent.Offset>frame.RawPayload.Length-8)
                    throw Bad("Typed reference extent outside native payload.");
                return checked((int)(extent.Offset-frame.PayloadExtent.Offset));
            }
            void TextureField(string name,TextureContextReference reference)
            {
                if(reference.IsBound) { Add(name,reference.Extent,reference.Type,reference.Id);return; }
                // A reader-qualified unbound sentinel need not be 0/0. Preserve it but
                // do not promote it to a reference or a raw candidate.
                int at=Offset(reference.Extent);
                if(!typedOffsets.Add(at)||Read(frame.RawPayload.Span,at)!=reference.Type||
                    Read(frame.RawPayload.Span,at+4)!=reference.Id)
                    throw Bad("Unbound texture sentinel differs from its source bytes.");
            }
            void Field(string name,DecodedExtent extent,ResourceReference? reference)
            {
                if(reference==null){Add(name,extent,0,0);return;}
                if(reference.Namespace!=IdentifierNamespace.Native||reference.Owner!=frame.Identity||
                    reference.ResourceType is not uint type||!uint.TryParse(reference.Id,NumberStyles.None,CultureInfo.InvariantCulture,out uint id))
                    throw Bad("Invalid typed reference from source reader.");
                Add(name,extent,type,id);
            }
            void Add(string name,DecodedExtent extent,uint type,uint id)
            {
                int at=Offset(extent);
                if(!typedOffsets.Add(at)||Read(frame.RawPayload.Span,at)!=type||Read(frame.RawPayload.Span,at+4)!=id)
                    throw Bad("Typed reference extent does not match its source bytes.");
                if(type==0&&id==0)return;
                if(++totalSites>MaximumSites)throw Bad("Native reference audit site cap.");
                IReadOnlyList<ResourceIdentity> targets=keys.TryGetValue((type,id),out var list)?list.AsReadOnly():[];
                sites.Add(new(frame.Identity,name,type,id,extent,targets.Count switch
                    {0=>ReferenceStatus.Missing,1=>ReferenceStatus.Unique,_=>ReferenceStatus.Ambiguous},targets));
            }
        }
        token.ThrowIfCancellationRequested();return new(owner,revision,frames.AsReadOnly());
    }
    private static uint Read(ReadOnlySpan<byte> raw,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(raw[at..]);
    private static InvalidDataException Bad(string message)=>new(message);
}
