using System.Collections.Concurrent;
using System.Globalization; 
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace CourtyardCore.Storage;

/// <summary>
/// Exclusive ownership of a persistent data directory. Every persistent backend rewrites its
/// whole file on flush, so two processes sharing a directory silently overwrite each other's
/// acknowledged writes. The lock is held by the OS, so a killed process leaves no stale lock behind.
///
/// <para>The lock file is <c>.&lt;configPrefix&gt;.lock</c> in the directory (e.g. <c>.floci-gcp.lock</c>)
/// and holds the owner's process ID.</para>
/// </summary>
public sealed class DataDirectoryLock : IDisposable
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly ConcurrentDictionary<string, byte> Held = new(PathComparer);

    private readonly string _key;
    private readonly FileStream _stream;
    private readonly long _lockedLength;
    private bool _disposed;

    private DataDirectoryLock(string key, FileStream stream, long lockedLength)
    {
        _key = key;
        _stream = stream;
        _lockedLength = lockedLength;
    }

    /// <summary>The lock file's name for an emulator with config prefix <paramref name="configPrefix"/>.</summary>
    public static string LockFileName(string configPrefix) => $".{configPrefix}.lock";

    /// <summary>
    /// Acquires exclusive ownership of <paramref name="dir"/> for <paramref name="configPrefix"/>,
    /// creating the directory if it does not exist.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when another instance in this process or another process already owns the directory,
    /// or when the directory cannot be locked.
    /// </exception>
    public static DataDirectoryLock Acquire(string dir, string configPrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dir);
        ArgumentException.ThrowIfNullOrWhiteSpace(configPrefix);

        string root = Path.GetFullPath(dir);
        string pathVariable = PersistentPathVariable(configPrefix);
        string? acquiredKey = null;
        FileStream? stream = null;
        long lockedLength = 0;

        try
        {
            Directory.CreateDirectory(root);
            string canonicalRoot = NormalizeRealPath(root);

            if (!Held.TryAdd(canonicalRoot, 0))
            {
                throw InUse(root, $"another {configPrefix} instance in this process", pathVariable);
            }

            acquiredKey = canonicalRoot;

            string lockFilePath = Path.Combine(root, LockFileName(configPrefix));
            stream = new FileStream(
                lockFilePath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 128,
                FileOptions.None);

            // Lock a 1-byte sentinel range in addition to FileShare.None so byte-range lock semantics
            // are active on platforms/filesystems that honor Lock/Unlock.
            const long lockPos = 0;
            const long lockLen = 1;
            stream.Lock(lockPos, lockLen);
            lockedLength = lockLen;

            stream.SetLength(0);
            byte[] pidBytes = Encoding.ASCII.GetBytes($"{Environment.ProcessId}\n");
            stream.Write(pidBytes, 0, pidBytes.Length);
            stream.Flush(flushToDisk: true);

            return new DataDirectoryLock(acquiredKey, stream, lockedLength);
        }
        catch (IOException ex)
        {
            ReleaseResources(acquiredKey, stream, lockedLength);

            if (IsSharingOrLockViolation(ex))
            {
                throw InUse(root, $"another {configPrefix} process", pathVariable);
            }

            throw new InvalidOperationException(
                $"Could not lock persistent storage path '{root}': {ex.Message}. " +
                $"The filesystem may not support file locks; point {pathVariable} at a local directory or volume.",
                ex);
        }
        catch
        {
            ReleaseResources(acquiredKey, stream, lockedLength);
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseResources(_key, _stream, _lockedLength);
    }

    /// <summary>
    /// Environment variable name corresponding to <c>&lt;configPrefix&gt;.storage.persistent-path</c>.
    /// </summary>
    public static string PersistentPathVariable(string configPrefix)
    {
        string combined = $"{configPrefix}.storage.persistent-path";
        string sanitized = Regex.Replace(combined, "[^A-Za-z0-9]", "_");
        return sanitized.ToUpper(CultureInfo.InvariantCulture);
    }

    private static string NormalizeRealPath(string fullPath)
    {
        string current = Path.GetFullPath(fullPath);
        var visited = new HashSet<string>(PathComparer);

        while (visited.Add(current))
        {
            FileSystemInfo? target = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
            if (target is null)
            {
                break;
            }

            string resolved = Path.GetFullPath(target.FullName);
            if (string.Equals(resolved, current, PathComparer.Compare(resolved, current) == 0 ? StringComparison.Ordinal : StringComparison.Ordinal))
            {
                break;
            }

            current = resolved;
        }

        return Path.TrimEndingDirectorySeparator(current);
    }

    private static bool IsSharingOrLockViolation(IOException ex)
    {
        int hr = Marshal.GetHRForException(ex);
        int win32Error = hr & 0xFFFF;

        // Windows ERROR_SHARING_VIOLATION (32) and ERROR_LOCK_VIOLATION (33)
        if (OperatingSystem.IsWindows() && (win32Error is 32 or 33))
        {
            return true;
        }

        // POSIX EACCES (13) or EAGAIN / EWOULDBLOCK (11 on Linux, 35 on macOS)
        if (!OperatingSystem.IsWindows())
        {
            if (ex.InnerException is System.ComponentModel.Win32Exception w32 &&
                w32.NativeErrorCode is 11 or 13 or 35)
            {
                return true;
            }
        }

        return false;
    }

    private static void ReleaseResources(string? key, FileStream? stream, long lockedLength)
    {
        if (stream is not null)
        {
            try
            {
                if (lockedLength > 0)
                {
                    stream.Unlock(0, lockedLength);
                }
            }
            catch (IOException)
            {
                // Stream disposal below will release OS handles/locks.
            }

            try
            {
                stream.Dispose();
            }
            catch (IOException)
            {
                // Ignore cleanup errors.
            }
        }

        if (key is not null)
        {
            Held.TryRemove(key, out _);
        }
    }

    private static InvalidOperationException InUse(string root, string holder, string pathVariable) =>
        new(
            $"Persistent storage path '{root}' is already in use by {holder}. " +
            $"Each running emulator needs its own data directory; set {pathVariable} to a separate path for this instance.");
}