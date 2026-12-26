using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.JellyExport.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.JellyExport.Api;

public sealed record JobDto(
    Guid Id,
    string Name,
    string State,
    double Progress,
    long Size,
    string? Error,
    string? Token,
    Guid? BatchId,
    string? BatchName,
    int? QueuePosition)
{
    public static JobDto From(ExportJob job, int? queuePosition = null, bool storageFull = false) => new(
        job.Id,
        job.FileName,
        job.State == JobState.Queued && storageFull ? "Waiting" : job.State.ToString(),
        Math.Round(job.Progress, 1),
        job.Size,
        job.Error,
        job.State == JobState.Completed ? job.Token : null,
        job.BatchId,
        job.BatchName,
        job.State == JobState.Queued ? queuePosition : null);
}

public sealed record BatchCreated(int Count, int Skipped);

public sealed record EncoderStatus(string Id, string Label, bool Available);

/// <summary>Turns an <see cref="ExportException"/> into its status code with a plain text message.</summary>
public sealed class ExportExceptionFilterAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is ExportException e)
        {
            context.Result = new ContentResult { StatusCode = e.StatusCode, Content = e.Message, ContentType = "text/plain; charset=utf-8" };
            context.ExceptionHandled = true;
        }
    }
}

[ApiController]
[Route("JellyExport")]
[ExportExceptionFilter]
public class ExportController(
    ExportService exports,
    IAuthorizationContext authorizationContext,
    IUserManager userManager) : ControllerBase
{
    [HttpGet("ClientScript")]
    [AllowAnonymous]
    public ActionResult GetClientScript()
    {
        Response.Headers.CacheControl = "no-cache";
        var script = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.JellyExport.Web.export.js");
        return script is null ? NotFound() : File(script, "application/javascript; charset=utf-8");
    }

    [HttpGet("Items/{itemId}/Options")]
    [Authorize(Policy = Policies.Download)]
    public async Task<ActionResult<ExportOptions>> GetOptions(Guid itemId, [FromQuery] string? mediaSourceId, CancellationToken cancellationToken) =>
        await exports.GetOptionsAsync(await GetUserAsync(), itemId, mediaSourceId, cancellationToken);

    [HttpPost("Jobs")]
    [Authorize(Policy = Policies.Download)]
    public async Task<ActionResult<JobDto>> CreateJob([FromBody] ExportRequest request, CancellationToken cancellationToken)
    {
        var user = await GetUserAsync();
        var options = await exports.GetOptionsAsync(user, request.ItemId, request.MediaSourceId, cancellationToken);
        if (options.Validate(request) is { } error)
        {
            throw new ExportException(400, error);
        }

        return JobDto.From(exports.Enqueue(user.Id, request with { MediaSourceId = options.MediaSourceId }));
    }

    [HttpGet("Folders/{itemId}/Options")]
    [Authorize(Policy = Policies.Download)]
    public async Task<ActionResult<BatchOptions>> GetBatchOptions(Guid itemId, CancellationToken cancellationToken) =>
        (await exports.GetBatchAsync(await GetUserAsync(), itemId, cancellationToken)).Options;

    [HttpPost("Batches")]
    [Authorize(Policy = Policies.Download)]
    public async Task<ActionResult<BatchCreated>> CreateBatch([FromBody] BatchRequest request, CancellationToken cancellationToken)
    {
        var user = await GetUserAsync();
        var (options, episodes, name) = await exports.GetBatchAsync(user, request.ItemId, cancellationToken);
        if (options.Validate(request) is { } error)
        {
            throw new ExportException(400, error);
        }

        var requests = episodes.Select(e => BatchOptions.ForEpisode(e, request, e.Name)).ToList();
        exports.EnqueueBatch(user.Id, requests, name);
        return new BatchCreated(requests.Count, options.Skipped);
    }

    [HttpDelete("Batches/{id}")]
    [Authorize]
    public async Task<ActionResult> DeleteBatch(Guid id, [FromQuery] bool includeFinished)
    {
        var user = await GetUserAsync();
        return exports.RemoveBatch(user.Id, id, includeFinished) ? NoContent() : NotFound();
    }

    [HttpGet("Jobs")]
    [Authorize]
    public async Task<ActionResult<IEnumerable<JobDto>>> GetJobs()
    {
        var user = await GetUserAsync();
        var positions = exports.QueuePositions();
        var full = exports.IsStorageFull();
        return Ok(exports.ForUser(user.Id).Select(j => JobDto.From(j, positions.TryGetValue(j.Id, out var p) ? p : null, full)));
    }

    [HttpDelete("Jobs/{id}")]
    [Authorize]
    public async Task<ActionResult> DeleteJob(Guid id)
    {
        var user = await GetUserAsync();
        return exports.Remove(user.Id, id) ? NoContent() : NotFound();
    }

    // Browser downloads send no login header: the job token authorizes, then the owner's rights are checked again.
    [HttpGet("Jobs/{id}/Download")]
    [AllowAnonymous]
    public ActionResult Download(Guid id, [FromQuery] string? token)
    {
        var job = exports.Find(id);
        if (job is not { State: JobState.Completed } || !ExportService.TokenMatches(job, token))
        {
            return NotFound();
        }

        var user = userManager.GetUserById(job.UserId);
        if (user is null || user.HasPermission(PermissionKind.IsDisabled))
        {
            return NotFound();
        }

        exports.CheckAccess(user, job.Request.ItemId);
        return PhysicalFile(exports.OutputPath(job), "video/mp4", job.FileName, true);
    }

    [HttpGet("Encoders")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<IEnumerable<EncoderStatus>>> GetEncoders(CancellationToken cancellationToken)
    {
        var working = await exports.TestEncodersAsync(true, cancellationToken);
        return Ok(VideoEncoder.All.Select(e => new EncoderStatus(e.Id, e.Label, working[e])));
    }

    // API keys have no user, so there would be nothing to check the access against.
    private async Task<User> GetUserAsync() =>
        (await authorizationContext.GetAuthorizationInfo(HttpContext)).User
            ?? throw new ExportException(403, "This needs a signed-in user.");
}
