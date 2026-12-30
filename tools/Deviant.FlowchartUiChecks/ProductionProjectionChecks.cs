using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media.Imaging;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Desktop;
using Deviant.Browser;
using Deviant.Formats.Narrative;
using Deviant.Formats.Textures;

internal sealed record ActualVisualFixture(FlowchartRenderProjection Projection,FlowchartMenuDocument Chart,IReadOnlyDictionary<string,string> Labels);
internal static class ProductionProjectionChecks
{
    internal static IEnumerable<FlowchartMenuDocument> ChoiceFixtures(string? directory)
    {
        if(directory is null)
        {
            var xml=new FlowchartXmlElement("node",new Dictionary<string,string>(),[],"");
            var nodes=new List<FlowchartMenuNode>
            {
                new("1","choice",0,0,0,null,null,null,xml),
                new("2","action",500,0,0,"Follow",null,null,xml),
                new("3","action",0,76,0,"Nearby",null,null,xml),
                new("4","event",-500,0,0,"Before",null,null,xml)
            };
            for(int i=0;i<8;i++)nodes.Add(new($"option-{i}","subchoice",null,null,null,
                $"Choice number {i}",$"key_{i}","1",xml));
            yield return new("MENU_FLOWCHART_FIXTURE.gfx","Fixture",0,0,0,0,0,0,0,"fixture","fixture",
                xml,nodes,[new("1","2","right","left",null,null,xml),
                    new("option-0","2","right","left","-3","5",xml),
                    new("option-7","2","right","left","2","-5",xml),
                    new("4","option-7","right","left","0","0",xml)]);
            yield break;
        }

        // Explicit opt-in. One index read and three bounded menu reads. No labels, images or audio.
        using var index=File.OpenRead(Path.Combine(directory,"BigFile_PC.idx"));
        Check(index.Length==10465049,"pinned index size");
        var data=new byte[index.Length];
        index.ReadExactly(data);
        Check(Convert.ToHexStringLower(SHA256.HashData(data))=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4",
            "pinned menu index");
        (int Ordinal,uint Id,int Offset,int Size,string Sha,int Children)[] pins=[
            (137557,136,293982208,932938,"124ce34fa512122b5f0ffb130e5c643ebc5096c9a657b8b04daf96cb56191a48",14),
            (137603,181,314370048,1064775,"d987e4fd4cb5d96d21de384ece5930913a75c8f8e491df9805c6e5261195db4f",39),
            (137591,163,308615168,688536,"73441704557ee1dd1e90c9325417941a745ce6c6962a82da95f33291ecfc7ee4",8)];
        using var volume=File.OpenHandle(Path.Combine(directory,"BigFile_PC.d11"),FileMode.Open,FileAccess.Read,FileShare.Read);
        foreach(var pin in pins)
        {
            var row=Deviant.Core.IndexLayout.ReadRecord(data.AsSpan(105+28*pin.Ordinal,28),pin.Ordinal,"BigFile_PC");
            Check(row.Type==18002&&row.Id==pin.Id&&row.Package==11&&row.Offset==pin.Offset&&row.StoredSize==pin.Size,
                $"exact menu locator {pin.Ordinal}");
            var raw=new byte[pin.Size];
            FlowchartMenuDocument doc;
            try
            {
                for(int at=0;at<raw.Length;)
                {
                    int read=RandomAccess.Read(volume,raw.AsSpan(at),pin.Offset+at);
                    if(read==0)throw new EndOfStreamException();
                    at+=read;
                }
                Check(Convert.ToHexStringLower(SHA256.HashData(raw))==pin.Sha,"exact menu hash");
                doc=new FlowchartMenuReader().Read(raw);
            }
            finally {Array.Clear(raw);}
            Check(doc.Nodes.Count(n=>n.Type=="subchoice"&&!n.HasAuthoredPosition)==pin.Children,"pinned subchoice count");
            yield return doc;
        }
    }

    internal static (FlowchartRenderProjection Off,FlowchartRenderProjection On) ChoiceViews(FlowchartMenuDocument chart)
    {
        var empty=new Dictionary<string,string>();
        var off=FlowchartProjection.Build(chart,empty,empty);
        var on=FlowchartProjection.Build(chart,empty,empty,priorSession:off.Session,showHiddenNodes:true);
        using var a=JsonDocument.Parse(off.Json);using var b=JsonDocument.Parse(on.Json);
        Check(off.Session==on.Session&&off.NestedChoices.Count==0&&!a.RootElement.TryGetProperty("choices",out _)&&
            a.RootElement.GetProperty("nodes").GetRawText()==b.RootElement.GetProperty("nodes").GetRawText()&&
            off.Placements.Count==on.Placements.Count&&off.Placements.All(p=>on.Placements.GetValueOrDefault(p.Key)==p.Value),
            $"{chart.MenuName} identical authored centers, sizes and session");
        var ids=chart.Nodes.Where(n=>n.Type=="subchoice"&&!n.HasAuthoredPosition).Select(n=>n.Id).ToArray();
        Check(ids.SequenceEqual(on.NestedChoices.Select(n=>n.Id))&&ids.All(id=>!off.NodeIds.Contains(id)&&
            on.NodeIds.Contains(id)&&!on.Placements.ContainsKey(id)),"child selection without invented placements");
        var ordinary=a.RootElement.GetProperty("edges").EnumerateArray().ToArray();
        var all=b.RootElement.GetProperty("edges").EnumerateArray().ToArray();
        Check(all.Length==chart.Links.Count&&all.Select((edge,i)=>{
            var l=chart.Links[i];
            return edge.GetProperty("id").GetString()==$"link-{i}"&&edge.GetProperty("source").GetString()==l.Origin&&
                edge.GetProperty("target").GetString()==l.Target&&edge.GetProperty("sourceSide").GetString()==l.OriginPoint&&
                edge.GetProperty("targetSide").GetString()==l.TargetPoint&&edge.GetProperty("offsetOrigin").GetString()==l.OffsetOrigin&&
                edge.GetProperty("offsetTarget").GetString()==l.OffsetTarget&&edge.GetProperty("anchors").GetString()==l.Authored.Attributes.GetValueOrDefault("anchors");
        }).All(x=>x),"all source IDs, directions, offsets and guides retained");
        var direct=chart.Links.Where(l=>off.Placements.ContainsKey(l.Origin)&&off.Placements.ContainsKey(l.Target)).ToArray();
        Check(ordinary.Select(e=>e.GetRawText()).SequenceEqual(all.Where(e=>
            off.Placements.ContainsKey(e.GetProperty("source").GetString()!)&&off.Placements.ContainsKey(e.GetProperty("target").GetString()!))
            .Select(e=>e.GetRawText())),"ordinary link projection unchanged");
        int incoming=off.Placements.Keys.Count(id=>!direct.Any(l=>l.Target==id)&&chart.Links.Any(l=>l.Target==id));
        int isolated=off.Placements.Keys.Count(id=>!direct.Any(l=>l.Origin==id||l.Target==id)&&chart.Links.Any(l=>l.Origin==id||l.Target==id));
        int members=ids.Count(id=>!chart.Links.Any(l=>l.Origin==id||l.Target==id));
        var expected=chart.MenuName switch
        {
            "MENU_FLOWCHART_01C.gfx"=>(34,36,1,1,12),
            "MENU_FLOWCHART_07M.gfx"=>(75,92,8,2,25),
            "MENU_FLOWCHART_07K.gfx"=>(44,44,0,0,8),
            "MENU_FLOWCHART_FIXTURE.gfx"=>(1,4,0,1,6),
            _=>throw new Exception("Unexpected directed fixture.")
        };
        Check((ordinary.Length,all.Length,incoming,isolated,members)==expected,
            $"{chart.MenuName} ordinary={ordinary.Length}, expanded={all.Length}, restored incoming={incoming}, isolated restored={isolated}, membership only={members}");
        if(chart.MenuName=="MENU_FLOWCHART_07K.gfx")
            Check(on.NestedChoices.Single(c=>c.Id=="46").Parent=="44"&&chart.Links.All(l=>l.Origin!="46"&&l.Target!="46"),
                "07K option 46 belongs to 44 without a story link");
        return (off,on);
    }

    internal static async Task<int> RunSelectedPreviewChecksAsync()
    {
        // Nine wholly synthetic BC3 image bindings. No retail source or pixels.
        var fixture=MakeNineThumbnailFixture();
        var source=new object();
        var nodes=Enumerable.Range(1,9).Select(i=>new FlowchartMenuNode(i.ToString(CultureInfo.InvariantCulture),"checkpoint",i*100,0,0,
            "Fixture",null,null,new FlowchartXmlElement("checkpoint",new Dictionary<string,string>(),[],""))
            {ThumbnailStatus=FlowchartThumbnailStatus.Exact,ThumbnailBinding=new((ushort)i,$"test_image_{i}")}).ToArray();
        string sha=Convert.ToHexString(SHA256.HashData(fixture.Bytes)).ToLowerInvariant();
        var chart=new FlowchartMenuDocument("MENU_FLOWCHART_TEST.gfx","Fixture",0,0,fixture.GfxOffset,fixture.GfxLength,0,0,0,sha,sha,
            new FlowchartXmlElement("data",new Dictionary<string,string>(),[],""),nodes,[]){GfxDescriptorValue=9};
        var keys=nodes.Select(n=>SelectedPreviewKey.Create(source,chart,fixture.Bytes,n)!).ToArray();
        using var slot=new FlowchartSelectedPreviewSlot();
        var budget=new AssetMemoryBudget(FlowchartSelectedPreviewSlot.DecodeScratchBytes);
        FlowchartThumbnailPreview Decode(SelectedPreviewKey key,CancellationToken token)=>new FlowchartThumbnailDecoder().Decode(
            key.MenuBytes,key.Chart.InputSha256,key.Chart.GfxOffset,key.Chart.GfxLength,key.Chart.GfxDescriptorValue,
            key.CharacterId,key.ClassName,token:token);

        var prefetched=keys.Take(8).ToDictionary(k=>k.NodeId,k=>FlowchartProjection.EncodePng(Decode(k,default)));
        int lazyCalls=0,reused=0;
        foreach(var key in keys.Take(8))
        {
            await slot.Request(key,budget,true,ct=>{ct.ThrowIfCancellationRequested();Interlocked.Increment(ref reused);return FlowchartSelectedPreviewSlot.FromPrefetchedPng(prefetched[key.NodeId]);})!;
            var value=slot.Get(key);
            Check(value.State==SelectedPreviewState.Ready&&value.Image is { IsFrozen:true, PixelWidth:5, PixelHeight:3 }&&
                budget.UsedBytes==FlowchartSelectedPreviewSlot.RetainedBytes,"selected prefetched image "+key.NodeId+" reuses bounded PNG");
        }
        Check(reused==8&&lazyCalls==0&&prefetched.Count==8,"chapter prefetch8 unchanged");
        var ninth=keys[8];Check(slot.Get(ninth).State==SelectedPreviewState.Empty&&!prefetched.ContainsKey(ninth.NodeId),"ninth initially deferred, not missing or failed");
        await slot.Request(ninth,budget,false,ct=>{Interlocked.Increment(ref lazyCalls);return FlowchartSelectedPreviewSlot.FromDecoded(Decode(ninth,ct));})!;
        var ninthImage=slot.Get(ninth).Image!;
        byte[] firstPixel=new byte[5*3*4];ninthImage.CopyPixels(firstPixel,5*4,0);
        Check(lazyCalls==1&&slot.Get(ninth).State==SelectedPreviewState.Ready&&ninthImage.IsFrozen&&firstPixel.Take(4).SequenceEqual(new byte[]{255,0,0,255})&&
            budget.UsedBytes==FlowchartSelectedPreviewSlot.RetainedBytes,"ninth exact GFx binding decodes distinct known blue pixels on demand");
        Check(slot.Request(ninth,budget,false,_=>throw new Exception("Duplicate request")) is null,"inspector refresh does not decode selection again");
        Check(prefetched.Count==8&&slot.Get(keys[7]).State==SelectedPreviewState.Empty,"lazy image never joins the eight graph prefetch payloads");
        slot.Retire();Check(budget.UsedBytes==0&&slot.Get(ninth).State==SelectedPreviewState.Empty,"selection retirement releases sole image and reservation");

        var unresolvedNodes=new[]{
            nodes[0] with {ThumbnailStatus=FlowchartThumbnailStatus.Missing,ThumbnailBinding=null},
            nodes[1] with {ThumbnailStatus=FlowchartThumbnailStatus.Ambiguous},
            nodes[2] with {ThumbnailStatus=FlowchartThumbnailStatus.NotApplicable}};
        var unresolvedChart=chart with {Nodes=unresolvedNodes};
        Check(unresolvedNodes.All(node=>SelectedPreviewKey.Create(source,unresolvedChart,fixture.Bytes,node) is null)&&
            SelectedPreviewKey.Create(source,chart,fixture.Bytes,nodes[0] with {}) is null,"missing/ambiguous/non-image and foreign node instances never admitted");
        var small=new AssetMemoryBudget(FlowchartSelectedPreviewSlot.DecodeScratchBytes-1);
        await slot.Request(ninth,small,false,_=>throw new Exception("Budget-denied decode ran"))!;
        Check(slot.Get(ninth).State==SelectedPreviewState.MemoryUnavailable&&small.UsedBytes==0,"memory denial distinct from unsupported image, no decode");
        slot.Retire();
        await slot.Request(ninth,budget,false,_=>throw new InvalidDataException("Synthetic unsupported framing"))!;
        Check(slot.Get(ninth).State==SelectedPreviewState.Unsupported&&budget.UsedBytes==0,"unsupported decode remains distinct and releases scratch");
        slot.Retire();

        // Cancellation-resistant old decoder deliberately completes late. The queued
        // superseded selection must never run and the newest exact key alone publishes.
        using var started=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        int staleCalls=0,latestCalls=0;
        var blocked=slot.Request(ninth,budget,false,_=>{started.Set();if(!release.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException("Fixture release");return FlowchartSelectedPreviewSlot.FromDecoded(Decode(ninth,default));})!;
        Check(started.Wait(TimeSpan.FromSeconds(5))&&budget.UsedBytes==FlowchartSelectedPreviewSlot.DecodeScratchBytes,"only one selected decode reserves scratch");
        var stale=slot.Request(keys[7],budget,false,_=>{Interlocked.Increment(ref staleCalls);return FlowchartSelectedPreviewSlot.FromDecoded(Decode(keys[7],default));})!;
        var latest=slot.Request(keys[6],budget,false,ct=>{Interlocked.Increment(ref latestCalls);return FlowchartSelectedPreviewSlot.FromDecoded(Decode(keys[6],ct));})!;
        Check(slot.Get(ninth).State==SelectedPreviewState.Empty&&slot.Get(keys[6]).State==SelectedPreviewState.Loading&&budget.UsedBytes==FlowchartSelectedPreviewSlot.DecodeScratchBytes,"new selection cancels stale publication while waiting for its scratch");
        release.Set();await Task.WhenAll(blocked,stale,latest).WaitAsync(TimeSpan.FromSeconds(10));
        Check(staleCalls==0&&latestCalls==1&&slot.Get(keys[6]).State==SelectedPreviewState.Ready&&slot.Get(ninth).State==SelectedPreviewState.Empty&&
            budget.PeakBytes<=FlowchartSelectedPreviewSlot.DecodeScratchBytes,"latest wins, queued stale skipped, no parallel scratch");
        var newSource=new object();var nextKey=SelectedPreviewKey.Create(newSource,chart,fixture.Bytes.ToArray(),nodes[6])!;
        Check(slot.Get(nextKey).State==SelectedPreviewState.Empty,"different source generation with same node ID is not a cache hit");
        await slot.Request(nextKey,budget,false,ct=>FlowchartSelectedPreviewSlot.FromDecoded(Decode(nextKey,ct)))!;
        Check(slot.Get(nextKey).State==SelectedPreviewState.Ready&&slot.Get(keys[6]).State==SelectedPreviewState.Empty,"new source exact image replaces old source");
        slot.Retire();Check(budget.UsedBytes==0,"source unload returns retained bytes to budget");
        var tampered=fixture.Bytes.ToArray();tampered[^1]^=1;var badKey=SelectedPreviewKey.Create(source,chart,tampered,nodes[8])!;
        await slot.Request(badKey,budget,false,ct=>FlowchartSelectedPreviewSlot.FromDecoded(Decode(badKey,ct)))!;
        Check(slot.Get(badKey).State==SelectedPreviewState.Unsupported&&budget.UsedBytes==0,"same binding with changed source bytes fails pinned SHA verification");slot.Retire();

        started.Reset();release.Reset();
        var closing=slot.Request(ninth,budget,false,_=>{started.Set();if(!release.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException("Fixture release");return FlowchartSelectedPreviewSlot.FromDecoded(Decode(ninth,default));})!;
        Check(started.Wait(TimeSpan.FromSeconds(5)),"dispose-during-decode fixture started");
        slot.Dispose();release.Set();await closing.WaitAsync(TimeSpan.FromSeconds(10));
        Check(slot.Get(ninth).State==SelectedPreviewState.Empty&&budget.UsedBytes==0&&slot.Request(ninth,budget,false,_=>throw new Exception("Disposed request")) is null,"dispose cancels late publication and releases scratch");
        return 0;
    }

    private static (byte[] Bytes,int GfxOffset,int GfxLength) MakeNineThumbnailFixture()
    {
        static void ShortString(BinaryWriter w,string text){var b=Encoding.UTF8.GetBytes(text);w.Write((byte)b.Length);w.Write(b);}
        static void LongString(BinaryWriter w,string text){var b=Encoding.UTF8.GetBytes(text);w.Write(b.Length);w.Write(b);}
        static void Tag(BinaryWriter w,int type,byte[] payload){w.Write((ushort)((type<<6)|63));w.Write(payload.Length);w.Write(payload);}
        using var gfxStream=new MemoryStream();
        using(var g=new BinaryWriter(gfxStream,Encoding.UTF8,true))
        {
            g.Write("GFX"u8);g.Write((byte)21);g.Write(0);g.Write((byte)8);g.Write((byte)0);g.Write((ushort)0);g.Write((ushort)1);
            for(ushort i=1;i<=9;i++)
            {
                using var m=new MemoryStream();using(var e=new BinaryWriter(m,Encoding.UTF8,true))
                {e.Write(i);e.Write((ushort)0);e.Write((ushort)1);e.Write((ushort)5);e.Write((ushort)3);ShortString(e,$"test_image_{i}");ShortString(e,$"test_image_{i}.dds");}
                Tag(g,1009,m.ToArray());
            }
            using var sm=new MemoryStream();using(var symbols=new BinaryWriter(sm,Encoding.UTF8,true))
            {
                symbols.Write((ushort)9);for(ushort i=1;i<=9;i++){symbols.Write(i);symbols.Write(Encoding.UTF8.GetBytes($"test_image_{i}"));symbols.Write((byte)0);}
            }
            Tag(g,76,sm.ToArray());g.Write((ushort)0);
        }
        var gfx=gfxStream.ToArray();BinaryPrimitives.WriteInt32LittleEndian(gfx.AsSpan(4),gfx.Length);
        using var cm=new MemoryStream();int offset;
        using(var c=new BinaryWriter(cm,Encoding.UTF8,true))
        {
            c.Write("COM_CONT"u8);c.Write(6);c.Write(4);c.Write(new byte[8]);c.Write((uint)77);c.Write(new byte[8]);
            c.Write("MENU_RES"u8);c.Write(6);c.Write(0);LongString(c,"MENU_FLOWCHART_TEST.gfx");LongString(c,"fixture");
            c.Write(1f);c.Write(1f);c.Write((byte)1);c.Write(9);LongString(c,"MENU_FLOWCHART_TEST.gfx");c.Write(gfx.Length);
            offset=checked((int)cm.Position);c.Write(gfx);
            for(int i=1;i<=9;i++)
            {
                var dds=new byte[160];"DDS "u8.CopyTo(dds);
                void W(int at,uint v)=>BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(at),v);
                W(4,124);W(8,0x81007);W(12,4);W(16,8);W(20,32);W(28,1);W(76,32);W(80,4);"DXT5"u8.CopyTo(dds.AsSpan(84));W(108,0x1000);
                dds[128]=dds[144]=255;ushort color=i==9?(ushort)0x001f:(ushort)0xf800;
                BinaryPrimitives.WriteUInt16LittleEndian(dds.AsSpan(136),color);BinaryPrimitives.WriteUInt16LittleEndian(dds.AsSpan(152),color);
                using var zstream=new MemoryStream();using(var z=new ZLibStream(zstream,CompressionLevel.Fastest,true))z.Write(dds);
                byte[] compressed=zstream.ToArray();LongString(c,$"test_image_{i}.dds");c.Write(compressed.Length+4);c.Write(dds.Length);c.Write(compressed);
            }
            c.Write(1);c.Write(77);c.Write(0);
        }
        var source=cm.ToArray();BinaryPrimitives.WriteInt32LittleEndian(source.AsSpan(48),source.Length-52);
        return (source,offset,gfx.Length);
    }
    internal static async Task<ActualVisualFixture> LoadActualVisualAsync(string index,string chapter)
    {
        var snapshot=await new ArchiveReader().OpenAsync(index);
        Check(snapshot.IndexContentId.Equals("e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4",StringComparison.OrdinalIgnoreCase),"visual exact retail index");
        var expected=chapter=="01C"?(Ordinal:137557L,Id:136u,Offset:293982208L,Size:932938L,Sha:"124ce34fa512122b5f0ffb130e5c643ebc5096c9a657b8b04daf96cb56191a48",Labels:40):chapter=="07M"?(Ordinal:137603L,Id:181u,Offset:314370048L,Size:1064775L,Sha:"d987e4fd4cb5d96d21de384ece5930913a75c8f8e491df9805c6e5261195db4f",Labels:105):throw new ArgumentException("Unsupported exact visual chapter.");
        var row=snapshot.Records.Single(r=>r.Ordinal==expected.Ordinal);
        Check(row.Type==18002&&row.Package==11&&row.Id==expected.Id&&row.Offset==expected.Offset&&row.StoredSize==expected.Size,"visual exact "+chapter+" selected menu");
        byte[] input=await new ArchiveResourceResolver(snapshot).ReadAsync(new(snapshot.IndexContentId,row.Ordinal),0,checked((int)row.StoredSize));
        Check(Convert.ToHexString(SHA256.HashData(input)).Equals(expected.Sha,StringComparison.OrdinalIgnoreCase),"visual exact menu hash");
        var chart=new FlowchartMenuReader().ReadAll(input).Single();
        using var text=await FlowchartLocalizationReader.ReadAsync(snapshot,row,input,chart);
        var labels=text.Resolve(chart,"ENG");
        Check(labels.Count==expected.Labels,"visual exact "+chapter+" direct English labels");
        return new(FlowchartProjection.Build(chart,labels,new Dictionary<string,string>()),chart,labels);
    }

    internal static async Task<int> RunActualLayoutChecksAsync(string index)
    {
        var snapshot=await new ArchiveReader().OpenAsync(index);
        Check(snapshot.IndexContentId.Equals("e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4",StringComparison.OrdinalIgnoreCase),"pinned retail index");
        var expected=new[]
        {
            (Ordinal:137557L,Id:136u,Offset:293982208L,Size:932938L,Sha:"124ce34fa512122b5f0ffb130e5c643ebc5096c9a657b8b04daf96cb56191a48",Menu:"01C",Cards:34),
            (Ordinal:137603L,Id:181u,Offset:314370048L,Size:1064775L,Sha:"d987e4fd4cb5d96d21de384ece5930913a75c8f8e491df9805c6e5261195db4f",Menu:"07M",Cards:82)
        };
        var resolver=new ArchiveResourceResolver(snapshot);
        foreach(var fixture in expected)
        {
            var row=snapshot.Records.Single(r=>r.Ordinal==fixture.Ordinal);
            Check(row.Type==18002&&row.Package==11&&row.Id==fixture.Id&&row.Offset==fixture.Offset&&row.StoredSize==fixture.Size,fixture.Menu+" exact selected menu record");
            byte[] input=await resolver.ReadAsync(new(snapshot.IndexContentId,row.Ordinal),0,checked((int)row.StoredSize));
            Check(Convert.ToHexString(SHA256.HashData(input)).Equals(fixture.Sha,StringComparison.OrdinalIgnoreCase),fixture.Menu+" pinned source SHA");
            var doc=new FlowchartMenuReader().ReadAll(input).Single();
            var projection=FlowchartProjection.Build(doc,new Dictionary<string,string>(),new Dictionary<string,string>());
            var placed=projection.Placements;
            Check(placed.Count==doc.Nodes.Count(n=>n.HasAuthoredPosition),fixture.Menu+" all authored positions resolve without guesses");
            Check(placed.Values.Count(n=>!n.IsGroup)==fixture.Cards,fixture.Menu+" exact foreground card count");
            Console.WriteLine(fixture.Menu+" native component bounding overlaps: "+FlowchartNativeLayout.CountForegroundOverlaps(placed.Values));
              Check(FlowchartNativeLayout.CountForegroundOverlaps(placed.Values,true)==0,fixture.Menu+" zero native image/title glyph footprint intersections");
              var bounds=placed.Values.Where(p=>!p.IsGroup).OrderBy(p=>p.X).ToArray();
              for(int i=0;i<bounds.Length;i++)for(int j=i+1;j<bounds.Length&&bounds[j].X<bounds[i].X+bounds[i].Width;j++)
              {
                  var a=bounds[i];var b=bounds[j];if(a.Y>=b.Y+b.Height||b.Y>=a.Y+a.Height)continue;
                  string Type(string id)=>doc.Nodes.Single(n=>n.Id==id).Type;
                  Console.WriteLine($"Native overlap: {a.Id} ({Type(a.Id)}) [{a.X},{a.Y},{a.Width},{a.Height},Z={a.RawZ}] vs {b.Id} ({Type(b.Id)}) [{b.X},{b.Y},{b.Width},{b.Height},Z={b.RawZ}]");
              }
            using var json=JsonDocument.Parse(projection.Json);
            var edges=json.RootElement.GetProperty("edges").EnumerateArray().ToArray();
            var exact=doc.Links.Where(l=>placed.ContainsKey(l.Origin)&&placed.ContainsKey(l.Target)).ToArray();
            Check(edges.Length==exact.Length&&edges.Zip(exact).All(p=>p.First.GetProperty("source").GetString()==p.Second.Origin&&p.First.GetProperty("target").GetString()==p.Second.Target),fixture.Menu+" exact positioned edge identities preserved");
        }
        return 0;
    }

    internal static int RunNativeLayoutChecks()
    {
        static FlowchartMenuNode Node(string id,string type,double? x,double? y,string? parent,
            string? label=null,Dictionary<string,string>? attributes=null) =>
            new(id,type,x,y,x.HasValue?0:null,label,null,parent,new FlowchartXmlElement(type,attributes??new(),[],""));
        var nodes=new[]
        {
            Node("1","sandbox",1000,500,null,"ZONE",new(){{"width","1000"},{"height","900"}}),
            Node("2","action",0,0,"1","SEARCH_DOOR"),
            Node("3","action",220,0,"2","OPEN_DOOR"),
            Node("4","subchoice",null,null,"2","CHOICE"),
            Node("5","checkpoint",0,220,"4","END"),
            Node("6","action",100,100,"999","MISSING"),
            Node("7","action",100,100,"8","CYCLE"),
            Node("8","action",100,100,"7","CYCLE"),
            Node("9","event",0,0,"-1",null)
        };
        var links=new[]{new FlowchartMenuLink("2","3","right","left","10","0",
            new FlowchartXmlElement("link",new Dictionary<string,string>{{"anchors","50x%|10yp"}},[],""))};
        var doc=new FlowchartMenuDocument("MENU_FLOWCHART_FIXTURE.gfx","Fixture",0,0,0,0,0,0,0,"fixture","fixture",
            new FlowchartXmlElement("data",new Dictionary<string,string>(),[],""),nodes,links);
        var placed=FlowchartNativeLayout.Resolve(doc);
        Check(placed.Count==5,"only exact positioned native parent placements admitted");
        Check(placed["1"].CenterX==1000&&placed["1"].CenterY==500&&placed["1"].Width==1000&&placed["1"].Height==900&&placed["1"].X==500&&placed["1"].Y==50,"sandbox exact center and authored frame extents");
        Check(placed["2"].CenterX==1000&&placed["2"].CenterY==500,"relative child uses parent's native center");
        Check(placed["3"].CenterX==1220&&placed["3"].CenterY==500,"recursive positioned parent chain");
        Check(placed["5"].CenterX==1000&&placed["5"].CenterY==720,"subchoice parent uses proven grandparent center");
        Check(!placed.ContainsKey("4")&&!placed.ContainsKey("6")&&!placed.ContainsKey("7")&&!placed.ContainsKey("8"),"unpositioned and unresolved/cyclic parent placements never invented");
        Check(placed["9"].CenterX==0&&placed["9"].CenterY==0,"nonpositive numeric parent is native root");
        Check(FlowchartNativeLayout.CountForegroundOverlaps(placed.Values)>0,"native overlap diagnostic preserves authored positions rather than rearranging");
        Check(placed["2"].Width==340&&placed["2"].Height==50&&placed["5"].Width==750&&placed["5"].AnchorWidth==500&&placed["5"].Height==336&&placed["5"].X==750&&placed["5"].Y==434,"native event and checkpoint display extents");
        var projection=FlowchartProjection.Build(doc,new Dictionary<string,string>(),new Dictionary<string,string>());
        var badChildLinks=doc with{Links=[..links,new("4","5",null,null,null,null,links[0].Authored),
            new("6","5",null,null,null,null,links[0].Authored)]};
        var excluded=FlowchartProjection.Build(badChildLinks,new Dictionary<string,string>(),new Dictionary<string,string>(),showHiddenNodes:true);
        using(var invalid=JsonDocument.Parse(excluded.Json))
            Check(excluded.NestedChoices.Count==0&&invalid.RootElement.GetProperty("edges").GetArrayLength()==1,
                "non-choice parents and unresolved placement never admit endpoints");
        using var json=JsonDocument.Parse(projection.Json);
        var root=json.RootElement;var rendered=root.GetProperty("nodes").EnumerateArray().ToArray();
        var card=rendered.Single(n=>n.GetProperty("id").GetString()=="3");
        Check(card.GetProperty("rawX").GetDouble()==220&&card.GetProperty("nativeCenterX").GetDouble()==1220&&card.GetProperty("x").GetDouble()==1050,"raw values retained, center-to-display extent projection verified");
        Check(root.GetProperty("edges").GetArrayLength()==1&&root.GetProperty("edges")[0].GetProperty("source").GetString()=="2"&&root.GetProperty("edges")[0].GetProperty("target").GetString()=="3","exact link endpoint identities unchanged");
        Check(card.GetProperty("label").GetString()=="Open door","stored suffix fallback readable without fabricated localization");
        Check(FlowchartProjection.Label(nodes[8],new Dictionary<string,string>()).Contains("9"),"identifier fallback uniquely distinguishes event");
        Check(FlowchartProjection.DisplayLabel(doc,Node("99","choice",0,0,null),new Dictionary<string,string>())=="Choice","ordinary unlabeled choice omits technical ID");
        Check(FlowchartProjection.FormatDisplayText("Line 1<QD_BR>Line 2<UNKNOWN>")=="Line 1\nLine 2<UNKNOWN>","known text break only; unknown markup preserved as text");
        var refreshed=FlowchartProjection.Build(doc,new Dictionary<string,string>(),new Dictionary<string,string>(),"3",projection.Session);
        Check(refreshed.Session==projection.Session,"same chart updates retain viewport session");
        return 0;
    }

    internal static int RunLabelPolicyChecks()
    {
        string[] languages=["ENG","JPN","FRA","RUS"];
        Check(FlowchartProjection.ChooseLanguage(languages,null,CultureInfo.GetCultureInfo("en-US"))=="ENG","system en-US selects exact game ENG code");
        Check(FlowchartProjection.ChooseLanguage(languages,null,CultureInfo.GetCultureInfo("ja-JP"))=="JPN","system ja-JP selects exact normalized JPN code");
        Check(FlowchartProjection.ChooseLanguage(languages,"RUS",CultureInfo.GetCultureInfo("en-US"))=="RUS","explicit existing locale wins over system default");
        Check(FlowchartProjection.ChooseLanguage(["FRA"],null,CultureInfo.GetCultureInfo("en-US")) is null,"single unrelated language is never substituted");
        Check(FlowchartProjection.ChooseLanguage(["UND"],null,CultureInfo.GetCultureInfo("en-US")) is null,"unknown locale stays unresolved");
        Check(FlowchartProjection.ChooseLanguage(["English"],null,CultureInfo.GetCultureInfo("en-US")) is null,"display name is never mistaken for native ENG code");
        Check(!FlowchartProjection.CanAcceptLocalizationGeneration(false,"partial-head"),"unique-looking staged partial generation is never accepted");
        Check(!FlowchartProjection.CanAcceptLocalizationGeneration(true,null),"missing metadata identity refused even if reported complete");
        Check(FlowchartProjection.CanAcceptLocalizationGeneration(true,"verified-head"),"complete catalog with exact generation identity can be queried");
        string key="fixture_key";
        var rows=new[]{(Key:(string?)key,Language:"ENG",Text:(string?)"Verified English fixture",Complete:true),
            (Key:(string?)key,Language:"JPN",Text:(string?)"Different language",Complete:true)};
        Check(FlowchartProjection.ResolveExactLabel(key,"ENG",2,rows)=="Verified English fixture","exact key and selected code only");
        Check(FlowchartProjection.ResolveExactLabel(key,"RUS",2,rows) is null,"absent selected language remains unresolved");
        Check(FlowchartProjection.ResolveExactLabel(key,"ENG",3,rows) is null,"partial page remains unresolved");
        Check(FlowchartProjection.ResolveExactLabel(key,"ENG",2,new[]{
            (Key:(string?)key,Language:"ENG",Text:(string?)"one",Complete:true),
            (Key:(string?)key,Language:"ENG",Text:(string?)"two",Complete:true)}) is null,"conflicting complete occurrences unresolved");
        return 0;
    }
    internal static async Task<int> RunAsync(string index)
    {
        const string IndexSha="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
        const string ResourceSha="e3d42566b35fbcc8e047ffac01b3a47ed23cb8acb591d394c5bbdaa1599ab622";
        var snapshot=await new ArchiveReader().OpenAsync(index);
        Check(snapshot.IndexContentId.Equals(IndexSha,StringComparison.OrdinalIgnoreCase),"exact approved retail index");
        var row=snapshot.Records.Single(r=>r.Ordinal==137569);
        Check(row.Type==18002&&row.Package==11&&row.Id==150&&row.Offset==300062720&&row.StoredSize==497686,"exact 01KA selected source record");
        var resolver=new ArchiveResourceResolver(snapshot);
        var identity=new ResourceIdentity(snapshot.IndexContentId,row.Ordinal);
        var prefix=await resolver.ReadAsync(identity,0,4096);
        Check(FlowchartMenuReader.TryReadMenuName(prefix,row.StoredSize,out var menu)&&menu=="MENU_FLOWCHART_01KA.gfx","selected chapter discovered from bounded exact prefix");
        var input=await resolver.ReadAsync(identity,0,checked((int)row.StoredSize));
        Check(Convert.ToHexString(SHA256.HashData(input)).Equals(ResourceSha,StringComparison.OrdinalIgnoreCase),"selected resource matches qualified identity");
        var chart=new FlowchartMenuReader().ReadAll(input).Single();
        var empty=FlowchartProjection.Build(chart,new Dictionary<string,string>(),new Dictionary<string,string>());
        using var raw=JsonDocument.Parse(empty.Json);
        var nodes=raw.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var edges=raw.RootElement.GetProperty("edges").EnumerateArray().ToArray();
        Check(nodes.Length==14&&edges.Length==13&&empty.NodeIds.SequenceEqual(chart.Nodes.Select(n=>n.Id)),"production projection retains all 14 exact nodes and 13 links");
        Check(nodes.Zip(chart.Nodes).All(p=>p.First.GetProperty("id").GetString()==p.Second.Id&&p.First.GetProperty("rawX").GetDouble()==p.Second.X&&p.First.GetProperty("rawY").GetDouble()==p.Second.Y&&p.First.GetProperty("rawZ").GetDouble()==p.Second.Z),"authored position values unchanged");
        Check(edges.Zip(chart.Links).All(p=>p.First.GetProperty("source").GetString()==p.Second.Origin&&p.First.GetProperty("target").GetString()==p.Second.Target),"authored edge endpoints unchanged");
        var localized=chart.Nodes.First(n=>n.LocalizationKey is not null);
        var fallback=nodes.Single(n=>n.GetProperty("id").GetString()==localized.Id);
        Check(!fallback.GetProperty("localized").GetBoolean()&&fallback.GetProperty("label").GetString()==FlowchartProjection.Label(localized,new Dictionary<string,string>()),"unresolved localization never invented");
                const string sample="Synthetic exact-key check (not game text)";
        string key=localized.LocalizationKey!;
        var exact=FlowchartProjection.ResolveExactLabel(key,"English",2,new[]
        {
            (Key:(string?)key,Language:"English",Text:(string?)sample,Complete:true),
            (Key:(string?)key+"other",Language:"English",Text:(string?)"wrong key",Complete:true)
        });
        Check(exact==sample,"exact matching complete localization wins over unrelated record");
        Check(FlowchartProjection.ResolveExactLabel(key,"English",2,new[]{(Key:(string?)key,Language:"English",Text:(string?)sample,Complete:true)}) is null,
            "incomplete page remains unresolved");
        Check(FlowchartProjection.ResolveExactLabel(key,"English",2,new[]
        {
            (Key:(string?)key,Language:"English",Text:(string?)sample,Complete:true),
            (Key:(string?)key,Language:"English",Text:(string?)"conflicting text",Complete:true)
        }) is null,"conflicting complete text remains unresolved");
        var labels=new Dictionary<string,string>{{key,exact!}};
        var previews=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var node in chart.Nodes.Where(n=>n.ThumbnailBinding is not null))
        {
            var binding=node.ThumbnailBinding!;
            var preview=new FlowchartThumbnailDecoder().Decode(input,chart.InputSha256,chart.GfxOffset,chart.GfxLength,
                chart.GfxDescriptorValue,binding.CharacterId,binding.ClassName);
            Check(preview.Width==375&&preview.Height==128&&preview.Rgba8.Length==375*128*4,"bounded verified checkpoint image "+binding.CharacterId);
            var png=FlowchartProjection.EncodePng(preview);Check(png.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}),"verified preview encoded to bounded PNG");previews[node.Id]=Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant();
        }
        Check(previews.Count==2,"only exact two checkpoint bindings");
        var populated=FlowchartProjection.Build(chart,labels,previews,localized.Id);
        using var parsed=JsonDocument.Parse(populated.Json);
        var root=parsed.RootElement;
        var actual=root.GetProperty("nodes").EnumerateArray().ToArray();
        Check(root.GetProperty("selectedId").GetString()==localized.Id,"selection retains exact authored node ID after projection refresh");
        Check(actual.Single(n=>n.GetProperty("id").GetString()==localized.Id).GetProperty("label").GetString()==labels[localized.LocalizationKey!],"exact supplied localization key rendered; fixture not represented as actual game text");
        Check(actual.Count(n=>n.GetProperty("image").ValueKind==JsonValueKind.String)==2&&actual.Where(n=>n.GetProperty("image").ValueKind==JsonValueKind.String).All(n=>n.GetProperty("image").GetString()!.StartsWith("https://deviant-flowchart.invalid/thumb/",StringComparison.Ordinal)),"verified thumbnail bindings map only to local memory URLs");
        return 0;
    }
    private static void Check(bool condition,string message){if(!condition)throw new InvalidOperationException(message);Console.WriteLine("PASS "+message);}
}
