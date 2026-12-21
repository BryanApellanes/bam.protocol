namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// The outcome of decoding part of a content signature: a value, or the refusal code and why.
/// </summary>
/// <typeparam name="T">The decoded type.</typeparam>
public sealed class ContentSignatureCodecResult<T>
{
    private ContentSignatureCodecResult(T? value, ContentSignatureRefusal refusal, string? error)
    {
        Value = value;
        Refusal = refusal;
        Error = error;
    }

    /// <summary>Whether there is a value.</summary>
    public bool Succeeded => Refusal == ContentSignatureRefusal.None;

    /// <summary>The value, when <see cref="Succeeded"/>.</summary>
    public T? Value { get; }

    /// <summary>The refusal code, or <see cref="ContentSignatureRefusal.None"/>.</summary>
    public ContentSignatureRefusal Refusal { get; }

    /// <summary>Why there is no value, for people.</summary>
    public string? Error { get; }

    /// <summary>A value.</summary>
    /// <param name="value">The decoded value.</param>
    /// <returns>The result.</returns>
    public static ContentSignatureCodecResult<T> Success(T value) => new ContentSignatureCodecResult<T>(value, ContentSignatureRefusal.None, null);

    /// <summary>No value, and why.</summary>
    /// <param name="refusal">The code; never <see cref="ContentSignatureRefusal.None"/>.</param>
    /// <param name="error">Why, for people.</param>
    /// <returns>The result.</returns>
    public static ContentSignatureCodecResult<T> Failure(ContentSignatureRefusal refusal, string error)
    {
        if (refusal == ContentSignatureRefusal.None)
        {
            throw new ArgumentOutOfRangeException(nameof(refusal), "A failure needs a refusal code.");
        }

        return new ContentSignatureCodecResult<T>(default, refusal, error);
    }
}
