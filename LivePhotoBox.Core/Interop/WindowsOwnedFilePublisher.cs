using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Protocols.Cleaning;

namespace LivePhotoBox.Interop;

/// <summary>
/// Minimal internal Win32 filesystem-transaction primitive for the P3 final
/// commit (Managed final commit object-identity closeout).  It exists ONLY so
/// the Cleaner can publish the object whose identity it verified: the staging
/// object is opened once, verified from the OPEN HANDLE against the Native
/// staged-output registry identity, and renamed THROUGH THAT SAME HANDLE
/// (SetFileInformationByHandle / FileRenameInfo, ReplaceIfExists = FALSE).
///
/// This closes the last ownership seam of the transaction:
///   verify A -> (handle stays open) -> rename A -> capture final identity A
/// A pathname is never re-opened between verify and rename, so a foreign
/// object that takes over the staged pathname can never be selected as the
/// publish source, and a foreign object at the destination can never be
/// overwritten (the no-overwrite decision is made atomically by the kernel
/// rename, never by a File.Exists check).
///
/// This is a narrow commit primitive, NOT a general filesystem backend (P4
/// PlatformFilesystem is out of scope): no public API, no cross-platform
/// abstraction, no change to the Native Cleaner sinks.
/// </summary>
internal static class WindowsOwnedFilePublisher
{
    // Pin from root to leaf without DELETE sharing. Each checked component
    // remains named for the whole path-based publication, including callers
    // outside a registered MediaWorkspace. Reparse directories fail closed.
    internal static IDisposable PinDirectoryAncestors(string directory)
    {
        var attempt = TryPinDirectoryAncestors(directory);
        if (attempt.Failure is { } failure)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Lease!;
    }

    internal static (IDisposable? Lease, Exception? Failure) TryPinDirectoryAncestors(string directory)
    {
        var paths = new Stack<string>();
        for (string? current = Path.GetFullPath(directory); current != null; current = Path.GetDirectoryName(current))
            paths.Push(current);
        var lease = new DirectoryAncestorLease();
        while (paths.TryPop(out string? path))
        {
            SafeFileHandle handle = CreateFileForCommit(WindowsNativePath.Extended(path), FileReadAttributes,
                FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting,
                OpenReparsePoint | BackupSemantics, IntPtr.Zero);
            lease.Handles.Add(handle);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error(); lease.Dispose();
                return (null, new IOException($"Cannot pin publication directory '{path}' (Win32 error {error})."));
            }
            if (!WindowsFileIdentity.TryCapture(handle, out var identity, out int identityError) ||
                identity!.IsReparsePoint || (identity.FileAttributes & FileAttributeDirectory) == 0)
            {
                lease.Dispose();
                return (null, new IOException($"Publication directory '{path}' is not a regular, non-reparse directory (system error {identityError})."));
            }
        }
        return (lease, null);
    }

    private sealed class DirectoryAncestorLease : IDisposable
    {
        internal List<SafeFileHandle> Handles { get; } = new();
        public void Dispose()
        {
            for (int i = Handles.Count - 1; i >= 0; i--) Handles[i].Dispose();
            Handles.Clear();
        }
    }

    /// <summary>
    /// Opens the staged object, captures its identity from the OPEN HANDLE and
    /// verifies it is exactly the object this transaction registered (volume
    /// serial + file index + single link, no reparse point).  The returned
    /// handle is OPEN; the caller must keep it open until
    /// <see cref="PublishOwnedHandle"/> completes so the verified object is
    /// the published object.
    ///
    /// The handle requests GENERIC_READ | DELETE | FILE_READ_ATTRIBUTES and
    /// grants NO FILE_SHARE_WRITE: while the commit handle is open, no other
    /// writer can modify the object's content between verify and rename.  An
    /// already-incompatible writer causes the open itself to fail closed.
    /// </summary>
    internal static (SafeFileHandle? Handle, Exception? Failure) TryOpenOwnedStagedFile(string path, WindowsFileIdentity expected)
    {
        SafeFileHandle handle = CreateFileForCommit(
            WindowsNativePath.Extended(path),
            CommitDesiredAccess,
            FileShareRead | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            OpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int win32Error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return (null, new CleanerException(
                CleanerFailureCategory.ArtifactChangedSinceExtraction,
                CleanerFailureStage.Commit,
                SourceProtocol.Unknown,
                $"Unable to open staged object '{path}' for exact-object commit (Win32 error {win32Error})."));
        }

        try
        {
            if (!WindowsFileIdentity.TryCapture(handle, out var actual, out int captureError))
            {
                handle.Dispose();
                return (null, new CleanerException(
                    CleanerFailureCategory.ArtifactChangedSinceExtraction,
                    CleanerFailureStage.Commit,
                    SourceProtocol.Unknown,
                    $"Unable to capture staged object identity '{path}' (system error {captureError})."));
            }

            if (actual!.IsReparsePoint ||
                actual.VolumeSerialNumber != expected.VolumeSerialNumber ||
                actual.FileIndex != expected.FileIndex ||
                actual.LinkCount != expected.LinkCount ||
                expected.LinkCount != 1)
            {
                handle.Dispose();
                return (null, new CleanerException(
                    CleanerFailureCategory.ArtifactChangedSinceExtraction,
                    CleanerFailureStage.Commit,
                    SourceProtocol.Unknown,
                    $"Staged object at '{path}' is not the exact object this transaction registered (volume/file-index/link-count/reparse mismatch); refusing to publish a foreign object."));
            }

            return (handle, null);
        }
        catch (Exception ex)
        {
            handle.Dispose();
            return (null, ex);
        }
    }

    public static SafeFileHandle OpenOwnedStagedFile(string path, WindowsFileIdentity expected)
    {
        var attempt = TryOpenOwnedStagedFile(path, expected);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Handle!;
    }

    /// <summary>
    /// Publishes the object referenced by <paramref name="handle"/> to
    /// <paramref name="finalPath"/> THROUGH THE HANDLE.  ALL fallible work —
    /// cancellation, identity verification, byte length and SHA-256 — runs
    /// BEFORE the rename, so the kernel rename is the LAST filesystem-state-
    /// changing operation of this method:
    ///
    ///   1. identity captured from the SAME handle and compared against
    ///      <paramref name="expected"/> (identity continuity: verify who you
    ///      publish).  A rename does not change the filesystem object, and the
    ///      commit handle is held without FILE_SHARE_WRITE, so no writer can
    ///      alter the content between this capture and the rename;
    ///   2. byte length and SHA-256 captured from the SAME handle, so the
    ///      returned evidence corresponds to the exact object that was
    ///      verified and published — never a pathname re-lookup;
    ///   3. kernel-atomic no-overwrite rename (ReplaceIfExists = FALSE) as the
    ///      LAST step — a pre-existing destination (even one placed
    ///      mid-flight) fails the rename itself, never an overwrite.
    ///
    /// A throw from this method therefore means the rename did NOT happen and
    /// the object is still at its staged pathname.  The caller registers the
    /// publication in the transaction journal BEFORE calling this method, so
    /// the journal always knows the object's real location; on failure the
    /// caller removes the owned object through the same handle (exact-object
    /// cleanup) after the exception.
    /// </summary>
    public static PublishedOwnedFile PublishOwnedHandle(
        SafeFileHandle handle,
        string finalPath,
        WindowsFileIdentity expected,
        CancellationToken cancellationToken)
    {
        PublishedOwnedFile evidence = CaptureOwnedHandleEvidence(
            handle,
            finalPath,
            expected,
            cancellationToken);

        // A workspace receipt is recorded before the commit linearization
        // point.  If registration rejects the identity/path, the caller still
        // owns the staged object and can roll it back through its retained
        // exact handle.  CaptureOwnedHandleEvidence remains side-effect-free:
        // cleanup and validation probes must never claim ownership.
        WorkspaceOwnershipRegistry.RegisterPublishedFile(evidence, newlyCreatedObject: true);

        // LAST filesystem-state-changing operation: kernel-atomic no-overwrite
        // rename through the verified handle.  Nothing fallible runs after it,
        // so a throw from this method implies the rename never happened and
        // the object is still at its staged pathname.
        if (!RenameThroughHandle(handle, finalPath, out int win32Error))
        {
            throw BuildPublishFailure(finalPath, win32Error);
        }

        return evidence;
    }

    /// <summary>
    /// Captures validation/evidence from the retained exact object handle.
    /// No pathname is opened.  This is used by the NonLive copy path before
    /// its handle-bound publication and by the live path immediately before
    /// the same-handle rename, so length and SHA-256 cannot come from a
    /// different object at the staged pathname.
    /// </summary>
    public static PublishedOwnedFile CaptureOwnedHandleEvidence(
        SafeFileHandle handle,
        string evidencePath,
        WindowsFileIdentity expected,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(evidencePath);
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();

        WindowsFileIdentity identity = WindowsFileIdentity.Capture(handle);
        if (identity.IsReparsePoint ||
            identity.VolumeSerialNumber != expected.VolumeSerialNumber ||
            identity.FileIndex != expected.FileIndex ||
            identity.LinkCount != expected.LinkCount)
        {
            throw new CleanerException(
                CleanerFailureCategory.ArtifactChangedSinceExtraction,
                CleanerFailureStage.Commit,
                SourceProtocol.Unknown,
                $"Owned object identity changed before same-handle evidence capture; fail closed for '{evidencePath}'.");
        }

        if (!GetFileSizeEx(handle, out long finalLength))
        {
            int sizeError = Marshal.GetLastWin32Error();
            throw new CleanerException(
                CleanerFailureCategory.PublishFailed,
                CleanerFailureStage.Commit,
                SourceProtocol.Unknown,
                $"Unable to capture the length of the owned object '{evidencePath}' (Win32 error {sizeError}).");
        }

        string sha256 = ComputeSha256FromHandle(handle, evidencePath, cancellationToken);
        return new PublishedOwnedFile(evidencePath, identity, finalLength, sha256);
    }

    /// <summary>
    /// Marks the object referenced by <paramref name="handle"/> for deletion
    /// through the handle itself (FileDispositionInfo).  The caller holds the
    /// only verified handle, so this deletes exactly the transaction-owned
    /// object wherever it currently sits (staged pathname, race side pathname,
    /// or already-renamed destination) and can never delete a foreign object
    /// that took over a pathname.  Returns false when the disposition could
    /// not be set (the caller must then fall back to the journal rollback).
    /// </summary>
    public static bool DeleteOwnedObject(SafeFileHandle handle)
    {
        var disposition = new FileDispositionInfo { DeleteFile = 1 };
        return SetFileInformationByHandle(
            handle,
            FileDispositionInfoClass,
            ref disposition,
            (uint)Marshal.SizeOf<FileDispositionInfo>());
    }

    /// <summary>
    /// True when the object referenced by <paramref name="handle"/> has ZERO
    /// links — a foreign actor already unlinked its pathname while the handle
    /// was retained (e.g. File.Delete on the destination).  A zero-link
    /// object exists under NO pathname and is freed when the last handle
    /// closes, so it can never leak as a transaction-owned artifact: a failed
    /// disposition on it (which is always what happens for an unlinked file)
    /// is NOT a cleanup failure.  The caller still keeps the published record
    /// so rollback can verify the destination pathname itself (a foreign
    /// occupant is then refused by identity).
    /// </summary>
    public static bool IsObjectUnlinked(SafeFileHandle handle)
    {
        try
        {
            return WindowsFileIdentity.Capture(handle).LinkCount == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Opens a directory for exact-object ownership (staging directory).
    /// The handle requests GENERIC_READ | DELETE and grants NO FILE_SHARE_WRITE,
    /// mirroring the file commit lease: while the transaction retains it, no
    /// foreign process can mutate the directory (create/delete entries), and
    /// the transaction can delete the directory through the handle itself no
    /// matter what pathname it currently occupies (rename-away is irrelevant).
    /// Identity is captured from the OPEN HANDLE and must not be a reparse
    /// point (BACKUP_SEMANTICS + OPEN_REPARSE_POINT never follows one).
    /// </summary>
    public static SafeFileHandle OpenOwnedDirectory(string path)
    {
        SafeFileHandle handle = CreateFileForCommit(
            WindowsNativePath.Extended(path),
            CommitDesiredAccess,
            FileShareRead | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            OpenReparsePoint | BackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int win32Error = Marshal.GetLastWin32Error();
            throw new CleanerException(
                CleanerFailureCategory.ArtifactChangedSinceExtraction,
                CleanerFailureStage.Commit,
                SourceProtocol.Unknown,
                $"Unable to open directory '{path}' for exact-object ownership (Win32 error {win32Error}).");
        }

        try
        {
            WindowsFileIdentity actual = WindowsFileIdentity.Capture(handle);
            if (actual.IsReparsePoint)
            {
                throw new CleanerException(
                    CleanerFailureCategory.ArtifactChangedSinceExtraction,
                    CleanerFailureStage.Commit,
                    SourceProtocol.Unknown,
                    $"Directory at '{path}' is a reparse point; refusing to treat a redirecting directory as a transaction-owned object.");
            }
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Acquires the strict validation namespace lease for an already-owned
    /// staging directory.  The creating/ownership handle deliberately shares
    /// WRITE so Native can stage files; this second handle deliberately does
    /// not share WRITE and is acquired only after Native staging and exact
    /// staged-file handle acquisition are complete.  From this point until the
    /// lease is released, a foreign actor cannot create, replace, rename, or
    /// otherwise mutate an entry in the staging namespace through a new
    /// writable directory handle.  Path-based validators are therefore bound
    /// to the same namespace entry represented by the retained file handles.
    ///
    /// The pathname is used only to locate the directory.  The returned lease
    /// is accepted only when its handle reports the exact expected directory
    /// identity; a pathname takeover fails closed.
    /// </summary>
    public static SafeFileHandle OpenValidationNamespaceLease(
        string path,
        WindowsFileIdentity expected)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(expected);

        SafeFileHandle handle = OpenOwnedDirectory(path);
        try
        {
            WindowsFileIdentity actual = WindowsFileIdentity.Capture(handle);
            if (actual.IsReparsePoint ||
                (actual.FileAttributes & FileAttributeDirectory) == 0 ||
                actual.VolumeSerialNumber != expected.VolumeSerialNumber ||
                actual.FileIndex != expected.FileIndex ||
                actual.LinkCount != expected.LinkCount)
            {
                throw new CleanerException(
                    CleanerFailureCategory.ArtifactChangedSinceExtraction,
                    CleanerFailureStage.Staging,
                    SourceProtocol.Unknown,
                    $"Validation namespace '{path}' is not the exact transaction-owned directory; refusing to establish a validation lease over a foreign object.");
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Atomically creates a directory and returns an exact-object handle to
    /// the directory THIS call just created — a single kernel transition
    /// (NtCreateFile with FILE_CREATE + FILE_DIRECTORY_FILE).  There is no
    /// create-then-reopen(pathname) window in which a foreign directory could
    /// take over the pathname and be claimed by identity capture: the
    /// identity is captured from the creating handle itself.  A pathname that
    /// already exists fails closed with STATUS_OBJECT_NAME_COLLISION (the
    /// transaction never claims a directory it did not create).
    /// </summary>
    public static SafeFileHandle CreateOwnedDirectory(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        byte[] nameBytes = Encoding.Unicode.GetBytes(WindowsNativePath.NtObjectPath(path));
        IntPtr nameBuffer = Marshal.AllocHGlobal(nameBytes.Length + 2);
        Marshal.Copy(nameBytes, 0, nameBuffer, nameBytes.Length);
        try
        {
            var objectName = new UnicodeString
            {
                Length = checked((ushort)nameBytes.Length),
                MaximumLength = checked((ushort)(nameBytes.Length + 2)),
                Buffer = nameBuffer
            };
            GCHandle namePinned = GCHandle.Alloc(objectName, GCHandleType.Pinned);
            try
            {
                var attributes = new ObjectAttributes
                {
                    Length = checked((uint)Marshal.SizeOf<ObjectAttributes>()),
                    RootDirectory = IntPtr.Zero,
                    ObjectName = namePinned.AddrOfPinnedObject(),
                    Attributes = ObjCaseInsensitive
                };
                int status = NtCreateFile(
                    out SafeFileHandle handle,
                    CommitDesiredAccess,
                    ref attributes,
                    out _,
                    IntPtr.Zero,
                    FileAttributeDirectory,
                    // The creating handle shares WRITE: the Native cleaner must
                    // be able to write its staged outputs INTO this directory
                    // after creation.  Foreign-object protection is enforced at
                    // the file level (Native staged-output registry + exact
                    // identity on every owned handle), never by denying writes
                    // into the directory; the directory object itself stays
                    // exclusively owned through this retained handle.
                    FileShareRead | FileShareWrite | FileShareDelete,
                    FileCreate,
                    FileDirectoryFile,
                    IntPtr.Zero,
                    0);
                if (status == 0)
                {
                    try
                    {
                        WindowsFileIdentity actual = WindowsFileIdentity.Capture(handle);
                        if (actual.IsReparsePoint)
                        {
                            throw new CleanerException(
                                CleanerFailureCategory.OutputCreateFailed,
                                CleanerFailureStage.Staging,
                                SourceProtocol.Unknown,
                                $"Atomically created directory '{path}' reports as a reparse point; refusing to treat a redirecting directory as a transaction-owned object.");
                        }
                        return handle;
                    }
                    catch
                    {
                        handle.Dispose();
                        throw;
                    }
                }

                string detail = status == StatusObjectNameCollision
                    ? $"Staging directory '{path}' already exists; refusing to claim a directory this transaction did not create."
                    : $"Unable to atomically create staging directory '{path}' (NTSTATUS 0x{status:X8}).";
                throw new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    SourceProtocol.Unknown,
                    detail);
            }
            finally
            {
                namePinned.Free();
            }
        }
        finally
        {
            Marshal.FreeHGlobal(nameBuffer);
        }
    }

    /// <summary>
    /// Atomically creates the private root used by <see cref="MediaWorkspace"/>
    /// and returns a handle captured from that exact create operation.  This
    /// root pin intentionally does not share FILE_SHARE_DELETE: it prevents a
    /// workspace root from being renamed or replaced while the workspace is
    /// active.  Unlike <see cref="CreateOwnedDirectory"/>, it grants no DELETE
    /// access and therefore remains compatible with Native's read/list pin.
    /// </summary>
    internal static SafeFileHandle CreateOwnedWorkspaceRoot(string path)
    {
        var attempt = TryCreateOwnedWorkspaceRoot(path);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Handle!;
    }

    internal static (SafeFileHandle? Handle, Exception? Failure) TryCreateOwnedWorkspaceRoot(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string normalizedPath = Path.GetFullPath(path);
        byte[] nameBytes = Encoding.Unicode.GetBytes(WindowsNativePath.NtObjectPath(normalizedPath));
        IntPtr nameBuffer = Marshal.AllocHGlobal(nameBytes.Length + 2);
        Marshal.Copy(nameBytes, 0, nameBuffer, nameBytes.Length);
        try
        {
            var objectName = new UnicodeString
            {
                Length = checked((ushort)nameBytes.Length),
                MaximumLength = checked((ushort)(nameBytes.Length + 2)),
                Buffer = nameBuffer
            };
            GCHandle namePinned = GCHandle.Alloc(objectName, GCHandleType.Pinned);
            try
            {
                var attributes = new ObjectAttributes
                {
                    Length = checked((uint)Marshal.SizeOf<ObjectAttributes>()),
                    RootDirectory = IntPtr.Zero,
                    ObjectName = namePinned.AddrOfPinnedObject(),
                    Attributes = ObjCaseInsensitive
                };
                int status = NtCreateFile(
                    out SafeFileHandle handle,
                    WorkspaceDirectoryReadAccess,
                    ref attributes,
                    out _,
                    IntPtr.Zero,
                    FileAttributeDirectory,
                    FileShareRead | FileShareWrite,
                    FileCreate,
                    FileDirectoryFile,
                    IntPtr.Zero,
                    0);
                if (status != 0)
                {
                    string detail = status == StatusObjectNameCollision
                        ? $"Workspace root '{normalizedPath}' already exists; refusing to claim a directory this transaction did not create."
                        : $"Unable to atomically create workspace root '{normalizedPath}' (NTSTATUS 0x{status:X8}).";
                    handle.Dispose();
                    return (null, new IOException(detail));
                }

                var validation = TryValidateWorkspaceDirectoryHandle(handle, normalizedPath, expected: null);
                if (validation.Failure is { } failure) { handle.Dispose(); return (null, failure); }
                return (handle, null);
            }
            finally
            {
                namePinned.Free();
            }
        }
        finally
        {
            Marshal.FreeHGlobal(nameBuffer);
        }
    }

    /// <summary>
    /// Opens the second, recovery-only identity handle for a workspace root.
    /// It shares all access so it does not interfere with Native's pin or the
    /// later strict cleanup lease; the root pin itself supplies rename
    /// protection during normal workspace use.
    /// </summary>
    internal static SafeFileHandle OpenWorkspaceRecoveryHandle(string path, WindowsFileIdentity expected)
    {
        var attempt = TryOpenWorkspaceRecoveryHandle(path, expected);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Handle!;
    }

    internal static (SafeFileHandle? Handle, Exception? Failure) TryOpenWorkspaceRecoveryHandle(
        string path,
        WindowsFileIdentity expected)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(expected);
        string normalizedPath = Path.GetFullPath(path);
        SafeFileHandle handle = CreateFileForCommit(
            WindowsNativePath.Extended(normalizedPath),
            WorkspaceDirectoryReadAccess,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            OpenReparsePoint | BackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return (null, new IOException($"Unable to open workspace root '{normalizedPath}' for retained identity recovery (Win32 error {error})."));
        }

        var validation = TryValidateWorkspaceDirectoryHandle(handle, normalizedPath, expected);
        if (validation.Failure is { } failure) { handle.Dispose(); return (null, failure); }
        return (handle, null);
    }

    /// <summary>
    /// Opens the fail-closed cleanup lease for a workspace root.  The handle
    /// must be the exact creating object; omitting FILE_SHARE_WRITE and
    /// FILE_SHARE_DELETE prevents new namespace mutations after this lease is
    /// acquired.  Existing incompatible writers/deleters make the open fail.
    /// </summary>
    internal static (SafeFileHandle? Handle, Exception? Failure) TryOpenWorkspaceCleanupLease(
        string path,
        WindowsFileIdentity expected)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(expected);
        string normalizedPath = Path.GetFullPath(path);
        SafeFileHandle handle = CreateFileForCommit(
            WindowsNativePath.Extended(normalizedPath),
            WorkspaceDirectoryCleanupAccess,
            FileShareRead,
            IntPtr.Zero,
            OpenExisting,
            OpenReparsePoint | BackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return (null, new IOException($"Unable to acquire the strict workspace cleanup lease for '{normalizedPath}' (Win32 error {error})."));
        }

        var validation = TryValidateWorkspaceDirectoryHandle(handle, normalizedPath, expected);
        if (validation.Failure is { } failure)
        {
            handle.Dispose();
            return (null, failure);
        }

        return (handle, null);
    }

    internal static SafeFileHandle OpenWorkspaceCleanupLease(
        string path,
        WindowsFileIdentity expected)
    {
        var attempt = TryOpenWorkspaceCleanupLease(path, expected);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Handle!;
    }

    /// <summary>
    /// Revalidates a retained workspace-directory handle without reopening a
    /// pathname as ownership authority.
    /// </summary>
    internal static WindowsFileIdentity ValidateWorkspaceDirectoryHandle(SafeFileHandle handle, string expectedPath, WindowsFileIdentity? expected)
    {
        var attempt = TryValidateWorkspaceDirectoryHandle(handle, expectedPath, expected);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Identity!;
    }

    internal static (WindowsFileIdentity? Identity, Exception? Failure) TryValidateWorkspaceDirectoryHandle(
        SafeFileHandle handle,
        string expectedPath,
        WindowsFileIdentity? expected)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedPath);

        if (!WindowsFileIdentity.TryCapture(handle, out var identity, out int error))
            return (null, new IOException($"Cannot inspect workspace identity (system error {error})."));
        WindowsFileIdentity actual = identity!;
        if (actual.IsReparsePoint ||
            (actual.FileAttributes & FileAttributeDirectory) == 0 ||
            (expected is not null &&
                (actual.VolumeSerialNumber != expected.VolumeSerialNumber ||
                 actual.FileIndex != expected.FileIndex ||
                 actual.LinkCount != expected.LinkCount ||
                 (actual.FileAttributes & FileAttributeDirectory) == 0)))
        {
            return (null, new IOException($"Workspace directory handle for '{expectedPath}' does not refer to its exact non-reparse directory identity."));
        }

        var pathAttempt = TryGetNormalizedFinalPath(handle);
        if (pathAttempt.Failure is { } pathFailure) return (null, pathFailure);
        string finalPath = pathAttempt.Path!;
        string normalizedExpectedPath = Path.GetFullPath(expectedPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.Equals(finalPath, normalizedExpectedPath, StringComparison.OrdinalIgnoreCase))
        {
            return (null, new IOException($"Workspace directory handle resolved to '{finalPath}', not the expected path '{normalizedExpectedPath}'."));
        }

        return (actual, null);
    }

    /// <summary>
    /// Deletes an already-verified, empty workspace root through its retained
    /// exact directory handle.  The strict cleanup lease pins the namespace
    /// and guarantees no child can be added between enumeration and this call.
    /// </summary>
    internal static OwnedObjectCleanupProof DeleteEmptyWorkspaceRootWithProof(
        SafeFileHandle cleanupLease,
        WindowsFileIdentity expected,
        string volumeProbePath)
    {
        ArgumentNullException.ThrowIfNull(cleanupLease);
        ArgumentNullException.ThrowIfNull(expected);
        try
        {
            if (!WindowsFileIdentity.TryCapture(cleanupLease, out var captured, out _))
                return OwnedObjectCleanupProof.Unknown;
            WindowsFileIdentity actual = captured!;

            if (actual.IsReparsePoint ||
                (actual.FileAttributes & FileAttributeDirectory) == 0 ||
                actual.VolumeSerialNumber != expected.VolumeSerialNumber ||
                actual.FileIndex != expected.FileIndex)
            {
                return OwnedObjectCleanupProof.Unknown;
            }

            // Use the same exact-object proof as other owned directories.  In
            // particular, inspect LinkCount through this retained handle after
            // arming delete-pending; a definite zero-link result is stronger
            // evidence than relying only on OpenFileById for a directory.
            return DeleteOwnedObjectWithProof(
                cleanupLease,
                expected,
                volumeProbePath,
                out _);
        }
        finally
        {
            // DeleteOwnedObjectWithProof closes the handle after disposition
            // when it can prove the result.  It leaves it open on early
            // fail-closed returns, so close it here in every case.
            cleanupLease.Dispose();
        }
    }

    private static string GetNormalizedFinalPath(SafeFileHandle handle)
    {
        var attempt = TryGetNormalizedFinalPath(handle);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Path!;
    }

    private static (string? Path, Exception? Failure) TryGetNormalizedFinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0)
        {
            return (null, new IOException($"Unable to read a retained filesystem handle's final path (Win32 error {Marshal.GetLastWin32Error()})."));
        }

        if (length >= buffer.Capacity)
        {
            buffer = new StringBuilder(checked((int)length + 1));
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity)
            {
                return (null, new IOException($"Unable to read a retained filesystem handle's complete final path (Win32 error {Marshal.GetLastWin32Error()})."));
            }
        }

        string value = buffer.ToString();
        if (value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            value = @"\\" + value[8..];
        else if (value.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            value = value[4..];
        else if (value.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
            value = value[4..];

        string normalized = Path.GetFullPath(value);
        string volumeRoot = Path.GetPathRoot(normalized) ?? string.Empty;
        return (string.Equals(normalized, volumeRoot, StringComparison.OrdinalIgnoreCase)
            ? normalized
            : normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), null);
    }

    /// <summary>
    /// Kernel-backed "does THIS exact filesystem object still resolve by its
    /// 64-bit FileId on its volume?" query, using the public
    /// <see cref="OpenFileById"/> API + FILE_ID_DESCRIPTOR (the same
    /// semantics as the previous hand-rolled NtOpenFile probe, but through a
    /// documented Win32 surface).  Alive means the object (or an alias of it)
    /// still exists.  NotAlive means the query itself ran and returned a
    /// definite not-found result.  Unknown means the volume could not be
    /// opened or the error is inconclusive, including INVALID_PARAMETER,
    /// ACCESS_DENIED, sharing violations, and unsupported identity modes —
    /// callers MUST fail closed and never report the object gone on Unknown.
    /// </summary>
    public static ObjectAliveCheck IsObjectAliveByFileId(WindowsFileIdentity identity, string volumeProbePath)
    {
        try
        {
            string volumeName = GetVolumeNameForPath(volumeProbePath, out bool resolved);
            if (!resolved)
            {
                return ObjectAliveCheck.Unknown;
            }

            using SafeFileHandle volumeHandle = CreateFileForCommit(
                volumeName,
                GenericRead,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                BackupSemantics,
                IntPtr.Zero);
            if (volumeHandle.IsInvalid)
            {
                return ObjectAliveCheck.Unknown;
            }

            // A pathname may resolve to a different mounted volume since
            // ownership was recorded. A missing file ID on that other volume
            // says nothing about the original object.
            if (!GetVolumeInformationByHandleW(volumeHandle, IntPtr.Zero, 0,
                    out uint volumeSerial, out _, out _, IntPtr.Zero, 0) ||
                volumeSerial != identity.VolumeSerialNumber)
                return ObjectAliveCheck.Unknown;

            var descriptor = new FileIdDescriptor
            {
                dwSize = FileIdDescriptorSize,
                FileIdType = FileIdType,
                FileId = identity.FileIndex
            };
            uint byIdFlags = (identity.FileAttributes & FileAttributeDirectory) != 0
                ? BackupSemantics
                : 0;
            using SafeFileHandle objectHandle = OpenFileById(
                volumeHandle,
                ref descriptor,
                FileReadAttributes,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                byIdFlags);
            if (!objectHandle.IsInvalid)
            {
                if (!WindowsFileIdentity.TryCapture(objectHandle, out var captured, out _)) return ObjectAliveCheck.Unknown;
                WindowsFileIdentity actual = captured!;
                return actual.VolumeSerialNumber == identity.VolumeSerialNumber &&
                    actual.FileIndex == identity.FileIndex
                    ? ObjectAliveCheck.Alive : ObjectAliveCheck.Unknown;
            }

            // The query ran and the FileId did not resolve.  Only the definite
            // not-found Win32 results prove that the exact identity is gone.
            // ERROR_INVALID_PARAMETER is deliberately ambiguous: it can mean
            // an unsupported descriptor/filesystem combination, so it is
            // Unknown and must fail closed just like ACCESS_DENIED,
            // ERROR_SHARING_VIOLATION, and every other non-not-found error.
            int win32Error = Marshal.GetLastWin32Error();
            return ClassifyOpenFileByIdError(win32Error);
        }
        catch
        {
            return ObjectAliveCheck.Unknown;
        }
    }

    /// <summary>
    /// Maps the result of an exact <see cref="OpenFileById"/> probe.  This is a
    /// pure production rule and the deterministic seam used by tests for
    /// ambiguous kernel errors.  No error other than definite
    /// FILE_NOT_FOUND/PATH_NOT_FOUND may establish object-gone proof.
    /// </summary>
    internal static ObjectAliveCheck ClassifyOpenFileByIdError(int win32Error)
        => win32Error is ErrorFileNotFound or ErrorPathNotFound
            ? ObjectAliveCheck.NotAlive
            : ObjectAliveCheck.Unknown;

    /// <summary>
    /// Deletes the exact object referenced by <paramref name="handle"/> and
    /// returns an OBJECT-based cleanup proof — never a pathname-based guess.
    ///
    /// Proof chain (all kernel-backed):
    ///  1. LinkCount read through the handle: 0 => the object already has no
    ///     pathname (Unlinked); &gt;1 => a foreign hard-link alias exists
    ///     (AliasAlive, cleanup unproven); 1 => continue.
    ///  2. Delete-pending disposition armed through the handle.  Once armed,
    ///     the kernel denies creation of any NEW hard link to the object
    ///     (probe H2), so the link count can no longer grow.
    ///  3. Re-read LinkCount from the SAME handle after arming: zero is a
    ///     kernel-backed ProvenUnlinked result; a value above one is an
    ///     AliasAlive result.
    ///  4. Otherwise, release the handle and re-query through
    ///     <see cref="OpenFileById"/>: Alive means an alias was introduced
    ///     between the LinkCount read and the arming; definite NotAlive means
    ///     the object has no surviving namespace entry; Unknown fails closed.
    ///
    /// Gone therefore means: single-link + armed + definite no-resolvable
    /// FileId.  Unlinked means the same object handle reported zero links
    /// after the disposition, which is sufficient kernel evidence that no
    /// namespace entry remains.  INVALID_PARAMETER is never treated as gone:
    /// descriptor or filesystem ambiguity is not exact-object evidence and
    /// therefore yields Unknown/cleanup-unproven.
    /// </summary>
    public static OwnedObjectCleanupProof DeleteOwnedObjectWithProof(
        SafeFileHandle handle,
        WindowsFileIdentity identity,
        string volumeProbePath,
        out bool deletePendingArmed)
    {
        OwnedObjectCleanupProof proof = DeleteOwnedObjectWithProofCore(
            handle,
            identity,
            volumeProbePath,
            out deletePendingArmed);

        if (proof is OwnedObjectCleanupProof.Gone or OwnedObjectCleanupProof.Unlinked)
            WorkspaceOwnershipRegistry.NotifyExactObjectCleanup(identity, proof);

        return proof;
    }

    private static OwnedObjectCleanupProof DeleteOwnedObjectWithProofCore(
        SafeFileHandle handle,
        WindowsFileIdentity identity,
        string volumeProbePath,
        out bool deletePendingArmed)
    {
        deletePendingArmed = false;

        if (!WindowsFileIdentity.TryCapture(handle, out var before, out _)) return OwnedObjectCleanupProof.Unknown;
        WindowsFileIdentity pre = before!;

        if (pre.VolumeSerialNumber != identity.VolumeSerialNumber ||
            pre.FileIndex != identity.FileIndex ||
            pre.IsReparsePoint ||
            ((pre.FileAttributes & FileAttributeDirectory) != 0) !=
            ((identity.FileAttributes & FileAttributeDirectory) != 0))
        {
            // A proof primitive must never operate on a handle whose identity
            // is different from the identity recorded by the transaction.
            return OwnedObjectCleanupProof.Unknown;
        }

        if (pre.LinkCount == 0)
        {
            // The object no longer exists under any pathname (a foreign actor
            // unlinked it).  It is freed when the last handle closes.
            return OwnedObjectCleanupProof.Unlinked;
        }
        if (pre.LinkCount > 1)
        {
            // A foreign hard-link alias already exists: the object cannot be
            // proven gone through this handle.
            return OwnedObjectCleanupProof.AliasAlive;
        }

        if (!DeleteOwnedObject(handle))
        {
            // Disposition could not be armed (non-empty directory, sharing
            // violation, access denied, ...): no deletion proof exists.
            return OwnedObjectCleanupProof.Unknown;
        }
        deletePendingArmed = true;

        // A delete-pending handle can report zero links immediately after the
        // disposition is armed.  That is already kernel-backed exact-object
        // evidence: no directory entry can resolve this object, and the
        // object is freed when this last retained handle closes.  Prefer this
        // same-handle proof so a filesystem/API-specific by-FileId response
        // cannot turn an otherwise proven unlink into an ambiguous result.
        if (WindowsFileIdentity.TryCapture(handle, out var after, out _))
        {
            WindowsFileIdentity postDisposition = after!;
            if (postDisposition.VolumeSerialNumber != identity.VolumeSerialNumber ||
                postDisposition.FileIndex != identity.FileIndex ||
                postDisposition.IsReparsePoint ||
                ((postDisposition.FileAttributes & FileAttributeDirectory) != 0) !=
                ((identity.FileAttributes & FileAttributeDirectory) != 0))
            {
                handle.Dispose();
                return OwnedObjectCleanupProof.Unknown;
            }

            if (postDisposition.LinkCount == 0)
            {
                handle.Dispose();
                return OwnedObjectCleanupProof.Unlinked;
            }
            if (postDisposition.LinkCount > 1)
            {
                handle.Dispose();
                return OwnedObjectCleanupProof.AliasAlive;
            }
        }
        // An unavailable post-disposition observation is not a gone proof;
        // continue with the exact FileId probe below.

        // The object is now delete-pending: it is only freed when the LAST
        // open handle to it closes (probe H2/E2).  While this handle is still
        // open, a by-FileId query observes the pending-deletion object as
        // ACCESS_DENIED — inconclusive, never proof.  Release the handle so
        // the kernel completes the deletion, then re-query the exact FileId:
        // a live alias still resolves (Alive => AliasAlive), a fully deleted
        // object does not (NotAlive => Gone), and anything else fails closed.
        handle.Dispose();
        ObjectAliveCheck probe = IsObjectAliveByFileId(identity, volumeProbePath);
        if (probe == ObjectAliveCheck.Alive)
        {
            // An alias was introduced between the LinkCount read and arming.
            return OwnedObjectCleanupProof.AliasAlive;
        }
        if (probe == ObjectAliveCheck.Unknown)
        {
            return OwnedObjectCleanupProof.Unknown;
        }
        return OwnedObjectCleanupProof.Gone;
    }

    private static string GetVolumeNameForPath(string path, out bool resolved)
    {
        resolved = false;
        var root = new System.Text.StringBuilder(512);
        if (!GetVolumePathNameW(path, root, (uint)root.Capacity))
        {
            return string.Empty;
        }
        var volume = new System.Text.StringBuilder(512);
        if (!GetVolumeNameForVolumeMountPointW(root.ToString(), volume, (uint)volume.Capacity))
        {
            return string.Empty;
        }
        resolved = true;
        return volume.ToString();
    }

    private static bool RenameThroughHandle(SafeFileHandle handle, string finalPath, out int win32Error)
    {
        if (string.IsNullOrWhiteSpace(finalPath))
        {
            win32Error = ErrorInvalidParameter;
            return false;
        }

        byte[] nameBytes = Encoding.Unicode.GetBytes(WindowsNativePath.Extended(finalPath));
        int replaceOffset = checked((int)Marshal.OffsetOf<FileRenameInfoHeader>("ReplaceIfExists"));
        int rootOffset = checked((int)Marshal.OffsetOf<FileRenameInfoHeader>("RootDirectory"));
        int lengthOffset = checked((int)Marshal.OffsetOf<FileRenameInfoHeader>("FileNameLength"));
        int fileNameOffset = checked(lengthOffset + sizeof(uint));

        byte[] buffer = new byte[checked(fileNameOffset + nameBytes.Length)];
        Span<byte> span = buffer;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(replaceOffset), 0); // ReplaceIfExists = FALSE
        if (IntPtr.Size == 8)
        {
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(rootOffset), 0); // RootDirectory = null
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(rootOffset), 0);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(lengthOffset), (uint)nameBytes.Length);
        nameBytes.CopyTo(span.Slice(fileNameOffset));

        if (!SetFileInformationByHandle(handle, FileRenameInfoClass, buffer, (uint)buffer.Length))
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }

        win32Error = 0;
        return true;
    }

    private static CleanerException BuildPublishFailure(string finalPath, int win32Error)
    {
        string detail = win32Error == ErrorFileExists || win32Error == ErrorAlreadyExists
            ? $"Destination file already exists: '{finalPath}'. The no-overwrite handle rename refused to replace a foreign object."
            : $"Handle-based no-overwrite publish of the owned object to '{finalPath}' failed (Win32 error {win32Error}).";
        return new CleanerException(
            CleanerFailureCategory.PublishFailed,
            CleanerFailureStage.Commit,
            SourceProtocol.Unknown,
            detail);
    }

    private static string ComputeSha256FromHandle(SafeFileHandle handle, string finalPath, CancellationToken cancellationToken)
    {
        if (!GetFileSizeEx(handle, out long length))
        {
            throw new CleanerException(
                CleanerFailureCategory.PublishFailed,
                CleanerFailureStage.Commit,
                SourceProtocol.Unknown,
                $"Unable to determine the length of the published object '{finalPath}' while computing its SHA-256 (Win32 error {Marshal.GetLastWin32Error()}).");
        }

        using var sha = SHA256.Create();
        byte[] buffer = new byte[ShaBufferSize];
        long offset = 0;
        while (offset < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = RandomAccess.Read(handle, buffer, offset);
            if (read <= 0)
            {
                throw new CleanerException(
                    CleanerFailureCategory.PublishFailed,
                    CleanerFailureStage.Commit,
                    SourceProtocol.Unknown,
                    $"Short read while computing the SHA-256 of the published object '{finalPath}'.");
            }
            sha.TransformBlock(buffer, 0, read, null, 0);
            offset += read;
        }

        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash
            ?? throw new CleanerException(
                CleanerFailureCategory.PublishFailed,
                CleanerFailureStage.Commit,
                SourceProtocol.Unknown,
                $"SHA-256 computation of the published object '{finalPath}' produced no hash."));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileRenameInfoHeader
    {
        public int ReplaceIfExists;
        public IntPtr RootDirectory;
        public uint FileNameLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        public byte DeleteFile;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileForCommit(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(
        SafeFileHandle file, IntPtr volumeName, uint volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength,
        out uint fileSystemFlags, IntPtr fileSystemName, uint fileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        [In] byte[] fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        ref FileDispositionInfo fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileSizeEx(SafeFileHandle hFile, out long lpFileSize);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    // GENERIC_READ | DELETE | FILE_READ_ATTRIBUTES
    private const uint CommitDesiredAccess = 0x80000000 | 0x00010000 | 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileRenameInfoClass = 3; // FILE_INFO_BY_HANDLE_CLASS::FileRenameInfo (user-mode enum; 3, NOT the ntifs FileRenameInformation=10)
    private const int FileDispositionInfoClass = 4; // FILE_INFO_BY_HANDLE_CLASS::FileDispositionInfo
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;
    private const int ErrorInvalidParameter = 87;
    private const int ShaBufferSize = 128 * 1024;

    private const uint GenericRead = 0x80000000;
    private const uint FileShareWrite = 0x00000002;
    private const uint BackupSemantics = 0x02000000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileListDirectory = 0x00000001;
    private const uint WorkspaceDirectoryReadAccess = FileListDirectory | FileReadAttributes;
    private const uint WorkspaceDirectoryCleanupAccess = WorkspaceDirectoryReadAccess | 0x00010000;
    private const uint ObjCaseInsensitive = 0x00000040;

    // NtCreateFile / OpenFileById constants (directory atomic create +
    // by-FileId existence probe).  FILE_DIRECTORY_FILE alone (without
    // FILE_BACKUP_SEMANTICS) is the valid create-options set for creating a
    // directory through NtCreateFile (probe H1); BACKUP_SEMANTICS there
    // yields STATUS_INVALID_PARAMETER.
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileCreate = 2;
    private const uint FileDirectoryFile = 0x00000001;
    private const uint FileIdType = 0; // 64-bit FileId (NTFS)
    private const uint FileIdDescriptorSize = 24; // dwSize for 64-bit FileId union (16-byte union + 8-byte alignment)
    private const int StatusObjectNameCollision = unchecked((int)0xC0000035);
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdDescriptor
    {
        public uint dwSize;
        public uint FileIdType;
        public ulong FileId;
        public ulong Padding; // union max member (128-bit ExtendedFileId) is 16 bytes => sizeof == 24
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(
        out SafeFileHandle fileHandle,
        uint desiredAccess,
        ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatusBlock,
        IntPtr allocationSize,
        uint fileAttributes,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        IntPtr eaBuffer,
        uint eaLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(
        SafeFileHandle hFile,
        ref FileIdDescriptor lpFileId,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwFlagsAndAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(
        string lpszFileName,
        StringBuilder lpszVolumePathName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint,
        StringBuilder lpszVolumeName,
        uint cchBufferLength);
}

/// <summary>
/// Result of the public <see cref="OpenFileById"/> exact-FileId existence
/// query.  Alive means the object (or an alias of it) still resolves on its
/// volume; NotAlive means the query ran and returned a definite not-found
/// result; Unknown means the volume could not be opened or the failure is
/// inconclusive (including INVALID_PARAMETER, ACCESS_DENIED, sharing
/// violations, and unsupported identity modes) — callers must fail closed and
/// NEVER report the object gone on Unknown.
/// </summary>
public enum ObjectAliveCheck
{
    Alive,
    NotAlive,
    Unknown
}

/// <summary>
/// Object-based cleanup proof produced from a retained exact handle — never
/// from a pathname.  Gone: single-link, delete-pending armed, and a definite
/// not-found FileId probe after the handle is released.  Unlinked:
/// LinkCount == 0 through the handle (a foreign actor already removed its
/// pathname).  AliasAlive: the object still exists under a foreign hard-link
/// alias (cleanup is unproven).  Unknown: no proof could be obtained — the
/// caller MUST fail closed (RollbackFailed).
/// </summary>
public enum OwnedObjectCleanupProof
{
    Gone,
    Unlinked,
    AliasAlive,
    Unknown
}

/// <summary>
/// Evidence produced by a same-handle publication: the final pathname, the
/// object identity captured from the publishing HANDLE (never a pathname
/// re-lookup), and the byte length / SHA-256 of that same object.  This is the
/// only source of truth for the final <see cref="MediaArtifact"/> ownership
/// fields of a committed Cleaner output.
/// </summary>
internal sealed record PublishedOwnedFile(
    string FinalPath,
    WindowsFileIdentity FileIdentity,
    long ByteLength,
    string Sha256);
