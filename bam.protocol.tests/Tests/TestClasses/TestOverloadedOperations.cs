namespace Bam.Protocol.Tests;

/// <summary>
/// Fixture for OperationIdentifierShould (bam.protocol#239): one overloaded name and one single method.
/// </summary>
public class TestOverloadedOperations
{
    public string Echo(string text) => text;

    public string Echo(string text, int times) => string.Concat(Enumerable.Repeat(text, times));

    public string Single() => "single";
}

/// <summary>
/// Fixture for OperationIdentifierShould: a static overload and a generic overload, both ambiguous to /invoke.
/// </summary>
public class TestStaticAndGenericOverloads
{
    public string Echo(string text) => text;

    public static string Echo(int number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public string Wrap(string text) => text;

    public string Wrap<T>(T value) => value?.ToString() ?? string.Empty;
}

/// <summary>
/// Base for <see cref="TestHidingOperations"/>.
/// </summary>
public class TestHidingBase
{
    public string Echo(string text) => "base " + text;
}

/// <summary>
/// Fixture for OperationIdentifierShould: hides a base method with the same signature, which /invoke resolves.
/// </summary>
public class TestHidingOperations : TestHidingBase
{
    public new string Echo(string text) => "derived " + text;
}

/// <summary>
/// Fixture for OperationIdentifierShould: a nested type, whose full name contains '+'.
/// </summary>
public class TestOuterOperations
{
    public class TestNestedOperations
    {
        public string Run() => "run";
    }
}
