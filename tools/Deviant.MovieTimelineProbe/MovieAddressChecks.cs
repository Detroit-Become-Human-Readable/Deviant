using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Kind = Deviant.Formats.Narrative.MovieRelativeTargetKind;

internal static partial class MovieAddressChecks
{
    private const ulong Key = 0xF000000000000001, Target = 0xA000000000000011;
    private const uint Primary = 0x8E0A244, Fallback = 0xDDDAA74;
    private static byte[] U(uint value) => BitConverter.GetBytes(value);
    private static byte[] Id(uint field, ulong value) => [0xB1, .. U(field), .. BitConverter.GetBytes(value)];
    private static byte[] Text(uint field, string value) => [0x83, .. U(field), .. U((uint)value.Length), .. Encoding.ASCII.GetBytes(value)];
    private static byte[] Number(uint field, float n) => [0xA2, .. U(field), .. BitConverter.GetBytes(n)];
    private static byte[] Obj(params byte[][] children) => Container(0x88, 0, children);
    private static byte[] List(uint field, params byte[][] children) => Container(0x89, field, children);
    private static byte[] Container(byte tag, uint field, byte[][] children)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(tag); w.Write(field); w.Write((ushort)children.Length);
        int offset = 7 + 3 * children.Length;
        foreach (var child in children)
        {
            w.Write((byte)(offset >> 16)); w.Write((byte)(offset >> 8)); w.Write((byte)offset);
            offset += child.Length;
        }
        foreach (var child in children) w.Write(child);
        return stream.ToArray();
    }

    private static byte[] Record(ulong id, ulong parent, string name, params byte[][] components) =>
        Obj(Id(0x4EBF4, id), Id(0xC5D8374, parent), Text(0x5278BC, name), List(0x76023F3, components));
    private static byte[] Descriptor(uint marker, uint type, params byte[][] fields) =>
        Obj([Id(0x4F8E898, marker), Id(0x69ED58, type), .. fields]);
    private static byte[] Slot(uint tag, ulong? target = null, string context = "") => target.HasValue ?
        Descriptor(tag, 0x50DC364, Id(0x90BADA4, target.Value), Text(0xA65ACB4, context)) : Descriptor(tag, 0x50DC364);
    private static byte[] Alias(byte[]? primary = null, byte[]? fallback = null, ulong key = Key, ulong parent = 99) =>
        Record(key, parent, "Renamed - Alias", Obj(Id(0x4F8E898, 0x93609D3),
            List(0x8FD4173, primary ?? Slot(Primary), fallback ?? Slot(Fallback, Target))));
    private static byte[] Address(ulong target = Target, byte[][]? xyz = null, byte[]? rotation = null,
        byte[][]? scale = null, uint type = 0xFB1FD4D, bool duplicate = false)
    {
        var position = Descriptor(0x6A0AB2E, 0xAD40314,
            xyz ?? [Number(88, 1.5f), [0x92, .. U(89), .. BitConverter.GetBytes((short)-345)],
                [0xB2, .. U(90), .. BitConverter.GetBytes(1.000000001d)], [0x82, .. U(87), 1], Id(0x987, 9)]);
        var angles = rotation ?? Descriptor(0x6A8ABCE, 0x10C1DB3, Number(0x4EB74, -5),
            Number(0x570A98, 2), Number(0x5962C, 3));
        var transform = Descriptor(0x859AD0D, type, List(0x8FD4173, position, angles,
            Descriptor(0x599825, 0xAD40314, scale ?? []), Descriptor(998, 1)));
        var component = Obj(Id(0x4F8E898, 0x58DD3B3), List(0x6CCD6A3, transform), Text(0x999, "extension"));
        return Record(target, 0, "arbitrary", duplicate ? [component, component] : [component]);
    }

    internal static void Synthetic(MovieTimelineAction template, Action<bool, string> check)
    {
        var identity = new ResourceIdentity("idx", 9);
        var revision = new SourceRevision("idx", "stamp");
        const int start = 29;
        int offset = template.StoredAliasKeysOffset!.Value - template.StartOffset;
        byte[] Fixture(byte[]? alias = null, byte[]? address = null, ulong key = Key, byte[][]? extras = null,
            ulong? secondKey = null)
        {
            var qd = Obj(List(0x590BAE3, [Record(99, 0, "Aliases"), alias ?? Alias(), address ?? Address(), .. extras ?? []]));
            byte[] Frame(ulong k)
            {
                byte[] action = template.EncodedAction.ToArray();
                BinaryPrimitives.WriteUInt64LittleEndian(action.AsSpan(offset + 8), k);
                return action;
            }
            byte[] other = secondKey is ulong next ? Frame(next) : [];
            return [.. "COM_CONT"u8, .. U(6), .. U(13), .. U(1), .. U(2033), .. U(42), 0,
                .. Frame(key), .. other, 0, 0, .. U((uint)qd.Length), .. qd, 0, 0, 0];
        }
        MovieAddressEvidence Read(byte[] input, int[]? frames = null, string? digest = null,
            CancellationToken token = default, string index = "idx") =>
            MovieAddressEvidenceReader.Read(input, new(9,4288,1,10,0,0,input.Length,0,"test.dat"), identity,
                revision with { IndexContentId = index }, new("test.dat",0,input.Length,digest ?? Hash(input)),
                frames ?? [start], token);
        void Expect(byte[] bytes, Kind kind, string label)
        {
            var target = Read(bytes).Actions.Single().RelativeTo;
            check(target.Kind == kind && target.Address == null && !string.IsNullOrEmpty(target.Reason),
                $"address {label} ({target.Kind})");
        }
        void Reject(Action operation, string label)
        {
            try { operation(); throw new Exception("Accepted " + label); }
            catch (InvalidDataException) { check(true, "address refused " + label); }
        }
        var good = Fixture();
        var a = Read(good).Actions.Single();
        check(a.RelativeToOffset == start + offset + 8 && a.Keys.Secondary == Key &&
            a.RelativeTo is { Kind: Kind.AddressCandidate, SelectedSlot: MovieAddressSlot.Fallback,
                Primary.ObjectId: null, Fallback.ObjectId: Target, Address.ObjectGuid: Target }, "exact fallback with extra fields");
        var transform = a.RelativeTo.Address!;
        check(!transform.LiteralTransformOnly, "inspect extended addresses without using them for shared rigs");
        byte[] Literal(params byte[][] extraScaleFields)
        {
            var position = Descriptor(0x6A0AB2E,0xAD40314,Number('X',1),Number('Y',2),Number('Z',3));
            var rotation = Descriptor(0x6A8ABCE,0x10C1DB3,Number(0x4EB74,1),Number(0x570A98,0),Number(0x5962C,0));
            var attrs = List(0x8FD4173,position,rotation,Descriptor(0x599825,0xAD40314,extraScaleFields));
            return Record(Target,0,"address",Obj(Id(0x4F8E898,0x58DD3B3),List(0x6CCD6A3,Descriptor(0x859AD0D,0xFB1FD4D,attrs))));
        }
        byte[] Registry(params byte[][] objects)
        {
            var qd=Obj(List(0x590BAE3,objects));
            return [.. "QZIP\0NOCHK___"u8,.. U(1),.. U((uint)qd.Length+6),0,0,.. U((uint)qd.Length),.. qd];
        }
        byte[] Standalone(params byte[][] scale)
        {
            var attrs=List(0x8FD4173,Descriptor(0x6A0AB2E,0xAD40314,Number('X',1),Number('Y',2),Number('Z',3),Number('W',1)),
                Descriptor(0x6A8ABCE,0x10C1DB3,Number(0x4EB74,1),Number(0x570A98,0),Number(0x5962C,0)),
                Descriptor(0x599825,0xAD40314,scale));
            return Record(Target,0,"address",Obj(Id(0x4F8E898,0x58DD3B3),List(0x6CCD6A3,Descriptor(0x859AD0D,0xFB1FD4D,attrs))));
        }
        // Separate exact script-local declarations. The same object label is never
        // sufficient to qualify the component type, catalog pair or alias slot.
        const ulong character=0xFE01020304050607,role=0xFA01020304050607;
        byte[] Cast(uint marker=0x02DCBF62,uint modelType=3,uint catalog=77,ulong folder=101,
            bool conflicting=false,bool duplicate=false,string context="",float w=1)
        {
            var actor=Record(character,folder,"anything",Obj(Id(0x4F8E898,marker),List(0x8FD4173,
                Descriptor(0x098A8317,0x106C5,Id(0x5C065,modelType),Id(0x4F4,catalog)))));
            var position=Descriptor(0x6A0AB2E,0xAD40314,Number('X',1),Number('Y',2),Number('Z',3),Number('W',w));
            var angles=Descriptor(0x6A8ABCE,0x10C1DB3,Number(0x4EB74,0),Number(0x570A98,0),Number(0x5962C,1));
            var address=Record(Target,102,"other",Obj(Id(0x4F8E898,0x58DD3B3),List(0x6CCD6A3,
                Descriptor(0x859AD0D,0xFB1FD4D,List(0x8FD4173,position,angles,Descriptor(0x599825,0xAD40314))))));
            var alias=Alias(conflicting?Slot(Primary,22):Slot(Primary),Slot(Fallback,character,context),role);
            var body=Fixture(address:address,extras:[Record(101,0,"Characters"),Record(102,0,"Addresses"),
                actor,alias,..(duplicate?new[]{actor}:System.Array.Empty<byte[]>())]);
            return [.. "COM_CONT"u8,..U(6),..U(22),..U(2),..U(2033),..U(42),0,..U(3),..U(77),0,..body[29..]];
        }
        MovieLocalCharacter? Local(byte[] raw,string? hash=null)=>MovieAddressEvidenceReader.ReadLocalCharacters(
            raw,new(9,4288,1,10,0,0,raw.Length,0,"test.dat"),identity,revision,
            new("test.dat",0,raw.Length,hash??Hash(raw)),[(role,Key)],[]).GetValueOrDefault((role,Key));
        var local=Local(Cast());
        check(local is {ObjectGuid:character,AliasKey:role,Catalog.CatalogId:77,Address.ObjectGuid:Target}&&
            local.GuidExtent.Container==identity&&local.Catalog.IdExtent.Container==identity,
            "typed local character fallback preserves catalog, address and declaration extents");
        check(Local(Cast(marker:0x08DE9AD5))==null&&Local(Cast(modelType:29))==null&&Local(Cast(catalog:78))==null,
            "script item, wrong catalog type and missing outer catalog cannot impersonate a character");
        check(Local(Cast(folder:102))==null&&Local(Cast(context:"foreign"))==null&&Local(Cast(conflicting:true))==null&&
            Local(Cast(w:0))==null,"foreign folder/context, overlapping alias slots and zero-W address stay unqualified");
        check(Local(Cast(duplicate:true))==null,"duplicate local character GUID stays unqualified");
        Reject(()=>Local(Cast(),new string('f',64)),"stale local cast source");
        var stored=Registry(Standalone());
        var extent=new SourceExtent("test.dat",2048,stored.Length,Hash(stored));
        var declaration=GameObjectRegistryReader.ReadGroup(stored,identity,revision,11,extent).Objects.Single().GuidExtent;
        MovieStoredAddress Resolve(byte[] raw,ulong guid=Target,DecodedExtent? field=null)=>
            GameObjectRegistryReader.ReadLiteralAddress(raw,revision,extent with{Length=raw.Length,PayloadSha256=Hash(raw)},guid,field??declaration);
        check(Resolve(stored) is {ObjectGuid:Target,Position.W.Value:1,LiteralTransformOnly:true},
            "exact registry declaration resolves a full-width standalone address");
        Reject(()=>Resolve(stored,(uint)(Target&0xffffffff)), "registry address low word collision");
        Reject(()=>Resolve(stored,field:declaration with{Offset=declaration.Offset+1}),"wrong address extent");
        Reject(()=>Resolve(Registry(Standalone(),Standalone())),"duplicate registry address");
        Reject(()=>Resolve(Registry(Standalone(Text(0x0F7EE174,"scale")))),"variable-backed registry address");
        Reject(()=>Resolve(Registry(Record(Target,0,"entity"))),"moving registry entity");
        Reject(()=>GameObjectRegistryReader.ReadLiteralAddress(stored,revision,extent with{PayloadSha256=new string('0',64)},
            Target,declaration),"stale registry digest");
        check(Read(Fixture(address:Literal())).Actions.Single().RelativeTo.Address?.LiteralTransformOnly==true,
            "plain stored address can be considered for a shared rig");
        check(Read(Fixture(address:Literal(Text(0x0F7EE174,"scale")))).Actions.Single().RelativeTo.Address?.LiteralTransformOnly==false,
            "VariableId scale override stays inspectable but excluded from shared rigs");
        check(transform.Position is { X.Value: 1.5, Y.Value: -3.45, Z.Value: 1.000000001, W.Value: 1 } &&
            transform.Rotation is { Head.Value: -5, Pitch.Value: 2, Roll.Value: 3 } &&
            transform.Scale is { X: null, Y: null, Z: null, W: null }, "four numeric encodings, raw HPR and absent scale");
        check(Read(Fixture(Alias(Slot(Primary, Target), Slot(Fallback)), Address(scale: [Number(88, 2)])))
            .Actions.Single().RelativeTo is { SelectedSlot: MovieAddressSlot.Primary, Address.Scale: { X.Value: 2, Y: null } },
            "direct address with partially populated scale");
        check(Read(Fixture(Alias(Slot(Primary, 0)))).Actions.Single().RelativeTo is
            { Primary.ObjectId: 0, SelectedSlot: MovieAddressSlot.Fallback, Address: not null }, "explicit zero primary retained");
        var numeric = Descriptor(Fallback, 0x50DC364, Id(0x90BADA4, Target), Id(0xA65ACB4, 0));
        check(Read(Fixture(Alias(fallback:numeric))).Actions.Single().RelativeTo is
            { Fallback.Context.Status: MovieAliasTargetContextStatus.Numeric, Address: not null },
            "explicit numeric local context retained");
        Expect(Fixture(key: 0), Kind.Null, "null secondary");
        Expect(Fixture(key: 1), Kind.MissingAlias, "matching low word only");
        Expect(Fixture(Alias(parent: 100)), Kind.MissingAlias, "unrelated parent");
        Expect(Fixture(Alias(Slot(Primary, 55), Slot(Fallback))), Kind.DirectObject, "another object can move");
        Expect(Fixture(address: Address(17)), Kind.FallbackObject, "no label or low-word joins");
        Expect(Fixture(Alias(fallback: Slot(Fallback))), Kind.MissingTarget, "both slots empty");
        Expect(Fixture(Alias(fallback: Slot(Fallback, Target, "foreign"))), Kind.NonLocalContext, "nonlocal fallback");
        Expect(Fixture(Alias(Slot(Primary, 0, "foreign"))), Kind.Malformed, "foreign empty primary");
        Expect(Fixture(Alias(Slot(Primary, 44, "foreign"), Slot(Fallback))), Kind.NonLocalContext, "nonlocal primary");
        Expect(Fixture(Alias(Slot(Primary, 1))), Kind.Ambiguous, "dual populated slots");
        Expect(Fixture(extras: [Alias()]), Kind.Ambiguous, "repeated alias");
        Expect(Fixture(extras: [Address()]), Kind.Ambiguous, "repeated target");
        Expect(Fixture(extras: [Record(888, 0, "Aliases")]), Kind.Ambiguous, "repeated alias group");
        Expect(Fixture(address: Address(duplicate: true)), Kind.Ambiguous, "repeated address component");
        Expect(Fixture(address: Address(type: 1)), Kind.Malformed, "wrong transform type");
        Expect(Fixture(address: Address(scale: [Text(88,"2")])), Kind.Malformed, "malformed populated scale");
        Expect(Fixture(address: Address(xyz: [Number(88, 1)])), Kind.Malformed, "missing position axes");
        Expect(Fixture(address: Address(xyz: [Number(88, float.NaN)])), Kind.Malformed, "nonfinite axis");
        Expect(Fixture(address: Address(xyz: [Number(88, 1), Number(88, 1)])), Kind.Ambiguous, "repeated axis");
        Expect(Fixture(address: Address(rotation: Descriptor(0x6A8ABCE, 0x10C1DB3))), Kind.Malformed, "missing angles");
        Expect(Fixture(Alias(fallback: Descriptor(Fallback, 0x50DC364, Id(0x90BADA4, Target)))), Kind.Malformed, "missing context");
        Expect(Fixture(Alias(fallback: Descriptor(Fallback, 0x50DC364, Id(0x90BADA4, Target),
            Text(0xA65ACB4,""), Text(0xA65ACB4,"")))), Kind.Ambiguous, "duplicate context");
        Expect(Fixture(Alias(Slot(Primary, Target), Slot(Primary, Target))), Kind.Ambiguous, "duplicate primary slot");
        Expect(Fixture(Alias(fallback: Descriptor(Fallback, 0x50DC364, [0x81,.. U(0x90BADA4),17], Text(0xA65ACB4,"")))),
            Kind.Malformed, "narrow target ID");
        var mixed = Fixture(extras: [Alias(key: 44, fallback: Slot(Fallback, 22)), Address(22, type: 1)], secondKey: 44);
        check(Read(mixed, [start+template.EncodedAction.Length, start]).Actions is
            [{ RelativeTo.Kind: Kind.AddressCandidate }, { RelativeTo.Kind: Kind.Malformed }], "failure scoped to its own action");
        Reject(() => Read(good, digest: new string('0', 64)), "foreign digest");
        Reject(() => Read(good, index: "stale"), "foreign revision");
        Reject(() => Read(good, [start, start]), "repeated action");
        Reject(() => Read(good, [start+1]), "wrong frame");
        var foreignClip = good.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(foreignClip.AsSpan(24), 43);
        Reject(() => Read(foreignClip), "missing outer clip identity");
        var duplicateHeader = good.ToArray();
        int trailer = start + template.EncodedAction.Length;
        int candidate = trailer - 16;
        duplicateHeader.AsSpan(candidate, 2).Clear();
        BinaryPrimitives.WriteInt32LittleEndian(duplicateHeader.AsSpan(candidate+2), good.Length-candidate-9);
        duplicateHeader[candidate+6] = 0x88;
        try { Read(duplicateHeader); throw new Exception("Accepted competing trailer headers"); }
        catch (InvalidDataException error) when (error.Message.Contains("Ambiguous movie trailer"))
        { check(true, "competing QD object headers rejected"); }
        Reject(() => Read(good[..^1]), "truncated trailer");
        Reject(() => Read(good, new int[MovieAddressEvidenceReader.MaximumActions+1]), "action cap");
        try { Read(good, token: new(true)); throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) { check(true,"address cancellation"); }
    }

    private static string Hash(ReadOnlySpan<byte> input) => Convert.ToHexStringLower(SHA256.HashData(input));
}
