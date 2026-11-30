namespace Bam.Protocol.Tests;

[RequiredAccess(BamAccess.Read)]
public class TestEchoService
{
    public static string Echo(string message)
    {
        return $"Echo: {message}";
    }

    /// <summary>An instance method, which the server must supply the instance for (bam.protocol#65).</summary>
    public string Shout(string message)
    {
        return message.ToUpperInvariant() + "!";
    }
}
