namespace Courtyard.Core.Storage;

public interface IMapEntryRemover
{
    Task RemoveEntryAsync(string key, string entryKey, CancellationToken token = default);
}

public interface IMapEntryWriter<in E> : IMapEntryRemover
{
    Task PutEntryAsync(string key, string entryKey, E entryValue, CancellationToken token = default);
}