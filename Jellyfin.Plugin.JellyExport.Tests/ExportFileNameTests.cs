using System.Text;
using Jellyfin.Plugin.JellyExport.Configuration;
using Jellyfin.Plugin.JellyExport.Services;

namespace Jellyfin.Plugin.JellyExport.Tests;

public class ExportFileNameTests
{
    [Theory]
    [InlineData("8. Fräulein Kaguya / Miyuki: \"wer\"?", "8. Fräulein Kaguya - Miyuki- wer")]
    [InlineData(@"..\..\etc|x<y>*", "-..-etc-xy")]
    [InlineData("Title...  ", "Title")]
    [InlineData("a\r\nb\0c", "abc")]
    [InlineData("CON", "_CON")]
    [InlineData("com1.backup", "_com1.backup")]
    [InlineData("...", "export")]
    [InlineData(null, "export")]
    public void ProducesAValidFileName(string? title, string expected) =>
        Assert.Equal(expected, ExportFileName.Sanitize(title));

    [Fact]
    public void LongNamesAreCutBetweenCharacters()
    {
        var name = ExportFileName.Sanitize(string.Concat(Enumerable.Repeat("かぐや😀", 100)));

        Assert.InRange(Encoding.UTF8.GetByteCount(name), 1, 200);
        Assert.DoesNotContain('\uFFFD', Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name)));
    }

    [Fact]
    public void ScriptIsInjectedOnce()
    {
        var once = WebInjection.InjectScript(new TransformationPayload { Contents = "<body></body>" });

        Assert.Contains("<script defer src=\"../JellyExport/ClientScript?v=", once);
        Assert.Equal(once, WebInjection.InjectScript(new TransformationPayload { Contents = once }));
    }

    [Theory]
    [InlineData(3, 3, true)]
    [InlineData(2, 3, false)]
    [InlineData(500, 0, false)]
    public void ALimitOfZeroIsSwitchedOff(double used, double limit, bool reached) =>
        Assert.Equal(reached, ExportService.LimitReached(used, limit));

    [Fact]
    public void LimitsStartWithTheirDefaults()
    {
        var configuration = new PluginConfiguration();

        Assert.Equal(
            (1, 0, 24d, 120d),
            (configuration.MaxConcurrentJobs, configuration.MaxJobsPerUser, configuration.RetentionHours, configuration.StorageLimitGb));
    }

    [Fact]
    public void DownloadTokenMustMatchExactly()
    {
        var job = new ExportJob { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Request = new ExportRequest(), FileName = "a.mp4", Token = "abc" };

        Assert.True(ExportService.TokenMatches(job, "abc"));
        Assert.False(ExportService.TokenMatches(job, "ab"));
        Assert.False(ExportService.TokenMatches(job, null));
    }
}
