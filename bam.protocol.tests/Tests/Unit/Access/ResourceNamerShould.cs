using Bam.Protocol.Access;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Access;

[UnitTestMenu("ResourceNamer Should", Selector = "accessnamer")]
public class ResourceNamerShould : UnitTestMenuContainer
{
    private static readonly ResourceNamer Namer = new ResourceNamer("bambot");

    [UnitTest]
    public void NameAnOperationARouteAndACommand()
    {
        When.A<ResourceNamerShould>("names a service operation, an admin route and a menu command for bambot (bam.protocol#242)", () => this, _ =>
        {
            return new FormsOutcome(
                Namer.ForOperation(typeof(AgentService), nameof(AgentService.Pause))?.Value,
                Namer.ForRoute("/admin/agents/{id}")?.Value,
                Namer.ForCommand("agents", "pause")?.Value,
                Namer.Product.Value);
        })
        .TheTest
        .ShouldPass<FormsOutcome>((because, outcome) =>
        {
            because.ItsTrue($"an operation is service/<Type>/<Method> ({outcome.Operation})", outcome.Operation == "bam://bambot/service/AgentService/Pause");
            because.ItsTrue($"a route is its literal segments up to the parameter ({outcome.Route})", outcome.Route == "bam://bambot/admin/agents");
            because.ItsTrue($"a command is command/<menu>/<command> ({outcome.Command})", outcome.Command == "bam://bambot/command/agents/pause");
            because.ItsTrue($"the product is bam://bambot ({outcome.Product})", outcome.Product == "bam://bambot");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void StopARouteAtItsFirstParameterOfAnyKind()
    {
        string[] templates =
        {
            "/admin/agents/{id}",
            "/admin/agents/{id:int}/pause",
            "/admin/agents/{id?}",
            "/admin/agents/{id=1}",
            "/files/{*path}",
            "/files/{**path}",
            "/files/{name}.{ext}",
            "/files/report{n}",
            "/files/{{literal}}/x",
            "admin/agents",
            "/admin/agents/",
            "~/admin/agents",
            "/",
            "",
            "{id}",
            "/{*path}",
        };
        string?[] expected =
        {
            "bam://bambot/admin/agents",
            "bam://bambot/admin/agents",
            "bam://bambot/admin/agents",
            "bam://bambot/admin/agents",
            "bam://bambot/files",
            "bam://bambot/files",
            "bam://bambot/files",
            "bam://bambot/files",
            "bam://bambot/files",
            "bam://bambot/admin/agents",
            "bam://bambot/admin/agents",
            "bam://bambot/admin/agents",
            "bam://bambot",
            "bam://bambot",
            "bam://bambot",
            "bam://bambot",
        };
        When.A<ResourceNamerShould>("names routes with parameters, constraints, optional, default, catch-all and complex segments, escaped braces, and none", () => this, _ =>
        {
            return new NamesOutcome(templates, templates.Select(t => Namer.ForRoute(t)?.Value).ToArray());
        })
        .TheTest
        .ShouldPass<NamesOutcome>((because, outcome) =>
        {
            for (int i = 0; i < expected.Length; i++)
            {
                because.ItsTrue($"'{outcome.Inputs[i]}' names {expected[i]} ({outcome.Names[i] ?? "null"})", outcome.Names[i] == expected[i]);
            }
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ReturnNullWithoutThrowingForWhatCantBeNamed()
    {
        string nineSegments = "/" + string.Join("/", Enumerable.Range(1, 9).Select(n => "s" + n));
        string eightSegments = "/" + string.Join("/", Enumerable.Range(1, 8).Select(n => "s" + n));
        When.A<ResourceNamerShould>("asks for names from empty, oversized, badly spelled and slash-carrying parts", () => this, _ =>
        {
            string?[] refused =
            {
                Namer.ForRoute(null)?.Value,
                Namer.ForRoute("/admin//agents")?.Value,
                Namer.ForRoute("/admin/my agents")?.Value,
                Namer.ForRoute("/admin/..")?.Value,
                Namer.ForRoute("/admin/%2e%2e")?.Value,
                Namer.ForRoute("/admin/agents?x=1")?.Value,
                Namer.ForRoute("/_admin")?.Value,
                Namer.ForRoute(nineSegments)?.Value,
                Namer.ForRoute("//")?.Value,
                Namer.ForRoute("/admin//")?.Value,
                Namer.ForOperation(null, "Pause")?.Value,
                Namer.ForOperation(typeof(AgentService), null)?.Value,
                Namer.ForOperation(typeof(AgentService), "")?.Value,
                Namer.ForOperation(typeof(AgentService), "Pause/Resume")?.Value,
                Namer.ForOperation(typeof(List<int>), "Add")?.Value,
                Namer.ForOperation(typeof(GenericOuter<int>.Inner), nameof(GenericOuter<int>.Inner.Go))?.Value,
                Namer.ForOperation(typeof(GenericOuter<>.Inner), "Go")?.Value,
                Namer.ForOperation(typeof(GenericOuter<>).GetGenericArguments()[0], "Go")?.Value,
                Namer.ForOperation(typeof(GenericOuter<int>.Inner).GetMethod(nameof(GenericOuter<int>.Inner.Go)))?.Value,
                Namer.ForOperation(typeof(AgentService).GetMethod(nameof(AgentService.Echo)))?.Value,
                Namer.ForOperation((System.Reflection.MethodInfo?)null)?.Value,
                Namer.ForOperationIdentifier(null)?.Value,
                Namer.ForOperationIdentifier("not an identifier")?.Value,
                Namer.ForOperationIdentifier("Ns.AgentService+, bam.protocol.tests")?.Value,
                Namer.ForOperationIdentifier("System.Collections.Generic.List`1[[System.Int32, System.Private.CoreLib]]+Add, System.Private.CoreLib")?.Value,
                Namer.ForOperationIdentifier("Ns.Agent Service+Pause, bam.protocol.tests")?.Value,
                Namer.ForOperationIdentifier(OperationIdentifier.For(typeof(GenericOuter<int>.Inner), nameof(GenericOuter<int>.Inner.Go)))?.Value,
                Namer.ForCommand(null, "pause")?.Value,
                Namer.ForCommand("agents", "")?.Value,
                Namer.ForCommand("agents/admin", "pause")?.Value,
                Namer.ForCommand("agents", "pause now")?.Value,
            };
            return new RefusedOutcome(refused, Namer.ForRoute(eightSegments)?.Value);
        })
        .TheTest
        .ShouldPass<RefusedOutcome>((because, outcome) =>
        {
            for (int i = 0; i < outcome.Refused.Length; i++)
            {
                because.ItsTrue($"case {i} has no name ({outcome.Refused[i] ?? "null"})", outcome.Refused[i] is null);
            }
            because.ItsTrue($"while eight literal segments still name one ({outcome.EightSegments})", outcome.EightSegments == "bam://bambot/s1/s2/s3/s4/s5/s6/s7/s8");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void GiveTheNativeAndTheInvokeFormsOfOneMethodTheSameName()
    {
        When.A<ResourceNamerShould>("names top-level and nested service methods from the type and method, and from identifiers carrying the full, a simple or another namespace's type name", () => this, _ =>
        {
            string topLevelId = OperationIdentifier.For(typeof(AgentService), nameof(AgentService.Pause));
            string nestedId = OperationIdentifier.For(typeof(NestedService), nameof(NestedService.Resume));
            return new AgreementOutcome(
                Namer.ForOperation(typeof(AgentService), nameof(AgentService.Pause))?.Value,
                Namer.ForOperationIdentifier(topLevelId)?.Value,
                Namer.ForOperation(typeof(NestedService), nameof(NestedService.Resume))?.Value,
                Namer.ForOperationIdentifier(nestedId)?.Value,
                Namer.ForOperationIdentifier(topLevelId + ", Version=1.0.0.0, Culture=neutral, PublicKeyToken=null")?.Value,
                Namer.ForOperationIdentifier("AgentService+Pause, bam.protocol.tests")?.Value,
                Namer.ForOperationIdentifier("Some.Other.Deep.Namespace.AgentService+Pause, other.assembly")?.Value,
                Namer.ForOperation(typeof(AgentService).GetMethod(nameof(AgentService.Pause)))?.Value);
        })
        .TheTest
        .ShouldPass<AgreementOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the top-level type's two forms agree ({outcome.TopLevelNative} / {outcome.TopLevelInvoke})", outcome.TopLevelNative == "bam://bambot/service/AgentService/Pause" && outcome.TopLevelInvoke == outcome.TopLevelNative);
            because.ItsTrue($"the nested type's two forms agree on its simple name ({outcome.NestedNative} / {outcome.NestedInvoke})", outcome.NestedNative == "bam://bambot/service/NestedService/Resume" && outcome.NestedInvoke == outcome.NestedNative);
            because.ItsTrue($"a fully qualified assembly name changes nothing ({outcome.QualifiedInvoke})", outcome.QualifiedInvoke == outcome.TopLevelNative);
            because.ItsTrue($"an identifier carrying only the simple type name gives the same name ({outcome.SimpleInvoke})", outcome.SimpleInvoke == outcome.TopLevelNative);
            because.ItsTrue($"so does one with any namespace: the simple name is what's named ({outcome.OtherNamespaceInvoke})", outcome.OtherNamespaceInvoke == outcome.TopLevelNative);
            because.ItsTrue($"and the resolved method's name is the same ({outcome.ResolvedMethod})", outcome.ResolvedMethod == outcome.TopLevelNative);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void NameAnInheritedMethodByTheTypeThatDeclaresIt()
    {
        When.A<ResourceNamerShould>("names a method a derived service inherits, from the resolved method and from an identifier that spells the derived type (bam.protocol#324 review)", () => this, _ =>
        {
            System.Reflection.MethodInfo resolved = typeof(DerivedService).GetMethod(nameof(BaseService.Shared))!;
            string resolvedId = OperationIdentifier.For(resolved);
            return new InheritedOutcome(
                resolved.DeclaringType!.Name,
                Namer.ForOperation(resolved)?.Value,
                Namer.ForOperationIdentifier(resolvedId)?.Value,
                Namer.ForOperationIdentifier(typeof(DerivedService).FullName + "+" + nameof(BaseService.Shared) + ", bam.protocol.tests")?.Value,
                Namer.ForOperation(typeof(DerivedService).GetMethod(nameof(DerivedService.Own)))?.Value);
        })
        .TheTest
        .ShouldPass<InheritedOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the resolved method is the base type's ({outcome.DeclaringType})", outcome.DeclaringType == nameof(BaseService));
            because.ItsTrue($"so it's named by the base type, which is what runs ({outcome.Resolved})", outcome.Resolved == "bam://bambot/service/BaseService/Shared");
            because.ItsTrue($"which the identifier OperationIdentifier.For writes for it also spells ({outcome.ResolvedIdentifier})", outcome.ResolvedIdentifier == outcome.Resolved);
            because.ItsTrue($"while a caller's identifier spelling the derived type names something else, which is why access checks don't use it ({outcome.CallerIdentifier})", outcome.CallerIdentifier == "bam://bambot/service/DerivedService/Shared");
            because.ItsTrue($"and the derived type's own method is named by the derived type ({outcome.Own})", outcome.Own == "bam://bambot/service/DerivedService/Own");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAProductThatIsntOne()
    {
        string?[] products = { null, "", "*", "Bambot", "bam/bot", "-bambot", "bam bot" };
        When.A<ResourceNamerShould>("builds namers for null, empty, '*', uppercase, slash-carrying, dash-first and spaced products", () => this, _ =>
        {
            bool[] refused = products.Select(Refuses).ToArray();
            return new ProductOutcome(products, refused, new ResourceNamer("bam-apps.net").Product.Value);
        })
        .TheTest
        .ShouldPass<ProductOutcome>((because, outcome) =>
        {
            for (int i = 0; i < outcome.Products.Length; i++)
            {
                because.ItsTrue($"'{outcome.Products[i] ?? "null"}' is refused with an ArgumentException", outcome.Refused[i]);
            }
            because.ItsTrue($"while a dotted, dashed product is taken ({outcome.Accepted})", outcome.Accepted == "bam://bam-apps.net");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static bool Refuses(string? product)
    {
        try
        {
            _ = new ResourceNamer(product!);
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>A service declared inside the test class, so its full name carries a '+'.</summary>
    public sealed class NestedService
    {
        /// <summary>A method to name.</summary>
        public void Resume()
        {
        }
    }

    private sealed record FormsOutcome(string? Operation, string? Route, string? Command, string Product);

    private sealed record NamesOutcome(string[] Inputs, string?[] Names);

    private sealed record RefusedOutcome(string?[] Refused, string? EightSegments);

    private sealed record AgreementOutcome(string? TopLevelNative, string? TopLevelInvoke, string? NestedNative, string? NestedInvoke, string? QualifiedInvoke, string? SimpleInvoke, string? OtherNamespaceInvoke, string? ResolvedMethod);

    private sealed record InheritedOutcome(string DeclaringType, string? Resolved, string? ResolvedIdentifier, string? CallerIdentifier, string? Own);

    private sealed record ProductOutcome(string?[] Products, bool[] Refused, string Accepted);
}

/// <summary>A top-level service to name.</summary>
public sealed class AgentService
{
    /// <summary>A method to name.</summary>
    public void Pause()
    {
    }

    /// <summary>An open generic method, which has no name.</summary>
    /// <typeparam name="T">Anything.</typeparam>
    /// <param name="value">The value.</param>
    /// <returns>The value.</returns>
    public T Echo<T>(T value) => value;
}

/// <summary>A generic type whose nested type's simple name carries no type arguments.</summary>
/// <typeparam name="T">Anything.</typeparam>
public static class GenericOuter<T>
{
    /// <summary>Nested in a generic type, so generic itself.</summary>
    public sealed class Inner
    {
        /// <summary>A method to name.</summary>
        public void Go()
        {
        }
    }
}

/// <summary>A service whose method a derived service inherits.</summary>
public class BaseService
{
    /// <summary>Declared here, inherited by <see cref="DerivedService"/>.</summary>
    public void Shared()
    {
    }
}

/// <summary>A service that inherits <see cref="BaseService.Shared"/>.</summary>
public sealed class DerivedService : BaseService
{
    /// <summary>Declared here.</summary>
    public void Own()
    {
    }
}
