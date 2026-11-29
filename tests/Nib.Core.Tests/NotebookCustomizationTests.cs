using System.Linq;
using Nib.Core.Model;
using Nib.Storage;
using Xunit;

namespace Nib.Core.Tests;

public class NotebookCustomizationTests
{
    [Fact]
    public void NotebookColorRenameAndDefaultsArePersisted()
    {
        using var tmp = new TempDb();
        using var store = new NoteStore(tmp.Path);
        var nb = store.CreateNotebook("Uni", 0xFF7A5AF8);

        store.SetNotebookColor(nb.Id, 0xFF91BAAE);
        store.RenameNotebook(nb.Id, "University");
        store.SetNotebookDefaults(nb.Id, new PageDefaults { Mode = PageMode.Infinite });

        var back = store.ListNotebooks().Single(n => n.Id == nb.Id);
        Assert.Equal(0xFF91BAAEu, back.Color);
        Assert.Equal("University", back.Name);
        Assert.Equal(PageMode.Infinite, back.Defaults!.Mode);
    }

    [Fact]
    public void DraggingNotebooksIntoANewOrderIsRemembered()
    {
        using var tmp = new TempDb();
        using var store = new NoteStore(tmp.Path);
        var a = store.CreateNotebook("A", 1);
        var b = store.CreateNotebook("B", 2);
        var c = store.CreateNotebook("C", 3);

        store.ReorderNotebooks(new[] { c.Id, a.Id, b.Id });
        Assert.Equal(new[] { "C", "A", "B" }, store.ListNotebooks().Select(n => n.Name));
    }

    [Fact]
    public void DeletedNotebooksDisappearButOthersStay()
    {
        using var tmp = new TempDb();
        using var store = new NoteStore(tmp.Path);
        var a = store.CreateNotebook("A", 1);
        var b = store.CreateNotebook("B", 2);
        store.DeleteNotebook(a.Id);
        Assert.Equal(new[] { b.Id }, store.ListNotebooks().Select(n => n.Id));
    }
}

public class ToolbarMigrationTests
{
    [Fact]
    public void DefaultToolbarIsGroupedByWorkflowAndNormal()
    {
        var def = ToolbarLayout.Default.ToList();
        Assert.Equal(ToolbarLayout.Default, ToolbarLayout.Normalize(ToolbarLayout.Default));

        // Grouped as: pen | highlighter | eraser | lasso | text | shapes | undo redo | more
        Assert.True(def.IndexOf("pen") < def.IndexOf("highlighter"));
        Assert.True(def.IndexOf("highlighter") < def.IndexOf("eraser"));
        Assert.True(def.IndexOf("eraser") < def.IndexOf("lasso"));
        Assert.True(def.IndexOf("lasso") < def.IndexOf("text"));
        Assert.True(def.IndexOf("text") < def.IndexOf("shapes"));
        Assert.True(def.IndexOf("shapes") < def.IndexOf("undo"));
        Assert.True(def.IndexOf("undo") < def.IndexOf("redo"));
        Assert.Equal("more", def[^1]);

        // Single pen slot, exclusive shapes tool, no duplicated top-bar buttons.
        Assert.DoesNotContain("snap", def);
        Assert.DoesNotContain("add-pen", def);
        Assert.DoesNotContain("focus", def);
        Assert.DoesNotContain("settings", def);
        Assert.DoesNotContain("zoom", def);
    }

    [Fact]
    public void LegacyDefaultToolbarsMigrateCleanlyToV4()
    {
        var v1 = new[]
        {
            "pens", "add-pen", "|",
            "highlighter", "eraser", "lasso", "text", "snap", "|",
            "undo", "redo", "|",
            "zoom", "insert-space", "|",
            "settings", "more",
        };
        var v2 = new[]
        {
            "pens", "add-pen", "|",
            "highlighter", "eraser", "lasso", "text", "snap", "|",
            "undo", "redo", "|",
            "zoom", "insert-space", "focus", "|",
            "settings", "more",
        };
        var v3 = new[]
        {
            "undo", "redo", "|",
            "pens", "add-pen", "highlighter", "|",
            "eraser", "lasso", "insert-space", "|",
            "text", "snap", "|",
            "more",
        };
        Assert.Equal(ToolbarLayout.Default, ToolbarLayout.Migrate(v1, version: 1));
        Assert.Equal(ToolbarLayout.Default, ToolbarLayout.Migrate(v2, version: 2));
        Assert.Equal(ToolbarLayout.Default, ToolbarLayout.Migrate(v3, version: 3));

        // Users with customized toolbars keep their own button choices across v3 -> v4.
        var custom = new[] { "pens", "eraser", "|", "undo", "more" };
        Assert.Equal(custom, ToolbarLayout.Migrate(custom, version: 3));

        // Untouched v5 default upgrades cleanly to clustered v6 Default; custom v5 stays intact.
        var v5Default = new[] { "pen", "|", "highlighter", "|", "eraser", "|", "lasso", "|", "text", "|", "shapes", "|", "undo", "redo", "|", "more" };
        Assert.Equal(ToolbarLayout.Default, ToolbarLayout.Migrate(v5Default, version: 5));
        var v5Custom = new[] { "pen", "|", "eraser", "lasso", "|", "undo", "more" };
        Assert.Equal(v5Custom, ToolbarLayout.Migrate(v5Custom, version: 5));
    }

    [Fact]
    public void OlderCustomToolbarsGetTheFocusButtonBeforeTheMenuExactlyOnce()
    {
        var old = new[] { "pens", "eraser", "|", "undo", "settings", "more" };
        var migrated = ToolbarLayout.Migrate(old, version: 0);
        Assert.Equal(new[] { "pens", "eraser", "|", "undo", "settings", "focus", "more" }, migrated);

        // Already migrated: a user who removed it keeps it removed.
        Assert.Equal(old, ToolbarLayout.Migrate(old, ToolbarLayout.CurrentVersion));
        // Nothing doubles when it is already there.
        Assert.Equal(1, ToolbarLayout.Migrate(migrated, 0).Count(i => i == "focus"));
    }

    [Fact]
    public void MigrationNeverLosesTheMenuOrAddsUnknownButtons()
    {
        var m = ToolbarLayout.Migrate(new[] { "pens", "bogus" }, 0);
        Assert.Contains("more", m);
        Assert.DoesNotContain("bogus", m);
        Assert.Contains("focus", m);

        // Legacy "snap" remaps cleanly to exclusive "shapes" and never produces a second toggle.
        var noDualSnap = ToolbarLayout.Normalize(new[] { "pen", "snap", "more" });
        Assert.DoesNotContain("snap", noDualSnap);
        Assert.Contains("shapes", noDualSnap);
    }

    [Fact]
    public void TheFocusDockReplacesTheFocusButtonWithItsOwnExitButton()
    {
        var dock = ToolbarLayout.ForFocus(ToolbarLayout.Default);
        Assert.Equal("nav", dock[0]);
        Assert.DoesNotContain("focus", dock);
        Assert.Contains("zoom", dock);
        Assert.Contains("exit-focus", dock);
        Assert.Equal("more", dock[^1]);
        Assert.True(dock.IndexOf("sidebar") < dock.IndexOf("exit-focus"));
    }
}
