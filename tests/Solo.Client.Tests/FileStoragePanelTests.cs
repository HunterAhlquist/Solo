using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Solo.Client.Components;
using Solo.Client.Testing;
using Solo.Shared.Dtos;

namespace Solo.Client.Tests;

public class FileStoragePanelTests : ComponentTestBase
{
    private IRenderedComponent<FileStoragePanel> RenderPanel(FileStorageDto storage)
    {
        Services.AddSingleton(new StubHttp().RouteJson("api/files/storage", storage).CreateClient());
        var panel = Render<FileStoragePanel>();
        panel.WaitForState(() => panel.FindAll(".mud-progress-circular").Count == 0);
        return panel;
    }

    [Fact]
    public void An_instance_without_a_folder_says_how_to_switch_it_on()
    {
        var panel = RenderPanel(new FileStorageDto(null, null, 500L << 20, 0, 0, null));

        Assert.Contains("Files__Directory", panel.Markup);
        Assert.Empty(panel.FindAll(".mud-alert"));
    }

    [Fact]
    public void Working_storage_says_what_it_holds()
    {
        var panel = RenderPanel(new FileStorageDto("/data/files", null, 500L << 20, 12, 3L << 30, 200L << 30));

        Assert.Contains("12 files, 3 GB, in", panel.Markup);
        Assert.Contains("200 GB free", panel.Markup);
        Assert.Contains("up to 500 MB", panel.Markup);
        Assert.Empty(panel.FindAll(".mud-alert"));
    }

    [Fact]
    public void A_problem_is_shown_above_what_the_database_still_knows()
    {
        var panel = RenderPanel(new FileStorageDto("/data/files", "The folder is empty.", 500L << 20, 1, 2048, null));

        Assert.Contains("The folder is empty.", panel.Find(".mud-alert").TextContent);
        Assert.Contains("1 file, 2 KB, in", panel.Markup);
    }
}
