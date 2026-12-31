using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Desktop;
using Deviant.Formats.Models;
using Input=Deviant.Browser.CinematicRigLayout.Input;
using Slot=Deviant.Browser.CinematicSequenceSession.SlotFrame;

partial class Program
{
    private sealed class MeshProof(string[] digests,AssetMemoryBudget budget):IDisposable
    {
        readonly Stack<IDisposable> leases=new();
        readonly List<Func<float,bool,ModelAnimationFrame>> prepare=[];
        int admitted;
        T Own<T>(T item) where T:IDisposable {leases.Push(item);return item;}
        public void Dispose(){while(leases.TryPop(out var item))item.Dispose();}

        public async Task AdmitAsync(NativeContainerLease container,NativeAnimationRigBinding motion,uint rigId,CancellationToken token)
        {
            int index=admitted++;
            (int ordinal,uint catalogId,int model)=rigId switch
            {
                356=>(177407,1250u,177508),502=>(229453,1750u,229454),688=>(229093,819u,229094),
                _=>throw new InvalidDataException("Unreviewed rig.")
            };
            var source=container.Snapshot;
            var catalog=new ResourceIdentity(source.IndexContentId,ordinal);
            var record=source.Records[ordinal];
            if(container.Identity.Ordinal!=model||record.Type!=3||record.Id!=catalogId||record.StoredSize is <36 or >36884)
                throw new InvalidDataException("Unexpected catalog.");
            var bytes=await new ArchiveResourceResolver(source).ReadAsync(catalog,0,(int)record.StoredSize,token);
            var table=MovieCinematicBulkIndex.ParseOuterReferences(bytes,out int last);
            if(last+16!=bytes.Length||!bytes.AsSpan(last,8).SequenceEqual("LOADCONT"u8)||
                table.GetValueOrDefault((29u,source.Records[model].Id))!=1||table.Keys.Count(k=>k.Item1==29)!=1)
                throw new InvalidDataException("Unqualified catalog pair.");
            await using var provider=new CatalogReferenceProvider(source,budget);
            using var refs=await provider.ReadAsync(catalog,token);
            var desc=new AssetDescriptor(motion.SkeletonIdentity,container.Revision,"Characters","Exact actor",null,
                AssetAvailability.Available,AssetCompleteness.Partial,AssetCapabilities.Preview,[],container.SourceExtents);
            var binding=new CharacterModelBindingReader().Read(container,desc,catalog,refs.Result,new(IncludeAnimationLinks:false),token);
            if(binding.Diagnostic!=null||binding.SelectedIdentity!=motion.SkeletonIdentity||binding.CatalogIdentity!=catalog)
                throw new InvalidDataException("Unqualified model.");
            var lod=binding.Lods.First(l=>l.Selection!=null&&l.Diagnostic==null);
            var selection=lod.Selection!;
            if(lod.LodOrdinal!=0||lod.MeshDataResolution.Status!=ReferenceStatus.Unique||
                lod.MeshDataResolution.Candidates.Single()!=selection.MeshIdentity||lod.GroupIndex!=selection.GroupIndex)
                throw new InvalidDataException("Unqualified LOD0.");
            var frame=container.Directory.Objects.Single(x=>x.Identity==selection.MeshIdentity&&x.NativeType==2130);
            if(!new NativeMeshDataReader().TryRead(frame,out var data,out var error,token)||data==null)throw new InvalidDataException(error);
            var header=frame.RawHeader;
            if(frame.WrapperFlag!=1||frame.WrapperCount!=1||header.Length is not (51 or 52)||
                container.Directory.DeclaredRemainderExtent is not {} remainder)throw new InvalidDataException("Mesh descriptor.");
            uint stored=BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan()[^16..]);
            uint decoded=BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan()[^12..]);
            uint offset=BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan()[^8..]);
            if(stored is <16 or >12582912||decoded is 0 or >67108864||offset>remainder.Length||stored>remainder.Length-offset)
                throw new InvalidDataException("Mesh range.");
            var parts=data.Groups[selection.GroupIndex].Parts;
            var digest=RootHash(System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant(
                $"{model}|{rigId}|{selection.MeshIdentity.MemberPath}|{selection.GroupIndex}|{offset}|{stored}|{decoded}|{RootHash(frame.RawPayload.Span)}")));
            Console.WriteLine($"{model} LOD0 {selection.MeshIdentity.MemberPath} group {selection.GroupIndex}, {parts.Count} parts, {parts.Sum(p=>(long)p.VertexCount)} vertices, stored {stored}, decoded {decoded}, digest {digest}");
            if(digests.Length!=3)return;
            if(digests[index]!=digest)throw new InvalidDataException("Reviewed mesh changed.");
            var session=Own(await NativeSkeletonBindingSession.FromContainerAsync(container,binding,container.Revision,token));
            var rig=Own(session.AcquireLease());
            Own(budget.Reserve(parts.Sum(x=>checked(x.VertexCount*128L+x.IndexCount*4L+4096L)),"directed mesh"));
            using var gpu=await NativeGpuReader.ReadAsync(container,selection.MeshIdentity,token);
            var content=gpu.Decoded.Value??throw new InvalidDataException("Mesh decode.");
            var extent=new DecodedExtent(data.Identity,0,content.ActualDecodedLength);
            var attributes=Own(new NativeSkinningAttributeDecoder().Decode(data,content.DecodedPrefix,selection.GroupIndex,
                budget.Reserve,gpuExtent:extent,token:token));
            var geometry=new NativeMeshGeometryDecoder().DecodeSkinSource(data,content.DecodedPrefix,selection.GroupIndex,attributes.Document,token,extent);
            var mesh=new RenderMesh(data.Identity,selection.GroupIndex,geometry){CatalogIdentity=catalog,SkinSourceGeometry=geometry,
                SkinSourceMetadata=data,SkinAttributes=attributes.Document};
            var skin=Own(NativeModelBindFbxInputs.Create(container,mesh,rig,budget,token));
            if(skin.Skeleton.Skins.Count!=parts.Count||geometry.Primitives.Count!=parts.Count)
                throw new InvalidDataException("Partial skin.");
            var keys=motion.Joints.ToDictionary(j=>j.NodeOrdinal,j=>$"{motion.SkeletonIdentity.Key}/joint/{j.NodeOrdinal}");
            prepare.Add((seconds,inPlace)=>StrictFrame(geometry,skin.Skeleton,motion,keys,seconds,true,budget,token,inPlace));
        }

        public async Task CheckAsync(Func<double,Input[]> inputs,double start,double end,CancellationToken token)
        {
            long initial=budget.UsedBytes;
            foreach(int count in new[]{2,3})
            {
                long compared=0;float maxError=0;string? firstHash=null;
                foreach(double t in new[]{start,(start+end)*.5,Math.BitDecrement(end),start})
                {
                    var actors=inputs(t)[..count];
                    var layout=CinematicRigLayout.Project(actors,t,token);
                    var slots=new Slot?[count];
                    try
                    {
                        for(int i=0;i<count;i++)
                            slots[i]=new(actors[i].ActionIndex,actors[i].Seconds,prepare[i](actors[i].Seconds,false),actors[i].Binding.ClipIdentity);
                        using var result=await CinematicMeshFrame.CreateAsync(layout,slots,budget,null,token);
                        if(!result.Models.IsFrozen||result.Models.Children.Count!=count)throw new Exception("Incomplete model group.");
                        for(int i=0;i<count;i++)
                        {
                            // The comparison path skins in place, then applies the independently qualified complete owner.
                            using var baseline=prepare[i](actors[i].Seconds,true);
                            var model=(GeometryModel3D)result.Models.Children[i];
                            var geometry=(MeshGeometry3D)model.Geometry;
                            int at=0;
                            foreach(var primitive in baseline.Primitives.Values)
                            foreach(var point in primitive.Positions)
                            {
                                if((at&1023)==0)token.ThrowIfCancellationRequested();
                                var actual=model.Transform.Transform(geometry.Positions[at++]);
                                var expected=Vector3.Transform(point,layout.Poses[i].Owner);
                                float error=Vector3.Distance(expected,new Vector3((float)actual.X,(float)actual.Y,(float)actual.Z));
                                if(!float.IsFinite(error)||error>.00015f)throw new Exception($"Unexpected vertex error {error:R}");
                                maxError=Math.Max(maxError,error);compared++;
                            }
                            if(at!=geometry.Positions.Count)throw new Exception("Mismatched vertex count.");
                        }
                        if(t==start||t==(start+end)*.5)
                        {
                            using var raster=budget.Reserve(12L<<20,"unshown mesh raster");
                            string hash=Draw(result);
                            firstHash??=hash;
                            if((firstHash==hash)!=(t==start))throw new Exception("Motion or backward draw failed.");
                        }
                    }
                    finally{foreach(var s in slots)s?.Pose.Dispose();}
                    if(budget.UsedBytes!=initial)throw new Exception("Mesh frame reservation leak.");
                }
                Console.WriteLine($"PASS {count} actors, {compared} transformed vertices, max error {maxError:R}, identical backward render.");
            }
        }

        private static string Draw(CinematicMeshFrame frame)
        {
            string? hash=null;Exception? error=null;
            var thread=new Thread(()=>
            {
                try
                {
                    var view=new CinematicRigCanvas(new[]{"Alice","Luther","Kara"}.Take(frame.Layout.Poses.Count));
                    view.Present(frame.Layout,mesh:frame);
                    view.Measure(new Size(960,540));view.Arrange(new Rect(0,0,960,540));view.UpdateLayout();
                    var target=new RenderTargetBitmap(960,540,96,96,PixelFormats.Pbgra32);
                    // Exclude the 2D overlay, actor names and origin rings from pixel evidence.
                    target.Render(view.Children.OfType<System.Windows.Controls.Viewport3D>().Single());
                    var pixels=new byte[960*540*4];target.CopyPixels(pixels,960*4,0);
                    int blue=0,orange=0,purple=0;
                    for(int i=960*4*40;i<960*4*500;i+=4)
                    {
                        int b=pixels[i],g=pixels[i+1],r=pixels[i+2];
                        if(b>80&&b-r>45&&g>r)blue++;
                        if(r>80&&r-b>45)orange++;
                        if(b>80&&b-r>12&&r-g>8)purple++;
                    }
                    Console.WriteLine($"Solid actor pixels {blue}/{orange}/{purple}");
                    if(blue<200||orange<200||(frame.Layout.Poses.Count==3?purple<200:purple!=0))throw new Exception("Actor silhouette absent or extra.");
                    hash=RootHash(pixels);
                    view.Present(null);
                }
                catch(Exception e){error=e;}
                finally{System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();}
            }){IsBackground=true};
            thread.SetApartmentState(ApartmentState.STA);thread.Start();
            thread.Join();
            if(error!=null)throw new Exception("Unshown WPF draw failed.",error);
            return hash!;
        }
    }
}
