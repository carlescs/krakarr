using Krakarr.Core.Domain;

namespace Krakarr.Core.Events;

/// <summary>
/// Told about every history entry that is announced with <see cref="EventNames.HistoryAdded"/>, by the code recording it.
/// Implementations return at once and never throw: an import must not wait for, or fail on, whoever listens. Copy what
/// you need, as the entry belongs to the caller's <c>DbContext</c>.
/// </summary>
public interface IHistoryObserver
{
    void Added(HistoryEntry entry);
}
