using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Remold.App.ViewModels.BuildPage;
using Remold.App.ViewModels.EditPage;
using Remold.App.Views;
using Remold.Core.Migoto;
using Remold.Core.Project;
using Remold.Core.Workbench;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>The Build page at the narrowest window the app allows, laid out with real text metrics: the
/// three columns scroll sideways under their own bar, and the build strip does not move with them and
/// holds every one of its buttons inside its own width.</summary>
[Collection("Dispatcher")]
public sealed class BuildStripLayoutTests
{
    /// <summary>The app over Skia with the headless platform's own drawing off, so text is measured with
    /// the fonts a window would use. The stand-in drawing gives every character one fixed width, which
    /// says nothing about whether a row of buttons fits.</summary>
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Remold.App.App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    [Fact]
    public async Task At_the_narrowest_window_the_strip_stays_put_and_holds_every_button()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(BuildStripLayoutTests));
        await session.Dispatch(MeasureNarrowestPage, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_build_menu_selects_a_route_only_when_the_plan_offers_a_choice(bool skinned)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(BuildStripLayoutTests));
        await session.Dispatch(async () =>
        {
            var vm = await BuildPageVmTests.PageOver(AuthoredEditFixtures.Golden(), new BuildModeFacts(skinned, false, null));
            var page = new BuildPageView { DataContext = vm };
            var window = new Window { Width = NarrowestPageWidth(), Height = 600, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var split = Assert.Single(page.GetVisualDescendants().OfType<SplitButton>());
                Assert.Same(vm.BuildCommand, split.Command);
                var menu = Assert.IsType<MenuFlyout>(split.Flyout);
                menu.ShowAt(split);
                Dispatcher.UIThread.RunJobs();
                var items = menu.Items.OfType<MenuItem>().ToArray();
                Assert.Equal(3, items.Length);
                Assert.Equal(items[0].Header, split.Content);
                Assert.True(items[0].IsEffectivelyEnabled);
                foreach (var item in items)
                {
                    Assert.Same(vm.SelectBuildModeCommand, item.Command);
                    if (item.CommandParameter is not BuildMode.Automatic)
                        Assert.Equal(skinned, item.IsEffectivelyEnabled);
                    if (!item.IsEffectivelyEnabled) continue;
                    item.Command!.Execute(item.CommandParameter);
                    Assert.Equal(item.Header, split.Content);
                }
                menu.Hide();
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    private static void MeasureNarrowestPage()
    {
        // The strip at its fullest: a build, its zip and its log, an install, the latest changes not built
        // yet, a loader that needs attention (the widest of the buttons that share that place), and a
        // problem count.
        var vm = new BuildPageVm(new Shell())
        {
            LastBuildDir = @"C:\mods\built",
            LastZipPath = @"C:\mods\built.zip",
            LastLogPath = @"C:\mods\built.log",
            LastInstallPath = @"C:\loader\Mods\built",
            BuildResultStale = true,
        };
        vm.Warnings.Add("A warning.");
        vm.WarningRows.Add(new BuildIssueVm("A warning.", "A warning.", "A warning.", false,
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<BuildPlacementChipVm>()));
        Assert.True(vm.LoaderNeedsAttention);

        double pageWidth = NarrowestPageWidth();
        var page = new BuildPageView { DataContext = vm };
        var window = new Window { Width = pageWidth, Height = 600, Content = page };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var strip = Assert.Single(page.GetVisualDescendants().OfType<Border>(),
                border => border.Height == 112);
            var root = Assert.IsType<Grid>(page.Content);
            var board = Assert.Single(root.Children.OfType<ScrollViewer>());

            // the columns are wider than the page and scroll; the strip is no part of what scrolls
            Assert.True(board.Extent.Width > board.Viewport.Width + 1,
                $"columns extent={board.Extent.Width:0.#}, viewport={board.Viewport.Width:0.#}");
            Assert.False(board.IsVisualAncestorOf(strip));
            Assert.Equal(pageWidth, strip.Bounds.Width, 0.5);

            var buttons = strip.GetVisualDescendants().OfType<Button>()
                .Where(button => button.IsEffectivelyVisible).ToList();
            // Build, its menu arrow, the GPU skinning link, the loader button, Open installed, Folder, Zip,
            // Log, and the counts
            Assert.Equal(9, buttons.Count);
            foreach (var button in buttons)
            {
                var origin = button.TranslatePoint(default, strip);
                Assert.NotNull(origin);
                double right = origin.Value.X + button.Bounds.Width;
                Assert.True(origin.Value.X >= -0.5 && right <= strip.Bounds.Width + 0.5,
                    $"'{button.Content}' spans {origin.Value.X:0.#}..{right:0.#} in a strip "
                    + $"{strip.Bounds.Width:0.#} wide");
            }
        }
        finally { window.Close(); }
    }

    /// <summary>The width the main window gives a page at its minimum width: the minimum, less the step
    /// rail and the page's margin on both sides, read from the window's own markup.</summary>
    private static double NarrowestPageWidth()
    {
        var document = XDocument.Load(Path.Combine(SourceHygieneTests.RepoRoot(), "src", "Remold.App",
            "Views", "MainWindow.axaml"));
        XNamespace ui = "https://github.com/avaloniaui";
        double minWidth = Number(document.Root!.Attribute("MinWidth"));
        var pane = Assert.Single(document.Descendants(ui + "Panel"), panel =>
            panel.Elements().Any(child => child.Name.LocalName == "BuildPageView"));
        var body = pane.Parent!;
        string rail = ((string?)body.Attribute("ColumnDefinitions") ?? "").Split(',')[0];
        return minWidth - double.Parse(rail, CultureInfo.InvariantCulture) - 2 * Number(pane.Attribute("Margin"));
    }

    private static double Number(XAttribute? attribute) =>
        double.Parse(Assert.IsType<XAttribute>(attribute).Value, CultureInfo.InvariantCulture);

    private sealed class Shell : IBuildPageShell
    {
        public string? WholeModKey => null;
        public BuildPlanningResult PlanBuild(AuthoredProject? project, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public BuildLoaderState LoaderState() => throw new NotSupportedException();
        public string SubjectLabel(string subject, string outfit) => throw new NotSupportedException();
        public string PartToken(TargetPart part) => throw new NotSupportedException();
        public Task<BuildRunResult> RunBuildAsync(IProgress<string> progress, Remold.Core.Migoto.BuildMode mode) => throw new NotSupportedException();
        public Task<BuildInstallResult> InstallBuildAsync(string builtDir, string package) =>
            throw new NotSupportedException();
        public Task ChooseLoaderAsync() => throw new NotSupportedException();
        public void OpenArtifact(BuildArtifactKind kind, string path) => throw new NotSupportedException();
        public BuildPreviewState ReadPreview(AuthoredProject? project) => throw new NotSupportedException();
        public Task<Bitmap?> LoadPreviewAsync(string path, int decodeWidth) => throw new NotSupportedException();
        public Task<string?> PickPreviewAsync() => throw new NotSupportedException();
        public void SetPreviewFrom(AuthoredEditSession session, string sourceFile) => throw new NotSupportedException();
        public void RemovePreviewFile(AuthoredEditSession session, BuildPreviewState preview) =>
            throw new NotSupportedException();
        public Task<bool> ConfirmAsync(string title, string body, string confirmLabel, bool dangerous = false) =>
            throw new NotSupportedException();
        public void GoToEdit(EditRef edit) => throw new NotSupportedException();
        public void ProjectChanged(long revision) => throw new NotSupportedException();
    }
}
