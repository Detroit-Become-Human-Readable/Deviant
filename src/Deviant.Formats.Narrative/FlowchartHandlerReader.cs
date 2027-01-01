using System.Globalization;
using Deviant.Assets;
using static Deviant.Formats.Narrative.Lua51OperandReader;
using Kind = Deviant.Formats.Narrative.Lua51ValueKind;
using Value = Deviant.Formats.Narrative.Lua51Operand;

namespace Deviant.Formats.Narrative;

public sealed record FlowchartHandler(string Name, Lua51Site Assignment, ResourceIdentity Closure);
public sealed record FlowchartTemplate(Guid Id, FlowchartVariableOwner Owner, Lua51Site Registration,
    IReadOnlyList<FlowchartHandler> Methods);
public sealed record FlowchartHandlerCall(Lua51Site Activate, Lua51Site Lookup, Lua51Site Test, Lua51Site Invoke);

/// <summary>Static occurrences only. A guarded function reference does not establish execution.</summary>
public static class FlowchartHandlerReader
{
    // Only the final literal method table of a unique QDR.Luna._create_template call.
    // Reconcile every store with the original instruction stream to refuse unknown overwrites.
    public static FlowchartTemplate Register(Lua51ChunkDocument chunk, Lua51OperandEvidence evidence,
        FlowchartVariableOwner owner, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (chunk.Identity != evidence.Source.Chunk || chunk.Revision != evidence.Source.Revision ||
            owner.Context != "" || owner.ObjectId == 0 ||
            evidence.Calls.Where(c => Luna(c.Function, "_create_template")).Take(2).ToArray() is not
                [{ OpenArguments: false, Conditions.Count: 0, Arguments: [var key, var receiver,
                    { Kind: Kind.String }, { Kind: Kind.Table }, { Kind: Kind.Table } table] } call] ||
            Text(key) is not { Length: 36 } guid || !Guid.TryParseExact(guid, "D", out var template) ||
            template == Guid.Empty || Text(receiver) is not { Length: 16 } id ||
            !ulong.TryParse(id, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var objectId) ||
            owner.ObjectId != objectId || table.Site.Prototype != call.Site.Prototype ||
            chunk.RootPrototype.Children.Where(p => p.Identity == call.Site.Prototype).Take(2).ToArray() is not [var factory])
            throw new InvalidDataException("Missing or ambiguous chart template.");

        var fields = evidence.ClosureFields.Where(f => ReferenceEquals(f.Table, table)).ToArray();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<FlowchartHandler>();
        int pc = table.Site.Pc;
        if (fields.Length is 0 or > 512 || pc < 0 || call.Site.Pc >= factory.Code.Count ||
            factory.Code[pc++].OpcodeName != "NEWTABLE") throw Invalid();
        foreach (var field in fields)
        {
            token.ThrowIfCancellationRequested();
            if (pc < call.Site.Pc && factory.Code[pc].OpcodeName == "LOADK") pc++;
            if (pc >= call.Site.Pc || factory.Code[pc].OpcodeName != "CLOSURE" ||
                field.Closure.Kind != Kind.Closure || field.Closure.Site.Pc != pc++ ||
                field.Closure.Closure is not { } closure || field.Conditions.Count != 0 ||
                pc >= call.Site.Pc || factory.Code[pc].OpcodeName != "SETTABLE" || field.Site.Pc != pc++ ||
                field.Field.Length is 0 or > 256 || !names.Add(field.Field) ||
                field.Field.Any(c => char.IsControl(c) || c is '<' or '>' ||
                    char.GetUnicodeCategory(c) == UnicodeCategory.Format)) throw Invalid();
            result.Add(new(field.Field, field.Site, closure));
        }
        if (pc != call.Site.Pc) throw Invalid();
        return new(template, owner, call.Site, result.AsReadOnly());
        static InvalidDataException Invalid() => new("Incomplete or ambiguous handler table.");
    }

    // Admit only the generated local wrapper: optional activation guarded by that exact object,
    // instance getter with the same context, then a positive TEST and call on that same result.
    public static IReadOnlyList<FlowchartHandlerCall> Find(Lua51OperandEvidence evidence,
        FlowchartTemplate template, FlowchartHandler selected, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!template.Methods.Contains(selected) || evidence.Calls.Count > 16384)
            throw new InvalidDataException("Unknown handler or call limit.");
        var result = new List<FlowchartHandlerCall>();
        foreach (var group in evidence.Calls.GroupBy(c => c.Site.Prototype))
        {
            token.ThrowIfCancellationRequested();
            if (group.OrderBy(c => c.Site.Pc).ToArray() is not
                [{ OpenArguments: false, Arguments: [var engine, var op, var obj], Conditions: [var enabled] } activate,
                 { OpenArguments: false, Arguments: [var id, var context], Conditions.Count: 0, ResultCount: 1 } getter,
                 { OpenArguments: false, Arguments: [var self], Conditions: [var guard] } invoke]) continue;
            if (Origin(activate.Function) is not { Kind: Kind.Global, Text: "CppCall" } ||
                !Path(engine, "QDScript", "GAME_ENGINE_SERVICE", "") || Text(op) != "ActivateObject" ||
                !Path(obj, "QDScript", $"GO_{template.Owner.ObjectId:x16}", template.Owner.Context) ||
                !Test(enabled, obj) || !Luna(getter.Function, "_get_template_instance") ||
                Text(id) is not { Length: 36 } key || !Guid.TryParseExact(key, "D", out var guid) ||
                guid != template.Id || Text(context) != template.Owner.Context ||
                Origin(invoke.Function) is not { Kind: Kind.Index, Input: { Kind: Kind.Index } functions } fn ||
                Text(fn.Key) != selected.Name || Text(functions.Key) != "functions" ||
                Origin(functions.Input) is not { Kind: Kind.CallResult } receiver ||
                receiver.Site != getter.Site || !ReferenceEquals(Origin(self), receiver) ||
                !Test(guard, receiver) || enabled.Site.Pc >= activate.Site.Pc ||
                activate.Site.Pc >= getter.Site.Pc || getter.Site.Pc >= guard.Site.Pc ||
                guard.Site.Pc >= invoke.Site.Pc) continue;
            result.Add(new(activate.Site, getter.Site, guard.Site, invoke.Site));
        }
        return result.AsReadOnly();
    }

    private static bool Test(Lua51Predicate test, Value value) =>
        test is { Operation: "TEST", Required: true } && ReferenceEquals(Origin(test.Left), Origin(value));
    private static string? Text(Value? value) => Origin(value) is { Kind: Kind.String } text ? text.Text : null;
    private static bool Luna(Value value, string method) => Path(value, "QDR", "Luna", method);
    private static bool Path(Value value, string global, string name, string field) =>
        Origin(value) is { Kind: Kind.Index } leaf && Origin(leaf.Input) is { Kind: Kind.Index } parent &&
        Origin(parent.Input) is { Kind: Kind.Global } root && root.Text == global &&
        Text(parent.Key) == name && Text(leaf.Key) == field;
}
