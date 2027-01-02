using System.Buffers.Binary;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Narrative;

internal static class SceneScriptTemplateChecks
{
    private static void Need(bool ok,string label){if(!ok)throw new InvalidDataException(label);}
    internal static async Task RunActualAsync(string path,long group)
    {
        var snapshot=await new ArchiveReader().OpenAsync(path);
        var budget=new AssetMemoryBudget(384L<<20);
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var result=await SceneScriptTemplateReader.ReadAsync(snapshot,group,budget,timeout.Token);
        Console.WriteLine($"GROUP {group}: {result.Templates.Count} paired templates, {result.Diagnostics.Count} diagnostics, {result.UnassignedSlots} unassigned slots, {result.ReadBytes} bytes, peak={budget.PeakBytes}, end={budget.UsedBytes}");
        foreach(var t in result.Templates.Take(16))
            Console.WriteLine($"TEMPLATE {t.Label} {t.OwnerGuid:x16} context='{t.Context}' factory={t.Factory.Bundle.Ordinal}/{t.Factory.ChunkKey:x16} retire={t.Retirement.Bundle.Ordinal}/{t.Retirement.ChunkKey:x16} uuid={t.TemplateUuid}");
        foreach(var d in result.Diagnostics.Take(10))Console.WriteLine("UNQUALIFIED "+d);
        if(group==300)
        {
            var menu=result.Templates.Single(t=>t.OwnerGuid==4877423232076103185UL);
            var chloe=result.Templates.Single(t=>t.OwnerGuid==5082626218708112551UL);
            Need(menu.TemplateUuid==Guid.Parse("b063fad2-b33d-40c4-8d91-ac04c5a6f0c1") &&
                menu.Factory.Bundle.Ordinal==368582 && menu.Factory.ChunkKey==0x7bd9ab93c6b02840UL && menu.Retirement.ChunkKey==0xd7ebae7e7f6cd70aUL &&
                chloe.TemplateUuid==Guid.Parse("9996405b-7dba-406c-afb5-74db28236178") &&
                chloe.Factory.ChunkKey==0xf36a822a4d623992UL && chloe.Retirement.ChunkKey==0xd7caf6e1ea6e57f2UL,
                "Exact MENU and Chloe factory/retirement pair changed.");
        }
        if(group==516)Need(result.Templates.Count==0 && result.UnassignedSlots==2 && result.Diagnostics.Count==0,"Unassigned slots should remain empty.");
        if(group==219)Need(result.Templates.Count==1 && result.Templates[0].TemplateUuid==Guid.Parse("0f20ebf7-1be2-4aaa-bbd4-375e91806955"),"Independent Game group mismatch.");
        if(group==699)Need(result.Templates.Count==11 && result.Templates.Any(t=>t.Label=="Carl"),"Independent Painter group mismatch.");
        if(group==514)Need(result.Templates.Count==1 && result.Templates[0].TemplateUuid==Guid.Parse("d508ca7c-2824-47da-9699-52dd8127a603"),"Fun Fair gameplay group mismatch.");
        if(group==894)Need(result.Templates.Count==10 && result.Templates.Any(t=>t.Label=="Luther"),"Fun Fair chapter group mismatch.");
        if(group==898)Need(result.Templates.Count==14 && result.Templates.Any(t=>t.Label=="IntroPart1"),"Fun Fair intro group mismatch.");
        Need(result.Templates.All(t=>t.NativeSpawn=="Unverified") && budget.UsedBytes==0,"Template proof or budget missing.");
        Console.WriteLine("PASS actual paired authored script templates; no runtime claim.");
    }

    internal static void RunFixtures()
    {
        // Actual Lua instruction profile is built independently with exact 32-bit words.
        var id=new ResourceIdentity("fixture",5,"chunk");
        var revision=new SourceRevision("fixture","stamp");
        DecodedExtent extent=new(id,0,32);
        Lua51RawString Str(string value)=>new(false,[],System.Text.Encoding.UTF8.GetBytes(value),value,extent);
        Lua51Constant K(string value)=>new(4,Lua51ConstantKind.String,extent,StringValue:Str(value));
        Lua51InstructionWord I(int pc,byte opcode,byte a,ushort b,ushort c,uint? bx=null)
        {
            uint word=opcode|((uint)a<<6)|((uint)c<<14)|((uint)b<<23);
            if(bx.HasValue)word=opcode|((uint)a<<6)|(bx.Value<<14);
            return new(pc,word,extent,opcode,"",(byte)((word>>6)&255),(ushort)(word>>23),(ushort)((word>>14)&511),(word>>14)&0x3ffff,0,Lua51InstructionRole.Instruction);
        }
        Guid uuid=Guid.Parse("30a2599d-47bd-4e9d-9753-6d8ca59b7a08");
        Lua51Prototype P(byte args,IReadOnlyList<Lua51InstructionWord> code,IReadOnlyList<Lua51Constant> constants,
            IReadOnlyList<Lua51Prototype>? children=null,IReadOnlyList<Lua51RawString>? upvalues=null,Lua51RawString? name=null)
            =>new(id,extent,name??Str(""),0,0,(byte)(upvalues?.Count??0),args,0,12,code,constants,children??[],[],[],upvalues??[]);
        var factory=P(3,[I(0,4,3,0,0),I(1,6,3,3,256),I(2,6,3,3,257),I(3,1,4,0,0,2),I(4,0,5,2,0),I(5,0,6,1,0),I(6,28,3,4,2)],
            [K("Luna"),K("_create_template_instance"),K(uuid.ToString("D"))],upvalues:[Str("QDR")]);
        var root=P(0,[],[],[P(0,[],[],[factory])],name:Str("{0000000000000001}fixture"));
        Need(SceneScriptTemplateReader.FindFactoryUuid(root,1)==uuid,"Factory prefix not recognized.");
        Need(SceneScriptTemplateReader.FindFactoryUuid(root,2)==null,"Foreign owner accepted.");
        var malformed=factory with{Code=factory.Code.Select((x,i)=>i==5?I(5,0,6,0,0):x).ToArray()};
        Need(SceneScriptTemplateReader.FindFactoryUuid(root with{Children=[P(0,[],[],[malformed])]},1)==null,"Wrong native-object argument accepted.");
        Need(SceneScriptTemplateReader.FindFactoryUuid(root with{Children=[P(0,[],[],[factory,factory])]},1)==null,"Ambiguous factory accepted.");
        var retire=P(0,[I(0,5,0,0,0,0),I(1,9,0,257,258),I(2,30,0,1,0)],[K("QDR"),K(uuid.ToString("D")),new(0,Lua51ConstantKind.Nil,extent)]);
        var retireRoot=root with{Children=[retire],Code=[I(0,36,0,0,0,0),I(1,28,0,1,1),I(2,30,0,1,0)]};
        Need(SceneScriptTemplateReader.FindRetirementUuid(retireRoot,1)==uuid,"Retirement pair not recognized.");
        Need(SceneScriptTemplateReader.FindRetirementUuid(retireRoot with{Children=[retire with{Constants=[K("QDR"),K(uuid.ToString("D")),K("not nil")]}]},1)==null,"Non-nil retirement accepted.");
        var additive=factory with{Code=[..factory.Code,I(7,30,0,1,0)]};
        Need(SceneScriptTemplateReader.FindFactoryUuid(root with{Children=[P(0,[],[],[additive])]},1)==uuid,"Optional subsequent instruction erased factory.");
        try{SceneScriptTemplateReader.FindFactoryUuid(root,1,new(true));throw new InvalidOperationException("Cancellation ignored.");}
        catch(OperationCanceledException){}
        Console.WriteLine("PASS exact Lua factory and retirement shape, foreign/duplicate/wrong argument rejected, additive instructions and cancellation.");
    }
}
