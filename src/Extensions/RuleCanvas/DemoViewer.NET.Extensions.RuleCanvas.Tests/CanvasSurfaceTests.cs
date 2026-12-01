#region

using Avalonia;
using DemoViewer.NET.Extensions.RuleCanvas.Model;
using DemoViewer.NET.Extensions.RuleCanvas.ViewModels;
using DemoViewer.NET.Extensions.RuleCanvas.Views;

#endregion

namespace DemoViewer.NET.Extensions.RuleCanvas.Tests;

/// <summary>
///     The surface around the graph: the gallery's order, search and the user's own flags; the diagnostics
///     list; the toast; the empty, failed and new-ruleset states; and the readable fit.
/// </summary>
public class CanvasSurfaceTests
{
    [Test]
    public async Task TheGallery_IsInTaskOrder_WithEveryStatKind_AndViewsFoldedByEvent()
    {
        IReadOnlyList<GalleryGroup> gallery = CanvasGallery.Build(EmbeddedCatalog.Root);
        using (Assert.Multiple())
        {
            await Assert.That(string.Join(",", gallery.Select(g => g.Title))).IsEqualTo("Primitives,Prefabs,Highlights,Stats,Surfacing,Gates,Views");
            await Assert.That(gallery.Single(g => g.Title == "Stats").Items.Select(i => i.Name))
                .IsEquivalentTo(["count", "sum", "capture", "flag", "compute", "tally", "streak", "bucket", "rate", "burst", "define"]);
            GalleryGroup views = gallery.Single(g => g.Title == "Views");
            await Assert.That(views.IsExpanded).IsFalse().Because("the views are the long tail");
            await Assert.That(views.Sections.Count).IsGreaterThan(1).Because("views are grouped by the event that fires them");
            await Assert.That(views.Sections.All(s => s.Title is not null)).IsTrue();
            await Assert.That(views.Sections.SelectMany(s => s.Items).Count()).IsEqualTo(views.Items.Count);
            await Assert.That(gallery.Where(g => g.Title != "Views").All(g => g.IsExpanded)).IsTrue();
            await Assert.That(gallery.SelectMany(g => g.Items).All(i => i.Hint.Length > 0)).IsTrue().Because("every item has its second line");
            await Assert.That(gallery.Single(g => g.Title == "Gates").Sections.Count).IsEqualTo(1).Because("no ruleset, no flags of the user's own");
        }
    }

    [Test]
    public async Task TheGallery_OffersTheRulesetsOwnFlagsAsGates_AndTheyGateAStat()
    {
        using RulesTree rules = RulesTree.WithUser("player_round");
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        GalleryGroup gates = vm.Gallery.Single(g => g.Title == "Gates");
        GallerySection own = gates.Sections.Single(s => s.Title == "Your flags");
        using (Assert.Multiple())
        {
            await Assert.That(own.Items.Select(i => i.Name)).Contains("round_kast");
            await Assert.That(own.Items.All(i => i.Kind == GalleryItemKind.Gate)).IsTrue();
            await Assert.That(gates.Items.Select(i => i.Name)).Contains("round_kast").Because("the flat list carries them for a drop");
        }

        vm.DropOnNode(own.Items.Single(i => i.Name == "round_kast"), vm.Nodes.Single(n => n.Id == "round_kills"));
        await Assert.That(RulesetEdits.Field(File.ReadAllText(rules.UserPath("player_round")), "round_kills", "while")).IsEqualTo("round_kast");
    }

    [Test]
    public async Task TheGallerySearch_NarrowsEveryGroup_ByTitleNameAndHint_AndOpensWhatItShows()
    {
        using RulesTree rules = RulesTree.WithUser("player_round");
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        await Assert.That(vm.VisibleGallery).IsEquivalentTo(vm.Gallery).Because("an empty search is the gallery itself");

        vm.GallerySearch = "weapon";
        using (Assert.Multiple())
        {
            await Assert.That(vm.IsGallerySearching).IsTrue();
            await Assert.That(vm.VisibleGallery.All(g => g.IsExpanded)).IsTrue();
            await Assert.That(vm.VisibleGallery.All(g => g.Items.Count > 0)).IsTrue();
            await Assert.That(vm.VisibleGallery.SelectMany(g => g.Items).Select(i => i.Name)).Contains("bucket").Because("the hint says weapon");
            await Assert.That(vm.VisibleGallery.SelectMany(g => g.Items).Select(i => i.Name)).DoesNotContain("count");
        }

        vm.GallerySearch = "Opening";
        await Assert.That(vm.VisibleGallery.SelectMany(g => g.Items).Select(i => i.Title)).Contains("Opening kills").Because("the title matches, case aside");

        vm.GallerySearch = "zzz-nothing";
        await Assert.That(vm.VisibleGallery).IsEmpty();

        vm.ClearGallerySearchCommand.Execute(null);
        await Assert.That(vm.IsGallerySearching).IsFalse();
    }

    // The strip is one row and full at 1600 px; the view says when it is narrower, and the status drops to the
    // node count alone until it widens again. A redraw while narrow keeps the short form.
    [Test]
    public async Task TheStatus_KeepsTheNodeCountAlone_WhileTheStripIsNarrow()
    {
        using RulesTree rules = RulesTree.WithUser("player_round");
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        int nodes = vm.Nodes.Count;
        int wires = vm.Connections.Count;
        string full = vm.Status;
        using (Assert.Multiple())
        {
            await Assert.That(full).IsEqualTo($"{nodes} nodes, {wires} wires").Because("unwired entries are diagnostics, not a strip number");
        }

        vm.IsStripNarrow = true;
        await Assert.That(vm.Status).IsEqualTo($"{nodes} nodes");

        vm.FocusKey = vm.Nodes.Single(n => n.Id == "round_kills").Key;
        using (Assert.Multiple())
        {
            await Assert.That(vm.Status).IsEqualTo($"{vm.Nodes.Count} nodes").Because("a redraw while narrow stays short");
            await Assert.That(vm.Nodes.Count).IsLessThan(nodes);
        }

        vm.FocusKey = null;
        vm.IsStripNarrow = false;
        await Assert.That(vm.Status).IsEqualTo(full);

        vm.SelectedRuleset = null;
        vm.IsStripNarrow = true;
        await Assert.That(vm.Status).IsEqualTo(full).Because("with nothing drawn there is no count to reword; the last words stay");
    }

    [Test]
    public async Task AddItem_PlacesUnderTheAuthoredNodes_AndQuickStartsPlaceTheirItems()
    {
        using RulesTree rules = RulesTree.WithUser("player_round");
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        double lowest = vm.Nodes.Where(n => n.IsAuthorable).Max(n => n.Location.Y + n.EstimatedSize.Height);
        GalleryItem flag = vm.Gallery.Single(g => g.Title == "Stats").Items.Single(i => i.Name == "flag");

        vm.AddItemCommand.Execute(flag);
        CanvasNodeViewModel added = vm.Nodes.Single(n => n.Id == "new_flag");
        using (Assert.Multiple())
        {
            await Assert.That(added.Location.Y).IsGreaterThanOrEqualTo(lowest).Because("it lands under the lowest authored node");
            await Assert.That(added.Kind).IsEqualTo("flag");
        }

        vm.QuickStartCommand.Execute("highlight");
        await Assert.That(vm.Nodes.Any(n => n.Id == "highlight" && n.IsHighlight)).IsTrue();
        vm.QuickStartCommand.Execute("prefab");
        await Assert.That(vm.Nodes.Any(n => n.Id == "enemy_kills")).IsTrue();
        vm.QuickStartCommand.Execute("flag");
        await Assert.That(RulesetEdits.FlagWhen(File.ReadAllText(rules.UserPath("player_round")), "new_flag_2")).IsNotEqualTo("")
            .Because("the quick start is the Stats flag with its test, not the blank primitive");
    }

    [Test]
    public async Task AddItem_OnAShippedRuleset_SaysSoOnTheToast()
    {
        using RulesTree rules = RulesTree.WithShipped("player_round");
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        string before = File.ReadAllText(rules.ShippedPath("player_round"));

        vm.AddItemCommand.Execute(vm.Gallery.Single(g => g.Title == "Stats").Items[0]);
        using (Assert.Multiple())
        {
            await Assert.That(File.ReadAllText(rules.ShippedPath("player_round"))).IsEqualTo(before);
            await Assert.That(vm.Toast?.Message).Contains("read only");
        }
    }

    [Test]
    public async Task ARefusal_ArrivesOnTheToast_EvenWhenRepeated()
    {
        using RulesTree rules = RulesTree.WithUser("player_round");
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        GalleryItem gate = vm.Gallery.Single(g => g.Title == "Gates").Items[0];

        vm.PlaceItem(gate, new Point(0, 0));
        CanvasToast? first = vm.Toast;
        vm.PlaceItem(gate, new Point(0, 0));
        CanvasToast? second = vm.Toast;
        using (Assert.Multiple())
        {
            await Assert.That(first?.Message).Contains("onto a stat");
            await Assert.That(second?.Message).IsEqualTo(first?.Message);
            await Assert.That(second?.Sequence).IsNotEqualTo(first?.Sequence).Because("the same refusal said twice is shown twice");
            await Assert.That(second?.At).IsNull().Because("no drop point was given, so the toast sits by the strip");
        }

        vm.Notify("dropped here", new Point(12, 34));
        await Assert.That(vm.Toast?.At).IsEqualTo(new Point(12, 34));
    }

    [Test]
    public async Task TheDiagnosticsList_NamesTheNode_AndSelectingALineSelectsIt()
    {
        using RulesTree rules = RulesTree.New();
        rules.User("broken", """
            ruleset: broken
            title: Broken
            for: each_player

            stats:
              kills:
                count: kill
                per: round
              ratio:
                compute: "kills / no_such_stat"
                per: match

            """);
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.PreferredRulesetId = "broken";
        vm.OnActivated(null!);
        using (Assert.Multiple())
        {
            await Assert.That(vm.DiagnosticCount).IsGreaterThan(0);
            await Assert.That(vm.DiagnosticEntries.Any(d => d.Message.Contains("no_such_stat", StringComparison.Ordinal))).IsTrue();
            await Assert.That(vm.DiagnosticEntries.All(d => d.Token == "AccentError")).IsTrue();
        }

        // Unconditional: a line without a node selects nothing, so a lost attribution must read red here.
        CanvasDiagnostic? inNode = vm.DiagnosticEntries.FirstOrDefault(d => d.Node is not null);
        await Assert.That(inNode).IsNotNull().Because("the compute diagnostic is attributed to ratio");
        List<CanvasDiagnostic> rulesetLevel = [.. vm.DiagnosticEntries.Where(d => d.Node is null)];
        using (Assert.Multiple())
        {
            await Assert.That(inNode!.Node!.Id).IsEqualTo("ratio");
            await Assert.That(inNode.Message).Contains("no_such_stat");
            await Assert.That(inNode.Where).IsEqualTo("ratio");
            await Assert.That(rulesetLevel.All(d => d.Where == "ruleset")).IsTrue();
            await Assert.That(rulesetLevel.Any(d => d.Message == inNode.Message)).IsFalse()
                .Because("a line attributed to a node is not repeated at ruleset level");
        }

        vm.SelectDiagnosticCommand.Execute(inNode);
        await Assert.That(vm.SelectedNodes).Contains(inNode.Node!);

        vm.ShowDiagnosticsList = false;
        vm.ToggleDiagnosticsListCommand.Execute(null);
        await Assert.That(vm.ShowDiagnosticsList).IsTrue();
    }

    // The strip's New flyout: a blank id makes an empty my_rules, which opens on the watermark; a typed id
    // names the file; a bad id is refused on the status and the flyout's text stays for correction.
    [Test]
    public async Task TheStripsNew_MakesAnEmptyRuleset_UnderTheTypedOrAFreshId()
    {
        using RulesTree rules = RulesTree.WithShipped("player_round");
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);

        await Assert.That(vm.CreateNewRuleset(starter: false)).IsTrue();
        using (Assert.Multiple())
        {
            await Assert.That(vm.SelectedRuleset?.Id).IsEqualTo("my_rules");
            await Assert.That(File.ReadAllText(rules.UserPath("my_rules"))).Contains("stats: {}");
            await Assert.That(vm.EmptyState).IsEqualTo(CanvasEmptyState.EmptyRuleset).Because("an empty file opens on the watermark's quick starts");
            await Assert.That(vm.IsEditable).IsTrue();
        }

        vm.NewRulesetName = "scrim_notes";
        await Assert.That(vm.CreateNewRuleset(starter: false)).IsTrue();
        using (Assert.Multiple())
        {
            await Assert.That(vm.SelectedRuleset?.Id).IsEqualTo("scrim_notes");
            await Assert.That(vm.NewRulesetName).IsEmpty().Because("a written file clears the box");
        }

        vm.NewRulesetName = "2 bad";
        await Assert.That(vm.CreateNewRuleset(starter: false)).IsFalse();
        using (Assert.Multiple())
        {
            await Assert.That(vm.EditStatus).Contains("not a valid ruleset id");
            await Assert.That(vm.NewRulesetName).IsEqualTo("2 bad").Because("the refused text stays to be corrected");
            await Assert.That(vm.SelectedRuleset?.Id).IsEqualTo("scrim_notes");
        }

        await Assert.That(vm.CreateNewRuleset(starter: true)).IsTrue();
        await Assert.That(vm.Nodes.Any(n => n.Id == "enemy_kills")).IsTrue().Because("the starter draws its one stat");
    }

    [Test]
    public async Task AnEmptyTree_ShowsTheNoRulesetsCard_AndNewRulesetFillsIt()
    {
        using RulesTree rules = RulesTree.New();
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        using (Assert.Multiple())
        {
            await Assert.That(vm.EmptyState).IsEqualTo(CanvasEmptyState.NoRulesets);
            await Assert.That(vm.IsNoRulesets).IsTrue();
            await Assert.That(vm.CanCreateRuleset).IsTrue();
            await Assert.That(vm.RulesFolder).IsEqualTo(rules.UserDirectory);
        }

        vm.NewRulesetCommand.Execute(null);
        using (Assert.Multiple())
        {
            await Assert.That(File.Exists(rules.UserPath("my_rules"))).IsTrue();
            await Assert.That(vm.SelectedRuleset?.Id).IsEqualTo("my_rules");
            await Assert.That(vm.EmptyState).IsEqualTo(CanvasEmptyState.None);
            await Assert.That(vm.Nodes.Any(n => n.Id == "enemy_kills")).IsTrue().Because("the starter composes");
            await Assert.That(vm.IsEditable).IsTrue();
        }

        vm.NewRulesetCommand.Execute(null);
        await Assert.That(vm.SelectedRuleset?.Id).IsEqualTo("my_rules_2").Because("a second one takes a fresh id");
    }

    [Test]
    public async Task ARulesetWithNothingDeclared_ShowsTheWatermark()
    {
        using RulesTree rules = RulesTree.New();
        rules.User("bare", """
            ruleset: bare
            title: Bare
            for: each_player

            stats: {}

            """);
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        using (Assert.Multiple())
        {
            await Assert.That(vm.SelectedRuleset?.Id).IsEqualTo("bare");
            await Assert.That(vm.EmptyState).IsEqualTo(CanvasEmptyState.EmptyRuleset);
            await Assert.That(vm.IsEmptyRuleset).IsTrue();
            await Assert.That(vm.HasEmptyState).IsTrue();
        }
    }

    [Test]
    public async Task AFileThatStopsLoading_ShowsTheFailureCard_NamingFileAndReason()
    {
        using RulesTree rules = RulesTree.WithUser("player_round");
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        await Assert.That(vm.EmptyState).IsEqualTo(CanvasEmptyState.None);

        // Another surface breaks the file; the next activation sees the change on disk and reloads it.
        await Task.Delay(20);
        RulesTree.Touch(rules.UserPath("player_round"), "ruleset: [not a ruleset\n");
        File.SetLastWriteTimeUtc(rules.UserPath("player_round"), DateTime.UtcNow.AddMinutes(1));
        vm.OnActivated(null!);

        using (Assert.Multiple())
        {
            await Assert.That(vm.EmptyState).IsEqualTo(CanvasEmptyState.LoadFailed);
            await Assert.That(vm.EmptyStateFile).IsEqualTo("player_round.rules.yaml");
            await Assert.That(vm.EmptyStateReason).IsNotEmpty();
            await Assert.That(vm.Toast?.Message).Contains("no longer loads");
        }
    }

    [Test]
    public async Task AFileThatStopsLoading_WhileAnotherIsBroken_IsNamedWithItsOwnReason()
    {
        using RulesTree rules = RulesTree.WithUser("player_round");
        string other = RulesTree.Touch(Path.Combine(rules.UserDirectory, "aaa_broken.rules.yaml"), "ruleset: [\nfor: each_player\nstats: {}\n");
        string open = RulesTree.Touch(Path.Combine(rules.UserDirectory, "zzz_mine.rules.yaml"),
            File.ReadAllText(rules.UserPath("player_round")).Replace("ruleset: player_round", "ruleset: mine", StringComparison.Ordinal));
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.PreferredRulesetId = "mine";
        vm.OnActivated(null!);
        await Assert.That(vm.SelectedRuleset?.Id).IsEqualTo("mine");

        RulesTree.Touch(open, "title: no id here\nstats: {}\n");
        File.SetLastWriteTimeUtc(open, DateTime.UtcNow.AddMinutes(1));
        vm.FilesChanged([open]);

        RulesetCorpus corpus = rules.Load();
        // CS2DemoKit 0.15 gives every document that does not load the same reason, so the file name is what
        // tells the two failures apart.
        await Assert.That(corpus.Failures.Select(f => f.Path)).Contains(other);
        string ownReason = corpus.Failures.Single(f => f.Path == open).Reason;
        using (Assert.Multiple())
        {
            await Assert.That(vm.EmptyState).IsEqualTo(CanvasEmptyState.LoadFailed);
            await Assert.That(vm.EmptyStateFile).IsEqualTo("zzz_mine.rules.yaml");
            await Assert.That(vm.EmptyStateReason).IsEqualTo(ownReason);
            await Assert.That(vm.EditStatus).IsEqualTo("mine no longer loads as a ruleset: " + ownReason);
        }
    }

    [Test]
    public async Task AFileThatStopsLoading_StaysOpenOnItsText_AndASaveFromThePaneLoadsItBack()
    {
        using RulesTree rules = RulesTree.WithUser("player_round");
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        string path = rules.UserPath("player_round");
        vm.Nodes.Single(n => n.Id == "round_kills").FacetToAdd = "headshot";
        string good = File.ReadAllText(path);
        await Assert.That(vm.CanUndo).IsTrue();

        const string broken = "ruleset: [not a ruleset\n";
        RulesTree.Touch(path, broken);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(2));
        vm.FilesChanged([path]);
        using (Assert.Multiple())
        {
            await Assert.That(vm.EmptyState).IsEqualTo(CanvasEmptyState.LoadFailed);
            await Assert.That(vm.SelectedRuleset?.Id).IsEqualTo("player_round");
            await Assert.That(vm.DocumentText).IsEqualTo(broken).Because("the pane shows what is on disk, not what loaded last");
            await Assert.That(vm.SourceDirty).IsFalse();
            await Assert.That(vm.CanUndo).IsFalse().Because("the break was another writer's, so the history is gone");
            await Assert.That(vm.Status).DoesNotContain("Undo is still available");
            await Assert.That(vm.IsEditable).IsTrue();
        }

        vm.SourceEdited(good);
        vm.SaveSourceCommand.Execute(null);
        using (Assert.Multiple())
        {
            await Assert.That(File.ReadAllText(path)).IsEqualTo(good);
            await Assert.That(vm.SourceDirty).IsFalse();
            await Assert.That(vm.EmptyState).IsEqualTo(CanvasEmptyState.None);
            await Assert.That(vm.Nodes.Any(n => n.Id == "round_kills")).IsTrue().Because("the file loads and draws again");
            await Assert.That(vm.EditStatus).IsEqualTo("");
            await Assert.That(vm.HasEditStatus).IsFalse();
        }
    }

    [Test]
    public async Task AFileFixedOutside_DropsTheNoLongerLoadsLine()
    {
        using RulesTree rules = RulesTree.WithUser("player_round");
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        string path = rules.UserPath("player_round");
        string good = File.ReadAllText(path);

        RulesTree.Touch(path, "ruleset: [not a ruleset\n");
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(2));
        vm.FilesChanged([path]);
        await Assert.That(vm.EmptyState).IsEqualTo(CanvasEmptyState.LoadFailed);
        await Assert.That(vm.EditStatus).Contains("no longer loads");

        RulesTree.Touch(path, good);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(4));
        vm.FilesChanged([path]);
        using (Assert.Multiple())
        {
            await Assert.That(vm.EmptyState).IsEqualTo(CanvasEmptyState.None);
            await Assert.That(vm.Nodes.Count).IsGreaterThan(0);
            await Assert.That(vm.EditStatus).IsEqualTo("").Because("the strip stops saying the file no longer loads once it does");
            await Assert.That(vm.HasEditStatus).IsFalse();
        }
    }

    [Test]
    public async Task TheReadableFit_ClampsTheZoom_AndFramesSourceToStatWhenTheChainIsTooWide()
    {
        Size viewport = new(1000, 600);
        List<(Point, Size, bool)> small = [(new Point(0, 0), new Size(200, 100), true), (new Point(300, 0), new Size(200, 100), false)];
        ReadableFit fits = ReadableFit.Of(small, viewport);
        using (Assert.Multiple())
        {
            await Assert.That(fits.Zoom).IsEqualTo(1.0).Because("a small chain is never zoomed past 1");
            await Assert.That(fits.Location).IsEqualTo(new Point(-ReadableFit.Pad, -ReadableFit.Pad));
            await Assert.That(fits.FramesSourceToStat).IsFalse();
        }

        // 1480 wide with the pad: fits at 0.68, so the whole extent is shown between the floor and 1.
        List<(Point, Size, bool)> medium = [(new Point(0, 0), new Size(200, 100), false), (new Point(1200, 0), new Size(200, 100), true)];
        ReadableFit whole = ReadableFit.Of(medium, viewport);
        using (Assert.Multiple())
        {
            await Assert.That(whole.FramesSourceToStat).IsFalse().Because("the whole extent fits above the floor");
            await Assert.That(whole.Zoom).IsEqualTo(1000.0 / 1480).Within(0.001);
            await Assert.That(whole.Zoom).IsGreaterThanOrEqualTo(ReadableFit.MinZoom);
        }

        List<(Point, Size, bool)> wide =
        [
            (new Point(0, 0), new Size(200, 100), false),
            (new Point(600, 0), new Size(360, 200), true),
            (new Point(1000, 300), new Size(360, 200), true),
            (new Point(3000, 0), new Size(200, 100), false)
        ];
        ReadableFit framed = ReadableFit.Of(wide, viewport);
        using (Assert.Multiple())
        {
            await Assert.That(framed.FramesSourceToStat).IsTrue();
            await Assert.That(framed.Zoom).IsEqualTo(1000.0 / 1440).Within(0.001)
                .Because("the width from the event column through the authored column is framed, not the scaffold after it");
            await Assert.That(framed.Location.X).IsEqualTo(-ReadableFit.Pad).Because("anchored at the extent's left, where the chain starts");
            await Assert.That(framed.Location.Y).IsEqualTo(-ReadableFit.Pad);
        }

        // Wider than the floor allows even source to stat: the authored nodes' own box is framed from its
        // top-left, so a face is under the viewport whatever the saved arrangement spread them to.
        List<(Point, Size, bool)> vast =
        [
            (new Point(0, 0), new Size(200, 100), false),
            (new Point(2000, 300), new Size(360, 200), true),
            (new Point(2600, 900), new Size(360, 200), true),
            (new Point(5000, 0), new Size(200, 100), false)
        ];
        ReadableFit edge = ReadableFit.Of(vast, viewport);
        using (Assert.Multiple())
        {
            await Assert.That(edge.FramesSourceToStat).IsTrue();
            await Assert.That(edge.Zoom).IsEqualTo(600.0 / 880).Within(0.001).Because("the authored box, 880 tall with its pad, is what fits; its 1040 width fits at more");
            await Assert.That(edge.Location).IsEqualTo(new Point(2000 - ReadableFit.Pad, 300 - ReadableFit.Pad))
                .Because("anchored at the authored box's top-left");
        }

        // Too tall rather than too wide: the width fits at 1, so the zoom stays 1 and the rest is a pan down.
        List<(Point, Size, bool)> tall = [(new Point(0, 0), new Size(200, 100), false), (new Point(300, 2000), new Size(200, 100), true)];
        ReadableFit column = ReadableFit.Of(tall, viewport);
        using (Assert.Multiple())
        {
            await Assert.That(column.FramesSourceToStat).IsTrue();
            await Assert.That(column.Zoom).IsEqualTo(ReadableFit.MaxZoom);
            await Assert.That(column.Location).IsEqualTo(new Point(-ReadableFit.Pad, -ReadableFit.Pad));
        }

        List<(Point, Size, bool)> scaffoldOnly = [(new Point(0, 0), new Size(200, 100), false), (new Point(5000, 0), new Size(200, 100), false)];
        ReadableFit floor = ReadableFit.Of(scaffoldOnly, viewport);
        using (Assert.Multiple())
        {
            await Assert.That(floor.Zoom).IsEqualTo(ReadableFit.MinZoom).Because("with nothing authored the whole width is framed, at the floor");
            await Assert.That(floor.Location.X).IsEqualTo(-ReadableFit.Pad);
        }

        await Assert.That(ReadableFit.Of([], viewport).Zoom).IsEqualTo(ReadableFit.MaxZoom);
    }

    // The minimap and the zoom cluster cover the editor's bottom edge; a fit that ignored them put nodes under them.
    [Test]
    public async Task TheReadableFit_KeepsTheChainAboveTheBottomOverlays()
    {
        Size viewport = new(1000, 600);
        List<(Point, Size, bool)> chain = [(new Point(0, 0), new Size(200, 440), true), (new Point(300, 0), new Size(200, 100), false)];
        ReadableFit bare = ReadableFit.Of(chain, viewport);
        ReadableFit reserved = ReadableFit.Of(chain, viewport, 162);
        using (Assert.Multiple())
        {
            await Assert.That(bare.Zoom).IsEqualTo(1.0).Because("520 of padded height fits 600");
            await Assert.That(reserved.Zoom).IsEqualTo((600.0 - 162) / 520).Within(0.001).Because("520 has to fit the 438 above the overlays");
            await Assert.That(reserved.Location).IsEqualTo(bare.Location).Because("the reserve shrinks the zoom, not where the chain starts");
            await Assert.That(reserved.FramesSourceToStat).IsFalse();
            await Assert.That(ReadableFit.Of(chain, viewport, -50).Zoom).IsEqualTo(1.0).Because("a negative reserve is no reserve");
        }
    }

    [Test]
    public async Task ThePanelToggles_Flip()
    {
        using RulesTree rules = RulesTree.WithUser("player_round");
        CanvasTabViewModel vm = rules.NewViewModel();
        bool inspector = vm.ShowInspector;
        bool minimap = vm.ShowMinimap;
        vm.ToggleInspectorCommand.Execute(null);
        vm.ToggleMinimapCommand.Execute(null);
        using (Assert.Multiple())
        {
            await Assert.That(vm.ShowInspector).IsEqualTo(!inspector);
            await Assert.That(vm.ShowMinimap).IsEqualTo(!minimap);
        }
    }

    [Test]
    public async Task NewRuleset_NeverOverwritesAFileThePickerDoesNotShow()
    {
        using RulesTree rules = RulesTree.New();
        string broken = rules.Broken("my_rules", "ruleset: [\n");
        string renamed = rules.User("my_rules_2", "ruleset: something_else\ntitle: Else\nstats:\n  k:\n    count: kill\n    per: round\n");
        CanvasTabViewModel vm = rules.NewViewModel();
        vm.OnActivated(null!);
        await Assert.That(vm.Rulesets.Select(r => r.Id)).DoesNotContain("my_rules");

        vm.NewRulesetCommand.Execute(null);
        using (Assert.Multiple())
        {
            await Assert.That(File.ReadAllText(broken)).IsEqualTo("ruleset: [\n").Because("a file that does not load is still the user's");
            await Assert.That(File.ReadAllText(renamed)).StartsWith("ruleset: something_else").Because("a file keyed under another id is still the user's");
            await Assert.That(vm.SelectedRuleset?.Id).IsEqualTo("my_rules_3");
            await Assert.That(File.Exists(rules.UserPath("my_rules_3"))).IsTrue();
        }
    }
}
