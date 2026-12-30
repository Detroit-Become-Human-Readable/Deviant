using System.IO;
using Deviant.Assets;
using Deviant.Audio;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Audio;
using Deviant.Formats.Audio.Model;
using NAudio.Wave;

namespace Deviant.Desktop;

// Retail PC profile only. No name searches, adjacent occurrences, external streams or substitute media.
internal static class MenuMusicSource
{
    private const string Index = "e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    private const string EventHash = "b6ca7bb95639565cad0404d7727f0700b0897c702eeb48b7d5c04a7dd0c05868";
    private const string MediaHash = "f58dfa822958b430632cda85751eb61b6e6cd7512895741e427d5b5f2a1bb683";
    // Original WEM smpl region, with vgmstream's exclusive end. FL FR SL SR.
    private const int First = 192961, End = 34032722, Frames = 34234619;

    internal static Task<LoopingPcm> OpenAsync(ArchiveSnapshot source, AudioToolPaths tools,
        AssetMemoryBudget budget, CancellationToken token) => Task.Run(async () =>
    {
        if (source.IndexContentId != Index || source.Records.Count <= 136982 ||
            source.Records[136942] is not { Type:1022, Id:459, Package:11, StoredSize:92 } ||
            source.Records[136943] is not { Type:29, Id:7383, Package:11, Offset:104732672, StoredSize:30267776 } ||
            source.Records[136982] is not { Type:1023, Id:13076, Package:11, Offset:191264768, StoredSize:89 })
            throw new InvalidDataException("Unsupported menu music source.");
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetTempPath())!);
        if (drive.AvailableFreeSpace < 384L*1024*1024) throw new IOException("Insufficient preview space.");

        await using var lease = ArchiveSourceSession.Acquire(source,(bytes,reason)=>budget.Reserve(bytes,reason));
        var selected = await new DetroitAudioSnapshotReader().ReadSelectedMediaAsync(source,
            new(Index,136943,"media/232ADE1E/2"),new(Index,136942),token).ConfigureAwait(false);
        var media = selected.Media;
        // Play_DT_MENU_PGW_BACKGROUND_LP has one Play and a separate 0x1E02
        // control on the same object. The application owns the random seek.
        if (selected.Bank is not { Id:2744204374, Name:"BNK_MAIN_MENU", Version:120 } bank ||
            bank.AmbiguousObjectIds.Count!=0 ||
            !bank.Objects.TryGetValue(2595868961,out var ev) || ev is not {Type:4,Actions:[197700792,250278204]} ||
            !bank.Objects.TryGetValue(197700792,out var play) ||
            play is not {Type:3,ActionType:0x0403,TargetId:684359317,TargetBankId:2744204374,TargetFlags:0} ||
            !bank.Objects.TryGetValue(250278204,out var control) ||
            control is not {Type:3,ActionType:0x1e02,TargetId:684359317} ||
            !bank.Objects.TryGetValue(684359317,out var sound) ||
            sound is not {Type:2,Sources:[{Id:590011934,StreamType:0,PluginId:0x40001,InMemorySize:24826791}]} ||
            media is not {Id:590011934,SampleRate:48000,Channels:4,State:MediaState.CompleteEmbedded,
                Slice:{Offset:108797538,Length:24826791}} || !MediaPolicy.IsComplete(media))
            throw new InvalidDataException("Unverified menu music mapping.");

        string file=source.Records[136943].VolumeName;
        await using var proof=await new SourceExtentVerifier().AcquireAsync(source,
            [new(file,191264768,89,EventHash),new(file,media.Slice.Offset,media.Slice.Length,MediaHash)],
            token,maximumBytes:25*1024*1024,maximumExtentCount:2).ConfigureAwait(false);
        var catalog=new AudioCatalog
        {
            SourcePath=source.IndexPath,IndexContentId=Index,IndexStamp=source.IndexStamp,
            SourceVolumes=source.Volumes.ToList(),PhysicalSourceStamp=source.PhysicalSourceStamp,
            Fingerprint=SourceIdentity.DerivedCacheKey(Index,source.PhysicalSourceStamp)
        };
        var previews=new PreviewService(new AudioService(tools, processingLimits:new AudioProcessingLimits(
            MaximumMaterializedInputBytes:25*1024*1024,MaximumWavFileBytes:264L*1024*1024,
            MaximumNativeWorkingSetBytes:256L*1024*1024,MaximumChannels:4,MaximumSampleRate:48000)));
        var preview=await previews.CreateAsync(catalog,media,cancellationToken:token).ConfigureAwait(false);
        WaveFileReader? reader=null;
        try
        {
            token.ThrowIfCancellationRequested();
            proof.EnsureUnchanged();
            reader=new WaveFileReader(preview.WavPath);
            if (reader.WaveFormat is not {SampleRate:48000,Channels:4,BitsPerSample:16,BlockAlign:8} ||
                reader.Length!=Frames*8L) throw new InvalidDataException("Unexpected menu PCM format or length.");
            return new LoopingPcm(reader,4,First,End,Random.Shared.Next(First,End),preview);
        }
        catch
        {
            reader?.Dispose();
            await preview.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    },token);
}
