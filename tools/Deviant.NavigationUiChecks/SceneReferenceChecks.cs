using System.IO;
using System.Numerics;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Desktop;
using Deviant.Formats.Scenes;

internal static class SceneReferenceChecks
{
    private static void Need(bool value,string reason)
    {if(!value)throw new InvalidDataException(reason);}

    internal static void Verify(CinematicSceneReference? value,GeometryAsset mesh,Matrix4x4 actor,int offset)
    {
        var reference=value??throw new InvalidDataException("No scene reference.");
        var path=reference.Occurrence;
        // Independent stored NODE and catalog composition receipts from the four selected sections.
        var (root,environment,leaf,endpoint,position)=offset switch
        {
            861=>(42847,103,43157,425419,new Vector3(11.114096f,-.003275686f,27.094425f)),
            1159=>(96070,74,97618,253964,new Vector3(-2.6966205f,.5922413f,-8.264046f)),
            2586 or 2955=>(111716,58,112811,398904,new Vector3(-9.025958f,.106892586f,-49.969574f)),
            8124=>(121209,79,123919,336266,new Vector3(13.187205f,135.39967f,-66.766716f)),
            8490=>(121209,79,123919,336242,new Vector3(8.912476f,135.39967f,-68.283554f)),
            _=>throw new InvalidDataException("Unknown fixture")
        };
        Need(path.Scene.Ordinal==root&&reference.Environment.Ordinal==root&&
            reference.Environment.MemberPath!.EndsWith($"/2202/{environment}",StringComparison.Ordinal)&&
            path.InstancePath.Count==2&&path.Node.Ordinal==leaf&&path.Node.MemberPath!.EndsWith($"/2002/{endpoint}",StringComparison.Ordinal)&&
            reference.SectionExtents.Count>0&&reference.SectionExtents.All(e=>e.PayloadSha256?.Length==64)&&
            !string.IsNullOrWhiteSpace(reference.CatalogName)&&path.StoredWorld.Translation==position,"wrong section, node or world");
        var expected=offset!=1159;
        Need(reference.RootAligned==expected&&reference.MaximumRestError<.0001f&&
            reference.RestTransforms.Count==mesh.Primitives.Count,"scene agreement");
        var nodes=mesh.Nodes.ToDictionary(n=>n.Key);
        float maximum=0;
        foreach(var part in mesh.Primitives)
        {
            var n=nodes.Values.Single(node=>node.PrimitiveKeys.Contains(part.Key));
            var chain=new List<Matrix4x4>();
            while(n.ParentKey!=null)
            {
                Need(SceneTransformMath.TryRead(n.Transform!,out var local),"local transform");
                chain.Add(local);n=nodes[n.ParentKey];
            }
            Need(n.Source.Owner==path.Node,"wrong object root");
            var world=reference.RestTransforms[part.Key];
            foreach(var vertex in part.Positions)
            {
                var p=vertex;
                foreach(var local in chain)p=Vector3.Transform(p,local);
                p=Vector3.Transform(p,path.StoredWorld);
                maximum=Math.Max(maximum,Vector3.Distance(p,Vector3.Transform(vertex,world)));
            }
        }
        Need(maximum<.0001f,"incorrect object-to-scene vertex placement");
        Need(reference.TryRelativeToObject(path.Revision,path.Scene,actor,out var relative)==expected,"actor admission");
        var text=ScenePoseDescription.Describe(reference,actor,true);
        Need(text.Contains("scene rest pose")&&text.Contains("Actor in object axes")==expected&&
            text.Contains("Absolute clip origin differs")==!expected,"scene and clip status disagree");
        if(expected)
        {
            Need(Matrix4x4.Invert(path.StoredWorld,out var inverse),"anchor is singular");
            var probe=Matrix4x4.CreateRotationZ(.73f)*Matrix4x4.CreateTranslation(2,3,4);
            Need(reference.TryRelativeToObject(path.Revision,path.Scene,probe,out var projected)&&
                Vector3.Distance(projected.Translation,(inverse*probe).Translation)>.01f&&
                Vector3.Distance(Vector3.Transform(projected.Translation,path.StoredWorld),probe.Translation)<.0001f,
                "noncommuting root transform order");
            foreach(var point in new[]{Vector3.Zero,Vector3.UnitX,Vector3.UnitY,Vector3.UnitZ,new Vector3(1,2,3)})
                Need(Vector3.Distance(Vector3.Transform(Vector3.Transform(point,relative),path.StoredWorld),
                    Vector3.Transform(point,actor))<.0001f,"relative axes did not round trip");
        }
        else Need(relative==default&&reference.RootDisplacement.Length() is >.42f and <.44f,"absolute override moved");
        Need(!reference.TryRelativeToObject(new(path.Revision.IndexContentId,"stale"),path.Scene,actor,out _)&&
            !reference.TryRelativeToObject(path.Revision,path.Scene with{Ordinal=root+1},actor,out _)&&
            !reference.TryRelativeToObject(path.Revision,path.Scene,Matrix4x4.CreateScale(2),out _)&&
            !reference.TryRelativeToObject(path.Revision,path.Scene,actor with{M31=float.NaN},out _)&&
            !reference.TryRelativeToObject(path.Revision,path.Scene,actor with{M14=1},out _),"foreign or invalid projection");
        Console.WriteLine($"REFERENCE {offset} {reference.CatalogName} anchor={reference.MaximumRootError:R} rest={reference.MaximumRestError:R} "+
            $"vertices={mesh.Primitives.Sum(p=>p.Positions.Count)} error={maximum:R} originOffset={reference.RootDisplacement.Length():R} actorMatch={expected}");
    }
}
