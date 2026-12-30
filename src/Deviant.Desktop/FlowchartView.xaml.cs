using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using Deviant.Formats.Textures;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Catalog;
using Deviant.Core;
using Deviant.Formats.Localization.Model;
using Deviant.Formats.Narrative;

namespace Deviant.Desktop;

/// <summary>One task-focused read-only flowchart workspace with a native accessible fallback.</summary>
public partial class FlowchartView : UserControl, IDisposable
{
    private sealed record ChapterChoice(string Name, ResourceRecord Record)
    { public string Label=>"Chapter "+Name["MENU_FLOWCHART_".Length..^4]; }
    private sealed record ChartChoice(FlowchartMenuDocument Document)
    { public string Label=>Document.Character is { } c ? c : $"Chart {Document.ChartIndex + 1}"; }
    private sealed record NodeChoice(FlowchartMenuNode Node, string Label);
    private ArchiveSnapshot? snapshot;
    private FlowchartLocalizationResult? directLocalization;private AssetMemoryBudget? localizationBudget;private ResourceRecord? selectedMenuRecord;private bool labelAttempted;
    private IReadOnlyList<ChapterChoice> chapters=[];
    private FlowchartWebHost? web;
    private CancellationTokenSource? operation;
    private bool initialized, syncing, disposed,reducedAppearance;
    private Dictionary<string,string> labels=new(StringComparer.Ordinal);
    private FlowchartMenuDocument? chart;private string? graphSession;private IReadOnlyDictionary<string,FlowchartPlacement> nativePlacements=new Dictionary<string,FlowchartPlacement>(StringComparer.Ordinal);private byte[]? selectedMenuBytes;private Dictionary<string,string> imageHashes=new(StringComparer.Ordinal);private Dictionary<string,byte[]> imageBytes=new(StringComparer.Ordinal);private HashSet<string> imageFailures=new(StringComparer.Ordinal);
    private string? selectedNode,explicitLanguage,resolvedLanguage,resolvedMetadataId;
    private long generation;

    public WorkspaceActivityProgress ActivityProgress { get;private set; }=new(false,"");
    public event EventHandler? ActivityProgressChanged;
    internal WelcomeMotionSurface MotionSurface=>Backdrop;
    internal Rect GlowBounds=>web?.GlowBounds??Rect.Empty;
    internal void ApplyAppearance(bool reduced){reducedAppearance=reduced;web?.SetAppearance(reduced);}

    private CacheManager? soundSettings;
    private Func<ArchiveSnapshot,string,bool,Action<Exception>,FlowchartAudio>? createAudio;
    private FlowchartAudio? audio;
    private string? renderedSession;
    private bool soundActive;
    private float volume;

    public FlowchartView()
    {
        InitializeComponent();
        EvidenceProvider=FlowchartEvidenceArchiveSource.InspectAsync;
        RelatedProvider=FlowchartRelatedEvidenceArchiveSource.InspectAsync;
        IsVisibleChanged+=PreviewVisibilityChanged;
        IsVisibleChanged+=SoundVisibilityChanged;
        IsVisibleChanged+=EvidenceVisibilityChanged;
    }

    internal void ConfigureSounds(CacheManager settings,float level,
        Func<ArchiveSnapshot,string,bool,Action<Exception>,FlowchartAudio> create)
    {
        soundSettings=settings;
        Sounds.IsChecked=settings.FlowchartSounds;
        volume=level;
        createAudio=create;
    }

    private void SoundVisibilityChanged(object sender,DependencyPropertyChangedEventArgs args)
    {
        if(!IsVisible)RetireAudio();
        else EnsureAudio();
    }

    private void RetireAudio()
    {
        audio?.Dispose();
        audio=null;
    }

    private void EnsureAudio(bool opening=false)
    {
        if(disposed || !soundActive || !IsVisible || volume<=0 || Sounds.IsChecked!=true || audio is not null ||
            web is null || createAudio is null || snapshot is null || graphSession is null || renderedSession!=graphSession)return;
        SoundNotice.Visibility=Visibility.Collapsed;
        audio=createAudio(snapshot,graphSession,opening,error=>
        {
            System.Diagnostics.Trace.TraceWarning("Flowchart sounds: "+error.Message);
            SoundNotice.Text="Flowchart sounds unavailable for this archive or output device.";
            SoundNotice.Visibility=Visibility.Visible;
        });
    }

    private void ReceiveChartSignal(string session,string type)
    {
        if(disposed || chart is null || graphSession!=session)return;
        if(type=="chartReady")
        {
            if(renderedSession==session)return;
            renderedSession=session;
            EnsureAudio(opening:true);
        }
        else audio?.Signal(session,type);
    }

    internal void ChangeVolume(float value)
    {
        volume=value;
        if(value<=0)RetireAudio();
        else { audio?.SetVolume(value);EnsureAudio(); }
    }

    internal void ChangeOutput() { RetireAudio();EnsureAudio(); }

    private async void SoundsChanged(object sender,RoutedEventArgs e)
    {
        bool enabled=Sounds.IsChecked==true;
        if(enabled)EnsureAudio();
        else { RetireAudio();SoundNotice.Visibility=Visibility.Collapsed; }
        if(soundSettings is null)return;
        try { await soundSettings.SetFlowchartSoundsAsync(enabled); }
        catch(Exception error)
        {
            System.Diagnostics.Trace.TraceWarning(error.Message);
            SoundNotice.Text="This sound preference could not be saved.";
            SoundNotice.Visibility=Visibility.Visible;
        }
    }

    internal void PrepareSource(ArchiveSnapshot source)
    {
        if(ReferenceEquals(snapshot,source))return;
        CancelActivity();RetireDirectLocalization();snapshot=source;initialized=false;chapters=[];chart=null;graphSession=null;selectedMenuBytes=null;imageHashes.Clear();imageBytes.Clear();imageFailures.Clear();labels.Clear();selectedNode=null;resolvedLanguage=resolvedMetadataId=null;
        syncing=true;try{ChapterPicker.ItemsSource=null;ChartPicker.ItemsSource=null;FallbackList.ItemsSource=null;}finally{syncing=false;}
        web?.ClearGraph();ShowInspector(null);Status.Text="Select a chapter.";
    }
    internal async Task LoadAsync(ArchiveSnapshot source,AssetMemoryBudget? budget,CancellationToken token)
    {
        if(disposed)return;localizationBudget=budget;PrepareSource(source);UpdateLanguages();
        if(ReferenceEquals(snapshot,source)&&initialized){soundActive=true;EnsureAudio();if(IsVisible&&web is null&&chart is not null)await InitializeWebAsync(token);if(chart is not null)await ResolveExistingLabelsAsync(false,token);return;}
        CancelActivity();RetireDirectLocalization();snapshot=source;UpdateLanguages();initialized=false;chapters=[];chart=null;graphSession=null;selectedMenuBytes=null;imageHashes.Clear();imageBytes.Clear();imageFailures.Clear();labels.Clear();selectedNode=null;resolvedLanguage=resolvedMetadataId=null;
        syncing=true;try{ChapterPicker.ItemsSource=null;ChartPicker.ItemsSource=null;FallbackList.ItemsSource=null;}finally{syncing=false;}
        web?.ClearGraph(); ShowInspector(null);
        await RunAsync("Finding chapter flowcharts",async ct=>
        {
            var candidates=source.Records.Where(r=>r.Type==18002&&r.Validity==ResourceValidity.Valid).ToArray();
            if(candidates.Length>4096)throw new InvalidOperationException("Too many UI menu candidates for the bounded discovery pass.");
            var resolver=new ArchiveResourceResolver(source);var found=new List<ChapterChoice>();
            foreach(var row in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if(row.StoredSize<32||row.StoredSize>8*1024*1024)continue;
                var prefix=await resolver.ReadAsync(new(source.IndexContentId,row.Ordinal),0,(int)Math.Min(row.StoredSize,4096),ct);
                if(FlowchartMenuReader.TryReadMenuName(prefix,row.StoredSize,out var menu)&&menu is not null)
                    found.Add(new(menu,row));
            }
            ct.ThrowIfCancellationRequested();
            chapters=found.OrderBy(c=>c.Name,StringComparer.Ordinal).ToArray();
            syncing=true;try{ChapterPicker.ItemsSource=chapters;ChapterPicker.SelectedItem=null;}finally{syncing=false;}
            initialized=true;Status.Text=chapters.Count==0?"No supported authored flowchart menus found.":$"{chapters.Count} chapter menus found. Select a chapter.";
        },token);
        if(IsVisible&&!disposed&&web is null&&chart is not null)
            await InitializeWebAsync(token);
    }

    private async Task InitializeWebAsync(CancellationToken token)
    {
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,19041))
        {Status.Text+=" Graph rendering needs Windows 10 build 19041 or later; the event list is available.";return;}
        try
        {
            if(string.IsNullOrEmpty(Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString()))
                throw new InvalidOperationException("WebView2 Runtime is unavailable.");
            var host=new FlowchartWebHost();web=host;
            host.SelectionChanged+=id=>{ShowEventInspector();ShowInspector(id);};
            host.ChartSignal+=ReceiveChartSignal;
            host.Failed+=Fallback;
            GraphCanvas.Children.Add(host.Element);
            host.SetAppearance(reducedAppearance||!SystemParameters.ClientAreaAnimation||SystemParameters.HighContrast);
            if(chart is not null)PublishChart();
            await host.InitializeAsync(token);
            if(ReferenceEquals(web,host))FallbackList.Visibility=Visibility.Collapsed;
        }
        catch(OperationCanceledException){Fallback("Graph rendering paused; the event list remains available.");}
        catch(Exception ex){System.Diagnostics.Trace.TraceWarning(ex.Message);Fallback("Graph renderer unavailable. The event list remains available.");}
    }

    private void Fallback(string message)
    {
        RetireAudio();
        if(web is { } host){web=null;GraphCanvas.Children.Remove(host.Element);try{host.Dispose();}catch(Exception ex){System.Diagnostics.Trace.TraceWarning(ex.Message);}}
        FallbackList.Visibility=Visibility.Visible;Status.Text=message;
    }

    private async void ChapterChanged(object sender,SelectionChangedEventArgs e)
    {
        if(syncing||snapshot is not { } source||ChapterPicker.SelectedItem is not ChapterChoice choice)return;
        CancelActivity();RetireDirectLocalization();labels.Clear();chart=null;graphSession=null;selectedMenuBytes=null;imageHashes.Clear();imageBytes.Clear();imageFailures.Clear();selectedNode=null;web?.ClearGraph();
        syncing=true;try{ChartPicker.ItemsSource=null;FallbackList.ItemsSource=null;}finally{syncing=false;}
        ShowInspector(null);
        await RunAsync("Reading chapter flowchart",async ct=>
        {
            var bytes=await new ArchiveResourceResolver(source).ReadAsync(new(source.IndexContentId,choice.Record.Ordinal),0,checked((int)choice.Record.StoredSize),ct);
            var documents=await Task.Run(()=>new FlowchartMenuReader().ReadAll(bytes,token:ct),ct);
            ct.ThrowIfCancellationRequested();
            var choices=documents.Select(d=>new ChartChoice(d)).ToArray();
            syncing=true;try{ChartPicker.ItemsSource=choices;ChartPicker.SelectedIndex=0;}finally{syncing=false;}
            selectedMenuRecord=choice.Record;selectedMenuBytes=bytes;chart=choices[0].Document;BeginChapterPreviews();PublishChart();UpdateLanguages();await DecodeCurrentImagesAsync(ct);

        });
        if(!ReferenceEquals(ChapterPicker.SelectedItem,choice))return;
        if(IsVisible&&!disposed&&web is null&&chart is not null)await RunAsync("Opening flowchart renderer",InitializeWebAsync);
        if(IsVisible&&!disposed&&chart is not null)await ResolveExistingLabelsAsync(true);
    }
    private async void ChartChanged(object sender,SelectionChangedEventArgs e)
    {
        if(syncing||ChartPicker.SelectedItem is not ChartChoice choice)return;
        CancelActivity();chart=choice.Document;graphSession=null;labels.Clear();resolvedLanguage=resolvedMetadataId=null;imageHashes.Clear();imageBytes.Clear();imageFailures.Clear();selectedNode=null;BeginChapterPreviews();PublishChart();await RunAsync("Reading checkpoint images",DecodeCurrentImagesAsync);if(IsVisible&&!disposed&&ReferenceEquals(chart,choice.Document))await ResolveExistingLabelsAsync(true);
    }

    private void HiddenNodesChanged(object sender,RoutedEventArgs e)
    {
        if(chart is not { } current || disposed)return;
        if(ShowHiddenNodes.IsChecked!=true &&
            current.Nodes.FirstOrDefault(n=>n.Id==selectedNode) is {Type:"subchoice",HasAuthoredPosition:false} child)
            selectedNode=child.Parent;
        PublishChart();
    }

    private void PublishChart()
    {
        if(chart is not { } current)return;
        if(graphSession is null)soundActive=true;
        var positioned=current.Nodes.Where(n=>n.HasAuthoredPosition).ToArray();
        var projection=FlowchartProjection.Build(current,labels,imageHashes,selectedNode,graphSession,imageFailures,
            showHiddenNodes:ShowHiddenNodes.IsChecked==true);
        graphSession=projection.Session;nativePlacements=projection.Placements;
        web?.SetGraph(projection.Session,projection.NodeIds,projection.Json,imageBytes);
        syncing=true;
        try
        {
            var options=projection.NestedChoices.ToLookup(n=>n.Parent!,StringComparer.Ordinal);
            var items=new List<NodeChoice>();
            foreach(var parent in positioned)
            {
                items.Add(new(parent,NodeLabel(parent)));
                foreach(var child in options[parent.Id])
                    items.Add(new(child,$"{NodeLabel(child)}  ·  Option of {NodeLabel(parent)}"));
            }
            FallbackList.ItemsSource=items;
            FallbackList.SelectedItem=items.SingleOrDefault(n=>n.Node.Id==selectedNode);
        }
        finally{syncing=false;}
        ReportChartStatus();
        ShowInspector(selectedNode);
    }
    private void ReportChartStatus()
    {
        if(chart is not { } current)return;
        int positioned=current.Nodes.Count(n=>n.HasAuthoredPosition);
        Status.Text=$"{nativePlacements.Count:N0} native placed events, {current.Nodes.Count-positioned:N0} nested choices, {current.Links.Count:N0} authored links. Read only.";if(nativePlacements.Count!=positioned)Status.Text+=$" {positioned-nativePlacements.Count:N0} unresolved positions remain in the source list.";
        if(ShowHiddenNodes.IsChecked==true)Status.Text+=" Showing options the game hides when a choice is locked. No player progress is read.";
        if(resolvedLanguage is not null){int required=current.Nodes.Select(n=>n.LocalizationKey).OfType<string>().Distinct(StringComparer.Ordinal).Count();Status.Text+=$" {labels.Count:N0}/{required:N0} localized text keys ({resolvedLanguage}).";}
    }
    private string NodeLabel(FlowchartMenuNode node)=>chart is { } current?FlowchartProjection.DisplayLabel(current,node,labels):FlowchartProjection.Label(node,labels);
    private static string Friendly(string name)=>FlowchartProjection.Friendly(name);
    private async Task DecodeCurrentImagesAsync(CancellationToken token)
    {
        if(chart is not { } current||selectedMenuBytes is not { } bytes){chapterPreviewLoading=false;return;}
        long previewEpoch=chapterPreviewEpoch;chapterPreviewLoading=true;
        try
        {
        var hashes=new Dictionary<string,string>(StringComparer.Ordinal);
        var payloads=new Dictionary<string,byte[]>(StringComparer.Ordinal);var failures=new HashSet<string>(StringComparer.Ordinal);
        var candidates=current.Nodes.Where(n=>n.ThumbnailStatus==FlowchartThumbnailStatus.Exact&&n.ThumbnailBinding is not null&&n.HasAuthoredPosition).Take(8).ToArray();
        foreach(var node in candidates)
        {
            token.ThrowIfCancellationRequested();
            var binding=node.ThumbnailBinding!;
            try
            {
                var preview=await Task.Run(()=>new FlowchartThumbnailDecoder().Decode(bytes,current.InputSha256,current.GfxOffset,
                    current.GfxLength,current.GfxDescriptorValue,binding.CharacterId,binding.ClassName,token:token),token);
                var png=FlowchartProjection.EncodePng(preview);
                string hash=Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant();
                hashes[node.Id]=hash;payloads.TryAdd(hash,png);
            }
            catch(OperationCanceledException){throw;}
            catch(Exception error) when(error is InvalidDataException or TextureFormatException or ArgumentException or IOException or NotSupportedException)
            {failures.Add(node.Id);System.Diagnostics.Trace.TraceWarning("Unsupported checkpoint preview: "+error.Message);}
        }
        token.ThrowIfCancellationRequested();if(previewEpoch!=chapterPreviewEpoch||!ReferenceEquals(chart,current)||!ReferenceEquals(selectedMenuBytes,bytes))return;
        imageHashes=hashes;imageBytes=payloads;imageFailures=failures;chapterPreviewLoading=false;PublishChart();
        }
        finally
        {
            if(previewEpoch==chapterPreviewEpoch&&ReferenceEquals(chart,current)&&ReferenceEquals(selectedMenuBytes,bytes)&&chapterPreviewLoading){chapterPreviewLoading=false;if(inspectorImageStatus is not null)inspectorImageStatus.Text="Preview not loaded.";}
        }
    }
    private void FallbackSelection(object sender,SelectionChangedEventArgs e)
    {if(!syncing){ShowEventInspector();ShowInspector((FallbackList.SelectedItem as NodeChoice)?.Node.Id);}}

    private void ShowInspector(string? id)
    {
        RefreshEvidenceAction();
        selectedNode=id;if(inspectorImage is not null)inspectorImage.Source=null;inspectorImage=null;inspectorImageStatus=null;Inspector.Children.Clear();
        if(chart is not { } current||id is null||current.Nodes.SingleOrDefault(n=>n.Id==id) is not { } node)
        {RetireSelectedPreview();Inspector.Children.Add(new TextBlock{Text="Select an event to inspect it.",TextWrapping=TextWrapping.Wrap});return;}
        Title(NodeLabel(node));
        Field("Event type",Friendly(node.Type));Field("Game text key",node.LocalizationKey);if(node.LocalizationKey is not null&&!labels.ContainsKey(node.LocalizationKey))Field("Text status","Stored label; localized text not loaded.");
        Field("Variable",node.Variable);
        if(node.ThumbnailBinding is { } image)Field("Image binding",$"{image.ClassName} · local symbol {image.CharacterId}");
        ShowSelectedPreview(current,node);
        var children=current.Nodes.Where(n=>n.Parent==id&&!n.HasAuthoredPosition).ToArray();
        if(children.Length>0)
        {
            Title("Choices");
            foreach(var child in children){Field(NodeLabel(child),child.Variable??child.LocalizationKey??Friendly(child.Type));}
        }
        var links=current.Links.Where(l=>l.Origin==id||l.Target==id||children.Any(c=>c.Id==l.Origin||c.Id==l.Target)).ToArray();
        if(links.Length>0)
        {
            Title("Connections");
            foreach(var link in links)
            {
                var isOut=link.Origin==id||children.Any(c=>c.Id==link.Origin);
                var other=current.Nodes.SingleOrDefault(n=>n.Id==(isOut?link.Target:link.Origin));
                Field(isOut?"Leads to":"From",other is null?"Unresolved event":NodeLabel(other));
                foreach(var condition in link.Conditions)
                {
                    var target=current.Nodes.SingleOrDefault(n=>n.Id==condition.TargetNodeId);
                    Field("Local condition",condition.Resolution==FlowchartDependencyResolution.Exact&&target is not null
                        ?$"{NodeLabel(target)} — state {condition.RequiredState}":$"{condition.RawToken} ({condition.Resolution})");
                }
            }
        }
        var stateLinks=current.StateDependencies.Where(d=>d.SourceNodeId==id||d.TargetNodeId==id).ToArray();
        if(stateLinks.Length>0)
        {
            Title("Local state dependencies (not story flow)");
            foreach(var dependency in stateLinks)
            {
                bool outgoing=dependency.SourceNodeId==id;
                var other=current.Nodes.SingleOrDefault(n=>n.Id==(outgoing?dependency.TargetNodeId:dependency.SourceNodeId));
                Field(outgoing?"State propagates to":"State propagated from",other is not null&&dependency.Resolution==FlowchartDependencyResolution.Exact
                    ?NodeLabel(other):$"Unresolved ({dependency.Resolution})");
            }
        }
        var details=new StackPanel();
        Add(details,"Event ID",node.Id);Add(details,"Stored position",node.HasAuthoredPosition?$"{node.X}, {node.Y}, {node.Z}":"Nested choice");if(nativePlacements.TryGetValue(node.Id,out var placement))Add(details,"Native resolved center",$"{placement.CenterX}, {placement.CenterY}");
        if(node.LocalizationKey is { } textKey&&labels.TryGetValue(textKey,out var rawText)&&rawText!=FlowchartProjection.FormatDisplayText(rawText))Add(details,"Raw localized text",rawText);
        Add(details,"Menu",current.MenuName);Add(details,"Character",current.Character);
        int remaining=200;
        AddTree(details,node.Authored,"",ref remaining);foreach(var link in links)AddTree(details,link.Authored,"Connection / ",ref remaining);
        Inspector.Children.Add(new Expander{Header="Source details",Content=details,Margin=new Thickness(0,12,0,0),IsExpanded=false});
        void Title(string text)=>Inspector.Children.Add(new TextBlock{Text=text,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,10,0,4),TextWrapping=TextWrapping.Wrap});
        void Field(string key,string? value)=>Add(Inspector,key,value);
        static void Add(Panel target,string key,string? value)
        {
            if(string.IsNullOrEmpty(value))return;
            target.Children.Add(new TextBlock{Text=key+":",FontWeight=FontWeights.Medium,Margin=new Thickness(0,4,0,0),TextWrapping=TextWrapping.Wrap});
            target.Children.Add(new TextBlock{Text=value,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,4)});
        }
        static void AddTree(Panel target,FlowchartXmlElement item,string prefix,ref int remaining)
        {
            if(remaining<=0)return;
            foreach(var field in item.Attributes){if(remaining--<=0)return;Add(target,prefix+Friendly(field.Key),field.Value);}
            if(!string.IsNullOrWhiteSpace(item.Text)&&remaining-->0)Add(target,prefix+"Text",item.Text);
            foreach(var child in item.Children){if(remaining<=0)return;AddTree(target,child,prefix+Friendly(child.Name)+" / ",ref remaining);}
        }
    }

    private void RetireDirectLocalization()
    {
        directLocalization?.Dispose();directLocalization=null;selectedMenuRecord=null;labelAttempted=false;
    }
    private void UpdateLanguages()
    {
        if(LanguagePicker is null||ResolveLabelsButton is null)return;
        var languages=directLocalization?.Languages??[];
        bool before=syncing;syncing=true;
        try
        {
            LanguagePicker.ItemsSource=languages;
            LanguagePicker.SelectedItem=FlowchartProjection.ChooseLanguage(languages,explicitLanguage,CultureInfo.CurrentUICulture);
        }
        finally{syncing=before;}
        ResolveLabelsButton.IsEnabled=chart is not null;
    }
    private async void LanguageChanged(object sender,SelectionChangedEventArgs e)
    {
        if(syncing||disposed||LanguagePicker.SelectedItem is not string code)return;
        explicitLanguage=code;
        if(resolvedLanguage!=code){labels.Clear();resolvedLanguage=resolvedMetadataId=null;PublishChart();}
        await ResolveExistingLabelsAsync(false);
    }
    private async void ResolveLabels(object sender,RoutedEventArgs e)
    {
        if(chart is null){Status.Text="Select a chapter to load localized labels.";return;}
        labelAttempted=false;
        await ResolveExistingLabelsAsync(true);
    }
    private async Task ResolveExistingLabelsAsync(bool allowRead,CancellationToken token=default)
    {
        UpdateLanguages();
        if(chart is not { } requested||snapshot is not { } source||selectedMenuRecord is not { } record||
            selectedMenuBytes is not { } bytes||!IsVisible||disposed)return;
        if(directLocalization is null&&(!allowRead||labelAttempted))
        {Status.Text="Chapter labels unavailable. Stored labels remain visible; use Retry localized labels to retry.";return;}
        if(directLocalization is { } prior&&resolvedLanguage is not null&&resolvedMetadataId==prior.LocalizationSha256&&LanguagePicker.SelectedItem as string==resolvedLanguage)
        {
            try{prior.EnsureUnchanged();ReportChartStatus();return;}
            catch(Exception error){labels.Clear();resolvedLanguage=resolvedMetadataId=null;directLocalization.Dispose();directLocalization=null;PublishChart();Status.Text="Chapter text source changed. Reopen the workspace.";System.Diagnostics.Trace.TraceWarning(error.Message);return;}
        }
        await RunAsync("Loading chapter localized labels",async ct=>
        {
            var lookup=directLocalization;
            if(lookup is null)
            {
                labelAttempted=true;
                var loaded=await FlowchartLocalizationReader.ReadAsync(source,record,bytes,requested,localizationBudget,ct);
                if(ct.IsCancellationRequested||!ReferenceEquals(chart,requested)||!ReferenceEquals(snapshot,source)||!ReferenceEquals(selectedMenuBytes,bytes))
                {loaded.Dispose();ct.ThrowIfCancellationRequested();return;}
                directLocalization=lookup=loaded;
            }
            ct.ThrowIfCancellationRequested();
            if(!ReferenceEquals(chart,requested)||!ReferenceEquals(directLocalization,lookup))return;
            UpdateLanguages();
            if(LanguagePicker.SelectedItem is not string language)
            {Status.Text="Select a game-text language; the system locale is not in this chapter's referenced text.";return;}
            lookup.EnsureUnchanged();
            var matches=lookup.Resolve(requested,language);
            ct.ThrowIfCancellationRequested();lookup.EnsureUnchanged();
            if(!ReferenceEquals(chart,requested)||!ReferenceEquals(directLocalization,lookup)||LanguagePicker.SelectedItem as string!=language)return;
            labels=matches.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal);resolvedLanguage=language;resolvedMetadataId=lookup.LocalizationSha256;PublishChart();
        },token);
    }
    private async Task RunAsync(string stage,Func<CancellationToken,Task> action,CancellationToken token=default)
    {
        CancelMainActivity();var current=++generation;var cts=CancellationTokenSource.CreateLinkedTokenSource(token);operation=cts;
        ActivityProgress=new(true,stage);ActivityProgressChanged?.Invoke(this,EventArgs.Empty);
        Status.Text=stage+"…";
        try{await action(cts.Token);}
        catch(OperationCanceledException){if(current==generation)Status.Text="Cancelled.";}
        catch(Exception error){if(current==generation)Status.Text=(stage.Contains("labels",StringComparison.OrdinalIgnoreCase)?"Localized labels unavailable: ":"Flowchart unavailable: ")+error.Message;System.Diagnostics.Trace.TraceWarning(error.Message);}
        finally{if(current==generation){operation=null;ActivityProgress=new(false,"");ActivityProgressChanged?.Invoke(this,EventArgs.Empty);}cts.Dispose();}
    }
    private void CancelMainActivity(){operation?.Cancel();operation=null;}
    public void CancelActivity(){RetireEvidence();soundActive=false;RetireAudio();CancelMainActivity();chapterPreviewEpoch++;chapterPreviewLoading=false;RetireSelectedPreview();}
    public void Dispose(){if(disposed)return;disposed=true;IsVisibleChanged-=PreviewVisibilityChanged;IsVisibleChanged-=SoundVisibilityChanged;IsVisibleChanged-=EvidenceVisibilityChanged;CancelActivity();selectedPreview.Dispose();RetireDirectLocalization();selectedMenuBytes=null;imageBytes.Clear();imageHashes.Clear();if(web is { } host){web=null;GraphCanvas.Children.Remove(host.Element);host.Dispose();}}
}
