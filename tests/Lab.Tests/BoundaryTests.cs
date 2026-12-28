using System.Reflection;
using Fund.Adapters;
using Fund.Application;
using Fund.Domain;
using Fund.Events;
using Fund.Payouts;
using Fund.Storage;

namespace Lab.Tests;

public sealed class BoundaryTests
{
    [Fact]
    public void CoreHasNoInfrastructureReferences()
    {
        foreach (var assembly in new[] { typeof(Book).Assembly, typeof(GrantHandler).Assembly })
            Assert.All(assembly.GetReferencedAssemblies(), reference =>
                Assert.True(reference.Name!.StartsWith("System.", StringComparison.Ordinal) ||
                    (assembly == typeof(GrantHandler).Assembly && reference.Name == "Fund.Domain"),
                    $"{assembly.GetName().Name} imports {reference.Name}"));
    }

    [Fact]
    public void SiblingAdaptersCannotImportOneAnother()
    {
        Assembly[] adapters = [typeof(SqliteBookStore).Assembly, typeof(EventFund).Assembly, typeof(Worker).Assembly];
        var siblings = adapters.Select(a => a.GetName().Name).ToHashSet();
        foreach (var assembly in adapters)
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), r => siblings.Contains(r.Name));
        Assert.DoesNotContain(typeof(Database).Assembly.GetReferencedAssemblies(),
            r => r.Name!.StartsWith("Fund.", StringComparison.Ordinal));
    }
}
