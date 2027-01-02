using System.IO;
using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Export.Models;

namespace Deviant.Desktop;

/// <summary>Explicit detached mesh authoring for the small, verified static rigid shape.
/// It never modifies a source mesh, game archive, or its source viewport.</summary>
internal sealed partial class NativeMeshRecipePanel:UserControl
{
    internal readonly Button Choose=new(){Content="Choose mesh or recipe…",Margin=new Thickness(0,4,0,4)};
    internal readonly Button Preview=new(){Content="Preview validated mesh",Margin=new Thickness(0,4,0,4)};
    internal readonly Button ApplyPlacement=new(){Content="Apply offset",Margin=new Thickness(0,4,4,4)};
    internal readonly Button ResetPlacement=new(){Content="Reset",Margin=new Thickness(0,4,0,4)};
    internal readonly TextBox OffsetX=new(){Text="0",Margin=new Thickness(0,0,4,0)};
    internal readonly TextBox OffsetY=new(){Text="0",Margin=new Thickness(0,0,4,0)};
    internal readonly TextBox OffsetZ=new(){Text="0"};
    internal readonly Button Save=new(){Content="Save mesh recipe…",Margin=new Thickness(0,4,0,4)};
    internal readonly Button Cancel=new(){Content="Cancel",Margin=new Thickness(0,4,0,4)};
    internal readonly TextBlock Status=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,0)};
    internal readonly TextBlock Details=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,0)};
    internal Func<string?> ChooseInput{get;set;}
    internal Func<string?> ChooseOutput{get;set;}
    internal Func<string?> ChooseBlender{get;set;}
    private string? blenderExecutable;
    internal Func<ArchiveSnapshot,ResourceIdentity,ResourceIdentity,ReadOnlyMemory<byte>,AssetMemoryBudget,CancellationToken,Task<byte[]>> Build{get;set;}
        =NativeRigidMeshRecipe.CreateForSelectionAsync;
    internal Func<RenderAssetSnapshot,CancellationToken,Task> PresentPreview{get;set;}
    internal Task Running{get;private set;}=Task.CompletedTask;
    private ArchiveSnapshot? archive;
    private RenderAssetSnapshot? sourceModel;
    private IDisposable? sourceModelLease;
    private ResourceIdentity? catalog,mesh;
    private AssetMemoryBudget? budget;
    private CancellationTokenSource? pending;
    private IDisposable? retained;
    private byte[]? recipe;
    private bool busy;
    private int preparedVertices,preparedTriangles;
    private long generation;
    internal bool HasRecipe=>recipe!=null;

    internal NativeMeshRecipePanel()
    {
        SetResourceReference(BackgroundProperty,"SurfaceBackground");
        SetResourceReference(ForegroundProperty,"WindowForeground");
        var stack=new StackPanel{Margin=new Thickness(10)};
        stack.Children.Add(new TextBlock{Text="Static mesh replacement",FontWeight=FontWeights.SemiBold,
            FontSize=16,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,5)});
        stack.Children.Add(new TextBlock{Text="Import an authored GLB or FBX. FBX uses your trusted local Blender installation. Select a supported original rigid mesh, then import a static replacement with normals and UVs, or reopen a matching recipe.",TextWrapping=TextWrapping.Wrap});
        stack.Children.Add(Choose);
        stack.Children.Add(new TextBlock{Text="Placement offset (local X, Y, Z)",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,2)});
        var fields=new Grid();
        foreach(var box in new[]{OffsetX,OffsetY,OffsetZ})
        {
            fields.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(box,fields.Children.Count);fields.Children.Add(box);
        }
        AutomationProperties.SetName(OffsetX,"Local offset X");AutomationProperties.SetName(OffsetY,"Local offset Y");
        AutomationProperties.SetName(OffsetZ,"Local offset Z");
        stack.Children.Add(fields);var placementActions=new Grid();
        placementActions.ColumnDefinitions.Add(new ColumnDefinition());placementActions.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(70)});
        Grid.SetColumn(ResetPlacement,1);placementActions.Children.Add(ApplyPlacement);placementActions.Children.Add(ResetPlacement);stack.Children.Add(placementActions);
        stack.Children.Add(Preview);stack.Children.Add(Save);stack.Children.Add(Cancel);
        stack.Children.Add(Status);stack.Children.Add(Details);
        AddProjectControls(stack);
        stack.Children.Add(new TextBlock{Text="The recipe contains your authored mesh and source fingerprints. It does not modify the game or install a mod. Original collision, animation and other native objects remain unchanged; in-game compatibility is unverified.",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,10,0,0)});
        Content=new ScrollViewer{Content=stack,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        AutomationProperties.SetLiveSetting(Status,AutomationLiveSetting.Polite);
        ChooseInput=()=>
        {
            var dialog=new OpenFileDialog{Title="Choose mesh or existing recipe",Filter="Mesh or recipe|*.glb;*.fbx;*.dmsh|GLB mesh|*.glb|FBX mesh|*.fbx|Deviant mesh recipe|*.dmsh",CheckFileExists=true};
            return dialog.ShowDialog(Window.GetWindow(this))==true?dialog.FileName:null;
        };
        ChooseBlender=()=>
        {
            var dialog=new OpenFileDialog{Title="Choose your trusted local Blender executable",
                Filter="Blender executable|blender.exe",CheckFileExists=true};
            return dialog.ShowDialog(Window.GetWindow(this))==true?dialog.FileName:null;
        };        ChooseOutput=()=>
        {
            var dialog=new SaveFileDialog{Title="Save detached mesh recipe",Filter="Deviant mesh recipe|*.dmsh",DefaultExt=".dmsh",
                AddExtension=true,FileName="replacement.dmsh",CheckPathExists=true,OverwritePrompt=false};
            return dialog.ShowDialog(Window.GetWindow(this))==true?dialog.FileName:null;
        };
        PresentPreview=ShowPreviewAsync;
        Preview.Click+=(_,_)=>Running=PreviewAsync();
        ApplyPlacement.Click+=(_,_)=>Running=ApplyPlacementAsync();
        ResetPlacement.Click+=(_,_)=>{SetOffset(Vector3.Zero);Running=ApplyPlacementAsync();};
        Choose.Click+=(_,_)=>{var path=ChooseInput();if(path!=null)Running=PrepareAsync(path);};
        Save.Click+=(_,_)=>{var path=ChooseOutput();if(path!=null)Running=ExportAsync(path);};
        Cancel.Click+=(_,_)=>pending?.Cancel();
        Refresh();
    }

    internal bool Attach(ArchiveSnapshot source,RenderAssetSnapshot model)
    {
        if(busy||archive!=null||source.Version!=18||source.IndexContentId!=model.Revision.IndexContentId||
            model.Meshes.Values.ToArray() is not [var selected]||selected.GroupIndex!=0||selected.Pose!=null||
            selected.CatalogIdentity is not {} owner||selected.Geometry.Primitives is not [var part]||
            part.Skin!=null||part.Topology!=PrimitiveTopology.Triangles||part.Positions.Count is <3 or >3276||part.Indices.Count is <3 or >32760||
            part.Indices.Count%3!=0||part.Normals?.Count!=part.Positions.Count||
            part.TextureCoordinates is not [var uv]||uv.Count!=part.Positions.Count||
            ((((part.Indices.Count*2+15)&~15)+20*part.Positions.Count+15)&~15)>131072||
            selected.Identity.MemberPath==null||source.FindRecord(owner.Ordinal) is not {Type:3,Validity:ResourceValidity.Valid}||
            source.FindRecord(selected.Identity.Ordinal) is not {Type:29,Validity:ResourceValidity.Valid,StoredSize:>=32 and <=1048576})
            return false;
        sourceModelLease=model.AcquireLease();sourceModel=model;archive=source;catalog=owner;mesh=selected.Identity;budget=model.MemoryBudget;
        Status.Text="Select a mesh or an existing recipe. The native source will be independently checked before export.";
        Details.Text=$"Selected source: one rigid mesh, {part.Positions.Count:N0} vertices, {part.Indices.Count/3:N0} triangles.";
        Refresh();return true;
    }

    internal async Task PrepareAsync(string path)
    {
        if(busy||archive is not {} src||catalog is not {} owner||mesh is not {} member||budget is not {} memory)return;
        string extension=Path.GetExtension(path);
        bool fbx=extension.Equals(".fbx",StringComparison.OrdinalIgnoreCase);
        bool existing=extension.Equals(".dmsh",StringComparison.OrdinalIgnoreCase);
        if(!fbx&&!existing&&!extension.Equals(".glb",StringComparison.OrdinalIgnoreCase))
        {Status.Text="Choose a GLB/FBX mesh or .dmsh recipe.";return;}
        if(fbx&&(blenderExecutable==null||!File.Exists(blenderExecutable)))
        {
            blenderExecutable=ChooseBlender();
            if(blenderExecutable==null){Status.Text="FBX import cancelled. Choose a local Blender executable to continue.";return;}
        }
        string? converter=blenderExecutable;
        var current=++generation;using var operation=new CancellationTokenSource();pending=operation;busy=true;
        Status.Text=existing?"Reopening and verifying the recipe against the selected native source.":
            fbx?"Converting FBX with local Blender and validating native resource.":"Validating authored GLB and original native resource.";Refresh();
        try
        {
            byte[] result=await Task.Run(async()=>
            {
                var length=new FileInfo(path).Length;
                if(length<28||length>(existing?17L<<20:16L<<20))throw new InvalidDataException("Authored input exceeds the supported size.");
                using var input=memory.Reserve(length,"mesh recipe file import");
                byte[] file=await File.ReadAllBytesAsync(path,operation.Token).ConfigureAwait(false);
                if(file.LongLength!=length)throw new InvalidDataException("Authored input changed while reading.");
                if(existing)
                {
                    using var imported=NativeRigidMeshRecipe.Read(file,memory,operation.Token);
                    VerifySelection(imported.Receipt,src,owner,member);
                    _=await imported.ReplayArchiveAsync(src,memory,operation.Token).ConfigureAwait(false);
                    return file; // preserve exact wire and unfamiliar metadata
                }
                if(fbx)file=await AuthoredFbxConverter.ConvertAsync(converter!,file,memory.Reserve,operation.Token).ConfigureAwait(false);
                using var converted=fbx?memory.Reserve(file.LongLength,"converted authored GLB"):null;
                return await Build(src,owner,member,file,memory,operation.Token).ConfigureAwait(false);
            },operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if(current!=generation)return;
            using var checkedRecipe=NativeRigidMeshRecipe.Read(result,memory,operation.Token);
            VerifySelection(checkedRecipe.Receipt,src,owner,member);
            var counts=await Task.Run(()=>
            {
                using var imported=AuthoredStaticMeshImporter.ReadGlb(checkedRecipe.AuthoredGlb,memory.Reserve,operation.Token);
                var part=imported.Geometry.Primitives.Single();
                return (Vertices:part.Positions.Count,Triangles:part.Indices.Count/3);
            },operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if(current!=generation)return;
            var replacement=memory.Reserve(result.LongLength,"prepared mesh recipe");
            ResetRecipe();retained=replacement;recipe=result;preparedVertices=counts.Vertices;preparedTriangles=counts.Triangles;
            var offset=checkedRecipe.Receipt.Placement?.Delta??Vector3.Zero;
            SetOffset(offset);
            Status.Text=existing?"Validated. Recipe reopened.":"Validated. Ready to save the detached recipe.";
            Describe(offset);
        }
        catch(OperationCanceledException){if(current==generation)Status.Text=recipe!=null?"Cancelled. Previous recipe remains ready.":"Cancelled.";}
        catch(Exception error) when(error is not OutOfMemoryException and not StackOverflowException)
        {if(current==generation)Status.Text="Unable to prepare mesh: "+error.Message+(recipe!=null?" Previous recipe remains ready.":"");}
        finally{if(ReferenceEquals(pending,operation))pending=null;busy=false;Refresh();}
    }

    private static void VerifySelection(NativeRigidMeshReceipt receipt,ArchiveSnapshot src,ResourceIdentity owner,ResourceIdentity member)
    {
        if(receipt.IndexContentId!=src.IndexContentId||
            receipt.CatalogOrdinal!=owner.Ordinal||receipt.ContainerOrdinal!=member.Ordinal||
            receipt.CatalogId!=src.FindRecord(owner.Ordinal)?.Id||receipt.ContainerId!=src.FindRecord(member.Ordinal)?.Id||
            !member.MemberPath!.EndsWith("/2130/"+receipt.NativeMeshId.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal))
            throw new InvalidDataException("Prepared recipe does not match the selected source.");
    }
    internal async Task ApplyPlacementAsync()
    {
        if(busy||archive is not {} src||recipe is not {} bytes||budget is not {} memory)return;
        if(!float.TryParse(OffsetX.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out float x)||
            !float.TryParse(OffsetY.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out float y)||
            !float.TryParse(OffsetZ.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out float z)||
            !float.IsFinite(x)||!float.IsFinite(y)||!float.IsFinite(z)||Math.Abs(x)>10000||Math.Abs(y)>10000||Math.Abs(z)>10000)
        {Status.Text="Enter finite local offsets between -10000 and 10000. The previous recipe is unchanged.";return;}
        var delta=new Vector3(x,y,z);
        var current=++generation;using var operation=new CancellationTokenSource();pending=operation;busy=true;Refresh();
        Status.Text="Validating the exact native mesh entity and placement.";
        try
        {
            byte[] result=await Task.Run(async()=>
            {
                using var original=NativeRigidMeshRecipe.Read(bytes,memory,operation.Token);
                return await original.WithPlacementAsync(src,delta,memory,operation.Token).ConfigureAwait(false);
            },operation.Token);
            operation.Token.ThrowIfCancellationRequested();if(current!=generation)return;
            using var checkedRecipe=NativeRigidMeshRecipe.Read(result,memory,operation.Token);
            if((checkedRecipe.Receipt.Placement?.Delta??Vector3.Zero)!=delta)
                throw new InvalidDataException("Validated placement does not match the requested offset.");
            var held=memory.Reserve(result.LongLength,"prepared placed mesh recipe");
            ResetRecipe();retained=held;recipe=result;SetOffset(delta);Describe(delta);
            Status.Text=delta==Vector3.Zero?"Validated. Local offset cleared.":"Validated. Local offset saved in the detached recipe.";
        }
        catch(OperationCanceledException){if(current==generation)Status.Text="Cancelled. Previous recipe remains ready.";}
        catch(Exception error) when(error is not OutOfMemoryException and not StackOverflowException)
        {if(current==generation)Status.Text="Unable to apply placement: "+error.Message+" Previous recipe remains ready.";}
        finally{if(ReferenceEquals(pending,operation))pending=null;busy=false;Refresh();}
    }
    private void SetOffset(Vector3 delta)
    {
        OffsetX.Text=delta.X.ToString("G",CultureInfo.InvariantCulture);OffsetY.Text=delta.Y.ToString("G",CultureInfo.InvariantCulture);
        OffsetZ.Text=delta.Z.ToString("G",CultureInfo.InvariantCulture);
    }
    private void Describe(Vector3 delta)
    {
        Details.Text=$"{preparedVertices:N0} vertices | {preparedTriangles:N0} triangles | {recipe?.Length??0:N0} bytes. "+
            (delta==Vector3.Zero?"No local offset. ":$"Local offset: {delta.X:G}, {delta.Y:G}, {delta.Z:G}. ")+"In-game compatibility not verified.";
    }
    internal async Task PreviewAsync()
    {
        if(busy||archive is not {} src||recipe is not {} bytes||sourceModel is not {} model||budget is not {} memory)return;
        var current=++generation;using var operation=new CancellationTokenSource();pending=operation;busy=true;Refresh();
        Status.Text="Preparing detached native mesh preview…";
        try
        {
            var prepared=await Task.Run(async()=>
            {
                using var package=NativeRigidMeshRecipe.Read(bytes,memory,operation.Token);
                var candidate=await package.ReplayArchiveAsync(src,memory,operation.Token).ConfigureAwait(false);
                var nativePlacement=package.Receipt.Placement==null?null:NativeRigidPlacementProjection.InspectCandidate(candidate,operation.Token);
                return (Candidate:candidate,Placement:nativePlacement);
            },operation.Token);
            var candidate=prepared.Candidate;
            operation.Token.ThrowIfCancellationRequested();
            if(current!=generation)return;
            var original=model.Meshes.Values.Single();
            var geometry=candidate.Mesh.Geometry;
            var part=geometry.Primitives.Single();
            var bounds=part.Bounds??throw new InvalidDataException("Prepared mesh bounds unavailable.");
            if(original.Identity!=candidate.Mesh.OriginalIdentity||original.Geometry.Primitives.Single().Key!=part.Key||
                original.MaterialsByPrimitive?.TryGetValue(part.Key,out var materialId)!=true||
                materialId==null||!model.Materials.TryGetValue(materialId,out var material)||
                !material.PreparationComplete||
                material.Asset.Identity.MemberPath?.EndsWith("/2133/"+candidate.Mesh.OriginalMaterial.Id,StringComparison.Ordinal)!=true)
                throw new InvalidDataException("The exact original material binding is unavailable for preview.");
            var replacement=original with{Geometry=geometry};
            var placement=new RenderOccurrence("detached-mesh/"+replacement.Key,replacement.Identity,replacement.Identity,
                "Detached authored mesh",replacement.Key,Matrix4x4.Identity,bounds,[])
            {
                PlacementOrigin=RenderPlacementOrigin.ModelLocal,
                ModelPlacement=new(replacement.Identity,replacement.GroupIndex),SourceVisibilityKnown=false,SourceVisible=true
            };
            using var backing=memory.Reserve(1L<<20,"detached authored preview");
            using var modelRetention=model.AcquireLease();
            using var preview=new RenderAssetSnapshot(model.Revision,
                new Dictionary<string,RenderMesh>{{replacement.Key,replacement}},[placement],
                new Dictionary<ResourceIdentity,RenderMaterial>{{materialId,material}},bounds,[],[],
                new(0,0,0,1,1,0),model.SourceExtents,memory)
            {
                IncompletePreviewReason="Detached authored replacement only. Not a live scene or installed resource."
            };
            using var placed=prepared.Placement==null?null:NativeRigidPlacementProjection.CreatePreview(preview,prepared.Placement);
            Status.Text=placed==null?"Showing validated detached mesh. The original model is unchanged.":
                "Showing validated catalog-local placement. The original model is unchanged.";
            await PresentPreview(placed??preview,operation.Token);
            if(current==generation)Status.Text="Validated. Ready to save the detached recipe.";
        }
        catch(OperationCanceledException){if(current==generation)Status.Text="Preview cancelled. The recipe remains ready.";}
        catch(Exception error) when(error is not OutOfMemoryException and not StackOverflowException)
        {if(current==generation)Status.Text="Unable to preview mesh: "+error.Message+" The recipe remains ready.";}
        finally{if(ReferenceEquals(pending,operation))pending=null;busy=false;Refresh();}
    }

    private async Task ShowPreviewAsync(RenderAssetSnapshot preview,CancellationToken token)
    {
        using var service=new AssetViewportService();
        await using var view=new AssetModelView();
        view.SetViewportService(service);view.SetBackLabel("Close preview");
        var dialog=new Window{Title=preview.Meshes.Count>1?"Detached mesh project preview":"Detached authored mesh preview",Content=view,Width=800,Height=620,
            MinWidth=460,MinHeight=360,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        if(Window.GetWindow(this) is {} owner)dialog.Owner=owner;
        view.BackRequested+=(_,_)=>dialog.Close();
        using var cancel=token.Register(()=>dialog.Dispatcher.BeginInvoke(new Action(()=>{if(dialog.IsVisible)dialog.Close();})));
        await view.LoadAsync(preview,token);
        view.SetDisplayName("Detached authored mesh • not installed");
        token.ThrowIfCancellationRequested();dialog.ShowDialog();
    }
    internal async Task ExportAsync(string path)
    {
        if(busy||archive is not {} src||recipe is not {} bytes)return;
        var current=++generation;using var operation=new CancellationTokenSource();pending=operation;busy=true;Refresh();
        try
        {
            await Task.Run(()=>WriteNewRecipeAsync(src.SourceRoot,path,bytes,operation.Token),operation.Token);
            if(current==generation)Status.Text="Detached mesh recipe saved.";
        }
        catch(OperationCanceledException){if(current==generation)Status.Text="Cancelled. The prepared recipe is still available.";}
        catch(Exception error) when(error is not OutOfMemoryException and not StackOverflowException)
        {if(current==generation)Status.Text="Unable to save recipe: "+error.Message;}
        finally{if(ReferenceEquals(pending,operation))pending=null;busy=false;Refresh();}
    }

    internal async Task DetachAsync()
    {
        ++generation;pending?.Cancel();try{await Running;}catch{}
        archive=null;catalog=null;mesh=null;budget=null;sourceModel=null;sourceModelLease?.Dispose();sourceModelLease=null;ResetRecipe();ResetProject();preparedVertices=preparedTriangles=0;SetOffset(Vector3.Zero);Status.Text=Details.Text="";Refresh();
    }

    private static async Task WriteNewRecipeAsync(string sourceRoot,string path,byte[] bytes,CancellationToken token,string extension=".dmsh")
    {
        string full=Path.GetFullPath(path);var parent=Directory.GetParent(full);
        if(parent==null||!parent.Exists||!StringComparer.OrdinalIgnoreCase.Equals(Path.GetExtension(full),extension)||
            File.Exists(full)||Directory.Exists(full))throw new InvalidDataException("Choose a new "+extension+" file in an existing folder.");
        string relative=Path.GetRelativePath(Path.GetFullPath(sourceRoot),full);
        if(!Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
            throw new InvalidDataException("Save the recipe outside the installed game.");
        for(var d=parent;d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Save outside redirected folders.");
        token.ThrowIfCancellationRequested();
        string temporary=Path.Combine(parent.FullName,".deviant-mesh-"+Guid.NewGuid().ToString("N")+".tmp");
        bool created=false;
        try
        {
            using(var f=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,8192,FileOptions.Asynchronous))
            {created=true;await f.WriteAsync(bytes,token).ConfigureAwait(false);f.Flush(true);}
            token.ThrowIfCancellationRequested();File.Move(temporary,full,false);created=false;
        }
        finally{if(created)File.Delete(temporary);}
    }
    private void ResetRecipe(){recipe=null;retained?.Dispose();retained=null;}
    private void Refresh()
    {
        Choose.IsEnabled=archive!=null&&!busy;Preview.IsEnabled=recipe!=null&&!busy;Save.IsEnabled=recipe!=null&&!busy;Cancel.IsEnabled=busy;
        ResetPlacement.IsEnabled=ApplyPlacement.IsEnabled=OffsetX.IsEnabled=OffsetY.IsEnabled=OffsetZ.IsEnabled=recipe!=null&&!busy;
        RefreshProject();
    }
}
