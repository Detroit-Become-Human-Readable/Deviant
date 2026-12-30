using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Deviant.Browser;
using Deviant.Core;

internal static partial class PinnedEvidenceInspectorChecks
{
    private static Pin[] Scenes(Chapter chapter) => chapter.Code=="07K" ?
    [
        new(894,19000,5103,0,54200320,197739,"162a49cfdb3d3e4297148c461b5691e6d5ddfc2e03171f4008541f0f891d62b1"),
        new(895,19000,7276,0,54398976,6248,"4ff18ccbcee2539a7845aeafbd65e78eede2ee3f7323fabfba9bd941a7935bfe"),
        new(896,19000,7265,0,54407168,11302,"7a9a3544006499d89e271431c903d9836f114ffd833877ae9b16fc43ac771742"),
        new(897,19000,7263,0,54419456,8942,"25b3f2a58e2f236852f79807c55ed34077178dae10ae411c0a36be5d30cd5175"),
        new(898,19000,7259,0,54429696,117299,"089db390dd5c9593915d03c88b9576bb34874ae74a4430a743ecf9508372bf99"),
        new(899,19000,6720,0,54548480,227707,"6b4486971b1aedc9c70496f0b827da7545b4eae4afc8174723e1e11b547e0e79"),
        new(900,19000,7262,0,54777856,235080,"f35c61f365e421059e825b09edde24612eaa28b7faf30276d0a6e13f2faa0e06"),
        new(901,19000,7261,0,55013376,162366,"2af9eba2b275c36199350a8cdcbe02971aaa799b7fa7e3b7f778ff309a74c3d8"),
        new(904,19000,7343,0,55470080,44799,"8b7c5dd4c25a0d884db4bb937e52cef2cca3c3a2297018ef52408a864531d29a"),
        new(905,19000,6778,0,55515136,8019,"39769eb4bb155c6ce852595eab00c3b7155563cb10807e8f4dee489a5268231c"),
        new(229735,63,223,16,878022656,184312,"e7c35192be34efd4db7086015b70e712b461e2df68e3cc58c05e0eed5f9a3fa4"),
        new(229739,63,979,16,879964160,280278,"07b1ea4b2c1274c49a5c9702c7852063bf49ccd121e79ba55c62a5152fe7fb8e"),
        new(233184,63,981,16,1219526656,663066,"a3b5749cf48cfdcff2d64614b1db9d98360667d59687e5149c38b34b51d21fbf"),
        new(233185,63,982,16,1220190208,462599,"d736f849942408bc566f3ff2c97b70726c66766e33e736f3380d9378fd1de1f8"),
        new(902,19000,7264,0,55177216,128347,"3018dacbf796c9e4c1fdf0bf0a4a8948a57d4444610a32f89801999d6b3d140b"),
        new(903,19000,7260,0,55306240,162124,"e1759a3ac78e217757deb67cf2eb5f7e6c4b7ff30ffa2f3207717611f50b185a"),
        new(233183,63,980,16,1219158016,367720,"8d628f1f37e4e410040822a25bd0786717f715209bce087be85f67ffce1627ab"),
        new(233186,63,984,16,1220653056,284035,"48f1d983197a523123b7064dfefc55c27ff625e3bdbd5ec876eaf11b8956141d")
    ] :
    [
        new(844,19000,5616,0,49401856,81652,"fc61693ef763db4c1d5c432e222e05f4ec7e349622ed1438b7ea6a4c64895627"),
        new(211301,63,344,15,1115361280,237528,"53e0099413b617089398423cdcc148a3515b2cfb5168b27172b42113eb8cf462")
    ];
    private static Pin[] MessagePins => Chapters.SelectMany(c=>c.Pins.Concat(Scenes(c))).ToArray();

    private static async Task ExerciseMessages(UserControl view,Chapter c,FlowchartEvidenceResult result,
        Guard guard,AssetMemoryBudget budget,Action checkHost,CancellationToken token)
    {
        object? Get(string name)=>view.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(view);
        T Control<T>(string key) where T:FrameworkElement=>(T)view.FindName(key);
        var filter=Control<ComboBox>("EvidenceFilter");
        var kinds=Control<ComboBox>("MessageKind");
        var list=Control<ListBox>("EvidenceList");
        var search=Control<TextBox>("EvidenceSearch");
        var action=Control<Button>("CheckLinkedMessages");
        var sources=Control<TextBlock>("EvidenceSources");
        var details=Control<TextBlock>("EvidenceDetails");
        var status=Control<TextBlock>("MessageStatus");
        var explanation=Control<TextBlock>("EvidenceExplanation");
        var hidden=Control<CheckBox>("ShowHiddenNodes");
        var sound=Control<CheckBox>("Sounds");
        var initial=(Get("graphSession"),Get("selectedNode"),hidden.IsChecked,sound.IsChecked);
        var bytes=guard.Bytes;
        var retained=budget.UsedBytes;
        var chapter=result.GetCurrent();
        filter.SelectedIndex=3;
        view.UpdateLayout();
        checkHost();
        var pins=Scenes(c);
        Require(chapter.MessageCandidateCount==pins.Count(p=>p.Type==19000)&&chapter.Messages.Entries.Count==0&&action.IsVisible&&
            action.IsEnabled&&list.Items.Count==0&&bytes==guard.Bytes,
            $"no extra reads before opt-in, {chapter.ChapterClass} candidates {chapter.MessageCandidateCount}");
        var snapshot=(ArchiveSnapshot)Get("snapshot")!;
        using(var stop=new CancellationTokenSource())
        {
            stop.Cancel();
            try { using var invalid=await FlowchartMessageInspection.InspectAsync(snapshot,result,budget,stop.Token);
                throw new Exception("Ignored cancellation."); }
            catch(OperationCanceledException){}
        }
        var small=new AssetMemoryBudget(32L<<20);
        try { using var invalid=await FlowchartMessageInspection.InspectAsync(snapshot,result,small,token);
            throw new Exception("Ignored budget."); }
        catch(ArchiveException error) when(error.Code=="AssetMemoryLimit"&&small.UsedBytes==0){}
        Require(guard.Complete&&bytes==guard.Bytes&&budget.UsedBytes==retained,"cancel and budget before read");
        guard.BeginMessages(c);
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while(Get("messageCancellation")!=null)await Task.Delay(10,token);
        await view.Dispatcher.InvokeAsync(checkHost,DispatcherPriority.Background,token);
        view.UpdateLayout();
        var inspection=Get("messageInspection") as FlowchartMessageInspection??
            throw new Exception($"No message result. {status.Text}, {guard.Bytes-bytes} bytes");
        var report=inspection.GetCurrent();
        var expected=c.Code=="07K"?(74,12,6,14,83,1):(8,1,1,1,2,0);
        Require((report.Scripts,report.Groups,report.Bundles,report.Entries.Count(x=>x.Kind==FlowchartMessageKind.Listener),
            report.Entries.Count(x=>x.Kind==FlowchartMessageKind.Instance),report.Entries.Count(x=>x.Kind==FlowchartMessageKind.Service))
            ==expected,"exact script, group, bundle and message counts");
        Require(guard.Complete&&guard.Bytes==bytes+pins.Sum(p=>p.Size)&&report.Sources.Count==pins.Length&&
            pins.All(p=>report.Sources.Single(s=>s.Identity.Ordinal==p.Ordinal).Extent.PayloadSha256==p.Sha),"scene receipts");
        Require(report.Entries.Count>0&&report.Entries.Count==list.Items.Count&&list.IsVisible&&
            report.Entries.All(e=>e.Update?.Target==new Deviant.Formats.Narrative.FlowchartVariableOwner(c.ScriptOwner,"")&&
                e.Declaration.Target.Ordinal==e.Source.Chunk.Ordinal&&e.Source.Revision==chapter.Revision)&&
            explanation.Text.Contains("Partial coverage")&&explanation.Text.Contains("Unresolved code")&&
            status.Text.Contains("scripts checked")&&status.Text.Contains("analysis warnings")&&
            (report.UnresolvedMessages==0||status.Text.Contains("unresolved")),"verified messages and scope");
        Console.WriteLine($"PASS {c.Code} {guard.Bytes-bytes} supplemental bytes, {status.Text}, {report.Entries.Count} calls, " +
            $"listeners {expected.Item4}, instance {expected.Item5}, service {expected.Item6}.");
        bytes=guard.Bytes;
        void Find(string name,FlowchartMessageKind kind)
        {
            kinds.SelectedIndex=(int)kind+1;
            search.Text=name.ToLowerInvariant();
            Require(list.Items.Count>0&&list.Items.Count==report.Entries.Count(x=>x.Kind==kind&&
                x.Name.Contains(name,StringComparison.OrdinalIgnoreCase))&&
                !Control<Button>("GoToEvidenceNode").IsEnabled&&
                new[]{status.Text,explanation.Text,details.Text,sources.Text,list.SelectedItem!.ToString()!}
                    .All(t=>!t.Contains('<')&&!t.Contains('>')&&!t.Contains("unreachable")),"filtered call and safe details");
        }
        if(c.Code=="07K")
        {
            Find("StartRunForYourLife",FlowchartMessageKind.Listener);
            var listener=report.Entries.Single(x=>x.Name=="StartRunForYourLife");
            Require(listener.Call.Pc==2&&listener.Call.Extent.Offset==9423&&listener.Source.Chunk.Ordinal==233183&&
                listener.Handler!.MemberPath!.EndsWith("/0/0/19")&&listener.Declaration.Owner.ObjectId==0x4e4687774d463d55&&
                sources.Text.Contains("OnMessage")&&sources.Text.Contains("233183")&&sources.Text.Contains("9423")&&
                list.SelectedItem!.ToString()!.Contains("04 - HUNT (RIP)"),"exact listener");
            Find("MerryGoDone",FlowchartMessageKind.Listener);
            search.Text="04 - HUNT (RIP)";
            Require(list.Items.Count==5,"search by typed source label");
            Find("KillFollows",FlowchartMessageKind.Instance);
            Require(report.Entries.Any(x=>x.Name=="KillFollows"&&x.Source.Chunk.Ordinal==233186&&x.Call.Pc==18&&
                x.Container?.ObjectId==0x4d4a19cbbd3d106e&&x.InstanceId==Guid.Parse("64af3e5e-4d7e-4017-9fe3-c274de03ac36")&&
                x.ObjectOperand?.ObjectId==0xb31ecf7d661f93b0)&&details.Text.Contains("unknown")&&
                sources.Text.Contains("GetCI"),"instance operands");
            Find("KillFollows",FlowchartMessageKind.Service);
            Require(report.Entries.Any(x=>x.Name=="KillFollows"&&x.Kind==FlowchartMessageKind.Service&&
                x.Call.Pc==6&&x.Source.Chunk.Ordinal==233183)&&details.Text.Contains("service"),"service dispatch");
        }
        else
        {
            var listener=report.Entries.First(x=>x.Kind==FlowchartMessageKind.Listener&&
                x.Source.Chunk.Ordinal==211301&&x.Source.Chunk.MemberPath=="script/chunk/32");
            Find(listener.Name,FlowchartMessageKind.Listener);
            Require(sources.Text.Contains("211301")&&sources.Text.Contains("OnMessage"),"second chapter");
        }
        kinds.SelectedIndex=0;
        search.Text=c.Code=="07K"?"233186":"211301";
        Require(list.Items.Count>0&&sources.Text.Contains(search.Text),"search by source ordinal");
        search.Text="nonexistent-filter-test";
        Require(list.Items.Count==0&&sources.Text.Length==0,"empty search clears selection");
        search.Clear();
        filter.SelectedIndex=1;
        Require(guard.Bytes==bytes&&budget.UsedBytes==retained&&
            initial==(Get("graphSession"),Get("selectedNode"),hidden.IsChecked,sound.IsChecked),"no graph changes or extra reads");
        try{inspection.GetCurrent();throw new Exception("Stale messages retained.");}catch(ObjectDisposedException){}
        checkHost();
    }
}
