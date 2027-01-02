using System.Diagnostics;
using System.Text;

namespace Deviant.Export.Models;

/// <summary>Optional trusted local Blender adapter for authored FBX geometry. It does not
/// run game processes, load retail assets or use external conversion services. The output
/// must still pass the independent sealed GLB importer and native recipe checks.</summary>
public static class AuthoredFbxConverter
{
    public const int MaximumInputBytes=16<<20;
    private const string Script="""
import pathlib, sys, bpy
root=pathlib.Path(sys.argv[sys.argv.index("--")+1])
bpy.ops.wm.read_factory_settings(use_empty=True)
result=bpy.ops.import_scene.fbx(filepath=str(root/"source.fbx"),
    use_image_search=False, use_anim=False, ignore_leaf_bones=True)
if "FINISHED" not in result: raise RuntimeError("FBX import failed")
objects=list(bpy.context.scene.objects)
meshes=[o for o in objects if o.type=="MESH"]
if not meshes or len(objects)>2048 or len(meshes)>256: raise RuntimeError("Static mesh object limit")
if any(o.type=="ARMATURE" for o in objects): raise RuntimeError("Armatures are not supported")
if any(o.data.shape_keys is not None or o.animation_data is not None for o in meshes):
    raise RuntimeError("Animated or morph geometry is not supported")
if sum(len(o.data.vertices) for o in meshes)>1000000 or sum(len(o.data.polygons) for o in meshes)>1000000:
    raise RuntimeError("Static mesh geometry limit")
bpy.ops.object.select_all(action="DESELECT")
for obj in objects:
    if obj.type in {"MESH","EMPTY"}: obj.select_set(True)
result=bpy.ops.export_scene.gltf(filepath=str(root/"authored.glb"), export_format="GLB",
    use_selection=True, export_apply=False, export_animations=False, export_yup=True,
    export_normals=True, export_texcoords=True, export_materials="NONE")
if "FINISHED" not in result: raise RuntimeError("GLB export failed")
print("DEVIANT_STATIC_FBX_OK", bpy.app.version_string)
""";

    public static async Task<byte[]> ConvertAsync(string blenderExecutable,ReadOnlyMemory<byte> fbx,
        FbxExportMemoryReservation reserve,CancellationToken token=default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(blenderExecutable);ArgumentNullException.ThrowIfNull(reserve);
        token.ThrowIfCancellationRequested();
        if(fbx.Length is <32 or >MaximumInputBytes)throw new InvalidDataException("Authored FBX input size limit.");
        string blender=Path.GetFullPath(blenderExecutable);
        if(!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(blender),"blender.exe")||!File.Exists(blender)||
            new FileInfo(blender).Length<1<<20)throw new InvalidDataException("Choose your trusted local Blender executable.");
        using var held=reserve(checked(2L*fbx.Length+AuthoredStaticMeshImporter.MaximumInputBytes+(1L<<20)),"local authored FBX converter");
        var directory=Directory.CreateTempSubdirectory("Deviant-authored-fbx-");
        try
        {
            string source=Path.Combine(directory.FullName,"source.fbx"),output=Path.Combine(directory.FullName,"authored.glb");
            using(var file=new FileStream(source,FileMode.CreateNew,FileAccess.Write,FileShare.None,8192,true))
                await file.WriteAsync(fbx,token).ConfigureAwait(false);
            var start=new ProcessStartInfo(blender){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,
                RedirectStandardError=true,WorkingDirectory=directory.FullName};
            foreach(string item in new[]{"--background","--factory-startup","--disable-autoexec","--python-exit-code","17",
                "--python-expr",Script,"--",directory.FullName})start.ArgumentList.Add(item);
            start.Environment["BLENDER_USER_CONFIG"]=Path.Combine(directory.FullName,"config");
            start.Environment["BLENDER_USER_SCRIPTS"]=Path.Combine(directory.FullName,"scripts");
            using var process=Process.Start(start)??throw new InvalidDataException("Could not launch local Blender.");
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(TimeSpan.FromSeconds(60));
            var stdout=DrainAsync(process.StandardOutput);
            var stderr=DrainAsync(process.StandardError);
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                string log=await stdout.ConfigureAwait(false),errors=await stderr.ConfigureAwait(false);
                if(process.ExitCode!=0||!log.Contains("DEVIANT_STATIC_FBX_OK",StringComparison.Ordinal)||!File.Exists(output))
                    throw new InvalidDataException("Local Blender could not convert the static FBX. "+LastLine(errors.Length>0?errors:log));
                var info=new FileInfo(output);
                if(info.Length is <28 or >AuthoredStaticMeshImporter.MaximumInputBytes)
                    throw new InvalidDataException("Converted GLB exceeds the supported bound.");
                byte[] bytes=await File.ReadAllBytesAsync(output,token).ConfigureAwait(false);
                if(bytes.LongLength!=info.Length||!bytes.AsSpan(0,4).SequenceEqual("glTF"u8))
                    throw new InvalidDataException("Blender did not produce a complete sealed GLB.");
                token.ThrowIfCancellationRequested();return bytes;
            }
            catch(OperationCanceledException)
            {
                if(!process.HasExited)
                {
                    try{process.Kill(entireProcessTree:true);}catch(InvalidOperationException){}
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                await Task.WhenAll(stdout,stderr).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw new InvalidDataException("Local Blender conversion timed out.");
            }
        }
        finally
        {
            // Only a newly generated private scratch directory owned by this call is removed.
            directory.Delete(recursive:true);
        }
    }
    private static async Task<string> DrainAsync(StreamReader stream)
    {
        var result=new StringBuilder();char[] buffer=new char[4096];int n;
        while((n=await stream.ReadAsync(buffer).ConfigureAwait(false))>0)
        {
            result.Append(buffer,0,n);
            if(result.Length>32768)result.Remove(0,result.Length-32768);
        }
        return result.ToString();
    }
    private static string LastLine(string text)
    {
        string line=text.Split('\n',StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim()??"";
        return line[..Math.Min(200,line.Length)];
    }
}
