using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Deviant.Browser;
using Deviant.Desktop;

internal static class ProjectPanelChecks
{
    const BindingFlags Hidden=BindingFlags.Instance|BindingFlags.NonPublic;
    static void Require(bool ok,string message)
    {
        if(!ok)throw new InvalidOperationException(message);
    }

    public static void Attach(AssetModelView editor,NativeTextureSession textures)
    {
        typeof(AssetModelView).GetMethod("EnableMaterialProject",Hidden)!.Invoke(editor,[textures]);
        Require(((TabItem)editor.FindName("ProjectTab")).Visibility==Visibility.Visible,"Missing standalone project tab.");
    }

    public static async Task CheckLayoutAsync()
    {
        var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml") });
        var palette=typeof(AssetModelView).Assembly.GetType("Deviant.Desktop.ThemePalette")!;
        await using var editor=new AssetModelView();
        editor.Resources.MergedDictionaries.Add(app.Resources);
        ((TabItem)editor.FindName("ProjectTab")).Visibility=Visibility.Visible;
        ((TextBlock)editor.FindName("ModelSummary")).Text="10,000 vertices · 12,000 triangles";
        foreach(bool light in new[]{false,true})
        {
            palette.GetMethod("Initialize")!.Invoke(null,[app,light]);
            try { ExerciseLayout(editor); }
            finally { palette.GetMethod("Dispose")!.Invoke(null,null); }
        }
    }

    private static void ExerciseLayout(AssetModelView editor)
    {
        var tabs=(TabControl)editor.FindName("ModelTabs");
        var panel=(MaterialProjectPanel)editor.FindName("ProjectPanel");
        Require(panel.FindName("IncludeLocalUses") is CheckBox { IsChecked:false } localUses &&
            Equals(localUses.Content,"Include known uses in this container"),"Local usage scan must be explicit opt-in.");
        var toggle=(ToggleButton)editor.FindName("ModelDetailsToggle");
        var layout=(Grid)editor.FindName("ModelLayout");
        void Arrange(double width)
        {
            editor.Measure(new Size(width,680));
            editor.Arrange(new Rect(0,0,width,680));
            editor.UpdateLayout();
            editor.GetType().GetMethod("ApplyModelLayout",Hidden)!.Invoke(editor,null);
            editor.UpdateLayout();
        }
        tabs.SelectedItem=editor.FindName("ProjectTab");
        toggle.IsChecked=true;
        Arrange(560);
        Require(layout.ColumnDefinitions[2].ActualWidth>=240 && layout.RowDefinitions[2].ActualHeight==0 &&
            editor.Viewport.ActualWidth>=200 && panel.ActualHeight>=400,
            $"Project side layout too small: {editor.ActualWidth} view {editor.Viewport.ActualWidth} panel {panel.ActualWidth}x{panel.ActualHeight}.");
        var side=$"{editor.Viewport.ActualWidth:0} × {editor.Viewport.ActualHeight:0} viewport, {panel.ActualWidth:0} × {panel.ActualHeight:0} project";
        Arrange(480);
        Require(layout.ColumnDefinitions[2].ActualWidth==0 && panel.ActualHeight>=220 &&
            editor.Viewport.ActualHeight>=140,
            $"Project stacked layout too small: view {editor.Viewport.ActualHeight} panel {panel.ActualHeight}.");
        var stacked=$"{editor.Viewport.ActualWidth:0} × {editor.Viewport.ActualHeight:0} viewport, {panel.ActualWidth:0} × {panel.ActualHeight:0} project";
        tabs.SelectedIndex=0;
        editor.UpdateLayout();
        Require(layout.RowDefinitions[2].ActualHeight<=180 && editor.Viewport.ActualHeight>=140,
            "Normal compact tab inherited project sizing.");
        tabs.SelectedItem=editor.FindName("ProjectTab");
        editor.UpdateLayout();
        Require(panel.ActualHeight>=220, "Return to project lost usable space.");
        Arrange(820);
        Console.WriteLine($"PASS Project responsive: side {side}; stacked {stacked}; normal compact sizing retained.");
    }

    public static async Task ExerciseAsync(AssetModelView editor,string root,MaterialSlotReceipt source,
        byte[] lightImage,byte[] darkImage,byte[] original,Func<byte[]> capture,CancellationToken token,bool usePng)
    {
        var key=source.Key;
        var tabs=(TabControl)editor.FindName("ModelTabs");
        var panel=(MaterialProjectPanel)editor.FindName("ProjectPanel");
        Require(panel.FindName("IncludeLocalUses") is CheckBox { IsChecked:false } localUses &&
            Equals(localUses.Content,"Include known uses in this container"),"Local usage scan must be explicit opt-in.");
        // Without a Window the application cannot notify this tree of a palette change.
        // Attach the real resource dictionary at the root of the unshown control tree.
        editor.Resources.MergedDictionaries.Add(Application.Current.Resources);
        var palette=typeof(AssetModelView).Assembly.GetType("Deviant.Desktop.ThemePalette")!;
        var folderName="Materials-"+source.Catalog;
        var folder=Path.Combine(root,folderName);
        string extension=usePng?".png":".dds";
        var good=Path.Combine(root,folderName+extension);
        var bad=Path.Combine(root,folderName+"-bad.dds");
        var image=good;
        void WriteImage(string file,byte[] bytes)
        {
            using var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            output.Write(bytes);
        }
        var firstFile=usePng?ProjectPngChecks.FromDds(lightImage):lightImage;
        var secondFile=usePng?ProjectPngChecks.FromDds(darkImage):darkImage;
        WriteImage(good,firstFile);
        WriteImage(bad,[0,1,2,3]);
        var alternate=Path.Combine(root,folderName+"-alternate"+extension);
        WriteImage(alternate,secondFile);
        var mismatch=Path.Combine(root,folderName+"-wrong-space.png");
        if(usePng)
        {
            var wrong=lightImage.ToArray();
            wrong[128]=wrong[128]==29?(byte)28:(byte)29;
            WriteImage(mismatch,ProjectPngChecks.FromDds(wrong));
        }
        T Get<T>(string name) where T:FrameworkElement => (T)panel.FindName(name);
        Task Work()=> (Task)panel.GetType().GetProperty("Running",Hidden)!.GetValue(panel)!;
        void Click(string name)
        {
            token.ThrowIfCancellationRequested();
            var button=Get<Button>(name);
            Require(button.IsEnabled,$"{name} disabled: "+Get<TextBlock>("Status").Text);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,button));
        }
        async Task Run(string name){Click(name);await Work().WaitAsync(token);}
        void Same(byte[] expected,string name)=>Require(expected.SequenceEqual(capture()),name+": "+Get<TextBlock>("Status").Text);
        panel.GetType().GetProperty("PickFolder",Hidden)!.SetValue(panel,(Func<bool,string?>)(create=>create?root:folder));
        panel.GetType().GetProperty("PickImage",Hidden)!.SetValue(panel,(Func<string?>)(()=>image));
        var parts=Get<ComboBox>("PartPicker");var slots=Get<ComboBox>("SlotPicker");
        string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));

        foreach(bool light in new[]{false,true})
        {
            palette.GetMethod("Initialize")!.Invoke(null,[Application.Current,light]);
            try
            {
                tabs.SelectedItem=editor.FindName("ProjectTab");
                editor.Measure(new Size(820,680));editor.Arrange(new Rect(0,0,820,680));editor.UpdateLayout();
                Require(!editor.IsLoaded&&!editor.IsVisible&&Application.Current.Windows.Count==0,"Editor must stay unshown.");
                Require(panel.ActualWidth>120 && parts.ActualWidth>100 && slots.ActualWidth>100,"Collapsed project layout.");
                if(source.Catalog==110970) ExerciseLayout(editor);
                var text=(SolidColorBrush)Get<TextBlock>("Status").Foreground;
                var background=(SolidColorBrush)Get<TextBlock>("Status").Background;
                Require(Math.Abs(text.Color.G-background.Color.G)>100 &&
                    (background.Color.G>128)==light && (((SolidColorBrush)panel.Background).Color.G>128)==light,
                    "Stale or low-contrast project palette.");
                parts.SelectedIndex=key.Primitive;
                slots.SelectedIndex=key.Slot;
                await Work();
                Require(Get<TextBlock>("Details").Text.Contains(source.TextureMember,StringComparison.Ordinal) &&
                    Get<TextBlock>("Details").Text.Contains(source.MaterialMember,StringComparison.Ordinal),"Incorrect native target.");
                if(!light)
                {
                    await Run("NewProject");
                    Get<TextBox>("FolderName").Text="../escape";
                    await Run("CreateProject");
                    Require(Get<TextBlock>("Status").Text.Contains("single new folder") &&
                        !Get<Button>("PreviewFile").IsEnabled,"Unsafe folder name accepted.");
                    Get<TextBox>("FolderName").Text=folderName;
                    await Run("CreateProject");
                }
                else await Run("OpenProject");
                var prior=MaterialOverrideProject.Open(folder,token);
                Require(!prior.Journal.Active().Any() && Get<Button>("PreviewFile").IsEnabled,"Project did not open.");
                foreach(var button in new[]{"OpenProject","PreviewFile","Reopen"}.Select(Get<Button>))
                    Require(Math.Abs(((SolidColorBrush)button.Foreground).Color.G-
                        ((SolidColorBrush)button.Background).Color.G)>100 &&
                        (((SolidColorBrush)button.Background).Color.G>128)==light,"Incorrect button palette.");
                if(source.Catalog==229453)
                {
                    // Render only the unshown WPF inspector. No desktop or model pixels.
                    editor.UpdateLayout();
                    var bitmap=new RenderTargetBitmap((int)panel.ActualWidth,(int)panel.ActualHeight,96,96,PixelFormats.Pbgra32);
                    bitmap.Render(panel);
                    var png=new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bitmap));
                    using var output=new FileStream(Path.Combine(root,light?"panel-light.png":"panel-dark.png"),
                        FileMode.CreateNew,FileAccess.Write,FileShare.None);
                    png.Save(output);
                }
                if(source.Catalog!=110970)
                {
                    parts.SelectedIndex=0;slots.SelectedIndex=0;
                    await Work();
                    Require(!Get<Button>("PreviewFile").IsEnabled && Get<TextBlock>("Original").Text.Contains("Scene-dependent"),
                        "Unsupported source was selectable.");
                    parts.SelectedIndex=key.Primitive;slots.SelectedIndex=key.Slot;
                    await Work();
                }
                image=bad;
                await Run("PreviewFile");
                Require(!Get<Button>("ApplyFile").IsEnabled && Get<TextBlock>("Status").Text.Contains("DDS"),"Invalid DDS staged.");
                Same(original,"Invalid image changed pixels");
                if(usePng)
                {
                    image=mismatch;
                    await Run("PreviewFile");
                    Require(!Get<Button>("ApplyFile").IsEnabled && Get<TextBlock>("Status").Text.Contains("color profile"),
                        "A conflicting PNG profile was staged.");
                    Same(original,"Conflicting PNG profile changed pixels");
                }
                image=light?alternate:good;
                Click("PreviewFile");
                Click("Restore");
                await Work();
                Same(original,"Cancelled preview");
                Click("PreviewFile");
                parts.SelectedIndex=(key.Primitive+1)%parts.Items.Count;
                await Work();
                Require(!Get<Button>("ApplyFile").IsEnabled,"Changed selection retained staged bytes.");
                Same(original,"Stale selection");
                parts.SelectedIndex=key.Primitive;slots.SelectedIndex=key.Slot;
                await Work();

                await Run("PreviewFile");
                var changed=capture();
                if(changed.SequenceEqual(original))
                {
                    image=light?good:alternate;
                    await Run("PreviewFile");
                    changed=capture();
                }
                Require(!original.SequenceEqual(changed) && MaterialOverrideProject.Open(folder,token).Revision==prior.Revision,
                    "Preview did not change the render independently: "+Get<TextBlock>("Status").Text);
                tabs.SelectedIndex=0;
                await Work();
                Same(original,"Leaving Project");
                tabs.SelectedItem=editor.FindName("ProjectTab");
                await Run("PreviewFile");
                Same(changed,"Restage");
                Require(!usePng || Get<TextBlock>("Status").Text.Contains("RGBA8 DDS"),"Missing conversion notice.");
                await Run("ApplyFile");
                var applied=MaterialOverrideProject.Open(folder,token);
                Require(applied.Revision==prior.Revision+1 && applied.Read(source,token).SequenceEqual(image==good?lightImage:darkImage),
                    "Saved wrong project bytes.");
                Require(File.ReadAllBytes(good).SequenceEqual(firstFile) && File.ReadAllBytes(alternate).SequenceEqual(secondFile),
                    "The input image changed.");
                Require(Get<Button>("InspectExport").IsEnabled,"Plan inspection unavailable after save.");
                var planBefore = MaterialOverrideProject.Open(folder,token).Journal.ToUtf8();
                if(source.Catalog==110970)
                {
                    Click("InspectExport");
                    Click("Restore");
                    await Work();
                    Same(changed,"Cancelled inspection lost preview");
                    Require(Get<TextBox>("PlanDetails").Visibility==Visibility.Collapsed &&
                        Get<TextBlock>("PlanStatus").Text.Contains("cancelled",StringComparison.OrdinalIgnoreCase),
                        "Cancelled inspection retained result.");
                    Require(MaterialOverrideProject.Open(folder,token).Journal.ToUtf8().SequenceEqual(planBefore),
                        "Cancelled inspection changed journal.");
                }
                await Run("InspectExport");
                Require(MaterialOverrideProject.Open(folder,token).Journal.ToUtf8().SequenceEqual(planBefore),
                    "Inspect changed journal.");
                Same(changed,"Inspect changed preview");
                if(source.Catalog==110970)
                {
                    var details=Get<TextBox>("PlanDetails");
                    Require(details.IsReadOnly && details.Visibility==Visibility.Visible &&
                        details.Text.Contains(source.TextureMember) && details.Text.Contains("LIMITATIONS") &&
                        details.Text.Contains("FILETEXT metadata: byte-identical round trip verified") &&
                        details.Text.Contains("Round-trip SHA-256: ") &&
                        details.Text.Contains("not a file offset") && Get<TextBlock>("PlanStatus").Text.Contains("not supported"),
                        "Missing verified native binding or export limitation: "+Get<TextBlock>("PlanStatus").Text);
                }
                await Run("Restore");
                Same(original,"Original");
                await Run("Reopen");
                await Run("PreviewSaved");
                Same(changed,"Reopen");
                await Run("Undo");
                Same(original,"Project undo");
                var undone=MaterialOverrideProject.Open(folder,token);
                Require(undone.Revision==prior.Revision+2 && !undone.Journal.Active().Any(),"Persistent undo failed.");
                Require(!Get<Button>("InspectExport").IsEnabled && Get<TextBox>("PlanDetails").Visibility==Visibility.Collapsed,
                    "Undo left a stale export plan.");
                if(source.Catalog==229453 && light)
                {
                    await Run("PreviewFile");
                    var external=undone.Set(source,lightImage,token);
                    await Run("ApplyFile");
                    Require(MaterialOverrideProject.Open(folder,token).Revision==external.Revision &&
                        !Get<Button>("ApplyFile").IsEnabled && Get<TextBlock>("Status").Text.Contains("Reopen"),
                        "Stale writer did not fail safely.");
                    Same(original,"Stale apply");
                    await Run("Reopen");
                    await Run("Undo");
                    Same(original,"Recovered after external write");
                }
                Console.WriteLine($"PASS UI {(light?"light":"dark")} {source.Catalog} part {key.Primitive} slot {key.Slot} original {Hash(original)} replacement {Hash(changed)} undo {Hash(capture())}.");
            }
            finally { palette.GetMethod("Dispose")!.Invoke(null,null); }
        }
    }
}
