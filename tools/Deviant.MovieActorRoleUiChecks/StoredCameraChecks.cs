using System.IO;
using System.Numerics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Desktop;
using Deviant.Formats.Narrative;
using HelixToolkit.Wpf.SharpDX;
using Slot = Deviant.Browser.CinematicSequenceSession.SlotFrame;

partial class Program
{
    sealed class CameraFixtureFrame(ICutscenePreviewFrame inner, CinematicTimelinePreview.StoredFrame? stored)
        : ICutscenePreviewFrame
    {
        public double TimelineSeconds => inner.TimelineSeconds;
        public IReadOnlyList<Slot?> Slots => inner.Slots;
        public IReadOnlyList<float> SourceSeconds => inner.SourceSeconds;
        public IReadOnlyList<string?> UnavailableReasons => inner.UnavailableReasons;
        public CinematicTimelinePreview.StoredFrame? Stored => stored;
        public void Dispose() => inner.Dispose();
    }

    sealed partial class MaterialFixture
    {
        private CinematicTimelinePreview? CameraTimeline;
        private CinematicTimelinePreview? primaryOnly;

        public void PrepareCameraChecks(MovieTimelineDocument doc, MovieTimelineDocument cameraOnly, MovieTimelineAction other,
            AssetMemoryBudget budget, CancellationToken token)
        {
            var project = typeof(CinematicTimelinePreview).GetMethod("Project", FrameMethods)!
                .CreateDelegate<Func<MovieTimelineDocument,MovieTimelineAction,string,AssetMemoryBudget,
                    CancellationToken,CinematicTimelinePreview>>();
            CinematicTimelinePreview Fixture(params MovieTimelineAction[] actions) =>
                project(new(0,0,0,actions,default,"test") { DeclaredActionCount=actions.Length },
                    actions[0],"isolated primary test",budget,token);
            CameraTimeline = Own(project(doc,doc.Actions[81],Name,budget,token));
            var first = doc.Actions[70];
            if (CameraTimeline.SampleStored(Start) is not { CameraPose:null, CameraIssue: { } reason } ||
                !reason.Contains("modifier",StringComparison.Ordinal))
                throw new InvalidDataException("The full list must refuse its active camera modifiers.");
            // Separate positive control: the actual primary track in a test-only, single-action list.
            // This never changes the full list or treats the modified shot as runnable.
            primaryOnly = Own(Fixture(first));
            var relative = first with { Shot=first.Shot! with
                { Shots=[first.Shot.Shots.Single() with { RawKey=1 }] } };
            void Refuse(string issue,params MovieTimelineAction[] actions)
            {
                using var timeline = Fixture(actions);
                if (timeline.SampleStored(Start) is not { CameraPose:null, CameraIssue: { } why } ||
                    !why.Contains(issue,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Missing camera refusal: "+issue);
            }
            Refuse("target",relative);
            Refuse("overlapping",first,first with { Index=100 });
            Refuse("primary",first with { Shot=first.Shot with { Shots=[] } });
            Refuse("modifier",first,doc.Actions[74]);
            Refuse("timing",first,doc.Actions[74] with { StoredEnd=-1 });
            Refuse("No active",doc.Actions[81]);
            using var unmodified = project(cameraOnly,cameraOnly.Actions.Single(),"camera only",budget,token);
            using var second = Fixture(other);
            foreach(var (timeline,action) in new[]{(primaryOnly,first),(second,other),(unmodified,cameraOnly.Actions.Single())})
            {
                var track=MovieCameraTrack.Create(action,token)??throw new InvalidDataException("Missing control track.");
                foreach(double time in new[]{track.StartSeconds,(track.StartSeconds+track.EndSeconds)/2,
                    Math.BitDecrement(track.EndSeconds),track.StartSeconds})
                {
                    var frame=timeline.SampleStored(time);
                    if(frame.CameraPose==null||frame.CameraPose!=track.Sample(time)||frame.CameraIssue!=null)
                        throw new InvalidDataException("Stored camera and timeline diverged.");
                }
                if(timeline.SampleStored(track.EndSeconds).CameraPose!=null)
                    throw new InvalidDataException("Camera escaped its half-open interval.");
            }
            Console.WriteLine("PASS intact camera-only list, isolated primaries from two scripts, exclusive endpoints, target, overlap, gaps and modifier refusals.");
        }

        private async Task CheckCameraPublication(CutsceneSequencePreviewWindow window,Viewport3DX render,
            Func<ColorWitness> capture,ColorWitness level,CancellationToken token)
        {
            T Field<T>(string name) => (T)window.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
            var toggle=Field<CheckBox>("storedShot");
            var message=Field<TextBlock>("shotStatus");
            if(toggle.IsChecked==true||toggle.IsEnabled||!message.Text.Contains("modifier",StringComparison.Ordinal))
                throw new InvalidDataException("Modified shot incorrectly offered.");
            var full=CameraTimeline;
            CameraTimeline=primaryOnly;
            await window.SeekAsync(0);
            if(!toggle.IsEnabled||render.Camera is not OrthographicCamera)
                throw new InvalidDataException("Camera not optional or unavailable.");
            toggle.IsChecked=true;
            void Projection(double elapsed)
            {
                token.ThrowIfCancellationRequested();
                var time=Start+elapsed;
                var frame=primaryOnly!.SampleStored(time).CameraPose!;
                if(window.PublishedTimelineSeconds!=time||render.Camera is not PerspectiveCamera camera||
                    frame.ScriptView is not {} scriptView)throw new InvalidDataException("Unsynchronized camera.");
                var view=camera.CreateViewMatrix();
                foreach(var p in new[]{Vector3.Zero,Vector3.UnitX,Vector3.UnitY,Vector3.UnitZ})
                    if(Vector3.Distance(Vector3.Transform(p,view),Vector3.Transform(p,scriptView))>.0003f)
                        throw new InvalidDataException("Handedness or row basis mismatch.");
                double aspect=720d/480;
                var projection=camera.CreateProjectionMatrix(aspect);
                double expected=1/Math.Tan(frame.HorizontalFovDegrees*Math.PI/360);
                if(Math.Abs(projection.M11-expected)>.0001||Math.Abs(projection.M22-expected*aspect)>.0001||
                    projection.M34!=-1)throw new InvalidDataException("Wrong projection or aspect.");
            }
            Projection(0);
            var a=capture();
            var previous=window.PublishedSequence;
            window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using(var wait=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                wait.CancelAfter(TimeSpan.FromSeconds(8));
                while(window.PublishedSequence==previous || window.PublishedTimelineSeconds is null)
                    await Task.Delay(5,wait.Token);
            }
            window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(window.PublishedTimelineSeconds is not {} played || played<=Start || played>=End)
                throw new InvalidDataException("No live dispatcher camera frame.");
            Projection(played-Start);
            double mid=(End-Start)*.5;
            await window.SeekAsync(mid);
            Projection(mid);
            var b=capture();
            CameraTimeline=full;
            await window.SeekAsync(0);
            if(toggle.IsEnabled||render.Camera is not OrthographicCamera||capture().ColorHash!=level.ColorHash)
                throw new InvalidDataException("Unsupported modifier did not restore level framing.");
            CameraTimeline=primaryOnly;
            await window.SeekAsync(0);
            Projection(0);
            if(a.ColorHash==level.ColorHash||a.ColorHash==b.ColorHash||capture().ColorHash!=a.ColorHash)
                throw new InvalidDataException("Camera playback or reverse pixel mismatch.");
            render.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,120)
                {RoutedEvent=System.Windows.Input.Mouse.PreviewMouseWheelEvent});
            if(toggle.IsChecked==true || render.Camera is not OrthographicCamera)
                throw new InvalidDataException("Manual camera input failed to leave stored mode.");
            toggle.IsChecked=true;
            Field<Button>("levelView").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(toggle.IsChecked==true||render.Camera is not OrthographicCamera)
                throw new InvalidDataException("Level reset failed.");
            CameraTimeline=full;
            Console.WriteLine($"PASS isolated primary DX11 pixels {a.Pixels}/{b.Pixels}, playback at {played:R}, synchronized projection, modifier fallback, backward pixels and level reset.");
        }

        private async Task CheckMeshCamera(CutsceneSequencePreviewWindow window)
        {
            var fullTimeline=CameraTimeline;
            CameraTimeline=primaryOnly;
            await window.SeekAsync(0);
            T Field<T>(string name)=>(T)window.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
            var toggle=Field<CheckBox>("storedShot");
            var canvas=Field<CinematicRigCanvas>("rigCanvas");
            var viewport=canvas.Children.OfType<Viewport3D>().Single();
            toggle.IsChecked=true;
            var frame=primaryOnly!.SampleStored(Start).CameraPose!;
            if(viewport.Camera is not System.Windows.Media.Media3D.PerspectiveCamera camera ||
                camera.FieldOfView!=frame.HorizontalFovDegrees || camera.Position.X!=frame.Position.X)
                throw new InvalidDataException("WPF camera must use the stored horizontal angle.");
            CameraTimeline=fullTimeline;
            await window.SeekAsync(0);
            if(viewport.Camera is not System.Windows.Media.Media3D.OrthographicCamera||toggle.IsEnabled)
                throw new InvalidDataException("WPF camera fallback failed.");
            Console.WriteLine("PASS WPF mesh camera horizontal field of view and fallback.");
        }
    }
}
