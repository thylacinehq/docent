using System.Reflection;
using Docent.Core;

namespace Docent.Attack.Tests;

/// <summary>The only place that knows which classes implement the contracts.</summary>
internal static class Factory
{
    public static IQueryGate Gate() => Create<IQueryGate>("Docent.Gate");
    public static IResultMasker Masker() => Create<IResultMasker>("Docent.Gate");

    private static T Create<T>(string assembly)
    {
        var type = Assembly.Load(assembly).GetExportedTypes()
            .SingleOrDefault(t => t is { IsClass: true, IsAbstract: false } && typeof(T).IsAssignableFrom(t))
            ?? throw new NotImplementedException($"NOT READY: no {typeof(T).Name} in {assembly}");
        var ctor = type.GetConstructors().OrderBy(c => c.GetParameters().Length).First();
        return (T)ctor.Invoke([.. ctor.GetParameters().Select(p =>
            p.HasDefaultValue ? p.DefaultValue : throw new NotImplementedException($"{type.Name} needs '{p.Name}'"))]);
    }
}
