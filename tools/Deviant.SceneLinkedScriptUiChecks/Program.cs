using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Reflection;
using System.IO;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using Deviant.Formats.Containers;
using Deviant.Formats.Scenes;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if(args.Length>0&&args[0]=="--occurrence-only")return OccurrenceChecks.Run(args.Skip(1).ToArray()).GetAwaiter().GetResult();
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml")});
        int exit=1;
        Dispatcher.CurrentDispatcher.BeginInvoke(async()=>{
            SceneView? view=null;
            try
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));var token=timeout.Token;
                if(args is ["--pinned-conditions",var conditionIndex])
                {
                    await CheckConditions(conditionIndex,token);
                    exit=0;
                    return;
                }
                if(args is ["--pinned-placement",var directory])
                {
                    await PinnedPlacementChecks.Run(directory,token);
                    exit=0;
                    return;
                }
                var snapshot=await new ArchiveReader().OpenAsync(args[0]);
                var cyclo=await ReadSection(snapshot,64905,token);var outside=await ReadSection(snapshot,61016,token);
                using var catalog=new ActualSectionFixture(snapshot,[cyclo,outside]);var budget=new AssetMemoryBudget(512L*1024*1024);
                SceneScriptGameObjectLink? navigated=null;CinematicCutsceneLocator? cutsceneOpened=null;int cutsceneOpenCalls=0;
                view=new SceneView{LinkedScriptBudgetProvider=()=>budget,OpenLinkedScriptProvider=(link,ct)=>{ct.ThrowIfCancellationRequested();navigated=link;return Task.CompletedTask;},OpenLinkedCutsceneProvider=(locator,ct)=>{ct.ThrowIfCancellationRequested();cutsceneOpened=locator;cutsceneOpenCalls++;return Task.FromResult<string?>("Open Animations and select Find animations first.");}};
                int passed=0;void Check(bool ok,string label){if(!ok)throw new InvalidOperationException(label);Console.WriteLine("PASS "+label);passed++;}
                T Control<T>(string name) where T:FrameworkElement=>view.FindName(name) as T??throw new InvalidOperationException("Missing control "+name);
                var list=Control<ListBox>("LinkedScriptRowsList");var status=Control<TextBlock>("LinkedScriptStatus");var search=Control<TextBox>("LinkedScriptSearch");var details=Control<TextBox>("LinkedScriptDetails");var open=Control<Button>("OpenLinkedScriptButton");var indexButton=Control<Button>("IndexLinkedScriptsButton");
                Check(!view.HasLinkedScriptIndex&&list.Items.Count==0&&!indexButton.IsEnabled,"no eager linked index");
                var timelines=Control<ListBox>("LinkedTimelineList");var timelineStatus=Control<TextBlock>("LinkedTimelineStatus");
                var actions=Control<TextBox>("LinkedTimelineActions");var find=Control<Button>("FindLinkedTimelinesButton");
                var findAnimations=Control<Button>("FindLinkedAnimationsButton");
                Check(!find.IsEnabled&&timelines.Items.Count==0&&!findAnimations.IsEnabled,"no eager timeline or animation library search");
                var duplicate=MakeHeader("same");var duplicate2=MakeHeader("same");
                var equal=SceneLinkedTimelineReader.DiscoverFramedLists([..duplicate,..duplicate2],0,duplicate.Length+duplicate2.Length,token);
                Check(equal.Lists.Count==2&&equal.Lists.All(t=>t.Name=="same"&&t.Complete)&&equal.Lists[0].Offset!=equal.Lists[1].Offset,
                    "duplicate names retain distinct exact list identities");
                var mismatch=MakeHeader("same");mismatch[16]=(byte)'x';
                Check(SceneLinkedTimelineReader.DiscoverFramedLists(mismatch,0,mismatch.Length,token).Lists.Count==0,"mismatched duplicate SCRIPT name not admitted");
                var badCount=MakeHeader("bad",uint.MaxValue);
                var bad=SceneLinkedTimelineReader.DiscoverFramedLists(badCount,0,badCount.Length,token);
                Check(bad.Lists.Count==0&&bad.Rejected==1,"malformed required count rejected");
                var partial=MakeHeader("partial",1);var unknown=new byte[8];System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(unknown,0xFFFF);
                var mixed=new byte[partial.Length+unknown.Length+duplicate.Length];partial.CopyTo(mixed,0);unknown.CopyTo(mixed,partial.Length);duplicate.CopyTo(mixed,partial.Length+unknown.Length);
                var prefix=SceneLinkedTimelineReader.DiscoverFramedLists(mixed,0,mixed.Length,token);
                Check(prefix.Lists.Count==2&&!prefix.Lists[0].Complete&&prefix.Lists[0].Actions.Count==0&&prefix.Lists[0].DeclaredCount==1&&prefix.Lists[1].Complete,
                    "blocked prefix never resynchronizes actions; independently framed later list remains separate");
                try{SceneLinkedTimelineReader.DiscoverFramedLists(duplicate,0,duplicate.Length,new CancellationToken(true));throw new Exception("cancel ignored");}
                catch(OperationCanceledException){Check(true,"pre-cancelled header discovery");}
                await view.LoadAsync(catalog,token);
                await view.SelectResourceAsync(cyclo.Result.Value!.Hierarchy.Nodes.First().Identity,token);
                Check(indexButton.IsEnabled&&budget.UsedBytes==0&&!view.HasLinkedScriptIndex,"exact loaded scene permits opt-in indexing only");
                using(var cancelled=new CancellationTokenSource())
                {cancelled.Cancel();await view.IndexSceneLinkedScriptsAsync(cancelled.Token);Check(!view.HasLinkedScriptIndex&&budget.UsedBytes==0,"pre-cancel does not start or retain index");}
                using(var cancelled=new CancellationTokenSource())
                {var work=view.IndexSceneLinkedScriptsAsync(cancelled.Token);await Task.Delay(80,token);cancelled.Cancel();await work;Check(!view.HasLinkedScriptIndex&&budget.UsedBytes==0&&status.Text.Contains("cancelled"),"mid-scan cancellation releases partial registry");}
                bool active=false;view.ActivityProgressChanged+=(_,p)=>active|=p.IsActive&&p.Stage.Contains("Indexing");
                await view.IndexSceneLinkedScriptsAsync(token);
                Check(view.HasLinkedScriptIndex&&active&&!view.ActivityProgress.IsActive&&view.LinkedScriptRows.Count>0,"actual bounded index finished and activity settled");
                Check(view.LinkedScriptRows.All(l=>l.Root?.Scene.Ordinal==64905&&l.NodeIdentity is null),"CYCLO scene only; NODE identities not fabricated");
                search.Text="FunFairCycloA";Check(list.Items.Count>0&&list.Items.Count<=50,"real child alias search and bounded page");list.SelectedIndex=0;
                Check(details.Text.Contains("Child path:")&&details.Text.Contains("NODE unresolved")&&details.Text.Contains("ObjectId")&&details.Text.Contains("Context"),"exact child path, object GUID and explicit context shown");
                Check(open.IsEnabled,"exact script navigation enabled");open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Dispatcher.CurrentDispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
                Check(navigated is {IsChildPath:true}&&navigated.Root?.Scene.Ordinal==64905&&view.LinkedScriptRows.Contains(navigated),"navigation passes exact selected child script identity");
                search.Text="232170";var rows=list.Items.Cast<object>().Select((r,i)=>(Row:r,Index:i)).ToArray();var root=rows.Single(r=>r.Row.ToString()!.Contains("FUN_FAIR_CYCLO - Alias"));list.SelectedIndex=root.Index;
                Check(details.Text.Contains("Root GameObject")&&details.Text.Contains("674236051278EB15")&&details.Text.Contains("Script SHA-256"),"actual exact CYCLO root and provenance displayed");
                Check(find.IsEnabled&&timelines.Items.Count==0,"selected exact CYCLO alias enables opt-in cutscene search");
                var beforeTimeline=budget.UsedBytes;
                await view.FindSceneLinkedTimelinesAsync(new CancellationToken(true));
                Check(timelines.Items.Count==0&&budget.UsedBytes==beforeTimeline,"pre-cancelled timeline search retains nothing");
                await view.FindSceneLinkedTimelinesAsync(token);
                Check(view.LinkedTimelineRows.Count>0&&view.LinkedTimelineRows.All(t=>t.Offset<t.End&&t.Actions.Count<=t.DeclaredCount)&&
                    timelineStatus.Text.Contains("placement")&&timelineStatus.Text.Contains("not proven"),"CYCLO named stored lists, no placement or playback claim");
                var firstCyclo=view.LinkedTimelineRows.First();Console.WriteLine($"CYCLO actual {view.LinkedTimelineRows.Count} lists; first {firstCyclo.Name}: {firstCyclo.Actions.Count}/{firstCyclo.DeclaredCount}");
                timelines.SelectedIndex=0;
                Check(actions.Text.Contains("seconds; native 30 Hz grid")&&actions.Text.Contains("no synchronized playback")&&!actions.Text.Contains("0x"),"readable physical elapsed intervals, no runtime claim or raw class ID");
                var timelineWork=view.FindSceneLinkedTimelinesAsync(token);
                search.Text="this_is_not_a_stored_alias";await timelineWork;
                Check(timelines.Items.Count==0&&actions.Text==""&&budget.UsedBytes==beforeTimeline,"changing selected alias cancels and retires timeline result");
                search.Text="232170";rows=list.Items.Cast<object>().Select((r,i)=>(Row:r,Index:i)).ToArray();root=rows.Single(r=>r.Row.ToString()!.Contains("FUN_FAIR_CYCLO - Alias"));list.SelectedIndex=root.Index;
                                // Exercise the production destination's exact-resource navigation as well as the panel callback.
                var animation=new AnimationRecordView();
                try
                {
                    await animation.LoadAsync(snapshot,token,budget);
                    await animation.OpenScriptRolesAsync(new(snapshot.IndexContentId,232170),catalog.Revision,token);
                    Check(animation.ScriptRoles.StatusText.Contains("Explicit bounded scope: 1 scripts.")&&animation.ScriptRoles.VisibleRows.All(r=>r.ScriptOrdinal==232170),"production destination opens exact source script-role scope");
                    try{await animation.OpenScriptRolesAsync(new(snapshot.IndexContentId,232170),new("foreign","stamp"),token);throw new Exception("foreign navigation accepted");}catch(InvalidOperationException){Check(true,"foreign navigation refused");}
                }
                finally{await animation.DisposeAsync();}
                var held=budget.UsedBytes;search.Text="";
                await view.SelectResourceAsync(outside.Result.Value!.Hierarchy.Nodes.First().Identity,token);
                Check(view.HasLinkedScriptIndex&&budget.UsedBytes==held&&view.LinkedScriptRows.Any(l=>l.Script.Ordinal==232613)&&view.LinkedScriptRows.All(l=>l.Root?.Scene.Ordinal==61016),"OUTSIDE reuses exact cached index with no CYCLO stale rows");
                Check(details.Text==""&&!open.IsEnabled,"scene change clears previous selected alias details/navigation");
                Check(timelines.Items.Count==0&&actions.Text==""&&!find.IsEnabled,"scene change clears previous cutscene selection");
                search.Text="232613";var outsideRows=list.Items.Cast<object>().Select((r,i)=>(Row:r,Index:i)).ToArray();
                var outsideRoot=outsideRows.Single(r=>r.Row.ToString()!.Contains("FUN_FAIR - Alias"));list.SelectedIndex=outsideRoot.Index;
                await view.FindSceneLinkedTimelinesAsync(token);
                var condition=view.LinkedTimelineRows.Single(t=>t.Name=="CONDITION_2"&&t.Offset==513);
                var funfair=view.LinkedTimelineRows.Single(t=>t.Name=="LookForFunFair");
                Check(condition.Complete&&condition.Actions.Count==1&&condition.Actions[0].Kind=="Script condition"&&
                    funfair.Complete&&funfair.DeclaredCount==86&&funfair.Actions.Count==86&&funfair.Actions[0] is {Kind:"Camera system event",Name:"introparc"}&&funfair.Actions[7] is {Kind:"FX event",Name:"HOOD_OFF"}&&funfair.Actions[8] is {Kind:"FX event",Name:"HOOD_ON"}&&funfair.Actions[9] is {Kind:"Cloth state",Name:"BAG / dynamic"}&&funfair.Actions[10] is {Kind:"Cloth state",Name:"BAG / skin"}&&funfair.Actions[17] is {Kind:"Shot",Name:"MARCHE2 (10 channels, 18 keys; 3 secondary groups)"}&&funfair.Actions[18] is {Kind:"Camera shake",Name:"SOFT EPAULE EMOTIONNAL.pst"}&&funfair.Actions[21] is {Kind:"Camera smoothing",Name:"CamFx Smooth"},
                    "OUTSIDE actual complete condition and complete LookForFunFair remain distinct and honest");
                Console.WriteLine($"OUTSIDE actual {view.LinkedTimelineRows.Count} lists; {funfair.Name} {funfair.Actions.Count}/{funfair.DeclaredCount}, {condition.Name} {condition.Actions.Count}/{condition.DeclaredCount}");
                int fidx=Array.FindIndex(view.LinkedTimelineRows.ToArray(),t=>t==funfair);timelines.SelectedIndex=fidx;
                Check(actions.Text.Contains("Camera system event: introparc")&&actions.Text.Contains("FX event: HOOD_OFF")&&actions.Text.Contains("FX event: HOOD_ON")&&actions.Text.Contains("Cloth state: BAG / dynamic")&&actions.Text.Contains("Cloth state: BAG / skin")&&actions.Text.Contains("Shot: MARCHE2 (10 channels, 18 keys; 3 secondary groups)")&&actions.Text.Contains("Camera shake: SOFT EPAULE EMOTIONNAL.pst")&&actions.Text.Contains("Camera smoothing: CamFx Smooth")&&actions.Text.Contains("X0701K_INTRO_OUTSIDE_CT_X07KKARA_WALKSNOW")&&!actions.Text.Contains("Remaining actions unavailable")&&!actions.Text.Contains("0x"),"complete list names camera, smoothing and stored character animation without unsupported suffix");
                Check(findAnimations.IsEnabled,"selected exact OUTSIDE cutscene enables one direct animation-library action");
                await view.OpenSelectedLinkedCutsceneAsync(new CancellationToken(true));Check(cutsceneOpenCalls==0,"pre-cancelled cutscene handoff does not navigate");
                await view.OpenSelectedLinkedCutsceneAsync(token);
                var selectedLink=view.LinkedScriptRows.First(l=>l.Script.Ordinal==232613&&l.Alias.StoredName.Contains("FUN_FAIR"));
                Check(cutsceneOpenCalls==1&&cutsceneOpened is {ListStart:16919,ListEnd:60241,DeclaredActions:86,QualifiedActions:86,Complete:true} locator&&locator.Script.Ordinal==232613&&locator.Revision==new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp)&&locator.ScriptSha256==selectedLink.ScriptSha256&&locator.TrailerStart==selectedLink.TrailerStart&&locator.TrailerSha256==selectedLink.TrailerSha256&&locator.ListSha256==funfair.Sha256&&timelineStatus.Text.Contains("Find animations")&&view.LinkedTimelineRows.Contains(funfair),"exact selected full cutscene locator, unindexed refusal leaves scene list and selection intact");
                var actualLocator=cutsceneOpened!;
                Check(actualLocator.SceneContext is {SceneOwner.Ordinal:61016,SceneName:"Fun Fair Outside",InspectedCatalogPlacements:null} context&&context.DisplayText=="Linked scene: Fun Fair Outside. Actor placement unverified.","actual linked scene friendly context, no inferred placements without settled evidence");
                var currentLocator=typeof(SceneView).GetMethod("IsCurrentLinkedCutscene",BindingFlags.Instance|BindingFlags.NonPublic)!;
                Check((bool)currentLocator.Invoke(view,[actualLocator])!,"actual exact selected linked scene locator remains current");
                using(var cached=new RenderAssetSnapshot(actualLocator.Revision,new Dictionary<string,RenderMesh>(),[],new Dictionary<ResourceIdentity,RenderMaterial>(),new(System.Numerics.Vector3.Zero,System.Numerics.Vector3.One),[],[],new(0,0,0,0,0,0),[],budget))
                    Check(SceneLinkedCutsceneContext.Create(selectedLink,outside,snapshot,cached).DisplayText==actualLocator.SceneContext!.DisplayText,"cached or no-evidence snapshot preserves only scene link and honest unresolved placement");
                try{SceneLinkedCutsceneContext.Create(selectedLink,cyclo,snapshot);throw new Exception("foreign context accepted");}catch(InvalidDataException){Check(true,"foreign exact scene context refused");}
                var actualEntry=new CinematicCutsceneEntry(actualLocator.Revision,actualLocator.Script,actualLocator.ScriptSha256,actualLocator.TrailerStart,actualLocator.TrailerSha256,actualLocator.ListStart,actualLocator.ListEnd,actualLocator.ListSha256,"LookForFunFair",86,86,true,22,[]);
                var sameNamedOtherPages=Enumerable.Range(0,130).Select(i=>actualEntry with{ListStart=i,ListEnd=i+1}).Append(actualEntry).ToArray();
                var exactPage=typeof(CinematicAnimationLibraryView).GetMethod("ExactCutscenePageIndex",BindingFlags.Static|BindingFlags.NonPublic)!;
                Check((int?)exactPage.Invoke(null,[sameNamedOtherPages,actualEntry])==1&&exactPage.Invoke(null,[sameNamedOtherPages,actualEntry with{}]) is null,"destination exact retained reference reveals correct later page despite identical names; equal-but-foreign object refused");
                long existingLease=budget.UsedBytes;await using(var destination=new AnimationRecordView())
                {
                    await destination.LoadAsync(snapshot,token,budget);
                    var unavailable=destination.PrepareExactCutscene(cutsceneOpened!,token);
                    Check(unavailable is not null&&unavailable.Contains("Find animations")&&destination.ScriptRoles.CurrentCinematicIndex is null,"real destination preflight with unbuilt index refuses without eager scanning");
                    var contextLine=(TextBlock)((CinematicAnimationLibraryView)destination.FindName("CinematicLibrary")).FindName("LinkedSceneContext");
                    Check(contextLine.Visibility==Visibility.Collapsed&&contextLine.Text=="","refused destination exposes no stale linked scene text");
                    try{destination.PrepareExactCutscene(cutsceneOpened!,new CancellationToken(true));throw new Exception("cancel ignored");}catch(OperationCanceledException){Check(true,"destination cancellation before navigation");}
                }
                Check(budget.UsedBytes==existingLease,"unindexed animation destination releases only its own metadata");
                timelines.SelectedItem=null;Check(!findAnimations.IsEnabled,"cleared timeline selection disables direct route");
                Check(!(bool)currentLocator.Invoke(view,[actualLocator])!,"deselected cutscene invalidates old linked context before navigation");
                await view.OpenSelectedLinkedCutsceneAsync(token);Check(cutsceneOpenCalls==1,"stale prior cutscene cannot be opened after deselection");
                timelines.SelectedIndex=fidx;
                var eventDocument=await new MovieTimelineInspector().ReadAsync(snapshot,new(snapshot.IndexContentId,232613),16919,60241,token,false);
                var exactCamera=eventDocument.Actions.First().Action.CameraSystemEvent!;
                var summaryMethod=typeof(MovieTimelineInspectionView).GetMethod("CameraEventSummary",BindingFlags.Static|BindingFlags.NonPublic)!;
                string advanced=(string)summaryMethod.Invoke(null,[exactCamera])!;
                Check(advanced.Contains("TagExpression introparc")&&advanced.Contains("Use zoning raw 0")&&advanced.Contains("GlobalPos (0, 0, 0, 0)")&&advanced.Contains("not camera keyframes or a resolved scene target"),
                    "Advanced camera parameters show exact stored fields without trajectory or resolved target claim");
                var fxSummaryMethod=typeof(MovieTimelineInspectionView).GetMethod("InvokeFxEventSummary",BindingFlags.Static|BindingFlags.NonPublic)!;
                string fxAdvanced=(string)fxSummaryMethod.Invoke(null,[eventDocument.Actions[7].Action.InvokeFxEvent!])!;
                Check(fxAdvanced.Contains("Target raw 0x66C13C05F53E1BD0")&&fxAdvanced.Contains("FXEventName HOOD_OFF")&&fxAdvanced.Contains("typed pair absent (0:0)")&&
                    fxAdvanced.Contains("no resolved NODE, scene-event target or runtime execution"),"Advanced FX exact key/name and absent pair without inferred target/playback");
                var clothSummary=typeof(MovieTimelineInspectionView).GetMethod("ClothStateSummary",BindingFlags.Static|BindingFlags.NonPublic)!;
                string clothAdvanced=(string)clothSummary.Invoke(null,[eventDocument.Actions[9].Action.ClothState!])!;
                Check(clothAdvanced.Contains("Entity raw 0xE24E912719812319")&&clothAdvanced.Contains("Setup BAG")&&clothAdvanced.Contains("State dynamic")&&clothAdvanced.Contains("stored duration raw 3333")&&
                    clothAdvanced.Contains("no simulation or resolved model/actor target"),"Advanced exact cloth raw fields and no simulation or resolved actor claim");
                var shotSummaryMethod=typeof(MovieTimelineInspectionView).GetMethod("ShotSummary",BindingFlags.Static|BindingFlags.NonPublic)!;
                string shotAdvanced=(string)shotSummaryMethod.Invoke(null,[eventDocument.Actions[17].Action.Shot!])!;
                Check(shotAdvanced.Contains("MARCHE2")&&shotAdvanced.Contains("Pos Z: 2 keys")&&shotAdvanced.Contains("TanIn")&&
                    shotAdvanced.Contains("3 secondary groups")&&shotAdvanced.Contains("Secondary time/other units, basis, scene camera target and playback remain unqualified"),
                    "Advanced stored shot curve samples/secondary counts without camera playback/basis claim");
                var quakeSummary=typeof(MovieTimelineInspectionView).GetMethod("CameraQuakeSummary",BindingFlags.Static|BindingFlags.NonPublic)!;
                string quakeAdvanced=(string)quakeSummary.Invoke(null,[eventDocument.Actions[18].Action.CameraQuake!])!;
                Check(quakeAdvanced.Contains("DYNAMIC_OBJECT_54")&&quakeAdvanced.Contains("Six raw noise rows")&&quakeAdvanced.Contains("Stored camera shake settings only; units, scene target and runtime effect unqualified"),"Advanced exact quake raw values and no runtime effect or target promise");
                var smoothingSummary=typeof(MovieTimelineInspectionView).GetMethod("CameraSmoothingSummary",BindingFlags.Static|BindingFlags.NonPublic)!;
                string smoothingAdvanced=(string)smoothingSummary.Invoke(null,[eventDocument.Actions[21].Action.CameraSmoothing!])!;
                Check(smoothingAdvanced.Contains("DYNAMIC_OBJECT_10")&&smoothingAdvanced.Contains("0101010101010100000000000000")&&smoothingAdvanced.Contains("Stored camera smoothing settings only; units, scene target and runtime effect unqualified"),"Advanced exact smoothing raw values and no runtime effect or target promise");
                var shotView=new MovieTimelineInspectionView();shotView.Bind(snapshot);
                var render=typeof(MovieTimelineInspectionView).GetMethod("Render",BindingFlags.Instance|BindingFlags.NonPublic,null,[typeof(MovieTimelineInspection)],null)!;
                render.Invoke(shotView,[eventDocument]);
                var shotRows=(DataGrid)shotView.FindName("ActionRows");var viewCurves=(Button)shotView.FindName("ViewShotCurvesButton");
                var curvePanel=(StackPanel)shotView.FindName("ShotCurvePanel");var channels=(ComboBox)shotView.FindName("ShotChannels");
                var sample=(TextBlock)shotView.FindName("ShotSample");var curveStatus=(TextBlock)shotView.FindName("ShotCurveStatus");
                var physicalRows=shotRows.Items.Cast<MovieTimelineInspectionView.ActionRow>().ToArray();
                Check(physicalRows.Length==86&&physicalRows[31].Start=="0 s"&&physicalRows[31].End=="3.567 s"&&physicalRows[31].LocalOffset=="7.233 s"&&physicalRows[31].Parameters.Contains("trim frames 0–412")&&physicalRows[85].End=="Unspecified"&&physicalRows[85].Duration=="Unspecified","actual elapsed/offset/trim and unspecified end rendered without source-frame claim");
                Check(curvePanel.Visibility==Visibility.Collapsed&&!viewCurves.IsEnabled,"shot graph initially collapsed, selected shot required");
                shotRows.SelectedIndex=17;Check(viewCurves.IsEnabled,"exact selected shot enables graph");
                viewCurves.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(curvePanel.Visibility==Visibility.Visible&&channels.Items.Count==10&&curveStatus.Text.Contains("Primary curve time in seconds")&&curveStatus.Text.Contains("not runtime shot selection")&&curveStatus.Text.Contains("scene basis unqualified"),"actual named shot primary seconds and explicit runtime/basis warning");
                channels.SelectedIndex=6;Check(sample.Text.Contains("37.999")&&sample.Text.Contains("°"),"actual raw FOV midpoint in degrees");
                var scrub=(Slider)shotView.FindName("ShotScrub");
                Check(sample.Text.Contains("Nominal forward timeline: 2.067 s")&&sample.Text.Contains("within stored action"),"actual MARCHE2 midpoint mapped nominally within stored interval");
                scrub.Value=1;Check(sample.Text.Contains("post-roll")&&sample.Text.Contains("4.133 s"),"actual MARCHE2 end curve post-roll not timeline playback");
                foreach(int index in new[]{37,57,70})
                {
                    shotRows.SelectedIndex=index;viewCurves.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    scrub.Value=0;Check(sample.Text.Contains("pre-roll"),$"actual shot {index} negative curve pre-roll");
                    scrub.Value=1;Check(sample.Text.Contains("post-roll"),$"actual shot {index} curve post-roll");
                }
                shotRows.SelectedIndex=17;viewCurves.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                channels.SelectedIndex=9;Check(sample.Text.Contains("unavailable"),"empty channel unavailable");
                shotRows.SelectedIndex=0;Check(curvePanel.Visibility==Visibility.Collapsed&&!viewCurves.IsEnabled,"nonshot selection clears graph");
                shotRows.SelectedIndex=17;viewCurves.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));shotView.Cancel();
                Check(curvePanel.Visibility==Visibility.Collapsed&&!viewCurves.IsEnabled,"cancel clears selected curve state");
                shotView.Bind(null);render.Invoke(shotView,[eventDocument]);Check(shotRows.Items.Count==0,"foreign or absent source rejects stale inspection");
                shotView.Bind(snapshot);
                render.Invoke(shotView,[eventDocument with{Revision=new SourceRevision(new string('0',64),snapshot.PhysicalSourceStamp)}]);
                Check(shotRows.Items.Count==0,"same selected archive with foreign source revision rejected");
                render.Invoke(shotView,[eventDocument]);shotRows.SelectedIndex=17;viewCurves.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                shotView.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));Check(curvePanel.Visibility==Visibility.Collapsed&&shotRows.Items.Count==0,"unload clears retained inspection and graph");
                // Exact index membership is required, including the scene and script revision.
                var indexField=typeof(SceneView).GetField("linkedIndex",BindingFlags.Instance|BindingFlags.NonPublic)!;
                var realIndex=(SceneGameObjectRegistryIndex)indexField.GetValue(view)!;
                var exactOutside=view.LinkedScriptRows.First(l=>l.Script.Ordinal==232613);
                try{using var ignored=await SceneLinkedTimelineReader.ReadAsync(snapshot,realIndex,cyclo.Result.Value!,exactOutside,budget,token);throw new Exception("foreign scene accepted");}
                catch(InvalidDataException){Check(true,"foreign exact scene reference rejected");}
                try{using var ignored=await SceneLinkedTimelineReader.ReadAsync(snapshot,realIndex,outside.Result.Value!,exactOutside with{ScriptSha256=new string('0',64)},budget,token);throw new Exception("stale script accepted");}
                catch(InvalidDataException){Check(true,"stale script identity/hash rejected");}
                search.Text="this_is_not_a_stored_alias";Check(list.Items.Count==0&&!open.IsEnabled,"unknown alias does not fabricate results");
                await view.UnloadAsync();Check(!view.HasLinkedScriptIndex&&budget.UsedBytes==0&&list.Items.Count==0&&!findAnimations.IsEnabled,"unload releases index budget and UI rows");
                Console.WriteLine($"Scene linked script UI checks: {passed}");exit=0;
            }
            catch(Exception e){Console.Error.WriteLine(e);}
            finally{if(view is not null)await view.DisposeAsync();app.Shutdown(exit);}
        });app.Run();return exit;
    }
    private static byte[] MakeHeader(string name,uint count=0)
    {
        using var stream=new MemoryStream();using var w=new BinaryWriter(stream);
        byte[] text=System.Text.Encoding.UTF8.GetBytes(name);
        w.Write("SCRIPT  "u8);w.Write(5u);w.Write((uint)text.Length);w.Write(text);w.Write(new byte[5]);
        w.Write("SC_FRM_W"u8);w.Write(0u);w.Write(0u);w.Write(new byte[8]);
        w.Write("MOV_MISC"u8);w.Write(7u);w.Write((uint)text.Length);w.Write(text);w.Write(new byte[29]);
        w.Write("MOV_ELEM"u8);w.Write(1u);w.Write(count);w.Flush();return stream.ToArray();
    }
    private static async Task<SceneLoadedSection> ReadSection(ArchiveSnapshot snapshot,int ordinal,CancellationToken token)
    {
        var raw=await new SegsContainerReader().ReadAsync(snapshot,snapshot.Records[ordinal],new(16*1024*1024,64*1024*1024),token);
        var directory=new NativeObjectDirectoryLoader().Read(raw,token);
        var result=new SceneSectionReader().Read(directory,token);
        var section=result.Value ?? throw new InvalidDataException("Actual scene unavailable");
        var resolver=new NativeReferenceResolver(directory.Value!);
        var associations=new Dictionary<ResourceIdentity,List<SceneEntityRecord>>();
        foreach(var e in section.Entities)
        {
            if(e.Node is null || resolver.Resolve(e.Node) is not { Status:ReferenceStatus.Unique,Candidates.Count:1 } r)continue;
            if(!associations.TryGetValue(r.Candidates[0],out var list))associations.Add(r.Candidates[0],list=[]);
            list.Add(e);
        }
        var descriptor=new AssetDescriptor(section.Identity,section.Revision,SceneCatalogSession.AssetFamily,ordinal==64905?"FUN_FAIR_CYCLO":"FUN_FAIR_OUTSIDE",null,
            AssetAvailability.Available,AssetCompleteness.Partial,AssetCapabilities.Json,[],result.Extents);
        return new(descriptor,result,new Dictionary<ResourceIdentity,IReadOnlyList<NameEvidence>>(),
            associations.ToDictionary(kv=>kv.Key,kv=>(IReadOnlyList<SceneEntityRecord>)kv.Value.AsReadOnly()),
            new Dictionary<ResourceIdentity,IReadOnlyList<AssetRelationship>>());
    }

    private sealed class ActualSectionFixture(ArchiveSnapshot snapshot,IReadOnlyList<SceneLoadedSection> sections):ISceneCatalogSession,IDisposable
    {
        public ArchiveSnapshot Snapshot=>snapshot;
        public SourceRevision Revision=>sections[0].Result.Revision;
        public SceneDiscoveryProgress Progress=>new(false,sections.Count,sections.Count,sections.Count,false);
        public event EventHandler? Updated{add{} remove{}}
        public Task DiscoverMoreAsync(CancellationToken token=default)=>Task.CompletedTask;
        public Task<SceneCatalogPage> QueryAsync(string? search=null,long offset=0,int limit=100,CancellationToken token=default)=>Task.FromResult(new SceneCatalogPage(sections.Select(s=>s.Descriptor).ToArray(),sections.Count,0));
        public Task<SceneLoadedSection> LoadAsync(ResourceIdentity identity,CancellationToken token=default){token.ThrowIfCancellationRequested();return Task.FromResult(sections.Single(s=>s.Result.Value!.SourceContainer.Ordinal==identity.Ordinal));}
        public Task RevalidateAsync(SceneLoadedSection value,CancellationToken token=default)=>Task.CompletedTask;
        public Task ExportMetadataAsync(SceneLoadedSection value,string destination,CancellationToken token=default)=>throw new NotSupportedException();
        public void CancelDiscovery(){}public void Dispose(){}public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
}
