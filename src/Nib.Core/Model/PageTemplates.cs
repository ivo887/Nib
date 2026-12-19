using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Numerics;
using Nib.Core.Geometry;
using Nib.Core.Ink;

namespace Nib.Core.Model;

/// <summary>A page to start from. <paramref name="Make"/> fits it to the paper new pages have.</summary>
public sealed record PageTemplate(string Key, string Name, string Group, Func<PageLayout, PageContent> Make);

/// <summary>What the cells of a page designed by the user start with.</summary>
public enum CellFill { Empty, Lines, Checkboxes }

/// <summary>A page the user puts together: paper, a title, lines to fill in and a grid of areas with headings.</summary>
public sealed record PageDesign
{
    public BackgroundSpec Paper { get; init; } = BackgroundSpec.Blank;
    public bool Landscape { get; init; }
    public string Title { get; init; } = "";
    /// <summary>Short lines to fill in under the title, such as Date.</summary>
    public IReadOnlyList<string> Fields { get; init; } = Array.Empty<string>();
    public int Columns { get; init; } = 1;
    public int Rows { get; init; } = 1;
    /// <summary>Headings of the areas, row by row. Missing ones stay empty.</summary>
    public IReadOnlyList<string> Headings { get; init; } = Array.Empty<string>();
    public CellFill Fill { get; init; }

    public const int MaxColumns = 8, MaxRows = 12;

    /// <summary>"Date, Name" typed by the user as a list.</summary>
    public static string[] Split(string text) => text.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>
/// The templates that come with Nib. Their lines and labels are on a locked layer under the one that is written on, so the
/// eraser and the lasso leave them alone.
/// </summary>
public static class PageTemplates
{
    public const int FormLayer = 1;
    private const string Papers = "Paper", Study = "Study", Plan = "Planning", Work = "Work", Creative = "Creative";

    public static readonly IReadOnlyList<PageTemplate> BuiltIn = new PageTemplate[]
    {
        new("blank", "Blank", Papers, p => Paper(p, BackgroundSpec.Blank)),
        new("lined", "Lined", Papers, p => Paper(p, BackgroundSpec.CollegeRuled)),
        new("lined-narrow", "Narrow lines", Papers, p => Paper(p, BackgroundSpec.CollegeRuled with { Rule = LineRule.Narrow, Spacing = BackgroundSpec.Rules.Narrow, MarginLine = false })),
        new("lined-wide", "Wide lines", Papers, p => Paper(p, BackgroundSpec.CollegeRuled with { Rule = LineRule.Wide, Spacing = BackgroundSpec.Rules.Wide })),
        new("legal", "Legal pad", Papers, p => Paper(p, BackgroundSpec.CollegeRuled with { PaperColor = 0xFFFFF6C9, LineColor = 0xFFB7C7D8 })),
        new("squares", "Squares", Papers, p => Paper(p, BackgroundSpec.Squares5mm)),
        new("squares-large", "Large squares", Papers, p => Paper(p, BackgroundSpec.Squares5mm with { Spacing = PageUnits.FromMillimeters(10) })),
        new("dots", "Dot grid", Papers, p => Paper(p, BackgroundSpec.DotGrid5mm)),
        new("graph", "Graph paper", Papers, p => Paper(p, BackgroundSpec.Graph1mm)),
        new("isometric", "Isometric", Papers, Isometric),
        new("handwriting", "Handwriting practice", Papers, Handwriting),

        new("cornell", "Cornell notes", Study, p => Paper(p, BackgroundSpec.Cornell)),
        new("lecture", "Lecture notes", Study, Lecture),
        new("reading", "Reading notes", Study, Reading),
        new("vocabulary", "Vocabulary", Study, p => Table(p, "Vocabulary", new[] { ("Word", 0.3f), ("Meaning", 0.4f), ("Example", 0.3f) }, 18)),
        new("lab", "Lab report", Study, p => Stack(p, "Lab report", new[] { "Date", "Partner" }, ("Question", 0.1f), ("Hypothesis", 0.12f), ("Materials and method", 0.26f), ("Results", 0.32f), ("Conclusion", 0.2f))),
        new("essay", "Essay outline", Study, p => Stack(p, "Essay outline", new[] { "Topic" }, ("Main claim", 0.12f), ("Introduction", 0.14f), ("Point 1 and evidence", 0.2f), ("Point 2 and evidence", 0.2f), ("Point 3 and evidence", 0.2f), ("Conclusion", 0.14f))),
        new("kwl", "Know, want, learned", Study, p => Columns(p, "Topic", "I know", "I want to know", "I learned")),
        new("compare", "Comparison", Study, Compare),
        new("mindmap", "Mind map", Study, MindMap),
        new("axes", "Coordinate axes", Study, Axes),

        new("todo", "To-do list", Plan, ToDo),
        new("day", "Day plan", Plan, Day),
        new("week", "Week plan", Plan, Week),
        new("month", "Month", Plan, Month),
        new("year", "Year overview", Plan, p => Cells(p, "Year", 3, 4, "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December")),
        new("habits", "Habit tracker", Plan, Habits),
        new("goals", "Goals", Plan, p => Stack(p, "Goals", Array.Empty<string>(), ("What I want", 0.16f), ("Why", 0.16f), ("Steps", 0.36f), ("What could stop me", 0.14f), ("How I know it worked", 0.18f))),
        new("priorities", "Priorities", Plan, p => Cells(p, "Priorities", 2, 2, "Urgent and important", "Important, not urgent", "Urgent, not important", "Neither")),
        new("meals", "Meal plan", Plan, Meals),
        new("shopping", "Shopping list", Plan, p => Checks(p, "Shopping", 2)),
        new("budget", "Budget", Plan, p => Table(p, "Budget", new[] { ("Date", 0.16f), ("What", 0.44f), ("In", 0.2f), ("Out", 0.2f) }, 20)),
        new("trip", "Trip plan", Plan, p => Cells(p, "Trip", 2, 3, "Getting there", "Staying", "To see", "To eat", "To pack", "Costs")),

        new("meeting", "Meeting notes", Work, Meeting),
        new("project", "Project plan", Work, p => Stack(p, "Project", new[] { "Owner", "Due" }, ("Goal", 0.14f), ("Scope", 0.18f), ("Milestones", 0.28f), ("Risks", 0.18f), ("Next steps", 0.22f))),
        new("board", "Task board", Work, p => Columns(p, "Board", "To do", "Doing", "Done")),
        new("swot", "SWOT", Work, p => Cells(p, "SWOT", 2, 2, "Strengths", "Weaknesses", "Opportunities", "Threats")),
        new("timeline", "Timeline", Work, Timeline),
        new("interview", "Interview", Work, p => Stack(p, "Interview", new[] { "Who", "Date" }, ("Questions", 0.3f), ("Answers", 0.5f), ("What I think", 0.2f))),

        new("storyboard", "Storyboard", Creative, Storyboard),
        new("comic", "Comic page", Creative, Comic),
        new("phone", "Phone screens", Creative, Phones),
        new("browser", "Web page sketch", Creative, Browser),
        new("music", "Music", Creative, Music),
        new("piano", "Piano music", Creative, Piano),
        new("tabs", "Guitar tabs", Creative, Tabs),
        new("recipe", "Recipe", Creative, Recipe),
    };

    private static PageContent Paper(PageLayout like, BackgroundSpec bg) => PageContent.Empty with { Layout = like with { Background = bg, Layers = null, SheetCount = 1 } };

    /// <summary>A page put together by the user.</summary>
    public static PageContent Make(PageDesign d, PageLayout like)
    {
        int columns = Math.Clamp(d.Columns, 1, PageDesign.MaxColumns), rows = Math.Clamp(d.Rows, 1, PageDesign.MaxRows);
        like = like with { Landscape = d.Landscape };
        if (string.IsNullOrWhiteSpace(d.Title) && d.Fields.Count == 0 && columns * rows == 1 && d.Headings.Count == 0 && d.Fill == CellFill.Empty) return Paper(like, d.Paper);
        var f = new Form(like, d.Paper);
        if (!string.IsNullOrWhiteSpace(d.Title)) f.Title(d.Title.Trim());
        f.Fields(d.Fields);
        f.Grid(columns, rows, d.Headings, d.Fill);
        return f.Done();
    }

    // ---- shapes of forms that several templates share ----

    /// <summary>Areas under each other, each with its share of the height.</summary>
    private static PageContent Stack(PageLayout p, string title, string[] fields, params (string Name, float Part)[] areas)
    {
        var f = new Form(p);
        f.Title(title);
        f.Fields(fields);
        float y = f.Y, room = f.Bottom - y;
        for (int i = 0; i < areas.Length; i++)
        {
            f.Label(areas[i].Name, f.Left, y + 10);
            y += room * areas[i].Part;
            if (i < areas.Length - 1) f.Line(f.Left, y, f.Right, y);
        }
        return f.Done();
    }

    private static PageContent Cells(PageLayout p, string title, int columns, int rows, params string[] names)
    {
        var f = new Form(p);
        f.Title(title);
        f.Grid(columns, rows, names, CellFill.Empty);
        return f.Done();
    }

    private static PageContent Columns(PageLayout p, string title, params string[] names) => Cells(p, title, names.Length, 1, names);

    private static PageContent Table(PageLayout p, string title, (string Name, float Part)[] columns, int rows)
    {
        var f = new Form(p);
        f.Title(title);
        float top = f.Y + 14, head = top + 26, step = (f.Bottom - head) / rows, x = f.Left;
        for (int i = 0; i < columns.Length; i++)
        {
            if (i > 0) f.Line(x, top, x, f.Bottom);
            f.Label(columns[i].Name, x + (i > 0 ? 8 : 0), top, width: f.Width * columns[i].Part - 10);
            x += f.Width * columns[i].Part;
        }
        f.Line(f.Left, head, f.Right, head, 1.4f);
        for (int i = 1; i <= rows; i++) f.Line(f.Left, head + i * step, f.Right, head + i * step);
        return f.Done();
    }

    private static PageContent Checks(PageLayout p, string title, int columns)
    {
        var f = new Form(p);
        f.Title(title);
        f.Grid(columns, 1, Array.Empty<string>(), CellFill.Checkboxes);
        return f.Done();
    }

    // ---- paper ----

    private static PageContent Isometric(PageLayout p)
    {
        var f = new Form(p);
        float w = p.SheetWidth, h = p.SheetHeight, gap = PageUnits.FromMillimeters(8), dy = gap / MathF.Cos(MathF.PI / 6);
        const uint pale = 0xFFCBD8E4;
        for (float x = gap; x < w - 1; x += gap) f.Line(x, 1, x, h - 1, 0.6f, pale);
        float rise = w * MathF.Tan(MathF.PI / 6);
        for (float y = -MathF.Ceiling(rise / dy) * dy; y < h + rise; y += dy)
        {
            f.Clipped(0, y, w, y + rise, 0.6f, pale);
            f.Clipped(0, y, w, y - rise, 0.6f, pale);
        }
        return f.Done();
    }

    private static PageContent Handwriting(PageLayout p)
    {
        var f = new Form(p);
        const float x = 26f;
        for (float y = f.Top; y + 3 * x <= f.Bottom; y += 3 * x + 30)
        {
            f.Line(f.Left, y, f.Right, y, 0.7f);
            f.Dashes(f.Left, y + x, f.Right, y + x);
            f.Line(f.Left, y + 2 * x, f.Right, y + 2 * x, 1.2f, 0xFF8FB4DA);
            f.Line(f.Left, y + 3 * x, f.Right, y + 3 * x, 0.7f);
        }
        return f.Done();
    }

    // ---- study ----

    private static PageContent Lecture(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Lecture");
        f.Fields(new[] { "Course", "Date" });
        float side = f.Right - f.Width * 0.3f, low = f.Bottom - f.Height * 0.16f;
        f.Label("Notes", f.Left, f.Y + 10);
        f.Label("Key ideas", side + 12, f.Y + 10);
        f.Label("Questions", side + 12, f.Y + (low - f.Y) * 0.55f + 10);
        f.Line(side, f.Y, side, low);
        f.Line(side, f.Y + (low - f.Y) * 0.55f, f.Right, f.Y + (low - f.Y) * 0.55f);
        f.Line(f.Left, low, f.Right, low);
        f.Label("In short", f.Left, low + 10);
        return f.Done();
    }

    private static PageContent Reading(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Reading notes");
        f.Fields(new[] { "Book", "Author", "Pages" });
        float y = f.Y, room = f.Bottom - y, half = f.Left + f.Width / 2;
        f.Label("What it is about", f.Left, y + 10);
        f.Line(f.Left, y + room * 0.2f, f.Right, y + room * 0.2f);
        f.Label("Main ideas", f.Left, y + room * 0.2f + 10);
        f.Line(f.Left, y + room * 0.6f, f.Right, y + room * 0.6f);
        f.Label("Quotes", f.Left, y + room * 0.6f + 10);
        f.Label("What I think", half + 12, y + room * 0.6f + 10);
        f.Line(half, y + room * 0.6f, half, f.Bottom);
        return f.Done();
    }

    private static PageContent Compare(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Compare");
        float r = MathF.Min(f.Width * 0.31f, (f.Bottom - f.Y) * 0.4f), x = f.Left + f.Width / 2, y = f.Y + 40 + r;
        f.Circle(x - r * 0.58f, y, r);
        f.Circle(x + r * 0.58f, y, r);
        f.Label("Only A", x - r * 1.2f, y - r * 0.6f, width: 90);
        f.Label("Both", x - 18, y - r * 0.6f, width: 60);
        f.Label("Only B", x + r * 0.8f, y - r * 0.6f, width: 70);
        if (y + r + 60 < f.Bottom) f.Label("What follows from this", f.Left, y + r + 30);
        return f.Done();
    }

    private static PageContent MindMap(PageLayout p)
    {
        var f = new Form(p);
        float x = f.Left + f.Width / 2, y = f.Top + f.Height / 2, rx = f.Width * 0.36f, ry = f.Height * 0.36f, r = MathF.Min(f.Width, f.Height) * 0.1f;
        f.Circle(x, y, r * 1.3f, 1.6f);
        for (int i = 0; i < 6; i++)
        {
            var (sin, cos) = MathF.SinCos(MathF.PI / 6 + i * MathF.PI / 3);
            float cx = x + cos * rx, cy = y + sin * ry;
            var d = Vector2.Normalize(new Vector2(cx - x, cy - y));
            f.Line(x + d.X * r * 1.3f, y + d.Y * r * 1.3f, cx - d.X * r, cy - d.Y * r);
            f.Circle(cx, cy, r);
        }
        return f.Done();
    }

    private static PageContent Axes(PageLayout p)
    {
        var f = new Form(p, BackgroundSpec.Squares5mm);
        float cell = BackgroundSpec.Squares5mm.Spacing;
        // On the lines of the paper, in the middle of the sheet.
        float x = MathF.Round(p.SheetWidth / 2 / cell) * cell, y = MathF.Round(p.SheetHeight / 2 / cell) * cell;
        const uint dark = 0xFF666B78;
        f.Line(f.Left, y, f.Right, y, 1.6f, dark);
        f.Line(x, f.Top, x, f.Bottom, 1.6f, dark);
        f.Line(f.Right, y, f.Right - 10, y - 5, 1.6f, dark); f.Line(f.Right, y, f.Right - 10, y + 5, 1.6f, dark);
        f.Line(x, f.Top, x - 5, f.Top + 10, 1.6f, dark); f.Line(x, f.Top, x + 5, f.Top + 10, 1.6f, dark);
        for (float d = cell * 2; x + d < f.Right - 12 && x - d > f.Left; d += cell * 2) { f.Line(x + d, y - 4, x + d, y + 4, 1.2f, dark); f.Line(x - d, y - 4, x - d, y + 4, 1.2f, dark); }
        for (float d = cell * 2; y + d < f.Bottom && y - d > f.Top + 12; d += cell * 2) { f.Line(x - 4, y + d, x + 4, y + d, 1.2f, dark); f.Line(x - 4, y - d, x + 4, y - d, 1.2f, dark); }
        f.Label("x", f.Right - 14, y + 8, width: 14);
        f.Label("y", x + 10, f.Top - 4, width: 14);
        return f.Done();
    }

    // ---- planning ----

    private static PageContent Month(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Month");
        string[] days = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
        float w = f.Width / 7, top = f.Y + 32, h = (f.Bottom - top) / 6;
        for (int i = 0; i < 7; i++) f.Label(days[i], f.Left + i * w + 4, f.Y + 10, 9.5f, w - 6);
        for (int i = 0; i <= 6; i++) f.Line(f.Left, top + i * h, f.Right, top + i * h);
        for (int i = 0; i <= 7; i++) f.Line(f.Left + i * w, top, f.Left + i * w, f.Bottom);
        return f.Done();
    }

    private static PageContent Habits(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Habits");
        float name = f.Width * 0.26f, w = (f.Width - name) / 31, top = f.Y + 30, h = MathF.Min((f.Bottom - top) / 14, w * 2.2f);
        for (int d = 1; d <= 31; d++)
            if (d % 5 == 0 || d == 1) f.Label(d.ToString(System.Globalization.CultureInfo.InvariantCulture), f.Left + name + (d - 1) * w, f.Y + 12, 7.5f, 24);
        int rows = (int)((f.Bottom - top) / h);
        for (int i = 0; i <= rows; i++) f.Line(f.Left, top + i * h, f.Right, top + i * h, 0.8f);
        for (int d = 0; d <= 31; d++) f.Line(f.Left + name + d * w, top, f.Left + name + d * w, top + rows * h, 0.8f);
        return f.Done();
    }

    private static PageContent Meals(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Meals");
        string[] days = { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" };
        string[] meals = { "Breakfast", "Lunch", "Dinner" };
        float first = f.Width * 0.17f, w = (f.Width - first) / 3, top = f.Y + 34, h = (f.Bottom - top) / 7;
        for (int i = 0; i < 3; i++) { f.Label(meals[i], f.Left + first + i * w + 8, f.Y + 12, width: w - 10); f.Line(f.Left + first + i * w, top, f.Left + first + i * w, f.Bottom); }
        for (int i = 0; i < 7; i++) { f.Line(f.Left, top + i * h, f.Right, top + i * h); f.Label(days[i], f.Left, top + i * h + 8, 9.5f, first - 4); }
        return f.Done();
    }

    private static PageContent Timeline(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Timeline");
        float x = f.Left + f.Width * 0.5f, top = f.Y + 20, step = (f.Bottom - top) / 8;
        f.Line(x, top, x, f.Bottom, 2f);
        for (int i = 0; i < 8; i++)
        {
            float y = top + step * (i + 0.5f);
            f.Circle(x, y, 6, 1.6f);
            int way = i % 2 == 0 ? -1 : 1;
            f.Line(x + way * 6, y, x + way * 40, y);
            f.Line(x + way * 48, y + 14, way < 0 ? f.Left : f.Right, y + 14);
        }
        return f.Done();
    }

    // ---- creative ----

    private static PageContent Comic(PageLayout p)
    {
        var f = new Form(p);
        const float g = 14f;
        float h = (f.Height - 2 * g) / 3, w = f.Width;
        const uint ink = 0xFF666B78;
        f.Box(f.Left, f.Top, w * 0.6f - g / 2, h, 1.6f, ink);
        f.Box(f.Left + w * 0.6f + g / 2, f.Top, w * 0.4f - g / 2, h, 1.6f, ink);
        f.Box(f.Left, f.Top + h + g, w, h, 1.6f, ink);
        float third = (w - 2 * g) / 3;
        for (int i = 0; i < 3; i++) f.Box(f.Left + i * (third + g), f.Top + 2 * (h + g), third, h, 1.6f, ink);
        return f.Done();
    }

    private static PageContent Phones(PageLayout p)
    {
        var f = new Form(p);
        bool wide = p.SheetWidth > p.SheetHeight;
        int columns = wide ? 4 : 2, rows = wide ? 1 : 2;
        float cw = f.Width / columns, ch = f.Height / rows, h = MathF.Min(ch - 50, (cw - 40) * 2.05f), w = h / 2.05f;
        for (int i = 0; i < columns * rows; i++)
        {
            float x = f.Left + i % columns * cw + (cw - w) / 2, y = f.Top + i / columns * ch + 8;
            f.RoundBox(x, y, w, h, w * 0.12f, 1.6f, 0xFF666B78);
            f.Line(x + w * 0.36f, y + h * 0.028f, x + w * 0.64f, y + h * 0.028f, 2.4f, 0xFF666B78);
            f.Line(x, y + h + 26, x + w, y + h + 26);
        }
        return f.Done();
    }

    private static PageContent Browser(PageLayout p)
    {
        var f = new Form(p);
        bool wide = p.SheetWidth > p.SheetHeight;
        int n = wide ? 1 : 2;
        float part = f.Height / n;
        for (int i = 0; i < n; i++)
        {
            float y = f.Top + i * part, h = part - 40;
            f.RoundBox(f.Left, y, f.Width, h, 8, 1.6f, 0xFF666B78);
            f.Line(f.Left, y + 30, f.Right, y + 30, 1.2f, 0xFF666B78);
            for (int b = 0; b < 3; b++) f.Circle(f.Left + 16 + b * 16, y + 15, 4, 1.2f);
            f.RoundBox(f.Left + 70, y + 7, f.Width - 86, 16, 7, 1f);
        }
        return f.Done();
    }

    private static PageContent Piano(PageLayout p)
    {
        var f = new Form(p);
        const float gap = 8f, stave = gap * 4, system = stave * 2 + 40;
        for (float y = f.Top + 24; y + system <= f.Bottom; y += system + 52)
        {
            for (int i = 0; i < 5; i++)
            {
                f.Line(f.Left, y + i * gap, f.Right, y + i * gap, 0.8f, 0xFF8A8E99);
                f.Line(f.Left, y + stave + 40 + i * gap, f.Right, y + stave + 40 + i * gap, 0.8f, 0xFF8A8E99);
            }
            f.Line(f.Left, y, f.Left, y + system, 1.6f, 0xFF8A8E99);
            f.Line(f.Right, y, f.Right, y + system, 1.2f, 0xFF8A8E99);
        }
        return f.Done();
    }

    private static PageContent Tabs(PageLayout p)
    {
        var f = new Form(p);
        const float gap = 12f;
        string[] strings = { "e", "B", "G", "D", "A", "E" };
        for (float y = f.Top + 20; y + gap * 5 <= f.Bottom; y += gap * 5 + 56)
        {
            for (int i = 0; i < 6; i++)
            {
                f.Label(strings[i], f.Left, y + i * gap - 7, 7.5f, 14);
                f.Line(f.Left + 18, y + i * gap, f.Right, y + i * gap, 0.8f, 0xFF8A8E99);
            }
            for (int b = 0; b <= 4; b++) { float x = f.Left + 18 + b * (f.Width - 18) / 4; f.Line(x, y, x, y + gap * 5, 1f, 0xFF8A8E99); }
        }
        return f.Done();
    }

    private static PageContent Recipe(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Recipe");
        f.Fields(new[] { "Serves", "Time", "Oven" });
        float x = f.Left + f.Width * 0.36f, low = f.Bottom - f.Height * 0.14f;
        f.Label("Ingredients", f.Left, f.Y + 10);
        f.Label("Steps", x + 14, f.Y + 10);
        f.Line(x, f.Y, x, low);
        for (float y = f.Y + 56; y < low - 8; y += 26) f.Line(f.Left, y, x - 14, y);
        f.Line(f.Left, low, f.Right, low);
        f.Label("Notes", f.Left, low + 10);
        return f.Done();
    }

    private static PageContent ToDo(PageLayout p)
    {
        var f = new Form(p);
        f.Title("To do");
        var items = ImmutableArray.CreateBuilder<Paragraph>();
        for (int i = 0; i < 8; i++) items.Add(Paragraph.Plain("", TextStyle.Default with { SizePt = 14f }).WithTag(TagDefinition.ToDo, true));
        f.Write(f.Left + TextContainer.TagGutter, f.Y + 14, f.Width - TextContainer.TagGutter, new RichText { Paragraphs = items.ToImmutable() });
        return f.Done();
    }

    private static PageContent Meeting(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Meeting");
        float half = f.Left + f.Width * 0.5f;
        f.Label("Date", f.Left, f.Y + 14);
        f.Label("People", half, f.Y + 14);
        f.Line(f.Left, f.Y + 62, half - 24, f.Y + 62);
        f.Line(half, f.Y + 62, f.Right, f.Y + 62);
        float top = f.Y + 84, room = f.Bottom - top;
        f.Label("Agenda", f.Left, top);
        f.Line(f.Left, top + room * 0.2f, f.Right, top + room * 0.2f);
        f.Label("Notes", f.Left, top + room * 0.2f + 14);
        f.Line(f.Left, top + room * 0.72f, f.Right, top + room * 0.72f);
        f.Label("Decisions", f.Left, top + room * 0.72f + 14);
        f.Line(half - 12, top + room * 0.72f, half - 12, f.Bottom);
        f.Label("Next steps", half + 6, top + room * 0.72f + 14);
        return f.Done();
    }

    private static PageContent Day(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Today");
        float split = f.Left + f.Width * 0.58f, top = f.Y + 14;
        float step = (f.Bottom - top - 26) / 14f;
        f.Label("Schedule", f.Left, top);
        for (int i = 0; i < 14; i++)
        {
            float y = top + 26 + i * step;
            f.Label((7 + i).ToString(System.Globalization.CultureInfo.InvariantCulture) + ":00", f.Left, y + 4, 9f);
            f.Line(f.Left, y + step, split - 24, y + step);
        }
        f.Line(split - 6, top, split - 6, f.Bottom);
        f.Label("Most important", split + 12, top);
        for (int i = 1; i <= 3; i++) f.Line(split + 12, top + 26 + i * 34, f.Right, top + 26 + i * 34);
        float mid = top + 26 + 4 * 34;
        f.Label("Also", split + 12, mid);
        f.Label("Notes", split + 12, mid + (f.Bottom - mid) * 0.5f);
        return f.Done();
    }

    private static PageContent Week(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Week");
        string[] names = { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday", "Notes" };
        float top = f.Y + 12, w = f.Width / 2, h = (f.Bottom - top) / 4;
        for (int i = 0; i < 8; i++) f.Label(names[i], f.Left + (i % 2) * (w + 12), top + i / 2 * h + 10);
        for (int i = 1; i < 4; i++) f.Line(f.Left, top + i * h, f.Right, top + i * h);
        f.Line(f.Left + w, top, f.Left + w, f.Bottom);
        return f.Done();
    }

    private static PageContent Music(PageLayout p)
    {
        var f = new Form(p);
        const float gap = 9f, stave = gap * 4;
        float between = 84f;
        for (float y = f.Top + 30; y + stave <= f.Bottom; y += between)
            for (int i = 0; i < 5; i++) f.Line(f.Left, y + i * gap, f.Right, y + i * gap, 0.8f, 0xFF8A8E99);
        return f.Done();
    }

    private static PageContent Storyboard(PageLayout p)
    {
        var f = new Form(p);
        f.Title("Storyboard");
        const float gutter = 28f;
        float top = f.Y + 18, w = (f.Width - gutter) / 2, rowHeight = (f.Bottom - top + gutter) / 3;
        float h = MathF.Min(w * 9 / 16, rowHeight - 70);
        if (h < 20) return f.Done();
        for (int i = 0; i < 6; i++)
        {
            float x = f.Left + (i % 2) * (w + gutter), y = top + i / 2 * rowHeight;
            f.Line(x, y, x + w, y, 1.2f); f.Line(x + w, y, x + w, y + h, 1.2f); f.Line(x + w, y + h, x, y + h, 1.2f); f.Line(x, y + h, x, y, 1.2f);
            f.Line(x, y + h + 24, x + w, y + h + 24);
            f.Line(x, y + h + 46, x + w, y + h + 46);
        }
        return f.Done();
    }

    /// <summary>Draws a form on one sheet, inside margins.</summary>
    private sealed class Form
    {
        private const uint Rule = 0xFFC4C8D2, Ink = 0xFF666B78, Heading = 0xFF2B2E38;
        private readonly List<Stroke> _lines = new();
        private readonly List<TextContainer> _texts = new();
        private readonly PageLayout _layout;
        private long _z;

        public float Left { get; }
        public float Right { get; }
        public float Top { get; }
        public float Bottom { get; }
        public float Width => Right - Left;
        /// <summary>Where the space under the title starts.</summary>
        public float Y { get; private set; }

        public float Height => Bottom - Top;

        public Form(PageLayout like, BackgroundSpec? paper = null)
        {
            // A form needs an edge to fit to: an endless page gets the size of a sheet.
            _layout = like with { Mode = PageMode.Fixed, Background = paper ?? BackgroundSpec.Blank, SheetCount = 1 };
            float margin = MathF.Min(_layout.SheetWidth, _layout.SheetHeight) * 0.075f;
            (Left, Top, Right, Bottom) = (margin, margin, _layout.SheetWidth - margin, _layout.SheetHeight - margin);
            Y = Top;
        }

        public void Title(string text)
        {
            Put(text, Left, Top, Width, TextStyle.Default with { SizePt = 22f, Flags = TextStyleFlags.Bold, Color = Heading });
            Y = Top + 50;
            Line(Left, Y, Right, Y, 1.2f);
        }

        /// <summary>Lines to fill in next to each other, each with its name.</summary>
        public void Fields(IReadOnlyList<string> names)
        {
            const int inRow = 4;
            for (int from = 0; from < names.Count && Y < Bottom - 120; from += inRow)
            {
                int n = Math.Min(inRow, names.Count - from);
                float w = (Width - (n - 1) * 20) / n;
                for (int i = 0; i < n; i++)
                {
                    float x = Left + i * (w + 20);
                    Label(names[from + i], x, Y + 12, 9.5f, w);
                    Line(x, Y + 56, x + w, Y + 56);
                }
                Y += 62;
            }
            if (names.Count > 0) Y += 8;
        }

        /// <summary>Areas of the same size in the space that is left, with their headings.</summary>
        public void Grid(int columns, int rows, IReadOnlyList<string> names, CellFill fill)
        {
            float top = Y > Top ? Y + 10 : Top, w = Width / columns, h = (Bottom - top) / rows;
            for (int i = 1; i < columns; i++) Line(Left + i * w, top, Left + i * w, Bottom);
            for (int i = 1; i < rows; i++) Line(Left, top + i * h, Right, top + i * h);
            for (int i = 0; i < columns * rows; i++)
            {
                float x = Left + i % columns * w + (i % columns > 0 ? 10 : 0), right = Left + (i % columns + 1) * w - (i % columns < columns - 1 ? 10 : 0);
                float y = top + i / columns * h;
                bool named = i < names.Count && names[i].Length > 0;
                if (named) Label(names[i], x, y + 8, width: right - x);
                if (fill == CellFill.Empty) continue;
                for (float line = y + (named ? 56 : 34); line <= y + h - 6; line += 28)
                {
                    if (fill == CellFill.Checkboxes) Box(x + 1, line - 15, 12, 12, 1f, 0xFF9AA0AE);
                    Line(x + (fill == CellFill.Checkboxes ? 22 : 0), line, right, line);
                }
            }
        }

        public void Box(float x, float y, float w, float h, float width = 1.2f, uint color = Rule)
        {
            Line(x, y, x + w, y, width, color); Line(x + w, y, x + w, y + h, width, color);
            Line(x + w, y + h, x, y + h, width, color); Line(x, y + h, x, y, width, color);
        }

        public void RoundBox(float x, float y, float w, float h, float r, float width = 1.2f, uint color = Rule)
        {
            var path = new List<Vector2>();
            foreach (var (cx, cy, from) in new[] { (x + w - r, y + r, -MathF.PI / 2), (x + w - r, y + h - r, 0f), (x + r, y + h - r, MathF.PI / 2), (x + r, y + r, MathF.PI) })
                for (int i = 0; i <= 8; i++) { var (sin, cos) = MathF.SinCos(from + i * MathF.PI / 16); path.Add(new Vector2(cx + cos * r, cy + sin * r)); }
            path.Add(path[0]);
            Path(path, width, color);
        }

        public void Circle(float x, float y, float r, float width = 1.2f, uint color = Rule)
        {
            int n = Math.Clamp((int)(r * 0.8f), 16, 96);
            var path = new List<Vector2>(n + 1);
            for (int i = 0; i <= n; i++) { var (sin, cos) = MathF.SinCos(i * MathF.Tau / n); path.Add(new Vector2(x + cos * r, y + sin * r)); }
            Path(path, width, color);
        }

        public void Dashes(float x0, float y, float x1, float y1)
        {
            for (float x = x0; x < x1; x += 14) Line(x, y, MathF.Min(x + 7, x1), y1, 0.7f);
        }

        /// <summary>The part of a slanted line that is on the sheet.</summary>
        public void Clipped(float x0, float y0, float x1, float y1, float width, uint color)
        {
            float slope = (y1 - y0) / (x1 - x0), top = 1, bottom = _layout.SheetHeight - 1;
            float At(float y) => x0 + (y - y0) / slope;
            float a = MathF.Max(x0 + 1, MathF.Min(At(top), At(bottom))), b = MathF.Min(x1 - 1, MathF.Max(At(top), At(bottom)));
            if (b - a > 2) Line(a, y0 + (a - x0) * slope, b, y0 + (b - x0) * slope, width, color);
        }

        private void Path(List<Vector2> path, float width, uint color)
        {
            var points = new InkPoint[path.Count];
            for (int i = 0; i < points.Length; i++) points[i] = new InkPoint(path[i].X, path[i].Y, 0.5f, 0, 0, -1, i);
            _lines.Add(new Stroke(IdGenerator.Next(), ++_z, PenKind.Ballpoint, color, width, PenDynamics.Default, StrokeFlags.None, points) { Layer = FormLayer });
        }

        public void Label(string text, float x, float y, float size = 10.5f, float width = 200f) =>
            Put(text, x, y, MathF.Max(12f, MathF.Min(width, Right - x)), TextStyle.Default with { SizePt = size, Color = Ink });

        private void Put(string text, float x, float y, float width, TextStyle style) =>
            _texts.Add(new TextContainer(IdGenerator.Next(), ++_z, x, y, width, RichText.FromPlain(text, style)) { Layer = FormLayer });

        /// <summary>Text to be filled in: on the layer that is written on.</summary>
        public void Write(float x, float y, float width, RichText text) => _texts.Add(new TextContainer(IdGenerator.Next(), ++_z, x, y, width, text));

        public void Line(float x0, float y0, float x1, float y1, float width = 1f, uint color = Rule)
        {
            var a = new Vector2(x0, y0);
            var b = new Vector2(x1, y1);
            int n = Math.Max(1, (int)(Vector2.Distance(a, b) / 60f));
            var points = new InkPoint[n + 1];
            for (int i = 0; i <= n; i++)
            {
                var v = Vector2.Lerp(a, b, i / (float)n);
                points[i] = new InkPoint(v.X, v.Y, 0.5f, 0, 0, -1, i);
            }
            _lines.Add(new Stroke(IdGenerator.Next(), ++_z, PenKind.Ballpoint, color, width, PenDynamics.Default, StrokeFlags.None, points) { Layer = FormLayer });
        }

        public PageContent Done() => new(_layout with
        {
            Layers = new[] { new PageLayer { Id = FormLayer, Name = "Form", Locked = true }, new PageLayer { Id = 0, Name = "Layer 1" } },
        }, _lines, _texts, Array.Empty<ImageItem>());
    }
}
