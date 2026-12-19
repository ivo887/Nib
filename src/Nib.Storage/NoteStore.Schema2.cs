namespace Nib.Storage;

public sealed partial class NoteStore
{
    /// <summary>
    /// Version 2: pictures and PDF pages, layers, saved elements and templates, page thumbnails, recognized handwriting.
    /// Only adds tables and columns with defaults, so a version 1 Nib can still open the file (it ignores what it doesn't know).
    /// </summary>
    private void MigrateToV2()
    {
        if (!HasColumn("strokes", "layer")) _db.Execute("ALTER TABLE strokes ADD COLUMN layer INTEGER NOT NULL DEFAULT 0");
        if (!HasColumn("texts", "layer")) _db.Execute("ALTER TABLE texts ADD COLUMN layer INTEGER NOT NULL DEFAULT 0");
        _db.Execute("""
            CREATE TABLE IF NOT EXISTS assets(
                id TEXT PRIMARY KEY, kind INTEGER NOT NULL, width REAL NOT NULL, height REAL NOT NULL,
                name TEXT, created INTEGER NOT NULL, data BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS images(
                page_id INTEGER NOT NULL REFERENCES pages(id) ON DELETE CASCADE,
                id INTEGER NOT NULL, z INTEGER NOT NULL, layer INTEGER NOT NULL DEFAULT 0,
                asset TEXT NOT NULL, data BLOB NOT NULL,
                PRIMARY KEY(page_id, id)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ix_images_asset ON images(asset);
            CREATE TABLE IF NOT EXISTS snippets(
                id INTEGER PRIMARY KEY, kind INTEGER NOT NULL, name TEXT NOT NULL, layout TEXT,
                sort REAL NOT NULL, created INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS snippet_items(
                snippet_id INTEGER NOT NULL REFERENCES snippets(id) ON DELETE CASCADE,
                type INTEGER NOT NULL, id INTEGER NOT NULL, z INTEGER NOT NULL, layer INTEGER NOT NULL DEFAULT 0,
                asset TEXT, data BLOB NOT NULL,
                PRIMARY KEY(snippet_id, type, id)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS page_ink(
                page_id INTEGER PRIMARY KEY REFERENCES pages(id) ON DELETE CASCADE,
                modified INTEGER NOT NULL, text TEXT NOT NULL, words BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS thumbs(
                page_id INTEGER PRIMARY KEY REFERENCES pages(id) ON DELETE CASCADE,
                modified INTEGER NOT NULL, look INTEGER NOT NULL, data BLOB NOT NULL);
            """);
    }

    private bool HasColumn(string table, string column)
    {
        var st = _db.Prepare($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name=?1");
        st.Bind(1, column);
        bool has = st.Step() && st.GetInt64(0) > 0;
        st.Reset();
        return has;
    }
}
