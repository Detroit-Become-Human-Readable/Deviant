using Deviant.Assets;
using Deviant.Core;
using Node=Deviant.Formats.Narrative.QdPropertyValueNode;

namespace Deviant.Formats.Narrative;

/// <summary>Exact local GC_CHARACTER fallback, its own catalog and a separate literal
/// fallback address. Neither is a registry declaration or a runtime performer.</summary>
public sealed record MovieLocalCharacter(ulong AliasKey,ulong AddressAlias,ulong ObjectGuid,string Label,
    DecodedExtent GuidExtent,MovieAddressReference Fallback,GameObjectRegistryCatalog Catalog,
    MovieStoredAddress Address);

public static partial class MovieAddressEvidenceReader
{
    public const int MaximumLocalRoles=64;
    public static IReadOnlyDictionary<(ulong Role,ulong Anchor),MovieLocalCharacter> ReadLocalCharacters(
        byte[] script,ResourceRecord row,ResourceIdentity identity,SourceRevision revision,SourceExtent source,
        IReadOnlyList<(ulong Role,ulong Anchor)> requested,IReadOnlyList<MovieStoredObjectTarget> items,
        CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(requested.Count is <1 or >MaximumLocalRoles||items.Count>MaximumLocalRoles||requested.Distinct().Count()!=requested.Count)
            throw new InvalidDataException("Local character scope exceeds the selected list limit.");
        var (_,_,references,resolver)=OpenScript(script,row,identity,revision,source,token);
        var results=new Dictionary<(ulong,ulong),MovieLocalCharacter>();
        try
        {
            if(items.Count!=0)VerifyItems(resolver,items,token);
            foreach(var (role,anchor) in requested)
            {
                token.ThrowIfCancellationRequested();
                if(role==0||anchor==0||role==anchor||resolver.Resolve(role,false) is not
                    {Kind:MovieRelativeTargetKind.FallbackObject,Fallback:{ObjectId:>0} fallback}||
                    resolver.Resolve(anchor) is not {Kind:MovieRelativeTargetKind.AddressCandidate,
                        SelectedSlot:MovieAddressSlot.Fallback,Address:{LiteralTransformOnly:true,Position.W.Value:1,
                        Scale:{X:null,Y:null,Z:null,W:null}} address}||
                    resolver.ObjectByGuid(fallback.ObjectId.Value) is not {} actor||actor.IsAliased||
                    !resolver.Only(actor,0x0C5D8374,0x4EBF4,0x05278BC,0x076023F3)||
                    !InFolder(actor,"Characters")||resolver.ObjectByGuid(address.ObjectGuid) is not {} location||
                    !InFolder(location,"Addresses")||fallback.ObjectId==address.ObjectGuid||
                    resolver.Optional(actor,0x05278BC) is not {StringIsValidUtf8:true,StringDisplay:{Length:>0 and <=256} label}||
                    resolver.Optional(actor,0x076023F3) is not {ChildCount:1} components||
                    resolver.Find(components,0x02DCBF62) is not {} character)continue;
                var catalog=resolver.Match(resolver.Required(character,0x08FD4173),0x098A8317,0x000106C5);
                var type=resolver.Required(catalog,0x5C065);var id=resolver.Required(catalog,0x4F4);
                ulong catalogId=Resolver.Integer(id);
                if(!resolver.Only(catalog,0x0069ED58,0x04F8E898,0x4EBF4,0x5C065,0x4F4)||
                    Resolver.Integer(type)!=3||catalogId is 0 or >uint.MaxValue||
                    references.GetValueOrDefault(new(3,(uint)catalogId))!=1||
                    type.ValueExtent is not {} t||id.ValueExtent is not {} c||
                    resolver.Required(actor,0x4EBF4).ValueExtent is not {} guid)continue;
                results.Add((role,anchor),new(role,anchor,fallback.ObjectId.Value,label,guid,fallback,
                    new((uint)catalogId,t,c),address));
            }
        }
        catch(Refusal ex){throw new InvalidDataException("Conflicting script-local character or catalog.",ex);}
        return results;

        bool InFolder(Node node,string name)=>resolver.Optional(node,0x0C5D8374) is {} parent&&
            resolver.ObjectByGuid(Resolver.Integer(parent)) is {} folder&&
            resolver.Optional(folder,0x005278BC) is {StringIsValidUtf8:true} text&&text.StringDisplay==name&&
            resolver.Optional(folder,0x0C5D8374) is {} root&&Resolver.Integer(root)==0;
    }
}
