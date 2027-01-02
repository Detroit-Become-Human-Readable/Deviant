using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;

namespace Deviant.Desktop;

internal sealed partial class NativeMeshRecipePanel
{
    internal readonly Expander ProjectSection=new(){Header="Multiple mesh replacements",Margin=new Thickness(0,12,0,0)};
    internal readonly Button CombineProject=new(){Content="Combine saved mesh recipes",Margin=new Thickness(0,3,0,3)};
    internal readonly Button OpenProject=new(){Content="Open mesh project",Margin=new Thickness(0,3,0,3)};
    internal readonly Button PreviewProject=new(){Content="Preview meshes together",Margin=new Thickness(0,3,0,3)};
    internal readonly Button SaveProject=new(){Content="Save mesh project",Margin=new Thickness(0,3,0,3)};
    internal readonly TextBlock ProjectStatus=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,0)};
    internal Func<IReadOnlyList<string>?> ChooseProjectRecipes{get;set;}=()=>null;
    internal Func<string?> ChooseProjectInput{get;set;}=()=>null;
    internal Func<string?> ChooseProjectOutput{get;set;}=()=>null;
    private byte[]? projectWire;
    private IDisposable? projectRetention;
    internal bool HasProject=>projectWire!=null;

    private void AddProjectControls(StackPanel stack)
    {
        var projectStack=new StackPanel{Margin=new Thickness(4)};
        projectStack.Children.Add(new TextBlock{Text="Combine two or more saved .dmsh files from the same native container. Saved local offsets are retained. The original game is unchanged.",TextWrapping=TextWrapping.Wrap});
        foreach(var button in new[]{CombineProject,OpenProject,PreviewProject,SaveProject})projectStack.Children.Add(button);
        projectStack.Children.Add(ProjectStatus);ProjectSection.Content=projectStack;stack.Children.Add(ProjectSection);
        AutomationProperties.SetLiveSetting(ProjectStatus,AutomationLiveSetting.Polite);
        ChooseProjectRecipes=()=>
        {
            var dialog=new OpenFileDialog{Title="Choose mesh recipes from this container",Multiselect=true,CheckFileExists=true,Filter="Deviant mesh recipe|*.dmsh"};
            return dialog.ShowDialog(Window.GetWindow(this))==true?dialog.FileNames:null;
        };
        ChooseProjectInput=()=>
        {
            var dialog=new OpenFileDialog{Title="Open mesh project",CheckFileExists=true,Filter="Deviant mesh project|*.dmproj"};
            return dialog.ShowDialog(Window.GetWindow(this))==true?dialog.FileName:null;
        };
        ChooseProjectOutput=()=>
        {
            var dialog=new SaveFileDialog{Title="Save mesh project",Filter="Deviant mesh project|*.dmproj",DefaultExt=".dmproj",AddExtension=true,
                FileName="mesh-project.dmproj",CheckPathExists=true,OverwritePrompt=false};
            return dialog.ShowDialog(Window.GetWindow(this))==true?dialog.FileName:null;
        };
        CombineProject.Click+=(_,_)=>{var paths=ChooseProjectRecipes();if(paths!=null)Running=PrepareProjectAsync(paths,false);};
        OpenProject.Click+=(_,_)=>{var path=ChooseProjectInput();if(path!=null)Running=PrepareProjectAsync([path],true);};
        PreviewProject.Click+=(_,_)=>Running=PreviewMeshProjectAsync();
        SaveProject.Click+=(_,_)=>{var path=ChooseProjectOutput();if(path!=null)Running=SaveMeshProjectAsync(path);};
    }

    internal async Task PrepareProjectAsync(IReadOnlyList<string> paths,bool reopen)
    {
        if(busy||archive is not {} src||catalog is not {} owner||mesh is not {} member||budget is not {} memory)return;
        var current=++generation;using var operation=new CancellationTokenSource();pending=operation;busy=true;Refresh();
        ProjectStatus.Text=reopen?"Verifying the saved mesh project.":"Verifying all selected recipes.";
        try
        {
            var prepared=await Task.Run(async()=>
            {
                if(reopen?paths.Count!=1:paths.Count is <2 or >16)throw new InvalidDataException("Select two to sixteen recipe files or one project.");
                var inputs=new List<ReadOnlyMemory<byte>>();
                var held=new List<IDisposable>();long total=0;
                try
                {
                    foreach(var path in paths)
                    {
                        var expectedExtension=reopen?".dmproj":".dmsh";
                        if(!StringComparer.OrdinalIgnoreCase.Equals(Path.GetExtension(path),expectedExtension))
                            throw new InvalidDataException("Select "+expectedExtension+" files.");
                        var info=new FileInfo(path);
                        if(info.Length<80||info.Length>(reopen?NativeRigidMeshProject.MaximumBytes:17L<<20))
                            throw new InvalidDataException("Project input exceeds its size limit.");
                        total=checked(total+info.Length);
                        if(total>NativeRigidMeshProject.MaximumBytes)throw new InvalidDataException("Combined recipe size exceeds the project limit.");
                        held.Add(memory.Reserve(info.Length,"mesh project input"));
                        byte[] bytes=await File.ReadAllBytesAsync(path,operation.Token).ConfigureAwait(false);
                        if(bytes.LongLength!=info.Length)throw new InvalidDataException("Project input changed while reading.");
                        inputs.Add(bytes);
                    }
                    byte[] wire=reopen?inputs[0].ToArray():await NativeRigidMeshProject.CreateVerifiedAsync(src,inputs,memory,operation.Token).ConfigureAwait(false);
                    using var project=NativeRigidMeshProject.Read(wire,memory,operation.Token);
                    var receipts=project.Receipts;
                    if(receipts.Any(r=>r.IndexContentId!=src.IndexContentId||r.CatalogOrdinal!=owner.Ordinal||r.ContainerOrdinal!=member.Ordinal))
                        throw new InvalidDataException("Project does not belong to the selected native container.");
                    if(reopen)_=await project.ReplayAsync(src,memory,operation.Token).ConfigureAwait(false);
                    return (Wire:wire,Count:receipts.Count);
                }
                finally{foreach(var reservation in held)reservation.Dispose();}
            },operation.Token);
            operation.Token.ThrowIfCancellationRequested();if(current!=generation)return;
            var retention=memory.Reserve(prepared.Wire.LongLength,"prepared mesh project");
            ResetProject();projectRetention=retention;projectWire=prepared.Wire;
            ProjectStatus.Text=$"Validated {prepared.Count} mesh replacements. Ready to preview or save. Not installed.";
        }
        catch(OperationCanceledException){if(current==generation)ProjectStatus.Text="Cancelled."+(HasProject?" Previous project remains ready.":"");}
        catch(Exception error) when(error is not OutOfMemoryException and not StackOverflowException)
        {if(current==generation)ProjectStatus.Text="Unable to prepare project: "+error.Message+(HasProject?" Previous project remains ready.":"");}
        finally{if(ReferenceEquals(pending,operation))pending=null;busy=false;Refresh();}
    }

    internal async Task SaveMeshProjectAsync(string path)
    {
        if(busy||archive is not {} source||projectWire is not {} bytes)return;
        var current=++generation;using var operation=new CancellationTokenSource();pending=operation;busy=true;Refresh();
        try
        {
            await Task.Run(()=>WriteNewRecipeAsync(source.SourceRoot,path,bytes,operation.Token,".dmproj"),operation.Token);
            if(current==generation)ProjectStatus.Text="Detached mesh project saved.";
        }
        catch(OperationCanceledException){if(current==generation)ProjectStatus.Text="Cancelled. Project remains ready.";}
        catch(Exception error) when(error is not OutOfMemoryException and not StackOverflowException)
        {if(current==generation)ProjectStatus.Text="Unable to save project: "+error.Message;}
        finally{if(ReferenceEquals(pending,operation))pending=null;busy=false;Refresh();}
    }

    internal async Task PreviewMeshProjectAsync()
    {
        if(busy||archive is not {} source||projectWire is not {} wire||budget is not {} memory)return;
        var current=++generation;using var operation=new CancellationTokenSource();pending=operation;busy=true;Refresh();
        ProjectStatus.Text="Preparing the native mesh project preview.";
        string? scratch=null;var createdFiles=new List<string>();
        try
        {
            var prepared=await Task.Run(async()=>
            {
                using var project=NativeRigidMeshProject.Read(wire,memory,operation.Token);
                return (Bundle:await project.ReplayAsync(source,memory,operation.Token).ConfigureAwait(false),Receipts:project.Receipts.ToArray());
            },operation.Token);
            operation.Token.ThrowIfCancellationRequested();if(current!=generation)return;
            // Small local scratch archive, never registered in the game. Hold all resources
            // through the preview's lifetime, and remove only the three files we create.
            var root=new DirectoryInfo(Path.GetFullPath(Path.GetTempPath()));
            for(var d=root;d!=null;d=d.Parent)if((d.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("Preview needs a non-redirected temporary folder.");
            var proposed=Path.Combine(root.FullName,"deviant-mesh-project-"+Guid.NewGuid().ToString("N"));
            if(Directory.Exists(proposed)||File.Exists(proposed))throw new IOException("Preview folder already exists.");
            var relative=Path.GetRelativePath(source.SourceRoot,proposed);
            if(!Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                throw new InvalidDataException("The preview folder must remain outside the installed game.");
            Directory.CreateDirectory(proposed);scratch=proposed;
            var bundle=prepared.Bundle;
            foreach(var (name,bytes) in new[]{("preview.idx",bundle.Index),("preview.dat",bundle.Volume),("preview.dep",bundle.Dependencies)})
            {
                string path=Path.Combine(scratch,name);
                using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,8192,FileOptions.Asynchronous);createdFiles.Add(path);
                await file.WriteAsync(bytes,operation.Token);file.Flush(true);
            }
            var preview=await new ArchiveReader().OpenAsync(Path.Combine(scratch,"preview.idx"),cancellationToken:operation.Token);
            var revision=new SourceRevision(preview.IndexContentId,preview.PhysicalSourceStamp);
            await using(var refs=new CatalogReferenceProvider(preview,memory))
            await using(var catalogs=new TextureCatalogSession(preview,revision,referenceProvider:refs))
            using(var pause=catalogs.PauseBackgroundDiscovery())
            await using(var textures=new NativeTextureSession(catalogs))
            using(var native=await NativeContainerLease.OpenMetadataAsync(preview,new(preview.IndexContentId,1),memory,operation.Token))
            {
                var selections=prepared.Receipts.Select(r=>r.NativeMeshId).Select(id=>new NativeModelSelection(native.Directory.Objects.Single(f=>f.NativeType==2130&&f.NativeId==id).Identity,0)).ToArray();
                using var rendered=await new NativeModelSession(textures,memory).LoadSnapshotAsync(native,new(preview.IndexContentId,0),selections,token:operation.Token);
                if(rendered.Meshes.Count!=selections.Length||rendered.Materials.Values.Any(m=>!m.PreparationComplete))
                    throw new InvalidDataException("Not every selected mesh and material could be prepared.");
                using var placed=prepared.Receipts.Any(r=>r.Placement!=null)?
                    NativeRigidPlacementProjection.CreateBatchPreview(rendered,native.Directory,prepared.Receipts,native.SourceExtents,operation.Token):null;
                ProjectStatus.Text=placed!=null?
                    "Showing validated catalog-local native placements; not installed in the game.":
                    "Showing all validated meshes in model-local coordinates; not installed in the game.";
                await PresentPreview(placed??rendered,operation.Token);
            }
            if(current==generation)ProjectStatus.Text="Validated project remains ready to save.";
        }
        catch(OperationCanceledException){if(current==generation)ProjectStatus.Text="Preview cancelled. Project remains ready.";}
        catch(Exception error) when(error is not OutOfMemoryException and not StackOverflowException)
        {if(current==generation)ProjectStatus.Text="Unable to preview project: "+error.Message+" Project remains ready.";}
        finally
        {
            if(scratch!=null)
            {
                try
                {
                    if((File.GetAttributes(scratch)&FileAttributes.ReparsePoint)==0)
                    {
                        foreach(var path in createdFiles)
                        {
                            if(File.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)==0)File.Delete(path);
                        }
                        Directory.Delete(scratch,false);
                    }
                }
                catch(IOException){if(current==generation)ProjectStatus.Text+=" Temporary preview could not be fully cleaned up.";}
                catch(UnauthorizedAccessException){if(current==generation)ProjectStatus.Text+=" Temporary preview could not be fully cleaned up.";}
            }
            if(ReferenceEquals(pending,operation))pending=null;busy=false;Refresh();
        }
    }

    private void RefreshProject()
    {
        CombineProject.IsEnabled=OpenProject.IsEnabled=archive!=null&&!busy;
        PreviewProject.IsEnabled=SaveProject.IsEnabled=HasProject&&!busy;
    }
    private void ResetProject(){projectWire=null;projectRetention?.Dispose();projectRetention=null;ProjectStatus.Text="";}
}
