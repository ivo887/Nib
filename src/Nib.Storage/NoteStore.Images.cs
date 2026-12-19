using System;
using System.Collections.Generic;
using Nib.Core.Model;
using Nib.Core.Serialization;

namespace Nib.Storage;

/// <summary>Pictures and PDF pages: where they sit on a page, and the files behind them (kept once, however often they are used).</summary>
public sealed partial class NoteStore
{
    /// <summary>Stores the bytes of a picture or PDF; does nothing when they are there already.</summary>
    public void PutAsset(Asset a) =>
        _db.Prepare("INSERT OR IGNORE INTO assets(id, kind, width, height, name, created, data) VALUES(?1,?2,?3,?4,?5,?6,?7)")
            .Bind(1, a.Id).Bind(2, (int)a.Kind).Bind(3, a.Width).Bind(4, a.Height).Bind(5, a.Name).Bind(6, Now()).Bind(7, a.Data).Run();

    public Asset? GetAsset(string id)
    {
        var st = _db.Prepare("SELECT kind, width, height, name, data FROM assets WHERE id=?1");
        st.Bind(1, id);
        Asset? a = st.Step()
            ? new Asset(id, (AssetKind)st.GetInt32(0), (float)st.GetDouble(1), (float)st.GetDouble(2), st.GetString(3), st.GetBlob(4).ToArray())
            : null;
        st.Reset();
        return a;
    }

    private List<ImageItem> LoadImages(long pageId)
    {
        var list = new List<ImageItem>();
        var st = _db.Prepare("SELECT id, z, layer, asset, data FROM images WHERE page_id=?1 ORDER BY z");
        st.Bind(1, pageId);
        while (st.Step())
        {
            try { list.Add(ImageCodec.Decode(st.GetInt64(0), st.GetInt64(1), st.GetInt32(2), st.GetString(3) ?? "", st.GetBlob(4))); }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException) { }
        }
        st.Reset();
        return list;
    }

    private void SaveImages(PageChangeSet c)
    {
        foreach (var i in c.UpsertImages)
            _db.Prepare("INSERT OR REPLACE INTO images(page_id, id, z, layer, asset, data) VALUES(?1,?2,?3,?4,?5,?6)")
                .Bind(1, c.PageId).Bind(2, i.Id).Bind(3, i.Z).Bind(4, i.Layer).Bind(5, i.AssetId).Bind(6, ImageCodec.Encode(i)).Run();
        foreach (long id in c.DeleteImages)
            _db.Prepare("DELETE FROM images WHERE page_id=?1 AND id=?2").Bind(1, c.PageId).Bind(2, id).Run();
    }
}
