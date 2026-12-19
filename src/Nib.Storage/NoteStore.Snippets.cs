using System;
using System.Collections.Generic;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Serialization;

namespace Nib.Storage;

/// <summary>Saved elements and page templates, and the small pictures of pages.</summary>
public sealed partial class NoteStore
{
    private enum ItemType { Stroke = 0, Text = 1, Image = 2 }

    /// <summary>Stores a copy of <paramref name="c"/>. The picture and PDF data it uses must be there already (it is: it was on a page).</summary>
    public long SaveSnippet(SnippetKind kind, string name, PageContent c)
    {
        long id = IdGenerator.Next();
        _db.InTransaction(() =>
        {
            _db.Prepare("INSERT INTO snippets(id, kind, name, layout, sort, created) VALUES(?1,?2,?3,?4,?5,?5)")
                .Bind(1, id).Bind(2, (int)kind).Bind(3, name).Bind(4, c.Layout is null ? null : NibJson.Serialize(c.Layout)).Bind(5, Now()).Run();
            void Add(ItemType type, long item, long z, int layer, string? asset, byte[] data) =>
                _db.Prepare("INSERT INTO snippet_items(snippet_id, type, id, z, layer, asset, data) VALUES(?1,?2,?3,?4,?5,?6,?7)")
                    .Bind(1, id).Bind(2, (int)type).Bind(3, item).Bind(4, z).Bind(5, layer).Bind(6, asset).Bind(7, data).Run();
            foreach (var s in c.Strokes) Add(ItemType.Stroke, s.Id, s.Z, s.Layer, null, InkCodec.EncodeToSpan(s).ToArray());
            foreach (var t in c.Texts) Add(ItemType.Text, t.Id, t.Z, t.Layer, null, TextCodec.EncodeToSpan(t).ToArray());
            foreach (var i in c.Images) Add(ItemType.Image, i.Id, i.Z, i.Layer, i.AssetId, ImageCodec.Encode(i));
        });
        return id;
    }

    /// <summary>The newest first.</summary>
    public List<SnippetInfo> ListSnippets(SnippetKind kind)
    {
        var list = new List<SnippetInfo>();
        var st = _db.Prepare("SELECT id, name FROM snippets WHERE kind=?1 ORDER BY sort DESC, id DESC");
        st.Bind(1, (int)kind);
        while (st.Step()) list.Add(new SnippetInfo(st.GetInt64(0), kind, st.GetString(1) ?? ""));
        st.Reset();
        return list;
    }

    public PageContent? LoadSnippet(long id)
    {
        var head = _db.Prepare("SELECT layout FROM snippets WHERE id=?1");
        head.Bind(1, id);
        bool there = head.Step();
        string? layout = there ? head.GetString(0) : null;
        head.Reset();
        if (!there) return null;
        var strokes = new List<Stroke>();
        var texts = new List<TextContainer>();
        var images = new List<ImageItem>();
        var st = _db.Prepare("SELECT type, id, z, layer, asset, data FROM snippet_items WHERE snippet_id=?1 ORDER BY z");
        st.Bind(1, id);
        while (st.Step())
        {
            long item = st.GetInt64(1), z = st.GetInt64(2);
            int layer = st.GetInt32(3);
            try
            {
                switch ((ItemType)st.GetInt32(0))
                {
                    case ItemType.Stroke: strokes.Add(InkCodec.Decode(item, z, st.GetBlob(5), layer)); break;
                    case ItemType.Text: texts.Add(TextCodec.Decode(item, z, st.GetBlob(5), layer)); break;
                    case ItemType.Image: images.Add(ImageCodec.Decode(item, z, layer, st.GetString(4) ?? "", st.GetBlob(5))); break;
                }
            }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException) { } // a damaged part is left out
        }
        st.Reset();
        return new PageContent(layout is null ? null : NibJson.DeserializePageLayout(layout), strokes, texts, images);
    }

    public void RenameSnippet(long id, string name) => _db.Prepare("UPDATE snippets SET name=?2 WHERE id=?1").Bind(1, id).Bind(2, name).Run();

    public void DeleteSnippet(long id)
    {
        _db.Prepare("DELETE FROM snippet_items WHERE snippet_id=?1").Bind(1, id).Run();
        _db.Prepare("DELETE FROM snippets WHERE id=?1").Bind(1, id).Run();
    }

    /// <summary>A new page that starts as a copy of <paramref name="c"/>.</summary>
    public PageInfo CreatePageFrom(long sectionId, string title, PageContent c, int level = 0, long? afterPageId = null)
    {
        PageInfo? made = null;
        var copy = c.Fresh();
        _db.InTransaction(() => made = CreatePage(sectionId, title, c.Layout ?? PageDefaults.ResolveNewPage(null, null), level, afterPageId));
        Save(new PageChangeSet { PageId = made!.Id, UpsertStrokes = copy.Strokes, UpsertTexts = copy.Texts, UpsertImages = copy.Images });
        return made;
    }

    /// <summary>The stored picture of a page, when it still shows the page as it is.</summary>
    public byte[]? GetThumb(long pageId, int look)
    {
        var st = _db.Prepare("SELECT t.data FROM thumbs t JOIN pages p ON p.id = t.page_id WHERE t.page_id=?1 AND t.look=?2 AND t.modified = p.modified");
        st.Bind(1, pageId).Bind(2, look);
        byte[]? data = st.Step() ? st.GetBlob(0).ToArray() : null;
        st.Reset();
        return data;
    }

    /// <param name="modified">When the page was last changed as it was drawn (<see cref="PageModifiedMs"/>, read before loading it).</param>
    public void PutThumb(long pageId, long modified, int look, byte[] data)
    {
        if (PageModifiedMs(pageId) == 0) return; // gone in the meantime
        _db.Prepare("INSERT OR REPLACE INTO thumbs(page_id, modified, look, data) VALUES(?1,?2,?3,?4)").Bind(1, pageId).Bind(2, modified).Bind(3, look).Bind(4, data).Run();
    }
}
