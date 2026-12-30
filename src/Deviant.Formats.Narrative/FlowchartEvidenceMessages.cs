using System.Globalization;
using Deviant.Assets;
using static Deviant.Formats.Narrative.Lua51OperandReader;
using Kind = Deviant.Formats.Narrative.Lua51ValueKind;
using Value = Deviant.Formats.Narrative.Lua51Operand;

namespace Deviant.Formats.Narrative;

/// <summary>Static message operands. A matching literal alone cannot establish delivery or activation.</summary>
public abstract record FlowchartMessageSite(string Name, DecodedExtent Literal, Lua51CallSite Call);
public sealed record FlowchartListenerSetup(string Name, DecodedExtent Literal, Lua51CallSite Call,
    Lua51ClosureField Initializer, Lua51ClosureField OnMessage) : FlowchartMessageSite(Name, Literal, Call);
public sealed record FlowchartInstanceDispatch(string Name, DecodedExtent Literal, Lua51CallSite Call,
    FlowchartVariableOwner Container, Guid InstanceId, Lua51Site Getter,
    FlowchartVariableOwner ObjectOperand, Lua51Site GetCI) : FlowchartMessageSite(Name, Literal, Call);
public sealed record FlowchartServiceDispatch(string Name, DecodedExtent Literal, Lua51CallSite Call)
    : FlowchartMessageSite(Name, Literal, Call);
public sealed record FlowchartMessageEvidence(Lua51EvidenceSource Source,
    IReadOnlyList<FlowchartMessageSite> Sites, IReadOnlyList<Lua51OperandIssue> Issues);

/// <summary>Reads a single validated operand report. No execution, name-based joins or graph edits.</summary>
public static class FlowchartEvidenceMessages
{
    public static FlowchartMessageEvidence Read(Lua51OperandEvidence evidence, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        token.ThrowIfCancellationRequested();
        if ((long)evidence.Calls.Count + evidence.ClosureFields.Count + evidence.Issues.Count > 16384)
            throw new InvalidDataException("Message evidence input limit.");
        var sites = new List<FlowchartMessageSite>();
        var issues = new List<Lua51OperandIssue>(evidence.Issues);
        var producers = evidence.Calls.ToLookup(c => c.Site);
        var initializers = evidence.ClosureFields.Where(f => f.Field == "__init_controller_instance__")
            .ToLookup(f => f.Closure.Closure);
        var fields = evidence.ClosureFields.ToLookup(f => (f.Table.Site, f.Field));

        foreach (var call in evidence.Calls)
        {
            token.ThrowIfCancellationRequested();
            var fn = Origin(call.Function);
            var args = call.Arguments;
            var method = fn?.Kind == Kind.Index ? Text(fn.Key) : null;
            bool service = Native(call) && args.Count >= 2 && Text(args[1]) == "DispatchMessage";
            if (!service && method is not ("SetMessage" or "Dispatch")) continue;
            if (call.OpenArguments || args.Count == 0 ||
                Origin(args[^1]) is not { Kind: Kind.String, Text: { Length: > 0 } name, ConstantExtent: { } literal })
            {
                Unresolved("Open arguments or nonliteral message.");
                continue;
            }

            if (service)
            {
                if (args.Count == 3 && Component(args[0], "MESSAGE_SERVICE"))
                    sites.Add(new FlowchartServiceDispatch(name, literal, call));
                else Unresolved("Unqualified message service.");
                continue;
            }
            // SELF copies the same receiver into the implicit first argument.
            if (fn?.Input is not { } receiver || args[0].Kind != Kind.Transfer ||
                args[0].Site != fn.Site || !ReferenceEquals(args[0].Input, receiver))
            {
                Unresolved("Unqualified message receiver.");
                continue;
            }
            if (method == "SetMessage")
            {
                var init = initializers[call.Site.Prototype];
                if (args.Count != 2 || Origin(receiver) is not { Kind: Kind.Parameter, Bits: 1 } parameter ||
                    parameter.Site.Prototype != call.Site.Prototype ||
                    init.Take(2).ToArray() is not [var setup] || setup.Table.Kind != Kind.Table ||
                    setup.Closure.Kind != Kind.Closure || setup.Conditions.Count != 0 ||
                    fields[(setup.Table.Site, setup.Field)].Take(2).Count() != 1 ||
                    fields[(setup.Table.Site, "OnMessage")].Take(2).ToArray() is not [var callback] ||
                    !ReferenceEquals(setup.Table, callback.Table) || callback.Conditions.Count != 0 ||
                    callback.Closure.Kind != Kind.Closure || callback.Closure.Closure is null)
                    Unresolved("Missing or ambiguous controller closure assignments.");
                else sites.Add(new FlowchartListenerSetup(name, literal, call, setup, callback));
                continue;
            }
            if (args.Count != 3 || Producer(receiver) is not { } getter ||
                getter.Arguments is not [var component, var operation, var id, var owner] ||
                !Component(component, "GC_VARIABLE_CONTAINER") || Text(operation) != "GetVariableComInstance" ||
                Text(id) is not { Length: 36 } key || !Guid.TryParseExact(key, "D", out var guid) ||
                guid == Guid.Empty || ObjectPath(owner) is not { } container ||
                Producer(args[1]) is not { } target || target.Arguments is not [var obj, var getCI] ||
                Text(getCI) != "GetCI" || ObjectPath(obj) is not { } operand)
                Unresolved("Unqualified instance dispatch operands.");
            else sites.Add(new FlowchartInstanceDispatch(name, literal, call, container, guid,
                getter.Site, operand, target.Site));

            Lua51CallSite? Producer(Value v) =>
                Origin(v) is { Kind: Kind.CallResult } result && result.Site.Prototype == call.Site.Prototype &&
                result.Site.Pc < call.Site.Pc && producers[result.Site].Take(2).ToArray() is
                [{ ResultCount: 1, OpenArguments: false } source] && Native(source) ? source : null;
            void Unresolved(string reason) => issues.Add(new(call.Site.Prototype, call.Site.Pc, reason));
        }
        token.ThrowIfCancellationRequested();
        return new(evidence.Source, sites.AsReadOnly(), issues.AsReadOnly());
    }

    private static bool Native(Lua51CallSite call) =>
        Origin(call.Function) is { Kind: Kind.Global, Text: "CppCall" };
    private static string? Text(Value? value) => Origin(value) is { Kind: Kind.String } s ? s.Text : null;

    private static (string? Name, string? Context) Path(Value value) =>
        Origin(value) is { Kind: Kind.Index } leaf && Origin(leaf.Input) is { Kind: Kind.Index } parent &&
        Origin(parent.Input) is { Kind: Kind.Global, Text: "QDScript" }
            ? (Text(parent.Key), Text(leaf.Key)) : default;

    private static bool Component(Value value, string name) => Path(value) == (name, "");

    private static FlowchartVariableOwner? ObjectPath(Value value)
    {
        var (key, scope) = Path(value);
        return key is { Length: 19 } && key.StartsWith("GO_", StringComparison.Ordinal) &&
            scope is not null && (scope.Length == 0 || !string.IsNullOrWhiteSpace(scope)) &&
            ulong.TryParse(key.AsSpan(3), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id) &&
            id != 0 ? new(id, scope) : null;
    }
}
