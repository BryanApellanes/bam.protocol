namespace Bam.Protocol.Client.Enrollment;

/// <summary>The enrollment step a refusal came from.</summary>
public enum ActorEnrollmentStep
{
    /// <summary><c>POST /actor/register</c>.</summary>
    Register,

    /// <summary><c>POST /actor/challenge</c>.</summary>
    Challenge,

    /// <summary><c>POST /actor/confirm</c>.</summary>
    Confirm,
}

/// <summary>
/// A host refused an enrollment step, or answered in a way the client can't use. The host doesn't say why it refused
/// (spec/actor-auth.md), so neither does this: <see cref="Messages"/> holds only what the host wrote.
/// </summary>
public sealed class ActorEnrollmentException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="step">The step.</param>
    /// <param name="statusCode">The HTTP status, or 0 when the answer was a 200 that couldn't be used.</param>
    /// <param name="messages">The host's messages, when its body was a refusal body; otherwise empty.</param>
    /// <param name="retryAfter">The host's <c>Retry-After</c>, when it sent one.</param>
    public ActorEnrollmentException(ActorEnrollmentStep step, int statusCode, IReadOnlyList<string> messages, TimeSpan? retryAfter = null)
        : base(Describe(step, statusCode, messages))
    {
        Step = step;
        StatusCode = statusCode;
        Messages = messages;
        RetryAfter = retryAfter;
    }

    /// <summary>Gets the step.</summary>
    public ActorEnrollmentStep Step { get; }

    /// <summary>
    /// Gets the HTTP status. 0 means the host answered 200 but the body wasn't usable (not JSON, or a
    /// confirmation that says it wasn't confirmed).
    /// </summary>
    public int StatusCode { get; }

    /// <summary>Gets the host's messages; empty when it sent none or its body wasn't a refusal body.</summary>
    public IReadOnlyList<string> Messages { get; }

    /// <summary>Gets how long the host asked the client to wait (a <c>429</c> from a full key store), when it said.</summary>
    public TimeSpan? RetryAfter { get; }

    private static string Describe(ActorEnrollmentStep step, int statusCode, IReadOnlyList<string> messages)
    {
        string answer = statusCode == 0 ? "an answer the client couldn't use" : statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // The host's text is untrusted and a CLI prints Message, so control characters (escapes, newlines) are dropped
        // here. Messages keeps the text as the host sent it.
        string detail = messages.Count == 0 ? string.Empty : ": " + string.Join(" ", messages.Select(Printable));
        return $"Enrollment step {step} was refused with {answer}{detail}";
    }

    private static string Printable(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return new string(text.Where(c => !char.IsControl(c)).ToArray());
    }
}
