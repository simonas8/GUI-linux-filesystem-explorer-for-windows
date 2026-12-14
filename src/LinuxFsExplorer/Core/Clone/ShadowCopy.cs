using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace LinuxFsExplorer.Core.Clone;

/// <summary>
/// Shadow copies of one or more volumes, all from the same moment (Windows' Volume Shadow Copy Service).
/// They exist as long as this object: Windows deletes them by itself when it is released or the process ends.
/// The service has no COM type library, so its C++ interface is called by position (vsbackup.h).
/// </summary>
internal sealed unsafe partial class ShadowCopy : IDisposable
{
    private const int ContextBackup = 0, ContextNoWriters = 0x10; // both are deleted automatically
    private const int BackupTypeCopy = 5;                         // programs must not take this for their regular backup
    private const int InsufficientStorage = unchecked((int)0x8004231F);
    private const int AlreadyInProgress = unchecked((int)0x80042316);
    private const int AsyncPending = 0x00042309, AsyncCancelled = 0x0004230B;

    // Positions in IVssBackupComponents
    private const int InitializeForBackup = 5, SetBackupState = 6, GatherWriterMetadata = 9, FreeWriterMetadata = 12,
        PrepareForBackup = 14, BackupComplete = 27, SetContext = 35, StartSnapshotSet = 36, AddToSnapshotSet = 37,
        DoSnapshotSet = 38, GetSnapshotProperties = 42;

    [StructLayout(LayoutKind.Sequential)]
    private struct SnapshotProperties
    {
        public Guid Snapshot, Set;
        public int Count;
        public char* Device, OriginalVolume, OriginatingMachine, ServiceMachine, ExposedName, ExposedPath;
        public Guid Provider;
        public int Attributes;
        public long Created;
        public int Status;
    }

    [LibraryImport("vssapi.dll")]
    private static partial int CreateVssBackupComponentsInternal(out nint components);

    [LibraryImport("vssapi.dll")]
    private static partial void VssFreeSnapshotPropertiesInternal(SnapshotProperties* properties);

    private nint _vss;
    private readonly Dictionary<string, string> _devices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether programs were asked to save their data first.</summary>
    public bool WithWriters { get; }

    /// <summary>The device that shows the volume as it was, without a backslash at the end.</summary>
    public string DeviceOf(string volume) => _devices[volume];

    /// <param name="volumes">Names like \\?\Volume{...}\</param>
    public static ShadowCopy Create(IReadOnlyList<string> volumes, CancellationToken ct)
    {
        try
        {
            try { return new ShadowCopy(volumes, writers: true, ct); }
            // One program that does not answer is enough to fail. The files are still consistent without them.
            catch (COMException ex) when (ex.HResult != InsufficientStorage && !ServiceDisabled)
            {
                ct.ThrowIfCancellationRequested();
                return new ShadowCopy(volumes, writers: false, ct);
            }
        }
        catch (COMException ex)
        {
            throw new IOException(ex.HResult switch
            {
                _ when ServiceDisabled => Loc.T("The Windows service \"Volume Shadow Copy\" is disabled. It is needed to copy a disk that is in use."),
                InsufficientStorage => Loc.T("There is not enough free space on the Windows disk for a shadow copy. Free some space and try again."),
                AlreadyInProgress => Loc.T("Another program is making a shadow copy right now. Try again in a few minutes."),
                _ => Loc.F("Windows could not make a shadow copy ({0}).", "0x" + ex.HResult.ToString("X8")),
            }, ex);
        }
    }

    /// <summary>The errors Windows gives for this vary and say nothing useful. The services are the coordinator and the provider.</summary>
    private static bool ServiceDisabled => Array.Exists(new[] { "VSS", "swprv" }, s =>
        Microsoft.Win32.Registry.GetValue($@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{s}", "Start", null) is 4);

    private ShadowCopy(IReadOnlyList<string> volumes, bool writers, CancellationToken ct)
    {
        WithWriters = writers;
        Check(CreateVssBackupComponentsInternal(out _vss));
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Method(InitializeForBackup))(_vss, 0));
            Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Method(SetContext))(_vss, writers ? ContextBackup : ContextNoWriters));
            Check(((delegate* unmanaged[Stdcall]<nint, byte, byte, int, byte, int>)Method(SetBackupState))(_vss, 0, 1, BackupTypeCopy, 0));
            if (writers)
            {
                Run(GatherWriterMetadata, ct);
                Check(((delegate* unmanaged[Stdcall]<nint, int>)Method(FreeWriterMetadata))(_vss));
            }
            Guid set;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)Method(StartSnapshotSet))(_vss, &set));
            var ids = new Guid[volumes.Count];
            for (int i = 0; i < ids.Length; i++)
                fixed (char* name = volumes[i])
                fixed (Guid* id = &ids[i])
                    Check(((delegate* unmanaged[Stdcall]<nint, char*, Guid, Guid*, int>)Method(AddToSnapshotSet))(_vss, name, Guid.Empty, id));
            if (writers) Run(PrepareForBackup, ct);
            Run(DoSnapshotSet, ct);
            for (int i = 0; i < ids.Length; i++)
            {
                SnapshotProperties p;
                Check(((delegate* unmanaged[Stdcall]<nint, Guid, SnapshotProperties*, int>)Method(GetSnapshotProperties))(_vss, ids[i], &p));
                _devices[volumes[i]] = new string(p.Device);
                VssFreeSnapshotPropertiesInternal(&p);
            }
        }
        catch
        {
            Release();
            throw;
        }
    }

    private nint Method(int index) => (*(nint**)_vss)[index];

    private static void Check(int result)
    {
        if (result < 0) throw new COMException("Volume Shadow Copy", result);
    }

    /// <summary>Calls a method that works in the background and waits for it.</summary>
    private void Run(int method, CancellationToken ct)
    {
        nint job;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(method))(_vss, &job));
        var vtable = *(nint**)job;
        try
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, int>)vtable[4])(job, 300); // Wait
                int state;
                Check(((delegate* unmanaged[Stdcall]<nint, int*, int*, int>)vtable[5])(job, &state, null)); // QueryStatus
                if (state != AsyncPending)
                {
                    Check(state == AsyncCancelled ? unchecked((int)0x80004004) : state);
                    return;
                }
                if (ct.IsCancellationRequested || clock.Elapsed.TotalMinutes > 10)
                {
                    ((delegate* unmanaged[Stdcall]<nint, int>)vtable[3])(job); // Cancel
                    ct.ThrowIfCancellationRequested();
                    throw new COMException("Volume Shadow Copy", unchecked((int)0x800705B4)); // timeout
                }
            }
        }
        finally { Marshal.Release(job); }
    }

    private void Release()
    {
        if (_vss != 0) Marshal.Release(_vss);
        _vss = 0;
    }

    public void Dispose()
    {
        if (_vss == 0) return;
        if (WithWriters)
            try { Run(BackupComplete, CancellationToken.None); }
            catch (COMException) { /* only tells the programs that we are done */ }
        Release();
    }
}
