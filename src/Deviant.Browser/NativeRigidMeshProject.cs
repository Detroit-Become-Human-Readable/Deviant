using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Core;

namespace Deviant.Browser;

/// <summary>A portable set of exact mesh recipes, not native game data.
/// The original child wires (including optional fields) are preserved verbatim.
/// This version represents distinct mesh replacements and optional local NODE offsets in one native container.</summary>
public sealed class NativeRigidMeshProject:IDisposable
{
    private const int HeaderLength=16,EntryHeaderLength=36;
    public const int MaximumBytes=64<<20;
    private NativeRigidMeshRecipe[]? recipes;
    private NativeRigidMeshProject(NativeRigidMeshRecipe[] recipes)
    {this.recipes=recipes;}

    public IReadOnlyList<NativeRigidMeshReceipt> Receipts=>
        (recipes??throw new ObjectDisposedException(nameof(NativeRigidMeshProject))).Select(r=>r.Receipt).ToArray();
    public string NativeCompatibility=>"Unverified";
    public bool CanRegisterLive=>false;

    /// <summary>Read strictly bounded checksummed entries; no original game bytes are
    /// included and no source or output is opened by the parser.</summary>
    public static NativeRigidMeshProject Read(ReadOnlyMemory<byte> source,AssetMemoryBudget budget,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(budget);token.ThrowIfCancellationRequested();
        var wire=source.Span;
        if(wire.Length is <HeaderLength or >MaximumBytes||!wire[..8].SequenceEqual("DMSHPRJ1"u8)||
            BinaryPrimitives.ReadInt32LittleEndian(wire[12..])!=wire.Length)
            throw Bad("Malformed or oversized mesh project.");
        int count=BinaryPrimitives.ReadInt32LittleEndian(wire[8..]);
        if(count is <2 or >16)throw Bad("Mesh project must contain two to sixteen recipes.");
        var children=new List<NativeRigidMeshRecipe>(count);int at=HeaderLength;
        try
        {
            for(int i=0;i<count;i++)
            {
                token.ThrowIfCancellationRequested();
                if(wire.Length-at<EntryHeaderLength)throw Bad("Truncated project entry.");
                int length=BinaryPrimitives.ReadInt32LittleEndian(wire[at..]);
                if(length<80||length>wire.Length-at-EntryHeaderLength)throw Bad("Invalid project entry length.");
                var entry=wire.Slice(at+EntryHeaderLength,length);
                if(!SHA256.HashData(entry).AsSpan().SequenceEqual(wire.Slice(at+4,32)))
                    throw Bad("Mesh project entry digest mismatch.");
                children.Add(NativeRigidMeshRecipe.Read(source.Slice(at+EntryHeaderLength,length),budget,token));
                at=checked(at+EntryHeaderLength+length);
            }
            if(at!=wire.Length)throw Bad("Unexpected project suffix.");
            var sorted=NativeRigidArchivePreview.ValidateBatch(children);
            token.ThrowIfCancellationRequested();
            return new(sorted);
        }
        catch{foreach(var child in children)child.Dispose();throw;}
    }

    /// <summary>Build a canonical project order and validate every entry against
    /// the actual local archive, not just the wire checksum.</summary>
    public static async Task<byte[]> CreateVerifiedAsync(ArchiveSnapshot source,
        IReadOnlyList<ReadOnlyMemory<byte>> entries,AssetMemoryBudget budget,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(source);ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(budget);token.ThrowIfCancellationRequested();
        if(entries.Count is <2 or >16)throw Bad("Mesh project must contain two to sixteen recipes.");
        // Validate lengths before any allocation. Read each raw input once and retain its
        // wire bytes in the final project, never reserialize its JSON.
        long total=HeaderLength;
        foreach(var entry in entries)
        {
            if(entry.Length<80)throw Bad("Invalid project entry length.");
            total=checked(total+EntryHeaderLength+entry.Length);
            if(total>MaximumBytes)throw Bad("Mesh project exceeds the portable size limit.");
        }
        using var reservation=budget.Reserve(total,"portable mesh project creation");
        var ordered=new List<(uint Id,ReadOnlyMemory<byte> Entry)>();
        foreach(var entry in entries)
        {
            using var child=NativeRigidMeshRecipe.Read(entry,budget,token);
            ordered.Add((child.Receipt.NativeMeshId,entry));
        }
        byte[] wire=new byte[(int)total];
        "DMSHPRJ1"u8.CopyTo(wire);BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(8),entries.Count);
        BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(12),wire.Length);
        int at=HeaderLength;
        foreach(var (_,entry) in ordered.OrderBy(x=>x.Id))
        {
            token.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(at),entry.Length);
            SHA256.HashData(entry.Span).CopyTo(wire,at+4);
            entry.Span.CopyTo(wire.AsSpan(at+EntryHeaderLength));at+=EntryHeaderLength+entry.Length;
        }
        using var project=Read(wire,budget,token);
        _=await project.ReplayAsync(source,budget,token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return wire;
    }

    public Task<NativeRigidArchiveBundle> ReplayAsync(ArchiveSnapshot source,AssetMemoryBudget budget,CancellationToken token=default)
        =>NativeRigidArchivePreview.CreateBatchAsync(source,
            recipes??throw new ObjectDisposedException(nameof(NativeRigidMeshProject)),budget,token);

    public void Dispose()
    {
        var held=Interlocked.Exchange(ref recipes,null);
        if(held!=null)foreach(var child in held)child.Dispose();
    }
    private static InvalidDataException Bad(string reason)=>new(reason);
}
