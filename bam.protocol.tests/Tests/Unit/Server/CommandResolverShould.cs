using Bam.Protocol.Server;
using Bam.Test;
using NSubstitute;

namespace Bam.Protocol.Tests;

/// <summary>
/// Fixture for CommandResolverShould: a top-level, class-attributed service with an unattributed nested type. The old
/// split read <c>Outer+Inner+Run</c> as type <c>Outer</c>, method <c>Inner</c>, so it authorized against Outer's Read.
/// </summary>
[RequiredAccess(BamAccess.Read)]
[AnonymousAccess]
public class CommandResolverOuterService
{
    public void Run() { }

    public class InnerService
    {
        public void Run() { }
    }
}

[UnitTestMenu("CommandResolver should")]
public class CommandResolverShould : UnitTestMenuContainer
{
    [UnitTest]
    public void ResolveANestedTypeIdentifierToTheNestedTypeAndMethod()
    {
        string identifier = $"{typeof(CommandResolverOuterService.InnerService).FullName}+Run, {typeof(CommandResolverOuterService).Assembly.GetName().Name}";

        When.A<CommandResolver>("resolves a command whose operation identifier names a nested type",
            () => new CommandResolver(),
            (resolver) =>
            {
                ICommand command = resolver.ResolveCommand(RequestWith(identifier));
                return new NestedOutcome(command?.TypeName, command?.MethodName, command is null ? BamAccess.Read : CommandAttributeResolver.GetRequiredAccess(command));
            })
        .TheTest
        .ShouldPass<NestedOutcome>((because, outcome) =>
        {
            because.ItsTrue("the command names the nested type", outcome.TypeName == typeof(CommandResolverOuterService.InnerService).FullName);
            because.ItsTrue("the command names the method", outcome.MethodName == "Run");
            because.ItsTrue("authorization comes from the unattributed nested type (Denied), not the outer type's Read", outcome.RequiredAccess == BamAccess.Denied);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ReturnNullForAMalformedIdentifier()
    {
        When.A<CommandResolver>("resolves a command whose operation identifier isn't in the identifier format",
            () => new CommandResolver(),
            (resolver) => resolver.ResolveCommand(RequestWith("not an identifier")) is null)
        .TheTest
        .ShouldPass<bool>((because, isNull) =>
        {
            because.ItsTrue("no command is resolved", isNull);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static IBamRequest RequestWith(string operationIdentifier)
    {
        IBamRequest request = Substitute.For<IBamRequest>();
        request.Content.Returns(Newtonsoft.Json.JsonConvert.SerializeObject(new Dictionary<string, string> { ["OperationIdentifier"] = operationIdentifier }));
        return request;
    }

    private sealed record NestedOutcome(string? TypeName, string? MethodName, BamAccess RequiredAccess);
}
