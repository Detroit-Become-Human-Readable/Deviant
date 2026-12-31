using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Deviant.Assets;
using Deviant.Browser;
using Project = Deviant.Browser.MaterialOverrideProject;

internal static class MaterialProjectChecks
{
    // Only tamper with files created by this fixture, inside a fresh test directory.
    public static void Run(string scratch)
    {
        string root = Path.GetFullPath(scratch);
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("Expected an existing scratch directory.");
        string At(string name) => Path.Combine(root,name);
        static void Require(bool ok) { if (!ok) throw new InvalidOperationException("Project check failed."); }
        static void Reject<T>(Action call) where T : Exception
        {
            try { call(); }
            catch (T) { return; }
            throw new InvalidOperationException("Expected " + typeof(T).Name);
        }
        static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
        static void WriteNew(string path, byte[] data)
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(data);
        }
        static void AddSnapshot(string directory, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            WriteNew(Path.Combine(directory, $"revision-0001-{Hash(bytes)}.json"), bytes);
        }

        var revision = new SourceRevision(new string('a',64), new string('b',64));
        var key = new MaterialSlotKey(111, "dc-object/2/2130/8", 0, 2, 1);
        var slot = new MaterialSlotReceipt(revision,key,110,"dc-object/3/2133/9",
            "dc-object/4/2137/10",112,new string('c',64));
        var other = slot with { Key=key with { Primitive=3 } };
        byte[] first = "custom asset alpha"u8.ToArray();
        byte[] second = "custom asset beta"u8.ToArray();
        string main = At("project");
        var original = Project.Create(main);
        Reject<IOException>(()=>Project.Create(main));
        Reject<ArgumentException>(()=>Project.Open("relative"));
        Reject<ArgumentException>(()=>Project.Create(At("project/../escape")));
        Require(!Directory.Exists(At("escape")));
        Reject<IOException>(()=>Project.Open(root));
        if (Directory.Exists(At("link")))
        {
            Require((File.GetAttributes(At("link")) & FileAttributes.ReparsePoint)!=0);
            Reject<IOException>(()=>Project.Create(At("link/escape")));
            Reject<IOException>(()=>Project.Open(At("link/project")));
            Require(!Directory.Exists(At("link/escape")));
            Console.WriteLine("PASS reparse point and linked ancestor refusal.");
        }
        Console.WriteLine("PASS explicit ownership, absent target, relative and traversal refusal.");

        var current = original.Set(slot,first).Set(other,first);
        Require(current.Revision==2 && Directory.GetFiles(main,"*.blob").Length==1);
        Require(current.Set(other,first)==current);
        Reject<IOException>(()=>original.Set(slot,second));
        Reject<InvalidDataException>(()=>current.Read(slot with { EvidenceSha256=new string('d',64) }));
        Reject<InvalidDataException>(()=>current.Set(slot with { Catalog=987 },second));
        Reject<InvalidDataException>(()=>current.Set(slot,[]));
        Reject<OperationCanceledException>(()=>current.Set(slot,second,new CancellationToken(true)));
        using(var held = new FileStream(Path.Combine(main,"deviant-materials.id"),FileMode.Open,FileAccess.Read,FileShare.None))
            Reject<IOException>(()=>current.Set(slot,second));

        var stale = Project.Open(main);
        var changed = current.Set(slot,second);
        Require(changed.Read(other).SequenceEqual(first) && changed.Read(slot).SequenceEqual(second));
        var restored = Project.Open(main).Undo();
        Require(restored.Revision==4 && restored.Journal.ToUtf8().SequenceEqual(stale.Journal.ToUtf8()));
        Reject<IOException>(()=>stale.Clear(slot));
        Require(restored.Read(slot).SequenceEqual(first));
        var cleared = restored.Clear(slot);
        Reject<InvalidDataException>(()=>cleared.Read(slot));
        Require(Project.Open(main).Undo().Read(slot).SequenceEqual(first));
        Require(Project.Recover(main,3).Read(slot).SequenceEqual(second));
        Reject<NotSupportedException>(()=>Project.Recover(main,3).Undo());
        Console.WriteLine("PASS deduplication, stale receipts, cancellation, competing writer, same-content stale writer, reload, undo and recovery.");

        string race = At("race");
        var left = Project.Create(race);
        var right = Project.Open(race);
        using var start = new Barrier(2);
        Task<bool> Save(Project candidate, byte[] input) => Task.Run(() =>
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            try { candidate.Set(slot,input); return true; }
            catch (IOException) { return false; }
        });
        var writers = Task.WhenAll(Save(left,first),Save(right,second)).GetAwaiter().GetResult();
        Require(writers[0]!=writers[1] && Project.Open(race).Read(slot).SequenceEqual(writers[0]?first:second) &&
            Directory.GetFiles(race,"*.blob").Length==1);
        string collision = At("collision");
        var empty = Project.Create(collision);
        string occupied = Path.Combine(collision,Hash(first)+".blob");
        WriteNew(occupied,second);
        Reject<InvalidDataException>(()=>empty.Set(slot,first));
        Require(Project.Open(collision).Revision==0 && File.ReadAllBytes(occupied).SequenceEqual(second));
        Console.WriteLine("PASS exactly one simultaneous writer committed, occupied content address preserved.");

        string interrupted = At("interrupted");
        var saved = Project.Create(interrupted).Set(slot,first);
        string temporary = Path.Combine(interrupted,$"pending-{Guid.NewGuid():N}.tmp");
        WriteNew(temporary,"{\"version\":"u8.ToArray());
        string orphan = Path.Combine(interrupted, Hash(second)+".blob");
        WriteNew(orphan,second);
        var reopened = Project.Open(interrupted);
        Require(reopened.Revision==saved.Revision && reopened.PendingFiles==1 && reopened.Read(slot).SequenceEqual(first));
        var resumed = reopened.Set(slot,second);
        Require(File.Exists(temporary) && File.ReadAllBytes(orphan).SequenceEqual(second) &&
            resumed.BytesUsed==Directory.EnumerateFiles(interrupted).Sum(f=>new FileInfo(f).Length));

        string tamper = At("tamper");
        var latest = Project.Create(tamper).Set(slot,first).Set(slot,second);
        var oldBlob = Path.Combine(tamper,Hash(first)+".blob");
        File.WriteAllBytes(oldBlob,new byte[first.Length]);
        Reject<InvalidDataException>(()=>Project.Open(tamper));
        Reject<InvalidDataException>(()=>latest.Undo());
        Require(Project.Recover(tamper,0).Revision==0 && File.ReadAllBytes(oldBlob).All(b=>b==0));
        string bad = At("corrupt");
        Project.Create(bad);
        AddSnapshot(bad,"{\"version\":1,\"changes\":[null]}");
        Reject<InvalidDataException>(()=>Project.Open(bad));
        Require(Project.Recover(bad,0).IsReadOnly);
        string corruptHead = At("corrupt-head");
        var immutable = Project.Create(corruptHead).Set(slot,first);
        var head = Directory.GetFiles(corruptHead,"revision-0001-*.json").Single();
        File.WriteAllBytes(head,Project.Recover(corruptHead,0).Journal.ToUtf8());
        Reject<InvalidDataException>(()=>Project.Open(corruptHead));
        Reject<InvalidDataException>(()=>immutable.Set(slot,second));
        Require(Project.Recover(corruptHead,0).Revision==0);
        Console.WriteLine("PASS incomplete save, orphan reuse, tampered historical content, corrupt journal and explicit older revision.");

        string budget = At("limited");
        var limited = Project.Create(budget,1024);
        Reject<IOException>(()=>limited.Set(slot,new byte[1024]));
        Require(Project.Open(budget).ByteLimit==1024 && Directory.GetFiles(budget).Length==2);
        string future = At("future");
        Project.Create(future);
        const string unsupported = "{\"version\":2,\"extra\":[1,2]}";
        AddSnapshot(future,unsupported);
        var readOnly = Project.Open(future);
        Require(readOnly.IsReadOnly && Encoding.UTF8.GetString(readOnly.Journal.ToUtf8())==unsupported);
        Reject<NotSupportedException>(()=>readOnly.Set(slot,first));
        string additive = At("unknown-fields");
        Project.Create(additive);
        AddSnapshot(additive,"{\"version\":1,\"changes\":[],\"note\":{\"retain\":42}}");
        var extended = Project.Open(additive).Set(slot,first);
        Require(JsonNode.Parse(extended.Journal.ToUtf8())!["note"]!["retain"]!.GetValue<int>()==42);
        Require(JsonNode.Parse(Project.Open(additive).Undo().Journal.ToUtf8())!["note"]!["retain"]!.GetValue<int>()==42);
        Console.WriteLine("PASS persistent size limit, no partial publication on denial, read-only future versions and additive fields.");
    }
}
