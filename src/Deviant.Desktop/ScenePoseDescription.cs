using System.Globalization;
using System.Numerics;
using Deviant.Browser;

namespace Deviant.Desktop;

internal static class ScenePoseDescription
{
    internal static string Catalog(CinematicSceneReference reference)
    {
        var name=reference.CatalogName;
        return name.Any(char.IsLower)?name:
            CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.Replace('_',' ').ToLowerInvariant());
    }

    internal static string Describe(CinematicSceneReference reference,Matrix4x4 actor,bool rest)
    {
        string mode=rest?"Object at scene rest pose":"Object at clip pose";
        string relation;
        if(reference.TryRelativeToObject(reference.Occurrence.Revision,reference.Occurrence.Scene,actor,out var relative))
        {
            var p=relative.Translation;
            relation=FormattableString.Invariant($"Clip and scene roots match · Actor in object axes ({p.X:0.###}, {p.Y:0.###}, {p.Z:0.###})");
        }
        else if(!reference.RootAligned)
            relation=FormattableString.Invariant($"Absolute clip origin differs from the scene by {reference.RootDisplacement.Length():0.###} source units");
        else relation="Actor coordinates unavailable";
        return $"{Catalog(reference)} · {mode} · {relation}. Stored estimate only.";
    }
}
