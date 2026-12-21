using Org.BouncyCastle.Asn1;

namespace Bam.Protocol.Profile;

public abstract class OidProvider : IOidProvider
{
    public const string IANA_ASSIGNED_PATH = "1.3.6.1.4.1";

    /// <summary>
    /// The dotted OID under this provider's private enterprise number: <c>1.3.6.1.4.1.&lt;PEN&gt;</c>, then each sub-arc.
    /// </summary>
    /// <param name="subPathIdentifiers">The arcs below the PEN, in order; none gives the PEN's own arc.</param>
    /// <returns>The OID in dotted decimal.</returns>
    public string GetIdentifier(params ulong[] subPathIdentifiers)
    {
        string suffix = string.Empty;
        if (subPathIdentifiers.Length > 0)
        {
            suffix = $".{string.Join(".", subPathIdentifiers)}";
        }

        return $"{IANA_ASSIGNED_PATH}.{GetPen()}" + suffix;
    }
    
    public abstract string GetPen();
    
    public DerObjectIdentifier GetObjectIdentifier()
    {
        return new DerObjectIdentifier(GetIdentifier());
    }
}