using System.Windows;
using System.Windows.Controls;
using Deviant.Formats.Narrative;

namespace Deviant.Desktop;

public partial class SceneConditionPanel : UserControl
{
    private sealed record Choice(int Ordinal, MovieConditionReference Edge)
    {
        public string Label => $"Action {Ordinal+1} · {ConditionName(Edge)}";
    }

    public SceneConditionPanel()
    {
        InitializeComponent();
        Entries.SelectionChanged += (_,_) => ShowChoice();
    }

    internal MovieConditionReference? Selected => (Entries.SelectedItem as Choice)?.Edge;
    internal int SelectedOrdinal => (Entries.SelectedItem as Choice)?.Ordinal ?? -1;

    internal void Reset(string heading="",string status="")
    {
        Heading.Text=heading;
        Status.Text=status;
        Entries.ItemsSource=null;
        Entries.Visibility=Selection.Visibility=Declaration.Visibility=Visibility.Collapsed;
        Title.Text=Timing.Text=Owner.Text=Notice.Text=SourceText.Text=OwnerDetails.Text="";
        Source.IsExpanded=false;
        Scroll.ScrollToTop();
    }

    internal void Present(MovieConditionGraph graph,int[] ordinals,bool complete)
    {
        var rows=graph.References.Select((e,i)=>new Choice(ordinals[i],e)).ToArray();
        Entries.Visibility=rows.Length>1?Visibility.Visible:Visibility.Collapsed;
        Entries.ItemsSource=rows;
        Entries.SelectedIndex=0;
        var summary=rows.Length==1?(graph.ResolvedCount==1?"Reference resolved.":"Reference unresolved."):
            $"{graph.ResolvedCount} of {rows.Length} references resolved.";
        Status.Text=summary+
            (complete?"":" Partial timeline. Later actions are unknown.");
    }

    internal static string Safe(string? text,string fallback) =>
        string.IsNullOrWhiteSpace(text)||text.Length>256||
        text.Any(c=>char.IsControl(c)||c is '<' or '>'||char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format)
            ?fallback:text;
    private static string ConditionName(MovieConditionReference edge) =>
        Safe(edge.Declaration?.Name,edge.Declaration==null?"Unresolved condition":"Unnamed expression");
    private static string OwnerName(MovieExpressionDeclaration owner) =>
        Safe(owner.OwnerLabel,$"Object 0x{owner.OwnerId:X16}");

    private void ShowChoice()
    {
        Declaration.Visibility=Visibility.Collapsed;
        ViewOwner.Content="View owner";
        Source.IsExpanded=false;
        OwnerDetails.Text=SourceText.Text="";
        if (Entries.SelectedItem is not Choice row) { Selection.Visibility=Visibility.Collapsed;return; }
        var edge=row.Edge;
        static string Time(double? value)=>value is double seconds?$"{seconds:0.###} s":"unspecified";
        Selection.Visibility=Visibility.Visible;
        Title.Text=ConditionName(edge);
        Timing.Text=$"Action {row.Ordinal+1} · {Time(edge.Timing.StartSeconds)} – {Time(edge.Timing.EndSeconds)}"+
            (edge.Timing.LocalOffsetSeconds is not (null or 0)?$" · local offset {Time(edge.Timing.LocalOffsetSeconds)}":"");
        ViewOwner.Visibility=edge.Declaration==null?Visibility.Collapsed:Visibility.Visible;
        Owner.Text=edge.Declaration is {} d
            ?$"{OwnerName(d)} · "+(d.Membership is {} m?$"external group {m.GroupId}":"in this script")
            :edge.Status switch
            {
                MovieConditionStatus.Ambiguous=>"More than one declaration could match.",
                MovieConditionStatus.NonLocalContext=>"The reference requires another object context.",
                MovieConditionStatus.IncompleteScope=>"The registry could not rule out another matching object.",
                MovieConditionStatus.Limit=>"This group exceeded the inspection limit.",
                MovieConditionStatus.MissingOwner=>"No matching owner was found in the checked registry.",
                MovieConditionStatus.MissingExpression=>"The owner has no matching expression entry.",
                MovieConditionStatus.UnboundCollection=>"The owner has no verified collection membership.",
                MovieConditionStatus.MissingAlias=>"No unique script alias was available.",
                MovieConditionStatus.NoTarget=>"The script leaves this reference unassigned.",
                _=>"The stored reference could not be verified."
            };
        Notice.Text="The condition’s value and its effect on playback are unknown.";
        Scroll.ScrollToTop();
    }

    internal void ShowOwner(MovieExpressionDeclaration owner,bool canOpen)
    {
        if (Declaration.Visibility==Visibility.Visible)
        {
            Declaration.Visibility=Visibility.Collapsed;
            ViewOwner.Content="View owner";
            return;
        }
        string source=owner.Membership is {} member
            ?$"Group {member.GroupId} · collection {member.CollectionId}":"Local script object";
        OwnerDetails.Text=$"{OwnerName(owner)}\n{source} · record {owner.Resource.Ordinal}\n"+
            $"Object 0x{owner.OwnerId:X16} at byte {owner.OwnerGuid.Offset}\n"+
            $"Expression entry at byte {owner.EntryGuid.Offset}";
        OpenRecord.Visibility=canOpen?Visibility.Visible:Visibility.Collapsed;
        ViewOwner.Content="Hide owner";
        Declaration.Visibility=Visibility.Visible;
        Declaration.BringIntoView();
    }

    internal void ShowSource(MovieConditionGraph graph,MovieConditionReference edge)
    {
        var s=$"Script record {graph.Script.Ordinal} · action [{edge.StartOffset}, {edge.EndOffset})\n"+
            $"Alias 0x{edge.Keys.RawConditionKey1:X16} at byte {edge.AliasKeyOffset}\n"+
            $"Expression 0x{edge.Keys.RawConditionKey2:X16} at byte {edge.ExpressionKeyOffset}\n";
        if(edge.Target is {} target)
            s+=$"{edge.Alias.SelectedSlot} reference at byte {target.ObjectIdOffset} · context {target.Context.Status} 0x{target.Context.Identifier:X16}\n";
        if(edge.Declaration is {} d)
        {
            s+=$"Owner record {d.Resource.Ordinal} · 0x{d.OwnerId:X16} at byte {d.OwnerGuid.Offset}\n"+
                $"Entry ID at byte {d.EntryGuid.Offset} · expression [{d.Expression.Offset}, {d.Expression.Offset+d.Expression.Length})\n";
            if(d.Membership is {} m)
                s+=$"Collection record {m.Collection.Ordinal} · membership at byte {m.Member.Offset}\n"+
                    (m.UsedNegativeMarkerCoverage?"Some groups were only checked for conflicting full-width object IDs.\n":"");
            s+=$"Expression SHA-256 {d.ExpressionSha256}\nOwner record SHA-256 {d.Source.PayloadSha256}\n";
        }
        else s+=Safe(edge.Reason,"Unresolved reference.")+"\n";
        SourceText.Text=s+$"Action SHA-256 {edge.ActionSha256}\nScript SHA-256 {graph.Source.PayloadSha256}";
        Source.BringIntoView();
    }
}
