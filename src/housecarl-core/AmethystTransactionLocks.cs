using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HousecarlCore;

/// <summary>Exclusive flock set with canonical library-before-manager ordering and retained handles.</summary>
public sealed class AmethystTransactionLockSet : IDisposable
{
    readonly List<SafeFileHandle> _handles;
    readonly string _libraryPath;
    readonly string _managerLockPath;
    readonly bool _managerHeld;
    AmethystTransactionLockSet(List<SafeFileHandle> handles, string libraryPath, string managerLockPath, bool managerHeld = true)
    { _handles = handles; _libraryPath = libraryPath; _managerLockPath = managerLockPath; _managerHeld = managerHeld; }

    /// <summary>Acquire houseCARL's shared-library lock, then the existing Amethyst catalog lock.</summary>
    internal static AmethystTransactionLockSet Acquire(string stateRoot, string libraryPath, string managerLockPath, TimeSpan timeout)
    {
        var (canonicalLibrary, libraryLock) = LibraryLock(stateRoot, libraryPath);
        var handles = new List<SafeFileHandle>();
        try
        {
            handles.Add(AcquireFileLock(libraryLock, create: true, timeout, manager: false));
            handles.Add(AcquireFileLock(managerLockPath, create: false, timeout, manager: true));
            return new(handles, canonicalLibrary, Path.GetFullPath(managerLockPath));
        }
        catch
        {
            for (var i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
            throw;
        }
    }

    internal static AmethystTransactionLockSet AcquireExternal(string stateRoot, string libraryPath, TimeSpan timeout)
    {
        var (canonicalLibrary, libraryLock) = LibraryLock(stateRoot, libraryPath);
        return new([AcquireFileLock(libraryLock, create: true, timeout, manager: false)], canonicalLibrary, "", managerHeld: false);
    }

    static (string CanonicalLibrary, string LibraryLock) LibraryLock(string stateRoot, string libraryPath)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Amethyst transaction locks currently require Linux flock");
        var canonicalLibrary = LinuxFileIdentity.Canonical(libraryPath);
        var lockRoot = Path.Combine(stateRoot, "locks");
        AmethystTransactionCoordinator.EnsurePrivateDirectory(lockRoot);
        var libraryKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalLibrary))).ToLowerInvariant();
        return (canonicalLibrary, Path.Combine(lockRoot, libraryKey + ".lock"));
    }

    internal void RequireFor(string libraryPath, string managerLockPath, bool requireManager = true)
    {
        if (LinuxFileIdentity.Canonical(libraryPath) != _libraryPath || _managerHeld != requireManager ||
            (requireManager && (_handles.Count != 2 || Path.GetFullPath(managerLockPath) != _managerLockPath)) ||
            (!requireManager && _handles.Count != 1))
            throw new InvalidOperationException("publication requires the active lock set for this transaction's library and deployment mode");
    }

    /// <summary>Release both locks, then durably mark restart safety when no incomplete unit remains.</summary>
    public AmethystTransactionJournal ReleaseAndSeal(AmethystTransactionCoordinator coordinator, string transactionId)
    {
        Dispose();
        return coordinator.MarkLocksReleased(transactionId);
    }

    static SafeFileHandle AcquireFileLock(string path, bool create, TimeSpan timeout, bool manager)
    {
        var flags = (create ? AmethystTransactionCoordinator.Native.O_RDWR | AmethystTransactionCoordinator.Native.O_CREAT : AmethystTransactionCoordinator.Native.O_RDONLY)
            | AmethystTransactionCoordinator.Native.O_CLOEXEC | AmethystTransactionCoordinator.Native.O_NOFOLLOW | AmethystTransactionCoordinator.Native.O_NONBLOCK;
        var fd = AmethystTransactionCoordinator.Native.open(path, flags, 0x180);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (manager && errno == 2) throw new AmethystLockContractException($"Amethyst's existing manager lock is missing: '{path}'; this producer does not expose the required locking contract");
            if (manager && errno is 40 or 20) throw new AmethystLockContractException("Amethyst's manager lock path is a symlink or not a regular file; mutation is refused");
            throw new IOException($"cannot open {(manager ? "Amethyst" : "houseCARL")} transaction lock '{path}' (errno {errno})");
        }
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            var identity = Statx(fd);
            if (identity.Uid != AmethystTransactionCoordinator.Native.geteuid() || (identity.Mode & 0xF000) != 0x8000)
                throw new AmethystLockContractException($"transaction lock is not an owned regular file: '{path}'");
            if (create && AmethystTransactionCoordinator.Native.fchmod(fd, 0x180) != 0)
                throw new IOException($"cannot restrict houseCARL lock permissions at '{path}' (errno {Marshal.GetLastPInvokeError()})");
            if (manager)
            {
                var named = LinuxFileIdentity.Of(path);
                if ((named.DeviceMajor, named.DeviceMinor, named.Inode) != (identity.DeviceMajor, identity.DeviceMinor, identity.Inode))
                    throw new AmethystLockContractException("Amethyst replaced filegraph.lock while houseCARL opened it; retry after the manager is closed");
            }
            var stopwatch = Stopwatch.StartNew();
            do
            {
                if (AmethystTransactionCoordinator.Native.flock(fd, AmethystTransactionCoordinator.Native.LOCK_EX | AmethystTransactionCoordinator.Native.LOCK_NB) == 0)
                {
                    if (manager)
                    {
                        var named = LinuxFileIdentity.Of(path);
                        if ((named.DeviceMajor, named.DeviceMinor, named.Inode) != (identity.DeviceMajor, identity.DeviceMinor, identity.Inode))
                            throw new AmethystLockContractException("Amethyst replaced filegraph.lock while houseCARL acquired it; retry after the manager is closed");
                    }
                    return handle;
                }
                var errno = Marshal.GetLastPInvokeError();
                if (errno != AmethystTransactionCoordinator.Native.EWOULDBLOCK)
                    throw new IOException($"cannot acquire transaction lock '{path}' (errno {errno})");
                if (manager && stopwatch.Elapsed >= timeout)
                    throw new AmethystManagerCloseRequiredException("Amethyst holds its filegraph lock. Close Amethyst normally, let it finish any prompt or restore, then retry; houseCARL did not prepare managed changes.");
                if (stopwatch.Elapsed >= timeout)
                    throw new TimeoutException("timed out waiting for another houseCARL process holding the shared staging-library lock");
                Thread.Sleep(20);
            } while (true);
        }
        catch { handle.Dispose(); throw; }
    }

    static (uint Uid, ushort Mode, uint DeviceMajor, uint DeviceMinor, ulong Inode) Statx(int fd)
    {
        var buffer = new byte[256];
        if (AmethystTransactionCoordinator.Native.statx(fd, "", 0x1000, 0x7ff, buffer) != 0)
            throw new IOException($"cannot validate opened transaction lock (statx errno {Marshal.GetLastPInvokeError()})");
        return (BitConverter.ToUInt32(buffer, 20), BitConverter.ToUInt16(buffer, 28),
            BitConverter.ToUInt32(buffer, 136), BitConverter.ToUInt32(buffer, 140), BitConverter.ToUInt64(buffer, 32));
    }

    /// <summary>Release locks in reverse acquisition order.</summary>
    public void Dispose()
    {
        for (var i = _handles.Count - 1; i >= 0; i--)
        {
            var fd = _handles[i].DangerousGetHandle().ToInt32();
            _ = AmethystTransactionCoordinator.Native.flock(fd, AmethystTransactionCoordinator.Native.LOCK_UN);
            _handles[i].Dispose();
        }
        _handles.Clear();
    }
}
