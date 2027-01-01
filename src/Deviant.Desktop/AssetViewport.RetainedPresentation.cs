using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using HelixToolkit.SharpDX.Utilities;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Texture2D=SharpDX.Direct3D11.Texture2D;

namespace Deviant.Desktop;

public partial class AssetViewport
{
    // Only an already rendered actor pose may be retained. A small optional
    // readback from the application's own render target does not capture the
    // user's desktop or alter the live renderer's camera or dimensions.
    private Image? retainedPoseImage;
    internal IDisposable? TryRetainPosePresentation(out string refusal)
    {
        Dispatcher.VerifyAccess();
        refusal="view unavailable";
        if(disposed||poseSequence==0||snapshot is not {} source||service is null||
            LastRenderException is not null||!RenderView.IsVisible||RenderView.Parent is not Grid grid)return null;
        // A host deferred by CheckPresentation still owns the completed,
        // unchanged backbuffer. Reading it does not start a new draw.
        refusal="host unavailable";
        if(RenderView.RenderHost is not {} host||!host.IsRendering&&!ReferenceEquals(host,deferredHost)||
            host.RenderBuffer?.BackBuffer?.Resource is not Texture2D buffer||
            host.EffectsManager?.Device is not {} device)return null;
        AssetMemoryBudget.Reservation? held=null;
        try
        {
            var desc=buffer.Description;
            refusal="format or extent";
            if(desc.Format!=Format.B8G8R8A8_UNorm||desc.SampleDescription.Count!=1||
                desc.Width<1||desc.Height<1||desc.ArraySize!=1||desc.MipLevels!=1||
                (long)desc.Width*desc.Height>1_048_576)return null;
            refusal="memory budget";
            using var timing=AssetLoadDiagnostics.Measure("MixedPoseRetainedPresentation");
            long bytes=checked((long)desc.Width*desc.Height*4);
            // Count the WPF bitmap and staging resource, with room for row alignment.
            if(source.MemoryBudget.MaximumBytes-source.MemoryBudget.UsedBytes<bytes*3+65536)return null;
            held=source.MemoryBudget.Reserve(bytes*3+65536,"retained animation presentation");
            using var gpu=service.ReserveGpu(bytes+65536,"animation presentation staging");
            refusal="staging or readback";
            var context=device.ImmediateContext;
            if(!ScreenCapture.CaptureTexture(context,buffer,out var staging))return null;
            BitmapSource bitmap;
            using(staging)
            {
                var mapped=context.MapSubresource(staging,0,MapMode.Read,SharpDX.Direct3D11.MapFlags.None);
                try
                {
                    if(mapped.DataPointer==IntPtr.Zero||mapped.RowPitch<desc.Width*4||
                        (long)mapped.RowPitch*desc.Height>bytes*2)return null;
                    bitmap=BitmapSource.Create(desc.Width,desc.Height,96,96,PixelFormats.Bgr32,null,
                        mapped.DataPointer,checked(mapped.RowPitch*desc.Height),mapped.RowPitch);
                    bitmap.Freeze();
                }
                finally{context.UnmapSubresource(staging,0);}
            }
            // Keep one overlay in the visual tree instead of rebuilding it
            // on every frame. Its source and budget are released at commit.
            if(retainedPoseImage is null)
            {
                retainedPoseImage=new Image{Stretch=Stretch.Fill,IsHitTestVisible=true,Visibility=Visibility.Hidden};
                grid.Children.Insert(grid.Children.IndexOf(RenderView)+1,retainedPoseImage);
            }
            var image=retainedPoseImage;
            image.Source=bitmap;image.Visibility=Visibility.Visible;
            var lease=new RetainedPosePresentation(image,held);
            held=null;refusal="";
            return lease;
        }
        catch(Exception error)when(error is global::SharpDX.SharpDXException or InvalidOperationException or
            ViewportGpuBudgetException||error is ArchiveException{Code:"AssetMemoryLimit"})
        {
            // Retention is optional; never prevent normal validated playback.
            System.Diagnostics.Debug.WriteLine("Unable to retain previous viewport frame: "+error.Message);
            return null;
        }
        finally{held?.Dispose();}
    }

    private sealed class RetainedPosePresentation(Image image,AssetMemoryBudget.Reservation memory):IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            if(disposed)return;
            disposed=true;
            try{image.Visibility=Visibility.Hidden;image.Source=null;}
            finally{memory.Dispose();}
        }
    }
}
