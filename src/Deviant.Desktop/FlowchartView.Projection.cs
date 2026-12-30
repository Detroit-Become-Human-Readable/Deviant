using System.IO;using System.Windows.Media;using System.Windows.Media.Imaging;using Deviant.Formats.Textures;
using System.Globalization;
using System.Text.Json;
using Deviant.Formats.Narrative;

namespace Deviant.Desktop;

internal sealed record FlowchartRenderProjection(string Session,string Json,IReadOnlyList<string> NodeIds,
    IReadOnlyDictionary<string,FlowchartPlacement> Placements, IReadOnlyList<FlowchartMenuNode> NestedChoices);

/// <summary>Read-only display projection from qualified authored menu data. Never generates absent positions or status.</summary>
internal static class FlowchartProjection
{
    internal static FlowchartRenderProjection Build(FlowchartMenuDocument current,
        IReadOnlyDictionary<string,string> labels,IReadOnlyDictionary<string,string> imageHashes,string? selectedId=null,string? priorSession=null,IReadOnlySet<string>? imageFailures=null,
        bool showHiddenNodes=false)
    {
        var placements=FlowchartNativeLayout.Resolve(current,labels);
        var positioned=current.Nodes.Where(n=>placements.ContainsKey(n.Id)).ToArray();
        var nodes=positioned.Select(n=>
        {
            var p=placements[n.Id];
            return new
            {
                id=n.Id,parentId=n.Parent,x=p.X,y=p.Y,rawX=p.RawX,rawY=p.RawY,rawZ=p.RawZ,nativeCenterX=p.CenterX,nativeCenterY=p.CenterY,
                label=DisplayLabel(current,n,labels),localized=n.LocalizationKey is null||labels.ContainsKey(n.LocalizationKey),labelOrigin=LabelOrigin(n,labels),
                kind=Friendly(n.Type),variant=n.Type=="checkpoint"?"checkpoint":n.Type=="sandbox"?"group":"event",
                width=p.Width,height=p.Height,anchorWidth=p.AnchorWidth,anchorHeight=p.AnchorHeight,imageExpected=n.ThumbnailStatus!=FlowchartThumbnailStatus.NotApplicable,image=Image(n,imageHashes),imageState=Image(n,imageHashes) is not null?"loaded":n.ThumbnailStatus==FlowchartThumbnailStatus.Exact?(imageFailures?.Contains(n.Id)==true?"failed":"deferred"):"unavailable"
            };
        }).ToArray();
        var session=priorSession??Guid.NewGuid().ToString("N");
        // A nested row can own a real link without having an independent position.
        // Its parent supplies only the card. Never convert parent or state references to links.
        var parents=positioned.Where(n=>n.Type=="choice").Select(n=>n.Id).ToHashSet(StringComparer.Ordinal);
        var children=showHiddenNodes ? current.Nodes.Where(n=>n.Type=="subchoice" && !n.HasAuthoredPosition &&
            n.Parent is not null && parents.Contains(n.Parent)).ToArray() : Array.Empty<FlowchartMenuNode>();
        var selectable=positioned.Concat(children).Select(n=>n.Id).ToArray();
        var ids=selectable.ToHashSet(StringComparer.Ordinal);
        var edges=current.Links.Select((l,i)=>(l,i)).Where(x=>ids.Contains(x.l.Origin)&&ids.Contains(x.l.Target))
            .Select(x=>new{id=$"link-{x.i}",source=x.l.Origin,target=x.l.Target,sourceSide=x.l.OriginPoint,targetSide=x.l.TargetPoint,
                offsetOrigin=x.l.OffsetOrigin,offsetTarget=x.l.OffsetTarget,anchors=x.l.Authored.Attributes.GetValueOrDefault("anchors")}).ToArray();
        var selection=selectedId is not null && ids.Contains(selectedId) ? selectedId : null;
        var linked=children.Length==0?null:current.Links.SelectMany(l=>new[]{l.Origin,l.Target}).ToHashSet(StringComparer.Ordinal);
        var json=children.Length==0
            ? JsonSerializer.Serialize(new{version=1,type="graph",session,nodes,edges,selectedId=selection})
            : JsonSerializer.Serialize(new{version=1,type="graph",session,nodes,edges,selectedId=selection,
                choices=children.Select(n=>new{id=n.Id,parentId=n.Parent,label=Label(n,labels),variable=n.Variable,hasStoryLink=linked!.Contains(n.Id)})});
        return new(session,json,selectable,placements,children);
    }
    private static string? Image(FlowchartMenuNode node,IReadOnlyDictionary<string,string> hashes)
    {
        if(node.ThumbnailStatus!=FlowchartThumbnailStatus.Exact||node.ThumbnailBinding is null||
            !hashes.TryGetValue(node.Id,out string? hash)||hash.Length!=64||hash.Any(c=>!char.IsAsciiHexDigitLower(c)))return null;
        return "https://deviant-flowchart.invalid/thumb/"+hash;
    }
    internal static byte[] EncodePng(FlowchartThumbnailPreview preview)
    {
        if(preview.Width is < 1 or > 512||preview.Height is < 1 or > 512||preview.Rgba8.Length!=checked(preview.Width*preview.Height*4))
            throw new InvalidDataException("Invalid preview dimensions.");
        var rgba=preview.Rgba8.ToArray();
        for(int i=0;i<rgba.Length;i+=4)(rgba[i],rgba[i+2])=(rgba[i+2],rgba[i]);
        var bitmap=BitmapSource.Create(preview.Width,preview.Height,96,96,PixelFormats.Bgra32,null,rgba,preview.Width*4);
        bitmap.Freeze();var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output=new MemoryStream();encoder.Save(output);
        if(output.Length>512*1024)throw new InvalidDataException("Preview PNG exceeds memory cap.");
        return output.ToArray();
    }
    internal static string? ChooseLanguage(IReadOnlyList<string> available,string? explicitCode,CultureInfo locale)
    {
        if(explicitCode is not null&&available.Contains(explicitCode,StringComparer.Ordinal))return explicitCode;
        // Detroit normalizes its stored language keys to uppercase ISO-like three-letter
        // codes (JAP -> JPN). Never substitute another language if the locale is absent.
        string code=locale.ThreeLetterISOLanguageName.ToUpperInvariant();
        return available.Contains(code,StringComparer.Ordinal)?code:null;
    }
    internal static bool CanAcceptLocalizationGeneration(bool complete,string? metadataId) =>
        complete&&!string.IsNullOrWhiteSpace(metadataId);
    internal static string? ResolveExactLabel(string key,string language,long total,
        IEnumerable<(string? Key,string Language,string? Text,bool Complete)> rows)
    {
        var values=rows.ToArray();if(values.LongLength!=total)return null;
        var texts=values.Where(r=>r.Complete&&r.Key==key&&r.Language==language&&!string.IsNullOrWhiteSpace(r.Text))
            .Select(r=>r.Text!).Distinct(StringComparer.Ordinal).ToArray();
        return texts.Length==1?texts[0]:null;
    }
    internal static string Label(FlowchartMenuNode node,IReadOnlyDictionary<string,string> labels)
    {
        if(node.LocalizationKey is { } key&&labels.TryGetValue(key,out string? localized))return FormatDisplayText(localized);
        if(!string.IsNullOrWhiteSpace(node.Label))return Friendly(node.Label);
        if(!string.IsNullOrWhiteSpace(node.Variable))return Friendly(node.Variable);
        return Friendly(node.Type)+" • "+node.Id;
    }
    internal static string FormatDisplayText(string value)=>value.Replace("<QD_BR>","\n",StringComparison.Ordinal);
    internal static string DisplayLabel(FlowchartMenuDocument chart,FlowchartMenuNode node,IReadOnlyDictionary<string,string> labels)
    {
        if(node.Type=="choice"&&LabelOrigin(node,labels)=="identifier")
        {
            int count=chart.Nodes.Count(n=>n.Parent==node.Id&&n.Type=="subchoice");
            return count>0?$"Choice ({count} {(count==1?"option":"options")})":"Choice";
        }
        return Label(node,labels);
    }
    private static string LabelOrigin(FlowchartMenuNode node,IReadOnlyDictionary<string,string> labels)=>
        node.LocalizationKey is { } key&&labels.ContainsKey(key)?"localized":
        !string.IsNullOrWhiteSpace(node.Label)?"stored":!string.IsNullOrWhiteSpace(node.Variable)?"variable":"identifier";
    internal static string Friendly(string name)
    {
        if(string.IsNullOrWhiteSpace(name))return "Event";
        string spaced=System.Text.RegularExpressions.Regex.Replace(name.Replace('_',' '),"(?<=[a-z])(?=[A-Z])|(?<=[A-Za-z])(?=[0-9])"," ");
        if(spaced.All(c=>!char.IsLetter(c)||char.IsUpper(c)))spaced=spaced.ToLowerInvariant();
        spaced=char.ToUpperInvariant(spaced[0])+spaced[1..];
        return spaced.Length>180?spaced[..177]+"…":spaced;
    }
}
