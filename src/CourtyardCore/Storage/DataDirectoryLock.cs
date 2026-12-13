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
public sealed partial class DataDirectoryLock : IDisposable
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly ConcurrentDictionary<string, byte> Held = new(PathComparer);

    private readonly string _key;
    private readonly FileStream _stream;
    private readonly ByteRangeLock _byteRangeLock;
    private bool _disposed;

    private DataDirectoryLock(string key, FileStream stream, ByteRangeLock byteRangeLock)
    {
        _key = key;
        _stream = stream;
        _byteRangeLock = byteRangeLock;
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
        ByteRangeLock? byteRangeLock = null;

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

            byteRangeLock = ByteRangeLock.Acquire(stream);

            stream.SetLength(0);
            byte[] pidBytes = Encoding.ASCII.GetBytes($"{Environment.ProcessId}\n");
            stream.Write(pidBytes, 0, pidBytes.Length);
            stream.Flush(flushToDisk: true);

            return new DataDirectoryLock(acquiredKey, stream, byteRangeLock);
        }
        catch (IOException ex)
        {
            ReleaseResources(acquiredKey, stream, byteRangeLock);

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
            ReleaseResources(acquiredKey, stream, byteRangeLock);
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
        ReleaseResources(_key, _stream, _byteRangeLock);
    }

    /// <summary>
    /// Environment variable name corresponding to <c>&lt;configPrefix&gt;.storage.persistent-path</c>.
    /// </summary>
    public static string PersistentPathVariable(string configPrefix)
    {
        string combined = $"{configPrefix}.storage.persistent-path";
        string sanitized = PersistentPathRegex.Replace(combined, "_");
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
            if (string.Equals(resolved, current, StringComparison.Ordinal))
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

        if (OperatingSystem.IsWindows() && (win32Error is 32 or 33))
        {
            return true;
        }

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

    private static void ReleaseResources(string? key, FileStream? stream, ByteRangeLock? byteRangeLock)
    {
        if (stream is not null)
        {
            byteRangeLock?.Release(stream);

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

    [GeneratedRegex("[^A-Za-z0-9]")]
    private static partial Regex PersistentPathRegex { get; }
}