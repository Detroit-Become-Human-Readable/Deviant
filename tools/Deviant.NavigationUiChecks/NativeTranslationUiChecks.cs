using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Numerics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using Deviant.Formats.Scenes;

internal static class NativeTranslationUiChecks
{
    private static void Check(bool value, string label)
    { if (!value) throw new InvalidOperationException(label); Console.WriteLine("PASS native translation: " + label); }

    internal static int Run()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml") });
        ThemePalette.Initialize(app, true);
        int exit = 1;
        app.Dispatcher.BeginInvoke(async () =>
        {
            try { await PanelAsync(); await SyntheticSourceAsync(); exit = 0; }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { ThemePalette.Dispose(); app.Shutdown(exit); }
        });
        return app.Run();
    }

    private static async Task PanelAsync()
    {
        string hash = new('a', 64);
        var revision = new SourceRevision(hash, new string('b',64));
        var node = new ResourceIdentity(hash, 1, "dc-object/3/2002/45");
        var selected = new NativeTranslationSelection(node, revision, "rendered-instance-A", 1);
        var target = selected with { OccurrenceKey = "rendered-instance-B", Generation = 2 };
        int calls = 0; Vector3 requestedDelta = default; CancellationToken operationToken = default;
        TaskCompletionSource<NodeTranslationValidationResult>? pending = null;
        var panel = new NativeTranslationPanel((selection, delta, token) =>
        {
            calls++; requestedDelta = delta; operationToken = token;
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously); return pending.Task;
        });
        static NodeTranslationValidationResult Result(NativeTranslationSelection selection, Vector3 delta, string hash)
        {
            var owner = selection.Node with { MemberPath = null };
            var row = new ResourceRecord(1,29,1,20,0,64,16,0,"fixture.dat");
            var resource = new SourceExtent("fixture.dat",64,16,hash);
            var extent = new DecodedExtent(owner, 0,196);
            var recipe = new NodeTranslationRecipe(NodeTranslationRecipeValidator.Schema,NodeTranslationScope.SourceNodeAllUses,
                selection.Revision,row,row,selection.Node,45,resource,resource,hash,28,extent,new(owner,32,64),hash,hash,
                ImmutableArray<NodeTranslationAncestorPin>.Empty,delta,new(0,0,0),new(1,2,3),hash,
                new(32,12,16,65536,16,2,hash,hash,hash));
            return new(recipe,new(recipe.Schema,hash,hash,hash,16,12,13,16,"fixture"),null);
        }
        Check(!panel.CheckButton.IsEnabled && !panel.Delta.IsEnabled, "nothing selected is disabled");
        panel.SetSelection(selected);
        Check(panel.CheckButton.IsEnabled && panel.Delta.IsEnabled, "exact selection enables explicit check");
        panel.Delta.Text="NaN 0 1"; await panel.CheckAsync();
        Check(calls==0 && panel.Status.Text.Contains("finite"), "malformed delta refused without provider");
        panel.Delta.Text="0 0 0"; await panel.CheckAsync();
        Check(calls==0 && panel.Status.Text.Contains("nonzero"), "zero delta refused without provider");
        panel.Delta.Text="0.125 -0.25 0.5"; var operation=panel.CheckAsync();
        Check(calls==1 && requestedDelta==new Vector3(.125f,-.25f,.5f) && !panel.CheckButton.IsEnabled && panel.CancelButton.IsEnabled, "source-local XYZ passed exactly; busy controls");
        pending!.SetResult(Result(selected,requestedDelta,hash)); await operation;
        Check(panel.Status.Text.Contains("Qualified detached proof") && panel.Status.Text.Contains("all uses") && panel.Status.Text.Contains("runtime loading unverified") && panel.CheckButton.IsEnabled, "matching proof clearly labeled detached source-wide and not saved");
        panel.Delta.Text="1 0 0";
        Check(!panel.Status.Text.Contains("Qualified"), "delta change invalidates prior proof");
        operation=panel.CheckAsync();
        panel.SetSelection(target); Check(operationToken.IsCancellationRequested, "selection/revision generation change cancels in-flight proof");
        pending!.SetResult(Result(selected,requestedDelta,hash)); await operation;
        Check(!panel.Status.Text.Contains("Qualified") && panel.CheckButton.IsEnabled, "late old result cannot publish on a new occurrence");
        operation=panel.CheckAsync(); pending!.SetResult(Result(target,new Vector3(9,0,0),hash)); await operation;
        Check(panel.Status.Text.Contains("Not qualified"), "wrong requested delta cannot display success");
        operation=panel.CheckAsync(); pending!.SetResult(new(null,null,"No exact owner.")); await operation;
        Check(panel.Status.Text.Contains("No exact owner"), "explicit refusal presented");
        operation=panel.CheckAsync(); panel.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(operationToken.IsCancellationRequested,"Cancel invokes current token");
        pending!.SetResult(Result(target,requestedDelta,hash)); await operation;
        Check(panel.Status.Text.Contains("cancelled")&&!panel.Status.Text.Contains("Qualified"), "cancelled result cannot publish");
        panel.SetSelection(null); Check(!panel.CheckButton.IsEnabled && !panel.Status.Text.Contains("Qualified"),"unload/selection removal invalidates proof");
        await using var view = new SceneView();
        var refresh = typeof(SceneView).GetMethod("RefreshTransformPreview",BindingFlags.Instance|BindingFlags.NonPublic)!;
        refresh.Invoke(view,null); refresh.Invoke(view,null);
        var expander = (Expander)view.FindName("TransformPreviewPanel");
        var body = (StackPanel)expander.Content;
        Check(body.Children.OfType<NativeTranslationPanel>().Count()==1 && !body.Children.OfType<NativeTranslationPanel>().Single().CheckButton.IsEnabled,
            "actual unshown SceneView inspector has exactly one disabled read-only native panel");
    }

    private static async Task SyntheticSourceAsync()
    {
        var root=Directory.CreateTempSubdirectory("Deviant-native-translation-qa-");
        try
        {
            var indexPath=Path.Combine(root.FullName,"fixture.idx"); var dataPath=Path.Combine(root.FullName,"fixture.dat"); var depPath=Path.Combine(root.FullName,"fixture.dep");
            byte[] idx=new byte[105+2*28]; IndexLayout.Magic.CopyTo(idx);
            Be(idx,20,18); Be(idx,101,2);
            Be(idx,105,3); Be(idx,113,10); Be(idx,121,64);
            Be(idx,133,29); Be(idx,137,1); Be(idx,141,20); Be(idx,145,64); Be(idx,149,16);
            byte[] data=new byte[80]; "COM_CONT"u8.CopyTo(data); Le(data,8,6); Le(data,12,13); Le(data,16,1); Le(data,20,29); Le(data,24,20); data[28]=1;
            byte[] dep=new byte[28+16+20+16]; IndexLayout.Magic.CopyTo(dep); Be(dep,20,18); Be(dep,24,2);
            Be(dep,28,3); Be(dep,36,10); Be(dep,40,1); Be(dep,44,29); Be(dep,48,20);
            Be(dep,64,29); Be(dep,68,1); Be(dep,72,20);
            await File.WriteAllBytesAsync(indexPath,idx); await File.WriteAllBytesAsync(dataPath,data);
            var snapshot=await new ArchiveReader().OpenAsync(indexPath);
            Check(snapshot.IndexStamp.Reliable&&snapshot.Records.All(r=>r.Validity==ResourceValidity.Valid),"real synthetic archive reader establishes reliable source");
            var node=new ResourceIdentity(snapshot.IndexContentId,1,"dc-object/3/2002/45");
            var revision=new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp);
            var budget=new AssetMemoryBudget(128L*1024*1024);
            Task<NodeTranslationValidationResult> Inspect(Vector3 delta)=>SceneNativeTranslationInspection.InspectAsync(snapshot,node,revision,delta,budget);
            var missing=await Inspect(Vector3.UnitX);
            Check(!missing.IsValid&&missing.Diagnostic!.Contains("dependency-table"),"missing sidecar refusal before allocation");
            Check(budget.UsedBytes==0,"missing sidecar leaves budget empty");
            await File.WriteAllBytesAsync(depPath,dep);
            var result=await Inspect(Vector3.UnitX);
            Check(!result.IsValid&&result.Diagnostic!.Contains("SEGS"), "valid synthetic DEP and COM_CONT owner reaches real detached SEGS validator; unqualified payload refused");
            Check(budget.UsedBytes==0&&budget.PeakBytes>0,"proof scratch fully released");
            var stale=await SceneNativeTranslationInspection.InspectAsync(snapshot,node,revision with { PhysicalSourceStamp=new string('0',64) },Vector3.UnitX,budget);
            Check(!stale.IsValid&&stale.Diagnostic!.Contains("revision"),"foreign revision refused");
            var zero=await Inspect(Vector3.Zero); Check(!zero.IsValid&&zero.Diagnostic!.Contains("nonzero"),"zero delta refused by backend too");
            using(var stop=new CancellationTokenSource())
            { stop.Cancel(); try { await SceneNativeTranslationInspection.InspectAsync(snapshot,node,revision,Vector3.UnitX,budget,stop.Token); throw new InvalidOperationException("Cancellation expected"); } catch(OperationCanceledException){Check(true,"backend pre-cancellation");} }
            try { await SceneNativeTranslationInspection.InspectAsync(snapshot,node,revision,Vector3.UnitX,new AssetMemoryBudget(16)); throw new InvalidOperationException("Budget refusal expected"); }
            catch(ArchiveException error) when(error.Code=="AssetMemoryLimit"){Check(true,"budget refused before dependency allocation");}
            var finalIdx=await File.ReadAllBytesAsync(indexPath); var finalDat=await File.ReadAllBytesAsync(dataPath); var finalDep=await File.ReadAllBytesAsync(depPath);
            Check(idx.SequenceEqual(finalIdx)&&data.SequenceEqual(finalDat)&&dep.SequenceEqual(finalDep)&&budget.UsedBytes==0,"all synthetic source files unchanged, budget empty");
            // A fully framed synthetic SEGS v1 stored source reaches the native
            // DC_INFO preflight. The malformed body after the prefix is deliberate.
            NodeTranslationValidationResult CheckDirectoryCount(uint count)
            {
                var decoded=new byte[65536]; "DC_INFO "u8.CopyTo(decoded);
                Le(decoded,8,3); Le(decoded,12,8+count*8); Le(decoded,20,count);
                using var compressed=new MemoryStream();
                using(var zip=new ZLibStream(compressed,CompressionLevel.Optimal,true))zip.Write(decoded);
                var block=compressed.ToArray();int next=(block.Length+15)&~15;
                var segs=new byte[32+next+4]; "segs"u8.CopyTo(segs);
                BinaryPrimitives.WriteUInt16LittleEndian(segs.AsSpan(4),1); BinaryPrimitives.WriteUInt16LittleEndian(segs.AsSpan(6),2);
                Le(segs,8,65540);Le(segs,12,(uint)(next+4));
                BinaryPrimitives.WriteUInt16LittleEndian(segs.AsSpan(16),(ushort)block.Length);Le(segs,20,1);
                BinaryPrimitives.WriteUInt16LittleEndian(segs.AsSpan(24),4);BinaryPrimitives.WriteUInt16LittleEndian(segs.AsSpan(26),4);Le(segs,28,(uint)next);
                block.CopyTo(segs.AsSpan(32));
                var row=snapshot.Records[1] with {StoredSize=segs.Length};
                var detached=snapshot with {Records=new[]{snapshot.Records[0],row}};
                static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
                var owner=data.AsMemory(0,29);
                return new NodeTranslationRecipeValidator().Create(detached,node,0,segs,new("fixture.dat",64,segs.Length,Hash(segs)),
                    owner,new("fixture.dat",0,29,Hash(owner.Span)),dep,Vector3.UnitX);
            }
            var oversized=CheckDirectoryCount(4097);
            Check(!oversized.IsValid&&oversized.Diagnostic!.Contains("4096 before allocation"), "valid SEGS envelope with 4097 DC_INFO objects refused before directory allocation");
            var boundary=CheckDirectoryCount(4096);
            Check(!boundary.IsValid&&boundary.Diagnostic=="Complete native directory unavailable.", "4096 object count reaches the normal directory reader, not rejected by cap");
        }
        finally
        {
            foreach(string name in new[]{"fixture.idx","fixture.dat","fixture.dep"}){string path=Path.Combine(root.FullName,name);if(File.Exists(path))File.Delete(path);}root.Delete();
        }
        static void Be(byte[] bytes,int offset,uint value)=>BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset),value);
        static void Le(byte[] bytes,int offset,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset),value);
    }
}
