using System.Buffers.Binary;
using Deviant.Assets;

namespace Deviant.Formats.Scenes;

public sealed record NativeAuxiliaryReferenceField(string Field,ResourceReference Reference,DecodedExtent Extent);
/// <summary>Bounded typed pair windows for the observed PHYBATCH v10 and DECALPRO v4 envelopes.
/// Unknown remaining fields remain raw; this does not qualify physics, decal or runtime behavior.</summary>
public static class NativeAuxiliaryReferenceReader
{
    public static bool TryRead(NativeObjectFrame frame,out IReadOnlyList<NativeAuxiliaryReferenceField> fields,
        CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(frame);token.ThrowIfCancellationRequested();
        fields=[];
        var raw=frame.RawPayload.Span;
        if(frame.Identity.MemberPath==null||frame.PayloadExtent.Container.MemberPath!=null||
            frame.Identity.IndexContentId!=frame.PayloadExtent.Container.IndexContentId||
            frame.Identity.Ordinal!=frame.PayloadExtent.Container.Ordinal||frame.PayloadExtent.Offset<0||
            frame.PayloadExtent.Length!=raw.Length||frame.PayloadExtent.Offset>long.MaxValue-raw.Length)
            return false;
        if(frame.NativeType==2140)
        {
            if(frame.ClassCount!=1||raw.Length!=33||Word(raw,0)!=1||!raw.Slice(4,8).SequenceEqual("PHYBATCH"u8)||
                Word(raw,12)!=10||raw[16]!=0||Word(raw,17)!=2201||Word(raw,25)!=2018||
                Word(raw,21)==0||Word(raw,29)==0)return false;
            fields=[Field("PHYBATCH.Reference0",17),Field("PHYBATCH.Reference1",25)];
            return true;
        }
        if(frame.NativeType==2219&&frame.ClassCount==4&&
            new SceneEntityReader().TryRead(frame,out var entity,out _,token)&&entity!=null)
        {
            int at=entity.NextClassOffset;
            if(at<0||raw.Length-at!=29||!raw.Slice(at,8).SequenceEqual("DECALPRO"u8)||
                Word(raw,at+8)!=4||Word(raw,at+12)!=2232||Word(raw,at+16)==0)return false;
            fields=[Field("DECALPRO.Reference0",at+12)];
            return true;
        }
        return false;

        NativeAuxiliaryReferenceField Field(string name,int at)
            =>new(name,SceneEntityReader.ReadReference(frame.RawPayload.Span,at,frame.Identity)!,
                new(frame.PayloadExtent.Container,checked(frame.PayloadExtent.Offset+at),8));
    }
    private static uint Word(ReadOnlySpan<byte> raw,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(raw[at..]);
}
