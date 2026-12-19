using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nib.Core.Model;
using Nib.Storage;

namespace Nib.App.Services;

/// <summary>
/// A backup of every notebook once a day, keeping the last few. It reads the database through a connection of its own, so
/// neither saving nor opening pages waits for it.
/// </summary>
internal static class AutoBackup
{
    private static int s_running;

    public static string Folder(AppSettings s) =>
        string.IsNullOrWhiteSpace(s.AutoBackupFolder) ? Path.Combine(AppPaths.DataFolder, "backups") : s.AutoBackupFolder;

    /// <summary>Makes today's backup if there is none yet. Returns its path, or null when there was nothing to do.</summary>
    public static async Task<string?> RunIfDueAsync(AppSettings settings, bool force = false)
    {
        if (!settings.AutoBackup && !force) return null;
        if (Interlocked.Exchange(ref s_running, 1) != 0) return null;
        string folder = Folder(settings);
        int keep = Math.Clamp(settings.AutoBackupKeep, 1, 365);
        try
        {
            return await OnQuietThread(() =>
            {
                var now = DateTime.Now;
                var existing = AutoBackupPlan.List(folder);
                if (!force && !AutoBackupPlan.IsDue(existing.Count > 0 ? existing[0].Time : null, now)) return null;
                Directory.CreateDirectory(folder);
                string snapshot = Path.Combine(Path.GetTempPath(), $"nib-snapshot-{Guid.NewGuid():N}.db");
                string path = Path.Combine(folder, AutoBackupPlan.ArchiveName);
                try
                {
                    using (var store = new NoteStore(AppPaths.Database, readOnly: true)) store.BackupTo(snapshot);
                    try { BackupArchive.Add(snapshot, path, now, keep); }
                    catch (InvalidDataException) when (File.Exists(path))
                    {
                        // The file with the days before is damaged: set it aside, and start a new one.
                        File.Move(path, Path.Combine(folder, $"Nib damaged backups {now:yyyy-MM-dd HHmmss}{BackupPackage.Extension}"));
                        using (var store = new NoteStore(AppPaths.Database, readOnly: true)) { File.Delete(snapshot); store.BackupTo(snapshot); }
                        BackupArchive.Add(snapshot, path, now, keep);
                    }
                }
                finally { try { File.Delete(snapshot); } catch (IOException) { } }
                // Only once the new one is safely there.
                foreach (string old in AutoBackupPlan.ToDelete(AutoBackupPlan.List(folder), keep))
                    try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return path;
            });
        }
        finally { Volatile.Write(ref s_running, 0); }
    }

    /// <summary>The first backup packs every page: on a thread that lets writing and drawing go first.</summary>
    private static Task<T> OnQuietThread<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception e) { done.SetException(e); }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "backup" }.Start();
        return done.Task;
    }
}
