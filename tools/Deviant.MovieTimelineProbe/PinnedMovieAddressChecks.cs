using System.Buffers.Binary;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Kind = Deviant.Formats.Narrative.MovieRelativeTargetKind;

internal static partial class MovieAddressChecks
{
    private sealed record Pin(int Ordinal, uint Id, uint Package, int Offset, int Length, string Sha, int Trailer,
        int Actions=0, int Addresses=0, int Direct=0, int Null=0);
    private static readonly Pin[] Pins =
    [
        new(232613,16453,16,1121216512,102333,"75e332e1cdffdc81d5a36cc1d48dde04626603a3c5c992fc456e8bec166ec71b",85650,22,18,4,0),
        new(232195,15769,16,1070657536,328682,"76979aee2cbc283756ba75223276003c34fa266d05a5841660cef7e5bf0268a4",292778,66,16,38,12),
        new(129357,11631,10,744464384,3934,"bf93aab8f559b4271744a1f568477ac4087daf0936945e0c2af22644c42d2ccb",1299,2,1,1,0)
    ];

    internal static void Pinned(string directory) => VisitScripts(directory, Pins, 10899998, CheckAddresses);

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException("Pinned movie script: " + reason);
    }

    private static void VisitScripts(string directory, Pin[] pins, int limit,
        Action<Pin,ResourceRecord,SourceRevision,byte[],CancellationToken> check)
    {
        const int indexSize = 10465049;
        const string indexSha = "e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var provider = new FileRevisionProvider();
        int total = 0;
        Require(Path.IsPathFullyQualified(directory), "absolute local installation path required");
        VolumeSource Capture(uint package, string file)
        {
            var path = Path.Combine(directory, file);
            var stamp = provider.Capture(path);
            Require(stamp is { Exists: true, Reliable: true, Error: null }, "source stamp");
            return new(package, file, path, stamp);
        }
        byte[] Read(VolumeSource file, long offset, int length, string sha)
        {
            token.ThrowIfCancellationRequested();
            Require(length <= limit-total && IndexLayout.InBounds(offset,length,file.Stamp.Length), "read cap");
            using var handle = SourceIdentity.OpenPinned(file.FilePath);
            SourceIdentity.EnsureUnchanged(provider, handle, file.FilePath, file.Stamp);
            var bytes = new byte[length];
            total += length;
            int read = 0;
            while (read < length)
            {
                token.ThrowIfCancellationRequested();
                int count = RandomAccess.Read(handle, bytes.AsSpan(read), offset+read);
                if (count == 0) throw new EndOfStreamException();
                read += count;
            }
            SourceIdentity.EnsureUnchanged(provider, handle, file.FilePath, file.Stamp);
            Require(Hash(bytes)==sha, "digest mismatch");
            return bytes;
        }

        var idx = Capture(0, "BigFile_PC.idx");
        Require(idx.Stamp.Length == indexSize, "index length");
        var index = Read(idx,0,indexSize,indexSha);
        var rows = new Dictionary<int,ResourceRecord>();
        var expected = pins.ToDictionary(p=>p.Id);
        for (int at=IndexLayout.HeaderLength, ordinal=0; at<index.Length; at+=IndexLayout.RecordLength, ordinal++)
        {
            if ((ordinal&2047)==0) token.ThrowIfCancellationRequested();
            if (BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(at))!=4288 ||
                !expected.TryGetValue(BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(at+8)), out var pin)) continue;
            var row=IndexLayout.ReadRecord(index.AsSpan(at,IndexLayout.RecordLength),ordinal,"BigFile_PC");
            Require(ordinal==pin.Ordinal && row.Package==pin.Package && row.Offset==pin.Offset &&
                row.StoredSize==pin.Length && rows.TryAdd(ordinal,row),"missing or ambiguous locator");
        }
        Require(rows.Count==pins.Length,"incomplete index");
        var volumes=pins.Select(p=>p.Package).Distinct().Order().Select(p=>Capture(p,IndexLayout.VolumeName("BigFile_PC",p))).ToArray();
        var revision=new SourceRevision(indexSha,SourceIdentity.PhysicalStamp(volumes));
        foreach (var p in pins)
        {
            var row=rows[p.Ordinal];
            var bytes=Read(volumes.Single(v=>v.Package==p.Package),p.Offset,p.Length,p.Sha);
            check(p,row,revision,bytes,token);
        }
        foreach(var file in volumes.Append(idx)) Require(provider.Capture(file.FilePath)==file.Stamp,"source changed");
        Require(total==limit,"unexpected read total");
        Console.WriteLine($"PASS pinned index and {pins.Length} script reads, {total} bytes.");
    }

    private static void CheckAddresses(Pin p, ResourceRecord row, SourceRevision revision, byte[] bytes, CancellationToken token)
    {
            var offsets = new List<int>();
            if (p.Ordinal==232613)
            {
                var list=new MovieTimelineReader().DecodePrefix(4288,bytes,16919,60241,token);
                Require(list is { Complete:true, ListEnd:60241, Actions.Count:86,
                    ListSha256:"4983157d7a07eec34cedf84a10d2a209addd108df5a80c47503527d3d1a69dd6" }, "Fun Fair list");
                offsets.AddRange(list.Actions.Where(a=>a.AnimationReference!=null).Select(a=>a.StartOffset));
            }
            else
            {
                // Independent framed controls. No claim that the frames form a single movie list.
                ReadOnlySpan<byte> signature=[0xba,0x0f,0,0,6,0,0,0,.. "COM_CONT"u8];
                for (int at=0; at<=p.Trailer-signature.Length; at++)
                {
                    if (!bytes.AsSpan(at,signature.Length).SequenceEqual(signature)) continue;
                    Require(offsets.Count<p.Actions,"extra action");
                    offsets.Add(at);
                }
            }
            Require(offsets.Count==p.Actions,"frame count");
            var report=MovieAddressEvidenceReader.Read(bytes,row,new(revision.IndexContentId,p.Ordinal),revision,
                new(row.VolumeName,p.Offset,p.Length,p.Sha),offsets,token);
            var actions=report.Actions;
            Require(report.TrailerOffset==p.Trailer && report.Source.PayloadSha256==p.Sha && report.Revision==revision &&
                actions.Count==p.Actions && actions.Count(a=>a.RelativeTo.Kind==Kind.AddressCandidate)==p.Addresses &&
                actions.Count(a=>a.RelativeTo.Kind==Kind.DirectObject)==p.Direct &&
                actions.Count(a=>a.RelativeTo.Kind==Kind.Null)==p.Null,"classification counts "+p.Ordinal);
            MovieActionAddress Frame(int start)=>actions.Single(a=>a.StartOffset==start);
            if (p.Ordinal==232613)
            {
                var alice=Frame(30913);
                var luther=Frame(31272);
                Require(alice.Keys.Primary==0x66C13C05F53E1BD0 && luther.Keys.Primary==0x8005BFC839F67632 &&
                    alice.KeysOffset==31120 && luther.KeysOffset==31480 && alice.Keys.Secondary==0x05C4B3C40EE300D5 &&
                    alice.RelativeTo==luther.RelativeTo && alice.RelativeTo is { SelectedSlot:MovieAddressSlot.Fallback,
                        AliasGuidOffset:88637, Primary.ObjectId:null, Fallback.ObjectIdOffset:88851,
                        Address:{ ObjectGuid:0x6EAF8C26FB4CDF67, GuidOffset:98894, TransformOffset:98989,
                            Position:{ X.Offset:99119,Y.Offset:99128,Z.Offset:99137,W.Value:1 },
                            Rotation:{ Head.Offset:99208,Pitch.Offset:99217,Roll.Offset:99226 },
                            Scale:{ X:null,Y:null,Z:null,W:null } } },"shared address proof");
                Require(Frame(50123).RelativeTo.Address?.ObjectGuid==0x9C97E71285B621CE &&
                    Frame(50484).RelativeTo==Frame(50123).RelativeTo &&
                    Frame(50846).RelativeTo==alice.RelativeTo && Frame(51191).RelativeTo==alice.RelativeTo &&
                    Frame(59320).RelativeTo.Address?.ObjectGuid==0x5D3B822D4E4592CE &&
                    Frame(59679).RelativeTo==Frame(59320).RelativeTo,"overlapping layers keep distinct addresses");
            }
            if (p.Ordinal==232195)
                Require(Frame(19280).RelativeTo.Primary?.ObjectId==0x08761C1CEF909E91 &&
                    Frame(19640).RelativeTo==Frame(19996).RelativeTo &&
                    Frame(20350).RelativeTo.Address is { ObjectGuid:0x18A2731A50BFEA33, Rotation.Head.Value:180 } &&
                    Frame(20713).RelativeTo.Kind==Kind.Null,"car reference changes and direct character references");
            if (p.Ordinal==129357)
                Require(Frame(731).Keys.Secondary==Frame(357).Keys.Primary &&
                    Frame(731).RelativeTo is { Kind:Kind.DirectObject, Primary.ObjectId:0x9199A4384D3E8978, Address:null } &&
                    Frame(357).RelativeTo.Address is { ObjectGuid:0x362E892F6BD94C0F, Position.X.Offset:3249 },
                    "rigid prop references another object, not that object's address");
            Console.WriteLine($"PASS {p.Ordinal} actions {p.Actions}, addresses {p.Addresses}, direct {p.Direct}, null {p.Null}");
    }
}
