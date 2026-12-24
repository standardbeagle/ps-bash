using System.Reflection;

namespace PsBash.Testing;

/// <summary>
/// Requires every test with a given <c>[Trait("Category", …)]</c>, on the method or its class, to call a given method before
/// it calls anything else: a gate such as "only on a machine that is thrown away" protects nothing behind the first command.
/// Attributes are matched by full name, so this assembly needs no xunit reference.
/// </summary>
public static class FirstCallGuard
{
    public static (IReadOnlyList<string> Tests, IReadOnlyList<string> Violations) Check(Assembly assembly, string category, MethodInfo gate)
        => Check(assembly.GetTypes().Where(t => !t.IsAbstract), category, gate);

    /// <summary>The tests with the trait among <paramref name="types"/>, and one line for each that does not call the gate first.</summary>
    public static (IReadOnlyList<string> Tests, IReadOnlyList<string> Violations) Check(IEnumerable<Type> types, string category, MethodInfo gate)
    {
        var tests = new List<string>();
        var violations = new List<string>();
        foreach (var type in types)
        {
            bool all = HasTrait(type, category);
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
            {
                if (!IsTest(method) || !(all || HasTrait(method, category))) continue;
                string name = $"{type.FullName}.{method.Name}";
                tests.Add(name);
                // An async test's own IL only starts its state machine: the body is that machine's MoveNext.
                var first = IlScan.Callees(method).FirstOrDefault();
                if (first?.Name == "MoveNext") first = IlScan.Callees(first).FirstOrDefault();
                if (first is null || first.Module != gate.Module || first.MetadataToken != gate.MetadataToken)
                    violations.Add($"{name}: has the trait Category={category} but does not call {gate.DeclaringType?.Name}.{gate.Name}() first");
            }
        }
        return (tests, violations);
    }

    private static bool IsTest(MethodInfo method)
        => method.CustomAttributes.Any(a => a.AttributeType.FullName is { } n && n.StartsWith("Xunit.", StringComparison.Ordinal)
            && (n.EndsWith("FactAttribute", StringComparison.Ordinal) || n.EndsWith("TheoryAttribute", StringComparison.Ordinal)));

    private static bool HasTrait(MemberInfo member, string category)
        => member.CustomAttributes.Any(a => a.AttributeType.FullName == "Xunit.TraitAttribute"
            && a.ConstructorArguments is [{ Value: "Category" }, { Value: string value }] && value == category);
}
