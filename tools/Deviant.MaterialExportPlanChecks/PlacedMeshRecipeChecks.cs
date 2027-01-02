using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;

internal static class PlacedMeshRecipeChecks
{
    private static void Need(bool v,string text){if(!v)throw new InvalidDataException(text);}
    internal static async Task RunAsync(string index,string recipePath)
    {
        var budget=new AssetMemoryBudget(512L<<20);using var timer=new CancellationTokenSource(TimeSpan.FromMinutes(2));var token=timer.Token;
        var snapshot=await new ArchiveReader().OpenAsync(index,cancellationToken:token);
        byte[] original=File.ReadAllBytes(recipePath);
        using(var recipe=NativeRigidMeshRecipe.Read(original,budget,token))
        {
            int version=recipe.Receipt.Version;Need(version is 1 or 2,"Expected original recipe version.");
            var baseCandidate=await recipe.ReplayArchiveAsync(snapshot,budget,token);
            var before=NativeRigidPlacementProjection.InspectCandidate(baseCandidate,token);
            var delta=new Vector3(.4f,.3f,.2f);
            byte[] placedBytes=await recipe.WithPlacementAsync(snapshot,delta,budget,token);
            using var placed=NativeRigidMeshRecipe.Read(placedBytes,budget,token);
            Need(placed.Receipt.Version==3&&placed.Receipt.Placement is {MeshRecipeVersion:var v,NodeId:15005}&&v==version&&
                placed.Receipt.Placement.Delta==delta&&placed.AuthoredGlb.Span.SequenceEqual(recipe.AuthoredGlb.Span),
                "Placed portable receipt differs.");
            var moved=await placed.ReplayArchiveAsync(snapshot,budget,token);
            var after=NativeRigidPlacementProjection.InspectCandidate(moved,token);
            Need(after.Node==before.Node&&after.Entity==before.Entity&&after.CatalogWorld.Translation-before.CatalogWorld.Translation==delta&&
                moved.Mesh.GpuPackageBytes.Span.SequenceEqual(baseCandidate.Mesh.GpuPackageBytes.Span),"Placed v3 native replay differs.");
            var standalone=await NativeRigidArchivePreview.CreateAsync(snapshot,placed,budget,token);
            var expected=await NativeRigidArchivePreview.CreatePlacedAsync(snapshot,recipe,before.Node,delta,budget,token);
            Need(standalone.ContainerSha256==moved.StoredSha256&&standalone.ContainerSha256==expected.ContainerSha256&&
                standalone.IndexSha256==expected.IndexSha256&&standalone.VolumeSha256==expected.VolumeSha256&&!standalone.CanRegisterLive,
                "Placed portable recipe did not reconstruct exact detached archive.");
            var reset=await placed.WithPlacementAsync(snapshot,Vector3.Zero,budget,token);
            Need(reset.AsSpan().SequenceEqual(original),"Zero placement did not restore exact original mesh recipe bytes.");
            var second=new Vector3(-.2f,.1f,.6f);
            using var changed=NativeRigidMeshRecipe.Read(await placed.WithPlacementAsync(snapshot,second,budget,token),budget,token);
            var secondCandidate=await changed.ReplayArchiveAsync(snapshot,budget,token);
            var secondPlacement=NativeRigidPlacementProjection.InspectCandidate(secondCandidate,token);
            Need(secondPlacement.CatalogWorld.Translation-before.CatalogWorld.Translation==second,"Offset accumulated rather than changing absolute draft.");
            // Future/custom fields in both manifest and placement object survive edits to known values.
            using var json=JsonDocument.Parse(placed.Manifest);
            using var stream=new MemoryStream();
            using(var writer=new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach(var prop in json.RootElement.EnumerateObject())
                {
                    if(prop.Name!="Placement"){prop.WriteTo(writer);continue;}
                    writer.WritePropertyName("Placement");writer.WriteStartObject();
                    foreach(var item in prop.Value.EnumerateObject())item.WriteTo(writer);
                    writer.WriteString("FutureNested","keep");writer.WriteEndObject();
                }
                writer.WriteString("FutureTop","retained");writer.WriteEndObject();writer.Flush();
            }
            byte[] expanded=Wire(stream.ToArray(),placed.AuthoredGlb.Span,3);
            using var unknown=NativeRigidMeshRecipe.Read(expanded,budget,token);
            using var reedited=NativeRigidMeshRecipe.Read(await unknown.WithPlacementAsync(snapshot,second,budget,token),budget,token);
            using var retained=JsonDocument.Parse(reedited.Manifest);
            Need(retained.RootElement.GetProperty("FutureTop").GetString()=="retained"&&
                retained.RootElement.GetProperty("Placement").GetProperty("FutureNested").GetString()=="keep","Unfamiliar additive placement metadata lost.");
            try{await placed.WithPlacementAsync(snapshot,new(float.NaN,0,0),budget,token);throw new Exception("Nonfinite placement accepted.");}
            catch(InvalidDataException){}
            try{await NativeRigidArchivePreview.CreatePlacedAsync(snapshot,placed,before.Node,delta,budget,token);throw new Exception("Duplicate placement override accepted.");}
            catch(InvalidDataException){}
            try{await NativeRigidMeshRecipe.CreateVerifiedAsync(snapshot,placed.Receipt with{Placement=placed.Receipt.Placement! with{OriginalNodeSha256=new string('0',64)}},placed.AuthoredGlb,budget,token);throw new Exception("Stale node digest accepted.");}
            catch(InvalidDataException){}
            Console.WriteLine($"PASS PLACED V{version}->V3 {placedBytes.Length} bytes, exact restored V{version} wire, native={moved.StoredSha256}, actual entity NODE={after.Node.MemberPath}, offset={after.CatalogWorld.Translation}; additive metadata and absolute edit retained.");
        }
        Need(budget.UsedBytes==0,"Placed recipe budget leaked.");
        static byte[] Wire(byte[] json,ReadOnlySpan<byte> body,int version)
        {
            byte[] b=new byte[80+json.Length+body.Length];
            "DMSHRCP3"u8.CopyTo(b);b[7]=(byte)('0'+version);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8),json.Length);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(12),body.Length);
            SHA256.HashData(json).CopyTo(b,16);SHA256.HashData(body).CopyTo(b,48);
            json.CopyTo(b,80);body.CopyTo(b.AsSpan(80+json.Length));return b;
        }
    }
}
