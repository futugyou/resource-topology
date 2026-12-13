namespace CourtyardCore.Storage;

/// <summary>
/// Platform-aware wrapper around <see cref="FileStream.Lock(long, long)"/> and
/// <see cref="FileStream.Unlock(long, long)"/>. On macOS, byte-range locking is skipped
/// in favor of exclusive file sharing (<see cref="FileShare.None"/>) and in-process tracking.
/// </summary>
internal sealed class ByteRangeLock
{
    private const long DefaultPosition = 0;
    private const long DefaultLength = 1;

    private readonly bool _isLocked;

    private ByteRangeLock(bool isLocked)
    {
        _isLocked = isLocked;
    }

    public static ByteRangeLock Acquire(FileStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (OperatingSystem.IsMacOS())
        {
            return new ByteRangeLock(isLocked: false);
        }

        try
        {
            stream.Lock(DefaultPosition, DefaultLength);
            return new ByteRangeLock(isLocked: true);
        }
        catch (PlatformNotSupportedException)
        {
            return new ByteRangeLock(isLocked: false);
        }
    }

    public void Release(FileStream stream)
    {
        if (!_isLocked || stream is null || OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            stream.Unlock(DefaultPosition, DefaultLength);
        }
        catch (IOException)
        {
            // Stream disposal will release OS handles/locks.
        }
        catch (PlatformNotSupportedException)
        {
            // Ignore if platform does not support unlocking regions.
        }
    }
}