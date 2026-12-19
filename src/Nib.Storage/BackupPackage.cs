using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace Nib.Storage;

/// <summary>Reads and writes .nibpkg files: the current kind (<see cref="BackupArchive"/>) and the older one, a zip with the whole database.</summary>
public static class BackupPackage
{
    public const string Extension = ".nibpkg";

    /// <summary>Packs <paramref name="snapshot"/> (a finished database copy, which this empties) to <paramref name="path"/>, which only appears once it is complete.</summary>
    public static void Write(string snapshot, string path, DateTime time) => BackupArchive.Add(snapshot, path, time);

    /// <summary>Writes the notebooks in a backup of either kind to a new database. Of several days it takes <paramref name="day"/>, or the newest.</summary>
    public static void Extract(string package, DateTime? day, string database)
    {
        File.Delete(database);
        bool whole;
        using (var zip = ZipFile.OpenRead(package))
        {
            var entry = zip.GetEntry("notebooks.db");
            whole = entry is not null;
            if (entry is not null) entry.ExtractToFile(database);
            else if (zip.GetEntry("days") is null) throw new InvalidDataException("This backup does not contain notebooks.");
        }
        try
        {
            if (!whole) BackupArchive.Extract(package, day, database);
            // A real SQLite file starts with this 16 byte header.
            using var f = File.OpenRead(database);
            var head = new byte[16];
            if (f.Read(head, 0, 16) < 16 || System.Text.Encoding.ASCII.GetString(head, 0, 15) != "SQLite format 3") throw new InvalidDataException("This backup is damaged.");
        }
        catch (Exception e)
        {
            try { File.Delete(database); } catch (IOException) { }
            if (e is InvalidDataException or IOException) throw;
            throw new InvalidDataException("This backup is damaged.", e);
        }
    }
}

/// <summary>
/// Automatic backups: one file that holds the last days. Older versions wrote a file for every day, which are still listed and
/// deleted when their time comes. Only files named by <see cref="FileName"/> and <see cref="ArchiveName"/> are ever touched,
/// so a backup someone saved or renamed in the same folder is safe.
/// </summary>
public static class AutoBackupPlan
{
    private const string Prefix = "Nib automatic backup ";
    public const string ArchiveName = "Nib automatic backups" + BackupPackage.Extension;
    private const string Stamp = "yyyy-MM-dd HHmm";

    public static string FileName(DateTime local) => Prefix + local.ToString(Stamp, System.Globalization.CultureInfo.InvariantCulture) + BackupPackage.Extension;

    public static DateTime? TimeOf(string fileName) =>
        fileName.StartsWith(Prefix, StringComparison.Ordinal) && fileName.EndsWith(BackupPackage.Extension, StringComparison.OrdinalIgnoreCase)
        && DateTime.TryParseExact(fileName[Prefix.Length..^BackupPackage.Extension.Length], Stamp,
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t)
            ? t : null;

    /// <summary>Automatic backups in the folder, newest first.</summary>
    public static List<(string Path, DateTime Time)> List(string folder)
    {
        var list = new List<(string Path, DateTime Time)>();
        if (!Directory.Exists(folder)) return list;
        string archive = Path.Combine(folder, ArchiveName);
        foreach (var t in BackupArchive.Days(archive)) list.Add((archive, t));
        foreach (string f in Directory.EnumerateFiles(folder, Prefix + "*" + BackupPackage.Extension))
            if (TimeOf(Path.GetFileName(f)) is { } t) list.Add((f, t));
        list.Sort(static (a, b) => b.Time.CompareTo(a.Time));
        return list;
    }

    /// <summary>One backup per calendar day, so it is due when the newest one is from another day (a clock set back counts too).</summary>
    public static bool IsDue(DateTime? newest, DateTime now) => newest is not { } t || t.Date != now.Date;

    /// <summary>The files of single days beyond the newest <paramref name="keep"/> days.</summary>
    public static List<string> ToDelete(IReadOnlyList<(string Path, DateTime Time)> newestFirst, int keep)
    {
        var old = new List<string>();
        for (int i = Math.Max(1, keep); i < newestFirst.Count; i++)
            if (TimeOf(Path.GetFileName(newestFirst[i].Path)) is not null) old.Add(newestFirst[i].Path);
        return old;
    }
}
