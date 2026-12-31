using System.Reflection;
using System.Reflection.Emit;
using Deviant.Desktop;

internal static class BuildIdentityChecks
{
    internal static void Run()
    {
        void Check(string? source, string expected)
        {
            var actual = BuildIdentity.Format(source);
            if (actual != expected) throw new InvalidOperationException($"Build identity: {source ?? "missing"} -> {actual}, expected {expected}");
            Console.WriteLine("PASS build identity: " + expected);
        }
        const string commit = "e36169b2919808bf0c85ad4d5c285a74d2509f0f";
        Check("0.0.2-alpha.2+" + commit, "Build e36169b");
        Check("1.2.3+" + commit.ToUpperInvariant(), "Build e36169b");
        Check("1.2.3+" + new string('A', 64), "Build aaaaaaa");
        Check("0.0.2-alpha.2", "Build 0.0.2-alpha.2 (commit unavailable)");
        Check("1.2.3+local", "Build 1.2.3 (commit unavailable)");
        Check("1.2.3+e36169b", "Build 1.2.3 (commit unavailable)");
        Check("1.2.3+" + new string('z', 40), "Build 1.2.3 (commit unavailable)");
        Check("1.2.3+local." + commit, "Build 1.2.3 (commit unavailable)");
        Check("1.2.3+" + commit + ".extra", "Build 1.2.3 (commit unavailable)");
        Check("not-a-version+" + commit, "Build unknown");
        Check("1.2.3+" + commit + "\n", "Build unknown");
        Check("1.2.3++" + commit, "Build unknown");
        Check("01.2.3+" + commit, "Build unknown");
        Check("1.2.3-alpha.02+" + commit, "Build unknown");
        Check(null, "Build unknown");
        Check("", "Build unknown");
        Check(new string('a', 257), "Build unknown");
        var version = "0.0.2-alpha.2+" + commit;
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("BuildIdentityFixture"), AssemblyBuilderAccess.Run);
        assembly.SetCustomAttribute(new CustomAttributeBuilder(typeof(AssemblyInformationalVersionAttribute)
            .GetConstructor([typeof(string)])!, [version]));
        if (BuildIdentity.Display(assembly) != "Build e36169b" ||
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion != version)
            throw new InvalidOperationException("Actual assembly metadata must be used without changing its full informational version.");
        Console.WriteLine("PASS build identity: exact assembly attribute remains intact");
    }
}
