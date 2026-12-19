using System.Reflection;
using Bam.Console;
using Bam.DependencyInjection;
using Bam.Test;

namespace Bam.Protocol.Tests.Tests.Unit;

[UnitTestMenu("OperationIdentifier should", "ois")]
public class OperationIdentifierShould : UnitTestMenuContainer
{
    public OperationIdentifierShould(ServiceRegistry serviceRegistry) : base(serviceRegistry)
    {
    }

    [UnitTest]
    public void RefuseAnOverloadedName()
    {
        When.A<Type>("looks up an overloaded method name",
            typeof(TestOverloadedOperations),
            (type) => new RefusalOutcome(
                RefusalFor(() => OperationIdentifier.For(type, "Echo")),
                RefusalFor(() => OperationIdentifier.ToMethod(Identifier(type, "Echo")))))
        .TheTest
        .ShouldPass<RefusalOutcome>((because, outcome) =>
        {
            because.ItsTrue("For(type, name) refuses it", outcome.FromFor?.MatchCount == 2);
            because.ItsTrue("ToMethod refuses it", outcome.FromToMethod?.MatchCount == 2);
            because.ItsTrue("the message names the method and its overload count",
                outcome.FromFor?.Message.Contains("TestOverloadedOperations.Echo' has 2 overloads") ?? false);
            because.ItsTrue("the exception names the type and method",
                outcome.FromToMethod?.TypeName == typeof(TestOverloadedOperations).FullName && outcome.FromToMethod?.MethodName == "Echo");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseStaticAndGenericOverloads()
    {
        When.A<Type>("looks up names overloaded by a static and by a generic method",
            typeof(TestStaticAndGenericOverloads),
            (type) => new RefusalOutcome(
                RefusalFor(() => OperationIdentifier.For(type, "Echo")),
                RefusalFor(() => OperationIdentifier.ToMethod(Identifier(type, "Wrap")))))
        .TheTest
        .ShouldPass<RefusalOutcome>((because, outcome) =>
        {
            because.ItsTrue("a static overload is refused", outcome.FromFor?.MatchCount == 2);
            because.ItsTrue("a generic overload is refused", outcome.FromToMethod?.MatchCount == 2);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ResolveAMethodThatHidesABaseMethodWithTheSameSignature()
    {
        When.A<Type>("looks up a new method hiding a base method of the same signature",
            typeof(TestHidingOperations),
            (type) =>
            {
                MethodInfo derived = type.GetMethod("Echo", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
                string identifier = OperationIdentifier.For(type, "Echo");
                return new HidingOutcome(identifier, OperationIdentifier.ToMethod(identifier) == derived);
            })
        .TheTest
        .ShouldPass<HidingOutcome>((because, outcome) =>
        {
            because.ItsTrue("the identifier names the hiding type", outcome.Identifier.StartsWith("Bam.Protocol.Tests.TestHidingOperations+Echo, ", StringComparison.Ordinal));
            because.ItsTrue("it resolves to the derived method", outcome.ResolvesToDerived);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAnInheritedNameThatIsOverloadedWhereItIsDeclared()
    {
        When.A<Type>("writes an identifier for an inherited method whose name is overloaded on the base",
            typeof(TestStaticOverloadDerived),
            (type) => RefusalFor(() => OperationIdentifier.For(type, "Echo")))
        .TheTest
        .ShouldPass<OperationResolutionException?>((because, refusal) =>
        {
            because.ItsTrue("it is refused, because the identifier would name the base, where Echo is ambiguous", refusal?.MatchCount == 2);
            because.ItsTrue("the refusal names the declaring type", refusal?.TypeName == typeof(TestStaticOverloadBase).FullName);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAnAmbiguousOrMissingNameWhenBuildingARequest()
    {
        When.A<Type>("builds a method invocation request by type or instance and method name",
            typeof(TestOverloadedOperations),
            (type) => new RequestOutcome(
                RefusalFor(() => MethodInvocationRequest.For(type, "Echo", "text")),
                RefusalFor(() => MethodInvocationRequest.For(new TestOverloadedOperations(), "Echo", "text")),
                RefusalFor(() => MethodInvocationRequest.For(type, "Nope")),
                IdentifierSentFor(MethodInvocationRequest.For(type, "Single"))))
        .TheTest
        .ShouldPass<RequestOutcome>((because, outcome) =>
        {
            because.ItsTrue("For(type, name) refuses an overloaded name", outcome.OverloadedByType?.MatchCount == 2);
            because.ItsTrue("For(instance, name) refuses an overloaded name", outcome.OverloadedByInstance?.MatchCount == 2);
            because.ItsTrue("For(type, name) refuses a missing name", outcome.Missing?.MatchCount == 0);
            because.ItsTrue("a unique name still builds a request for that method",
                outcome.SingleIdentifier.StartsWith("Bam.Protocol.Tests.TestOverloadedOperations+Single, ", StringComparison.Ordinal));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAMissingMethodOrType()
    {
        When.A<Type>("looks up a method or type that isn't there",
            typeof(TestOverloadedOperations),
            (type) => new MissingOutcome(
                RefusalFor(() => OperationIdentifier.For(type, "Nope")),
                RefusalFor(() => OperationIdentifier.ToMethod(Identifier(type, "Nope"))),
                RefusalFor(() => OperationIdentifier.ToMethod("Bam.Protocol.Tests.NoSuchType+Run, bam.protocol.tests")),
                ArgumentRefusalFor(() => OperationIdentifier.ToMethod("not an identifier"))))
        .TheTest
        .ShouldPass<MissingOutcome>((because, outcome) =>
        {
            because.ItsTrue("For(type, name) refuses a missing method", outcome.MissingMethodFromFor?.MatchCount == 0);
            because.ItsTrue("ToMethod refuses a missing method", outcome.MissingMethodFromToMethod?.MatchCount == 0);
            because.ItsTrue("ToMethod refuses a missing type", outcome.MissingType?.Message.Contains("has no type 'Bam.Protocol.Tests.NoSuchType'") ?? false);
            because.ItsTrue("ToMethod refuses text that isn't an identifier", outcome.Malformed);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RoundTripASingleMethodAndANestedType()
    {
        When.A<Type>("writes an identifier and reads it back",
            typeof(TestOverloadedOperations),
            (type) =>
            {
                MethodInfo single = type.GetMethod("Single")!;
                MethodInfo nested = typeof(TestOuterOperations.TestNestedOperations).GetMethod("Run")!;
                string nestedIdentifier = OperationIdentifier.For(typeof(TestOuterOperations.TestNestedOperations), "Run");
                return new RoundTripOutcome(
                    OperationIdentifier.ToMethod(OperationIdentifier.For(type, "Single")) == single,
                    OperationIdentifier.ToMethod(nestedIdentifier) == nested,
                    nestedIdentifier);
            })
        .TheTest
        .ShouldPass<RoundTripOutcome>((because, outcome) =>
        {
            because.ItsTrue("a single method round-trips", outcome.SingleRoundTrips);
            because.ItsTrue("a nested type's method round-trips (the type name contains '+')", outcome.NestedRoundTrips);
            because.ItsTrue("the nested identifier carries the full assembly name",
                outcome.NestedIdentifier.StartsWith("Bam.Protocol.Tests.TestOuterOperations+TestNestedOperations+Run, bam.protocol.tests, Version=", StringComparison.Ordinal));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static string Identifier(Type type, string methodName)
    {
        return $"{type.FullName}+{methodName}, {type.Assembly.FullName}";
    }

    private static string IdentifierSentFor(MethodInvocationRequest request)
    {
        request.ClientInitialize();
        return request.OperationIdentifier;
    }

    private static OperationResolutionException? RefusalFor(Action lookup)
    {
        try
        {
            lookup();
            return null;
        }
        catch (OperationResolutionException ex)
        {
            return ex;
        }
    }

    private static bool ArgumentRefusalFor(Action lookup)
    {
        try
        {
            lookup();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private sealed record RefusalOutcome(OperationResolutionException? FromFor, OperationResolutionException? FromToMethod);

    private sealed record MissingOutcome(
        OperationResolutionException? MissingMethodFromFor,
        OperationResolutionException? MissingMethodFromToMethod,
        OperationResolutionException? MissingType,
        bool Malformed);

    private sealed record RequestOutcome(
        OperationResolutionException? OverloadedByType,
        OperationResolutionException? OverloadedByInstance,
        OperationResolutionException? Missing,
        string SingleIdentifier);

    private sealed record HidingOutcome(string Identifier, bool ResolvesToDerived);

    private sealed record RoundTripOutcome(bool SingleRoundTrips, bool NestedRoundTrips, string NestedIdentifier);
}
