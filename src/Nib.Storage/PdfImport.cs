using System;
using System.Collections.Generic;
using Nib.Core.Geometry;
using Nib.Core.Model;

namespace Nib.Storage;

/// <summary>Turns a PDF into a section with one page for every page of the document.</summary>
public static class PdfImport
{
    /// <param name="sizes">Size of every page in page units (1/96 inch).</param>
    /// <returns>The new section and its first page.</returns>
    public static (long Section, long FirstPage) AddSection(NoteStore s, long notebookId, string name, Asset pdf, IReadOnlyList<(float Width, float Height)> sizes)
    {
        if (sizes.Count == 0) throw new ArgumentException("A PDF has at least one page.", nameof(sizes));
        s.PutAsset(pdf);
        var section = s.CreateSection(notebookId, null, name, SectionColors.ForIndex(s.ListSections(notebookId).Count));
        long first = 0;
        for (int i = 0; i < sizes.Count; i++)
        {
            float w = Math.Clamp(sizes[i].Width, 48f, 12000f), h = Math.Clamp(sizes[i].Height, 48f, 12000f);
            var layout = new PageLayout { Mode = PageMode.Fixed, Paper = new PaperSize("Custom", w / PageUnits.FromMillimeters(1f), h / PageUnits.FromMillimeters(1f)), SheetCount = 1, Background = BackgroundSpec.Blank };
            var page = s.CreatePage(section.Id, sizes.Count == 1 ? name : $"{name}, page {i + 1}", layout);
            if (i == 0) first = page.Id;
            s.Save(new PageChangeSet
            {
                PageId = page.Id,
                UpsertImages = new[] { new ImageItem(IdGenerator.Next(), 1, pdf.Id, i, new RectF(0, 0, layout.SheetWidth, layout.SheetHeight)) { Locked = true } },
            });
        }
        return (section.Id, first);
    }
}
