using Bam.Data.Dynamic.Objects;
using Bam.Data.Objects;

namespace Bam.Protocol.Tests.Unit.Profile;

/// <summary>
/// The parts a test object store is built from, so a test can replace one (with <c>with</c>) before building the
/// repository, or keep the storage manager to reach a stored value's files.
/// </summary>
internal sealed record ObjectDataStoreParts(
    IObjectDataFactory Factory,
    IObjectDataWriter Writer,
    IObjectDataIndexer Indexer,
    IObjectDataDeleter Deleter,
    IObjectDataArchiver Archiver,
    IObjectDataReader Reader,
    IObjectDataSearcher Searcher,
    IObjectDataSearchIndexer SearchIndexer,
    ICompositeKeyCalculator CompositeKeyCalculator,
    IObjectDataStorageManager StorageManager)
{
    /// <summary>
    /// Builds the repository from these parts.
    /// </summary>
    public ObjectDataRepository Build()
    {
        return new ObjectDataRepository(Factory, Writer, Indexer, Deleter, Archiver, Reader, Searcher, SearchIndexer, CompositeKeyCalculator);
    }
}
