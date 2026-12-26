using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.JellyExport.Tests;

public class ReleaseMetadataTests
{
    [Fact]
    public void BuildYamlMatchesWhatIsBuilt()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "build.yaml")))
        {
            folder = folder.Parent ?? throw new InvalidOperationException("build.yaml not found");
        }

        var yaml = File.ReadAllText(Path.Combine(folder.FullName, "build.yaml"));

        Assert.Contains($"version: \"{typeof(Plugin).Assembly.GetName().Version}\"", yaml);
        // a Jellyfin package update (Dependabot) has to move targetAbi along
        Assert.Contains($"targetAbi: \"{typeof(ILibraryManager).Assembly.GetName().Version}\"", yaml);
    }
}
