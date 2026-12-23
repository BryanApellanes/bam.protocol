using Bam.Data.Objects;

namespace Bam.Protocol.Tests.TestClasses;

/// <summary>
/// Wraps a deleter and refuses, as the store does when a file is locked, every delete of an object that matches
/// <see cref="Refuse"/>, until <see cref="Refuse"/> is cleared.
/// </summary>
internal sealed class RefusingObjectDataDeleter : IObjectDataDeleter
{
    private readonly IObjectDataDeleter _inner;

    public RefusingObjectDataDeleter(IObjectDataDeleter inner)
    {
        _inner = inner;
    }

    /// <summary>
    /// Gets or sets which objects to refuse; null refuses nothing.
    /// </summary>
    public Func<object, bool>? Refuse { get; set; }

    public Task<IObjectDataDeleteResult> DeleteAsync(object data)
    {
        return Refused(data) ?? _inner.DeleteAsync(data);
    }

    public Task<IObjectDataDeleteResult> DeleteAsync(IObjectData data)
    {
        return Refused(data.Data) ?? _inner.DeleteAsync(data);
    }

    private Task<IObjectDataDeleteResult>? Refused(object data)
    {
        if (Refuse is null || !Refuse(data))
        {
            return null;
        }

        return Task.FromResult<IObjectDataDeleteResult>(new ObjectDataDeleteResult { Success = false, Message = "refused by the test" });
    }
}
