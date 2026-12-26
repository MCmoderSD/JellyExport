using System.Reflection;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.JellyExport.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.JellyExport.Tests;

public class ExportServiceTests
{
    private static readonly ExportJob Job = new()
    {
        Id = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Request = new ExportRequest(),
        FileName = "x.mp4",
        Token = "secret",
        State = JobState.Completed
    };

    [Fact]
    public void DownloadNeedsTheTokenAndStillTheRights()
    {
        var user = new User("alice", "auth", "reset");
        user.AddDefaultPermissions();
        var visible = true;
        using var service = Service(
            Stub.Of<ILibraryManager>(() => visible ? new DownloadableMovie() : null),
            Stub.Of<IUserManager>(() => user));
        int Refused(string token) => Assert.Throws<ExportException>(() => service.CheckDownload(Job, token)).StatusCode;

        Assert.Same(Job, service.CheckDownload(Job, "secret"));
        Assert.Equal(404, Refused("wrong"));

        visible = false; // e.g. the library was taken away from the user
        Assert.Equal(404, Refused("secret"));

        visible = true;
        user.SetPermission(PermissionKind.EnableContentDownloading, false);
        Assert.Equal(403, Refused("secret"));

        user.SetPermission(PermissionKind.EnableContentDownloading, true);
        user.SetPermission(PermissionKind.IsDisabled, true);
        Assert.Equal(404, Refused("secret"));
    }

    private static ExportService Service(ILibraryManager library, IUserManager users) =>
        new(null!, null!, library, users, null!, null!, null!, null!, null!, null!, null!);

    private sealed class DownloadableMovie : Movie
    {
        public override bool CanDownload() => true; // the real one asks Jellyfin's static services
    }

    /// <summary>Answers every call of an interface with the same value, so no mocking package is needed.</summary>
    public class Stub : DispatchProxy
    {
        private Func<object?> _answer = () => null;

        public static T Of<T>(Func<object?> answer)
            where T : class
        {
            var proxy = Create<T, Stub>();
            ((Stub)(object)proxy)._answer = answer;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _answer();
    }
}
